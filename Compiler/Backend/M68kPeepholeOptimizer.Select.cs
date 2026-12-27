/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldCarryAndSelect(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 4 < code.Count; i++)
        {
            var op = code[i];
            if ((op.Opcode & 0xF1F8) is 0xD080 or 0x9080 &&
                (TryFoldCarry(code, i, flow) || TryReuseCarry(code, i, flow))) return true;
            if ((op.Opcode & 0xF0F8) == 0x50C0 &&
                (TryFuseBooleanArithmetic(code, i, flow) || TryFoldBooleanSelect(code, i, flow))) return true;
            if (op.Kind == M68kInstructionKind.ConditionalBranch && op.TargetOffset == code[i + 3].Offset &&
                TryFoldReturnSelect(code, i, flow)) return true;
        }
        return false;
    }

    // The sign-extended Scc result is 0 or -1. Consume it directly by
    // switching ADD to SUB (or vice versa) instead of negating the mask.
    private bool TryFuseBooleanArithmetic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int temp = code[i].Opcode & 7;
        bool extb = code[i + 1].Opcode == (0x49C0 | temp);
        if (extb ? _cpu == M68kCpuTarget.M68000 :
            code[i + 1].Opcode != (0x4880 | temp) || code[i + 2].Opcode != (0x48C0 | temp))
            return false;
        int last = i + (extb ? 3 : 4);
        var arithmetic = code[last];
        if (code[last - 1].Opcode != (0x4480 | temp) ||
            (arithmetic.Opcode & 0xF1F8) is not (0xD080 or 0x9080) ||
            (arithmetic.Opcode & 7) != temp || (arithmetic.Opcode >> 9 & 7) == temp ||
            !CanFoldRegisterRange(code, i, last) ||
            !flow.TryGetFacts(arithmetic.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 ||
            (facts.LiveConditionsAfter & ArithmeticSideFlags) != 0) return false;

        bool shorten = !extb && _cpu != M68kCpuTarget.M68000;
        int removed = shorten ? 4 : 2;
        if (RisksLoopPadding(arithmetic.Offset + 2, removed)) return false;
        if (shorten) _buffer.WriteWord(code[i + 1].Offset, 0x49C0 | temp);
        _buffer.WriteWord(arithmetic.Offset, arithmetic.Opcode ^ 0x4000);
        MoveLabelsToOffset(arithmetic.Offset - removed, arithmetic.Offset, arithmetic.Offset);
        _buffer.RemoveBytes(arithmetic.Offset - removed, removed);
        return true;
    }

    // Scc / EXT.W / EXT.L / NEG.L makes a 0/1 boolean. Mask a clean
    // longword with the condition byte instead, ignoring stale high bits.
    private bool TryFoldBooleanSelect(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        int result = code[i].Opcode & 7;
        if (code[i + 1].Opcode != (0x4880 | result) || code[i + 2].Opcode != (0x48C0 | result) ||
            code[i + 3].Opcode != (0x4480 | result) ||
            !CanReplaceRegisterSequence(code, i, i + 4, flow, null, out int live)) return false;
        int free = 255 & ~(live | (1 << result));
        if (free == 0) return false;
        int scratch = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        return ReplaceRegisterSequence(code[i].Offset, code[i + 4].Offset,
            [(code[i].Opcode & ~7) | scratch, 0x7001 | result << 9, 0xC000 | result << 9 | scratch], null);
    }

    // Bcc true / MOVE constant,Dn / RTS / true: MOVE constant,Dn / RTS.
    // Keep the second return and its ABI annotation, accepting only
    // identical returns and a private first arm with no live flags.
    private bool TryFoldReturnSelect(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        var jump = code[i];
        var first = code[i + 2];
        var last = code[i + 4];
        int reg = code[i + 1].Opcode >> 9 & 7;
        if (first.Opcode != 0x4E75 || last.Opcode != 0x4E75 ||
            !ReadConstant(code[i + 1], out int a) || !ReadConstant(code[i + 3], out int b) || a == b ||
            !TryGetBranch(jump.Offset, out var branch) ||
            !flow.TryGetFacts(first.Offset, out var left) || !flow.TryGetFacts(last.Offset, out var right) ||
            left.Effects != right.Effects || (left.LiveConditionsBefore | right.LiveConditionsBefore) != 0 ||
            HasNamedEntry(jump.Offset, last.Offset) ||
            !HasSingleLoopEntry(jump.Offset, last.Offset, branch, jump.Offset, jump.Offset)) return false;
        for (int k = i; k < i + 4; k++)
        {
            var op = code[k];
            if (!op.IsDecoded || op.Offset + op.Length != code[k + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || k != i + 2 && _assembler.TryGetInstructionEffects(op.Offset, out _))
                return false;
        }
        int set = 0x50C0 | (jump.Opcode & 0xF00);
        int begin = jump.Offset;
        int live = left.LiveDataBefore | right.LiveDataBefore;
        List<int> words;
        if (a is 0 or -1 && b is 0 or -1)
        {
            if (a == -1) set ^= 0x100;
            if (TryUnsignedBorrow(set, out words))
                words.Add(0x9180 | reg << 9 | reg);
            else words = [set | reg, 0x4880 | reg, 0x48C0 | reg];
        }
        else if (a is >= -256 and <= 255 && b is >= -256 and <= 255 &&
            (Math.Min(a, b) & 1) == 0 && Math.Abs(a - b) == 1 &&
            TryUnsignedBorrow(b > a ? set : set ^ 0x100, out words))
        {
            // MOVEQ leaves X intact. 2*k + X selects the even value
            // or its successor. Both results keep the sign of k above
            // the low word, even at the endpoints -256 and 255.
            words.Add(0x7000 | reg << 9 | (Math.Min(a, b) >> 1 & 255));
            words.Add(0xD140 | reg << 9 | reg);
        }
        else
        {
            int free = 255 & ~(live | (1 << reg));
            if (free == 0) return false;
            int scratch = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
            int move = 0x7000 | reg << 9;
            if (Math.Min(a, b) == 0 && Math.Max(a, b) is <= 127 or 255)
            {
                if (b == 0) set ^= 0x100;
                int value = Math.Max(a, b);
                if (value == 255 && CanRewriteCompare(out var cmp, out int lhs) && lhs != reg &&
                    (cmp.Length == 4 || (cmp.Opcode & 7) != reg))
                {
                    begin = cmp.Offset;
                    words = [move, cmp.Opcode];
                    if (cmp.Length == 4) words.Add(cmp.ExtensionWord);
                    words.Add(set | reg);
                }
                else words = value == 255
                        ? [set | scratch, move, 0x1000 | reg << 9 | scratch]
                        : [set | scratch, move | value, 0xC000 | reg << 9 | scratch];
            }
            else if (a is >= -128 and <= 127 && b is >= -128 and <= 127 &&
                Math.Abs(a - b) == 1 && (a >> 8) == (b >> 8))
            {
                // Add a condition byte of -1 to select the smaller constant.
                if (b > a) set ^= 0x100;
                words = [set | scratch, move | (Math.Max(a, b) & 255), 0xD000 | reg << 9 | scratch];
            }
            else return false;
        }
        // The entire comparison and return selection can share a
        // destructive subtraction. Both returns kill X. The old
        // operands must be dead or fully defined by the selection.
        if (begin == jump.Offset && i >= 2 && CanRewriteCompare(out var test, out int compared) &&
            (test.Opcode & 0xF1F8) == 0xB080 && code[i - 2] is var number &&
            (number.Opcode & 0xF100) == 0x7000 && (number.Opcode & 255) is >= 1 and <= 8 &&
            (number.Opcode >> 9 & 7) == (test.Opcode & 7) && (test.Opcode & 7) != compared &&
            (compared == reg || (live & (1 << compared)) == 0) &&
            ((test.Opcode & 7) == reg || (live & (1 << (test.Opcode & 7))) == 0) &&
            CanFoldOperands(number, test) && !RisksLoopPadding(last.Offset, 2))
        {
            words.Insert(0, 0x5180 | (number.Opcode & 7) << 9 | compared);
            begin = number.Offset;
        }
        _buffer.InstructionEffectOverrides.Remove(first.Offset);
        return ReplaceRegisterSequence(begin, last.Offset, words, branch);

        // CMP sets C but not X. SUB exposes the same unsigned borrow
        // to ADDX/SUBX if the changed operand is dead. For HI, swap
        // two register operands so the equal case still clears X.
        bool TryUnsignedBorrow(int condition, out List<int> subtraction)
        {
            subtraction = [];
            if (condition is not (0x55C0 or 0x52C0) || !CanRewriteCompare(out var cmp, out int lhs))
                return false;
            int word = cmp.Opcode ^ 0x2000;
            if (condition == 0x52C0)
            {
                if (cmp.Length != 2) return false;
                word = 0x9080 | (cmp.Opcode & 7) << 9 | lhs;
            }
            int changed = word >> 9 & 7;
            if (changed != reg && (live & (1 << changed)) != 0) return false;
            begin = cmp.Offset;
            subtraction.Add(word);
            if (cmp.Length == 4) subtraction.Add(cmp.ExtensionWord);
            return true;
        }

        bool CanRewriteCompare(out M68kEmittedInstruction cmp, out int lhs)
        {
            cmp = code[Math.Max(0, i - 1)];
            lhs = cmp.Opcode >> 9 & 7;
            return i > 0 && ((cmp.Opcode & 0xF1F8) == 0xB080 || (cmp.Opcode & 0xF1FF) == 0xB0B8) &&
                cmp.IsDecoded && cmp.Offset + cmp.Length == jump.Offset &&
                !HasInternalLabel(cmp) && !HasAddressFixup(cmp) && !_assembler.TryGetInstructionEffects(cmp.Offset, out _) &&
                CanFoldAcrossUnreferencedIlLabels(cmp.Offset, jump.Offset + jump.Length) &&
                !_assembler.HasReturnAddressInRange(cmp.Offset + 1, jump.Offset + jump.Length);
        }

        bool ReadConstant(M68kEmittedInstruction op, out int value)
        {
            value = (sbyte)op.Opcode;
            if ((op.Opcode & 0xFF00) == (0x7000 | reg << 9)) return true;
            if (op.Opcode != (0x203C | reg << 9)) return false;
            value = unchecked((int)op.ExtensionLong);
            return true;
        }
    }
}
