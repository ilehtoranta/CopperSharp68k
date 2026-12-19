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
        int count, int counter, M68kInstructionDataflow dataflow)
    {
        var test = code[start + 1];
        var stop = code[start + 2];
        if ((stop.Opcode & 0xFF00) is not (0x6D00 or 0x6B00) ||
            stop.TargetOffset is not { } exit || exit <= stop.Offset ||
            !TryGetBranch(stop.Offset, out var done) || !dataflow.TryGetFacts(exit, out var after) ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << counter)) != 0) return false;
        int body = start + 3, end = InstructionIndexAtOrAfter(code, exit);
        if (end < body + 3 || end >= code.Count || code[end].Offset != exit) return false;
        var sub = code[end - 2];
        var back = code[end - 1];
        if (sub.Opcode != (0x5380 | counter) || (back.Opcode & 0xFF00) != 0x6000 ||
            back.TargetOffset != test.Offset || !TryGetBranch(back.Offset, out var repeat) ||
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

        // If a one-past pointer does not fit LEA, DBRA alone still works.
        var setup = new List<int>();
        var words = new List<int>();
        int original = code[body].Offset;
        if (PlanPointerInduction(code, body, end - 2, counter, after.LiveAddressBefore, dataflow) is { } single &&
            count * Width(single.Load) <= short.MaxValue &&
            IsIndependentLoopBody(code, start, body, end, counter, 0, single, null, dataflow, out _))
        {
            if (single.Initialize != 0) setup.Add(single.Initialize);
            Advance(single.Load & 7, Width(single.Load));
            words.Add(single.Load + 8); // (An)+ -> -(An)
            original = single.End;
        }
        else if (PlanParallelPointers(code, body, end - 2, counter, counter, after.LiveAddressBefore, dataflow)
            is { Body: [var load, var store] } copy &&
            (load & 0xF1F8) is 0x1018 or 0x3018 or 0x2018 &&
            (store & 0xF1F8) == ((load & 0xF000) | 0xC0) &&
            (load >> 9 & 7) == (store & 7) && (after.LiveDataBefore & (1 << (store & 7))) == 0 &&
            count * Width(load) <= short.MaxValue)
        {
            int source = load & 7, destination = store >> 9 & 7;
            setup.AddRange(copy.Setup);
            Advance(source, Width(load));
            Advance(destination, Width(load));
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

        MoveLabelsToOffset(test.Offset, exit, test.Offset);
        _buffer.Branches.Remove(done);
        _buffer.Branches.Remove(repeat);
        int at = test.Offset;
        foreach (int word in setup) { _buffer.WriteWord(at, word); at += 2; }
        _buffer.Labels[repeat.Target] = at;
        foreach (int word in words) { _buffer.WriteWord(at, word); at += 2; }
        _buffer.WriteWord(at, 0x51C8 | counter);
        _buffer.WriteWord(at + 2, 0);
        _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
        _buffer.RemoveBytes(at + 4, exit - at - 4);
        return true;

        static int Width(int op) => (op >> 12) switch { 1 => 1, 3 => 2, _ => 4 };
        void Advance(int address, int width)
        {
            setup.Add(0x41E8 | address << 9 | address);
            setup.Add(count * width);
        }
    }
}
