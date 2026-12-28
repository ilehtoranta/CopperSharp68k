/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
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

    // Intersect physical registers carrying the requested value on every
    // incoming path. A bound on edges keeps the search local even at joins.
    private int KnownDataRegisters(IReadOnlyList<M68kEmittedInstruction> code, int index,
        M68kInstructionDataflow flow, int width, uint? constant, int source = -1)
    {
        // For a register query the source always equals itself, even at
        // an unknown entry. No other equivalence crosses that boundary.
        int seed = source < 0 ? 0 : 1 << source;
        uint mask = WidthMask(width);
        int budget = 24;
        return Before(index);

        int Before(int at)
        {
            if (at == 0 || budget <= 0) return seed;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return seed;
            int common = 255;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return seed;
                var op = code[p];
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
            if (moved == 0 || (op.Opcode & 0x38) != 0 || !PlainOperand(op) ||
                !flow.TryGetFacts(op.Offset, out var facts) ||
                (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
            int input = op.Opcode & 7, dest = op.Opcode >> 9 & 7;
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

    private bool TryReuseRegisterValue(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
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
