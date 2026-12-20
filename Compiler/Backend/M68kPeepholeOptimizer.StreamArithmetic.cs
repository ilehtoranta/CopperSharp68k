/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Bases 0..7 denote Dn copied into the cursor. Bases 8..14 are
    // existing address registers in a brief indexed operand.
    private readonly record struct StreamRead(int Base, int Cursor, int Scratch, int Opcode, int Stride, int Offset)
    {
        public int Value => Opcode >> 9 & 7;
        public int Setup => Base < 8 ? 0x2040 | Cursor << 9 | Base : 0;
    }

    private static bool TryStreamRead(IReadOnlyList<M68kEmittedInstruction> code, ref int at,
        int end, int index, int width, out StreamRead read)
    {
        read = default;
        if (!TryScaledIndex(code, ref at, end, index, true, out int scratch,
            out int stride, out int offset) || scratch == index) return false;
        int move = code[at].Opcode;
        int cursor, basis;
        if ((move & 0xF1F8) == 0x2040)
        {
            cursor = move >> 9 & 7;
            basis = move & 7;
            if (at + 2 >= end || code[at + 1].Opcode != (0xD1C0 | cursor << 9 | scratch)) return false;
            at += 2;
            if (width == 2 && (code[at].Opcode & 0xF1FF) == 0x7000)
            {
                // A zero extension may precede the unsigned word load.
                int clear = code[at++].Opcode;
                if (at >= end || ((clear ^ code[at].Opcode) & 0xE00) != 0) return false;
            }
            if ((code[at].Opcode & 63) != (0x10 | cursor)) return false;
        }
        else
        {
            cursor = move & 7;
            basis = 8 + cursor;
            if ((move & 0x38) != 0x30 || code[at].Length != 4 ||
                code[at].ExtensionWord != (scratch << 12 | 0x0800)) return false;
        }
        int op = code[at++].Opcode;
        if (width == 2 ? (op & 0xF1C0) != 0x3000 : (op & 0xF1C0) is not (0x2000 or 0xD080)) return false;
        read = new(basis, cursor, scratch, op, stride, offset);
        return cursor != 7 && read.Value != index;
    }

    // Two consecutive fields can consume the same cursor. Skip only
    // trailing padding, without reading any byte from it.
    private static bool ShareCursor(StreamRead left, StreamRead right, int width) =>
        left.Base == right.Base && left.Cursor == right.Cursor && left.Offset == 0 &&
        right.Offset == width && right.Stride == left.Stride && left.Stride >= width * 2;

    private static void SkipPadding(List<int> body, int cursor, int bytes)
    {
        if (bytes is > 0 and <= 8) body.Add(0x5088 | (bytes & 7) << 9 | cursor);
        else if (bytes > 8) body.AddRange([0x41E8 | cursor << 9 | cursor, bytes]);
    }

    private static ParallelPointers? PlanRecordSums(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData)
    {
        if (end - first < 6) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int at = first, scratch = 0, sums = 0;
        if (!ReadSum(out var left, out int addX) || !ReadSum(out var right, out int addY) ||
            at != end || !ShareCursor(left, right, 4)) return null;
        int cursor = left.Cursor;
        if ((liveAddresses & (1 << cursor)) != 0 || (liveData & scratch) != 0 ||
            ((scratch | (1 << index)) & (1 << left.Base)) != 0 ||
            (sums & (scratch | (1 << index) | (1 << left.Base) | (1 << (cursor + 8)))) != 0) return null;
        var plan = new ParallelPointers([], [addX, addY]);
        if (left.Setup != 0) plan.Setup.Add(left.Setup);
        SkipPadding(plan.Body, cursor, left.Stride - 8);
        return plan;

        bool ReadSum(out StreamRead read, out int add)
        {
            add = 0;
            if (!TryStreamRead(code, ref at, end, index, 4, out read)) return false;
            scratch |= 1 << read.Scratch;
            int op = read.Opcode;
            if ((op >> 12) == 2)
            {
                if (at >= end) return false;
                op = code[at++].Opcode;
                if ((op & 0xF1F8) is not (0xD080 or 0xD1C0) || (op & 7) != read.Value) return false;
                scratch |= 1 << read.Value;
            }
            int accumulator = (op >> 9 & 7) + ((op & 0x0100) != 0 ? 8 : 0);
            if (accumulator == 15) return false;
            sums |= 1 << accumulator;
            add = (op & ~63) | 0x18 | read.Cursor;
            return true;
        }
    }

    // One MOVE.W, a memory-source MULS/U.W and ADD.L or ADDA.L.
    // The multiply reads only the low halves and replaces the full product.
    private static ParallelPointers? PlanWordProduct(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData, int partialCopy = -1)
    {
        if (end - first < 8 || (code[end - 2].Opcode & 0xF1F8) is not (0xC0C0 or 0xC1C0)) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamRead(code, ref at, end - 2, index, 2, out var left) ||
            !TryStreamRead(code, ref at, end - 2, index, 2, out var right) ||
            left.Value == right.Scratch || left.Value == right.Value) return null;
        bool shared = ShareCursor(left, right, 2);
        if (!shared && (left.Cursor == right.Cursor || left.Stride != 2 || right.Stride != 2 ||
            left.Offset != 0 || right.Offset != 0)) return null;

        int x = left.Value, y = right.Value;
        int written = (1 << x) | (1 << y) | (1 << left.Scratch) | (1 << right.Scratch);
        for (; at < end - 2; at++)
        {
            int op = code[at].Opcode;
            if (op == (0x48C0 | x) || op == (0x48C0 | y)) continue;
            if ((op & 0xF1F8) != 0x3000) return null;
            int dest = op >> 9 & 7;
            if (dest == index) return null;
            if ((op & 7) == x && dest != y) x = dest;
            else if ((op & 7) == y && dest != x) y = dest;
            else return null;
            written |= 1 << dest;
        }

        int mul = code[end - 2].Opcode, add = code[end - 1].Opcode;
        int product = mul >> 9 & 7, accumulator = add >> 9 & 7;
        if (!(product == x && (mul & 7) == y || product == y && (mul & 7) == x) ||
            (add & 0xF1F8) is not (0xD080 or 0xD1C0) || (add & 7) != product) return null;
        int pointers = (1 << left.Cursor) | (1 << right.Cursor);
        int bases = (1 << left.Base) | (1 << right.Base);
        if (partialCopy >= 0 && (written & (1 << partialCopy)) == 0 ||
            (pointers & liveAddresses) != 0 || (written & liveData) != 0 ||
            ((written | (1 << index)) & bases) != 0) return null;
        if ((add & 0x0100) == 0 ? ((written | (1 << index)) & (1 << accumulator)) != 0 :
            accumulator == 7 || (pointers & (1 << accumulator)) != 0) return null;
        var setup = new List<int>();
        if (left.Setup != 0) setup.Add(left.Setup);
        if (!shared && right.Setup != 0) setup.Add(right.Setup);
        var plan = new ParallelPointers(setup,
            [0x3018 | product << 9 | left.Cursor, (mul & ~7) | 0x18 | right.Cursor, add]);
        if (shared) SkipPadding(plan.Body, left.Cursor, left.Stride - 4);
        return plan;
    }
}
