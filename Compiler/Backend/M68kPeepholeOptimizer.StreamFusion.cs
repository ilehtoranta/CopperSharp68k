/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Two input addresses must refer to the same stream, exactly one
    // element apart. The first output can be at index zero or one.
    private ParallelPointers? PlanWindow(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int end, int index, int counter, int liveAddresses, int liveData, int start)
    {
        if (end - first is < 9 or > 18) return null;
        int store = code[end - 1].Opcode, value = store & 7, family = store & 0xF000;
        int width = family switch { 0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0 };
        int op = code[end - 2].Opcode, kind = op & 0xF000;
        if (width == 0 || kind is not (0x9000 or 0xD000)) return null;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;

        int at = first, size = width == 1 ? 0 : width == 2 ? 0x40 : 0x80;
        int arithmetic = kind | value << 9 | size;
        if (!TryStreamPointer(code, ref at, end, index, out var output) || output.Scratch == 0 ||
            output.Offset != 0 || output.Stride != width || store != (family | output.Cursor << 9 | 0x80 | value) ||
            !TryStreamPointer(code, ref at, end, index, out var a, true) || at >= end ||
            code[at++].Opcode != (family | value << 9 | a.LoadMode) ||
            !TryStreamPointer(code, ref at, end, index, out var b, true) || at != end - 2 ||
            op != (arithmetic | b.LoadMode) || a.Cursor == output.Cursor || b.Cursor == output.Cursor ||
            a.Base != b.Base || a.Stride != width || b.Stride != width || (b.Temp & (1 << value)) != 0)
            return null;
        int left = -start * width;
        bool rightFirst = a.Offset == left + width && b.Offset == left;
        if (!rightFirst && (a.Offset != left || b.Offset != left + width)) return null;
        int bases = (1 << a.Base) | (1 << output.Base);
        int scratch = a.Scratch | b.Scratch | output.Scratch;
        int temps = a.Temp | b.Temp | output.Temp | (1 << value);
        int reserved = (1 << index) | (1 << counter);
        if ((bases & (temps | reserved)) != 0 || (temps & (liveData | reserved)) != 0 ||
            (scratch & (liveAddresses | ((bases | reserved) >> 8))) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses;
        int src = AllocateStreamCursor(a, bases, scratch, ref used, setup);
        int dst = AllocateStreamCursor(output, bases, scratch, ref used, setup);
        if (src < 0 || dst < 0) return null;
        if (start == 1) setup.Add(0x5088 | width << 9 | dst);
        int load = family | value << 9 | 0x18 | src;
        int write = family | dst << 9 | 0xC0;
        int spare = temps & ~(1 << value);
        if (spare == 0 || start == 1 && a.Base == output.Base ||
            _assembler.GeneratedCodeSizeOptions?.ReuseSlidingWindowLoads != true ||
            !GeneratedSizeEligible(code[first].Offset, code[end].Offset))
        {
            // Preserve both original reads, including their order, when
            // the store could overwrite the next iteration's input.
            if (rightFirst)
                return new(setup, [family | value << 9 | 0x28 | src, width,
                    arithmetic | 0x18 | src, write | value]);
            return new(setup, [load, arithmetic | 0x10 | src, write | value]);
        }

        int previous = System.Numerics.BitOperations.TrailingZeroCount((uint)spare);
        setup.Add(family | previous << 9 | 0x18 | src);
        if (rightFirst && kind == 0x9000)
        {
            // Recover the new sample as previous + delta modulo the
            // element width, avoiding a third data register.
            return new(setup, [load, arithmetic | previous, write | value,
                0xD000 | previous << 9 | size | value]);
        }
        return new(setup, [load, kind | previous << 9 | size | value,
            write | previous, family | previous << 9 | value]);
    }

    private static ParallelPointers? PlanByteReversal(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData)
    {
        if (end - first is < 10 or > 36) return null;
        int store = code[end - 1].Opcode, family = store & 0xF000;
        if ((store & 0xF1F8) is not (0x3080 or 0x2080)) return null;
        int width = family == 0x3000 ? 2 : 4;
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamPointer(code, ref at, end, index, out var input) || at >= end ||
            input.Stride != width || input.Offset != 0) return null;
        int load = code[at++].Opcode, value = load >> 9 & 7;
        if (load != (family | value << 9 | input.LoadMode) ||
            !TryStreamPointer(code, ref at, end, index, out var output) ||
            output.Scratch == 0 || output.Cursor != (store >> 9 & 7) ||
            output.Stride != width || output.Offset != 0 || (output.Temp & (1 << value)) != 0 ||
            !ReversesBytes(code, at, end - 1, value, store & 7, width, out int temps)) return null;

        int bases = (1 << input.Base) | (1 << output.Base);
        int scratch = input.Scratch | output.Scratch;
        int reserved = (1 << counter) | (1 << index);
        temps |= input.Temp | output.Temp | (1 << value);
        if ((bases & (temps | reserved)) != 0 || (temps & (liveData | reserved)) != 0 ||
            (scratch & (liveAddresses | ((bases | reserved) >> 8))) != 0) return null;
        var setup = new List<int>();
        int used = liveAddresses;
        bool same = input.Base == output.Base;
        int src = AllocateStreamCursor(input, bases, scratch, ref used, setup);
        int dst = same ? src : AllocateStreamCursor(output, bases, scratch, ref used, setup);
        if (src < 0 || dst < 0) return null;
        // In-place conversions advance only on the store. A half-turn of
        // the low word exchanges its bytes in either rotation direction.
        var body = new List<int> { family | value << 9 | (same ? 0x10 : 0x18) | src, 0xE158 | value };
        if (width == 4) body.AddRange([0x4840 | value, 0xE158 | value]);
        body.Add(family | dst << 9 | 0xC0 | value);
        return new(setup, body);
    }

    // Track the origin of each byte through register-only permutations.
    // Each input byte has a distinct one-bit tag. Zero is a cleared byte,
    // FF is unknown and OR of different tags can never match one input.
    private static bool ReversesBytes(IReadOnlyList<M68kEmittedInstruction> code, int first, int end,
        int input, int output, int width, out int temps)
    {
        Span<uint> tags = stackalloc uint[8];
        tags.Fill(uint.MaxValue);
        tags[input] = width == 4 ? 0x01020408u : 0xFFFF0408u;
        Span<uint> masks = stackalloc uint[8];
        int literals = 0;
        temps = 0;
        for (int n = first; n < end; n++)
        {
            var instruction = code[n];
            int op = instruction.Opcode, src = op & 7, dst = op >> 9 & 7;
            uint result;
            if ((op & 0xF1FF) == 0x203C && instruction.Length == 6)
            {
                uint mask = instruction.ExtensionLong;
                if (!WholeBytes(mask)) return false;
                literals |= 1 << dst;
                masks[dst] = mask;
                tags[dst] = uint.MaxValue;
                temps |= 1 << dst;
                continue;
            }
            if (op == (0x0280 | src) && instruction.Length == 6 && WholeBytes(instruction.ExtensionLong))
            {
                dst = src;
                result = tags[dst] & instruction.ExtensionLong;
            }
            else if (instruction.Length != 2) return false;
            else if ((op & 0xF1F8) == 0x2000) result = tags[src];
            else if ((op & 0xF1F8) == 0x3000) result = (tags[dst] & 0xFFFF0000) | (tags[src] & 65535);
            else if ((op & 0xF1F8) == 0x8080) result = tags[dst] | tags[src];
            else if ((op & 0xF1F8) == 0x8040) result = tags[dst] | (tags[src] & 65535);
            else if ((op & 0xF1F8) == 0xC080 && (literals & (1 << src)) != 0)
                result = tags[dst] & masks[src];
            else
            {
                dst = src;
                uint v = tags[src];
                switch (op & 0xFFF8)
                {
                    case 0x4840: result = (v << 16) | (v >> 16); break; // SWAP
                    case 0x4240: result = v & 0xFFFF0000; break; // CLR.W
                    case 0xE188: result = v << 8; break;
                    case 0xE088: result = v >> 8; break;
                    case 0xE148: result = (v & 0xFFFF0000) | ((v & 255) << 8); break;
                    case 0xE048: result = (v & 0xFFFF0000) | ((v >> 8) & 255); break;
                    default: return false;
                }
            }
            tags[dst] = result;
            literals &= ~(1 << dst);
            temps |= 1 << dst;
        }
        return width == 4 ? tags[output] == 0x08040201 : (tags[output] & 65535) == 0x0804;

        static bool WholeBytes(uint mask) => (mask & 0x01010101u) * 255 == mask;
    }
}
