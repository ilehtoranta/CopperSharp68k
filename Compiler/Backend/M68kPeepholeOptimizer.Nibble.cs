/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // One byte produces exactly two adjacent outputs. When there is
    // a palette, each lookup must still happen just before its store.
    private ArithmeticStream? PlanNibbleExpansion(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int bound, int live, int written, M68kInstructionDataflow flow,
        out int inputs)
    {
        inputs = 0;
        int at = first;
        if (end - first < 12 || (written & live) != 0 ||
            !TryStreamPointer(code, ref at, end, index, out var src) || src.Stride != 1 ||
            src.Offset != 0 || at >= end) return null;
        int packed = code[at].Opcode >> 9 & 7;
        bool palette = code[at].Opcode == (0x7000 | packed << 9);
        if (palette) at++;
        if (at >= end || code[at++].Opcode != (0x1000 | packed << 9 | src.LoadMode)) return null;
        int loaded = at;
        if (!TryStreamPointer(code, ref at, end, index, out var dst) || dst.Scratch == 0 ||
            dst.Stride is not (2 or 4 or 8) || dst.Offset != 0 || !palette && dst.Stride != 2)
            return null;
        int width = dst.Stride / 2;
        if (!ReadNibbleStore(code, ref at, end, dst.Cursor, width, packed, palette, out bool high, out int table) ||
            !PreservesSamples(code, loaded, at, 1 << packed, flow) ||
            !TryStreamPointer(code, ref at, end, index, out var second) || second.Scratch == 0 ||
            second.Base != dst.Base || second.Stride != dst.Stride || second.Offset != width ||
            (second.Temp & (1 << packed)) != 0 ||
            !ReadNibbleStore(code, ref at, end, second.Cursor, width, packed, palette,
                out bool otherHigh, out int otherTable) || otherHigh == high || otherTable != table || at != end)
            return null;
        inputs = (1 << src.Base) | (1 << dst.Base);
        if (palette) inputs |= 1 << (8 + table);
        if ((written & inputs) != 0) return null;
        var plan = new ArithmeticStream();
        int used = live >> 8;
        if (palette) used |= 1 << table;
        int read = AllocateStreamCursor(src, inputs, src.Scratch, ref used, plan.Setup);
        int write = AllocateStreamCursor(dst, inputs, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return null;
        int free = 255 & ~(live | inputs | (1 << index));
        if (bound >= 0) free &= ~(1 << bound);
        int hi = TakeStreamData(ref free, written), lo = TakeStreamData(ref free, written);
        if (lo < 0) return null;
        plan.SpareData = free;
        int scale = ByteIndexScale(width);
        // The largest table displacement is 15 * 4. For unscaled longwords
        // (v >> 2) & 60 scales the high nibble directly and clears
        // the upper byte of the word index on each iteration.
        if (palette && (width != 4 || scale != 0)) plan.Setup.Add(0x7000 | hi << 9);
        plan.Body.Add(0x1018 | hi << 9 | read);
        plan.Body.Add(0x700F | lo << 9);
        plan.Body.Add(0xC000 | lo << 9 | hi);
        if (width == 4 && scale == 0) plan.Body.AddRange([0xE408 | hi, 0x0240 | hi, 60]);
        else plan.Body.Add(0xE808 | hi);
        Store(high ? hi : lo);
        Store(high ? lo : hi);
        return plan;

        void Store(int value)
        {
            int move = StreamMove(width) | write << 9 | 0xC0;
            if (!palette) plan.Body.Add(move | value);
            else
            {
                if (scale == 0 && (width == 2 || width == 4 && value == lo))
                    plan.Body.Add(0xD040 | value << 9 | value);
                if (scale == 0 && width == 4 && value == lo) plan.Body.Add(0xD040 | value << 9 | value);
                plan.Body.Add(move | 0x30 | table);
                plan.Body.Add(value << 12 | scale);
            }
        }
    }

    private static bool ReadNibbleStore(IReadOnlyList<M68kEmittedInstruction> code, ref int at,
        int end, int dst, int width, int packed, bool palette, out bool high, out int table)
    {
        high = false;
        table = -1;
        if (at + 2 >= end) return false;
        int value = packed;
        if ((code[at].Opcode & 0xF1FF) == ((palette ? 0x2000 : 0x1000) | packed))
            value = code[at++].Opcode >> 9 & 7;
        if (code[at].Opcode == ((palette ? 0xE880 : 0xE808) | value))
        {
            high = true;
            at++;
        }
        else
        {
            int literal = code[at].Opcode >> 9 & 7;
            if (literal == value || code[at++].Opcode != (0x700F | literal << 9)) return false;
            if (palette)
            {
                if (code[at++].Opcode != (0xC080 | literal << 9 | value)) return false;
                value = literal;
            }
            else if (code[at++].Opcode != (0xC000 | value << 9 | literal)) return false;
        }
        if (palette)
        {
            if (at >= end) return false;
            if (width == 2)
            {
                int add = code[at++].Opcode;
                if (add != (0xD080 | value << 9 | value) && add != (0xD040 | value << 9 | value)) return false;
            }
            if (width == 4 && code[at++].Opcode != (0xE588 | value)) return false;
            if (at >= end) return false;
            var lookup = code[at++];
            table = lookup.Opcode & 7;
            if (table == 7 || lookup.ExtensionWord != (value << 12 | 0x800)) return false;
            // Memory forwarding can already have combined the lookup
            // and store into MOVE.x (At,Dn.L),(Ad).
            if (lookup.Opcode == (StreamMove(width) | dst << 9 | 0xB0 | table)) return true;
            if (lookup.Opcode != (StreamMove(width) | value << 9 | 0x30 | table)) return false;
        }
        return at < end && code[at++].Opcode == (StreamMove(width) | dst << 9 | 0x80 | value);
    }
}
