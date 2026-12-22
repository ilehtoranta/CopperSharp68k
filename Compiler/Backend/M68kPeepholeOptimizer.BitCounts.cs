/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Some allocations shift through a scratch register. The final MOVE
    // clears carry, so keep it whenever a subsequent instruction reads C.
    private bool TryFoldShiftCopies(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        int src = code[i].Opcode & 7, tmp = code[i].Opcode >> 9 & 7;
        int shift = code[i + 1].Opcode;
        var copy = code[i + 2];
        if (src == tmp || (shift & 0xFEF8) != 0xE288 || (shift & 7) != tmp ||
            copy.Opcode != (0x2000 | src << 9 | tmp) ||
            !flow.TryGetFacts(copy.Offset, out var facts) || (facts.LiveDataAfter & (1 << tmp)) != 0 ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Carry) != 0 ||
            !CanFoldRegisterTransfer(code, i, i + 2)) return false;
        int at = code[i].Offset;
        _buffer.WriteWord(at, (shift & ~7) | src);
        MoveLabelsToOffset(at + 2, at + 6, at);
        _buffer.RemoveBytes(at + 2, 4);
        return true;
    }

    // Only the low word needs incrementing when the seed is zero. A -1
    // seed (highest set bit) needs a long increment through zero.
    private bool TryFoldBitCount(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        var b = new RunBody(code, i);
        int c = b.Dest(0), x = b.Src(1), t = b.Dest(3);
        int seed = b[0].Opcode, inc = 0x5280 | c, shift = 0xE288 | x;
        bool zero = (seed & 255) == 0;
        int available = code.Count - i;
        // The 020 layout may pad a branch target for alignment. Rewrite
        // only plain padding, never an annotated synchronization NOP.
        if (b.Match(1, 0x4E71) && available > 7)
        {
            int input = b.Src(2);
            if (input != c && b.Match(2, 0x4A80 | input) && b.Branch(3, 0x6700, 7) &&
                b.Match(4, 0xE288 | input, inc) && b.Branch(6, 0x6000, 2))
                return Rewrite(7, 3, 0, [seed, b[2].Opcode, 0x6702, inc, b[4].Opcode, 0x6602]);
        }
        if (b.Match(1, 0x4A80 | x) && x != c)
        {
            if (b.Branch(2, 0x6700, 6) && b.Match(3, shift, inc) && b.Branch(5, 0x6000, 1))
                return Rewrite(6, 3, 0, [seed, b[1].Opcode, 0x6702, zero ? 0x5240 | c : inc, shift, 0x6602]);
            if (!zero || available <= 8) return false;
            if (b.Branch(2, 0x6700, 8) && b.Branch(7, 0x6000, 1) && RunBody.Distinct(c, x, t))
            {
                // Clear the lowest set bit last so AND supplies the loop condition.
                if (b.Match(3, 0x2000 | t << 9 | x, 0x5380 | t, 0xC080 | x << 9 | t, inc))
                    return Rewrite(8, 3, 1 << t, [seed, b[1].Opcode, 0x6702, b[3].Opcode,
                        b[4].Opcode, 0x5240 | c, b[5].Opcode, 0x6602]);
                if (b.Match(3, 0x7001 | t << 9, 0xC080 | t << 9 | x, 0xD080 | c << 9 | t, shift))
                    return Population(8, t);
            }
            // Keep the original zero return. Enter at the shift and increment
            // only after a clear carry. The final shift consumes the set bit.
            int scanAt = b.Match(5, 0x4E71) ? 6 : 5;
            if (available <= scanAt + 5 || !b.Branch(2, 0x6600, scanAt) ||
                (b[3].Opcode & 0xF100) != 0x7000 || !b.Match(4, 0x4E75)) return false;
            int stop = scanAt + 1, dead = 1 << x;
            if (b.Match(scanAt, 0x0800 | x) && b[scanAt].ExtensionWord == 0)
            {
                if (!b.Match(stop + 1, inc, shift) && !b.Match(stop + 1, shift, inc)) return false;
            }
            else
            {
                t = b.Dest(scanAt);
                if (!RunBody.Distinct(x, c, t) || !b.Match(scanAt, 0x203C | t << 9, 0xC080 | t << 9 | x) ||
                    b[scanAt].ExtensionLong != 0x80000000u) return false;
                dead |= 1 << t;
                shift = 0xD080 | x << 9 | x;
                stop = scanAt + (b.Match(scanAt + 2, 0x4A80 | t) ? 3 : 2);
                if (available <= stop + 4 || !b.Match(stop + 1, inc, shift) &&
                    !b.Match(stop + 1, inc, 0xE388 | x)) return false;
            }
            return b.Branch(stop, 0x6600, stop + 4) && b.Branch(stop + 3, 0x6000, scanAt) &&
                Rewrite(stop + 4, 0, dead, [0x5240 | c, shift, 0x6402], scanAt);
        }
        if (!zero) return false;

        // A fixed 32-trip loop already has a DBRA. Move zero setup outside it.
        int counter = b.Dest(1);
        int head = b.Match(2, 0x4E71) ? 3 : 2;
        if (available > head + 9 && b.Match(1, 0x7000 | counter << 9))
        {
            t = b.Dest(head);
            x = b.Src(head + 4);
            if (RunBody.Distinct(c, counter, t, x) &&
                b.Match(head, 0x7020 | t << 9, 0xB080 | counter << 9 | t) &&
                b.Branch(head + 2, 0x6C00, head + 9) &&
                b.Match(head + 3, 0x7001 | t << 9, 0xC080 | t << 9 | x, 0xD080 | c << 9 | t,
                    0xE288 | x, 0x5280 | counter) && b.Branch(head + 8, 0x6000, head))
                return Rewrite(head + 9, 3, 1 << t | 1 << counter,
                    [seed, 0x701F | counter << 9, 0x7000 | t << 9, 0xE288 | x,
                     0xD140 | c << 9 | t, 0x51C8 | counter, 0], dbra: true);
        }
        t = b.Dest(2);
        x = b.Src(3);
        if (available > 7 && RunBody.Distinct(c, counter, t, x) &&
            b.Match(1, 0x701F | counter << 9, 0x7001 | t << 9, 0xC080 | t << 9 | x,
                0xD080 | c << 9 | t, 0xE288 | x, 0x51C8 | counter) && b[6].TargetOffset == b[2].Offset)
            return Rewrite(7, 3, 1 << t, [seed, b[1].Opcode, 0x7000 | t << 9, 0xE288 | x,
                0xD140 | c << 9 | t, b[6].Opcode, 0], dbra: true);

        x = b.Src(2);
        int next = 3;
        int scratch = b.Dest(2);
        if (RunBody.Distinct(x, c, scratch) && b.Match(2, 0x2000 | scratch << 9 | x,
                0xE288 | scratch, 0x2000 | x << 9 | scratch)) next = 5;
        else if (!b.Match(2, 0xE288 | x)) return false;
        int test = b.Match(next, 0x4E71) ? next + 1 : next;
        if (available <= test + 6 || c == x || !b.Branch(1, 0x6000, test) ||
            !b.Match(test, 0x4A80 | x) || !b.Branch(test + 1, 0x6700, test + 6) ||
            !b.Match(test + 2, 0x0800 | x) || b[test + 2].ExtensionWord != 0 ||
            !b.Branch(test + 3, 0x6700, 2) || !b.Match(test + 4, inc) || !b.Branch(test + 5, 0x6000, 2) ||
            !flow.TryGetFacts(b[test + 6].Offset, out var after)) return false;
        int free = 255 & ~(after.LiveDataBefore | 1 << x | 1 << c);
        if (next == 5) return Population(test + 6, scratch);
        return free != 0 && Population(test + 6, System.Numerics.BitOperations.TrailingZeroCount((uint)free));

        // LSR places each low bit in X. ADDX with zero accumulates it.
        // Executing the body once on zero changes neither input nor count.
        bool Population(int end, int temp) => Rewrite(end, 2, 1 << temp,
            [seed, 0x7000 | temp << 9, 0xE288 | x, 0xD140 | c << 9 | temp, 0x4A80 | x, 0x6602]);

        bool Rewrite(int end, int loop, int dead, int[] words, int start = 0, bool dbra = false)
        {
            bool scan = start != 0;
            int begin = b[0].Offset, at = b[start].Offset, exit = b[end].Offset;
            if (at + 2 * words.Length > exit || !TryGetBranch(b[end - 1].Offset, out var back) ||
                HasNamedEntry(begin, exit) || !HasSingleLoopEntry(begin, exit, back, begin, back.OpcodeOffset) ||
                !flow.TryGetFacts(exit, out var facts) || facts.LiveConditionsBefore != M68kConditionCodeSet.None ||
                (facts.LiveDataBefore & dead) != 0) return false;

            List<BranchFixup> branches = [];
            for (int j = 0; j < end; j++)
            {
                var op = b[j];
                if (!op.IsDecoded || op.Offset + op.Length != b[j + 1].Offset || HasInternalLabel(op) ||
                    HasAddressFixup(op) || (!(scan && j == 4) && _assembler.TryGetInstructionEffects(op.Offset, out _))) return false;
                if (op.TargetOffset.HasValue)
                {
                    if (!TryGetBranch(op.Offset, out var branch)) return false;
                    if (op.Offset >= at) branches.Add(branch);
                }
            }

            string label = back.Target;
            string shiftLabel = label;
            if (scan)
            {
                if (!TryGetBranch(b[2].Offset, out var guard)) return false;
                shiftLabel = guard.Target;
                label += "$carry";
                if (_buffer.Labels.ContainsKey(label)) return false;
            }
            MoveLabelsToOffset(at + 2, exit, at);
            foreach (var branch in branches) _buffer.Branches.Remove(branch);
            if (scan)
            {
                // Both original edges can share the same label.
                _buffer.Labels[shiftLabel] = at + 2;
                _assembler.AddGeneratedBranchLabel(label, at);
                // The old head is now the first shift. Align the repeated
                // increment instead so a padding NOP stays out of the loop.
                _assembler.MoveLoopAlignment(shiftLabel, label);
                _referencedLabelNames.Add(label);
                _unrelocatableLabelNames.Add(label);
            }
            else
            {
                _buffer.Labels[label] = at + 2 * loop;
                if (words[2] == 0x6702) _buffer.Branches.Add(new(at + 4, branches[0].Target));
            }
            _buffer.Branches.Add(new(at + 2 * words.Length - (dbra ? 4 : 2), label, CanRelaxToShort: !dbra));
            foreach (int word in words) { _buffer.WriteWord(at, word); at += 2; }
            if (at < exit) _buffer.RemoveBytes(at, exit - at);
            return true;
        }
    }
}
