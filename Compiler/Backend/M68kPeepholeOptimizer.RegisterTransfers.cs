/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A masked offset from a literal base fits a brief word index.
    // ADD.W is interchangeable with address addition only when there
    // is no carry through bit 16 and the untouched high half is known.
    private bool TryFoldMaskedAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var literal = code[i];
        if ((literal.Opcode & 0xF1FF) is not (0x303C or 0x203C) || i + 5 >= code.Count) return false;
        int basis = literal.Opcode >> 9 & 7, index = code[i + 1].Opcode >> 9 & 7;
        int mask = code[i + 1].Opcode & 255, pair = 1 << basis | 1 << index;
        int combine = code[i + 2].Opcode, add = code[i + 3].Opcode;
        int sum = add >> 9 & 7, address = code[i + 4].Opcode >> 9 & 7;
        if ((code[i + 1].Opcode & 0xF100) != 0x7000 || mask is 0 or > 127 ||
            index == basis || (combine & 0xF1F8) is not (0xC040 or 0xC080) ||
            (combine >> 9 & 7) != index || (pair & (1 << (combine & 7))) != 0 ||
            (add & 0xF1F8) is not (0xD040 or 0xD080) || (1 << sum | 1 << (add & 7)) != pair ||
            address == 7 || code[i + 4].Opcode != (0x2040 | address << 9 | sum)) return false;

        bool word = (add & 0x40) != 0;
        if (literal.Length == 4 && (!word || sum == basis)) return false;
        uint value = literal.Length == 4 ? literal.ExtensionWord : literal.ExtensionLong;
        if (word && (ushort)value + mask > ushort.MaxValue) return false;
        if (word && sum == index) value = (ushort)value;

        int next = i + 5, adjust = code[next].Opcode, displacement = 0;
        if ((adjust & 0xF0FF) == (0x5088 | address) || (adjust & 0xF0FF) == (0x5048 | address))
        {
            if (++next >= code.Count) return false;
            displacement = adjust >> 9 & 7;
            if (displacement == 0) displacement = 8;
            if ((adjust & 0x100) != 0) displacement = -displacement;
        }
        var use = code[next];
        if (IndirectReadWidth(use, address) == 0 || !flow.TryGetFacts(use.Offset, out var output) ||
            output.Effects.IsBarrier || (output.LiveDataBefore & pair) != 0 ||
            (output.LiveConditionsAfter & ~output.Effects.WritesConditions & M68kConditionCodeSet.Extend) != 0)
            return false;
        for (int n = i; n < next; n++)
            if (!CanFoldOperands(code[n], code[n + 1])) return false;

        // A preceding read of the same absolute address can also use
        // this base. Preserve its width and the order of the two reads.
        var prior = i == 0 ? default : code[i - 1];
        bool shared = i > 0 && DataMoveWidth(prior.Opcode) != 0 &&
            ((prior.Opcode & 63) == 56 && unchecked((uint)(short)prior.ExtensionWord) == value ||
                (prior.Opcode & 63) == 57 && prior.ExtensionLong == value) &&
            CanFoldOperands(prior, literal);
        int start = shared ? prior.Offset : literal.Offset, end = use.Offset + 2;
        bool keepAddress = (output.LiveAddressAfter & (1 << address)) != 0;
        if (!shared && keepAddress && displacement != 0)
        {
            value = unchecked(value + (uint)displacement);
            displacement = 0;
        }
        bool small = IsSignedWord(value);
        int size = (small ? 4 : 6) + (shared ? 2 : 0) + 8 + (keepAddress && displacement != 0 ? 2 : 0);
        int saved = end - start - size;
        if (saved <= 0 || RisksLoopPadding(end, saved) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end)) return false;

        MoveLabelsToOffset(start + 1, end, start);
        int pos = start;
        _buffer.WriteWord(pos, (small ? 0x307C : 0x207C) | address << 9);
        if (!small) _buffer.WriteWord(pos + 2, (int)(value >> 16));
        pos += small ? 4 : 6;
        _buffer.WriteWord(pos - 2, (ushort)value);
        if (shared)
        {
            _buffer.WriteWord(pos, (prior.Opcode & 0xFFC0) | 0x10 | address);
            pos += 2;
        }
        _buffer.WriteWord(pos, code[i + 1].Opcode);
        _buffer.WriteWord(pos + 2, 0xC040 | index << 9 | (combine & 7));
        int extension = index << 12 | (displacement & 255);
        if (!keepAddress)
        {
            _buffer.WriteWord(pos + 4, (use.Opcode & 0xFFC0) | 0x30 | address);
            _buffer.WriteWord(pos + 6, extension);
        }
        else
        {
            // Later operands can reuse the complete address.
            // On the 68020 two register adds cost less than indexed LEA.
            if (displacement == 0 || _cpu == M68kCpuTarget.M68020)
            {
                _buffer.WriteWord(pos + 4, 0xD0C0 | address << 9 | index);
                if (displacement != 0) _buffer.WriteWord(pos + 6, adjust);
            }
            else
            {
                _buffer.WriteWord(pos + 4, 0x41F0 | address << 9 | address);
                _buffer.WriteWord(pos + 6, extension);
            }
            _buffer.WriteWord(end - saved - 2, use.Opcode);
        }
        _buffer.RemoveBytes(end - saved, saved);
        return true;
    }

    // A duplicated constant pointer can leave two immediate values in
    // data registers just to produce an address and its successor. Form
    // the addresses directly, retaining both when the old pointer is read.
    private bool TryFoldPointerPair(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 3 >= code.Count || !Literal(code[i], out uint start) ||
            !Literal(code[i + 1], out uint amount)) return false;
        int data = code[i].Opcode >> 9 & 7, step = code[i + 1].Opcode >> 9 & 7;
        int dest = code[i + 2].Opcode >> 9 & 7, add = code[i + 3].Opcode;
        if (dest == 7 || data == step || code[i + 2].Opcode != (0x2040 | dest << 9 | data) ||
            (add & 0xF0F8) is not (0xD0C0 or 0x90C0))
            return false;
        if ((add >> 9 & 7) != dest || (add & 7) != step) return false;
        if ((add & 0x100) == 0) amount = unchecked((uint)(short)amount);
        if ((add >> 12) == 9) amount = unchecked(0u - amount);
        uint advanced = unchecked(start + amount);
        int last = i + 3, other = -1;
        if (last + 1 < code.Count && (code[last + 1].Opcode & 0xF1FF) == (0x2040 | data))
        {
            other = code[++last].Opcode >> 9 & 7;
            if (other == 7 || other == dest) return false;
        }

        // Reading the old address with postincrement can produce the
        // new address as part of the same access.
        bool advance = other >= 0 && last + 1 < code.Count && amount is 1 or 2 or 4 &&
            IndirectReadWidth(code[last + 1], other) == (int)amount &&
            flow.TryGetFacts(code[last + 1].Offset, out var read) &&
            (read.LiveAddressAfter & (1 << other)) == 0;
        if (!flow.TryGetFacts(code[last].Offset, out var after) ||
            (after.LiveDataAfter & (1 << data | 1 << step)) != 0 ||
            (after.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        if (advance) last++;
        for (int j = i; j < last; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;
        int pos = code[i].Offset, end = code[last].Offset + code[last].Length;
        int size = advance ? AddressSize(start) + 2 : AddressSize(advanced) + (other < 0 ? 0 : AddressSize(start));
        int saved = end - pos - size;
        if (saved <= 0 || RisksLoopPadding(end, saved) ||
            _assembler.HasRequestedAlignmentInRange(pos + 1, end)) return false;
        MoveLabelsToOffset(pos + 1, end, pos);
        WriteAddress(advance ? start : advanced, dest);
        if (advance)
            _buffer.WriteWord(pos, (code[last].Opcode & 0xFFC0) | 0x18 | dest);
        else if (other >= 0)
            WriteAddress(start, other);
        _buffer.RemoveBytes(end - saved, saved);
        return true;

        static bool Literal(M68kEmittedInstruction op, out uint value)
        {
            if ((op.Opcode & 0xF100) == 0x7000 && op.Length == 2)
            {
                value = unchecked((uint)(sbyte)op.Opcode);
                return true;
            }
            value = op.ExtensionLong;
            return (op.Opcode & 0xF1FF) == 0x203C && op.Length == 6;
        }

        static int AddressSize(uint value) => IsSignedWord(value) ? 4 : 6;

        void WriteAddress(uint value, int reg)
        {
            bool small = IsSignedWord(value);
            _buffer.WriteWord(pos, (small ? 0x307C : 0x207C) | reg << 9);
            if (!small) _buffer.WriteWord(pos + 2, (int)(value >> 16));
            _buffer.WriteWord(pos + AddressSize(value) - 2, (ushort)value);
            pos += AddressSize(value);
        }
    }

    // One access can step the pointer to the next one. Positive
    // displacements depend on the first width, negative on the second.
    private bool TryStepBetweenReads(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var address = code[i];
        int kind = address.Opcode & 0xF1F8;
        if (kind is not (0x41E8 or 0x2048 or 0x41D0) || i + 2 >= code.Count) return false;
        int source = address.Opcode & 7, copy = address.Opcode >> 9 & 7;
        if (source == 7 || copy == 7 || source == copy) return false;
        int delta = (short)address.ExtensionWord, n = i + 1;
        if (kind != 0x41E8)
        {
            if (n + 2 >= code.Count) return false;
            int quick = code[n++].Opcode;
            if ((quick & 0xF0F8) is not (0x5088 or 0x5048) || (quick & 7) != copy) return false;
            delta = (quick >> 9 & 7) * ((quick & 256) == 0 ? 1 : -1);
        }

        var first = code[n];
        var second = code[n + 1];
        int step = IndirectReadWidth(first, source), back = IndirectReadWidth(second, copy);
        int end = second.Offset + 2;
        if (step == 0 || back == 0 || delta != step && delta != -back ||
            !flow.TryGetFacts(second.Offset, out var exit) ||
            (exit.LiveAddressAfter & (1 << source | 1 << copy)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) || RisksLoopPadding(end, 4))
            return false;
        for (int j = i; j <= n; j++)
            if (!CanFoldOperands(code[j], code[j + 1])) return false;

        MoveLabelsToOffset(address.Offset + 1, first.Offset + 1, address.Offset);
        _buffer.WriteWord(first.Offset, first.Opcode | (delta > 0 ? 8 : 0));
        _buffer.WriteWord(second.Offset, (second.Opcode & 0xFFC0) | (delta > 0 ? 0x10 : 0x20) | source);
        _buffer.RemoveBytes(address.Offset, 4);
        return true;
    }

    private static int IndirectReadWidth(M68kEmittedInstruction op, int address)
    {
        int word = op.Opcode;
        if ((word & 63) != (0x10 | address) || op.Length != 2) return 0;
        if ((word >> 12) is 8 or 9 or 11 or 12 or 13 && (word >> 6 & 7) <= 2)
            return 1 << (word >> 6 & 3);
        return DataMoveWidth(word);
    }

    private bool TryFoldRegisterTransfers(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            if (first.Kind == M68kInstructionKind.UnconditionalBranch &&
                (first.Opcode & 0xFF00) == 0x6000 && TrySinkLoopAddressCopy(code, i, dataflow)) return true;
            // Base allocation depends on liveness at the loop entry, not on
            // the DBcc condition. This includes CMPM searches ending in DBNE.
            if (first.Kind == M68kInstructionKind.Dbcc && first.TargetOffset is { } head && head < first.Offset &&
                TryAllocateLoopBase(code, i, head, dataflow)) return true;

            if ((first.Opcode & 0xFFF8) == 0x51C8 && first.TargetOffset is { } loop && loop < first.Offset &&
                (_assembler.GeneratedCodeSizeOptions?.WidenAlignedRamTransfers == true &&
                 TryWidenCountedTransfer(code, i, loop, dataflow) ||
                 TryFoldDbraSetup(code, i, loop, dataflow) ||
                 TryReuseLoopSetup(code, i, loop, dataflow) ||
                 TryUnrollFixedDbra(code, i, loop, dataflow))) return true;
            if (first.Length != 2) continue;
            if ((first.Opcode & 0xF1F8) == 0xC188 && TryFoldAddressExchange(code, i, dataflow)) return true;
            if ((first.Opcode & 0xFFF8) == 0x48C0)
            {
                if (TryFoldSignedAddressOperand(code, i, dataflow)) return true;
                continue;
            }

            // Commute the operands to update the eventual destination in place.
            // EOR encodes its destination in the low field, unlike ADD/AND/OR.
            int operation = first.Opcode & 0xF1F8;
            if (operation is not (0xB180 or 0xD080 or 0xC080 or 0x8080)) continue;
            int low = first.Opcode & 7, high = first.Opcode >> 9 & 7;
            if (low == high) continue;
            int temp = operation == 0xB180 ? low : high;
            int destination = operation == 0xB180 ? high : low;
            var next = code[i + 1];
            bool quick = (next.Opcode & 0xF0FF) == (0x5080 | temp);
            int last = i + (quick ? 2 : 1);
            if (last >= code.Count) continue;
            var copy = code[last];
            if (copy.Opcode != (0x2000 | destination << 9 | temp) ||
                !dataflow.TryGetFacts(copy.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0 ||
                // MOVE.L preserves X and repeats N/Z, but clears C/V.
                ((quick || operation == 0xD080) &&
                 (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0) ||
                !CanFoldRegisterTransfer(code, i, last)) continue;

            _buffer.WriteWord(first.Offset, operation | low << 9 | high);
            if (quick) _buffer.WriteWord(next.Offset, (next.Opcode & ~7) | destination);
            MoveLabelsToOffset(copy.Offset, copy.Offset + 2, quick ? next.Offset : first.Offset);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }
        // Keep explicit index arithmetic inside loops for subsequent
        // pointer induction and sliding-window recognition rounds.
        int loopStart = int.MaxValue;
        for (int i = code.Count - 1; i > 0; i--)
        {
            if (code[i].TargetOffset is int target && target <= code[i].Offset)
                loopStart = Math.Min(loopStart, target);
            if (code[i].Offset < loopStart && code[i].Length == 4 && code[i - 1].Length == 2 &&
                TryFoldBriefIndex(code, i - 1, dataflow)) return true;
        }
        return false;
    }

    // The allocator sometimes moves an accumulator from Dn to An on
    // both entries to a loop and back to Dn before the update. Keep Dn
    // across the back edge and materialize An only on the exit edge.
    private bool TrySinkLoopAddressCopy(IReadOnlyList<M68kEmittedInstruction> code, int back,
        M68kInstructionDataflow flow)
    {
        if (back < 6 || (code[back - 1].Opcode & 0xF1F8) != 0x2040) return false;
        var tail = code[back - 1];
        var jump = code[back];
        int data = tail.Opcode & 7, address = tail.Opcode >> 9 & 7;
        if (address == 7 || jump.TargetOffset is not int target || target >= tail.Offset ||
            tail.Offset - target > 80 || !TryGetInstructionIndex(code, target, out int head) ||
            head == 0 || code[head - 1].Opcode != tail.Opcode || !TryGetBranch(jump.Offset, out var repeat))
            return false;
        int exit = jump.Offset + jump.Length;
        var seed = code[head - 1];
        if (exit != code[back + 1].Offset || jump.Length is not (2 or 4) ||
            !HasSingleLoopEntry(seed.Offset, exit, repeat, target, tail.Offset) ||
            _assembler.HasRequestedAlignmentInRange(target + 1, exit) ||
            _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, target + 1) && (target & 2) == 0) return false;

        int copy = -1, test = -1;
        for (int j = head - 1; j <= back; j++)
        {
            var op = code[j];
            if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (j == head - 1 || j >= back - 1) continue;
            if (op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                if (test >= 0 || copy >= 0 || op.TargetOffset != exit || (op.Opcode & 0xF000) != 0x6000)
                    return false;
                test = j;
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier) return false;
            if (op.Opcode == (0x2008 | data << 9 | address))
            {
                if (copy >= 0 || test < 0 ||
                    (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
                copy = j;
                continue;
            }
            if (((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & (1 << address)) != 0 ||
                copy < 0 && (facts.Effects.DefinesData & (1 << data)) != 0) return false;
        }
        if (copy < 0 || !TryGetBranch(code[test].Offset, out var leave)) return false;
        string label = $"generated:loop-copy:{seed.Offset:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        // Put the branch one word earlier. Existing entries at the
        // original exit still bypass the new edge-specific copy.
        MoveLabelsToOffset(tail.Offset + 2, exit, tail.Offset);
        _buffer.WriteWord(tail.Offset, jump.Opcode);
        if (jump.Length == 4) _buffer.WriteWord(tail.Offset + 2, 0);
        _buffer.WriteWord(exit - 2, tail.Opcode);
        _assembler.AddGeneratedBranchLabel(label, exit - 2);
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        _buffer.Branches[_buffer.Branches.IndexOf(leave)] = leave with { Target = label };
        _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { OpcodeOffset = tail.Offset };
        _buffer.RemoveBytes(code[copy].Offset, 2);
        _buffer.RemoveBytes(seed.Offset, 2);
        return true;
    }

    // EXG Dn,An / ADDA.L Dn,An / EXG Dn,An leaves the sum
    // in Dn and restores An. The data-register form changes the CCR.
    private bool TryFoldAddressExchange(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        var exchange = code[i];
        var op = code[i + 1];
        var restore = code[i + 2];
        int data = exchange.Opcode >> 9 & 7, address = exchange.Opcode & 7;
        int kind = op.Opcode & 0xF000;
        if (address == 7 || restore.Opcode != exchange.Opcode || kind is not (0xD000 or 0x9000 or 0xB000) ||
            op.Opcode != (kind | 0x1C0 | address << 9 | data) ||
            !CanFoldOperands(exchange, op) || !CanFoldOperands(op, restore) ||
            _assembler.HasRequestedAlignmentInRange(exchange.Offset + 1, restore.Offset + 2) ||
            !flow.TryGetFacts(restore.Offset, out var facts) ||
            kind != 0xB000 && facts.LiveConditionsAfter != M68kConditionCodeSet.None)
            return false;
        return ReplaceRegisterSequence(exchange.Offset, restore.Offset + 2, [kind | 0x88 | data << 9 | address], null);
    }

    // Fold sign extension or scaling directly into a brief Dn index.
    // Only MOVE to/from a data register overwrites NZVC without other
    // side effects. A shifted index also defines X, which MOVE preserves.
    private bool TryFoldBriefIndex(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int op = code[i].Opcode, index = op & 7;
        var access = code[i + 1];
        int move = access.Opcode, ext = access.ExtensionWord;
        if ((move >> 12) is not (1 or 2 or 3) || (ext & 0xF900) != (index << 12 | 0x0800)) return false;
        bool load = (move & 0x1F8) == 0x30;
        bool store = (move & 0x1F8) == 0x180;
        if (!load && (!store || (move & 7) == index)) return false;

        int scale = ext >> 9 & 3;
        bool signed = (op & 0xFFF8) == 0x48C0;
        if (signed)
        {
            if (scale != 0 && _cpu == M68kCpuTarget.M68000) return false;
            ext &= ~0x0800;
        }
        else
        {
            if (_cpu == M68kCpuTarget.M68000) return false;
            int shift = (op & 0xF1F8) == 0xE188 ? op >> 9 & 7 : op == (0xD080 | index << 9 | index) ? 1 : 0;
            if (shift == 0 || scale + shift > 3) return false;
            ext += shift << 9;
        }
        int end = access.Offset + 4;
        if (!flow.TryGetFacts(access.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << index)) != 0 ||
            !signed && (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, i, i + 1, lastLength: 4) ||
            HasNamedEntry(code[i].Offset, end)) return false;

        MoveLabelsToOffset(access.Offset, end, code[i].Offset);
        _buffer.WriteWord(access.Offset + 2, ext);
        _buffer.RemoveBytes(code[i].Offset, 2);
        return true;
    }

    // Spend only the bytes saved by removing the counter or shortening
    // its seed. Keep postincrements and all memory accesses in order.
    private bool TryUnrollFixedDbra(IReadOnlyList<M68kEmittedInstruction> code, int latch, int head,
        M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        int counter = code[latch].Opcode & 7, bit = 1 << counter;
        if (body < 1 || body >= latch || code[body].Offset != head || latch - body > 3) return false;
        int first = body - 1;
        while (first >= 0 && first >= body - 5)
        {
            int op = code[first].Opcode;
            if ((op & 0xFF80) == (0x7000 | counter << 9) || op == (0x303C | counter << 9)) break;
            if (code[first].Kind != M68kInstructionKind.Normal) return false;
            first--;
        }
        if (first < 0 || first < body - 5) return false;
        var seed = code[first];
        int trips = 1 + (seed.Length == 2 ? seed.Opcode & 127 : seed.ExtensionWord);
        int bytes = code[latch].Offset - head;
        bool full = (trips - 1) * bytes <= seed.Length + 4;
        // Two copies of a one-word body fit when MOVE.W #n-1 becomes
        // MOVEQ #n/2-1. Odd counts would require an extra tail.
        if (!full && (bytes != 2 || seed.Length != 4 || trips is < 130 or > 256 || (trips & 1) != 0))
            return false;
        int start = seed.Offset, exit = code[latch + 1].Offset;
        if (!TryGetBranch(code[latch].Offset, out var repeat) ||
            !flow.TryGetFacts(start, out var init) ||
            (init.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & bit) != 0 ||
            !HasSingleLoopEntry(start, exit, repeat, start, start)) return false;
        for (int i = first; i <= latch; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i == first || i == latch) continue;
            if (op.Kind != M68kInstructionKind.Normal || op.Length != 2 || !IsCountedLoopInstruction(op.Opcode) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & bit) != 0) return false;
        }

        MoveLabelsToOffset(start + 2, exit, start);
        int at = start;
        if (!full)
        {
            _buffer.WriteWord(at, 0x7000 | counter << 9 | (trips / 2 - 1));
            at += 2;
        }
        for (int i = first + 1; i < body; i++, at += 2) _buffer.WriteWord(at, code[i].Opcode);
        if (full) _buffer.Branches.Remove(repeat);
        else _buffer.Labels[repeat.Target] = at;
        for (int n = 0; n < (full ? trips : 2); n++)
            for (int i = body; i < latch; i++, at += 2) _buffer.WriteWord(at, code[i].Opcode);
        // The paired form leaves the original DBRA at its exact offset.
        if (full && at < exit) _buffer.RemoveBytes(at, exit - at);
        return true;
    }

    // Run after widening, which may still need the zero-extended length.
    // SUBQ.W and DBRA consume only the low word. Check every other use
    // of the bound, including the empty and nonempty exits, before
    // discarding the extension or reusing the original count register.
    private bool TryFoldDbraSetup(IReadOnlyList<M68kEmittedInstruction> code, int latch, int head,
        M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        int counter = code[latch].Opcode & 7, bit = 1 << counter;
        int exit = code[latch + 1].Offset;
        if (body >= latch || code[body].Offset != head || latch - body > 32 ||
            !TryGetBranch(code[latch].Offset, out var repeat) ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & bit) != 0) return false;

        int sub = body - 2;
        while (sub >= 1 && sub >= body - 16 &&
            code[sub].Opcode != (0x5340 | counter) && code[sub].Opcode != (0x5540 | counter)) sub--;
        if (sub < 1 || sub < body - 16 || (code[sub + 1].Opcode & 0xFF00) != 0x6500 ||
            code[sub + 1].TargetOffset is not { } empty || empty < exit ||
            !flow.TryGetFacts(empty, out var zero) || (zero.LiveDataBefore & bit) != 0) return false;

        int seed = sub - 1;
        while (seed >= 0 && seed >= sub - 16)
        {
            if (!flow.TryGetFacts(code[seed].Offset, out var step)) return false;
            if (((step.Effects.UsesData | step.Effects.DefinesData) & bit) != 0) break;
            seed--;
        }
        if (seed < 0 || seed < sub - 16) return false;
        var init = code[seed];
        bool mask = init.Opcode == (0x0280 | counter) && init.ExtensionLong == 65535;
        int src = init.Opcode & 7;
        if (!mask && (seed == 0 || src == counter || (init.Opcode & 0xFFF8) != (0x3000 | counter << 9) ||
            code[seed - 1].Opcode != (0x7000 | counter << 9))) return false;
        int first = mask ? seed : seed - 1;
        int start = code[first].Offset;
        if (!flow.TryGetFacts(init.Offset, out var initialized) ||
            (initialized.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !HasSingleLoopEntry(start, exit, repeat, head, code[latch].Offset)) return false;
        int busy = after.LiveDataBefore | zero.LiveDataBefore;
        for (int i = first; i <= latch; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if (i <= seed || i == sub || i == latch) continue;
            if (i == sub + 1)
            {
                if (!TryGetBranch(op.Offset, out _)) return false;
                continue;
            }
            // A second dimension may have its own empty check and a
            // nested loop. Neither may jump back into the setup.
            if (op.Kind != M68kInstructionKind.Normal &&
                (i < sub || op.Kind is not (M68kInstructionKind.ConditionalBranch or
                    M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc) ||
                 !TryGetBranch(op.Offset, out _) || op.TargetOffset is not { } target ||
                 target != exit && (i < body || target < head || target > code[latch].Offset ||
                     !TryInstructionAt(code, target, out _)))) return false;
            int registers = facts.Effects.UsesData | facts.Effects.DefinesData;
            if ((registers & bit) != 0) return false;
            busy |= registers;
        }
        int remove = init.Offset + init.Length - start;
        if (!mask && (busy & (1 << src)) == 0)
        {
            _buffer.WriteWord(code[sub].Offset, (code[sub].Opcode & ~7) | src);
            _buffer.WriteWord(code[latch].Offset, 0x51C8 | src);
        }
        else if (!mask)
        {
            // A sample or fill may overwrite the source during the loop.
            // Redirect an adjacent dead MOVE.L result, keeping its read
            // width and position. Otherwise keep just the low-word copy.
            if (first > 0 && flow.PredecessorsOf(first) is [var pred] && pred == first - 1 &&
                (initialized.LiveDataAfter & (1 << src)) == 0 &&
                (code[first - 1].Opcode & 0xFFC0) == (0x2000 | src << 9) &&
                CanFoldRegisterTransfer(code, first - 1, seed) &&
                !HasNamedEntry(code[first - 1].Offset, init.Offset + 2))
                _buffer.WriteWord(code[first - 1].Offset, 0x2000 | counter << 9 | (code[first - 1].Opcode & 63));
            else remove = 2;
        }
        MoveLabelsToOffset(start, start + remove, start + remove);
        _buffer.RemoveBytes(start, remove);
        return true;
    }

    // Pointer induction exposes the final cursor only after allocation.
    // Extend its lifetime back to the original load, without moving that
    // read across another access or across the zero-trip guard.
    private bool TryAllocateLoopBase(IReadOnlyList<M68kEmittedInstruction> code, int latch,
        int head, M68kInstructionDataflow flow)
    {
        int body = InstructionIndexAtOrAfter(code, head);
        if (body >= latch || code[body].Offset != head || !flow.TryGetFacts(head, out var entry)) return false;
        int used = 0;
        for (int i = body - 1; i >= 1 && i >= body - 8; i--)
        {
            var copy = code[i];
            if (copy.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(copy.Offset, out var facts) ||
                facts.Effects.IsBarrier) break;
            int cursor = copy.Opcode >> 9 & 7, temp = copy.Opcode & 7;
            int address = 1 << cursor, data = 1 << temp;
            bool candidate = (copy.Opcode & 0xF1F8) == 0x2040 && cursor != 7 &&
                (entry.LiveAddressBefore & address) != 0 && (used & address) == 0 &&
                ((facts.LiveDataAfter & data) == 0 || code[i + 1].Offset == copy.Offset + 2 &&
                 !RisksLoopPadding(copy.Offset + 2, 2) &&
                 BitsAreUnobserved(flow, code, i + 1, temp, uint.MaxValue, generatedOnly: false));
            used |= facts.Effects.DefinesAddress & ~facts.Effects.UsesAddress;
            if (!candidate || HasInternalLabel(copy) || HasAddressFixup(copy) ||
                _assembler.TryGetInstructionEffects(copy.Offset, out _)) continue;
            if (TryLoadAddressDirectly(code, i, flow, latch)) return true;
        }
        return false;
    }

    // Word and long ADD, SUB and CMP accept an address-register
    // source, including the variants with an address destination.
    // ADDA and SUBA preserve the copy's flags, so those flags must
    // be dead. CMPA overwrites NZVC just like the data-register CMP.
    private bool TryFoldAddressSource(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        var op = code[i + 1];
        if ((copy.Opcode & 0xF1F8) != 0x2008 || (copy.Opcode & 7) == 7) return false;
        int temp = copy.Opcode >> 9 & 7;
        // A long comparison can take the address register on either
        // side. CMPA.L has the same subtraction order and sets NZVC.
        if ((op.Opcode & 0xFFF0) == (0xB080 | temp << 9) && (op.Opcode & 15) != temp &&
            (op.Opcode & 15) != 15 && flow.TryGetFacts(op.Offset, out var compared) &&
            (compared.LiveDataAfter & (1 << temp)) == 0 &&
            (compared.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) == 0 &&
            CanFoldOperands(copy, op) && !RisksLoopPadding(op.Offset + 2, 2) &&
            !_assembler.HasRequestedAlignmentInRange(copy.Offset + 1, op.Offset + 2))
            return ReplaceRegisterSequence(copy.Offset, op.Offset + 2,
                [0xB1C0 | (copy.Opcode & 7) << 9 | (op.Opcode & 15)], null);
        int kind = op.Opcode & 0xF1F8;
        int end = op.Offset + 2;
        bool address = kind is 0x90C0 or 0x91C0 or 0xB0C0 or 0xB1C0 or 0xD0C0 or 0xD1C0;
        if ((!address && kind is not (0x2000 or 0x3000 or 0x9040 or 0x9080 or 0xB040 or 0xB080 or 0xD040 or 0xD080)) ||
            (op.Opcode & 7) != temp || (op.Opcode >> 9 & 7) == (address ? 7 : temp) ||
            !flow.TryGetFacts(op.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            (output.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) != 0 ||
            RisksLoopPadding(end, 2) || _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, end))
            return false;
        // Conversion of a pointer difference can leave an unused
        // sign-extension label between the two transfers.
        if (!CanFoldOperands(copy, op) && (kind != 0x2000 || copy.Offset + 2 != op.Offset ||
            !PlainOperand(copy) || !PlainOperand(op) || _assembler.HasReturnAddressInRange(copy.Offset + 1, end) ||
            !HasOnlyLocalEntries(op, code, [], generatedMarker: "generated:conv-i8-nonnegative:") ||
            (_addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer)).BlocksReplacement(copy.Offset, end))) return false;
        return ReplaceRegisterSequence(copy.Offset, end, [(op.Opcode & ~7) | (copy.Opcode & 15)], null);
    }

    // Rewriting the destination leaves the effective address and any
    // relocation on it intact. An alternate entry at the copy could
    // still require the original temporary or bypass the read entirely.
    private bool CanForwardLoadedRegister(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        var load = code[i];
        var copy = code[i + 1];
        int end = copy.Offset + copy.Length;
        return load.IsDecoded && load.Kind == M68kInstructionKind.Normal &&
            load.Offset + load.Length == copy.Offset && PlainOperand(copy) && !HasInternalLabel(load) &&
            !_assembler.TryGetInstructionEffects(load.Offset, out _) &&
            !_assembler.HasReturnAddressInRange(load.Offset + 1, end) &&
            !_assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) &&
            !HasNamedEntry(load.Offset, end) && CanReassignLoad(code, i, i + 1, flow, latch: -1);
    }

    // A field update followed by a call can materialize the same
    // object address in a temporary and then in the argument register.
    // Use the latter from the start. Only rename plain MOVE references
    // with an unchanged base, retaining every read and write in order.
    private bool TryShareEffectiveAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        int kind = first.Opcode & 0xF1F8;
        if (kind is not (0x41D0 or 0x41E8) || first.Length != (kind == 0x41D0 ? 2 : 4) ||
            !PlainOperand(first)) return false;
        int basis = first.Opcode & 7, temp = first.Opcode >> 9 & 7;
        if (temp == 7 || temp == basis) return false;

        int touched = 0, loads = 0, stores = 0;
        for (int j = i + 1; j < code.Count && j <= i + 8; j++)
        {
            var op = code[j];
            if (code[j - 1].Offset + code[j - 1].Length != op.Offset || !PlainOperand(op) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            int word = op.Opcode;
            if ((word & 0xF1FF) == (kind | basis) && op.Length == first.Length &&
                (op.Length == 2 || op.ExtensionWord == first.ExtensionWord))
            {
                int target = word >> 9 & 7, end = op.Offset + op.Length;
                if (target == 7 || target == basis ||
                    target != temp && ((touched & (1 << target)) != 0 ||
                        (facts.LiveAddressAfter & (1 << temp)) != 0) ||
                    _assembler.HasReturnAddressInRange(first.Offset + 1, end) ||
                    _assembler.HasRequestedAlignmentInRange(first.Offset + 1, end) ||
                    RisksLoopPadding(end, op.Length) || HasNamedEntry(first.Offset, end) ||
                    !CanReassignLoad(code, i, j, flow, latch: -1)) return false;

                _buffer.WriteWord(first.Offset, word);
                for (int n = i + 1; n < j; n++)
                {
                    int bit = 1 << (n - i);
                    if (((loads | stores) & bit) == 0) continue;
                    int field = (stores & bit) != 0 ? 9 : 0;
                    _buffer.WriteWord(code[n].Offset, code[n].Opcode ^ (temp ^ target) << field);
                }
                MoveLabelsToOffset(op.Offset, end, end);
                _buffer.RemoveBytes(op.Offset, op.Length);
                return true;
            }

            var effects = facts.Effects;
            if ((effects.DefinesAddress & (1 << basis | 1 << temp)) != 0) return false;
            touched |= effects.UsesAddress | effects.DefinesAddress;
            if ((effects.UsesAddress & (1 << temp)) == 0) continue;
            bool write = (word >> 12) is 1 or 2 or 3 && (word & 0x38) == 0;
            int mode = write ? word >> 6 & 7 : word >> 3 & 7;
            if (mode is not (2 or 5) || op.Length != (mode == 2 ? 2 : 4) ||
                (write ? word >> 9 & 7 : word & 7) != temp || !write && DataMoveWidth(word) == 0) return false;
            if (write) stores |= 1 << (j - i);
            else loads |= 1 << (j - i);
        }
        return false;
    }

    // A fixed-count stream can read its last (or next) element using
    // the cursor left by DBRA. Keep the read itself, including its width
    // and position after all the stores. No alias assumption is needed.
    private bool TryReuseLoopCursor(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2048 || copy.Length != 2 || !PlainOperand(copy)) return false;
        int basis = copy.Opcode & 7, cursor = copy.Opcode >> 9 & 7;
        int head = copy.Offset + 2;
        // At an aligned header a word saved before DBRA can displace
        // a cheaper absolute-short read from the same preheader.
        if (basis == cursor || basis == 7 || cursor == 7 ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, head + 1)) return false;

        int access = -1, shift = 0, width = 0, writes = 0;
        int j = i + 1;
        for (; j < code.Count && j <= i + 12; j++)
        {
            var op = code[j];
            if (code[j - 1].Offset + code[j - 1].Length != op.Offset) return false;
            if (op.Kind == M68kInstructionKind.Dbcc) break;
            if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            var effects = facts.Effects;
            writes |= effects.DefinesData;
            int touched = effects.UsesAddress | effects.DefinesAddress;
            if ((touched & (1 << basis)) != 0) return false;
            if ((touched & (1 << cursor)) == 0) continue;
            if (access >= 0 || op.Length != 2) return false;
            int word = op.Opcode;
            width = (word >> 12) switch { 1 => 1, 2 => 4, 3 => 2, _ => 0 };
            if (width == 0) return false;
            if ((word & 0x0FF8) == (0xC0 | cursor << 9)) shift = 9; // Dn,(At)+
            else if ((word & 0x01FF) != (0x18 | cursor)) return false; // (At)+,Dn
            access = j;
        }
        if (access < 0 || j > i + 12 || j + 1 >= code.Count) return false;
        var latch = code[j];
        int counter = latch.Opcode & 7;
        var last = code[j + 1];
        int end = last.Offset + 4;
        if ((latch.Opcode & 0xFFF8) != 0x51C8 || !latch.IsDecoded || latch.Length != 4 ||
            latch.TargetOffset != head || (writes & (1 << counter)) != 0 ||
            last.Offset != latch.Offset + 4 || last.Length != 4 || DataMoveWidth(last.Opcode) != width ||
            (last.Opcode & 63) != (0x28 | basis) || !PlainOperand(last) ||
            !flow.TryGetFacts(last.Offset, out var exit) ||
            (exit.LiveAddressAfter & (1 << basis | 1 << cursor)) != 0 ||
            !flow.GetDataValueBefore(copy.Offset, counter).IsExact(out var seed)) return false;

        int delta = unchecked((short)last.ExtensionWord) - ((int)(seed & 65535) + 1) * width;
        if (delta != 0 && delta != -width || HasInternalLabel(latch) || HasAddressFixup(latch) ||
            _assembler.TryGetInstructionEffects(latch.Offset, out _) ||
            _assembler.HasRequestedAlignmentInRange(head + 1, end) || !TryGetBranch(latch.Offset, out var back) ||
            !HasSingleLoopEntry(copy.Offset, end, back, head, latch.Offset)) return false;

        var step = code[access];
        _buffer.WriteWord(step.Offset, step.Opcode ^ (cursor ^ basis) << shift);
        _buffer.WriteWord(last.Offset, (last.Opcode & 0xFFC0) | (delta == 0 ? 0x10 : 0x20) | basis);
        _buffer.RemoveBytes(last.Offset + 2, 2);
        _buffer.RemoveBytes(copy.Offset, 2);
        return true;
    }

    // Do this after ordinary store forwarding and address folding.
    // Consuming a copy earlier can block a larger rewrite in bounded mode.
    // Inserting a small tag into known zero bits cannot carry out
    // of any column. ADDQ therefore agrees with OR/EOR on the value
    // and NZVC. It clears X, which must be dead.
    private bool TryAddDisjointTag(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int producer = code[i].Opcode, dest = producer & 7;
        uint zero;
        if ((producer & 0xF130) == 0xE100 && (producer & 0xC0) != 0xC0)
        {
            int amount = producer >> 9 & 7;
            zero = (1u << (amount == 0 ? 8 : amount)) - 1;
        }
        else if ((producer & 0xFF38) == 0x0200 &&
            DecodeImmediate(code[i], out _, out uint mask))
            zero = ~mask;
        else return false;

        int start = i + 1, last = start, temp = -1;
        uint literal;
        var load = code[start];
        if ((load.Opcode & 0xF100) == 0x7000)
        {
            if (++last >= code.Count) return false;
            temp = load.Opcode >> 9 & 7;
            literal = (uint)(load.Opcode & 255);
            int kind = code[last].Opcode & 0xFF3F;
            if (temp == dest || (code[last].Opcode & 0xC0) == 0xC0 ||
                kind != (0x8000 | dest << 9 | temp) && kind != (0xB100 | temp << 9 | dest)) return false;
        }
        else if (load.Length < 4 || (load.Opcode & 7) != dest ||
            !DecodeImmediate(load, out int operation, out literal) || operation is not (0 or 0xA00)) return false;

        var combine = code[last];
        int end = combine.Offset + combine.Length;
        if (literal is 0 or > 8 || (zero & literal) != literal ||
            !flow.TryGetFacts(combine.Offset, out var facts) ||
            temp >= 0 && (facts.LiveDataAfter & (1 << temp)) != 0 ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
            RisksLoopPadding(end, end - load.Offset - 2) ||
            !CanRewriteRegisterWindow(code, i, last, flow)) return false;
        _buffer.WriteWord(load.Offset, 0x5000 | ((int)literal & 7) << 9 | (combine.Opcode & 0xC0) | dest);
        MoveLabelsToOffset(load.Offset + 1, end, load.Offset);
        _buffer.RemoveBytes(load.Offset + 2, end - load.Offset - 2);
        return true;
    }

    private bool TryFoldLateRegisterUses(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var op = code[i];
            if (op.Length == 2 && (op.Opcode & 0xF1F8) == 0x2040 &&
                (TryFoldSignedWordSum(code, i, flow) || TryRemoveAddressCopyBack(code, i, flow))) return true;
            if (TryDropZeroShift(code, i, flow) || TryFoldSmallUnsignedResult(code, i, flow) ||
                TryFoldEqualityChain(code, i, flow) || TryStartInQuotientRegister(code, i, flow) ||
                TryFoldDecimalDivision(code, i, flow) || TryFoldByteFunnel(code, i, flow) ||
                TryFoldSavedMaskOperand(code, i, flow) || TryBypassAddressTemporary(code, i, flow) ||
                TryKeepLeafPointers(code, i, flow) || TryRemoveReturnedMask(code, i, flow) ||
                TryAddDisjointTag(code, i, flow) ||
                TryAdvanceShiftedResult(code, i, flow)) return true;
            if (TryAdvanceScaledOffset(code, i, flow) || TryCountCallArguments(code, i, flow) ||
                TryCarryStoreAddress(code, i, flow)) return true;
            if (TryRetainPackedWords(code, i, flow) || TrySharePushedTag(code, i, flow) ||
                TryInitializeFrameArguments(code, i, flow) || TryRetainStackStore(code, i, flow) ||
                TryFoldPairedIndexedStores(code, i, flow) ||
                TryCompareStoredCopy(code, i, flow) || TryForwardGuardedFrameStore(code, i, flow) ||
                TryDropZeroSignFill(code, i, flow) ||
                TryCancelNegationBias(code, i, flow) || TryFoldByteExtraction(code, i, flow) ||
                TryFoldStagedIndexStore(code, i, flow) || TryFoldStagedComparison(code, i, flow) ||
                TryForwardRangeCheckedValue(code, i, flow) || TryReuseStoredFlags(code, i, flow) ||
                TryContinueShift(code, i, flow) || TryPushAddressLiteral(code, i, flow) ||
                TryUseMoveResultFlags(code, i, flow) || TryFoldGuardedCopyBack(code, i, flow) ||
                i + 2 < code.Count && code[i + 2].Length == 4 && TryUseUpdatedIndex(code, i, flow) ||
                TryFoldLastAddressAdd(code, i, flow) || TryRemoveLoopArgumentCopy(code, i, flow)) return true;
        }
        // First let a staged data copy fold into its destination. Changing
        // the address too early can hide that independent saving.
        for (int i = 0; i + 2 < code.Count; i++)
            if (TryUseUpdatedIndex(code, i, flow)) return true;
        // Let induction take the loop base first. A local reload can
        // be part of a larger address recurrence across a private call.
        for (int i = 0; i + 1 < code.Count; i++)
            if (TryReuseFrameAddress(code, i, flow) || TryReuseCallAddress(code, i, flow) ||
                TryRemoveUnusedFrameAddress(code, i, flow) || TryUseStackBase(code, i, flow)) return true;
        for (int i = 0; i + 7 < code.Count; i++)
            if (TryCountDetachedLoop(code, i, flow)) return true;
        for (int i = 0; i + 5 < code.Count; i++)
            if (TryRotateSplitLoop(code, i) || TryRotateSelectedValue(code, i, flow)) return true;
        return false;
    }

    // ADDA does not set flags. A brief index sign-extends exactly
    // the same word or uses the same long, with no extra code bytes.
    private bool TryFoldLastAddressAdd(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        // A separate ADDA is cheaper on the 020. Use its indexed
        // form there only if it also removes the old index copy.
        if (_cpu == M68kCpuTarget.M68020 || i == 0 || (code[i].Opcode & 0xF0F8) != 0xD0C0 ||
            (code[i - 1].Opcode & 0xFFF8) != (0x2040 | (code[i].Opcode & 0xE00)) ||
            !CanRewriteRegisterWindow(code, i - 1, i, flow) ||
            !TrySelectBriefIndex(code, i, flow, out int move, out int ext))
            return false;
        int at = code[i].Offset;
        MoveLabelsToOffset(at + 2, at + 4, at);
        _buffer.WriteWord(at, move);
        _buffer.WriteWord(at + 2, ext);
        return true;
    }

    private bool TrySelectBriefIndex(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out int move, out int extension)
    {
        move = extension = 0;
        int add = code[i].Opcode, address = add >> 9 & 7;
        if ((add & 0xF0F8) != 0xD0C0 || address == 7) return false;
        var access = code[i + 1];
        move = access.Opcode;
        if ((move >> 12) is not (1 or 2 or 3) || access.Length != 2) return false;
        bool load = (move & 0x1FF) == (0x10 | address);
        bool store = (move & 0xFF8) == (0x80 | address << 9);
        if (!load && !store || !flow.TryGetFacts(access.Offset, out var facts) ||
            (facts.LiveAddressAfter & (1 << address)) != 0 ||
            !CanRewriteRegisterWindow(code, i, i + 1, flow)) return false;
        move |= load ? 0x20 : 0x100;
        extension = (add & 7) << 12 | (add & 0x100) << 3;
        return true;
    }

    // Argument staging can leave a copy at the loop header even
    // when the call needs only the other scratch register. Preserve
    // the header itself and every incoming edge at the same offset.
    private bool TryRemoveLoopArgumentCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var move = code[i];
        if ((move.Opcode & 0xFDF8) != 0x2000 || move.Length != 2 || !PlainOperand(move) ||
            !flow.TryGetFacts(move.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << (move.Opcode >> 9 & 7))) != 0 ||
            (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0) return false;
        var incoming = flow.PredecessorsOf(i);
        if (!incoming.Any(p => p > i && code[p].TargetOffset == move.Offset) ||
            !HasOnlyLocalEntries(move, code, incoming) || RisksLoopPadding(move.Offset + 2, 2)) return false;
        _buffer.RemoveBytes(move.Offset, 2);
        return true;
    }

    // A materialized pointer used only as a stack argument can be
    // pushed directly. Keep the relocation (including the addend) on
    // the PEA operand so the assembler can still choose d16(PC).
    private bool TryPushAddressLiteral(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        int reg = load.Opcode >> 9 & 7, bit = 1 << reg;
        if ((load.Opcode & 0xF1FF) != 0x207C || reg == 7 || load.Length != 6 ||
            !load.IsDecoded || !HasAddressFixup(load) || HasInternalLabel(load) ||
            _assembler.TryGetInstructionEffects(load.Offset, out _)) return false;
        int fix = _buffer.Addresses.FindIndex(a => a.Offset == load.Offset + 2);
        if (fix < 0 || (_addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer))
            .BlocksReplacement(load.Offset, load.Offset + load.Length)) return false;
        var address = _buffer.Addresses[fix];
        if (address.StoreAddressScratchRegister != null || address.NativeTailRestore) return false;
        for (int j = i + 1; j < code.Count && j <= i + 24; j++)
        {
            var op = code[j];
            if (op.Offset != code[j - 1].Offset + code[j - 1].Length ||
                !op.IsDecoded || op.Kind != M68kInstructionKind.Normal || HasInternalLabel(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j)) ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (op.Opcode != (0x2F08 | reg))
            {
                if (facts.Effects.IsBarrier ||
                    ((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & bit) != 0) return false;
                continue;
            }

            int end = op.Offset + 2;
            if (op.Length != 2 || HasAddressFixup(op) ||
                (facts.LiveAddressAfter & bit) != 0 && !AddressClearedBeforeUse(code, j, flow, reg) ||
                (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0 ||
                _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) || RisksLoopPadding(end, 2))
                return false;
            int at = op.Offset - load.Length;
            MoveLabelsToOffset(load.Offset, load.Offset + load.Length, load.Offset + load.Length);
            _buffer.RemoveBytes(load.Offset, load.Length);
            _buffer.InsertBytes(at, 4);
            MoveLabelsToOffset(at + 4, at + 6, at);
            _buffer.WriteWord(at, 0x4879);
            _buffer.WriteWord(at + 2, 0);
            _buffer.WriteWord(at + 4, 0);
            _buffer.Addresses.Add(address with { Offset = at + 2 });
            return true;
        }
        return false;
    }

    // Copying a MOVE result into a dead data register purely to test it
    // produces the same N/Z/V/C and preserves X at the original width.
    private bool TryUseMoveResultFlags(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int move = code[i].Opcode, width = move & 0xF000;
        var copy = code[i + 1];
        if (width is not (0x1000 or 0x2000 or 0x3000) || (move & 0x01C0) != 0 ||
            (copy.Opcode & 0xF1FF) != (width | (move >> 9 & 7)) ||
            !CanRewriteRegisterWindow(code, i, i + 1, flow) ||
            !flow.TryGetFacts(copy.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << (copy.Opcode >> 9 & 7))) != 0 ||
            RisksLoopPadding(copy.Offset + 2, 2)) return false;
        if (_assembler.GeneratedTransportRegistersOnly &&
            (_assembler.GeneratedCodeSizeOptions?.RemoveRedundantTransport != true ||
             !GeneratedSizeEligible(code[i].Offset, code[i + 1].Offset + 2))) return false;
        _buffer.RemoveBytes(copy.Offset, 2);
        if (_assembler.GeneratedTransportRegistersOnly) RecordGeneratedTransportRewrite(2);
        return true;
    }

    // MOVE of a register sets N/Z and clears V/C at the moved width.
    // CMPA of zero tests all 32 bits even with a word immediate. Neither
    // touches X. Auto-update must not have changed the compared address.
    private bool TryReuseStoredFlags(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int move = code[i].Opcode, mode = move >> 6 & 7, source = move & 7;
        if ((move & 0x30) != 0 || mode == 1) return false;
        var test = code[i + 1];
        if ((move & 8) != 0)
        {
            if ((move & 0xF000) != 0x2000 || mode is 3 or 4 && (move >> 9 & 7) == source ||
                !(test.Opcode == (0xB0FC | source << 9) && test.ExtensionWord == 0 ||
                  test.Opcode == (0xB1FC | source << 9) && test.ExtensionLong == 0 ||
                  test.Opcode == (0x4A88 | source))) return false;
        }
        else
        {
            int tst = (move & 0xF000) switch
            {
                0x1000 => 0x4A00, 0x3000 => 0x4A40, 0x2000 => 0x4A80, _ => -1
            };
            if (test.Opcode != (tst | source)) return false;
        }
        if (!CanRewriteRegisterWindow(code, i, i + 1, flow) ||
            RisksLoopPadding(test.Offset + test.Length, test.Length)) return false;
        _buffer.RemoveBytes(test.Offset, test.Length);
        return true;
    }

    // The old index can be addressed relative to its updated value:
    // (d,An,old.L*s) == (d-delta*s,An,new.L*s) modulo 2^32. Keep
    // the update before the memory access, including its X flag.
    private bool TryUseUpdatedIndex(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int copy = code[i].Opcode, counter = copy & 7, index = copy >> 9 & 7;
        if ((copy & 0xF1F8) != 0x2000 || counter == index || i + 2 >= code.Count) return false;
        int update = code[i + 1].Opcode;
        if ((update & 0xF0FF) != (0x5080 | counter)) return false;
        if (!CanRewriteRegisterWindow(code, i, i + 1, flow)) return false;
        int last = i + 2, op, extension;
        bool combined = false;
        for (;; last++)
        {
            if (last > i + 8 || last >= code.Count) return false;
            var next = code[last];
            if (code[last - 1].Offset + code[last - 1].Length != next.Offset ||
                flow.PredecessorsOf(last) is not [var prior] || prior != last - 1 ||
                !HasOnlyLocalEntries(next, code, flow.PredecessorsOf(last)) ||
                !flow.TryGetFacts(next.Offset, out var step)) return false;
            if (!TryGetInductionEffects(next, step, out var effects)) return false;
            if (next.Kind != M68kInstructionKind.Call)
            {
                if (next.Length == 4 && (next.ExtensionWord & 0xF900) == (index << 12 | 0x800))
                {
                    op = next.Opcode;
                    extension = next.ExtensionWord;
                    break;
                }
                if ((next.Opcode & 0xF1FF) == (0xD1C0 | index) && last + 1 < code.Count &&
                    TrySelectBriefIndex(code, last, flow, out op, out extension))
                {
                    combined = true;
                    break;
                }
                if (effects.ReadsMemory != M68kMemorySet.None || effects.WritesMemory != M68kMemorySet.None)
                    return false;
            }
            // The old index is used only by the eventual access. The
            // updated counter may be read, but must not be changed.
            if (((effects.UsesData | effects.DefinesData) & (1 << index)) != 0 ||
                (effects.DefinesData & (1 << counter)) != 0) return false;
        }
        var access = code[last];
        if (combined) last++;
        if (_cpu == M68kCpuTarget.M68000 && (extension & 0x600) != 0 ||
            !flow.TryGetFacts(code[last].Offset, out var facts)) return false;
        int width = DataMoveWidth(op);
        bool load = width != 0 && (op & 0x38) == 0x30;
        bool store = (op & 0xF000) is 0x1000 or 0x2000 or 0x3000 &&
            (op & 0x1F8) == 0x180 && (op & 7) != index;
        if (!load && !store) return false;

        int selector = -1;
        if ((facts.LiveDataAfter & (1 << index)) != 0)
        {
            if (!load || (op >> 9 & 7) != index) return false;
            if (width < 4 && !TryGetNarrowSelector(code, last, flow, index, width, out selector) &&
                (last + 1 >= code.Count || code[last + 1].Offset != access.Offset + 4 ||
                code[last + 1].Opcode != (0x0280 | index) || code[last + 1].ExtensionLong > WidthMask(width) ||
                !PlainOperand(code[last + 1]))) return false;
        }

        int delta = (update >> 9 & 7) is 0 ? 8 : update >> 9 & 7;
        if ((update & 0x100) != 0) delta = -delta;
        int displacement = unchecked((sbyte)extension) - (delta << (extension >> 9 & 3));
        if (displacement is < -128 or > 127 ||
            _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, access.Offset + 4)) return false;
        if (RisksLoopPadding(access.Offset + 4, 2))
        {
            if (selector < 0 || combined) return false;
            var fixup = _buffer.Branches[selector];
            int at = fixup.OpcodeOffset;
            _buffer.WriteWord(at, (_buffer.ReadWord(at) & 0xFF00) | 2);
            _buffer.Branches[selector] = new BranchFixup(at, fixup.Target);
            _buffer.RemoveBytes(at + 2, 2);
        }
        if (combined)
        {
            MoveLabelsToOffset(access.Offset + 2, access.Offset + 4, access.Offset);
            _buffer.WriteWord(access.Offset, op);
        }
        _buffer.WriteWord(access.Offset + 2, counter << 12 | (extension & 0xE00) | (displacement & 255));
        MoveLabelsToOffset(code[i].Offset, code[i + 1].Offset, code[i + 1].Offset);
        _buffer.RemoveBytes(code[i].Offset, 2);
        return true;
    }

    // A selected byte or word can discard the high half of the index
    // register when both paths feed a narrow store. On an aligned 020
    // loop, the selector may be a word branch to avoid a hot padding
    // word. Shorten it together with the old-index copy in that case.
    private bool TryGetNarrowSelector(IReadOnlyList<M68kEmittedInstruction> code, int load,
        M68kInstructionDataflow flow, int input, int width, out int branch)
    {
        branch = -1;
        if (load + 4 >= code.Count) return false;
        var cmp = code[load + 1];
        var choose = code[load + 2];
        var fallback = code[load + 3];
        if (cmp.Opcode != ((width == 1 ? 0x0C00 : 0x0C40) | input) || !PlainOperand(cmp) ||
            cmp.Offset != code[load].Offset + code[load].Length ||
            choose.Offset != cmp.Offset + cmp.Length ||
            choose.Kind != M68kInstructionKind.ConditionalBranch || (choose.Opcode & 0xF000) != 0x6000 ||
            !TryGetBranch(choose.Offset, out var fixup) || choose.TargetOffset != code[load + 4].Offset ||
            _assembler.TryGetInstructionEffects(choose.Offset, out _) || HasInternalLabel(choose) ||
            fallback.Offset != choose.Offset + choose.Length || !PlainOperand(fallback) ||
            (fallback.Opcode & 0xFF00) != (0x7000 | input << 9) ||
            !OnlyNarrowStoreFollows(code, load + 3, flow, input, width)) return false;
        if (choose.Length == 4 && !fixup.CanRelaxToShort &&
            !_assembler.HasRequestedAlignmentInRange(cmp.Offset, fallback.Offset) &&
            CanFoldAcrossUnreferencedIlLabels(choose.Offset, fallback.Offset))
            branch = _buffer.Branches.IndexOf(fixup);
        return true;
    }

    // The fallthrough of a range test sometimes copies its operand
    // back into the original register. Keep the compare in place and
    // check the width actually consumed by the path after the copy.
    private bool TryFoldGuardedCopyBack(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        int read = code[i].Opcode, input = read & 7, temp = read >> 9 & 7;
        int width = DataMoveWidth(read);
        int mode = read >> 3 & 7;
        if (width == 0 || mode is not (0 or 2 or 5 or 6)) return false;
        var cmp = code[i + 1];
        // A byte sign test may already use the flags from MOVE.B.
        bool compare = cmp.Kind != M68kInstructionKind.ConditionalBranch;
        int guard = compare ? i + 2 : i + 1;
        if (guard + 1 >= code.Count) return false;
        var branch = code[guard];
        var copy = code[guard + 1];
        int written = DataMoveWidth(copy.Opcode);
        if (mode != 0) input = copy.Opcode >> 9 & 7;
        if (input == temp || written == 0 || (copy.Opcode & 0x0FFF) != (input << 9 | temp) ||
            compare && cmp.Opcode != ((width == 1 ? 0x0C00 : width == 2 ? 0x0C40 : 0x0C80) | temp) ||
            branch.Kind != M68kInstructionKind.ConditionalBranch || !TryGetBranch(branch.Offset, out _) ||
            branch.TargetOffset is not int exit || exit == copy.Offset + 2 ||
            !CanRewriteRegisterWindow(code, i, guard - 1, flow) || !PlainOperand(copy) ||
            !branch.IsDecoded || HasInternalLabel(branch) || _assembler.TryGetInstructionEffects(branch.Offset, out _) ||
            !flow.TryGetFacts(copy.Offset, out var facts) || !flow.TryGetFacts(exit, out var taken) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        for (int j = guard; j <= guard + 1; j++)
            if (code[j].Offset != code[j - 1].Offset + code[j - 1].Length ||
                flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(code[j], code, flow.PredecessorsOf(j))) return false;

        bool lowOnly = (facts.LiveDataAfter & (1 << input)) == 0 ||
            OnlyNarrowStoreFollows(code, guard + 1, flow, input, width);
        if (written > width && !lowOnly) return false;
        if (mode != 0)
        {
            // Load directly into the result if the taken path discards it.
            // Neither the checked register nor the final copy's high bits
            // may be used. Do not lose an index carried by the temporary.
            if (written < width || (taken.LiveDataBefore & (1 << input)) != 0 ||
                mode == 6 && ((code[i].ExtensionWord & 0x100) != 0 || (code[i].ExtensionWord >> 12) == temp) ||
                RisksLoopPadding(copy.Offset + 2, 2)) return false;
            if (((taken.LiveDataBefore | facts.LiveDataAfter) & (1 << temp)) != 0 &&
                !DeadUntilReload(code, i, guard, temp, flow)) return false;

            _buffer.WriteWord(code[i].Offset, (read & 0xF1FF) | input << 9);
            if (compare) _buffer.WriteWord(cmp.Offset, (cmp.Opcode & ~7) | input);
            _buffer.RemoveBytes(copy.Offset, 2);
            return true;
        }

        bool direct = compare && ((taken.LiveDataBefore | facts.LiveDataAfter) & (1 << temp)) == 0;
        int clear = lowOnly && width < 4 && (taken.LiveDataBefore & (1 << input)) == 0
            ? FindInputMask(code, i, flow, input, width) : -1;
        // A dead word temporary may also have an immediately preceding
        // zero fill. CMPI overwrites all its flags and reads no high bits.
        bool zero = direct && i > 0 && code[i - 1].Opcode == (0x7000 | temp << 9) &&
            CanRewriteRegisterWindow(code, i - 1, i, flow);
        int saved = (direct ? 4 : 2) + (zero ? 2 : 0) + (clear >= 0 ? 6 : 0);
        if (RisksLoopPadding(copy.Offset + 2, saved)) return false;
        _buffer.RemoveBytes(copy.Offset, 2);
        if (direct)
        {
            _buffer.WriteWord(cmp.Offset, (cmp.Opcode & ~7) | input);
            int start = code[zero ? i - 1 : i].Offset;
            MoveLabelsToOffset(start, cmp.Offset, cmp.Offset);
            _buffer.RemoveBytes(start, cmp.Offset - start);
        }
        if (clear >= 0) _buffer.RemoveBytes(code[clear].Offset, 6);
        return true;
    }

    // Register liveness conservatively reads the old destination at
    // every partial MOVE. Stop a loop path when it reaches the same
    // load again, provided nothing in between has read the register.
    private bool DeadUntilReload(IReadOnlyList<M68kEmittedInstruction> code, int load,
        int guard, int temp, M68kInstructionDataflow flow)
    {
        int budget = 32, bit = 1 << temp;
        return Target(guard) && Next(guard + 1);

        bool Target(int i) => code[i].TargetOffset is int address &&
            TryGetInstructionIndex(code, address, out int index) && Dead(index);

        bool Next(int i) => i + 1 < code.Count && code[i].Offset + code[i].Length == code[i + 1].Offset &&
            Dead(i + 1);

        bool Dead(int i)
        {
            if (i == load) return true;
            var op = code[i];
            if (--budget < 0 || !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if ((facts.LiveDataBefore & bit) == 0) return true;
            if (!op.IsDecoded || facts.Effects.IsBarrier || (facts.Effects.UsesData & bit) != 0 ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.Kind == M68kInstructionKind.Normal) return Next(i);
            return op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch &&
                TryGetBranch(op.Offset, out _) && Target(i) &&
                (op.Kind == M68kInstructionKind.UnconditionalBranch || Next(i));
        }
    }

    // Removing the copy can expose an earlier ANDI.L that only zeroed
    // bits neither successor consumes. No intervening read may see them.
    private int FindInputMask(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int input, int width)
    {
        for (int j = i - 1; j >= 0 && j >= i - 4; j--)
        {
            var op = code[j];
            if (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) break;
            if (((facts.Effects.DefinesData | facts.Effects.UsesData) & (1 << input)) == 0) continue;
            if (op.Opcode == (0x0280 | input) && op.Length == 6 &&
                op.ExtensionLong == (width == 1 ? 255u : 65535u) &&
                (facts.Effects.WritesConditions & facts.LiveConditionsAfter) == 0 &&
                CanRewriteRegisterWindow(code, j, i, flow)) return j;
            break;
        }
        return -1;
    }

    private bool OnlyNarrowStoreFollows(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int input, int width)
    {
        if (i + 1 >= code.Count || code[i + 1].Offset != code[i].Offset + 2) return false;
        var next = code[i + 1];
        if ((next.Opcode & 0xFF00) == 0x6000)
        {
            if (next.Kind != M68kInstructionKind.UnconditionalBranch || !TryGetBranch(next.Offset, out _) ||
                next.TargetOffset is not int target || !TryGetInstructionIndex(code, target, out int index) ||
                _assembler.TryGetInstructionEffects(next.Offset, out _)) return false;
            next = code[index];
        }

        // A brief index is a separate read, possibly at full width.
        int mode = next.Opcode >> 6 & 7;
        return (next.Opcode & 63) == input && mode >= 2 &&
            ((next.Opcode & 0xF000) == 0x1000 || width == 2 && (next.Opcode & 0xF000) == 0x3000) &&
            (mode != 6 || (next.ExtensionWord >> 12) != input && (next.ExtensionWord & 0x100) == 0) &&
            PlainOperand(next) && flow.TryGetFacts(next.Offset, out var use) &&
            (use.LiveDataAfter & (1 << input)) == 0;
    }

    // One or both comparison operands can be in registers copied
    // solely for CMP. Compare their original registers at the same
    // width and leave the direction and all condition codes unchanged.
    private bool TryFoldStagedComparison(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int first = code[i].Opcode;
        if ((first & 0xF1F8) != 0x2000) return false;
        int j = i + 1, second = code[j].Opcode;
        bool pair = (second & 0xF1F8) == 0x2000;
        if (pair && ++j >= code.Count) return false;
        var cmp = code[j];
        int op = cmp.Opcode;
        if ((op & 0xF138) != 0xB000 || (op & 0xC0) == 0xC0) return false;

        int left = op >> 9 & 7, right = op & 7, dest = first >> 9 & 7;
        if (left == right || left != dest && right != dest) return false;
        int dead = 1 << dest;
        if (pair)
        {
            int other = second >> 9 & 7;
            if (other != (left == dest ? right : left) || (second & 7) == dest) return false;
            dead |= 1 << other;
        }
        if (!flow.TryGetFacts(cmp.Offset, out var facts) || (facts.LiveDataAfter & dead) != 0 ||
            !CanRewriteRegisterWindow(code, i, j, flow) || RisksLoopPadding(cmp.Offset + 2, cmp.Offset - code[i].Offset))
            return false;

        int at = code[i].Offset;
        _buffer.WriteWord(at, (op & 0xF1F8) | Operand(left) << 9 | Operand(right));
        MoveLabelsToOffset(at + 2, cmp.Offset + 2, cmp.Offset + 2);
        _buffer.RemoveBytes(at + 2, cmp.Offset - at);
        return true;

        int Operand(int reg) => reg == dest ? first & 7 : pair ? second & 7 : reg;
    }

    // Forward a staged value into one store, with or without prior
    // folding of MOVEA / ADDA into a brief indexed address. Bypass
    // both copies together if staging the index overwrote the source.
    private bool TryFoldStagedIndexStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int copy = code[i].Opcode, width = DataMoveWidth(copy);
        if (width == 0 || (copy & 0x38) != 0) return false;
        int source = copy & 7, data = copy >> 9 & 7;
        int j = i + 1, setup = code[j].Opcode;
        bool dataBase = (setup & 0xF1F8) == 0x2040;
        bool expanded = dataBase || (setup & 0xF1F8) == 0x2048;
        if (source == data || expanded && j + 2 >= code.Count) return false;
        if (expanded) j++;
        int indexCopy = code[j].Opcode;
        bool staged = (indexCopy & 0xF1F8) == 0x2000;
        if (staged) j++;
        int last = expanded ? j + 1 : j;
        if (last >= code.Count) return false;
        var store = code[last];
        int op = store.Opcode, address = op >> 9 & 7;
        int written = (op >> 12) switch { 1 => 1, 3 => 2, 2 => 4, _ => 0 };
        if (written == 0 || written > width || address == 7 ||
            (op & 0x1FF) != ((expanded ? 0x80 : 0x180) | data) ||
            !flow.TryGetFacts(store.Offset, out var facts) || (facts.LiveDataAfter & (1 << data)) != 0)
            return false;

        int basis = address, ext = store.ExtensionWord;
        if (expanded)
        {
            basis = setup & 7;
            if ((dataBase ? basis == data : basis == 7 || basis == address) ||
                (setup >> 9 & 7) != address ||
                (code[j].Opcode & 0xFFF8) != (0xD1C0 | address << 9)) return false;
            ext = (code[j].Opcode & 7) << 12 | 0x0800;
        }
        else if (store.Length != 4 || (ext & 0x8100) != 0) return false;

        int index = ext >> 12;
        if (index == data) return false;
        if (staged)
        {
            if ((indexCopy >> 9 & 7) != index || (indexCopy & 7) == data ||
                (facts.LiveDataAfter & (1 << index)) != 0) return false;
            index = indexCopy & 7;
            ext = (ext & 0x0FFF) | index << 12;
        }

        // Keep address formation if its result is still live. Drop a
        // preceding zero extension only when loop alignment permits.
        bool keepAddress = dataBase || expanded && (facts.LiveAddressAfter & (1 << address)) != 0;
        int kept = keepAddress ? 6 : 4, end = store.Offset + store.Length;
        if (i > 0 && code[i - 1].Opcode == (0x7000 | data << 9) &&
            !RisksLoopPadding(end, end - code[i - 1].Offset - kept) &&
            CanRewriteRegisterWindow(code, i - 1, i, flow)) i--;
        int at = code[i].Offset;
        if (RisksLoopPadding(end, end - at - kept) || !CanRewriteRegisterWindow(code, i, last, flow))
            return false;
        if (keepAddress)
        {
            _buffer.WriteWord(at, setup);
            _buffer.WriteWord(at + 2, 0xD1C0 | address << 9 | index);
            _buffer.WriteWord(at + 4, (op & ~7) | source);
        }
        else
        {
            _buffer.WriteWord(at, (op & 0xF000) | basis << 9 | 0x180 | source);
            _buffer.WriteWord(at + 2, ext);
        }
        MoveLabelsToOffset(at + 1, end, end);
        _buffer.RemoveBytes(at + kept, end - at - kept);
        return true;
    }

    // MOVEA.L Dn,An ... ADDA.W Dd,An / MOVE.L An,Dd can sum in Dd
    // directly. Extend the last input first and add each long operand
    // in order. Intervening extensions of other registers stay in order.
    private bool TryFoldSignedWordSum(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int address = code[i].Opcode >> 9 & 7;
        if (_cpu == M68kCpuTarget.M68000 || address == 7 || !PlainOperand(code[i])) return false;
        int other = 1 << (code[i].Opcode & 7);
        for (int j = i + 1; j + 1 < code.Count && j <= i + 8; j++)
        {
            var op = code[j];
            if (!SingleEntry(j)) return false;
            int reg = op.Opcode & 7, kind = op.Opcode & 0xFFF8;
            if (kind == (0xD1C0 | address << 9) || kind is 0x49C0 or 0x48C0)
            {
                other |= 1 << reg;
                continue;
            }

            var result = code[j + 1];
            if (kind != (0xD0C0 | address << 9) || (other & (1 << reg)) != 0 ||
                result.Opcode != (0x2008 | reg << 9 | address) || !SingleEntry(j + 1) ||
                !flow.TryGetFacts(result.Offset, out var facts) ||
                (facts.LiveAddressAfter & (1 << address)) != 0 ||
                (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow |
                    M68kConditionCodeSet.Extend)) != 0 ||
                _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, result.Offset + 2) ||
                RisksLoopPadding(result.Offset + 2, 2)) return false;

            _buffer.WriteWord(code[i].Offset, 0x48C0 | reg);
            for (int k = i; k < j; k++)
            {
                int word = code[k].Opcode;
                _buffer.WriteWord(code[k + 1].Offset, (word & 0xFFF8) is 0x49C0 or 0x48C0 ?
                    word : 0xD080 | reg << 9 | (word & 7));
            }
            MoveLabelsToOffset(result.Offset, result.Offset + 2, result.Offset + 2);
            _buffer.RemoveBytes(result.Offset, 2);
            return true;
        }
        return false;

        bool SingleEntry(int index) => code[index].Offset == code[index - 1].Offset + 2 &&
            code[index].Length == 2 && PlainOperand(code[index]) &&
            flow.PredecessorsOf(index) is [var prior] && prior == index - 1 &&
            HasOnlyLocalEntries(code[index], code, flow.PredecessorsOf(index));
    }

    // After MOVEA.L Dn,An a copy back to Dn can be redundant even
    // across a header store or a guard. A partial definition on either
    // side, an independent entry or a live NZVC invalidates the proof.
    private bool TryRemoveAddressCopyBack(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int address = code[i].Opcode >> 9 & 7, data = code[i].Opcode & 7;
        if (address == 7 || !PlainOperand(code[i])) return false;
        if (ClearsAddress(code[i + 1], address) && CanRewriteRegisterWindow(code, i, i + 1, flow) &&
            !RisksLoopPadding(code[i].Offset + 2, 2))
        {
            _buffer.RemoveBytes(code[i].Offset, 2);
            return true;
        }
        int restore = 0x2008 | data << 9 | address;
        for (int j = i + 1; j < code.Count && j <= i + 8; j++)
        {
            var op = code[j];
            if (op.Offset != code[j - 1].Offset + code[j - 1].Length || !op.IsDecoded ||
                op.Kind is not (M68kInstructionKind.Normal or M68kInstructionKind.ConditionalBranch) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j)) || HasInternalLabel(op)) return false;
            if (op.Opcode == restore && op.Length == 2)
            {
                if (j == i + 1 || code[j - 1].Length == 2 && code[j - 1].TargetOffset == op.Offset + 2 ||
                    (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    !PlainOperand(op) || RisksLoopPadding(op.Offset + 2, 2) ||
                    _assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 2)) return false;
                MoveLabelsToOffset(op.Offset, op.Offset + 2, op.Offset + 2);
                _buffer.RemoveBytes(op.Offset, 2);
                return true;
            }
            if ((facts.Effects.DefinesData & (1 << data)) != 0 ||
                (facts.Effects.DefinesAddress & (1 << address)) != 0) return false;
        }
        return false;
    }

    // Row setup, searches and guarded returns can separate a pointer load
    // from its MOVEA by several instructions. Wait until after loop selection
    // to handle these cases so the original register pattern stays visible.
    private bool TryFoldSeparatedAddressCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool allowPadding = false)
    {
        var copy = code[i];
        if ((copy.Opcode & 0xF1F8) != 0x2040 || (copy.Opcode >> 9 & 7) == 7 ||
            !PlainOperand(copy) ||
            !flow.TryGetFacts(copy.Offset, out var facts)) return false;
        int temp = copy.Opcode & 7;
        // For a partial overwrite, prove that all bits die. The direct
        // load planner below requires a second saving across alignment.
        if ((facts.LiveDataAfter & (1 << temp)) != 0 &&
            (code[i + 1].Offset != copy.Offset + 2 ||
             !BitsAreUnobserved(flow, code, i + 1, temp, uint.MaxValue, generatedOnly: false))) return false;
        return TryLoadAddressDirectly(code, i, flow, latch: -1, allowPadding: allowPadding);
    }

    private bool TryLoadAddressDirectly(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int latch, bool allowPadding = false)
    {
        var copy = code[i];
        int j = DirectAddressSource(code, i, flow, latch, out int load);
        bool paired = latch < 0 && RisksLoopPadding(copy.Offset + 2, 2);
        if (j < 0 && paired)
        {
            // The cursor itself can be the temporary for another short
            // absolute read. Folding that read removes the interference,
            // so both copies disappear without changing loop alignment.
            int setup = 0x307C | (copy.Opcode & 0x0E00);
            for (int p = i - 2; p > 0 && p >= i - 15; p--)
            {
                if (code[p].Opcode != setup || !CanFoldShortAddressLoad(code, p, flow)) continue;
                j = DirectAddressSource(code, i, flow, latch, out load, foldedBase: p);
                if (j < 0 || j >= p) return false;
                ApplyDirectAddressLoad(code[j], copy, load);
                ApplyShortAddressLoad(code[p], code[p + 1]);
                return true;
            }
        }
        if (j < 0) return false;
        int partner = -1;
        if (paired)
        {
            // A pointer read can itself be the matching two-byte
            // saving. Retarget its destination before folding the base.
            partner = j > 0 && code[j - 1].Length == 4 &&
                CanFoldShortAddressLoad(code, j - 1, flow)
                ? j - 1 : ShortAddressPartner(code, j + 1, i, flow);
            if (partner < 0)
            {
                // In a two-stream loop, removing two independent cursor
                // copies together preserves longword alignment. Prove
                // both retargetings on the original code before editing.
                for (int n = i - 1; n > j; n--)
                {
                    var second = code[n];
                    int addr = second.Opcode >> 9 & 7, data = second.Opcode & 7;
                    if ((second.Opcode & 0xF1F8) != 0x2040 || addr == 7 ||
                        addr == (copy.Opcode >> 9 & 7) || data == (copy.Opcode & 7) ||
                        !PlainOperand(second) || !flow.TryGetFacts(second.Offset, out var f) ||
                        (f.LiveDataAfter & (1 << data)) != 0) continue;
                    int source = DirectAddressSource(code, n, flow, -1, out int otherLoad);
                    if (source < 0) continue;
                    ApplyDirectAddressLoad(code[j], copy, load);
                    ApplyDirectAddressLoad(code[source], second, otherLoad);
                    return true;
                }
                // A lone copy can consume a word of padding already
                // required by the next aligned loop.
                if (!allowPadding || !ConsumesLoopPadding(code, i + 1, copy.Offset + 2, flow)) return false;
            }
        }
        ApplyDirectAddressLoad(code[j], copy, load);
        if (partner >= 0)
            ApplyShortAddressLoad(code[partner], partner + 1 == j
                ? code[j] with { Opcode = (ushort)load } : code[partner + 1]);
        return true;
    }

    private void ApplyDirectAddressLoad(M68kEmittedInstruction source, M68kEmittedInstruction copy, int load)
    {
        _buffer.WriteWord(source.Offset, load);
        MoveLabelsToOffset(copy.Offset, copy.Offset + 2, copy.Offset + 2);
        _buffer.RemoveBytes(copy.Offset, 2);
    }

    private int DirectAddressSource(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int latch, out int load, int foldedBase = -1)
    {
        load = 0;
        var copy = code[i];
        int cursor = copy.Opcode >> 9 & 7, temp = copy.Opcode & 7;
        int address = 1 << cursor, data = 1 << temp;
        for (int j = i - 1; j >= 0 && j >= i - 16; j--)
        {
            var op = code[j];
            if (!op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset ||
                flow.PredecessorsOf(j + 1) is not [var pred] || pred != j ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var step)) break;
            // An empty path may bypass the final transfer or deferred
            // sign extension. Both moved registers must be dead there.
            if (op.Kind == M68kInstructionKind.ConditionalBranch && (op.Opcode & 0xF000) == 0x6000 &&
                op.TargetOffset is int target && target > copy.Offset && TryGetBranch(op.Offset, out _) &&
                (latch < 0 || target == code[latch].Offset + code[latch].Length ||
                 latch + 2 < code.Count &&
                 ((code[latch + 1].Opcode & 0xF1F8) == 0x2008 || (code[latch + 1].Opcode & 0xFFF8) == 0x48C0) &&
                 target == code[latch + 2].Offset) &&
                flow.TryGetFacts(target, out var exit) &&
                ((exit.LiveAddressBefore & address) | (exit.LiveDataBefore & data)) == 0) continue;
            if (op.Kind != M68kInstructionKind.Normal || step.Effects.IsBarrier ||
                (step.Effects.DefinesAddress & address) != 0) break;
            if (foldedBase >= 0 && j == foldedBase + 1)
            {
                // The absolute read retains its destination and flags.
                // Its base initialization and use are the only removals.
                if (((step.Effects.UsesData | step.Effects.DefinesData) & data) != 0) break;
                j--;
                continue;
            }
            bool zero = latch < 0 && op.Opcode == (0x7000 | temp << 9);
            if (zero || (op.Opcode & 0xFFC0) == (0x2000 | temp << 9))
            {
                if ((step.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    !CanReassignLoad(code, j, i, flow, latch) ||
                    HasNamedEntry(op.Offset, copy.Offset + 2) ||
                    latch < 0 && _assembler.HasRequestedAlignmentInRange(op.Offset + 1, copy.Offset + 2) ||
                    _assembler.HasReturnAddressInRange(op.Offset + 1, copy.Offset + 2)) break;
                load = zero ? 0x91C8 | cursor << 9 | cursor : 0x2040 | cursor << 9 | (op.Opcode & 63);
                return j;
            }
            if ((step.Effects.UsesAddress & address) != 0 ||
                ((step.Effects.UsesData | step.Effects.DefinesData) & data) != 0) break;
        }
        return -1;
    }

    // The branch set captured at pass entry can include edges that
    // stream selection has since deleted. Recheck the current predecessors
    // and fixups for the short, straight-line span already verified above.
    private bool CanReassignLoad(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int last, M68kInstructionDataflow flow, int latch)
    {
        int start = code[first].Offset, end = code[last].Offset + code[last].Length;
        if (CanFoldAcrossUnreferencedIlLabels(start, end, allowUnreferencedMarkers: true)) return true;
        // A single word saved before an aligned 020 loop may merely
        // create a NOP. Leave these to the paired rewrite after selection.
        if (latch >= 0 && RisksLoopPadding(end, 2)) return false;
        var entries = _addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer);
        if (entries.BlocksReplacement(start, end)) return false;
        for (int n = first + 1; n <= last; n++)
        {
            var incoming = flow.PredecessorsOf(n);
            if (incoming is not [var prior] || prior != n - 1 ||
                !HasOnlyLocalEntries(code[n], code, incoming)) return false;
        }
        return true;
    }

    private bool HasNamedEntry(int start, int end, string? allowed = null, bool allowGeneratedMarkers = false)
    {
        IEnumerable<string> names = _assembler.AnalysisLabelNames ?? (IEnumerable<string>)_buffer.Labels.Keys;
        foreach (var name in names)
            if (name != allowed && _buffer.Labels.TryGetValue(name, out int offset) && offset > start && offset < end &&
                !(allowGeneratedMarkers && name.StartsWith("generated:", StringComparison.Ordinal)) &&
                !(name.StartsWith("method:", StringComparison.Ordinal) &&
                  (name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal))))
                return true;
        return false;
    }

    private bool TryFoldSignedAddressOperand(IReadOnlyList<M68kEmittedInstruction> code,
        int index, M68kInstructionDataflow dataflow, bool afterLoops = false)
    {
        // Address operations sign-extend a word source to 32 bits.
        // Only CMPA writes the same NZVC as its long comparison.
        int temp = code[index].Opcode & 7;
        int at = index + 1;
        // A min/max difference loads the other word into An between
        // EXT.L and SUBA. This register-only MOVEA leaves CCR alone.
        int gap = code[at].Opcode;
        if (afterLoops && at + 1 < code.Count && (gap & 0xF1F8) is 0x3040 or 0x2040 &&
            (gap & 7) != temp && (gap >> 9 & 7) != 7) at++;
        var use = code[at];
        int operation = (use.Opcode & 0xF1F8) switch
        {
            0x2040 => 0x3040,
            0xD1C0 => 0xD0C0,
            0x91C0 => 0x90C0,
            0xB1C0 when afterLoops => 0xB0C0,
            _ => 0
        };
        int destination = use.Opcode >> 9 & 7;
        if (operation == 0 || (use.Opcode & 7) != temp || destination == 7 ||
            !dataflow.TryGetFacts(use.Offset, out var facts) ||
            operation != 0xB0C0 && (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !CanFoldRegisterTransfer(code, index, at)) return false;

        // A later multiply or second word consumer still needs the sample
        // in Dn. Keep the load, but let ADDA.W/SUBA.W do the extension.
        bool keepSample = (facts.LiveDataAfter & (1 << temp)) != 0;
        if (keepSample && (!afterLoops || at + 1 >= code.Count || code[at + 1].Offset != use.Offset + 2 ||
            !BitsAreUnobserved(dataflow, code, at + 1, temp, 0xFFFF0000, generatedOnly: false)))
            return false;
        int source = temp, start = code[index].Offset;
        if (at != index + 1)
        {
            if (_assembler.HasRequestedAlignmentInRange(start + 1, use.Offset + 2) ||
                RisksLoopPadding(use.Offset + 2, 2)) return false;
            _buffer.WriteWord(use.Offset, operation | destination << 9 | temp);
            MoveLabelsToOffset(start, start + 2, start + 2);
            _buffer.RemoveBytes(start, 2);
            return true;
        }
        if (!keepSample && index > 0)
        {
            // Also consume a preceding MOVE.W when its single memory access
            // can be retained, including the original word postincrement.
            var load = code[index - 1];
            int mode = load.Opcode >> 3 & 7, reg = load.Opcode & 7;
            if ((load.Opcode & 0xFFC0) == (0x3000 | temp << 9) &&
                (mode == 0 || reg != 7 && (mode is 2 or 5 || mode == 3 && reg != destination)) &&
                load.Length == (mode == 5 ? 4 : 2) &&
                CanFoldRegisterTransfer(code, index - 1, index + 1))
            {
                start = load.Offset;
                source = load.Opcode & 0x3F;
            }
        }
        // The displacement, if any, is already in its final location.
        int keep = start + ((source >> 3) == 5 ? 4 : 2);
        if (_assembler.HasRequestedAlignmentInRange(start + 1, use.Offset + 2) ||
            RisksLoopPadding(use.Offset + 2, use.Offset + 2 - keep)) return false;
        _buffer.WriteWord(start, operation | destination << 9 | source);
        MoveLabelsToOffset(keep, use.Offset + 2, start);
        _buffer.RemoveBytes(keep, use.Offset + 2 - keep);
        return true;
    }

    private bool CanFoldRegisterTransfer(IReadOnlyList<M68kEmittedInstruction> code, int first, int last, int lastLength = 2)
    {
        int start = code[first].Offset, end = code[last].Offset + lastLength;
        for (int i = first; i <= last; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal ||
                op.Offset + op.Length != (i == last ? end : code[i + 1].Offset) ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        return !_assembler.HasReturnAddressInRange(start + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(start, end);
    }
}
