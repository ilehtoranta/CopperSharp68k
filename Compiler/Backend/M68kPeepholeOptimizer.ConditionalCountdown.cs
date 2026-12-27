/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The loop body must have only the seed and latch as entries,
    // a single fallthrough exit and no uses of any reassigned register.
    private bool PrivateCountdownBody(IReadOnlyList<M68kEmittedInstruction> code, int head, int latch,
        M68kInstructionDataflow flow, int unavailable)
    {
        for (int n = head; n <= latch + 1; n++)
        {
            var op = code[n];
            if (op.Offset != code[n - 1].Offset + code[n - 1].Length || !op.IsDecoded ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _))
                return false;
            var incoming = flow.PredecessorsOf(n);
            if (n == head ? incoming.Count != 2 || !incoming.Contains(n - 1) || !incoming.Contains(latch) :
                incoming is not [var prior] || prior != n - 1) return false;
            if (!HasOnlyLocalEntries(op, code, incoming)) return false;
            if (n < latch && (op.Kind != M68kInstructionKind.Normal ||
                !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & unavailable) != 0)) return false;
        }
        return true;
    }

    // DBcc leaves the counter at $0000FFFF on exhaustion. With a
    // nonnegative MOVEQ seed, an early match leaves bits 8..31 clear.
    // S!cc therefore produces a whole-word mask in the counter itself.
    private bool TryUseCountdownResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var latch = code[i];
        if (latch.Kind != M68kInstructionKind.Dbcc || i + 3 >= code.Count ||
            latch.TargetOffset is not int target || !TryGetBranch(latch.Offset, out _) ||
            !TryGetInstructionIndex(code, target, out int head) || head < 1 || head >= i || i - head > 6)
            return false;
        int cc = latch.Opcode >> 8 & 15, counter = latch.Opcode & 7;
        var seed = code[head - 1];
        var set = code[i + 1];
        var one = code[i + 2];
        var combine = code[i + 3];
        int flag = set.Opcode & 7, result = one.Opcode >> 9 & 7;
        if (cc < 2 || (seed.Opcode & 0xFF80) != (0x7000 | counter << 9) ||
            !PlainOperand(seed) || (set.Opcode & 0xF0F8) != 0x50C0 ||
            (set.Opcode >> 8 & 14) != (cc & 14) || flag == result ||
            (one.Opcode & 0xF1FF) != 0x7001 || combine.Opcode != (0xC000 | result << 9 | flag) ||
            !CanFoldOperands(set, one) || !CanFoldOperands(one, combine) ||
            !flow.TryGetFacts(combine.Offset, out var output) || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            (output.LiveDataAfter & (1 << flag | 1 << counter) & ~(1 << result)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(set.Offset + 1, combine.Offset + 2) ||
            RisksLoopPadding(combine.Offset + 2, 2)) return false;

        int pair = 1 << counter | 1 << result;
        if (!PrivateCountdownBody(code, head, i, flow, pair)) return false;
        // NEG.W converts $FFFF to one. ADDQ.W #1 inverts the result.
        bool exhausted = (set.Opcode & 0x0100) != (latch.Opcode & 0x0100);
        _buffer.WriteWord(seed.Offset, (seed.Opcode & ~0x0E00) | result << 9);
        _buffer.WriteWord(latch.Offset, (latch.Opcode & ~7) | result);
        _buffer.WriteWord(set.Offset, 0x50C0 | (cc ^ 1) << 8 | result);
        _buffer.WriteWord(one.Offset, (exhausted ? 0x4440 : 0x5240) | result);
        MoveLabelsToOffset(set.Offset + 1, combine.Offset + 2, set.Offset);
        _buffer.RemoveBytes(combine.Offset, 2);
        return true;
    }

    private bool TryFoldConditionalCountdown(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var stop = code[i];
            if (stop.Kind != M68kInstructionKind.ConditionalBranch || (stop.Opcode & 0xF000) != 0x6000 ||
                stop.TargetOffset is not { } target || target <= stop.Offset ||
                !TryGetBranch(stop.Offset, out var found)) continue;
            var next = code[i + 1];
            if ((next.Opcode & 0xFFF8) == 0x51C8 && next.Kind == M68kInstructionKind.Dbcc)
            {
                // Bcc found / DBRA repeat -> DBcc repeat / Bcc found.
                // A true condition skips the decrement. On exhaustion the
                // flags still distinguish a match from the last failed test.
                int end = next.Offset + 4;
                if (target < end || next.TargetOffset is not { } loop || loop >= stop.Offset ||
                    !TryGetBranch(next.Offset, out var repeat) || !TryInstructionAt(code, loop, out _) ||
                    !CanFoldCountdownBranches(stop, next)) continue;
                MoveLabelsToOffset(stop.Offset + 2, end, stop.Offset);
                _buffer.Branches.Remove(found);
                _buffer.Branches.Remove(repeat);
                EmitConditionalCountdown(stop.Offset, next.Opcode & 7, repeat, stop, found, target == end);
                if (target == end) _buffer.RemoveBytes(stop.Offset + 4, stop.Length);
                return true;
            }
            if ((next.Opcode & 0xFFF8) == 0x5280 && i + 4 < code.Count &&
                TryFoldIndexedSearch(code, i, dataflow, found)) return true;
        }
        return false;
    }

    private bool CanFoldCountdownBranches(M68kEmittedInstruction stop, M68kEmittedInstruction next)
    {
        int end = next.Offset + next.Length;
        return stop.IsDecoded && next.IsDecoded && stop.Offset + stop.Length == next.Offset &&
            next.Length == 4 && !HasAddressFixup(stop) && !HasAddressFixup(next) &&
            !_assembler.TryGetInstructionEffects(stop.Offset, out _) &&
            !_assembler.TryGetInstructionEffects(next.Offset, out _) &&
            !_assembler.HasReturnAddressInRange(stop.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(stop.Offset, end);
    }

    // MOVEQ #0,Dn / BRA test / indexed load / Bcc found / ADDQ / CMPI / BLT body
    private bool TryFoldIndexedSearch(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow dataflow, BranchFixup found)
    {
        var stop = code[i];
        var test = code[i + 2];
        int counter = code[i + 1].Opcode & 7, limitRegister = -1, latch = i + 3;
        int count = (int)test.ExtensionLong, bound = -1;
        if ((test.Opcode & 0xF180) == 0x7000)
        {
            limitRegister = test.Opcode >> 9 & 7;
            if (limitRegister == counter || i + 5 >= code.Count ||
                code[latch].Opcode != (0xB080 | counter << 9 | limitRegister)) return false;
            count = test.Opcode & 127;
            latch++;
        }
        else if (test.Opcode != (0x0C80 | counter) || test.Length != 6)
        {
            // CMP.L Db,Di, optionally through a private copy of the index.
            int operand = counter;
            if ((test.Opcode & 0xF1FF) == (0x2000 | counter))
            {
                if (i + 5 >= code.Count) return false;
                limitRegister = operand = test.Opcode >> 9 & 7;
                latch++;
            }
            int compare = code[latch - 1].Opcode;
            bound = compare & 7;
            if ((compare & 0xFFF8) != (0xB080 | operand << 9) ||
                bound == counter || bound == operand) return false;
        }
        var back = code[latch];
        int exit = code[latch + 1].Offset;
        if (bound < 0 && (count is <= 0 or > 65536) || (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500) ||
            back.TargetOffset is not { } body || body >= stop.Offset || !TryGetBranch(back.Offset, out var repeat) ||
            stop.TargetOffset is not { } match || match < exit || !TryInstructionAt(code, match, out _) ||
            !dataflow.TryGetFacts(exit, out var miss) || !dataflow.TryGetFacts(match, out var hit) ||
            (miss.LiveConditionsBefore | hit.LiveConditionsBefore) != M68kConditionCodeSet.None ||
            (miss.LiveDataBefore & (1 << counter)) != 0) return false;
        bool returnIndex = (hit.LiveDataBefore & (1 << counter)) != 0;
        int first = InstructionIndexAtOrAfter(code, body);
        if (first < 2 || code[first].Offset != body) return false;
        var init = code[first - 2];
        var jump = code[first - 1];
        if (bound >= 0 && !HasUnsignedWordBound(code, first - 2, bound, dataflow)) return false;
        if (init.Opcode != (0x7000 | counter << 9) || jump.Kind != M68kInstructionKind.UnconditionalBranch ||
            (jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != test.Offset ||
            !TryGetBranch(jump.Offset, out var initial) ||
            !HasSingleLoopEntry(init.Offset, exit, repeat, jump.Offset, back.Offset)) return false;
        for (int n = first - 2; n <= latch; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        ushort liveAddress = (ushort)(miss.LiveAddressBefore | hit.LiveAddressBefore);
        int liveData = (miss.LiveDataBefore | hit.LiveDataBefore) & ~(1 << counter);
        // The bound must be invariant even when dead on both exits.
        var pair = PlanMemoryComparison(code, first, i, counter, limitRegister, liveAddress,
            liveData | (bound < 0 ? 0 : 1 << bound));
        var single = pair == null
            ? PlanSingleScan(code, first, i, counter, bound, limitRegister, liveAddress, liveData, dataflow) : null;
        var pointer = pair == null && single == null && bound < 0
            ? PlanPointerInduction(code, first, i, counter, liveAddress, dataflow) : null;
        if (pair == null && single == null)
        {
            if (pointer is not { } plan || (plan.Load >> 12) is not (1 or 2 or 3) ||
                limitRegister >= 0 && ((plan.BaseMask | liveData) & (1 << limitRegister)) != 0) return false;
            // An explicit TST after the load sets the same NZVC as MOVE.
            int size = (plan.Load >> 12) switch { 1 => 0, 3 => 1, _ => 2 };
            if (plan.End != stop.Offset && (plan.End != code[i - 1].Offset ||
                code[i - 1].Opcode != (0x4A00 | size << 6 | (plan.Load >> 9 & 7)))) return false;
        }
        int at = init.Offset;
        int preserve = liveData | (pair is { } inputs ? (1 << inputs.Left) | (1 << inputs.Right) :
            single?.Inputs ?? 0);
        bool privateBound = bound >= 0 && (preserve & (1 << bound)) == 0;
        bool copyBound = bound >= 0 && (returnIndex || !privateBound);
        if (privateBound && !returnIndex) counter = bound;
        bool wordSource = false;
        bool inlineMiss = false;
        string recoverLabel = string.Empty;
        if (single != null)
        {
            // A private MOVEQ #-1,D0 / RTS can stay between the DBcc
            // and index recovery. Fall through to the original hit block
            // instead of branching to a second copy of the return.
            if (returnIndex) recoverLabel = initial.Target + ":recover";
            inlineMiss = returnIndex && match == exit + 4 && latch + 2 < code.Count &&
                code[latch + 1].Opcode == 0x70FF && code[latch + 2].Offset == exit + 2 &&
                code[latch + 2].Opcode == 0x4E75 && !_buffer.Labels.ContainsKey(recoverLabel) &&
                !_assembler.TryGetInstructionEffects(exit, out _) &&
                !HasInternalLabel(code[latch + 1]) && !HasInternalLabel(code[latch + 2]) &&
                !HasAddressFixup(code[latch + 1]) && !HasAddressFixup(code[latch + 2]) &&
                HasSingleLoopEntry(at, match, repeat, jump.Offset, back.Offset);
            int setup = bound >= 0 ? (copyBound ? 6 : 4) : count <= 128 ? 2 : returnIndex ? 6 : 4;
            int finish = returnIndex ? 2 + (bound >= 0 || (count & (count - 1)) == 0 ? 4 : 6) +
                (inlineMiss ? 0 : stop.Length)
                : match == exit ? 0 : stop.Length;
            int bytes = setup + 2 * (single.Setup.Count + single.Test.Count) + 4 + finish;
            // Both internal branches are short. Budget the old local
            // branches at their relaxed size as well.
            if (bytes > 120 || bytes > exit - at - (jump.Length - 2) - (back.Length - 2) -
                (inlineMiss ? stop.Length - 2 : 0)) return false;
            stop = stop with { Opcode = (ushort)(0x6000 | single.Condition << 8 | (stop.Opcode & 255)) };
        }
        else if (returnIndex)
        {
            // DBcc leaves the counter unchanged on a hit. Only the hit edge
            // needs to convert the remaining count back to an ascending index.
            int setup = bound >= 0 ? 8 : count <= 128 ? 2 : 6;
            int cursors = pair is { } p ? (p.Right == 9 ? 2 : 4) : pointer!.Value.Initialize == 0 ? 0 : 2;
            int recover = bound >= 0 ? 4 : (count & (count - 1)) == 0 ? 4 : 6;
            if (setup + cursors + 6 + 4 + recover + stop.Length > exit - at) return false;
        }
        // DBcc and hit-index recovery only read the low word of
        // the original length. Clear just the returned index.
        if (privateBound && (single != null || !returnIndex) && first >= 4 &&
            code[first - 4].Opcode == (0x7000 | bound << 9) &&
            (code[first - 3].Opcode & 0xFFF8) == (0x3000 | bound << 9))
        {
            int source = code[first - 3].Opcode & 7;
            if (source != bound && source != counter &&
                ((preserve | (single?.Scratch ?? 0)) & (1 << source)) == 0 &&
                HasSingleLoopEntry(code[first - 4].Offset, inlineMiss ? match : exit,
                    repeat, jump.Offset, back.Offset))
            {
                if (returnIndex) { wordSource = true; bound = source; }
                else counter = source;
                at = code[first - 4].Offset;
            }
        }
        // The last sample operation supplies the flags directly. Neither exit
        // observes the X flag left by the original scaling or increment.
        // The old comparison can become a miss or an exit label.
        // Keep only the alignment of the new DBcc target.
        _assembler.RetireLoopAlignments(at, inlineMiss ? match : exit, repeat.Target);
        MoveLabelsToOffset(at + 2, inlineMiss ? match : exit, at);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(found);
        _buffer.Branches.Remove(repeat);
        int seed = count - 1;
        if (bound >= 0)
        {
            // Borrow on 0 - 1 skips both reads. Reuse the initial jump's
            // private target for the original exhaustion path.
            if (wordSource)
            {
                Write(0x7000 | counter << 9);
                Write(0x3000 | counter << 9 | bound);
            }
            else if (copyBound) Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Labels[initial.Target] = exit;
            _buffer.Branches.Add(new BranchFixup(at, initial.Target));
            if (single != null) Write(0x6502);
            else { Write(0x6500); Write(0); }
        }
        else if (seed <= 127) Write(0x7000 | counter << 9 | seed);
        else if (returnIndex) { Write(0x203C | counter << 9); Write(0); Write(seed); }
        else { Write(0x303C | counter << 9); Write(seed); }
        if (pair is { } streams)
        {
            Write(0x2040 | streams.Left);  // MOVEA.L Dleft,A0
            if (streams.Right != 9) Write(0x2240 | streams.Right); // Dright or an existing A1
        }
        else if (single != null)
        {
            foreach (int word in single.Setup) Write(word);
        }
        else if (pointer is { Initialize: not 0 } stream) Write(stream.Initialize);
        _buffer.Labels[repeat.Target] = at;
        if (single != null)
        {
            foreach (int word in single.Test) Write(word);
        }
        else Write(pair?.Compare ?? pointer!.Value.Load);
        EmitConditionalCountdown(at, counter, repeat, stop, found, returnIndex || match == exit);
        at += 4;
        if (returnIndex)
        {
            if (inlineMiss)
            {
                _buffer.Branches.Add(new(at, recoverLabel));
                Write((stop.Opcode & 0xFF00) | 4);
                _buffer.Labels[initial.Target] = at;
                Write(0x70FF);
                // Preserve the ABI's live register set at the relocated RTS.
                if (_buffer.InstructionEffectOverrides.Remove(exit + 2, out var effects))
                    _assembler.SetInstructionEffects(at, effects);
                Write(0x4E75);
                _assembler.AddGeneratedBranchLabel(recoverLabel, at);
                _referencedLabelNames.Add(recoverLabel);
                _unrelocatableLabelNames.Add(recoverLabel);
            }
            else
            {
                _buffer.Labels[initial.Target] = exit;
                _buffer.Branches.Add(new BranchFixup(at, initial.Target));
                Write(((stop.Opcode & 0xFF00) ^ 0x0100) | (single == null ? 0 : 2));
                if (single == null) Write(0);
            }
            if (bound < 0 && (count & seed) == 0)
            {
                // For 2^k elements, seed - remaining is a k-bit complement.
                Write(0x0A40 | counter); // EORI.W #seed,Di
                Write(seed);
            }
            else
            {
                Write(0x4640 | counter); // NOT.W: -remaining - 1
                if (bound >= 0) Write(0xD040 | counter << 9 | bound);
                else { Write(0x0640 | counter); Write(count); }
            }
            if (!inlineMiss)
            {
                _buffer.Branches.Add(found with { OpcodeOffset = at });
                Write(0x6000 | (stop.Opcode & 255));
                if (stop.Length == 4) Write(0);
            }
        }
        else if (match != exit) at += stop.Length;
        // A fixed trip count removes the jump to the original test. Once
        // its last use is gone the old marker must not block base allocation.
        if (pair != null && bound < 0 && !_buffer.Branches.Any(b => b.Target == initial.Target) &&
            !_buffer.Addresses.Any(a => a.Target == initial.Target) &&
            !_buffer.PcRelative.Any(p => p.Target == initial.Target))
        {
            _referencedLabelNames.Remove(initial.Target);
            _unrelocatableLabelNames.Remove(initial.Target);
        }
        int end = inlineMiss ? match : exit;
        if (at < end) _buffer.RemoveBytes(at, end - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    private ScanPredicate? PlanSingleScan(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int stop, int index, int bound, int limit, int liveAddress, int liveData,
        M68kInstructionDataflow flow)
    {
        int pos = first;
        if (!TryStreamPointer(code, ref pos, stop, index, out var input) || pos >= stop ||
            input.Stride is not (1 or 2 or 4) || input.Offset != 0) return null;
        int basis = 1 << input.Base, live = liveData | liveAddress << 8;
        int cursor = input.Base >= 8 && (live & basis) == 0 ? input.Base - 8 : input.Cursor;
        if (cursor + 8 == input.Base && (live & basis) != 0) return null;
        // A short zero-length guard can accommodate a preloaded mask
        // without adding a word of alignment padding to the 020 loop.
        var predicate = PlanMaskTest(code, pos, stop, input, cursor, shortEntry: true);
        if (predicate == null && bound >= 0)
            predicate = PlanSampleTest(code, pos, stop, input, cursor);
        if (predicate == null) return null;
        int inputs = basis | predicate.Inputs | (bound < 0 ? 0 : 1 << bound);
        int written = (1 << index) | (limit < 0 ? 0 : 1 << limit);
        for (int i = first; i < stop; i++)
        {
            var op = code[i];
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return null;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if ((defs & (1 << index)) != 0) return null;
            written |= defs;
        }
        if ((written & (inputs | live)) != 0) return null;
        if (cursor + 8 != input.Base) predicate.Setup.Insert(0, 0x2040 | cursor << 9 | input.Base);
        return predicate with { Inputs = basis | predicate.Inputs };
    }

    // Two indexed reads followed by an equality test. CMPM reads the left
    // stream first, so its subtraction is reversed. Only Z may be observed.
    private static (int Left, int Right, int Compare)? PlanMemoryComparison(
        IReadOnlyList<M68kEmittedInstruction> code, int first, int stop, int counter,
        int limitRegister, int liveAddress, int liveData)
    {
        if ((liveAddress & 3) != 0 || (code[stop].Opcode & 0xFF00) is not (0x6600 or 0x6700) ||
            stop - first < 4) return null;
        var compare = code[stop - 1];
        int size = compare.Opcode >> 6 & 3;
        int mode = compare.Opcode >> 3 & 7;
        // CMP Dtemp,Dleft, CMP (An),Dleft or CMP (A1,Di.L),Dleft.
        if ((compare.Opcode & 0xF100) != 0xB000 || size == 3 || mode is not (0 or 2 or 6) ||
            compare.Kind != M68kInstructionKind.Normal || compare.Length != (mode == 6 ? 4 : 2) ||
            stop - first != (size == 0 ? 6 : 10) + (mode == 0 ? 1 : mode == 6 ? -2 : 0)) return null;
        for (int n = first; n < stop - 1; n++)
            if (code[n].Kind != M68kInstructionKind.Normal || code[n].Length != 2) return null;

        int loaded = compare.Opcode >> 9 & 7;
        if (loaded == counter) return null;
        int written = (1 << counter) | (1 << loaded);
        if (limitRegister >= 0) written |= 1 << limitRegister;
        int pos = first;
        int left = Stream(true);
        if (left < 0) return null;
        int right = Stream(false);
        if (right < 0 || (written & (liveData | (1 << left) | (1 << right))) != 0) return null;
        return (left, right, 0xB308 | size << 6); // CMPM (A0)+,(A1)+

        int Stream(bool load)
        {
            int index = counter;
            if (size != 0)
            {
                int copy = code[pos++].Opcode, scale = code[pos++].Opcode;
                index = copy >> 9 & 7;
                if (copy != (0x2000 | index << 9 | counter) || index == counter || !load && index == loaded ||
                    (size == 2 ? scale != (0xE588 | index) :
                        scale != (0xE388 | index) && scale != (0xD080 | index << 9 | index))) return -1;
                written |= 1 << index;
            }
            if (!load && mode == 6)
                return (compare.Opcode & 7) == 1 && compare.ExtensionWord == (index << 12 | 0x0800) ? 9 : -1;
            int move = code[pos++].Opcode, address = move >> 9 & 7;
            if (address > 1 || mode == 6 && address == 1 || (move & 0xF1F8) != 0x2040 ||
                code[pos++].Opcode != (0xD1C0 | address << 9 | index)) return -1;
            int target = loaded;
            if (!load && mode == 0)
            {
                target = compare.Opcode & 7;
                if (target == loaded || target == counter) return -1;
                written |= 1 << target;
            }
            int operation = load || mode == 0 ? size switch { 0 => 0x1010, 1 => 0x3010, _ => 0x2010 } : 0xB010 | size << 6;
            return code[pos++].Opcode == (operation | target << 9 | address) ? move & 7 : -1;
        }
    }

    private void EmitConditionalCountdown(int at, int counter, BranchFixup repeat,
        M68kEmittedInstruction stop, BranchFixup found, bool sharedExit)
    {
        _buffer.WriteWord(at, 0x50C8 | (stop.Opcode & 0x0F00) | counter);
        _buffer.WriteWord(at + 2, 0);
        _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
        if (sharedExit) return;
        _buffer.WriteWord(at + 4, stop.Opcode);
        if (stop.Length == 4) _buffer.WriteWord(at + 6, 0);
        _buffer.Branches.Add(found with { OpcodeOffset = at + 4 });
    }
}
