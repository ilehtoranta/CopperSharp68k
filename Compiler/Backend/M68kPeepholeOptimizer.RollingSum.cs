/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // With longer windows the displacement is a separate literal.
    // Accept the copied index on either side of the literal, including
    // a copy made for the dominating loop test. Track the literal scratch
    // as well so it cannot hide a clobber of the first sample.
    private static bool TryWindowPointer(IReadOnlyList<M68kEmittedInstruction> code, ref int at, int end,
        int index, M68kInstructionDataflow flow, int start, out StreamPointer pointer, out int zeroAboveByte)
    {
        if (start >= 0 && TryWindowOffset(code, ref at, end, index, flow, start, out pointer, out zeroAboveByte))
            return true;
        zeroAboveByte = -1;
        return TryStreamPointer(code, ref at, end, index, out pointer, allowDecrement: start >= 0);
    }

    private static bool TryWindowOffset(IReadOnlyList<M68kEmittedInstruction> code, ref int at, int end,
        int index, M68kInstructionDataflow flow, int start, out StreamPointer pointer, out int zeroAboveByte)
    {
        zeroAboveByte = -1;
        pointer = default;
        if (at + 2 >= end || !TryReadLoopLimit(code[at], out int literal, out int span) ||
            span is <= 8 or > MaxWindowOrigin || literal == index) return false;

        int p = at + 1;
        int value = code[p].Opcode >> 9 & 7;
        int delta = span;
        if (code[p].Opcode == (0xD080 | literal << 9 | index))
        {
            value = literal;
            p++;
        }
        else
        {
            if (value == literal || value == index) return false;
            if (code[p].Opcode == (0x2000 | value << 9 | index)) p++;
            else if (code[start + 1].Opcode != (0x2000 | value << 9 | index) ||
                !PreservesSamples(code, start + 2, at, 1 << value, flow)) return false;
            if (code[p++].Opcode != (0x9080 | value << 9 | literal)) return false;
            delta = -span;
            if (span <= byte.MaxValue) zeroAboveByte = literal;
        }

        int stride = 1;
        while (p < end && stride < 4)
        {
            int op = code[p].Opcode;
            if (op == (0xD080 | value << 9 | value) || op == (0xE388 | value)) stride *= 2;
            else if (op == (0xE588 | value) && stride == 1) stride = 4;
            else break;
            p++;
        }
        if (p >= end || !TryStreamAddress(code, ref p, end, value, stride, delta * stride,
            (1 << value) | (1 << literal), out pointer)) return false;
        at = p;
        return true;
    }

    // sum += src[i] - src[i - span] or src[i + span] - src[i].
    // Both samples are read in source order before any store. The
    // optional arithmetic shift applies to a copy of the running sum.
    private ArithmeticStream? PlanRollingSum(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int end, int at, int step, int index, int origin, int live, int written,
        M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        if (step - at < 9 || (code[step - 1].Opcode & 0x01F0) != 0x0080 ||
            !ReadDistanceInputs(code, ref at, step, index, flow, out var incoming, out var outgoing,
                out int delta, windowStart: start) || outgoing is not { } old || at >= step) return null;
        var src = old.Pointer;
        int width = src.Stride, gap = incoming.Pointer.Offset - src.Offset;
        if (src.Base != incoming.Pointer.Base || src.Offset != -origin * width ||
            gap <= 0 || gap > short.MaxValue || gap % width != 0) return null;
        int update = at, acc = Accumulator(code[at++].Opcode, delta);
        if (acc < 0 || !TryStreamPointer(code, ref at, step, index, out var dst) || dst.Scratch == 0 ||
            dst.Offset != 0 || dst.Stride is not (1 or 2 or 4) || at >= step) return null;
        int store = code[step - 1].Opcode, result = store & 15, shift = 0;
        if (store != (StreamMove(dst.Stride) | dst.Cursor << 9 | 0x80 | result) ||
            dst.Stride == 1 && result >= 8) return null;
        if (at + 3 == step && result < 8 && code[at].Opcode == (0x2000 | result << 9 | acc) &&
            (code[at + 1].Opcode & 0xF1FF) == (0xE080 | result))
            shift = code[at + 1].Opcode;
        else if (at + 1 != step || result != acc) return null;
        bases = (1 << src.Base) | (1 << dst.Base);
        if (!CheckAccumulatorRegisters(code, start, end, update, acc, bases, live, written, flow)) return null;

        var plan = new ArithmeticStream();
        int used = (live | (1 << acc)) >> 8;
        int trailing = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        int write = AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        int free = 0x3F & ~(used | (bases >> 8));
        if (trailing < 0 || write < 0 || free == 0) return null;
        int leading = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        plan.Setup.AddRange([0x41E8 | leading << 9 | trailing, gap]); // LEA gap(An),Am
        AdvanceWindowOutput(plan.Setup, write, origin * dst.Stride);

        int scratch = incoming.Value;
        if (shift != 0 && result == scratch && old.Value >= 0) scratch = old.Value;
        bool direct = width == 4 || width == 2 && incoming.Signed && acc >= 8;
        if (!direct && !incoming.Signed && scratch == result) return null;
        if (!direct && !incoming.Signed) plan.Setup.Add(0x7000 | scratch << 9);
        plan.SpareData = written & 255 & ~((1 << acc) | (1 << result) | (direct ? 0 : 1 << scratch));
        Accumulate(0xD000, leading);
        Accumulate(0x9000, trailing);
        if (shift != 0)
        {
            plan.Body.Add(0x2000 | result << 9 | acc);
            plan.Body.Add(shift);
        }
        plan.Body.Add(StreamMove(dst.Stride) | write << 9 | 0xC0 | result);
        return plan;

        void Accumulate(int op, int cursor)
        {
            bool signedWord = incoming.Signed && acc >= 8;
            int mode = acc < 8 ? 0x80 : signedWord ? 0xC0 : 0x1C0;
            if (!direct)
            {
                plan.Body.Add(StreamMove(width) | scratch << 9 | 0x18 | cursor);
                if (incoming.Signed && acc < 8) plan.Body.AddRange(SampleExtensions(width, scratch));
                else if (incoming.Signed && width == 1) plan.Body.Add(0x4880 | scratch);
            }
            plan.Body.Add(op | (acc & 7) << 9 | mode | (direct ? 0x18 | cursor : scratch));
        }
    }

    private static void AdvanceWindowOutput(List<int> setup, int cursor, int bytes)
    {
        if (bytes == 0) return;
        if (bytes <= 8) setup.Add(0x5088 | (bytes & 7) << 9 | cursor);
        else setup.AddRange([0x41E8 | cursor << 9 | cursor, bytes]);
    }
}
