/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The emitter places the outer increment before the outer comparison.
    // The inner exit branches to that increment, bypassed on the first row.
    private bool TryFoldRowLoop(IReadOnlyList<M68kEmittedInstruction> code, int start, int y,
        M68kInstructionDataflow flow)
    {
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target <= jump.Offset || target - jump.Offset > 192 || !TryGetBranch(jump.Offset, out var initial))
            return false;
        int outer = InstructionIndexAtOrAfter(code, target);
        if (outer < start + 3 || outer >= code.Count || code[outer].Offset != target) return false;
        if (TryFoldRotatedRows(code, start, outer, y, flow, initial)) return true;
        if (code[outer - 1].Opcode != (0x5280 | y)) return false;
        int pos = outer, controls = 1 << y, columnMask = ushort.MaxValue;
        if (!ReadBound(y, out int rows, out int rowReg)) return false;
        var done = code[pos++];
        if ((done.Opcode & 0xFF00) != 0x6C00 || done.TargetOffset is not { } exit ||
            exit <= done.Offset || exit - done.Offset > 192 || !TryGetBranch(done.Offset, out var stop) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int end = InstructionIndexAtOrAfter(code, exit);
        if (end < pos + 6 || end >= code.Count || code[end].Offset != exit) return false;
        int init = code[pos++].Opcode, x = init >> 9 & 7;
        if (x != 7 && init == (0x91C8 | x << 9 | x)) x += 8;
        else if (init != (0x7000 | x << 9)) return false;
        if (x == y) return false;
        controls |= 1 << x;
        int inner = pos;
        if (!ReadBound(x, out int columns, out int columnReg) || pos >= end - 3) return false;
        var next = code[pos++];
        var back = code[end - 1];
        int begin = code[start].Offset;
        if ((next.Opcode & 0xFF00) != 0x6C00 || next.TargetOffset != code[start + 2].Offset ||
            !TryGetBranch(next.Offset, out var rowEnd) || code[end - 2].Opcode != (0x5280 | x) ||
            (back.Opcode & 0xFF00) != 0x6000 || back.TargetOffset != code[inner].Offset ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, exit, repeat, begin, exit)) return false;

        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == start + 1 || op.Offset == done.Offset || op.Offset == next.Offset || i == end - 1) continue;
            if (i >= pos && i < end - 2 && IsChannelMultiply(op)) continue;
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var step) ||
                step.Effects.IsBarrier || step.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
        }

        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        var counts = new RowCounts(rows, columns, rowReg, columnReg, columnMask);
        if ((controls & live) != 0 || (counts.Mask & (controls | live)) != 0 ||
            rowReg >= 0 && rowReg == columnReg ||
            PlanRows(code, start + 2, outer - 1, pos, end - 2, x, y, counts, controls, live, start, flow)
                is not { } plan) return false;

        return EmitRows(begin, exit, initial, stop, rowEnd, repeat, counts, plan);

        bool ReadBound(int counter, out int count, out int bound)
        {
            count = 0;
            bound = -1;
            if (pos + 3 >= code.Count) return false;
            int op = code[pos].Opcode, temp = op >> 9 & 7;
            bool copy = op == (0x2000 | temp << 9 | counter);
            if (copy || (op & 0xF180) == 0x7000)
            {
                if (temp == y || temp == counter) return false;
                controls |= 1 << temp;
                pos++;
                if (!copy)
                {
                    if (counter >= 8 || code[pos++].Opcode != (0xB080 | counter << 9 | temp)) return false;
                    count = op & 127;
                    return count != 0;
                }
            }
            var cmp = code[pos++];
            int operand = copy ? temp : counter;
            if (copy && (cmp.Opcode & 0xF180) == 0x7000)
            {
                int limit = cmp.Opcode >> 9 & 7;
                int compare = code[pos++].Opcode;
                if (limit == counter || limit == y ||
                    (counter >= 8 || compare != (0xB080 | counter << 9 | limit)) &&
                    (limit == temp || compare != (0xB080 | temp << 9 | limit)))
                    return false;
                controls |= 1 << limit;
                count = cmp.Opcode & 127;
                return count != 0;
            }
            if (operand < 8 && (cmp.Opcode & 0xFFF8) == (0xB080 | operand << 9))
            {
                bound = cmp.Opcode & 7;
                if (!HasUnsignedWordBound(code, start, bound, flow, out int mask, lookback: 20)) return false;
                if (counter != y) columnMask = mask;
                return true;
            }
            if (copy && (cmp.Opcode & 0xF1FF) == (0x5180 | temp))
            {
                count = cmp.Opcode >> 9 & 7;
                if (count == 0) count = 8;
                return true;
            }
            if ((operand >= 8 || cmp.Opcode != (0x0C80 | operand)) &&
                (counter >= 8 || cmp.Opcode != (0x0C80 | counter))) return false;
            count = (int)cmp.ExtensionLong;
            return count is > 0 and <= 65536;
        }
    }

    // Under register pressure the emitter lays out the inner body first.
    // D0 holds the column bound at its test. A direct outer comparison
    // leaves it there. A comparison through D0 transports it through D1
    // and may also spill both bounds into a private eight-byte frame.
    private bool TryFoldRotatedRows(IReadOnlyList<M68kEmittedInstruction> code, int start, int outer,
        int y, M68kInstructionDataflow flow, BranchFixup initial)
    {
        bool direct = y < 8 && (code[outer].Opcode & 0xFFF8) == (0xB080 | y << 9);
        int branch = outer + (direct ? 1 : 2);
        int end = branch + (direct ? 3 : 4);
        if (end >= code.Count || !direct && (code[outer].Opcode != (0x2000 | y) ||
            (code[outer + 1].Opcode & 0xFFF8) != 0xB080 || code[branch + 1].Opcode != 0x2001)) return false;
        int begin = code[start].Offset, exit = code[end].Offset;
        var done = code[branch];
        var enter = code[end - 1];
        int init = code[end - 2].Opcode, x = init >> 9 & 7;
        if (x != 7 && init == (0x91C8 | x << 9 | x)) x += 8;
        else if (init != (0x7000 | x << 9)) return false;
        int rows = code[branch - 1].Opcode & 7, columns = direct ? 0 : 1;
        if (x == y || x < 2 || y < 2 || rows < 2 || x == rows || y == rows ||
            (done.Opcode & 0xFF00) != 0x6C00 || done.TargetOffset != exit ||
            (enter.Opcode & 0xFF00) != 0x6000 || enter.TargetOffset is not { } target ||
            !TryGetBranch(done.Offset, out var stop) || !TryGetBranch(enter.Offset, out var toTest) ||
            !HasUnsignedWordBound(code, start, rows, flow, out _, 20) ||
            !HasUnsignedWordBound(code, start, columns, flow, out int columnMask, 20) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int test = InstructionIndexAtOrAfter(code, target);
        if (test < start + 8 || test + 5 >= outer || code[test].Offset != target ||
            code[test].Opcode != (0x2200 | x) || code[test + 1].Opcode != 0xB280) return false;
        bool spill = !direct && code[test - 1].Opcode == 0x242F;
        int latch = test - (spill ? 3 : 2);
        int back = test + (spill ? 5 : 4);
        int step = outer - (spill ? 2 : 1);
        if (back >= step || code[latch].Opcode != (0x5280 | x) || code[step].Opcode != (0x5280 | y) ||
            (code[test + 2].Opcode & 0xFF00) != 0x6C00 || code[test + 2].TargetOffset != code[back + 1].Offset ||
            (code[back].Opcode & 0xFF00) != 0x6000 || code[back].TargetOffset != code[start + 2].Offset ||
            !TryGetBranch(code[test + 2].Offset, out var rowEnd) || !TryGetBranch(code[back].Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, exit, repeat, begin, exit)) return false;

        int controls = (1 << x) | (1 << y) | 1;
        int frame = -1, protectedBounds = 0;
        if (direct)
        {
            // MOVE.L D0,Ds on the taken path saves the width while the
            // body uses D0 for the two long products. Match its restore
            // and prove the saved width and height survive every body.
            int saved = code[test - 1].Opcode & 7;
            if (back + 1 != step || saved < 2 || saved == rows || saved == x || saved == y ||
                code[test - 1].Opcode != (0x2000 | saved) || code[test + 3].Opcode != (0x2000 | saved << 9))
                return false;
            protectedBounds = (1 << saved) | (1 << rows);
            controls |= 2 | (1 << saved);
        }
        else if (spill)
        {
            if (rows != 2 || back + 1 != step || code[step + 1].Opcode != 0x2200 ||
                code[test - 2].Opcode != 0x2017 || code[test - 1].ExtensionWord != 4 ||
                code[test + 3].Opcode != 0x2F42 || code[test + 3].ExtensionWord != 4 ||
                code[test + 4].Opcode != 0x2E80 || code[end].Opcode != 0x508F ||
                !PrivateRowFrame()) return false;
        }
        else if (code[test - 1].Opcode != 0x2001 || code[test + 3].Opcode != 0x2200 ||
            code[back + 1].Opcode != 0x2200) return false;

        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == start + 1 || i == test + 2 || i == back || i == branch || i == end - 1) continue;
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                i >= start + 2 && i < latch && (facts.Effects.DefinesData & protectedBounds) != 0) return false;
        }
        var counts = new RowCounts(0, 0, rows, columns, columnMask);
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        if (((controls | counts.Mask) & live) != 0 ||
            PlanRows(code, spill || direct ? step : back + 2, step, start + 2, latch, x, y,
                counts, controls, live, start, flow, spill || direct) is not { } plan ||
            !EmitRows(begin, exit, initial, stop, rowEnd, repeat, counts, plan, toTest))
            return false;
        if (frame >= 0)
        {
            // The two temporary slots disappeared with the old loop.
            // Remove the release first so the reservation offset is stable.
            _buffer.RemoveBytes(_buffer.Labels[stop.Target], 2);
            _buffer.RemoveBytes(frame, 2);
        }
        return true;

        bool PrivateRowFrame()
        {
            for (int i = start - 1; i >= 0 && i >= start - 24; i--)
            {
                var op = code[i];
                if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal || op.Offset + op.Length != code[i + 1].Offset ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) || HasInternalLabel(op)) return false;
                if (op.Opcode == 0x518F)
                {
                    if (!LoopRangeEligible(op.Offset, exit + 2) || HasNamedEntry(op.Offset, begin + 2) ||
                        !CanFoldAcrossUnreferencedIlLabels(op.Offset, begin + 2, allowUnreferencedMarkers: true) ||
                        _assembler.HasReturnAddressInRange(op.Offset + 1, begin + 2)) return false;
                    if (code[end].IsDecoded && !HasInternalLabel(code[end]) &&
                        !_assembler.TryGetInstructionEffects(exit, out _) && !HasAddressFixup(code[end]) &&
                        HasSingleLoopEntry(op.Offset, exit + 2, repeat, begin, exit))
                        frame = op.Offset;
                    return true;
                }
                if (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                    ((facts.Effects.DefinesAddress | facts.Effects.UsesAddress) & 128) != 0) return false;
            }
            return false;
        }
    }

    private readonly record struct RowCounts(int Rows, int Columns, int RowReg, int ColumnReg, int ColumnMask)
    {
        public int Mask => (RowReg < 0 ? 0 : 1 << RowReg) | (ColumnReg < 0 ? 0 : 1 << ColumnReg);
    }

    private bool EmitRows(int begin, int exit, BranchFixup initial, BranchFixup stop,
        BranchFixup rowEnd, BranchFixup repeat, RowCounts counts, RowPlan plan, BranchFixup? toTest = null)
    {
        var (rows, columns, rowReg, columnReg, mask) = counts;
        // Contiguous rows need just one DBRA if the total fits. Division
        // avoids overflowing on two independent 65,536-trip counts.
        bool flatten = counts.Mask == 0 && plan.Advances.Count == 0 && rows <= 65536 / columns;
        if (flatten) columns *= rows;
        int move = plan.Operation;
        bool bytes = move >> 12 == 1;
        int group = bytes ? 4 : 2;
        bool wide = (bytes || move >> 12 == 3) && plan.EvenPitch &&
            (columnReg >= 0 || columns >= group) &&
            _assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers == true && LoopRangeEligible(begin, exit);
        var words = plan.Setup;
        if (wide && plan.Literal is null && (move & 0x38) == 0)
        {
            // The pattern survives both loops. Keep both counters,
            // live inputs, runtime bounds and precomputed gaps intact.
            var pattern = new List<int>();
            if (counts.Mask == 0 && (flatten ? 1L : rows) * (columns / group) < 8 ||
                !ReplicateFillRegister(pattern, ref move, plan.Outer, plan.ProtectedData))
                wide = false;
            else words.AddRange(pattern);
        }
        int mode = move & 0xFFF;
        int remainder = wide ? (columnReg >= 0 ? mask : columns) & (group - 1) : 0;
        bool partial = columnReg >= 0 && remainder != 0;
        bool word = (remainder & (group / 2)) != 0, tail = bytes && (remainder & 1) != 0;
        if (plan.Literal is int literal)
        {
            if (wide) EmitFillLiteral(words, move, FillPair(move, literal));
            else if (literal is >= -128 and <= 127) words.Add(0x7000 | (move & 7) << 9 | (literal & 255));
            else words.AddRange([0x203C | (move & 7) << 9, literal >> 16, literal & 65535]);
        }
        // Two unsigned word bounds have an exact long product. Test
        // the entire result, including multiples of 65536.
        bool runtimeFlat = _cpu != M68kCpuTarget.M68000 && !wide && rowReg >= 0 && columnReg >= 0 && plan.Advances.Count == 0;
        bool longLatch = runtimeFlat && _cpu == M68kCpuTarget.M68020;
        if (runtimeFlat)
        {
            words.Add(0xC0C0 | rowReg << 9 | columnReg);
            if (!longLatch) words.Add(0x5380 | rowReg);
            flatten = true;
        }
        int rowGuard = runtimeFlat ? Branch(longLatch ? 0x6700 : 0x6500) : Guard(rowReg);
        // Compute gaps from the original width first. For partial groups
        // rotate the remainder into the high bits once, then copy both
        // count and remainder into the inner register on each row.
        if (wide && columnReg >= 0)
        {
            int shift = partial ? 0xE098 : 0xE048; // ROR.L or LSR.W
            words.Add(shift | (bytes ? 2 : 1) << 9 | columnReg);
        }
        int columnGuard = runtimeFlat ? -1 : partial ? Branch(0x6700) : Guard(columnReg);
        if (!flatten && rowReg < 0) Seed(plan.Outer, rows);
        int rowOffset = begin + 2 * words.Count;
        int trips = wide ? columns / group : columns;
        bool single = columnReg < 0 && trips == 1;
        if (!runtimeFlat && columnReg >= 0) words.Add((partial ? 0x2000 : 0x3000) | plan.Inner << 9 | columnReg);
        else if (!runtimeFlat && !single) Seed(plan.Inner, trips);
        int skipWord = -1, enter = -1, skipByte = -1;
        if (partial)
        {
            if (word)
            {
                skipWord = Branch(0x6A00);
                words.Add(0x3000 | mode);
            }
            enter = Branch(0x6000); // Enter at DBRA, including zero full groups.
        }
        int elementOffset = begin + 2 * words.Count;
        words.Add(wide ? 0x2000 | mode : move);
        if (longLatch) words.Add(0x5380 | rowReg);
        int innerLatch = begin + 2 * words.Count;
        int counter = runtimeFlat ? rowReg : plan.Inner;
        if (!single) words.AddRange([longLatch ? 0x6600 : 0x51C8 | counter, 0]);
        int more = -1;
        if (runtimeFlat && !longLatch)
        {
            // DBRA leaves $ffff in the low word. Borrow from the high
            // word to start another 65536 iterations, or exit on carry.
            words.AddRange([0x4240 | counter, 0x5380 | counter]);
            more = Branch(0x6400);
        }
        if (!partial && word) words.Add(0x3000 | mode);
        if (tail)
        {
            if (partial)
            {
                // DBRA preserves bit 30 (the original byte remainder).
                words.Add(0xD080 | plan.Inner << 9 | plan.Inner);
                skipByte = Branch(0x6A00);
            }
            words.Add(move);
        }
        int advance = begin + 2 * words.Count;
        words.AddRange(plan.Advances);
        int outerLatch = begin + 2 * words.Count;
        if (!flatten) words.AddRange([0x51C8 | plan.Outer, 0]);
        int delta = begin + 2 * words.Count - exit;
        string row = skipByte < 0 ? initial.Target : $"generated:row:{begin:X}";
        if (delta >= 0 && !wide || skipByte >= 0 && _buffer.Labels.ContainsKey(row)) return false;

        _assembler.RetireLoopAlignments(begin, exit, flatten ? null : row, single ? null : repeat.Target);
        MoveLabelsToOffset(begin + 2, exit, begin);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(stop);
        _buffer.Branches.Remove(rowEnd);
        _buffer.Branches.Remove(repeat);
        if (toTest is { } entry) _buffer.Branches.Remove(entry);
        if (delta > 0) _buffer.InsertBytes(begin + 2, delta);
        if (rowGuard >= 0) _buffer.Branches.Add(new(rowGuard, stop.Target));
        if (columnGuard >= 0) _buffer.Branches.Add(new(columnGuard, stop.Target));
        _buffer.Labels[repeat.Target] = elementOffset;
        _buffer.Labels[rowEnd.Target] = partial ? innerLatch : advance;
        if (skipWord >= 0) _buffer.Branches.Add(new(skipWord, rowEnd.Target));
        if (enter >= 0) _buffer.Branches.Add(new(enter, rowEnd.Target));
        if (skipByte >= 0)
        {
            _assembler.AddGeneratedBranchLabel(row, rowOffset);
            _referencedLabelNames.Add(row);
            _unrelocatableLabelNames.Add(row);
            _buffer.Labels[initial.Target] = advance;
            _buffer.Branches.Add(new(skipByte, initial.Target));
        }
        else _buffer.Labels[row] = rowOffset;
        if (!single) _buffer.Branches.Add(new(innerLatch, repeat.Target, CanRelaxToShort: longLatch));
        if (more >= 0) _buffer.Branches.Add(new(more, repeat.Target));
        if (!flatten) _buffer.Branches.Add(new(outerLatch, row, CanRelaxToShort: false));
        int at = begin;
        foreach (int opcode in words) { _buffer.WriteWord(at, opcode); at += 2; }
        if (delta < 0) _buffer.RemoveBytes(at, -delta);
        return true;

        void Seed(int reg, int count)
        {
            if (count <= 128) words.Add(0x7000 | reg << 9 | (count - 1));
            else words.AddRange([0x303C | reg << 9, count - 1]);
        }

        int Guard(int reg)
        {
            if (reg < 0) return -1;
            words.Add(0x5340 | reg);
            return Branch(0x6500);
        }

        int Branch(int opcode)
        {
            int branch = begin + 2 * words.Count;
            words.AddRange([opcode, 0]);
            return branch;
        }
    }

    private sealed record RowPlan(List<int> Setup, List<int> Advances, int Operation, int Outer, int Inner,
        bool EvenPitch, int? Literal, int ProtectedData);

    // Value = base + x * column stride + y * row stride + constant. Register
    // numbers 8..14 name An. Only add an unscaled base to an affine offset.
    private readonly record struct RowValue(int Base, int X, int Y, int Constant, int Factor = -1)
    {
        public bool Literal => Base == -1 && X == 0 && Y == 0;
        public RowValue Times(int n) => new(-1, X * n, Y * n, Constant * n, Factor);
        public RowValue Plus(RowValue other) =>
            new(Math.Max(Base, other.Base), X + other.X, Y + other.Y, Constant + other.Constant,
                Y == 0 ? other.Factor : Factor);
    }

    private RowPlan? PlanRows(IReadOnlyList<M68kEmittedInstruction> code, int update, int increment,
        int body, int latch, int x, int y, RowCounts counts, int controls, int live, int start,
        M68kInstructionDataflow flow, bool savedBounds = false)
    {
        int last = code[latch - 1].Opcode;
        bool addressSum = latch >= body + 2 && (last & 0xF1F8) == 0xD1C0 &&
            (code[latch - 2].Opcode & 0xFFF8) == (0x2030 | (last & 7) << 9);
        bool indexedSum = (last & 0xF1F8) == 0xD0B0;
        bool sum = indexedSum || (last & 0xF1F8) == 0xD090;
        bool indexedStore = (last & 0xF1F8) is 0x1180 or 0x3180;
        if (!sum && !addressSum && !indexedStore && (last & 0xF1F8) is not (0x1080 or 0x2080 or 0x3080)) return null;
        int width = sum || addressSum || last >> 12 == 2 ? 4 : last >> 12 == 3 ? 2 : 1;
        int value = sum ? last >> 9 & 7 : last & 7;
        bool copy = !sum && latch >= body + 2 &&
            (code[latch - 2].Opcode & 0xFFC0) == ((last & 0xF000) | value << 9);
        int finish = latch - (copy || addressSum ? 2 : 1);
        if (indexedStore && copy && code[latch - 1].ExtensionWord >> 12 == value) return null;
        int indices = (1 << x) | (1 << y);
        int written = controls, bases = 0, cursors = 0, updated = 0;
        // A narrow register copy immediately before the store only
        // transports the fill value. It is not a second memory access.
        if (copy && (code[finish].Opcode & 0x38) == 0)
        {
            if ((indices & (1 << value)) != 0) return null;
            written |= 1 << value;
            value = code[finish].Opcode & 7;
            copy = false;
        }
        int? literal = null;
        bool evenPitch = true;
        var setup = new List<int>();
        var advances = new List<int>();
        var gaps = new List<(int Cursor, int Bytes, int Factor)>();
        var regs = new RowValue[16];
        var pitch = new int[16];
        var pitchRegisters = new Dictionary<int, int>();
        Reset();
        // Only constant advances or copies from stable pitch registers.
        for (int i = update; i < increment; i++)
        {
            int op = code[i].Opcode, dst = op >> 9 & 7, src = op & 7;
            if ((op & 0xF1F8) is 0xD080 or 0xD1C0)
            {
                if ((op & 0x100) != 0) dst += 8;
                if (((written | live | updated) & (1 << dst)) != 0) return null;
                if (!regs[src].Literal)
                {
                    if (counts.ColumnReg < 0 || width != 1 || regs[src].Base is < 0 or >= 8 ||
                        regs[src].X != 0 || regs[src].Y != 0 || regs[src].Constant != 0) return null;
                    pitchRegisters.Add(dst, regs[src].Base);
                    bases |= 1 << regs[src].Base;
                }
                pitch[dst] = regs[src].Constant;
                updated |= 1 << dst;
            }
            else if (!Calculate(op, (op & 0xF1F8) != 0x2000 || counts.ColumnReg < 0)) return null;
        }
        Reset();
        regs[x] = new(-1, 1, 0, 0);
        regs[y] = new(-1, 0, 1, 0);
        for (int i = body; i < finish; i++)
        {
            if (IsChannelMultiply(code[i]))
            {
                // MULS.L D1,D0 computes the low 32 bits of y * pitch.
                // Only a constant or an unchanged input can be a row pitch.
                if (regs[0] != new RowValue(-1, 0, 1, 0) || ((indices | updated) & 1) != 0) return null;
                int stride = regs[1].Base;
                if (regs[1].Literal) regs[0] = regs[0].Times(regs[1].Constant);
                else if (stride is >= 0 and < 8 && regs[1] == new RowValue(stride, 0, 0, 0) &&
                    (updated & (1 << stride)) == 0)
                {
                    bases |= 1 << stride;
                    regs[0] = new(-1, 0, 1, 0, stride);
                }
                else return null;
                written |= 1;
            }
            else if (i + 13 <= finish && IsRowProduct(code, i, y, out int factor))
            {
                if ((indices & 15) != 0 || factor < 4 || ((written | updated) & (1 << factor)) != 0)
                    return null;
                bases |= 1 << factor;
                written |= 15;
                regs[0] = new(-1, 0, 1, 0, factor);
                regs[1] = regs[2] = regs[3] = new(15, 0, 0, 0);
                i += 12;
            }
            else if (i == finish - 1 && !copy && width < 4 &&
                code[i].Opcode == (0x203C | value << 9) && code[i].Length == 6)
            {
                if (((indices | updated) & (1 << value)) != 0) return null;
                regs[value] = new(-1, 0, 0, unchecked((int)code[i].ExtensionLong));
                written |= 1 << value;
            }
            else if (!Calculate(code[i].Opcode, false)) return null;
        }

        int dest = addressSum ? code[finish].Opcode & 7 : sum ? last & 7 : last >> 9 & 7;
        int cursor = addressSum ? LoadCursor(code[finish]) :
            indexedStore || indexedSum ? IndexedCursor(code[latch - 1], dest) : Cursor(regs[8 + dest], dest);
        if (cursor < 0) return null;
        int operation;
        if (addressSum)
        {
            int acc = last >> 9 & 7;
            if (acc == 7 || ((written | updated | bases | cursors) & (1 << (acc + 8))) != 0 ||
                (indices & (1 << value)) != 0) return null;
            written |= 1 << value;
            operation = 0xD1D8 | acc << 9 | cursor;
        }
        else if (sum)
        {
            if (((written | updated | bases) & (1 << value)) != 0) return null;
            operation = 0xD098 | value << 9 | cursor;
        }
        else
        {
            operation = (last & 0xF000) | cursor << 9 | 0xC0;
            if (copy)
            {
                int source = LoadCursor(code[finish]);
                if (source < 0 || (indices & (1 << value)) != 0) return null;
                written |= 1 << value;
                operation |= 0x18 | source;
            }
            else
            {
                var fill = regs[value];
                if (fill.Literal) literal = fill.Constant;
                else
                {
                    if (fill.Base is < 0 or >= 8 || fill.X != 0 || fill.Y != 0 || fill.Constant != 0 ||
                        (updated & (1 << fill.Base)) != 0) return null;
                    value = fill.Base;
                    bases |= 1 << value;
                }
                operation |= value;
            }
        }
        if (savedBounds && (!copy || (counts.Mask & bases) != 0)) return null;
        if ((updated & ~bases) != 0 || (written & (live | bases | (savedBounds ? 0 : counts.Mask))) != 0 ||
            (counts.Mask & updated) != 0 || !copy && !addressSum && (counts.Mask & (1 << value)) != 0) return null;
        int available = written & 255 & ~counts.Mask;
        if (savedBounds)
        {
            // Once setup has copied the bases into An, their dead data
            // registers are available for the precomputed row advances.
            foreach (int move in setup) available |= 1 << (move & 7);
            foreach (var gap in gaps)
                if (gap.Factor >= 0) available &= ~(1 << gap.Factor);
            available &= ~live;
        }
        if (!copy && !addressSum) available &= ~(1 << value);
        int outer = counts.RowReg >= 0 ? counts.RowReg : TakeRegister();
        int inner = TakeRegister();
        if (outer < 0 || inner < 0) return null;
        int protectedData = (live & 255) | counts.Mask | (1 << inner);
        int usedPitches = 0, constantGap = -1, constantPitch = 0;
        foreach (var (an, bytes, factor) in gaps)
        {
            // Form (pitch - columns) * width once. Long arithmetic keeps
            // negative gaps and widths above 32767 exact. Cursors with
            // the same pitch can also share its computed gap.
            // The straight-line prefix already wrote this pitch register.
            // Reuse it after the last input use, including explicit pointer
            // advances. Never overwrite a surviving sum or fill operand.
            bool reuse = factor >= 2 && (copy || addressSum || factor != value) &&
                ((controls | counts.Mask | live) & (1 << factor)) == 0 &&
                HasUnsignedWordBound(code, start, factor, flow, out _, 20);
            int gap = reuse ? factor : TakeRegister();
            if (gap < 0 || bytes % width != 0 || bytes / width is < -128 or > 127) return null;
            if (reuse && (usedPitches & (1 << gap)) != 0)
            {
                advances.Add(0xD1C0 | an << 9 | gap);
                continue;
            }
            // The column term is identical for both cursors. Reuse an
            // equal constant gap, or add the pitch difference in bytes
            // to the already scaled gap. Keep both inputs in full width.
            if (factor < 0 && constantGap >= 0)
            {
                int difference = bytes - constantPitch;
                if (difference == 0)
                {
                    advances.Add(0xD1C0 | an << 9 | constantGap);
                    continue;
                }
                if (width > 1 && difference is >= -128 and <= 127 && _cpu != M68kCpuTarget.M68020)
                {
                    protectedData |= 1 << gap;
                    setup.Add(0x7000 | gap << 9 | (difference & 255));
                    setup.Add(0xD080 | gap << 9 | constantGap);
                    advances.Add(0xD1C0 | an << 9 | gap);
                    continue;
                }
            }
            if (factor < 0)
            {
                constantGap = gap;
                constantPitch = bytes;
            }
            protectedData |= 1 << gap;
            if (reuse) usedPitches |= 1 << gap;
            else setup.Add(factor >= 0 ? 0x2000 | gap << 9 | factor : 0x7000 | gap << 9 | (bytes / width & 255));
            setup.Add(0x9080 | gap << 9 | counts.ColumnReg);
            if (width == 2) setup.Add(0xD080 | gap << 9 | gap);
            if (width == 4) setup.Add(0xE588 | gap);
            advances.Add(0xD1C0 | an << 9 | gap);
        }
        return new(setup, advances, operation, outer, inner, evenPitch, literal, protectedData);

        int TakeRegister()
        {
            if (available == 0) return -1;
            int reg = System.Numerics.BitOperations.TrailingZeroCount((uint)available);
            available &= available - 1;
            return reg;
        }

        int LoadCursor(M68kEmittedInstruction load)
        {
            int src = load.Opcode & 7;
            if ((load.Opcode & 0x38) == 0x30) return IndexedCursor(load, src);
            return (load.Opcode & 0x38) == 0x10 ? Cursor(regs[8 + src], src) : -1;
        }

        int IndexedCursor(M68kEmittedInstruction op, int reg)
        {
            if (op.Length != 4 || (op.ExtensionWord & 0x89FF) != 0x0800) return -1;
            var address = regs[8 + reg];
            var offset = regs[op.ExtensionWord >> 12];
            if (offset.Base != -1 || address.Y != 0 && offset.Y != 0 && address.Factor != offset.Factor) return -1;
            int scale = op.ExtensionWord >> 9 & 3;
            if (scale != 0 && _cpu == M68kCpuTarget.M68000) return -1;
            return Cursor(address.Plus(offset.Times(1 << scale)), reg);
        }

        void Reset()
        {
            for (int i = 0; i < regs.Length; i++) regs[i] = new(i, 0, 0, 0);
        }

        bool Calculate(int op, bool constantsOnly)
        {
            int dst = op >> 9 & 7, src = op & 7;
            RowValue result;
            if ((op & 0xF100) == 0x7000) result = new(-1, 0, 0, (sbyte)op);
            else if ((op & 0xF1F8) == 0xC0C0 && regs[src].Literal && regs[dst].Literal)
                result = new(-1, 0, 0, unchecked((ushort)regs[src].Constant * (ushort)regs[dst].Constant));
            else if (constantsOnly) return false;
            else if ((op & 0xF1F0) is 0x2000 or 0x2040)
            {
                if ((op & 0x40) != 0) dst += 8;
                result = regs[op & 15];
            }
            else if ((op & 0xF1F8) is 0xD080 or 0xD1C0)
            {
                if ((op & 0x100) != 0) dst += 8;
                if (regs[dst].Base >= 0 && regs[src].Base >= 0 ||
                    regs[dst].Y != 0 && regs[src].Y != 0 && regs[dst].Factor != regs[src].Factor) return false;
                result = regs[dst].Plus(regs[src]);
            }
            else if ((op & 0xF1F8) == 0xE188 && regs[src].Base == -1)
            {
                int shift = dst == 0 ? 8 : dst;
                dst = src;
                result = regs[src].Times(1 << shift);
            }
            else return false;
            if (dst == 15 || ((indices | updated) & (1 << dst)) != 0) return false;
            written |= 1 << dst;
            regs[dst] = result;
            return true;
        }

        int Cursor(RowValue access, int original)
        {
            int reg = access.Base;
            if (reg is < 0 or >= 15 || access.X != width || access.Constant != 0 || original == 7) return -1;
            int an = reg < 8 ? original : reg - 8;
            if (((cursors | live) & (1 << (an + 8))) != 0) return -1;
            bases |= 1 << reg;
            cursors |= 1 << (an + 8);
            if (reg < 8) setup.Add(0x2040 | an << 9 | reg);
            // The opt-in guarantees an even base. Prove alignment again
            // for subsequent rows, including packed runtime byte rows.
            int factor = pitchRegisters.GetValueOrDefault(reg, access.Factor);
            evenPitch &= factor < 0 ? ((access.Y + pitch[reg]) & 1) == 0 :
                width != 1 || factor == counts.ColumnReg && (counts.ColumnMask & 1) == 0;
            if (counts.ColumnReg >= 0)
            {
                if (pitchRegisters.TryGetValue(reg, out int stride))
                {
                    if (access.Y != 0 || (updated & (1 << stride)) != 0) return -1;
                    if (stride != counts.ColumnReg) gaps.Add((an, 0, stride));
                    return an;
                }
                if (access.Factor >= 0 && (access.Y != width || pitch[reg] != 0)) return -1;
                if (access.Factor != counts.ColumnReg)
                    gaps.Add((an, access.Factor >= 0 ? 0 : access.Y + pitch[reg], access.Factor));
                return an;
            }
            int skip = access.Y + pitch[reg] - counts.Columns * width;
            if (access.Factor >= 0 || skip is < 0 or > short.MaxValue) return -1;
            SkipPadding(advances, an, skip);
            return an;
        }
    }

    // The full 32-bit multiply emitted for y * pitch. Recognize the
    // complete product, including both cross terms, before removing it.
    private static bool IsRowProduct(IReadOnlyList<M68kEmittedInstruction> code, int i, int y, out int factor)
    {
        factor = code[i].Opcode & 7;
        if ((code[i].Opcode & 0xFFF8) != 0x2200 || code[i + 1].Opcode != (0x2000 | y)) return false;
        return IsLongProduct(code, i + 2);
    }

    private static bool IsLongProduct(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        ReadOnlySpan<ushort> product = [0x2400, 0x2601, 0x4842, 0x4843, 0xC4C1, 0xC6C0, 0xD443,
            0x4842, 0x4242, 0xC0C1, 0xD082];
        for (int j = 0; j < product.Length; j++)
            if (code[i + j].Opcode != product[j]) return false;
        return true;
    }
}
