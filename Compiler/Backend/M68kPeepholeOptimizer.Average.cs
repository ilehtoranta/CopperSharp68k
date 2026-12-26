/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The destination is formed first and must survive both reads.
    // Only the stored bits of the final shift may escape the loop.
    private ArithmeticStream? PlanAverage(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int end, int index, int live, int written, M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        if (end - at < 8 || (written & live) != 0 ||
            !TryStreamPointer(code, ref at, end, index, out var dst) || dst.Scratch == 0 ||
            dst.Offset != 0 || dst.Stride is not (1 or 2) ||
            !TryStreamPointer(code, ref at, end, index, out var src) || src.Offset != 0 ||
            src.Stride != dst.Stride || src.Cursor == dst.Cursor || at >= end) return null;
        int stride = src.Stride, size = StreamMove(stride);
        if (stride == 1 && (code[at].Opcode & 0xF1FF) == (0x1000 | src.LoadMode) &&
            at + 1 < end && (code[at + 1].Opcode & 0xFFF8) is not (0x4880 or 0x49C0))
            return PlanMidpoint(code, at, end, index, live, written, src, dst, flow, out bases);
        if (!ReadStreamSample(code, ref at, end, src, out var x) || at + 2 >= end) return null;
        int left = x.Value;
        bool triple = (code[at].Opcode & 0xF1FF) == 0x7003;
        if (triple)
        {
            int product = code[at++].Opcode >> 9 & 7;
            if (x.Signed || product == left || code[at++].Opcode != (0xC0C0 | product << 9 | left))
                return null;
            left = product;
        }
        int second = at;
        if (!TryStreamPointer(code, ref at, end, index, out var other) || other.Stride != stride ||
            other.Offset != 0 || other.Cursor == dst.Cursor ||
            !ReadStreamSample(code, ref at, end, other, out var y) || y.Signed != x.Signed ||
            !PreservesSamples(code, second, at, 1 << left, flow) || at + 2 >= end) return null;
        int right = y.Value, add = code[at++].Opcode;
        int result = add >> 9 & 7;
        int operand = result == left ? right : left;
        if (result != left && result != right || add != (0xD080 | result << 9 | operand) &&
            (stride != 1 || x.Signed || triple || add != (0xD040 | result << 9 | operand))) return null;
        bool round = code[at].Opcode == (0x5280 | result);
        if (round && (triple || x.Signed)) return null;
        if (round) at++;
        if (at >= end || code[at++].Opcode != ((triple ? 0xE480 : 0xE280) | result)) return null;
        if (at + 2 == end && (code[at].Opcode & 0xF1FF) == (size | result))
            result = code[at++].Opcode >> 9 & 7;
        if (at + 1 != end || code[at].Opcode != (size | dst.Cursor << 9 | 0x80 | result)) return null;

        var plan = new ArithmeticStream();
        if (!AverageCursors(src, other, dst, live, written, plan, out bases,
            out int a, out int b, out int write)) return null;
        int width = stride == 1 ? 0 : 0x40;
        int load = (a == write ? 0x10 : 0x18) | a;
        plan.SpareData = 255 & ~(live | bases | (1 << left) | (1 << right));
        if (triple)
        {
            // 3:1 interpolation. Both high halves are zero again
            // after the shift. Three adds replace the multiply.
            plan.Setup.Add(0x7000 | left << 9);
            plan.Setup.Add(0x7000 | right << 9);
            plan.Body.Add(size | left << 9 | load);
            plan.Body.Add(size | right << 9 | 0x18 | b);
            int wide = stride == 1 ? 0x40 : 0x80;
            for (int i = 0; i < 3; i++) plan.Body.Add(0xD000 | wide | right << 9 | left);
            plan.Body.Add(0xE408 | wide | right); // LSR #2
            result = right;
        }
        else if (x.Signed)
        {
            int used = live >> 8 | (1 << a) | (1 << b) | (1 << write);
            int acc = stride == 2 ? StreamWordAccumulator(written, bases, used) : -1;
            if (acc >= 0)
            {
                // Both inputs sign-extend directly into the 32-bit sum.
                plan.Body.Add(0x3040 | acc << 9 | load);
                plan.Body.Add(0xD0D8 | acc << 9 | b);
                plan.Body.Add(0x2008 | left << 9 | acc);
                plan.Body.Add(0xE280 | left); // ASR.L #1
            }
            else if (_cpu == M68kCpuTarget.M68020 && stride == 1)
            {
                // Widening both bytes costs one fewer modeled cycle per
                // sample than transferring the signed condition into X.
                plan.Body.Add(0x1000 | left << 9 | load);
                plan.Body.Add(0x4880 | left);
                plan.Body.Add(0x1018 | right << 9 | b);
                plan.Body.Add(0x4880 | right);
                plan.Body.Add(0xD040 | left << 9 | right);
                plan.Body.Add(0xE240 | left);
            }
            else
            {
                // N xor V is the true sign of the extra-bit sum. SLT
                // materializes it. Doubling the byte into X lets ROXR
                // round toward minus infinity even on signed overflow.
                plan.Body.Add(size | left << 9 | load);
                plan.Body.Add(0xD018 | width | left << 9 | b);
                plan.Body.Add(0x5DC0 | right); // SLT Dr
                plan.Body.Add(0xD000 | right << 9 | right); // ADD.B Dr,Dr
                plan.Body.Add(0xE210 | width | left); // ROXR #1
            }
            result = left;
        }
        else
        {
            // ADD leaves the extra sum bit in X. ROXR brings it
            // back and leaves the discarded low bit in X for ADDX.
            if (round) plan.Setup.Add(0x7000 | right << 9);
            plan.Body.Add(size | left << 9 | load);
            plan.Body.Add(0xD018 | width | left << 9 | b);
            plan.Body.Add(0xE210 | width | left);
            if (round) plan.Body.Add(0xD100 | width | left << 9 | right);
            result = left;
        }
        plan.Body.Add(size | write << 9 | 0xC0 | result);
        return plan;
    }

    private static bool AverageCursors(StreamPointer src, StreamPointer other, StreamPointer dst,
        int live, int written, ArithmeticStream plan, out int bases, out int a, out int b, out int write)
    {
        bases = (1 << src.Base) | (1 << other.Base) | (1 << dst.Base);
        int used = live >> 8;
        a = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        b = AllocateStreamCursor(other, bases, other.Scratch, ref used, plan.Setup);
        write = src.Base == dst.Base ? a : AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        return (written & bases) == 0 && a >= 0 && b >= 0 && write >= 0;
    }

    // x + ((y - x) >> 1) can read x twice. Preserve the two
    // observations and their order even if the buffer changes.
    private ArithmeticStream? PlanMidpoint(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int end, int index, int live, int written, StreamPointer src, StreamPointer dst,
        M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        int first = code[at++].Opcode >> 9 & 7, second = at;
        if (!TryStreamPointer(code, ref at, end, index, out var other) || other.Stride != 1 ||
            other.Cursor == dst.Cursor || !ReadStreamSample(code, ref at, end, other, out var y) ||
            y.Signed || !PreservesSamples(code, second, at, 1 << first, flow)) return null;
        int third = at;
        if (!TryStreamPointer(code, ref at, end, index, out var again) || again.Stride != 1 ||
            again.Base != src.Base || again.Cursor == dst.Cursor ||
            !ReadStreamSample(code, ref at, end, again, out var x) || x.Signed ||
            !PreservesSamples(code, third, at, (1 << first) | (1 << y.Value), flow) || at + 5 != end)
            return null;
        int value = code[at].Opcode >> 9 & 7;
        if (value == x.Value || value == first || code[at++].Opcode != (0x2000 | value << 9 | y.Value) ||
            code[at++].Opcode != (0x9080 | value << 9 | x.Value) || code[at++].Opcode != (0xE280 | value) ||
            code[at++].Opcode != (0xD000 | value << 9 | first) ||
            code[at].Opcode != (0x1080 | dst.Cursor << 9 | value)) return null;
        var plan = new ArithmeticStream();
        if (!AverageCursors(src, other, dst, live, written, plan, out bases,
                out int a, out int b, out int write)) return null;
        plan.Setup.Add(0x7000 | x.Value << 9);
        plan.Body.Add(0x1010 | first << 9 | a);
        plan.Body.Add(0x7000 | value << 9);
        plan.Body.Add(0x1018 | value << 9 | b);
        plan.Body.Add((a == write ? 0x1010 : 0x1018) | x.Value << 9 | a);
        plan.Body.Add(0x9040 | value << 9 | x.Value);
        plan.Body.Add(0xE240 | value);
        plan.Body.Add(0xD000 | value << 9 | first);
        plan.Body.Add(0x10C0 | write << 9 | value);
        return plan;
    }
}
