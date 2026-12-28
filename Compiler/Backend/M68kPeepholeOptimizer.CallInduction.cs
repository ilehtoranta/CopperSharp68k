/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryGetInductionEffects(M68kEmittedInstruction op, M68kInstructionDataflowFacts facts,
        out M68kInstructionEffects effects)
    {
        effects = facts.Effects;
        if (op.Kind != M68kInstructionKind.Call) return PlainOperand(op) && !effects.IsBarrier;

        return TryGetRegisterCallEffects(op, out effects);
    }

    private bool TryGetRegisterCallEffects(M68kEmittedInstruction op, out M68kInstructionEffects effects)
    {
        effects = default;
        // Only a returning direct call with explicit register effects
        // and no outstanding stack adjustment can be crossed.
        return op.IsDecoded && !op.IsNonReturning && !HasInternalLabel(op) && IsInternalLoopCall(op) &&
            _assembler.TryGetInstructionEffects(op.Offset, out effects) &&
            effects.StackDelta == 0 && effects.IndirectBranchTargets == null &&
            effects.ReadsConditions == M68kConditionCodeSet.None;
    }

    private bool IsPrivateInductionLoop(IReadOnlyList<M68kEmittedInstruction> code, int first,
        M68kInstructionDataflow flow, int start, M68kEmittedInstruction back, BranchFixup repeat)
    {
        int exit = back.Offset + back.Length;
        return !HasInternalLabel(back) && !HasAddressFixup(back) &&
            !_assembler.TryGetInstructionEffects(back.Offset, out _) &&
            !_assembler.HasRequestedAlignmentInRange(code[first].Offset + 1, exit) &&
            HasOnlyLocalEntries(code[first], code, flow.PredecessorsOf(first)) &&
            HasSingleLoopEntry(start, exit, repeat, back.Offset, back.Offset);
    }

    // Advance a private base by the stride instead of shifting the
    // same zero-based index on each trip. The offset is still available
    // across a call. No additional register or preheader is required.
    private bool TryAdvanceScaledOffset(IReadOnlyList<M68kEmittedInstruction> code, int seed,
        M68kInstructionDataflow flow)
    {
        if (seed + 7 >= code.Count || (code[seed].Opcode & 0xF1FF) != 0x7000) return false;
        int first = seed + 1, index = code[seed].Opcode >> 9 & 7;
        int copy = code[first].Opcode, temp = copy >> 9 & 7;
        if ((copy & 0xF1FF) != (0x2000 | index)) return false;
        int scale = code[first + 1].Opcode;
        int shift = scale == (0xD080 | temp << 9 | temp) ? 1 :
            (scale & 0xF1F7) == (0xE180 | temp) ? scale >> 9 & 7 : 0;
        int load = code[first + 2].Opcode, basis = load & 7, offset = load >> 9 & 7;
        var sum = code[first + 3];
        if (shift is < 1 or > 3 || (load & 0xF1F8) != 0x2000 ||
            sum.Opcode != (0xD080 | offset << 9 | temp) ||
            !RunBody.Distinct(index, temp, basis, offset) ||
            !flow.TryGetFacts(sum.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0 ||
            output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !CanRewriteRegisterWindow(code, first, first + 3, flow) || !PlainOperand(code[seed]) ||
            code[seed].Offset + 2 != code[first].Offset) return false;

        bool incremented = false;
        for (int n = first + 4; n + 1 < code.Count && n <= first + 24; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                HasInternalLabel(op) || !flow.TryGetFacts(op.Offset, out var facts)) break;
            if (op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                int exit = op.Offset + op.Length;
                if (!incremented || op.TargetOffset != code[first].Offset || !TryGetBranch(op.Offset, out var back) ||
                    code[n + 1].Offset != exit || !flow.TryGetFacts(exit, out var after) ||
                    (after.LiveDataBefore & (1 << basis)) != 0 ||
                    !IsPrivateInductionLoop(code, first, flow, code[seed].Offset, op, back)) break;
                int at = code[first].Offset;
                _buffer.WriteWord(at, load);
                _buffer.WriteWord(at + 2, 0x5080 | ((1 << shift) & 7) << 9 | basis);
                _buffer.RemoveBytes(at + 4, 4);
                return true;
            }
            if (!TryGetInductionEffects(op, facts, out var effects)) break;
            if (((effects.UsesData | effects.DefinesData) & (1 << basis)) != 0) break;
            if ((effects.DefinesData & (1 << index)) == 0) continue;
            if (incremented || op.Opcode != (0x5280 | index)) break;
            incremented = true;
        }
        return false;
    }

    // Once the index is used only to form a call argument, advance
    // its initial value instead. Count the same trips with DBRA, leaving
    // the call, memory references and their relative order intact.
    private bool TryCountCallArguments(IReadOnlyList<M68kEmittedInstruction> code, int last,
        M68kInstructionDataflow flow)
    {
        var back = code[last];
        if (last < 6 || last + 1 >= code.Count || back.Kind != M68kInstructionKind.ConditionalBranch ||
            (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500 or 0x6F00 or 0x6300) ||
            back.TargetOffset is not int head || head >= back.Offset || back.Offset - head > 120 ||
            !TryGetBranch(back.Offset, out var repeat) || !TryGetInstructionIndex(code, head, out int first) ||
            first < 1 || first + 4 >= last) return false;

        var seed = code[first - 1];
        var compare = code[last - 1];
        int counter = seed.Opcode >> 9 & 7, step = last - 2;
        if ((seed.Opcode & 0xF1FF) != 0x7000 || seed.Offset + 2 != head || !PlainOperand(seed) ||
            !PlainOperand(compare) || !flow.TryGetFacts(head, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        int limit;
        if (compare.Opcode == (0x0C80 | counter) && compare.Length == 6)
            limit = unchecked((int)compare.ExtensionLong);
        else
        {
            if (!TryReadLoopLimit(code[step], out int scratch, out limit) || scratch == counter ||
                compare.Opcode != (0xB080 | counter << 9 | scratch) || !PlainOperand(code[step]) ||
                !flow.TryGetFacts(compare.Offset, out var flags) || (flags.LiveDataAfter & (1 << scratch)) != 0)
                return false;
            step--;
        }

        bool inclusive = (back.Opcode & 0xFF00) is 0x6F00 or 0x6300;
        int exit = code[last + 1].Offset, start = code[step].Offset;
        if (limit < (inclusive ? 0 : 1) || limit > (inclusive ? 127 : 128) || step < first + 3 ||
            code[step].Opcode != (0x5280 | counter) || !PlainOperand(code[step]) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            RisksLoopPadding(exit, exit - start - 4) ||
            !IsPrivateInductionLoop(code, first, flow, seed.Offset, back, repeat)) return false;

        int add = -1, used = 0, basis = -1;
        for (int n = first; n <= last; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || HasInternalLabel(op) || op.Offset + op.Length != code[n + 1].Offset) return false;
            if (n >= step) continue;
            if (n + 2 < step && code[n + 2].Kind == M68kInstructionKind.Call &&
                (op.Opcode & 0xF1F8) == 0x2000)
            {
                int argument = op.Opcode >> 9 & 7;
                int operand = code[n + 1].Opcode;
                if (operand == (0xD080 | argument << 9 | counter) ||
                    operand == (0xD040 | argument << 9 | counter))
                {
                    if (add >= 0 || !CanRewriteRegisterWindow(code, n, n + 1, flow) ||
                        !flow.TryGetFacts(code[n + 1].Offset, out var sum) ||
                        sum.LiveConditionsAfter != M68kConditionCodeSet.None ||
                        !_assembler.TryGetInstructionEffects(code[n + 2].Offset, out var call) ||
                        (call.UsesData & (1 << argument)) == 0) return false;
                    basis = op.Opcode & 7;
                    if (!RunBody.Distinct(counter, basis, argument)) return false;
                    add = ++n;
                    if (code[n].Offset + 2 != code[n + 1].Offset) return false;
                    continue;
                }
            }

            if (!flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (!TryGetInductionEffects(op, facts, out var effects)) return false;
            used |= effects.UsesData | effects.DefinesData;
        }
        if (add < 0 || ((used | after.LiveDataBefore) & ((1 << counter) | (1 << basis))) != 0) return false;

        _buffer.WriteWord(seed.Offset, seed.Opcode | (inclusive ? limit : limit - 1));
        // Preserve the high word of a word argument even at wraparound.
        _buffer.WriteWord(code[add].Offset, 0x5200 | (code[add].Opcode & 0xC0) | basis);
        _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = new BranchFixup(start, repeat.Target);
        MoveLabelsToOffset(start + 2, exit, start);
        _buffer.WriteWord(start, 0x51C8 | counter);
        _buffer.WriteWord(start + 2, 0);
        _buffer.RemoveBytes(start + 4, exit - start - 4);
        return true;
    }

    // When the updated offset and address base have no other uses,
    // carry their sum in the existing offset register. Advance it after
    // the access, removing the compensating displacement on every trip.
    private bool TryCarryStoreAddress(IReadOnlyList<M68kEmittedInstruction> code, int last,
        M68kInstructionDataflow flow)
    {
        var back = code[last];
        if (last < 6 || (back.Opcode & 0xFFF8) != 0x51C8 || back.Kind != M68kInstructionKind.Dbcc ||
            back.Length != 4 || back.TargetOffset is not int head || head >= back.Offset ||
            back.Offset - head > 96 || !TryGetBranch(back.Offset, out var repeat) ||
            !TryGetInstructionIndex(code, head, out int first) || first < 2 || first + 3 >= last) return false;

        var setup = code[first - 2];
        var seed = code[first - 1];
        var step = code[first];
        var address = code[last - 2];
        var store = code[last - 1];
        int counter = back.Opcode & 7, index = step.Opcode & 7, basis = setup.Opcode >> 9 & 7;
        int cursor = address.Opcode >> 9 & 7, source = store.Opcode & 7;
        int stride = (step.Opcode >> 9 & 7) is 0 ? 8 : step.Opcode >> 9 & 7;
        int data = (1 << basis) | (1 << index);
        int exit = back.Offset + 4;
        if ((setup.Opcode & 0xF1F0) != 0x2000 || (setup.Opcode & 15) == 15 ||
            (seed.Opcode & 0xFF80) != (0x7000 | counter << 9) || (seed.Opcode & 127) == 0 ||
            (step.Opcode & 0xF1F8) != 0x5080 || cursor == 7 ||
            address.Opcode != (0x2040 | cursor << 9 | basis) || store.Length != 4 ||
            (store.Opcode >> 12) is not (1 or 2 or 3) || (store.Opcode & 0xFF8) != (0x180 | cursor << 9) ||
            store.ExtensionWord != (index << 12 | 0x0800 | (256 - stride)) ||
            !RunBody.Distinct(counter, index, basis, source) ||
            !flow.TryGetFacts(head, out var start) || start.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !flow.TryGetFacts(back.Offset, out var latch) || latch.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & data) != 0 ||
            !flow.TryGetFacts(store.Offset, out var access) || (access.LiveAddressAfter & (1 << cursor)) != 0 ||
            RisksLoopPadding(exit, 2) ||
            !IsPrivateInductionLoop(code, first, flow, setup.Offset, back, repeat)) return false;

        // If the original base is itself a disposable address register,
        // try to keep the cursor there. A call may list it as ABI scratch
        // even when a short, register-only leaf never touches it.
        bool direct = cursor < 2 && (setup.Opcode & 15) == (8 | cursor) &&
            (after.LiveAddressBefore & (1 << cursor)) == 0;
        int call = -1;
        for (int n = first - 2; n <= last; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || HasInternalLabel(op) || op.Offset + op.Length != code[n + 1].Offset)
                return false;
            if (n == last) break;
            if (n <= first || n >= last - 2)
            {
                if (!PlainOperand(op)) return false;
                continue;
            }
            if (!flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (!TryGetInductionEffects(op, facts, out var effects)) return false;
            if (((effects.UsesData | effects.DefinesData) & data) != 0 ||
                (effects.DefinesData & (1 << counter)) != 0) return false;
            if ((effects.UsesAddress & (1 << cursor)) != 0) direct = false;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (call >= 0) direct = false;
                call = n;
            }
            else if ((effects.DefinesAddress & (1 << cursor)) != 0) direct = false;
        }

        if (direct && first >= 3 && call >= 0 && code[call].TargetOffset is int callee &&
            _assembler.TryGetInstructionEffects(code[call].Offset, out var abi) &&
            (code[first - 3].Opcode & 0xFFF8) == (0x2000 | index << 9) &&
            CanRewriteRegisterWindow(code, first - 3, first - 2, flow) &&
            IsDataRegisterLeaf(callee))
        {
            // Replace the two setup copies with ADDA.L and keep A0/A1
            // live across the call. The low word of the DBRA counter and
            // the stored value are independent of this cursor.
            var origin = code[first - 3];
            _assembler.SetInstructionEffects(code[call].Offset,
                abi with { DefinesAddress = (ushort)(abi.DefinesAddress & ~(1 << cursor)) });
            _buffer.WriteWord(origin.Offset, 0xD1C0 | cursor << 9 | (origin.Opcode & 7));
            _buffer.WriteWord(address.Offset, store.Opcode & ~0x100);
            _buffer.WriteWord(store.Offset, (step.Opcode & ~7) | 8 | cursor);
            MoveLabelsToOffset(store.Offset + 2, back.Offset, back.Offset);
            _buffer.RemoveBytes(store.Offset + 2, 2);
            _buffer.RemoveBytes(head, 2);
            MoveLabelsToOffset(setup.Offset, seed.Offset, origin.Offset);
            _buffer.RemoveBytes(setup.Offset, 2);
            return true;
        }

        _buffer.WriteWord(setup.Offset, 0xD080 | index << 9 | (setup.Opcode & 15));
        _buffer.WriteWord(address.Offset, 0x2040 | cursor << 9 | index);
        _buffer.WriteWord(store.Offset, store.Opcode & ~0x100);
        _buffer.WriteWord(store.Offset + 2, step.Opcode);
        _buffer.RemoveBytes(head, 2);
        return true;
    }

    private bool IsDataRegisterLeaf(int target, int allowedData = 255)
    {
        var ops = GetCallTargetInstructions(target, out int end);
        if (ops == null || !TryGetInstructionIndex(ops, target, out int first)) return false;
        for (int n = first; n < ops.Count && n - first <= 12; n++)
        {
            var op = ops[n];
            if (!op.IsDecoded || op.Offset != target || op.Offset + op.Length > end) break;
            if (op.Opcode == 0x4E75) return op.Offset + 2 == end;
            if (op.Kind != M68kInstructionKind.Normal || _assembler.TryGetInstructionEffects(op.Offset, out _))
                break;
            var effects = M68kInstructionDataflow.GetEffects(op);
            if (effects.IsBarrier || ((effects.UsesData | effects.DefinesData) & ~allowedData) != 0 ||
                (effects.UsesAddress | effects.DefinesAddress) != 0 ||
                effects.ReadsMemory != M68kMemorySet.None || effects.WritesMemory != M68kMemorySet.None) break;
            target += op.Length;
        }
        return false;
    }

    // Store low words of f(y + i) where f is a private leaf computing
    // (x << k) + b. In arithmetic modulo 2^16 each subsequent result
    // differs by exactly 2^k. Reuse the two scratch registers released
    // by the call for the value and trip count.
    private bool TryAdvanceShiftedResult(IReadOnlyList<M68kEmittedInstruction> code, int last,
        M68kInstructionDataflow flow)
    {
        var back = code[last];
        if ((back.Opcode & 0xFFF8) != 0x51C8 || last < 8 || last + 1 >= code.Count ||
            back.Length != 4 || back.Kind != M68kInstructionKind.Dbcc ||
            back.TargetOffset != code[last - 5].Offset || !TryGetBranch(back.Offset, out var repeat) ||
            _assembler.InductionHelpers.Count == 0) return false;

        int first = last - 5, counter = back.Opcode & 7;
        var copy = code[first - 3];
        var baseAdd = code[first - 2];
        var seed = code[first - 1];
        var argument = code[first];
        var increment = code[first + 1];
        var call = code[first + 2];
        var store = code[first + 3];
        var step = code[first + 4];
        int value = copy.Opcode & 7, saved = copy.Opcode >> 9 & 7, address = store.Opcode >> 9 & 7;
        int exit = back.Offset + 4;
        if ((copy.Opcode & 0xF1FE) != 0x2000 || saved < 2 || counter < 2 || saved == counter ||
            (baseAdd.Opcode & 0xFFF8) != (0xD1C0 | address << 9) || (baseAdd.Opcode & 7) == saved ||
            (seed.Opcode & 0xFF80) != (0x7000 | counter << 9) || (seed.Opcode & 127) == 0 ||
            argument.Opcode != (0x2000 | saved) ||
            increment.Opcode != (0x5280 | saved) && increment.Opcode != (0x5240 | saved) ||
            call.Kind != M68kInstructionKind.Call || call.TargetOffset is not int target ||
            store.Opcode != (0x3080 | address << 9) || address == 7 ||
            (step.Opcode & 0xF1FF) != (0x5088 | address) || code[last + 1].Offset != exit ||
            !flow.TryGetFacts(call.Offset, out var facts) || !TryGetInductionEffects(call, facts, out var abi) ||
            abi.UsesData != 1 || (abi.UsesAddress & 3) != 0 ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (3 | 1 << saved | 1 << counter)) != 0 ||
            !IsPrivateInductionLoop(code, first, flow, copy.Offset, back, repeat) ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, argument.Offset)) return false;
        for (int n = first - 3; n < last; n++)
            if (code[n].Offset + code[n].Length != code[n + 1].Offset ||
                n != first + 2 && !PlainOperand(code[n])) return false;

        if (!IsPrivateHelperCall(call) ||
            !TryReadShiftedResult(target, out int shift, out int bias)) return false;
        int delta = 1 << shift;
        int count = value ^ 1;
        int at = copy.Offset;
        int head = at + (bias == 0 ? 6 : 8);
        int size = head - at + (delta <= 8 ? 4 : 6);
        int saving = step.Offset - at - size;
        // A short BSR could otherwise occupy only two bytes.
        if (saving < call.Length - 2 || RisksLoopPadding(exit, saving)) return false;
        // A two-byte change to an aligned header may need padding.
        // Require an enclosing pair of dispensable data-register saves
        // when even a short BSR would otherwise leave no margin.
        if (head != argument.Offset && saving < call.Length &&
            _assembler.HasRequestedAlignmentInRange(argument.Offset, argument.Offset + 1) &&
            (first < 4 || code[first - 4].Opcode != 0x48E7 || code[last + 1].Opcode != 0x4CDF ||
             (code[last + 1].ExtensionWord & ~0xFC) != 0)) return false;

        _buffer.Branches.RemoveAll(b => b.OpcodeOffset == call.Offset);
        _buffer.Addresses.RemoveAll(a => a.Offset == call.Offset + 2);
        _buffer.InstructionEffectOverrides.Remove(call.Offset);
        MoveLabelsToOffset(at + 2, argument.Offset, at);
        MoveLabelsToOffset(argument.Offset, step.Offset, head);
        _buffer.WriteWord(at, baseAdd.Opcode);
        _buffer.WriteWord(at + 2, 0xE148 | (shift & 7) << 9 | value);
        if (bias != 0) _buffer.WriteWord(at + 4, bias | value);
        _buffer.WriteWord(head - 2, 0x7000 | count << 9 | (seed.Opcode & 127));
        _buffer.WriteWord(head, store.Opcode | value);
        if (delta <= 8)
            _buffer.WriteWord(head + 2, 0x5040 | (delta & 7) << 9 | value);
        else
        {
            _buffer.WriteWord(head + 2, 0x0640 | value);
            _buffer.WriteWord(head + 4, delta);
        }
        _buffer.WriteWord(back.Offset, 0x51C8 | count);
        if (saving > 0) _buffer.RemoveBytes(at + size, saving);
        return true;
    }

    private bool TryReadShiftedResult(int target, out int shift, out int bias)
    {
        shift = bias = 0;
        var ops = GetCallTargetInstructions(target, out int end);
        if (ops == null || !TryGetInstructionIndex(ops, target, out int n) || n + 1 >= ops.Count)
            return false;
        var scale = ops[n++];
        if (!PlainOperand(scale) || (scale.Opcode & 0xF1F7) is not (0xE140 or 0xE180)) return false;
        shift = (scale.Opcode >> 9 & 7) is 0 ? 8 : scale.Opcode >> 9 & 7;
        target += 2;
        if ((ops[n].Opcode & 0xF0FF) is 0x5040 or 0x5080)
        {
            if (ops[n].Offset != target || !PlainOperand(ops[n])) return false;
            bias = (ops[n++].Opcode & 0xF00) | 0x5040;
            target += 2;
        }
        if (n < ops.Count && ops[n].Opcode == 0x0280 && ops[n].ExtensionLong == 65535)
        {
            if (ops[n].Offset != target || !PlainOperand(ops[n++])) return false;
            target += 6;
        }
        return n < ops.Count && target + 2 == end && ops[n].Offset == target &&
            ops[n].IsDecoded && ops[n].Opcode == 0x4E75;
    }

    private bool IsPrivateHelperCall(M68kEmittedInstruction call)
    {
        string? helper = call.Opcode == 0x4EB9
            ? _buffer.Addresses.FirstOrDefault(a => a.Offset == call.Offset + 2).Target
            : TryGetBranch(call.Offset, out var branch) ? branch.Target : null;
        return helper != null && _assembler.InductionHelpers.Contains(helper);
    }
}
