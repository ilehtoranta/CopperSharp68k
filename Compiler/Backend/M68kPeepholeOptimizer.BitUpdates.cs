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
        for (int i = 0; i + 1 < code.Count; i++)
        {
            if (TryFoldDynamicBit(code, i, flow)) return true;
            if (i + 3 >= code.Count) continue;
            var test = code[i];
            if (((test.Opcode & 0xF100) == 0x7000 || (test.Opcode & 0xF1F8) == 0x2000) && i + 4 < code.Count &&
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

            if (i > 0 && i + 7 < code.Count &&
                TryFoldBitReturn(code, i, flow, reg, bit, cc == 0x67)) return true;
        }
        return false;
    }

    private bool TryFoldDynamicBit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var next = code[i + 1];
        // Dynamic register bit operations already use the low five index
        // bits. They set Z from the original bit and preserve X, N, V and C.
        if ((next.Opcode & 0xF138) == 0x0100 && next.Length == 2)
        {
            int index = next.Opcode >> 9 & 7;
            bool repeated = first.Opcode == (next.Opcode & ~0xC0) && first.Length == 2;
            if (!repeated)
            {
                if ((first.Opcode & 0xFF3F) != (0x0200 | index) || (first.Opcode & 0xC0) == 0xC0 ||
                    (next.Opcode & 7) == index || (first.Length == 6 ? first.ExtensionLong : first.ExtensionWord) != 31 ||
                    !flow.TryGetFacts(next.Offset, out var facts) || (facts.LiveDataAfter & (1 << index)) != 0 ||
                    (facts.LiveConditionsAfter & ~(M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend)) != 0)
                    return false;
            }
            if (!CanFoldOperands(first, next) || RisksLoopPadding(next.Offset, first.Length)) return false;
            MoveLabelsToOffset(first.Offset, next.Offset, next.Offset);
            _buffer.RemoveBytes(first.Offset, first.Length);
            return true;
        }

        // BTST Dn,Dm / BNE skip / BSET Dn,Dm, or BEQ with BCLR.
        // On the skipped path the update is an identity with identical Z.
        if (i + 3 >= code.Count || (first.Opcode & 0xF1F8) != 0x0100 || first.Length != 2 ||
            (next.Opcode & 0xFE00) != 0x6600 || next.Kind != M68kInstructionKind.ConditionalBranch ||
            !next.IsDecoded || !TryGetBranch(next.Offset, out var branch) || HasInternalLabel(next) ||
            _assembler.TryGetInstructionEffects(next.Offset, out _)) return false;
        var change = code[i + 2];
        int update = first.Opcode | ((next.Opcode & 256) == 0 ? 0xC0 : 0x80);
        int end = code[i + 3].Offset;
        if (change.Opcode != update || change.Length != 2 || !PlainOperand(first) || !PlainOperand(change) ||
            next.TargetOffset != end || first.Offset + 2 != next.Offset ||
            next.Offset + next.Length != change.Offset || change.Offset + 2 != end ||
            !CanFoldAcrossUnreferencedIlLabels(first.Offset, end) ||
            _assembler.HasReturnAddressInRange(first.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(first.Offset + 1, end) ||
            RisksLoopPadding(end, next.Length + 2)) return false;
        return ReplaceRegisterSequence(first.Offset, end, [update], branch);
    }

    // MOVEQ mask,M / MOVE.L S,D / EOR.L M,D / AND.L M,S / BEQ or BNE.
    // BCHG produces both D and the old bit's zero flag.
    private bool TryToggleAndTest(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        bool copiedFirst = (code[i].Opcode & 0xF1F8) == 0x2000;
        int literal = code[copiedFirst ? i + 1 : i].Opcode;
        int mask = literal & 255, m = literal >> 9 & 7;
        int copy = code[copiedFirst ? i : i + 1].Opcode, src = copy & 7, dst = copy >> 9 & 7;
        var branch = code[i + 4];
        bool inPlace = code[i + 2].Opcode == (0xB180 | m << 9 | src);
        int result = inPlace ? src : dst, scratch = inPlace ? dst : src;
        if ((literal & 0xF100) != 0x7000 || mask is 0 or > 127 ||
            (mask & (mask - 1)) != 0 || (copy & 0xF1F8) != 0x2000 ||
            src == dst || src == m || dst == m ||
            code[i + 2].Opcode != (0xB180 | m << 9 | result) ||
            code[i + 3].Opcode != (0xC080 | scratch << 9 | m) &&
            code[i + 3].Opcode != (0xC080 | m << 9 | scratch) ||
            branch.Kind != M68kInstructionKind.ConditionalBranch ||
            _assembler.TryGetInstructionEffects(branch.Offset, out _) ||
            (branch.Opcode & 0xFE00) != 0x6600 || !TryGetBranch(branch.Offset, out _) ||
            !flow.TryGetFacts(branch.Offset, out var facts) ||
            (facts.LiveDataAfter & ((1 << m) | (1 << scratch))) != 0 ||
            (facts.LiveConditionsAfter & ~(M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend)) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(code[i].Offset, branch.Offset) ||
            _assembler.HasReturnAddressInRange(code[i].Offset + 1, branch.Offset)) return false;
        for (int j = i; j < i + 4; j++)
            if (!PlainOperand(code[j])) return false;
        int bit = System.Numerics.BitOperations.TrailingZeroCount((uint)mask);
        if (RisksLoopPadding(branch.Offset, inPlace ? 4 : 2)) return false;
        return ReplaceRegisterSequence(code[i].Offset, branch.Offset,
            inPlace ? [0x0840 | src, bit] : [copy, 0x0840 | dst, bit], null);
    }

    // Two return paths: modify a single bit or apply a quick adjustment
    // when it already has that value. Keep the original result register.
    private bool TryFoldBitReturn(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int bit, bool set)
    {
        var input = code[i - 1];
        int result = code[i + 3].Opcode >> 9 & 7;
        bool load = (input.Opcode & 0xF1C0) == 0x2000 && (input.Opcode & 63) is >= 16 and <= 57;
        var branch = code[i + 1];
        var quick = code[i + 2];
        var literal = code[i + 5];
        int mask = set ? 1 << bit : ~(1 << bit);
        bool combine = bit < 7 && (literal.Opcode & 255) == (mask & 255);
        if (branch.Kind != M68kInstructionKind.ConditionalBranch || result == temp ||
            _assembler.HasReturnAddressInRange(input.Offset + 1, code[i + 7].Offset) ||
            _assembler.HasRequestedAlignmentInRange(input.Offset + 1, code[i + 7].Offset) ||
            (input.Opcode >> 9 & 7) != temp || !load && input.Opcode != (0x2000 | temp << 9 | result) ||
            RisksLoopPadding(code[i + 7].Offset, (load ? 2 : 4) + (combine ? 4 : 0)) ||
            (quick.Opcode & 0xF0FF) != (0x5080 | temp) ||
            code[i + 3].Opcode != (0x2000 | result << 9 | temp) ||
            code[i + 4].Opcode != 0x4E75 || branch.TargetOffset != literal.Offset ||
            (literal.Opcode & 0xFF00) != (0x7000 | result << 9) ||
            code[i + 6].Opcode != ((set ? 0x8080 : 0xC080) | result << 9 | temp) ||
            code[i + 7].Opcode != 0x4E75 ||
            !DeadAtReturn(i + 4) || !DeadAtReturn(i + 7)) return false;
        for (int j = i - 1; j <= i + 6; j++)
        {
            if (code[j].Offset + code[j].Length != code[j + 1].Offset ||
                j != i + 4 && j != i + 1 && !PlainOperand(code[j])) return false;
            if (j == i - 1) continue;
            var incoming = flow.PredecessorsOf(j);
            if (incoming is not [var prior] || prior != (j == i + 5 ? i + 1 : j - 1) ||
                !HasOnlyLocalEntries(code[j], code, incoming) || HasInternalLabel(code[j]) ||
                HasAddressFixup(code[j]) ||
                (j != i + 4 && _assembler.TryGetInstructionEffects(code[j].Offset, out _))) return false;
        }

        // Delete in descending offset order so the branch fixup and all
        // entry labels continue to refer to the corresponding instructions.
        if (combine)
        {
            MoveLabelsToOffset(literal.Offset, literal.Offset + 4, literal.Offset + 4);
            _buffer.RemoveBytes(literal.Offset, 4);
        }
        else
        {
            // A different mask still allows both paths to use the
            // result register. Leave the tested bit unchanged.
            _buffer.WriteWord(literal.Offset, (literal.Opcode & 0xF1FF) | temp << 9);
            _buffer.WriteWord(literal.Offset + 2, (set ? 0x8080 : 0xC080) | result << 9 | temp);
        }
        _buffer.WriteWord(quick.Offset, (quick.Opcode & ~7) | result);
        MoveLabelsToOffset(quick.Offset + 2, quick.Offset + 4, quick.Offset);
        _buffer.RemoveBytes(quick.Offset + 2, 2);
        int update = (!combine ? 0x0800 : set ? 0x08C0 : 0x0880) | result;
        if (!load) return ReplaceRegisterSequence(input.Offset, branch.Offset, [update, bit], null);
        // Keep the original read, including its access width and any
        // address update, and direct it into the return register.
        _buffer.WriteWord(input.Offset, (input.Opcode & 0xF1FF) | result << 9);
        _buffer.WriteWord(code[i].Offset, update);
        return true;

        // Keep the return instructions and their ABI effect annotations.
        bool DeadAtReturn(int index) => code[index].Kind == M68kInstructionKind.Return &&
            flow.TryGetFacts(code[index].Offset, out var facts) &&
            (facts.LiveDataBefore & (1 << temp)) == 0 && facts.LiveConditionsBefore == M68kConditionCodeSet.None;
    }
}
