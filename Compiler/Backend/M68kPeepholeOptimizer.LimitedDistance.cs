/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // sum += distance; if (sum > limit) break;
    // DBcc stops on the original condition *after* adding the sample.
    // Both exits must reach the same instruction with a dead index.
    private bool TryFoldLimitedDistance(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, int first, int step, int index, int bound, int count, BranchFixup initial,
        BranchFixup repeat, M68kInstructionDataflow flow)
    {
        int begin = code[start].Offset, exit = code[end].Offset;
        var leave = code[step - 1];
        int compare = code[step - 2].Opcode;
        if (step < first + 8 || (leave.Opcode & 0xFF00) is not (0x6200 or 0x6400 or 0x6C00 or 0x6E00) ||
            leave.TargetOffset != exit || !TryGetBranch(leave.Offset, out var stop) ||
            (compare & 0xF1F8) != 0xB080) return false;

        // Peel optional copies of the limit and the accumulator.
        int add = step - 3, limit = compare & 7, sum = compare >> 9 & 7;
        if (sum == limit) return false;
        if ((code[add].Opcode & 0xFFF8) == (0x2000 | limit << 9)) limit = code[add--].Opcode & 7;
        if ((code[add].Opcode & 0xFFF0) == (0x2000 | sum << 9)) sum = code[add--].Opcode & 15;
        int operand = code[add].Opcode & 7;
        if (Accumulator(code[add].Opcode, operand) != sum) return false;
        int sign = add - 1;
        bool copy = (code[sign].Opcode & 0xFFF8) == (0x2000 | operand << 9);
        if (copy) sign--;
        int cold = 0, coldEnd = 0;
        List<BranchFixup> branches = [initial, repeat, stop];
        ArithmeticStream? plan;
        int inputs, live;
        if ((code[sign].Opcode & 0xFF00) is 0x6D00 or 0x6B00)
        {
            int arm = end + 2, neg = copy ? arm + 1 : arm;
            if (neg + 1 >= code.Count || code[end + 1].Opcode != 0x4E75 ||
                code[end + 1].Offset + 2 != code[arm].Offset || code[sign].TargetOffset != code[arm].Offset ||
                !TryGetBranch(code[sign].Offset, out var negative) ||
                copy && code[arm].Opcode != code[add - 1].Opcode ||
                code[neg].Opcode != (0x4480 | operand) ||
                (code[neg + 1].Opcode & 0xFF00) != 0x6000 || code[neg + 1].TargetOffset != code[add].Offset ||
                !TryGetBranch(code[neg + 1].Offset, out var join)) return false;
            cold = code[arm].Offset;
            coldEnd = code[neg + 1].Offset + code[neg + 1].Length;
            if (!HasSingleLoopEntry(begin, exit, join, begin, exit) || HasNamedEntry(cold - 1, coldEnd) ||
                !HasSingleLoopEntry(cold - 1, coldEnd, negative, cold, coldEnd)) return false;
            for (int i = arm; i <= neg + 1; i++)
                if (!code[i].IsDecoded || i > arm && code[i - 1].Offset + code[i - 1].Length != code[i].Offset ||
                    HasInternalLabel(code[i]) || HasAddressFixup(code[i]) ||
                    _assembler.TryGetInstructionEffects(code[i].Offset, out _)) return false;
            branches.Add(negative);
            branches.Add(join);
            int at = first;
            if (!ScanRegisters(code, start, end, index, step, bound, flow, branches, out live, out int written) ||
                !ReadDistanceInputs(code, ref at, sign, index, flow, out var left, out var right, out int value) ||
                right is not { } rhs || value != (copy ? code[add - 1].Opcode & 7 : operand)) return false;
            // BLT following a long subtraction includes overflow. A TST
            // or BMI is needed to check the sign of a wrapping result.
            if (at == sign)
            {
                if (left.Pointer.Stride == 4 && (code[sign].Opcode & 0xFF00) == 0x6D00) return false;
            }
            else if (at + 1 != sign || code[at].Opcode != (0x4A80 | value)) return false;
            inputs = (1 << left.Pointer.Base) | (1 << rhs.Pointer.Base) | (1 << limit);
            if (!CheckAccumulatorRegisters(code, start, end, add, sum, inputs, live, written, flow)) return false;
            int used = (live | (1 << sum)) >> 8;
            plan = new ArithmeticStream();
            if (!EmitDistanceInputs(left, right, value, plan, inputs, ref used, false)) return false;
            int positive = plan.Branch(10);
            plan.Body.Add((left.Pointer.Stride == 1 ? 0x4440 : 0x4480) | value);
            plan.Join(positive, join.Target);
            plan.Body.Add((code[add].Opcode & ~7) | value);
        }
        else
        {
            if (!HasSingleLoopEntry(begin, exit, repeat, begin, exit) ||
                !ScanRegisters(code, start, end, index, step, bound, flow, branches, out live, out int written) ||
                (written & (1 << limit)) != 0) return false;
            plan = PlanSquaredStream(code, start, end, first, add + 1, index, live, written, flow,
                repeat.Target, out inputs);
            if (plan == null) return false;
            inputs |= 1 << limit;
        }

        int counter = bound >= 0 && ((live | inputs) & (1 << bound)) == 0 ? bound : index;
        plan.Body.Add((sum >= 8 ? 0xB1C0 : 0xB080) | (sum & 7) << 9 | limit);
        plan.ExitCondition = leave.Opcode >> 8 & 15;
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, repeat.Target,
            initial.Target, branches, cold, coldEnd);
    }
}
