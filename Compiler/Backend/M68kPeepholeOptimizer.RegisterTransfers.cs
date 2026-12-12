/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldM68000RegisterTransfers(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            if (first.Length != 2) continue;
            if ((first.Opcode & 0xFFF8) == 0x48C0)
            {
                if (TryFoldSignedAddressOperand(code, i, dataflow)) return true;
                continue;
            }

            // Commute the operands to update the eventual destination in place.
            // EOR encodes its destination in the low field, unlike ADD/AND/OR.
            int operation = first.Opcode & 0xF1F8;
            if (operation is not (0xB180 or 0xD080 or 0xC080 or 0x8080)) continue;
            int low = first.Opcode & 7, high = first.Opcode >> 9 & 7;
            if (low == high) continue;
            int temp = operation == 0xB180 ? low : high;
            int destination = operation == 0xB180 ? high : low;
            var next = code[i + 1];
            bool quick = (next.Opcode & 0xF0FF) == (0x5080 | temp);
            int last = i + (quick ? 2 : 1);
            if (last >= code.Count) continue;
            var copy = code[last];
            if (copy.Opcode != (0x2000 | destination << 9 | temp) ||
                !dataflow.TryGetFacts(copy.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0 ||
                // MOVE.L preserves X and repeats N/Z, but clears C/V.
                ((quick || operation == 0xD080) &&
                 (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0) ||
                !CanFoldRegisterTransfer(code, i, last)) continue;

            _buffer.WriteWord(first.Offset, operation | low << 9 | high);
            if (quick) _buffer.WriteWord(next.Offset, (next.Opcode & ~7) | destination);
            MoveLabelsToOffset(copy.Offset, copy.Offset + 2, quick ? next.Offset : first.Offset);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        return false;
    }

    private bool TryFoldSignedAddressOperand(IReadOnlyList<M68kEmittedInstruction> code,
        int index, M68kInstructionDataflow dataflow)
    {
        // MOVEA.W, ADDA.W and SUBA.W sign-extend the source to 32 bits.
        // They preserve CCR, while the original EXT.L sets NZVC.
        int temp = code[index].Opcode & 7;
        var use = code[index + 1];
        int operation = (use.Opcode & 0xF1F8) switch
        {
            0x2040 => 0x3040,
            0xD1C0 => 0xD0C0,
            0x91C0 => 0x90C0,
            _ => 0
        };
        int destination = use.Opcode >> 9 & 7;
        if (operation == 0 || (use.Opcode & 7) != temp || destination == 7 ||
            !dataflow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, index, index + 1)) return false;

        int source = temp, start = code[index].Offset;
        if (index > 0)
        {
            // Also consume a preceding MOVE.W when its single memory access
            // can be retained, including the original word postincrement.
            var load = code[index - 1];
            int mode = load.Opcode >> 3 & 7, reg = load.Opcode & 7;
            if ((load.Opcode & 0xFFC0) == (0x3000 | temp << 9) &&
                (mode == 0 || reg != 7 && (mode is 2 or 5 || mode == 3 && reg != destination)) &&
                load.Length == (mode == 5 ? 4 : 2) &&
                CanFoldRegisterTransfer(code, index - 1, index + 1))
            {
                start = load.Offset;
                source = load.Opcode & 0x3F;
            }
        }
        // The displacement, if any, is already in its final location.
        _buffer.WriteWord(start, operation | destination << 9 | source);
        int keep = start + ((source >> 3) == 5 ? 4 : 2);
        MoveLabelsToOffset(keep, use.Offset + 2, start);
        _buffer.RemoveBytes(keep, use.Offset + 2 - keep);
        return true;
    }

    private bool CanFoldRegisterTransfer(IReadOnlyList<M68kEmittedInstruction> code, int first, int last)
    {
        int start = code[first].Offset, end = code[last].Offset + 2;
        for (int i = first; i <= last; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal ||
                op.Offset + op.Length != (i == last ? end : code[i + 1].Offset) ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        return !_assembler.HasReturnAddressInRange(start + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(start, end);
    }
}
