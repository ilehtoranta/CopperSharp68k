/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Follow the register copies on the store edge. An origin names
    // the register at loop entry, before allocation reused it for a
    // sample, scaled offset, updated output count or saved threshold.
    private readonly record struct StoreValue(int Origin, int Scale = 1, int Offset = 0);

    private GuardedReduction? PlanFilteredStore(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int at, int skip, int end, StreamPointer input, int cursor, int index,
        int live, int beforeUpdate)
    {
        if (end - skip < 4) return null;
        int size = input.Stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        int width = input.Stride switch { 1 => 0, 2 => 0x40, _ => 0x80 };
        int sample = code[at].Opcode >> 9 & 7;
        if (code[at].Opcode == (0x7000 | sample << 9)) at++;
        if (at >= skip || code[at++].Opcode != (size | sample << 9 | input.LoadMode)) return null;
        int condition = code[skip].Opcode >> 8 & 15, inputs = 0;
        var test = new List<int> { size | sample << 9 | 0x18 | cursor };
        // MOVE already tests the sample. Keep the register for the
        // store even when a memory comparison would set the same flags.
        if (at < skip && code[at].Opcode != (0x4A00 | width | sample))
        {
            var op = code[at];
            if (op.Opcode == (0x0800 | sample) && op.ExtensionWord < 8 * input.Stride &&
                condition is 6 or 7)
            {
                test.Add(op.Opcode);
                test.Add(op.ExtensionWord);
            }
            else
            {
                int cmp = code[skip - 1].Opcode, threshold = cmp & 7;
                if (cmp != (0xB000 | width | sample << 9 | threshold) || threshold == sample) return null;
                if (at + 2 == skip && op.Opcode == (0x7000 | threshold << 9)) at++;
                else
                {
                    inputs |= 1 << threshold;
                    test.Add(cmp);
                }
            }
        }
        if (at + 1 < skip) return null;

        const int unknown = -1, address = -2, value = 16;
        Span<StoreValue> regs = stackalloc StoreValue[16];
        for (int r = 0; r < 16; r++)
            regs[r] = new(r != index && (beforeUpdate & (1 << r)) != 0 ? unknown : r);
        regs[sample] = new(value);
        int destination = -1, output = -1;
        bool stored = false;
        for (int i = skip + 1; i < end; i++)
        {
            int op = code[i].Opcode, dest = op >> 9 & 7, src = op & 7;
            if ((op & 0xF1B0) == 0x2000) // MOVE.L / MOVEA.L between registers
            {
                dest += (op & 0x40) != 0 ? 8 : 0;
                if (dest == 15 || (op & 15) == 15) return null;
                regs[dest] = regs[op & 15];
            }
            else if ((op & 0xF1F8) == size && regs[src].Origin == value)
                regs[dest] = new(value);
            else if ((op & 0xFFF0) == 0x5280 && (op & 15) != 15)
            {
                int reg = op & 15;
                if (regs[reg].Origin is < 0 or >= value) return null;
                regs[reg] = regs[reg] with { Offset = regs[reg].Offset + 1 };
            }
            else if (op == (0xD080 | src << 9 | src) || op == (0xE588 | src))
            {
                if (regs[src].Scale != 1 || regs[src].Origin is < 0 or >= value) return null;
                regs[src] = regs[src] with { Scale = (op >> 12) == 13 ? 2 : 4 };
            }
            else if ((op & 0xF1F8) == 0xD1C0 && dest < 7)
            {
                var basis = regs[dest + 8];
                var offset = regs[src];
                if (destination >= 0 || basis.Origin is < 0 or >= value || basis.Scale != 1 ||
                    basis.Offset != 0 || offset.Origin is < 0 or >= value || offset.Offset != 0 ||
                    offset.Scale != input.Stride) return null;
                destination = basis.Origin;
                output = offset.Origin;
                regs[dest + 8] = new(address);
            }
            else if ((op & 0xF1F8) == (size | 0x80) && dest < 7 && !stored &&
                regs[dest + 8].Origin == address && regs[src].Origin == value)
                stored = true;
            else return null;
        }
        if (!stored || output < 0 || destination == cursor + 8 || destination == output ||
            destination == index || destination == 15 || output == 15) return null;
        inputs |= 1 << destination;
        bool compact = output != index;
        if (compact && (regs[output] != new StoreValue(output, 1, 1) ||
            !TryReductionSeed(code, start, output, out int seed) || seed != 0)) return null;
        int restored = 0;
        for (int r = 0; r < 15; r++)
            if (regs[r] == new StoreValue(r) && (beforeUpdate & (1 << r)) == 0) restored |= 1 << r;

        // A compacting copy advances only on a hit. For dst[i] the
        // pointer advances at the common latch, including on misses.
        int free = 0x3F & ~((live | inputs | (1 << input.Base)) >> 8) & ~(1 << cursor);
        int dst = compact && output >= 8 ? output - 8 :
            free != 0 ? System.Numerics.BitOperations.TrailingZeroCount((uint)free) : -1;
        if (dst < 0 || dst == cursor) return null;
        int store = size | dst << 9 | (compact ? 0xC0 : 0x80) | sample;
        var setup = new List<int> { 0x2040 | dst << 9 | destination };
        var finish = new List<int>();
        if (compact && (live & (1 << output)) != 0)
        {
            // Recover the element count from the byte distance. The
            // original sample register is dead after the last store.
            int reg = output < 8 ? output : sample;
            finish.Add(0x2008 | reg << 9 | dst);
            finish.Add(0x9080 | reg << 9 | destination);
            if (input.Stride != 1) finish.Add((input.Stride == 2 ? 0xE288 : 0xE488) | reg);
            if (output >= 8) finish.Add(0x2040 | (output - 8) << 9 | reg);
        }
        int advance = compact ? 0 : 0x5088 | input.Stride << 9 | dst;
        return new(compact ? output : -1, inputs, setup, test, condition, [store], finish,
            Restored: restored, Advance: advance);
    }
}
