/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Adjacent reductions can share a sample only with the caller's stable
    // RAM guarantee. Match both complete loops before changing either one.
    private readonly record struct Traversal(int End, int Index, int Bound, int Count,
        int Base, int Width, int Value, int Cursor, int Result, int Update);

    private bool TryFuseReadOnlyLoops(IReadOnlyList<M68kEmittedInstruction> code, M68kInstructionDataflow flow)
    {
        for (int i = 0; i + 19 < code.Count; i++)
        {
            int reg = code[i].Opcode & 7;
            var first = reg < 7 && code[i].Opcode == (0x91C8 | reg << 9 | reg)
                ? ReadRotatedTraversal(code, i, reg)
                : ReadTraversal(code, i);
            if (first is not { } a || ReadTraversal(code, a.End) is not { } b ||
                a.Index != b.Index || a.Value != b.Value || a.Bound != b.Bound || a.Count != b.Count ||
                a.Base != b.Base || a.Width != b.Width || b.Cursor >= 0 && a.Cursor != b.Cursor) continue;
            if (FuseTraversals(code, i, a, b, flow)) return true;
        }
        return false;
    }

    // The allocator sometimes uses an address index and parks the second
    // accumulator in the bound register during the first reduction. Verify
    // both sides of that exchange, including the zero-trip entry.
    private static Traversal? ReadRotatedTraversal(IReadOnlyList<M68kEmittedInstruction> code, int i, int address)
    {
        var b = new RunBody(code, i);
        if (!b.Branch(1, 0x6000, 11) || ReadTraversal(code, i + 17) is not { } next ||
            next.Bound < 0 || next.Width != 4 || next.Base < 8 || next.Result >= 8 ||
            next.Cursor >= 0 || next.Base == address + 8) return null;
        int index = address + 8, tmp = next.Value, result = b.Src(2);
        int saved = next.Result, bound = next.Bound, count = next.Index;
        if (!b.Match(2, 0x2000 | saved << 9 | result, 0x2000 | tmp << 9 | index,
                0xE588 | tmp, 0x2030 | tmp << 9 | (next.Base - 8), 0x2000 | result << 9 | saved,
                0x8080 | result << 9 | tmp, 0x5280 | index,
                0x2000 | saved << 9 | bound, 0x2000 | bound << 9 | count,
                0x2000 | tmp << 9 | index, 0xB080 | tmp << 9 | bound) ||
            b[5].ExtensionWord != (tmp << 12 | 0x800) || !b.Branch(13, 0x6C00, 17) ||
            !b.Match(14, 0x2000 | count << 9 | bound, 0x2000 | bound << 9 | saved) ||
            !b.Branch(16, 0x6000, 2)) return null;
        return next with { End = i + 17, Cursor = index, Result = result, Update = b[7].Opcode };
    }

    private static Traversal? ReadTraversal(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (i + 10 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return null;
        var b = new RunBody(code, i);
        int index = b.Dest(0), value = b.Dest(1), bound = -1, count = 0;
        if (b.Match(1, 0x2000 | value << 9 | index))
        {
            bound = b.Src(2);
            if (!b.Match(2, 0xB080 | value << 9 | bound)) return null;
        }
        else
        {
            count = b[1].Opcode & 127;
            if (count == 0 || !b.Match(1, 0x7000 | value << 9 | count,
                    0xB080 | index << 9 | value)) return null;
        }

        int at = 4, width = 1, cursor = -1, basis;
        if (b.Match(at, 0x2000 | value << 9 | index))
        {
            if (b.Match(at + 1, 0xE588 | value)) width = 4;
            else if (b.Match(at + 1, 0xD080 | value << 9 | value)) width = 2;
            else return null;
            at += 2;
        }
        int move = StreamMove(width) | value << 9;
        if (width == 4 && (b[at].Opcode & 0xFFF8) == (move | 0x30) &&
            b[at].ExtensionWord == (value << 12 | 0x800))
            basis = 8 + b.Src(at++);
        else
        {
            int addr = b.Dest(at);
            cursor = 8 + addr;
            basis = b[at].Opcode & 15;
            if (i + at + 5 >= code.Count || !b.Match(at, 0x2040 | addr << 9 | basis,
                    0xD1C0 | addr << 9 | (width == 1 ? index : value))) return null;
            at += 2;
            int load = move | 0x10 | addr;
            if (width == 4 && b.Match(at, load)) at++;
            else if (width != 4 && (b.Match(at, 0x7000 | value << 9, load) ||
                b.Match(at, load, 0x0280 | value) && b[at + 1].ExtensionLong == (width == 1 ? 255u : 65535u)))
                at += 2;
            else return null;
        }
        if (i + at + 3 >= code.Count || !b.Branch(3, 0x6C00, at + 3) ||
            !b.Match(at + 1, 0x5280 | index) || !b.Branch(at + 2, 0x6000, 1)) return null;
        int update = b[at].Opcode;
        int result = b.Dest(at);
        if ((update & 0xF1FF) == (0xD1C0 | value)) result += 8; // ADDA.L
        else if ((update & 0xFFF8) == (0xB180 | value << 9)) result = b.Src(at);
        else if ((update & 7) != value || (update & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080))
            return null;
        return new(i + at + 3, index, bound, count, basis, width, value, cursor, result, update);
    }

    private bool FuseTraversals(IReadOnlyList<M68kEmittedInstruction> code, int start,
        Traversal a, Traversal b, M68kInstructionDataflow flow)
    {
        int begin = code[start].Offset, exit = code[b.End].Offset;
        if (!RunBody.Distinct(a.Base, a.Result, b.Result, a.Index, a.Value, 15) ||
            a.Cursor >= 0 && !RunBody.Distinct(a.Cursor, a.Base, a.Result, b.Result, 15) ||
            a.Bound >= 0 && (!RunBody.Distinct(a.Bound, a.Base, a.Result, b.Result, a.Index, a.Value) ||
                !HasUnsignedWordBound(code, start, a.Bound, flow, out _, 16)) ||
            !LoopRangeEligible(begin, exit) || !flow.TryGetFacts(exit, out var after) ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !TryGetBranch(code[b.End - 1].Offset, out var back) ||
            !TryGetBranch(code[a.End + 3].Offset, out var stop) ||
            HasNamedEntry(begin, exit) || !HasSingleLoopEntry(begin, exit, back, begin, back.OpcodeOffset))
            return false;
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        int scratch = 1 << a.Index | 1 << a.Value;
        if (a.Cursor >= 0) scratch |= 1 << a.Cursor;
        if ((live & scratch) != 0) return false;
        List<BranchFixup> branches = [];
        for (int j = start; j < b.End; j++)
        {
            var op = code[j];
            if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.TargetOffset.HasValue)
            {
                if (!TryGetBranch(op.Offset, out var branch)) return false;
                branches.Add(branch);
            }
            else if (op.Kind != M68kInstructionKind.Normal) return false;
        }

        var plan = new ArithmeticStream();
        int used = (live | 1 << a.Result | 1 << b.Result) >> 8;
        int cursor = AllocateStreamCursor(new(a.Base, 0, a.Width, 0, 0), 1 << a.Base, 0, ref used, plan.Setup);
        if (cursor < 0) return false;
        if (a.Width != 4) plan.Setup.Add(0x7000 | a.Value << 9);
        plan.Body.Add(StreamMove(a.Width) | a.Value << 9 | 0x18 | cursor);
        plan.Body.Add(a.Update);
        plan.Body.Add(b.Update);
        return EmitArithmeticStream(begin, exit, a.Index, a.Bound, a.Count, plan, back.Target, stop.Target, branches,
            longCountdown: _cpu == M68kCpuTarget.M68020 && a.Bound >= 0);
    }
}
