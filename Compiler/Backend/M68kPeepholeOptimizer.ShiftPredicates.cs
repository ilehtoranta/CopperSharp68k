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

    private bool TryFoldShiftPairs(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var second = code[i + 1];
            int op = first.Opcode, kind = op & 0xF1F8;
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
