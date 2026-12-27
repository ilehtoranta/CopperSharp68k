/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // ADD and SUB write the same bit to C and X. MOVEQ preserves
    // X, so adding zero to itself with extend builds an unsigned 0/1
    // without setting a register to $FF and normalizing it afterwards.
    private bool TryReturnCarry(IReadOnlyList<M68kEmittedInstruction> code, int i, int flag, int result,
        M68kInstructionDataflow flow)
    {
        var op = code[i - 1];
        var set = code[i];
        var last = code[i + 2];
        int word = op.Opcode, end = last.Offset + last.Length;
        if ((word & 0xF1C0) is not (0xD080 or 0x9080) && (word & 0xF0F8) != 0x5080 &&
                (word & 0xFFF8) is not (0x0680 or 0x0480) ||
            !CanFoldOperands(op, set) || !CanFoldOperands(set, code[i + 1]) ||
            !CanFoldOperands(code[i + 1], last) ||
            !flow.TryGetFacts(last.Offset, out var output) || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            flag != result && (output.LiveDataAfter & (1 << flag)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end)) return false;

        // A borrow test may have saved the minuend for a comparison
        // which has already folded. Drop the copy if both values die.
        int dst = word >> 9 & 7, source = i >= 2 ? code[i - 2].Opcode & 7 : 0;
        bool copy = i >= 2 && (word & 0xF1F8) is 0xD080 or 0x9080 && (word & 7) != dst &&
            code[i - 2].Opcode == (0x2000 | dst << 9 | source) && CanFoldOperands(code[i - 2], op) &&
            (output.LiveDataAfter & ((1 << dst) | (1 << source)) & ~(1 << result)) == 0 &&
            !_assembler.HasRequestedAlignmentInRange(code[i - 2].Offset + 1, op.Offset + 1);
        if (RisksLoopPadding(end, copy ? 4 : 2)) return false;
        _buffer.WriteWord(set.Offset, 0x7000 | result << 9);
        _buffer.WriteWord(set.Offset + 2, 0xD100 | result << 9 | result); // ADDX.B Dr,Dr
        MoveLabelsToOffset(set.Offset + 2, end, set.Offset);
        _buffer.RemoveBytes(set.Offset + 4, end - set.Offset - 4);
        if (copy)
        {
            _buffer.WriteWord(op.Offset, (word & 0xF1FF) | source << 9);
            _buffer.RemoveBytes(code[i - 2].Offset, 2);
        }
        return true;
    }

    // ADD sets C iff the sum is below the unchanged addend. SUB sets
    // C iff the difference is above the original unsigned minuend.
    private bool TryReuseCarry(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        int arithmetic = code[i].Opcode, result = arithmetic >> 9 & 7, rhs = arithmetic & 7;
        bool borrow = (arithmetic & 0xF000) == 0x9000;
        var compare = code[i + 1];
        var use = code[i + 2];
        int operand = compare.Opcode & 7;
        if (result == rhs || result == operand || compare.Opcode != (0xB080 | result << 9 | operand)) return false;
        if (borrow)
        {
            if (i == 0 || code[i - 1].Opcode != (0x2000 | result << 9 | operand)) return false;
        }
        else if (operand != rhs) return false;

        bool branch = use.Kind == M68kInstructionKind.ConditionalBranch;
        if (branch ? (use.Opcode & 0xF000) != 0x6000 || !TryGetBranch(use.Offset, out _)
                   : (use.Opcode & 0xF0F8) != 0x50C0) return false;
        int condition = use.Opcode >> 8 & 15;
        if ((condition & 14) != (borrow ? 2 : 4) || !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int start = borrow ? i - 1 : i;
        for (int j = start; j <= i + 2; j++)
        {
            var op = code[j];
            if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                (j < i + 2 && (op.Kind != M68kInstructionKind.Normal || op.Length != 2))) return false;
            if (j == start) continue;
            var incoming = flow.PredecessorsOf(j);
            if (incoming is not [var prior] || prior != j - 1 || !HasOnlyLocalEntries(op, code, incoming))
                return false;
        }

        // HI/LS become CS/CC. CMP leaves X unchanged.
        if (borrow) _buffer.WriteWord(use.Offset, use.Opcode ^ 0x0700);
        MoveLabelsToOffset(compare.Offset, use.Offset, use.Offset);
        _buffer.RemoveBytes(compare.Offset, 2);
        return true;
    }

    // A + B wraps iff the result is below B. For subtraction the compare
    // must use the original minuend, preserved by a copy before SUB.
    private bool TryFoldCarry(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        int op = code[i].Opcode, low = op >> 9 & 7, rhs = op & 7;
        bool sub = (op & 0xF000) == 0x9000;
        int start = sub ? i - 1 : i;
        if (start < 0 || low == rhs) return false;
        int left = sub ? code[start].Opcode & 7 : low;
        if (sub && (left == low || code[start].Opcode != (0x2000 | low << 9 | left))) return false;
        int compare = 0xB080 | left << 9 | rhs;
        bool pair = code[i + 1].Opcode != compare;
        int end = i + (pair ? 8 : 4);
        if (end >= code.Count) return false;
        int high, extra = -1, temp = -1;
        BranchFixup? branch = null;
        if (pair)
        {
            // high +/- extra, CMP, SCS, EXT.W, EXT.L, NEG.L, high +/- carry
            int upper = code[i + 1].Opcode;
            extra = upper & 7;
            bool address = (upper & 0x100) != 0;
            high = (upper >> 9 & 7) + (address ? 8 : 0);
            temp = code[i + 3].Opcode & 7;
            int arithmetic = (sub ? 0x9000 : 0xD000) | (address ? 0x1C0 : 0x80) | (high & 7) << 9;
            if (upper != (arithmetic | extra) || high == rhs || high == left || high == temp ||
                low == temp || code[i + 2].Opcode != compare || code[i + 3].Opcode != (0x55C0 | temp) ||
                code[i + 4].Opcode != (0x4880 | temp) || code[i + 5].Opcode != (0x48C0 | temp) ||
                code[i + 6].Opcode != (0x4480 | temp) || code[i + 7].Opcode != (arithmetic | temp)) return false;
        }
        else
        {
            high = code[i + 3].Opcode & 15;
            if ((code[i + 2].Opcode & 0xFF00) != 0x6400 || code[i + 2].TargetOffset != code[end].Offset ||
                code[i + 3].Opcode != ((sub ? 0x5380 : 0x5280) | high) ||
                !TryGetBranch(code[i + 2].Offset, out var skip)) return false;
            branch = skip;
        }
        if (high == 15 || high == low || !CanReplaceRegisterSequence(code, start, end, flow, branch, out int live) ||
            pair && (live & (1 << temp)) != 0) return false;
        int free = 255 & ~(live | (1 << low) | (1 << high));
        List<int> words = [];
        if (sub) words.Add(code[start].Opcode);
        words.Add(op);
        if (!pair)
        {
            // SUBX with identical operands produces -X. Subtract the
            // mask to increment the upper limb, or add it to decrement.
            if (free == 0) return false;
            int mask = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
            words.Add(0x9180 | mask << 9 | mask);
            words.Add((sub ? 0xD000 : 0x9000) | (high >= 8 ? 0x1C0 : 0x80) | (high & 7) << 9 | mask);
        }
        else
        {
            // MOVE.L preserves X, so a high limb allocated in An can
            // travel through a dead data register without losing carry.
            int dest = high;
            if (high >= 8)
            {
                free &= ~(1 << extra);
                if (free == 0) return false;
                dest = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
                words.Add(0x2000 | dest << 9 | high);
            }
            words.Add((sub ? 0x9180 : 0xD180) | dest << 9 | extra);
            if (high >= 8) words.Add(0x2040 | (high & 7) << 9 | dest);
        }
        return ReplaceRegisterSequence(code[start].Offset, code[end].Offset, words, branch);
    }

    private bool CanReplaceRegisterSequence(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, M68kInstructionDataflow flow, BranchFixup? branch, out int live)
    {
        live = 0;
        int begin = code[start].Offset, exit = code[end].Offset;
        if (!flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            _assembler.HasReturnAddressInRange(begin + 1, exit) ||
            !CanFoldAcrossUnreferencedIlLabels(begin, exit, true) || HasNamedEntry(begin, exit)) return false;
        live = after.LiveDataBefore;
        for (int j = start; j < end; j++)
        {
            var op = code[j];
            if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                op.Kind != M68kInstructionKind.Normal && op.Offset != branch?.OpcodeOffset) return false;
        }
        return true;
    }

    private bool ReplaceRegisterSequence(int begin, int exit, List<int> words, BranchFixup? branch,
        bool allowEqualSize = false)
    {
        int saved = exit - begin - words.Count * 2;
        if (saved < 0 || saved == 0 && !allowEqualSize) return false;
        if (branch is { } fixup) _buffer.Branches.Remove(fixup);
        MoveLabelsToOffset(begin + 2, exit, begin);
        foreach (int word in words) { _buffer.WriteWord(begin, word); begin += 2; }
        if (saved != 0) _buffer.RemoveBytes(begin, saved);
        return true;
    }
}
