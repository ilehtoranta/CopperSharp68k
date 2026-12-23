/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Match after coloring. Removing an earlier fixed-register shift in
    // machine IR can change loop phi assignments and add backedge copies.
    private bool TryReuseAffineOffset(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int back = 8; back < code.Count; back++)
        {
            var jump = code[back];
            if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not int target ||
                target >= jump.Offset || !TryGetBranch(jump.Offset, out _) ||
                !QuickAdd(code[back - 2].Opcode, out int index, out int step) ||
                !QuickAdd(code[back - 1].Opcode, out int offset, out int stride) || index == offset) continue;
            int head = InstructionIndexAtOrAfter(code, target);
            if (head < 2 || head + 5 >= back || back - head > 32 || code[head].Offset != target ||
                (code[head].Opcode & 0xF1F8) != 0xB080 ||
                code[head + 1].Kind != M68kInstructionKind.ConditionalBranch ||
                code[head + 1].TargetOffset != jump.Offset + jump.Length ||
                !TryGetBranch(code[head + 1].Offset, out _)) continue;
            int seed = head - (code[head - 1].Opcode == 0x4E71 ? 3 : 2);
            if (seed < 0 || (code[seed].Opcode & 0xFF00) != (0x7000 | index << 9) ||
                (code[seed + 1].Opcode & 0xFF00) != (0x7000 | offset << 9) || !SimpleLoop()) continue;

            for (int i = head + 2; i + 1 < back - 2; i++)
            {
                int move = code[i].Opcode, temp = move >> 9 & 7;
                if ((move & 0xF1FF) != (0x2000 | index)) continue;
                int shift = code[i + 1].Opcode;
                int scale = shift == (0xD080 | temp << 9 | temp) ? 1 :
                    (shift & 0xF1FF) == (0xE188 | temp) ? shift >> 9 & 7 : 0;
                if (scale == 0 || (step << scale) != stride) continue;

                // Equal initial values and equal increments prove equality
                // modulo 2^32 on every visit, including after wraparound.
                int bias = unchecked((sbyte)code[seed + 1].Opcode - ((sbyte)code[seed].Opcode << scale));
                int last = i + 1;
                if (bias != 0)
                {
                    if (++last >= back - 2 || !QuickAdd(code[last].Opcode, out int reg, out int amount) ||
                        reg != temp || amount != bias) continue;
                }
                if (!flow.TryGetFacts(code[last].Offset, out var facts) ||
                    facts.LiveConditionsAfter != M68kConditionCodeSet.None) continue;
                _buffer.WriteWord(code[i].Offset, (move & ~7) | offset);
                _buffer.RemoveBytes(code[i].Offset + 2, (last - i) * 2);
                return true;
            }

            bool SimpleLoop()
            {
                for (int j = seed; j <= back; j++)
                {
                    var op = code[j];
                    if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                        _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                        (j != head + 1 && j != back && (op.Kind != M68kInstructionKind.Normal || op.Length != 2)) ||
                        !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                        (j >= seed + 2 && j < back - 2 &&
                         (f.Effects.DefinesData & ((1 << index) | (1 << offset))) != 0)) return false;
                    if (j == seed) continue;
                    var incoming = flow.PredecessorsOf(j);
                    if (incoming.Count != (j == head ? 2 : 1) || !incoming.Contains(j - 1) ||
                        (j == head && !incoming.Contains(back)) || !HasOnlyLocalEntries(op, code, incoming)) return false;
                }
                return true;
            }
        }
        return false;

        static bool QuickAdd(int op, out int register, out int amount)
        {
            register = op & 7;
            amount = ((op >> 9) - 1 & 7) + 1;
            return (op & 0xF1F8) == 0x5080;
        }
    }
}
