/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Recognize a wrapping three-sample sum, a 1:2:1 filter or a
    // four-sample mean. Check the original scaling and arithmetic at
    // each tap, including copies that change the accumulator register.
    private ArithmeticStream? PlanMultiTap(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int origin, int bound, int live, int written,
        M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        int at = first;
        if (origin > 1 || end - first < 10 || (written & live) != 0 ||
            !TryStreamPointer(code, ref at, end, index, out var dst) || dst.Scratch == 0 ||
            dst.Offset != 0 || dst.Stride is not (1 or 2) ||
            !TryStreamPointer(code, ref at, end, index, out var src, true) ||
            src.Cursor == dst.Cursor || src.Stride != dst.Stride || src.Offset != -origin * src.Stride ||
            at >= end) return null;
        bases = (1 << src.Base) | (1 << dst.Base);
        if ((written & bases) != 0) return null;
        int width = src.Stride, size = StreamMove(width);
        int sum = code[at].Opcode >> 9 & 7;
        bool narrow = code[at].Opcode == (size | sum << 9 | src.LoadMode) &&
            at + 1 < end && code[at + 1].Opcode != ((width == 1 ? 0x4880 : 0x48C0) | sum) &&
            (width != 1 || code[at + 1].Opcode != (0x49C0 | sum));
        bool signed = false, doubleMiddle = false;
        if (narrow) at++;
        else
        {
            if (!ReadStreamSample(code, ref at, end, src, out var sample, true)) return null;
            sum = sample.Value;
            signed = sample.Signed;
        }
        int taps = 1;
        while (taps < 4)
        {
            int next = at;
            if (!TryStreamPointer(code, ref next, end, index, out var tap) || next >= end) break;
            if (tap.Base != src.Base || tap.Cursor == dst.Cursor || tap.Stride != width ||
                tap.Offset != (taps - origin) * width) return null;
            if (narrow)
            {
                if (!PreservesSamples(code, at, next, 1 << sum, flow) ||
                    code[next++].Opcode != ((width == 1 ? 0xD000 : 0xD040) | sum << 9 | tap.LoadMode))
                    return null;
            }
            else
            {
                if (!ReadStreamSample(code, ref next, end, tap, out var part, true) || part.Signed != signed ||
                    !PreservesSamples(code, at, next, 1 << sum, flow) || next >= end) return null;
                int value = part.Value;
                if (taps == 1)
                {
                    if ((code[next].Opcode & 0xF1FF) == (0x2000 | value))
                        value = code[next++].Opcode >> 9 & 7;
                    if (value == sum || next >= end) return null;
                    if (IsAdd(code[next].Opcode, value, value))
                    {
                        doubleMiddle = true;
                        next++;
                    }
                }
                if (next >= end) return null;
                int op = code[next++].Opcode;
                if (IsAdd(op, value, sum)) sum = value;
                else if (!IsAdd(op, sum, value)) return null;
            }
            at = next;
            taps++;
        }
        if (taps != (narrow || doubleMiddle ? 3 : 4) || at >= end) return null;
        if (!narrow)
        {
            if ((code[at].Opcode & 0xF1FF) == (0x2000 | sum)) sum = code[at++].Opcode >> 9 & 7;
            if (at >= end || code[at++].Opcode != (0xE480 | sum)) return null;
        }
        if (at + 2 == end && (code[at].Opcode & 0xF1FF) == (size | sum))
            sum = code[at++].Opcode >> 9 & 7;
        if (at + 1 != end || code[at].Opcode != (size | dst.Cursor << 9 | 0x80 | sum)) return null;

        var plan = new ArithmeticStream();
        int used = live >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        int write = AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return null;
        AdvanceWindowOutput(plan.Setup, write, origin * width);
        int free = 255 & ~(live | bases | (1 << index));
        if (bound >= 0) free &= ~(1 << bound);
        int available = System.Numerics.BitOperations.PopCount((uint)free);
        if (index >= 8 && (bound < 0 || ((live | bases) & (1 << bound)) != 0)) available--;
        // On 040/060 rotating the byte registers for a simple sum costs
        // more than reloading. Weighted filters still benefit from reuse.
        bool reuse = (width != 1 || doubleMiddle || _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020) &&
            available >= taps && src.Base != dst.Base &&
            _assembler.GeneratedCodeSizeOptions?.ReuseSlidingWindowLoads == true &&
            LoopRangeEligible(code[first].Offset, code[end].Offset);
        int regs = reuse ? taps : narrow ? 1 : 2;
        if (available < regs) return null;
        Span<int> values = stackalloc int[4];
        for (int i = 0; i < regs; i++)
        {
            int preferred = free & written;
            values[i] = System.Numerics.BitOperations.TrailingZeroCount((uint)(preferred != 0 ? preferred : free));
            free &= ~(1 << values[i]);
        }
        plan.SpareData = free;
        int acc = StreamWordAccumulator(written, bases, used);
        // Three postincrements and an indirect read save two displacement
        // words in a four-tap window. One SUBQ restores the original
        // advance. Keep all four reads in order, even for overlapping data.
        // The extra SUBQ costs a cycle per iteration on the 68020
        // and newer cores, so use displacements there.
        bool advance = !reuse && taps == 4 && _cpu == M68kCpuTarget.M68000;
        if (signed && width == 2 && acc >= 0)
            EmitSignedWordFilter(plan, read, write, values[..regs], taps, acc, reuse, advance);
        else
            EmitMultiTap(plan, read, write, values[..regs], taps, width, signed, narrow, reuse, advance);
        return plan;

        bool IsAdd(int op, int dest, int source) => op == (0xD080 | dest << 9 | source) ||
            width == 1 && !signed && op == (0xD040 | dest << 9 | source);
    }

    private static int TapReadMode(int i, bool reuse, bool advance)
    {
        if (reuse || i == 0) return 0x18;
        if (advance) return i == 3 ? 0x10 : 0x18;
        return i == 1 ? 0x10 : 0x28;
    }

    // MOVEA.W and ADDA.W accumulate signed words at full precision.
    // For the 1:2:1 filter add the middle sample twice from a register
    // so each source element still has exactly one read per tap.
    private static void EmitSignedWordFilter(ArithmeticStream plan, int read, int write,
        ReadOnlySpan<int> values, int taps, int acc, bool reuse, bool advance)
    {
        int sum = values[0], add = 0xD0C0 | acc << 9;
        var body = plan.Body;
        (reuse ? plan.Setup : body).Add(0x3058 | acc << 9 | read);
        for (int i = 1; i < taps; i++)
        {
            bool twice = taps == 3 && i == 1;
            if (reuse || twice)
            {
                int reg = values[i];
                var words = reuse && i < taps - 1 ? plan.Setup : body;
                words.Add((reuse ? 0x3018 : 0x3010) | reg << 9 | read);
                body.Add(add | reg);
                if (twice) body.Add(add | reg);
            }
            else
            {
                int mode = TapReadMode(i, false, advance);
                body.Add(add | mode | read);
                if (mode == 0x28) body.Add((i - 1) * 2);
            }
        }
        if (advance) body.Add(0x5988 | read); // SUBQ.L #4,An
        body.Add(0x2008 | sum << 9 | acc);
        body.Add(0xE480 | sum);
        body.Add(0x30C0 | write << 9 | sum);
        if (!reuse) return;
        body.Add(0x3040 | acc << 9 | values[1]);
        for (int i = 2; i < taps; i++)
            body.Add(0x3000 | values[i - 1] << 9 | values[i]);
    }

    private static void EmitMultiTap(ArithmeticStream plan, int read, int write, ReadOnlySpan<int> values,
        int taps, int width, bool signed, bool narrow, bool reuse, bool advance)
    {
        int size = StreamMove(width), sum = values[0];
        int work = narrow ? width : width * 2;
        int add = (work == 1 ? 0xD000 : work == 2 ? 0xD040 : 0xD080) | sum << 9;
        var body = plan.Body;
        // The shifted unsigned result fits the sample width again.
        if (!signed && !narrow)
            foreach (int reg in values) plan.Setup.Add(0x7000 | reg << 9);
        for (int i = 0; i < taps; i++)
        {
            int value = values[reuse ? i : Math.Min(i, values.Length - 1)];
            bool seed = reuse && i < taps - 1;
            var words = seed ? plan.Setup : body;
            int mode = TapReadMode(i, reuse, advance);
            bool memoryAdd = narrow && !reuse && i > 0;
            words.Add((memoryAdd ? add : size | value << 9) | mode | read);
            if (mode == 0x28) words.Add((i - 1) * width);
            if (memoryAdd) continue;
            if (signed)
            {
                if (width == 1) words.Add(0x4880 | value);
                else words.Add(0x48C0 | value);
            }
            if (i == 0) continue;
            body.Add(add | value);
            if (!narrow && taps == 3 && i == 1) body.Add(add | value);
        }
        if (advance) body.Add(0x5188 | (2 * width) << 9 | read);
        if (!narrow)
            body.Add((signed ? 0xE400 : 0xE408) | (work == 2 ? 0x40 : 0x80) | sum);
        body.Add(size | write << 9 | 0xC0 | sum);
        if (reuse)
            for (int i = 1; i < taps; i++)
                body.Add(StreamMove(work) | values[i - 1] << 9 | values[i]);
    }
}
