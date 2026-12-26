/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A fixed address is independent of both loop registers. Keep its
    // load in place in the body, even if the memory changes on every read.
    private static bool IsShortAbsoluteLoad(M68kEmittedInstruction op) =>
        op.Length == 4 && (op.Opcode & 0xF1FF) is 0x1038 or 0x2038 or 0x3038;

    // Folding a frame base or the complete read/add/store can leave
    // a direct access to d16(SP). Neither form changes the frame base.
    private static bool IsFixedFrameAccess(M68kEmittedInstruction op) =>
        IsFrameRead(op.Opcode) || op.Length == 4 &&
        ((op.Opcode & 0xFFF8) == 0x2F40 || (op.Opcode & 0xF1FF) is 0xD1AF or 0x91AF);

    // In a full-length call loop, pass base + i by advancing the base
    // itself. The call stays in its original place with its fixup and
    // effects. The long counter handles lengths outside DBRA's range.
    private bool TryAdvanceCallArgument(IReadOnlyList<M68kEmittedInstruction> code,
        int init, int back, M68kInstructionDataflow flow, BranchFixup repeat)
    {
        if (back < init + 7) return false;
        int head = init + 1, start = code[init].Offset, exit = code[back + 1].Offset;
        int index = code[init].Opcode >> 9 & 7, length = code[head].Opcode & 7;
        var check = code[head + 1];
        var copy = code[head + 2];
        var add = code[head + 3];
        var invoke = code[head + 4];
        int argument = copy.Opcode >> 9 & 7;
        if ((copy.Opcode & 0xF1F8) != 0x2000 || (add.Opcode & 0xFFF8) != (0xD080 | argument << 9) ||
            invoke.Kind != M68kInstructionKind.Call ||
            !_assembler.TryGetInstructionEffects(invoke.Offset, out var call) ||
            (call.UsesData & (1 << argument)) == 0) return false;
        int basis = copy.Opcode & 7, other = add.Opcode & 7;
        if (basis == index) (basis, other) = (other, basis);
        int privateData = (1 << index) | (1 << length) | (1 << basis);
        if (other != index || !RunBody.Distinct(index, length, basis, argument) ||
            ((call.UsesData | call.DefinesData) & privateData) != 0 ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & privateData) != 0 ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None || HasNamedEntry(start, exit) ||
            RisksLoopPadding(exit, 2)) return false;
        // The enclosing rotation pass already proved single entry, a
        // returning internal call and a straight-line register body.
        for (int p = head + 5; p < back - 1; p++)
            if (!flow.TryGetFacts(code[p].Offset, out var f) || f.Effects.IsBarrier ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & privateData) != 0) return false;

        int empty = (check.Opcode & 0xFF00) == 0x6400 ? 0x6700 : 0x6F00; // BEQ or BLE
        _buffer.WriteWord(code[head].Offset, 0x4A80 | length);
        _buffer.WriteWord(check.Offset, empty | (check.Opcode & 255));
        _buffer.WriteWord(copy.Offset, 0x2000 | argument << 9 | basis);
        _buffer.WriteWord(add.Offset, 0x5280 | basis);
        _buffer.WriteWord(code[back - 1].Offset, 0x5380 | length);
        _buffer.WriteWord(code[back].Offset, 0x6600 | (code[back].Opcode & 255));
        _assembler.RetireLoopAlignments(start, exit, repeat.Target);
        _buffer.Labels[repeat.Target] = copy.Offset;
        MoveLabelsToOffset(start, start + 2, start + 2);
        _buffer.RemoveBytes(start, 2);
        return true;
    }

    // Keep an observable ascending index. After DBRA selection has had its
    // chance, rotate [compare, exit branch, body, BRA] into [BRA to test,
    // body, compare, continue branch]. A known first iteration skips the BRA.
    private bool TryRotateIndexLoop(M68kInstructionDataflow dataflow)
    {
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
            if (TryFoldOneBasedReduction(code, init, dataflow)) return true;
            // A positive invariant limit can be either a MOVEQ or a
            // full long literal, for instance 256 in a byte-domain sum.
            bool hoisted = TryReadLoopLimit(code[init], out int limit, out int trips) && trips > 0 &&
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
            bool safe = true, needsCountdown = false;
            int bound = compare.Opcode & 7;
            bool variable = !knownTrip && !immediate && first == test && bound != counter;
            bool wordTest = knownTrip && immediate && compare.ExtensionLong <= short.MaxValue;
            for (int n = init; n <= i; n++)
            {
                var op = code[n];
                if (wordTest && n >= test + 2 && n < i - 1 &&
                    (!dataflow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                        (facts.Effects.DefinesData & (1 << counter)) != 0)) wordTest = false;
                if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op))
                { safe = false; break; }
                // Rotate the call with its fixup and ABI annotation. The
                // callee must leave both the index and the bound untouched.
                if (variable && n >= test + 2 && n < i - 1 && op.Kind == M68kInstructionKind.Call &&
                    !op.IsNonReturning && IsInternalLoopCall(op) &&
                    _assembler.TryGetInstructionEffects(op.Offset, out var call) && call.StackDelta == 0 &&
                    call.ReadsConditions == M68kConditionCodeSet.None && call.IndirectBranchTargets is null &&
                    ((call.UsesData | call.DefinesData) & ((1 << bound) | (1 << counter))) == 0)
                {
                    needsCountdown = true;
                    continue;
                }
                bool fixedAccess = variable && n >= test + 2 &&
                    (IsShortAbsoluteLoad(op) || IsFixedFrameAccess(op));
                needsCountdown |= fixedAccess;
                // The trip count is known before entry. A register
                // product in a short mapped sum is nontrapping and
                // needs no incoming flags, even on the first iteration.
                bool product = knownTrip && i == test + 6 && n == test + 3 &&
                    ((op.Opcode & 0xF0F8) == 0xC0C0 ||
                     _cpu != M68kCpuTarget.M68000 && (op.Opcode & 0xFFF8) == 0x4C00 &&
                     op.Length == 4 && (op.ExtensionWord & 0x8FFF) == 0x0800);
                if (HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    n != i && n != test + 1 && (op.Kind != M68kInstructionKind.Normal ||
                        n >= test + 2 && !IsCountedLoopInstruction(op.Opcode) && !fixedAccess && !product))
                { safe = false; break; }
            }
            if (!safe) continue;

            // If the original ascending index is used in the body, the
            // dead length can count down independently. Enter through DBRA
            // so that a zero length skips the body without a separate test.
            // The 020 favors CMP/Bcc with a separate ascending index.
            // Moving a call or fixed load behind an entry branch may also
            // cost another alignment word, so leave those loops in place.
            bool countdown = _cpu != M68kCpuTarget.M68020 && variable &&
                entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                branch.Length == 4 && back.Length == 4 && leave.CanRelaxToShort &&
                dataflow.TryGetFacts(exit, out var after) && after.LiveConditionsBefore == M68kConditionCodeSet.None &&
                (after.LiveDataBefore & (1 << bound)) == 0 &&
                HasUnsignedWordBound(code, init, bound, dataflow, out _, acceptQuickMask: true);
            if (countdown)
            {
                int framePointers = 0;
                for (int n = test + 2; n < i; n++)
                {
                    // Calls were checked against both registers above.
                    if (code[n].Kind == M68kInstructionKind.Call)
                    {
                        framePointers = 0;
                        continue;
                    }
                    int reg = code[n].Opcode >> 9 & 7;
                    bool frame = IsFixedFrameAccess(code[n]) ||
                        (code[n].Opcode & 0xF1F8) is 0x2080 or 0x2140 &&
                        (framePointers & (1 << reg)) != 0;
                    // Keep memory traversals with the pointer induction
                    // pass and its cursor, stride and alias checks.
                    if (!dataflow.TryGetFacts(code[n].Offset, out var f) || f.Effects.IsBarrier ||
                        !frame && ((f.Effects.ReadsMemory | f.Effects.WritesMemory) != M68kMemorySet.None &&
                            !IsShortAbsoluteLoad(code[n]) ||
                            (f.Effects.UsesAddress | f.Effects.DefinesAddress) != 0) ||
                        ((f.Effects.UsesData | f.Effects.DefinesData) & (1 << bound)) != 0 ||
                        n < i - 1 && (f.Effects.DefinesData & (1 << counter)) != 0)
                    {
                        countdown = false;
                        break;
                    }
                    framePointers &= ~f.Effects.DefinesAddress;
                    if (IsFrameAddress(code[n].Opcode)) framePointers |= 1 << reg;
                }
            }

            if (needsCountdown && !countdown)
            {
                if (variable && test == init + 1 && entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                    TryAdvanceCallArgument(code, init, i, dataflow, repeat)) return true;
                continue;
            }
            if (variable && !countdown && _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 &&
                TryReverseIndexReduction(code, init, dataflow, guardEntry: true)) return true;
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
            int repeatIndex = _buffer.Branches.IndexOf(repeat);
            _buffer.Branches[repeatIndex] = repeat with { Target = label };
            _buffer.Branches[_buffer.Branches.IndexOf(leave)] = leave with { Target = repeat.Target };
            _buffer.RotateCodeRanges(head, branch.Offset, back.Offset, Place, (_, at) => Place(at));
            _buffer.WriteWord(back.Offset, ((branch.Opcode & 0xFF00) ^ 0x100) | (back.Opcode & 255));
            _referencedLabelNames.Add(label);
            _unrelocatableLabelNames.Add(label);
            if (countdown)
            {
                int latch = back.Offset - move;
                _assembler.MoveLoopAlignment(repeat.Target, label);
                _buffer.Branches[repeatIndex] =
                    new BranchFixup(latch, label, CanRelaxToShort: false);
                MoveLabelsToOffset(latch + 2, exit, latch);
                _buffer.WriteWord(latch, 0x51C8 | bound);
                _buffer.WriteWord(latch + 2, 0);
                _buffer.RemoveBytes(latch + 4, exit - latch - 4);
                // The original span is bounded by 120 bytes, so the short
                // jump stays in range even if alignment inserts a word.
                MoveLabelsToOffset(head + 2, head + 4, head);
                _buffer.WriteWord(head, 0x6002);
                _buffer.RemoveBytes(head + 2, 2);
                return true;
            }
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
