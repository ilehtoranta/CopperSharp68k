/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // BRA test / store / increment / test / load, clamp / BRA store.
    private bool TryFoldClampedStream(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, M68kInstructionDataflow flow)
    {
        var jump = code[start + 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not { } target ||
            target <= code[start + 3].Offset || target - jump.Offset > 48 ||
            !TryGetBranch(jump.Offset, out var initial)) return false;
        int test = InstructionIndexAtOrAfter(code, target), at = test;
        if (test >= code.Count || code[test].Offset != target || code[test - 1].Opcode != (0x5280 | index) ||
            !ReadStreamStore(code, start + 2, test - 1, index, out var dst, out int value) ||
            !ReadScanLimit(code, start, index, ref at, flow, out int bound, out int count)) return false;
        var done = code[at++];
        int begin = code[start].Offset, store = code[start + 2].Offset;
        if ((done.Opcode & 0xFF00) is not (0x6C00 or 0x6400) || done.TargetOffset is not { } exit ||
            exit <= done.Offset || exit - done.Offset > 128 || !TryGetBranch(done.Offset, out var stop)) return false;
        int end = InstructionIndexAtOrAfter(code, exit), upper = end - 3;
        if (end >= code.Count || code[end].Offset != exit || upper < at + 3 ||
            code[upper].TargetOffset != store || !TryGetBranch(code[upper].Offset, out var pass) ||
            (code[end - 1].Opcode & 0xFF00) != 0x6000 || code[end - 1].TargetOffset != store ||
            !TryGetBranch(code[end - 1].Offset, out var back) ||
            !HasSingleLoopEntry(begin, exit, back, jump.Offset, code[end - 1].Offset) ||
            !ReadScanConstant(code[upper + 1], value, out int replacement) ||
            !TryStreamPointer(code, ref at, upper, index, out var src) || src.Offset != 0 || at >= upper)
            return false;
        List<BranchFixup> branches = [initial, stop, pass, back];
        var plan = new ArithmeticStream();
        int bases = (1 << src.Base) | (1 << dst.Base);
        for (int i = at; i < upper; i++)
            if (code[i].Kind == M68kInstructionKind.ConditionalBranch)
            {
                if (branches.Count != 4 || !TryGetBranch(code[i].Offset, out var lower)) return false;
                branches.Add(lower);
            }
        if (!ScanRegisters(code, start, end, index, test - 1, bound, flow, branches,
                out int live, out int written) || (written & (live | bases)) != 0) return false;
        int counter = bound >= 0 && ((live | bases) & (1 << bound)) == 0 ? bound : index;

        if (branches.Count == 5)
        {
            if (src.Stride is not (2 or 4) || (code[upper].Opcode & 0xFF00) != 0x6F00 ||
                !PlanRangeClamp(code, at, upper, src, dst, value, replacement, live,
                    branches[4], pass, plan, written & 255 & ~(1 << value | 1 << counter))) return false;
        }
        else if (!PlanByteSaturation(code, at, upper, src, dst, value, replacement,
            live, written, pass, plan, index, ref bases)) return false;
        if (counter != index && (bases & (1 << counter)) != 0) return false;
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, initial.Target, stop.Target, branches);
    }

    private bool PlanRangeClamp(IReadOnlyList<M68kEmittedInstruction> code, int at, int upper,
        StreamPointer src, StreamPointer dst, int value, int high, int live,
        BranchFixup lower, BranchFixup pass, ArithmeticStream plan, int free)
    {
        int raw = code[at].Opcode >> 9 & 7;
        if (code[at++].Opcode != (StreamMove(src.Stride) | raw << 9 | src.LoadMode)) return false;
        if (raw != value && code[at++].Opcode != (0x2000 | value << 9 | raw)) return false;
        bool word = src.Stride == 2;
        if (word && code[at++].Opcode != (0x48C0 | value)) return false;
        int branch = at;
        while (branch < upper && code[branch].Offset != lower.OpcodeOffset) branch++;
        if (branch + 2 >= upper || (code[branch].Opcode & 0xFF00) != 0x6C00 ||
            code[branch].TargetOffset != code[branch + 2].Offset ||
            !ReadScanConstant(code[branch + 1], value, out int low) ||
            low > high || word && (low < short.MinValue || high > short.MaxValue) ||
            !CompareLimit(code, at, branch, value, low, flagsFromLoad: true) ||
            !CompareLimit(code, branch + 2, upper, value, high)) return false;

        int used = live >> 8, bases = (1 << src.Base) | (1 << dst.Base);
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        bool inPlace = src.Base == dst.Base && src.Stride == dst.Stride;
        int write = inPlace ? read : AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return false;
        var body = plan.Body;
        body.Add(StreamMove(src.Stride) | value << 9 | 0x18 | read);
        if (low == 0 && (high == 255 && dst.Stride == 1 || high == 65535 && dst.Stride == 2))
        {
            // BLS accepts all in-range values. Outside the range the
            // signed comparison distinguishes a negative input from one
            // above the limit, including subtraction overflow at INT_MIN.
            Compare(high);
            int inside = plan.Branch(3);
            body.Add(0x5CC0 | value); // SGE
            if (dst.Stride == 2) body.Add(0x4880 | value);
            plan.Join(inside, pass.Target);
        }
        else if (free != 0 && (word
            ? low == sbyte.MinValue && high == sbyte.MaxValue && dst.Stride == 1 &&
                _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020
            : low == short.MinValue && high == short.MaxValue && dst.Stride == 2))
        {
            // The input fits exactly if sign-extending the low part
            // reproduces it. Only reuse a register written by the old loop.
            int temp = TakeStreamData(ref free, 1 << (code[upper - 1].Opcode & 7));
            body.Add(StreamMove(src.Stride) | temp << 9 | value);
            body.Add((word ? 0x4880 : 0x48C0) | temp);
            body.Add((word ? 0xB040 : 0xB080) | value << 9 | temp);
            int fits = plan.Branch(7);
            // Outside the range, SGE distinguishes both sides even
            // when the comparison overflowed. Flip the output sign bit.
            body.Add(0x5CC0 | value);
            if (!word) body.Add(0x4880 | value);
            body.Add((word ? 0x0A00 : 0x0A40) | value);
            body.Add(word ? 0x80 : 0x8000);
            plan.Join(fits, pass.Target);
        }
        else
        {
            if (low != 0) Compare(low);
            int above = plan.Branch(12);
            Replace(low);
            plan.Join(above, lower.Target);
            Compare(high);
            int below = plan.Branch(15);
            Replace(high);
            plan.Join(below, pass.Target);
        }
        if (word && dst.Stride == 4) body.Add(0x48C0 | value);
        body.Add(StreamMove(dst.Stride) | write << 9 | (inPlace ? 0x140 : 0xC0) | value);
        if (inPlace) body.Add(-dst.Stride & 65535);
        return true;

        void Compare(int limit)
        {
            body.Add((word ? 0x0C40 : 0x0C80) | value);
            if (!word) body.Add(limit >> 16 & 65535);
            body.Add(limit & 65535);
        }

        void Replace(int limit)
        {
            if (word && limit is < -128 or > 127) body.AddRange([0x303C | value << 9, limit & 65535]);
            else LoadScanConstant(body, value, limit);
        }
    }

    private static bool CompareLimit(IReadOnlyList<M68kEmittedInstruction> code, int at, int end,
        int value, int limit, bool flagsFromLoad = false, int zeroHigh = -1)
    {
        if (at == end) return flagsFromLoad && limit == 0;
        if (at > end) return false;
        var op = code[at];
        if (at + 1 == end)
            return op.Opcode == (0x0C80 | value) && (int)op.ExtensionLong == limit ||
                limit == 0 && op.Opcode == (0x4A80 | value);
        if (at + 2 != end) return false;
        int temp = op.Opcode >> 9 & 7, cmp = code[at + 1].Opcode;
        if (temp == value || !(ReadScanConstant(op, temp, out int n) && n == limit ||
            temp == zeroHigh && op.Opcode == (0x303C | temp << 9) && op.ExtensionWord == limit)) return false;
        return cmp == (0xB080 | value << 9 | temp) || limit == 0 && cmp == (0x4A80 | value);
    }

    private static bool PlanByteSaturation(IReadOnlyList<M68kEmittedInstruction> code, int at, int upper,
        StreamPointer src, StreamPointer dst, int value, int limit, int live, int written,
        BranchFixup pass, ArithmeticStream plan, int index, ref int bases)
    {
        bool add = limit == 255;
        if (src.Stride != 1 || dst.Stride != 1 || at + 3 >= upper ||
            (add ? (code[upper].Opcode & 0xFF00) != 0x6F00 :
                limit != 0 || (code[upper].Opcode & 0xFF00) != 0x6C00) ||
            code[at++].Opcode != (0x7000 | value << 9) ||
            code[at++].Opcode != (0x1000 | value << 9 | src.LoadMode)) return false;
        StreamPointer second = default;
        int reg = code[at].Opcode >> 9 & 7;
        bool constant = ReadScanConstant(code[at], reg, out int amount);
        if (constant)
        {
            if (amount is < 0 or > 255) return false;
            at++;
        }
        else
        {
            if (!TryStreamPointer(code, ref at, upper, index, out second) || at + 2 >= upper ||
                second.Stride != 1 || second.Offset != 0 || (second.Temp & (1 << value)) != 0 ||
                (written & (1 << second.Base)) != 0) return false;
            bases |= 1 << second.Base;
            reg = code[at].Opcode >> 9 & 7;
            if (code[at++].Opcode != (0x7000 | reg << 9) ||
                code[at++].Opcode != (0x1000 | reg << 9 | second.LoadMode)) return false;
        }
        if (reg == value || at >= upper) return false;
        int op = code[at++].Opcode, expected = (add ? 0xD000 : 0x9000) | value << 9 | reg;
        if (op != (expected | 0x80) && !(add && op == (expected | 0x40)) ||
            !CompareLimit(code, at, upper, value, limit, zeroHigh: reg)) return false;
        int used = live >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        int other = constant ? 0 : AllocateStreamCursor(second, bases, second.Scratch, ref used, plan.Setup);
        int write = AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || other < 0 || write < 0) return false;
        if (constant) LoadScanConstant(plan.Setup, reg, (sbyte)amount);
        // ADD.B carry means >255. SUB.B borrow means <0. The low
        // eight bits already equal the result on the common path.
        plan.Body.Add(0x1018 | value << 9 | read);
        plan.Body.Add(constant ? expected : (add ? 0xD018 : 0x9018) | value << 9 | other);
        int fits = plan.Branch(4);
        plan.Body.Add((add ? 0x70FF : 0x7000) | value << 9);
        plan.Join(fits, pass.Target);
        plan.Body.Add(0x10C0 | write << 9 | value);
        return true;
    }
}
