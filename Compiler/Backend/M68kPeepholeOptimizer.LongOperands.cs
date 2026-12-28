/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Do this after recognizing multiply-accumulate loops. A literal can
    // replace its materialization register only when no later use needs it.
    private bool TryFoldLongOperand(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu == M68kCpuTarget.M68000) return false;
        var load = code[i];
        var op = code[i + 1];
        bool adjusted = _cpu == M68kCpuTarget.M68020 && (load.Opcode & 0xF0F8) == 0x5040;
        int temp = adjusted ? load.Opcode & 7 : load.Opcode >> 9 & 7;
        int dest = op.ExtensionWord >> 12;
        if ((op.Opcode & 0xFFF8) == 0x4C00 && dest == temp && TryFoldLeftProduct(code, i, flow))
            return true;
        bool multiply = op.Opcode == (0x4C00 | temp) && (op.ExtensionWord & 0x8FFF) == 0x0800;
        bool divide = temp == 1 && op.Opcode == 0x4C41 && (op.ExtensionWord & 0xF7FF) <= 2;
        if ((!multiply && !divide) || op.Length != 4 || dest == temp ||
            !CanFoldOperands(load, op) || _assembler.HasRequestedAlignmentInRange(load.Offset + 1, op.Offset + 4) ||
            !flow.TryGetFacts(op.Offset, out var output) ||
            ((output.LiveDataAfter & (1 << temp)) != 0 && !(divide && (op.ExtensionWord & 7) == temp)))
            return false;

        int start = load.Offset, end = op.Offset + 4;
        if (multiply && load.Opcode == (0x2000 | temp << 9 | dest) && !RisksLoopPadding(end, 2))
            return ReplaceRegisterSequence(start, end, [0x4C00 | dest, op.ExtensionWord], null);

        bool quick = (load.Opcode & 0xF100) == 0x7000;
        bool full = (load.Opcode & 0xF1FF) == 0x203C;
        int value;
        if (quick) value = unchecked((sbyte)load.Opcode);
        else if (full) value = unchecked((int)load.ExtensionLong);
        else if (adjusted && multiply && i > 0 &&
            (code[i - 1].Opcode & 0xFF00) == (0x7000 | temp << 9) &&
            CanFoldOperands(code[i - 1], load) &&
            !_assembler.HasRequestedAlignmentInRange(code[i - 1].Offset + 1, end))
        {
            // MOVEQ plus a word adjustment can form a factor just
            // outside the signed byte range. Preserve the upper half.
            int delta = load.Opcode >> 9 & 7;
            if (delta == 0) delta = 8;
            int seed = unchecked((sbyte)code[i - 1].Opcode);
            value = (seed & ~65535) | ((seed + ((load.Opcode & 256) == 0 ? delta : -delta)) & 65535);
            start = code[i - 1].Offset;
        }
        else return false;
        if (_cpu == M68kCpuTarget.M68020 && output.LiveConditionsAfter == M68kConditionCodeSet.None)
        {
            // MOVEQ and MULS.L occupy three words. The 020 can do the
            // shift/add in the same space using only the two operands.
            if (multiply && TryScale(value, temp, dest, out var words) &&
                !RisksLoopPadding(end, end - start - words.Count * 2))
            {
                MoveLabelsToOffset(start + 2, end, start);
                foreach (int word in words) { _buffer.WriteWord(start, word); start += 2; }
                if (start < end) _buffer.RemoveBytes(start, end - start);
                return true;
            }

            // Truncation toward zero needs a bias only for negative
            // inputs. Reuse the dividend's N and leave live remainders alone.
            if (divide && op.ExtensionWord is 0x0800 or 0x0802 && value is 2 or 4 or 8 && quick &&
                (op.ExtensionWord == 0x0800 || (output.LiveDataAfter & 4) == 0) && i > 0 &&
                SuppliesTestFlags(code[i - 1].Opcode, 0, 2) && CanFoldOperands(code[i - 1], load))
            {
                string label = $"generated:quotient-shift:{start:X}";
                if (_buffer.Labels.ContainsKey(label)) return false;
                MoveLabelsToOffset(start + 2, end, start);
                _assembler.AddGeneratedBranchLabel(label, start + 4);
                _referencedLabelNames.Add(label);
                _unrelocatableLabelNames.Add(label);
                _buffer.Branches.Add(new BranchFixup(start, label));
                _buffer.WriteWord(start, 0x6A02); // BPL.S
                _buffer.WriteWord(start + 2, 0x5080 | (value - 1) << 9);
                _buffer.WriteWord(start + 4, 0xE080 | System.Numerics.BitOperations.Log2((uint)value) << 9);
                return true;
            }
        }

        // Immediate EA saves one word versus a full MOVE.L. A divide by
        // zero or an overflowing signed divide must retain the original
        // register contents and fault site.
        if (!full || divide && value is 0 or -1 || RisksLoopPadding(end, 2)) return false;
        return ReplaceRegisterSequence(start, end,
            [multiply ? 0x4C3C : 0x4C7C, op.ExtensionWord, (int)(load.ExtensionLong >> 16),
                (ushort)load.ExtensionLong], null);
    }

    // With a literal on the left, fixed-register lowering can move the
    // input out of the result register just to put the literal there.
    // Commute only the low-long product. MULS.L sets identical flags in
    // either order, while a two-register product has a second result.
    private bool TryFoldLeftProduct(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0) return false;
        var source = code[i - 1];
        var literal = code[i];
        var mul = code[i + 1];
        int dest = mul.ExtensionWord >> 12, temp = mul.Opcode & 7;
        bool full = literal.Opcode == (0x203C | dest << 9);
        if (!full && (_cpu != M68kCpuTarget.M68020 || (literal.Opcode & 0xFF00) != (0x7000 | dest << 9)))
            return false;
        int end = mul.Offset + 4;
        if ((mul.Opcode & 0xFFF8) != 0x4C00 || (mul.ExtensionWord & 0x8FFF) != 0x0800 ||
            mul.Length != 4 || dest == temp || DataMoveWidth(source.Opcode) != 4 ||
            (source.Opcode >> 9 & 7) != temp || !PlainOperand(source) ||
            source.Offset + source.Length != literal.Offset || !CanFoldOperands(literal, mul) ||
            !CanFoldAcrossUnreferencedIlLabels(source.Offset, end, allowUnreferencedMarkers: true) ||
            HasNamedEntry(source.Offset, end) || _assembler.HasReturnAddressInRange(source.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(source.Offset + 1, end) ||
            !flow.TryGetFacts(mul.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0)
            return false;

        bool copiedResult = (source.Opcode & 63) == dest;
        int start = copiedResult ? source.Offset : literal.Offset;
        int value = full ? unchecked((int)literal.ExtensionLong) : unchecked((sbyte)literal.Opcode);
        List<int> words;
        if (_cpu != M68kCpuTarget.M68020 || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !TryScale(value, temp, dest, out words))
        {
            if (!full) return false;
            words = [0x4C3C, mul.ExtensionWord, (int)(literal.ExtensionLong >> 16), (ushort)literal.ExtensionLong];
        }
        int saved = end - start - words.Count * 2;
        if (saved <= 0 || RisksLoopPadding(end, saved) || !ReplaceRegisterSequence(start, end, words, null))
            return false;
        if (!copiedResult) _buffer.WriteWord(source.Offset, (source.Opcode & 0xF1FF) | dest << 9);
        return true;
    }

    private static bool TryScale(int factor, int temp, int dest, out List<int> words)
    {
        words = [];
        for (int n = 1; n <= 8; n++)
        {
            int scale = 1 << n;
            if (factor != scale + 1 && factor != scale - 1 && factor != 1 - scale) continue;
            bool reverse = factor == 1 - scale;
            words.Add(0x2000 | temp << 9 | dest);
            words.Add(0xE188 | (n & 7) << 9 | (reverse ? temp : dest));
            words.Add((factor == scale + 1 ? 0xD080 : 0x9080) | dest << 9 | temp);
            return true;
        }
        return false;
    }
}
