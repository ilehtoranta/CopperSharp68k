/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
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
                    out int scale, out _) && scale == width && temp != basis && tail + 1 < code.Count &&
                code[tail].Opcode == (0xD080 | temp << 9 | basis))
            {
                address = true;
                result = temp;
                at = tail + 1;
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
