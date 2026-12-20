/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private static bool IsQ15Shift(int first, int second, int reg) =>
        first == (0xE080 | reg) && second == (0xEE80 | reg); // ASR.L #8 then #7

    private bool TryFoldQ15Result(IReadOnlyList<M68kEmittedInstruction> code, int index, int reg,
        M68kInstructionDataflow flow)
    {
        if (index + 3 >= code.Count ||
            !IsQ15Shift(code[index + 1].Opcode, code[index + 2].Opcode, reg)) return false;
        var use = code[index + 3];
        if (!flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, index, index + 3)) return false;
        // A signed Q15 product can yield +32768. Keep both ASRs if any
        // consumer needs the full 32-bit result or a shifted-out bit.
        if (use.Opcode != (0x48C0 | reg) &&
            !((use.Opcode & 0xF03F) == (0x3000 | reg) && (use.Opcode >> 6 & 7) is 2 or 3 or 4 &&
              (facts.LiveDataAfter & (1 << reg)) == 0)) return false;
        _buffer.WriteWord(code[index + 1].Offset, 0xD080 | reg << 9 | reg);
        _buffer.WriteWord(code[index + 2].Offset, 0x4840 | reg);
        return true;
    }

    private bool TryDropWordMultiplyMasks(M68kInstructionDataflow dataflow)
    {
        var instructions = ExecutableCandidates(dataflow);
        for (int index = 0; index < instructions.Count; index++) {
            var mul = instructions[index];
            if (mul.Length != 2 || (mul.Opcode & 0xF1F8) is not (0xC0C0 or 0xC1C0) ||
                _assembler.TryGetInstructionEffects(mul.Offset, out _)) continue;
            int destination = (mul.Opcode >> 9) & 7;
            if (_cpu == M68kCpuTarget.M68000 && TryFoldQ15Result(instructions, index, destination, dataflow))
                return true;
            if (index == 0) continue;
            var op = instructions[index - 1];
            if (_cpu == M68kCpuTarget.M68000)
            {
                int extended = op.Opcode & 7;
                if (op.Opcode == (0x48C0 | extended) &&
                    (extended == destination || extended == (mul.Opcode & 7) &&
                        dataflow.TryGetFacts(mul.Offset, out var product) &&
                        (product.LiveDataAfter & (1 << extended)) == 0) &&
                    CanFoldRegisterTransfer(instructions, index - 1, index))
                {
                    MoveLabelsToOffset(op.Offset, mul.Offset, mul.Offset);
                    _buffer.RemoveBytes(op.Offset, 2);
                    return true;
                }
            }
            // MUL[SU].W ignores both input upper halves and defines the full destination.
            if (op.Opcode == (0x0280 | destination) && op.Length == 6 &&
                op.ExtensionLong == 0xffff && op.Offset + op.Length == mul.Offset &&
                !_assembler.TryGetInstructionEffects(op.Offset, out _) &&
                CanFoldAcrossUnreferencedIlLabels(op.Offset, mul.Offset + mul.Length, true)) {
                RelocateLabels(op.Offset, mul.Offset);
                _buffer.RemoveBytes(op.Offset, op.Length);
                return true;
            }
            int source = mul.Opcode & 7;
            if (index < 2 || op.Opcode != (0x4840 | source) || op.Length != 2 ||
                op.Offset + 2 != mul.Offset || !dataflow.TryGetFacts(mul.Offset, out var facts) ||
                source != destination && (facts.LiveDataAfter & (1 << source)) != 0) continue;
            var clear = instructions[index - 2];
            if (clear.Opcode != (0x4240 | source) || clear.Length != 2 || clear.Offset + 2 != op.Offset ||
                _assembler.TryGetInstructionEffects(clear.Offset, out _) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !CanFoldAcrossUnreferencedIlLabels(clear.Offset, mul.Offset + mul.Length, true)) continue;
            // SWAP moves the discarded low half to the unobserved upper half.
            RelocateLabels(clear.Offset, op.Offset);
            _buffer.RemoveBytes(clear.Offset, 2);
            return true;
        }
        return false;
    }
}
