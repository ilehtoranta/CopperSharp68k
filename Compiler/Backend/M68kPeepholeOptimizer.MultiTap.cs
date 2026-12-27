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
            !(taps == 4 && signed && _cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060) &&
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
        // Two carry rotations lose to wide arithmetic on the 68020.
        // For a reused window, prefer keeping an adjacent pair sum
        // except on the 68000 where long additions are more expensive.
        if (doubleMiddle && !signed && _cpu != M68kCpuTarget.M68020 &&
            (!reuse || _cpu == M68kCpuTarget.M68000 && width == 2))
            EmitUnsignedSmooth(plan, read, write, values[..regs], width, reuse);
        else if (signed && width == 2 && acc >= 0 && reuse &&
            (taps == 3 || bound >= 0 && origin == 0 && _cpu == M68kCpuTarget.M68020))
            EmitSignedPairs(plan, read, write, values, acc, taps == 4);
        else if (signed && width == 2 && acc >= 0)
            EmitSignedWordFilter(plan, read, write, values[..regs], taps, acc, reuse, advance);
        else
        {
            // Moving one add to setup shifts the 020 loop header. A
            // short entry branch absorbs the word. With no entry branch
            // keep the fixed-count loop at its original alignment.
            bool pairs = reuse && (doubleMiddle && (bound >= 0 || _cpu != M68kCpuTarget.M68020) ||
                taps == 4 && !signed && (_cpu != M68kCpuTarget.M68020 || bound >= 0 && origin == 0));
            plan.CompactWordEntry = pairs && origin == 0 && _cpu == M68kCpuTarget.M68020;
            EmitMultiTap(plan, read, write, values[..regs], taps, width, signed, narrow, reuse, advance, pairs);
        }
        return plan;

        bool IsAdd(int op, int dest, int source) => op == (0xD080 | dest << 9 | source) ||
            width == 1 && !signed && op == (0xD040 | dest << 9 | source);
    }

    // The pair b+c survives in An, and c in the low word of Dn.
    // The weighted three-tap filter uses a+b and b+c. The four-tap
    // filter needs one extra pair, retained in a data register.
    private static void EmitSignedPairs(ArithmeticStream plan, int read, int write,
        ReadOnlySpan<int> values, int pair, bool four)
    {
        int sum = values[0], first = values[1], last = values[four ? 2 : 1];
        int load = 0x3018 | last << 9 | read;
        int add = 0xD0C0 | pair << 9 | last;
        if (four)
        {
            plan.CompactWordEntry = true;
            plan.Setup.Add(0x3018 | first << 9 | read);
            plan.Setup.Add(0x48C0 | first);
            plan.Body.Add(0x2000 | sum << 9 | first);
        }
        plan.Setup.Add(0x3058 | pair << 9 | read);
        if (four) plan.Setup.Add(0xD088 | first << 9 | pair);
        plan.Setup.Add(load);
        plan.Setup.Add(add);
        plan.Body.Add(0x2008 | (four ? first : sum) << 9 | pair);
        plan.Body.Add(0x3040 | pair << 9 | last);
        plan.Body.Add(load);
        plan.Body.Add(add);
        plan.Body.Add(0xD088 | sum << 9 | pair);
        plan.Body.Add(0xE480 | sum);
        plan.Body.Add(0x30C0 | write << 9 | sum);
    }

    // For unsigned samples the 1:2:1 filter equals
    // floor((floor((a + c) / 2) + b) / 2). Each ADD puts its extra
    // sum bit in X, so neither the samples nor the sum need widening.
    private static void EmitUnsignedSmooth(ArithmeticStream plan, int read, int write,
        ReadOnlySpan<int> values, int width, bool reuse)
    {
        int sum = values[0], middle = values[1], move = StreamMove(width);
        int size = width == 1 ? 0 : 0x40;
        int add = 0xD000 | size | sum << 9;
        int halve = 0xE210 | size | sum; // ROXR #1
        var body = plan.Body;
        var seed = reuse ? plan.Setup : body;
        seed.Add(move | sum << 9 | 0x18 | read);
        seed.Add(move | middle << 9 | (reuse ? 0x18 : 0x10) | read);
        if (reuse)
        {
            body.Add(move | values[2] << 9 | 0x18 | read);
            body.Add(add | values[2]);
        }
        else
        {
            // Read the right sample only after the middle sample.
            body.Add(add | 0x28 | read);
            body.Add(width);
        }
        body.Add(halve);
        body.Add(add | middle);
        body.Add(halve);
        body.Add(move | write << 9 | 0xC0 | sum);
        if (!reuse) return;
        body.Add(move | sum << 9 | middle);
        body.Add(move | middle << 9 | values[2]);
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
        int taps, int width, bool signed, bool narrow, bool reuse, bool advance, bool pairs)
    {
        int size = StreamMove(width), sum = values[0];
        int work = narrow ? width : width * 2;
        int add = (work == 1 ? 0xD000 : work == 2 ? 0xD040 : 0xD080) | sum << 9;
        var body = plan.Body;
        // In the four-tap mean the last sample c starts in the same
        // register that will load d. Copy it at the top of each trip,
        // so only three registers need initial zero extension.
        bool fourPairs = pairs && taps == 4;
        if (!signed && !narrow)
            for (int i = 0; i < values.Length; i++)
                if (!fourPairs || i != 2) plan.Setup.Add(0x7000 | values[i] << 9);
        for (int i = 0; i < taps; i++)
        {
            int value = values[fourPairs && i == 2 ? 3 : reuse ? i : Math.Min(i, values.Length - 1)];
            if (fourPairs && i == 3) body.Add(StreamMove(work) | values[2] << 9 | value);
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
            if (pairs)
            {
                // The three-tap filter adds a+b and b+c. The four-tap
                // filter adds a+b and c+d and carries b+c to the next trip.
                int pair = values[i - 1];
                words.Add((add & ~0x0E00) | pair << 9 | value);
                if (!seed) body.Add(add | pair);
                continue;
            }
            body.Add(add | value);
            if (!narrow && taps == 3 && i == 1) body.Add(add | value);
        }
        if (advance) body.Add(0x5188 | (2 * width) << 9 | read);
        if (!narrow)
            body.Add((signed ? 0xE400 : 0xE408) | (work == 2 ? 0x40 : 0x80) | sum);
        body.Add(size | write << 9 | 0xC0 | sum);
        if (reuse)
            for (int i = 1; i < (fourPairs ? 3 : taps); i++)
                body.Add(StreamMove(work) | values[i - 1] << 9 | values[i]);
    }
}
