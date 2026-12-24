/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryCombineBitUpdate(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 3 < code.Count; i++)
        {
            var test = code[i];
            if ((test.Opcode & 0xF100) == 0x7000 && i + 4 < code.Count &&
                TryToggleAndTest(code, i, flow)) return true;
            if ((test.Opcode & 0xFFF8) != 0x0800 || test.Length != 4 || test.ExtensionWord > 31) continue;
            var branch = code[i + 1];
            int cc = branch.Opcode >> 8;
            if (cc is not (0x66 or 0x67) || !TryGetBranch(branch.Offset, out var fixup)) continue;
            int reg = test.Opcode & 7, bit = test.ExtensionWord;
            var change = code[i + 2];
            // BTST / BNE skip / BSET (or BEQ / BCLR). On the skipped
            // path the bit already has its desired value. Z reports the
            // old bit in either case. Never speculate a memory write.
            int update = (cc == 0x66 ? 0x08C0 : 0x0880) | reg;
            if (branch.TargetOffset == code[i + 3].Offset &&
                change.Opcode == update && change.Length == 4 && change.ExtensionWord == bit &&
                CanReplaceRegisterSequence(code, i, i + 3, flow, fixup, out _))
                return ReplaceRegisterSequence(test.Offset, code[i + 3].Offset, [update, bit], fixup);

            if (i > 0 && i + 7 < code.Count && bit < 7 &&
                TryFoldBitReturn(code, i, flow, reg, bit, cc == 0x67)) return true;
        }
        return false;
    }

    // MOVEQ mask,M / MOVE.L S,D / EOR.L M,D / AND.L M,S / BEQ or BNE.
    // BCHG produces both D and the old bit's zero flag.
    private bool TryToggleAndTest(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        int mask = code[i].Opcode & 255, m = code[i].Opcode >> 9 & 7;
        int copy = code[i + 1].Opcode, src = copy & 7, dst = copy >> 9 & 7;
        var branch = code[i + 4];
        if (mask is 0 or > 127 || (mask & (mask - 1)) != 0 || (copy & 0xF1F8) != 0x2000 ||
            src == dst || src == m || dst == m ||
            code[i + 2].Opcode != (0xB180 | m << 9 | dst) ||
            code[i + 3].Opcode != (0xC080 | src << 9 | m) ||
            branch.Kind != M68kInstructionKind.ConditionalBranch ||
            _assembler.TryGetInstructionEffects(branch.Offset, out _) ||
            (branch.Opcode & 0xFE00) != 0x6600 || !TryGetBranch(branch.Offset, out _) ||
            !flow.TryGetFacts(branch.Offset, out var facts) ||
            (facts.LiveDataAfter & ((1 << m) | (1 << src))) != 0 ||
            (facts.LiveConditionsAfter & ~(M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend)) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(code[i].Offset, branch.Offset) ||
            _assembler.HasReturnAddressInRange(code[i].Offset + 1, branch.Offset)) return false;
        for (int j = i; j < i + 4; j++)
            if (!PlainBitOperand(code[j])) return false;
        return ReplaceRegisterSequence(code[i].Offset, branch.Offset,
            [copy, 0x0840 | dst, System.Numerics.BitOperations.TrailingZeroCount((uint)mask)], null);
    }

    // Two return paths: modify a single bit or apply a quick adjustment
    // when it already has that value. Keep the original result register.
    private bool TryFoldBitReturn(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int bit, bool set)
    {
        int result = code[i - 1].Opcode & 7;
        var branch = code[i + 1];
        var quick = code[i + 2];
        var literal = code[i + 5];
        int mask = set ? 1 << bit : ~(1 << bit);
        if (branch.Kind != M68kInstructionKind.ConditionalBranch || result == temp || code[i - 1].Opcode != (0x2000 | temp << 9 | result) ||
            (quick.Opcode & 0xF0FF) != (0x5080 | temp) ||
            code[i + 3].Opcode != (0x2000 | result << 9 | temp) ||
            code[i + 4].Opcode != 0x4E75 || branch.TargetOffset != literal.Offset ||
            literal.Opcode != (0x7000 | result << 9 | (mask & 255)) ||
            code[i + 6].Opcode != ((set ? 0x8080 : 0xC080) | result << 9 | temp) ||
            code[i + 7].Opcode != 0x4E75 ||
            !DeadAtReturn(i + 4) || !DeadAtReturn(i + 7)) return false;
        for (int j = i - 1; j <= i + 6; j++)
        {
            if (j != i + 4 && j != i + 1 && !PlainBitOperand(code[j])) return false;
            if (j == i - 1) continue;
            var incoming = flow.PredecessorsOf(j);
            if (incoming is not [var prior] || prior != (j == i + 5 ? i + 1 : j - 1) ||
                !HasOnlyLocalEntries(code[j], code, incoming) || HasInternalLabel(code[j]) ||
                HasAddressFixup(code[j]) ||
                (j != i + 4 && _assembler.TryGetInstructionEffects(code[j].Offset, out _))) return false;
        }

        // Delete in descending offset order so the branch fixup and all
        // entry labels continue to refer to the corresponding instructions.
        MoveLabelsToOffset(literal.Offset, literal.Offset + 4, literal.Offset + 4);
        _buffer.RemoveBytes(literal.Offset, 4);
        _buffer.WriteWord(quick.Offset, (quick.Opcode & ~7) | result);
        MoveLabelsToOffset(quick.Offset + 2, quick.Offset + 4, quick.Offset);
        _buffer.RemoveBytes(quick.Offset + 2, 2);
        return ReplaceRegisterSequence(code[i - 1].Offset, branch.Offset,
            [(set ? 0x08C0 : 0x0880) | result, bit], null);

        // Keep the return instructions and their ABI effect annotations.
        bool DeadAtReturn(int index) => code[index].Kind == M68kInstructionKind.Return &&
            flow.TryGetFacts(code[index].Offset, out var facts) &&
            (facts.LiveDataBefore & (1 << temp)) == 0 && facts.LiveConditionsBefore == M68kConditionCodeSet.None;
    }

    private bool PlainBitOperand(M68kEmittedInstruction op) =>
        op.IsDecoded && op.Kind == M68kInstructionKind.Normal && !HasAddressFixup(op) &&
        !HasInternalLabel(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _);
}
