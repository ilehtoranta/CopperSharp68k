/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Constant indexing can still have two separate fixed-register inputs
    // after allocation. Encode their product in the actual memory operand.
    private bool TryFoldScaledFieldOffset(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 5 < code.Count; i++)
        {
            var left = code[i];
            var right = code[i + 1];
            var product = code[i + 2];
            if ((left.Opcode & 0xF180) != 0x7000 || (right.Opcode & 0xF180) != 0x7000 ||
                (product.Opcode & 0xF1F8) is not (0xC0C0 or 0xC1C0)) continue;
            int factors = (1 << (left.Opcode >> 9 & 7)) | (1 << (right.Opcode >> 9 & 7));
            int result = product.Opcode >> 9 & 7;
            if (result == (product.Opcode & 7) ||
                factors != ((1 << result) | (1 << (product.Opcode & 7)))) continue;

            var copy = code[i + 3];
            var add = code[i + 4];
            var read = code[i + 5];
            int address = copy.Opcode >> 9 & 7;
            if ((copy.Opcode & 0xF1F8) != 0x2040 || address == 7 ||
                (factors & (1 << (copy.Opcode & 7))) != 0 ||
                add.Opcode != (0xD1C0 | address << 9 | result) ||
                (read.Opcode & 0x3F) != (0x10 | address) ||
                (read.Opcode & 0xF1C0) is not (0x1000 or 0x3000 or 0x2000 or 0xD080 or 0x9080 or 0x8080 or 0xC080) ||
                !dataflow.TryGetFacts(read.Offset, out var facts) ||
                (facts.LiveAddressAfter & (1 << address)) != 0 ||
                (facts.LiveDataBefore & factors) != 0 ||
                (facts.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) != 0 ||
                !CanFoldRegisterTransfer(code, i, i + 5)) continue;
            // Both factors are nonnegative MOVEQ literals, so the largest
            // possible offset is 127 * 127 and fits d16.
            int displacement = (left.Opcode & 127) * (right.Opcode & 127);
            int keep = displacement == 0 ? 4 : 6;
            _buffer.WriteWord(left.Offset, copy.Opcode);
            _buffer.WriteWord(left.Offset + 2, (read.Opcode & ~0x38) | (displacement == 0 ? 0x10 : 0x28));
            if (displacement != 0) _buffer.WriteWord(left.Offset + 4, displacement);
            MoveLabelsToOffset(left.Offset + 2, read.Offset + 2, left.Offset);
            _buffer.RemoveBytes(left.Offset + keep, read.Offset + 2 - left.Offset - keep);
            return true;
        }
        return false;
    }

    private readonly record struct InvariantAddress(int RepeatAt, List<M68kEmittedInstruction>? Duplicates);

    // Called only for a single-entry counted loop with validated metadata.
    // MOVEA from a register and LEA have no memory access or CCR effects.
    private static InvariantAddress? PlanInvariantAddress(IReadOnlyList<M68kEmittedInstruction> code,
        int body, int latch, M68kInstructionDataflow dataflow)
    {
        var setup = code[body];
        if (body + 1 >= latch || (setup.Opcode & 0xF1F8) is not (0x2040 or 0x2048 or 0x41E8) ||
            !dataflow.TryGetFacts(setup.Offset, out var first)) return null;
        var inputs = first.Effects;
        if ((inputs.UsesAddress & inputs.DefinesAddress) != 0) return null;
        List<M68kEmittedInstruction>? duplicates = null;
        for (int i = body + 1; i < latch; i++)
        {
            var op = code[i];
            if (op.Kind != M68kInstructionKind.Normal || !dataflow.TryGetFacts(op.Offset, out var facts)) return null;
            if (op.Opcode == setup.Opcode && op.Length == setup.Length && op.ExtensionWord == setup.ExtensionWord)
            {
                (duplicates ??= []).Add(op);
                continue;
            }
            if ((facts.Effects.DefinesData & inputs.UsesData) != 0 ||
                (facts.Effects.DefinesAddress & (inputs.UsesAddress | inputs.DefinesAddress)) != 0) return null;
        }
        return new(setup.Offset + setup.Length, duplicates);
    }
}
