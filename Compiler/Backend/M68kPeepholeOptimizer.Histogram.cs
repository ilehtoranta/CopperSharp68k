/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Load one unsigned byte, scale it and update exactly one bin.
    // A word index suffices even for 256 longwords (offset <= 1020).
    private ArithmeticStream? PlanHistogram(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int end, int index, int live, int written, out int bases)
    {
        bases = 0;
        if (end - at < 7 || (written & live) != 0 ||
            !TryStreamPointer(code, ref at, end, index, out var src) || src.Offset != 0 ||
            src.Stride != 1 || at + 7 > end) return null;
        int sample = code[at].Opcode >> 9 & 7;
        if (code[at++].Opcode != (0x7000 | sample << 9) ||
            code[at++].Opcode != (0x1000 | sample << 9 | src.LoadMode)) return null;
        int key = sample, mask = -1;
        if ((code[at].Opcode & 0xF180) == 0x7000)
        {
            key = code[at].Opcode >> 9 & 7;
            mask = code[at++].Opcode & 127;
            if (key == sample || code[at++].Opcode != (0xC080 | key << 9 | sample)) return null;
        }
        int width = 1;
        if (code[at].Opcode == (0xD040 | key << 9 | key) || code[at].Opcode == (0xD080 | key << 9 | key))
        {
            width = 2;
            at++;
        }
        else if (code[at].Opcode == (0xE588 | key))
        {
            width = 4;
            at++;
        }
        if (at + 5 != end) return null;
        int address = code[at].Opcode >> 9 & 7, table = code[at].Opcode & 15;
        int bin = code[at + 2].Opcode >> 9 & 7, op = code[at + 3].Opcode;
        int move = StreamMove(width), size = width == 1 ? 0 : width == 2 ? 0x40 : 0x80;
        if (address == 7 || table == 15 || code[at].Opcode != (0x2040 | address << 9 | table) ||
            code[at + 1].Opcode != (0xD1C0 | address << 9 | key) ||
            code[at + 2].Opcode != (move | bin << 9 | 0x10 | address) ||
            (op & 0xF0FF) != (0x5000 | size | bin) ||
            code[at + 4].Opcode != (move | address << 9 | 0x80 | bin)) return null;
        bases = (1 << src.Base) | (1 << table);
        if ((written & bases) != 0) return null;

        var plan = new ArithmeticStream();
        int used = live >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        int bins = table - 8;
        if (bins < 0)
        {
            var pointer = new StreamPointer(table, address, width, 0, 0);
            bins = AllocateStreamCursor(pointer, bases, pointer.Scratch, ref used, plan.Setup);
        }
        if (read < 0 || bins < 0 || bins == read) return null;
        // A scaled EA leaves the high byte of the index untouched.
        // On the 000, explicit shifts can carry into it on each trip.
        int scale = ByteIndexScale(width);
        if (mask < 0) (width == 1 || scale != 0 ? plan.Setup : plan.Body).Add(0x7000 | key << 9);
        plan.Body.Add(0x1018 | key << 9 | read);
        if (mask >= 0 && _cpu == M68kCpuTarget.M68000)
        {
            // The 020 may need an extra alignment word if the mask
            // moves across the loop entry. Only move it on the 000.
            // The original sample and mask had distinct registers. Keep
            // the mask in its register so the table base can still move
            // directly into an address register before the loop.
            plan.Setup.Add(0x7000 | key << 9 | mask);
            plan.Body[^1] = 0x1018 | sample << 9 | read;
            plan.Body.Add(0xC040 | sample << 9 | key);
            written &= ~(1 << key);
            key = sample;
        }
        else if (mask >= 0) plan.Body.AddRange([0x0240 | key, mask]);
        if (scale == 0 && width == 2) plan.Body.Add(0xD040 | key << 9 | key);
        if (scale == 0 && width == 4) plan.Body.Add(0xE548 | key);
        plan.Body.Add((op & 0xFFF8) | 0x30 | bins); // ADDQ/SUBQ #n,(An,Dn.W)
        plan.Body.Add(key << 12 | scale);
        plan.SpareData = written & 255 & ~(1 << key);
        return plan;
    }
}
