/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Two independent accumulators fed by one original memory read.
    // Only the sample, its address calculation and explicit copies may
    // be discarded. In particular, do not coalesce two source reads.
    private static ParallelPointers? PlanSharedSample(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData,
        int saved = -1, int bound = -1)
    {
        if (end - first is < 4 or > 13) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamPointer(code, ref at, end, index, out var input) || at >= end - 2 ||
            input.Offset != 0 || input.Stride is not (1 or 2 or 4)) return null;
        int sample = code[at].Opcode >> 9 & 7;
        int clear = 0x7000 | sample << 9;
        bool unsigned = code[at].Opcode == clear;
        if (unsigned) at++;
        int move = (input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 }) | sample << 9;
        if (code[at++].Opcode != (move | input.LoadMode)) return null;
        bool signed = !unsigned && input.Stride < 4;
        if (signed && (input.Stride != 2 || code[at++].Opcode != (0x48C0 | sample))) return null;
        if (at >= end - 1) return null;

        int op = code[at++].Opcode, a = op >> 9 & 7;
        int scratch = (1 << sample) | input.Temp | (input.Scratch << 8);
        var setup = new List<int>();
        int finish = 0;
        if ((op & 0xF1F8) == 0x2008 && (op & 7) != 7)
        {
            // AND/OR with an address-register accumulator needs a Dn.
            // Carry it in the existing transfer scratch across iterations.
            int temp = a;
            a = (op & 7) + 8;
            if (temp == sample || at + 2 >= end || code[at + 1].Opcode != (0x2040 | (a - 8) << 9 | temp))
                return null;
            setup.Add(op);
            op = code[at++].Opcode;
            if (Destination(op, sample) != temp) return null;
            finish = code[at++].Opcode;
            scratch |= 1 << temp;
        }
        else a = Destination(op, sample);
        if (a < 0 || at >= end) return null;
        if (signed && code[at].Opcode == (0x48C0 | sample)) at++; // Already sign extended.
        int square = 0;
        if (at + 1 == end - 1 && (code[at].Opcode & 0xF1F8) is 0xC0C0 or 0xC1C0 &&
            (code[at].Opcode & 0x0E07) == (sample << 9 | sample))
            square = code[at++].Opcode;
        if (at != end - 1) return null;
        int other = code[at].Opcode, b = Destination(other, sample);
        if (b < 0 || a == b) return null;
        int basis = 1 << input.Base, accumulators = (1 << a) | (1 << b);
        int reserved = (1 << index) | (1 << counter) | (saved < 0 ? 0 : 1 << saved);
        if (((basis | accumulators) & reserved) != 0 || (basis & accumulators) != 0 ||
            (scratch & (reserved | basis | accumulators | liveData | liveAddresses << 8)) != 0 ||
            bound >= 0 && ((accumulators | basis) & (1 << bound)) != 0) return null;

        int used = liveAddresses | ((reserved | accumulators) >> 8);
        int cursor = AllocateStreamCursor(input, basis, input.Scratch, ref used, setup);
        if (cursor < 0) return null;
        var body = new List<int>();
        // Multiplication overwrites the high word of the sample. In
        // every other case MOVEQ can run once on the nonempty path.
        if (unsigned && input.Stride < 4) (square == 0 ? setup : body).Add(clear);
        body.Add(move | 0x18 | cursor);
        if (signed) body.Add(0x48C0 | sample);
        body.Add(NarrowLogic(op));
        if (square != 0) body.Add(square);
        body.Add(square == 0 ? NarrowLogic(other) : other);
        return new(setup, body, Finish: finish);

        int NarrowLogic(int instruction) =>
            unsigned && input.Stride < 4 && (instruction & 0xF1F8) is 0x8080 or 0xB180
                ? (instruction & ~0xC0) | (input.Stride == 2 ? 0x40 : 0) : instruction;

        static int Destination(int instruction, int value)
        {
            int reg = instruction >> 9 & 7;
            if ((instruction & 0xF1F8) == 0xB180 && reg == value) return instruction & 7;
            if ((instruction & 7) != value) return -1;
            return (instruction & 0xF1F8) switch
            {
                0xD080 or 0x9080 or 0xC080 or 0x8080 => reg,
                0xD1C0 or 0x91C0 when reg < 7 => reg + 8,
                _ => -1
            };
        }
    }

    // An unsigned sample contributes to a sum before a second,
    // conditional reduction. No other instruction may change the sum.
    private GuardedReduction? PlanGuardedSum(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, int index, StreamPointer input, int cursor,
        int count, M68kInstructionDataflow flow)
    {
        if (at + 3 >= skip || input.Stride is not (1 or 2)) return null;
        int sample = code[at].Opcode >> 9 & 7;
        int clear = 0x7000 | sample << 9;
        int move = (input.Stride == 1 ? 0x1000 : 0x3000) | sample << 9;
        int add = code[at + 2].Opcode;
        if (code[at].Opcode != clear || code[at + 1].Opcode != (move | input.LoadMode) ||
            (add & 0xF1F8) is not (0xD080 or 0xD1C0) || (add & 7) != sample) return null;
        int sum = (add >> 9 & 7) + ((add & 0x40) == 0 ? 0 : 8);
        if (sum == 15) return null;
        for (int i = start; i < end; i++)
        {
            if (i == at + 2) continue;
            if (!flow.TryGetFacts(code[i].Offset, out var facts) ||
                ((facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8) & (1 << sum)) != 0)
                return null;
        }
        int read = move | 0x18 | cursor;
        int increment = code[skip + 1].Opcode;
        if (at + 4 == skip && end == skip + 2 && (increment & 0xFFF8) == 0x5280 &&
            code[at + 3].Opcode == ((input.Stride == 1 ? 0x4A00 : 0x4A40) | sample) &&
            (code[skip].Opcode & 0xFF00) == 0x6700)
        {
            // MOVE sets Z. A zero contributes nothing to either result.
            int matches = increment & 7;
            if (count <= 65535 && TryReductionSeed(code, start, matches, out int seed) && seed == 0)
                increment = 0x5240 | matches;
            return new(matches, 0, [clear], [read], 7, [add, increment], ExtraResults: 1 << sum);
        }
        var plan = PlanExtremum(code, start, at + 1, skip, end, index, input, cursor, sharedSum: true);
        if (plan == null || plan.Setup.Count != 0 || plan.Test.Count != 2 || plan.Test[0] != read ||
            plan.Finish != null || plan.Update.Count != 1) return null;
        plan.Setup.Add(clear);
        plan.Test.Insert(1, add);
        return plan with { ExtraResults = 1 << sum };
    }

    // A winning update ends with MOVE.L index,position or MOVEA.L.
    // Keep the remaining DBRA count on that edge. The sentinel for
    // "no update" is length, so length - 1 - saved also recovers -1.
    private GuardedReduction? PlanWinningIndex(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, int index, StreamPointer input, int cursor,
        int bound, int count, int live, int beforeUpdate)
    {
        if (end <= skip + 2 || !TryIndexDestination(code, start, end - 1, index, out int position) ||
            (beforeUpdate & (1 << position)) != 0) return null;
        var plan = PlanExtremum(code, start, at, skip, end - 1, index, input, cursor, indexed: true);
        if (plan == null || plan.Result == position) return null;
        return SaveWinningIndex(plan, position, index, bound, count, live);
    }

    // Some longword loops save the old best, load directly into its
    // register, then restore it on a loss. The winning assignment is
    // before the increment and the branch condition is inverted.
    private GuardedReduction? PlanSplitIndex(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int first, int at, int skip, int end, int index, StreamPointer input,
        int cursor, int bound, int count, int live, M68kInstructionDataflow flow)
    {
        if (input.Stride != 4 || skip != at + 3 || end != skip + 2 ||
            code[skip].TargetOffset != code[start + 2].Offset || code[end].TargetOffset != code[start + 3].Offset ||
            !TryIndexDestination(code, start, start + 2, index, out int position)) return null;
        int best = code[first].Opcode & 7, saved = code[first].Opcode >> 9 & 7;
        int temp = code[at + 1].Opcode >> 9 & 7, condition = code[skip].Opcode >> 8 & 15;
        if (condition is not (2 or 3 or 4 or 5 or 12 or 13 or 14 or 15) ||
            saved == best || temp == best || (input.Temp & (1 << saved)) != 0 ||
            code[first].Opcode != (0x2000 | saved << 9 | best) ||
            code[at].Opcode != (0x2000 | best << 9 | input.LoadMode) ||
            code[at + 1].Opcode != (0x2000 | temp << 9 | saved) ||
            code[at + 2].Opcode != (0xB080 | best << 9 | temp) ||
            code[skip + 1].Opcode != (0x2000 | best << 9 | saved)) return null;
        for (int i = start; i < end; i++)
        {
            if (!flow.TryGetFacts(code[i].Offset, out var facts)) return null;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if (i != start + 2 && (defs & (1 << position)) != 0 ||
                i != at && i != skip + 1 && (defs & (1 << best)) != 0) return null;
        }
        var plan = new GuardedReduction(best, 0, [],
            [0x2018 | saved << 9 | cursor, 0xB080 | saved << 9 | best], condition ^ 1,
            [0x2000 | best << 9 | saved]);
        return SaveWinningIndex(plan, position, index, bound, count, live);
    }

    private bool TryIndexDestination(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int assignment, int index, out int position)
    {
        int op = code[assignment].Opcode;
        position = (op >> 9 & 7) + ((op & 0x40) == 0 ? 0 : 8);
        return index < 8 && position != 15 && position != index && (op & 0xF1BF) == (0x2000 | index) &&
            TryReductionSeed(code, start, position, out int initial) && initial == -1;
    }

    private static GuardedReduction SaveWinningIndex(GuardedReduction plan, int position,
        int index, int bound, int count, int live)
    {
        int move = (position < 8 ? 0x2000 : 0x2040) | (position & 7) << 9;
        var finish = (live & (1 << plan.Result)) != 0 && plan.Finish != null ? plan.Finish : [];
        plan.Update.Add(move | index);
        if (bound >= 0)
        {
            plan.Setup.Add(move | bound);
            if (position < 8)
            {
                finish.Add(0x4680 | position); // NOT.L
                finish.Add(0xD080 | position << 9 | bound);
            }
            else
            {
                int scratch = (live & (1 << bound)) == 0 ? bound : index;
                if (scratch != bound) finish.Add(0x2000 | scratch << 9 | bound);
                finish.Add(0x9080 | scratch << 9 | position);
                finish.Add(0x5380 | scratch);
                finish.Add(move | scratch);
            }
        }
        else if (position < 8 && (count & (count - 1)) == 0)
        {
            // XOR with count - 1 reverses a power-of-two countdown.
            // The seeded -1 supplies the high word on a miss.
            if (count <= 128) plan.Setup.Add(0x7000 | position << 9 | (-count & 255));
            else plan.Setup.AddRange([0x303C | position << 9, -count & 65535]);
            if (count == 65536) finish.Add(0x4640 | position);
            else if (count != 1) finish.AddRange([0x0A40 | position, count - 1]);
        }
        else
        {
            plan.Setup.Add(move | index);
            plan.Setup.Add(0x5280 | position);
            if (count <= 128) finish.Add(0x7000 | index << 9 | (count - 1));
            else finish.AddRange([0x203C | index << 9, 0, count - 1]);
            finish.Add(0x9080 | index << 9 | position);
            finish.Add(move | index);
        }
        // A winning MOVE.L must save a zero high word even for counts
        // whose DBRA seed would normally be loaded with MOVE.W.
        return plan with { Inputs = bound < 0 ? 0 : 1 << bound, ExtraResults = 1 << position,
            Finish = finish, FullCounter = true };
    }
}
