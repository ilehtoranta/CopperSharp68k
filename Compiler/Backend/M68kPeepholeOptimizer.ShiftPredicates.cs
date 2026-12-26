/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private static int ImmediateShiftCount(int opcode) =>
        (opcode >> 9 & 7) is 0 ? 8 : opcode >> 9 & 7;

    // The last bit shifted out is in C. BTST sets Z to its inverse.
    private bool TryReuseShiftCarry(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || i + 2 >= code.Count) return false;
        var copy = code[i - 1];
        var shift = code[i];
        var test = code[i + 1];
        var use = code[i + 2];
        int reg = shift.Opcode & 7, saved = test.Opcode & 7;
        if (saved == reg || test.Opcode != (0x0800 | saved) || test.Length != 4 ||
            (use.Opcode & 0x0E00) != 0x0600 || use.Offset != test.Offset + 4) return false;
        int count = ImmediateShiftCount(shift.Opcode);
        if (test.ExtensionWord != ((shift.Opcode & 256) == 0 ? count - 1 : 32 - count)) return false;
        bool branch = use.Kind == M68kInstructionKind.ConditionalBranch;
        if (branch ? (use.Opcode & 0xF000) != 0x6000 || !TryGetBranch(use.Offset, out _)
                   : (use.Opcode & 0xF0F8) != 0x50C0 || !PlainOperand(use)) return false;
        if (!use.IsDecoded || HasInternalLabel(use) || HasAddressFixup(use) ||
            _assembler.TryGetInstructionEffects(use.Offset, out _) ||
            !CanFoldOperands(copy, shift) || !CanFoldOperands(shift, test) ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, use.Offset + use.Length) ||
            _assembler.HasReturnAddressInRange(copy.Offset + 1, use.Offset + use.Length) ||
            !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Zero) != 0 ||
            !flow.TryGetFacts(test.Offset, out var tested)) return false;
        bool copiedOriginal = copy.Opcode == (0x2000 | saved << 9 | reg);
        if (!copiedOriginal && copy.Opcode != (0x2000 | reg << 9 | saved)) return false;
        bool dropCopy = copiedOriginal && (tested.LiveDataAfter & (1 << saved)) == 0;
        // EQ/NE become CC/CS. Keep the existing branch target and fixup.
        _buffer.WriteWord(use.Offset, use.Opcode ^ 0x0300);
        MoveLabelsToOffset(test.Offset, use.Offset, use.Offset);
        _buffer.RemoveBytes(test.Offset, 4);
        if (dropCopy) _buffer.RemoveBytes(copy.Offset, 2);
        return true;
    }

    // Compose longword rotations modulo 32. SWAP is a half turn. A
    // logical shift acts as a rotation only if every wrapped bit is zero.
    private bool TryComposeRotations(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int reg = code[i].Opcode & 7, angle = 0, operations = 0;
        uint zeros = 0;
        bool rotate = false;
        for (int j = i; j < code.Count && j <= i + 4; j++)
        {
            var op = code[j];
            int word = op.Opcode, kind = word & 0xF0F8;
            bool swap = (word & 0xFFF8) == 0x4840;
            if (op.Length != 2 || !PlainOperand(op) ||
                (j != i && !CanFoldOperands(code[j - 1], op))) break;
            if (!swap && kind is not (0xE098 or 0xE088))
            {
                // A plain register move cannot observe the intermediate CCR
                // or change X. Keep the final flag producer after the move.
                if (j != i && ((word & 0xF1F8) == 0x2048 ||
                    (word & 0xF1F8) == 0x2000 && (word & 7) != reg && (word >> 9 & 7) != reg))
                    continue;
                break;
            }
            if ((word & 7) != reg) break;
            int count = swap ? 16 : ImmediateShiftCount(word);
            bool left = (word & 256) != 0;
            if (!swap && kind == 0xE088)
            {
                uint lost = left ? uint.MaxValue << (32 - count) : (1u << count) - 1;
                zeros |= System.Numerics.BitOperations.RotateRight(lost, angle);
            }
            else rotate = true;
            angle = (angle + (left ? count : -count)) & 31;
            operations++;
            if (!rotate || operations < 2 || (angle is > 8 and < 24 && angle != 16) ||
                !flow.TryGetFacts(op.Offset, out var facts)) continue;
            var live = facts.LiveConditionsAfter;
            if ((live & M68kConditionCodeSet.Carry) != 0 ||
                (zeros != 0 && ((live & M68kConditionCodeSet.Extend) != 0 ||
                    !ProvesBits(code, flow, i, reg, zeros, 0)))) continue;

            bool removeLast = angle == 0 && (live & ~M68kConditionCodeSet.Extend) == 0;
            int saved = 2 * (operations - (removeLast ? 0 : 1));
            if (RisksLoopPadding(op.Offset + 2, saved) ||
                !CanFoldAcrossUnreferencedIlLabels(code[i].Offset, op.Offset + 2)) continue;
            int replacement = angle switch
            {
                0 => 0x4A80,
                16 => 0x4840,
                <= 8 => 0xE198 | (angle & 7) << 9,
                _ => 0xE098 | ((32 - angle) & 7) << 9
            };
            if (!removeLast) _buffer.WriteWord(op.Offset, replacement | reg);
            for (int k = removeLast ? j : j - 1; k >= i; k--)
            {
                var old = code[k];
                if ((old.Opcode & 0xF1F8) is 0x2000 or 0x2048) continue;
                MoveLabelsToOffset(old.Offset, old.Offset + 2, old.Offset + 2);
                _buffer.RemoveBytes(old.Offset, 2);
            }
            return true;
        }
        return false;
    }

    // Trace the one bit observed by ANDI's Z back to the original operand.
    // BTST preserves the other flags and leaves the shifted value uncomputed.
    private bool TryFoldExtractedBit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var shift = code[i];
        var test = code[i + 1];
        int op = shift.Opcode, reg = op & 7, size = op >> 6 & 3;
        int kind = op & 0xF138;
        if (size == 3 || kind is not (0xE000 or 0xE008 or 0xE108 or 0xE018 or 0xE118 or 0xE028) ||
            (test.Opcode & 0xFF3F) != (0x0200 | reg) || (test.Opcode & 0xC0) == 0xC0 ||
            !CanFoldOperands(shift, test) || !flow.TryGetFacts(test.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << reg)) != 0 ||
            facts.LiveConditionsAfter != M68kConditionCodeSet.Zero) return false;
        int width = 1 << (test.Opcode >> 6 & 3);
        uint mask = (width == 4 ? test.ExtensionLong : test.ExtensionWord) & WidthMask(width);
        if (!System.Numerics.BitOperations.IsPow2(mask)) return false;
        int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
        int bits = 8 << size;
        if (bit >= bits) return false;
        bool dynamicCount = kind == 0xE028;
        int index = op >> 9 & 7;
        if (dynamicCount)
        {
            // Register LSR uses six count bits, register BTST uses five.
            if (bits != 32 || bit != 0 || index == reg || !ProvesBits(code, flow, i, index, 32, 0))
                return false;
        }
        else
        {
            int count = ImmediateShiftCount(op);
            bit += (op & 0x100) == 0 ? count : -count;
            if (kind is 0xE018 or 0xE118) bit &= bits - 1;
            else if (kind == 0xE000) bit = Math.Min(bit, bits - 1);
            else if (bit < 0 || bit >= bits) return false;
        }

        int begin = shift.Offset, end = test.Offset + test.Length, source = reg;
        if (i > 0 && (code[i - 1].Opcode & 0xFFF8) == (0x2000 | reg << 9) &&
            CanFoldOperands(code[i - 1], shift))
        {
            begin = code[i - 1].Offset;
            source = code[i - 1].Opcode & 7;
        }
        if (!CanFoldAcrossUnreferencedIlLabels(begin, end) ||
            _assembler.HasRequestedAlignmentInRange(begin + 1, end) ||
            RisksLoopPadding(end, end - begin - (dynamicCount ? 2 : 4))) return false;
        return ReplaceRegisterSequence(begin, end,
            dynamicCount ? [0x0100 | index << 9 | source] : [0x0800 | source, bit], null);
    }

    private bool TryFoldShiftPairs(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var second = code[i + 1];
            int op = first.Opcode, kind = op & 0xF1F8;
            if ((op & 0xF000) == 0xE000 && TryFoldExtractedBit(code, i, flow)) return true;
            if (((op & 0xFFF8) == 0x4840 || kind is 0xE088 or 0xE188 or 0xE098 or 0xE198) &&
                TryComposeRotations(code, i, flow)) return true;
            if (kind is not (0xE080 or 0xE088 or 0xE188 or 0xE098 or 0xE198)) continue;
            if (TryReuseShiftCarry(code, i, flow)) return true;
            if (((op ^ second.Opcode) & 0xF0FF) != 0 || !CanFoldOperands(first, second)) continue;
            bool same = ((op ^ second.Opcode) & 0x100) == 0;
            int count = ImmediateShiftCount(op), next = ImmediateShiftCount(second.Opcode);
            // Logical shifts, ASR and ordinary rotates leave the same last
            // shifted bit in C and the same X as one combined immediate.
            if (same && count + next <= 8)
            {
                _buffer.WriteWord(first.Offset, (op & 0xF1FF) | ((count + next) & 7) << 9);
                MoveLabelsToOffset(second.Offset, second.Offset + 2, first.Offset);
                _buffer.RemoveBytes(second.Offset, 2);
                return true;
            }

            if (kind == 0xE080 || count != next || (same && count != 8) || i + 2 >= code.Count) continue;
            var mask = code[i + 2];
            int reg = op & 7;
            bool rotate = (op & 16) != 0;
            if (mask.Opcode != (0x0280 | reg) || mask.Length != 6 ||
                !CanFoldOperands(second, mask) ||
                !CanFoldAcrossUnreferencedIlLabels(first.Offset, mask.Offset + mask.Length) ||
                !flow.TryGetFacts(mask.Offset, out var facts) ||
                (!rotate && (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0)) continue;

            // Opposite shifts discard one end of the original. Two shifts
            // by eight swap the halves with one half zeroed. Absorb those
            // zeros into ANDI, which supplies NZVC but leaves X alone.
            uint value = mask.ExtensionLong;
            if (!rotate)
            {
                int bits = same ? 16 : count;
                value &= (second.Opcode & 256) != 0 ? uint.MaxValue << bits : uint.MaxValue >> bits;
            }
            _buffer.WriteWord(mask.Offset + 2, (int)(value >> 16));
            _buffer.WriteWord(mask.Offset + 4, (ushort)value);
            if (same) _buffer.WriteWord(first.Offset, 0x4840 | reg);
            MoveLabelsToOffset(second.Offset, mask.Offset + mask.Length, first.Offset);
            _buffer.RemoveBytes(same ? second.Offset : first.Offset, same ? 2 : 4);
            return true;
        }
        return false;
    }
}
