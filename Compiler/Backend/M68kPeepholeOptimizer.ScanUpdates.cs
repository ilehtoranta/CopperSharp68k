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
    private ParallelPointers? PlanSharedSample(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData, int start,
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
        if (signed && square == 0 && finish == 0 && (op & 0xF1F8) is 0xD1C0 or 0x91C0 &&
            (other & 0xF1F8) is 0x8080 or 0xC080 or 0xB180 && SignedWordSeed(code, start, b))
        {
            // ADDA.W/SUBA.W consumes the signed word directly. Preserve
            // the sample for the other accumulator, then extend that once.
            op -= 0x100;
            other -= 0x40;
            finish = 0x48C0 | b;
        }
        else if (signed) body.Add(0x48C0 | sample);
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

    // The word counter and the saved winning position are full copies
    // of the same length. DBRA and SUBQ.W leave both upper words alone.
    // They cancel in length - saved - 1, even if no sample wins. A zero
    // length skips both copies and returns the original sentinel.
    private void DropWinningLengthMask(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int bound, M68kInstructionDataflow flow)
    {
        for (int n = start - 1; n >= 0 && n >= start - 8; n--)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset ||
                !PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                (f.Effects.UsesData & (1 << bound)) != 0 && (f.Effects.DefinesData & (1 << bound)) == 0)
                return;
            if ((f.Effects.DefinesData & (1 << bound)) == 0) continue;
            if ((f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return;
            int end = op.Offset + op.Length;
            if (HasNamedEntry(op.Offset, code[start].Offset + 2)) return;
            if (op.Opcode == (0x0280 | bound) && op.Length == 6 && op.ExtensionLong == 65535)
            {
                MoveLabelsToOffset(op.Offset, end, end);
                _buffer.RemoveBytes(op.Offset, 6);
                return;
            }

            // In the two-instruction form, redirect the original long
            // read when the register used to fetch it is already dead.
            if (n < 2 || (op.Opcode & 0xFFF8) != (0x3000 | bound << 9) ||
                code[n - 1].Opcode != (0x7000 | bound << 9)) return;
            int raw = op.Opcode & 7;
            var load = code[n - 2];
            if (raw == bound || (f.LiveDataAfter & (1 << raw)) != 0 ||
                (load.Opcode & 0xFFC0) != (0x2000 | raw << 9) || (load.Opcode & 63) is < 16 or > 57 ||
                !CanFoldOperands(load, code[n - 1]) || !CanFoldOperands(code[n - 1], op)) return;
            _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | bound << 9);
            MoveLabelsToOffset(op.Offset - 2, end, end);
            _buffer.RemoveBytes(op.Offset - 2, 4);
            return;
        }
    }

    private GuardedReduction SaveWinningIndex(GuardedReduction plan, int position,
        int index, int bound, int count, int live)
    {
        int move = (position < 8 ? 0x2000 : 0x2040) | (position & 7) << 9;
        var finish = (live & (1 << plan.Result)) != 0 && plan.Finish != null ? plan.Finish : [];
        // For an address register, MOVEA.W reconstructs the full winning
        // position even if MOVE.W left arbitrary upper bits in the counter.
        // The no-match sentinel must fit in the same signed range.
        // On the 68020 an alignment NOP before the loop can consume
        // the saved word and add a cycle to the setup.
        bool wordPosition = bound < 0 && position >= 8 && count <= short.MaxValue &&
            _cpu != M68kCpuTarget.M68020;
        bool fullRange = position < 8 && bound < 0 && count == 65536;
        // Both index plans read (An)+ into a single sample register.
        // Only that sample, the best, the position and the DBRA counter
        // can be written by the loop. A free D0 can preserve count - 1
        // until the final subtraction, avoiding a second long literal.
        int sample = plan.Test[0] >> 9 & 7;
        bool shareCount = bound < 0 && count > 128 && (live & 1) == 0 &&
            index != 0 && position != 0 && plan.Result != 0 && sample != 0 &&
            (plan.Inputs & 1) == 0 && !(position < 8 && (count & (count - 1)) == 0);
        plan.Update.Add(move | index | (wordPosition ? 0x1000 : 0));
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
        else if (fullRange)
        {
            // MOVEQ #-1 starts DBRA at $FFFF and keeps all high bits
            // set. A winning counter is the complement of the index.
            // Zero is outside that entire range and decodes to -1.
            plan.Setup.Add(0x7000 | position << 9);
            finish.Add(0x4680 | position);
        }
        else if (position < 8 && (count & (count - 1)) == 0)
        {
            // XOR with count - 1 reverses a power-of-two countdown.
            // The seeded -1 supplies the high word on a miss.
            if (count <= 128) plan.Setup.Add(0x7000 | position << 9 | (-count & 255));
            else plan.Setup.AddRange([0x303C | position << 9, -count & 65535]);
            if (count != 1) finish.AddRange([0x0A40 | position, count - 1]);
        }
        else
        {
            int origin = shareCount ? 0 : index;
            if (shareCount)
            {
                // Both the winning counter and D0 retain the same high
                // word. The difference is the index even with a negative
                // origin. Set the miss value to exactly origin + 1.
                bool early = _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
                int copy = 0x2000 | index << 9;
                // The two-byte saving with MOVEA.W would be consumed by
                // an alignment NOP on the 68020, costing an extra cycle.
                if (count >= 65409 && (position < 8 || _cpu != M68kCpuTarget.M68020))
                {
                    int quick = 0x7000 | ((count - 1) & 255);
                    if (position < 8)
                        plan.Setup.InsertRange(0, [quick, copy, 0x7000 | position << 9 | (count & 255)]);
                    else plan.Setup.InsertRange(0, [quick, copy, move | 0x103C, count & 65535]);
                }
                else if (position >= 8 && (early ? count > 256 : count > short.MaxValue))
                {
                    // MOVEA.W sign-extends the miss value. Derive the
                    // origin from that value before copying it to DBRA.
                    plan.Setup.InsertRange(0, [move | 0x103C, count & 65535, 0x2000 | position, 0x5380, copy]);
                }
                else
                {
                    // A complemented byte can also avoid an alignment NOP.
                    if (early && count <= 256) plan.Setup.InsertRange(0, [0x7000 | (256 - count), 0x4600, copy]);
                    else plan.Setup.InsertRange(0, [0x203C, 0, count - 1, copy]);
                    SeedMiss();
                }
            }
            else
            {
                SeedMiss();
                if (count is <= 128 or >= 65409) finish.Add(0x7000 | index << 9 | ((count - 1) & 255));
                else finish.AddRange([0x203C | index << 9, 0, count - 1]);
            }
            finish.Add(0x9080 | origin << 9 | position);
            finish.Add(move | origin);

            void SeedMiss()
            {
                if (wordPosition) plan.Setup.AddRange([move | 0x103C, count]);
                else if (position < 8 && (count >= 65409 ||
                    count <= 127 && _cpu != M68kCpuTarget.M68020))
                    plan.Setup.Add(0x7000 | position << 9 | (count & 255));
                else plan.Setup.AddRange([move | index, 0x5280 | position]);
            }
        }
        // A full winning position must use the same upper bits as the origin.
        return plan with { Inputs = bound < 0 ? 0 : 1 << bound, ExtraResults = 1 << position,
            Finish = finish, FullCounter = shareCount || !wordPosition && !fullRange, SharedCount = shareCount };
    }
}
