/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Test a register argument directly if the other edge already
    // has the result. A guarded quick update can also write the original
    // register when the post-update MOVE's carry and overflow are dead.
    private bool TryFoldGuardedArgument(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2000) return false;
        int result = code[i].Opcode & 7, temp = code[i].Opcode >> 9 & 7;
        if (result == temp) return false;
        var step = code[i + 2];
        bool clear = code[i + 1].Opcode == (0x7000 | result << 9) && step.Opcode == (0x4A80 | temp);
        if (!clear && ((step.Opcode & 0xF0FF) != (0x5080 | temp) ||
            code[i + 3].Opcode != (0x2000 | result << 9 | temp))) return false;
        var guard = code[clear ? i + 3 : i + 1];
        int start = code[i].Offset, end = code[i + 4].Offset;
        if (guard.Kind != M68kInstructionKind.ConditionalBranch ||
            guard.TargetOffset is not int exit || exit < end || !TryGetBranch(guard.Offset, out var jump) ||
            HasNamedEntry(start, end) || _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end)) return false;
        if (clear)
        {
            if ((guard.Opcode & 0xFF00) != 0x6700 || exit == end || exit - guard.Offset > 126 ||
                !flow.TryGetFacts(guard.Offset, out var test) || (test.LiveDataAfter & (1 << temp)) != 0 ||
                !flow.TryGetFacts(end, out var next) ||
                (next.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) != 0) return false;
        }
        else if (!flow.TryGetFacts(exit, out var taken) || (taken.LiveDataBefore & (1 << temp)) != 0 ||
            !flow.TryGetFacts(end, out var after) || (after.LiveDataBefore & (1 << temp)) != 0 ||
            (after.LiveConditionsBefore & (M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) != 0 ||
            RisksLoopPadding(end, 2)) return false;
        for (int n = i; n <= i + 3; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                n != i && (flow.PredecessorsOf(n) is not [var p] || p != n - 1 ||
                    !HasOnlyLocalEntries(op, code, flow.PredecessorsOf(n)))) return false;
        }
        if (!clear)
        {
            _buffer.WriteWord(start, 0x4A80 | result);
            _buffer.WriteWord(step.Offset, (step.Opcode & ~7) | result);
            MoveLabelsToOffset(end - 2, end, end);
            _buffer.RemoveBytes(end - 2, 2);
            return true;
        }

        int slot = _buffer.Branches.IndexOf(jump);
        if (slot < 0) return false;
        MoveLabelsToOffset(start + 1, end, start);
        _buffer.WriteWord(start, 0x4A80 | result);
        _buffer.WriteWord(start + 2, guard.Opcode);
        if (guard.Length == 4) _buffer.WriteWord(start + 4, 0);
        _buffer.WriteWord(start + 2 + guard.Length, code[i + 1].Opcode);
        _buffer.Branches[slot] = jump with { OpcodeOffset = start + 2 };
        _buffer.RemoveBytes(end - 2, 2);
        return true;
    }

    // A three-move exchange can have the loop step scheduled between
    // the two restores. Keep the step and its X bit in place. EXG has
    // no effect on the flags, unlike the last MOVE.L.
    private bool TryFoldRegisterExchange(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int save = code[i].Opcode, a = save & 7, temp = save >> 9 & 7;
        if (i + 2 >= code.Count || (save & 0xF1F8) is not (0x2040 or 0x2000)) return false;
        int b = code[i + 1].Opcode & 7;
        bool address = (save & 64) != 0;
        if (a == b || (address ? temp == 7 : temp == a || temp == b) ||
            code[i + 1].Opcode != (0x2000 | a << 9 | b)) return false;
        int last = i + 2, step = code[last].Opcode;
        if ((step & 0xF0F8) == 0x5080)
        {
            int counter = step & 7;
            if (counter == a || counter == b || !address && counter == temp || ++last >= code.Count) return false;
        }
        else step = 0;
        var copy = code[last];
        if (copy.Opcode != ((address ? 0x2008 : 0x2000) | b << 9 | temp) ||
            !flow.TryGetFacts(copy.Offset, out var output) ||
            ((address ? output.LiveAddressAfter : output.LiveDataAfter) & (1 << temp)) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        for (int n = i; n < last; n++)
            if (!CanFoldOperands(code[n], code[n + 1])) return false;
        int exchange = 0xC140 | a << 9 | b;
        return ReplaceRegisterSequence(code[i].Offset, copy.Offset + 2,
            step == 0 ? [exchange] : [exchange, step], null);
    }

    // The allocator sometimes saves the left operand, puts the right
    // operand in its register, then copies the result back. Use the
    // original pair directly, preserving operand order even for SUB.
    private bool TryBypassRegisterShuffle(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int first = code[i].Opcode, dest = first & 7, temp = first >> 9 & 7;
        int saved = DataMoveWidth(first);
        if (saved == 0 || (first & 0x38) != 0 || dest == temp) return false;
        int next = code[i + 1].Opcode;
        bool pair = DataMoveWidth(next) != 0 && (next & 0x0FF8) == dest << 9;
        int operation = i + (pair ? 2 : 1);
        if (operation >= code.Count) return false;
        int op = code[operation].Opcode, kind = op & 0xF1F8, size = op >> 6 & 3;
        // A byte or word update must preserve the old high bits. A
        // wider second input move could overwrite those bits.
        if (size == 3 || (kind & 0xF138) is not (0x9000 or 0xD000 or 0xC000 or 0x8000 or 0xB100) ||
            saved < (1 << size) || pair && DataMoveWidth(next) != (1 << size)) return false;
        int family = op >> 12;
        int left = family == 11 ? op & 7 : op >> 9 & 7;
        int right = family == 11 ? op >> 9 & 7 : op & 7;
        // An earlier commute can already have removed the final copy.
        bool commuted = pair && family != 9 && left == dest && right == temp;
        int last = commuted ? operation : operation + 1;
        if (last >= code.Count) return false;
        int copied = DataMoveWidth(code[last].Opcode);
        if (!commuted && (left != temp || pair && right != dest ||
            (code[last].Opcode & 0x0FFF) != (dest << 9 | temp) || copied < (1 << size) || copied > saved))
            return false;
        if (pair) right = next & 7;
        int end = code[last].Offset + 2;
        if (right == temp || !CanFoldRegisterTransfer(code, i, last) ||
            _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, end) ||
            RisksLoopPadding(end, end - code[i].Offset - 2) ||
            !flow.TryGetFacts(code[last].Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0) return false;
        if (!commuted)
        {
            // MOVE clears V and C and sets N/Z at its own width.
            var flags = output.LiveConditionsAfter;
            if (family is 9 or 13 && (flags & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0 ||
                copied != (1 << size) && (flags & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0)
                return false;
        }
        int fields = family == 11 ? right << 9 | dest : dest << 9 | right;
        return ReplaceRegisterSequence(code[i].Offset, end, [kind | fields], null);
    }

    // Storing an incremented value can leave two copies of
    // the induction value. Perform any reduction of the old value first,
    // then update the original register and retain the same store.
    private bool TryFoldStoredStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if ((seed.Opcode & 0xF1F8) != 0x2000 || i + 3 >= code.Count) return false;
        int source = seed.Opcode & 7, temp = seed.Opcode >> 9 & 7;
        var step = code[i + 1];
        var store = code[i + 2];
        var reduce = code[i + 3];
        int move = 0x2000 | source << 9 | temp;
        bool reduction = reduce.Opcode != move;
        int last = i + (reduction ? 4 : 3);
        if (last >= code.Count) return false;
        var copy = code[last];
        int mode = store.Opcode >> 6 & 7, baseReg = store.Opcode >> 9 & 7;
        int sum = reduce.Opcode >> 9 & 7, op = reduce.Opcode & 0xF1F8;
        if (temp == source || (step.Opcode & 0xF0FF) != (0x5080 | temp) ||
            (store.Opcode >> 12) is not (1 or 2 or 3) || (store.Opcode & 63) != temp ||
            (mode == 7 ? baseReg > 1 : mode is not (2 or 3 or 4 or 5) || baseReg == 7) ||
            reduction && (op is not (0xD080 or 0x9080 or 0xC080 or 0x8080) ||
                (reduce.Opcode & 7) != source || sum == source || sum == temp) ||
            copy.Opcode != move ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0)
            return false;

        // The store publishes NZVC for its own width. With two arithmetic
        // operations their order also determines which carry reaches X.
        var flags = output.LiveConditionsAfter;
        if (op is 0xD080 or 0x9080 && (flags & M68kConditionCodeSet.Extend) != 0 ||
            store.Opcode >> 12 != 2 &&
                (flags & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0) return false;
        int end = copy.Offset + 2;
        if (!PlainOperand(seed) || !PlainOperand(step) || !PlainOperand(reduce) || !PlainOperand(copy) ||
            !store.IsDecoded || store.Kind != M68kInstructionKind.Normal || HasInternalLabel(store) ||
            _assembler.TryGetInstructionEffects(store.Offset, out _) ||
            HasAddressFixup(store) && (mode != 7 || baseReg != 1 || !HasOnlyLongOperandFixup(store)) ||
            _assembler.HasReturnAddressInRange(seed.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(seed.Offset, end)) return false;
        for (int n = i; n < last; n++)
            if (code[n].Offset + code[n].Length != code[n + 1].Offset) return false;

        if (reduction) _buffer.WriteWord(seed.Offset, reduce.Opcode);
        _buffer.WriteWord(step.Offset, (step.Opcode & ~7) | source);
        _buffer.WriteWord(store.Offset, (store.Opcode & ~7) | source);
        MoveLabelsToOffset(reduce.Offset, end, end);
        _buffer.RemoveBytes(reduce.Offset, end - reduce.Offset);
        if (!reduction) _buffer.RemoveBytes(seed.Offset, 2);
        return true;
    }

    // Filtering and extremum searches often use An as both a loop
    // cursor and the value returned on an empty input. Seed D0 on the
    // empty edge when the loop overwrites An before reading it.
    private bool TryReturnGuardedResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var result = code[i];
        int reg = result.Opcode & 7, address = 1 << reg;
        if (i < 3 || (result.Opcode & 0xFFF8) != 0x2008 || reg == 7 ||
            code[i + 1].Opcode != 0x4E75 || code[i + 1].Offset != result.Offset + 2 ||
            (code[i - 1].Opcode & 0xFFF8) != (0x2040 | reg << 9) ||
            !PlainOperand(result) || !PlainOperand(code[i - 1]) ||
            code[i - 1].Offset + 2 != result.Offset ||
            !flow.TryGetFacts(result.Offset, out var output) ||
            (output.LiveAddressAfter & address) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            _assembler.HasRequestedAlignmentInRange(result.Offset - 1, result.Offset + 2) ||
            RisksLoopPadding(result.Offset + 2, 2)) return false;
        var incoming = flow.PredecessorsOf(i);
        if (incoming.Count != 2 || !incoming.Contains(i - 1) ||
            !HasOnlyLocalEntries(result, code, incoming)) return false;
        int guard = incoming[0] == i - 1 ? incoming[1] : incoming[0];
        if (guard < 1 || guard >= i - 1 || i - guard > 32 ||
            code[guard].Kind != M68kInstructionKind.ConditionalBranch ||
            code[guard].Offset + code[guard].Length != code[guard + 1].Offset ||
            _assembler.TryGetInstructionEffects(code[guard].Offset, out _) ||
            !TryGetBranch(code[guard].Offset, out _) || code[guard].TargetOffset != result.Offset ||
            !flow.TryGetFacts(code[guard + 1].Offset, out var loop) ||
            (loop.LiveAddressBefore & address) != 0) return false;

        for (int n = guard - 1; n >= 0 && n >= guard - 8; n--)
        {
            var op = code[n];
            if (!PlainOperand(op) || op.Offset + op.Length != code[n + 1].Offset ||
                flow.PredecessorsOf(n + 1) is not [var previous] || previous != n ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                (facts.Effects.DefinesData & 1) != 0) return false;
            if (((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & address) == 0) continue;
            int value;
            if (op.Opcode == (0x91C8 | reg << 9 | reg)) value = 0;
            else if (op.Opcode == (0x307C | reg << 9)) value = unchecked((short)op.ExtensionWord);
            else return false;
            int end = code[guard].Offset + code[guard].Length;
            // A narrow loop load can make D0 look live across the
            // guard. Its untouched upper bits must die on both edges.
            if (value is < -128 or > 127 ||
                (facts.LiveDataAfter & 1) != 0 &&
                !BitsAreUnobserved(flow, code, n + 1, 0, uint.MaxValue, generatedOnly: false) ||
                (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                !CanReassignLoad(code, n, guard, flow, latch: -1) ||
                HasNamedEntry(op.Offset, end) || _assembler.HasReturnAddressInRange(op.Offset + 1, end) ||
                _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end)) return false;

            // Pair the shorter empty result with a cursor copy on the
            // nonempty edge. Prove both paths before removing either word.
            int pointer = -1, load = 0;
            if (RisksLoopPadding(op.Offset + op.Length, op.Length - 2) &&
                !ConsumesLoopPadding(code, n + 1, op.Offset + op.Length, flow))
            {
                var copy = code[guard + 1];
                int cursor = copy.Opcode >> 9 & 7, temp = copy.Opcode & 7;
                if (_cpu != M68kCpuTarget.M68020 || op.Length != 4 ||
                    (copy.Opcode & 0xF1F8) != 0x2040 || copy.Length != 2 || !PlainOperand(copy) ||
                    cursor == 7 || cursor == reg || temp == 0 || (loop.LiveDataAfter & (1 << temp)) != 0)
                    return false;
                pointer = DirectAddressSource(code, guard + 1, flow, latch: -1, out load);
                if (pointer < 0 || pointer >= n) return false;
            }

            int source = code[i - 1].Opcode & 7;
            bool reuse = value == -1 && source != 0 && (output.LiveDataAfter & (1 << source)) == 0 &&
                output.LiveConditionsAfter == M68kConditionCodeSet.None &&
                i - 2 > guard && code[i - 2].Opcode == (0x5380 | source) &&
                CanFoldOperands(code[i - 2], code[i - 1]) &&
                PreservesSeed(guard, i - 2);
            // Winning indices use length - remaining - 1. On the nonempty
            // path D0 can still hold the -1 sentinel from the empty path.
            if (reuse) _buffer.WriteWord(code[i - 2].Offset, 0xD080 | source);
            else _buffer.WriteWord(code[i - 1].Offset, 0x2000 | source);
            MoveLabelsToOffset(result.Offset, result.Offset + 2, result.Offset + 2);
            _buffer.RemoveBytes(reuse ? code[i - 1].Offset : result.Offset, reuse ? 4 : 2);
            if (pointer >= 0) ApplyDirectAddressLoad(code[pointer], code[guard + 1], load);
            _buffer.WriteWord(op.Offset, 0x7000 | (value & 255));
            if (op.Length > 2) _buffer.RemoveBytes(op.Offset + 2, op.Length - 2);
            return true;
        }
        return false;

        bool PreservesSeed(int branch, int last)
        {
            for (int n = branch + 1; n <= last; n++)
            {
                var step = code[n];
                var preds = flow.PredecessorsOf(n);
                if (preds.Count == 0 || !HasOnlyLocalEntries(step, code, preds) ||
                    !step.IsDecoded || step.Offset + step.Length != code[n + 1].Offset ||
                    !flow.TryGetFacts(step.Offset, out var f) || f.Effects.IsBarrier ||
                    (f.Effects.DefinesData & 1) != 0) return false;
                foreach (int p in preds)
                    if (p < branch || p >= last) return false;
            }
            return true;
        }
    }

    // Reassociate (x +/- y) into a running sum without materializing
    // the intermediate. Only N/Z agree for both addition orders.
    private bool TryFoldAccumulatorTerms(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2000 || i + 2 >= code.Count) return false;
        var combine = code[i + 1];
        var update = code[i + 2];
        int temp = copy.Opcode >> 9 & 7, x = copy.Opcode & 7, y = combine.Opcode & 7;
        int acc = update.Opcode >> 9 & 7, end = update.Offset + 2;
        if ((combine.Opcode & 0xBFF8) != (0x9080 | temp << 9) ||
            (update.Opcode & 0xB1FF) != (0x9080 | temp) ||
            temp == acc || temp == x || temp == y || acc == x && acc == y ||
            !CanFoldOperands(copy, combine) || !CanFoldOperands(combine, update) ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, end) ||
            !flow.TryGetFacts(update.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            (output.LiveConditionsAfter & ~(M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0 ||
            RisksLoopPadding(end, 2)) return false;

        int left = (update.Opcode & ~7) | x;
        int right = ((update.Opcode & ~7) | y) ^ ((~combine.Opcode) & 0x4000);
        // When the accumulator is an input, consume its old value first.
        if (acc == y) (left, right) = (right, left);
        return ReplaceRegisterSequence(copy.Offset, end, [left, right], null);
    }

    // The allocator can keep an empty-loop seed in An and use Dn only
    // inside the loop. Both paths can use Dn when it is free before the
    // guard and only the corrected sum or difference escapes the join.
    private bool TryKeepGuardedAccumulator(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if (i < 2 || (copy.Opcode & 0xF1F8) != 0x2008 || !PlainOperand(copy) ||
            (code[i - 1].Opcode & 0xFF00) != 0x6500 || code[i - 1].TargetOffset is not int join ||
            !TryGetBranch(code[i - 1].Offset, out _) ||
            !TryGetInstructionIndex(code, join, out int end) || end < i + 4 || end > i + 24 ||
            end + 2 >= code.Count) return false;
        int reg = copy.Opcode & 7, data = copy.Opcode >> 9 & 7;
        var reload = code[end - 1];
        var latch = code[end - 2];
        int first = i + 1;
        if ((code[first].Opcode & 0xF1F8) == 0x2040) first++; // Cursor setup
        if ((code[first].Opcode & 0xF1FF) == 0x7000 && (code[first].Opcode >> 9 & 7) != data)
            first++; // Once-only zero extension of the loaded sample.
        if (reg == 7 || reload.Opcode != (0x2040 | reg << 9 | data) ||
            (latch.Opcode & 0xFFF8) != 0x51C8 || latch.TargetOffset != code[first].Offset ||
            !TryGetBranch(latch.Offset, out var loop) ||
            !flow.TryGetFacts(copy.Offset, out var use) || (use.LiveAddressAfter & (1 << reg)) != 0 ||
            (use.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int combine = end;
        if ((code[combine].Opcode & 0xF1F8) == 0xD080 || (code[combine].Opcode & 0xFFF8) == 0xE388)
            combine++;
        if (combine + 2 >= code.Count) return false;
        int op = code[combine].Opcode, rhs = op & 7;
        var result = code[combine + 1];
        int dst = result.Opcode >> 9 & 7;
        if ((op & 0xBFF8) != (0x91C0 | reg << 9) || rhs == data ||
            combine != end && code[end].Opcode != (0xD080 | rhs << 9 | rhs) &&
                code[end].Opcode != (0xE388 | rhs) ||
            result.Opcode != (0x2008 | dst << 9 | reg) ||
            !flow.TryGetFacts(result.Offset, out var after) ||
            (after.LiveAddressAfter & (1 << reg)) != 0 ||
            dst != data && (after.LiveDataAfter & (1 << data)) != 0 ||
            after.LiveConditionsAfter != M68kConditionCodeSet.None) return false;

        int seed = i - 2;
        for (; seed >= 0 && seed >= i - 7; seed--)
        {
            if (!PlainOperand(code[seed]) || !flow.TryGetFacts(code[seed].Offset, out var f) ||
                f.Effects.IsBarrier || (f.Effects.DefinesData & (1 << data)) != 0) return false;
            if (((f.Effects.UsesAddress | f.Effects.DefinesAddress) & (1 << reg)) != 0) break;
        }
        if (seed < 0 || seed < i - 7) return false;
        var init = code[seed];
        int value = init.Opcode == (0x91C8 | reg << 9 | reg) ? 0 :
            init.Opcode == (0x307C | reg << 9) ? unchecked((short)init.ExtensionWord) : 128;
        int exit = result.Offset + 2;
        if (value is < -128 or > 127 ||
            !flow.TryGetFacts(init.Offset, out var input) || (input.LiveDataAfter & (1 << data)) != 0 ||
            (input.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !HasSingleLoopEntry(init.Offset, exit, loop, init.Offset, latch.Offset) ||
            HasNamedEntry(init.Offset, exit)) return false;
        for (int n = seed; n <= combine + 1; n++)
        {
            var inst = code[n];
            if (inst.Offset + inst.Length != code[n + 1].Offset || !inst.IsDecoded || HasInternalLabel(inst) ||
                HasAddressFixup(inst) || _assembler.TryGetInstructionEffects(inst.Offset, out _)) return false;
            if (n == i - 1 || n == end - 2) continue;
            if (n > i && n < end - 2)
            {
                if (!flow.TryGetFacts(inst.Offset, out var f) || f.Effects.IsBarrier ||
                    ((f.Effects.UsesAddress | f.Effects.DefinesAddress) & (1 << reg)) != 0) return false;
                if (inst.Kind == M68kInstructionKind.ConditionalBranch &&
                    inst.TargetOffset > inst.Offset && inst.TargetOffset <= latch.Offset &&
                    TryGetBranch(inst.Offset, out _)) continue;
            }
            if (inst.Kind != M68kInstructionKind.Normal) return false;
        }

        // Preserve the guard, every memory access, and all loop branches.
        _buffer.WriteWord(init.Offset, 0x7000 | data << 9 | (value & 255));
        _buffer.WriteWord(code[combine].Offset, (op & 0xF007) | 0x80 | data << 9);
        if (dst != data) _buffer.WriteWord(result.Offset, 0x2000 | dst << 9 | data);
        else
        {
            MoveLabelsToOffset(result.Offset, exit, exit);
            _buffer.RemoveBytes(result.Offset, 2);
        }
        MoveLabelsToOffset(reload.Offset, join, join);
        _buffer.RemoveBytes(reload.Offset, 2);
        MoveLabelsToOffset(copy.Offset, copy.Offset + 2, copy.Offset + 2);
        _buffer.RemoveBytes(copy.Offset, 2);
        if (init.Length > 2) _buffer.RemoveBytes(init.Offset + 2, init.Length - 2);
        return true;
    }

    // A rolling average stores a shifted copy while retaining the full
    // sum for the next iteration. Keep the sum in the return register
    // and shift a dead volatile register instead. The caller validates
    // all entries and commits the reversed words only for a closed region.
    private bool TryRetargetShiftedStore(IReadOnlyList<M68kEmittedInstruction> code, int n,
        int address, int result, int liveAfter, M68kInstructionDataflow flow, Span<int> words)
    {
        if (n < 2 || words.Length < 3 || (liveAfter & (1 << result)) != 0) return false;
        int available = 3 & ~(liveAfter | (1 << result));
        var store = code[n];
        if (available == 0 || (store.Opcode & 0xF1F8) is not (0x10C0 or 0x20C0 or 0x30C0) ||
            (store.Opcode & 7) != result || (store.Opcode >> 9 & 7) == address) return false;
        var shift = code[n - 1];
        var copy = code[n - 2];
        if ((shift.Opcode & 0xF1F8) is not (0xE080 or 0xE088) || (shift.Opcode & 7) != result ||
            copy.Opcode != (0x2008 | result << 9 | address) ||
            flow.PredecessorsOf(n) is not [var sp] || sp != n - 1 ||
            flow.PredecessorsOf(n - 1) is not [var cp] || cp != n - 2 ||
            !CanFoldOperands(copy, shift) || !CanFoldOperands(shift, store)) return false;

        int scratch = (available & 2) != 0 ? 1 : 0;
        words[0] = (store.Opcode & ~7) | scratch;
        words[1] = (shift.Opcode & ~7) | scratch;
        words[2] = 0x2000 | scratch << 9 | result;
        return true;
    }

    // An allocated address register sometimes holds a sum or count purely
    // because ADDA preserves flags. When the following data destination
    // is free throughout a closed region, accumulate there directly.
    private bool TryAssignAddressAccumulator(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool moveTemporary = false)
    {
        var copy = code[i];
        int dst = copy.Opcode >> 9 & 7, data = 1 << dst;
        int reg = copy.Opcode & 7, address = 1 << reg, end = copy.Offset + 2;
        if ((copy.Opcode & 0xF1F8) != 0x2008 || reg == 7 || !PlainOperand(copy) ||
            code[i + 1].Offset != end ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveAddressAfter & address) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            _assembler.HasReturnAddressInRange(copy.Offset, end) ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, end) || RisksLoopPadding(end, 2)) return false;

        // A multiply, sample or index may occupy the return register
        // inside the loop. A second attempt can use the other volatile
        // data register for that temporary. Its old contents must be
        // dead and no path may bypass the final copy.
        int peer = dst ^ 1, spare = 1 << peer;
        if (moveTemporary && (dst > 1 || (output.LiveDataAfter & spare) != 0)) return false;
        const int limit = 24;
        Span<int> extensions = stackalloc int[limit];
        extensions.Fill(-1);
        Span<int> words = stackalloc int[limit];
        int earliest = i, shiftedStore = -1, extendByte = -1;
        for (int n = i - 1; n >= 0 && i - n <= limit; n--)
        {
            var op = code[n];
            var incoming = flow.PredecessorsOf(n + 1);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[n + 1], code, incoming) ||
                !op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return false;
            foreach (int p in incoming)
            {
                if (p >= i) return false;
                earliest = Math.Min(earliest, p);
            }
            if (op.Kind != M68kInstructionKind.Normal)
            {
                if (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch or
                        M68kInstructionKind.Dbcc) ||
                    !TryGetBranch(op.Offset, out _) || op.TargetOffset is not int target ||
                    !TryGetInstructionIndex(code, target, out int to)) return false;
                if (to > i)
                {
                    // A zero-trip guard can skip the copy. Neither the old
                    // address nor the new destination may escape that way.
                    if (moveTemporary || op.Kind != M68kInstructionKind.ConditionalBranch ||
                        !flow.TryGetFacts(target, out var bypass) ||
                        (bypass.LiveAddressBefore & address) != 0 || (bypass.LiveDataBefore & data) != 0)
                        return false;
                }
                else earliest = Math.Min(earliest, to);
            }

            int word = op.Opcode;
            if (n >= shiftedStore - 2 && n < shiftedStore) continue;
            int touched = f.Effects.UsesData | f.Effects.DefinesData;
            if (moveTemporary)
            {
                if ((touched & spare) != 0 || (touched & data) != 0 &&
                    !TryExchangeDataFields(op, peer, out word, out extensions[i - n - 1], dst)) return false;
            }
            else if ((touched & data) != 0 && word != (0x2040 | reg << 9 | dst))
            {
                if (!TryRetargetShiftedStore(code, n, reg, dst, f.LiveDataAfter, flow, words[(i - n - 1)..]))
                    return false;
                shiftedStore = n;
                continue;
            }
            words[i - n - 1] = n == extendByte ? 0x49C0 | peer : word;
            if (((f.Effects.UsesAddress | f.Effects.DefinesAddress) & address) == 0) continue;
            bool clear = word == (0x91C8 | reg << 9 | reg);
            if (clear || (word & 0xFFC0) == (0x2040 | reg << 9) &&
                (f.Effects.UsesAddress & address) == 0)
            {
                // Initializing Dn changes NZVC. The old value of An cannot
                // enter the region on an edge that skips this definition.
                if (n > earliest || moveTemporary && !clear && (f.Effects.UsesData & data) != 0 ||
                    (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + op.Length)) return false;
                int seed = -1;
                if ((f.LiveDataAfter & data) != 0 && (!moveTemporary ||
                    !BitsAreUnobserved(flow, code, n + 1, dst, uint.MaxValue, generatedOnly: false) &&
                    !FindAccumulatorSeed(code, n, dst, peer, flow, out seed))) return false;
                bool inPlace = word == (0x2040 | reg << 9 | dst);
                if (inPlace && _assembler.HasReturnAddressInRange(op.Offset, op.Offset + 2)) return false;
                if (seed >= 0)
                    _buffer.WriteWord(code[seed].Offset, code[seed].Opcode ^ ((dst ^ peer) << 9));
                words[i - n - 1] = (clear ? 0x7000 : 0x2000 | (word & 63)) | dst << 9;
                for (int p = inPlace ? n + 1 : n; p < i; p++)
                    ApplyDataExchange(code[p], (words[i - p - 1], extensions[i - p - 1]));
                MoveLabelsToOffset(copy.Offset, end, end);
                _buffer.RemoveBytes(copy.Offset, 2);
                if (inPlace)
                {
                    MoveLabelsToOffset(op.Offset, op.Offset + 2, op.Offset + 2);
                    _buffer.RemoveBytes(op.Offset, 2);
                }
                return true;
            }

            // MOVE.W/L An,(Am) or (Am)+ observes only the value. The
            // operation and its flag effects stay identical.
            if ((word >> 12) is 2 or 3 && (word & 63) == (8 | reg) &&
                (word >> 6 & 7) is 2 or 3 && (word >> 9 & 7) != reg)
            {
                words[i - n - 1] = (word & ~63) | dst;
                continue;
            }

            // A long comparison feeds exactly the same flags into
            // Scc, Bcc or DBcc. A word CMPA sign-extends its source.
            if ((word & 0xFFC0) == (0xB1C0 | reg << 9) &&
                ((word >> 3 & 7) == 0 || (word >> 3 & 7) is 1 or 2 or 3 && (word & 7) != reg))
            {
                words[i - n - 1] = 0xB080 | dst << 9 | (word & 63);
                continue;
            }

            // Unlike address arithmetic, the data form writes all five flags.
            // A word ADDA sign-extends its operand and has no direct substitute.
            if (f.LiveConditionsAfter != M68kConditionCodeSet.None) return false;
            // EXTB.L in the hot path costs more than EXT.W on the 020.
            if (moveTemporary && _cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 && n > 0 &&
                (word & 0xBFFF) == (0x90C0 | reg << 9 | peer) &&
                code[n - 1].Opcode == (0x4880 | dst) && CanFoldOperands(code[n - 1], op) &&
                flow.PredecessorsOf(n) is { Count: 1 } prior && prior[0] == n - 1 &&
                HasOnlyLocalEntries(op, code, prior) &&
                BitsAreUnobserved(flow, code, n + 1, dst, 0xFFFF0000u, generatedOnly: false, loopWordRead: true))
            {
                // EXTB.L supplies the same signed operand as EXT.W and
                // ADDA.W/SUBA.W, leaving the sum in the return register.
                extendByte = n - 1;
                words[i - n - 1] = (word & 0xF000) | 0x80 | dst << 9 | peer;
            }
            else if ((word & 0xF0FF) == (0x5088 | reg))
                words[i - n - 1] = (word & ~15) | dst;
            else if ((word & 0xBFC0) == (0x91C0 | reg << 9) &&
                     ((word >> 3 & 7) == 0 || (word & 7) != reg &&
                         ((word >> 3 & 7) is 1 or 2 or 3 ||
                          (word >> 3 & 7) == 6 && op.Length == 4 && (op.ExtensionWord & 0x8100) == 0)))
                words[i - n - 1] = (word & 0xF03F) | dst << 9 | 0x80;
            else return false;
        }
        return false;
    }

    // A runtime DBRA count can arrive in the return register just
    // before SUBA An,An. Redirect the full definition to the unused
    // volatile peer only along a straight path into that clear.
    private bool FindAccumulatorSeed(IReadOnlyList<M68kEmittedInstruction> code, int clear,
        int dst, int peer, M68kInstructionDataflow flow, out int seed)
    {
        seed = -1;
        int both = (1 << dst) | (1 << peer);
        for (int n = clear - 1; n >= 0 && n >= clear - 4; n--)
        {
            var op = code[n];
            if (!CanFoldOperands(op, code[n + 1]) ||
                flow.PredecessorsOf(n + 1) is not { Count: 1 } edge || edge[0] != n ||
                !HasOnlyLocalEntries(code[n + 1], code, edge) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if ((op.Opcode & 0xFFC0) == (0x2000 | dst << 9) ||
                (op.Opcode & 0xFF00) == (0x7000 | dst << 9))
            {
                seed = n;
                return true;
            }
            if (((facts.Effects.UsesData | facts.Effects.DefinesData) & both) != 0) return false;
        }
        return false;
    }

    // Exchange the roles of the result register and D0 in a closed region
    // ending at MOVE.L Dn,D0. The permutation preserves interference,
    // including across a DBcc back edge. No extra register becomes live.
    private bool TryAssignReturnRegister(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        int src = copy.Opcode & 7, end = copy.Offset + 2;
        if ((copy.Opcode & 0xFFF8) != 0x2000 || src == 0 || !PlainOperand(copy) ||
            code[i + 1].Offset != end ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << src)) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, end) || RisksLoopPadding(end, 2)) return false;

        // Include a short final calculation after the copy. Its inputs
        // are identical at the join and the old result register is dead.
        int last = i + 1;
        while (last < code.Count && last <= i + 4 && code[last].Kind == M68kInstructionKind.Normal)
            last++;
        if (last >= code.Count || code[last].Opcode != 0x4E75) return false;

        const int limit = 32;
        Span<(int Opcode, int Index)> words = stackalloc (int, int)[limit];
        int pair = 1 | (1 << src), earliest = i, detached = -1;
        bool pairedReturns = false;
        (int Opcode, int Index) side = default;
        for (int n = i - 1; n >= 0 && i - n <= limit; n--)
        {
            var op = code[n];
            var incoming = flow.PredecessorsOf(n + 1);
            // The high-word shortcut and the full division meet at
            // a private label. Check both predecessors before exchanging
            // the dividend and quotient through the common low word.
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[n + 1], code, incoming,
                    generatedMarker: "generated:div_ready:") ||
                !op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset ||
                HasInternalLabel(op) ||
                // A direct absolute load or store changes only its data
                // register. Leave the relocation and its addend in place.
                HasAddressFixup(op) && (!IsAbsoluteDataTransfer(op) || !HasOnlyLongOperandFixup(op)) ||
                !flow.TryGetFacts(op.Offset, out var f)) return false;
            foreach (int p in incoming)
            {
                if (p >= i)
                {
                    if (detached >= 0 || last != i + 1 || p != i + 3 ||
                        !TryIncludeReturnArm(n + 1, out int head)) return false;
                    detached = p - 1;
                    earliest = Math.Min(earliest, head);
                }
                else earliest = Math.Min(earliest, p);
            }
            // A search may return a constant on the no-match path.
            // Leave both instructions of that side exit untouched.
            if (op.Opcode == 0x4E75 && n > 0 && i - n < limit && ConstantExit(n - 1))
            {
                words[i - n - 1] = (op.Opcode, -1);
                n--;
                words[i - n - 1] = (code[n].Opcode, -1);
                continue;
            }
            if (f.Effects.IsBarrier || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.Kind != M68kInstructionKind.Normal)
            {
                if (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch or
                        M68kInstructionKind.Dbcc) ||
                    !TryGetBranch(op.Offset, out _) || op.TargetOffset is not int target ||
                    !TryGetInstructionIndex(code, target, out int to) ||
                    to > i && to != detached && !ConstantExit(to) && !TryPairReturns(n, to)) return false;
                earliest = Math.Min(earliest, to);
            }
            int word = op.Opcode, extension = -1;
            if (((f.Effects.UsesData | f.Effects.DefinesData) & pair) != 0 &&
                !TryExchangeDataFields(op, src, out word, out extension)) return false;
            words[i - n - 1] = (word, extension);
            if (n > earliest) continue;
            // After a full argument copy the two registers agree. Either
            // can hold the input and the other can become the result.
            // Retain the entry copy if both values or its NZVC are used.
            if (n + 1 < i && op.Opcode == (0x2000 | src << 9) &&
                !flow.PredecessorsOf(n).Any(p => p >= n && p < i) &&
                CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + 2))
            {
                ApplyAlternative();
                for (int p = n + 1; p < i; p++)
                    ApplyDataExchange(code[p], words[i - p - 1]);
                MoveLabelsToOffset(copy.Offset, end, end);
                _buffer.RemoveBytes(copy.Offset, 2);
                if ((f.LiveDataAfter & 1) == 0 &&
                    (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0)
                    _buffer.RemoveBytes(op.Offset, 2);
                return true;
            }
            // A partial sample load may leave either input nominally
            // live. Prove that none of its incoming bits reach a consumer.
            if ((f.LiveDataBefore & pair) != 0 && !CommutativeEntry(op.Opcode, f.LiveDataAfter) &&
                ((f.Effects.DefinesData & pair) == 0 ||
                 (f.LiveDataBefore & (1 << src)) != 0 &&
                    !BitsAreUnobserved(flow, code, n, src, uint.MaxValue, generatedOnly: false) ||
                 (f.LiveDataBefore & 1) != 0 &&
                    !BitsAreUnobserved(flow, code, n, 0, uint.MaxValue, generatedOnly: false))) continue;

            ApplyAlternative();
            for (int p = n; p < i; p++)
                ApplyDataExchange(code[p], words[i - p - 1]);
            MoveLabelsToOffset(copy.Offset, end, end);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        return false;

        // A conditional step can have a separate MOVE and RTS for
        // each outcome. Exchange both arms together only if the step
        // is private and the second MOVE's flags are dead as well.
        bool TryPairReturns(int guard, int arm)
        {
            if (detached >= 0 || last != i + 1 || arm != i + 2 || arm + 2 >= code.Count ||
                code[guard].Kind != M68kInstructionKind.ConditionalBranch ||
                flow.PredecessorsOf(arm) is not [var pred] || pred != guard ||
                !HasOnlyLocalEntries(code[arm], code, [guard])) return false;
            var step = code[arm];
            var move = code[arm + 1];
            var ret = code[arm + 2];
            if (step.Offset != end + 2 || (step.Opcode & 0xF0FF) != (0x5080 | src) ||
                !PlainOperand(step) || move.Offset != step.Offset + 2 ||
                move.Opcode != copy.Opcode || !PlainOperand(move) ||
                flow.PredecessorsOf(arm + 1) is not [var p] || p != arm ||
                !HasOnlyLocalEntries(move, code, [arm]) || ret.Opcode != 0x4E75 ||
                ret.Offset != move.Offset + 2 || !CanFoldAcrossUnreferencedIlLabels(move.Offset, ret.Offset) ||
                _assembler.HasRequestedAlignmentInRange(end, ret.Offset + 2) ||
                !flow.TryGetFacts(move.Offset, out var f) || (f.LiveDataAfter & (1 << src)) != 0 ||
                (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                !TryExchangeDataFields(step, src, out side.Opcode, out side.Index)) return false;
            detached = arm;
            pairedReturns = true;
            return true;
        }

        void ApplyAlternative()
        {
            if (detached < 0) return;
            ApplyDataExchange(code[detached], side);
            if (!pairedReturns) return;
            int at = code[detached + 1].Offset;
            MoveLabelsToOffset(at, at + 2, at + 2);
            _buffer.RemoveBytes(at, 2);
        }

        // A short alternative may follow RTS and branch back to a
        // common result. Include the operation only when this one
        // guard and join account for all paths through the arm.
        bool TryIncludeReturnArm(int join, out int head)
        {
            head = -1;
            var arm = code[i + 2];
            var back = code[i + 3];
            if (flow.PredecessorsOf(i + 2) is not [var guard] || guard >= join ||
                code[guard].Kind != M68kInstructionKind.ConditionalBranch ||
                code[guard].TargetOffset != arm.Offset || arm.Offset != end + 2 ||
                !HasOnlyLocalEntries(arm, code, [guard]) || !PlainOperand(arm) || arm.Length != 2 ||
                (arm.Opcode & 0xF1F8) is not (0x8080 or 0x9080 or 0xB180 or 0xC080 or 0xD080) ||
                back.Offset != arm.Offset + 2 || back.Kind != M68kInstructionKind.UnconditionalBranch ||
                back.TargetOffset != code[join].Offset || !TryGetBranch(back.Offset, out _) ||
                !HasOnlyLocalEntries(back, code, [i + 2]) || HasInternalLabel(back) ||
                _assembler.TryGetInstructionEffects(back.Offset, out _) ||
                _assembler.HasRequestedAlignmentInRange(end, back.Offset + back.Length) ||
                !TryExchangeDataFields(arm, src, out side.Opcode, out side.Index)) return false;
            head = guard;
            return true;
        }

        // An exchange can start with two live inputs after a call. A
        // full-width commutative operation gives the same result and
        // flags in either order. The unmodified input must then be dead.
        bool CommutativeEntry(int opcode, int liveAfter)
        {
            if ((opcode & 0xF1F8) is not (0xD080 or 0x8080 or 0xC080 or 0xB180)) return false;
            var (input, result) = LongOperands(opcode);
            return ((1 << input) | (1 << result)) == pair && (liveAfter & (1 << input)) == 0;
        }

        bool ConstantExit(int at) =>
            at + 1 < code.Count && (code[at].Opcode & 0xFF00) == 0x7000 && PlainOperand(code[at]) &&
            code[at + 1].Opcode == 0x4E75 && code[at].Offset + 2 == code[at + 1].Offset &&
            flow.PredecessorsOf(at + 1) is [var p] && p == at &&
            flow.TryGetFacts(code[at].Offset, out var entry) && (entry.LiveDataBefore & pair) == 0;
    }

    // Copying a seed out of the way and moving it a second time is
    // common in loop preheaders. Assign its final register immediately.
    // Pair two independent copies when removing one would add a 020 NOP.
    private bool TryAssignSeedRegisters(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i < 2 || (code[i].Opcode & 0xF1F8) != 0x2000 || !Plan(i, out var first)) return false;
        int start = code[i].Offset;
        bool pair = RisksLoopPadding(start + 2, 2);
        if (pair)
        {
            if (i + 1 >= code.Count || code[i + 1].Offset != start + 2 ||
                (code[i + 1].Opcode & 0xF1F8) != 0x2000 ||
                !RunBody.Distinct(code[i].Opcode & 7, code[i].Opcode >> 9 & 7,
                    code[i + 1].Opcode & 7, code[i + 1].Opcode >> 9 & 7) ||
                !Plan(i + 1, out var second)) return false;
            _buffer.WriteWord(second.Offset, second.Word);
        }
        _buffer.WriteWord(first.Offset, first.Word);
        int size = pair ? 4 : 2;
        MoveLabelsToOffset(start, start + size, start + size);
        _buffer.RemoveBytes(start, size);
        return true;

        bool Plan(int n, out (int Offset, int Word) edit)
        {
            edit = default;
            var copy = code[n];
            var (temp, dest) = LongOperands(copy.Opcode);
            int end = copy.Offset + 2;
            if (temp == dest || !PlainOperand(copy) ||
                !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
                (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
            for (int p = n - 1; p >= 0 && p >= n - 10; p--)
            {
                var op = code[p];
                if (!PlainOperand(op) || op.Offset + op.Length != code[p + 1].Offset ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return false;
                int touched = f.Effects.UsesData | f.Effects.DefinesData;
                if ((touched & (1 << temp | 1 << dest)) == 0) continue;
                // A fixed long read has the same width and flags in any
                // data register. Keep its address and bus order unchanged.
                if ((op.Opcode & 0xF100) != 0x7000 && (op.Opcode & 0xF1F8) != 0x2000 &&
                    (op.Opcode & 0xF1FE) != 0x2038 ||
                    (op.Opcode >> 9 & 7) != temp || p == n - 1 ||
                    _assembler.HasReturnAddressInRange(op.Offset + 1, end) || HasNamedEntry(op.Offset, end) ||
                    _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
                    !CanReassignLoad(code, p, n, flow, latch: -1)) return false;
                edit = (op.Offset, (op.Opcode & 0xF1FF) | dest << 9);
                return true;
            }
            return false;
        }
    }

    // The accumulator can also be chosen at its first definition.
    // Rename only a straight-line chain of destructive register operations.
    // The original load still reads the same operand, including any index.
    private bool TryRetargetCalculation(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if (DataMoveWidth(load.Opcode) != 4 || i + 3 >= code.Count || !PlainOperand(load)) return false;
        int temp = load.Opcode >> 9 & 7, bit = 1 << temp;
        const int limit = 5;
        int used = 0;
        Span<int> words = stackalloc int[limit];
        for (int n = i + 1; n <= i + limit && n + 1 < code.Count; n++)
        {
            var op = code[n];
            if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var f) ||
                f.Effects.IsBarrier || op.Offset != code[n - 1].Offset + code[n - 1].Length) return false;
            if ((op.Opcode & 0xF1FF) == (0x2000 | temp))
            {
                int dst = op.Opcode >> 9 & 7, end = op.Offset + 2;
                if (dst == temp || n == i + 1 || (used & (1 << dst)) != 0 ||
                    (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    !CanFoldRegisterTransfer(code, i, n) || RisksLoopPadding(end, 2) ||
                    _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
                    (f.LiveDataAfter & bit) != 0 && (code[n + 1].Offset != end ||
                     !BitsAreUnobserved(flow, code, n + 1, temp, uint.MaxValue, generatedOnly: false)))
                    return false;
                for (int j = i + 1; j < n; j++)
                    if (!TryExchangeDataFields(code[j], temp, out words[j - i], out int ext, dst) || ext >= 0)
                        return false;
                _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | dst << 9);
                for (int j = i + 1; j < n; j++) _buffer.WriteWord(code[j].Offset, words[j - i]);
                MoveLabelsToOffset(op.Offset, end, end);
                _buffer.RemoveBytes(op.Offset, 2);
                return true;
            }
            if (op.Length != 2 || f.Effects.DefinesData != bit || (f.Effects.UsesData & bit) == 0 ||
                f.Effects.DefinesAddress != 0 || f.Effects.ReadsMemory != 0 || f.Effects.WritesMemory != 0)
                return false;
            used |= f.Effects.UsesData;
        }
        return false;
    }

    // A short computation can use the original register across a
    // straight-line sequence, including the final copy back. Stop at
    // an independent entry or an interfering use of the source.
    private bool TryCoalesceLastUse(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        int src = copy.Opcode & 7, dst = copy.Opcode >> 9 & 7;
        if ((copy.Opcode & 0xF1F8) != 0x2000 || src == dst || !PlainOperand(copy) ||
            !flow.TryGetFacts(copy.Offset, out var output) ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;

        // Include a full constant shift/add expansion between the
        // destructive first operation and the final use of the input.
        const int limit = 16;
        Span<(int Opcode, int Index)> words = stackalloc (int, int)[limit];
        bool read = false, writes = false;
        for (int n = i + 1; n <= i + limit && n < code.Count; n++)
        {
            var op = code[n];
            // A register argument can be copied into a temporary just
            // before BB0. Prove the entry is private before removing it.
            if (!CanFoldOperands(code[n - 1], op) &&
                !(n == i + 1 && n + 1 < code.Count &&
                    code[n + 1].Opcode == (0x2000 | src << 9 | dst) &&
                    CanReassignArgument(code, i, flow))) return false;
            if (!flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return false;
            int end = op.Offset + op.Length;
            bool returnsToSource = op.Opcode == (0x2000 | src << 9 | dst);
            if (returnsToSource)
            {
                // Both copies disappear if the chain writes its result
                // back to the original input. The final MOVE supplies NZVC.
                if (!read || (f.LiveDataAfter & (1 << dst)) != 0 ||
                    (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    _assembler.HasReturnAddressInRange(op.Offset, end)) return false;
            }
            else
            {
                int touched = f.Effects.UsesData | f.Effects.DefinesData;
                if ((touched & (1 << src)) != 0) return false;
                int word = op.Opcode, extension = -1;
                if ((touched & (1 << dst)) != 0 &&
                    !TryExchangeDataFields(op, dst, out word, out extension, src)) return false;
                words[n - i - 1] = (word, extension);
                read |= (f.Effects.UsesData & (1 << dst)) != 0;
                writes |= (f.Effects.DefinesData & (1 << dst)) != 0;
                if ((f.LiveDataAfter & (1 << dst)) != 0) continue;
                // Read-only uses, including ADDA and stores, can share
                // the source even when it remains live after the copy.
                if (!read || writes && (f.LiveDataAfter & (1 << src)) != 0) return false;
                // A comparison can reuse the same copy in its fallthrough
                // arm. On the 020, rotating that loop instead can require
                // two word branches around the aligned header.
                if (!writes && _cpu == M68kCpuTarget.M68020 && n + 2 < code.Count &&
                    (op.Opcode & 0xF1F8) == 0xB080 &&
                    code[n + 1].Kind == M68kInstructionKind.ConditionalBranch &&
                    code[n + 2].Opcode == copy.Opcode) return false;
            }
            int last = returnsToSource ? n - 1 : n;
            // A read-only copy can feed a commutative update of its source.
            // Retarget the update and remove both transfers together.
            int kind = op.Opcode & 0xF1F8;
            if (!returnsToSource && !writes && n + 1 < code.Count &&
                kind is 0x8080 or 0xC080 or 0xB180 or 0xD080)
            {
                var (input, result) = LongOperands(op.Opcode);
                var back = code[n + 1];
                if (input == dst && result != dst && back.Opcode == (0x2000 | src << 9 | result) &&
                    CanFoldRegisterTransfer(code, n, n + 1) &&
                    flow.TryGetFacts(back.Offset, out var tail) && (tail.LiveDataAfter & (1 << result)) == 0 &&
                    (kind != 0xD080 || (tail.LiveConditionsAfter &
                        (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) == 0))
                {
                    int fields = kind == 0xB180 ? result << 9 | src : src << 9 | result;
                    words[n - i - 1] = (kind | fields, -1);
                    returnsToSource = true;
                    op = back;
                    end = op.Offset + 2;
                }
            }
            if (_assembler.HasRequestedAlignmentInRange(copy.Offset + 1, end) ||
                RisksLoopPadding(end, returnsToSource ? 4 : 2)) return false;
            for (int p = i + 1; p <= last; p++)
                ApplyDataExchange(code[p], words[p - i - 1]);
            if (returnsToSource)
            {
                MoveLabelsToOffset(op.Offset, end, end);
                _buffer.RemoveBytes(op.Offset, 2);
            }
            MoveLabelsToOffset(copy.Offset, copy.Offset + 2, copy.Offset + 2);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        return false;
    }

    private void ApplyDataExchange(M68kEmittedInstruction op, (int Opcode, int Index) replacement)
    {
        if (replacement.Opcode != op.Opcode) _buffer.WriteWord(op.Offset, replacement.Opcode);
        if (replacement.Index >= 0) _buffer.WriteWord(op.Offset + 2, replacement.Index);
    }

    private static bool TryExchangeDataFields(M68kEmittedInstruction op, int reg, out int word, out int extension, int peer = 0)
    {
        word = op.Opcode;
        extension = -1;
        int family = word >> 12, mode = word >> 3 & 7, size = word >> 6 & 3;
        int exchange = reg ^ peer;
        bool low = mode == 0, high = false, indexed = false;
        if (op.Kind == M68kInstructionKind.Dbcc) low = true;
        else if (family is 1 or 2 or 3)
        {
            if ((word & 63) == 0x3B) return false;
            indexed = mode == 6 || (word >> 6 & 7) == 6;
            high = (word >> 6 & 7) == 0;
        }
        else if (family == 7) { low = false; high = true; }
        else if ((word & 0xF1F8) == 0xC140) { low = high = true; } // EXG Dn,Dm
        else if (family is 8 or 9 or 11 or 12 or 13)
        {
            // Register ADDX/SUBX use both data fields. Exclude BCD
            // and the paired predecrement forms.
            if ((word & 63) == 0x3B || mode <= 1 && (word & 0x100) != 0 && size != 3 &&
                family != 11 && !(mode == 0 && family is 9 or 13)) return false;
            indexed = mode == 6;
            high = size != 3 || family is 8 or 12; // address operations have An in bits 11..9
        }
        // The 32-bit MULS.L result is also an input. It lives in
        // the extension word, including for an immediate multiplier.
        // Leave the double-width result and reserved formats alone.
        else if (((word & 0xFFF8) == 0x4C00 && op.Length == 4 || word == 0x4C3C && op.Length == 8) &&
            (op.ExtensionWord & 0x8FFF) == 0x0800)
        {
            int product = op.ExtensionWord >> 12;
            if (product == peer || product == reg) extension = op.ExtensionWord ^ (exchange << 12);
        }
        else if (family == 14 && size != 3) { low = true; high = (word & 32) != 0; }
        else if (family == 0 && mode == 0) high = (word & 0x100) != 0;
        else if (family == 5 && mode is 0 or 6) indexed = mode == 6;
        else if (mode == 6 && (word & 0xF1C0) == 0x41C0) indexed = true; // LEA
        else if (mode != 0 || (word & 0xFF00) is not (0x4200 or 0x4400 or 0x4600 or 0x4800 or 0x4900 or 0x4A00))
            return false;
        if (indexed)
        {
            // Only a single brief extension, with its displacement, size
            // and scale held fixed. An address index needs no renaming.
            if (op.Length != 4 || (op.ExtensionWord & 0x100) != 0) return false;
            int index = op.ExtensionWord >> 12;
            if (index == peer || index == reg) extension = op.ExtensionWord ^ (exchange << 12);
        }
        if (low && ((word & 7) == peer || (word & 7) == reg)) word ^= exchange;
        if (high && ((word >> 9 & 7) == peer || (word >> 9 & 7) == reg)) word ^= exchange << 9;
        return true;
    }

    // In a reversed expression the result register still holds the right
    // operand. Eliminate the address temporary without allocating another.
    private bool TryFoldAddressResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if (i + 2 >= code.Count || (seed.Opcode & 0xF1F8) != 0x2040 || seed.Length != 2)
            return false; // MOVEA.L Dn,An
        var operation = code[i + 1];
        var result = code[i + 2];
        int temp = seed.Opcode >> 9 & 7, left = seed.Opcode & 7, right = operation.Opcode & 7;
        if (temp == 7 || left == right || operation.Length != 2 || result.Length != 2 ||
            (operation.Opcode >> 9 & 7) != temp || (operation.Opcode & 0xF1F8) is not (0xD1C0 or 0x91C0) ||
            result.Opcode != (0x2008 | right << 9 | temp) || !CanFoldOperands(seed, operation) ||
            !CanFoldOperands(operation, result) || !flow.TryGetFacts(result.Offset, out var output) ||
            (output.LiveAddressAfter & (1 << temp)) != 0 ||
            (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return false;

        bool add = (operation.Opcode & 0xF000) == 0xD000;
        bool direct = add && (output.LiveConditionsAfter &
            (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) == 0;
        int end = result.Offset + 2;
        if (RisksLoopPadding(end, direct ? 4 : 2) ||
            _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, end)) return false;
        if (direct)
        {
            _buffer.WriteWord(seed.Offset, (ushort)(0xD080 | right << 9 | left));
            _buffer.RemoveBytes(operation.Offset, 4);
        }
        else
        {
            // MOVE restores the original NZVC after the operation.
            if ((output.LiveDataAfter & (1 << left)) != 0) return false;
            _buffer.WriteWord(seed.Offset, (ushort)((add ? 0xD080 : 0x9080) | left << 9 | right));
            _buffer.WriteWord(operation.Offset, (ushort)(0x2000 | right << 9 | left));
            _buffer.RemoveBytes(result.Offset, 2);
        }
        return true;
    }
}
