/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Only the low word needs incrementing when the seed is zero. A -1
    // seed (highest set bit) needs a long increment through zero.
    private bool TryFoldBitCount(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        var b = new RunBody(code, i);
        int c = b.Dest(0), x = b.Src(1), t = b.Dest(3);
        int seed = b[0].Opcode, inc = 0x5280 | c, shift = 0xE288 | x;
        bool zero = (seed & 255) == 0;
        int available = code.Count - i;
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
            if (available <= 10 || !b.Branch(2, 0x6600, 5) ||
                (b[3].Opcode & 0xF100) != 0x7000 || !b.Match(4, 0x4E75)) return false;
            int stop = 6, dead = 1 << x;
            if (b.Match(5, 0x0800 | x) && _buffer.ReadWord(b[5].Offset + 2) == 0)
            {
                if (!b.Match(7, inc, shift) && !b.Match(7, shift, inc)) return false;
            }
            else
            {
                t = b.Dest(5);
                if (!RunBody.Distinct(x, c, t) || !b.Match(5, 0x203C | t << 9, 0xC080 | t << 9 | x) ||
                    _buffer.ReadLong(b[5].Offset + 2) != 0x80000000u) return false;
                dead |= 1 << t;
                shift = 0xD080 | x << 9 | x;
                stop = b.Match(7, 0x4A80 | t) ? 8 : 7;
                if (available <= stop + 4 || !b.Match(stop + 1, inc, shift)) return false;
            }
            return b.Branch(stop, 0x6600, stop + 4) && b.Branch(stop + 3, 0x6000, 5) &&
                Rewrite(stop + 4, 0, dead, [0x5240 | c, shift, 0x6402], scan: true);
        }
        if (!zero) return false;

        // A fixed 32-trip loop already has a DBRA. Move zero setup outside it.
        int counter = b.Dest(1);
        t = b.Dest(2);
        x = b.Src(3);
        if (available > 7 && RunBody.Distinct(c, counter, t, x) &&
            b.Match(1, 0x701F | counter << 9, 0x7001 | t << 9, 0xC080 | t << 9 | x,
                0xD080 | c << 9 | t, 0xE288 | x, 0x51C8 | counter) && b[6].TargetOffset == b[2].Offset)
            return Rewrite(7, 3, 1 << t, [seed, b[1].Opcode, 0x7000 | t << 9, 0xE288 | x,
                0xD140 | c << 9 | t, b[6].Opcode, 0], dbra: true);

        x = b.Src(2);
        if (available <= 9 || c == x || !b.Branch(1, 0x6000, 3) ||
            !b.Match(2, 0xE288 | x, 0x4A80 | x) || !b.Branch(4, 0x6700, 9) ||
            !b.Match(5, 0x0800 | x) || _buffer.ReadWord(b[5].Offset + 2) != 0 ||
            !b.Branch(6, 0x6700, 2) || !b.Match(7, inc) || !b.Branch(8, 0x6000, 2) ||
            !flow.TryGetFacts(b[9].Offset, out var after)) return false;
        int free = 255 & ~(after.LiveDataBefore | 1 << x | 1 << c);
        return free != 0 && Population(9, System.Numerics.BitOperations.TrailingZeroCount((uint)free));

        // LSR places each low bit in X. ADDX with zero accumulates it.
        // Executing the body once on zero changes neither input nor count.
        bool Population(int end, int temp) => Rewrite(end, 2, 1 << temp,
            [seed, 0x7000 | temp << 9, 0xE288 | x, 0xD140 | c << 9 | temp, 0x4A80 | x, 0x6602]);

        bool Rewrite(int end, int loop, int dead, int[] words, bool scan = false, bool dbra = false)
        {
            int begin = b[0].Offset, at = scan ? b[5].Offset : begin, exit = b[end].Offset;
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
