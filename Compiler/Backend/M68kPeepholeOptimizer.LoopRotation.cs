/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Keep an observable ascending index. After DBRA selection has had its
    // chance, rotate [compare, exit branch, body, BRA] into [BRA to test,
    // body, compare, continue branch]. A known first iteration skips the BRA.
    private bool TryRotateIndexLoop(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var back = code[i];
            if (back.Kind != M68kInstructionKind.UnconditionalBranch || (back.Opcode & 0xFF00) != 0x6000 ||
                back.TargetOffset is not { } head || head >= back.Offset || back.Offset - head > 120 ||
                (code[i - 1].Opcode & 0xFFF8) != 0x5280 || !TryGetBranch(back.Offset, out var repeat)) continue;
            int counter = code[i - 1].Opcode & 7;
            int first = InstructionIndexAtOrAfter(code, head);
            if (first < 1 || first + 3 >= i || code[first].Offset != head) continue;
            int init = first - 1;
            // The allocator can already have hoisted MOVEQ #limit,Dt
            // between the initial index and the comparison.
            int limit = code[init].Opcode >> 9 & 7;
            bool hoisted = (code[init].Opcode & 0xF180) == 0x7000 && (code[init].Opcode & 127) != 0 &&
                limit != counter && code[first].Opcode == (0xB080 | counter << 9 | limit);
            if (hoisted) init--;
            if (init < 0 || code[init].Opcode != (0x7000 | counter << 9)) continue;
            int test = first, scratch = -1;
            if ((code[test].Opcode & 0xF180) == 0x7000)
            {
                scratch = code[test].Opcode >> 9 & 7;
                if (scratch == counter || (code[test].Opcode & 127) == 0) continue;
                test++;
            }
            var compare = code[test];
            bool immediate = compare.Opcode == (0x0C80 | counter) && compare.Length == 6;
            if (immediate ? scratch >= 0 :
                (compare.Opcode & 0xFFF8) != (0xB080 | counter << 9) ||
                scratch >= 0 && (compare.Opcode & 7) != scratch) continue;
            var branch = code[test + 1];
            int body = code[test + 2].Offset, exit = code[i + 1].Offset;
            if (branch.Kind != M68kInstructionKind.ConditionalBranch || branch.TargetOffset != exit ||
                (branch.Opcode & 0xFF00) is not (0x6400 or 0x6C00) ||
                !TryGetBranch(branch.Offset, out var leave) ||
                !dataflow.TryGetFacts(body, out var entry) ||
                !HasSingleLoopEntry(code[init].Offset, exit, repeat, body, back.Offset)) continue;
            bool knownTrip = (hoisted || scratch >= 0 || immediate && compare.ExtensionLong is > 0 and <= int.MaxValue) &&
                entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                (scratch < 0 || (entry.LiveDataBefore & (1 << scratch)) == 0);
            bool safe = true;
            bool wordTest = knownTrip && immediate && compare.ExtensionLong <= short.MaxValue;
            for (int n = init; n <= i; n++)
            {
                var op = code[n];
                if (wordTest && n >= test + 2 && n < i - 1 &&
                    (!dataflow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                        (facts.Effects.DefinesData & (1 << counter)) != 0)) wordTest = false;
                if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset ||
                    HasAddressFixup(op) || HasInternalLabel(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    n != i && n != test + 1 && (op.Kind != M68kInstructionKind.Normal ||
                        n >= test + 2 && !IsCountedLoopInstruction(op.Opcode)))
                { safe = false; break; }
            }
            if (!safe) continue;

            var scope = _assembler.AnalysisLabelNames;
            string? label = _buffer.Labels.FirstOrDefault(l => l.Value == body &&
                (scope == null || scope.Contains(l.Key))).Key;
            if (label == null)
            {
                if (scope != null) continue;
                label = $"generated:rotated-body:{body:X}";
                if (_buffer.Labels.ContainsKey(label)) continue;
                _buffer.Labels.Add(label, body);
            }
            int move = branch.Offset - head;
            int Place(int offset) => offset < head || offset >= back.Offset ? offset :
                offset < branch.Offset ? offset + back.Offset - branch.Offset : offset - move;
            _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { Target = label };
            _buffer.Branches[_buffer.Branches.IndexOf(leave)] = leave with { Target = repeat.Target };
            _buffer.RotateCodeRanges(head, branch.Offset, back.Offset, Place, (_, at) => Place(at));
            _buffer.WriteWord(back.Offset, ((branch.Opcode & 0xFF00) ^ 0x100) | (back.Opcode & 255));
            _referencedLabelNames.Add(label);
            _unrelocatableLabelNames.Add(label);
            // A zero-based index with just the latch increment stays in
            // 0..bound. Word subtraction gives identical NZVC throughout
            // this range and needs no scratch register for the bound.
            if (wordTest)
            {
                int at = back.Offset - move;
                _buffer.WriteWord(at, 0x0C40 | counter);
                _buffer.WriteWord(at + 2, (int)compare.ExtensionLong);
                _buffer.RemoveBytes(at + 4, 2);
            }
            if (knownTrip) _buffer.RemoveBytes(head, branch.Length);
            else _buffer.WriteWord(head, 0x6000 | (branch.Opcode & 255));
            return true;
        }
        return false;
    }
}
