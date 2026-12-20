/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private readonly record struct DistanceSample(StreamPointer Pointer, int Value, bool Signed);

    private static bool ReadDistanceSample(IReadOnlyList<M68kEmittedInstruction> code,
        ref int at, int end, StreamPointer pointer, out DistanceSample sample)
    {
        sample = default;
        if (at >= end || pointer.Offset != 0 || pointer.Stride is not (1 or 2 or 4)) return false;
        int value = code[at].Opcode >> 9 & 7;
        bool clear = code[at].Opcode == (0x7000 | value << 9);
        if (clear) at++;
        if (at >= end || code[at++].Opcode != (StreamMove(pointer.Stride) | value << 9 | pointer.LoadMode))
            return false;
        bool signed = !clear && pointer.Stride < 4;
        if (signed)
        {
            if (at < end && (code[at].Opcode & 0xF1FF) == (0x2000 | value))
                value = code[at++].Opcode >> 9 & 7;
            if (pointer.Stride == 1 && (at >= end || code[at++].Opcode != (0x4880 | value))) return false;
            if (at >= end || code[at++].Opcode != (0x48C0 | value)) return false;
        }
        sample = new(pointer, value, signed);
        return true;
    }

    private static bool ReadDistanceInputs(IReadOnlyList<M68kEmittedInstruction> code,
        ref int at, int end, int index, M68kInstructionDataflow flow,
        out DistanceSample left, out DistanceSample? right, out int result)
    {
        left = default;
        right = null;
        result = -1;
        if (!TryStreamPointer(code, ref at, end, index, out var src) ||
            !ReadDistanceSample(code, ref at, end, src, out left)) return false;
        result = left.Value;
        int next = at;
        if (!TryStreamPointer(code, ref next, end, index, out var other)) return true;
        if (other.Stride != src.Stride || other.Offset != 0 || next >= end ||
            (other.Temp & (1 << result)) != 0) return false;
        if (src.Stride == 4 && code[next].Opcode == (0x9080 | result << 9 | other.LoadMode))
        {
            right = new(other, -1, false);
            at = next + 1;
            return true;
        }
        if (!ReadDistanceSample(code, ref next, end, other, out var second) || second.Signed != left.Signed)
            return false;
        for (int i = at; i < next; i++)
            if (!flow.TryGetFacts(code[i].Offset, out var facts) ||
                (facts.Effects.DefinesData & (1 << result)) != 0) return false;
        if (next < end && (code[next].Opcode & 0xF1FF) == (0x2000 | result))
            result = code[next++].Opcode >> 9 & 7;
        if (next >= end || result == second.Value ||
            code[next++].Opcode != (0x9080 | result << 9 | second.Value)) return false;
        right = second;
        at = next;
        return true;
    }

    // The emitter places the negative edge after the return. Move it
    // inside DBRA only if its sole predecessor is the sign test and
    // the only successor rejoins at the original add or store.
    private bool TryFoldAbsoluteStream(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, M68kInstructionDataflow flow)
    {
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target <= jump.Offset || target - jump.Offset > 112 || !TryGetBranch(jump.Offset, out var initial))
            return false;
        int test = InstructionIndexAtOrAfter(code, target), latch = test;
        if (test < start + 7 || test >= code.Count || code[test].Offset != target ||
            code[test - 1].Opcode != (0x5280 | index) ||
            !ReadScanLimit(code, start, index, ref latch, flow, out int bound, out int count) ||
            latch + 4 >= code.Count) return false;
        var back = code[latch];
        var sign = code[test - 3];
        var use = code[test - 2];
        var neg = code[latch + 3];
        var resume = code[latch + 4];
        int begin = code[start].Offset, exit = code[latch + 1].Offset;
        int cold = neg.Offset, coldEnd = resume.Offset + resume.Length;
        if ((back.Opcode & 0xFF00) is not (0x6D00 or 0x6500) || back.TargetOffset != code[start + 2].Offset ||
            (sign.Opcode & 0xFF00) is not (0x6D00 or 0x6B00) || sign.TargetOffset != cold ||
            code[latch + 2].Opcode != 0x4E75 || code[latch + 2].Offset + 2 != cold ||
            (resume.Opcode & 0xFF00) != 0x6000 || resume.TargetOffset != use.Offset ||
            !TryGetBranch(back.Offset, out var repeat) || !TryGetBranch(sign.Offset, out var negative) ||
            !TryGetBranch(resume.Offset, out var join) || neg.Offset + 2 != resume.Offset ||
            !neg.IsDecoded || !resume.IsDecoded || HasInternalLabel(neg) || HasInternalLabel(resume) ||
            HasAddressFixup(neg) || HasAddressFixup(resume) ||
            _assembler.TryGetInstructionEffects(neg.Offset, out _) ||
            _assembler.TryGetInstructionEffects(resume.Offset, out _) ||
            !HasSingleLoopEntry(begin, exit, join, jump.Offset, exit) || HasNamedEntry(cold - 1, coldEnd) ||
            !HasSingleLoopEntry(cold - 1, coldEnd, negative, cold, coldEnd)) return false;
        List<BranchFixup> branches = [initial, negative, repeat, join];
        int at = start + 2, stop = test - 3;
        if (!ScanRegisters(code, start, latch + 1, index, test - 1, bound, flow, branches,
                out int live, out int written) ||
            !ReadDistanceInputs(code, ref at, stop, index, flow, out var left, out var right, out int value) ||
            neg.Opcode != (0x4480 | value)) return false;

        int acc = Accumulator(use.Opcode, value);
        StreamPointer? output = null;
        if (acc < 0)
        {
            if (!TryStreamPointer(code, ref at, stop, index, out var dst) || dst.Scratch == 0 ||
                dst.Stride != left.Pointer.Stride || dst.Offset != 0 || (dst.Temp & (1 << value)) != 0 ||
                use.Opcode != (StreamMove(dst.Stride) | dst.Cursor << 9 | 0x80 | value)) return false;
            output = dst;
        }
        if (at + 2 == stop && (code[at].Opcode & 0xF1FF) == 0x7000 &&
            (code[at].Opcode >> 9 & 7) != value) at++;
        bool tested = at + 1 == stop && (code[at].Opcode == (0x4A80 | value) ||
            (code[at].Opcode & 0xF1FF) == (0x2000 | value));
        if (!tested && (at != stop || output != null ||
            right != null && left.Pointer.Stride == 4 && (sign.Opcode & 0xFF00) == 0x6D00)) return false;

        int bases = (1 << left.Pointer.Base) | (right is { } r ? 1 << r.Pointer.Base : 0) |
            (output is { } dest ? 1 << dest.Base : 0);
        if (!CheckDistanceRegisters(code, start, latch + 1, test - 2, acc, bases,
            live, written, flow)) return false;
        int counter = bound >= 0 && ((live | bases) & (1 << bound)) == 0 ? bound : index;
        if (counter >= 8)
        {
            // An address-register index needs a dead data scratch.
            int free = written & 255 & ~(live | bases | (1 << value) | (1 << left.Value));
            if (acc >= 0) free &= ~(1 << acc);
            if (right is { Value: >= 0 } rhs) free &= ~(1 << rhs.Value);
            if (free == 0) return false;
            counter = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        }

        int used = live >> 8;
        if (acc >= 8) used |= 1 << (acc - 8);
        var plan = new ArithmeticStream();
        if (!EmitDistanceInputs(left, right, value, plan, bases, ref used, false)) return false;
        // Test the sign of the truncated difference, including when
        // SUB.L overflowed. BLT would also inspect the overflow flag.
        int positive = plan.Branch(10);
        plan.Body.Add((right != null && left.Pointer.Stride == 1 ? 0x4440 : 0x4480) | value);
        plan.Join(positive, join.Target);
        if (output is { } sink)
        {
            int cursor = AllocateStreamCursor(sink, bases, sink.Scratch, ref used, plan.Setup);
            if (cursor < 0) return false;
            plan.Body.Add(StreamMove(sink.Stride) | cursor << 9 | 0xC0 | value);
        }
        else plan.Body.Add(use.Opcode);
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, repeat.Target,
            initial.Target, branches, cold, coldEnd);
    }

    private bool TryFoldSquaredStream(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, M68kInstructionDataflow flow)
    {
        int at = start + 1;
        if (!ReadScanLimit(code, start, index, ref at, flow, out int bound, out int count)) return false;
        var done = code[at++];
        if ((done.Opcode & 0xFF00) is not (0x6C00 or 0x6400) || done.TargetOffset is not { } exit ||
            exit <= done.Offset || exit - done.Offset > 128) return false;
        int end = InstructionIndexAtOrAfter(code, exit), begin = code[start].Offset;
        if (end < at + 8 || end >= code.Count || code[end].Offset != exit ||
            (code[end - 1].Opcode & 0xFF00) != 0x6000 || code[end - 1].TargetOffset != code[start + 1].Offset ||
            code[end - 2].Opcode != (0x5280 | index) || !TryGetBranch(done.Offset, out var stop) ||
            !TryGetBranch(code[end - 1].Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, exit, repeat, begin, code[end - 1].Offset)) return false;
        int add = end - 3;
        if (!ReadDistanceInputs(code, ref at, add, index, flow, out var left, out var right, out int value) ||
            right is not { } rhs || left.Pointer.Stride > 2) return false;
        bool wide = left.Pointer.Stride == 2;
        if (wide)
        {
            if (value != 1 || at + 12 != add || code[at].Opcode != 0x2001 ||
                !IsLongProduct(code, at + 1)) return false;
        }
        else if (at + 1 != add || code[at].Opcode != (0xC1C0 | value << 9 | value)) return false;

        int acc = Accumulator(code[add].Opcode, wide ? 0 : value);
        int bases = (1 << left.Pointer.Base) | (1 << rhs.Pointer.Base);
        List<BranchFixup> branches = [stop, repeat];
        if (acc < 0 || !ScanRegisters(code, start, end, index, end - 2, bound, flow, branches,
                out int live, out int written) ||
            !CheckDistanceRegisters(code, start, end, add, acc, bases, live, written, flow)) return false;
        int counter = bound >= 0 && ((live | bases) & (1 << bound)) == 0 ? bound : index;
        int used = live >> 8;
        if (acc >= 8) used |= 1 << (acc - 8);
        var plan = new ArithmeticStream();
        if (!EmitDistanceInputs(left, right, value, plan, bases, ref used, true)) return false;
        // A byte difference fits MULS.W. For words, take the unsigned
        // magnitude first so even (+32767) - (-32768) squares exactly.
        if (wide)
        {
            string multiply = repeat.Target + ":square";
            if (_buffer.Labels.ContainsKey(multiply)) return false;
            int positive = plan.Branch(10);
            plan.Body.Add(0x4480 | value);
            plan.Join(positive, multiply);
        }
        plan.Body.Add((wide ? 0xC0C0 : 0xC1C0) | value << 9 | value);
        plan.Body.Add((code[add].Opcode & ~7) | value);
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, repeat.Target,
            stop.Target, branches);
    }

    private static int Accumulator(int op, int value)
    {
        int reg = op >> 9 & 7;
        if (op == (0xD080 | reg << 9 | value)) return reg;
        if (reg < 7 && op == (0xD1C0 | reg << 9 | value)) return reg + 8;
        return -1;
    }

    private static bool CheckDistanceRegisters(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, int update, int accumulator, int bases, int live, int written, M68kInstructionDataflow flow)
    {
        int result = accumulator < 0 ? 0 : 1 << accumulator;
        if ((written & (bases | (live & ~result))) != 0) return false;
        if (accumulator < 0) return true;
        for (int i = start; i < end; i++)
            if (i != update && (!flow.TryGetFacts(code[i].Offset, out var facts) ||
                ((facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8) & result) != 0)) return false;
        return true;
    }

    private static bool EmitDistanceInputs(DistanceSample left, DistanceSample? right, int result,
        ArithmeticStream plan, int bases, ref int used, bool square)
    {
        int first = AllocateStreamCursor(left.Pointer, bases, left.Pointer.Scratch, ref used, plan.Setup);
        if (first < 0) return false;
        int stride = left.Pointer.Stride;
        bool wordDifference = stride == 1 && right != null;
        if (stride < 4 && (!left.Signed || wordDifference && !square))
            (square ? plan.Body : plan.Setup).Add(0x7000 | result << 9);
        Read(first, result);
        if (right is not { } rhs) return true;
        int second = AllocateStreamCursor(rhs.Pointer, bases, rhs.Pointer.Scratch, ref used, plan.Setup);
        if (second < 0) return false;
        if (stride == 4)
            plan.Body.Add(0x9098 | result << 9 | second);
        else
        {
            // The magnitude fits the original unsigned sample width.
            // After NEG.L or a nonnegative difference the high bits
            // are zero again, unless a subsequent multiply changes them.
            if (!rhs.Signed) plan.Setup.Add(0x7000 | rhs.Value << 9);
            Read(second, rhs.Value);
            plan.Body.Add((wordDifference ? 0x9040 : 0x9080) | result << 9 | rhs.Value);
        }
        return true;

        void Read(int cursor, int reg)
        {
            plan.Body.Add(StreamMove(stride) | reg << 9 | 0x18 | cursor);
            if (!left.Signed) return;
            if (stride == 1) plan.Body.Add(0x4880 | reg);
            if (!wordDifference) plan.Body.Add(0x48C0 | reg);
        }
    }
}
