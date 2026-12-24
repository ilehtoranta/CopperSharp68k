/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // All candidates here are two-byte, register-only instructions. Check
    // both adjacent entries and address addends spanning the entire edit.
    private bool CanFoldRegisterRange(IReadOnlyList<M68kEmittedInstruction> code, int start, int end)
    {
        if (code[start].Length != 2) return false;
        for (int j = start + 1; j <= end; j++)
            if (code[j].Length != 2 || !CanFoldOperands(code[j - 1], code[j])) return false;
        return CanFoldAcrossUnreferencedIlLabels(code[start].Offset, code[end].Offset + 2);
    }

    private static (int Source, int Destination) LongOperands(int opcode) =>
        (opcode & 0xF1F8) == 0xB180 ? (opcode >> 9 & 7, opcode & 7) : (opcode & 7, opcode >> 9 & 7);

    private const M68kConditionCodeSet ArithmeticSideFlags = M68kConditionCodeSet.Extend |
        M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow;

    private bool TryPropagateUnaryOperand(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        var first = code[i];
        var unary = code[i + 1];
        int kind = first.Opcode & 0xF1F8;
        if (kind == 0x2000)
        {
            if (i + 2 >= code.Count) return false;
            var (source, temp) = LongOperands(first.Opcode);
            var use = code[i + 2];
            int operation = use.Opcode & 0xF1F8;
            var (operand, destination) = LongOperands(use.Opcode);
            bool complement = unary.Opcode == (0x4680 | temp) && operation == 0xB180;
            if (source == temp || operand != temp || destination == temp ||
                (!complement && (unary.Opcode != (0x4480 | temp) || operation is not (0xD080 or 0x9080))) ||
                !CanFoldRegisterRange(code, i, i + 2) ||
                !flow.TryGetFacts(use.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0 ||
                (!complement && (facts.LiveConditionsAfter & ArithmeticSideFlags) != 0)) return false;

            if (complement)
            {
                // d XOR ~s == ~(d XOR s). Both final operations preserve X.
                _buffer.WriteWord(first.Offset, 0xB180 | source << 9 | destination);
                _buffer.WriteWord(unary.Offset, 0x4680 | destination);
            }
            else
            {
                // Modular addition of a negated value is subtraction, even
                // for INT_MIN. The carry, extend and overflow can differ.
                _buffer.WriteWord(first.Offset, (operation ^ 0x4000) | destination << 9 | source);
            }
            MoveLabelsToOffset(unary.Offset, use.Offset + 2, first.Offset);
            _buffer.RemoveBytes(first.Offset + (complement ? 4 : 2), complement ? 2 : 4);
            return true;
        }

        int reg = first.Opcode & 7;
        int replacement = (first.Opcode & 0xFFF8) switch
        {
            0x4680 when unary.Opcode == (0x5280 | reg) => 0x4480, // ~x + 1
            0x4480 when unary.Opcode == (0x5380 | reg) => 0x4680, // -x - 1
            _ => 0
        };
        if (replacement == 0 || !CanFoldRegisterRange(code, i, i + 1) ||
            !flow.TryGetFacts(unary.Offset, out var last) ||
            (last.LiveConditionsAfter & ArithmeticSideFlags) != 0) return false;
        _buffer.WriteWord(first.Offset, replacement | reg);
        MoveLabelsToOffset(unary.Offset, unary.Offset + 2, first.Offset);
        _buffer.RemoveBytes(unary.Offset, 2);
        return true;
    }

    private bool TryCancelRegisterArithmetic(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        var first = code[i];
        int kind = first.Opcode & 0xF1F8;
        if (kind is not (0xD080 or 0x9080 or 0xB180)) return false;
        var (source, dest) = LongOperands(first.Opcode);
        if (source == dest) return false;
        bool xor = kind == 0xB180;
        int inverse = xor ? first.Opcode : first.Opcode ^ 0x4000;
        for (int j = i + 1; j <= i + 4 && j < code.Count; j++)
        {
            var last = code[j];
            if (last.Opcode != inverse)
            {
                // Commute only through updates in the same family. No
                // source may depend on the changing accumulator.
                int middle = last.Opcode & 0xF1F8;
                if (xor ? middle != 0xB180 : middle is not (0xD080 or 0x9080)) break;
                var (input, output) = LongOperands(last.Opcode);
                if (output != dest || input == dest) break;
                continue;
            }
            if (!CanFoldRegisterRange(code, i, j) ||
                !flow.TryGetFacts(last.Offset, out var facts) ||
                (!xor && (facts.LiveConditionsAfter & ArithmeticSideFlags) != 0)) break;

            // An intervening operation supplies NZ for the same final
            // value. XOR and TST also clear VC and leave X alone.
            bool test = j == i + 1 && (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0;
            MoveLabelsToOffset(last.Offset, last.Offset + 2, first.Offset);
            _buffer.RemoveBytes(last.Offset, 2);
            if (test) _buffer.WriteWord(first.Offset, 0x4A80 | dest);
            else _buffer.RemoveBytes(first.Offset, 2);
            return true;
        }
        return false;
    }

    // The transfer pass commutes op.L b,t / MOVE.L t,b into op.L t,b.
    // Forward the original input to finish the update without a temporary.
    private bool TryReassignCommutativeDestination(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2000) return false;
        var (source, temp) = LongOperands(copy.Opcode);
        if (source == temp) return false;
        for (int j = i + 1; j <= i + 3 && j < code.Count; j++)
        {
            var op = code[j];
            int kind = op.Opcode & 0xF1F8;
            var (input, dest) = LongOperands(op.Opcode);
            // Skip register moves that neither consume the copy nor
            // overwrite its source. The arithmetic supplies NZVC.
            if ((kind == 0x2048 && dest != 7) ||
                (kind == 0x2000 && input != temp && dest != temp && dest != source)) continue;
            if (kind is not (0xD080 or 0x8080 or 0xC080 or 0xB180) || input != temp ||
                dest == temp || !CanFoldRegisterRange(code, i, j) ||
                !flow.TryGetFacts(op.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0) return false;

            int operands = kind == 0xB180 ? source << 9 | dest : dest << 9 | source;
            _buffer.WriteWord(op.Offset, kind | operands);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        return false;
    }
}
