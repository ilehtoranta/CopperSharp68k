/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // x >= lo && x < hi is equivalent to unsigned(x - lo) < hi - lo.
    // The same comparison handles inclusive limits and the inverted branch.
    private bool TryFuseRangePredicates(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 1; i + 3 < code.Count; i++)
        {
            var lowBranch = code[i];
            bool unsigned = (lowBranch.Opcode & 0xFF00) == 0x6500;
            if ((!unsigned && (lowBranch.Opcode & 0xFF00) != 0x6D00) ||
                lowBranch.TargetOffset is not int fail ||
                !TryGetBranch(lowBranch.Offset, out var remove)) continue;
            int first = i - 1, low = 0, temp = -1;
            var lower = code[first];
            int value = lower.Opcode & 7;
            if ((lower.Opcode & 0xF1F8) == 0xB080 && first > 0 &&
                (code[first - 1].Opcode & 0xFF80) == (0x7000 | value << 9))
            {
                temp = value;
                value = lower.Opcode >> 9 & 7;
                low = code[--first].Opcode & 127;
            }
            else if ((lower.Opcode & 0xFFF8) == 0x0C80 && lower.ExtensionLong <= 127)
                low = (int)lower.ExtensionLong;
            else if (!unsigned && (lower.Opcode & 0xFFF8) == 0x4A80)
            {
                if (first > 0 && (code[first - 1].Opcode & 0xF1FF) == 0x7000)
                    temp = code[--first].Opcode >> 9 & 7;
            }
            else continue;
            if (value == temp) continue;

            int last = i + 2, bound = -1, upperTemp = -1;
            uint high;
            var upper = code[i + 1];
            if (upper.Opcode == (0x0C80 | value) && (unsigned || upper.ExtensionLong <= int.MaxValue))
                high = upper.ExtensionLong;
            else if ((upper.Opcode & 0xFFF8) == (0xB080 | value << 9))
            {
                bound = upper.Opcode & 7;
                if (low != 0 || bound == value || bound == temp ||
                    !HasUnsignedWordBound(code, first, bound, flow)) continue;
                high = 0;
            }
            else
            {
                upperTemp = upper.Opcode >> 9 & 7;
                if (i + 4 >= code.Count || value == upperTemp ||
                    code[i + 2].Opcode != (0xB080 | value << 9 | upperTemp)) continue;
                if ((upper.Opcode & 0xF180) == 0x7000) high = (uint)upper.Opcode & 127;
                else if (unsigned && upper.Opcode == (0x203C | upperTemp << 9) && upper.Length == 6)
                    high = upper.ExtensionLong;
                else if (upper.Opcode == (0x303C | upperTemp << 9) && temp == upperTemp)
                    high = upper.ExtensionWord; // MOVEQ cleared the high half.
                else continue;
                last++;
            }
            if (high < (uint)low) continue;
            var branch = code[last];
            int end = code[last + 1].Offset, begin = code[first].Offset;
            if (branch.TargetOffset is not int taken || taken < end || !TryGetBranch(branch.Offset, out _) ||
                !flow.TryGetFacts(end, out var next) || !flow.TryGetFacts(taken, out var target) ||
                (next.LiveConditionsBefore | target.LiveConditionsBefore) != M68kConditionCodeSet.None) continue;
            // Both bounds must use the same ordering. After subtracting
            // the lower bound the remaining comparison is always unsigned.
            int condition = (unsigned, branch.Opcode >> 8 & 15) switch
            {
                (false, 13) or (true, 5) when fail == end => 5,
                (false, 15) or (true, 3) when fail == end => 3,
                (false, 12) or (true, 4) when fail == taken => 4,
                (false, 14) or (true, 2) when fail == taken => 2,
                _ => -1
            };
            int changed = (temp < 0 ? 0 : 1 << temp) | (upperTemp < 0 ? 0 : 1 << upperTemp) |
                (low == 0 ? 0 : 1 << value);
            if (condition < 0 || ((next.LiveDataBefore | target.LiveDataBefore) & changed) != 0 ||
                !CanFoldAcrossUnreferencedIlLabels(begin, end, allowUnreferencedMarkers: true) || HasNamedEntry(begin, end) ||
                _assembler.HasReturnAddressInRange(begin + 1, end)) continue;
            bool safe = true;
            for (int j = first; j <= last; j++)
            {
                var op = code[j];
                if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                    HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    op.Kind != (j == i || j == last ? M68kInstructionKind.ConditionalBranch : M68kInstructionKind.Normal))
                {
                    safe = false;
                    break;
                }
            }
            if (!safe) continue;

            List<int> words = [];
            int scratch = temp >= 0 ? temp : upperTemp;
            if (low is > 0 and <= 8) words.Add(0x5180 | (low & 7) << 9 | value);
            else if (low > 0 && scratch >= 0)
            {
                words.Add(0x7000 | scratch << 9 | (-low & 255));
                words.Add(0xD080 | value << 9 | scratch);
            }
            else if (low > 0) words.AddRange([0x0480 | value, 0, low]);
            uint width = high - (uint)low;
            if (bound >= 0) words.Add(0xB080 | value << 9 | bound);
            else if (width <= 127 && scratch >= 0)
            {
                words.Add(0x7000 | scratch << 9 | (int)width);
                words.Add(0xB080 | value << 9 | scratch);
            }
            else words.AddRange([0x0C80 | value, (int)(width >> 16), (int)(width & 65535)]);
            if (words.Count * 2 >= branch.Offset - begin) continue;
            _buffer.Branches.Remove(remove);
            _buffer.WriteWord(branch.Offset, 0x6000 | condition << 8 | (branch.Opcode & 255));
            MoveLabelsToOffset(begin + 2, branch.Offset, begin);
            foreach (int word in words) { _buffer.WriteWord(begin, word); begin += 2; }
            _buffer.RemoveBytes(begin, branch.Offset - begin);
            return true;
        }
        return false;
    }
}
