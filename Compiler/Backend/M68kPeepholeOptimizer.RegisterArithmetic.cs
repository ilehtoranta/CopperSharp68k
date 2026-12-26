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

    // A register-ABI argument move can precede BB0. The entry label
    // can follow the argument into the new operation only if no edge
    // can enter after the move, including a reference with an addend.
    private bool CanReassignArgument(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int start = code[i].Offset, end = start;
        for (int j = 0; j < 3; j++)
        {
            var op = code[i + j];
            if (op.Offset != end || !PlainOperand(op)) return false;
            end += op.Length;
        }
        return !_assembler.HasReturnAddressInRange(start + 1, end) &&
            !HasNamedEntry(start, end) && CanReassignLoad(code, i, i + 2, flow, latch: -1);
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
        // A signed quotient can arrive already negated in its final
        // temporary. Reverse the following ADD/SUB at the same width.
        // Narrow address arithmetic would sign-extend after the negate
        // and differs for the minimum word, so only accept data operands.
        int size = first.Opcode & 0xC0;
        if ((first.Opcode & 0xFF38) == 0x4400 && size != 0xC0 &&
            (unary.Opcode & 0xB1FF) == (0x9000 | size | reg) &&
            (unary.Opcode >> 9 & 7) != reg && CanFoldRegisterRange(code, i, i + 1) &&
            !RisksLoopPadding(unary.Offset + 2, 2) &&
            flow.TryGetFacts(unary.Offset, out var output) && (output.LiveDataAfter & (1 << reg)) == 0 &&
            (output.LiveConditionsAfter & ArithmeticSideFlags) == 0)
        {
            _buffer.WriteWord(first.Offset, unary.Opcode ^ 0x4000);
            MoveLabelsToOffset(unary.Offset, unary.Offset + 2, first.Offset);
            _buffer.RemoveBytes(unary.Offset, 2);
            return true;
        }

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
        var first = code[i];
        bool literalFirst = (first.Opcode & 0xF100) == 0x7000;
        var copy = literalFirst ? code[i + 1] : first;
        if ((copy.Opcode & 0xF1F8) != 0x2000) return false;
        var (source, temp) = LongOperands(copy.Opcode);
        if (source == temp) return false;
        var literal = literalFirst ? first : code[i + 1];
        int constant = literal.Opcode >> 9 & 7;
        if (!literalFirst && i + 2 < code.Count && constant == source &&
            (literal.Opcode & 0xF1FF) == 0x203C && literal.Length == 6)
        {
            // MOVE.L Ds,Dt / MOVE.L #k,Ds / OP.L Dt,Ds. Keep the
            // original input in Ds and use the immediate form.
            var operation = code[i + 2];
            int op = (operation.Opcode & 0xF1F8) switch
            {
                0xD080 => 0x0680, 0x8080 => 0x0080, 0xC080 => 0x0280, 0xB180 => 0x0A80, _ => -1
            };
            int end = operation.Offset + 2;
            if (op >= 0 && LongOperands(operation.Opcode) == (temp, source) &&
                flow.TryGetFacts(operation.Offset, out var output) && (output.LiveDataAfter & (1 << temp)) == 0 &&
                CanReassignArgument(code, i, flow) && !_assembler.HasRequestedAlignmentInRange(first.Offset + 1, end))
            {
                uint value = literal.ExtensionLong;
                // The 68000 can zero-extend in three register moves.
                // The final long move also sets N/Z at the original width.
                if (_cpu == M68kCpuTarget.M68000 && op == 0x0280 && value is 255 or 65535)
                    return ReplaceRegisterSequence(first.Offset, end, [0x7000 | temp << 9,
                        (value == 255 ? 0x1000 : 0x3000) | temp << 9 | source, 0x2000 | source << 9 | temp], null);
                return ReplaceRegisterSequence(first.Offset, end,
                    [op | source, (int)(value >> 16), (int)(value & 65535)], null);
            }
        }
        if (i + 2 < code.Count && (literal.Opcode & 0xF100) == 0x7000 &&
            constant != temp && (!literalFirst || source != constant))
        {
            var operation = code[i + 2];
            int kind = operation.Opcode & 0xF1F8;
            var operands = LongOperands(operation.Opcode);
            bool intoLiteral = operands == (temp, constant);
            int dead = intoLiteral ? temp : constant;
            int end = operation.Offset + 2;
            if (kind is 0xD080 or 0x8080 or 0xC080 or 0xB180 &&
                (intoLiteral || operands == (constant, temp)) &&
                flow.TryGetFacts(operation.Offset, out var output) && (output.LiveDataAfter & (1 << dead)) == 0 &&
                (CanFoldRegisterRange(code, i, i + 2) || !literalFirst && CanReassignArgument(code, i, flow)) &&
                !RisksLoopPadding(end, 2) && !_assembler.HasRequestedAlignmentInRange(first.Offset + 1, end))
            {
                // Both operand orders can use the original input directly.
                // If the literal overwrote it and the result belongs there,
                // assign the literal to the dying copy instead.
                if (intoLiteral && source == constant)
                {
                    int value = unchecked((sbyte)literal.Opcode);
                    if (kind == 0xD080 && value is >= 1 and <= 8 && !RisksLoopPadding(end, 4))
                        return ReplaceRegisterSequence(first.Offset, end,
                            [0x5080 | (value & 7) << 9 | source], null);
                    if (_cpu != M68kCpuTarget.M68020 &&
                        (output.LiveConditionsAfter & (M68kConditionCodeSet.Negative |
                            M68kConditionCodeSet.Zero)) == 0 &&
                        (kind is 0xB180 or 0x8080 && value >= 0 || kind == 0xC080 && value < 0))
                    {
                        // Only the low byte changes. The logical operation
                        // clears CV and preserves X at either width.
                        int op = kind == 0xB180 ? 0x0A00 : kind == 0x8080 ? 0 : 0x0200;
                        return ReplaceRegisterSequence(first.Offset, end,
                            [op | source, value & 255], null);
                    }
                    return ReplaceRegisterSequence(first.Offset, end,
                        [(literal.Opcode & 0xF1FF) | temp << 9, operation.Opcode], null);
                }
                int dest = intoLiteral ? constant : temp;
                int fields = kind == 0xB180 ? source << 9 | dest : dest << 9 | source;
                return ReplaceRegisterSequence(first.Offset, end,
                    [(literal.Opcode & 0xF1FF) | dest << 9, kind | fields], null);
            }
        }
        if (literalFirst) return false;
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
