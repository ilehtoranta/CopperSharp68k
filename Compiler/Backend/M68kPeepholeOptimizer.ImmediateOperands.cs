/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // CMPI encodes the literal before the EA displacement. Preserve the
    // original read width, including any predecrement or postincrement.
    private bool TryFoldMemoryPredicate(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int size)
    {
        var load = code[i];
        var test = code[i + 1];
        int op = test.Opcode & 0xFF38;
        if (op is not (0x4A00 or 0x0C00) || (test.Opcode & 7) != temp ||
            !CanFoldOperands(load, test) || !flow.TryGetFacts(test.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0) return false;

        bool compare = op == 0x0C00;
        int width = test.Opcode >> 6 & 3;
        if (test.Length != (compare ? width == 2 ? 6 : 4 : 2)) return false;
        int start = load.Offset;
        uint literal = !compare ? 0u : width == 2 ? test.ExtensionLong : test.ExtensionWord;
        if (width != size)
        {
            // Zero extension preserves equality and unsigned ordering only.
            if (width != 2 || i == 0 || code[i - 1].Opcode != (0x7000 | temp << 9) ||
                !CanFoldOperands(code[i - 1], load) ||
                (facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative |
                    M68kConditionCodeSet.Overflow)) != 0 ||
                literal > (size == 0 ? 255u : 65535u)) return false;
            start = code[i - 1].Offset;
        }
        int end = test.Offset + test.Length;
        if (!CanFoldAcrossUnreferencedIlLabels(start, end)) return false;
        int next = start + 2;
        _buffer.WriteWord(start, op | size << 6 | (load.Opcode & 63));
        if (compare)
        {
            if (size == 2)
            {
                _buffer.WriteWord(next, (int)(literal >> 16));
                next += 2;
            }
            _buffer.WriteWord(next, (ushort)literal);
            next += 2;
        }
        if (load.Length == 4)
        {
            _buffer.WriteWord(next, load.ExtensionWord);
            next += 2;
        }
        MoveLabelsToOffset(start + 1, end, start);
        _buffer.RemoveBytes(next, end - next);
        return true;
    }

    private bool TryFoldImmediateChain(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        if (!Decode(first, out int kind, out uint left)) return false;
        int reg = first.Opcode & 7, size = first.Opcode >> 6 & 3;
        uint mask = size switch { 0 => 255, 1 => 65535, _ => uint.MaxValue };
        for (int j = i + 1; j < code.Count && j <= i + 3; j++)
        {
            var last = code[j];
            if (!CanFoldOperands(code[j - 1], last)) break;
            // Independent MOVE.L and MOVEA.L neither read CCR nor modify X.
            if ((last.Opcode & 0xF1F0) is 0x2000 or 0x2040 &&
                (last.Opcode & 15) != reg && ((last.Opcode & 64) != 0 || (last.Opcode >> 9 & 7) != reg))
                continue;
            if ((first.Opcode & 0xC7) != (last.Opcode & 0xC7) ||
                !Decode(last, out int other, out uint right) || kind != other ||
                !flow.TryGetFacts(last.Offset, out var facts)) break;

            var live = facts.LiveConditionsAfter;
            // The final sign and zero agree even when the intermediate wraps.
            if (kind == 0x600 && (live & (M68kConditionCodeSet.Carry |
                M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Extend)) != 0) break;
            uint value = (kind switch
            {
                0 => left | right,
                0x200 => left & right,
                0xA00 => left ^ right,
                _ => unchecked(left + right)
            }) & mask;
            int length = size == 2 ? 6 : 4;
            int opcode = kind | size << 6 | reg;
            uint negative = unchecked(0u - value) & mask;
            if (value == (kind == 0x200 ? mask : 0) &&
                (live & (kind == 0x600 ? M68kConditionCodeSet.All :
                    M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend)) == 0)
                length = 0;
            else if (size == 2 && ((kind == 0x200 && value == 0) || (kind == 0 && value == mask)))
            {
                // A constant long result has the same NZVC and preserves X.
                length = 2;
                opcode = 0x7000 | reg << 9 | (int)(value & 255);
            }
            else if (kind == 0x600 && (value is >= 1 and <= 8 || negative is >= 1 and <= 8))
            {
                length = 2;
                opcode = (value <= 8 ? 0x5000 : 0x5100) |
                    (int)(Math.Min(value, negative) & 7) << 9 | size << 6 | reg;
            }
            // Never expand two quick operations into a larger immediate.
            if (length > last.Length ||
                !CanFoldAcrossUnreferencedIlLabels(first.Offset, last.Offset + last.Length)) break;
            MoveLabelsToOffset(first.Offset + 1, last.Offset + last.Length, first.Offset);
            if (length > 0) _buffer.WriteWord(last.Offset, opcode);
            if (length == 6) _buffer.WriteWord(last.Offset + 2, (int)(value >> 16));
            if (length >= 4) _buffer.WriteWord(last.Offset + length - 2, (ushort)value);
            if (length < last.Length) _buffer.RemoveBytes(last.Offset + length, last.Length - length);
            _buffer.RemoveBytes(first.Offset, first.Length);
            return true;
        }
        return false;

        static bool Decode(M68kEmittedInstruction op, out int kind, out uint value)
        {
            kind = op.Opcode & 0xFF00;
            value = 0;
            int size = op.Opcode >> 6 & 3;
            if ((op.Opcode & 0x38) != 0 || size == 3) return false;
            if ((op.Opcode >> 12) == 5 && op.Length == 2)
            {
                value = (uint)(op.Opcode >> 9 & 7);
                if (value == 0) value = 8;
                if ((op.Opcode & 256) != 0) value = unchecked(0u - value);
                kind = 0x600;
                return true;
            }
            if (kind is not (0 or 0x200 or 0x400 or 0x600 or 0xA00) ||
                op.Length != (size == 2 ? 6 : 4)) return false;
            value = size == 2 ? op.ExtensionLong : op.ExtensionWord;
            if (kind == 0x400)
            {
                value = unchecked(0u - value);
                kind = 0x600;
            }
            return true;
        }
    }
}
