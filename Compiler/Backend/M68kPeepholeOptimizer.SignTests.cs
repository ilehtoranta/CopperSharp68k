/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Prove the live subset of TST's NZVC on every incoming edge. A
    // partial flag write (for example BTST) only kills the flags it sets.
    private bool TryReuseResultFlags(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        int size = test.Opcode >> 6 & 3, reg = test.Opcode & 7;
        if ((test.Opcode & 0xFF38) != 0x4A00 || size == 3 || test.Length != 2 || !PlainOperand(test) ||
            RisksLoopPadding(test.Offset + 2, 2) || !flow.TryGetFacts(test.Offset, out var facts)) return false;
        var needed = facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend;
        int budget = 24;
        if (needed == 0 || !Available(i)) return false;
        MoveLabelsToOffset(test.Offset, test.Offset + 2, test.Offset + 2);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;

        bool Available(int at)
        {
            if (at == 0 || budget <= 0) return false;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var previous) || previous.Effects.IsBarrier) return false;
                int word = op.Opcode;
                if (op.Kind != M68kInstructionKind.Normal &&
                    (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                     (word & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _))) return false;
                if (word == test.Opcode ||
                    (DataMoveWidth(word) == (1 << size) && (word >> 9 & 7) == reg) ||
                    (size == 2 && (word & 0xFF00) == (0x7000 | reg << 9)) ||
                    ((word >> 6 & 3) == size && (word & 7) == reg &&
                     (word & 0xFF38) is 0x0000 or 0x0200 or 0x0A00 or 0x4600)) continue;
                if ((needed & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) == 0 &&
                    ArithmeticSetsSign(word, reg, size)) continue;
                if ((previous.Effects.DefinesData & (1 << reg)) != 0 ||
                    (previous.Effects.WritesConditions & needed) != 0 || !Available(p)) return false;
            }
            return true;
        }
    }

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
