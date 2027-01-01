/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A copy between two tests can be a leftover argument move.
    // The following CMP establishes all four flags that MOVE changed.
    private bool TryRemoveDeadGuardCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || i + 2 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2000 ||
            code[i - 1].Kind != M68kInstructionKind.ConditionalBranch ||
            code[i + 2].Kind != M68kInstructionKind.ConditionalBranch) return false;
        var move = code[i];
        var cmp = code[i + 1];
        if ((cmp.Opcode & 0xF1F8) is not (0xB080 or 0xB1C0) ||
            move.Offset + move.Length != cmp.Offset || !PlainOperand(move) || !PlainOperand(cmp) ||
            IsReferencedLabelAt(move.Offset) || _assembler.HasReturnAddressInRange(move.Offset, cmp.Offset) ||
            !CanFoldAcrossUnreferencedIlLabels(move.Offset, cmp.Offset, allowUnreferencedMarkers: true) ||
            !flow.TryGetFacts(move.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << (move.Opcode >> 9 & 7))) != 0 ||
            (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0 ||
            RisksLoopPadding(cmp.Offset, 2)) return false;
        _buffer.RemoveBytes(move.Offset, 2);
        return true;
    }

    // MOVEQ #floor,Dt / BRA test / CMP.L Dt,Dx / BLS done / SUBQ.L #step,Dx
    // can use the borrow from SUBQ when floor == step - 1. The input
    // must die on rejection and the hoisted threshold must be private.
    private bool TryFoldLoopStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if (i + 8 >= code.Count || (seed.Opcode & 0xF1F0) != 0x7000 ||
            (code[i + 1].Opcode & 0xFF00) != 0x6000) return false;
        int first = i + 2;
        bool staged = (code[first].Opcode & 0xF1F8) == 0x2008;
        int compare = staged ? first + 1 : first;
        var cmp = code[compare];
        var branch = code[compare + 1];
        int floor = seed.Opcode & 15, temp = seed.Opcode >> 9 & 7;
        bool address = staged || (cmp.Opcode & 0xF1F8) == 0xB1C0;
        int from = cmp.Opcode >> 9 & 7, kind = branch.Opcode & 0xFF00;
        int x = staged ? code[first].Opcode & 7 : from;
        int step = kind == 0x6300 ? floor + 1 : floor;
        if ((!address || staged) && temp == from || step is < 1 or > 8 || kind is not (0x6300 or 0x6500) ||
            address && x == 7 || staged && (code[first].Opcode >> 9 & 7) != from ||
            cmp.Opcode != ((address && !staged ? 0xB1C0 : 0xB080) | from << 9 | temp) ||
            branch.TargetOffset is not int exit ||
            !TryGetBranch(branch.Offset, out _) || !TryGetBranch(code[i + 1].Offset, out _))
            return false;
        int end = InstructionIndexAtOrAfter(code, exit);
        int input = address ? AddressSource() : i;
        if (input < 0 || end < compare + 6 || end > compare + 8 || end >= code.Count ||
            code[end].Offset != exit ||
            code[i + 1].TargetOffset != code[end - 2].Offset ||
            (code[end - 2].Opcode & 0xF1F8) != 0xB080 ||
            code[end - 1].TargetOffset != code[first].Offset ||
            (code[end - 1].Opcode & 0xFF00) != 0x6500 ||
            !TryGetBranch(code[end - 1].Offset, out var repeat) ||
            !HasSingleLoopEntry(code[input].Offset, exit, repeat, seed.Offset, code[end - 1].Offset) ||
            HasNamedEntry(code[input].Offset, exit) || !flow.TryGetFacts(exit, out var live) ||
            (live.LiveDataBefore & (1 << temp)) != 0 ||
            (!address || staged) && (live.LiveDataBefore & (1 << from)) != 0 ||
            address && (live.LiveAddressBefore & (1 << x)) != 0 ||
            live.LiveConditionsBefore != M68kConditionCodeSet.None) return false;

        int subtract = 0x5180 | (step & 7) << 9, at = -1;
        for (int j = i; j < end; j++)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || !op.IsDecoded ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (j < compare + 2 || j == end - 1) continue;
            if (op.Length != 2 || !PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                facts.Effects.ReadsMemory != M68kMemorySet.None ||
                facts.Effects.WritesMemory != M68kMemorySet.None ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) &
                    ((1 << temp) | (staged ? 1 << from : 0))) != 0) return false;
            if (address && op.Opcode != (subtract | 8 | x) &&
                ((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & (1 << x)) != 0) return false;
            if (at >= 0)
            {
                if (address && op.Opcode == (subtract | 8 | x)) return false;
                continue;
            }
            if (op.Opcode != (subtract | (address ? 8 : 0) | x))
            {
                if (!address && ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << x)) != 0)
                    return false;
                continue;
            }
            if (!facts.ConditionsAreDeadAfter) return false;
            at = op.Offset;
        }
        if (at < 0) return false;
        if (address) _buffer.WriteWord(code[input].Offset, 0x2000 | temp << 9 | (code[input].Opcode & 63));
        _buffer.WriteWord(code[first].Offset, subtract | (address ? temp : x));
        _buffer.WriteWord(branch.Offset, 0x6500 | (branch.Opcode & 255));
        _buffer.RemoveBytes(at, 2);
        if (staged) _buffer.RemoveBytes(cmp.Offset, 2);
        _buffer.RemoveBytes(seed.Offset, 2);
        return true;

        // SUBQ on An leaves the flags unchanged. Retarget a private
        // load to the threshold register, now free on both edges.
        int AddressSource()
        {
            for (int n = i - 1; n >= 0 && n >= i - 6; n--)
            {
                var op = code[n];
                if (!PlainOperand(op) || op.Offset + op.Length != code[n + 1].Offset ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return -1;
                if ((op.Opcode & 0xFFC0) == (0x2040 | x << 9) &&
                    ((op.Opcode >> 3 & 7) == 2 || (op.Opcode & 62) == 56))
                    return (f.LiveDataAfter & (1 << temp)) == 0 &&
                        (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0 ? n : -1;
                if (((f.Effects.UsesData | f.Effects.DefinesData) & (1 << temp)) != 0 ||
                    ((f.Effects.UsesAddress | f.Effects.DefinesAddress) & (1 << x)) != 0) return -1;
            }
            return -1;
        }
    }

    // CMP and SUBQ give the same branch decision. If the rejected
    // path discards the input, subtract the threshold once and adjust
    // the accepted path by only the difference between the constants.
    private bool TryShareGuardedStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 3 >= code.Count) return false;
        var first = code[i];
        int dest, amount, temp = -1;
        int j = i + 1;
        if ((first.Opcode & 0xFFF8) == 0x0C80 && first.Length == 6 &&
            first.ExtensionLong is >= 1 and <= 8 && PlainOperand(first))
        {
            dest = first.Opcode & 7;
            amount = (int)first.ExtensionLong;
        }
        else
        {
            temp = first.Opcode >> 9 & 7;
            amount = first.Opcode & 255;
            var compare = code[j++];
            dest = compare.Opcode >> 9 & 7;
            if ((first.Opcode & 0xF100) != 0x7000 || amount is < 1 or > 8 ||
                compare.Opcode != (0xB080 | dest << 9 | temp) || temp == dest ||
                !CanFoldOperands(first, compare)) return false;
        }
        var guard = code[j];
        int begin = first.Offset, next = guard.Offset + guard.Length;
        // A register Scc only consumes NZVC and replaces its low byte.
        // SUBQ supplies the same comparison and frees the mask register
        // when the original destination and the extra X write are dead.
        if ((guard.Opcode & 0xF0F8) == 0x50C0 && PlainOperand(guard) &&
            (guard.Opcode >> 8 & 15) > 1 && CanFoldOperands(code[j - 1], guard) &&
            flow.TryGetFacts(guard.Offset, out var set) &&
            (set.LiveConditionsAfter & M68kConditionCodeSet.Extend) == 0 &&
            BitsAreUnobserved(flow, code, j + 1, dest,
                (guard.Opcode & 7) == dest ? 0xFFFFFF00 : uint.MaxValue, generatedOnly: false) &&
            (temp < 0 || BitsAreUnobserved(flow, code, j + 1, temp,
                (guard.Opcode & 7) == temp ? 0xFFFFFF00 : uint.MaxValue, generatedOnly: false)) &&
            !RisksLoopPadding(next, guard.Offset - begin - 2) &&
            !_assembler.HasRequestedAlignmentInRange(begin + 1, next))
            return ReplaceRegisterSequence(begin, guard.Offset, [0x5180 | (amount & 7) << 9 | dest], null);

        if (guard.Kind != M68kInstructionKind.ConditionalBranch || (guard.Opcode >> 8) is < 0x62 or > 0x65 ||
            guard.TargetOffset is not int target || target <= next || !TryGetBranch(guard.Offset, out _) ||
            !guard.IsDecoded || HasInternalLabel(guard) || HasAddressFixup(guard) ||
            _assembler.TryGetInstructionEffects(guard.Offset, out _) ||
            code[j - 1].Offset + code[j - 1].Length != guard.Offset ||
            _assembler.HasReturnAddressInRange(begin + 1, next) ||
            !CanFoldAcrossUnreferencedIlLabels(begin, next)) return false;

        bool taken = (guard.Opcode & 0x100) == 0;
        int k = j + 1;
        if (taken)
        {
            while (k < code.Count && code[k].Offset < target && k - j <= 6) k++;
            if (k >= code.Count || code[k].Offset != target ||
                !HasUniqueBranchPredecessor(code, j, target)) return false;
        }
        var sub = code[k];
        if (!taken && sub.Offset != next || !PlainOperand(sub) ||
            !HasOnlyLocalEntries(sub, code, taken ? [j] : []) ||
            !flow.TryGetFacts(taken ? next : target, out var other) ||
            (other.LiveConditionsBefore & M68kConditionCodeSet.Extend) != 0 ||
            (other.LiveDataBefore & (1 << dest)) != 0 ||
            !flow.TryGetFacts(sub.Offset, out var output) ||
            temp >= 0 && ((other.LiveDataBefore | output.LiveDataAfter) & (1 << temp)) != 0)
            return false;

        int delta;
        if ((sub.Opcode & 0xF1FF) == (0x5180 | dest)) delta = amount - QuickCount(sub.Opcode);
        else if (temp >= 0 && sub.Opcode == (0x9080 | dest << 9 | temp)) delta = 0;
        else return false;
        int end = sub.Offset + 2;
        int saved = guard.Offset - begin - 2 + (delta == 0 ? 2 : 0);
        if (delta != 0 && !output.ConditionsAreDeadAfter ||
            _assembler.HasRequestedAlignmentInRange(begin + 1, end) || RisksLoopPadding(end, saved)) return false;

        if (delta == 0) _buffer.RemoveBytes(sub.Offset, 2);
        else _buffer.WriteWord(sub.Offset, (delta < 0 ? 0x5180 : 0x5080) | Math.Abs(delta) << 9 | dest);
        _buffer.WriteWord(begin, 0x5180 | (amount & 7) << 9 | dest);
        MoveLabelsToOffset(begin + 2, guard.Offset, begin);
        _buffer.RemoveBytes(begin + 2, guard.Offset - begin - 2);
        return true;
    }

    private static int ReverseComparisonCondition(int condition) => condition switch
    {
        2 => 5, 3 => 4, 4 => 3, 5 => 2, 6 or 7 => condition,
        12 => 15, 13 => 14, 14 => 13, 15 => 12, _ => -1
    };

    // Swapping CMP operands preserves X and Z. Rewrite one relational
    // consumer only when no other user observes the changed N, V or C.
    private bool TryReverseConsumer(M68kEmittedInstruction compare, M68kEmittedInstruction use,
        M68kInstructionDataflow flow, out int replacement) =>
        TryChangeCondition(compare, use, flow, ReverseComparisonCondition(use.Opcode >> 8 & 15),
            M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry,
            out replacement);

    private bool TryChangeCondition(M68kEmittedInstruction test, M68kEmittedInstruction use,
        M68kInstructionDataflow flow, int condition, M68kConditionCodeSet changed, out int replacement)
    {
        replacement = 0;
        if (condition < 0 || use.Offset != test.Offset + test.Length ||
            !use.IsDecoded || HasInternalLabel(use) || HasAddressFixup(use) ||
            _assembler.TryGetInstructionEffects(use.Offset, out _) ||
            !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & changed) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(test.Offset, use.Offset + use.Length) ||
            _assembler.HasReturnAddressInRange(test.Offset + 1, use.Offset + use.Length)) return false;
        if (use.Kind == M68kInstructionKind.ConditionalBranch)
        {
            if ((use.Opcode & 0xF000) != 0x6000 || !TryGetBranch(use.Offset, out _)) return false;
        }
        else if (use.Kind != M68kInstructionKind.Normal || (use.Opcode & 0xF0F8) != 0x50C0) return false;
        replacement = (use.Opcode & 0xF0FF) | condition << 8;
        return true;
    }

    // A removed guard can leave the comparison on an unreferenced
    // block boundary. Only cross it when the load is now the sole
    // predecessor and the comparison has no other entry.
    private bool CanFoldReadComparison(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int start, int end)
    {
        var load = code[i];
        var test = code[i + 1];
        return load.Offset + load.Length == test.Offset && PlainOperand(load) && PlainOperand(test) &&
            flow.PredecessorsOf(i + 1) is [var prior] && prior == i &&
            HasOnlyLocalEntries(test, code, [i]) &&
            !_assembler.HasReturnAddressInRange(start + 1, end) &&
            !_assembler.HasRequestedAlignmentInRange(start + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(start, end, allowUnreferencedMarkers: true);
    }

    // A compact literal may already have its own register. Moving
    // it ahead of an independent read leaves the same constant live.
    // Keep the memory operand in the comparison and reverse its test.
    private bool TryCompareLoadedConstant(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int size)
    {
        if (i + 3 >= code.Count || (code[i + 1].Opcode & 0xF100) != 0x7000) return false;
        var load = code[i];
        var literal = code[i + 1];
        var compare = code[i + 2];
        int reg = literal.Opcode >> 9 & 7;
        if (reg == temp || compare.Opcode != (0xB000 | temp << 9 | size << 6 | reg) ||
            !CanFoldOperands(load, literal) || !CanFoldOperands(literal, compare) ||
            !flow.TryGetFacts(compare.Offset, out var f) ||
            (f.LiveDataAfter & (1 << temp)) != 0 &&
            !BitsAreUnobserved(flow, code, i + 3, temp, uint.MaxValue, generatedOnly: false) ||
            !TryReverseConsumer(compare, code[i + 3], flow, out int reversed) ||
            !CanFoldAcrossUnreferencedIlLabels(load.Offset, code[i + 3].Offset) ||
            RisksLoopPadding(compare.Offset + 2, 2)) return false;

        // A brief index can use the literal register's old value.
        // Leave that register alone if it dies after the compare.
        if ((load.Opcode & 0x38) == 0x30 && (load.ExtensionWord >> 12) == reg)
        {
            if ((f.LiveDataAfter & (1 << reg)) != 0) return false;
            reg = temp;
        }
        _buffer.WriteWord(load.Offset, (literal.Opcode & 0xF1FF) | reg << 9);
        _buffer.WriteWord(load.Offset + 2, 0xB000 | reg << 9 | size << 6 | (load.Opcode & 63));
        if (load.Length == 4) _buffer.WriteWord(load.Offset + 4, load.ExtensionWord);
        if (load.Length == 6)
        {
            _buffer.WriteWord(load.Offset + 4, (int)(load.ExtensionLong >> 16));
            _buffer.WriteWord(load.Offset + 6, (ushort)load.ExtensionLong);
        }
        _buffer.WriteWord(code[i + 3].Offset, reversed);
        MoveLabelsToOffset(literal.Offset, compare.Offset + 2, load.Offset);
        _buffer.RemoveBytes(compare.Offset, 2);
        return true;
    }

    // Fold a materialized 0/1 into a guarded quick increment. For a
    // comparison of two loads, consume the second as the CMP source
    // and keep the first in the actual result register throughout.
    private bool TryFoldBooleanStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int set = code[i].Opcode, flag = set & 7, condition = set >> 8 & 15;
        if ((set & 0xF0F8) != 0x50C0 || condition < 2 || i + 3 >= code.Count) return false;
        int one = code[i + 1].Opcode, normalize = code[i + 2].Opcode;
        int boolean = one >> 9 & 7;
        if (one == (0x49C0 | flag) && normalize == (0x4480 | flag)) boolean = flag;
        else if (one != (0x7001 | boolean << 9) || boolean == flag ||
            normalize != (0xC000 | boolean << 9 | flag)) return false;

        if (condition == 5 && i > 0 && TryReturnCarry(code, i, flag, boolean, flow)) return true;

        if (i + 4 >= code.Count) return false;
        var sum = code[i + 3];
        int result = sum.Opcode >> 9 & 7, other = sum.Opcode & 7;
        bool direct = other == boolean;
        if (result == other || (sum.Opcode & 0xF1F8) != 0xD080 && (!direct || (sum.Opcode & 0xF1F8) != 0x9080) ||
            !direct && result != boolean || (direct ? result : other) == flag ||
            !flow.TryGetFacts(sum.Offset, out var output) || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            (output.LiveDataAfter & ((1 << flag) | (1 << other)) & ~(1 << result)) != 0) return false;

        int start = i, branch = code[i].Offset, end = sum.Offset + 2;
        if (!direct)
        {
            if (i < 2) return false;
            var compare = code[i - 1];
            if ((compare.Opcode & 0xFFC0) != (0xB080 | other << 9)) return false;
            bool separate = (compare.Opcode & 63) == result;
            start = i - (separate ? 3 : 2);
            if (start < 0 || (code[start].Opcode & 0xFFC0) != (0x2000 | other << 9)) return false;
            var operand = code[start + 1];
            if (separate && (operand.Opcode & 0xFFC0) != (0x2000 | result << 9) ||
                (operand.Opcode & 63) is < 16 or > 57 ||
                !flow.TryGetFacts(operand.Offset, out var source) || source.Effects.IsBarrier ||
                (operand.Opcode & 0x38) == 0x30 && ((operand.ExtensionWord & 0x8000) == 0 &&
                    (operand.ExtensionWord >> 12 == result || operand.ExtensionWord >> 12 == other)) ||
                (source.Effects.UsesAddress & 128) != 0) return false;
            branch = operand.Offset + operand.Length;
        }

        string label = $"generated:step-exit:{branch:X}";
        if (_buffer.Labels.ContainsKey(label) || RisksLoopPadding(end, end - branch - 4) ||
            _assembler.HasRequestedAlignmentInRange(code[start].Offset + 1, end)) return false;
        for (int n = start; n < i + 3; n++)
            if (!CanFoldOperands(code[n], code[n + 1])) return false;
        if (!direct)
        {
            var load = code[start];
            var source = code[start + 1];
            _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | result << 9);
            _buffer.WriteWord(source.Offset, 0xB080 | result << 9 | (source.Opcode & 63));
        }
        MoveLabelsToOffset(branch + 2, end, branch);
        _buffer.WriteWord(branch, 0x6002 | (condition ^ 1) << 8);
        _buffer.WriteWord(branch + 2, (sum.Opcode >> 12 == 13 ? 0x5280 : 0x5380) | result);
        _buffer.RemoveBytes(branch + 4, end - branch - 4);
        _assembler.AddGeneratedBranchLabel(label, branch + 4);
        _buffer.Branches.Add(new BranchFixup(branch, label, CanRelaxToShort: false));
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        return true;
    }

    private bool TryReverseMemoryComparison(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int size)
    {
        var load = code[i];
        var compare = code[i + 1];
        int other = compare.Opcode & 7;
        if (i + 2 >= code.Count || other == temp ||
            compare.Opcode != (0xB000 | temp << 9 | size << 6 | other) ||
            !flow.TryGetFacts(compare.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 ||
            !TryReverseConsumer(compare, code[i + 2], flow, out int replacement) ||
            !CanFoldReadComparison(code, i, flow, load.Offset, code[i + 2].Offset + code[i + 2].Length)) return false;

        // Only the opcode changes at the read. Keep its displacement and
        // predecrement/postincrement, and the original branch fixup.
        _buffer.WriteWord(load.Offset, 0xB000 | other << 9 | size << 6 | (load.Opcode & 63));
        _buffer.WriteWord(code[i + 2].Offset, replacement);
        MoveLabelsToOffset(compare.Offset, code[i + 2].Offset, load.Offset);
        _buffer.RemoveBytes(compare.Offset, compare.Length);
        return true;
    }

    // CMP / Bcc / SUB can branch on the subtraction itself. NZVC agree on
    // both edges. Only the taken edge sees a new result and a changed X.
    private bool TryFuseGuardedSubtract(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var cmp = code[i];
        if (i + 2 >= code.Count || !IsPathCompare(cmp) || !PlainOperand(cmp)) return false;
        var jump = code[i + 1];
        var sub = code[i + 2];
        int end = sub.Offset + sub.Length;
        if (jump.Kind != M68kInstructionKind.ConditionalBranch || (jump.Opcode & 0xF000) != 0x6000 ||
            cmp.Offset + cmp.Length != jump.Offset || jump.Offset + jump.Length != sub.Offset ||
            !jump.IsDecoded || HasInternalLabel(jump) || HasAddressFixup(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            !TryGetBranch(jump.Offset, out _) || jump.TargetOffset is not int target || target <= end ||
            !PlainOperand(sub) || !flow.TryGetFacts(target, out var taken) ||
            (taken.LiveConditionsBefore & M68kConditionCodeSet.Extend) != 0) return false;

        bool registers = (cmp.Opcode & 0xF000) == 0xB000;
        int original = registers ? cmp.Opcode >> 9 & 7 : cmp.Opcode & 7;
        int dest = registers ? sub.Opcode >> 9 & 7 : sub.Opcode & 7;
        if ((taken.LiveDataBefore & (1 << dest)) != 0) return false;
        int size = cmp.Opcode & 0xC0;
        if (registers)
        {
            if (sub.Opcode != (0x9000 | dest << 9 | size | (cmp.Opcode & 7))) return false;
        }
        else
        {
            uint amount = size == 0x80 ? cmp.ExtensionLong : cmp.ExtensionWord;
            if (sub.Opcode == (0x0400 | size | dest))
            {
                if (sub.Length != cmp.Length ||
                    amount != (size == 0x80 ? sub.ExtensionLong : sub.ExtensionWord)) return false;
            }
            else if (amount is < 1 or > 8 ||
                sub.Opcode != (0x5100 | ((int)amount & 7) << 9 | size | dest)) return false;
        }

        // On the 68000 SUB.L and SUBI.L cost more than CMP.L and CMPI.L
        // on the taken path. SUBQ.L still beats the long immediate compare.
        if (_cpu == M68kCpuTarget.M68000 && size == 0x80 && (sub.Opcode & 0xF000) != 0x5000)
            return false;

        // Also allow an existing temporary initialized just before CMP.
        int begin = cmp.Offset;
        if (dest != original)
        {
            if (i == 0 || code[i - 1].Opcode != (0x2000 | dest << 9 | original) ||
                !CanFoldOperands(code[i - 1], cmp)) return false;
            begin = code[i - 1].Offset;
        }
        if (!CanFoldAcrossUnreferencedIlLabels(begin, end) ||
            _assembler.HasReturnAddressInRange(begin + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(begin + 1, end) ||
            RisksLoopPadding(end, cmp.Length)) return false;

        // Keep the branch fixup and any matching immediate in place.
        _buffer.WriteWord(cmp.Offset, sub.Opcode);
        MoveLabelsToOffset(sub.Offset, end, cmp.Offset);
        _buffer.RemoveBytes(sub.Offset, sub.Length);
        if (sub.Length < cmp.Length) _buffer.RemoveBytes(cmp.Offset + sub.Length, cmp.Length - sub.Length);
        return true;
    }

    // A branch can use one relation and leave the same comparison available
    // for a different relation in a successor. Check every incoming path.
    private bool TryReuseComparisonFlags(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var test = code[i];
            bool registers = (test.Opcode & 0xF1F8) is 0xB000 or 0xB040 or 0xB080;
            if (!registers && (test.Opcode & 0xFFF8) is not (0x0C00 or 0x0C40 or 0x0C80)) continue;
            if (!test.IsDecoded || test.Kind != M68kInstructionKind.Normal ||
                HasInternalLabel(test) || HasAddressFixup(test) ||
                _assembler.TryGetInstructionEffects(test.Offset, out _) ||
                !dataflow.TryGetFacts(test.Offset, out var facts)) continue;
            var needed = facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend;
            if (needed == M68kConditionCodeSet.None) continue;
            int budget = 16;
            bool reverse = false, sawSwapped = false;
            if (!AvailableAt(i))
            {
                if (!sawSwapped || !TryReverseConsumer(test, code[i + 1], dataflow, out int replacement))
                    continue;
                // Require the same orientation along every edge. The new
                // predicate can also read Z where the original used only C.
                budget = 16;
                reverse = true;
                needed = M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend;
                if (!AvailableAt(i)) continue;
                _buffer.WriteWord(code[i + 1].Offset, replacement);
            }
            MoveLabelsToOffset(test.Offset, test.Offset + test.Length, test.Offset + test.Length);
            _buffer.RemoveBytes(test.Offset, test.Length);
            return true;

            // MOVE.x original,tmp / SUB.x rhs,tmp sets the same NZVC as
            // CMP.x rhs,original. CMP leaves X intact. Both inputs must
            // still be available, including along every incoming edge.
            bool MatchesDifference(int previous, M68kEmittedInstruction sub)
            {
                if (previous == 0 || (sub.Opcode & 0xC0) != (test.Opcode & 0xC0)) return false;
                int original = registers ? test.Opcode >> 9 & 7 : test.Opcode & 7;
                int temp = registers ? sub.Opcode >> 9 & 7 : sub.Opcode & 7;
                if (temp == original) return false;
                if (registers)
                {
                    if ((sub.Opcode & 0xF13F) != (0x9000 | (test.Opcode & 7)) ||
                        temp == (test.Opcode & 7)) return false;
                }
                else if ((sub.Opcode & 0xFF38) != 0x0400 || sub.Length != test.Length ||
                    (sub.Length == 6 ? sub.ExtensionLong != test.ExtensionLong :
                        sub.ExtensionWord != test.ExtensionWord)) return false;
                var copy = code[previous - 1];
                int move = (test.Opcode & 0xC0) switch { 0 => 0x1000, 64 => 0x3000, _ => 0x2000 };
                return copy.Opcode == (move | temp << 9 | original) &&
                    dataflow.PredecessorsOf(previous) is [var pred] && pred == previous - 1 &&
                    CanFoldOperands(copy, sub);
            }

            bool AvailableAt(int index)
            {
                var incoming = dataflow.PredecessorsOf(index);
                if (index == 0 || incoming.Count == 0) return false;
                foreach (int previous in incoming)
                {
                    if (--budget < 0 || previous >= index) return false;
                    var op = code[previous];
                    if (!op.IsDecoded || HasAddressFixup(op) || HasInternalLabel(op) ||
                        _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                    if (!reverse && op.Opcode == test.Opcode && op.Length == test.Length &&
                        (registers || (test.Length == 6 ? op.ExtensionLong == test.ExtensionLong :
                            op.ExtensionWord == test.ExtensionWord))) continue;
                    if (!reverse && MatchesDifference(previous, op)) continue;
                    if (registers &&
                        op.Opcode == ((test.Opcode & 0xF1F8) | (test.Opcode & 7) << 9 | (test.Opcode >> 9 & 7)))
                    {
                        if (reverse || needed == M68kConditionCodeSet.Zero) continue;
                        sawSwapped = true;
                        return false;
                    }
                    if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                    {
                        if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
                    }
                    else if (op.Kind != M68kInstructionKind.Normal) return false;
                    if (!dataflow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier ||
                        (prior.Effects.DefinesData & facts.Effects.UsesData) != 0 ||
                        (prior.Effects.WritesConditions & needed) != 0 || !AvailableAt(previous)) return false;
                }
                return HasOnlyLocalEntries(code[index], code, incoming);
            }
        }
        return false;
    }

    // Test a sequence of mutually exclusive constants as differences.
    // On the unequal edge the register holds x - previous, so the next
    // subtraction only needs (current - previous). Only Z may escape.
    private bool TryFoldEqualityChain(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int value;
        if ((code[i].Opcode & 0xFFF8) == 0x0C80) value = code[i].Opcode & 7;
        else if ((code[i].Opcode & 0xF100) == 0x7000 && (code[i + 1].Opcode & 0xF1F8) == 0xB080)
            value = code[i + 1].Opcode >> 9 & 7;
        else return false;
        int mask = 1 << value;
        int previous = 0, count = 0, saved = 0;
        Span<(int At, int Bytes, int Word)> replacements = stackalloc (int, int, int)[16];
        for (int n = i; n + 2 < code.Count && count < replacements.Length;)
        {
            var load = code[n];
            int last = n, literal;
            int scratch = -1;
            if ((load.Opcode & 0xF100) == 0x7000)
            {
                scratch = load.Opcode >> 9 & 7;
                if (scratch == value || code[n + 1].Opcode != (0xB080 | value << 9 | scratch) ||
                    !CanRewriteRegisterWindow(code, n, n + 1, flow)) return false;
                last++;
                literal = unchecked((sbyte)load.Opcode);
            }
            else if (!PlainOperand(load)) return false;
            else if (load.Opcode == (0x0C80 | value)) literal = unchecked((int)load.ExtensionLong);
            else if (TryGetQuickReadModifyWriteArithmetic(load, out bool sub, out int amount, out int reg) &&
                reg == value) literal = sub ? amount : -amount;
            else return false;

            var cmp = code[last];
            var branch = code[last + 1];
            int delta = unchecked(previous - literal);
            if (delta is 0 or < -8 or > 8 || cmp.Offset + cmp.Length != branch.Offset ||
                (branch.Opcode & 0xFF00) is not (0x6600 or 0x6700) ||
                branch.Kind != M68kInstructionKind.ConditionalBranch || HasInternalLabel(branch) ||
                _assembler.TryGetInstructionEffects(branch.Offset, out _) || !TryGetBranch(branch.Offset, out _) ||
                branch.TargetOffset is not int at ||
                !TryGetInstructionIndex(code, at, out int target) ||
                flow.PredecessorsOf(last + 1) is not [var before] || before != last ||
                !HasOnlyLocalEntries(branch, code, flow.PredecessorsOf(last + 1)) ||
                !flow.TryGetFacts(cmp.Offset, out var facts) ||
                (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Zero) != 0 ||
                scratch >= 0 && (facts.LiveDataAfter & (1 << scratch)) != 0 ||
                !CanFoldAcrossUnreferencedIlLabels(load.Offset, branch.Offset)) return false;
            int bytes = branch.Offset - load.Offset;
            replacements[count++] = (load.Offset, bytes, EncodeQuickDataRegisterAdjustment(value, delta, false));
            saved += bytes - 2;
            if ((facts.LiveDataAfter & mask) == 0)
            {
                // A later method can have an aligned hot loop even if this
                // analysis range ends before it. Keep 020 layout parity.
                if (count < 2 || _cpu == M68kCpuTarget.M68020 && (saved & 2) != 0 ||
                    _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, branch.Offset)) return false;
                for (int k = count - 1; k >= 0; k--)
                {
                    var (offset, length, word) = replacements[k];
                    _buffer.WriteWord(offset, word);
                    if (length == 2) continue;
                    MoveLabelsToOffset(offset + 2, offset + length, offset);
                    _buffer.RemoveBytes(offset + 2, length - 2);
                }
                return true;
            }

            // Only a compare can pass the original x to another test.
            if (scratch < 0 && load.Opcode != (0x0C80 | value) || last + 2 >= code.Count ||
                code[last + 2].Offset != branch.Offset + branch.Length) return false;
            bool beq = (branch.Opcode & 0x100) != 0;
            int equal = beq ? target : last + 2;
            n = beq ? last + 2 : target;
            if (n <= last + 1 || !flow.TryGetFacts(code[equal].Offset, out var exit) ||
                (exit.LiveDataBefore & mask) != 0 || flow.PredecessorsOf(n) is not [var pred] ||
                pred != last + 1 || !HasOnlyLocalEntries(code[n], code, flow.PredecessorsOf(n))) return false;
            previous = literal;
        }
        return false;
    }

    private bool HasOnlyLocalEntries(M68kEmittedInstruction op,
        IReadOnlyList<M68kEmittedInstruction> code, IReadOnlyList<int> incoming,
        string? generatedMarker = null, bool afterRaise = false)
    {
        int at = op.Offset, end = at + op.Length;
        var entries = _addressEntryBoundaryIndex ??= CreateAddressEntryBoundaryIndex();
        // The runtime records the PC after a non-returning raise for stack walking.
        // That call has no fallthrough edge. The site itself stays in place.
        if (entries.BlocksReplacement(at - 1, end) || !afterRaise && _assembler.HasReturnAddressInRange(at, end))
            return false;
        if (!_buffer.Labels.HasOffset(at)) return true;
        // Named entries, indirect destinations and branches from outside this
        // analysis range can arrive with independent register and flag values.
        if (generatedMarker == null && !afterRaise)
        {
            var localEntries = entries.GetLocalEntries();
            return localEntries.Allows(at, code, incoming);
        }

        // Generated markers and unwind sites have caller-specific entry rules.
        bool Here(string name) => _buffer.Labels.TryGetValue(name, out int offset) && offset == at;
        foreach (var (name, offset) in _buffer.Labels)
            if (offset == at && !(afterRaise && name.StartsWith("generated:unwind_site:", StringComparison.Ordinal)) &&
                !(generatedMarker != null &&
                name.StartsWith(generatedMarker, StringComparison.Ordinal)) &&
                (!name.StartsWith("method:", StringComparison.Ordinal) ||
                !(name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal))))
                return false;
        return !_buffer.Branches.Any(b => Here(b.Target) && !incoming.Any(p => code[p].Offset == b.OpcodeOffset)) &&
            !_buffer.PcRelative.Any(p => Here(p.Target)) &&
            !_buffer.InstructionEffectOverrides.Values.Any(e => e.IndirectBranchTargets?.Any(Here) == true);
    }

    // Targets and source offsets are stable within an analysis round. Each query
    // still checks its own CFG predecessors, which can differ between analyses.
    internal sealed class LocalEntryIndex
    {
        private readonly HashSet<int> _independentEntries = new();
        private readonly Dictionary<int, List<int>> _branchSources = new();

        private readonly M68kAssemblyBuffer _buffer;
        private readonly (int Start, int End)? _bounds;
        private LocalEntryIndex? _wholeImage;

        internal LocalEntryIndex(M68kAssemblyBuffer buffer,
            (int Start, int End)? bounds = null, IReadOnlyDictionary<string, int>? scopeLabels = null)
        {
            _buffer = buffer;
            _bounds = bounds;
            var labels = scopeLabels ?? (bounds is { } range
                ? buffer.Labels.GetOffsetsInRange(range.Start, range.End) : buffer.Labels);
            foreach (var (name, offset) in labels)
            {
                if (!name.StartsWith("method:", StringComparison.Ordinal) ||
                    !(name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal)))
                    _independentEntries.Add(offset);
            }
            foreach (var reference in buffer.PcRelative) AddIndependentTarget(reference.Target);
            foreach (var effect in buffer.InstructionEffectOverrides.Values)
                if (effect.IndirectBranchTargets is { } targets)
                    foreach (var target in targets) AddIndependentTarget(target);

            foreach (var branch in buffer.Branches)
            {
                if (!labels.TryGetValue(branch.Target, out var offset)) continue;
                if (!_branchSources.TryGetValue(offset, out var sources))
                    _branchSources.Add(offset, sources = new List<int>());
                sources.Add(branch.OpcodeOffset);
            }

            void AddIndependentTarget(string target)
            {
                if (labels.TryGetValue(target, out var offset))
                    _independentEntries.Add(offset);
            }
        }

        internal bool Allows(int offset, IReadOnlyList<M68kEmittedInstruction> code, IReadOnlyList<int> incoming)
        {
            if (_bounds is { } range && (offset < range.Start || offset > range.End))
                return (_wholeImage ??= new LocalEntryIndex(_buffer)).Allows(offset, code, incoming);
            if (_independentEntries.Contains(offset)) return false;
            if (!_branchSources.TryGetValue(offset, out var sources)) return true;
            foreach (var source in sources)
            {
                var i = 0;
                while (i < incoming.Count && code[incoming[i]].Offset != source) i++;
                if (i == incoming.Count) return false;
            }
            return true;
        }
    }
}
