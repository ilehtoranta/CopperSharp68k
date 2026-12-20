/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldM68000RegisterTransfers(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            if ((first.Opcode & 0xFFF8) == 0x51C8 && first.TargetOffset is { } head && head < first.Offset &&
                (TryAllocateLoopBase(code, i, head, dataflow) ||
                 _assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers == true &&
                 TryWidenCountedTransfer(code, i, head, dataflow))) return true;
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
        return false;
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

    private bool CanFoldRegisterTransfer(IReadOnlyList<M68kEmittedInstruction> code, int first, int last)
    {
        int start = code[first].Offset, end = code[last].Offset + 2;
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
