/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool ReadDistanceInputs(IReadOnlyList<M68kEmittedInstruction> code,
        ref int at, int end, int index, M68kInstructionDataflow flow,
        out StreamSample left, out StreamSample? right, out int result, int windowStart = -1)
    {
        bool window = windowStart >= 0;
        left = default;
        right = null;
        result = -1;
        if (!TryWindowPointer(code, ref at, end, index, flow, windowStart, out var src, out _) ||
            !ReadStreamSample(code, ref at, end, src, out left, window)) return false;
        result = left.Value;
        int next = at;
        if (!TryWindowPointer(code, ref next, end, index, flow, windowStart, out var other, out int zero)) return true;
        if (other.Stride != src.Stride || !window && other.Offset != 0 || next >= end ||
            (other.Temp & (1 << result)) != 0) return false;
        if (src.Stride == 4 && code[next].Opcode == (0x9080 | result << 9 | other.LoadMode))
        {
            right = new(other, -1, false);
            at = next + 1;
            return true;
        }
        if (!ReadStreamSample(code, ref next, end, other, out var second, window, left.Signed ? -1 : zero) ||
            second.Signed != left.Signed)
            return false;
        if (!PreservesSamples(code, at, next, 1 << result, flow)) return false;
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
        if (!CheckAccumulatorRegisters(code, start, latch + 1, test - 2, acc, bases,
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
        if (!EmitMagnitude(left, right, value, plan, bases, ref used, join.Target, output == null))
            return false;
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

    // In a signed word square, trade the address accumulator for the
    // data register used by the second sample. MOVEA.W and SUBA.W now
    // sign-extend both operands, including differences outside Int16.
    // The sample order, long multiply, zero guard and DBcc stay intact.
    private bool TryAssignSquareAccumulator(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu == M68kCpuTarget.M68000 || (code[i].Opcode & 0xF1F8) != 0x91C8 ||
            i + 11 >= code.Count) return false;
        var b = new RunBody(code, i);
        int temp = b.Src(0), counter = b.Src(1), product = b.Dest(3), sum = b.Dest(5);
        int left = b.Src(3), right = b.Src(5);
        if (!RunBody.Distinct(counter, product, sum) || temp == 7 || left == 7 || right == 7 ||
            temp == left || temp == right || !b.Match(0, 0x91C8 | temp << 9 | temp, 0x5340 | counter) ||
            !b.Match(3, 0x3018 | product << 9 | left, 0x48C0 | product, 0x3018 | sum << 9 | right,
                0x48C0 | sum, 0x9080 | product << 9 | sum, 0x4C00 | product, 0xD1C0 | temp << 9 | product) ||
            b[8].Length != 4 || b[8].ExtensionWord != (0x0800 | product << 12)) return false;

        bool limited = (b[10].Opcode & 0xFFF8) == (0xB1C0 | temp << 9);
        int latch = limited ? 11 : 10;
        if (i + latch + 1 >= code.Count || limited && b.Src(10) == sum ||
            !b.Branch(2, 0x6500, latch + 1) || !TryGetBranch(b[2].Offset, out _) ||
            b[latch].Kind != M68kInstructionKind.Dbcc || b[latch].TargetOffset != b[3].Offset ||
            (b[latch].Opcode & (limited ? 0xF0FF : 0xFFFF)) != ((limited ? 0x50C8 : 0x51C8) | counter) ||
            !TryGetBranch(b[latch].Offset, out var repeat)) return false;
        var result = b[latch + 1];
        int end = result.Offset + 2;
        if (result.Opcode != (0x2008 | sum << 9 | temp) ||
            !flow.TryGetFacts(result.Offset, out var output) ||
            (output.LiveAddressAfter & (1 << temp)) != 0 || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !HasSingleLoopEntry(b[0].Offset, end, repeat, b[0].Offset, b[latch].Offset) ||
            _assembler.HasRequestedAlignmentInRange(b[3].Offset + 1, end) || RisksLoopPadding(end, 6)) return false;
        for (int p = 0; p <= latch + 1; p++)
        {
            var op = b[p];
            if (p > 0 && b[p - 1].Offset + b[p - 1].Length != op.Offset ||
                !op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                p != 2 && p != latch && op.Kind != M68kInstructionKind.Normal) return false;
        }

        _buffer.WriteWord(b[0].Offset, 0x7000 | sum << 9);
        _buffer.WriteWord(b[3].Offset, 0x3058 | temp << 9 | left);
        _buffer.WriteWord(b[4].Offset, 0x90D8 | temp << 9 | right);
        _buffer.WriteWord(b[5].Offset, 0x2008 | product << 9 | temp);
        _buffer.WriteWord(b[9].Offset, 0xD080 | sum << 9 | product);
        if (limited) _buffer.WriteWord(b[10].Offset, 0xB080 | sum << 9 | b.Src(10));
        MoveLabelsToOffset(result.Offset, end, end);
        _buffer.RemoveBytes(result.Offset, 2);
        MoveLabelsToOffset(b[6].Offset, b[8].Offset, b[3].Offset);
        _buffer.RemoveBytes(b[6].Offset, 4);
        return true;
    }

    private ArithmeticStream? PlanSquaredStream(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, int at, int step, int index, int live, int written, M68kInstructionDataflow flow,
        string loop, out int bases)
    {
        bases = 0;
        int add = step - 1;
        if (!ReadDistanceInputs(code, ref at, add, index, flow, out var left, out var right, out int value) ||
            right is not { } rhs || left.Pointer.Stride > 2) return null;
        bool wide = left.Pointer.Stride == 2;
        bool native = wide && _cpu != M68kCpuTarget.M68000 && at + 2 == add &&
            code[at + 1].Opcode == 0x4C01 && code[at + 1].ExtensionWord == 0x0800;
        if (wide)
        {
            if (value != 1 || at >= add || code[at].Opcode != 0x2001 ||
                !native && (at + 12 != add || !IsLongProduct(code, at + 1))) return null;
        }
        else if (at + 1 != add || code[at].Opcode != (0xC1C0 | value << 9 | value)) return null;

        int acc = Accumulator(code[add].Opcode, wide ? 0 : value);
        bases = (1 << left.Pointer.Base) | (1 << rhs.Pointer.Base);
        if (acc < 0 || !CheckAccumulatorRegisters(code, start, end, add, acc, bases, live, written, flow)) return null;
        int used = live >> 8;
        if (acc >= 8) used |= 1 << (acc - 8);
        var plan = new ArithmeticStream();
        // A byte difference fits MULS.W. A word difference needs 17
        // signed bits. Square it directly on 020+ or use the unsigned
        // magnitude on the 68000, including (+32767) - (-32768).
        if (wide && !native)
        {
            string multiply = loop + ":square";
            if (_buffer.Labels.ContainsKey(multiply) ||
                !EmitMagnitude(left, rhs, value, plan, bases, ref used, multiply, false)) return null;
        }
        else if (!EmitSquareDifference(left, rhs, value, plan, bases, used, written)) return null;
        if (native)
        {
            plan.Body.Add(0x4C00 | value);
            plan.Body.Add(0x0800 | value << 12);
        }
        if (!native) plan.Body.Add((wide ? 0xC0C0 : 0xC1C0) | value << 9 | value);
        plan.Body.Add((code[add].Opcode & ~7) | value);
        return plan;
    }

    private static int Accumulator(int op, int value)
    {
        int reg = op >> 9 & 7;
        if (op == (0xD080 | reg << 9 | value)) return reg;
        if (reg < 7 && op == (0xD1C0 | reg << 9 | value)) return reg + 8;
        return -1;
    }

    // The absolute difference of two n-bit samples fits n unsigned
    // bits. SUB at the sample width compares the original operands.
    // BGE uses N xor V for signed inputs, including overflow, and BCC
    // uses the borrow for unsigned inputs. NEG at that same width then
    // produces the magnitude even for the most negative difference.
    private static bool EmitMagnitude(StreamSample left, StreamSample? right, int result,
        ArithmeticStream plan, int bases, ref int used, string join, bool fullResult)
    {
        int first = AllocateStreamCursor(left.Pointer, bases, left.Pointer.Scratch, ref used, plan.Setup);
        if (first < 0) return false;
        int stride = left.Pointer.Stride;
        int size = stride == 1 ? 0 : stride == 2 ? 0x40 : 0x80;
        if (stride < 4 && fullResult) plan.Setup.Add(0x7000 | result << 9);
        plan.Body.Add(StreamMove(stride) | result << 9 | 0x18 | first);
        int condition = 10; // BPL for a single value or a wrapping long subtraction.
        if (right is { } rhs)
        {
            int second = AllocateStreamCursor(rhs.Pointer, bases, rhs.Pointer.Scratch, ref used, plan.Setup);
            if (second < 0) return false;
            plan.Body.Add(0x9018 | size | result << 9 | second);
            if (stride < 4) condition = left.Signed ? 12 : 4;
        }
        else if (stride < 4 && !left.Signed) return true;
        int positive = plan.Branch(condition);
        plan.Body.Add(0x4400 | size | result);
        plan.Join(positive, join);
        return true;
    }

    private static bool EmitSquareDifference(StreamSample left, StreamSample right, int result,
        ArithmeticStream plan, int bases, int used, int written)
    {
        int first = AllocateStreamCursor(left.Pointer, bases, left.Pointer.Scratch, ref used, plan.Setup);
        int second = AllocateStreamCursor(right.Pointer, bases, right.Pointer.Scratch, ref used, plan.Setup);
        if (first < 0 || second < 0) return false;
        int stride = left.Pointer.Stride;
        int acc = StreamWordAccumulator(written, bases, used);
        if (stride == 2 && left.Signed && acc >= 0)
        {
            // MOVEA.W and SUBA.W both sign-extend to 32 bits.
            plan.Body.Add(0x3058 | acc << 9 | first);
            plan.Body.Add(0x90D8 | acc << 9 | second);
            plan.Body.Add(0x2008 | result << 9 | acc);
            return true;
        }

        // The multiplication overwrites the result on each iteration.
        // The independent subtrahend only needs one zero seed.
        if (!left.Signed)
        {
            plan.Body.Add(0x7000 | result << 9);
            plan.Setup.Add(0x7000 | right.Value << 9);
        }
        Read(first, result);
        Read(second, right.Value);
        plan.Body.Add((stride == 1 ? 0x9040 : 0x9080) | result << 9 | right.Value);
        return true;

        void Read(int cursor, int reg)
        {
            plan.Body.Add(StreamMove(stride) | reg << 9 | 0x18 | cursor);
            if (left.Signed) plan.Body.Add((stride == 1 ? 0x4880 : 0x48C0) | reg);
        }
    }
}
