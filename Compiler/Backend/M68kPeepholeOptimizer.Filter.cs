/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The branch skips a store to the element just read. Postincrement
    // exactly once and use a displacement on the update edge. A compound
    // assignment that reads the element again must keep that second read.
    private static GuardedReduction? PlanConditionalUpdate(IReadOnlyList<M68kEmittedInstruction> code,
        int at, int skip, int end, StreamPointer input, int cursor, int index)
    {
        int store = code[end - 1].Opcode;
        int size = StreamMove(input.Stride);
        int width = input.Stride switch { 1 => 0, 2 => 0x40, _ => 0x80 };
        if ((store & 0xF1F8) != (size | 0x80)) return null;
        int pos = skip + 1;
        if (!TryStreamPointer(code, ref pos, end, index, out var output) || pos >= end ||
            output.Base != input.Base || output.Stride != input.Stride || output.Offset != 0 ||
            output.Scratch == 0 || output.Cursor != (store >> 9 & 7)) return null;
        int sample = code[at].Opcode >> 9 & 7;
        if (code[at].Opcode == (0x7000 | sample << 9)) at++;
        int move = size | sample << 9;
        if (at >= skip || code[at++].Opcode != (move | input.LoadMode)) return null;
        int condition = code[skip].Opcode >> 8 & 15, inputs = 0, literal = -1;
        var setup = new List<int>();
        var test = new List<int> { move | 0x18 | cursor };
        if (at + 1 == skip && code[at].Opcode == (0x4A00 | width | sample)) at++;
        else if (at + 1 == skip && code[at].Opcode == (0x0800 | sample) &&
            code[at].ExtensionWord < input.Stride * 8 && condition is 6 or 7)
        {
            test.Add(0x0800 | sample);
            test.Add(code[at++].ExtensionWord);
        }
        else if (at < skip)
        {
            int compare = code[skip - 1].Opcode, rhs = compare & 7;
            if (rhs == sample || compare != (0xB000 | width | sample << 9 | rhs)) return null;
            if (at + 2 == skip && ReadScanConstant(code[at], rhs, out int limit))
            {
                at++;
                literal = rhs;
                if (limit != 0 || (store & 7) == rhs)
                {
                    if (input.Stride == 1) limit = (sbyte)limit;
                    LoadScanConstant(setup, rhs, limit);
                    test.Add(compare);
                }
            }
            else
            {
                inputs = 1 << rhs;
                test.Add(compare);
            }
            at++;
        }
        if (at != skip) return null;
        int value = store & 7, displacement = -input.Stride & 65535;
        var update = new List<int>();
        if (pos == end - 1)
        {
            // Replace out-of-range values with the comparison limit.
            if (literal != value || (output.Temp & (1 << value)) != 0) return null;
        }
        else
        {
            bool reload = code[pos].Opcode == (size | value << 9 | output.LoadMode);
            if (reload)
            {
                if (literal == value) return null;
                update.Add(size | value << 9 | 0x28 | cursor);
                update.Add(displacement);
                pos++;
            }
            else if (value != sample || (output.Temp & (1 << sample)) != 0) return null;
            if (pos + 2 == end - 1)
            {
                int logic = code[pos + 1].Opcode;
                bool xor = (logic & 0xF1FF) == (0xB100 | width | value);
                int mask = xor ? logic >> 9 & 7 : logic & 7;
                if (mask == value || mask == sample || literal == mask ||
                    !ReadScanConstant(code[pos], mask, out int bits) ||
                    !xor && logic != (0xC000 | value << 9 | width | mask) &&
                    logic != (0x8000 | value << 9 | width | mask)) return null;
                LoadScanConstant(setup, mask, bits);
                update.Add(logic);
            }
            else if (pos + 1 == end - 1)
            {
                int op = code[pos].Opcode;
                if ((op & 0xF0FF) != (0x5000 | width | value) &&
                    op != (0x4400 | width | value) && op != (0x4600 | width | value)) return null;
                update.Add(op);
            }
            else return null;
        }
        update.Add(size | cursor << 9 | 0x140 | value);
        update.Add(displacement);
        return new(-1, inputs, setup, test, condition, update);
    }

    private static bool ReadScanConstant(M68kEmittedInstruction op, int reg, out int value)
    {
        if ((op.Opcode & 0xFF00) == (0x7000 | reg << 9))
        {
            value = unchecked((sbyte)op.Opcode);
            return true;
        }
        value = unchecked((int)op.ExtensionLong);
        return op.Opcode == (0x203C | reg << 9) && op.Length == 6;
    }

    private static void LoadScanConstant(List<int> words, int reg, int value)
    {
        if (value is >= -128 and <= 127) words.Add(0x7000 | reg << 9 | (value & 255));
        else words.AddRange([0x203C | reg << 9, value >> 16 & 65535, value & 65535]);
    }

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
