/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Match dst[i] = src[i] or dst[i] = invariant. Retain the original
    // element width and forward read/write order even for aliased pointers.
    private static ParallelPointers? PlanCopyOrFill(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int limit, int liveAddress, int liveData)
    {
        if (end - first is < 3 or > 10) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int store = code[end - 1].Opcode;
        bool direct = (store & 0xF1F8) is 0x1090 or 0x3090 or 0x2090;
        if (!direct && (store & 0xF1F8) is not (0x1080 or 0x3080 or 0x2080)) return null;
        int size = store & 0xF000, reg = store & 7, destination = store >> 9 & 7;
        int written = 1 << index, bases = 0, cursors = 0, pos = first;
        if (limit >= 0) written |= 1 << limit;
        var setup = new List<int>();
        if (!Cursor(destination)) return null;
        int transfer = size | destination << 9 | 0xC0; // MOVE.x source,(Ad)+
        if (direct)
        {
            // Earlier copy folding can already have removed the data
            // temporary, leaving MOVE.x (As),(Ad).
            if (reg == destination || !Cursor(reg) || pos != end - 1) return null;
            transfer |= 0x18 | reg;
        }
        else if (pos == end - 1)
        {
            bases |= 1 << reg;
            transfer |= reg;
        }
        else
        {
            var value = code[end - 2];
            if (reg == index) return null;
            written |= 1 << reg;
            if (pos == end - 2)
            {
                if ((value.Opcode & 0xF100) == 0x7000 && (value.Opcode >> 9 & 7) == reg)
                    setup.Add(value.Opcode);
                else if (value.Opcode == (0x203C | reg << 9) && value.Length == 6)
                {
                    // Only the stored bits survive. In particular a word
                    // fill with 65535 needs just MOVEQ #-1.
                    int literal = size switch
                    {
                        0x1000 => unchecked((sbyte)value.ExtensionLong),
                        0x3000 => unchecked((short)value.ExtensionLong),
                        _ => unchecked((int)value.ExtensionLong)
                    };
                    if (literal is >= -128 and <= 127) setup.Add(0x7000 | reg << 9 | (literal & 255));
                    else setup.AddRange([value.Opcode, (int)(value.ExtensionLong >> 16), (int)(value.ExtensionLong & 65535)]);
                }
                else return null;
                transfer |= reg;
            }
            else
            {
                int source = value.Opcode & 7;
                if (source == destination || value.Opcode != (size | reg << 9 | 0x10 | source) ||
                    !Cursor(source) || pos != end - 2) return null;
                transfer |= 0x18 | source;
            }
        }
        if ((written & (liveData | bases)) != 0 || (cursors & (bases >> 8)) != 0) return null;
        if ((transfer & 0x38) == 0x18)
        {
            // A dead An base can be its own cursor. Keep distinct cursors
            // even when both pointers come from the same register.
            for (int i = 1; i >= 0; i--)
            {
                int basis = setup[i] & 15;
                if (basis < 8 || ((liveAddress | cursors) & (1 << (basis - 8))) != 0) continue;
                cursors |= 1 << (basis - 8);
                int shift = i == 0 ? 9 : 0;
                transfer = (transfer & ~(7 << shift)) | (basis - 8) << shift;
                setup.RemoveAt(i);
            }
        }
        return new(setup, [transfer], Transfer: true);

        bool Cursor(int address)
        {
            if (address == 7 || (liveAddress & (1 << address)) != 0) return false;
            int offset = index;
            if (size != 0x1000)
            {
                if (pos + 3 >= end - 1) return false;
                int copy = code[pos++].Opcode, shift = code[pos++].Opcode;
                offset = copy >> 9 & 7;
                if (copy != (0x2000 | offset << 9 | index) || offset == index ||
                    (size == 0x2000 ? shift != (0xE588 | offset) :
                        shift != (0xE388 | offset) && shift != (0xD080 | offset << 9 | offset))) return false;
                written |= 1 << offset;
            }
            if (pos + 1 >= end - 1) return false;
            int move = code[pos++].Opcode;
            if ((move & 0xFFF0) != (0x2040 | address << 9) || (move & 15) == 15 ||
                code[pos++].Opcode != (0xD1C0 | address << 9 | offset)) return false;
            bases |= 1 << (move & 15);
            cursors |= 1 << address;
            setup.Add(move);
            return true;
        }
    }

    // Fixed counts with a remainder stay narrow to avoid a separate tail.
    private int WidenTransfer(ParallelPointers? plan, int count, int first, int end)
    {
        if (plan is not { Transfer: true } || count <= 0 ||
            _assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers != true ||
            !LoopRangeEligible(first, end)) return count;
        int move = plan.Body[0];
        int group = (move >> 12) switch { 1 => 4, 3 => 2, _ => 0 };
        if (group == 0 || count % group != 0) return count;
        if ((move & 0x38) == 0)
        {
            // Handle register-supplied values after cursor allocation.
            var setup = plan.Setup;
            if (setup.Count == 1) return count;
            int value = setup.Count == 2 ? unchecked((sbyte)setup[1]) : setup[3];
            int pair = FillPair(move, value);
            // Amortize the four extra bytes of an expanded MOVEQ.
            if (pair is not (0 or 65535) && setup.Count == 2 && count < 8)
                return count;
            setup.RemoveRange(1, setup.Count - 1);
            if (pair == 0 && _cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060)
            {
                plan.Body[0] = 0x4298 | (move >> 9 & 7);
                return count / group;
            }
            EmitFillLiteral(setup, move, pair);
        }
        plan.Body[0] = 0x2000 | (move & 0xFFF);
        return count / group;
    }

    private static int FillPair(int move, int value) =>
        (move >> 12) == 1 ? (value & 255) * 257 : value & 65535;

    private static void EmitFillLiteral(List<int> setup, int move, int pair)
    {
        if (pair is 0 or 65535) setup.Add(0x7000 | (move & 7) << 9 | (pair & 255));
        else setup.AddRange([0x203C | (move & 7) << 9, pair, pair]);
    }

    // Build the pattern without assuming anything about the high bits
    // of the input. A second dead register saves one byte-copy sequence.
    private bool ReplicateFillRegister(List<int> setup, ref int move, int counter, int live)
    {
        int src = move & 7;
        int free = 255 & ~(live | (1 << counter) | (1 << src));
        if (free == 0) return false;
        int pattern = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        bool bytes = (move >> 12) == 1;
        int spare = 255 & ~(live | (1 << counter) | (1 << pattern));
        if (bytes && spare == 0) return false;
        // The 060 can broadcast a zero-extended byte with one long
        // multiply. The low 32 bits are exact even for a byte above 127.
        // Retain the same eligibility checks and six-word setup budget.
        if (bytes && _cpu == M68kCpuTarget.M68060)
        {
            setup.Add(0x7000 | pattern << 9);
            setup.Add(0x1000 | pattern << 9 | src);
            setup.AddRange([0x4C3C, 0x0800 | pattern << 12, 0x0101, 0x0101]);
        }
        else
        {
            int low = src;
            setup.Add(0x2000 | pattern << 9 | src);
            if (bytes)
            {
                setup.Add(0xE148 | pattern); // LSL.W #8
                setup.Add(0x1000 | pattern << 9 | src);
                low = System.Numerics.BitOperations.TrailingZeroCount((uint)spare);
                setup.Add(0x2000 | low << 9 | pattern);
            }
            setup.Add(0x4840 | pattern); // SWAP
            setup.Add(0x3000 | pattern << 9 | low);
        }
        move = (move & ~7) | pattern;
        return true;
    }

    // Run after cursor allocation so widened loops keep direct An loads.
    // Accept only a single-transfer DBRA in opted-in generated code.
    private bool TryWidenCountedTransfer(IReadOnlyList<M68kEmittedInstruction> code, int latch,
        int head, M68kInstructionDataflow flow)
    {
        if (latch < 2 || code[latch - 1].Offset != head) return false;
        int move = code[latch - 1].Opcode, counter = code[latch].Opcode & 7;
        int dst = move >> 9 & 7, src = move & 7;
        bool copy = (move & 0x38) == 0x18;
        if ((move & 0xF1C0) is not (0x10C0 or 0x30C0) || dst == 7 ||
            (copy ? src == dst || src == 7 : (move & 0x38) != 0 || src == counter)) return false;
        int exit = code[latch + 1].Offset;
        if (!flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << counter)) != 0 || !TryGetBranch(code[latch].Offset, out var repeat))
            return false;

        int guard = latch - 2, pair = -1;
        if (!copy)
        {
            var literal = code[guard];
            if ((literal.Opcode & 0xFF00) == (0x7000 | src << 9))
                pair = FillPair(move, unchecked((sbyte)literal.Opcode));
            else if (literal.Opcode == (0x203C | src << 9) && literal.Length == 6)
                pair = FillPair(move, (int)literal.ExtensionLong);
            if (pair >= 0)
            {
                // Hoisting a literal across the zero test requires its
                // destination to be dead even on the empty path.
                if ((after.LiveDataBefore & (1 << src)) != 0) return false;
                guard--;
            }
        }
        int lastSetup = guard;
        while (guard > 0 && lastSetup - guard < 2 && (code[guard].Opcode & 0xF1F0) == 0x2040)
        {
            int cursor = code[guard--].Opcode >> 9 & 7;
            if (cursor != dst && !(copy && cursor == src) || (after.LiveAddressBefore & (1 << cursor)) != 0)
                return false;
        }
        if (guard < 0) return false;
        bool fixedFill = !copy && pair < 0 && ((code[guard].Opcode & 0xFF80) == (0x7000 | counter << 9) ||
            code[guard].Opcode == (0x303C | counter << 9));
        int first = fixedFill ? guard : guard - 1;
        if (first < 0) return false;
        int start = code[first].Offset;
        if (!LoopRangeEligible(start, exit) || !HasSingleLoopEntry(start, exit, repeat, start, start)) return false;
        var words = new List<int>();
        for (int n = first; n <= latch; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n > guard && n <= lastSetup)
            {
                if ((op.Opcode & 15) == counter) return false;
                if (!fixedFill) words.Add(op.Opcode);
            }
        }
        // The 68000 would read the destination first, and the
        // 020 costs an extra cycle per clear in the target model.
        bool clear = pair == 0 && _cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
        if (!clear)
        {
            if (pair >= 0) EmitFillLiteral(words, move, pair);
            else if (!copy && !ReplicateFillRegister(words, ref move, counter, after.LiveDataBefore)) return false;
        }

        if (fixedFill)
        {
            var seed = code[guard];
            int count = 1 + (seed.Length == 2 ? seed.Opcode & 127 : seed.ExtensionWord);
            int group = (move >> 12) == 1 ? 4 : 2;
            // Amortize the register replication over at least eight stores.
            if (count < 8 * group || count % group != 0) return false;
            if (seed.Length == 2) _buffer.WriteWord(start, (seed.Opcode & 0xFF00) | (count / group - 1));
            else _buffer.WriteWord(start + 2, count / group - 1);
            _buffer.InsertBytes(head, 2 * words.Count, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
            for (int n = 0; n < words.Count; n++) _buffer.WriteWord(head + 2 * n, words[n]);
            _buffer.WriteWord(head + 2 * words.Count, 0x2000 | (move & 0xFFF));
            return true;
        }
        if ((code[guard].Opcode & 0xFF00) != 0x6500 || code[guard].TargetOffset != exit ||
            code[first].Opcode != (0x5340 | counter) || !TryGetBranch(code[guard].Offset, out var leave) ||
            !HasUnsignedWordBound(code, first, counter, flow, out int mask)) return false;

        // Consume an optional word first, keeping the longword loop even.
        // ROR.L #2 puts bit 1 in C and bit 0 in bit 30. DBRA changes
        // only the low word, so doubling afterwards tests the final byte.
        bool bytes = (move >> 12) == 1;
        bool word = (mask & (bytes ? 2 : 1)) != 0, tail = bytes && (mask & 1) != 0;
        words.Add((tail ? 0xE498 : bytes ? 0xE448 : 0xE248) | counter);
        int skip = words.Count;
        if (word) words.AddRange([0x6400, 0, clear ? 0x4258 | dst : 0x3000 | (move & 0xFFF)]);
        // Enter at DBRA with the group count. Zero skips the MOVE.L.
        int enter = words.Count;
        words.AddRange([0x6000, 0, clear ? 0x4298 | dst : 0x2000 | (move & 0xFFF)]);
        int check = words.Count;
        words.AddRange([0x51C8 | counter, 0]);
        if (tail) words.AddRange([0xD080 | counter << 9 | counter, 0x6A00, 0, clear ? 0x4218 | dst : move]);

        string label = $"generated:transfer-check:{start:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        _buffer.Branches.Remove(leave);
        _buffer.Branches.Remove(repeat);
        MoveLabelsToOffset(start + 2, exit, start);
        int delta = words.Count * 2 - (exit - start);
        if (delta > 0) _buffer.InsertBytes(start + 2, delta);
        if (delta < 0) _buffer.RemoveBytes(start + 2, -delta);
        for (int n = 0; n < words.Count; n++) _buffer.WriteWord(start + n * 2, words[n]);
        _assembler.AddGeneratedBranchLabel(label, start + check * 2);
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        _buffer.Labels[repeat.Target] = start + (check - 1) * 2;
        if (word) _buffer.Branches.Add(new BranchFixup(start + skip * 2, label));
        _buffer.Branches.Add(new BranchFixup(start + enter * 2, label));
        _buffer.Branches.Add(new BranchFixup(start + check * 2, repeat.Target, CanRelaxToShort: false));
        if (tail) _buffer.Branches.Add(new BranchFixup(start + (check + 3) * 2, leave.Target));
        return true;
    }

    // Some layouts branch to the comparison first. Keep a zero-trip guard
    // for runtime lengths and use the original test label for the exit.
    private bool TryFoldBottomTestedTransfer(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int counter, M68kInstructionDataflow flow)
    {
        var init = code[start];
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target <= jump.Offset || target - jump.Offset > 80 || !TryGetBranch(jump.Offset, out var initial)) return false;
        int test = InstructionIndexAtOrAfter(code, target);
        if (test < start + 6 || test + 2 >= code.Count || code[test].Offset != target) return false;
        var check = code[test];
        int bodyEnd = test - 1, saved = -1;
        int bound = -1, latch = test + 1;
        if (TryReadLoopLimit(check, out int limit, out int count))
        {
            if (limit == counter || test + 3 >= code.Count ||
                code[latch++].Opcode != (0xB080 | counter << 9 | limit)) return false;
        }
        else if (check.Opcode == (0x0C80 | counter)) count = (int)check.ExtensionLong;
        else if ((check.Opcode & 0xFFF8) == (0xB080 | counter << 9))
        {
            bound = check.Opcode & 7;
            if (bound == counter || !HasUnsignedWordBound(code, start, bound, flow)) return false;
            // Register allocation may save the bound across two assignments
            // that reuse its register, restoring it just before the test.
            if ((code[bodyEnd].Opcode & 0xFFF8) == (0x2000 | bound << 9))
            {
                saved = code[bodyEnd--].Opcode & 7;
                if (saved == counter || saved == bound || test + 4 >= code.Count ||
                    (code[latch].Opcode & 0xFF00) is not (0x6C00 or 0x6400) ||
                    code[latch].TargetOffset != code[test + 4].Offset ||
                    !TryGetBranch(code[latch].Offset, out _) ||
                    code[latch + 1].Opcode != (0x2000 | saved << 9 | bound)) return false;
                latch += 2;
            }
        }
        else return false;
        var back = code[latch];
        int exit = code[latch + 1].Offset;
        if (code[bodyEnd].Opcode != (0x5280 | counter) || bound < 0 && (count is <= 0 or > 65536) ||
            (saved >= 0 ? (back.Opcode & 0xFF00) != 0x6000 : (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500)) ||
            back.TargetOffset != code[start + 2].Offset || !TryGetBranch(back.Offset, out var repeat) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << counter)) != 0 ||
            !flow.TryGetFacts(code[start + 2].Offset, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !HasSingleLoopEntry(init.Offset, exit, repeat, jump.Offset, back.Offset)) return false;
        if (saved >= 0 && (after.LiveDataBefore & ((1 << saved) | (1 << bound))) != 0) return false;
        var plan = saved >= 0
            ? PlanChannelPair(code, start + 2, bodyEnd, counter, counter, after.LiveAddressBefore, after.LiveDataBefore, saved)
                ?? PlanSharedSample(code, start + 2, bodyEnd, counter, counter, after.LiveAddressBefore,
                    after.LiveDataBefore, start, saved, bound)
            : PlanStreamBody(code, start + 2, bodyEnd, counter, counter, limit, bound >= 0,
                after.LiveAddressBefore, after.LiveDataBefore, flow, start);
        if (plan is null) return false;
        bool reuseBound = saved < 0 && bound >= 0 && (after.LiveDataBefore & (1 << bound)) == 0;
        for (int n = start; n <= latch; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (saved < 0 && bound >= 0 && n >= start + 2 && n < bodyEnd)
            {
                if (!flow.TryGetFacts(op.Offset, out var facts) ||
                    (facts.Effects.DefinesData & (1 << bound)) != 0) return false;
                if ((facts.Effects.UsesData & (1 << bound)) != 0) reuseBound = false;
            }
        }
        count = WidenTransfer(plan, count, code[start + 2].Offset, code[bodyEnd].Offset);
        int at = init.Offset;
        int setup = bound >= 0 ? (reuseBound ? 6 : 8) : count <= 128 ? 2 : 4;
        if (setup + 2 * (plan.Setup.Count + plan.Body.Count) + 4 + (plan.Finish == 0 ? 0 : 2) > exit - at)
            return false;
        // The old comparison label is now the zero-length exit.
        _assembler.RetireLoopAlignments(at, exit, repeat.Target);
        MoveLabelsToOffset(at + 2, exit, at);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(repeat);
        if (saved >= 0 && TryGetBranch(code[test + 1].Offset, out var done)) _buffer.Branches.Remove(done);
        if (bound >= 0)
        {
            if (reuseBound) counter = bound;
            else Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Labels[initial.Target] = exit;
            _buffer.Branches.Add(new BranchFixup(at, initial.Target));
            Write(0x6500);
            Write(0);
        }
        else if (count <= 128) Write(0x7000 | counter << 9 | (count - 1));
        else { Write(0x303C | counter << 9); Write(count - 1); }
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[repeat.Target] = at;
        foreach (int word in plan.Body) Write(word);
        _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
        Write(0x51C8 | counter);
        Write(0);
        if (plan.Finish != 0) Write(plan.Finish);
        _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }
}
