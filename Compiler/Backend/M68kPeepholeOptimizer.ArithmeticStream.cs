/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // LEA d16(An),Am can advance even a longword output by this many samples.
    private const int MaxWindowOrigin = short.MaxValue / 4;

    // One entry, one DBcc and short local branches. Keep setup outside
    // both the back edge and the empty-input path.
    private sealed class ArithmeticStream
    {
        public M68kEmittedInstruction? LengthLoad;
        public List<int>? Prefix; // Independent seeds needed on both paths
        public readonly List<int> Setup = [];
        public readonly List<int> Body = [];
        public readonly List<(int Site, int Target, string Label)> Branches = [];
        public int SpareData;
        public bool CompactWordEntry;
        public int Finish;
        public int? FinishExtension;
        public int? LatchCompare;
        public int ExitCondition = 1; // DBF (DBRA) unless an explicit early exit matches.

        public int Branch(int condition)
        {
            int site = Body.Count;
            Body.Add(0x6002 | condition << 8);
            return site;
        }

        public void Join(int site, string label) => Branches.Add((site, Body.Count, label));
    }

    // Only borrow an address temporary that the original loop wrote.
    // Exclude the live-out set, stream bases and all selected cursors.
    private static int StreamWordAccumulator(int written, int bases, int used)
    {
        int free = 0x3F & (written >> 8) & ~(used | (bases >> 8));
        return free == 0 ? -1 : System.Numerics.BitOperations.TrailingZeroCount((uint)free);
    }

    private bool ReadScanLimit(IReadOnlyList<M68kEmittedInstruction> code, int start, int index,
        ref int at, M68kInstructionDataflow flow, out int bound, out int count)
    {
        bound = -1;
        count = 0;
        // A terminal loop may end in just CMP, Bcc, RTS. Check room
        // for the compare again after consuming an optional index copy.
        if (at + 2 >= code.Count) return false;
        int left = index;
        if ((code[at].Opcode & 0xF1FF) == (0x2000 | index))
        {
            left = code[at++].Opcode >> 9 & 7;
            if (left == index || at + 2 >= code.Count) return false;
        }
        if (left >= 8) return false;
        if (code[at].Opcode == (0x0C80 | left))
            count = (int)code[at++].ExtensionLong;
        else if (TryReadLoopLimit(code[at], out int limit, out count))
        {
            at++;
            if (at + 2 >= code.Count || limit == index || limit == left || code[at++].Opcode != (0xB080 | left << 9 | limit)) return false;
        }
        else
        {
            int right = code[at].Opcode & 7;
            bound = right;
            if ((code[at].Opcode & 0xF1F8) == 0x2000)
            {
                right = code[at++].Opcode >> 9 & 7;
                if (at + 2 >= code.Count || right == index || right == left) return false;
            }
            return bound != index && bound != left && code[at++].Opcode == (0xB080 | left << 9 | right) &&
                HasUnsignedWordBound(code, start, bound, flow, out _, 16, acceptQuickMask: true);
        }
        return count is > 0 and <= 65536;
    }

    // Accept either a test above the body or a jump down to the test.
    // Both forms have one increment, one exit and a private back edge.
    private bool TryFoldArithmeticStream(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int index, int origin, M68kInstructionDataflow flow)
    {
        int begin = code[start].Offset, at = start + 1;
        var entry = code[at];
        bool bottom = (entry.Opcode & 0xFF00) == 0x6000;
        if (bottom)
        {
            if (entry.TargetOffset is not { } target || target <= entry.Offset || target - entry.Offset > 128)
                return false;
            at = InstructionIndexAtOrAfter(code, target);
            if (at < start + 6 || at >= code.Count || code[at].Offset != target) return false;
        }
        int test = at;
        // A dead copy can precede a comparison of the original index.
        if (!bottom && index < 8 && (entry.Opcode & 0xF1FF) == (0x2000 | index) &&
            code[at + 1].Opcode == (0x0C80 | index)) at++;
        if (!ReadScanLimit(code, start, index, ref at, flow, out int bound, out int count)) return false;
        var check = code[at++];
        if (at >= code.Count || check.TargetOffset is not { } to) return false;
        int first = bottom ? start + 2 : at;
        if (bottom && code[first].Opcode == 0x4E71 &&
            _assembler.HasAlignmentPaddingAt(code[first + 1].Offset)) first++;
        if (bottom ? (check.Opcode & 0xFF00) is not (0x6D00 or 0x6500) || to != code[first].Offset :
            (check.Opcode & 0xFF00) is not (0x6C00 or 0x6400) || to <= check.Offset || to - check.Offset > 128)
            return false;
        int end = bottom ? at : InstructionIndexAtOrAfter(code, to);
        int step = bottom ? test - 1 : end - 2;
        // A previous layout pass may already have aligned the old
        // comparison. Skip only padding owned by that label. Its entry
        // and instruction effects are still checked by the full scan.
        if (bottom && code[step].Opcode == 0x4E71 &&
            _assembler.HasAlignmentPaddingAt(code[test].Offset)) step--;
        if (end >= code.Count || step < first + 3 || code[step].Opcode != (0x5280 | index) ||
            !bottom && (code[end].Offset != to || (code[end - 1].Opcode & 0xFF00) != 0x6000 ||
                code[end - 1].TargetOffset != entry.Offset)) return false;
        int exit = code[end].Offset;
        if (!TryGetBranch(bottom ? entry.Offset : check.Offset, out var stop) ||
            !TryGetBranch(code[end - 1].Offset, out var repeat)) return false;
        if (origin == 0 && bottom && code[step - 1].TargetOffset == exit &&
            TryFoldLimitedDistance(code, start, end, first, step, index, bound, count, stop, repeat, flow))
            return true;
        if (origin == 0 && (bottom && code[step - 3].Kind == M68kInstructionKind.ConditionalBranch ||
            step >= first + 6 && (code[step - 5].Opcode & 0xF0F8) == 0x50C0 ||
            step >= first + 5 && (code[step - 4].Opcode & 0xF0F8) == 0x50C0 &&
            (code[step - 3].Opcode & 0xFFF8) == 0x49C0))
            return TryFoldThresholdMask(code, start, end, first, step, index, bound, count, stop, repeat, flow);
        if (!HasSingleLoopEntry(begin, exit, repeat, begin, code[end - 1].Offset)) return false;
        List<BranchFixup> branches = [stop, repeat];
        if (!ScanRegisters(code, start, end, index, step, bound, flow, branches,
                out int live, out int written)) return false;
        var plan = PlanRollingSum(code, start, end, first, step, index, origin, live, written, flow, out int inputs);
        plan ??= PlanMultiTap(code, first, step, index, origin, bound, live, written, flow, out inputs);
        if (origin == 0)
            plan ??= PlanBlend(code, first, step, index, bound, live, written, out inputs)
                ?? PlanNibbleExpansion(code, first, step, index, bound, live, written, flow, out inputs)
                ?? PlanPackedBits(code, start, end, first, step, index, bound < 0 ? count : 0,
                    live, written, flow, out inputs)
                ?? PlanPrefix(code, start, end, first, step, index, bound, live, written, flow, out inputs)
                ?? PlanHistogram(code, first, step, index, live, written, out inputs)
                ?? PlanAverage(code, first, step, index, live, written, flow, out inputs)
                ?? PlanSquaredStream(code, start, end, first, step, index, live, written, flow, repeat.Target, out inputs);
        if (plan == null) return false;
        int counter = bound >= 0 && ((live | inputs) & (1 << bound)) == 0 ? bound : index;
        if (counter >= 8 && plan.SpareData != 0)
            counter = System.Numerics.BitOperations.TrailingZeroCount((uint)plan.SpareData);
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, repeat.Target, stop.Target, branches,
            origin: origin);
    }

    private bool ScanRegisters(IReadOnlyList<M68kEmittedInstruction> code, int start, int end,
        int index, int step, int bound, M68kInstructionDataflow flow, List<BranchFixup> branches,
        out int live, out int written, int flagConsumer = -1, int secondFlagConsumer = -1)
    {
        live = written = 0;
        if (!flow.TryGetFacts(code[end].Offset, out var after) ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        if ((live & (1 << index)) != 0) return false;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
            {
                if (!TryGetBranch(op.Offset, out var branch) || !branches.Contains(branch)) return false;
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || i != flagConsumer && i != secondFlagConsumer &&
                    facts.Effects.ReadsConditions != M68kConditionCodeSet.None &&
                    !IsShiftWithDeadExtend(op.Opcode, facts))
                return false;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if (i != start && i != step && (defs & (1 << index)) != 0) return false;
            written |= defs;
        }
        return bound < 0 || (written & (1 << bound)) == 0;
    }

    // Register-count AS/LS may preserve X at count zero. The data result
    // never depends on X, unlike a rotate through extend.
    private static bool IsShiftWithDeadExtend(int op, M68kInstructionDataflowFacts facts) =>
        (op & 0xF030) == 0xE020 && (op & 0xC0) != 0xC0 &&
        facts.Effects.ReadsConditions == M68kConditionCodeSet.Extend &&
        (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) == 0;

    private bool EmitArithmeticStream(int begin, int exit, int counter, int bound, int count,
        ArithmeticStream plan, string loop, string done, List<BranchFixup> branches,
        int cold = 0, int coldEnd = 0, int origin = 0, bool longCountdown = false, bool testLongLength = false,
        bool compactEntry = false)
    {
        if (testLongLength && (bound < 0 || origin != 0)) return false;
        if (bound < 0 && (count -= origin) <= 0) return false;
        // A long countdown can destructively use the bound if the caller
        // proved it dead at exit and requested a test instead of a copy.
        if (longCountdown && (bound < 0 || (counter == bound) != testLongLength ||
            origin != 0 || plan.ExitCondition != 1))
            return false;
        int seed = bound >= 0 ? (counter == bound ? 6 : 8) : count <= 128 ? 2 : 4;
        // A short entry keeps a rotated full-length loop within the
        // footprint of an already relaxed CMP/Bcc and BRA. Reserve room
        // for the decrement, back edge and at most one alignment word.
        bool shortEntry = longCountdown && (testLongLength || compactEntry) &&
            plan.Setup.Count + plan.Body.Count + (plan.Finish != 0 ? 1 : 0) <= 58 &&
            (plan.Finish == 0 || testLongLength) && !plan.FinishExtension.HasValue;
        // A small word-counted loop may have been linked with both
        // branches already short. Keep the replacement BCS in range
        // even after one word of alignment and the DBRA extension.
        bool shortWord = (compactEntry && counter == bound || plan.CompactWordEntry) &&
            !longCountdown && bound >= 0 &&
            origin == 0 && plan.Setup.Count + plan.Body.Count <= 58 &&
            plan.Finish == 0 && !plan.FinishExtension.HasValue;
        if (longCountdown || testLongLength) seed = shortEntry ? 4 : 6;
        else if (shortWord) seed -= 2;
        seed += 2 * (plan.Prefix?.Count ?? 0);
        if (plan.LengthLoad is { } move) seed += move.Length - 2;
        if (bound >= 0 && origin >= 8) seed += 2;
        if (plan.Finish != 0) seed += 2;
        if (plan.FinishExtension.HasValue) seed += 2;
        if (counter >= 8 || seed + 2 * (plan.Setup.Count + plan.Body.Count) + 4 > exit - begin ||
            plan.Body.Count > 60 || plan.Branches.Any(b => b.Target <= b.Site + 1)) return false;
        // A bottom-tested loop can move its old test label to the
        // empty exit. Preserve the DBcc header and retire the
        // alignment of the eliminated compare.
        // Moving the ascending index setup across the entry branch
        // must not add padding at the old comparison label.
        _assembler.RetireLoopAlignments(begin, exit, shortEntry && plan.Setup.Count != 0 ? null : loop);
        MoveLabelsToOffset(begin + 2, exit, begin);
        foreach (var branch in branches) _buffer.Branches.Remove(branch);
        if (coldEnd > cold)
        {
            MoveLabelsToOffset(cold, coldEnd, begin);
            _buffer.RemoveBytes(cold, coldEnd - cold);
        }
        int at = begin;
        if (plan.Prefix is { } prefix)
            foreach (int word in prefix) Write(word);
        if (longCountdown || testLongLength)
        {
            if (plan.LengthLoad is { } load)
            {
                Write(load.Opcode);
                if (load.Length == 6) Write((int)(load.ExtensionLong >> 16));
                if (load.Length > 2) Write((int)(load.Length == 6 ? load.ExtensionLong : load.ExtensionWord) & 0xFFFF);
            }
            else Write(testLongLength ? 0x4A80 | bound : 0x2000 | counter << 9 | bound);
            _buffer.Labels[done] = exit;
            _buffer.Branches.Add(new(at, done));
            if (shortEntry) Write(0x6702);
            else { Write(0x6700); Write(0); }
        }
        else if (bound >= 0)
        {
            if (bound != counter) Write(0x2000 | counter << 9 | bound);
            // Bias to trips minus one. For a span of eight, two quick
            // operations keep the short-input path cheap on the 000/020.
            // A word immediate uses the same space and one fewer instruction
            // on the 040/060. Larger spans always need the immediate.
            bool split = origin == 8 && _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
            if (origin < 8 || split)
                Write(0x5140 | (Math.Min(origin + 1, 8) & 7) << 9 | counter);
            else { Write(0x0440 | counter); Write(origin + 1); }
            _buffer.Labels[done] = exit;
            _buffer.Branches.Add(new(at, done));
            if (shortWord) Write(0x6502);
            else { Write(split ? 0x6300 : 0x6500); Write(0); }
            if (split) Write(0x5340 | counter);
        }
        else if (count <= 128) Write(0x7000 | counter << 9 | (count - 1));
        else { Write(0x303C | counter << 9); Write(count - 1); }
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[loop] = at;
        foreach (var (site, target, label) in plan.Branches)
        {
            if (_buffer.Labels.ContainsKey(label)) _buffer.Labels[label] = at + 2 * target;
            else
            {
                _assembler.AddGeneratedBranchLabel(label, at + 2 * target);
                _referencedLabelNames.Add(label);
                _unrelocatableLabelNames.Add(label);
            }
            _buffer.Branches.Add(new(at + 2 * site, label));
        }
        foreach (int word in plan.Body) Write(word);
        if (longCountdown)
        {
            Write(plan.LatchCompare ?? (0x5380 | counter));
            _buffer.Branches.Add(new(at, loop));
            Write(plan.LatchCompare.HasValue ? 0x6502 : 0x6602);
        }
        else
        {
            _buffer.Branches.Add(new(at, loop, CanRelaxToShort: false));
            Write(0x50C8 | plan.ExitCondition << 8 | counter); Write(0);
        }
        if (plan.Finish != 0) Write(plan.Finish);
        if (plan.FinishExtension is int extension) Write(extension);
        if (at < exit) _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    // Reuse a register written by the original loop before taking
    // another dead register. The caller excludes live values and bases.
    private static int TakeStreamData(ref int free, int preferred)
    {
        if (free == 0) return -1;
        int options = (free & preferred) != 0 ? free & preferred : free;
        int reg = System.Numerics.BitOperations.TrailingZeroCount((uint)options);
        free &= ~(1 << reg);
        return reg;
    }

    private readonly record struct StreamSample(StreamPointer Pointer, int Value, bool Signed);

    // The 68020+ emitter uses EXTB.L for a signed byte. Also accept
    // the two extensions when an earlier pass kept them separate.
    private bool ReadSampleExtension(IReadOnlyList<M68kEmittedInstruction> code, ref int at,
        int end, int stride, int value, bool wordResult = false)
    {
        if (at >= end) return false;
        int pos = at;
        if (stride == 1 && _cpu != M68kCpuTarget.M68000 && code[pos].Opcode == (0x49C0 | value))
        {
            at++;
            return true;
        }
        if (stride == 1 && code[pos++].Opcode != (0x4880 | value)) return false;
        if (pos < end && code[pos].Opcode == (0x48C0 | value)) pos++;
        else if (!wordResult || stride != 1) return false;
        at = pos;
        return true;
    }

    private List<int> SampleExtensions(int stride, int value) =>
        stride != 1 ? [0x48C0 | value] : _cpu == M68kCpuTarget.M68000
            ? [0x4880 | value, 0x48C0 | value] : [0x49C0 | value];

    private bool ReadStreamSample(IReadOnlyList<M68kEmittedInstruction> code,
        ref int at, int end, StreamPointer pointer, out StreamSample sample, bool allowOffset = false, int zeroAboveByte = -1)
    {
        sample = default;
        if (at >= end || !allowOffset && pointer.Offset != 0 || pointer.Stride is not (1 or 2 or 4)) return false;
        int value = code[at].Opcode >> 9 & 7;
        bool clear = code[at].Opcode == (0x7000 | value << 9);
        if (clear) at++;
        if (at >= end || code[at++].Opcode != (StreamMove(pointer.Stride) | value << 9 | pointer.LoadMode))
            return false;
        bool signed = !clear && value != zeroAboveByte && pointer.Stride < 4;
        if (signed)
        {
            if (at < end && (code[at].Opcode & 0xF1FF) == (0x2000 | value))
                value = code[at++].Opcode >> 9 & 7;
            if (!ReadSampleExtension(code, ref at, end, pointer.Stride, value)) return false;
        }
        sample = new(pointer, value, signed);
        return true;
    }

    private static bool PreservesSamples(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int end, int samples, M68kInstructionDataflow flow)
    {
        for (int i = first; i < end; i++)
            if (!flow.TryGetFacts(code[i].Offset, out var facts) ||
                (facts.Effects.DefinesData & samples) != 0) return false;
        return true;
    }

    private static bool CheckAccumulatorRegisters(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, int update, int accumulator, int bases, int live, int written, M68kInstructionDataflow flow)
    {
        int result = accumulator < 0 ? 0 : 1 << accumulator;
        if ((written & (bases | (live & ~result))) != 0) return false;
        if (accumulator < 0) return true;
        for (int i = start; i < end; i++)
            if (i != update && (!flow.TryGetFacts(code[i].Offset, out var facts) ||
                ((facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8) & result) != 0)) return false;
        return true;
    }

    private static int StreamMove(int stride) => stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };

    // An indexed destination uses the MOVE destination fields, unlike
    // the indexed source accepted by TryStreamPointer.
    private static bool ReadStreamStore(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, out StreamPointer output, out int value)
    {
        value = -1;
        int at = first;
        int store = code[end - 1].Opcode;
        if ((store & 0x01F8) == 0x0180)
        {
            output = default;
            int address = store >> 9 & 7;
            if (!TryScaledIndex(code, ref at, end, index, true, out int temp, out int stride,
                out int offset) || offset != 0 || address == 7 || temp >= 8 ||
                code[end - 1].ExtensionWord != (temp << 12 | 0x0800)) return false;
            output = new(8 + address, address, stride, 0, temp == index ? 0 : 1 << temp);
        }
        else if (!TryStreamPointer(code, ref at, end, index, out output) || output.Offset != 0 ||
            output.Scratch == 0) return false;
        if (output.Stride is not (1 or 2 or 4) || at >= end) return false;
        int size = StreamMove(output.Stride);
        int source = store & 7;
        if (store != (size | output.Cursor << 9 | (output.Scratch == 0 ? 0x180 : 0x80) | source)) return false;
        value = source;
        if (at + 2 == end && (code[at].Opcode & 0xFFF8) == (size | source << 9))
            value = code[at++].Opcode & 7;
        return at + 1 == end && (output.Temp & (1 << value)) == 0;
    }
}
