/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Dn starts at count-1. DBRA keeps its full value correct on every
    // iteration, but the final $0000FFFF differs from SUBQ.L's $FFFFFFFF.
    private bool TryFoldReverseLoop(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int? count, int counter, M68kInstructionDataflow dataflow)
    {
        int header = start + 1;
        // A byte copy may zero its temporary before the initial test.
        if (count is null && (code[header].Opcode & 0xF1FF) == 0x7000) header++;
        var test = code[header];
        var stop = code[header + 1];
        if (test.Opcode != (0x4A80 | counter) || (stop.Opcode & 0xFF00) is not (0x6D00 or 0x6B00) ||
            stop.TargetOffset is not { } exit || exit <= stop.Offset ||
            !TryGetBranch(stop.Offset, out var done) || !dataflow.TryGetFacts(exit, out var after) ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << counter)) != 0) return false;
        int body = header + 2, end = InstructionIndexAtOrAfter(code, exit);
        if (end < body + 3 || end >= code.Count || code[end].Offset != exit) return false;
        var sub = code[end - 2];
        var back = code[end - 1];
        if (sub.Opcode != (0x5380 | counter) || (back.Opcode & 0xFF00) != 0x6000 ||
            back.TargetOffset != code[start + 1].Offset || !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(code[start].Offset, exit, repeat, code[body].Offset, sub.Offset) ||
            !dataflow.TryGetFacts(code[body].Offset, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None) return false;

        for (int n = start; n < end; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n < body || n >= end - 2) continue;
            if (op.Kind != M68kInstructionKind.Normal || !dataflow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                (facts.Effects.DefinesData & (1 << counter)) != 0) return false;
        }

        if (count is null)
        {
            if (PlanRuntimeReverse(code, body, end - 2, counter, after.LiveAddressBefore,
                after.LiveDataBefore, dataflow, out int scratch) is not { } plan) return false;
            if (header != start + 1 && code[start + 1].Opcode != (0x7000 | scratch << 9)) return false;
            int begin = code[start].Offset;
            int sizeBytes = 2 * (plan.Setup.Count + plan.Body.Count) + stop.Length + 8;
            if (sizeBytes >= exit - begin) return false;

            // Save the full count for address arithmetic. Borrow after the
            // word decrement skips all accesses for count zero.
            int pos = code[body].Offset;
            MoveLabelsToOffset(begin + 2, stop.Offset, begin);
            _buffer.WriteWord(begin, 0x2000 | scratch << 9 | counter);
            _buffer.WriteWord(begin + 2, 0x5340 | counter);
            _buffer.WriteWord(stop.Offset, 0x6500 | (stop.Opcode & 255));
            WriteReverse(pos, plan.Setup, plan.Body);
            if (begin + 4 < stop.Offset) _buffer.RemoveBytes(begin + 4, stop.Offset - begin - 4);
            return true;
        }

        // If a one-past pointer does not fit LEA, DBRA alone still works.
        var setup = new List<int>();
        var words = new List<int>();
        int original = code[body].Offset;
        if (PlanPointerInduction(code, body, end - 2, counter, after.LiveAddressBefore, dataflow) is { } single &&
            count * ReverseAccessWidth(single.Load) <= short.MaxValue &&
            IsIndependentLoopBody(code, start, body, end, counter, 0, single, null, dataflow, out _))
        {
            if (single.Initialize != 0) setup.Add(single.Initialize);
            Advance(single.Load & 7, ReverseAccessWidth(single.Load));
            words.Add(single.Load + 8); // (An)+ -> -(An)
            original = single.End;
        }
        else if (PlanParallelPointers(code, body, end - 2, counter, counter, after.LiveAddressBefore, dataflow)
            is { Body: [var load, var store] } copy &&
            (load & 0xF1F8) is 0x1018 or 0x3018 or 0x2018 &&
            (store & 0xF1F8) == ((load & 0xF000) | 0xC0) &&
            (load >> 9 & 7) == (store & 7) && (after.LiveDataBefore & (1 << (store & 7))) == 0 &&
            count * ReverseAccessWidth(load) <= short.MaxValue)
        {
            int source = load & 7, destination = store >> 9 & 7;
            setup.AddRange(copy.Setup);
            Advance(source, ReverseAccessWidth(load));
            Advance(destination, ReverseAccessWidth(load));
            words.Add((load & 0xF000) | destination << 9 | 0x120 | source);
            original = sub.Offset;
        }
        // Only copy position-independent instructions. In particular a raw
        // PC-relative operand need not carry a symbolic address fixup.
        for (int n = body; n < end - 2; n++)
        {
            var op = code[n];
            if (op.Offset < original) continue;
            if (!IsCountedLoopInstruction(op.Opcode)) return false;
            for (int offset = op.Offset; offset < op.Offset + op.Length; offset += 2)
                words.Add(_buffer.ReadWord(offset));
        }
        int size = 2 * (setup.Count + words.Count) + 4;
        if (size >= exit - test.Offset || 2 * words.Count + 2 > 32768) return false;

        _buffer.Branches.Remove(done);
        WriteReverse(test.Offset, setup, words);
        return true;

        void WriteReverse(int at, List<int> prefix, List<int> loop)
        {
            MoveLabelsToOffset(at, exit, at);
            _buffer.Branches.Remove(repeat);
            foreach (int word in prefix) { _buffer.WriteWord(at, word); at += 2; }
            _buffer.Labels[repeat.Target] = at;
            foreach (int word in loop) { _buffer.WriteWord(at, word); at += 2; }
            _buffer.WriteWord(at, 0x51C8 | counter);
            _buffer.WriteWord(at + 2, 0);
            _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
            _buffer.RemoveBytes(at + 4, exit - at - 4);
        }

        void Advance(int address, int width)
        {
            setup.Add(0x41E8 | address << 9 | address);
            setup.Add(count.Value * width);
        }
    }

    private static int ReverseAccessWidth(int op) => (op >> 12) switch { 1 => 1, 3 => 2, _ => 4 };

    private static ParallelPointers? PlanRuntimeReverse(IReadOnlyList<M68kEmittedInstruction> code,
        int body, int latch, int counter, ushort liveAddresses, int liveData, M68kInstructionDataflow flow,
        out int scratch)
    {
        scratch = -1;
        int width;
        ParallelPointers plan;
        if (PlanCopyOrFill(code, body, latch, counter, -1, liveAddresses, liveData)
            is { Setup: [_, _], Body: [var move] } copy && (move & 0x38) == 0x18)
        {
            width = ReverseAccessWidth(move);
            scratch = code[latch - 1].Opcode & 7;
            // Use the discarded transfer register for both end pointers.
            plan = new([], [(move & 0xFE07) | 0x120]);
            foreach (int setup in copy.Setup)
            {
                plan.Setup.Add(setup);
                plan.Setup.Add(0xD1C0 | (setup & 0xE00) | scratch);
            }
        }
        else if (PlanPointerInduction(code, body, latch, counter, liveAddresses, flow) is { } single &&
            single.End == code[latch].Offset && (code[body].Opcode & 0xF1FF) == (0x2000 | counter))
        {
            width = ReverseAccessWidth(single.Load);
            scratch = code[body].Opcode >> 9 & 7;
            plan = new([], [single.Load + 8]);
            if (single.Initialize != 0) plan.Setup.Add(single.Initialize);
            plan.Setup.Add(0xD1C0 | (single.Load & 7) << 9 | scratch);
        }
        else return null;
        if (scratch == counter || (liveData & (1 << scratch)) != 0) return null;
        if (width == 4) plan.Setup.Insert(0, 0xE588 | scratch);
        if (width == 2) plan.Setup.Insert(0, 0xD080 | scratch << 9 | scratch);
        return plan;
    }
}
