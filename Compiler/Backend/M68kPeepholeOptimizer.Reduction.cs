/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private sealed record GuardedReduction(int Result, int Inputs, List<int> Setup,
        List<int> Test, int Condition, List<int> Update, List<int>? Finish = null,
        FirstExtremum? First = null, int ExtraResults = 0, int Restored = 0, int Advance = 0,
        bool FullCounter = false, bool SharedCount = false);

    private sealed record FirstExtremum(int Result, BranchFixup Branch, int Condition,
        int Move, int NextCompare);

    // The emitter places the increment before the test. Both the skip
    // and the back edge target it. Keep the update conditional, with
    // both paths reaching the same DBRA.
    private bool TryFoldGuardedReduction(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, M68kInstructionDataflow flow)
    {
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target < code[start + 3].Offset || target - jump.Offset > 64 ||
            !TryGetBranch(jump.Offset, out var initial)) return false;
        int test = InstructionIndexAtOrAfter(code, target);
        if (test + 2 >= code.Count || code[test].Offset != target) return false;
        var step = code[test - 1];
        bool split = test != start + 3;
        if (step.Opcode != (0x5280 | index)) return false;

        int at = test, operand = index, bound = -1;
        if ((code[at].Opcode & 0xF1FF) == (0x2000 | index))
        {
            operand = code[at++].Opcode >> 9 & 7;
            if (operand == index || at + 2 >= code.Count) return false;
        }
        if (TryReadLoopLimit(code[at], out int limit, out int count))
        {
            // MOVEQ #127 plus ADDQ.W materializes limits 128..135
            // on targets where that pair is cheaper than MOVE.L.
            if (count == 127 && at + 3 < code.Count &&
                (code[at + 1].Opcode & 0xF1FF) == (0x5040 | limit))
            {
                int add = code[++at].Opcode >> 9 & 7;
                count += add == 0 ? 8 : add;
            }
            if (operand >= 8 || limit == index || limit == operand ||
                code[++at].Opcode != (0xB080 | operand << 9 | limit)) return false;
        }
        else if (index < 8 && code[at].Opcode == (0x0C80 | index))
        {
            if (operand != index && (!flow.TryGetFacts(code[test].Offset, out var copy) ||
                (copy.LiveDataAfter & (1 << operand)) != 0)) return false;
            count = (int)code[at].ExtensionLong;
        }
        else
        {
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
        if ((back.Opcode & 0xFF00) != 0x6000 || !split && back.TargetOffset != step.Offset ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, exit, repeat, jump.Offset, back.Offset)) return false;

        int skip = -1, other = -1, written = 0, beforeUpdate = 0;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == start + 1 || i == at || i == end - 1) continue;
            if (op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                if ((op.Opcode & 0xF000) != 0x6000) return false;
                if (op.TargetOffset != step.Offset)
                {
                    if (other >= 0 || i < first) return false;
                    other = i;
                    continue;
                }
                if (skip >= 0) return false;
                skip = i;
                beforeUpdate = written;
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if (i != start && i != test - 1 && (defs & (1 << index)) != 0) return false;
            written |= defs;
        }
        bool splitIndex = split && test == start + 4 && skip < 0 && other > first;
        if (splitIndex) skip = other;
        if (skip < 0 || skip >= end - 2 || !TryGetBranch(code[skip].Offset, out var bypass)) return false;
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        int pos = first;
        if (split)
        {
            if (!splitIndex && (other <= first || skip <= start + 2 || skip >= test - 1)) return false;
            pos++; // Saved first result, verified by the selected plan.
        }
        else if (skip <= first || other >= skip) return false;
        int limitRead = other < 0 ? skip : other;
        if (!TryStreamPointer(code, ref pos, limitRead, index, out var input) || input.Offset != 0 ||
            input.Stride is not (1 or 2 or 4) || pos >= limitRead) return false;
        int baseBit = 1 << input.Base;
        int boundBit = bound < 0 ? 0 : 1 << bound;
        if ((written & baseBit) != 0 || (live & (1 << index)) != 0) return false;
        int cursor = input.Base >= 8 && (live & baseBit) == 0 ? input.Base - 8 : input.Cursor;
        GuardedReduction? plan;
        if (splitIndex)
            plan = PlanSplitIndex(code, start, first, pos, skip, end - 1, index, input, cursor,
                bound, count, live, flow);
        else if (other >= 0)
            plan = PlanExtremaPair(code, start, test, first, pos, other, skip, end - 1, input, cursor, flow);
        else
            plan = PlanExtremum(code, start, pos, skip, end - 1, index, input, cursor)
                ?? PlanWinningIndex(code, start, pos, skip, end - 1, index, input, cursor,
                    bound, count, live, beforeUpdate)
                ?? PlanGuardedSum(code, start, pos, skip, end - 1, index, input, cursor, count, flow)
                ?? PlanConditionalCount(code, start, pos, skip, end - 1, input, cursor, count)
                ?? PlanConditionalUpdate(code, pos, skip, end - 1, input, cursor, index)
                ?? PlanFilteredStore(code, start, pos, skip, end - 1, input, cursor, index, live, beforeUpdate);
        if (plan is null) return false;
        int result = plan.Result < 0 ? 0 : 1 << plan.Result;
        if ((beforeUpdate & result) != 0) return false;
        int results = result | plan.ExtraResults | (plan.First is { } one ? 1 << one.Result : 0);
        if ((written & ~plan.Restored & (boundBit | plan.Inputs | (live & ~results))) != 0) return false;
        int reserved = live | plan.Inputs | baseBit | results | (1 << index);
        int counter = bound >= 0 && (reserved & boundBit) == 0 ? bound : index;
        if (counter >= 8 || (input.Scratch & (reserved >> 8)) != 0) return false;
        // A brief indexed load can advance its own An only if that base
        // is private to the loop. Otherwise use the original scratch.
        if (input.Scratch == 0 && ((live | plan.Inputs) & baseBit) != 0) return false;
        int cursorSetup = input.Base == cursor + 8 ? 0 : 0x2040 | cursor << 9 | input.Base;
        // DBRA observes only the low word. In a shared index plan
        // the initial value and its matching sentinel are built together.
        bool quickSeed = count is <= 128 or >= 65409;
        int seed = plan.SharedCount ? 0 : bound < 0 ? quickSeed ? 2 : plan.FullCounter ? 6 : 4 :
            counter == bound ? 6 : 8;
        int words = plan.Setup.Count + plan.Test.Count + plan.Update.Count + (plan.Finish?.Count ?? 0);
        if (plan.First != null) words += 4;
        if (plan.Advance != 0) words++;
        if (seed + (cursorSetup == 0 ? 0 : 2) + 2 * words + 8 > exit - begin) return false;

        FoldExtremaDifference(code, end, at, plan, flow, out bool branchToSubtract);
        MoveLabelsToOffset(begin + 2, exit, begin);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(stop);
        _buffer.Branches.Remove(bypass);
        _buffer.Branches.Remove(repeat);
        at = begin;
        // The base can arrive in D0. Install it before sharing the
        // initial count with the final index subtraction.
        if (plan.SharedCount && cursorSetup != 0) Write(cursorSetup);
        if (bound >= 0)
        {
            if (counter != bound) Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Branches.Add(new(at, stop.Target));
            Write(0x6500); Write(0);
        }
        else if (!plan.SharedCount)
        {
            if (quickSeed) Write(0x7000 | counter << 9 | ((count - 1) & 255));
            else if (plan.FullCounter)
            {
                Write(0x203C | counter << 9);
                Write(0); Write(count - 1);
            }
            else { Write(0x303C | counter << 9); Write(count - 1); }
        }
        if (!plan.SharedCount && cursorSetup != 0) Write(cursorSetup);
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[initial.Target] = at;
        foreach (int word in plan.Test) Write(word);
        if (plan.First is { } part)
        {
            _buffer.Branches.Remove(part.Branch);
            _buffer.Branches.Add(new(at, part.Branch.Target));
            Write(0x6000 | part.Condition << 8); Write(0);
            Write(part.Move);
            _buffer.Labels[part.Branch.Target] = at;
            Write(part.NextCompare);
        }
        _buffer.Branches.Add(new(at, bypass.Target));
        Write(0x6000 | plan.Condition << 8); Write(0);
        foreach (int word in plan.Update) Write(word);
        _buffer.Labels[bypass.Target] = at;
        if (plan.Advance != 0) Write(plan.Advance);
        _buffer.Branches.Add(new(at, initial.Target, CanRelaxToShort: false));
        Write(0x51C8 | counter); Write(0);
        if (plan.Finish != null)
            foreach (int word in plan.Finish) Write(word);
        if (branchToSubtract && bound >= 0) _buffer.Labels[stop.Target] = at - 2;
        if (at < exit) _buffer.RemoveBytes(at, exit - at);
        if (plan.FullCounter && bound >= 0 && counter != bound && input.Base != bound &&
            (live & boundBit) == 0)
            DropWinningLengthMask(code, start, bound, flow);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    // Narrow extrema have a checked seed on the empty edge and samples
    // of the same width on the nonempty edge. Keep only the extensions
    // that the final difference needs. The common consumer must belong
    // exclusively to this loop, including any label-plus-offset references.
    private void FoldExtremaDifference(IReadOnlyList<M68kEmittedInstruction> code, int end,
        int guard, GuardedReduction plan, M68kInstructionDataflow flow, out bool branchToSubtract)
    {
        branchToSubtract = false;
        if (plan.First is not { } first || plan.Finish is not { Count: 2 or 4 } finish ||
            !PlainOperand(code[end]) || code[end].Length != 2 ||
            !flow.TryGetFacts(code[end].Offset, out var output) ||
            (output.LiveDataAfter & (1 << first.Result)) != 0 ||
            flow.PredecessorsOf(end) is not [var prior] || prior != guard ||
            !HasOnlyLocalEntries(code[end], code, flow.PredecessorsOf(end)) ||
            _assembler.HasReturnAddressInRange(code[end].Offset, code[end].Offset + 2)) return;
        int left = plan.Result, right = first.Result;
        if (left is >= 8 and < 15 && finish.Count == 2 && finish[0] == (0x48C0 | right) &&
            (finish[1] & 0xFFF8) == (0x3040 | (left - 8) << 9) &&
            code[end].Opcode == (0x91C0 | (left - 8) << 9 | right))
        {
            // SUBA.W sign-extends the other operand.
            finish.RemoveAt(0);
            _buffer.WriteWord(code[end].Offset, 0x90C0 | (left - 8) << 9 | right);
            return;
        }
        // The difference of two signed bytes fits a signed word. An EXT.L
        // after SUB.W replaces both long extensions on the 68000.
        if (left >= 8 || finish.Count != 4 || finish[0] != (0x4880 | right) ||
            finish[1] != (0x48C0 | right) || finish[2] != (0x4880 | left) ||
            finish[3] != (0x48C0 | left) || code[end].Opcode != (0x9080 | left << 9 | right) ||
            output.LiveConditionsAfter != M68kConditionCodeSet.None) return;
        finish.RemoveAt(3);
        finish.RemoveAt(1);
        finish.Add(0x9040 | left << 9 | right);
        _buffer.WriteWord(code[end].Offset, 0x48C0 | left);
        branchToSubtract = true;
    }

    // Two independent comparisons of a single sample. In the split layout
    // the first successful update and the entire second comparison precede
    // the increment. Its second accumulator lives in An between iterations.
    private GuardedReduction? PlanExtremaPair(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int test, int first, int at, int other, int skip, int end,
        StreamPointer input, int cursor, M68kInstructionDataflow flow)
    {
        bool split = test != start + 3;
        int size = input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        int sample = code[at].Opcode >> 9 & 7;
        if (code[at++].Opcode != (size | sample << 9 | input.LoadMode) ||
            !TryGetBranch(code[other].Offset, out var branch)) return null;
        int result = split ? code[first].Opcode & 7 : -1;
        int saved = split ? code[first].Opcode >> 9 & 7 : -1;
        if (split && (input.Stride != 2 || code[first].Opcode != (0x2000 | saved << 9 | result) ||
            saved == result || saved == sample || (input.Temp & (1 << saved)) != 0)) return null;

        int condition = code[other].Opcode >> 8 & 15, second = code[skip].Opcode >> 8 & 15;
        if (split) condition ^= 1;
        if ((condition, second) is not ((12, 15) or (15, 12) or (4, 3) or (3, 4))) return null;
        bool signed = input.Stride < 4 && at < other && (code[at].Opcode & 0xF1FF) == (0x2000 | sample);
        if (!Compare(ref at, other, out int right)) return null;
        // The fallthrough restores the saved value. A comparison through
        // a copy could have reused its original register for the sample.
        if (split && (right != saved || (code[other - 1].Opcode & 7) != saved)) return null;
        if (!split) result = right;
        int update = split ? start + 2 : other + 1;
        at = update;
        if (!Assign(ref at, result)) return null;
        int next = at;
        if (split)
        {
            if (code[other].TargetOffset != code[update].Offset || code[end].TargetOffset != code[next].Offset ||
                other + 2 != end || code[other + 1].Opcode != (0x2000 | result << 9 | saved)) return null;
        }
        else if (code[other].TargetOffset != code[next].Offset) return null;
        if (!Compare(ref at, skip, out int last) || last == result) return null;
        at = skip + 1;
        int accumulator = last;
        if (split)
        {
            if (at + 2 != test - 1 || last < 8 ||
                code[at + 1].Opcode != (0x2040 | (last - 8) << 9 | sample)) return null;
            if (signed ? code[at].Opcode != (0x48C0 | sample) :
                code[at].Opcode != (0x0280 | sample) || code[at].ExtensionLong != 65535) return null;
            accumulator = saved;
        }
        else if (last >= 8 || !Assign(ref at, last) || at != end) return null;

        // Only the two assignments and the split layout's restore may
        // write the results. Reused comparison temporaries must be private.
        for (int i = start; i < end; i++)
        {
            if (!flow.TryGetFacts(code[i].Offset, out var facts)) return null;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if ((defs & (1 << result)) != 0 && !(i >= update && i < next || split && i == other + 1))
                return null;
            if ((defs & (1 << last)) != 0 && !(i > skip && i < (split ? test - 1 : end))) return null;
        }

        var setup = new List<int>();
        var finish = new List<int>();
        var body = new List<int> { size | sample << 9 | 0x18 | cursor };
        int cmp = 0xB080 | sample << 9, move = 0x2000 | sample;
        bool narrow = input.Stride < 4 && (!signed || condition >= 12) &&
            (Fits(start, result) && Fits(start - 1, last) || Fits(start, last) && Fits(start - 1, result));
        if (narrow)
        {
            cmp = (input.Stride == 1 ? 0xB000 : 0xB040) | sample << 9;
            move = size | sample;
            if (!signed && condition >= 12)
                (condition, second) = condition == 12 ? (4, 3) : (3, 4);
            if (signed)
            {
                foreach (int reg in new[] { result, last })
                {
                    if (reg >= 8) continue; // MOVEA.W sign-extends the second result.
                    finish.AddRange(SampleExtensions(input.Stride, reg));
                }
            }
        }
        else if (signed)
        {
            body.AddRange(SampleExtensions(input.Stride, sample));
        }
        else if (input.Stride < 4) setup.Add(0x7000 | sample << 9);
        if (split)
        {
            setup.Add(0x2000 | saved << 9 | last);
            finish.Add((signed && narrow ? 0x3040 : 0x2040) | (last - 8) << 9 | saved);
        }
        body.Add(cmp | result);
        return new(last, 0, setup, body, second, [move | accumulator << 9], finish,
            new(result, branch, condition, move | result << 9, cmp | accumulator));

        bool Fits(int pos, int reg) => TryReductionSeed(code, pos, reg, out int seed) &&
            (signed ? seed == (input.Stride == 1 ? (sbyte)seed : (short)seed) :
                seed >= 0 && seed <= (input.Stride == 1 ? 255 : 65535));

        bool Compare(ref int pos, int stop, out int rhs)
        {
            int op = code[stop - 1].Opcode;
            int lhs = op >> 9 & 7;
            rhs = op & 7;
            if (pos > stop - 1 || op != (0xB080 | lhs << 9 | rhs) || lhs == rhs || rhs == sample) return false;
            if (pos < stop - 1 && (code[pos].Opcode & 0xFFF0) == (0x2000 | rhs << 9))
                rhs = code[pos++].Opcode & 15;
            if (rhs == sample || (rhs >= 8 && (!split || stop != skip || rhs == 15))) return false;
            return (input.Stride == 4 ? lhs == sample : Assign(ref pos, lhs)) && pos == stop - 1;
        }

        bool Assign(ref int pos, int reg)
        {
            if (reg == sample || pos >= end || reg >= 8) return false;
            if (input.Stride == 4) return code[pos++].Opcode == (0x2000 | reg << 9 | sample);
            if (!signed) return pos + 1 < end && code[pos++].Opcode == (0x7000 | reg << 9) &&
                code[pos++].Opcode == (size | reg << 9 | sample);
            return code[pos++].Opcode == (0x2000 | reg << 9 | sample) &&
                ReadSampleExtension(code, ref pos, end, input.Stride, reg);
        }
    }

    private GuardedReduction? PlanExtremum(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, int index, StreamPointer input, int cursor,
        bool indexed = false, bool sharedSum = false)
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
        if (sharedSum) at++; // ADD.L/ADDA.L verified by PlanGuardedSum.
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
            TryReductionSeed(code, indexed ? start - 1 : start, result, out int seed) &&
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
            ReadSampleExtension(code, ref pos, limit, input.Stride, reg) && pos == limit;

        List<int> Extensions(int reg) => SampleExtensions(input.Stride, reg);
    }

    private GuardedReduction? PlanConditionalCount(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, StreamPointer input, int cursor, int count)
    {
        int increment = code[end - 1].Opcode, result = increment & 15;
        if (end != skip + 2 || (increment & 0xFFF0) != 0x5280 || result == 15) return null;
        // A zero-initialized match count cannot overflow a word for
        // runtime word bounds or fixed bounds through 65535.
        if (result < 8 && count <= 65535 && TryReductionSeed(code, start, result, out int seed) && seed == 0)
            increment = 0x5240 | result;
        var predicate = PlanMaskTest(code, at, skip, input, cursor) ?? PlanSampleTest(code, at, skip, input, cursor);
        return predicate == null ? null : new(result, predicate.Inputs, predicate.Setup,
            predicate.Test, predicate.Condition, [increment]);
    }

    private sealed record ScanPredicate(int Inputs, List<int> Setup, List<int> Test, int Condition,
        int Scratch = 0);

    // MOVEQ outside the loop and a register AND occupy the same
    // two words as ANDI. Reuse an existing dead mask or sample
    // register, never a new callee save. On the 040 and 060 ANDI
    // is already one modeled cycle.
    private bool UseRegisterMask => _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;

    private ScanPredicate? PlanMaskTest(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int skip, StreamPointer input, int cursor, bool shortEntry = false)
    {
        int condition = code[skip].Opcode >> 8 & 15;
        if (condition is not (6 or 7) || at + 3 > skip || input.Stride is not (1 or 2)) return null;
        int sample = code[at].Opcode >> 9 & 7;
        int move = input.Stride == 1 ? 0x1000 : 0x3000;
        if (code[at++].Opcode != (0x7000 | sample << 9) ||
            code[at++].Opcode != (move | sample << 9 | input.LoadMode)) return null;
        int read = move | sample << 9 | 0x18 | cursor;
        int bits = 8 * input.Stride;
        int mask, match = 0, scratch = -1;
        var literal = code[at++];
        if (literal.Opcode == (0x0800 | sample))
        {
            if (literal.ExtensionWord >= bits || at != skip) return null;
            mask = 1 << literal.ExtensionWord;
        }
        else
        {
            int masked = sample, maskRegister = -1;
            if (literal.Opcode == (0x0280 | sample)) mask = (int)literal.ExtensionLong;
            else
            {
                if (!TryReadLoopLimit(literal, out int temp, out mask) || temp == sample || at >= skip)
                    return null;
                scratch = temp;
                if (mask == 127 && code[at].Opcode == (0x5240 | temp)) { mask++; at++; }
                if (at >= skip) return null;
                var and = code[at++];
                if (and.Opcode == (0xC080 | temp << 9 | sample)) masked = temp;
                else
                {
                    // Both operands have zero upper bits. A word operation
                    // leaves the same long result and the mask stays intact.
                    int source = sample << 9 | temp;
                    if (and.Opcode != (0xC080 | source) && and.Opcode != (0xC040 | source) &&
                        !(bits == 8 && and.Opcode == (0xC000 | source)) &&
                        !(and.Opcode == (0x0240 | sample) && and.ExtensionWord == mask) &&
                        !(and.Opcode == (0x0280 | sample) && and.ExtensionLong == mask)) return null;
                    maskRegister = temp;
                }
            }
            if (mask <= 0 || mask >= (1 << bits) ||
                !ReadMaskComparison(code, at, skip, masked, maskRegister, mask, out match) ||
                (match & ~mask) != 0) return null;
        }
        if ((mask & (mask - 1)) == 0)
        {
            // A single set bit equals the mask exactly when it is nonzero.
            if (match != 0) condition ^= 1;
            int bit = System.Numerics.BitOperations.TrailingZeroCount((uint)mask);
            if (bit == bits - 1)
                return new(0, [], [(bits == 8 ? 0x4A18 : 0x4A58) | cursor], condition == 6 ? 11 : 10);
            // Memory BTST is byte-sized. Keep a word read intact, even
            // when the selected bit happens to be in its low byte.
            return bits == 8 ? new(0, [], [0x0818 | cursor, bit], condition) :
                new(0, [], [read, 0x0800 | sample, bit], condition, 1 << sample);
        }
        int size = bits == 8 ? 0 : 0x40;
        // All selected bits are present exactly when the complemented
        // sample has none of them. Avoid a second immediate comparison.
        var body = new List<int> { read };
        if (match == mask && match > 8)
        {
            body.Add(0x4600 | size | sample);
            match = 0;
        }
        var setup = new List<int>();
        int used = 1 << sample;
        if (UseRegisterMask && (_cpu != M68kCpuTarget.M68020 || shortEntry) &&
            scratch >= 0 && (bits == 8 || mask <= 127))
        {
            setup.Add(0x7000 | scratch << 9 | (mask & 255));
            body.Add(0xC000 | sample << 9 | size | scratch);
            used |= 1 << scratch;
        }
        else body.AddRange([0x0200 | size | sample, mask]);
        if (match is > 0 and <= 8) body.Add(0x5100 | (match & 7) << 9 | size | sample);
        else if (match != 0)
        {
            body.Add(0x0C00 | size | sample);
            body.Add(match);
        }
        return new(0, setup, body, condition, used);
    }

    private static bool ReadMaskComparison(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int end, int value, int maskRegister, int mask, out int match)
    {
        match = 0;
        if (at == end) return true;
        var op = code[at];
        if (at + 1 == end)
        {
            if ((op.Opcode & 0xF1FF) == (0x5180 | value))
            {
                match = op.Opcode >> 9 & 7;
                if (match == 0) match = 8;
            }
            else if (op.Opcode == (0x0C80 | value)) match = (int)op.ExtensionLong;
            else if (maskRegister >= 0 && op.Opcode == (0xB080 | value << 9 | maskRegister))
                match = mask;
            else return false;
            return true;
        }
        if (at + 2 != end) return false;
        if (!TryReadLoopLimit(op, out int rhs, out match))
        {
            // MOVE.W retains the upper half. Only the surviving mask
            // register is known to have zeroes there before CMP.L.
            if (maskRegister < 0 || op.Opcode != (0x303C | maskRegister << 9)) return false;
            rhs = maskRegister;
            match = op.ExtensionWord;
        }
        return rhs != value && code[at + 1].Opcode == (0xB080 | value << 9 | rhs);
    }

    private static ScanPredicate? PlanSampleTest(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int skip, StreamPointer input, int cursor)
    {
        int sample = code[at].Opcode >> 9 & 7;
        int move = input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        int size = input.Stride switch { 1 => 0, 2 => 0x40, _ => 0x80 };
        if (code[at++].Opcode != (move | sample << 9 | input.LoadMode)) return null;
        int condition = code[skip].Opcode >> 8 & 15;
        int test = 0x4A18 | size | cursor;
        if (at == skip || at + 1 == skip && code[at].Opcode == (0x4A00 | size | sample))
            return new(0, [], [test], condition);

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
                    return new(0, [], [test], condition == 3 ? 10 : 11);
                setup.Add(copy);
            }
            else return null;
        }
        if (at + 1 != skip) return null;
        // CMP reads memory as its source, so reverse the comparison.
        // Conditions that only observe V or N cannot be swapped.
        int reversed = ReverseComparisonCondition(condition);
        if (reversed < 0) return null;
        int inputs = setup.Count == 0 ? 1 << threshold : 0;
        return new(inputs, setup, [0xB018 | size | threshold << 9 | cursor], reversed,
            inputs == 0 ? 1 << threshold : 0);
    }

    private bool TryReductionSeed(IReadOnlyList<M68kEmittedInstruction> code, int start, int reg, out int value)
    {
        value = 0;
        if (start == 0) return false;
        var seed = code[start - 1];
        int end = code[start].Offset + 2;
        if (reg >= 8)
        {
            int address = reg - 8;
            if (seed.Opcode == (0x307C | address << 9)) value = unchecked((short)seed.ExtensionWord);
            else if (seed.Opcode != (0x91C8 | address << 9 | address)) return false;
        }
        else if (seed.Opcode == (0x203C | reg << 9)) value = unchecked((int)seed.ExtensionLong);
        else if ((seed.Opcode & 0xFF00) == (0x7000 | reg << 9)) value = unchecked((sbyte)seed.Opcode);
        else return false;
        return seed.IsDecoded && seed.Offset + seed.Length == code[start].Offset &&
            !HasInternalLabel(seed) && !HasAddressFixup(seed) && !_assembler.TryGetInstructionEffects(seed.Offset, out _) &&
            !HasNamedEntry(seed.Offset, end) && !_assembler.HasReturnAddressInRange(seed.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(seed.Offset, end, allowUnreferencedMarkers: true);
    }
}
