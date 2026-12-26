/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A shifted value and a test of its original low bit can share the
    // shift's carry. On the clear path C and V are zero and N/Z already
    // describe the result. EORI and ORI also leave the shifted bit in X.
    private bool TryFoldShiftedBitChoice(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2000 || i + 10 >= code.Count) return false;
        int value = copy.Opcode & 7, temp = copy.Opcode >> 9 & 7, mask = code[i + 2].Opcode >> 9 & 7;
        int shift = code[i + 1].Opcode & 0xFFF8;
        var test = code[i + 4];
        var join = code[i + 6];
        var result = code[i + 7];
        if (temp == value || mask == temp || mask == value ||
            shift is not (0xE288 or 0xE280) || (code[i + 1].Opcode & 7) != temp ||
            code[i + 2].Opcode != (0x7001 | mask << 9) ||
            code[i + 3].Opcode != (0xC080 | value << 9 | mask) ||
            (test.Opcode & 0xFF00) != 0x6600 || test.Kind != M68kInstructionKind.ConditionalBranch ||
            code[i + 5].Opcode != (0x7000 | mask << 9) ||
            result.Opcode != (0x2000 | value << 9 | temp) ||
            !flow.TryGetFacts(result.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp | 1 << mask)) != 0 ||
            !TryGetBranch(test.Offset, out var branch) || !branch.CanRelaxToShort ||
            test.TargetOffset is not int target || !TryGetInstructionIndex(code, target, out int other) ||
            other <= i + 8 || other + 1 >= code.Count) return false;

        int op = join.Opcode == (0xB180 | mask << 9 | temp) ? 0x0A80 :
            join.Opcode == (0x8080 | temp << 9 | mask) ? 0x0080 : -1;
        var literal = code[other];
        var jump = code[other + 1];
        if (op < 0 || literal.Opcode != (0x203C | mask << 9) || literal.Length != 6 ||
            (jump.Opcode & 0xFF00) != 0x6000 || jump.Kind != M68kInstructionKind.UnconditionalBranch ||
            jump.TargetOffset != join.Offset || !TryGetBranch(jump.Offset, out var back) ||
            code[other - 1].Kind is not (M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch) ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, copy.Offset + 2)) return false;

        // Only the two known edges may enter the join. Check the displaced
        // arm as well as the fallthrough for labels, fixups and overrides.
        int start = copy.Offset, end = result.Offset + 2, limit = jump.Offset + jump.Length;
        int saved = end - start - 10;
        if (_assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(target, limit) ||
            (saved & 2) != 0 && _assembler.HasRequestedAlignmentInRange(end, target) ||
            RisksLoopPadding(limit, saved + limit - target) ||
            code[i + 8].Offset != end || !PlainOperand(copy) ||
            !Local(other, i + 4) || !Local(other + 1, other)) return false;
        for (int n = i + 1; n <= i + 7; n++)
            if (!Local(n, n - 1, n == i + 6 ? other + 1 : -1)) return false;

        _buffer.Branches.Remove(back);
        _buffer.Branches.Remove(branch);
        MoveLabelsToOffset(target, limit, limit);
        _buffer.RemoveBytes(target, limit - target);
        MoveLabelsToOffset(start + 2, end, start);
        // The only explicit edge to the old join was the removed BRA.
        // Reuse its local label for the clear path.
        _buffer.Labels[back.Target] = end;
        _buffer.WriteWord(start, shift | value);
        // The only skipped instruction is the six-byte immediate.
        _buffer.WriteWord(start + 2, 0x6406); // BCC.S
        _buffer.Branches.Add(new BranchFixup(start + 2, back.Target));
        _buffer.WriteWord(start + 4, op | value);
        _buffer.WriteWord(start + 6, (int)(literal.ExtensionLong >> 16));
        _buffer.WriteWord(start + 8, (ushort)literal.ExtensionLong);
        _buffer.RemoveBytes(start + 10, saved);
        return true;

        bool Local(int n, int from, int second = -1)
        {
            var ins = code[n];
            var incoming = flow.PredecessorsOf(n);
            return ins.IsDecoded && code[n - 1].Offset + code[n - 1].Length == ins.Offset &&
                !HasInternalLabel(ins) && !HasAddressFixup(ins) && !_assembler.TryGetInstructionEffects(ins.Offset, out _) &&
                incoming.Count == (second < 0 ? 1 : 2) && incoming.Contains(from) &&
                (second < 0 || incoming.Contains(second)) && HasOnlyLocalEntries(ins, code, incoming);
        }
    }

    // Replace a dying register copy and BRA to a single ALU operation
    // followed by RTS. The second return fits in the branch's two bytes.
    // Keep the original operation and return for every other predecessor.
    private bool TryFoldReturnOperand(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        var jump = code[i + 1];
        if ((copy.Opcode & 0xF1F8) != 0x2000 || copy.Length != 2 || !PlainOperand(copy) ||
            jump.Offset != copy.Offset + 2 || (jump.Opcode & 0xFF00) != 0x6000 ||
            jump.Kind != M68kInstructionKind.UnconditionalBranch || jump.TargetOffset is not int target ||
            target >= copy.Offset || !TryGetBranch(jump.Offset, out var branch) ||
            HasInternalLabel(jump) || HasAddressFixup(jump) || _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            !TryGetInstructionIndex(code, target, out int body) || body + 1 >= i) return false;
        var op = code[body];
        var ret = code[body + 1];
        int kind = op.Opcode & 0xF1F8, end = jump.Offset + jump.Length;
        var (source, temp) = LongOperands(copy.Opcode);
        var (input, dest) = LongOperands(op.Opcode);
        if (source == temp || input != temp || dest == temp ||
            kind is not (0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB180 or 0x2000) ||
            !PlainOperand(op) || op.Length != 2 || ret.Opcode != 0x4E75 || ret.Offset != target + 2 ||
            !ret.IsDecoded || HasInternalLabel(ret) || HasAddressFixup(ret) ||
            !flow.TryGetFacts(op.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, end) ||
            _assembler.HasReturnAddressInRange(copy.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, end) ||
            !TryFollowPlainBranches(jump, code, ControlFlowMethodEnds(), [], out var entry) ||
            entry.Offset != target) return false;

        int fields = kind == 0xB180 ? source << 9 | dest : dest << 9 | source;
        _buffer.WriteWord(copy.Offset, kind | fields);
        _buffer.Branches.Remove(branch);
        _buffer.WriteWord(jump.Offset, 0x4E75);
        if (_assembler.TryGetInstructionEffects(ret.Offset, out var effects))
            _assembler.SetInstructionEffects(jump.Offset, effects);
        if (jump.Length > 2) _buffer.RemoveBytes(jump.Offset + 2, jump.Length - 2);
        return true;
    }

    // A forward BRA skips the other arm. Redirect it to that arm's
    // identical suffix and delete the copy immediately before the BRA.
    // The branch preserves flags and neither path gains an instruction.
    private bool TryMergeBranchSuffix(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        var jump = code[i];
        if (i == 0 || (jump.Opcode & 0xFF00) != 0x6000 ||
            jump.Kind != M68kInstructionKind.UnconditionalBranch || !jump.IsDecoded ||
            jump.TargetOffset is not int target || target <= jump.Offset + jump.Length ||
            !TryGetBranch(jump.Offset, out var branch) || HasInternalLabel(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            !TryGetInstructionIndex(code, target, out int join) || join <= i + 2 ||
            code[i - 1].Offset + 2 != jump.Offset || code[join - 1].Offset + 2 != target)
            return false;

        int count = 0;
        while (count < 8 && count < i && join - count > i + 2)
        {
            var left = code[i - 1 - count];
            var right = code[join - 1 - count];
            int op = left.Opcode;
            if (op != right.Opcode || left.Length != 2 || right.Length != 2 ||
                left.Offset + 2 != code[i - count].Offset || right.Offset + 2 != code[join - count].Offset ||
                !PlainOperand(left) || !PlainOperand(right) ||
                ((op & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0x2000) &&
                 (op & 0xF0F8) is not (0x5080 or 0xE088) &&
                 (op & 0xFFF8) is not (0x4480 or 0x4680 or 0x4880 or 0x48C0))) break;
            count++;
        }
        if (count == 0) return false;
        int saved = count * 2, start = jump.Offset - saved, shared = target - saved;
        if (!CanFoldAcrossUnreferencedIlLabels(start - 1, jump.Offset + jump.Length) ||
            _assembler.HasReturnAddressInRange(start, jump.Offset + jump.Length) ||
            _assembler.HasRequestedAlignmentInRange(start, target) || RisksLoopPadding(target, saved) ||
            !CanReachControlFlowTarget(jump.Offset, shared)) return false;

        string label = $"generated:common-suffix:{shared:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        _assembler.AddGeneratedBranchLabel(label, shared);
        _buffer.Branches[_buffer.Branches.IndexOf(branch)] = branch with { Target = label };
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        MoveLabelsToOffset(start, jump.Offset, jump.Offset);
        _buffer.RemoveBytes(start, saved);
        return true;
    }

    // Bcc over BRA becomes the inverse condition with the BRA target.
    // Require a short final displacement: widening the conditional can
    // penalize the new fall-through path. Before an aligned header plan
    // two such reductions together, counting both pairs at linked widths.
    private bool TryFoldBranchFallthrough(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (code[i].Kind != M68kInstructionKind.ConditionalBranch || !Candidate(i)) return false;
        int end = code[i + 2].Offset;
        if (_assembler.HasRequestedAlignmentInRange(end, _assembler.GetAnalysisRange().End))
        {
            int partner = -1;
            for (int j = i + 2; j <= i + 16 && j + 2 < code.Count; j++)
            {
                if (_assembler.HasRequestedAlignmentInRange(end, code[j].Offset + 1)) break;
                if (Candidate(j)) { partner = j; break; }
            }
            if (partner < 0) return false;
            Apply(partner);
        }
        Apply(i);
        return true;

        bool Candidate(int at)
        {
            if (at + 2 >= code.Count) return false;
            var test = code[at];
            var skip = code[at + 1];
            int after = code[at + 2].Offset;
            return test.Kind == M68kInstructionKind.ConditionalBranch &&
                (test.Opcode & 0xF000) == 0x6000 && (test.Opcode & 0x0E00) != 0 &&
                skip.Kind == M68kInstructionKind.UnconditionalBranch && (skip.Opcode & 0xFF00) == 0x6000 &&
                test.IsDecoded && skip.IsDecoded && test.Length is 2 or 4 && skip.Length is 2 or 4 &&
                test.Offset + test.Length == skip.Offset && skip.Offset + skip.Length == after &&
                test.TargetOffset == after && skip.TargetOffset is int target &&
                target - after is >= 2 and <= 126 && TryGetInstructionIndex(code, target, out _) &&
                TryGetBranch(test.Offset, out var first) && first.CanRelaxToShort && !first.PreferFastFallthrough &&
                TryGetBranch(skip.Offset, out var second) && second.CanRelaxToShort &&
                !HasInternalLabel(test) && !HasInternalLabel(skip) &&
                !_assembler.TryGetInstructionEffects(test.Offset, out _) &&
                !_assembler.TryGetInstructionEffects(skip.Offset, out _) &&
                !_assembler.HasRequestedAlignmentInRange(test.Offset + 1, target + 1) &&
                !_assembler.HasReturnAddressInRange(test.Offset + 1, after) &&
                CanFoldAcrossUnreferencedIlLabels(test.Offset, after);
        }

        void Apply(int at)
        {
            var test = code[at];
            var skip = code[at + 1];
            TryGetBranch(test.Offset, out var first);
            TryGetBranch(skip.Offset, out var second);
            _buffer.Branches[_buffer.Branches.IndexOf(first)] = first with { Target = second.Target };
            _buffer.Branches.Remove(second);
            _buffer.WriteWord(test.Offset, test.Opcode ^ 0x0100);
            MoveLabelsToOffset(skip.Offset, skip.Offset + skip.Length, test.Offset);
            _buffer.RemoveBytes(skip.Offset, skip.Length);
        }
    }

    // When the predicate still needs the old destination, a commutative
    // operation can overwrite its other input instead. Rename just the
    // reads reached from the two copies, including a shared exit suffix.
    private bool TryCommuteHoist(IReadOnlyList<M68kEmittedInstruction> code, M68kInstructionDataflow flow,
        int left, int right, int tested, ref int opcode)
    {
        if ((opcode & 0xF1F8) is not (0xD080 or 0x8080 or 0xC080 or 0xB180)) return false;
        var (source, dest) = LongOperands(opcode);
        if (source > 1 || source == dest || (tested & (1 << source)) != 0) return false;
        HashSet<int> region = [left, right];
        List<(int At, int Word, int Extension)> changes = [];
        if (!Follow(left) || !Follow(right) || changes.Count == 0) return false;
        foreach (int n in region)
        {
            if (n == left || n == right) continue;
            var incoming = flow.PredecessorsOf(n);
            if (!HasOnlyLocalEntries(code[n], code, incoming) || incoming.Any(p => !region.Contains(p)))
                return false;
        }
        foreach (var (n, word, extension) in changes) ApplyDataExchange(code[n], (word, extension));
        int swap = source ^ dest;
        opcode ^= swap | (swap << 9);
        return true;

        bool Follow(int n)
        {
            while (true)
            {
                var prior = code[n];
                if (!flow.TryGetFacts(prior.Offset, out var output) ||
                    (output.LiveDataAfter & (1 << source)) != 0) return false;
                if ((output.LiveDataAfter & (1 << dest)) == 0) return true;
                if (prior.Kind == M68kInstructionKind.UnconditionalBranch)
                {
                    if ((prior.Opcode & 0xFF00) != 0x6000 || !TryGetBranch(prior.Offset, out _) ||
                        prior.TargetOffset is not int target || !TryGetInstructionIndex(code, target, out n))
                        return false;
                }
                else if (++n >= code.Count || code[n].Offset != prior.Offset + prior.Length) return false;
                if (n <= left || n == right || n > right + 12 || region.Count >= 16) return false;
                if (!region.Add(n)) return true;
                var op = code[n];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                if (op.Kind == M68kInstructionKind.UnconditionalBranch) continue;
                if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var use) || use.Effects.IsBarrier ||
                    (use.Effects.DefinesData & ((1 << source) | (1 << dest))) != 0 ||
                    (use.Effects.UsesData & (1 << source)) != 0) return false;
                if ((use.Effects.UsesData & (1 << dest)) == 0) continue;
                if (!TryExchangeDataFields(op, dest, out int word, out int extension, source)) return false;
                changes.Add((n, word, extension));
            }
        }
    }

    // Move one identical, non-trapping register operation from both
    // successors to just before a register test. Revisit on the next
    // round if the successors still have a common prefix.
    private bool TryHoistBranchOperation(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var jump = code[i + 1];
        if (jump.Kind != M68kInstructionKind.ConditionalBranch || (jump.Opcode & 0xF000) != 0x6000 ||
            jump.TargetOffset is not int target || i + 3 >= code.Count ||
            !TryGetBranch(jump.Offset, out var branch)) return false;
        var test = code[i];
        var left = code[i + 2];
        bool bit = (test.Opcode & 0xFFF8) == 0x0800 && test.Length == 4 &&
            (jump.Opcode & 0xFF00) is 0x6600 or 0x6700;
        if (!bit && (test.Opcode & 0xFF38) != 0x4A00 && (test.Opcode & 0xF138) != 0xB000 ||
            (test.Opcode & 0xC0) == 0xC0 || !PlainOperand(test) ||
            !jump.IsDecoded || HasInternalLabel(jump) || HasAddressFixup(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            test.Offset + test.Length != jump.Offset || jump.Offset + jump.Length != left.Offset ||
            target <= left.Offset || !TryGetInstructionIndex(code, target, out int other) ||
            other + 1 >= code.Count) return false;

        var right = code[other];
        int op = left.Opcode;
        if (op != right.Opcode || left.Length != 2 || right.Length != 2 ||
            !PlainOperand(left) || !PlainOperand(right) ||
            ((op & 0xF0F8) != 0x5080 && (op & 0xF1F8) is not
                (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0x2000) &&
             (op & 0xFFF8) is not (0x4480 or 0x4680))) return false;

        int end = right.Offset + 2;
        if (!flow.TryGetFacts(test.Offset, out var predicate) ||
            !flow.TryGetFacts(left.Offset, out var a) || !flow.TryGetFacts(right.Offset, out var b))
            return false;
        bool commute = (predicate.Effects.UsesData & a.Effects.DefinesData) != 0;
        // TST and CMP overwrite NZVC, BTST only overwrites Z.
        if (((a.LiveConditionsAfter | b.LiveConditionsAfter) & predicate.Effects.WritesConditions) != 0 ||
            flow.PredecessorsOf(i + 2) is not [var l] || l != i + 1 ||
            flow.PredecessorsOf(other) is not [var r] || r != i + 1 ||
            !HasOnlyLocalEntries(right, code, flow.PredecessorsOf(other)) ||
            !HasSingleLoopEntry(test.Offset, commute ? left.Offset + 2 : end, branch, jump.Offset, jump.Offset) ||
            _assembler.HasRequestedAlignmentInRange(test.Offset + 1, end) || RisksLoopPadding(end, 2) ||
            commute && !TryCommuteHoist(code, flow, i + 2, other, predicate.Effects.UsesData, ref op))
            return false;

        MoveLabelsToOffset(right.Offset, end, end);
        _buffer.RemoveBytes(right.Offset, 2);
        MoveLabelsToOffset(left.Offset, left.Offset + 2, left.Offset + 2);
        _buffer.RemoveBytes(left.Offset, 2);
        _buffer.InsertBytes(test.Offset, 2);
        _buffer.WriteWord(test.Offset, op);
        return true;
    }
}
