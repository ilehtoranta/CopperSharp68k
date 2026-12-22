/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Each bit of a truth table represents one assignment of the input
    // bits. Treat repeated reads as independent, even from the same
    // address. This also handles copies and commuted AND/OR operands.
    private static ArithmeticStream? PlanBlend(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int bound, int live, int written, out int inputs)
    {
        inputs = 0;
        int store = code[end - 1].Opcode;
        int width = (store & 0xF1F8) switch { 0x1080 => 1, 0x3080 => 2, 0x2080 => 4, _ => 0 };
        if (width == 0 || end - first < 9 || (written & live) != 0) return null;
        int size = StreamMove(width), bits = width == 1 ? 0 : width == 2 ? 0x40 : 0x80;
        const int a = 0xAAAA, b = 0xCCCC, c = 0xF0F0, d = 0xFF00;
        ReadOnlySpan<int> symbols = [a, b, c, d];
        Span<int> values = stackalloc int[8];
        values.Fill(-1);
        Span<StreamPointer> reads = stackalloc StreamPointer[4];
        StreamPointer dst = default;
        int count = 0, uniform = -1;
        for (int at = first; at < end - 1;)
        {
            int next = at;
            if (TryStreamPointer(code, ref next, end - 1, index, out var p))
            {
                if (p.Stride != width || p.Offset != 0 || next >= end - 1 ||
                    dst.Stride != 0 && (p.Scratch & dst.Scratch) != 0 ||
                    (written & (1 << p.Base)) != 0) return null;
                inputs |= 1 << p.Base;
                if (p.Temp != 0) values[System.Numerics.BitOperations.TrailingZeroCount((uint)p.Temp)] = -1;
                int load = code[next].Opcode;
                if ((load & 0xF1FF) == (size | p.LoadMode))
                {
                    if (count == 4) return null;
                    reads[count] = p;
                    values[load >> 9 & 7] = symbols[count++];
                    at = next + 1;
                }
                else
                {
                    if (dst.Stride != 0 || p.Scratch == 0 || p.Cursor != (store >> 9 & 7)) return null;
                    dst = p;
                    at = next;
                }
                continue;
            }

            int op = code[at++].Opcode, x = op >> 9 & 7, y = op & 7;
            int move = op & 0xF1F0;
            if (move == size || move == 0x2000)
            {
                int basis = op & 15;
                if (basis < 8 && values[basis] >= 0) values[x] = values[basis];
                else
                {
                    if (basis == 15 || (written & (1 << basis)) != 0 ||
                        uniform >= 0 && uniform != basis || basis >= 8 && move != 0x2000) return null;
                    uniform = basis;
                    inputs |= 1 << basis;
                    values[x] = d;
                }
            }
            else if (op == (0x4600 | bits | y) && values[y] >= 0) values[y] ^= 0xFFFF;
            else if (values[x] < 0 || values[y] < 0) return null;
            else if ((op & 0xF1F8) == (0xC000 | bits)) values[x] &= values[y];
            else if ((op & 0xF1F8) == (0x8000 | bits)) values[x] |= values[y];
            else if ((op & 0xF1F8) == (0xB100 | bits)) values[y] ^= values[x];
            else return null;
        }

        if (dst.Stride == 0 || count < 2) return null;
        int result = values[store & 7];
        bool repeated = count == 4, oldFirst = count == 3 && reads[0].Base == dst.Base;
        if (uniform >= 0)
        {
            if (count != 2 || reads[1].Base != dst.Base || result != ((a & d) | (b & ~d))) return null;
        }
        else if (repeated)
        {
            if (reads[2].Base != dst.Base || reads[1].Base != reads[3].Base ||
                result != ((a & b) | (c & ~d))) return null;
        }
        else if (count != 3 || (oldFirst ? result != (a ^ ((a ^ b) & c)) :
            reads[2].Base != dst.Base || result != ((b & a) | (c & ~a)))) return null;

        var plan = new ArithmeticStream();
        int used = live >> 8;
        var source = reads[uniform >= 0 || repeated ? 0 : 1];
        int src = AllocateStreamCursor(source, inputs, source.Scratch, ref used, plan.Setup);
        int output = AllocateStreamCursor(dst, inputs, dst.Scratch, ref used, plan.Setup);
        if (src < 0 || output < 0) return null;
        int free = 255 & ~(live | inputs | (1 << index));
        if (bound >= 0) free &= ~(1 << bound);
        int value = TakeStreamData(ref free, written), old = TakeStreamData(ref free, written);
        int mask = oldFirst || uniform is >= 0 and < 8 ? uniform : TakeStreamData(ref free, written);
        if (old < 0 || !oldFirst && mask < 0) return null;
        plan.SpareData = free;
        int cursor = -1;
        if (uniform < 0)
        {
            var stream = reads[repeated ? 1 : oldFirst ? 2 : 0];
            cursor = AllocateStreamCursor(stream, inputs, stream.Scratch, ref used, plan.Setup);
            if (cursor < 0) return null;
        }
        else if (uniform >= 8) plan.Setup.Add(0x2000 | mask << 9 | uniform);

        var body = plan.Body;
        int loadOld = size | old << 9 | 0x10 | output, loadNew = size | value << 9 | 0x18 | src;
        int and = 0xC000 | bits | value << 9, xor = 0xB100 | bits | old << 9 | value;
        if (repeated)
        {
            body.AddRange([loadNew, and | 0x10 | cursor, loadOld, size | mask << 9 | 0x18 | cursor,
                0x4600 | bits | mask, 0xC000 | bits | old << 9 | mask, 0x8000 | bits | value << 9 | old]);
        }
        else
        {
            if (uniform < 0 && !oldFirst) body.Add(size | mask << 9 | 0x18 | cursor);
            if (oldFirst) body.Add(loadOld);
            body.Add(loadNew);
            if (!oldFirst) body.Add(loadOld);
            body.Add(xor);
            body.Add(and | (oldFirst ? 0x18 | cursor : mask));
            body.Add(xor);
        }
        body.Add(size | output << 9 | 0xC0 | value);
        return plan;
    }
}
