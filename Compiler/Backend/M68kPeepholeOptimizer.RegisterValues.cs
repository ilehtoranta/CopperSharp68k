/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Only the local ROM call annotations name the exact scratch registers.
    // Indirect calls and tail transfers retain their normal barriers.
    private bool TryGetLocalRomCallEffects(M68kEmittedInstruction op, out M68kInstructionEffects call)
    {
        call = default;
        return op.IsDecoded && op.Kind == M68kInstructionKind.Call &&
            !op.IsNonReturning && !op.ExternalTarget && !HasInternalLabel(op) &&
            _assembler.TryGetInstructionEffects(op.Offset, out call) &&
            call.LocalRomCallEffects && !call.IsRegisterTailCall;
    }

    // Compare against a literal zero sets the same NZVC as testing the
    // whole address. An immediate CMPA.W also compares all 32 bits.
    private bool TryTestAddressForZero(M68kInstructionDataflow flow)
    {
        foreach (var op in ExecutableCandidates(flow))
        {
            int word = op.Opcode, reg = word >> 9 & 7;
            if (!((word & 0xF1FF) == 0xB0FC && op.Length == 4 && op.ExtensionWord == 0 ||
                  (word & 0xF1FF) == 0xB1FC && op.Length == 6 && op.ExtensionLong == 0) ||
                !PlainOperand(op) || RisksLoopPadding(op.Offset + op.Length, op.Length - 2)) continue;
            int test = 0x4A88 | reg; // TST.L An
            if (_cpu == M68kCpuTarget.M68000)
            {
                if (!flow.TryGetFacts(op.Offset, out var facts) || (facts.LiveDataAfter & 3) == 3) continue;
                test = 0x2008 | reg | (facts.LiveDataAfter & 1) << 9; // MOVE.L An,D0 or D1
            }
            _buffer.WriteWord(op.Offset, test);
            _buffer.RemoveBytes(op.Offset + 2, op.Length - 2);
            return true;
        }
        return false;
    }

    // On the 68000, register addition costs less than a one-bit left
    // shift of the same size. ASL and ADD agree on all five flags for
    // this count. LSL clears V, so a live overflow flag blocks it.
    private bool TryDoubleInsteadOfShift(M68kInstructionDataflow flow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        foreach (var op in ExecutableCandidates(flow))
        {
            int word = op.Opcode, reg = word & 7;
            if ((word & 0xFF30) != 0xE300 || (word & 0xC0) == 0xC0 ||
                !PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) ||
                (word & 8) != 0 && (facts.LiveConditionsAfter & M68kConditionCodeSet.Overflow) != 0) continue;
            _buffer.WriteWord(op.Offset, 0xD000 | reg << 9 | (word & 0xC0) | reg);
            return true;
        }
        return false;
    }

    // The fallthrough of an unsigned guard can prove that a
    // zero-extension is the original value. Forward it to the result
    // copy when the temporary is dead on both outgoing paths.
    private bool TryForwardRangeCheckedValue(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int temp = code[i].Opcode >> 9 & 7, read = code[i + 1].Opcode;
        int input = read & 7, width = DataMoveWidth(read);
        if (input == temp || width is not (1 or 2) || (read & 0x0FF8) != temp << 9) return false;

        var compare = code[i + 2];
        var guard = code[i + 3];
        var copy = code[i + 4];
        bool wide = compare.Opcode == (0x0C80 | input);
        if (!wide && compare.Opcode != (0x0C40 | input) ||
            guard.Kind != M68kInstructionKind.ConditionalBranch ||
            (guard.Opcode & 0xFF00) is not (0x6400 or 0x6200) ||
            guard.TargetOffset is not int exit || !TryGetBranch(guard.Offset, out _) ||
            (copy.Opcode & 0xF1FF) != (0x2000 | temp) || (copy.Opcode >> 9 & 7) == temp) return false;

        // BCC leaves x < limit. BHI leaves x <= limit.
        uint limit = wide ? compare.ExtensionLong : compare.ExtensionWord;
        uint max = width == 1 ? 255u : 65535u;
        if (limit > max + ((guard.Opcode & 0xFF00) == 0x6400 ? 1u : 0u) ||
            !flow.TryGetFacts(exit, out var other) || !flow.TryGetFacts(copy.Offset, out var result) ||
            ((other.LiveDataBefore | result.LiveDataAfter) & (1 << temp)) != 0 ||
            !CanRewriteRegisterWindow(code, i, i + 2, flow) || !guard.IsDecoded ||
            _assembler.TryGetInstructionEffects(guard.Offset, out _) || HasInternalLabel(guard) ||
            !PlainOperand(copy)) return false;
        for (int j = i + 3; j <= i + 4; j++)
            if (code[j].Offset != code[j - 1].Offset + code[j - 1].Length ||
                flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(code[j], code, flow.PredecessorsOf(j))) return false;

        // A word comparison proves nothing about bits 16..31. They
        // can still be forwarded into an isolated byte or word store
        // when neither the result flags nor a wider use can see them.
        if (!wide && (flow.GetDataValueBefore(compare.Offset, input).KnownZeroMask & 0xFFFF0000u) != 0xFFFF0000u &&
            ((result.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
             !OnlyNarrowStoreFollows(code, i + 4, flow, copy.Opcode >> 9 & 7, width))) return false;

        _buffer.WriteWord(copy.Offset, (copy.Opcode & ~7) | input);
        MoveLabelsToOffset(code[i].Offset, compare.Offset, compare.Offset);
        _buffer.RemoveBytes(code[i].Offset, 4);
        return true;
    }

    // Zero after masking the high bits of a byte, word or long is an
    // unsigned range test. CMP keeps the original value intact. Both
    // the masked result and the old flags must die at the branch.
    private bool TryFoldHighMaskGuard(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x203C || code[i].Length != 6)
            return false;
        int temp = code[i].Opcode >> 9 & 7, input = code[i + 1].Opcode & 7;
        var branch = code[i + 2];
        if (input == temp || code[i + 1].Opcode != (0xC080 | temp << 9 | input) ||
            branch.Offset != code[i].Offset + 8 || branch.Kind != M68kInstructionKind.ConditionalBranch ||
            (branch.Opcode & 0xFE00) != 0x6600 || !TryGetBranch(branch.Offset, out _) ||
            !flow.TryGetFacts(branch.Offset, out var facts) || (facts.LiveDataAfter & (1 << temp)) != 0 ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;

        uint mask = code[i].ExtensionLong;
        int size = mask <= 0xFF ? 0 : mask <= 0xFFFF ? 1 : 2;
        uint full = size switch { 0 => 0xFFu, 1 => 0xFFFFu, _ => uint.MaxValue };
        uint limit = full - mask + 1;
        if (mask == 0 || !System.Numerics.BitOperations.IsPow2(limit) ||
            !CanRewriteRegisterWindow(code, i, i + 1, flow) || !branch.IsDecoded ||
            _assembler.TryGetInstructionEffects(branch.Offset, out _) || HasInternalLabel(branch) ||
            flow.PredecessorsOf(i + 2) is not [var prior] || prior != i + 1 ||
            !HasOnlyLocalEntries(branch, code, flow.PredecessorsOf(i + 2))) return false;

        int at = code[i].Offset, length = size == 2 ? 6 : 4;
        if (RisksLoopPadding(branch.Offset, 8 - length)) return false;
        _buffer.WriteWord(at, 0x0C00 | size << 6 | input);
        if (length == 6) _buffer.WriteWord(at + 2, (int)(limit >> 16));
        _buffer.WriteWord(at + length - 2, (int)(limit & 0xFFFF));
        _buffer.WriteWord(branch.Offset, branch.Opcode - 0x0200); // BEQ/BNE -> BCS/BCC
        MoveLabelsToOffset(at + length, branch.Offset, branch.Offset);
        _buffer.RemoveBytes(at + length, 8 - length);
        return true;
    }

    // A word widened through MOVEQ can be truncated again before its
    // first use. Read just the low byte, and materialize the mask
    // register's final low word directly with its upper half clear.
    private bool TryFoldByteExtraction(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int dest = code[i].Opcode >> 9 & 7;
        var copy = code[i + 1];
        if ((copy.Opcode & 0xFFF8) != (0x3000 | dest << 9) || copy.Length != 2) return false;
        var literal = code[i + 2];
        int mask = literal.Opcode >> 9 & 7, j = i + 3;
        if (mask == dest) return false;
        if ((literal.Opcode & 0xF1FF) == 0x7000 && code[j].Opcode == (0x4600 | mask))
            j++; // MOVEQ #0 / NOT.B
        else if ((literal.Opcode & 0xF1FF) != 0x203C || literal.Length != 6 || literal.ExtensionLong != 255)
            return false;
        if (j + 1 >= code.Count) return false;

        var low = code[j];
        var next = code[j + 1];
        if (low.Opcode != (0xC040 | dest << 9 | mask) &&
            low.Opcode != (0xC080 | dest << 9 | mask) &&
            (low.Opcode != (0x0240 | dest) || low.Length != 4 || low.ExtensionWord != 255) ||
            next.Opcode != (0x303C | mask << 9) || next.Length != 4 ||
            !CanRewriteRegisterWindow(code, i, j + 1, flow) || !flow.TryGetFacts(next.Offset, out var facts))
            return false;
        int at = code[i].Offset, end = next.Offset + 4;
        // The long AND sequence saves six bytes. A possible two-byte
        // alignment pad still leaves a shorter loop body.
        if (end - at < 16 && RisksLoopPadding(end, end - at - 10)) return false;
        _buffer.WriteWord(copy.Offset, copy.Opcode - 0x2000);
        // MOVE.W sets N from bit 15. Keep that width when N is observed.
        if ((next.ExtensionWord & 0x8000) != 0 && (facts.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0)
        {
            _buffer.WriteWord(at + 4, 0x7000 | mask << 9);
            _buffer.WriteWord(at + 6, next.Opcode);
        }
        else
        {
            _buffer.WriteWord(at + 4, 0x203C | mask << 9);
            _buffer.WriteWord(at + 6, 0);
        }
        _buffer.WriteWord(at + 8, next.ExtensionWord);
        MoveLabelsToOffset(at + 5, end, end);
        _buffer.RemoveBytes(at + 10, end - at - 10);
        return true;
    }

    // A scratch MOVEQ can force the dividend or another live operand
    // out of its data register. Fold the low mask into ORI/EORI.W (or
    // the inverted mask into ANDI.W) when a full MOVE restores N and Z.
    private bool TryFoldSavedMaskOperand(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int quick = code[i].Opcode;
        if ((quick & 0xF100) != 0x7000 || i == 0 || i + 2 >= code.Count) return false;
        int data = quick >> 9 & 7, mask = (sbyte)quick;
        var back = code[i + 2];
        if ((back.Opcode & 0xFFF0) != (0x2000 | data << 9) ||
            !TryGetImmediateDataOperation(code[i + 1].Opcode, data, out ushort op, out int width) ||
            width != 4 || (op & 0xFFF8) is not (0x0080 or 0x0280 or 0x0A80) ||
            (mask < 0) != ((op & 0xFFF8) == 0x0280)) return false;
        int saved = back.Opcode & 15, bit = 1 << (saved & 7);
        bool address = saved >= 8;
        if (saved == 15 || saved == data || saved == (op & 7) ||
            !flow.TryGetFacts(back.Offset, out var output) ||
            ((address ? output.LiveAddressAfter : output.LiveDataAfter) & bit) != 0) return false;
        int setup = (address ? 0x2040 : 0x2000) | (saved & 7) << 9 | data;
        int start = i - 1;
        for (; start >= 0 && start + 20 >= i; start--)
        {
            var prior = code[start];
            if (!flow.TryGetFacts(prior.Offset, out var f) || f.Effects.IsBarrier) return false;
            if (prior.Opcode == setup)
            {
                if ((f.LiveConditionsAfter & f.Effects.WritesConditions) != 0) return false;
                break;
            }
            if ((f.Effects.DefinesData & (1 << data)) != 0 ||
                ((address ? f.Effects.DefinesAddress : f.Effects.DefinesData) & bit) != 0 ||
                ((address ? f.Effects.UsesAddress : f.Effects.UsesData) & bit) != 0 &&
                    (prior.Opcode & 0xF1FF) != (0x2000 | saved)) return false;
        }
        bool flags = (output.LiveConditionsAfter & output.Effects.WritesConditions) != 0;
        if (start < 0 || start + 20 < i || !CanRewriteRegisterWindow(code, start, i + 2, flow) ||
            RisksLoopPadding(back.Offset + 2, flags ? 2 : 4)) return false;

        for (int j = start + 1; j < i; j++)
            if ((code[j].Opcode & 0xF1FF) == (0x2000 | saved))
                _buffer.WriteWord(code[j].Offset, (code[j].Opcode & 0xFFF0) | data);
        MoveLabelsToOffset(code[i + 1].Offset, back.Offset, code[i].Offset);
        _buffer.WriteWord(code[i].Offset, (op & 0xFF3F) | 0x40);
        _buffer.WriteWord(code[i + 1].Offset, (ushort)mask);
        if (flags) _buffer.WriteWord(back.Offset, 0x4A80 | data);
        else
        {
            MoveLabelsToOffset(back.Offset, back.Offset + 2, back.Offset + 2);
            _buffer.RemoveBytes(back.Offset, 2);
        }
        int first = code[start].Offset;
        MoveLabelsToOffset(first, first + 2, first + 2);
        _buffer.RemoveBytes(first, 2);
        return true;
    }

    // Allocation may park an integer in An while independent copies
    // are updated. Feed each full-width read from the original Dn if it
    // still holds that value throughout the straight-line region.
    private bool TryBypassAddressTemporary(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var setup = code[i];
        if ((setup.Opcode & 0xF1F8) != 0x2040 || !PlainOperand(setup)) return false;
        int temp = setup.Opcode >> 9 & 7, source = setup.Opcode & 7;
        if (temp == 7) return false;
        int copies = 0, drop = 0;
        for (int j = i + 1; j < code.Count && j <= i + 20; j++)
        {
            var op = code[j];
            if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts)) break;
            var effects = facts.Effects;
            if (effects.IsBarrier || (effects.DefinesAddress & (1 << temp)) != 0) break;
            if ((op.Opcode & 0xF1FF) == (0x2008 | temp))
            {
                copies++;
                if ((op.Opcode >> 9 & 7) == source &&
                    (facts.LiveConditionsAfter & effects.WritesConditions) == 0) drop |= 1 << (j - i);
            }
            else if ((effects.UsesAddress & (1 << temp)) != 0 || (effects.DefinesData & (1 << source)) != 0)
                break;
            if ((facts.LiveAddressAfter & (1 << temp)) != 0) continue;
            if (copies < 2 || !CanRewriteRegisterWindow(code, i, j, flow) ||
                RisksLoopPadding(op.Offset + op.Length, 2 + 2 * System.Numerics.BitOperations.PopCount((uint)drop)))
                break;
            for (int n = j; n > i; n--)
            {
                var move = code[n];
                if ((move.Opcode & 0xF1FF) != (0x2008 | temp)) continue;
                if ((drop & (1 << (n - i))) == 0)
                    _buffer.WriteWord(move.Offset, (move.Opcode & 0xFFF0) | source);
                else
                {
                    MoveLabelsToOffset(move.Offset, move.Offset + 2, move.Offset + 2);
                    _buffer.RemoveBytes(move.Offset, 2);
                }
            }
            MoveLabelsToOffset(setup.Offset, setup.Offset + 2, setup.Offset + 2);
            _buffer.RemoveBytes(setup.Offset, 2);
            return true;
        }
        return false;
    }

    // A word product sometimes arrives with a cast back to the same
    // unsigned range. Prove an upper bound on every incoming path. MULU
    // and the redundant long AND both set N/Z, clear C/V and retain X.
    private bool TryFoldSmallUnsignedResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        var next = code[i + 1];
        int dest = op.Opcode >> 9 & 7;
        if ((op.Opcode & 0xF1F8) == 0xC0C0 && next.Opcode == (0x0280 | dest) &&
            next.ExtensionLong is 0xFFFF or 0xFF && next.Length == 6 &&
            !RisksLoopPadding(next.Offset + 6, 6) && CanRewriteRegisterWindow(code, i, i + 1, flow) &&
            TryUnsignedBound(code, i, flow, dest, true, out uint left) &&
            TryUnsignedBound(code, i, flow, op.Opcode & 7, true, out uint right) &&
            left * right <= next.ExtensionLong)
        {
            MoveLabelsToOffset(next.Offset, next.Offset + 6, next.Offset + 6);
            _buffer.RemoveBytes(next.Offset, 6);
            return true;
        }
        // Zero extension is a copy if the source is already narrow.
        // The narrow sign flag may remain visible after MOVE.B/W.
        int source = next.Opcode & 7;
        if ((op.Opcode & 0xF1FF) != 0x7000 || source == dest || next.Length != 2 ||
            (next.Opcode & 0xFFF8) != (0x3000 | dest << 9) &&
            (next.Opcode & 0xFFF8) != (0x1000 | dest << 9) ||
            RisksLoopPadding(next.Offset + 2, 2) || !CanRewriteRegisterWindow(code, i, i + 1, flow) ||
            !flow.TryGetFacts(next.Offset, out var after) ||
            !TryUnsignedBound(code, i, flow, source, false, out uint limit)) return false;
        uint max = next.Opcode >> 12 == 3 ? 0xFFFFu : 0xFFu;
        if ((after.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0) max >>= 1;
        // Keep a known zero visible to neutral operand elimination.
        if (limit == 0 || limit > max) return false;
        _buffer.WriteWord(op.Offset, 0x2000 | dest << 9 | source);
        MoveLabelsToOffset(next.Offset, next.Offset + 2, next.Offset + 2);
        _buffer.RemoveBytes(next.Offset, 2);
        return true;
    }

    private bool TryUnsignedBound(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int register, bool word, out uint maximum)
    {
        maximum = 0;
        var seen = new HashSet<(int, int)>();
        var pending = new Stack<(int, int)>();
        bool found = false;
        pending.Push((i, register));
        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item)) continue;
            var (n, reg) = item;
            var incoming = flow.PredecessorsOf(n);
            if (n == 0 || seen.Count > 64 || incoming.Count == 0 || incoming.Any(p => p >= code.Count) ||
                !HasOnlyLocalEntries(code[n], code, incoming)) return false;
            foreach (int p in incoming)
            {
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    op.Offset + op.Length != code[n].Offset && op.TargetOffset != code[n].Offset ||
                    !flow.TryGetFacts(op.Offset, out var before) || before.Effects.IsBarrier) return false;
                if ((before.Effects.DefinesData & (1 << reg)) == 0)
                {
                    if (op.Kind != M68kInstructionKind.Normal && !TryGetBranch(op.Offset, out _)) return false;
                    pending.Push((p, reg));
                    continue;
                }
                if (!PlainOperand(op)) return false;
                int value = op.Opcode;
                // The constant materializer can convert ANDI into a
                // register AND. Follow the source before that operation.
                if ((value & 0xFFF8) == (0xC080 | reg << 9) ||
                    word && (value & 0xFFF8) == (0xC040 | reg << 9))
                {
                    pending.Push((p, value & 7));
                    continue;
                }
                uint bound;
                if ((value & 0xFF00) == (0x7000 | reg << 9)) bound = unchecked((uint)(sbyte)value);
                else if (value == (0x203C | reg << 9) || value == (0x0280 | reg)) bound = op.ExtensionLong;
                else if (word && (value == (0x303C | reg << 9) || value == (0x0240 | reg))) bound = op.ExtensionWord;
                else return false;
                maximum = Math.Max(maximum, word ? bound & 0xFFFF : bound);
                found = true;
            }
        }
        return found;
    }

    private bool CanRewriteRegisterWindow(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int last, M68kInstructionDataflow flow)
    {
        if (!PlainOperand(code[first]) || _assembler.HasRequestedAlignmentInRange(code[first].Offset + 1,
            code[last].Offset + code[last].Length)) return false;
        for (int j = first + 1; j <= last; j++)
        {
            var op = code[j];
            if (op.Offset != code[j - 1].Offset + code[j - 1].Length || !PlainOperand(op) ||
                flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j))) return false;
        }
        return true;
    }

    // ADD followed by SUBX of the same register extends its sign.
    // A known zero needs neither operation. Check the flags after
    // SUBX as well, since the instruction carries Z through the pair.
    private bool TryDropZeroSignFill(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        var add = code[i];
        var sub = code[i + 1];
        int reg = add.Opcode & 7;
        if (add.Opcode != (0xD080 | reg << 9 | reg) || sub.Opcode != (0x9180 | reg << 9 | reg) ||
            flow.GetDataValueBefore(add.Offset, reg).KnownZeroMask != uint.MaxValue ||
            !CanRewriteRegisterWindow(code, i, i + 1, flow) || !flow.TryGetFacts(sub.Offset, out var facts) ||
            facts.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !CanDiscardFlags(code, i + 2, sub.Offset + sub.Length, flow)) return false;
        return ReplaceRegisterSequence(add.Offset, sub.Offset + sub.Length, [], null);
    }

    // A logical or arithmetic shift of zero, or a doubling of zero,
    // changes only the flags. Carry and X must both be dead. Exclude
    // rotations through X and all memory operations.
    private bool TryDropZeroShift(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        int bits = op.Opcode, reg = bits & 7;
        if (op.Length != 2 || (bits & 0xC0) == 0xC0 ||
            (bits & 0xF010) != 0xE000 && ((bits & 0xF138) != 0xD000 || (bits >> 9 & 7) != reg))
            return false;
        uint mask = (bits & 0xC0) switch { 0 => 0xFFu, 0x40 => 0xFFFFu, _ => uint.MaxValue };
        int end = op.Offset + 2;
        if ((flow.GetDataValueBefore(op.Offset, reg).KnownZeroMask & mask) != mask ||
            !flow.TryGetFacts(op.Offset, out var facts) || facts.LiveConditionsAfter != M68kConditionCodeSet.None ||
            !PlainOperand(op) || RisksLoopPadding(end, 2) || !CanDiscardFlags(code, i + 1, end, flow) ||
            _assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, end)) return false;
        _buffer.RemoveBytes(op.Offset, 2);
        return true;
    }

    // Wrapping absolute value can lower to -(x + k) + k so even the
    // minimum signed value is representable during the negation.
    // A single NEG has identical result bits and sets the same N and Z.
    private bool TryCancelNegationBias(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int quick = code[i].Opcode;
        if ((quick & 0xF038) != 0x5000 || (quick & 0xC0) == 0xC0 || i + 2 >= code.Count ||
            code[i + 1].Opcode != (0x4400 | (quick & 0xC7)) || code[i + 2].Opcode != quick)
            return false;
        int at = code[i].Offset;
        if (!CanRewriteRegisterWindow(code, i, i + 2, flow) || !flow.TryGetFacts(at + 4, out var facts) ||
            (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow |
                M68kConditionCodeSet.Extend)) != 0) return false;

        _buffer.WriteWord(at, code[i + 1].Opcode);
        MoveLabelsToOffset(at + 2, at + 6, at + 6);
        _buffer.RemoveBytes(at + 2, 4);
        return true;
    }

    private static int DataMoveWidth(int opcode) => (opcode & 0xF1C0) switch
    {
        0x1000 => 1, 0x3000 => 2, 0x2000 => 4, _ => 0
    };

    // The usual register liveness treats a partial MOVE as a use of the
    // old destination. Follow only the bytes the candidate actually writes.
    private bool TryRemoveOverwrittenPart(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        int word = op.Opcode, reg = word >> 9 & 7, width = DataMoveWidth(word);
        if (width is 1 or 2)
        {
            if ((word & 0x38) != 0 && (word & 63) != 0x3C) return false;
        }
        else
        {
            int size = word >> 6 & 3;
            if (size > 1) return false;
            width = 1 << size;
            if ((word & 0xFF38) is 0x0000 or 0x0200 or 0x0400 or 0x0600 or 0x0A00 or 0x4200 ||
                (word & 0xF138) == 0xB100 || (word & 0xF038) == 0x5000) reg = word & 7;
            else if ((word & 0xF138) is not (0xD000 or 0x9000 or 0x8000 or 0xC000)) return false;
        }
        int end = op.Offset + op.Length, bit = 1 << reg;
        if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) ||
            !facts.Effects.CanRemoveWhenOutputsDead || (facts.Effects.DefinesData & bit) == 0 ||
            (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0 ||
            RisksLoopPadding(end, op.Length) || !CanFoldAcrossUnreferencedIlLabels(op.Offset, end) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, end)) return false;

        int budget = 24;
        if (code[i + 1].Offset != end || !Overwritten(i + 1, WidthMask(width))) return false;
        MoveLabelsToOffset(op.Offset, end, end);
        _buffer.RemoveBytes(op.Offset, op.Length);
        return true;

        bool Overwritten(int at, uint remaining)
        {
            if (--budget < 0 || at >= code.Count) return false;
            var next = code[at];
            if (!next.IsDecoded || HasInternalLabel(next) || HasAddressFixup(next) ||
                _assembler.TryGetInstructionEffects(next.Offset, out _) ||
                !flow.TryGetFacts(next.Offset, out var f) || f.Effects.IsBarrier) return false;
            int w = next.Opcode;
            if (next.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
            {
                if ((w & 0xF000) != 0x6000 || !TryGetBranch(next.Offset, out _) ||
                    next.TargetOffset is not int target || target <= next.Offset ||
                    !TryGetInstructionIndex(code, target, out int other) || !Overwritten(other, remaining))
                    return false;
                if (next.Kind == M68kInstructionKind.UnconditionalBranch) return true;
            }
            else if (next.Kind != M68kInstructionKind.Normal) return false;
            else if (DataMoveWidth(w) is > 0 && (w >> 9 & 7) == reg &&
                ((w & 0x38) == 0 || (w & 63) == 0x3C))
            {
                uint written = WidthMask(DataMoveWidth(w));
                if ((w & 63) == reg && (remaining & written) != 0) return false;
                remaining &= ~written;
                if (remaining == 0) return true;
            }
            else if ((w & 0xFF3F) == (0x4200 | reg) && (w & 0xC0) != 0xC0)
            {
                remaining &= ~WidthMask(1 << (w >> 6 & 3));
                if (remaining == 0) return true;
            }
            else if ((f.Effects.UsesData & bit) != 0) return false;
            else if ((f.Effects.DefinesData & bit) != 0)
                return (w & 0xF100) == 0x7000 || DataMoveWidth(w) == 4;
            return at + 1 < code.Count && code[at + 1].Offset == next.Offset + next.Length &&
                Overwritten(at + 1, remaining);
        }
    }

    // Both register files hold exact longword copies. Keep A7 out of the
    // equivalence set because implicit stack updates can change its value.
    private static bool TryLongRegisterCopy(M68kEmittedInstruction op, out int input, out int dest)
    {
        input = op.Opcode & 15;
        dest = (op.Opcode >> 9 & 7) | (op.Opcode >> 3 & 8);
        return op.Length == 2 && (op.Opcode & 0xF1B0) == 0x2000 && input != 15 && dest != 15;
    }

    // Intersect physical registers carrying the requested value on every
    // incoming path. A bound on edges keeps the search local even at joins.
    private int KnownDataRegisters(IReadOnlyList<M68kEmittedInstruction> code, int index,
        M68kInstructionDataflow flow, int width, uint? constant, int source = -1)
    {
        // For a register query the source always equals itself, even at
        // an unknown entry. No other equivalence crosses that boundary.
        int seed = source < 0 ? 0 : 1 << source;
        // Literal queries feed instructions that require Dn operands. Only
        // a full-width copy query may return mixed Dn/An equivalences.
        bool bothFiles = source >= 0 && width == 4 &&
            _assembler.GeneratedCodeSizeOptions?.OptimizeRomRegisterTransfers == true;
        uint mask = WidthMask(width);
        int budget = 24;
        return Before(index);

        int Before(int at)
        {
            if (at == 0 || budget <= 0) return seed;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return seed;
            int common = bothFiles ? 0x7fff : 255;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return seed;
                var op = code[p];
                // A direct register-ABI call clobbers only the declared
                // scratch registers. Equality between preserved registers
                // is still true after it, including on a conditional path.
                if (TryGetLocalRomCallEffects(op, out var call))
                {
                    int killed = call.DefinesData | (call.DefinesAddress << 8);
                    if ((killed & seed) != 0) return seed;
                    common &= Before(p) & ~killed;
                    if (common == seed) break;
                    continue;
                }
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return seed;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                {
                    if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return seed;
                }
                else if (op.Kind != M68kInstructionKind.Normal) return seed;

                // A wider transfer proves equality of all narrower parts.
                // A byte transfer alone cannot establish word equality.
                int moved = DataMoveWidth(op.Opcode);
                bool copy = moved >= width && (op.Opcode & 0x38) == 0;
                int input = 1 << (op.Opcode & 7), dest = 1 << (op.Opcode >> 9 & 7);
                int writes = facts.Effects.DefinesData;
                if (bothFiles)
                {
                    writes |= facts.Effects.DefinesAddress << 8;
                    copy = TryLongRegisterCopy(op, out int from, out int to);
                    input = 1 << from;
                    dest = 1 << to;
                }
                if ((writes & seed) != 0)
                {
                    // A partial write also invalidates every old alias.
                    common &= copy ? seed | input : seed;
                }
                else if (constant is uint value &&
                    ((moved >= width && (op.Opcode & 63) == 0x3C && op.Length == (moved == 4 ? 6 : 4) &&
                      ((moved == 4 ? op.ExtensionLong : op.ExtensionWord) & mask) == (value & mask)) ||
                     ((op.Opcode & 0xF100) == 0x7000 &&
                      (unchecked((uint)(sbyte)op.Opcode) & mask) == (value & mask))))
                {
                    // Stop at a proof so a long unrelated prefix does not
                    // exhaust the search budget for the other incoming edge.
                    common &= dest;
                }
                else if (copy && input == seed)
                {
                    common &= seed | dest;
                }
                else
                {
                    int before = Before(p);
                    int after = before & ~writes;
                    if (copy && (before & input) != 0) after |= dest;
                    common &= after;
                }
                if (common == seed) break;
            }
            return common;
        }
    }

    // Prefer a single register operation. A copy plus a transform is
    // worthwhile only on targets where it beats or ties a long immediate.
    private bool TryDeriveRegisterConstant(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        if (i == 0 || (op.Opcode & 0xF1FF) != 0x203C || op.Length != 6 || !PlainOperand(op) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + 6) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, op.Offset + 6) ||
            !flow.TryGetFacts(op.Offset, out var facts)) return false;
        uint value = op.ExtensionLong;
        if (unchecked((int)value) is >= -128 and <= 127) return false;
        int dest = op.Opcode >> 9 & 7;
        int exact = KnownDataRegisters(code, i, flow, 4, value);
        if (exact != 0)
        {
            int source = System.Numerics.BitOperations.TrailingZeroCount((uint)exact);
            _buffer.WriteWord(op.Offset, source == dest ? 0x4A80 | dest : 0x2000 | dest << 9 | source);
            _buffer.RemoveBytes(op.Offset + 2, 4);
            return true;
        }

        int copy = 0, transform = 0;
        Consider(System.Numerics.BitOperations.RotateLeft(value, 16), 0x4840);
        Consider(~value, 0x4680);
        if ((facts.LiveConditionsAfter & ArithmeticSideFlags) == 0)
        {
            // Search nearby literal definitions instead of running sixteen
            // predecessor walks. Verify the selected value on every path.
            for (int j = i - 1; j >= 0 && j >= i - 8 && transform == 0; j--)
            {
                var prior = code[j];
                if ((prior.Opcode & 0xF1FF) != 0x203C || prior.Length != 6) continue;
                int delta = unchecked((int)(value - prior.ExtensionLong));
                if (delta is >= -8 and <= 8 && delta != 0)
                    Consider(prior.ExtensionLong, (delta > 0 ? 0x5080 : 0x5180) | (Math.Abs(delta) & 7) << 9);
            }
        }
        if (transform == 0) return false;
        if (copy != 0) _buffer.WriteWord(op.Offset, copy);
        int last = op.Offset + (copy == 0 ? 0 : 2);
        _buffer.WriteWord(last, transform);
        _buffer.RemoveBytes(last + 2, op.Offset + 4 - last);
        return true;

        void Consider(uint input, int operation)
        {
            if (transform != 0 && copy == 0) return;
            int holders = KnownDataRegisters(code, i, flow, 4, input);
            if (holders == 0) return;
            if ((holders & (1 << dest)) != 0) copy = 0;
            else
            {
                if (transform != 0 || _cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020) ||
                    RisksLoopPadding(op.Offset + 6, 2)) return;
                copy = 0x2000 | dest << 9 | System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
            }
            transform = operation | dest;
        }
    }

    // On the 000 and 020 a MOVEQ plus a short register operation
    // can save the second extension word without costing a cycle.
    private bool TryBuildShortLiteral(M68kEmittedInstruction op, M68kInstructionDataflow flow)
    {
        if (_assembler.GeneratedCodeSizeOptions?.PreservePollingPhase == true) return false;
        if ((op.Opcode & 0xF1FF) != 0x203C || op.Length != 6 ||
            _cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020) ||
            !PlainOperand(op) || RisksLoopPadding(op.Offset + 6, 2) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + 6) ||
            _assembler.HasRequestedAlignmentInRange(op.Offset + 1, op.Offset + 6) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, op.Offset + 6) ||
            !flow.TryGetFacts(op.Offset, out var facts)) return false;

        int dest = op.Opcode >> 9 & 7, value = unchecked((int)op.ExtensionLong);
        if (value is >= -128 and <= 127) return false;
        int swapped = unchecked((int)System.Numerics.BitOperations.RotateLeft(op.ExtensionLong, 16));
        if (swapped is >= -128 and <= 127) return Emit(swapped, 0x4840);
        // NOT.B/W sets N and Z from the narrow result. Check exactly
        // the flags observable after the original MOVE.L.
        foreach (int mask in (ReadOnlySpan<int>)[255, 65535])
        {
            int seed = value ^ mask;
            if (seed is < -128 or > 127) continue;
            int sign = (mask + 1) >> 1;
            if (((facts.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0 &&
                    (value < 0) != ((value & sign) != 0)) ||
                ((facts.LiveConditionsAfter & M68kConditionCodeSet.Zero) != 0 && (value & mask) == 0)) continue;
            return Emit(seed, mask == 255 ? 0x4600 : 0x4640);
        }
        return false;

        bool Emit(int seed, int operation) => ReplaceRegisterSequence(op.Offset, op.Offset + 6,
            [0x7000 | dest << 9 | (seed & 255), operation | dest], null);
    }

    // The 020 defers loop alignment until after peephole optimization.
    // Saving one word can insert an executed NOP at the next header.
    private bool RisksLoopPadding(int end, int saved) =>
        _cpu == M68kCpuTarget.M68020 && (saved & 2) != 0 &&
        _assembler.HasRequestedAlignmentInRange(end, _assembler.GetAnalysisRange().End);

    // Reuse a caller-scratch register already holding a dead constant.
    // In particular a signed power-of-two pair can reuse its mask register
    // for the negative correction. Keep the same operation and all flags.
    private bool TryUseReleasedLiteral(M68kEmittedInstruction op, M68kInstructionDataflow flow)
    {
        if (op.Length != 6 || _cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020))
            return false;
        int kind = (op.Opcode & 0xFFF8) switch
        {
            0x0680 => 0xD080, // ADD
            0x0480 => 0x9080, // SUB
            0x0080 => 0x8080, // OR
            0x0A80 => 0xB180, // EOR
            _ => 0
        };
        int value = unchecked((int)op.ExtensionLong);
        int end = op.Offset + op.Length;
        if (kind == 0 || value is < -128 or > 127 or (>= -8 and <= 8) ||
            kind is 0x8080 or 0xB180 && value > 0 ||
            !PlainOperand(op) || RisksLoopPadding(end, 2) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, end) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, end) ||
            !flow.TryGetFacts(op.Offset, out var facts)) return false;
        int reg = op.Opcode & 7;
        for (int temp = 1; temp >= 0; temp--)
        {
            if (temp == reg || (facts.LiveDataAfter & (1 << temp)) != 0 ||
                !flow.GetDataValueBefore(op.Offset, temp).IsExact(out _)) continue;
            int fields = kind == 0xB180 ? temp << 9 | reg : reg << 9 | temp;
            _buffer.WriteWord(op.Offset, 0x7000 | temp << 9 | (value & 255));
            _buffer.WriteWord(op.Offset + 2, kind | fields);
            MoveLabelsToOffset(op.Offset + 2, end, op.Offset);
            _buffer.RemoveBytes(op.Offset + 4, 2);
            return true;
        }
        return false;
    }

    // A zero replacement deletes an equal copy. Otherwise the register
    // opcode replaces the immediate instruction and its extension words.
    private readonly record struct ValueEdit(int Offset, int Length, int Replacement)
    {
        public int Saving => Replacement == 0 ? Length : Length - 2;
    }

    private bool TryPlanValueEdit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out ValueEdit edit)
    {
        edit = default;
        if (i == 0) return false;
        var op = code[i];
        if (op.Length == 2)
        {
            int moved = DataMoveWidth(op.Opcode);
            int input = op.Opcode & 7, dest = op.Opcode >> 9 & 7;
            if (moved == 0 || (op.Opcode & 0x38) != 0)
            {
                if (_assembler.GeneratedCodeSizeOptions?.OptimizeRomRegisterTransfers != true ||
                    !TryLongRegisterCopy(op, out input, out dest)) return false;
                moved = 4;
            }
            if (!PlainOperand(op) ||
                !flow.TryGetFacts(op.Offset, out var facts) ||
                (facts.LiveConditionsAfter & facts.Effects.WritesConditions) != 0) return false;
            if (input == dest || (KnownDataRegisters(code, i, flow, moved, null, input) & (1 << dest)) == 0)
                return false;
            edit = new(op.Offset, 2, 0);
            return true;
        }

        int size = op.Opcode >> 6 & 3;
        if (size == 3 || op.Length != (size == 2 ? 6 : 4)) return false;
        int kind = (op.Opcode & 0xFF38) switch
        {
            0x0000 => 0x8000, // OR
            0x0200 => 0xC000, // AND
            0x0400 => 0x9000, // SUB
            0x0600 => 0xD000, // ADD
            0x0A00 => 0xB100, // EOR
            0x0C00 => 0xB000, // CMP
            _ => 0
        };
        if (kind == 0 || !PlainOperand(op) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + op.Length) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, op.Offset + op.Length)) return false;
        uint literal = size == 2 ? op.ExtensionLong : op.ExtensionWord;
        int width = 1 << size;
        int holders = KnownDataRegisters(code, i, flow, width, literal);
        // ADD x,-k and SUB x,k agree modulo the operand width, including
        // N and Z. Carry, extend and signed overflow can differ.
        if (holders == 0 && kind is 0x9000 or 0xD000 &&
            flow.TryGetFacts(op.Offset, out var arithmetic) &&
            (arithmetic.LiveConditionsAfter & ArithmeticSideFlags) == 0)
        {
            uint opposite = unchecked(0u - literal) & WidthMask(width);
            if (opposite is >= 1 and <= 8 || (literal & WidthMask(width)) is >= 1 and <= 8)
                return false;
            holders = KnownDataRegisters(code, i, flow, width, opposite);
            kind ^= 0x4000;
        }
        if (holders == 0) return false;
        int source = System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
        int target = op.Opcode & 7;
        int fields = kind == 0xB100 ? source << 9 | target : target << 9 | source;
        edit = new(op.Offset, op.Length, kind | size << 6 | fields);
        return true;
    }

    private void ApplyValueEdit(ValueEdit edit)
    {
        if (edit.Replacement == 0)
            MoveLabelsToOffset(edit.Offset, edit.Offset + edit.Length, edit.Offset + edit.Length);
        else _buffer.WriteWord(edit.Offset, edit.Replacement);
        _buffer.RemoveBytes(edit.Offset + edit.Length - edit.Saving, edit.Saving);
    }

    // One bit of a longword expression has eight possible input rows for
    // three independent operands. Track all rows at once, including copies
    // through scratch registers. These instructions preserve X and set NZVC
    // solely from the last result.
    private bool TryMinimizeRegisterLogic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        if ((first.Opcode & 0xF1F8) != 0x2000 || first.Length != 2 || !PlainOperand(first)) return false;
        Span<int> values = stackalloc int[8];
        values.Fill(-1);
        Span<int> inputs = stackalloc int[3];
        ReadOnlySpan<int> rows = [0xAA, 0xCC, 0xF0];
        int count = 0, written = 0;
        for (int j = i; j < code.Count && j <= i + 6; j++)
        {
            var op = code[j];
            int kind = op.Opcode & 0xF1F8;
            bool invert = (op.Opcode & 0xFFF8) == 0x4680;
            if (op.Length != 2 || !invert && kind is not (0x2000 or 0x8080 or 0xC080 or 0xB180) ||
                j > i && (!CanFoldOperands(code[j - 1], op) || HasLabelAt(op.Offset) ||
                    _assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 2))) break;
            int src = op.Opcode & 7, dst = op.Opcode >> 9 & 7;
            if (invert) dst = src;
            else if (kind == 0xB180) (src, dst) = (dst, src);
            if (values[src] < 0)
            {
                if (count == 3) break;
                inputs[count] = src;
                values[src] = rows[count++];
            }
            if (kind != 0x2000 && values[dst] < 0)
            {
                if (count == 3) break;
                inputs[count] = dst;
                values[dst] = rows[count++];
            }
            int x = values[src], y = values[dst];
            int result = values[dst] = kind switch
            {
                0x2000 => x, 0x8080 => x | y, 0xC080 => x & y,
                0xB180 => x ^ y, _ => x ^ 255
            };
            written |= 1 << dst;
            if (j < i + 2 || kind == 0x2000 || !flow.TryGetFacts(op.Offset, out var facts) ||
                (facts.LiveDataAfter & written & ~(1 << dst)) != 0 ||
                !CanRewriteRegisterWindow(code, i, j, flow)) continue;

            int end = op.Offset + 2;
            if (RisksLoopPadding(end, end - first.Offset - 2)) continue;
            for (int a = 0; a < count; a++)
            {
                int source = inputs[a];
                int word = result == rows[a] ? 0x2000 | dst << 9 | source : 0;
                if (source == dst && result == (rows[a] ^ 255)) word = 0x4680 | dst;
                for (int b = 0; b < count && word == 0; b++)
                {
                    if (inputs[b] != dst) continue;
                    if (result == (rows[a] & rows[b])) word = 0xC080 | dst << 9 | source;
                    else if (result == (rows[a] | rows[b])) word = 0x8080 | dst << 9 | source;
                    else if (result == (rows[a] ^ rows[b])) word = 0xB180 | source << 9 | dst;
                }
                if (word == 0) continue;
                _buffer.WriteWord(first.Offset, word);
                _buffer.RemoveBytes(first.Offset + 2, end - first.Offset - 2);
                return true;
            }
            // Blend into an existing input without a mask copy or complement.
            // The final XOR restores the unselected bits of the other input.
            if (count != 3 || j < i + 3) continue;
            for (int a = 0; a < 3; a++)
            {
                if (inputs[a] != dst) continue;
                for (int b = 0; b < 3; b++)
                {
                    if (a == b) continue;
                    int mask = 3 - a - b;
                    if (result != (((rows[a] ^ rows[b]) & rows[mask]) ^ rows[b])) continue;
                    int xor = 0xB180 | inputs[b] << 9 | dst;
                    _buffer.WriteWord(first.Offset, xor);
                    _buffer.WriteWord(first.Offset + 2, 0xC080 | dst << 9 | inputs[mask]);
                    _buffer.WriteWord(first.Offset + 4, xor);
                    _buffer.RemoveBytes(first.Offset + 6, end - first.Offset - 6);
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryReuseRegisterValue(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if (i > 0 && seed.Length == 2 && (seed.Opcode & 0xF100) == 0x7000 &&
            PlainOperand(seed) && flow.TryGetFacts(seed.Offset, out var seedFacts) &&
            (seedFacts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0 &&
            !RisksLoopPadding(seed.Offset + 2, 2))
        {
            // Intersect incoming holders, including paths that copied the literal.
            int temp = seed.Opcode >> 9 & 7;
            int holders = KnownDataRegisters(code, i, flow, 4, unchecked((uint)(sbyte)seed.Opcode));
            if ((holders & (1 << temp)) != 0)
            {
                ApplyValueEdit(new(seed.Offset, 2, 0));
                return true;
            }
            if (holders != 0 && i + 1 < code.Count && code[i + 1] is { Length: 2 } use &&
                (use.Opcode & 0xF1F8) is 0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB080 &&
                (use.Opcode & 7) == temp && (use.Opcode >> 9 & 7) != temp &&
                CanFoldOperands(seed, use) && !_assembler.HasRequestedAlignmentInRange(use.Offset, use.Offset + 2) &&
                flow.TryGetFacts(use.Offset, out var result) && (result.LiveDataAfter & (1 << temp)) == 0)
            {
                int source = System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
                _buffer.WriteWord(seed.Offset, (use.Opcode & ~7) | source);
                MoveLabelsToOffset(use.Offset, use.Offset + 2, seed.Offset);
                _buffer.RemoveBytes(use.Offset, 2);
                return true;
            }
        }
        if (!TryPlanValueEdit(code, i, flow, out var edit)) return false;
        if (!RisksLoopPadding(edit.Offset + edit.Length, edit.Saving))
        {
            ApplyValueEdit(edit);
            return true;
        }

        // Two one-word reductions in the same straight-line region leave
        // every subsequent loop header at its original offset modulo four.
        // Plan both on the unchanged dataflow. Neither changes register
        // values, and deleted moves have dead flags. Commit from the end.
        for (int j = i + 1; j <= i + 8 && j + 1 < code.Count; j++)
        {
            var next = code[j];
            if (!CanFoldOperands(code[j - 1], next) ||
                _assembler.HasRequestedAlignmentInRange(next.Offset, next.Offset + next.Length) ||
                !flow.TryGetFacts(next.Offset, out var facts) || facts.Effects.IsBarrier) break;
            if (!TryPlanValueEdit(code, j, flow, out var partner) || partner.Saving != 2) continue;
            if (!CanFoldAcrossUnreferencedIlLabels(edit.Offset, next.Offset + next.Length)) break;
            ApplyValueEdit(partner);
            ApplyValueEdit(edit);
            return true;
        }
        return false;
    }
}
