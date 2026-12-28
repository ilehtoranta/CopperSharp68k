/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A saved register can hold an argument just for a guarded
    // countdown. Keep it in the dead argument register instead. The
    // enclosing leaf check excludes stack aliases, calls and other entries.
    private bool TryKeepSavedArgument(IReadOnlyList<M68kEmittedInstruction> code, int push, int pop,
        int saved, M68kInstructionDataflow flow)
    {
        int touched = 0;
        for (int n = push + 1; n < pop; n++)
        {
            var op = code[n];
            if (!flow.TryGetFacts(op.Offset, out var step)) return false;
            int dest = op.Opcode >> 9 & 7, source = op.Opcode & 7;
            int bit = 1 << dest;
            bool candidate = (op.Opcode & 0xF1FE) == 0x2000 && (saved & bit) != 0 &&
                (touched & bit) == 0 && (step.LiveDataAfter & (1 << source)) == 0;
            touched |= step.Effects.UsesData | step.Effects.DefinesData;
            if (!candidate) continue;
            // Fold a private exchange countdown before coalescing away
            // the copy that pays for its parity test on the 68020.
            if (_cpu == M68kCpuTarget.M68020 && TryFoldTailCountdown(code, n, flow)) return true;
            // Earlier branches may skip the entire assignment and its
            // uses. Later edges must stay after the assignment.
            bool safe = true;
            for (int j = push + 1; j < pop; j++)
            {
                if (code[j].TargetOffset is int at &&
                    (j < n ? at > op.Offset && at < code[pop].Offset : at <= op.Offset))
                { safe = false; break; }
            }
            if (!safe) continue;

            var edits = new List<(int Offset, int Opcode)>();
            for (int j = n + 1; j < pop; j++)
            {
                var use = code[j];
                if (!flow.TryGetFacts(use.Offset, out var f)) { safe = false; break; }
                int data = f.Effects.UsesData | f.Effects.DefinesData;
                // The very last transfer can overwrite the argument with
                // the other volatile register on the way to the return.
                if (j == pop - 1 && use.Opcode == (source == 0 ? 0x2001 : 0x2200)) continue;
                if ((data & (1 << source)) != 0) { safe = false; break; }
                if ((data & bit) == 0) continue;
                if (!TryExchangeDataFields(use, dest, out int word, out int ext, source) || ext >= 0)
                { safe = false; break; }
                edits.Add((use.Offset, word));
            }
            if (!safe || edits.Count == 0) continue;
            _buffer.WriteWord(op.Offset, 0x4A80 | source); // Same NZVC as MOVE.L
            foreach (var edit in edits) _buffer.WriteWord(edit.Offset, edit.Opcode);
            return true;
        }
        return false;
    }

    // When the only use of a volatile register is the loop limit,
    // copy it to a free An and give its data register to the index.
    // CMP.L accepts An as its source without widening the instruction.
    private bool TryUseLeafBound(IReadOnlyList<M68kEmittedInstruction> code, int push, int pop,
        M68kInstructionDataflow flow)
    {
        int reg = code[push].Opcode & 7;
        if (push + 2 >= pop ||
            !flow.TryGetFacts(code[push].Offset, out var first) ||
            (first.LiveDataAfter & (1 << reg)) != 0 ||
            !flow.TryGetFacts(code[pop].Offset, out var last) ||
            RisksLoopPadding(code[pop].Offset + 2, 2)) return false;
        int available = 3 & ~(first.LiveAddressAfter | last.LiveAddressAfter);
        int limit = -1;
        bool initialized = false;
        for (int n = push + 1; n < pop; n++)
        {
            if (!flow.TryGetFacts(code[n].Offset, out var f)) return false;
            initialized |= code[n].Opcode == (0x7000 | reg << 9);
            available &= ~(f.Effects.UsesAddress | f.Effects.DefinesAddress);
            if ((code[n].Opcode & 0xFFFE) == (0xB080 | reg << 9))
                limit = code[n].Opcode & 1;
        }
        if (!initialized || limit < 0 || available == 0 || (last.LiveDataAfter & (1 << limit)) != 0) return false;
        int address = (available & 2) != 0 ? 1 : 0;
        Span<int> words = stackalloc int[40];
        for (int n = push + 1; n < pop; n++)
        {
            var op = code[n];
            if (!flow.TryGetFacts(op.Offset, out var f)) return false;
            int touched = f.Effects.UsesData | f.Effects.DefinesData;
            if (op.Opcode == (0xB080 | reg << 9 | limit))
                words[n - push] = 0xB088 | limit << 9 | address;
            else if ((touched & (1 << limit)) != 0) return false;
            else if ((touched & (1 << reg)) == 0) words[n - push] = op.Opcode;
            else if (!TryExchangeDataFields(op, reg, out words[n - push], out int ext, limit) || ext >= 0)
                return false;
        }
        _buffer.WriteWord(code[push].Offset, 0x2040 | address << 9 | limit);
        for (int n = push + 1; n < pop; n++) _buffer.WriteWord(code[n].Offset, words[n - push]);
        _buffer.RemoveBytes(code[pop].Offset, 2);
        return true;
    }

    // A word literal and a sum can live in an unused address register.
    // ADDA and SUBA preserve the CCR, so each replaced definition must
    // have dead flags. A data/address EXG preserves the original exchange.
    private bool TryUseLeafAddress(IReadOnlyList<M68kEmittedInstruction> code, int push, int pop,
        int saved, M68kInstructionDataflow flow)
    {
        if (push + 2 >= pop || flow.PredecessorsOf(push + 1) is not [var prior] || prior != push)
            return false;
        var seed = code[push + 1];
        int reg = seed.Opcode >> 9 & 7;
        int other = saved ^ (1 << reg);
        if ((seed.Opcode & 0xF100) != 0x7000 || (saved & (1 << reg)) == 0 ||
            other != 0 && (_cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
                other > 0x80 || (other & (other - 1)) != 0) ||
            !HasOnlyLocalEntries(seed, code, flow.PredecessorsOf(push + 1)) ||
            !CanFoldAcrossUnreferencedIlLabels(code[push].Offset, seed.Offset + 2, allowUnreferencedMarkers: true) ||
            _assembler.HasRequestedAlignmentInRange(seed.Offset, seed.Offset + 2) ||
            !flow.TryGetFacts(seed.Offset, out var first) ||
            (first.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !flow.TryGetFacts(code[pop].Offset, out var last)) return false;
        int free = 3 & ~(first.LiveAddressAfter | last.LiveAddressAfter);
        for (int n = push + 2; n < pop; n++)
        {
            if (!flow.TryGetFacts(code[n].Offset, out var f)) return false;
            free &= ~(f.Effects.UsesAddress | f.Effects.DefinesAddress);
        }
        if (free == 0) return false;
        int address = (free & 2) != 0 ? 1 : 0;
        Span<int> words = stackalloc int[40];
        for (int n = push + 2; n < pop; n++)
        {
            var op = code[n];
            if (!flow.TryGetFacts(op.Offset, out var f)) return false;
            int word = op.Opcode;
            words[n - push] = word;
            if (((f.Effects.UsesData | f.Effects.DefinesData) & (1 << reg)) == 0) continue;
            int input = word & 7, output = word >> 9 & 7, operation = word & 0xF1F8;
            if (input == output || op.Length != 2) return false;
            if (operation == 0xC140)
                words[n - push] = 0xC188 | (input == reg ? output : input) << 9 | address;
            else if (operation is 0xD080 or 0x9080)
            {
                if (input == reg) words[n - push] = operation | output << 9 | 8 | address;
                else if (f.LiveConditionsAfter == M68kConditionCodeSet.None)
                    words[n - push] = (operation == 0xD080 ? 0xD1C0 : 0x91C0) | address << 9 | input;
                else return false;
            }
            else return false;
        }
        int literal = unchecked((sbyte)seed.Opcode);
        // A shorter zero seed can insert a NOP in the loop on the 020.
        // Keep the full immediate in that case and save the restore.
        bool quick = literal == 0 && (_cpu != M68kCpuTarget.M68020 ||
            !_assembler.HasRequestedAlignmentInRange(seed.Offset + 2, code[pop].Offset));
        if (!quick && RisksLoopPadding(code[pop].Offset + 2, 2)) return false;
        for (int n = push + 2; n < pop; n++) _buffer.WriteWord(code[n].Offset, words[n - push]);
        int start = code[push].Offset;
        if (other != 0)
        {
            // A two-register MOVEM leaves one scalar save after promotion.
            // Reuse its mask word for the new accumulator seed.
            int keep = System.Numerics.BitOperations.TrailingZeroCount((uint)other);
            _buffer.WriteWord(start, 0x2F00 | keep);
            _buffer.WriteWord(code[pop].Offset, 0x201F | keep << 9);
            start += 2;
        }
        MoveLabelsToOffset(seed.Offset, seed.Offset + 2, start);
        _buffer.RemoveBytes(code[pop].Offset + (other == 0 ? 0 : 2), 2);
        if (quick)
        {
            _buffer.WriteWord(start, 0x91C8 | address << 9 | address);
            _buffer.RemoveBytes(seed.Offset, 2);
        }
        else
        {
            _buffer.WriteWord(start, 0x307C | address << 9);
            _buffer.WriteWord(seed.Offset, literal & 0xFFFF);
        }
        return true;
    }

    // With both arguments live a MOVEQ used only as an XOR mask
    // can displace the addend into a saved register. Apply the mask
    // directly to the dying argument. ADD.L defines all flags.
    private bool TryFoldSavedMask(IReadOnlyList<M68kEmittedInstruction> code, int i, int pop,
        M68kInstructionDataflow flow)
    {
        int saved = code[i].Opcode & 7;
        if (pop != i + 5 || code[i + 1].Opcode != (0x2000 | saved << 9) ||
            (code[i + 2].Opcode & 0xFF00) != 0x7000 || code[i + 3].Opcode != 0xB380 ||
            code[i + 4].Opcode != (0xD080 | saved) ||
            !flow.TryGetFacts(code[pop].Offset, out var output) || (output.LiveDataAfter & 2) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(code[i].Offset, code[pop].Offset + 2,
                allowUnreferencedMarkers: true)) return false;
        int offset = code[i].Offset;
        short mask = unchecked((sbyte)code[i + 2].Opcode);
        bool wide = mask < 0;
        int bytes = wide ? 8 : 6;
        if (_assembler.HasRequestedAlignmentInRange(offset + 1, offset + 12) ||
            RisksLoopPadding(offset + 12, 12 - bytes)) return false;
        _buffer.WriteWord(offset, wide ? 0x0A81 : 0x0A41);
        if (wide) _buffer.WriteWord(offset + 2, 0xFFFF);
        _buffer.WriteWord(offset + bytes - 4, (ushort)mask);
        _buffer.WriteWord(offset + bytes - 2, 0xD081);
        _buffer.RemoveBytes(offset + bytes, 12 - bytes);
        return true;
    }

    // In a closed register-only leaf, a temporary can occupy a volatile
    // register that is unused throughout the body. Return liveness includes
    // both halves of a wide result and any promise to preserve D1.
    private bool TryUseFreeLeafRegister(IReadOnlyList<M68kEmittedInstruction> code, int push, int pop,
        int saved, M68kInstructionDataflow flow)
    {
        if (!flow.TryGetFacts(code[push].Offset, out var first) ||
            !flow.TryGetFacts(code[pop].Offset, out var last)) return false;
        int available = 3 & ~(first.LiveDataAfter | last.LiveDataAfter);
        int candidates = saved & 0xFC & ~first.LiveDataAfter;
        if (available == 0 || candidates == 0) return false;
        for (int n = push + 1; n < pop; n++)
        {
            if (!flow.TryGetFacts(code[n].Offset, out var f)) return false;
            available &= ~(f.Effects.UsesData | f.Effects.DefinesData);
            if (available == 0) return false;
        }
        int scratch = (available & 1) != 0 ? 0 : 1;
        Span<int> words = stackalloc int[40];
        for (int reg = 2; reg < 8; reg++)
        {
            if ((candidates & (1 << reg)) == 0) continue;
            bool safe = true;
            for (int n = push + 1; n < pop; n++)
            {
                var op = code[n];
                words[n - push] = op.Opcode;
                if (!flow.TryGetFacts(op.Offset, out var f)) return false;
                if (((f.Effects.UsesData | f.Effects.DefinesData) & (1 << reg)) == 0) continue;
                if (!TryExchangeDataFields(op, reg, out words[n - push], out int ext, scratch) || ext >= 0)
                { safe = false; break; }
            }
            if (!safe) continue;
            for (int n = push + 1; n < pop; n++)
                _buffer.WriteWord(code[n].Offset, words[n - push]);
            return true;
        }
        return false;
    }

    // A masked return can keep its input in D0 on both paths. A
    // private test and two identical exits need neither a saved
    // copy of the input nor a separate restore on each path.
    private bool TryPruneMaskedReturn(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 9 >= code.Count || (code[i].Opcode & 0xFFF8) != 0x2F00) return false;
        int saved = code[i].Opcode & 7, pop = 0x201F | saved << 9;
        var guard = code[i + 3];
        var first = code[i + 5];
        var alt = code[i + 6];
        var last = code[i + 9];
        int copy = code[i + 7].Opcode;
        if (saved < 2 || code[i + 1].Opcode != (0x2000 | saved << 9) ||
            code[i + 2].Opcode != 0x4A81 || guard.Kind != M68kInstructionKind.ConditionalBranch ||
            (guard.Opcode >> 8 & 15) is not (6 or 7 or 10 or 11) ||
            guard.TargetOffset != alt.Offset || !TryGetBranch(guard.Offset, out var jump) ||
            code[i + 4].Opcode != pop || first.Opcode != 0x4E75 || alt.Opcode != 0x7000 ||
            copy != (0x1000 | saved) && copy != (0x3000 | saved) ||
            code[i + 8].Opcode != pop || last.Opcode != 0x4E75 ||
            _assembler.TryGetInstructionEffects(first.Offset, out var a) !=
                _assembler.TryGetInstructionEffects(last.Offset, out var b) || a != b ||
            !flow.TryGetFacts(last.Offset, out var exit) ||
            exit.LiveConditionsBefore != M68kConditionCodeSet.None) return false;

        int start = code[i].Offset, end = last.Offset + 2;
        if (HasNamedEntry(start, end) || _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end)) return false;
        for (int n = i; n <= i + 9; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                n != i + 5 && n != i + 9 && _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n == i) continue;
            if (code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                flow.PredecessorsOf(n) is not [var prior] || prior != (n == i + 6 ? i + 3 : n - 1) ||
                !HasOnlyLocalEntries(op, code, [prior])) return false;
        }

        // Invert the branch so the unmodified input goes directly
        // to the common return. Keep both ABI annotations identical.
        string label = $"generated:mask-return:{start:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        _assembler.AddGeneratedBranchLabel(label, last.Offset);
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        _buffer.Branches[_buffer.Branches.IndexOf(jump)] = jump with { Target = label };
        _buffer.WriteWord(guard.Offset, guard.Opcode ^ 0x0100);
        if (_cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 && (exit.LiveDataBefore & 2) == 0)
        {
            _buffer.WriteWord(alt.Offset, 0x2200);
            _buffer.WriteWord(alt.Offset + 2, 0x7000);
            _buffer.WriteWord(alt.Offset + 4, (copy & ~7) | 1);
        }
        else
        {
            _buffer.WriteWord(alt.Offset, 0x0280);
            _buffer.WriteWord(alt.Offset + 2, 0);
            _buffer.WriteWord(alt.Offset + 4, (copy & 0xF000) == 0x1000 ? 255 : 65535);
        }
        MoveLabelsToOffset(alt.Offset + 2, last.Offset, alt.Offset);
        MoveLabelsToOffset(code[i + 4].Offset, alt.Offset, last.Offset);
        _buffer.RemoveBytes(code[i + 4].Offset, 4);
        MoveLabelsToOffset(start + 2, start + 4, start);
        _buffer.RemoveBytes(start, 4);
        return true;
    }

    // In a guarded min/max, all exits can use D0. The save and
    // restore in each arm only protected a copy of the input. If
    // the guard already subtracted from D0, compensate on the
    // taken path before the final compare. No path may observe X.
    private bool TryPruneGuardedSave(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 15 >= code.Count || (code[i].Opcode & 0xFFF8) != 0x2F00) return false;
        int saved = code[i].Opcode & 7;
        if (saved < 2 || code[i + 1].Opcode != (0x2000 | saved << 9)) return false;
        var guard = code[i + 3];
        var choose = code[i + 9];
        int test = code[i + 2].Opcode, adjust = code[i + 7].Opcode;
        int peer = code[i + 8].Opcode & 7;
        int pop = 0x201F | saved << 9;
        if ((test & 0xF1F8) != 0x5180 || (test & 7) != saved && (test & 7) != 0 ||
            (code[i + 4].Opcode & 0xFF00) != 0x7000 ||
            (adjust & 0xF0FF) != (0x5080 | saved) || peer == 0 || peer == saved ||
            code[i + 8].Opcode != (0xB080 | saved << 9 | peer) ||
            code[i + 10].Opcode != (0x2000 | peer) || code[i + 13].Opcode != (0x2000 | saved) ||
            guard.Kind != M68kInstructionKind.ConditionalBranch || guard.TargetOffset != code[i + 7].Offset ||
            choose.Kind != M68kInstructionKind.ConditionalBranch || choose.TargetOffset != code[i + 13].Offset ||
            !TryGetBranch(guard.Offset, out _) || !TryGetBranch(choose.Offset, out _)) return false;
        int delta = Quick(adjust) + ((test & 7) == 0 ? -Quick(test) : 0);
        int start = code[i].Offset, end = code[i + 15].Offset + 2;
        if (delta is < -8 or > 8 || HasNamedEntry(start, end) || RisksLoopPadding(end, delta == 0 ? 14 : 12) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end)) return false;
        for (int j = 0; j < 16; j++)
        {
            var op = code[i + j];
            if (j != 0)
            {
                int previous = j == 7 ? i + 3 : j == 13 ? i + 9 : i + j - 1;
                if (code[i + j - 1].Offset + code[i + j - 1].Length != op.Offset ||
                    flow.PredecessorsOf(i + j) is not [var prior] || prior != previous ||
                    !HasOnlyLocalEntries(op, code, [prior])) return false;
            }
            if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op)) return false;
            if (j is 6 or 12 or 15)
            {
                if (op.Opcode != 0x4E75 || code[i + j - 1].Opcode != pop ||
                    !flow.TryGetFacts(op.Offset, out var output) ||
                    output.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
            }
            else if (_assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        _buffer.WriteWord(code[i + 2].Offset, test & ~7);
        if (delta != 0)
            _buffer.WriteWord(code[i + 7].Offset, (delta < 0 ? 0x5180 : 0x5080) | (Math.Abs(delta) & 7) << 9);
        _buffer.WriteWord(code[i + 8].Offset, 0xB080 | peer);
        MoveLabelsToOffset(code[i + 14].Offset, code[i + 15].Offset, code[i + 13].Offset);
        MoveLabelsToOffset(code[i + 1].Offset, code[i + 2].Offset, start);
        _buffer.RemoveBytes(code[i + 13].Offset, 4);
        _buffer.RemoveBytes(code[i + 11].Offset, 2);
        if (delta == 0) _buffer.RemoveBytes(code[i + 7].Offset, 2);
        _buffer.RemoveBytes(code[i + 5].Offset, 2);
        _buffer.RemoveBytes(start, 4);
        return true;

        static int Quick(int op) => ((((op >> 9) - 1) & 7) + 1) * ((op & 0x100) == 0 ? 1 : -1);
    }

    // Remove unused saves after late folds. Across calls or indirect
    // accesses, retain the existing assignments and adjust only the mask.
    private bool TryPruneLeafSaves(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var push = code[i];
        bool single = (push.Opcode & 0xFFF8) == 0x2F00;
        if ((!single && (push.Opcode != 0x48E7 || push.Length != 4)) || !PlainOperand(push)) return false;
        int pop = single ? 0x201F | (push.Opcode & 7) << 9 : 0x4CDF;
        // A shared save can have a matching restore in each arm.
        // Partial pruning and register reassignment still require
        // a single exit. A completely unused save can remove all.
        Span<int> earlier = stackalloc int[8];
        int exits = 0;
        bool maskOnly = false, calls = false, fixedRegisters = false;
        int n = i + 1, written = 0, lastTarget = -1;
        for (; n + 1 < code.Count && n <= i + 40; n++)
        {
            var op = code[n];
            if (code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                !op.IsDecoded || HasInternalLabel(op)) return false;
            if (!single && op.Kind == M68kInstructionKind.Call)
            {
                if (op.IsNonReturning || !IsInternalLoopCall(op) ||
                    !_assembler.TryGetInstructionEffects(op.Offset, out var call) ||
                    call.StackDelta != 0 || call.IndirectBranchTargets != null ||
                    op.TargetOffset is not int destination || !HasNoStackAccess(destination)) return false;
                written |= call.DefinesData | call.DefinesAddress << 8;
                maskOnly = calls = true;
                continue;
            }
            if (HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (!single && op.Kind == M68kInstructionKind.Dbcc && (op.Opcode & 0xFFF8) == 0x51C8)
            {
                if (op.TargetOffset is not int head || head <= push.Offset || head >= op.Offset ||
                    !TryGetBranch(op.Offset, out _)) return false;
                written |= 1 << (op.Opcode & 7);
                maskOnly = true;
                continue;
            }
            if (op.Opcode == pop)
            {
                if (lastTarget <= op.Offset) break;
                var ret = code[n + 1];
                if (!single || exits >= earlier.Length || ret.Opcode != 0x4E75 ||
                    ret.Offset != op.Offset + 2 || lastTarget <= ret.Offset ||
                    flow.PredecessorsOf(n + 1) is not [var prior] || prior != n ||
                    !CanFoldAcrossUnreferencedIlLabels(op.Offset, ret.Offset) ||
                    !flow.TryGetFacts(op.Offset, out var output) ||
                    (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
                earlier[exits++] = n++;
                continue;
            }
            if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
            {
                if ((op.Opcode & 0xF000) != 0x6000 || op.TargetOffset is not int target ||
                    target <= push.Offset || !TryGetBranch(op.Offset, out _)) return false;
                lastTarget = Math.Max(lastTarget, target);
                continue;
            }
            // An absolute addend neither uses the stack nor clobbers
            // another register. Keep its exact position and bus width.
            bool fixedRead = (op.Opcode & 0xF1FE) is 0xD0B8 or 0x90B8;
            bool move = (op.Opcode >> 12) is 1 or 2 or 3;
            bool read = move && (op.Opcode & 0x1F8) == 0x10;
            bool store = move && ((op.Opcode & 0x1F8) == 0x80 ||
                (op.Opcode & 0x1F8) == 0x180 && op.Length == 4 && (op.ExtensionWord & 0x8100) == 0);
            // A long multiply can leave either or both halves live.
            // Account for its definitions without reassigning registers
            // encoded in the extension word.
            bool multiply = ((op.Opcode & 0xFFF8) == 0x4C00 || op.Opcode == 0x4C3C) &&
                M68kAssembler.IsLongMultiplyExtension(op.ExtensionWord);
            // In-place partial writes and carry chains still have
            // precise register effects. Only prune the save list
            // here, leaving their register assignments unchanged.
            bool fixedOp = (op.Opcode & 0xFFF8) is 0x4840 or 0x4880 or 0x48C0 or 0x49C0 or
                0x4200 or 0x4240 or 0x4280 or 0x4480 or 0x4080 or 0x5BC0 ||
                (op.Opcode & 0xF1F8) is 0x1000 or 0x3000 or 0xC0C0 or 0xC1C0 or
                    0xD100 or 0xD140 or 0xD180 or 0x9100 or 0x9140 or 0x9180;
            if (op.Kind != M68kInstructionKind.Normal ||
                !fixedRead && !read && !store && !multiply && !fixedOp && !IsPureRegisterWord(op.Opcode) ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            var effects = facts.Effects;
            if (effects.IsBarrier || (effects.UsesAddress & 128) != 0 || (effects.DefinesAddress & 128) != 0 ||
                effects.WritesMemory != (store ? M68kMemorySet.Indirect : M68kMemorySet.None) ||
                effects.ReadsMemory != (fixedRead ? M68kMemorySet.Known :
                    read ? M68kMemorySet.Indirect : M68kMemorySet.None)) return false;
            maskOnly |= read || store || multiply;
            fixedRegisters |= fixedOp;
            written |= effects.DefinesData | effects.DefinesAddress << 8;
        }
        if (n + 1 >= code.Count || n > i + 40 || code[n].Opcode != pop ||
            code[n].Length != push.Length || code[n].Offset + push.Length != code[n + 1].Offset ||
            lastTarget > code[n].Offset) return false;
        // Two separate saves may end with a second pop before RTS.
        if (code[n + 1].Opcode != 0x4E75 &&
            (!single || (code[n + 1].Opcode & 0xF1FF) != 0x201F ||
             n + 2 >= code.Count || code[n + 2].Opcode != 0x4E75)) return false;
        for (int j = i + 1; j <= n; j++)
            foreach (int pred in flow.PredecessorsOf(j))
                if (pred < i || pred >= n) return false;
        int saved = single ? 1 << (push.Opcode & 7) : code[n].ExtensionWord;
        int used = saved & written;
        int end = code[n + 1].Offset;
        if ((saved & 0x8303) != 0 || !single && Reverse(saved) != push.ExtensionWord ||
            HasNamedEntry(push.Offset, end) || _assembler.HasReturnAddressInRange(push.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(push.Offset, push.Offset + push.Length) ||
            !CanFoldAcrossUnreferencedIlLabels(code[n].Offset, end) ||
            (_addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer)).BlocksReplacement(push.Offset, end))
            return false;
        // Keep a MOVEM pair around a call in place. Only change the
        // mask after proving the callee never observes the caller's stack.
        if (maskOnly && (calls || used != 0))
        {
            if (used == 0 || used == saved) return false;
            _buffer.WriteWord(push.Offset + 2, Reverse(used));
            _buffer.WriteWord(code[n].Offset + 2, used);
            return true;
        }
        bool canChangeMove = flow.TryGetFacts(push.Offset, out var before) &&
            flow.TryGetFacts(code[n].Offset, out var after) &&
            ((before.LiveConditionsAfter | after.LiveConditionsAfter) & ~M68kConditionCodeSet.Extend) == 0 &&
            // Push and pop each save a word. The first aligned loop
            // can absorb one of them if no later alignment intervenes.
            (!_assembler.HasRequestedAlignmentInRange(push.Offset + 1, end) || !RisksLoopPadding(end, 2));
        if (single && !canChangeMove) return false;
        if (exits != 0 && (used != 0 || code[n + 1].Opcode != 0x4E75 ||
            _assembler.HasRequestedAlignmentInRange(push.Offset + 1, end) || RisksLoopPadding(end, 4 + 2 * exits)))
            return false;
        if (fixedRegisters && used == saved) return false;
        if (!fixedRegisters && single && exits == 0 && TryFoldSavedMask(code, i, n, flow)) return true;
        if (saved == used)
            return TryKeepSavedArgument(code, i, n, saved, flow) ||
                TryUseFreeLeafRegister(code, i, n, saved, flow) ||
                canChangeMove && (single || push.Length == 4 && saved != 0 && (saved & (saved - 1)) != 0) &&
                    TryUseLeafAddress(code, i, n, saved, flow) ||
                single && TryUseLeafBound(code, i, n, flow);
        if (used != 0 && (used & (used - 1)) == 0 && canChangeMove)
        {
            int reg = System.Numerics.BitOperations.TrailingZeroCount((uint)used);
            _buffer.WriteWord(code[n].Offset, (reg < 8 ? 0x201F : 0x205F) | (reg & 7) << 9);
            _buffer.WriteWord(push.Offset, 0x2F00 | reg);
            _buffer.RemoveBytes(code[n].Offset + 2, 2);
            _buffer.RemoveBytes(push.Offset + 2, 2);
        }
        else if (used != 0)
        {
            _buffer.WriteWord(push.Offset + 2, Reverse(used));
            _buffer.WriteWord(code[n].Offset + 2, used);
        }
        else
        {
            _buffer.RemoveBytes(code[n].Offset, push.Length);
            for (int j = exits - 1; j >= 0; j--) _buffer.RemoveBytes(code[earlier[j]].Offset, push.Length);
            _buffer.RemoveBytes(push.Offset, push.Length);
        }
        return true;

        static int Reverse(int bits)
        {
            int mask = 0;
            for (int j = 0; j < 16; j++) mask = (mask << 1) | ((bits >> j) & 1);
            return mask;
        }

        static bool IsPureRegisterWord(ushort op) =>
            (op & 0xF100) == 0x7000 ||
            (op & 0xF1F0) is 0x2000 or 0x2040 ||
            (op & 0xF1F8) is 0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB180 or 0xB080 or 0xC140 ||
            (op & 0xF1F8) is 0xC148 or 0xC188 ||
            (op & 0xF1F8) is 0xD088 or 0x9088 or 0xD1C0 or 0x91C0 or 0x91C8 || (op & 0xF1FF) == 0x307C ||
            (op & 0xF000) == 0xE000 && (op & 0xC0) != 0xC0 ||
            (op & 0xF0F8) is 0x5040 or 0x5080 or 0x5088 || (op & 0xFFF8) is 0x4A80 or 0x0800 or 0x0640;
    }
}
