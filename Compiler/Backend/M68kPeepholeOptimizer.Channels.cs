/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Follow the allocator's register copies across the loop test. In
    // register-heavy layouts an address register holds the index inside
    // the body and EXG trades the bound for a channel pointer.
    private bool TryFoldChannelLoop(IReadOnlyList<M68kEmittedInstruction> code, int start, int index,
        M68kInstructionDataflow flow)
    {
        if (start + 18 >= code.Count) return false;
        int test = start + 1;
        bool bottom = (code[test].Opcode & 0xFF00) == 0x6000;
        if (bottom)
        {
            if (code[test].TargetOffset is not int target || target <= code[test].Offset ||
                target - code[test].Offset > 192) return false;
            test = InstructionIndexAtOrAfter(code, target);
            if (test + 2 >= code.Count || code[test].Offset != target) return false;
        }
        else
        {
            while (test <= start + 4 && (code[test].Opcode & 0xF1F0) is 0x2000 or 0x2040)
            {
                int dest = RegisterDestination(code[test].Opcode);
                if (dest == index || dest == 15 || (code[test].Opcode & 15) == 15) return false;
                test++;
            }
        }
        if ((code[test].Opcode & 0xFFF8) != (0xB080 | index << 9) ||
            (code[test + 1].Opcode & 0xFF00) != 0x6C00 || code[test + 1].TargetOffset is not int exit ||
            exit - code[start].Offset is < 40 or > 224) return false;
        int end = InstructionIndexAtOrAfter(code, exit);
        if (end >= code.Count || end <= test + 2 || code[end].Offset != exit ||
            (code[end - 1].Opcode & 0xFF00) != 0x6000 ||
            code[end - 1].TargetOffset != code[bottom ? start + 2 : test].Offset) return false;
        int bound = code[test].Opcode & 7, original = bound;
        if (!bottom)
            for (int i = test - 1; i > start; i--)
                if (RegisterDestination(code[i].Opcode) == original) original = code[i].Opcode & 15;
        if (bound == index || original >= 8 || original == index ||
            !HasUnsignedWordBound(code, start, original, flow, out _, 16) ||
            !TryGetBranch(code[test + 1].Offset, out var stop) ||
            !TryGetBranch(code[end - 1].Offset, out var back) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        if ((live & (1 << index)) != 0) return false;
        List<BranchFixup> branches = [stop, back];
        if (bottom)
        {
            if (!TryGetBranch(code[start + 1].Offset, out var entry)) return false;
            branches.Add(entry);
        }
        int begin = code[start].Offset;
        if (HasNamedEntry(begin, exit) || !HasSingleLoopEntry(begin, exit, back, begin, back.OpcodeOffset))
            return false;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == test + 1 || i == end - 1 || bottom && i == start + 1) continue;
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
        }

        Span<ChannelAddress> regs = stackalloc ChannelAddress[16];
        Span<ChannelAddress> reads = stackalloc ChannelAddress[4], writes = stackalloc ChannelAddress[4];
        for (int r = 0; r < 16; r++) regs[r] = new(r, 0, 0);
        regs[index] = new(-1, 1, 0);
        int fields = 0, width = 0;
        // Walk one iteration from the successful test to its next visit.
        if (bottom)
            for (int i = test + 2; i < end - 1; i++)
                if (!ChannelArithmetic(code[i].Opcode, regs)) return false;
        int limit = bottom ? test : end - 1;
        for (int i = bottom ? start + 2 : test + 2; i < limit; i++)
        {
            var op = code[i];
            if (ChannelArithmetic(op.Opcode, regs)) continue;
            if (fields == 4 || !ReadChannelAssignment(code, ref i, limit, regs, ref width,
                    out reads[fields], out writes[fields])) return false;
            fields++;
        }
        if (fields < 3 || regs[index] != new ChannelAddress(-1, 1, 1)) return false;
        bool split = reads[0].Scale == fields * width;
        var shared = split ? reads : writes;
        var planes = split ? writes : reads;
        int bases = 1 << shared[0].Base;
        for (int j = 0; j < fields; j++)
        {
            if (shared[j] != new ChannelAddress(shared[0].Base, fields * width, j * width) ||
                planes[j].Scale != width || planes[j].Offset != 0 || (bases & (1 << planes[j].Base)) != 0)
                return false;
            bases |= 1 << planes[j].Base;
        }
        // Every input and every value visible at exit must be unchanged
        // at the test, including the zero-trip path.
        for (int r = 0; r < 16; r++)
            if (((bases | live | (1 << bound)) & (1 << r)) != 0 && regs[r] != new ChannelAddress(r, 0, 0))
                return false;
        if ((bases & (1 << bound)) != 0) return false;
        var plan = new ArithmeticStream();
        int used = live >> 8;
        int record = Cursor(shared[0].Base);
        if (record < 0) return false;
        for (int j = 0; j < fields; j++)
        {
            int channel = Cursor(planes[j].Base);
            if (channel < 0) return false;
            plan.Body.Add(StreamMove(width) | (split ? channel : record) << 9 | 0xD8 | (split ? record : channel));
        }
        // Preserve any one-time register assignments preceding a top test.
        if (!bottom && test > start + 1) begin = code[test].Offset;
        return EmitArithmeticStream(begin, exit, index, bound, 0, plan, back.Target, stop.Target, branches);

        int Cursor(int basis) => AllocateStreamCursor(new(basis, 0, width, 0, 0), bases, 0, ref used, plan.Setup);
        static int RegisterDestination(int op) => (op >> 9 & 7) + ((op & 0x40) == 0 ? 0 : 8);
    }

    // Base -1 denotes a pure index expression, -2 an unknown value.
    private readonly record struct ChannelAddress(int Base, int Scale, int Offset)
    {
        public ChannelAddress Plus(ChannelAddress other)
        {
            if (Base < -1 || other.Base < -1 || Base >= 0 && other.Base >= 0 ||
                Scale + other.Scale > 16 || Offset + other.Offset > 12) return new(-2, 0, 0);
            return new(Math.Max(Base, other.Base), Scale + other.Scale, Offset + other.Offset);
        }
    }

    private static bool ChannelArithmetic(int op, Span<ChannelAddress> regs)
    {
        int x = op >> 9 & 7, y = op & 7;
        if ((op & 0xF1F0) is 0x2000 or 0x2040)
        {
            if ((op & 0x40) != 0) x += 8;
            if (x == 15 || (op & 15) == 15) return false;
            regs[x] = regs[op & 15];
        }
        else if ((op & 0xF1F8) == 0xC140) (regs[x], regs[y]) = (regs[y], regs[x]);
        else if ((op & 0xF1F8) is 0xD080 or 0xD1C0)
        {
            if ((op & 0x100) != 0) x += 8;
            if (x == 15) return false;
            regs[x] = regs[x].Plus(regs[y]);
        }
        else if ((op & 0xF1F8) == 0xE188 && x is 1 or 2)
        {
            for (int n = 0; n < x; n++) regs[y] = regs[y].Plus(regs[y]);
        }
        else if ((op & 0xF1F8) == 0x5080 && x is >= 1 and <= 3)
            regs[y] = regs[y].Plus(new(-1, 0, x));
        else return false;
        return true;
    }

    private static bool ReadChannelAssignment(IReadOnlyList<M68kEmittedInstruction> code, ref int i,
        int limit, Span<ChannelAddress> regs, ref int width, out ChannelAddress src, out ChannelAddress dst)
    {
        var load = code[i];
        int family = load.Opcode & 0xF000;
        int size = family switch { 0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0 };
        int mode = load.Opcode & 0x38, address = load.Opcode & 7;
        src = dst = default;
        if (size == 0 || width != 0 && width != size || mode is not (0x10 or 0x30) || address == 7) return false;
        width = size;
        src = regs[address + 8];
        if (mode == 0x30)
        {
            int reg = load.ExtensionWord >> 12;
            if (reg >= 8 || load.ExtensionWord != (reg << 12 | 0x800)) return false;
            src = src.Plus(regs[reg]);
        }
        int store = load.Opcode;
        if ((load.Opcode & 0x1C0) == 0)
        {
            int temp = load.Opcode >> 9 & 7;
            regs[temp] = new(-2, 0, 0);
            if (++i >= limit) return false;
            store = code[i].Opcode;
            if ((store & 0xF1FF) != (family | 0x80 | temp)) return false;
        }
        int output = store >> 9 & 7;
        if ((store & 0x1C0) != 0x80 || output == 7) return false;
        dst = regs[output + 8];
        return src.Base >= 0 && dst.Base >= 0;
    }
}
