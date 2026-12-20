/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Match dst[i] = src[i] or dst[i] = invariant. Retain the original
    // element width and forward read/write order even for aliased pointers.
    private static ParallelPointers? PlanCopyOrFill(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int limit, int liveAddress, int liveData)
    {
        if (end - first is < 3 or > 10) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int store = code[end - 1].Opcode;
        if ((store & 0xF1F8) is not (0x1080 or 0x3080 or 0x2080)) return null;
        int size = store & 0xF000, reg = store & 7, destination = store >> 9 & 7;
        int written = 1 << index, bases = 0, pos = first;
        if (limit >= 0) written |= 1 << limit;
        var setup = new List<int>();
        if (!Cursor(destination)) return null;
        int transfer = size | destination << 9 | 0xC0; // MOVE.x source,(Ad)+
        if (pos == end - 1)
        {
            bases |= 1 << reg;
            transfer |= reg;
        }
        else
        {
            var value = code[end - 2];
            if (reg == index) return null;
            written |= 1 << reg;
            if (pos == end - 2)
            {
                if ((value.Opcode & 0xF100) == 0x7000 && (value.Opcode >> 9 & 7) == reg)
                    setup.Add(value.Opcode);
                else if (value.Opcode == (0x203C | reg << 9) && value.Length == 6)
                    setup.AddRange([value.Opcode, (int)(value.ExtensionLong >> 16), (int)(value.ExtensionLong & 65535)]);
                else return null;
                transfer |= reg;
            }
            else
            {
                int source = value.Opcode & 7;
                if (source == destination || value.Opcode != (size | reg << 9 | 0x10 | source) ||
                    !Cursor(source) || pos != end - 2) return null;
                transfer |= 0x18 | source;
            }
        }
        if ((written & (liveData | bases)) != 0) return null;
        return new(setup, [transfer], Transfer: true);

        bool Cursor(int address)
        {
            if (address == 7 || (liveAddress & (1 << address)) != 0) return false;
            int offset = index;
            if (size != 0x1000)
            {
                if (pos + 3 >= end - 1) return false;
                int copy = code[pos++].Opcode, shift = code[pos++].Opcode;
                offset = copy >> 9 & 7;
                if (copy != (0x2000 | offset << 9 | index) || offset == index ||
                    (size == 0x2000 ? shift != (0xE588 | offset) :
                        shift != (0xE388 | offset) && shift != (0xD080 | offset << 9 | offset))) return false;
                written |= 1 << offset;
            }
            if (pos + 1 >= end - 1) return false;
            int move = code[pos++].Opcode;
            if ((move & 0xFFF8) != (0x2040 | address << 9) ||
                code[pos++].Opcode != (0xD1C0 | address << 9 | offset)) return false;
            bases |= 1 << (move & 7);
            setup.Add(move);
            return true;
        }
    }

    // Only the transfer planner identifies a single MOVE and its optional
    // literal. Leave runtime counts and partial groups at their original width.
    private int WidenTransfer(ParallelPointers? plan, int count, int first, int end)
    {
        if (plan is not { Transfer: true } || count <= 0 ||
            _assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers != true ||
            !GeneratedSizeEligible(first, end)) return count;
        int move = plan.Body[0];
        int group = (move >> 12) switch { 1 => 4, 3 => 2, _ => 0 };
        if (group == 0 || count % group != 0) return count;
        if ((move & 0x38) == 0)
        {
            // A register supplied from outside the loop has unknown upper bits.
            var setup = plan.Setup;
            if (setup.Count == 1) return count;
            int value = setup.Count == 2 ? unchecked((sbyte)setup[1]) : setup[3];
            int pair = group == 4 ? (value & 255) * 257 : value & 65535;
            // Amortize the four extra bytes of an expanded MOVEQ.
            if (pair is not (0 or 65535) && setup.Count == 2 && count < 8)
                return count;
            setup.RemoveRange(1, setup.Count - 1);
            if (pair is 0 or 65535) setup.Add(0x7000 | (move & 7) << 9 | (pair & 255));
            else setup.AddRange([0x203C | (move & 7) << 9, pair, pair]);
        }
        plan.Body[0] = 0x2000 | (move & 0xFFF);
        return count / group;
    }

    // Some layouts branch to the comparison first. Keep a zero-trip guard
    // for runtime lengths and use the original test label for the exit.
    private bool TryFoldBottomTestedTransfer(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int counter, M68kInstructionDataflow flow)
    {
        var init = code[start];
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target <= jump.Offset || target - jump.Offset > 40 || !TryGetBranch(jump.Offset, out var initial)) return false;
        int test = InstructionIndexAtOrAfter(code, target);
        if (test < start + 6 || test + 2 >= code.Count || code[test].Offset != target ||
            code[test - 1].Opcode != (0x5280 | counter)) return false;
        var check = code[test];
        int limit = -1, count = 0, bound = -1, latch = test + 1;
        if ((check.Opcode & 0xF180) == 0x7000)
        {
            limit = check.Opcode >> 9 & 7;
            if (limit == counter || test + 3 >= code.Count ||
                code[latch++].Opcode != (0xB080 | counter << 9 | limit)) return false;
            count = check.Opcode & 127;
        }
        else if (check.Opcode == (0x0C80 | counter)) count = (int)check.ExtensionLong;
        else if ((check.Opcode & 0xFFF8) == (0xB080 | counter << 9))
        {
            bound = check.Opcode & 7;
            if (bound == counter || !HasUnsignedWordBound(code, start, bound, flow)) return false;
        }
        else return false;
        var back = code[latch];
        int exit = code[latch + 1].Offset;
        if (bound < 0 && (count is <= 0 or > 65536) || (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500) ||
            back.TargetOffset != code[start + 2].Offset || !TryGetBranch(back.Offset, out var repeat) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << counter)) != 0 ||
            !flow.TryGetFacts(code[start + 2].Offset, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None ||
            PlanStreamBody(code, start + 2, test - 1, counter, counter, limit, bound >= 0,
                after.LiveAddressBefore, after.LiveDataBefore, flow) is not { } plan ||
            !HasSingleLoopEntry(init.Offset, exit, repeat, jump.Offset, back.Offset)) return false;
        bool reuseBound = bound >= 0 && (after.LiveDataBefore & (1 << bound)) == 0;
        for (int n = start; n <= latch; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (bound >= 0 && n >= start + 2 && n < test - 1)
            {
                if (!flow.TryGetFacts(op.Offset, out var facts) ||
                    (facts.Effects.DefinesData & (1 << bound)) != 0) return false;
                if ((facts.Effects.UsesData & (1 << bound)) != 0) reuseBound = false;
            }
        }
        count = WidenTransfer(plan, count, code[start + 2].Offset, code[test - 1].Offset);
        int at = init.Offset;
        int setup = bound >= 0 ? (reuseBound ? 6 : 8) : count <= 128 ? 2 : 4;
        if (setup + 2 * (plan.Setup.Count + plan.Body.Count) + 4 > exit - at) return false;
        MoveLabelsToOffset(at + 2, exit, at);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(repeat);
        if (bound >= 0)
        {
            if (reuseBound) counter = bound;
            else Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Labels[initial.Target] = exit;
            _buffer.Branches.Add(new BranchFixup(at, initial.Target));
            Write(0x6500);
            Write(0);
        }
        else if (count <= 128) Write(0x7000 | counter << 9 | (count - 1));
        else { Write(0x303C | counter << 9); Write(count - 1); }
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[repeat.Target] = at;
        foreach (int word in plan.Body) Write(word);
        _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
        Write(0x51C8 | counter);
        Write(0);
        _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }
}
