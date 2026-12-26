/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The branch to the outer test distinguishes the indexed and pointer
    // layouts. Offsets in the matchers are instruction indices from that
    // branch, independent of branch relaxation and register allocation.
    // Indexed loops recover their output length by subtracting the
    // original destination (SavedBase) from the advanced cursor.
    private readonly record struct RunLayout(int Start, int Source, int Destination,
        int Count, int Run, int Value, int SavedBase, int SourceBase, bool Encode)
    {
        public bool Indexed => SavedBase >= 0;
        public int Result => Encode && Indexed ? SavedBase : Destination + 8;
    }

    private bool TryFoldRunLength(IReadOnlyList<M68kEmittedInstruction> code, int jump,
        M68kInstructionDataflow flow)
    {
        if (jump + 23 >= code.Count || code[jump].TargetOffset is not int target ||
            target <= code[jump].Offset || target - code[jump].Offset > 112) return false;
        int test = InstructionIndexAtOrAfter(code, target) - jump;
        int length = test switch { 27 => 36, 21 => 29, 14 => 31, 2 => 23, _ => 0 };
        if (length == 0 || jump + length >= code.Count || code[jump + test].Offset != target) return false;
        var body = new RunBody(code, jump);
        RunLayout? layout = test switch
        {
            27 when jump >= 2 => MatchIndexedEncoder(body),
            21 => MatchPointerEncoder(body),
            14 when jump >= 2 => MatchIndexedDecoder(body),
            2 when jump >= 1 => MatchPointerDecoder(body),
            _ => null
        };
        if (layout is not { } loop) return false;
        int start = jump + loop.Start, end = jump + length;
        int begin = code[start].Offset, exit = code[end].Offset;
        if (!HasUnsignedWordBound(code, start, loop.Count, flow) ||
            !TryGetBranch(code[end - 1].Offset, out var back) ||
            HasNamedEntry(begin, exit) || !HasSingleLoopEntry(begin, exit, back, begin, back.OpcodeOffset) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        int live = (after.LiveDataBefore | after.LiveAddressBefore << 8) & ~(1 << loop.Result);
        int changed = (1 << loop.Count) | (1 << (8 + loop.Source)) | (1 << (8 + loop.Destination));
        if ((live & changed) != 0) return false;
        List<BranchFixup> branches = [];
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
            {
                if (!TryGetBranch(op.Offset, out var fixup)) return false;
                branches.Add(fixup);
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier ||
                ((facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8) & live) != 0)
                return false;
        }
        return EmitRunLength(loop, begin, exit, branches);
    }

    private readonly record struct RunBody(IReadOnlyList<M68kEmittedInstruction> Code, int Jump)
    {
        public M68kEmittedInstruction this[int i] => Code[Jump + i];
        public int Dest(int i) => this[i].Opcode >> 9 & 7;
        public int Src(int i) => this[i].Opcode & 7;
        public bool Branch(int i, int opcode, int to) =>
            (this[i].Opcode & 0xFF00) == opcode && this[i].TargetOffset == this[to].Offset;
        public bool Match(int i, params ReadOnlySpan<int> words)
        {
            foreach (int word in words)
                if (this[i++].Opcode != word) return false;
            return true;
        }

        public static bool Distinct(params ReadOnlySpan<int> regs)
        {
            int mask = 0;
            foreach (int r in regs)
            {
                if ((mask & (1 << r)) != 0) return false;
                mask |= 1 << r;
            }
            return true;
        }
    }

    private static RunLayout? MatchIndexedEncoder(RunBody b)
    {
        int temp = b.Dest(-2), output = b.Dest(-1), i = b.Src(1), run = b.Src(2);
        int n = b.Src(3), src = b.Src(9), cursor = b.Dest(9), value = b.Src(12), dst = b.Src(16);
        if (!RunBody.Distinct(temp, output, i, run, n, src, value) ||
            cursor == dst || cursor == 7 || dst == 7 ||
            !b.Match(-2, 0x7000 | temp << 9, 0x7000 | output << 9) ||
            !b.Match(1, 0x5280 | i, 0x5280 | run, 0xB080 | i << 9 | n) || !b.Branch(4, 0x6C00, 14) ||
            !b.Match(5, 0x203C | temp << 9, 0xB080 | run << 9 | temp) || b[5].ExtensionLong != 255 ||
            !b.Branch(7, 0x6C00, 14) ||
            !b.Match(8, 0x2000 | temp << 9 | i, 0x2040 | cursor << 9 | src, 0xD1C0 | cursor << 9 | temp,
                0x1010 | temp << 9 | cursor, 0xB000 | temp << 9 | value) || !b.Branch(13, 0x6700, 1) ||
            !Store(14, run) || !Store(20, value) ||
            !b.Match(26, 0x2000 | temp << 9 | i, 0xB080 | temp << 9 | n) || !b.Branch(28, 0x6C00, 36) ||
            !b.Match(29, 0x2000 | i << 9 | temp, 0x5280 | i, 0x2040 | cursor << 9 | src,
                0xD1C0 | cursor << 9 | temp, 0x1010 | value << 9 | cursor, 0x7001 | run << 9) ||
            !b.Branch(35, 0x6000, 3)) return null;
        return new(-2, cursor, dst, n, run, value, output, src, true);

        bool Store(int at, int data) => b.Match(at, 0x2000 | temp << 9 | output, 0x5280 | output,
            0x2048 | cursor << 9 | dst, 0xD1C0 | cursor << 9 | temp, 0x1000 | temp << 9 | data,
            0x1080 | cursor << 9 | temp);
    }

    private static RunLayout? MatchPointerEncoder(RunBody b)
    {
        int next = b.Src(1), n = b.Src(2), run = b.Src(3), temp = b.Dest(4);
        int value = b.Src(11), dst = b.Src(13), scratch = b.Dest(13), src = b.Dest(20);
        if (!RunBody.Distinct(next, src, dst, scratch, 7) || !RunBody.Distinct(n, run, temp, value) ||
            !b.Match(1, 0x5288 | next, 0x5380 | n, 0x5280 | run, 0x7000 | temp << 9, 0x4A80 | n) ||
            !b.Branch(6, 0x6F00, 13) || b[7].ExtensionWord != 255 ||
            !b.Match(7, 0x303C | temp << 9, 0xB080 | run << 9 | temp) || !b.Branch(9, 0x6C00, 13) ||
            !b.Match(10, 0x1010 | temp << 9 | next, 0xB000 | temp << 9 | value) ||
            !b.Branch(12, 0x6700, 1) ||
            !b.Match(13, 0x2048 | scratch << 9 | dst, 0x5288 | scratch, 0x1000 | temp << 9 | run,
                0x1080 | dst << 9 | temp, 0x2048 | dst << 9 | scratch, 0x5288 | dst,
                0x1080 | scratch << 9 | value, 0x2048 | src << 9 | next, 0x4A80 | n) ||
            !b.Branch(22, 0x6F00, 29) ||
            !b.Match(23, 0x2048 | next << 9 | src, 0x5288 | next, 0x1010 | value << 9 | src,
                0x5380 | n, 0x7001 | run << 9) || !b.Branch(28, 0x6000, 4)) return null;
        return new(0, src, dst, n, run, value, -1, -1, true);
    }

    private static RunLayout? MatchPointerDecoder(RunBody b)
    {
        int i = b.Dest(-1), temp = b.Dest(2), n = b.Src(3), src = b.Src(5);
        int next = b.Dest(5), count = b.Dest(9), value = b.Dest(13), run = b.Dest(14), dst = b.Src(18);
        if (!RunBody.Distinct(i, temp, n, value, run) || !RunBody.Distinct(src, next, count, dst, 7) ||
            !b.Match(-1, 0x7000 | i << 9) ||
            !b.Match(1, 0x5280 | i, 0x2000 | temp << 9 | i, 0xB080 | temp << 9 | n) ||
            !b.Branch(4, 0x6C00, 23) ||
            !b.Match(5, 0x2048 | next << 9 | src, 0x5288 | next, 0x7000 | temp << 9,
                0x1010 | temp << 9 | src, 0x2040 | count << 9 | temp, 0x2048 | src << 9 | next,
                0x5288 | src, 0x1010 | temp << 9 | next, 0x2000 | value << 9 | temp,
                0x2008 | run << 9 | count, 0x5388 | count, 0x4A80 | run) ||
            !b.Branch(17, 0x6F00, 1) ||
            !b.Match(18, 0x2008 | temp << 9 | dst, 0x5280 | temp, 0x1080 | dst << 9 | value,
                0x2040 | dst << 9 | temp) || !b.Branch(22, 0x6000, 14)) return null;
        return new(-1, src, dst, n, run, value, -1, -1, false);
    }

    private static RunLayout? MatchIndexedDecoder(RunBody b)
    {
        int output = b.Dest(-2), i = b.Dest(-1), temp = b.Dest(1), dst = b.Dest(3);
        int value = b.Src(3), k = b.Src(4), run = b.Src(5), n = b.Src(14);
        int src = b.Dest(18), basis = b.Src(18);
        if (!RunBody.Distinct(output, dst, src, 7) || !RunBody.Distinct(i, temp, value, k, run, n, basis) ||
            !b.Match(-2, 0x91C8 | output << 9 | output, 0x7000 | i << 9) ||
            !b.Match(1, 0x2008 | temp << 9 | output, 0x5288 | output, 0x1180 | dst << 9 | value,
                0x5280 | k, 0x2000 | temp << 9 | run, 0x2000 | run << 9 | value,
                0x2000 | value << 9 | k, 0xB080 | value << 9 | temp) ||
            b[3].ExtensionWord != (temp << 12 | 0x800) || !b.Branch(9, 0x6C00, 13) ||
            !b.Match(10, 0x2000 | value << 9 | run, 0x2000 | run << 9 | temp) ||
            !b.Branch(12, 0x6000, 1) || !b.Match(13, 0x5280 | i, 0xB080 | i << 9 | n) ||
            !b.Branch(15, 0x6C00, 31) ||
            !b.Match(16, 0x2000 | temp << 9 | i, 0xD080 | temp << 9 | temp, 0x2040 | src << 9 | basis,
                0xD1C0 | src << 9 | temp, 0x7000 | run << 9, 0x1010 | run << 9 | src,
                0x2000 | temp << 9 | i, 0xD080 | temp << 9 | temp, 0x5280 | temp,
                0x2040 | src << 9 | basis, 0xD1C0 | src << 9 | temp, 0x1010 | temp << 9 | src,
                0x7000 | k << 9) ||
            // Parallel-copy planning and late swap folding may encode
            // the same symmetric EXG in opposite operand orders.
            !(b.Match(29, 0xC140 | run << 9 | temp) || b.Match(29, 0xC140 | temp << 9 | run)) ||
            !b.Branch(30, 0x6000, 7)) return null;
        return new(-2, src, output, n, run, value, dst + 8, basis, false);
    }

    private bool EmitRunLength(RunLayout loop, int begin, int exit, List<BranchFixup> old)
    {
        // Reuse three private labels for the outer loop, inner loop and
        // packet completion. Leave the caller's exit label on the suffix.
        var labels = old.Select(b => b.Target).Distinct().Where(s => _buffer.Labels[s] != exit).ToArray();
        if (labels.Length < (loop.Indexed ? 4 : 3)) return false;
        int n = loop.Count, run = loop.Run, value = loop.Value, src = loop.Source, dst = loop.Destination;
        List<int> words = [];
        List<BranchFixup> branches = [];
        bool foldLimit = loop.Encode && _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
        string packet = $"generated:run-packet:{begin:X}";
        if (foldLimit && _buffer.Labels.ContainsKey(packet)) return false;
        int[] positions = new int[4];
        if (loop.Indexed)
        {
            words.Add(0x2040 | src << 9 | loop.SourceBase);
            words.Add(loop.Encode ? 0x2008 | loop.SavedBase << 9 | dst : 0x2040 | dst << 9 | loop.SavedBase);
        }
        int skip = words.Count;
        words.Add(loop.Encode ? 0x4A40 | n : 0x5340 | n);
        words.Add(loop.Encode ? 0x6700 : 0x6500);
        words.Add(0);
        positions[0] = words.Count;
        if (loop.Encode)
        {
            words.Add(0x1018 | value << 9 | src);
            words.Add(0x7001 | run << 9);
            positions[1] = words.Count;
            words.Add(0x5340 | n);
            if (foldLimit)
            {
                // A zero length leaves the last run intact. Otherwise,
                // increment the byte speculatively. Wrapping means the
                // run is full, so skip the next source read.
                Branch(0x6700, 3);
                words.Add(0x5200 | run);
            }
            else
            {
                Branch(0x6700, 2);
                words.Add(0x0C40 | run);
                words.Add(255);
            }
            Branch(0x6700, 2);
            words.Add(0xB010 | value << 9 | src);
            Branch(0x6600, 2);
            words.Add(0x5288 | src);
            if (!foldLimit) words.Add(0x5240 | run);
            Branch(0x6000, 1);
            positions[2] = words.Count;
            if (foldLimit)
            {
                // Undo the increment on a mismatch or a full packet.
                words.Add(0x5300 | run);
                positions[3] = words.Count;
            }
            words.Add(0x10C0 | dst << 9 | run);
            words.Add(0x10C0 | dst << 9 | value);
            words.Add(0x4A40 | n);
            Branch(0x6600, 0);
        }
        else
        {
            words.Add(0x7000 | run << 9);
            words.Add(0x1018 | run << 9 | src);
            words.Add(0x1018 | value << 9 | src);
            words.Add(0x5340 | run);
            Branch(0x6500, 2);
            positions[1] = words.Count;
            words.Add(0x10C0 | dst << 9 | value);
            Branch(0x51C8 | run, 1);
            positions[2] = words.Count;
            Branch(0x51C8 | n, 0);
        }
        string done = loop.Indexed ? labels[3] : old.First(b => _buffer.Labels[b.Target] == exit).Target;
        int finish = words.Count;
        if (loop.Indexed)
        {
            words.Add(0x91C0 | dst << 9 | loop.SavedBase);
            if (loop.Encode) words.Add(0x2008 | loop.SavedBase << 9 | dst);
        }
        if (begin + words.Count * 2 > exit - 2) return false;
        // Keep only the outer and inner back edges aligned. The
        // old limit test can now name a packet exit.
        _assembler.RetireLoopAlignments(begin, exit, labels[0], labels[1]);
        MoveLabelsToOffset(begin + 2, exit, begin);
        foreach (var b in old) _buffer.Branches.Remove(b);
        for (int i = 0; i < 3; i++) _buffer.Labels[labels[i]] = begin + 2 * positions[i];
        if (foldLimit)
        {
            _assembler.AddGeneratedBranchLabel(packet, begin + 2 * positions[3]);
            _referencedLabelNames.Add(packet);
            _unrelocatableLabelNames.Add(packet);
        }
        if (loop.Indexed) _buffer.Labels[done] = begin + 2 * finish;
        _buffer.Branches.Add(new(begin + 2 * (skip + 1), done));
        foreach (var b in branches) _buffer.Branches.Add(b);
        foreach (int word in words) { _buffer.WriteWord(begin, word); begin += 2; }
        _buffer.RemoveBytes(begin, exit - begin);
        return true;

        void Branch(int op, int label)
        {
            bool dbra = (op & 0xFFF8) == 0x51C8;
            branches.Add(new(begin + 2 * words.Count, label == 3 ? packet : labels[label], CanRelaxToShort: !dbra));
            words.Add(dbra ? op : op | 2);
            if (dbra) words.Add(0);
        }
    }
}
