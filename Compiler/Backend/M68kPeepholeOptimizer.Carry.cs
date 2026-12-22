/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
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

    private bool ReplaceRegisterSequence(int begin, int exit, List<int> words, BranchFixup? branch)
    {
        if (words.Count * 2 >= exit - begin) return false;
        if (branch is { } fixup) _buffer.Branches.Remove(fixup);
        MoveLabelsToOffset(begin + 2, exit, begin);
        foreach (int word in words) { _buffer.WriteWord(begin, word); begin += 2; }
        _buffer.RemoveBytes(begin, exit - begin);
        return true;
    }
}
