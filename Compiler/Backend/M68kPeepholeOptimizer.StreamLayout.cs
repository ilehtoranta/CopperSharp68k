/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Base is a Dn or An (8..14). Cursor is the address register used by
    // this particular access, which may be reused by the next expression.
    private readonly record struct StreamPointer(int Base, int Cursor, int Stride, int Offset, int Temp)
    {
        public int Scratch => Base == Cursor + 8 ? 0 : 1 << Cursor;
        public int LoadMode => (Scratch == 0 ? 0x30 : 0x10) | Cursor;
    }

    private static bool TryStreamPointer(IReadOnlyList<M68kEmittedInstruction> code, ref int at, int end,
        int index, out StreamPointer pointer)
    {
        pointer = default;
        if (!TryScaledIndex(code, ref at, end, index, true, out int offset, out int stride,
            out int displacement)) return false;
        int temp = offset == index ? 0 : 1 << offset;
        var op = code[at];
        if ((op.Opcode & 0xF1F0) == 0x2040)
        {
            int cursor = op.Opcode >> 9 & 7, basis = op.Opcode & 15;
            if (cursor == 7 || basis == 15 || basis == cursor + 8 || at + 1 >= end ||
                code[at + 1].Opcode != (0xD1C0 | cursor << 9 | offset)) return false;
            pointer = new(basis, cursor, stride, displacement, temp);
            at += 2;
            return true;
        }
        // Already selected a brief (An,Dn.L) source. Leave the MOVE for
        // the caller to check against the required element size.
        int address = op.Opcode & 7;
        if (address == 7 || offset >= 8 || op.Length != 4 || (op.Opcode & 0x38) != 0x30 ||
            op.ExtensionWord != (offset << 12 | 0x0800)) return false;
        pointer = new(8 + address, address, stride, displacement, temp);
        return true;
    }

    // Allocate distinct cursors. Keep An bases directly and give Dn bases
    // the original address scratches first. Only use dead A0..A5 otherwise.
    private static int AllocateStreamCursor(StreamPointer pointer, int bases, int scratch,
        ref int occupied, List<int> setup)
    {
        int cursor = pointer.Base - 8;
        if (cursor < 0)
        {
            int free = 0x3F & ~(occupied | (bases >> 8));
            if (free == 0) return -1;
            if ((free & scratch) != 0) free &= scratch;
            cursor = (free & (1 << pointer.Cursor)) != 0 ? pointer.Cursor :
                System.Numerics.BitOperations.TrailingZeroCount((uint)free);
            setup.Add(0x2040 | cursor << 9 | pointer.Base);
        }
        if ((occupied & (1 << cursor)) != 0) return -1;
        occupied |= 1 << cursor;
        return cursor;
    }

    // Two ordered assignments, one side walking adjacent fields of the
    // same record. Do not combine the two reads, even for aligned buffers.
    private static ParallelPointers? PlanChannelPair(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData, int savedBound = -1)
    {
        if (end - first is < 10 or > 26) return null;
        int family = code[end - 1].Opcode & 0xF000;
        int width = family switch { 0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0 };
        if (width == 0) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;

        int at = first, scratch = 0, bases = 0, temps = 0;
        if (!Assignment(out var dst0, out var src0) || !Assignment(out var dst1, out var src1) ||
            at != end) return null;
        bool split = src0.Stride == 2 * width;
        var shared = split ? src0 : dst0;
        var next = split ? src1 : dst1;
        var left = split ? dst0 : src0;
        var right = split ? dst1 : src1;
        if (shared.Base != next.Base || shared.Stride != 2 * width || next.Stride != shared.Stride ||
            shared.Offset != 0 || next.Offset != width || left.Stride != width || right.Stride != width ||
            left.Offset != 0 || right.Offset != 0) return null;

        int reserved = (1 << index) | (1 << counter);
        if (savedBound >= 0) reserved |= 1 << savedBound;
        if ((bases & (temps | reserved)) != 0 || (temps & (liveData | reserved)) != 0 ||
            (scratch & (liveAddresses | ((bases | reserved) >> 8))) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses;
        int pair = AllocateStreamCursor(shared, bases, scratch, ref used, setup);
        int l = AllocateStreamCursor(left, bases, scratch, ref used, setup);
        int r = AllocateStreamCursor(right, bases, scratch, ref used, setup);
        if (pair < 0 || l < 0 || r < 0) return null;
        return new(setup, [Move(l), Move(r)]);

        int Move(int channel) => family | (split ? channel : pair) << 9 | 0xD8 | (split ? pair : channel);

        bool Assignment(out StreamPointer dst, out StreamPointer src)
        {
            src = default;
            if (!TryStreamPointer(code, ref at, end, index, out dst) || dst.Scratch == 0 ||
                !TryStreamPointer(code, ref at, end, index, out src) || src.Cursor == dst.Cursor ||
                at >= end) return false;
            int load = code[at++].Opcode, value = load >> 9 & 7;
            int store = family | dst.Cursor << 9 | 0x80;
            if (load != (store | src.LoadMode))
            {
                if (load != (family | value << 9 | src.LoadMode) ||
                    at >= end || code[at++].Opcode != (store | value)) return false;
                temps |= 1 << value;
            }
            scratch |= dst.Scratch | src.Scratch;
            temps |= dst.Temp | src.Temp;
            bases |= (1 << dst.Base) | (1 << src.Base);
            return true;
        }
    }

    private static ParallelPointers? PlanLookup(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData)
    {
        if (end - first is < 9 or > 13) return null;
        int store = code[end - 1].Opcode, family = store & 0xF000;
        int width = family switch { 0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0 };
        if (width == 0) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal || code[i].Length != 2) return null;

        int at = first;
        bool merged = (store & 0x38) == 0x10;
        if (!TryStreamPointer(code, ref at, end, index, out var output) || output.Stride != width ||
            output.Offset != 0 || (store & 0xFFC0) != (family | output.Cursor << 9 | 0x80) ||
            !TryStreamPointer(code, ref at, end, index, out var input) || input.Stride != 1 ||
            input.Offset != 0 || input.Cursor == output.Cursor ||
            end - at != (width == 1 ? 6 : 7) - (merged ? 1 : 0)) return null;
        int value = code[at].Opcode >> 9 & 7;
        if (value == index ||
            code[at++].Opcode != (0x7000 | value << 9) ||
            code[at++].Opcode != (0x1000 | value << 9 | input.LoadMode)) return null;
        int scale = width == 1 ? 0 : code[at++].Opcode;
        if (width == 2 && scale != (0xD040 | value << 9 | value) &&
            scale != (0xD080 | value << 9 | value) && scale != (0xE388 | value) ||
            width == 4 && scale != (0xE588 | value)) return null;

        int move = code[at++].Opcode, address = move >> 9 & 7;
        if ((move & 0xF1F0) != 0x2040 || address == 7 || address == output.Cursor ||
            (move & 15) == 15 || code[at++].Opcode != (0xD1C0 | address << 9 | value)) return null;
        if (merged ? (store & 63) != (0x10 | address) :
            (store & 63) != value || code[at].Opcode != (family | value << 9 | 0x10 | address)) return null;
        var table = new StreamPointer(move & 15, address, 0, 0, 0);
        int scratch = output.Scratch | input.Scratch | (1 << address);
        int bases = (1 << input.Base) | (1 << output.Base) | (1 << table.Base);
        int temps = output.Temp | input.Temp | (1 << value);
        if ((scratch & (liveAddresses | (bases >> 8))) != 0 ||
            (bases & (temps | (1 << index))) != 0 || (temps & liveData) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses;
        int src = AllocateStreamCursor(input, bases, scratch, ref used, setup);
        int dst = AllocateStreamCursor(output, bases, scratch, ref used, setup);
        int lookup = AllocateStreamCursor(table, bases, scratch, ref used, setup);
        if (src < 0 || dst < 0 || lookup < 0) return null;
        var body = new List<int>();
        // Only byte tables keep bits 8..15 clear from one iteration to
        // the next. A scaled byte index still fits a signed word (0..1020).
        (width == 1 ? setup : body).Add(0x7000 | value << 9);
        body.Add(0x1018 | value << 9 | src);
        if (width == 2) body.Add(0xD040 | value << 9 | value);
        if (width == 4) body.Add(0xE548 | value);
        body.Add(family | dst << 9 | 0xF0 | lookup);
        body.Add(value << 12);
        return new(setup, body);
    }
}
