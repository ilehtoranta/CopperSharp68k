/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private sealed record GuardedReduction(int Result, int Inputs, List<int> Setup,
        List<int> Test, int Condition, List<int> Update, List<int>? Finish = null);

    // The emitter places the increment before the test. Both the skip
    // and the back edge target it. Keep the update conditional, with
    // both paths reaching the same DBRA.
    private bool TryFoldGuardedReduction(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, M68kInstructionDataflow flow)
    {
        var jump = code[start + 1];
        var step = code[start + 2];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != code[start + 3].Offset ||
            step.Opcode != (0x5280 | index) || !TryGetBranch(jump.Offset, out var initial)) return false;

        int at = start + 3, operand = index, bound = -1;
        if (TryReadLoopLimit(code[at], out int limit, out int count))
        {
            if (index >= 8 || limit == index || code[++at].Opcode != (0xB080 | index << 9 | limit)) return false;
        }
        else if (index < 8 && code[at].Opcode == (0x0C80 | index)) count = (int)code[at].ExtensionLong;
        else
        {
            if ((code[at].Opcode & 0xF1FF) == (0x2000 | index))
            {
                operand = code[at++].Opcode >> 9 & 7;
                if (operand == index) return false;
            }
            bound = code[at].Opcode & 7;
            if (operand >= 8 || code[at].Opcode != (0xB080 | operand << 9 | bound) ||
                bound == index || bound == operand || !HasUnsignedWordBound(code, start, bound, flow, out _, 16))
                return false;
        }
        if (bound < 0 && count is <= 0 or > 65536) return false;
        var done = code[++at];
        int begin = code[start].Offset, first = at + 1;
        if ((done.Opcode & 0xFF00) is not (0x6C00 or 0x6400) || done.TargetOffset is not { } exit ||
            exit <= done.Offset || exit - done.Offset > 112 || !TryGetBranch(done.Offset, out var stop) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int end = InstructionIndexAtOrAfter(code, exit);
        if (end < first + 4 || end >= code.Count || code[end].Offset != exit) return false;
        var back = code[end - 1];
        if ((back.Opcode & 0xFF00) != 0x6000 || back.TargetOffset != step.Offset ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, exit, repeat, jump.Offset, back.Offset)) return false;

        int skip = -1, written = 0, beforeUpdate = 0;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == start + 1 || i == at || i == end - 1) continue;
            if (i >= first && op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                if (skip >= 0 || (op.Opcode & 0xF000) != 0x6000 || op.TargetOffset != step.Offset) return false;
                skip = i;
                beforeUpdate = written;
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if (i >= first && (defs & (1 << index)) != 0) return false;
            written |= defs;
        }
        if (skip <= first || skip >= end - 2 || !TryGetBranch(code[skip].Offset, out var bypass)) return false;
        int pos = first;
        if (!TryStreamPointer(code, ref pos, skip, index, out var input) || input.Offset != 0 ||
            input.Stride is not (1 or 2 or 4) || pos >= skip) return false;
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        int baseBit = 1 << input.Base;
        int boundBit = bound < 0 ? 0 : 1 << bound;
        if ((written & (baseBit | boundBit)) != 0 || (live & (1 << index)) != 0) return false;
        int cursor = input.Base >= 8 && (live & baseBit) == 0 ? input.Base - 8 : input.Cursor;
        var plan = PlanExtremum(code, start, pos, skip, end - 1, index, input, cursor)
            ?? PlanConditionalCount(code, start, pos, skip, end - 1, input, cursor, count);
        if (plan is null || (beforeUpdate & (1 << plan.Result)) != 0 ||
            (written & (plan.Inputs | (live & ~(1 << plan.Result)))) != 0) return false;
        int reserved = live | plan.Inputs | baseBit | (1 << plan.Result) | (1 << index);
        int counter = bound >= 0 && (reserved & boundBit) == 0 ? bound : index;
        if (counter >= 8 || (input.Scratch & (reserved >> 8)) != 0) return false;
        // A brief indexed load can advance its own An only if that base
        // is private to the loop. Otherwise use the original scratch.
        if (input.Scratch == 0 && ((live | plan.Inputs) & baseBit) != 0) return false;
        int cursorSetup = input.Base == cursor + 8 ? 0 : 0x2040 | cursor << 9 | input.Base;
        int seed = bound < 0 ? count <= 128 ? 2 : 4 : counter == bound ? 6 : 8;
        int words = plan.Setup.Count + plan.Test.Count + plan.Update.Count + (plan.Finish?.Count ?? 0);
        if (seed + (cursorSetup == 0 ? 0 : 2) + 2 * words + 8 > exit - begin) return false;

        MoveLabelsToOffset(begin + 2, exit, begin);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(stop);
        _buffer.Branches.Remove(bypass);
        _buffer.Branches.Remove(repeat);
        at = begin;
        if (bound >= 0)
        {
            if (counter != bound) Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Branches.Add(new(at, stop.Target));
            Write(0x6500); Write(0);
        }
        else if (count <= 128) Write(0x7000 | counter << 9 | (count - 1));
        else { Write(0x303C | counter << 9); Write(count - 1); }
        if (cursorSetup != 0) Write(cursorSetup);
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[initial.Target] = at;
        foreach (int word in plan.Test) Write(word);
        _buffer.Branches.Add(new(at, bypass.Target));
        Write(0x6000 | plan.Condition << 8); Write(0);
        foreach (int word in plan.Update) Write(word);
        _buffer.Labels[bypass.Target] = at;
        _buffer.Branches.Add(new(at, initial.Target, CanRelaxToShort: false));
        Write(0x51C8 | counter); Write(0);
        if (plan.Finish != null)
            foreach (int word in plan.Finish) Write(word);
        if (at < exit) _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    private GuardedReduction? PlanExtremum(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, int index, StreamPointer input, int cursor)
    {
        int condition = code[skip].Opcode >> 8 & 15;
        if (condition is not (2 or 3 or 4 or 5 or 12 or 13 or 14 or 15) || at >= skip - 1) return null;
        int compare = code[skip - 1].Opcode;
        if ((compare & 0xF1F8) != 0xB080) return null;
        int left = compare >> 9 & 7, right = compare & 7;
        int size = input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        bool cleared = code[at].Opcode == (0x7000 | left << 9);
        if (cleared) at++;
        int sample = code[at].Opcode >> 9 & 7;
        if (at >= skip - 1 || code[at++].Opcode != (size | sample << 9 | input.LoadMode) ||
            sample == right || left == right) return null;
        int result = right;
        if (at < skip - 1 && (code[at].Opcode & 0xFFF8) == (0x2000 | right << 9))
            result = code[at++].Opcode & 7;
        bool signed = false;
        if (input.Stride == 4 || cleared)
        {
            if (left != sample) return null;
        }
        else if (at + 2 == skip - 1 && code[at].Opcode == (0x7000 | left << 9))
        {
            if (left == sample || code[at + 1].Opcode != (size | left << 9 | sample)) return null;
            at += 2;
        }
        else
        {
            if (left != sample && code[at++].Opcode != (0x2000 | left << 9 | sample)) return null;
            if (!SignExtends(at, skip - 1, left)) return null;
            signed = true;
            at = skip - 1;
        }
        if (at != skip - 1) return null;
        at = skip + 1;
        bool reload = !AssignSample(at, sample);
        if (reload)
        {
            // Preserve a second source read on the winning path. The
            // postincrement has already advanced the cursor by one element.
            if (!TryStreamPointer(code, ref at, end, index, out var second) || at >= end ||
                second.Base != input.Base || second.Stride != input.Stride || second.Offset != 0) return null;
            if (input.Stride < 4 && !signed && code[at].Opcode == (0x7000 | result << 9))
            {
                if (at + 2 != end || code[at + 1].Opcode != (size | result << 9 | second.LoadMode)) return null;
            }
            else
            {
                int reg = code[at].Opcode >> 9 & 7;
                if (code[at++].Opcode != (size | reg << 9 | second.LoadMode)) return null;
                if (reg == result)
                {
                    if (signed ? !SignExtends(at, end, reg) : input.Stride != 4 || at != end) return null;
                }
                else if (!AssignSample(at, reg)) return null;
            }
        }

        // A seed in the sample range keeps every subsequent result in
        // range. Compare unsigned low bits with the corresponding Bcc.
        // Sign-extend a narrow result only on the nonempty exit.
        if (input.Stride < 4 && (!signed || condition >= 12) &&
            TryReductionSeed(code, start, result, out int seed) &&
            (signed ? seed == (input.Stride == 1 ? (sbyte)seed : (short)seed) :
                seed >= 0 && seed <= (input.Stride == 1 ? 255 : 65535)))
        {
            if (!signed && condition >= 12) condition = condition switch { 12 => 4, 13 => 5, 14 => 2, _ => 3 };
            int cmp = 0xB000 | sample << 9 | (input.Stride == 2 ? 0x40 : 0) | result;
            int move = size | result << 9;
            return new(result, 0, [], [size | sample << 9 | 0x18 | cursor, cmp], condition,
                reload ? [move | 0x28 | cursor, (-input.Stride) & 65535] : [move | sample],
                signed ? Extensions(result) : null);
        }

        // Keep full-width comparisons for arbitrary initial values. A
        // narrow unsigned load only needs one clear before the loop.
        var setup = new List<int>();
        if (input.Stride < 4 && !signed) setup.Add(0x7000 | left << 9);
        var test = new List<int> { size | left << 9 | 0x18 | cursor };
        if (signed) test.AddRange(Extensions(left));
        test.Add(0xB080 | left << 9 | result);
        var update = new List<int>();
        if (!reload) update.Add(0x2000 | result << 9 | left);
        else
        {
            if (input.Stride < 4 && !signed) update.Add(0x7000 | result << 9);
            update.AddRange([size | result << 9 | 0x28 | cursor, (-input.Stride) & 65535]);
            if (signed) update.AddRange(Extensions(result));
        }
        return new(result, 0, setup, test, condition, update);

        bool AssignSample(int pos, int reg)
        {
            if (pos >= end) return false;
            if (signed || input.Stride == 4)
                return code[pos].Opcode == (0x2000 | result << 9 | reg) &&
                    (signed ? SignExtends(pos + 1, end, result) : pos + 1 == end);
            return pos + 2 == end && reg != result && code[pos].Opcode == (0x7000 | result << 9) &&
                code[pos + 1].Opcode == (size | result << 9 | reg);
        }

        bool SignExtends(int pos, int limit, int reg) =>
            pos + (input.Stride == 1 ? 2 : 1) == limit &&
            (input.Stride != 1 || code[pos].Opcode == (0x4880 | reg)) && code[limit - 1].Opcode == (0x48C0 | reg);

        List<int> Extensions(int reg) => input.Stride == 1 ? [0x4880 | reg, 0x48C0 | reg] : [0x48C0 | reg];
    }

    private GuardedReduction? PlanConditionalCount(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, StreamPointer input, int cursor, int count)
    {
        int increment = code[end - 1].Opcode, result = increment & 15;
        if (end != skip + 2 || (increment & 0xFFF0) != 0x5280 || result == 15) return null;
        int sample = code[at].Opcode >> 9 & 7;
        int move = input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        int size = input.Stride switch { 1 => 0, 2 => 0x40, _ => 0x80 };
        if (code[at++].Opcode != (move | sample << 9 | input.LoadMode)) return null;
        int condition = code[skip].Opcode >> 8 & 15;
        // A zero-initialized match count cannot overflow a word for
        // runtime word bounds or fixed bounds through 65535.
        if (result < 8 && count <= 65535 && TryReductionSeed(code, start, result, out int seed) && seed == 0)
            increment = 0x5240 | result;
        int test = 0x4A18 | size | cursor;
        if (at == skip || at + 1 == skip && code[at].Opcode == (0x4A00 | size | sample))
            return new(result, 0, [], [test], condition, [increment]);

        int compare = code[skip - 1].Opcode;
        if ((compare & 0xFFF8) != (0xB000 | size | sample << 9)) return null;
        int threshold = compare & 7;
        if (threshold == sample) return null;
        var setup = new List<int>();
        if (at + 2 == skip)
        {
            int copy = code[at++].Opcode;
            if ((copy & 0xFFF8) == (move | threshold << 9)) threshold = copy & 7;
            else if ((copy & 0xFF00) == (0x7000 | threshold << 9))
            {
                // Unsigned byte > 127 is exactly a set sign bit.
                if (size == 0 && (copy & 255) == 127 && condition is 2 or 3)
                    return new(result, 0, [], [test], condition == 3 ? 10 : 11, [increment]);
                setup.Add(copy);
            }
            else return null;
        }
        if (at + 1 != skip) return null;
        // CMP reads memory as its source, so reverse the comparison.
        // Conditions that only observe V or N cannot be swapped.
        int reversed = condition switch
        {
            2 => 5, 3 => 4, 4 => 3, 5 => 2, 6 or 7 => condition,
            12 => 15, 13 => 14, 14 => 13, 15 => 12, _ => -1
        };
        if (reversed < 0) return null;
        int inputs = setup.Count == 0 ? 1 << threshold : 0;
        return new(result, inputs, setup, [0xB018 | size | threshold << 9 | cursor], reversed, [increment]);
    }

    private bool TryReductionSeed(IReadOnlyList<M68kEmittedInstruction> code, int start, int reg, out int value)
    {
        value = 0;
        if (start == 0) return false;
        var seed = code[start - 1];
        int end = code[start].Offset + 2;
        if (seed.Opcode == (0x203C | reg << 9)) value = unchecked((int)seed.ExtensionLong);
        else if ((seed.Opcode & 0xFF00) == (0x7000 | reg << 9)) value = unchecked((sbyte)seed.Opcode);
        else return false;
        return seed.IsDecoded && seed.Offset + seed.Length == code[start].Offset &&
            !HasInternalLabel(seed) && !HasAddressFixup(seed) && !_assembler.TryGetInstructionEffects(seed.Offset, out _) &&
            !HasNamedEntry(seed.Offset, end) && !_assembler.HasReturnAddressInRange(seed.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(seed.Offset, end, allowUnreferencedMarkers: true);
    }
}
