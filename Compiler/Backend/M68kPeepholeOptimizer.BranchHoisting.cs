/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A branch around a register operation is unnecessary when the
    // tested source would be zero on the skipped path. Check the flags
    // at the join, since the instruction now executes on both paths.
    private bool TryRemoveZeroSkip(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var guard = code[i];
        var op = code[i + 1];
        if ((guard.Opcode & 0xFF00) != 0x6700 || guard.TargetOffset != op.Offset + 2 ||
            guard.Offset + guard.Length != op.Offset || op.Length != 2 || !PlainOperand(op) ||
            !TryTestedRegister(code, i, flow, out int tested) || !TryGetBranch(guard.Offset, out var jump))
            return false;
        int source = (op.Opcode & 0xF1F8) switch
        {
            0x8080 or 0x9080 or 0xD080 => op.Opcode & 7,
            0xB180 => op.Opcode >> 9 & 7,
            _ => -1
        };
        if (source != tested || !flow.TryGetFacts(op.Offset, out var output) ||
            (output.LiveConditionsAfter & output.Effects.WritesConditions) != 0 ||
            flow.PredecessorsOf(i + 1) is not [var pred] || pred != i ||
            !HasOnlyLocalEntries(op, code, [i]) || _assembler.HasReturnAddressInRange(guard.Offset, op.Offset + 2) ||
            _assembler.HasRequestedAlignmentInRange(guard.Offset, op.Offset + 2) ||
            RisksLoopPadding(op.Offset, guard.Length)) return false;
        _buffer.Branches.Remove(jump);
        MoveLabelsToOffset(guard.Offset, op.Offset, op.Offset);
        _buffer.RemoveBytes(guard.Offset, guard.Length);
        return true;
    }

    // One arm copies the other operand when the result register is
    // zero. ADD, OR and EOR give that same value for both exits.
    private bool TryMergeZeroReturns(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var guard = code[i];
        int cc = guard.Opcode & 0xFF00;
        if (cc is not (0x6600 or 0x6700) || i + 4 >= code.Count ||
            guard.TargetOffset is not int target || !TryGetInstructionIndex(code, target, out int alt) ||
            alt != i + 3 && alt != i + 4 || !TryTestedRegister(code, i, flow, out int result) ||
            !TryGetBranch(guard.Offset, out var jump)) return false;
        var first = code[i + 1];
        var second = code[alt];
        var copy = cc == 0x6700 ? second : first;
        var use = cc == 0x6700 ? first : second;
        int source = copy.Opcode & 7;
        if (!PlainOperand(copy) || !PlainOperand(use) || source == result ||
            copy.Opcode != (0x2000 | result << 9 | source) ||
            use.Opcode != (0x8080 | result << 9 | source) && use.Opcode != (0xB180 | source << 9 | result) &&
            (use.Opcode != (0xD080 | result << 9 | source) || !flow.TryGetFacts(copy.Offset, out var output) ||
                (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0)) return false;

        int last = alt + (alt - i - 2);
        if (last >= code.Count) return false;
        var left = code[alt - 1];
        var right = code[last];
        if (left.Opcode != 0x4E75 || right.Opcode != 0x4E75 ||
            left.Kind != M68kInstructionKind.Return || right.Kind != M68kInstructionKind.Return ||
            _assembler.TryGetInstructionEffects(left.Offset, out var leftExit) !=
                _assembler.TryGetInstructionEffects(right.Offset, out var rightExit) || leftExit != rightExit ||
            _assembler.HasRequestedAlignmentInRange(guard.Offset, right.Offset + 2) ||
            _assembler.HasReturnAddressInRange(guard.Offset, right.Offset + 2) ||
            RisksLoopPadding(second.Offset, second.Offset - guard.Offset)) return false;
        if (alt == i + 4)
        {
            // The common suffix can release a small local frame.
            var release = code[i + 2];
            if ((release.Opcode & 0xF1FF) != 0x508F || release.Opcode != code[alt + 1].Opcode ||
                !PlainOperand(release) || !PlainOperand(code[alt + 1])) return false;
        }
        for (int n = i + 1; n <= last; n++)
        {
            var op = code[n];
            if (op.Offset != code[n - 1].Offset + code[n - 1].Length || !op.IsDecoded ||
                op.Length != 2 || HasInternalLabel(op) || HasAddressFixup(op) ||
                flow.PredecessorsOf(n) is not [var from] || from != (n == alt ? i : n - 1) ||
                !HasOnlyLocalEntries(op, code, [from])) return false;
        }
        _buffer.Branches.Remove(jump);
        _buffer.WriteWord(second.Offset, use.Opcode);
        MoveLabelsToOffset(guard.Offset, second.Offset, second.Offset);
        _buffer.RemoveBytes(guard.Offset, second.Offset - guard.Offset);
        return true;
    }

    // When the taken arm follows RTS, invert the guard and share
    // the final RTS. Restrict this to cores where both branch paths
    // have the same modeled cost and to short, single-entry arms.
    private bool TryShareGuardedReturn(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
            i + 3 >= code.Count || code[i].Kind != M68kInstructionKind.ConditionalBranch ||
            code[i + 1].Opcode != 0x4E75) return false;
        var guard = code[i];
        var first = code[i + 1];
        if (guard.TargetOffset != first.Offset + 2 || !guard.IsDecoded ||
            guard.Offset + guard.Length != first.Offset || (guard.Opcode >> 8 & 15) < 2 ||
            (guard.Opcode & 0xF000) != 0x6000 || !TryGetBranch(guard.Offset, out var jump) ||
            HasInternalLabel(guard) || _assembler.TryGetInstructionEffects(guard.Offset, out _)) return false;
        for (int n = i + 1; n < code.Count && n <= i + 5; n++)
        {
            var op = code[n];
            if (op.Offset != code[n - 1].Offset + code[n - 1].Length ||
                !op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                flow.PredecessorsOf(n) is not [var from] || from != (n == i + 2 ? i : n - 1) ||
                !HasOnlyLocalEntries(op, code, [from])) return false;
            if (n == i + 1) continue;
            if (op.Opcode != 0x4E75)
            {
                if (!PlainOperand(op)) return false;
                continue;
            }
            if (n == i + 2 || op.Kind != M68kInstructionKind.Return ||
                _assembler.TryGetInstructionEffects(first.Offset, out var left) !=
                    _assembler.TryGetInstructionEffects(op.Offset, out var right) || left != right ||
                _assembler.HasRequestedAlignmentInRange(first.Offset, op.Offset + 2)) return false;
            string label = $"generated:shared-rts:{guard.Offset:X}";
            if (_buffer.Labels.ContainsKey(label)) return false;
            _assembler.AddGeneratedBranchLabel(label, op.Offset);
            _referencedLabelNames.Add(label);
            _unrelocatableLabelNames.Add(label);
            _buffer.Branches[_buffer.Branches.IndexOf(jump)] = jump with { Target = label };
            _buffer.WriteWord(guard.Offset, guard.Opcode ^ 0x0100);
            MoveLabelsToOffset(first.Offset, first.Offset + 2, op.Offset);
            _buffer.RemoveBytes(first.Offset, 2);
            return true;
        }
        return false;
    }

    // After two independent loads a short conditional can select
    // a quick step, one of two increments, a masked shift or the
    // width of a copy. Preserve the width and order of both reads.
    private bool TryFoldLoadedChoice(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 6 >= code.Count || (code[i].Opcode & 0xF1C0) != 0x2000) return false;
        var load = code[i];
        bool reads = code[i + 1].Kind == M68kInstructionKind.ConditionalBranch;
        int decision = i + (reads ? 1 : 2);
        var test = code[decision - 1];
        if ((test.Opcode & 0xF1C0) != 0x2000) return false;
        var guard = code[decision];
        var left = code[decision + 1];
        int value = load.Opcode >> 9 & 7, result = (reads ? left : test).Opcode >> 9 & 7;
        bool masked = !reads && left.Opcode == (0x0280 | value);
        bool optional = !reads && (left.Opcode & 0xF0FF) == (0x5080 | value);
        int j = decision + (masked ? 3 : 2);
        bool narrow = !reads && left.Opcode == (0x7000 | result << 9) &&
            code[i + 4].Opcode == (0x3000 | result << 9 | value);
        int common = narrow ? decision + 1 : j;
        int tail = j + (optional ? 2 : 3);
        if (value == result || tail >= code.Count ||
            (load.Opcode & 63) is < 16 or > 57 || (test.Opcode & 63) is < 16 or > 57 ||
            guard.Kind != M68kInstructionKind.ConditionalBranch ||
            (guard.Opcode >> 8 & 15) is not (6 or 7 or 10 or 11) ||
            !PlainOperand(load) || !PlainOperand(test) ||
            !flow.TryGetFacts(test.Offset, out var input) || input.Effects.IsBarrier ||
            (input.Effects.UsesData & ((1 << value) | (1 << result))) != 0 ||
            !TryGetBranch(guard.Offset, out _)) return false;

        var join = code[j];
        var ret = code[j + 1];
        var right = code[j + 2];
        var back = code[tail];
        int end = back.Offset + back.Length;
        if (guard.TargetOffset != right.Offset || ret.Opcode != 0x4E75 ||
            ret.Kind != M68kInstructionKind.Return ||
            back.Kind != M68kInstructionKind.UnconditionalBranch || back.TargetOffset != code[common].Offset ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !flow.TryGetFacts(ret.Offset, out var output) || (output.LiveDataBefore & (1 << value)) != 0 ||
            _assembler.HasReturnAddressInRange(load.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
            RisksLoopPadding(end, back.Length + (masked ? 8 : optional ? 2 : 0))) return false;
        for (int n = i + 1; n <= tail; n++)
        {
            var op = code[n];
            var incoming = flow.PredecessorsOf(n);
            int prior = n == j + 2 ? decision : n - 1;
            if (!op.IsDecoded || code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                n != j + 1 && _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                incoming.Count != (n == common ? 2 : 1) || !incoming.Contains(prior) ||
                n == common && !incoming.Contains(tail) || !HasOnlyLocalEntries(op, code, incoming))
                return false;
        }
        var shift = code[i + 4];
        if (narrow)
        {
            // Replace the mask and jump back to the word copy with
            // a byte copy. Keep both longword loads intact. A memory
            // TST can split a device read into separate word accesses.
            if (right.Opcode != (0x0280 | value) || right.ExtensionLong != 255 ||
                (output.LiveConditionsBefore & M68kConditionCodeSet.Negative) != 0) return false;
            _buffer.Branches.Remove(repeat);
            _buffer.WriteWord(right.Offset, left.Opcode);
            _buffer.WriteWord(right.Offset + 2, 0x1000 | result << 9 | value);
            _buffer.WriteWord(right.Offset + 4, 0x4E75);
            if (_assembler.TryGetInstructionEffects(ret.Offset, out var exit))
                _assembler.SetInstructionEffects(right.Offset + 4, exit);
            MoveLabelsToOffset(back.Offset, end, right.Offset + 4);
            _buffer.RemoveBytes(back.Offset, back.Length);
            return true;
        }
        int operation = join.Opcode & 0xF000;
        if (reads)
        {
            // MOVE.L sample,Dv / Bcc / MOVE.L operand,Dr / op.L Dv,Dr.
            // Read the sample into Dr. Both successors can combine their
            // own memory operand directly, including on the taken path.
            if (operation is not (0x8000 or 0xC000 or 0xD000) ||
                join.Opcode != (operation | 0x80 | result << 9 | value) ||
                !CanRead(left) || !CanRead(right)) return false;
        }
        else if (optional)
        {
            if (join.Opcode != (0x2000 | result << 9 | value) ||
                output.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        }
        else if (masked)
        {
            if (right.Opcode != left.Opcode || right.ExtensionLong != left.ExtensionLong ||
                (shift.Opcode & 0xF0FF) != (0xE088 | value) ||
                join.Opcode != (0x2000 | result << 9 | value) ||
                output.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        }
        else if (join.Opcode != (0xD080 | result << 9 | value) ||
            !SmallAdd(left) || !SmallAdd(right)) return false;

        _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | result << 9);
        if (!reads) _buffer.WriteWord(test.Offset, (test.Opcode & 0xF1FF) | value << 9);
        _buffer.Branches.Remove(repeat);
        if (optional)
        {
            // The alternate arm contains only a branch back to the
            // result copy. The conditional can now target RTS directly.
            _buffer.WriteWord(left.Offset, (left.Opcode & ~7) | result);
            MoveLabelsToOffset(back.Offset, end, ret.Offset);
            _buffer.RemoveBytes(back.Offset, back.Length);
        }
        else if (masked)
        {
            // Compute the common mask once, before the second load
            // supplies the condition. Both arms can share the return.
            _buffer.WriteWord(left.Offset, 0x0280 | result);
            _buffer.WriteWord(shift.Offset, (shift.Opcode & ~7) | result);
            MoveLabelsToOffset(right.Offset, end, ret.Offset);
            _buffer.RemoveBytes(right.Offset, end - right.Offset);
            _buffer.RotateCodeRanges(test.Offset, left.Offset, shift.Offset, Place, (_, at) => Place(at));
        }
        else
        {
            // Replace the backwards BRA with an identical return so
            // neither arm has to jump over the other.
            if (reads)
            {
                int condition = guard.Opcode >> 8 & 15;
                Combine(left, condition == 6);
                Combine(right, condition == 7);
            }
            else
            {
                _buffer.WriteWord(left.Offset, 0x5080 | (left.Opcode & 7) << 9 | result);
                _buffer.WriteWord(right.Offset, 0x5080 | (right.Opcode & 7) << 9 | result);
            }
            _buffer.WriteWord(back.Offset, 0x4E75);
            if (_assembler.TryGetInstructionEffects(ret.Offset, out var effects))
                _assembler.SetInstructionEffects(back.Offset, effects);
            if (back.Length == 4) _buffer.RemoveBytes(back.Offset + 2, 2);
        }
        MoveLabelsToOffset(join.Offset, ret.Offset, ret.Offset);
        _buffer.RemoveBytes(join.Offset, 2);
        return true;

        bool CanRead(M68kEmittedInstruction op) =>
            (op.Opcode & 0xFFC0) == (0x2000 | result << 9) && (op.Opcode & 63) is >= 16 and <= 57 &&
            PlainOperand(op) && flow.TryGetFacts(op.Offset, out var facts) && !facts.Effects.IsBarrier &&
            (facts.Effects.UsesData & (1 << value | 1 << result)) == 0;

        void Combine(M68kEmittedInstruction op, bool zero)
        {
            // MOVE.L already has the right result and NZVC on the
            // zero edge of OR or ADD. ADD can still be needed for X.
            if (zero && (operation == 0x8000 || operation == 0xD000 &&
                (output.LiveConditionsBefore & M68kConditionCodeSet.Extend) == 0)) return;
            _buffer.WriteWord(op.Offset, operation | 0x80 | result << 9 | (op.Opcode & 63));
        }

        bool SmallAdd(M68kEmittedInstruction op) =>
            (op.Opcode & 0xFF00) == (0x7000 | result << 9) && (op.Opcode & 255) is >= 1 and <= 8;

        int Place(int at) => at < test.Offset || at >= shift.Offset ? at :
            at == left.Offset ? shift.Offset : at < left.Offset ? at + left.Length : at - (left.Offset - test.Offset);
    }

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
    private bool TryMergeBranchSuffix(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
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
        int rename = -1;
        if (count == 0)
        {
            // Reuse the other arm's scratch for a private computation
            // ending in a common destination. Only change the left seed.
            if (i < 3 || join < i + 4 || !flow.TryGetFacts(target, out var after)) return false;
            int left = code[i - 1].Opcode, right = code[join - 1].Opcode;
            int from = left & 7, to = right & 7, dest = left >> 9 & 7;
            if ((left & 0xF1F8) is not (0x2000 or 0xD080 or 0x9080 or 0x8080 or 0xC080) ||
                (left & ~7) != (right & ~7) || !RunBody.Distinct(from, to, dest) ||
                (after.LiveDataBefore & ((1 << from) | (1 << to))) != 0 ||
                !PlainOperand(code[i - 1]) || !PlainOperand(code[join - 1])) return false;
            count = 1;
            while (count < 8 && i > count && join - count >= i + 2)
            {
                var a = code[i - count - 1];
                var b = code[join - count - 1];
                if (!PlainOperand(a) || !PlainOperand(b) || a.Length != 2 || b.Length != 2 ||
                    a.Offset + 2 != code[i - count].Offset || b.Offset + 2 != code[join - count].Offset)
                    return false;
                if ((a.Opcode & 0xF100) == 0x7000 || (a.Opcode & 0xF1F8) == 0x2000)
                {
                    if ((a.Opcode >> 9 & 7) != from || count < 2 ||
                        (a.Opcode & 0xF000) == 0x2000 && (a.Opcode & 7) == to) return false;
                    rename = (a.Opcode & 0xF1FF) | to << 9;
                    break;
                }
                // Binary updates may read a common register or the scratch
                // itself. Never replace an independent input with the new
                // scratch. EOR encodes its destination in the low bits.
                int binary = a.Opcode & 0xF1F8;
                if (binary is 0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180)
                {
                    bool xor = binary == 0xB180;
                    int src = xor ? a.Opcode >> 9 & 7 : a.Opcode & 7;
                    int dst = xor ? a.Opcode & 7 : a.Opcode >> 9 & 7;
                    if (dst != from || src == to) return false;
                    int mapped = src == from ? to : src;
                    if (b.Opcode == (binary | (xor ? mapped << 9 | to : to << 9 | mapped)))
                    {
                        count++;
                        continue;
                    }
                    // MOVE X,tmp / ADD Y,tmp can enter the other arm's
                    // ADD X,tmp by starting with Y instead. Only the first
                    // update may swap inputs, and subtraction is ordered.
                    if (binary == 0x9080 || i <= count + 1 || count >= 7 || join - count <= i + 2)
                        return false;
                    var seed = code[i - count - 2];
                    int x = seed.Opcode & 7;
                    if (seed.Opcode != (0x2000 | from << 9 | x) || x == to || x == from ||
                        src == from || seed.Length != 2 || !CanFoldOperands(seed, a) ||
                        b.Opcode != (binary | (xor ? x << 9 | to : to << 9 | x))) return false;
                    rename = 0x2000 | to << 9 | src;
                    count++;
                    break;
                }
                if ((a.Opcode & 7) != from || b.Opcode != ((a.Opcode & ~7) | to) ||
                    (a.Opcode & 0xF0F8) is not (0x5080 or 0xE088) &&
                    (a.Opcode & 0xFFF8) is not (0x4480 or 0x4680 or 0x4880 or 0x48C0)) return false;
                count++;
            }
            if (rename < 0) return false;
        }
        int saved = count * 2, start = jump.Offset - saved, shared = target - saved;
        if (!CanFoldAcrossUnreferencedIlLabels(start - 1, jump.Offset + jump.Length) ||
            _assembler.HasReturnAddressInRange(start, jump.Offset + jump.Length) ||
            _assembler.HasRequestedAlignmentInRange(start, target) || RisksLoopPadding(target, saved) ||
            !CanReachControlFlowTarget(jump.Offset, shared)) return false;

        string label = $"generated:common-suffix:{shared:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        if (rename >= 0) _buffer.WriteWord(start - 2, rename);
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

    // Both arms copy the same source, transform the copy and consume it
    // in different arithmetic. Keep one of the allocated scratch registers
    // and rename just the other arm's last use.
    private bool TryHoistRenamedPrefix(IReadOnlyList<M68kEmittedInstruction> code, int i, int other,
        BranchFixup branch, M68kInstructionDataflow flow)
    {
        int left = i + 2;
        var test = code[i];
        var a = code[left];
        var b = code[other];
        int x = a.Opcode >> 9 & 7, y = b.Opcode >> 9 & 7;
        if ((a.Opcode & 0xF1F8) != 0x2000 || (a.Opcode & 0xF1FF) != (b.Opcode & 0xF1FF) ||
            !RunBody.Distinct(x, y, a.Opcode & 7) || !PlainOperand(a) || !PlainOperand(b) ||
            flow.PredecessorsOf(left) is not [var l] || l != i + 1 ||
            flow.PredecessorsOf(other) is not [var r] || r != i + 1 ||
            !HasOnlyLocalEntries(b, code, flow.PredecessorsOf(other)) ||
            !flow.TryGetFacts(test.Offset, out var predicate)) return false;
        int count = 1;
        while (count <= 4 && other + count < code.Count && left + count < other)
        {
            var u = code[left + count];
            var v = code[other + count];
            if (!CanFoldOperands(code[left + count - 1], u) ||
                !CanFoldOperands(code[other + count - 1], v)) return false;
            if ((u.Opcode & 7) != x || v.Opcode != ((u.Opcode & ~7) | y) ||
                (u.Opcode & 0xF0F8) is not (0xE088 or 0x5080) &&
                (u.Opcode & 0xFFF8) is not (0x4680 or 0x4480)) break;
            count++;
        }
        if (count < 2 || count > 4 || other + count >= code.Count || left + count >= other) return false;
        var firstUse = code[left + count];
        var secondUse = code[other + count];
        int end = secondUse.Offset + 2, bytes = count * 2;
        if (!Consumer(firstUse, x) || !Consumer(secondUse, y) ||
            !flow.TryGetFacts(firstUse.Offset, out var p) || !flow.TryGetFacts(secondUse.Offset, out var q) ||
            ((p.LiveConditionsBefore | q.LiveConditionsBefore) & predicate.Effects.WritesConditions) != 0 ||
            !HasSingleLoopEntry(test.Offset, end, branch, code[i + 1].Offset, code[i + 1].Offset) ||
            _assembler.HasRequestedAlignmentInRange(test.Offset + 1, end) || RisksLoopPadding(end, bytes))
            return false;

        int chosen;
        if ((predicate.Effects.UsesData & (1 << x)) == 0 &&
            (q.LiveDataAfter & ((1 << x) | (1 << y))) == 0) chosen = x;
        else if ((predicate.Effects.UsesData & (1 << y)) == 0 &&
            (p.LiveDataAfter & ((1 << x) | (1 << y))) == 0) chosen = y;
        else return false;

        var use = chosen == x ? secondUse : firstUse;
        _buffer.WriteWord(use.Offset, (use.Opcode & ~7) | chosen);
        MoveLabelsToOffset(b.Offset, secondUse.Offset, secondUse.Offset);
        _buffer.RemoveBytes(b.Offset, bytes);
        MoveLabelsToOffset(a.Offset, firstUse.Offset, firstUse.Offset);
        _buffer.RemoveBytes(a.Offset, bytes);
        _buffer.InsertBytes(test.Offset, bytes);
        for (int n = 0; n < count; n++)
            _buffer.WriteWord(test.Offset + 2 * n, code[(chosen == x ? left : other) + n].Opcode);
        return true;

        bool Consumer(M68kEmittedInstruction op, int reg) =>
            (op.Opcode & 0xF1F8) is 0xD080 or 0x9080 or 0x8080 or 0xC080 &&
            (op.Opcode & 7) == reg && (op.Opcode >> 9 & 7) != x && (op.Opcode >> 9 & 7) != y;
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
        if (op != right.Opcode) return TryHoistRenamedPrefix(code, i, other, branch, flow);
        if (left.Length != 2 || right.Length != 2 ||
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
