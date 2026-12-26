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
        int index, out StreamPointer pointer, bool allowDecrement = false)
    {
        pointer = default;
        if (!TryScaledIndex(code, ref at, end, index, true, out int offset, out int stride,
            out int displacement, allowDecrement)) return false;
        int temp = offset == index ? 0 : 1 << offset;
        return TryStreamAddress(code, ref at, end, offset, stride, displacement, temp, out pointer);
    }

    private static bool TryStreamAddress(IReadOnlyList<M68kEmittedInstruction> code, ref int at, int end,
        int offset, int stride, int displacement, int temp, out StreamPointer pointer)
    {
        pointer = default;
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

    // Keep distinct cursors and preserve the original read and write
    // widths, including when a narrowing store discards high bits.
    private ParallelPointers? PlanStreamConversion(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData)
    {
        if (end - first is < 5 or > 12) return null;
        int store = code[end - 1].Opcode, value = store & 7;
        if ((store & 0xF1F8) is not (0x1080 or 0x3080 or 0x2080)) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamPointer(code, ref at, end, index, out var dst) || dst.Scratch == 0 ||
            dst.Offset != 0 || dst.Cursor != (store >> 9 & 7) ||
            !TryStreamPointer(code, ref at, end, index, out var src) || src.Offset != 0 ||
            src.Cursor == dst.Cursor || at >= end - 1 || src.Stride == dst.Stride ||
            src.Stride is not (1 or 2 or 4) || dst.Stride is not (1 or 2 or 4) ||
            (store & 0xF000) != Family(dst.Stride)) return null;
        bool clear = code[at].Opcode == (0x7000 | value << 9);
        if (clear) at++;
        if (at >= end - 1 || code[at++].Opcode != (Family(src.Stride) | value << 9 | src.LoadMode))
            return null;
        bool signed = !clear && src.Stride < dst.Stride;
        if (signed && !ReadSampleExtension(code, ref at, end - 1, src.Stride, value,
            wordResult: dst.Stride == 2)) return null;
        if (at != end - 1) return null;
        int reserved = (1 << index) | (1 << counter);
        int bases = (1 << dst.Base) | (1 << src.Base);
        int temps = dst.Temp | src.Temp | (1 << value);
        int scratch = dst.Scratch | src.Scratch;
        if ((bases & reserved) != 0 || (temps & (bases | reserved | liveData)) != 0 ||
            (scratch & (liveAddresses | ((bases | reserved) >> 8))) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses | (reserved >> 8);
        int output = AllocateStreamCursor(dst, bases, scratch, ref used, setup);
        int input = AllocateStreamCursor(src, bases, scratch, ref used, setup);
        if (output < 0 || input < 0) return null;
        int write = Family(dst.Stride) | output << 9 | 0xC0;
        if (signed && src.Stride == 2 && (0x3F & ~used) != 0)
        {
            // MOVEA.W sign-extends the sample as part of the read.
            int temp = System.Numerics.BitOperations.TrailingZeroCount((uint)(0x3F & ~used));
            return new(setup, [0x3058 | temp << 9 | input, write | 8 | temp]);
        }
        if (clear && src.Stride < dst.Stride) setup.Add(0x7000 | value << 9);
        var body = new List<int> { Family(src.Stride) | value << 9 | 0x18 | input };
        if (signed && dst.Stride == 2) body.Add(0x4880 | value);
        else if (signed) body.AddRange(SampleExtensions(src.Stride, value));
        body.Add(write | value);
        return new(setup, body);

        static int Family(int width) => width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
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

    // The byte key may be masked before scaling. The final table access
    // either feeds the store (optionally through EOR), or an accumulator.
    // All callers prove the index is a zero-extended byte and stride
    // is 1, 2 or 4. Brief indexed addressing scales after word extension.
    private int ByteIndexScale(int width) => _cpu == M68kCpuTarget.M68000 ? 0 :
        width switch { 2 => 0x0200, 4 => 0x0400, _ => 0 };

    private ParallelPointers? PlanLookup(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData)
    {
        if (end - first is < 8 or > 18) return null;
        int last = code[end - 1].Opcode, family = last & 0xF000;
        bool sum = family == 0xD000;
        if (!sum && family is not (0x1000 or 0x2000 or 0x3000)) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal || code[i].Length != 2) return null;

        int at = first;
        StreamPointer output = default;
        if (!sum && (!TryStreamPointer(code, ref at, end, index, out output) ||
            output.Offset != 0 || (last & 0xFFC0) != (family | output.Cursor << 9 | 0x80))) return null;
        if (!TryStreamPointer(code, ref at, end, index, out var input) || input.Stride != 1 ||
            input.Offset != 0 || !sum && input.Cursor == output.Cursor || end - at < 5) return null;
        int key = code[at].Opcode >> 9 & 7;
        if (code[at++].Opcode != (0x7000 | key << 9) ||
            code[at++].Opcode != (0x1000 | key << 9 | input.LoadMode)) return null;
        int mask = -1, value = key;
        if ((code[at].Opcode & 0xF180) == 0x7000)
        {
            value = code[at].Opcode >> 9 & 7;
            mask = code[at++].Opcode & 127;
            if (key == value || code[at++].Opcode != (0xC080 | value << 9 | key)) return null;
        }
        int width = 1;
        int scale = code[at].Opcode;
        if (scale == (0xD040 | value << 9 | value) || scale == (0xD080 | value << 9 | value) ||
            scale == (0xE388 | value)) width = 2;
        else if (scale == (0xE588 | value)) width = 4;
        if (width > 1) at++;
        if (end - at < 3) return null;
        int move = code[at++].Opcode, address = move >> 9 & 7;
        if ((move & 0xF1F0) != 0x2040 || address == 7 || !sum && address == output.Cursor ||
            (move & 15) == 15 || code[at++].Opcode != (0xD1C0 | address << 9 | value)) return null;
        var table = new StreamPointer(move & 15, address, 0, 0, 0);
        int scratch = input.Scratch | (1 << address);
        int bases = (1 << input.Base) | (1 << table.Base);
        int temps = input.Temp | (1 << key) | (1 << value);
        int reserved = (1 << index) | (1 << counter);
        int xor = -1, acc = -1;
        int size = width == 1 ? 0 : width == 2 ? 0x40 : 0x80;
        int load = (width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 }) | value << 9 | 0x10 | address;
        if (sum)
        {
            int target = last >> 9 & 7;
            if (width == 1) return null;
            if (end - at == 1 && last == (0xD0D0 | target << 9 | address) && width == 2)
                acc = target + 8;
            else
            {
                if (end - at != (width == 2 ? 3 : 2) || code[at++].Opcode != load ||
                    width == 2 && code[at].Opcode != (0x48C0 | value)) return null;
                if (last == (0xD1C0 | target << 9 | value)) acc = target + 8;
                else if (last == (0xD080 | target << 9 | value)) acc = target;
                else return null;
            }
            if (acc == 15 || ((bases | temps | reserved | (scratch << 8)) & (1 << acc)) != 0) return null;
            reserved |= 1 << acc;
        }
        else
        {
            if (output.Stride != width || (load & 0xF000) != family) return null;
            bases |= 1 << output.Base;
            temps |= output.Temp;
            scratch |= output.Scratch;
            if (end - at == 1)
            {
                if ((last & 63) != (0x10 | address)) return null;
            }
            else
            {
                if (end - at > 3 || (last & 63) != value || code[at++].Opcode != load) return null;
                if (at != end - 1)
                {
                    xor = code[at].Opcode >> 9 & 7;
                    if (code[at].Opcode != (0xB100 | xor << 9 | size | value) ||
                        ((temps | reserved) & (1 << xor)) != 0) return null;
                }
            }
        }
        if ((scratch & (liveAddresses | ((bases | reserved) >> 8))) != 0 ||
            (bases & (temps | reserved)) != 0 || (temps & (liveData | reserved)) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses | (acc >= 8 ? 1 << (acc - 8) : 0);
        int src = AllocateStreamCursor(input, bases, scratch, ref used, setup);
        int dst = sum ? 0 : AllocateStreamCursor(output, bases, scratch, ref used, setup);
        int lookup = AllocateStreamCursor(table, bases, scratch, ref used, setup);
        if (src < 0 || dst < 0 || lookup < 0) return null;

        var body = new List<int>();
        // A byte key is always in 0..255, so scaling its word index in
        // the brief EA cannot overflow. Only a wider load back into the
        // key (the XOR path) then requires clearing it on each iteration.
        int scaleBits = ByteIndexScale(width);
        bool scaled = scaleBits != 0;
        int extension = key << 12 | scaleBits;
        if (mask >= 0) setup.Add(0x7000 | value << 9 | mask);
        else if (width == 1 || scaled && xor < 0) setup.Add(0x7000 | key << 9);
        else body.Add(0x7000 | key << 9);
        body.Add(0x1018 | key << 9 | src);
        if (mask >= 0) body.Add(0xC040 | key << 9 | value);
        if (!scaled && width == 2) body.Add(0xD040 | key << 9 | key);
        if (!scaled && width == 4) body.Add(0xE548 | key);
        int finish = 0;
        if (sum)
        {
            int dest = acc - 8;
            if (acc < 8)
            {
                int free = 0x3F & ~used;
                if (free == 0) return null;
                dest = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
                setup.Add(0x2040 | dest << 9 | acc);
                finish = 0x2008 | acc << 9 | dest;
            }
            body.Add((width == 2 ? 0xD0F0 : 0xD1F0) | dest << 9 | lookup);
            body.Add(extension);
        }
        else if (xor >= 0)
        {
            body.Add(family | key << 9 | 0x30 | lookup);
            body.Add(extension);
            body.Add(0xB100 | xor << 9 | size | key);
            body.Add(family | dst << 9 | 0xC0 | key);
        }
        else
        {
            body.Add(family | dst << 9 | 0xF0 | lookup);
            body.Add(extension);
        }
        return new(setup, body, Finish: finish);
    }
}
