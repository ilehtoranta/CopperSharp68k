/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // TST (An)+ leaves the cursor one element past the terminator.
    // For byte lengths and signed pointer differences, ~base + cursor
    // removes the extra element. With larger strides the low bits are
    // discarded by ASR and the subtraction is still exact modulo 2^32.
    private bool TryUseScanBase(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || i + 6 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2040) return false;
        var seed = code[i - 1];
        var copy = code[i];
        int basis = copy.Opcode & 7, cursor = copy.Opcode >> 9 & 7;
        if (cursor == 7 || (seed.Opcode & 0xFFC0) != (0x2000 | basis << 9)) return false;
        int head = i + 1;
        bool padded = code[head].Opcode == 0x4E71;
        if (padded) head++;
        if (head + 5 >= code.Count) return false;
        var test = code[head];
        int width = test.Opcode == (0x4A18 | cursor) ? 1 :
            test.Opcode == (0x4A58 | cursor) ? 2 : test.Opcode == (0x4A98 | cursor) ? 4 : 0;
        var back = code[head + 1];
        if (width == 0 || (back.Opcode & 0xFF00) != 0x6600 || back.TargetOffset != test.Offset ||
            !TryGetBranch(back.Offset, out var repeat)) return false;

        int tail = head + 2;
        bool pointer = code[tail].Opcode == (0x5188 | width << 9 | cursor);
        int dst = code[tail + (pointer ? 2 : 0)].Opcode >> 9 & 7;
        int move = 0x2008 | dst << 9 | cursor;
        int shift = (width == 2 ? 0xE280 : 0xE480) | dst;
        int finish = tail + (width == 1 ? 3 : 4);
        if (finish >= code.Count) return false;
        if (pointer)
        {
            if (code[tail + 1].Opcode != (0x91C0 | cursor << 9 | basis) ||
                code[tail + 2].Opcode != move || width != 1 && code[tail + 3].Opcode != shift)
                return false;
        }
        // MOVE.L An,Dn would overwrite an aliased base before SUB.L.
        else if (dst == basis || code[tail].Opcode != move || code[tail + 1].Opcode != (0x9080 | dst << 9 | basis) ||
            width != 1 && code[tail + 2].Opcode != (shift | 8) ||
            code[finish - 1].Opcode != (0x5380 | dst)) return false;

        // A logical shift followed by SUBQ must retain its correction
        // when the distance wraps to zero. Negate before the scan only
        // when that instruction can occupy a 68020 alignment slot.
        // A shared arithmetic shift is left intact. A branch to that
        // instruction still arrives with its own dividend and flags.
        int at = test.Offset, end = code[pointer ? tail + 3 : finish].Offset;
        bool negate = !pointer && width != 1;
        bool fill = _cpu == M68kCpuTarget.M68020 && _assembler.HasRequestedAlignmentInRange(at, at + 1) &&
            (padded ? _assembler.HasAlignmentPaddingAt(at) : (at & 2) != 0);
        if ((negate || padded) && !fill || !negate && RisksLoopPadding(end, 2) ||
            !flow.TryGetFacts(end, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            pointer && (after.LiveAddressBefore & (1 << cursor)) != 0 ||
            dst != basis && (after.LiveDataBefore & (1 << basis)) != 0 ||
            !HasSingleLoopEntry(seed.Offset, end, repeat, back.Offset, back.Offset) ||
            HasNamedEntry(seed.Offset, end) || _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, at) ||
            _assembler.HasRequestedAlignmentInRange(at + 1, end)) return false;
        for (int j = i - 1; j < finish; j++)
        {
            var op = code[j];
            if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                j != head + 1 && op.Kind != M68kInstructionKind.Normal) return false;
        }

        int start = code[tail].Offset, unary = (negate ? 0x4480 : 0x4680) | dst;
        _buffer.WriteWord(seed.Offset, (seed.Opcode & ~0x0E00) | dst << 9);
        _buffer.WriteWord(copy.Offset, (copy.Opcode & ~7) | dst);
        _buffer.WriteWord(start, unary);
        _buffer.WriteWord(start + 2, 0xD088 | dst << 9 | cursor);
        if (!negate)
        {
            MoveLabelsToOffset(start + 4, start + 6, start + 6);
            _buffer.RemoveBytes(start + 4, 2);
        }
        if (padded)
        {
            _assembler.ForgetMovedPadding(at, at + 1);
            _buffer.WriteWord(at - 2, unary);
            MoveLabelsToOffset(start, start + 2, start + 2);
            _buffer.RemoveBytes(start, 2);
        }
        else if (fill)
        {
            int Place(int offset) => offset >= at && offset < start + 2 ? offset + 2 : offset;
            _buffer.RotateCodeRanges(at, start, start + 2, Place, (_, offset) => Place(offset));
        }
        return true;
    }

    // A word or long cursor advanced from its own base differs from
    // that base by an exact multiple of the stride, even after address
    // wraparound. Signed division needs no rounding correction here.
    private bool TryFoldScannedDistance(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2040) return false;
        int basis = code[i].Opcode & 7, cursor = code[i].Opcode >> 9 & 7;
        int test = code[i + 1].Opcode;
        int width = test == (0x4A58 | cursor) ? 2 : test == (0x4A98 | cursor) ? 4 : 0;
        var back = code[i + 2];
        if (cursor == 7 || width == 0 || (back.Opcode & 0xFF00) != 0x6600 ||
            back.TargetOffset != code[i + 1].Offset || !TryGetBranch(back.Offset, out var repeat) ||
            code[i + 3].Opcode != (0x5188 | width << 9 | cursor) ||
            code[i + 4].Opcode != (0x91C0 | cursor << 9 | basis) ||
            code[i + 5].Opcode != (0x2008 | cursor)) return false;

        var first = code[i + 6];
        var second = code[i + 7];
        int shift = width == 2 ? 0xE280 : 0xE480;
        int end = code[i + 8].Offset;
        bool native = _cpu != M68kCpuTarget.M68000 && first.Opcode == (0x7200 | width) &&
            second.Opcode == 0x4C41 && second.ExtensionWord is 0x0800 or 0x0801 or 0x0802;
        if (native)
        {
            // DIVSL.L D1,Dr:D0 can also write a live remainder.
            int discarded = second.ExtensionWord == 0x0802 ? 6 : 2;
            if (!flow.TryGetFacts(second.Offset, out var result) || (result.LiveDataAfter & discarded) != 0 ||
                result.LiveConditionsAfter != M68kConditionCodeSet.None) return false;
        }
        else
        {
            var divide = code[i + 8];
            if ((first.Opcode & 0xFF00) != 0x6A00 || first.TargetOffset != end ||
                !TryGetBranch(first.Offset, out _) || second.Opcode != (0x5080 | (width - 1) << 9) ||
                divide.Opcode != shift || !PlainOperand(divide) ||
                !flow.TryGetFacts(divide.Offset, out var result) ||
                (result.LiveConditionsAfter & (M68kConditionCodeSet.Extend | M68kConditionCodeSet.Carry)) != 0)
                return false;
        }
        int saved = end - first.Offset - (native ? 2 : 0);
        if (saved <= 0 || RisksLoopPadding(end, saved) ||
            !HasSingleLoopEntry(code[i].Offset, end, repeat, back.Offset, back.Offset) ||
            HasNamedEntry(code[i].Offset, end)) return false;
        for (int j = i; j < i + 8; j++)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                j != i + 2 && (native || j != i + 6) && op.Kind != M68kInstructionKind.Normal)
                return false;
        }
        if (native) _buffer.WriteWord(first.Offset, shift);
        MoveLabelsToOffset(end - saved, end, native ? first.Offset : end);
        _buffer.RemoveBytes(end - saved, saved);
        return true;
    }

    // Test exactly one element per trip. The cursor points just beyond
    // the zero, so correct it once on exit. No word-sized trip limit.
    private bool TryFoldZeroScan(IReadOnlyList<M68kEmittedInstruction> code, int start,
        M68kInstructionDataflow flow)
    {
        int init = code[start].Opcode, at = start + 1, head = code[at].Offset;
        bool indexed = (init & 0xF1FF) == 0x7000;
        int index = init >> 9 & 7, cursor = index, basis = init & 15, stride = 0;
        if (indexed)
        {
            // A word multiply would truncate the unbounded index.
            if ((code[at].Opcode & 0xF180) == 0x7000 ||
                !TryStreamPointer(code, ref at, code.Count, index, out var src) ||
                src.Scratch == 0 || src.Offset != 0 || src.Stride is not (1 or 2 or 4) ||
                src.Base == index || (src.Temp & (1 << src.Base)) != 0) return false;
            cursor = src.Cursor;
            basis = src.Base;
            stride = src.Stride;
        }
        else if (cursor == 7 || basis == 15) return false;
        if (at + 4 >= code.Count) return false;
        int load = code[at++].Opcode, sample = load >> 9 & 7;
        int width = (load & 0xF000) switch { 0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0 };
        if (width == 0 || load != (StreamMove(width) | sample << 9 | 0x10 | cursor) ||
            indexed && (width != stride || sample == index || sample == basis)) return false;
        int test = width switch { 1 => 0x4A00, 2 => 0x4A40, _ => 0x4A80 };
        if (code[at].Opcode == (test | sample)) at++;
        if (at + 3 >= code.Count) return false;
        var done = code[at++];
        var step = code[at++];
        var back = code[at++];
        if ((done.Opcode & 0xFF00) != 0x6700 || done.TargetOffset != code[at].Offset ||
            step.Opcode != (indexed ? 0x5280 | index : 0x5088 | width << 9 | cursor) ||
            (back.Opcode & 0xFF00) != 0x6000 || back.TargetOffset != head ||
            !TryGetBranch(done.Offset, out var leave) || !TryGetBranch(back.Offset, out var repeat))
            return false;

        // The caller may immediately convert the length back to an
        // end pointer. Reuse the address instead of scaling twice.
        int result = index;
        bool address = false;
        if (indexed && basis < 8 && at + 1 < code.Count && width == 1 &&
            code[at].Opcode == (0xD080 | basis << 9 | index))
        {
            address = true;
            result = basis;
            at++;
        }
        else if (indexed && basis < 8 && width > 1)
        {
            int tail = at;
            if (TryScaledIndex(code, ref tail, code.Count, index, false, out int temp,
                    out int scale, out _, allowDestructive: true) &&
                scale == width && temp != basis && tail + 1 < code.Count)
            {
                // Allocation can add the scaled offset into the base
                // or add the base into the scaled offset.
                int add = code[tail].Opcode;
                if (add == (0xD080 | temp << 9 | basis) || add == (0xD080 | basis << 9 | temp))
                {
                    address = true;
                    result = add >> 9 & 7;
                    at = tail + 1;
                }
            }
        }
        // Compute directly in the return register when the original
        // result is dead and the subtraction still has its base.
        if (indexed && at + 1 < code.Count && (code[at].Opcode & 0xF1FF) == (0x2000 | result) &&
            (address || (code[at].Opcode >> 9 & 7) != basis) &&
            flow.TryGetFacts(code[at + 1].Offset, out var next) &&
            next.LiveConditionsBefore == M68kConditionCodeSet.None &&
            (next.LiveDataBefore & (1 << result)) == 0)
            result = code[at++].Opcode >> 9 & 7;
        int begin = code[start].Offset, exit = code[at].Offset;
        if (!HasSingleLoopEntry(begin, exit, repeat, head, back.Offset) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        int keep = indexed ? 1 << result : 1 << (cursor + 8);
        for (int i = start; i < at; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (op.Offset == done.Offset || op.Offset == back.Offset) continue;
            if (op.Kind != M68kInstructionKind.Normal || facts.Effects.IsBarrier ||
                ((facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8) & live & ~keep) != 0)
                return false;
        }

        List<int> words = [0x2040 | cursor << 9 | basis, test | 0x18 | cursor, 0x66FC];
        if (!indexed) words.Add(0x5188 | width << 9 | cursor);
        else
        {
            words.Add(0x2008 | result << 9 | cursor);
            if (!address)
            {
                words.Add(0x9080 | result << 9 | basis);
                if (width != 1) words.Add((width == 2 ? 0xE288 : 0xE488) | result);
            }
            words.Add(0x5180 | (address ? width : 1) << 9 | result);
        }
        if (words.Count * 2 > exit - begin) return false;
        MoveLabelsToOffset(begin + 2, exit, begin);
        _buffer.Branches.Remove(leave);
        _buffer.Branches.Remove(repeat);
        _buffer.Labels[repeat.Target] = begin + 2;
        _buffer.Branches.Add(new(begin + 4, repeat.Target));
        foreach (int word in words) { _buffer.WriteWord(begin, word); begin += 2; }
        if (begin < exit) _buffer.RemoveBytes(begin, exit - begin);
        return true;
    }
}
