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
            target <= jump.Offset || target - jump.Offset > 48 || !TryGetBranch(jump.Offset, out var initial))
            return false;
        int outer = InstructionIndexAtOrAfter(code, target);
        if (outer < start + 3 || outer >= code.Count || code[outer].Offset != target ||
            code[outer - 1].Opcode != (0x5280 | y)) return false;
        int pos = outer, controls = 1 << y;
        if (!ReadBound(y, out int rows)) return false;
        var done = code[pos++];
        if ((done.Opcode & 0xFF00) != 0x6C00 || done.TargetOffset is not { } exit ||
            exit <= done.Offset || exit - done.Offset > 128 || !TryGetBranch(done.Offset, out var stop) ||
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
        if (!ReadBound(x, out int columns) || pos >= end - 3) return false;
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
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var step) ||
                step.Effects.IsBarrier || step.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
        }

        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        if ((controls & live) != 0 ||
            PlanRows(code, start + 2, outer - 1, pos, end - 2, x, y, columns, controls, live)
                is not { } plan) return false;

        // Contiguous rows need just one DBRA if the total fits. Division
        // avoids overflowing on two independent 65,536-trip counts.
        bool flatten = plan.Advances.Count == 0 && rows <= 65536 / columns;
        var words = plan.Setup;
        if (!flatten) Seed(plan.Outer, rows);
        int rowOffset = begin + 2 * words.Count;
        Seed(plan.Inner, flatten ? rows * columns : columns);
        int elementOffset = begin + 2 * words.Count;
        words.Add(plan.Operation);
        int innerLatch = begin + 2 * words.Count;
        words.AddRange([0x51C8 | plan.Inner, 0]);
        words.AddRange(plan.Advances);
        int outerLatch = begin + 2 * words.Count;
        if (!flatten) words.AddRange([0x51C8 | plan.Outer, 0]);
        if (begin + 2 * words.Count >= exit) return false;

        MoveLabelsToOffset(begin + 2, exit, begin);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(stop);
        _buffer.Branches.Remove(rowEnd);
        _buffer.Branches.Remove(repeat);
        _buffer.Labels[initial.Target] = rowOffset;
        _buffer.Labels[repeat.Target] = elementOffset;
        _buffer.Labels[rowEnd.Target] = innerLatch + 4;
        _buffer.Branches.Add(new(innerLatch, repeat.Target, CanRelaxToShort: false));
        if (!flatten) _buffer.Branches.Add(new(outerLatch, initial.Target, CanRelaxToShort: false));
        int at = begin;
        foreach (int word in words) { _buffer.WriteWord(at, word); at += 2; }
        _buffer.RemoveBytes(at, exit - at);
        return true;

        void Seed(int reg, int count)
        {
            if (count <= 128) words.Add(0x7000 | reg << 9 | (count - 1));
            else words.AddRange([0x303C | reg << 9, count - 1]);
        }

        bool ReadBound(int counter, out int count)
        {
            count = 0;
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
            if (copy && (cmp.Opcode & 0xF1FF) == (0x5180 | temp))
            {
                count = cmp.Opcode >> 9 & 7;
                if (count == 0) count = 8;
                return true;
            }
            if (cmp.Opcode != (0x0C80 | counter) || counter >= 8) return false;
            count = (int)cmp.ExtensionLong;
            return count is > 0 and <= 65536;
        }
    }

    private sealed record RowPlan(List<int> Setup, List<int> Advances, int Operation, int Outer, int Inner);

    // Value = base + x * column stride + y * row stride + constant. Register
    // numbers 8..14 name An. Only add an unscaled base to an affine offset.
    private readonly record struct RowValue(int Base, int X, int Y, int Constant)
    {
        public bool Literal => Base == -1 && X == 0 && Y == 0;
        public RowValue Times(int n) => new(-1, X * n, Y * n, Constant * n);
        public RowValue Plus(RowValue other) =>
            new(Math.Max(Base, other.Base), X + other.X, Y + other.Y, Constant + other.Constant);
    }

    private static RowPlan? PlanRows(IReadOnlyList<M68kEmittedInstruction> code, int update, int increment,
        int body, int latch, int x, int y, int columns, int controls, int live)
    {
        int last = code[latch - 1].Opcode;
        bool sum = (last & 0xF1F8) == 0xD090;
        if (!sum && (last & 0xF1F8) is not (0x1080 or 0x2080 or 0x3080)) return null;
        int width = sum || last >> 12 == 2 ? 4 : last >> 12 == 3 ? 2 : 1;
        int value = sum ? last >> 9 & 7 : last & 7;
        bool copy = !sum && latch >= body + 2 &&
            (code[latch - 2].Opcode & 0xFFC0) == ((last & 0xF000) | value << 9);
        int finish = latch - (copy ? 2 : 1);
        int indices = (1 << x) | (1 << y);
        int written = controls, bases = 0, cursors = 0, updated = 0;
        var setup = new List<int>();
        var advances = new List<int>();
        var regs = new RowValue[16];
        var pitch = new int[16];
        Reset();
        // Explicit pointer increments must depend only on constants computed
        // in the row latch. No loop-carried scratch or observable final pointer.
        for (int i = update; i < increment; i++)
        {
            int op = code[i].Opcode, dst = op >> 9 & 7, src = op & 7;
            if ((op & 0xF1F8) is 0xD080 or 0xD1C0)
            {
                if ((op & 0x100) != 0) dst += 8;
                if (!regs[src].Literal || ((written | live | updated) & (1 << dst)) != 0) return null;
                pitch[dst] = regs[src].Constant;
                updated |= 1 << dst;
            }
            else if (!Calculate(op, true)) return null;
        }
        Reset();
        regs[x] = new(-1, 1, 0, 0);
        regs[y] = new(-1, 0, 1, 0);
        for (int i = body; i < finish; i++)
            if (!Calculate(code[i].Opcode, false)) return null;

        int dest = sum ? last & 7 : last >> 9 & 7;
        int cursor = Cursor(regs[8 + dest], dest);
        if (cursor < 0) return null;
        int operation;
        if (sum)
        {
            if (((written | updated | bases) & (1 << value)) != 0) return null;
            operation = 0xD098 | value << 9 | cursor;
        }
        else
        {
            operation = (last & 0xF000) | cursor << 9 | 0xC0;
            if (copy)
            {
                var load = code[finish];
                int src = load.Opcode & 7;
                var address = regs[8 + src];
                if ((load.Opcode & 0x38) == 0x30)
                {
                    if (load.Length != 4 || (load.ExtensionWord & 0x8FFF) != 0x0800) return null;
                    var offset = regs[load.ExtensionWord >> 12];
                    if (offset.Base != -1) return null;
                    address = address.Plus(offset);
                }
                else if ((load.Opcode & 0x38) != 0x10) return null;
                int source = Cursor(address, src);
                if (source < 0 || (indices & (1 << value)) != 0) return null;
                written |= 1 << value;
                operation |= 0x18 | source;
            }
            else
            {
                if (!regs[value].Literal || regs[value].Constant is < -128 or > 127) return null;
                setup.Add(0x7000 | value << 9 | (regs[value].Constant & 255));
                operation |= value;
            }
        }
        if ((updated & ~bases) != 0 || (written & (live | bases)) != 0) return null;
        int available = written & 255;
        if (!copy) available &= ~(1 << value);
        if (System.Numerics.BitOperations.PopCount((uint)available) < 2) return null;
        int outer = System.Numerics.BitOperations.TrailingZeroCount((uint)available);
        int inner = System.Numerics.BitOperations.TrailingZeroCount((uint)(available & (available - 1)));
        return new(setup, advances, operation, outer, inner);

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
                if (regs[dst].Base >= 0 && regs[src].Base >= 0) return false;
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
            int skip = access.Y + pitch[reg] - columns * width;
            if (skip is < 0 or > short.MaxValue) return -1;
            bases |= 1 << reg;
            cursors |= 1 << (an + 8);
            if (reg < 8) setup.Add(0x2040 | an << 9 | reg);
            SkipPadding(advances, an, skip);
            return an;
        }
    }
}
