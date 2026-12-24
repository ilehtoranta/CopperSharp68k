/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldSignBit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        if ((test.Opcode & 0xFFF8) != 0x0800 || test.Length != 4 || !PlainOperand(test)) return false;
        int size = test.ExtensionWord switch { 7 => 0, 15 => 1, 31 => 2, _ => -1 };
        var use = code[i + 1];
        int condition = use.Opcode >> 8 & 15;
        if (size < 0 || condition is not (6 or 7)) return false;

        int reg = test.Opcode & 7;
        int move = size switch { 0 => 0x1000, 1 => 0x3000, _ => 0x2000 };
        bool supplied = i > 0 &&
            ((code[i - 1].Opcode & 0xFFC0) == (move | reg << 9) ||
             ArithmeticSetsSign(code[i - 1].Opcode, reg, size)) &&
            CanFoldOperands(code[i - 1], test);
        // BTST changes only Z. With an existing N producer all other
        // flags survive. A new TST changes NZVC but leaves X alone.
        var changed = supplied ? M68kConditionCodeSet.Zero :
            M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend;
        if (RisksLoopPadding(use.Offset, supplied ? 4 : 2) ||
            !TryChangeCondition(test, use, flow, condition == 6 ? 11 : 10, changed, out int replacement))
            return false;

        _buffer.WriteWord(use.Offset, replacement);
        if (supplied)
        {
            MoveLabelsToOffset(test.Offset, use.Offset, code[i - 1].Offset);
            _buffer.RemoveBytes(test.Offset, 4);
        }
        else
        {
            _buffer.WriteWord(test.Offset, 0x4A00 | size << 6 | reg);
            _buffer.RemoveBytes(test.Offset + 2, 2);
        }
        return true;
    }

    // Match the exact result width. An address-register adjustment does
    // not set N, and ADDX/SUBX have different zero-flag semantics.
    private static bool ArithmeticSetsSign(int op, int reg, int size)
    {
        if ((op >> 6 & 3) != size) return false;
        if ((op & 0xF138) is 0xD000 or 0x9000) return (op >> 9 & 7) == reg;
        return (op & 7) == reg && ((op & 0xF038) == 0x5000 ||
            (op & 0xFF38) is 0x4400 or 0x0400 or 0x0600);
    }

    private bool TryFuseArithmeticSign(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        if (i == 0 || (test.Opcode & 0xFF38) != 0x4A00 || test.Length != 2) return false;
        var producer = code[i - 1];
        var use = code[i + 1];
        int size = test.Opcode >> 6 & 3;
        int condition = use.Opcode >> 8 & 15;
        if (size == 3 || condition is not (12 or 13) ||
            !ArithmeticSetsSign(producer.Opcode, test.Opcode & 7, size) ||
            !CanFoldOperands(producer, test) || RisksLoopPadding(use.Offset, 2) ||
            !TryChangeCondition(test, use, flow, condition - 2,
                M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow, out int replacement)) return false;

        // TST clears V, so GE/LT after TST mean PL/MI even on overflow.
        _buffer.WriteWord(use.Offset, replacement);
        MoveLabelsToOffset(test.Offset, use.Offset, producer.Offset);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;
    }
}
