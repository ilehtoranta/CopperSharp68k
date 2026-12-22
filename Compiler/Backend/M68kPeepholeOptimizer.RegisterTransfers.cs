/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldRegisterTransfers(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            // Base allocation depends on liveness at the loop entry, not on
            // the DBcc condition. This includes CMPM searches ending in DBNE.
            if (first.Kind == M68kInstructionKind.Dbcc && first.TargetOffset is { } head && head < first.Offset &&
                TryAllocateLoopBase(code, i, head, dataflow)) return true;

            if ((first.Opcode & 0xFFF8) == 0x51C8 && first.TargetOffset is { } loop && loop < first.Offset &&
                (_assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers == true &&
                 TryWidenCountedTransfer(code, i, loop, dataflow) ||
                 TryFoldDbraSetup(code, i, loop, dataflow) ||
                 TryUnrollFixedDbra(code, i, loop, dataflow))) return true;
            if (first.Length != 2) continue;
            if ((first.Opcode & 0xFFF8) == 0x48C0)
            {
                if (TryFoldSignedAddressOperand(code, i, dataflow)) return true;
                continue;
            }

            // Commute the operands to update the eventual destination in place.
            // EOR encodes its destination in the low field, unlike ADD/AND/OR.
            int operation = first.Opcode & 0xF1F8;
            if (operation is not (0xB180 or 0xD080 or 0xC080 or 0x8080)) continue;
            int low = first.Opcode & 7, high = first.Opcode >> 9 & 7;
            if (low == high) continue;
            int temp = operation == 0xB180 ? low : high;
            int destination = operation == 0xB180 ? high : low;
            var next = code[i + 1];
            bool quick = (next.Opcode & 0xF0FF) == (0x5080 | temp);
            int last = i + (quick ? 2 : 1);
            if (last >= code.Count) continue;
            var copy = code[last];
            if (copy.Opcode != (0x2000 | destination << 9 | temp) ||
                !dataflow.TryGetFacts(copy.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0 ||
                // MOVE.L preserves X and repeats N/Z, but clears C/V.
                ((quick || operation == 0xD080) &&
                 (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0) ||
                !CanFoldRegisterTransfer(code, i, last)) continue;

            _buffer.WriteWord(first.Offset, operation | low << 9 | high);
            if (quick) _buffer.WriteWord(next.Offset, (next.Opcode & ~7) | destination);
            MoveLabelsToOffset(copy.Offset, copy.Offset + 2, quick ? next.Offset : first.Offset);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        // Keep explicit index arithmetic inside loops for subsequent
        // pointer induction and sliding-window recognition rounds.
        int loopStart = int.MaxValue;
        for (int i = code.Count - 1; i > 0; i--)
        {
            if (code[i].TargetOffset is int target && target <= code[i].Offset)
                loopStart = Math.Min(loopStart, target);
            if (code[i].Offset < loopStart && code[i].Length == 4 && code[i - 1].Length == 2 &&
                TryFoldBriefIndex(code, i - 1, dataflow)) return true;
        }
        return false;
    }

    // Fold sign extension or scaling directly into a brief Dn index.
    // Only MOVE to/from a data register overwrites NZVC without other
    // side effects. A shifted index also defines X, which MOVE preserves.
    private bool TryFoldBriefIndex(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int op = code[i].Opcode, index = op & 7;
        var access = code[i + 1];
        int move = access.Opcode, ext = access.ExtensionWord;
        if ((move >> 12) is not (1 or 2 or 3) || (ext & 0xF900) != (index << 12 | 0x0800)) return false;
        bool load = (move & 0x1F8) == 0x30;
        bool store = (move & 0x1F8) == 0x180;
        if (!load && (!store || (move & 7) == index)) return false;

        int scale = ext >> 9 & 3;
        bool signed = (op & 0xFFF8) == 0x48C0;
        if (signed)
        {
            if (scale != 0 && _cpu == M68kCpuTarget.M68000) return false;
            ext &= ~0x0800;
        }
        else
        {
            if (_cpu == M68kCpuTarget.M68000) return false;
            int shift = (op & 0xF1F8) == 0xE188 ? op >> 9 & 7 : op == (0xD080 | index << 9 | index) ? 1 : 0;
            if (shift == 0 || scale + shift > 3) return false;
            ext += shift << 9;
        }
        int end = access.Offset + 4;
        if (!flow.TryGetFacts(access.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << index)) != 0 ||
            !signed && (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, i, i + 1, lastLength: 4) ||
            HasNamedEntry(code[i].Offset, end)) return false;

        MoveLabelsToOffset(access.Offset, end, code[i].Offset);
        _buffer.WriteWord(access.Offset + 2, ext);
        _buffer.RemoveBytes(code[i].Offset, 2);
        return true;
    }

    // Spend only the bytes saved by removing the counter or shortening
    // its seed. Keep postincrements and all memory accesses in order.
    private bool TryUnrollFixedDbra(IReadOnlyList<M68kEmittedInstruction> code, int latch, int head,
        M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        int counter = code[latch].Opcode & 7, bit = 1 << counter;
        if (body < 1 || body >= latch || code[body].Offset != head || latch - body > 3) return false;
        int first = body - 1;
        while (first >= 0 && first >= body - 5)
        {
            int op = code[first].Opcode;
            if ((op & 0xFF80) == (0x7000 | counter << 9) || op == (0x303C | counter << 9)) break;
            if (code[first].Kind != M68kInstructionKind.Normal) return false;
            first--;
        }
        if (first < 0 || first < body - 5) return false;
        var seed = code[first];
        int trips = 1 + (seed.Length == 2 ? seed.Opcode & 127 : seed.ExtensionWord);
        int bytes = code[latch].Offset - head;
        bool full = (trips - 1) * bytes <= seed.Length + 4;
        // Two copies of a one-word body fit when MOVE.W #n-1 becomes
        // MOVEQ #n/2-1. Odd counts would require an extra tail.
        if (!full && (bytes != 2 || seed.Length != 4 || trips is < 130 or > 256 || (trips & 1) != 0))
            return false;
        int start = seed.Offset, exit = code[latch + 1].Offset;
        if (!TryGetBranch(code[latch].Offset, out var repeat) ||
            !flow.TryGetFacts(start, out var init) ||
            (init.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & bit) != 0 ||
            !HasSingleLoopEntry(start, exit, repeat, start, start)) return false;
        for (int i = first; i <= latch; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == first || i == latch) continue;
            if (op.Kind != M68kInstructionKind.Normal || op.Length != 2 || !IsCountedLoopInstruction(op.Opcode) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & bit) != 0) return false;
        }

        MoveLabelsToOffset(start + 2, exit, start);
        int at = start;
        if (!full)
        {
            _buffer.WriteWord(at, 0x7000 | counter << 9 | (trips / 2 - 1));
            at += 2;
        }
        for (int i = first + 1; i < body; i++, at += 2) _buffer.WriteWord(at, code[i].Opcode);
        if (full) _buffer.Branches.Remove(repeat);
        else _buffer.Labels[repeat.Target] = at;
        for (int n = 0; n < (full ? trips : 2); n++)
            for (int i = body; i < latch; i++, at += 2) _buffer.WriteWord(at, code[i].Opcode);
        // The paired form leaves the original DBRA at its exact offset.
        if (full && at < exit) _buffer.RemoveBytes(at, exit - at);
        return true;
    }

    // Run after widening, which may still need the zero-extended length.
    // SUBQ.W and DBRA consume only the low word. Check every other use
    // of the bound, including the empty and nonempty exits, before
    // discarding the extension or reusing the original count register.
    private bool TryFoldDbraSetup(IReadOnlyList<M68kEmittedInstruction> code, int latch, int head,
        M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        int counter = code[latch].Opcode & 7, bit = 1 << counter;
        int exit = code[latch + 1].Offset;
        if (body >= latch || code[body].Offset != head || latch - body > 32 ||
            !TryGetBranch(code[latch].Offset, out var repeat) ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & bit) != 0) return false;

        int sub = body - 2;
        while (sub >= 1 && sub >= body - 16 &&
            code[sub].Opcode != (0x5340 | counter) && code[sub].Opcode != (0x5540 | counter)) sub--;
        if (sub < 1 || sub < body - 16 || (code[sub + 1].Opcode & 0xFF00) != 0x6500 ||
            code[sub + 1].TargetOffset is not { } empty || empty < exit ||
            !flow.TryGetFacts(empty, out var zero) || (zero.LiveDataBefore & bit) != 0) return false;

        int seed = sub - 1;
        while (seed >= 0 && seed >= sub - 16)
        {
            if (!flow.TryGetFacts(code[seed].Offset, out var step)) return false;
            if (((step.Effects.UsesData | step.Effects.DefinesData) & bit) != 0) break;
            seed--;
        }
        if (seed < 0 || seed < sub - 16) return false;
        var init = code[seed];
        bool mask = init.Opcode == (0x0280 | counter) && init.ExtensionLong == 65535;
        int src = init.Opcode & 7;
        if (!mask && (seed == 0 || src == counter || (init.Opcode & 0xFFF8) != (0x3000 | counter << 9) ||
            code[seed - 1].Opcode != (0x7000 | counter << 9))) return false;
        int first = mask ? seed : seed - 1;
        int start = code[first].Offset;
        if (!flow.TryGetFacts(init.Offset, out var initialized) ||
            (initialized.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !HasSingleLoopEntry(start, exit, repeat, head, code[latch].Offset)) return false;
        int busy = after.LiveDataBefore | zero.LiveDataBefore;
        for (int i = first; i <= latch; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if (i <= seed || i == sub || i == latch) continue;
            if (i == sub + 1)
            {
                if (!TryGetBranch(op.Offset, out _)) return false;
                continue;
            }
            // A second dimension may have its own empty check and a
            // nested loop. Neither may jump back into the setup.
            if (op.Kind != M68kInstructionKind.Normal &&
                (i < sub || op.Kind is not (M68kInstructionKind.ConditionalBranch or
                    M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc) ||
                 !TryGetBranch(op.Offset, out _) || op.TargetOffset is not { } target ||
                 target != exit && (i < body || target < head || target > code[latch].Offset ||
                     !TryInstructionAt(code, target, out _)))) return false;
            int registers = facts.Effects.UsesData | facts.Effects.DefinesData;
            if ((registers & bit) != 0) return false;
            busy |= registers;
        }
        int remove = init.Offset + init.Length - start;
        if (!mask && (busy & (1 << src)) == 0)
        {
            _buffer.WriteWord(code[sub].Offset, (code[sub].Opcode & ~7) | src);
            _buffer.WriteWord(code[latch].Offset, 0x51C8 | src);
        }
        else if (!mask)
        {
            // A sample or fill may overwrite the source during the loop.
            // Redirect an adjacent dead MOVE.L result, keeping its read
            // width and position. Otherwise keep just the low-word copy.
            if (first > 0 && flow.PredecessorsOf(first) is [var pred] && pred == first - 1 &&
                (initialized.LiveDataAfter & (1 << src)) == 0 &&
                (code[first - 1].Opcode & 0xFFC0) == (0x2000 | src << 9) &&
                CanFoldRegisterTransfer(code, first - 1, seed) &&
                !HasNamedEntry(code[first - 1].Offset, init.Offset + 2))
                _buffer.WriteWord(code[first - 1].Offset, 0x2000 | counter << 9 | (code[first - 1].Opcode & 63));
            else remove = 2;
        }
        MoveLabelsToOffset(start, start + remove, start + remove);
        _buffer.RemoveBytes(start, remove);
        return true;
    }

    // Pointer induction exposes the final cursor only after allocation.
    // Extend its lifetime back to the original load, without moving that
    // read across another access or across the zero-trip guard.
    private bool TryAllocateLoopBase(IReadOnlyList<M68kEmittedInstruction> code, int latch,
        int head, M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        if (body >= latch || code[body].Offset != head || !flow.TryGetFacts(head, out var entry)) return false;
        int used = 0;
        for (int i = body - 1; i >= 1 && i >= body - 8; i--)
        {
            var copy = code[i];
            if (copy.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(copy.Offset, out var facts) ||
                facts.Effects.IsBarrier) break;
            int cursor = copy.Opcode >> 9 & 7, temp = copy.Opcode & 7;
            int address = 1 << cursor, data = 1 << temp;
            bool candidate = (copy.Opcode & 0xF1F8) == 0x2040 && cursor != 7 &&
                (entry.LiveAddressBefore & address) != 0 && (used & address) == 0 &&
                (facts.LiveDataAfter & data) == 0;
            used |= facts.Effects.DefinesAddress & ~facts.Effects.UsesAddress;
            if (!candidate || HasInternalLabel(copy) || HasAddressFixup(copy) ||
                _assembler.TryGetInstructionEffects(copy.Offset, out _)) continue;
            for (int j = i - 1; j >= 0 && j >= i - 16; j--)
            {
                var op = code[j];
                if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset ||
                    flow.PredecessorsOf(j + 1) is not [var pred] || pred != j ||
                    HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var step)) break;
                // A zero-trip edge may also skip the signed sum's final
                // MOVE.L An,Dn. Both moved registers must be dead there.
                if (op.Kind == M68kInstructionKind.ConditionalBranch && (op.Opcode & 0xF000) == 0x6000 &&
                    (op.TargetOffset == code[latch].Offset + code[latch].Length ||
                     latch + 2 < code.Count && (code[latch + 1].Opcode & 0xF1F8) == 0x2008 &&
                     op.TargetOffset == code[latch + 2].Offset) &&
                    flow.TryGetFacts(op.TargetOffset.Value, out var exit) &&
                    ((exit.LiveAddressBefore & address) | (exit.LiveDataBefore & data)) == 0) continue;
                if (op.Kind != M68kInstructionKind.Normal || step.Effects.IsBarrier ||
                    (step.Effects.DefinesAddress & address) != 0) break;
                if ((op.Opcode & 0xFFC0) == (0x2000 | temp << 9))
                {
                    if ((step.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                        !CanFoldAcrossUnreferencedIlLabels(op.Offset, copy.Offset + 2, allowUnreferencedMarkers: true) ||
                        HasNamedEntry(op.Offset, copy.Offset + 2) ||
                        _assembler.HasReturnAddressInRange(op.Offset + 1, copy.Offset + 2)) break;
                    _buffer.WriteWord(op.Offset, 0x2040 | cursor << 9 | (op.Opcode & 63));
                    MoveLabelsToOffset(copy.Offset, copy.Offset + 2, copy.Offset + 2);
                    _buffer.RemoveBytes(copy.Offset, 2);
                    return true;
                }
                if ((step.Effects.UsesAddress & address) != 0 ||
                    ((step.Effects.UsesData | step.Effects.DefinesData) & data) != 0) break;
            }
        }
        return false;
    }

    private bool HasNamedEntry(int start, int end, string? allowed = null)
    {
        IEnumerable<string> names = _assembler.AnalysisLabelNames ?? (IEnumerable<string>)_buffer.Labels.Keys;
        foreach (var name in names)
            if (name != allowed && _buffer.Labels.TryGetValue(name, out int offset) && offset > start && offset < end &&
                !(name.StartsWith("method:", StringComparison.Ordinal) &&
                  (name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal))))
                return true;
        return false;
    }

    private bool TryFoldSignedAddressOperand(IReadOnlyList<M68kEmittedInstruction> code,
        int index, M68kInstructionDataflow dataflow)
    {
        // MOVEA.W, ADDA.W and SUBA.W sign-extend the source to 32 bits.
        // They preserve CCR, while the original EXT.L sets NZVC.
        int temp = code[index].Opcode & 7;
        var use = code[index + 1];
        int operation = (use.Opcode & 0xF1F8) switch
        {
            0x2040 => 0x3040,
            0xD1C0 => 0xD0C0,
            0x91C0 => 0x90C0,
            _ => 0
        };
        int destination = use.Opcode >> 9 & 7;
        if (operation == 0 || (use.Opcode & 7) != temp || destination == 7 ||
            !dataflow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, index, index + 1)) return false;

        int source = temp, start = code[index].Offset;
        if (index > 0)
        {
            // Also consume a preceding MOVE.W when its single memory access
            // can be retained, including the original word postincrement.
            var load = code[index - 1];
            int mode = load.Opcode >> 3 & 7, reg = load.Opcode & 7;
            if ((load.Opcode & 0xFFC0) == (0x3000 | temp << 9) &&
                (mode == 0 || reg != 7 && (mode is 2 or 5 || mode == 3 && reg != destination)) &&
                load.Length == (mode == 5 ? 4 : 2) &&
                CanFoldRegisterTransfer(code, index - 1, index + 1))
            {
                start = load.Offset;
                source = load.Opcode & 0x3F;
            }
        }
        // The displacement, if any, is already in its final location.
        _buffer.WriteWord(start, operation | destination << 9 | source);
        int keep = start + ((source >> 3) == 5 ? 4 : 2);
        MoveLabelsToOffset(keep, use.Offset + 2, start);
        _buffer.RemoveBytes(keep, use.Offset + 2 - keep);
        return true;
    }

    private bool CanFoldRegisterTransfer(IReadOnlyList<M68kEmittedInstruction> code, int first, int last, int lastLength = 2)
    {
        int start = code[first].Offset, end = code[last].Offset + lastLength;
        for (int i = first; i <= last; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal ||
                op.Offset + op.Length != (i == last ? end : code[i + 1].Offset) ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        return !_assembler.HasReturnAddressInRange(start + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(start, end);
    }
}
