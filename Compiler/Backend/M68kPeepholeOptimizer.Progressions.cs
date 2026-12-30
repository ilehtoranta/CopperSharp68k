/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Copy only the original straight-line register operations, with no
    // extra words, memory effects or uses of the recycled registers.
    private static bool AppendDataSteps(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int step, int reserved, ArithmeticStream plan, M68kInstructionDataflow flow)
    {
        for (int n = first; n < step; n++)
        {
            var op = code[n];
            if (op.Length != 2 || !IsCountedLoopInstruction(op.Opcode) ||
                !flow.TryGetFacts(op.Offset, out var f) ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & reserved) != 0 ||
                (f.Effects.ReadsMemory | f.Effects.WritesMemory) != M68kMemorySet.None ||
                (f.Effects.UsesAddress | f.Effects.DefinesAddress) != 0) return false;
            plan.Body.Add(op.Opcode);
        }
        return true;
    }

    // A three-instruction contribution can put either operand in the
    // temporary. Return the invariant operand independently of the order.
    private static bool TryIndexSample(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int index, out int source, out int temp, out int sample, bool product = false)
    {
        int move = code[first].Opcode;
        temp = move >> 9 & 7;
        source = move & 15;
        int op = code[first + 1].Opcode;
        sample = op & 0xF1F8;
        var (right, result) = LongOperands(op);
        if (product && (op & 0xFFF8) == 0x4C00 && code[first + 1].Length == 4 &&
            code[first + 1].ExtensionWord == (temp << 12 | 0x0800))
        {
            sample = 0x4C00;
            result = temp;
        }
        else if (sample is not (0xD080 or 0xC080 or 0x8080 or 0xB180) &&
            (!product || sample is not (0xC0C0 or 0xC1C0))) return false;
        if ((move & 0xF1F0) != 0x2000 || temp == index || temp == source ||
            result != temp || right == temp) return false;
        if (source == index) source = right;
        else if (right != index) return false;
        return source != index && source != 15;
    }

    // A wrapping sum, difference or bitwise reduction over the indices
    // (or a pure function of an index and an invariant register) has the
    // same value in either order. The long decrement retains the empty
    // path even for signed INT_MIN. No word bound is needed.
    private bool TryReverseIndexReduction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool guardEntry = false)
    {
        if (i + 6 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7, header = i + 1;
        bool bottom = (code[header].Opcode & 0xFF00) == 0x6000;
        if (bottom && guardEntry) return false;
        if (!bottom && DataMoveWidth(code[header].Opcode) == 4) header++;
        int first = bottom ? header + 1 : header + 2;
        if (first + 1 >= code.Count) return false;
        bool map = TryIndexSample(code, first, index, out int sample, out int temp, out _);
        int use = first + (map ? 2 : 0), step = use + 1;
        int test = bottom ? step + 1 : header;
        int back = bottom ? test + 1 : step + 1;
        if (back + 1 >= code.Count || (code[test].Opcode & 0xFFF8) != (0xB080 | index << 9))
            return false;
        int begin = code[i].Offset, end = code[back + 1].Offset;
        int bound = code[test].Opcode & 7;
        var check = code[test + 1];
        var jump = code[bottom ? header : back];
        var update = code[use];
        var (source, sum) = LongOperands(update.Opcode);
        if (source != (map ? temp : index) || !RunBody.Distinct(index, bound, sum) ||
            map && !RunBody.Distinct(index, bound, sum, sample, temp) ||
            (update.Opcode & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180) ||
            code[step].Opcode != (0x5280 | index) ||
            (jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != code[test].Offset ||
            !TryGetBranch(code[bottom ? header : test + 1].Offset, out _) ||
            !TryGetBranch(code[back].Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, end, repeat, bottom ? jump.Offset : code[first].Offset, code[back].Offset) ||
            HasNamedEntry(begin, end) || !flow.TryGetFacts(end, out var exit) ||
            exit.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (exit.LiveDataBefore & (1 << index | 1 << bound | (map ? 1 << temp : 0))) != 0) return false;
        int branch = check.Opcode & 0xFF00;
        if (bottom ? branch is not (0x6500 or 0x6D00) || check.TargetOffset != code[first].Offset :
            branch is not (0x6400 or 0x6C00) || check.TargetOffset != end) return false;
        for (int n = i; n <= back; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded ||
                // A folded frame load can contain an unreferenced IL
                // position. The load and its operand remain intact.
                HasInternalLabel(op) && (header != i + 2 || n != i + 1 ||
                    !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + op.Length)) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                n != test + 1 && op.Offset != jump.Offset && op.Kind != M68kInstructionKind.Normal)
                return false;
        }
        // A load of the initial accumulator may separate the index
        // seed from the loop. Its address and memory order stay intact.
        if (header == i + 2 &&
            ((code[i + 1].Opcode >> 9 & 7) != sum ||
             !flow.TryGetFacts(code[i + 1].Offset, out var f) || f.Effects.IsBarrier ||
             (f.Effects.UsesData & (1 << index)) != 0 ||
             f.Effects.DefinesData != 1 << sum || f.Effects.DefinesAddress != 0)) return false;

        _buffer.WriteWord(code[test].Offset, 0x5380 | bound);
        _buffer.WriteWord(check.Offset, check.Opcode ^ 0x100);
        var read = map && (code[first].Opcode & 15) != index ? code[first + 1] : code[first];
        _buffer.WriteWord(read.Offset, (read.Opcode & 0xF1F8) == 0xB180
            ? (read.Opcode & 0xF1FF) | bound << 9 : (read.Opcode & ~7) | bound);
        if (guardEntry)
        {
            // Keep the entry test in front on the 000 and 020. A BRA
            // to the latch costs more on empty input than the original
            // MOVEQ and compare. Reuse the step for the latch decrement.
            _buffer.WriteWord(code[step].Offset, 0x5380 | bound);
            _buffer.WriteWord(jump.Offset, branch | (jump.Opcode & 255));
            _buffer.Labels[repeat.Target] = code[first].Offset;
        }
        else
        {
            int next = code[step + 1].Offset;
            MoveLabelsToOffset(next - 2, next, next);
            _buffer.RemoveBytes(next - 2, 2);
        }
        MoveLabelsToOffset(begin, begin + 2, begin + 2);
        _buffer.RemoveBytes(begin, 2);
        return true;
    }

    // A one-operation countdown need not materialize every partial
    // result. AND and OR are idempotent. A repeated addition or subtraction
    // wraps modulo 2^32, including an initial zero count (2^32 updates).
    private bool TryFoldRepeatedUpdate(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        var update = code[i];
        int op = update.Opcode, kind = op & 0xF1F8;
        bool logical = kind is 0x8000 or 0x8040 or 0x8080 or 0xC000 or 0xC040 or 0xC080;
        // The modeled long multiply is cheap enough even for one trip
        // on the 040 and 060. Keep the 000 and 020 additive loops.
        if (!logical && (kind is not (0xD080 or 0x9080) ||
            _cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060))) return false;
        var step = code[i + 1];
        bool word = (step.Opcode & 0xFFF8) == 0x51C8;
        int counter = step.Opcode & 7, input = op & 7, result = op >> 9 & 7;
        if (word ? !logical : i + 3 >= code.Count || step.Opcode != (0x5380 | counter)) return false;
        var latch = code[word ? i + 1 : i + 2];
        int begin = update.Offset, end = latch.Offset + latch.Length;
        if (!RunBody.Distinct(counter, input, result) || update.Length != 2 || !PlainOperand(update) ||
            step.Offset != begin + 2 ||
            !word && ((latch.Opcode & 0xFF00) != 0x6600 || !PlainOperand(step) || latch.Offset != begin + 4) ||
            latch.TargetOffset != begin || !TryGetBranch(latch.Offset, out var repeat) ||
            HasInternalLabel(latch) || HasAddressFixup(latch) || _assembler.TryGetInstructionEffects(latch.Offset, out _) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, begin) ||
            !flow.TryGetFacts(end, out var exit) || (exit.LiveDataBefore & (1 << counter)) != 0 ||
            !word && exit.LiveConditionsBefore != M68kConditionCodeSet.None) return false;

        if (logical)
        {
            if (RisksLoopPadding(end, end - begin - 2)) return false;
            return ReplaceRegisterSequence(begin, end, [op], repeat);
        }
        // The counter is always available as the product destination.
        // Prefer a dying input to enable a subsequent return-register fold.
        bool keep = (exit.LiveDataBefore & (1 << input)) != 0;
        int product = keep ? counter : input;
        return ReplaceRegisterSequence(begin, end, [0x4C00 | (keep ? input : counter),
            0x0800 | product << 12, (op & ~7) | product], repeat, allowEqualSize: true);
    }

    // After rotation, a loop can have a separate entry block. If the
    // body computes the next index twice, update it once and use that
    // value directly in the reduction. Keep any live X from the step.
    private bool TryShareQuickStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 3 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2000) return false;
        int index = code[i].Opcode & 7, temp = code[i].Opcode >> 9 & 7;
        int add = code[i + 1].Opcode, op = code[i + 2].Opcode, kind = op & 0xF138;
        var last = code[i + 3];
        bool copy = last.Opcode == (0x2000 | index << 9 | temp);
        int step = copy ? (add & ~7) | index : last.Opcode;
        int input = kind == 0xB100 ? op >> 9 & 7 : op & 7;
        int sum = kind == 0xB100 ? op & 7 : op >> 9 & 7;
        // ADDA and SUBA preserve the step's flags and use a separate
        // address register, even if its number matches the counter.
        bool address = (op & 0xF1F8) is 0x90C0 or 0x91C0 or 0xD0C0 or 0xD1C0;
        int width = address ? ((op & 0x100) == 0 ? 0x40 : 0x80) : op & 0xC0;
        // A narrowed temporary still provides all the low bits consumed
        // by a byte or word reduction. Retain the index's actual width.
        if ((add & 0xF03F) != (0x5000 | temp) || (step & 0xFF3F) != ((add & 0xFF00) | index) ||
            (add & 0xC0) == 0xC0 || (step & 0xC0) == 0xC0 ||
            width > Math.Min(add & 0xC0, step & 0xC0) ||
            !address && kind is not (0xD000 or 0x9000 or 0x8000 or 0xC000 or 0xB100) ||
            input != temp || (address ? sum == 7 || index == temp : !RunBody.Distinct(index, temp, sum)) ||
            !flow.TryGetFacts(last.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            (!address || copy) && (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !copy && !address && kind is 0xD000 or 0x9000 && output.LiveConditionsAfter != M68kConditionCodeSet.None)
            return false;

        int start = code[i].Offset, end = last.Offset + 2;
        if (_assembler.HasRequestedAlignmentInRange(start + 1, end) || RisksLoopPadding(end, 4)) return false;
        for (int n = i; n <= i + 3; n++)
        {
            if (code[n].Offset != start + 2 * (n - i) || !PlainOperand(code[n]) ||
                n != i && (flow.PredecessorsOf(n) is not [var prior] || prior != n - 1 ||
                    !HasOnlyLocalEntries(code[n], code, flow.PredecessorsOf(n)))) return false;
        }
        int reduce = kind == 0xB100 ? (op & 0xF1FF) | index << 9 : (op & ~7) | index;
        return ReplaceRegisterSequence(start, end, [step, reduce], null);
    }

    // A rotated loop may have a separate entry block that jumps to
    // the comparison. Copy the limit to the dead index in that block
    // and test its flags at the latch. This also handles a zero count
    // or a negative signed count without entering the body.
    private bool TryFoldRotatedReduction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xFFF8) != 0x5280) return false;
        int index = code[i].Opcode & 7, op = code[i + 1].Opcode;
        var (source, sum) = LongOperands(op);
        var test = code[i + 2];
        var back = code[i + 3];
        int length = test.Opcode & 7, cc = back.Opcode & 0xFF00;
        if (source != index || !RunBody.Distinct(index, sum, length) ||
            (op & 0xF1F8) is not (0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB180) ||
            test.Opcode != (0xB080 | index << 9 | length) ||
            cc is not (0x6500 or 0x6D00) || back.TargetOffset != code[i].Offset || !TryGetBranch(back.Offset, out _) ||
            flow.PredecessorsOf(i) is not [var repeat] || repeat != i + 3 ||
            flow.PredecessorsOf(i + 1) is not [var body] || body != i ||
            flow.PredecessorsOf(i + 3) is not [var prior] || prior != i + 2 ||
            !flow.TryGetFacts(code[i + 4].Offset, out var output) || (output.LiveDataBefore & (1 << index)) != 0 ||
            output.LiveConditionsBefore != M68kConditionCodeSet.None || RisksLoopPadding(back.Offset, 2)) return false;

        var entries = flow.PredecessorsOf(i + 2);
        if (entries.Count != 2 || !entries.Contains(i + 1)) return false;
        int entry = entries[0] == i + 1 ? entries[1] : entries[0];
        if (entry < 1 || entry >= i && entry < i + 5 ||
            flow.PredecessorsOf(entry) is not [var seed] || seed != entry - 1 ||
            code[seed].Opcode != (0x7000 | index << 9) || !PlainOperand(code[seed]) ||
            code[seed].Offset + 2 != code[entry].Offset || (code[entry].Opcode & 0xFF00) != 0x6000 ||
            code[entry].TargetOffset != test.Offset || !TryGetBranch(code[entry].Offset, out _) ||
            !code[entry].IsDecoded || HasInternalLabel(code[entry]) || HasAddressFixup(code[entry]) ||
            _assembler.TryGetInstructionEffects(code[entry].Offset, out _) ||
            !HasOnlyLocalEntries(code[entry], code, flow.PredecessorsOf(entry))) return false;
        for (int n = i; n <= i + 3; n++)
        {
            var word = code[n];
            if (word.Offset + word.Length != code[n + 1].Offset || !word.IsDecoded || HasInternalLabel(word) ||
                HasAddressFixup(word) || _assembler.TryGetInstructionEffects(word.Offset, out _) ||
                !HasOnlyLocalEntries(word, code, flow.PredecessorsOf(n))) return false;
        }

        _buffer.WriteWord(code[seed].Offset, 0x2000 | index << 9 | length);
        _buffer.WriteWord(code[i].Offset, op);
        _buffer.WriteWord(code[i + 1].Offset, 0x5380 | index);
        _buffer.WriteWord(back.Offset, (cc == 0x6500 ? 0x6600 : 0x6E00) | (back.Opcode & 255));
        _assembler.RetireLoopAlignments(test.Offset - 1, back.Offset);
        MoveLabelsToOffset(test.Offset, back.Offset, back.Offset);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;
    }

    // A one-based reduction over i + 1 can consume n, n-1, ..., 1
    // directly. Keep the optional invariant guard outside the countdown.
    private bool TryFoldOneBasedReduction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7, test = i + 1;
        bool guarded = (code[test].Opcode & 0xFFF8) == 0x4A80;
        if (guarded) test += 2;
        if (test + 7 >= code.Count) return false;
        int length = code[test].Opcode & 7, temp = code[test + 2].Opcode >> 9 & 7;
        var check = code[test + 1];
        var step = code[test + 4];
        var jump = code[test + 6];
        int begin = code[i].Offset, end = code[test + 7].Offset;
        var (source, sum) = LongOperands(step.Opcode);
        if (!RunBody.Distinct(index, length, temp, sum) ||
            code[test].Opcode != (0xB080 | index << 9 | length) ||
            (check.Opcode & 0xFF00) is not (0x6400 or 0x6C00) || check.TargetOffset != end ||
            code[test + 2].Opcode != (0x2000 | temp << 9 | index) ||
            code[test + 3].Opcode != (0x5280 | temp) || source != temp ||
            (step.Opcode & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180) ||
            code[test + 5].Opcode != (0x5280 | index) ||
            (jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != code[test].Offset ||
            !TryGetBranch(check.Offset, out var done) || !TryGetBranch(jump.Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, jump.Offset) || HasNamedEntry(begin, end) ||
            !flow.TryGetFacts(end, out var exit) || exit.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (exit.LiveDataBefore & (1 << index | 1 << temp)) != 0) return false;
        BranchFixup skip = default;
        if (guarded && ((code[i + 1].Opcode & 7) == index ||
            (code[i + 2].Opcode & 0xFF00) != 0x6700 || code[i + 2].TargetOffset != end ||
            !TryGetBranch(code[i + 2].Offset, out skip))) return false;
        for (int n = i; n <= test + 6; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }

        _assembler.RetireLoopAlignments(begin, end, repeat.Target);
        MoveLabelsToOffset(begin + 2, end, begin);
        _buffer.Branches.Remove(repeat);
        _buffer.Branches.Remove(done);
        int at = begin;
        if (guarded)
        {
            _buffer.Branches.Remove(skip);
            Write(code[i + 1].Opcode);
            Branch(0x6700, skip.Target);
        }
        Write(0x2000 | index << 9 | length);
        Branch((check.Opcode & 0xFF00) == 0x6400 ? 0x6700 : 0x6F00, done.Target);
        _buffer.Labels[repeat.Target] = at;
        Write((step.Opcode & 0xF1F8) == 0xB180 ?
            (step.Opcode & 0xF1FF) | index << 9 : (step.Opcode & ~7) | index);
        Write(0x5380 | index);
        Branch(0x6600, repeat.Target);
        if (at < end) _buffer.RemoveBytes(at, end - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
        void Branch(int opcode, string target)
        {
            _buffer.Branches.Add(new(at, target));
            Write(opcode); Write(0);
        }
    }

    // A nonnegative count is incremented while a second unsigned input
    // remains nonzero, decrementing that input on exactly the same path.
    // The result is the unsigned minimum of the two inputs, even when
    // the outer count extends past the last productive iteration.
    private bool TryFoldLimitedCount(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 12 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2000 ||
            (code[i + 2].Opcode & 0xF1FF) != 0x7000) return false;
        int result = code[i].Opcode & 7, left = code[i].Opcode >> 9 & 7;
        int index = code[i + 2].Opcode >> 9 & 7, right = code[i + 5].Opcode & 7;
        if (!RunBody.Distinct(left, right, result, index) ||
            code[i + 1].Opcode != (0x7000 | result << 9) ||
            code[i + 4].Opcode != (0x5280 | index) ||
            code[i + 5].Opcode != (0xB080 | index << 9 | right) ||
            code[i + 7].Opcode != (0x4A80 | left) ||
            code[i + 9].Opcode != (0x5280 | result) ||
            code[i + 10].Opcode != (0x5380 | left)) return false;
        int begin = code[i].Offset, end = code[i + 12].Offset, step = code[i + 4].Offset;
        if (!Edge(3, 0x6000, code[i + 5].Offset, out var initial) ||
            !Edge(6, 0x6400, end, out var stop) || !Edge(8, 0x6700, step, out var skip) ||
            !Edge(11, 0x6000, step, out var repeat) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, code[i + 11].Offset) ||
            HasNamedEntry(begin, end) || !flow.TryGetFacts(end, out var output) ||
            (output.LiveDataBefore & (1 << index | 1 << left)) != 0 ||
            output.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        for (int n = i; n < i + 12; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }

        _assembler.RetireLoopAlignments(begin, end);
        MoveLabelsToOffset(begin + 2, end, begin);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(stop);
        _buffer.Branches.Remove(skip);
        _buffer.Branches.Remove(repeat);
        _buffer.WriteWord(begin, 0xB080 | result << 9 | right);
        _buffer.WriteWord(begin + 2, 0x6300); // BLS done
        _buffer.WriteWord(begin + 4, 0);
        _buffer.WriteWord(begin + 6, 0x2000 | result << 9 | right);
        _buffer.Branches.Add(new(begin + 2, stop.Target));
        _buffer.RemoveBytes(begin + 8, end - begin - 8);
        return true;

        bool Edge(int offset, int branch, int target, out BranchFixup edge)
        {
            var op = code[i + offset];
            edge = default;
            return (op.Opcode & 0xFF00) == branch && op.TargetOffset == target &&
                TryGetBranch(op.Offset, out edge);
        }
    }

    // After min(length, limit) updates only the private index still
    // changes. Run the prefix with a long length and a word cap. DBEQ
    // stops on either the last subtraction or the cap's final decrement.
    private bool TryFoldCappedReduction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 10 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000 ||
            !TryReadLoopLimit(code[i + 1], out int cap, out int limit)) return false;
        int index = code[i].Opcode >> 9 & 7, head = i + 2;
        // A small positive bound may already use a two-word literal.
        if (limit <= 127 && (code[head].Opcode & 0xFF00) != 0x6000 && (code[head].Opcode & 7) == cap)
        {
            int op = code[head].Opcode;
            if ((op & 0xF1F8) is 0x5040 or 0x5080) limit += ImmediateShiftCount(op);
            else if ((op & 0xFFF8) is 0x4600 or 0x4640) limit ^= (op & 64) == 0 ? 255 : 65535;
            else if ((op & 0xFFF8) == 0x4840) limit <<= 16;
            else return false;
            head++;
        }
        if (limit is < 1 or > 65536 || head + 8 >= code.Count) return false;
        int length = code[head + 2].Opcode & 7;
        var enter = code[head];
        var step = code[head + 1];
        var stop = code[head + 3];
        var skip = code[head + 5];
        if (!RunBody.Distinct(index, length, cap) ||
            (enter.Opcode & 0xFF00) != 0x6000 || enter.TargetOffset != code[head + 2].Offset ||
            step.Opcode != (0x5280 | index) || code[head + 2].Opcode != (0xB080 | index << 9 | length) ||
            (stop.Opcode & 0xFF00) != 0x6400 || stop.TargetOffset is not int end ||
            code[head + 4].Opcode != (0xB080 | index << 9 | cap) ||
            (skip.Opcode & 0xFF00) != 0x6400 || skip.TargetOffset != step.Offset ||
            !TryGetInstructionIndex(code, end, out int exit) || exit < head + 8 || exit > head + 19 ||
            (code[exit - 1].Opcode & 0xFF00) != 0x6000 || code[exit - 1].TargetOffset != step.Offset ||
            !TryGetBranch(enter.Offset, out var initial) || !TryGetBranch(stop.Offset, out var done) ||
            !TryGetBranch(skip.Offset, out var bypass) || !TryGetBranch(code[exit - 1].Offset, out var back))
            return false;
        int begin = code[i].Offset, reserved = (1 << index) | (1 << length) | (1 << cap);
        if (!HasSingleLoopEntry(begin, end, back, enter.Offset, code[exit - 1].Offset) ||
            HasNamedEntry(begin, end) || !flow.TryGetFacts(end, out var after) ||
            (after.LiveDataBefore & reserved) != 0 || after.LiveConditionsBefore != M68kConditionCodeSet.None)
            return false;
        for (int n = i; n < exit; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                n >= head + 6 && n < exit - 1 && (!flow.TryGetFacts(op.Offset, out var f) ||
                    f.Effects.IsBarrier || f.Effects.ReadsConditions != M68kConditionCodeSet.None)) return false;
        }

        var plan = new ArithmeticStream { ExitCondition = 7 }; // DBEQ
        if (!AppendDataSteps(code, head + 6, exit - 1, reserved, plan, flow)) return false;
        if (limit <= 128 || limit == 65536) plan.Setup.Add(0x7000 | cap << 9 | ((limit - 1) & 255));
        else plan.Setup.AddRange([0x303C | cap << 9, limit - 1]);
        plan.Body.Add(0x5380 | length);
        return EmitArithmeticStream(begin, end, cap, length, 0, plan, initial.Target, done.Target,
            [initial, done, bypass, back], testLongLength: true);
    }

    // A fixed DBRA executes (unsigned low word + 1) times. If only the
    // exit needs an independent induction variable, initialize it directly
    // to the final value. Keep the header and its alignment in place.
    private bool TryReconstructDbraResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var init = code[i];
        var count = code[i + 1];
        bool quick = (init.Opcode & 0xF100) == 0x7000 && init.Length == 2;
        if (i + 5 >= code.Count || !quick && ((init.Opcode & 0xF1FF) != 0x203C || init.Length != 6) ||
            (count.Opcode & 0xF100) != 0x7000 || count.Length != 2 || !CanFoldOperands(init, count) ||
            count.Offset + 2 != code[i + 2].Offset) return false;
        int reg = init.Opcode >> 9 & 7, counter = count.Opcode >> 9 & 7;
        var head = code[i + 2];
        if (reg == counter || flow.PredecessorsOf(i + 2) is not { Count: 2 } incoming ||
            !incoming.Contains(i + 1)) return false;
        int back = incoming[0] == i + 1 ? incoming[1] : incoming[0];
        if (back < i + 4 || back > i + 26 || back + 1 >= code.Count) return false;
        var tail = code[back];
        var step = code[back - 1];
        int end = tail.Offset + tail.Length;
        if (tail.Kind != M68kInstructionKind.Dbcc || tail.Opcode != (0x51C8 | counter) ||
            tail.TargetOffset != head.Offset || !TryGetBranch(tail.Offset, out var repeat) ||
            (step.Opcode & 0xF0FF) != (0x5080 | reg) || step.Length != 2 ||
            !PlainOperand(step) || step.Offset + 2 != tail.Offset ||
            !flow.TryGetFacts(step.Offset, out var update) ||
            update.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !HasSingleLoopEntry(init.Offset, end, repeat, head.Offset, tail.Offset) ||
            _assembler.TryGetInstructionEffects(tail.Offset, out _) || HasInternalLabel(tail) ||
            _assembler.HasRequestedAlignmentInRange(step.Offset, end)) return false;
        for (int n = i + 2; n < back - 1; n++)
        {
            var op = code[n];
            if (!PlainOperand(op) || op.Offset + op.Length != code[n + 1].Offset ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                (facts.Effects.DefinesData & (1 << counter)) != 0 ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << reg)) != 0) return false;
        }
        int trips = unchecked((ushort)(sbyte)count.Opcode) + 1;
        int stride = QuickCount(step.Opcode) * ((step.Opcode & 0x100) == 0 ? 1 : -1);
        int initial = quick ? unchecked((sbyte)init.Opcode) : unchecked((int)init.ExtensionLong);
        int result = unchecked(initial + trips * stride);
        if (quick && (result < -128 || result > 127))
        {
            // Spend the removed step's word on one shift *after* DBRA.
            // The back edge skips it and the original exit PC stays fixed.
            if (trips < 4 || tail.Length != 4 || HasLabelAt(tail.Offset) ||
                HasLabelAt(step.Offset) || !tail.IsDecoded || HasAddressFixup(tail)) return false;
            for (int shift = 1; shift <= 8 && (result & ((1 << shift) - 1)) == 0; shift++)
            {
                int factor = result >> shift;
                if (factor is < -128 or > 127) continue;
                _buffer.WriteWord(init.Offset, (init.Opcode & 0xFF00) | (factor & 255));
                _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { OpcodeOffset = step.Offset };
                _buffer.WriteWord(step.Offset, tail.Opcode);
                _buffer.WriteWord(step.Offset + 2, 0);
                _buffer.WriteWord(end - 2, 0xE188 | (shift & 7) << 9 | reg);
                return true;
            }
            return false;
        }
        if (RisksLoopPadding(end, 2)) return false;
        if (quick)
        {
            _buffer.WriteWord(init.Offset, (init.Opcode & 0xFF00) | (result & 255));
        }
        else
        {
            _buffer.WriteWord(init.Offset + 2, (result >> 16) & 65535);
            _buffer.WriteWord(init.Offset + 4, result & 65535);
        }
        _buffer.RemoveBytes(step.Offset, 2);
        return true;
    }

    // Strength reduction can leave the old zero-based index with
    // nothing to do except increment. Keep the existing latch entry,
    // so an empty loop still bypasses every operation in the body.
    private bool TryDropUnusedIndex(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 5 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000 ||
            (code[i + 1].Opcode & 0xFF00) != 0x6000 ||
            code[i + 1].TargetOffset is not int latch || !TryGetBranch(code[i + 1].Offset, out var enter) ||
            !TryGetInstructionIndex(code, latch, out int test) || test < i + 4 || test > i + 26) return false;
        int index = code[i].Opcode >> 9 & 7, bound = code[test].Opcode & 7;
        bool counted = (code[test].Opcode & 0xFFF8) == 0x51C8;
        int back = counted ? test : test + 1;
        if (index == bound || back + 1 >= code.Count || code[test - 1].Opcode != (0x5280 | index) ||
            code[back].TargetOffset != code[i + 2].Offset || !TryGetBranch(code[back].Offset, out var repeat) ||
            !counted && (code[test].Opcode != (0xB080 | index << 9 | bound) ||
                (code[back].Opcode & 0xFF00) is not (0x6500 or 0x6D00) ||
                !HasUnsignedWordBound(code, i, bound, flow, out _, acceptQuickMask: true))) return false;
        int begin = code[i].Offset, end = code[back + 1].Offset;
        if (!HasSingleLoopEntry(begin, end, repeat, begin, latch) || HasNamedEntry(begin, end) ||
            !flow.TryGetFacts(end, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & (1 << index)) != 0 ||
            !counted && (after.LiveDataBefore & (1 << bound)) != 0) return false;

        int reserved = (1 << index) | (counted ? 0 : 1 << bound);
        for (int n = i; n <= back; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n == i + 1 || n == back) continue;
            if (op.Kind != M68kInstructionKind.Normal) return false;
            if (n >= i + 2 && n < test - 1 &&
                (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                    facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                    ((facts.Effects.UsesData | facts.Effects.DefinesData) & reserved) != 0)) return false;
        }

        // A terminal DBRA costs more than the original first test on
        // the 020. Bias the bound and skip the empty loop with BCS.
        bool guard = !counted && _cpu == M68kCpuTarget.M68020;
        if (!counted)
        {
            if (guard && end - begin > 120) return false;
            _assembler.RetireLoopAlignments(begin, end, repeat.Target);
            if (guard)
            {
                // Only the original entry jump could reach this
                // private comparison label. Reuse it for the exit.
                _buffer.Labels[enter.Target] = end;
                _buffer.Branches[_buffer.Branches.IndexOf(enter)] = enter with { CanRelaxToShort = false };
                _buffer.WriteWord(begin, 0x5340 | bound);
                _buffer.WriteWord(code[i + 1].Offset, 0x6502);
            }
            _buffer.Branches.Remove(repeat);
            MoveLabelsToOffset(latch + 2, end, latch);
            _buffer.WriteWord(latch, 0x51C8 | bound);
            _buffer.WriteWord(latch + 2, 0);
            _buffer.Branches.Add(new(latch, repeat.Target, CanRelaxToShort: false));
            if (end > latch + 4) _buffer.RemoveBytes(latch + 4, end - latch - 4);
        }
        MoveLabelsToOffset(latch - 2, latch, latch);
        _buffer.RemoveBytes(latch - 2, 2);
        if (guard)
        {
            if (code[i + 1].Length == 4) _buffer.RemoveBytes(begin + 4, 2);
        }
        else
        {
            MoveLabelsToOffset(begin, begin + 2, begin + 2);
            _buffer.RemoveBytes(begin, 2);
        }
        return true;
    }

    // Reuse a surviving bound or endpoint after a counted traversal. The
    // second loop can have a different body, counter and memory order.
    private bool TryReuseLoopSetup(IReadOnlyList<M68kEmittedInstruction> code, int back, int head,
        M68kInstructionDataflow flow)
    {
        int next = back + 1;
        if (next + 1 >= code.Count) return false;
        var tail = code[back];
        var second = code[next];
        bool address = (second.Opcode & 0xF1F8) == 0x41E8 && second.Length == 4;
        int dest = second.Opcode >> 9 & 7, source = second.Opcode & 7;
        if ((address ? source == 7 || dest == 7 : (second.Opcode & 0xF1F8) != 0x2000) ||
            !PlainOperand(second) || tail.Offset + tail.Length != second.Offset ||
            !TryGetInstructionIndex(code, head, out int body) || body >= back || back - body > 24 ||
            !TryGetBranch(tail.Offset, out var repeat)) return false;
        int i = body - (address ? 1 : 2);
        while (i >= 0 && i >= body - 10 && (code[i].Opcode & 0xF1FF) != (second.Opcode & 0xF1FF)) i--;
        if (i < 0 || i < body - 10) return false;
        var first = code[i];
        int holder = first.Opcode >> 9 & 7;
        if (source == holder || !PlainOperand(first) ||
            address && (holder == 7 || first.ExtensionWord != second.ExtensionWord)) return false;
        var adjust = code[i + 1];
        if (!address && ((adjust.Opcode & 7) != holder ||
            (adjust.Opcode & 0xFFF8) is not (0xE388 or 0xE588 or 0xE788 or 0x0280 or 0x5380) ||
            !CanFoldOperands(first, adjust))) return false;

        int start = i + (address ? 1 : 2);
        int tracked = (1 << source) | (1 << holder);
        for (int n = start; n <= back; n++)
        {
            var op = code[n];
            if (code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                !op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n == body - 1 && (op.Opcode & 0xFF00) == 0x6000 &&
                op.TargetOffset == tail.Offset && TryGetBranch(op.Offset, out _)) continue;
            if (op.Kind != (n == back ? M68kInstructionKind.Dbcc : M68kInstructionKind.Normal) ||
                !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier ||
                ((address ? facts.Effects.DefinesAddress : facts.Effects.DefinesData) & tracked) != 0)
                return false;
        }

        var last = address ? second : code[next + 1];
        if (!address && (last.Opcode != ((adjust.Opcode & ~7) | dest) ||
            !CanFoldOperands(second, last) || last.Length != adjust.Length ||
            last.Length == 6 && last.ExtensionLong != adjust.ExtensionLong ||
            !flow.TryGetFacts(last.Offset, out var result) ||
            result.LiveConditionsAfter != M68kConditionCodeSet.None)) return false;
        int end = last.Offset + last.Length, keep = dest == holder ? 0 : 2;
        int saved = end - second.Offset - keep;
        if (saved <= 0 || !HasSingleLoopEntry(first.Offset, end, repeat, first.Offset, tail.Offset) ||
            HasNamedEntry(first.Offset, end) || RisksLoopPadding(end, saved) ||
            _assembler.HasRequestedAlignmentInRange(second.Offset, end)) return false;
        if (keep != 0) _buffer.WriteWord(second.Offset, (address ? 0x2048 : 0x2000) | dest << 9 | holder);
        MoveLabelsToOffset(second.Offset + keep, end, end);
        _buffer.RemoveBytes(second.Offset + keep, saved);
        return true;
    }

    // BRA to DBRA executes the body exactly lowWord(count) times, including
    // zero. Capture the count in the existing result register before DBRA.
    private bool TryReconstructRuntimeResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        var entry = code[i + 1];
        if (i == 0 || (seed.Opcode & 0xF100) != 0x7000 || !PlainOperand(seed) ||
            (entry.Opcode & 0xFF00) != 0x6000 || entry.TargetOffset is not int latch ||
            !TryGetBranch(entry.Offset, out _) || !TryGetInstructionIndex(code, latch, out int back) ||
            back < i + 4 || back > i + 26 || back + 1 >= code.Count) return false;
        var tail = code[back];
        var step = code[back - 1];
        int counter = tail.Opcode & 7, result = seed.Opcode >> 9 & 7, end = latch + 4;
        if (counter == result || tail.Opcode != (0x51C8 | counter) || tail.Length != 4 ||
            tail.TargetOffset != code[i + 2].Offset || !TryGetBranch(latch, out var repeat) ||
            (step.Opcode & 0xF0FF) != (0x5080 | result) || step.Length != 2 || !PlainOperand(step) ||
            !flow.TryGetFacts(end, out var after) || (after.LiveDataBefore & (1 << result)) == 0 ||
            !flow.TryGetFacts(seed.Offset, out var init) || init.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !flow.TryGetFacts(step.Offset, out var update) || update.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !HasSingleLoopEntry(seed.Offset, end, repeat, seed.Offset, latch) || HasNamedEntry(seed.Offset, end) ||
            _assembler.HasRequestedAlignmentInRange(step.Offset, end)) return false;

        int stride = QuickCount(step.Opcode);
        if (stride is not (1 or 2 or 4 or 8)) return false;
        bool subtract = (step.Opcode & 0x100) != 0;
        bool combine = subtract || (seed.Opcode & 255) != 0;
        int source = counter, prefix = i;
        var previous = code[i - 1];
        // A still-live scaled length is already the complete increment.
        if (stride > 1 && i >= 2 && (previous.Opcode & 0xFFF8) ==
            (stride == 2 ? 0xE388 : stride == 4 ? 0xE588 : 0xE788))
        {
            source = previous.Opcode & 7;
            if (!RunBody.Distinct(counter, result, source) ||
                code[i - 2].Opcode != (0x2000 | source << 9 | counter) ||
                !CanFoldOperands(code[i - 2], previous) || !CanFoldOperands(previous, seed)) return false;
            prefix -= 2;
        }
        bool scale = stride > 1 && source == counter;
        if (combine && (scale || _assembler.HasRequestedAlignmentInRange(seed.Offset, end))) return false;

        // Two consecutive zero seeds with matching unit steps can both
        // capture the original count. The first step must also be private.
        int other = previous.Opcode >> 9 & 7;
        bool pair = !combine && stride == 1 && back >= i + 5 &&
            (previous.Opcode & 0xF1FF) == 0x7000 && RunBody.Distinct(counter, result, other) &&
            code[back - 2].Opcode == (0x5280 | other) && (after.LiveDataBefore & (1 << other)) != 0 &&
            CanFoldOperands(previous, seed) && CanFoldOperands(code[back - 2], step) &&
            !_assembler.HasRequestedAlignmentInRange(code[back - 2].Offset, step.Offset);
        if (pair) prefix--;
        int minimum = 0, bias = 0;
        if (prefix > 0 && (code[prefix - 1].Opcode & 0xF1FF) == (0x5080 | counter))
        {
            if (!CanFoldOperands(code[prefix - 1], code[prefix])) return false;
            prefix--;
            minimum = bias = QuickCount(code[prefix].Opcode);
        }
        else if (prefix >= 2 && (code[prefix - 1].Opcode & 0xFF00) == 0x6500)
        {
            var guard = code[prefix - 1];
            var cmp = code[prefix - 2];
            if (cmp.Opcode != (0x0C80 | counter) || cmp.Length != 6 || !PlainOperand(cmp) ||
                cmp.ExtensionLong > ushort.MaxValue || cmp.Offset + 6 != guard.Offset ||
                !guard.IsDecoded || guard.TargetOffset is not int skip || skip < end ||
                !TryGetBranch(guard.Offset, out _) || HasInternalLabel(guard) ||
                _assembler.TryGetInstructionEffects(guard.Offset, out _) ||
                guard.Offset + guard.Length != code[prefix].Offset ||
                !CanFoldAcrossUnreferencedIlLabels(cmp.Offset, code[prefix].Offset + 1) ||
                _assembler.HasReturnAddressInRange(cmp.Offset + 1, code[prefix].Offset + 1)) return false;
            minimum = (int)cmp.ExtensionLong;
            prefix -= 2;
        }
        if ((scale || combine) && minimum < 4 ||
            !HasUnsignedWordBound(code, prefix, counter, flow, out int max, acceptQuickMask: true) ||
            max + bias > ushort.MaxValue ||
            !scale && !combine && RisksLoopPadding(end, pair ? 4 : 2)) return false;

        for (int n = i; n <= back; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n < i + 2 || n >= back - 1) continue;
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || (facts.Effects.DefinesData & (1 << counter)) != 0 ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << result)) != 0 ||
                pair && n < back - 2 &&
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << other)) != 0) return false;
        }
        if (combine)
        {
            // Move the update into the preheader with the same byte budget.
            _buffer.RemoveBytes(step.Offset, 2);
            _buffer.InsertBytes(entry.Offset, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
            _buffer.WriteWord(entry.Offset, (subtract ? 0x9080 : 0xD080) | result << 9 | source);
            return true;
        }
        _buffer.WriteWord(seed.Offset, 0x2000 | result << 9 | source);
        if (pair)
        {
            _buffer.WriteWord(previous.Offset, 0x2000 | other << 9 | counter);
            _buffer.RemoveBytes(step.Offset - 2, 4);
        }
        else if (!scale) _buffer.RemoveBytes(step.Offset, 2);
        else
        {
            MoveLabelsToOffset(latch, end, step.Offset);
            _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { OpcodeOffset = step.Offset };
            _buffer.WriteWord(step.Offset, tail.Opcode);
            _buffer.WriteWord(step.Offset + 2, 0);
            _buffer.WriteWord(end - 2, (stride == 2 ? 0xD080 | result << 9 :
                stride == 4 ? 0xE588 : 0xE788) | result);
        }
        return true;
    }

    // A private repeated update can use the original length directly,
    // even when the update wraps around 32 bits.
    private bool TryFoldFinalStride(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 5 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000 ||
            (code[i + 1].Opcode & 0xFF00) != 0x6000 ||
            code[i + 1].TargetOffset is not int latch ||
            !TryGetBranch(code[i + 1].Offset, out var enter) ||
            !TryGetInstructionIndex(code, latch, out int test) || test != i + 4) return false;
        int index = code[i].Opcode >> 9 & 7, bound = code[test].Opcode & 7;
        int step = code[i + 2].Opcode, result = step & 7;
        int amount = step >> 9 & 7;
        if (amount == 0) amount = 8;
        if ((step & 0xF0F8) != 0x5080 || (amount & (amount - 1)) != 0 ||
            !RunBody.Distinct(index, result, bound) || code[test - 1].Opcode != (0x5280 | index) ||
            !HasUnsignedWordBound(code, i, bound, flow, out _, acceptQuickMask: true)) return false;
        bool countdown = (code[test].Opcode & 0xFFF8) == 0x51C8;
        int back = countdown ? test : test + 1;
        if (back + 1 >= code.Count || !countdown && (code[test].Opcode != (0xB080 | index << 9 | bound) ||
                (code[back].Opcode & 0xFF00) is not (0x6500 or 0x6D00)) ||
            code[back].TargetOffset != code[i + 2].Offset || !TryGetBranch(code[back].Offset, out var repeat))
            return false;
        int begin = code[i].Offset, end = code[back + 1].Offset;
        if (!HasSingleLoopEntry(begin, end, repeat, begin, latch) || HasNamedEntry(begin, end) ||
            !flow.TryGetFacts(end, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (after.LiveDataBefore & ((1 << index) | (1 << bound))) != 0) return false;
        for (int n = i; n <= back; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                n != i + 1 && n != back && op.Kind != M68kInstructionKind.Normal) return false;
        }

        List<int> words = [];
        if (amount == 2) words.Add(0xD080 | bound << 9 | bound);
        if (amount >= 4) words.Add((amount == 4 ? 0xE588 : 0xE788) | bound);
        words.Add(((step & 0x100) == 0 ? 0xD080 : 0x9080) | result << 9 | bound);
        _assembler.RetireLoopAlignments(begin, end);
        _buffer.Branches.Remove(enter);
        return ReplaceRegisterSequence(begin, end, words, repeat);
    }

    // Allocation can leave a second counter next to the loop index.
    // Reuse the masked length as the DBRA counter and either remove the
    // old index or turn it into the scaled term that the body consumes.
    private bool TryFoldIndexTerms(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7, header = i + 1;
        bool paired = (code[header].Opcode & 0xF100) == 0x7000;
        if (paired) header++;
        int bound = code[header].Opcode & 7;
        if (bound == index || code[header].Opcode != (0xB080 | index << 9 | bound)) return false;
        int begin = code[i].Offset;
        var check = code[header + 1];
        int first = header + 2;
        if ((check.Opcode & 0xFF00) is not (0x6400 or 0x6C00) ||
            check.TargetOffset is not int end || !TryGetBranch(check.Offset, out var done) ||
            !TryGetInstructionIndex(code, end, out int exit) || exit < first + 5 || exit > first + 24 ||
            (code[exit - 1].Opcode & 0xFF00) != 0x6000 || code[exit - 1].TargetOffset != code[header].Offset ||
            !TryGetBranch(code[exit - 1].Offset, out var repeat)) return false;
        int step = exit - (paired ? 3 : 2);
        if (code[step].Opcode != (0x5280 | index) ||
            !HasUnsignedWordBound(code, i, bound, flow, out _, acceptQuickMask: true) ||
            !HasSingleLoopEntry(begin, end, repeat, code[first].Offset, code[step].Offset) ||
            HasNamedEntry(begin, end)) return false;

        List<BranchFixup> branches = [done, repeat];
        if (!ScanRegisters(code, i, exit, index, step, bound, flow, branches, out int live, out _) ||
            (live & (1 << bound)) != 0) return false;
        var plan = new ArithmeticStream();
        if (paired)
        {
            int other = code[i + 1].Opcode >> 9 & 7;
            if (other == index || other == bound || (live & (1 << other)) != 0 ||
                (code[step + 1].Opcode & 0xF0FF) != (0x5080 | other)) return false;
            plan.Setup.Add(code[i + 1].Opcode);
            if (!AppendIndexTerms(code, first, step, index, bound, plan, flow)) return false;
            plan.Body.Add(code[step + 1].Opcode);
        }
        else if (!PlanInvariantSeries(code, first, step, index, bound, live, plan, flow))
            return false;
        // Compare both forms with relaxed branches. On the 020 a new
        // alignment word can consume the saving on the zero-trip guard.
        int available = end - begin - (check.Length - 2) - (code[exit - 1].Length - 2);
        if (available < 10 + 2 * (plan.Setup.Count + plan.Body.Count)) return false;
        return EmitArithmeticStream(begin, end, bound, bound, 0, plan, repeat.Target, done.Target, branches);
    }

    private static bool AppendIndexTerms(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int step, int index, int bound, ArithmeticStream plan, M68kInstructionDataflow flow)
    {
        int at = first, reserved = (1 << bound) | (1 << index);
        while (at < step && (code[at].Opcode & 0xF1FF) != (0x2000 | index)) at++;
        if (!AppendDataSteps(code, first, at, reserved, plan, flow)) return false;
        if (at == step) return true;
        // MOVE.L i,Dt / double or shift / ADDQ.L #k,Dt / ADD.L Dt,Dn.
        // Consume i * scale + k directly, then add scale once per trip.
        int temp = code[at++].Opcode >> 9 & 7;
        if (temp == index || temp == bound || at + 2 >= step) return false;
        int scale = code[at++].Opcode;
        int shift = scale == (0xD080 | temp << 9 | temp) ? 1 :
            (scale & 0xF1FF) == (0xE188 | temp) ? scale >> 9 & 7 : 0;
        int bias = code[at++].Opcode;
        var add = code[at++];
        int dest = add.Opcode >> 9 & 7;
        if (shift is < 1 or > 3 || (bias & 0xF1FF) != (0x5080 | temp) ||
            (add.Opcode & 0xF1FF) != (0xD080 | temp) || dest == temp ||
            (reserved & 1 << dest) != 0 || !flow.TryGetFacts(add.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0) return false;
        int initial = bias >> 9 & 7;
        plan.Setup.Add(0x7000 | index << 9 | (initial == 0 ? 8 : initial));
        plan.Body.Add(0xD080 | dest << 9 | index);
        if (!AppendDataSteps(code, at, step, reserved, plan, flow)) return false;
        plan.Body.Add(0x5080 | ((1 << shift) & 7) << 9 | index);
        return true;
    }

    // In a register-only reduction of f(base) + i, initialize the sample
    // once inside the nonempty path, then advance it in its own register.
    // The setup must start with a full definition and cannot depend on
    // either counter, the accumulator, memory, or live incoming flags.
    private static bool PlanInvariantSeries(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int step, int index, int bound, int live, ArithmeticStream plan, M68kInstructionDataflow flow)
    {
        var add = code[step - 2];
        var reduce = code[step - 1];
        int sample = add.Opcode >> 9 & 7;
        var (source, sum) = LongOperands(reduce.Opcode);
        if (add.Opcode != (0xD080 | sample << 9 | index) || source != sample ||
            (reduce.Opcode & 0xF1F8) is not (0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB180) ||
            !RunBody.Distinct(index, bound, sum, sample) || (live & (1 << sample)) != 0 ||
            !flow.TryGetFacts(code[first].Offset, out var input) ||
            (input.LiveDataBefore & (1 << sample)) != 0) return false;
        int seed = code[first].Opcode;
        if ((seed & 0xF100) != 0x7000 && (seed & 0xF1F8) != 0x2000 &&
            seed != (0x203C | sample << 9)) return false;
        int forbidden = 1 << index | 1 << bound | 1 << sum;
        for (int n = first; n < step - 2; n++)
        {
            var op = code[n];
            bool literal = op.Opcode == (0x203C | sample << 9) && op.Length == 6;
            bool invert = (op.Opcode & 0xFFF8) is 0x4600 or 0x4640 or 0x4680;
            if (!(literal || op.Length == 2 && (invert || IsCountedLoopInstruction(op.Opcode))) ||
                !flow.TryGetFacts(op.Offset, out var f) || f.Effects.DefinesData != 1 << sample ||
                (f.Effects.UsesData & forbidden) != 0 ||
                (f.Effects.UsesAddress | f.Effects.DefinesAddress) != 0 ||
                (f.Effects.ReadsMemory | f.Effects.WritesMemory) != M68kMemorySet.None) return false;
            plan.Setup.Add(op.Opcode);
            if (literal)
            {
                plan.Setup.Add((int)(op.ExtensionLong >> 16));
                plan.Setup.Add((int)(op.ExtensionLong & 0xFFFF));
            }
        }
        plan.Body.Add(reduce.Opcode);
        plan.Body.Add(0x5280 | sample);
        return true;
    }

    // Allocation may copy the bound to a spare before a loop body,
    // use its original register as a scratch, then copy the bound back
    // for the compare. If the index is only control state, it can count
    // down instead. Keep every operation in the body in its original order.
    private bool TryFoldSavedBound(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 9 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7;
        int jump = i + 1;
        while (jump <= i + 3 && (code[jump].Opcode & 0xF100) == 0x7000) jump++;
        if ((code[jump].Opcode & 0xFF00) != 0x6000 ||
            code[jump].TargetOffset is not int compare || !TryGetBranch(code[jump].Offset, out var enter) ||
            !TryGetInstructionIndex(code, compare, out int test) || test < jump + 4 || test > jump + 36 ||
            test + 4 >= code.Count || (code[test].Opcode & 0xFFF8) != (0xB080 | index << 9)) return false;
        int first = jump + 1, step = test - 2, exit = test + 4;
        int bound = code[test].Opcode & 7, saved = code[test - 1].Opcode & 7;
        int begin = code[i].Offset, end = code[exit].Offset;
        if (!RunBody.Distinct(index, bound, saved) ||
            code[step].Opcode != (0x5280 | index) || code[test - 1].Opcode != (0x2000 | bound << 9 | saved) ||
            (code[test + 1].Opcode & 0xFF00) is not (0x6400 or 0x6C00) ||
            code[test + 1].TargetOffset != end || !TryGetBranch(code[test + 1].Offset, out var done) ||
            code[test + 2].Opcode != (0x2000 | saved << 9 | bound) ||
            (code[test + 3].Opcode & 0xFF00) != 0x6000 || code[test + 3].TargetOffset != code[first].Offset ||
            !TryGetBranch(code[test + 3].Offset, out var repeat) ||
            !HasUnsignedWordBound(code, i, bound, flow, out _, acceptQuickMask: true) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, code[test + 3].Offset) || HasNamedEntry(begin, end))
            return false;

        List<BranchFixup> branches = [enter, done, repeat];
        int reserved = (1 << index) | (1 << saved);
        if (!ScanRegisters(code, i, exit, index, step, -1, flow, branches, out int live, out _) ||
            (live & (reserved | 1 << bound)) != 0 ||
            !flow.TryGetFacts(code[first].Offset, out var input) ||
            (input.LiveDataBefore & (1 << bound)) != 0) return false;
        var plan = new ArithmeticStream();
        for (int n = i + 1; n < jump; n++)
        {
            int reg = code[n].Opcode >> 9 & 7;
            if (((reserved | live | 1 << bound) & (1 << reg)) != 0) return false;
            plan.Setup.Add(code[n].Opcode);
        }
        if (!AppendDataSteps(code, first, step, reserved, plan, flow)) return false;
        _assembler.MoveLoopAlignment(enter.Target, repeat.Target);
        return EmitArithmeticStream(begin, end, index, bound, 0, plan, repeat.Target, done.Target, branches);
    }

    // The limit in i = k .. k + n * s, i += s, is sometimes rebuilt
    // inside the header. With an unsigned word n and small positive s
    // neither the limit nor the last increment can wrap. Keep the actual
    // index and all its uses, counting the n iterations directly.
    private bool TryFoldScaledBound(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count || (code[i].Opcode & 0xF1F0) != 0x7000) return false;
        int origin = code[i].Opcode & 15, index = code[i].Opcode >> 9 & 7;
        int header = i + 1, at = header;
        int product = code[at].Opcode >> 9 & 7;
        int stride = code[at].Opcode & 255;
        if (origin > 8 || stride is < 2 or > 8 || code[at++].Opcode != (0x7000 | product << 9 | stride) ||
            (code[at].Opcode & 0xFFF8) != (0xC0C0 | product << 9)) return false;
        int bound = code[at++].Opcode & 7;
        if (!RunBody.Distinct(index, product, bound)) return false;
        int limit = product;
        if ((code[at].Opcode & 0xF1FF) == (0x2000 | product))
        {
            limit = code[at++].Opcode >> 9 & 7;
            if (limit == index || limit == bound) return false;
        }
        if (origin != 0 && code[at++].Opcode != (0x5080 | (origin & 7) << 9 | limit)) return false;
        if (code[at++].Opcode != (0xB080 | index << 9 | limit)) return false;
        var check = code[at++];
        int begin = code[i].Offset;
        if ((check.Opcode & 0xFF00) is not (0x6400 or 0x6C00) ||
            check.TargetOffset is not int end || !TryGetBranch(check.Offset, out var done) ||
            !TryGetInstructionIndex(code, end, out int exit) || exit < at + 3 || exit > at + 32 ||
            code[exit - 2].Opcode != (0x5080 | (stride & 7) << 9 | index) ||
            (code[exit - 1].Opcode & 0xFF00) != 0x6000 || code[exit - 1].TargetOffset != code[header].Offset ||
            !TryGetBranch(code[exit - 1].Offset, out var repeat) ||
            !HasUnsignedWordBound(code, i, bound, flow, out _, acceptQuickMask: true) ||
            !HasSingleLoopEntry(begin, end, repeat, code[at].Offset, code[exit - 2].Offset) ||
            HasNamedEntry(begin, end)) return false;

        List<BranchFixup> branches = [done, repeat];
        int temps = 1 << product | 1 << limit;
        if (!ScanRegisters(code, i, exit, index, exit - 2, bound, flow, branches, out int live, out _) ||
            (live & (temps | 1 << bound)) != 0 ||
            !flow.TryGetFacts(code[at].Offset, out var input) || (input.LiveDataBefore & temps) != 0)
            return false;
        var plan = new ArithmeticStream();
        plan.Setup.Add(code[i].Opcode);
        if (!AppendDataSteps(code, at, exit - 1, 1 << bound, plan, flow)) return false;
        return EmitArithmeticStream(begin, end, bound, bound, 0, plan, repeat.Target, done.Target, branches);
    }

    // A group of sums or checksums may share base + i or base * i.
    // The sample itself can be the induction variable once the masked
    // length counts down in its original register.
    private bool TryFoldLinearReduction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 7 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7, begin = code[i].Offset;
        int first, step, exit, bound, header, test, back;
        int at = i + 1;
        bool split = _cpu == M68kCpuTarget.M68000 && (code[at].Opcode & 0xF1F8) == 0x2000 &&
            (code[at + 1].Opcode & 0xFF00) == 0x6000;
        // A temporary can take the bound out of a register which the
        // body reuses for the opposite progression (base - i).
        bool directTest = (code[at + 1].Opcode & 0xFFF8) == (0xB080 | index << 9);
        bool copyBound = !split && (code[at].Opcode & 0xF1F8) == 0x2000 &&
            (directTest || (code[at + 1].Opcode & 0xF1FF) == (0x2000 | index));
        if (split || copyBound) at++;
        bool countdown = false;
        bool bottom = (code[at].Opcode & 0xFF00) == 0x6000;
        var branches = new List<BranchFixup>();
        if (bottom)
        {
            if (code[at].TargetOffset is not int compare || !TryGetBranch(code[at].Offset, out var entry) ||
                !TryGetInstructionIndex(code, compare, out test) || test <= at + 3) return false;
            countdown = !split && (code[test].Opcode & 0xFFF8) == 0x51C8;
            if (!countdown && (code[test].Opcode & 0xFFF8) != (0xB080 | index << 9)) return false;
            branches.Add(entry);
            first = header = at + 1;
            bound = code[test].Opcode & 7;
            step = test - (split ? 2 : 1);
            back = test + (split ? 3 : countdown ? 0 : 1);
            exit = back + 1;
            if (exit >= code.Count || code[back].TargetOffset != code[first].Offset ||
                (!countdown && (code[back].Opcode & 0xFF00) != (split ? 0x6000 : 0x6500))) return false;
            if (split)
            {
                if ((code[test + 1].Opcode & 0xFF00) != 0x6400 ||
                    code[test + 1].TargetOffset != code[exit].Offset ||
                    !TryGetBranch(code[test + 1].Offset, out var done)) return false;
                branches.Add(done);
            }
        }
        else
        {
            header = at;
            int temp = code[at].Opcode >> 9 & 7;
            test = (code[at].Opcode & 0xFFF8) == (0xB080 | index << 9) ? at : at + 1;
            bound = code[test].Opcode & 7;
            if (test != at && (temp == index || code[at].Opcode != (0x2000 | temp << 9 | index)) || temp == bound ||
                code[test].Opcode != (0xB080 | temp << 9 | bound) ||
                (code[test + 1].Opcode & 0xFF00) is not (0x6400 or 0x6C00) ||
                code[test + 1].TargetOffset is not int target ||
                !TryGetInstructionIndex(code, target, out exit) || exit < i + 8 ||
                !TryGetBranch(code[test + 1].Offset, out var done)) return false;
            branches.Add(done);
            first = test + 2;
            step = exit - 2;
            back = exit - 1;
            if ((code[back].Opcode & 0xFF00) != 0x6000 || code[back].TargetOffset != code[at].Offset) return false;
        }

        int scratch = -1;
        if (copyBound)
        {
            scratch = code[i + 1].Opcode & 7;
            if ((code[i + 1].Opcode >> 9 & 7) != bound || scratch == bound || scratch == index ||
                scratch == (code[header].Opcode >> 9 & 7)) return false;
        }
        if (bound == index || step < first + 2 || step - first > 24 ||
            code[step].Opcode != (0x5280 | index) || !TryGetBranch(code[back].Offset, out var loop) ||
            !HasUnsignedWordBound(code, i, copyBound ? scratch : bound, flow, out _, acceptQuickMask: true) ||
            !HasSingleLoopEntry(begin, code[exit].Offset, loop, begin, code[back].Offset) ||
            HasNamedEntry(begin, code[exit].Offset) ||
            !flow.TryGetFacts(code[exit].Offset, out var output) ||
            output.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        string doneLabel = branches[^1].Target;
        branches.Add(loop);
        for (int p = i; p < exit; p++)
        {
            var op = code[p];
            if (op.Offset + op.Length != code[p + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                op.Kind != M68kInstructionKind.Normal &&
                !branches.Any(b => b.OpcodeOffset == op.Offset)) return false;
        }

        at = first;
        int term = code[at].Opcode >> 9 & 7;
        int basis = code[at].Opcode & 7;
        bool copy = (code[at].Opcode & 0xF1F8) == 0x2000;
        if (copy) at++;
        // A 68000 product with both inputs already available can use
        // the index directly for both low words. Check the entire
        // expansion and all its scratch registers before removing it.
        bool inlineProduct = _cpu == M68kCpuTarget.M68000 && !split && !copyBound &&
            copy && term == 0 && basis >= 4 && index >= 4 && bound >= 4 && at + 11 < step &&
            new RunBody(code, at).Match(0,
                0x2400, 0x2600 | index, 0x4842, 0x4843, 0xC4C0 | index, 0xC6C0, 0xD443,
                0x4842, 0x4242, 0xC0C0 | index, 0xD082);
        bool multiply = inlineProduct || split || at + 1 < step && code[at + 1].Opcode == 0x4C01;
        int dead = (1 << index) | (1 << bound) | (1 << term);
        if (inlineProduct)
        {
            at += 11;
            dead |= (1 << 2) | (1 << 3);
        }
        else if (multiply)
        {
            if (!copy || term != 0 || basis < 2 || index < 2 ||
                code[at++].Opcode != (0x2200 | index)) return false;
            dead |= 3;
            if (split)
            {
                // In the software product the two high cross terms use
                // D2/D3. A saved copy of the bound crosses the multiply.
                int saved = code[test - 1].Opcode & 7;
                if (bound != 0 || basis < 4 || index < 4 || saved < 4 ||
                    !RunBody.Distinct(saved, basis, index) ||
                    (code[i + 1].Opcode >> 9 & 7) != basis ||
                    code[test - 1].Opcode != (0x2000 | saved) || code[test + 2].Opcode != (0x2000 | saved << 9) ||
                    at + 11 >= step || !new RunBody(code, at).Match(0,
                        0x2400, 0x2601, 0x4842, 0x4843, 0xC4C1, 0xC6C0, 0xD443, 0x4842, 0x4242, 0xC0C1, 0xD082))
                    return false;
                at += 11;
                dead |= 15 | 1 << saved | 1 << basis;
                basis = code[i + 1].Opcode & 7;
            }
            else
            {
                if (_cpu == M68kCpuTarget.M68000 || bound < 2 ||
                    code[at].Length != 4 || code[at++].ExtensionWord != 0x0800) return false;
            }
        }
        else
        {
            // ADD.L accepts an address-register source too. Copy that
            // seed into the running data register once, without changing
            // the allocation of any accumulator or the address register.
            if ((code[at].Opcode & 0xFFF0) != (0xD080 | term << 9) ||
                (!copy && (bottom || test == header || term != (code[header].Opcode >> 9 & 7)))) return false;
            int add = code[at++].Opcode & 15;
            if (add == 15) return false;
            if (!copy || basis == index) basis = add;
            else if (add != index) return false;
        }
        if (copyBound)
        {
            if (multiply || term == scratch) return false;
            dead |= 1 << scratch;
        }
        if (!bottom) dead |= 1 << (code[header].Opcode >> 9 & 7);
        // When the original index reaches the exit, initialize it to the
        // trip count. A dead base can become the running sample instead.
        // Leave the DBRA entry and its zero-length behavior intact.
        if (countdown && !multiply && copy && step == at + 1 && basis < 8 && basis != index &&
            (output.LiveDataBefore & (1 << index)) != 0 &&
            (output.LiveDataBefore & (1 << basis | 1 << term)) == 0 &&
            (code[at].Opcode & 0xF1FF) == (0xD080 | term))
        {
            int sum = code[at].Opcode >> 9 & 7;
            if (!RunBody.Distinct(index, bound, term, basis, sum)) return false;
            _buffer.WriteWord(begin, 0x2000 | index << 9 | bound);
            _buffer.WriteWord(code[first].Offset, 0xD080 | sum << 9 | basis);
            _buffer.WriteWord(code[first + 1].Offset, 0x5280 | basis);
            MoveLabelsToOffset(code[at].Offset, code[test].Offset, code[first + 1].Offset);
            _buffer.RemoveBytes(code[at].Offset, 4);
            return true;
        }
        if (basis == index || basis == bound || term == index || (!split && term == bound) ||
            (!split && (dead & (1 << basis)) != 0) ||
            (dead & output.LiveDataBefore) != 0 || step - at < 2) return false;

        var plan = new ArithmeticStream();
        plan.Setup.Add((multiply ? 0x7000 : 0x2000 | basis) | index << 9);
        int uses = 0;
        bool alsoIndex = false, descending = false, readsBasis = false;
        for (; at < step; at++)
        {
            int word = code[at].Opcode;
            if (copyBound && !descending && at + 2 < step &&
                word == (0x2000 | term << 9 | basis) &&
                code[at + 1].Opcode == (0x9080 | term << 9 | index))
            {
                if (alsoIndex) return false;
                descending = true;
                at++;
                continue;
            }
            if (copyBound && !descending && at + 3 < step &&
                word == (0x2000 | scratch << 9 | index) &&
                code[at + 1].Opcode == (0x2000 | term << 9 | basis) &&
                code[at + 2].Opcode == (0x9080 | term << 9 | scratch))
            {
                if (alsoIndex) return false;
                descending = true;
                at += 2;
                continue;
            }
            int kind = word & 0xF1F8;
            bool xor = kind == 0xB180;
            if (kind is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0xD1C0 or 0x91C0) ||
                code[at].Length != 2) return false;
            int src = xor ? word >> 9 & 7 : word & 7;
            int dest = xor ? word & 7 : word >> 9 & 7;
            if ((kind & 0xC0) == 0xC0 ? dest == 7 || dest + 8 == basis : ((dead | 1 << basis) & (1 << dest)) != 0)
                return false;
            if (src == term)
            {
                uses++;
                if (!descending) word = Source(index);
            }
            else if (!multiply && !copyBound && src == index)
            {
                alsoIndex = true;
                word = Source(term);
            }
            else if ((dead & (1 << src)) != 0) return false;
            else if (src == basis) readsBasis = true;

            int Source(int reg) => xor ? (word & 0xF1FF) | reg << 9 : (word & ~7) | reg;
            plan.Body.Add(word);
        }
        if (uses < 2 || copyBound && !descending && !directTest) return false;
        // A dying base can be its own running sample. The original
        // index is then free, including when a second series uses the
        // old sample register. Preserve established 020 loop alignment.
        int sample = index;
        if (!multiply && basis < 8 && !readsBasis && (output.LiveDataBefore & (1 << basis)) == 0 &&
            (_cpu != M68kCpuTarget.M68020 || alsoIndex && !countdown) && AlreadyAssigned())
        {
            sample = basis;
            plan.Setup.Clear();
            for (int p = 0; p < plan.Body.Count; p++)
            {
                int word = plan.Body[p];
                if (LongOperands(word).Source != index) continue;
                plan.Body[p] = (word & 0xF1F8) == 0xB180 ? (word & 0xF1FF) | basis << 9 : (word & ~7) | basis;
            }
        }
        // A private MOVEA.L seed can load the running data register
        // directly, including on an empty loop. The other induction may
        // start from that value before either progression takes a step.
        int seed = basis >= 8 && (output.LiveAddressBefore & (1 << (basis - 8))) == 0 ? FindSeed() : -1;
        if (seed >= 0) plan.Setup.Clear();
        if (descending || alsoIndex)
        {
            // Keep the other series in the original sample temporary.
            plan.Setup.Add((descending ? 0x2000 | (seed >= 0 ? index : basis) : 0x7000) | term << 9);
            plan.Body.Add((descending ? 0x5380 : 0x5280) | term);
        }
        plan.Body.Add(multiply ? 0xD080 | index << 9 | basis : 0x5280 | sample);
        int end = code[exit].Offset;
        // Both old branches can relax, as can the new zero-trip guard.
        // An existing DBRA already has a single short entry branch.
        int required = 10 + 2 * (plan.Setup.Count + plan.Body.Count);
        // Reserve one further word when a rotated 020 loop can need
        // new padding at the body.
        int margin = countdown ? 0 : _cpu == M68kCpuTarget.M68020 && (bottom || seed < 0) ? 4 : 2;
        // Once both branches are already short there are no branch
        // extension words left to count against the replacement.
        bool compact = basis >= 8 && !countdown && code[back].Length == 2 &&
            code[bottom ? i + 1 : test + 1].Length == 2 &&
            !_assembler.HasRequestedAlignmentInRange(begin, end);
        if (compact)
        {
            margin = 0;
            required -= 2; // The zero-trip branch also fits in one word.
        }
        if (end - begin < required + margin) return false;
        if (bottom) _assembler.MoveLoopAlignment(branches[0].Target, loop.Target);
        // The preheader copy is removed. Count down in its original source.
        int length = copyBound ? scratch : bound;
        if (!EmitArithmeticStream(begin, end, length, length, 0, plan, loop.Target, doneLabel, branches,
                compactEntry: compact))
            return false;
        if (seed >= 0)
            _buffer.WriteWord(code[seed].Offset, 0x2000 | index << 9 | (code[seed].Opcode & 63));
        return true;

        int FindSeed()
        {
            int addressBit = 1 << (basis - 8);
            for (int p = i - 1; p >= 0 && p >= i - 16; p--)
            {
                var op = code[p];
                if (!CanFoldOperands(op, code[p + 1]) ||
                    flow.PredecessorsOf(p + 1) is not [var prior] || prior != p ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return -1;
                if ((op.Opcode & 0xFFC0) == (0x2040 | (basis - 8) << 9) &&
                    (op.Opcode & 63) <= 57 &&
                    (f.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0 &&
                    (f.LiveDataAfter & (1 << index)) == 0) return p;
                if (((f.Effects.UsesAddress | f.Effects.DefinesAddress) & addressBit) != 0 ||
                    ((f.Effects.UsesData | f.Effects.DefinesData) & (1 << index)) != 0) return -1;
            }
            return -1;
        }

        bool AlreadyAssigned()
        {
            if (basis < 2) return true;
            for (int p = i - 1; p >= 0 && p >= i - 16; p--)
            {
                if (flow.PredecessorsOf(p + 1) is not [var prior] || prior != p ||
                    !flow.TryGetFacts(code[p].Offset, out var f)) return false;
                if ((f.Effects.DefinesData & (1 << basis)) != 0)
                    return code[p].Kind == M68kInstructionKind.Normal && !f.Effects.IsBarrier;
            }
            return false;
        }
    }

    // A fixed store of each index followed by a sum of the same indices.
    // Reuse the zero-seeded result as the DBRA counter and restore the
    // triangular sum at the exit. Stores retain their size and order.
    private bool TryFoldIndexStores(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000 ||
            (code[i + 1].Opcode & 0xF1FF) != 0x7000) return false;
        int sum = code[i].Opcode >> 9 & 7, index = code[i + 1].Opcode >> 9 & 7;
        int head = i + 2, at = head, count, limit;
        if (TryReadLoopLimit(code[at], out limit, out count))
        {
            if (limit == index || limit == sum || code[++at].Opcode != (0xB080 | index << 9 | limit))
                return false;
        }
        else if (code[at].Opcode == (0x0C80 | index)) count = unchecked((int)code[at].ExtensionLong);
        else return false;
        if (sum == index || count is < 2 or > 128 || at + 6 >= code.Count) return false;
        var stop = code[at + 1];
        at += 2;
        int scratch = -1, scale = index << 12 | 0x0C00;
        if ((code[at].Opcode & 0xF1FF) == (0x2000 | index))
        {
            scratch = code[at].Opcode >> 9 & 7;
            if (scratch == index || scratch == sum || at + 6 >= code.Count ||
                code[at + 1].Opcode != (0xE588 | scratch)) return false;
            at += 2;
            scale = scratch << 12 | 0x0800;
        }
        else if (_cpu == M68kCpuTarget.M68000) return false;
        var store = code[at];
        int cursor = store.Opcode >> 9 & 7;
        // Never start modifying a callee-saved base or the stack pointer.
        if (cursor > 1 || (store.Opcode & 0xF1FF) != (0x2180 | index) || store.Length != 4 ||
            (store.ExtensionWord & 0xFF00) != scale ||
            code[at + 1].Opcode != (0xD080 | sum << 9 | index) ||
            code[at + 2].Opcode != (0x5280 | index)) return false;
        var back = code[at + 3];
        int begin = code[i].Offset, end = code[at + 4].Offset;
        if ((stop.Opcode & 0xFF00) is not (0x6400 or 0x6C00) || stop.TargetOffset != end ||
            (back.Opcode & 0xFF00) != 0x6000 || back.TargetOffset != code[head].Offset ||
            !TryGetBranch(stop.Offset, out var done) || !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, back.Offset) || HasNamedEntry(begin, end) ||
            !flow.TryGetFacts(end, out var output) || output.LiveConditionsBefore != M68kConditionCodeSet.None ||
            (output.LiveAddressBefore & (1 << cursor)) != 0 ||
            (output.LiveDataBefore & (1 << index)) != 0 ||
            scratch >= 0 && (output.LiveDataBefore & (1 << scratch)) != 0 ||
            limit >= 0 && (output.LiveDataBefore & (1 << limit)) != 0) return false;
        for (int n = i; n <= at + 3; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }

        int offset = unchecked((sbyte)store.ExtensionWord);
        var plan = new ArithmeticStream();
        plan.Setup.Add(0x7000 | index << 9);
        if (offset != 0) plan.Setup.AddRange([0x41E8 | cursor << 9 | cursor, offset & 0xFFFF]);
        plan.Body.Add(0x20C0 | cursor << 9 | index);
        plan.Body.Add(0x5240 | index);
        int result = count * (count - 1) / 2;
        // MOVEQ left the upper half zero. DBRA changes the low word only.
        if (result <= 127) plan.Finish = 0x7000 | sum << 9 | result;
        else
        {
            plan.Finish = 0x303C | sum << 9;
            plan.FinishExtension = result;
        }
        return EmitArithmeticStream(begin, end, sum, -1, count, plan, repeat.Target, done.Target, [repeat, done]);
    }

    // A wrapping sum of base + i * stride has the closed form
    // n * base + stride * n * (n - 1) / 2. The count must scale the
    // original source in one register with at most two shifts and an add/sub.
    private bool TryFoldProgression(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 6 >= code.Count || (code[i].Opcode & 0xF100) != 0x7000 ||
            (code[i + 1].Opcode & 0xF1FF) != 0x7000) return false;
        int sum = code[i].Opcode >> 9 & 7, index = code[i + 1].Opcode >> 9 & 7;
        if (sum == index) return false;
        int first = i + 2, limit = -1, count = 0;
        if (TryReadLoopLimit(code[first], out limit, out count)) first++;
        // A preheader may jump directly to the latch comparison. The
        // proven positive bound makes that first comparison redundant.
        int entry = -1;
        BranchFixup initial = default;
        if ((code[first].Opcode & 0xFF00) == 0x6000)
        {
            entry = first++;
            var jump = code[entry];
            if (first + 3 >= code.Count || !jump.IsDecoded ||
                jump.Kind != M68kInstructionKind.UnconditionalBranch ||
                jump.Offset + jump.Length != code[first].Offset ||
                !TryGetBranch(jump.Offset, out initial) || HasInternalLabel(jump) || HasAddressFixup(jump) ||
                _assembler.TryGetInstructionEffects(jump.Offset, out _)) return false;
        }
        int at = first, source, step = 1, temp = -1, sample = 0xD080;
        if ((code[at].Opcode & 0xFFF0) == (0xD080 | sum << 9))
        {
            // ADD.L base,sum followed by ADD.L index,sum or ADDQ.L #step,base.
            source = code[at++].Opcode & 15;
            int next = code[at++].Opcode;
            if (next != (0xD080 | sum << 9 | index))
            {
                if (source >= 8 || (next & 0xF0FF) != (0x5080 | source)) return false;
                step = next >> 9 & 7;
                if (step == 0) step = 8;
                if ((next & 0x100) != 0) step = -step;
            }
        }
        else
        {
            if (!TryIndexSample(code, at, index, out source, out temp, out sample, product: true) ||
                sample == 0x4C00 && _cpu == M68kCpuTarget.M68000 || temp == sum || code[at + 2].Opcode != (0xD080 | sum << 9 | temp)) return false;
            at += 3;
        }
        if (source == sum || source == index || source == 15 || at + 3 >= code.Count ||
            code[at++].Opcode != (0x5280 | index)) return false;
        int test = at;
        if (entry >= 0 && code[entry].TargetOffset != code[test].Offset) return false;
        bool hoisted = limit >= 0;
        if (!hoisted && TryReadLoopLimit(code[at], out limit, out count)) at++;
        var compare = code[at++];
        if (limit >= 0)
        {
            if (limit == index || limit == sum || limit == source || hoisted && limit == temp ||
                compare.Opcode != (0xB080 | index << 9 | limit)) return false;
        }
        else if (compare.Opcode == (0x0C80 | index)) count = unchecked((int)compare.ExtensionLong);
        else if (compare.Opcode == (0x0C40 | index)) count = compare.ExtensionWord;
        else return false;
        bool product = sample is 0xC0C0 or 0xC1C0 or 0x4C00;
        int shift = 0, adjust = 0, tail = 0;
        if (at + 1 >= code.Count || count is < 2 or > 256 ||
            !product && !M68kTargetCostModel.TryPlanProgressionScale(count, out shift, out adjust, out tail))
            return false;

        var back = code[at];
        int start = code[i].Offset, end = back.Offset + back.Length;
        if (back.Kind != M68kInstructionKind.ConditionalBranch || (back.Opcode & 0xFF00) is not (0x6500 or 0x6D00) ||
            back.TargetOffset != code[first].Offset || !TryGetBranch(back.Offset, out var loop) ||
            HasAddressFixup(back) || HasInternalLabel(back) || _assembler.TryGetInstructionEffects(back.Offset, out _) ||
            code[at + 1].Offset != end || !flow.TryGetFacts(end, out var exit) ||
            exit.LiveConditionsBefore != M68kConditionCodeSet.None) return false;

        int written = 0;
        for (int n = i; n <= at; n++)
        {
            var op = code[n];
            if (n != at && n != entry)
            {
                if (!PlainOperand(op) || op.Offset + op.Length != code[n + 1].Offset ||
                    !flow.TryGetFacts(op.Offset, out var facts)) return false;
                written |= facts.Effects.DefinesData;
            }
            if (n == i) continue;
            var incoming = flow.PredecessorsOf(n);
            bool fallThrough = n != first || entry < 0;
            int edge = n == first ? at : n == test ? entry : -1;
            if (incoming.Count != (fallThrough ? 1 : 0) + (edge >= 0 ? 1 : 0) ||
                fallThrough && !incoming.Contains(n - 1) || edge >= 0 && !incoming.Contains(edge) ||
                !HasOnlyLocalEntries(op, code, incoming)) return false;
        }
        if ((written & exit.LiveDataBefore & ~(1 << sum)) != 0) return false;

        int delta = unchecked((sbyte)code[i].Opcode);
        int triangle = count * (count - 1) / 2;
        int Scale(int bits) => bits == 1 ? 0xD080 | sum << 9 | sum : 0xE188 | (bits & 7) << 9 | sum;
        List<int> words = [];
        if (product)
        {
            // Sum(i * x) = x * n * (n - 1) / 2 modulo 2^32.
            // Every index and the triangle (at most 32640) fit a
            // nonnegative signed word. Preserve the input's signedness
            // and its original width, including any dirty upper half.
            if (sample == 0x4C00)
            {
                if (triangle <= 127 && source < 8)
                    words.AddRange([0x7000 | sum << 9 | triangle, 0x4C00 | source, sum << 12 | 0x0800]);
                else words.AddRange([0x2000 | sum << 9 | source, 0x4C3C, sum << 12 | 0x0800, 0, triangle]);
            }
            else if (triangle == 1)
            {
                if (sample == 0xC0C0) words.Add(0x7000 | sum << 9);
                words.Add(0x3000 | sum << 9 | source);
                if (sample == 0xC1C0) words.Add(0x48C0 | sum);
            }
            else if (triangle <= 127 && source < 8)
                words.AddRange([0x7000 | sum << 9 | triangle, sample | sum << 9 | source]);
            else words.AddRange([0x3000 | sum << 9 | source, sample | sum << 9 | 60, triangle]);
        }
        else if (sample == 0xD080)
        {
            delta += step * triangle;
            words.AddRange([0x2000 | sum << 9 | source, Scale(shift)]);
            if (adjust != 0) words.Add((adjust > 0 ? 0xD080 : 0x9080) | sum << 9 | source);
            if (tail > 0) words.Add(Scale(tail));
        }
        else
        {
            // Over a complete power-of-two range each low bit of i
            // occurs n/2 times. The high bits of i are always zero.
            if (adjust != 0 || source >= 8) return false;
            int move = 0x2000 | sum << 9 | source;
            if (sample == 0xB180)
            {
                // XOR permutes the low bits. The two contributions
                // occupy disjoint fields before adding the seed.
                delta += triangle;
                if (count == 256)
                {
                    words.AddRange([move, Scale(8), 0x303C | sum << 9, delta]);
                    delta = 0;
                }
                else
                {
                    words.AddRange([0x7000 | sum << 9 | (-count & 255), 0xC080 | sum << 9 | source, Scale(shift)]);
                    if (delta > 8 && delta < count * count)
                    {
                        words.AddRange([0x0040 | sum, delta]);
                        delta = 0;
                    }
                }
            }
            else
            {
                // AND contributes (base & (n-1)) * n/2. For OR the
                // factor is base + (base | (n-1)), modulo 2^32.
                if (sample == 0xC080)
                {
                    if (count == 256) words.AddRange([0x7000 | sum << 9, 0x1000 | sum << 9 | source]);
                    else words.AddRange([0x7000 | sum << 9 | (count - 1), 0xC080 | sum << 9 | source]);
                }
                else words.AddRange([move, 0x0040 | sum, count - 1, 0xD080 | sum << 9 | source]);
                if (shift > 1) words.Add(Scale(shift - 1));
            }
        }
        if (delta is >= -8 and <= 8)
        {
            if (delta != 0) words.Add((delta < 0 ? 0x5180 : 0x5080) | (Math.Abs(delta) & 7) << 9 | sum);
        }
        else words.AddRange([0x0680 | sum, delta >> 16 & 65535, delta & 65535]);
        int saved = end - start - words.Count * 2;
        if (saved <= 0 || RisksLoopPadding(end, saved)) return false;
        _assembler.RetireLoopAlignments(start, end);
        if (entry >= 0) _buffer.Branches.Remove(initial);
        return ReplaceRegisterSequence(start, end, words, loop);
    }
}
