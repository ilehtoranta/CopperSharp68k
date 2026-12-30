/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Leave the seed on the entry path, but return directly to the
    // sample load or first consumer on later iterations. A partial MOVE
    // replaces the same low bits every time. Its address must be independent
    // of the old sample. Do not move an aligned loop head or the zero guard.
    private bool TrySkipLoopSeed(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var tail = code[i];
        if (tail.Kind != M68kInstructionKind.Dbcc || tail.TargetOffset is not int at ||
            at >= tail.Offset || tail.Offset - at > 96 ||
            !TryGetInstructionIndex(code, at, out int head) || head + 1 >= i ||
            !TryGetBranch(tail.Offset, out var repeat)) return false;
        var seed = code[head];
        int reg = seed.Opcode >> 9 & 7;
        if ((seed.Opcode & 0xF100) != 0x7000 || (tail.Opcode & 7) == reg ||
            !PlainOperand(seed) || !flow.TryGetFacts(at, out var entry) ||
            (entry.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            _assembler.HasRequestedAlignmentInRange(at, at + 2)) return false;

        if (TryRemoveUpperInitialization(code, head, flow, requireKnown: true)) return true;
        int width = DataMoveWidth(code[head + 1].Opcode);
        for (int n = head + 1; n <= i; n++)
        {
            var op = code[n];
            var incoming = flow.PredecessorsOf(n);
            if (!op.IsDecoded || code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) || !HasOnlyLocalEntries(op, code, incoming) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            foreach (int p in incoming)
                if (p < head || p >= n) return false;
            if (n == i) break;
            if (op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                if (op.TargetOffset is not int target || target <= op.Offset || target > tail.Offset ||
                    !TryGetBranch(op.Offset, out _)) return false;
            }
            else if (op.Kind != M68kInstructionKind.Normal) return false;
            if ((facts.Effects.DefinesData & (1 << reg)) == 0) continue;
            if (n > head + 1 && width is 1 or 2 &&
                (code[head + 1].Opcode >> 9 & 7) == reg && WritesOnlyLowBytes(op.Opcode, width)) continue;
            if (n != head + 1 || width is not (1 or 2) ||
                (op.Opcode >> 9 & 7) != reg || (op.Opcode & 63) is < 16 or > 47) return false;
        }

        string label = $"generated:loop-sample:{at:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        _assembler.AddGeneratedBranchLabel(label, at + 2);
        _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { Target = label };
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        return true;
    }

    // After DIVU.W the quotient occupies the low word. When its
    // entire range fits a signed word and the requested mask cannot
    // discard a bit, MOVEA.W performs the required extension directly.
    private bool TryUseWordQuotient(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || (code[i].Opcode & 0xFFF8) != 0x0280 ||
            code[i].ExtensionLong is not (255 or 65535)) return false;
        var mask = code[i];
        var divide = code[i - 1];
        var copy = code[i + 1];
        int data = mask.Opcode & 7, target = copy.Opcode >> 9 & 7, end = copy.Offset + 2;
        if (divide.Opcode != (0x80FC | data << 9) || divide.Length != 4 || divide.ExtensionWord == 0 ||
            target == 7 || copy.Opcode != (0x2040 | target << 9 | data) ||
            !CanFoldOperands(divide, mask) || !CanFoldOperands(mask, copy) ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << data)) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            _assembler.HasRequestedAlignmentInRange(mask.Offset, end) || RisksLoopPadding(end, 6)) return false;

        int start = i - 1, source = data;
        if (start > 0 && (code[start - 1].Opcode & 0xFFF8) == (0x2000 | data << 9))
        {
            if (!CanFoldOperands(code[start - 1], divide)) return false;
            source = code[--start].Opcode & 7;
        }
        if (!HasUnsignedWordBound(code, start, source, flow, out int limit, acceptQuickMask: true) ||
            limit / divide.ExtensionWord > Math.Min(mask.ExtensionLong, (uint)short.MaxValue)) return false;
        MoveLabelsToOffset(mask.Offset + 1, end, mask.Offset);
        _buffer.WriteWord(mask.Offset, 0x3040 | target << 9 | data);
        _buffer.RemoveBytes(mask.Offset + 2, 6);
        return true;
    }

    // Retarget an extraction instead of copying its result. BFEXTU
    // tests the top bit of the field, while MOVE.L tests bit 31.
    private bool TryForwardFieldResult(M68kInstructionDataflow flow)
    {
        if (_cpu == M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var field = code[i];
            var copy = code[i + 1];
            if ((field.Opcode & 0xFDF8) != 0xE9C0 ||
                field.Length != 4 || !M68kAssembler.IsRegisterField(field.Opcode, field.ExtensionWord) ||
                (copy.Opcode & 0xF1F8) != 0x2000 || copy.Length != 2) continue;
            int source = field.ExtensionWord >> 12, dest = copy.Opcode >> 9 & 7, end = copy.Offset + 2;
            if ((copy.Opcode & 7) != source || dest == source || !CanFoldOperands(field, copy) ||
                !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << source)) != 0 ||
                (field.Opcode & 0x0200) == 0 && (output.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0 ||
                _assembler.HasRequestedAlignmentInRange(field.Offset + 1, end) || RisksLoopPadding(end, 2)) continue;
            return ReplaceRegisterSequence(field.Offset, end,
                [field.Opcode, dest << 12 | (field.ExtensionWord & 0xFFF)], null);
        }
        return false;
    }

    // The 020 can extract a shifted word or byte, or perform a wide
    // constant right shift without a separate count register. Short
    // register sequences are preferable to bit fields on the 040/060.
    private bool TryExtractRegisterField(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu != M68kCpuTarget.M68020 || i + 1 >= code.Count) return false;
        var first = code[i];
        var next = code[i + 1];
        int reg = first.Opcode & 7, count = -1, last = i + 1;
        int offset, width;
        bool signed;
        var dirty = M68kConditionCodeSet.Extend;
        if ((first.Opcode & 0xF100) == 0x7000)
        {
            count = first.Opcode >> 9 & 7;
            reg = next.Opcode & 7;
            int bits = first.Opcode & 255;
            if (bits is < 9 or > 31 || reg == count ||
                (next.Opcode & 0xFFF0) != (0xE0A0 | count << 9)) return false;
            signed = (next.Opcode & 8) == 0; // ASR.L / LSR.L
            offset = 0;
            width = 32 - bits;
            dirty |= M68kConditionCodeSet.Carry;
        }
        else
        {
            int op = first.Opcode & 0xF1F8;
            int shift = first.Opcode >> 9 & 7;
            if (shift == 0) shift = 8;
            if (next.Opcode == (0x4840 | reg))
            {
                if (i + 2 >= code.Count) return false;
                if (first.Opcode == (0xD080 | reg << 9 | reg)) shift = 1;
                else if (op is not (0xE180 or 0xE188)) return false;
                var extend = code[++last];
                if (extend.Opcode == (0x48C0 | reg)) width = 16;
                else if (extend.Opcode == (0x49C0 | reg)) width = 8;
                else return false;
                offset = 16 - width + shift;
                signed = true;
            }
            else
            {
                if (op is not (0xE080 or 0xE088) || next.Opcode != (0x0280 | reg) ||
                    next.Length != 6 || next.ExtensionLong is 0 or uint.MaxValue ||
                    (next.ExtensionLong & (next.ExtensionLong + 1)) != 0) return false;
                width = System.Numerics.BitOperations.PopCount(next.ExtensionLong);
                offset = 32 - shift - width;
                if (offset < 0) return false;
                signed = false;
            }
        }
        // BFEXTU sets N from the extracted field's top bit. Logical
        // right shift and a long positive mask both leave N clear.
        if (!signed) dirty |= M68kConditionCodeSet.Negative;
        int end = code[last].Offset + code[last].Length;
        if (!flow.TryGetFacts(code[last].Offset, out var output) ||
            count >= 0 && (output.LiveDataAfter & (1 << count)) != 0 ||
            (output.LiveConditionsAfter & dirty) != 0 ||
            _assembler.HasRequestedAlignmentInRange(first.Offset + 1, end) ||
            RisksLoopPadding(end, end - first.Offset - 4)) return false;
        for (int j = i; j < last; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;
        return ReplaceRegisterSequence(first.Offset, end,
            [(signed ? 0xEBC0 : 0xE9C0) | reg, reg << 12 | offset << 6 | width], null, allowEqualSize: true);
    }

    // In a register concatenation, overwrite the vacated half instead
    // of clearing it and masking the low operand in a separate register.
    private bool TryJoinWords(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        if (i + 3 >= code.Count) return false;
        int first = code[i].Opcode, second = code[i + 1].Opcode;
        bool swapped = (first & 0xFFF8) == 0x4840 && second == (0x4240 | (first & 7));
        bool counted = (first & 0xF1FF) == 0x7010 &&
            (second & 0xFFF0) == (0xE1A0 | (first & 0xE00));
        if (!swapped && !counted && ((first & 0xFFF0) != 0xE180 || second != first)) return false;
        int high = second & 7, count = first >> 9 & 7;
        var mask = code[i + 2];
        int low = mask.Opcode & 7;
        if ((mask.Opcode & 0xFFF8) != 0x0280 || mask.ExtensionLong != 65535 ||
            high == low || counted && (count == high || count == low)) return false;
        var merge = code[i + 3];
        bool add = merge.Opcode == (0xD080 | high << 9 | low);
        if (!add && merge.Opcode != (0x8080 | high << 9 | low) &&
            merge.Opcode != (0xB180 | low << 9 | high)) return false;
        if (!flow.TryGetFacts(merge.Offset, out var output) || (output.LiveDataAfter & (1 << low)) != 0 ||
            ((!swapped || add) && (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0)) return false;
        for (int j = i; j < i + 3; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;
        int start = counted && (output.LiveDataAfter & (1 << count)) != 0 ? code[i + 1].Offset : code[i].Offset;
        int end = merge.Offset + merge.Length;
        var words = new List<int> { 0x4840 | high, 0x3000 | high << 9 | low };
        if ((output.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0)
            words.Add(0x4A80 | high);
        if (_assembler.HasRequestedAlignmentInRange(start + 1, end) || RisksLoopPadding(end, end - start - words.Count * 2))
            return false;
        return ReplaceRegisterSequence(start, end, words, null);
    }

    // A shifted high word and an unsigned low word occupy disjoint bits.
    // SWAP puts the original low word in place. The word read overwrites
    // everything else, so no separate shifted copy or combine is needed.
    private bool TryPackWordPair(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2000) return false;
        int data = code[i].Opcode & 7, temp = code[i].Opcode >> 9 & 7;
        if (data == temp) return false;
        int first = code[i + 1].Opcode, second = code[i + 2].Opcode;
        bool swap = first == (0x4840 | temp) && second == (0x4240 | temp);
        bool counted = first == (0x7010 | data << 9) && (second & ~8) == (0xE1A0 | data << 9 | temp);
        if (!swap && !counted && ((first & ~8) != (0xE180 | temp) || (second & ~8) != (0xE180 | temp)))
            return false;

        var read = code[i + 3];
        int mode = read.Opcode >> 3 & 7, source = read.Opcode & 7;
        if ((read.Opcode & 0xFFC0) != (0x3000 | data << 9) || mode > 5 ||
            (mode == 0 ? source == data || source == temp : source == 7) ||
            read.Length != (mode == 5 ? 4 : 2)) return false;
        var combine = code[i + 4];
        bool add = combine.Opcode == (0xD080 | data << 9 | temp);
        if (!add && combine.Opcode != (0x8080 | data << 9 | temp) &&
            combine.Opcode != (0xB180 | temp << 9 | data)) return false;
        if (!flow.TryGetFacts(combine.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            ((!swap || add) && (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) ||
            !flow.TryGetFacts(read.Offset, out var input) || input.Effects.IsBarrier) return false;
        // MOVEQ #16 also clears the upper word of the original low operand.
        if (!counted && !ProvesBits(code, flow, i, data, 0xFFFF0000, 0)) return false;
        for (int j = i; j < i + 4; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;
        int start = code[i].Offset, end = combine.Offset + combine.Length;
        bool test = (output.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0;
        if (_assembler.HasRequestedAlignmentInRange(start + 1, end) || RisksLoopPadding(end, test ? 4 : 6)) return false;
        var words = new List<int> { 0x4840 | data, read.Opcode };
        if (read.Length == 4) words.Add(read.ExtensionWord);
        if (test) words.Add(0x4A80 | data); // TST.L for whole-result NZ
        return ReplaceRegisterSequence(start, end, words, null);
    }

    // A quotient and remainder (or a split longword) can be combined
    // in either order. The first SWAP only exchanges the two inputs
    // of the final commutative instruction. The unused half must die.
    private bool TryDropSplitSwap(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if ((code[i].Opcode & 0xFFF8) != 0x4840 || i + 4 >= code.Count) return false;
        int data = code[i].Opcode & 7, n = i + 1;
        bool clear = (code[n].Opcode & 0xF1FF) == 0x7000;
        if (clear) n++;
        if (n + 3 >= code.Count) return false;
        int other = code[n].Opcode >> 9 & 7;
        if (data == other || (clear && (code[i + 1].Opcode >> 9 & 7) != other) ||
            code[n].Opcode != (0x3000 | other << 9 | data) ||
            code[n + 1].Opcode != (0x4240 | data) || code[n + 2].Opcode != code[i].Opcode) return false;
        var use = code[n + 3];
        int source = use.Opcode & 7, dest = use.Opcode >> 9 & 7;
        // A word combine is also commutative. The high words of
        // both destinations are identical before and after the fold.
        if ((use.Opcode & 0xF1F8) is not (0x8080 or 0xB180 or 0xC080 or 0xD080 or
            0x8040 or 0xB140 or 0xC040 or 0xD040) ||
            (1 << source | 1 << dest) != (1 << data | 1 << other)) return false;
        // EOR names its destination in the low register field.
        int dead = (use.Opcode >> 12) == 11 ? dest : source;
        if (!flow.TryGetFacts(use.Offset, out var output) || (output.LiveDataAfter & (1 << dead)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(code[i].Offset, use.Offset + 2) ||
            RisksLoopPadding(code[i].Offset + 2, 2)) return false;
        for (int j = i; j < n + 3; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;
        _buffer.RemoveBytes(code[i].Offset, 2);
        return true;
    }

    // MOVE.L and TST.L set Z from the whole register and clear VC.
    // On the zero edge a repeated MOVEQ #0 would also leave X intact.
    private bool TryDropProvenClear(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var clear = code[i];
        if ((clear.Opcode & 0xF1FF) != 0x7000 || !PlainOperand(clear) ||
            !TryGetTestedZero(code, i, flow, out int reg) || (clear.Opcode >> 9 & 7) != reg ||
            _assembler.HasRequestedAlignmentInRange(clear.Offset, clear.Offset + 2) ||
            RisksLoopPadding(clear.Offset + 2, 2)) return false;
        MoveLabelsToOffset(clear.Offset, clear.Offset + 2, clear.Offset + 2);
        _buffer.RemoveBytes(clear.Offset, 2);
        return true;
    }

    private bool TryGetTestedZero(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out int reg)
    {
        reg = -1;
        if (flow.PredecessorsOf(i) is not [var prior] || prior <= 0) return false;
        var jump = code[prior];
        var arm = code[i];
        return jump.TargetOffset is int target &&
            (jump.Opcode & 0xFF00) == (target == arm.Offset ? 0x6700 : 0x6600) &&
            jump.Offset + jump.Length != target &&
            (target == arm.Offset || jump.Offset + jump.Length == arm.Offset &&
                (jump.Length != 2 || target != arm.Offset + arm.Length)) &&
            HasOnlyLocalEntries(arm, code, [prior]) &&
            TryTestedRegister(code, prior, flow, out reg);
    }

    private bool TryTestedRegister(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out int reg)
    {
        reg = -1;
        if (i == 0) return false;
        var test = code[i - 1];
        var jump = code[i];
        if (jump.Kind != M68kInstructionKind.ConditionalBranch || !jump.IsDecoded ||
            test.Offset + test.Length != jump.Offset ||
            !PlainOperand(test) && ((test.Opcode & 0xF1FF) != 0x202F || !PlainFrameAccess(test)) ||
            !TryGetBranch(jump.Offset, out _) || HasInternalLabel(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            flow.PredecessorsOf(i) is not [var prev] || prev != i - 1 ||
            !HasOnlyLocalEntries(jump, code, [prev])) return false;
        if ((test.Opcode & 0xFFF8) == 0x4A80) reg = test.Opcode & 7;
        else if ((test.Opcode & 0xF1C0) == 0x2000) reg = test.Opcode >> 9 & 7;
        // A long store sets the same flags as testing the source Dn.
        // MOVEA (destination mode 1) does not set condition codes.
        else if ((test.Opcode & 0xF038) == 0x2000 && (test.Opcode >> 6 & 7) >= 2)
            reg = test.Opcode & 7;
        return reg >= 0;
    }

    // Copying a masked result needs only its low byte or word.
    // On the zero edge of TST the tested Dn is already clear. It can
    // also serve as scratch when the result must stay in its old Dn.
    private bool TryNarrowMaskResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var mask = code[i];
        if ((mask.Opcode & 0xFFF8) != 0x0280 || mask.ExtensionLong is not (255 or 65535) ||
            !PlainOperand(mask) || !flow.TryGetFacts(mask.Offset, out var output)) return false;
        int data = mask.Opcode & 7, move = mask.ExtensionLong == 255 ? 0x1000 : 0x3000;
        var copy = code[i + 1];
        int dest = copy.Opcode >> 9 & 7, end = mask.Offset + mask.Length;
        if ((copy.Opcode & 0xF1FF) == (0x2000 | data) && dest != data && CanFoldOperands(mask, copy) &&
            flow.TryGetFacts(copy.Offset, out var result) && (result.LiveDataAfter & (1 << data)) == 0 &&
            (result.LiveConditionsAfter & M68kConditionCodeSet.Negative) == 0 &&
            !_assembler.HasRequestedAlignmentInRange(mask.Offset + 1, end + 2) &&
            !RisksLoopPadding(end + 2, 4))
        {
            _buffer.WriteWord(mask.Offset, 0x7000 | dest << 9);
            _buffer.WriteWord(mask.Offset + 2, move | dest << 9 | data);
            MoveLabelsToOffset(end, end + 2, mask.Offset);
            _buffer.RemoveBytes(mask.Offset + 4, 4);
            return true;
        }

        if (_cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020) ||
            !TryGetTestedZero(code, i, flow, out int scratch) || scratch == data ||
            (output.LiveDataAfter & (1 << scratch)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(mask.Offset, end) || RisksLoopPadding(end, 2)) return false;
        _buffer.WriteWord(mask.Offset, move | scratch << 9 | data);
        _buffer.WriteWord(mask.Offset + 2, 0x2000 | data << 9 | scratch);
        _buffer.RemoveBytes(mask.Offset + 4, 2);
        return true;
    }

    // The full-register copy sets NZVC from the zero-extended value.
    // On the 040/060 a single ANDI.L has the same size and flags.
    private bool TryMaskInPlace(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
            i + 2 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        var clear = code[i];
        var narrow = code[i + 1];
        var copy = code[i + 2];
        int temp = clear.Opcode >> 9 & 7, data = narrow.Opcode & 7;
        if (temp == data || (narrow.Opcode & 0xF1F8) is not (0x1000 or 0x3000) ||
            (narrow.Opcode >> 9 & 7) != temp || copy.Opcode != (0x2000 | data << 9 | temp) ||
            !CanFoldOperands(clear, narrow) || !CanFoldOperands(narrow, copy) ||
            _assembler.HasRequestedAlignmentInRange(clear.Offset + 1, copy.Offset + 2) ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0)
            return false;
        MoveLabelsToOffset(clear.Offset + 1, copy.Offset + 2, clear.Offset);
        _buffer.WriteWord(clear.Offset, 0x0280 | data);
        _buffer.WriteWord(narrow.Offset, 0);
        _buffer.WriteWord(copy.Offset, narrow.Opcode >> 12 == 1 ? 255 : 65535);
        return true;
    }

    // Preserve the long bus access, including address side effects. An
    // otherwise dead caller-saved register can hold the unmasked value.
    // MOVE.B/W reports the sign of the narrow result, while ANDI.L
    // always clears N here. The other condition codes agree.
    private bool TryExtractMaskedRead(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var read = code[i];
        var mask = code[i + 1];
        if (_cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020) ||
            (read.Opcode & 0xF1C0) != 0x2000 || (read.Opcode & 63) is < 16 or > 57 ||
            (read.Opcode & 7) == 7 && (read.Opcode & 63) < 56) return false;
        if (!CanFoldOperands(read, mask)) return false;
        int destination = read.Opcode >> 9 & 7, literal = -1, move;
        var last = mask;
        if (mask.Opcode == (0x0280 | destination) && mask.ExtensionLong is 255 or 65535)
            move = mask.ExtensionLong == 255 ? 0x1000 : 0x3000;
        else
        {
            if (!TryGetNarrowMask(code, i + 1, out int use, out move)) return false;
            literal = mask.Opcode >> 9 & 7;
            last = code[use];
            if (literal == destination || last.Opcode != (0xC080 | destination << 9 | literal)) return false;
        }
        int end = last.Offset + last.Length, saved = end - mask.Offset - 4;
        if (_assembler.HasRequestedAlignmentInRange(read.Offset + 1, end) || RisksLoopPadding(end, saved) ||
            !flow.TryGetFacts(read.Offset, out var input) || input.Effects.IsBarrier ||
            !flow.TryGetFacts(last.Offset, out var output) ||
            literal >= 0 && (output.LiveDataAfter & (1 << literal)) != 0 ||
            (output.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0) return false;
        int available = 3 & ~(output.LiveDataAfter | (1 << destination));
        if (available == 0) return false;
        int scratch = (available & 2) != 0 ? 1 : 0;
        _buffer.WriteWord(read.Offset, (read.Opcode & 0xF1FF) | scratch << 9);
        _buffer.WriteWord(mask.Offset, 0x7000 | destination << 9);
        _buffer.WriteWord(mask.Offset + 2, move | destination << 9 | scratch);
        MoveLabelsToOffset(mask.Offset + 2, end, mask.Offset);
        _buffer.RemoveBytes(mask.Offset + 4, saved);
        return true;
    }

    // The mask can be a full literal or the result of NOT.B/W on
    // a cleared register. The final AND replaces the same flags.
    private bool TryGetNarrowMask(IReadOnlyList<M68kEmittedInstruction> code, int i,
        out int use, out int move)
    {
        var mask = code[i];
        use = i + 1;
        move = 0;
        if ((mask.Opcode & 0xF1FF) == 0x203C && mask.ExtensionLong is 255 or 65535)
            move = mask.ExtensionLong == 255 ? 0x1000 : 0x3000;
        else if ((mask.Opcode & 0xF1FF) == 0x7000 && i + 2 < code.Count)
        {
            var next = code[i + 1];
            if ((next.Opcode & 7) != (mask.Opcode >> 9 & 7) || !CanFoldOperands(mask, next)) return false;
            move = (next.Opcode & 0xFFF8) switch { 0x4600 => 0x1000, 0x4640 => 0x3000, _ => 0 };
            use++;
        }
        return move != 0 && use < code.Count && CanFoldOperands(code[use - 1], code[use]);
    }

    // AND into a literal mask is a zero-extending register copy. No
    // scratch register is needed and the source may remain live.
    private bool TryCopyMaskedValue(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (!TryGetNarrowMask(code, i, out int use, out int move)) return false;
        int mask = code[i].Opcode >> 9 & 7, source = code[use].Opcode & 7;
        int result = mask;
        if ((code[use].Opcode & 0xF1F8) == 0x2000)
        {
            // MOVE.L Ds,Dr followed by AND.L Dmask,Dr leaves the
            // original source intact. The literal must die at the AND.
            result = code[use].Opcode >> 9 & 7;
            if (mask == result || mask == source || use + 1 >= code.Count ||
                code[use + 1].Opcode != (0xC080 | result << 9 | mask) ||
                !CanFoldOperands(code[use], code[use + 1])) return false;
            use++;
        }
        else if (code[use].Opcode != (0xC080 | result << 9 | source)) return false;
        int begin = code[i].Offset, end = code[use].Offset + 2;
        if (result == source || _assembler.HasRequestedAlignmentInRange(begin + 1, end) ||
            RisksLoopPadding(end, end - begin - 4) || !flow.TryGetFacts(code[use].Offset, out var output) ||
            (result != mask && (output.LiveDataAfter & (1 << mask)) != 0) ||
            (output.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0) return false;
        _buffer.WriteWord(begin, 0x7000 | result << 9);
        _buffer.WriteWord(begin + 2, move | result << 9 | source);
        MoveLabelsToOffset(begin + 2, end, begin);
        _buffer.RemoveBytes(begin + 4, end - begin - 4);
        return true;
    }

    // A routine can return its zero-extended length while DBcc consumes
    // only a word. Read the original longword into the counter and copy
    // its word into the cleared result, leaving all memory accesses intact.
    private bool TryShareWordCounterLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if (i + 3 >= code.Count || DataMoveWidth(load.Opcode) != 4 ||
            (load.Opcode & 63) is < 16 or > 57) return false;
        var normalize = code[i + 1];
        int raw = load.Opcode >> 9 & 7;
        bool masked = normalize.Opcode == (0x0280 | raw) && normalize.ExtensionLong == 65535;
        int length = masked ? raw : normalize.Opcode >> 9 & 7;
        if (!CanFoldOperands(load, normalize)) return false;
        if (masked)
        {
            // MOVE.W sets N from bit 15, whereas ANDI.L #$FFFF clears it.
            if (!flow.TryGetFacts(normalize.Offset, out var mask) ||
                (mask.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0) return false;
        }
        else if (raw == length || normalize.Opcode != (0x7000 | length << 9) ||
            code[i + 2].Opcode != (0x3000 | length << 9 | raw) ||
            !CanFoldOperands(normalize, code[i + 2])) return false;
        // A word-only consumer (for example a packet length tested
        // and decremented with TST.W and SUBQ.W) needs neither a clear
        // nor a copy. Keep the original long access, including its EA,
        // and check the upper half on every reachable path.
        if (!masked && normalize.Length == 2 && code[i + 2].Length == 2 &&
            code[i + 3].Offset == normalize.Offset + 4 &&
            flow.TryGetFacts(code[i + 2].Offset, out var word) &&
            (word.LiveDataAfter & (1 << raw)) == 0 &&
            (word.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) == 0 &&
            !_assembler.HasRequestedAlignmentInRange(load.Offset + 1, code[i + 2].Offset + 2) &&
            BitsAreUnobserved(flow, code, i + 3, length, 0xFFFF0000, generatedOnly: false))
        {
            _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | length << 9);
            MoveLabelsToOffset(normalize.Offset, normalize.Offset + 4, load.Offset);
            _buffer.RemoveBytes(normalize.Offset, 4);
            return true;
        }
        int used = 1 << length;
        bool rawOverwritten = false, lengthRead = false;
        for (int n = i + (masked ? 2 : 3); n + 1 < code.Count && n <= i + 10; n++)
        {
            var op = code[n];
            if (code[n - 1].Offset + code[n - 1].Length != op.Offset || !PlainOperand(op) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if ((op.Opcode & 0xF1FF) == (0x2000 | length))
            {
                int copy = op.Opcode >> 9 & 7, end = op.Offset + 2;
                // A search consumes the full counter at its exit, but
                // only the low word of the original length. Other loops
                // use the zero-extended copy for pointer arithmetic and
                // decrement the original. Give the long read to the
                // word-only register in either case.
                int next = code[n + 1].Opcode & 0xF1FF;
                bool wordLength = !lengthRead && (!masked || n == i + 2) &&
                    (next == (0x5140 | length) || next == (0x5140 | copy) ||
                     n + 2 < code.Count && (code[n + 2].Opcode & 0xF1FF) == (0x5140 | length)) &&
                    BitsAreUnobserved(flow, code, n + 1, length, 0xFFFF0000, generatedOnly: false);
                int counter = wordLength ? length : copy;
                if ((used & (1 << copy)) != 0 || code[n + 1].Offset != end ||
                    !wordLength && next != (0x5140 | copy) ||
                    (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    !CanReassignLoad(code, i, n, flow, latch: -1) ||
                    HasNamedEntry(load.Offset, end) || _assembler.HasReturnAddressInRange(load.Offset + 1, end) ||
                    _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
                    !wordLength && !BitsAreUnobserved(flow, code, n + 1, copy, 0xFFFF0000, generatedOnly: false) ||
                    (!masked && !rawOverwritten && raw != copy && (facts.LiveDataAfter & (1 << raw)) != 0 &&
                     !BitsAreUnobserved(flow, code, n + 1, raw, uint.MaxValue, generatedOnly: false))) return false;
                // Pair a one-word saving with an independent absolute
                // read in the gap to preserve 68020 loop alignment.
                int partner = -1, direct = -1;
                if (!masked && RisksLoopPadding(end, 2))
                {
                    partner = ShortAddressPartner(code, i + 3, n, flow);
                    if (partner < 0)
                    {
                        // An already short address can still save a word
                        // when the read targets its final register.
                        for (int p = i + 3; p + 1 < n; p++)
                            if (CanRetargetNarrowCopy(code, p, flow, out direct))
                            {
                                partner = p;
                                break;
                            }
                        if (partner < 0 && !ConsumesLoopPadding(code, n + 1, end, flow)) return false;
                    }
                }
                // If only the counter consumes the normalized length, the
                // mask (or clear and word copy) has no surviving result.
                var last = masked ? normalize : code[i + 2];
                int result = wordLength ? copy : length;
                bool dropLength = !lengthRead && (facts.LiveDataAfter & (1 << result)) == 0 &&
                    flow.TryGetFacts(last.Offset, out var norm) &&
                    (norm.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0;
                _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | counter << 9);
                MoveLabelsToOffset(op.Offset, end, end);
                _buffer.RemoveBytes(op.Offset, 2);
                if (partner >= 0)
                {
                    if (direct >= 0) ApplyRetargetedCopy(code[partner], code[partner + 1], direct);
                    else ApplyShortAddressLoad(code[partner], code[partner + 1]);
                }
                if (dropLength)
                {
                    int after = last.Offset + last.Length;
                    MoveLabelsToOffset(normalize.Offset, after, after);
                    _buffer.RemoveBytes(normalize.Offset, after - normalize.Offset);
                    return true;
                }
                if (masked || wordLength) _buffer.WriteWord(normalize.Offset, 0x7000 | result << 9);
                if (masked) _buffer.RemoveBytes(normalize.Offset + 4, 2);
                _buffer.WriteWord(normalize.Offset + 2, 0x3000 | result << 9 | counter);
                return true;
            }
            if ((facts.Effects.DefinesData & (1 << length)) != 0) return false;
            used |= facts.Effects.UsesData | facts.Effects.DefinesData;
            lengthRead |= (facts.Effects.UsesData & (1 << length)) != 0;
            if (!masked && !rawOverwritten && (used & (1 << raw)) != 0)
            {
                if ((facts.Effects.UsesData & (1 << raw)) != 0 ||
                    DataMoveWidth(op.Opcode) != 4 || (op.Opcode >> 9 & 7) != raw) return false;
                rawOverwritten = true;
            }
        }
        return false;
    }

    // When the result is reduced modulo 256 or 65536, the arithmetic
    // can run at that width in a zeroed destination. Z agrees at either
    // width. ADD/SUB can change X, C and V, and the narrow N can differ.
    private bool TryFoldMaskedArithmetic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2000 || i + 2 >= code.Count) return false;
        int target = copy.Opcode >> 9 & 7;
        var op = code[i + 1];
        var mask = code[i + 2];
        if ((copy.Opcode & 7) == target || mask.Opcode != (0x0280 | target) ||
            mask.Length != 6 || mask.ExtensionLong is not (255 or 65535)) return false;
        int kind = op.Opcode & 0xF1F8;
        if (kind is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180) ||
            (kind == 0xB180 ? op.Opcode & 7 : op.Opcode >> 9 & 7) != target ||
            !CanFoldOperands(copy, op) || !CanFoldOperands(op, mask) ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, mask.Offset + 6) ||
            !flow.TryGetFacts(mask.Offset, out var output)) return false;
        var unsafeFlags = kind is 0xD080 or 0x9080
            ? M68kConditionCodeSet.All & ~M68kConditionCodeSet.Zero
            : M68kConditionCodeSet.Negative;
        if ((output.LiveConditionsAfter & unsafeFlags) != 0) return false;
        bool word = mask.ExtensionLong == 65535;
        return ReplaceRegisterSequence(copy.Offset, mask.Offset + 6,
            [0x7000 | target << 9, (word ? 0x3000 : 0x1000) | (copy.Opcode & 0x0FFF),
                op.Opcode - (word ? 0x40 : 0x80)], null);
    }

    // MOVE.L source,tmp / op.W rhs,tmp / MOVEQ #0,dst / MOVE.W tmp,dst
    // can start in a cleared destination. Only narrow register operands
    // can be read after clearing dst, and all its old bits must be dead.
    private bool TryStartNarrowArithmetic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int load = code[i].Opcode, input = load & 15, temp = load >> 9 & 7;
        if ((load & 0xF1F0) != 0x2000 || input == 15 || i + 4 >= code.Count) return false;
        int op = code[i + 1].Opcode, size = op >> 6 & 3;
        int kind = op & 0xF130;
        if (size >= 2 || kind is not (0xD000 or 0x9000 or 0xC000 or 0x8000 or 0xB100) ||
            size == 0 && input >= 8 || (op & 8) != 0 && (size == 0 || kind is not (0xD000 or 0x9000)) ||
            (kind == 0xB100 ? op & 7 : op >> 9 & 7) != temp) return false;
        int dst = code[i + 2].Opcode >> 9 & 7;
        int width = size == 0 ? 0x1000 : 0x3000;
        var copy = code[i + 3];
        int end = copy.Offset + 2;
        if (dst == temp || dst == input || code[i + 2].Opcode != (0x7000 | dst << 9) ||
            copy.Opcode != (width | dst << 9 | temp) || !CanFoldRegisterTransfer(code, i, i + 3) ||
            _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, end) || RisksLoopPadding(end, 2) ||
            !flow.TryGetFacts(code[i + 1].Offset, out var operation) ||
            (operation.Effects.UsesData & (1 << dst)) != 0 ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            (kind is 0xD000 or 0x9000 && (output.LiveConditionsAfter &
             (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0) ||
            !TryExchangeDataFields(code[i + 1], temp, out int replacement, out _, dst))
            return false;
        return ReplaceRegisterSequence(code[i].Offset, end,
            [0x7000 | dst << 9, width | dst << 9 | input, replacement], null);
    }

    // A quotient paired with a zero remainder can leave identities
    // behind. ADD and SUB also clear X here, which TST cannot reproduce.
    private bool TryFoldNeutralOperand(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if ((seed.Opcode & 0xF1FF) is not (0x7000 or 0x70FF)) return false;
        int temp = seed.Opcode >> 9 & 7;
        var use = code[i + 1];
        // On the 68020 a long SUB from an absolute short address costs
        // one more cycle than loading and negating the same value.
        // NEG supplies all five flags of 0 - value, including X.
        if (_cpu == M68kCpuTarget.M68020 && (seed.Opcode & 255) == 0 &&
            use.Opcode == (0x90B8 | temp << 9) && use.Length == 4 &&
            CanFoldOperands(seed, use) &&
            !_assembler.HasRequestedAlignmentInRange(seed.Offset + 1, use.Offset + 4))
        {
            MoveLabelsToOffset(use.Offset, use.Offset + 4, seed.Offset);
            _buffer.WriteWord(seed.Offset, 0x2038 | temp << 9);
            _buffer.WriteWord(use.Offset, use.ExtensionWord);
            _buffer.WriteWord(use.Offset + 2, 0x4480 | temp);
            return true;
        }

        int end = use.Offset + 2;
        if (use.Length != 2 || !CanFoldOperands(seed, use) ||
            _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, end) ||
            !flow.TryGetFacts(use.Offset, out var output)) return false;

        // A zero accumulator minus a newly loaded sample is just NEG.
        // Perform the same long read, including any address update.
        bool zero = (seed.Opcode & 255) == 0;
        if (zero && i > 0 && (use.Opcode & 0xFFF8) == (0x9080 | temp << 9))
        {
            var load = code[i - 1];
            int source = use.Opcode & 7;
            if (source != temp && (load.Opcode & 0xFFC0) == (0x2000 | source << 9) &&
                (load.Opcode & 63) is >= 16 and <= 57 && (output.LiveDataAfter & (1 << source)) == 0 &&
                CanFoldOperands(load, seed) && !RisksLoopPadding(end, 2))
            {
                _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | temp << 9);
                MoveLabelsToOffset(use.Offset, end, seed.Offset);
                _buffer.WriteWord(seed.Offset, 0x4480 | temp);
                _buffer.RemoveBytes(use.Offset, 2);
                return true;
            }
        }

        int operation = use.Opcode & 0xF1F8;
        bool xor = operation == 0xB180;
        int dst = xor ? use.Opcode & 7 : use.Opcode >> 9 & 7;
        if ((xor ? use.Opcode >> 9 & 7 : use.Opcode & 7) != temp || dst == temp ||
            (output.LiveDataAfter & (1 << temp)) != 0) return false;
        var live = output.LiveConditionsAfter;
        bool arithmetic = operation is 0x9080 or 0xD080;
        if (arithmetic && (!zero || (live & M68kConditionCodeSet.Extend) != 0)) return false;
        int replacement;
        if (arithmetic || zero && (xor || operation == 0x8080) || !zero && operation == 0xC080)
        {
            if ((live & ~M68kConditionCodeSet.Extend) == 0)
                return ReplaceRegisterSequence(seed.Offset, end, [], null);
            replacement = 0x4A80 | dst;
        }
        else if (!zero && xor) replacement = 0x4680 | dst;
        else if (zero && operation == 0xC080 || !zero && operation == 0x8080)
            replacement = 0x7000 | dst << 9 | (zero ? 0 : 255);
        else return false;
        if (RisksLoopPadding(end, 2)) return false;
        return ReplaceRegisterSequence(seed.Offset, end, [replacement], null);
    }

    // A preserved register may carry an identity across argument setup
    // and a returning call. Removing both ends keeps instruction alignment.
    private bool TryDropCarriedIdentity(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if ((seed.Opcode & 0xF1FF) is not (0x7000 or 0x70FF) || !PlainOperand(seed) ||
            !flow.TryGetFacts(seed.Offset, out var first) ||
            (first.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int temp = seed.Opcode >> 9 & 7, bit = 1 << temp;
        for (int n = i + 1; n <= i + 8 && n < code.Count; n++)
        {
            var op = code[n];
            if (op.Offset != code[n - 1].Offset + code[n - 1].Length ||
                !flow.TryGetFacts(op.Offset, out var f)) return false;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (op.IsNonReturning || !IsInternalLoopCall(op) || HasInternalLabel(op) ||
                    !_assembler.TryGetInstructionEffects(op.Offset, out var call) || call.StackDelta != 0 ||
                    call.IndirectBranchTargets != null || ((call.UsesData | call.DefinesData) & bit) != 0) return false;
                continue;
            }
            if (!PlainOperand(op) || f.Effects.IsBarrier) return false;
            if (((f.Effects.UsesData | f.Effects.DefinesData) & bit) == 0) continue;
            if (n == i + 1 || op.Length != 2 || (f.LiveDataAfter & bit) != 0) return false;
            int kind = op.Opcode & 0xF1F8;
            var (input, dest) = LongOperands(op.Opcode);
            if (input != temp || dest == temp ||
                ((seed.Opcode & 255) == 0 ? kind is not (0xD080 or 0x9080 or 0x8080 or 0xB180) : kind != 0xC080))
                return false;
            var changed = kind is 0xD080 or 0x9080 ? M68kConditionCodeSet.All :
                M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend;
            int end = op.Offset + 2;
            if ((f.LiveConditionsAfter & changed) != 0 ||
                _assembler.HasReturnAddressInRange(seed.Offset + 1, end) || HasNamedEntry(seed.Offset, end) ||
                _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, end) ||
                !CanReassignLoad(code, i, n, flow, latch: -1)) return false;
            MoveLabelsToOffset(op.Offset, end, end);
            _buffer.RemoveBytes(op.Offset, 2);
            MoveLabelsToOffset(seed.Offset, seed.Offset + 2, seed.Offset + 2);
            _buffer.RemoveBytes(seed.Offset, 2);
            return true;
        }
        return false;
    }

    // Loop rewrites and paired divisions can leave operand copies
    // behind. Require both liveness and a local proof that the value
    // is overwritten or discarded by an explicitly annotated return.
    private bool TryDiscardRegisterSeed(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        int reg = seed.Opcode >> 9 & 7;
        bool data = (seed.Opcode & 0xF1F0) == 0x2000 || (seed.Opcode & 0xF100) == 0x7000;
        if (data ? _assembler.GeneratedTransportRegistersOnly :
            reg == 7 || (seed.Opcode & 0xF1FF) is not (0x307C or 0x207C) &&
            (seed.Opcode & 0xF1F0) is not (0x2040 or 0x3040) &&
            seed.Opcode != (0x91C8 | reg << 9 | reg)) return false;
        int bit = 1 << reg, end = seed.Offset + seed.Length;
        if (!PlainOperand(seed) || !flow.TryGetFacts(seed.Offset, out var original) ||
            ((data ? original.LiveDataAfter : original.LiveAddressAfter) & bit) != 0 ||
            (original.LiveConditionsAfter & original.Effects.WritesConditions) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(seed.Offset, end) ||
            _assembler.HasReturnAddressInRange(seed.Offset, end) || RisksLoopPadding(end, seed.Length)) return false;
        for (int n = i + 1; n < code.Count && n <= i + 6; n++)
        {
            var op = code[n];
            if (code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (op.Opcode != 0x4E75 || !data || !_assembler.TryGetInstructionEffects(op.Offset, out _))
            {
                if (!PlainOperand(op) || facts.Effects.IsBarrier ||
                    ((data ? facts.Effects.UsesData : facts.Effects.UsesAddress) & bit) != 0) return false;
                if (((data ? facts.Effects.DefinesData : facts.Effects.DefinesAddress) & bit) == 0) continue;
            }
            MoveLabelsToOffset(seed.Offset, end, end);
            _buffer.RemoveBytes(seed.Offset, seed.Length);
            return true;
        }
        return false;
    }

    // A long load often initializes a word counter via a data scratch
    // which is then reused by a partial sample load. Ordinary register
    // liveness keeps the copy because the sample preserves the high bits.
    private bool TryRetargetNarrowCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (!CanRetargetNarrowCopy(code, i, flow, out int replacement)) return false;
        int end = code[i + 1].Offset + 2;
        // With one removable padding word prefer the absolute short
        // read. It saves one more modeled cycle than retargeting its copy.
        if (RisksLoopPadding(end, 2) && (i > 0 && code[i - 1].Length == 4 &&
            CanFoldShortAddressLoad(code, i - 1, flow) ||
            !ConsumesLoopPadding(code, i + 2, end, flow))) return false;
        ApplyRetargetedCopy(code[i], code[i + 1], replacement);
        return true;
    }

    private bool CanRetargetNarrowCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out int replacement)
    {
        replacement = -1;
        var load = code[i];
        var copy = code[i + 1];
        int src = load.Opcode >> 9 & 7, dst = copy.Opcode >> 9 & 7;
        int width = DataMoveWidth(load.Opcode), copied = DataMoveWidth(copy.Opcode);
        bool address = (copy.Opcode & 0xF1F8) is 0x2040 or 0x3040;
        if (address) copied = copy.Opcode >> 12 == 2 ? 4 : 2;
        if (width == 0 || copied == 0 || copied > width || (load.Opcode & 63) is < 16 or > 57 ||
            (copy.Opcode & 63) != src || !address && dst == src ||
            !flow.TryGetFacts(copy.Offset, out var facts)) return false;
        // Folding a fixed reduction leaves the former header labels
        // on its first word use. Require a single actual incoming edge
        // across these markers before retargeting the wider read.
        if (!CanFoldOperands(load, copy) && (copied == width || !PlainOperand(load) ||
            !CanForwardLoadedRegister(code, i, flow))) return false;
        int end = copy.Offset + 2;
        if (i + 2 >= code.Count || code[i + 2].Offset != end ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end)) return false;
        // A direct MOVEA preserves all flags and must still perform
        // exactly the same access, including any base update.
        if (address && (dst == 7 || width != copied ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            (load.Opcode & 0x38) is 0x18 or 0x20 && (load.Opcode & 7) == dst)) return false;
        // MOVE publishes the sign and zero flags at the transfer width.
        // Leave the memory operand and read width exactly as emitted.
        if (width != copied && ((facts.LiveConditionsAfter &
            (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0 ||
            !BitsAreUnobserved(flow, code, i + 2, dst, WidthMask(width) & ~WidthMask(copied), generatedOnly: false)))
            return false;
        if ((facts.LiveDataAfter & (1 << src)) != 0 &&
            !BitsAreUnobserved(flow, code, i + 2, src, WidthMask(width), generatedOnly: false)) return false;
        replacement = (load.Opcode & 0xF1FF) | dst << 9 | (address ? 0x40 : 0);
        return true;
    }

    private void ApplyRetargetedCopy(M68kEmittedInstruction load, M68kEmittedInstruction copy, int replacement)
    {
        _buffer.WriteWord(load.Offset, replacement);
        MoveLabelsToOffset(copy.Offset, copy.Offset + 2, load.Offset);
        _buffer.RemoveBytes(copy.Offset, 2);
    }

    // An immediate zero can be cleared at the original width. Other
    // partial literals can use MOVEQ only if the overwritten bits cannot
    // escape and the sign and zero predicates still agree where live.
    private bool TryQuickPartialLiteral(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        if ((op.Opcode & 0xF1FF) is not (0x103C or 0x303C) || op.Length != 4 ||
            !PlainOperand(op) || code[i + 1].Offset != op.Offset + 4 ||
            !flow.TryGetFacts(op.Offset, out var facts)) return false;
        int reg = op.Opcode >> 9 & 7, end = op.Offset + 4;
        if (RisksLoopPadding(end, 2) && !ConsumesLoopPadding(code, i + 1, end, flow) ||
            _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, end)) return false;
        bool word = (op.Opcode >> 12) == 3;
        int value = word ? (short)op.ExtensionWord : (sbyte)op.ExtensionWord;
        if (value == 0)
            return ReplaceRegisterSequence(op.Offset, end, [(word ? 0x4240 : 0x4200) | reg], null);
        int quick = (sbyte)value;
        if (quick == 0 && (facts.LiveConditionsAfter & M68kConditionCodeSet.Zero) != 0 ||
            (quick < 0) != (value < 0) && (facts.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0)
            return false;
        uint changed = word && value == quick ? 0xFFFF0000 : 0xFFFFFF00;
        if (!BitsAreUnobserved(flow, code, i + 1, reg, changed, generatedOnly: false)) return false;
        return ReplaceRegisterSequence(op.Offset, end, [0x7000 | reg << 9 | (value & 255)], null);
    }

    // The 68000 has a shorter execution time for these register-only
    // word operations. Keep right-shift outputs only below the first bit
    // that can have come from the old high word. Run after copy and
    // constant folding so that narrowing cannot hide a larger saving.
    private bool TryNarrowDeadCalculation(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var inst = code[i];
        int op = inst.Opcode, reg = op & 7;
        uint changed = 0xFFFF0000;
        if ((op & 0xF1F8) is 0xD080 or 0x9080 or 0xC080 or 0x8080)
            reg = op >> 9 & 7;
        else if ((op & 0xF0F0) == 0xE080) // Immediate AS/LS, either direction
        {
            int amount = op >> 9 & 7;
            if (amount == 0) amount = 8;
            if ((op & 0x100) == 0) changed = uint.MaxValue << (16 - amount);
        }
        else if ((op & 0xF1F8) is not (0xB180 or 0x5080 or 0x5180) &&
            (op & 0xFFF8) is not (0x4480 or 0x4680)) return false;
        if (inst.Length != 2 || inst.Offset + 2 != code[i + 1].Offset || !PlainOperand(inst) ||
            !flow.TryGetFacts(inst.Offset, out var f) || f.Effects.IsBarrier ||
            f.Effects.DefinesData != 1 << reg || (f.Effects.WritesConditions & f.LiveConditionsAfter) != 0 ||
            !BitsAreUnobserved(flow, code, i + 1, reg, changed, generatedOnly: false)) return false;
        _buffer.WriteWord(inst.Offset, op - 0x40);
        return true;
    }

    // A DBcc counter, word reduction or narrow store can make a long
    // literal's high word irrelevant even across branches and back edges.
    private bool TryNarrowDeadImmediate(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        if (op.Length != 6 || code[i + 1].Offset != op.Offset + 6) return false;
        int kind = op.Opcode & 0xFFF8;
        bool move = (op.Opcode & 0xF1FF) == 0x203C;
        if (!move && kind is not (0x0080 or 0x0280 or 0x0480 or 0x0680 or 0x0A80)) return false;
        if (_assembler.GeneratedTransportRegistersOnly && kind == 0x0280 &&
            op.ExtensionLong is 255 or 65535) return false;
        int reg = move ? op.Opcode >> 9 & 7 : op.Opcode & 7;
        int end = op.Offset + 6;
        if (!PlainOperand(op) || _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, end) ||
            _assembler.HasReturnAddressInRange(op.Offset, end) ||
            !flow.TryGetFacts(op.Offset, out var facts) ||
            (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0 ||
            !BitsAreUnobserved(flow, code, i + 1, reg, 0xFFFF0000, generatedOnly: false)) return false;

        int low = (int)(op.ExtensionLong & 65535);
        if (!move && low == (kind == 0x0280 ? 65535 : 0) && !RisksLoopPadding(end, 6))
        {
            MoveLabelsToOffset(op.Offset, end, end);
            _buffer.RemoveBytes(op.Offset, 6);
            return true;
        }
        if (move && (short)low is >= -128 and <= 127)
            return ReplaceRegisterSequence(op.Offset, end, [0x7000 | reg << 9 | (low & 255)], null);
        if (kind is 0x0480 or 0x0680 && low is >= 1 and <= 8)
            return ReplaceRegisterSequence(op.Offset, end,
                [(kind == 0x0480 ? 0x5140 : 0x5040) | (low & 7) << 9 | reg], null);
        if (RisksLoopPadding(end, 2)) return false;
        return ReplaceRegisterSequence(op.Offset, end,
            [move ? 0x303C | reg << 9 : op.Opcode - 0x40, low], null);
    }

    // Prove which bits are observed after allocation. A narrow store, a
    // word multiply or a later extension can make a full conversion redundant.
    private bool TryDiscardUnusedUpperBits(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var next = code[i + 1];
        int op = first.Opcode, reg = op & 7, kind = op & 0xFFF8;
        if (kind is not (0x4880 or 0x48C0 or 0x49C0 or 0x0280 or 0x0240 or
            0x4240 or 0x4840 or 0xE080 or 0xE088) || !PlainOperand(first)) return false;

        bool pair = kind switch
        {
            0xE080 or 0xE088 => next.Opcode == op, // two right shifts by eight
            0x4240 => next.Opcode == (0x4840 | reg),
            0x4840 => next.Opcode == (0x0280 | reg) && next.ExtensionLong == 65535,
            0x4880 => next.Opcode == (0x48C0 | reg) && _cpu != M68kCpuTarget.M68000,
            _ => false
        };
        var last = pair ? next : first;
        int end = last.Offset + last.Length;
        if (pair && !CanFoldOperands(first, next) ||
            _assembler.HasRequestedAlignmentInRange(first.Offset + 1, end) ||
            _assembler.HasReturnAddressInRange(first.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(first.Offset, end) ||
            !flow.TryGetFacts(last.Offset, out var facts)) return false;

        if (pair && kind == 0x4880 && !RisksLoopPadding(end, 2))
            return ReplaceRegisterSequence(first.Offset, end, [0x49C0 | reg], null);
        // Zero the old low word before swapping. The final SWAP produces
        // exactly the NZVC of the longword mask and both forms preserve X.
        if (pair && kind == 0x4840)
            return ReplaceRegisterSequence(first.Offset, end, [0x4240 | reg, op], null);

        // A right shift by sixteen needs two eight-bit shifts. Move
        // the high word down with sign or zero extension at the same
        // size, preserving NZV. Both shifts also produce C and X.
        if (pair && kind is 0xE080 or 0xE088 && _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 &&
            (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend)) == 0)
        {
            _buffer.WriteWord(first.Offset, (kind == 0xE080 ? 0x4840 : 0x4240) | reg);
            _buffer.WriteWord(next.Offset, (kind == 0xE080 ? 0x48C0 : 0x4840) | reg);
            return true;
        }

        // In application cleanup, the narrow-value pass owns these
        // deletions and checks the configured method, EH and GC ranges.
        if (_assembler.GeneratedTransportRegistersOnly && !pair &&
            kind is 0x4880 or 0x48C0 or 0x0280 or 0x0240) return false;
        uint changed = kind switch
        {
            0x4880 => 0xFF00,
            0x0240 when first.ExtensionWord == 255 => 0xFF00,
            0x48C0 => 0xFFFF0000,
            0x49C0 => 0xFFFFFF00,
            0x0280 when first.ExtensionLong is 255 or 65535 => ~first.ExtensionLong,
            0x4240 or 0xE080 or 0xE088 when pair => 0xFFFF0000,
            _ => 0
        };
        int use = i + (pair ? 2 : 1);
        if (changed == 0 || use >= code.Count || code[use].Offset != end ||
            (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0 ||
            RisksLoopPadding(end, pair ? 2 : first.Length) ||
            !BitsAreUnobserved(flow, code, use, reg, changed, generatedOnly: false)) return false;

        if (pair) return ReplaceRegisterSequence(first.Offset, end, [0x4840 | reg], null);
        MoveLabelsToOffset(first.Offset, end, end);
        _buffer.RemoveBytes(first.Offset, first.Length);
        return true;
    }
}
