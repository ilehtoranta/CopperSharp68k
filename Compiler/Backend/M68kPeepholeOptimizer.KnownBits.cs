/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The caller proves the value on entry. Check the back edge without
    // relying on the header instruction that is about to disappear.
    private bool PreservesLoopInputs(IReadOnlyList<M68kEmittedInstruction> code,
        M68kInstructionDataflow flow, int head, int back, int data, int addresses, int lowBytes = 0)
    {
        if (back <= head || back - head > 32 || code[back].TargetOffset != code[head].Offset ||
            !TryGetBranch(code[back].Offset, out _) ||
            _assembler.HasRequestedAlignmentInRange(code[head].Offset, code[head + 1].Offset)) return false;
        for (int n = head + 1; n <= back; n++)
        {
            var op = code[n];
            var incoming = flow.PredecessorsOf(n);
            if (!op.IsDecoded || code[n - 1].Offset + code[n - 1].Length != op.Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !HasOnlyLocalEntries(op, code, incoming) || incoming.Count == 0 ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                (facts.Effects.DefinesAddress & addresses) != 0 ||
                (facts.Effects.DefinesData & data) != 0 && !WritesOnlyLowBytes(op.Opcode, lowBytes))
                return false;
            foreach (int p in incoming)
                if (p < head || p >= n) return false;
            if (n == back)
                return (op.Opcode & 0xFFF8) == 0x51C8 ||
                    (op.Opcode & 0xF000) == 0x6000 && op.Kind is
                        M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch;
            if (op.Kind == M68kInstructionKind.Normal) continue;
            if (op.Kind != M68kInstructionKind.ConditionalBranch || !TryGetBranch(op.Offset, out _) ||
                op.TargetOffset is not int target || target <= op.Offset || target > code[back].Offset)
                return false;
        }
        return false;
    }

    private static uint WidthMask(int width) => width switch { 1 => 255, 2 => 65535, _ => uint.MaxValue };

    private static bool WritesOnlyLowBytes(int word, int bytes)
    {
        if (bytes == 0) return false;
        int width = DataMoveWidth(word);
        if (width != 0) return width <= bytes;
        int size = word >> 6 & 3;
        if (size > 1 || (1 << size) > bytes) return false;
        return (word & 0xF038) == 0x5000 || (word & 0xF000) == 0xE000 ||
            (word & 0xF138) is 0x8000 or 0x9000 or 0xB100 or 0xC000 or 0xD000 ||
            (word & 0xFF38) is 0x0000 or 0x0200 or 0x0400 or 0x0600 or 0x0A00 or 0x4200 or 0x4400 or 0x4600;
    }

    // The sample's first byte or word read can kill the entire
    // observable value of an earlier clear across a DBRA seed.
    private bool TryRemoveUnusedLoopClear(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var clear = code[i];
        var seed = code[i + 1];
        if ((clear.Opcode & 0xF1FF) != 0x7000 || (seed.Opcode & 0xF180) != 0x7000 ||
            i + 2 >= code.Count || _assembler.GeneratedTransportRegistersOnly) return false;
        int data = clear.Opcode >> 9 & 7, counter = seed.Opcode >> 9 & 7;
        var sample = code[i + 2];
        if (data == counter || DataMoveWidth(sample.Opcode) is not (1 or 2) ||
            (sample.Opcode >> 9 & 7) != data || !CanFoldOperands(clear, seed) ||
            seed.Offset + 2 != sample.Offset || !PlainOperand(sample) ||
            flow.PredecessorsOf(i + 2) is not { Count: 2 } incoming || !incoming.Contains(i + 1) ||
            !HasOnlyLocalEntries(sample, code, incoming) || RisksLoopPadding(clear.Offset + 2, 2)) return false;
        int back = incoming[0] == i + 1 ? incoming[1] : incoming[0];
        if (back <= i + 2 || code[back].Opcode != (0x51C8 | counter) ||
            !BitsAreUnobserved(flow, code, i + 1, data, uint.MaxValue, generatedOnly: false)) return false;
        _buffer.RemoveBytes(clear.Offset, 2);
        return true;
    }

    // A byte or word MOVE supplies the low part and replaces NZVC. Even a
    // full-width reader between loads leaves the destination's high bits intact.
    private bool TryRemoveUpperInitialization(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool requireKnown = false)
    {
        var init = code[i];
        var move = code[i + 1];
        int width = DataMoveWidth(move.Opcode);
        if (width is not (1 or 2)) return false;
        int reg = move.Opcode >> 9 & 7;
        uint value;
        if ((init.Opcode & 0xFF00) == (0x7000 | reg << 9)) value = unchecked((uint)(sbyte)init.Opcode);
        else if (init.Opcode == (0x4280 | reg)) value = 0;
        else if (init.Opcode == (0x203C | reg << 9)) value = init.ExtensionLong;
        else return false;

        // Exclude indexed addresses and self-copies that could read the
        // low bits of the initialization before replacing them.
        int source = move.Opcode & 63;
        uint upper = ~WidthMask(width);
        int end = move.Offset + move.Length;
        if (source == reg || source >= 48 && source != 0x3C ||
            !CanFoldOperands(init, move) || _assembler.HasRequestedAlignmentInRange(init.Offset + 1, end) ||
            RisksLoopPadding(end, init.Length) ||
            !ProvesBits(code, flow, i, reg, upper, value & upper, width) &&
            (requireKnown || _assembler.GeneratedTransportRegistersOnly || i + 2 >= code.Count || code[i + 2].Offset != end ||
             !BitsAreUnobserved(flow, code, i + 2, reg, upper, generatedOnly: false)))
            return false;
        MoveLabelsToOffset(init.Offset, move.Offset, move.Offset);
        _buffer.RemoveBytes(init.Offset, init.Length);
        return true;
    }

    // Subtracting equal high parts preserves equality and unsigned borrow.
    // N and V can differ at the narrower sign boundary. CMP never changes X.
    private bool TryNarrowCommonPrefix(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var cmp = code[i];
        if ((cmp.Opcode & 0xFFF8) != 0x0C80 || cmp.Length != 6 || !PlainOperand(cmp) ||
            !flow.TryGetFacts(cmp.Offset, out var facts) ||
            (facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow)) != 0 ||
            RisksLoopPadding(cmp.Offset + 6, 2)) return false;

        int reg = cmp.Opcode & 7;
        uint value = cmp.ExtensionLong;
        // Leave zero-extended comparisons to the existing range passes.
        bool narrowByte = value > byte.MaxValue &&
            ProvesBits(code, flow, i, reg, 0xFFFFFF00, value & 0xFFFFFF00);
        if (!narrowByte && (value <= ushort.MaxValue ||
            !ProvesBits(code, flow, i, reg, 0xFFFF0000, value & 0xFFFF0000))) return false;
        _buffer.WriteWord(cmp.Offset, (narrowByte ? 0x0C00 : 0x0C40) | reg);
        _buffer.WriteWord(cmp.Offset + 2, (int)(value & (narrowByte ? 255u : 65535u)));
        _buffer.RemoveBytes(cmp.Offset + 4, 2);
        return true;
    }

    // EXT is an identity when the sign bit and every bit it replaces
    // are already equal. EXT.W leaves the high word untouched.
    private bool TryRemoveKnownExtension(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        uint sign = (op.Opcode & 0xFFF8) switch
        {
            0x4880 => 0x0000FF80u,
            0x48C0 => 0xFFFF8000u,
            0x49C0 when _cpu != M68kCpuTarget.M68000 => 0xFFFFFF80u,
            _ => 0u
        };
        if (sign == 0 || op.Length != 2 || !PlainOperand(op) || RisksLoopPadding(op.Offset + 2, 2) ||
            !flow.TryGetFacts(op.Offset, out var facts) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int reg = op.Opcode & 7;
        if (!ProvesBits(code, flow, i, reg, sign, 0) && !ProvesBits(code, flow, i, reg, sign, sign))
            return false;
        MoveLabelsToOffset(op.Offset, op.Offset + 2, op.Offset + 2);
        _buffer.RemoveBytes(op.Offset, 2);
        return true;
    }

    private bool TryCancelKnownShifts(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var last = code[i + 1];
        if ((first.Opcode & 0xF0F8) != 0xE088 || (last.Opcode ^ first.Opcode) != 0x0100 ||
            !CanFoldRegisterRange(code, i, i + 1) || !flow.TryGetFacts(last.Offset, out var facts) ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return false;
        int count = ImmediateShiftCount(first.Opcode), reg = first.Opcode & 7;
        uint discarded = (first.Opcode & 0x100) != 0 ? uint.MaxValue << (32 - count) : (1u << count) - 1;
        if (!ProvesBits(code, flow, i, reg, discarded, 0)) return false;

        // The second shift discards only zero fill, so C and V are clear.
        // TST supplies those flags and NZ, but would preserve the old X.
        bool test = facts.LiveConditionsAfter != M68kConditionCodeSet.None;
        int saved = test ? 2 : 4, end = last.Offset + 2;
        if (RisksLoopPadding(end, saved)) return false;
        if (test) _buffer.WriteWord(first.Offset, 0x4A80 | reg);
        MoveLabelsToOffset(end - saved, end, end);
        _buffer.RemoveBytes(end - saved, saved);
        return true;
    }

    // Ask only about the bits that ANDI would clear or ORI would set.
    // Stop at unknown entries and back edges rather than assuming a loop invariant.
    private bool TryFoldKnownMask(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        int kind = op.Opcode & 0xFF38, size = op.Opcode >> 6 & 3;
        if (kind is not (0 or 0x0200) || size == 3 || op.Length != (size == 2 ? 6 : 4) ||
            !PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts)) return false;
        uint literal = size == 2 ? op.ExtensionLong : op.ExtensionWord;
        uint bits = (kind == 0 ? literal : ~literal) & WidthMask(1 << size);
        int reg = op.Opcode & 7, end = op.Offset + op.Length;
        bool test = (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0;
        int saving = op.Length - (test ? 2 : 0);
        if (RisksLoopPadding(end, saving)) return false;
        if (!ProvesBits(code, flow, i, reg, bits, kind == 0 ? bits : 0) &&
            (kind != 0x0200 || size != 2 || (literal & unchecked(literal + 1)) != 0 ||
             BoundsBefore(code, i, flow, reg).High > literal)) return false;
        // TST of the same width reproduces NZVC and preserves X.
        if (test) _buffer.WriteWord(op.Offset, 0x4A00 | size << 6 | reg);
        else MoveLabelsToOffset(op.Offset, end, end);
        _buffer.RemoveBytes(end - saving, saving);
        return true;
    }

    // Bounds are unsigned. MustSet and MustClear retain holes in a range,
    // such as values excluded by a non-contiguous mask.
    private readonly record struct RegisterBounds(uint Low, uint High, uint MustSet, uint MustClear)
    {
        public static RegisterBounds Unknown => new(0, uint.MaxValue, 0, 0);
        public static RegisterBounds Exact(uint n) => new(n, n, n, ~n);
        public RegisterBounds Union(RegisterBounds b) =>
            new(Math.Min(Low, b.Low), Math.Max(High, b.High), MustSet & b.MustSet, MustClear & b.MustClear);
    }

    private RegisterBounds BoundsBefore(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int register)
    {
        int budget = 24;
        return Before(i, register);

        RegisterBounds Before(int at, int reg)
        {
            if (at == 0 || budget <= 0) return RegisterBounds.Unknown;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return RegisterBounds.Unknown;
            RegisterBounds? result = null;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return RegisterBounds.Unknown;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return RegisterBounds.Unknown;
                if (op.Kind != M68kInstructionKind.Normal &&
                    (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                     (op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _))) return RegisterBounds.Unknown;
                var edge = (f.Effects.DefinesData & (1 << reg)) == 0 ? Before(p, reg) : Written(p, reg);
                result = result?.Union(edge) ?? edge;
                if (result == RegisterBounds.Unknown) break;
            }
            return result ?? RegisterBounds.Unknown;
        }

        RegisterBounds Written(int p, int reg)
        {
            var op = code[p];
            int word = op.Opcode, kind = word & 0xFFF8;
            if ((word & 0xF100) == 0x7000) return RegisterBounds.Exact(unchecked((uint)(sbyte)word));
            int width = DataMoveWidth(word);
            if (width != 0)
            {
                if (width == 4 && (word & 0x38) == 0) return Before(p, word & 7);
                uint mask = WidthMask(width);
                var upper = width == 4 ? RegisterBounds.Unknown : Before(p, reg);
                uint ones = upper.MustSet & ~mask, zeros = upper.MustClear & ~mask;
                if ((word & 63) == 0x3C)
                {
                    uint n = width == 4 ? op.ExtensionLong : op.ExtensionWord;
                    ones |= n & mask;
                    zeros |= ~n & mask;
                }
                return new(ones, ~zeros, ones, zeros);
            }
            if (kind is 0x0280 or 0x0080 && op.Length == 6)
            {
                uint n = op.ExtensionLong;
                return kind == 0x0280 ? new(0, n, 0, ~n) : new(n, uint.MaxValue, n, 0);
            }
            if ((word & 0xF1F8) == 0xE088)
            {
                uint max = uint.MaxValue >> ImmediateShiftCount(word);
                return new(0, max, 0, ~max);
            }
            long delta;
            if ((word & 0xF0F8) == 0x5080)
                delta = ((word & 256) == 0 ? 1 : -1) * ImmediateShiftCount(word);
            else if (kind is 0x0680 or 0x0480 && op.Length == 6)
                delta = (kind == 0x0680 ? 1L : -1L) * unchecked((int)op.ExtensionLong);
            else return RegisterBounds.Unknown;
            var input = Before(p, reg);
            long low = input.Low + delta, high = input.High + delta;
            return low < 0 || high > uint.MaxValue ? RegisterBounds.Unknown : new((uint)low, (uint)high, 0, 0);
        }
    }

    private bool? RangeOutcome(IReadOnlyList<M68kEmittedInstruction> code, int i, M68kInstructionDataflow flow)
    {
        var op = code[i];
        bool test = (op.Opcode & 0xFFF8) == 0x4A80;
        if (!test && (op.Opcode & 0xFFF8) != 0x0C80) return null;
        int cc = code[i + 1].Opcode >> 8 & 15;
        if (test && cc is 10 or 11) cc += 2; // TST clears V, so PL/MI equal GE/LT
        int wanted = Relations(cc);
        if (wanted == 0) return null;
        var bounds = BoundsBefore(code, i, flow, op.Opcode & 7);
        uint value = test ? 0 : op.ExtensionLong;
        bool excluded = (value & bounds.MustClear) != 0 || (~value & bounds.MustSet) != 0;
        uint bias = cc >= 12 ? 0x80000000u : 0;
        uint low = bounds.Low ^ bias, high = bounds.High ^ bias;
        if (low > high) return null;
        value ^= bias;
        int possible = (low < value ? 1 : 0) | (high > value ? 4 : 0) |
            (!excluded && low <= value && value <= high ? 2 : 0);
        return (possible & wanted) == 0 ? false : (possible & ~wanted) == 0 ? true : null;
    }

    // ANDI and ORI can force the sign or zero flag even when the value
    // itself is unknown. A logical right shift by a nonzero immediate
    // always clears N and V, but its carry still depends on the operand.
    private static bool? LogicalBranchOutcome(M68kEmittedInstruction op, int cc)
    {
        if ((op.Opcode & 0xF138) == 0xE008 && (op.Opcode & 0xC0) != 0xC0 && op.Length == 2)
            return cc is >= 8 and <= 13 ? (cc & 1) == 0 : null;
        if (!DecodeImmediate(op, out int kind, out uint value) || kind is not (0 or 0x200)) return null;
        int width = 1 << (op.Opcode >> 6 & 3);
        value &= WidthMask(width);
        bool isAnd = kind != 0;
        bool signBit = (value & (1u << (8 * width - 1))) != 0;
        bool? negative = null, zero = null;
        if (isAnd)
        {
            if (!signBit) negative = false;
            if (value == 0) zero = true;
        }
        else
        {
            if (signBit) negative = true;
            if (value != 0) zero = false;
        }
        // The odd condition is the complement of the preceding even one.
        bool? even = (cc & 14) switch
        {
            2 or 6 => !zero, // HI / NE with C clear
            4 or 8 => true,
            10 or 12 => !negative,
            14 when negative == true || zero == true => false,
            _ => null
        };
        return (cc & 1) == 0 ? even : !even;
    }

    // A taken forward branch can disappear with its private fall-through
    // arm. Never remove another entry or a relocation.
    private bool TryFoldProvenBranch(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var jump = code[i + 1];
        if ((jump.Opcode & 0xF000) != 0x6000 || jump.Kind != M68kInstructionKind.ConditionalBranch)
            return false;
        var test = code[i];
        var logical = LogicalBranchOutcome(test, jump.Opcode >> 8 & 15);
        bool bitTest = (test.Opcode & 0xFFF8) == 0x0800 && test.Length == 4;
        bool signTest = (test.Opcode & 0xFFF8) == 0x4A80;
        if ((!bitTest && !signTest && !logical.HasValue && !IsPathCompare(test)) || !PlainOperand(test))
            return false;
        if (!jump.IsDecoded || test.Offset + test.Length != jump.Offset || HasInternalLabel(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            !TryGetBranch(jump.Offset, out var branch) || jump.TargetOffset is not int target ||
            target <= jump.Offset + jump.Length || !TryGetInstructionIndex(code, target, out int join) ||
            !flow.TryGetFacts(jump.Offset, out var facts) ||
            !logical.HasValue && (facts.LiveConditionsAfter & (bitTest ? M68kConditionCodeSet.Zero :
                M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend)) != 0) return false;

        bool taken;
        if (logical.HasValue) taken = logical.Value;
        else if (bitTest)
        {
            if ((jump.Opcode & 0xFE00) != 0x6600) return false;
            uint bit = 1u << (test.ExtensionWord & 31);
            uint value = (jump.Opcode & 0x100) == 0 ? bit : 0;
            taken = !ProvesBits(code, flow, i, test.Opcode & 7, bit, bit ^ value);
            if (taken && !ProvesBits(code, flow, i, test.Opcode & 7, bit, value)) return false;
        }
        else
        {
            bool? outcome = RangeOutcome(code, i, flow);
            if (!signTest) outcome ??= ComparisonOutcome(code, flow, i);
            if (!outcome.HasValue) return false;
            taken = outcome.Value;
        }

        int end = jump.Offset + jump.Length;
        if (taken)
        {
            if (join > i + 10) return false;
            for (int j = i + 2; j < join; j++)
            {
                var arm = code[j];
                if (arm.Offset != end || !PlainOperand(arm)) return false;
                // The private overflow trap is unreachable after zero extension.
                if (arm.Opcode != 0x4AFC && (!flow.TryGetFacts(arm.Offset, out var f) || f.Effects.IsBarrier))
                    return false;
                end += arm.Length;
            }
            if (end != target) return false;
        }
        // A logical producer still supplies its value and all flags.
        int start = logical.HasValue ? jump.Offset : test.Offset;
        int saved = end - start;
        if (RisksLoopPadding(end, saved) || _assembler.HasRequestedAlignmentInRange(test.Offset + 1, end) ||
            _assembler.HasReturnAddressInRange(test.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(test.Offset, end)) return false;
        _buffer.Branches.Remove(branch);
        MoveLabelsToOffset(start, end, end);
        _buffer.RemoveBytes(start, saved);
        return true;
    }

    // A long comparison on the equality edge proves a relation between
    // values, even after an unrelated instruction has overwritten the CCR.
    private bool TryFoldEdgeArithmetic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var use = code[i];
        int kind = use.Opcode & 0xF1F8;
        if (i < 2 || kind is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180) ||
            !PlainOperand(use) || !flow.TryGetFacts(use.Offset, out var facts) ||
            _assembler.HasRequestedAlignmentInRange(use.Offset, use.Offset + 2)) return false;
        int src = use.Opcode & 7, dst = use.Opcode >> 9 & 7;
        if (kind == 0xB180) (src, dst) = (dst, src);
        if (src == dst) return false;
        int budget = 16;
        bool zeroResult = kind is 0x9080 or 0xB180;
        var live = facts.LiveConditionsAfter;
        // SUB clears X on equality. MOVEQ preserves it, just as EOR does.
        if (zeroResult && (kind != 0x9080 || (live & M68kConditionCodeSet.Extend) == 0) &&
            Proven(i, equalRegisters: true))
        {
            _buffer.WriteWord(use.Offset, 0x7000 | dst << 9);
            return true;
        }
        if ((live & facts.Effects.WritesConditions) != 0 || RisksLoopPadding(use.Offset + 2, 2)) return false;
        budget = 16;
        if (!Proven(i, equalRegisters: false)) return false;
        MoveLabelsToOffset(use.Offset, use.Offset + 2, use.Offset + 2);
        _buffer.RemoveBytes(use.Offset, 2);
        return true;

        bool Proven(int at, bool equalRegisters)
        {
            var incoming = flow.PredecessorsOf(at);
            if (at == 0 || incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier ||
                    (prior.Effects.DefinesData & ((1 << src) | (1 << dst))) != 0) return false;
                if (op.Kind != M68kInstructionKind.Normal)
                {
                    if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _) ||
                        op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch))
                        return false;
                    if (p > 0 && op.TargetOffset is int target && target != op.Offset + op.Length &&
                        (op.Opcode & 0xFF00) == (target == code[at].Offset ? 0x6700 : 0x6600) &&
                        flow.PredecessorsOf(p) is [var pred] && pred == p - 1 &&
                        HasOnlyLocalEntries(op, code, flow.PredecessorsOf(p)) &&
                        Establishes(code[p - 1], equalRegisters)) continue;
                }
                if (!Proven(p, equalRegisters)) return false;
            }
            return true;
        }

        bool Establishes(M68kEmittedInstruction cmp, bool equalRegisters)
        {
            if (!PlainOperand(cmp)) return false;
            if (cmp.Opcode == (0xB080 | dst << 9 | src) || cmp.Opcode == (0xB080 | src << 9 | dst))
                return equalRegisters || kind is 0x8080 or 0xC080;
            if (equalRegisters) return false;
            if (cmp.Opcode == (0x4A80 | src)) return kind != 0xC080;
            return cmp.Opcode == (0x0C80 | src) && cmp.Length == 6 &&
                cmp.ExtensionLong == (kind == 0xC080 ? uint.MaxValue : 0u);
        }
    }

    private static bool IsPathCompare(M68kEmittedInstruction op) =>
        (op.Opcode & 0xC0) != 0xC0 && ((op.Opcode & 0xF138) == 0xB000 ||
            (op.Opcode & 0xFF38) == 0x0C00);

    // Represent possible relations with one bit each for less, equal and
    // greater. A conditional edge selects either the predicate or its inverse.
    private static int Relations(int condition) => condition switch
    {
        2 or 14 => 4, 3 or 15 => 3, 4 or 12 => 6, 5 or 13 => 1,
        6 => 5, 7 => 2, _ => 0
    };

    private bool? ComparisonOutcome(IReadOnlyList<M68kEmittedInstruction> code,
        M68kInstructionDataflow flow, int i)
    {
        var test = code[i];
        int condition = code[i + 1].Opcode >> 8 & 15, wanted = Relations(condition);
        if (wanted == 0) return null;
        bool immediate = (test.Opcode & 0xF000) == 0;
        int inputs = 1 << (test.Opcode & 7);
        if (!immediate) inputs |= 1 << (test.Opcode >> 9 & 7);
        int budget = 24;
        return Before(i);

        bool? Before(int at)
        {
            if (at == 0 || budget <= 0) return null;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return null;
            bool? common = null;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return null;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                    (facts.Effects.DefinesData & inputs) != 0) return null;
                bool? result = null;
                if (op.Kind != M68kInstructionKind.Normal)
                {
                    if (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                        (op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return null;
                    if (op.Kind == M68kInstructionKind.ConditionalBranch && p > 0 &&
                        op.TargetOffset is int target && target != op.Offset + op.Length &&
                        flow.PredecessorsOf(p) is [var pred] && pred == p - 1 &&
                        HasOnlyLocalEntries(op, code, flow.PredecessorsOf(p)))
                    {
                        int prior = op.Opcode >> 8 & 15;
                        if (target != code[at].Offset) prior ^= 1;
                        result = Implied(code[p - 1], prior);
                    }
                }
                result ??= Before(p);
                if (!result.HasValue || common.HasValue && common != result) return null;
                common = result;
            }
            return common;
        }

        bool? Implied(M68kEmittedInstruction cmp, int prior)
        {
            int possible = Relations(prior);
            if (possible == 0 || !IsPathCompare(cmp) || !PlainOperand(cmp) ||
                (cmp.Opcode & 0xC0) != (test.Opcode & 0xC0)) return null;
            // Equality is independent of signedness. Do not mix the two orders.
            if (prior is not (6 or 7) && condition is not (6 or 7) &&
                (prior >= 12) != (condition >= 12)) return null;
            if (immediate)
            {
                if (cmp.Opcode != test.Opcode) return null;
                int width = 1 << (test.Opcode >> 6 & 3);
                uint mask = WidthMask(width);
                uint bias = prior >= 12 || condition >= 12 ? (mask >> 1) + 1 : 0;
                uint Rank(M68kEmittedInstruction op) =>
                    ((width == 4 ? op.ExtensionLong : op.ExtensionWord) & mask) ^ bias;
                uint first = Rank(cmp), second = Rank(test);
                // Map each allowed interval onto its relations to the new bound.
                int mapped = 0;
                void Include(uint low, uint high)
                {
                    if (low < second) mapped |= 1;
                    if (low <= second && second <= high) mapped |= 2;
                    if (high > second) mapped |= 4;
                }
                if ((possible & 1) != 0 && first != 0) Include(0, first - 1);
                if ((possible & 2) != 0) Include(first, first);
                if ((possible & 4) != 0 && first != mask) Include(first + 1, mask);
                possible = mapped;
            }
            else if (cmp.Opcode != test.Opcode)
            {
                if (cmp.Opcode != ((test.Opcode & 0xF1F8) | (test.Opcode & 7) << 9 |
                    (test.Opcode >> 9 & 7))) return null;
                possible = (possible & 1) << 2 | (possible & 2) | (possible & 4) >> 2;
            }
            if (possible == 0) return null;
            return (possible & wanted) == 0 ? false : (possible & ~wanted) == 0 ? true : null;
        }
    }

    private bool ProvesBits(IReadOnlyList<M68kEmittedInstruction> code, M68kInstructionDataflow flow,
        int index, int reg, uint bits, uint valueToMatch, int loopLowBytes = 0)
    {
        int budget = 24;
        return Before(index, reg, bits, valueToMatch);

        bool Before(int at, int register, uint mask, uint expected)
        {
            if (at == 0 || budget <= 0) return false;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            if (mask == 0) return true;
            foreach (int p in incoming)
            {
                if (--budget < 0) return false;
                if (p >= at)
                {
                    if (loopLowBytes == 0 || at != index || !incoming.Any(n => n < at) ||
                        !PreservesLoopInputs(code, flow, at, p, 1 << reg, 0, loopLowBytes)) return false;
                }
                else if (!After(p, register, mask, expected)) return false;
            }
            return true;
        }

        bool After(int p, int register, uint mask, uint expected)
        {
            var prior = code[p];
            int word = prior.Opcode;
            if (!prior.IsDecoded || HasInternalLabel(prior) || HasAddressFixup(prior) ||
                _assembler.TryGetInstructionEffects(prior.Offset, out _) ||
                !flow.TryGetFacts(prior.Offset, out var f) || f.Effects.IsBarrier) return false;
            if (prior.Kind != M68kInstructionKind.Normal &&
                (prior.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                 (word & 0xF000) != 0x6000 || !TryGetBranch(prior.Offset, out _))) return false;
            if ((f.Effects.DefinesData & (1 << register)) == 0)
                return Before(p, register, mask, expected);
            if ((word & 0xF100) == 0x7000) return (unchecked((uint)(sbyte)word) & mask) == expected;
            if ((word & 0xFFF8) == 0x4280) return expected == 0;
            // A narrow register update cannot affect a proof about
            // untouched high bits. Keep this in the late bit proof so
            // a complete conversion and mask can be selected first.
            if (loopLowBytes != 0 && (mask & WidthMask(loopLowBytes)) == 0 &&
                WritesOnlyLowBytes(word, loopLowBytes) ||
                prior.Length == 2 && (word & 0xC0) <= 0x40 &&
                ((word & 0xF138) is 0x8000 or 0x9000 or 0xB100 or 0xC000 or 0xD000 ||
                 (word & 0xF000) == 0xE000) &&
                (mask & ((word & 64) == 0 ? 255u : 65535u)) == 0)
                return Before(p, register, mask, expected);
            int width = DataMoveWidth(word);
            if (width != 0)
            {
                uint low = mask & WidthMask(width);
                if (low != 0)
                {
                    if ((word & 0x38) == 0)
                    {
                        if (!Before(p, word & 7, low, expected & low)) return false;
                    }
                    else if ((word & 63) != 0x3C ||
                        ((width == 4 ? prior.ExtensionLong : prior.ExtensionWord) & low) != (expected & low))
                        return false;
                }
                return mask == low || Before(p, register, mask & ~low, expected & ~low);
            }
            // Single-bit masks may already have become BCHG/BCLR/BSET.
            if ((word & 0xFF38) == 0x0800 && prior.Length == 4 && (word & 0xC0) != 0)
            {
                uint bit = (1u << (prior.ExtensionWord & 31)) & mask;
                if ((word & 0xC0) == 0x40) return Before(p, register, mask, expected ^ bit);
                if ((expected & bit) != ((word & 0x40) != 0 ? bit : 0)) return false;
                return bit == mask || Before(p, register, mask & ~bit, expected & ~bit);
            }
            if ((word & 0xF0F8) == 0xE088) // immediate LSL.L / LSR.L
            {
                int count = (word >> 9) & 7;
                if (count == 0) count = 8;
                bool left = (word & 0x100) != 0;
                uint source = left ? expected >> count : expected << count;
                uint needed = left ? mask >> count : mask << count;
                return (left ? source << count : source >> count) == expected &&
                    (needed == 0 || Before(p, register, needed, source));
            }
            int operation = word & 0xFF38, s = word >> 6 & 3;
            if (operation is not (0 or 0x0200 or 0x0A00) || s == 3 ||
                prior.Length != (s == 2 ? 6 : 4)) return false;
            uint value = s == 2 ? prior.ExtensionLong : prior.ExtensionWord;
            uint changed = (operation == 0x0200 ? ~value : value) & mask & WidthMask(1 << s);
            if (operation == 0x0A00) return Before(p, register, mask, expected ^ changed);
            if ((expected & changed) != (operation == 0 ? changed : 0)) return false;
            return changed == mask || Before(p, register, mask & ~changed, expected & ~changed);
        }
    }
}
