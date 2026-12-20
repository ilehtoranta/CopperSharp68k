/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Keep the full running value even when each store truncates it.
    // ADDA.W and SUBA.W sign extend a signed delta directly from RAM.
    private static ArithmeticStream? PlanPrefix(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int end, int at, int step, int index, int bound, int live, int written,
        M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        if (!TryStreamPointer(code, ref at, step, index, out var src) || src.Offset != 0 ||
            src.Stride is not (1 or 2 or 4) || at >= step) return null;
        int sample = code[at].Opcode >> 9 & 7;
        bool clear = code[at].Opcode == (0x7000 | sample << 9);
        if (clear) at++;
        if (at >= step) return null;
        bool loaded = code[at].Opcode == (StreamMove(src.Stride) | sample << 9 | src.LoadMode);
        if (loaded) at++;
        else if (clear || src.Stride == 1) return null;
        bool signed = !clear && src.Stride < 4;
        if (signed && src.Stride == 1 && (at >= step || code[at++].Opcode != (0x4880 | sample))) return null;
        bool extend = signed && loaded && at < step && code[at].Opcode == (0x48C0 | sample);
        if (extend) at++;
        if (at >= step) return null;
        int update = at, op = code[at++].Opcode;
        int acc = op >> 9 & 7;
        int source = loaded ? sample : src.LoadMode;
        int arithmetic = (op & 0xF000) | acc << 9;
        if ((op & 0xF000) is not (0x9000 or 0xD000)) return null;
        if (op == (arithmetic | (signed && !extend ? 0xC0 : 0x1C0) | source)) acc += 8;
        else if (op != (arithmetic | 0x80 | source) || signed && !extend) return null;
        if (acc == 15 || !TryStreamPointer(code, ref at, step, index, out var dst) || dst.Offset != 0 ||
            dst.Scratch == 0 || dst.Stride is not (1 or 2 or 4) || at >= step) return null;
        int stored = acc;
        if (at + 2 == step && (code[at].Opcode & 0xF1FF) == (0x2000 | acc))
            stored = code[at++].Opcode >> 9 & 7;
        if (at + 1 != step || dst.Stride == 1 && stored >= 8 ||
            code[at].Opcode != (StreamMove(dst.Stride) | dst.Cursor << 9 | 0x80 | stored)) return null;
        bases = (1 << src.Base) | (1 << dst.Base);
        if (!CheckAccumulatorRegisters(code, start, end, update, acc, bases, live, written, flow)) return null;

        var plan = new ArithmeticStream();
        int used = (live | (1 << acc)) >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        bool inPlace = src.Base == dst.Base && src.Stride == dst.Stride;
        int write = inPlace ? read : AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return null;
        // A shared cursor advances on the store, after the read.
        int load = (inPlace ? 0x10 : 0x18) | read;
        if (src.Stride == 4 || signed && src.Stride == 2 && acc >= 8)
            plan.Body.Add(arithmetic | (acc < 8 ? 0x80 : signed ? 0xC0 : 0x1C0) | load);
        else
        {
            if (clear)
            {
                // A byte store from An needs a data register. Keep it
                // separate from the zero-extended sample when possible.
                if (dst.Stride == 1 && acc >= 8 && stored == sample)
                {
                    int spare = 255 & ~(live | bases | (1 << index) | (1 << sample));
                    if (bound >= 0) spare &= ~(1 << bound);
                    if (spare != 0) stored = System.Numerics.BitOperations.TrailingZeroCount((uint)spare);
                }
                var zero = dst.Stride == 1 && acc >= 8 && stored == sample ? plan.Body : plan.Setup;
                zero.Add(0x7000 | sample << 9);
            }
            plan.Body.Add(StreamMove(src.Stride) | sample << 9 | load);
            if (signed && src.Stride == 1) plan.Body.Add(0x4880 | sample);
            if (extend && acc < 8) plan.Body.Add(0x48C0 | sample);
            plan.Body.Add(arithmetic | (acc < 8 ? 0x80 : signed ? 0xC0 : 0x1C0) | sample);
        }
        if (dst.Stride == 1 && acc >= 8) plan.Body.Add(0x2000 | stored << 9 | acc);
        else stored = acc;
        plan.Body.Add(StreamMove(dst.Stride) | write << 9 | 0xC0 | stored);
        return plan;
    }
}
