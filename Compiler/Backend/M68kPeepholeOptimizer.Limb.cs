/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A word-length count supplies a useful X seed. SUBQ.W #1 clears
    // X on every nonempty path. MOVE, MOVEA and DBRA preserve it until
    // the next ADDX, SUBX or ROXR. The original zero result survives
    // the empty path and collects the outgoing bit on the other path.
    private bool TryFoldLimbLoop(IReadOnlyList<M68kEmittedInstruction> code, int start, int index,
        M68kInstructionDataflow flow)
    {
        if (start == 0 || (code[start - 1].Opcode & 0xF1FF) != 0x7000) return false;
        int result = code[start - 1].Opcode >> 9 & 7;
        if (index == result) return false;
        int test = start + 1;
        bool bottom = (code[test].Opcode & 0xFF00) == 0x6000;
        if (bottom)
        {
            if (code[test].TargetOffset is not int target || target <= code[test].Offset ||
                target - code[test].Offset > 128) return false;
            test = InstructionIndexAtOrAfter(code, target);
            if (test >= code.Count || test < start + 10 || code[test].Offset != target) return false;
        }
        int at = test;
        if (!ReadScanLimit(code, start, index, ref at, flow, out int bound, out _) || bound < 0 ||
            bound == result || !PreservesSamples(code, test, at, 1 << result, flow)) return false;
        int stop = at++;
        if ((code[stop].Opcode & 0xFF00) != 0x6C00 || code[stop].TargetOffset is not int exit ||
            exit <= code[stop].Offset || exit - code[stop].Offset > 144) return false;
        int end = InstructionIndexAtOrAfter(code, exit), first = bottom ? start + 2 : at;
        int step = bottom ? test - 1 : end - 2;
        if (end >= code.Count || code[end].Offset != exit || step - first < 9 ||
            bottom && end != at + 2 || code[step].Opcode != (0x5280 | index) ||
            (code[end - 1].Opcode & 0xFF00) != 0x6000 ||
            code[end - 1].TargetOffset != code[bottom ? first : test].Offset ||
            !TryGetBranch(code[stop].Offset, out var done) || !TryGetBranch(code[end - 1].Offset, out var back))
            return false;
        int carry = result;
        List<BranchFixup> branches = [done, back];
        if (bottom)
        {
            carry = code[at].Opcode >> 9 & 7;
            if (code[at].Opcode != (0x2000 | carry << 9 | result) || carry == result ||
                !TryGetBranch(code[start + 1].Offset, out var entry)) return false;
            branches.Add(entry);
        }
        at = first;
        if (!ReadLimb(code, ref at, step, index, out var x) ||
            x.Pointer.Stride is not (2 or 4) || bottom && x.Value != result ||
            !PreservesSamples(code, first, at, 1 << carry, flow)) return false;
        int width = x.Pointer.Stride, second = at;
        if (!TryStreamPointer(code, ref at, step, index, out var p) || p.Stride != width ||
            p.Offset != 0 || at >= step ||
            !PreservesSamples(code, second, at, (1 << x.Value) | (1 << carry), flow)) return false;
        bool arithmetic = (code[at].Opcode & 0xF1FF) == (StreamMove(width) | p.LoadMode) ||
            width == 2 && (code[at].Opcode & 0xF1FF) == 0x7000;
        bool reverse;
        int flag1 = -1, flag2 = -1;
        if (!arithmetic)
        {
            if (!bottom || p.Scratch == 0 || !MatchLimbShift(code, at, step, p, result, carry, out reverse))
                return false;
        }
        else
        {
            if (!ReadStreamSample(code, ref at, step, p, out var y) || y.Signed ||
                !PreservesSamples(code, second, at, (1 << x.Value) | (1 << carry), flow)) return false;
            if (width == 2)
            {
                if (!bottom || !MatchWordCarry(code, at, step, index, x, y.Value, carry, out reverse)) return false;
            }
            else if (bottom || !MatchLongCarry(code, at, step, index, x, y.Value, carry,
                out reverse, out flag1, out flag2)) return false;
        }
        int begin = code[start].Offset, seed = code[start - 1].Offset;
        if (!code[start - 1].IsDecoded || seed + 2 != begin || HasInternalLabel(code[start - 1]) ||
            HasAddressFixup(code[start - 1]) ||
            _assembler.TryGetInstructionEffects(seed, out _) || HasNamedEntry(seed, exit) ||
            !HasSingleLoopEntry(seed, exit, back, begin, back.OpcodeOffset) ||
            !ScanRegisters(code, start, end, index, step, bound, flow, branches,
                out int live, out int written, flag1, flag2)) return false;
        int bases = (1 << x.Pointer.Base) | (1 << p.Base);
        if ((written & (bases | (live & ~(1 << result)))) != 0) return false;

        var plan = new ArithmeticStream();
        int used = live >> 8;
        var src = arithmetic ? p : x.Pointer;
        var dst = arithmetic ? x.Pointer : p;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        int write = AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return false;
        int free = written & 255 & ~(live | bases | (1 << result) | (1 << bound));
        int counter = ((live | bases) & (1 << bound)) == 0 ? bound : TakeStreamData(ref free, written);
        int value = TakeStreamData(ref free, written);
        if (counter < 0 || value < 0) return false;
        int move = StreamMove(width), size = width == 2 ? 0x40 : 0x80;
        if (arithmetic)
        {
            int other = TakeStreamData(ref free, written);
            if (other < 0) return false;
            plan.Body.Add(move | value << 9 | 0x10 | write);
            plan.Body.Add(move | other << 9 | 0x18 | read);
            plan.Body.Add((reverse ? 0x9100 : 0xD100) | size | value << 9 | other);
        }
        else
        {
            plan.Body.Add(move | value << 9 | 0x18 | read);
            plan.Body.Add(reverse ? 0xE210 | size | value : 0xD100 | size | value << 9 | value);
        }
        plan.Body.Add(move | write << 9 | 0xC0 | value);
        plan.Finish = !arithmetic && reverse ? 0xE210 | size | result : 0xD100 | result << 9 | result;
        return EmitArithmeticStream(begin, exit, counter, bound, 0, plan, back.Target, done.Target, branches);
    }

    private bool ReadLimb(IReadOnlyList<M68kEmittedInstruction> code, ref int at, int end,
        int index, out StreamSample sample)
    {
        sample = default;
        return TryStreamPointer(code, ref at, end, index, out var p) &&
            ReadStreamSample(code, ref at, end, p, out sample) && !sample.Signed;
    }

    private static bool MatchWordCarry(IReadOnlyList<M68kEmittedInstruction> code, int at, int end,
        int index, StreamSample x, int y, int carry, out bool sub)
    {
        sub = (code[at].Opcode & 0xF000) == 0x9000;
        int value = x.Value, op = (sub ? 0x9080 : 0xD080) | value << 9;
        if (at + 2 >= end || code[at++].Opcode != (op | y) || code[at++].Opcode != (op | carry) ||
            !TryStreamPointer(code, ref at, end, index, out var dst) || dst.Scratch == 0 ||
            dst.Stride != 2 || dst.Base != x.Pointer.Base || dst.Offset != 0 ||
            (dst.Temp & (1 << value)) != 0 || end - at != (sub ? 6 : 4)) return false;
        int tmp = code[at].Opcode >> 9 & 7;
        var body = new RunBody(code, at);
        return body.Match(0, 0x3000 | tmp << 9 | value, 0x3080 | dst.Cursor << 9 | tmp,
                0x4240 | value, 0x4840 | value) &&
            (!sub || tmp != value && body.Match(4, 0x7001 | tmp << 9, 0xC080 | value << 9 | tmp));
    }

    private static bool MatchLimbShift(IReadOnlyList<M68kEmittedInstruction> code, int at, int end,
        StreamPointer dst, int value, int carry, out bool right)
    {
        right = false;
        if (at + 6 > end) return false;
        int tmp = code[at].Opcode >> 9 & 7;
        bool word = dst.Stride == 2;
        var b = new RunBody(code, at);
        if (!RunBody.Distinct(tmp, value, carry) ||
            !b.Match(3, (word ? 0x3080 : 0x2080) | dst.Cursor << 9 | tmp)) return false;
        right = b[1].Opcode == (0xE288 | tmp);
        int shift = right ? 0xE288 | tmp : (word ? 0xE348 : 0xE388) | tmp;
        if (!right && !word && b[1].Opcode == (0xD080 | tmp << 9 | tmp)) shift = b[1].Opcode;
        if (!b.Match(0, (word && !right ? 0x3000 : 0x2000) | tmp << 9 | value,
            shift, (word ? 0x8040 : 0x8080) | tmp << 9 | carry)) return false;

        // The carried bit is either 0/1 or already in the top position.
        // Later targets can use repeated immediate shifts by 8 and 7
        // instead of the 68000 SWAP sequence.
        if (right && !b.Match(4, 0x7001 | tmp << 9, 0xC080 | value << 9 | tmp)) return false;
        int tail = right ? 6 : 4;
        int byEight = (right ? 0xE188 : 0xE088) | value;
        if (end - at == tail + (word ? 2 : 4) &&
            (word || b.Match(tail, byEight, byEight)) &&
            b.Match(end - at - 2, byEight, byEight | 0xE00)) return true;
        if (right)
        {
            if (word) return end - at == 9 && b.Match(6, 0x4840 | value, 0xE298 | value,
                0x0240 | value) && b[8].ExtensionWord == 0x8000;
            return end - at == 10 && b.Match(6, 0x4840 | value, 0x4240 | value, 0xE188 | value, 0xEF88 | value);
        }
        if (word) return end - at == 7 && b.Match(4, 0x4840 | value, 0xE398 | value, 0x0280 | value) &&
            b[6].ExtensionLong == 0x1FFFF;
        return end - at == 8 && b.Match(4, 0x4240 | value, 0x4840 | value, 0xE088 | value, 0xEE88 | value);
    }

    private bool MatchLongCarry(IReadOnlyList<M68kEmittedInstruction> code, int at, int end,
        int index, StreamSample x, int y, int carry, out bool sub, out int flag1, out int flag2)
    {
        sub = false;
        flag1 = flag2 = -1;
        if (end - at < 17) return false;
        var b = new RunBody(code, at);
        int a = x.Value, part = b.Dest(0), sum = b.Dest(2);
        sub = (b[1].Opcode & 0xF000) == 0x9000;
        int op = sub ? 0x9080 : 0xD080;
        int tmp = b.Dest(4), firstFlag = sub ? tmp : carry;
        if (!RunBody.Distinct(a, y, part, sum, carry) ||
            (sub ? !RunBody.Distinct(tmp, y, part, sum, carry) : tmp != y) ||
            !b.Match(0, 0x2000 | part << 9 | a, op | part << 9 | y,
                0x2000 | sum << 9 | part, op | sum << 9 | carry, 0x2000 | tmp << 9 | a,
                sub ? 0xB080 | tmp << 9 | y : 0xB080 | part << 9 | tmp)) return false;
        // Unsigned comparison of both partial operations. The two
        // canonical booleans are ORed into the next iteration's carry.
        at += 6;
        flag1 = at;
        if (!Boolean(ref at, firstFlag) || at + 2 >= end ||
            code[at++].Opcode != (0x2000 | y << 9 | part) ||
            code[at++].Opcode != (sub ? 0xB080 | y << 9 | carry : 0xB080 | sum << 9 | y)) return false;
        flag2 = at;
        if (!Boolean(ref at, y) || sub && (at >= end || code[at++].Opcode != (0x2000 | carry << 9 | tmp)))
            return false;
        if (at >= end || code[at++].Opcode != (0x8080 | carry << 9 | y) ||
            !TryScaledIndex(code, ref at, end, index, true, out int offset, out int scale, out int displacement) ||
            scale != 4 || displacement != 0 || offset >= 8 || offset == sum || offset == carry || at >= end) return false;
        int cursor = code[at].Opcode >> 9 & 7;
        if (cursor == 7) return false;
        if (at + 1 == end)
            return x.Pointer.Base == 8 + cursor && code[at].Opcode == (0x2180 | cursor << 9 | sum) &&
                code[at].ExtensionWord == (offset << 12 | 0x800);
        return at + 3 == end && code[at++].Opcode == (0x2040 | cursor << 9 | x.Pointer.Base) &&
            code[at++].Opcode == (0xD1C0 | cursor << 9 | offset) &&
            code[at].Opcode == (0x2080 | cursor << 9 | sum);

        bool Boolean(ref int pos, int reg) =>
            pos < end && code[pos++].Opcode == (0x55C0 | reg) &&
            ReadSampleExtension(code, ref pos, end, 1, reg) &&
            pos < end && code[pos++].Opcode == (0x4480 | reg);
    }
}
