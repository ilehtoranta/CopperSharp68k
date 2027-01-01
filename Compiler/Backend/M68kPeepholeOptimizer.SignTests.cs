/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Prove the live subset of TST's NZVC on every incoming edge. A
    // partial flag write (for example BTST) only kills the flags it sets.
    private bool TryReuseResultFlags(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        int size = test.Opcode >> 6 & 3, reg = test.Opcode & 7;
        if ((test.Opcode & 0xFF38) != 0x4A00 || size == 3 || test.Length != 2 || !PlainOperand(test) ||
            RisksLoopPadding(test.Offset + 2, 2) || !flow.TryGetFacts(test.Offset, out var facts)) return false;
        var needed = facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend;
        int budget = 24;
        if (needed == 0 || _assembler.GeneratedCodeSizeOptions?.PreservePollingPhase == true) return false;
        if (Available(i))
        {
            // Rotation can bypass the header branch on every trip. Keep
            // its TST pattern intact until the latch has been redirected.
            foreach (int p in flow.PredecessorsOf(i))
                if (p > i && TryRotateCountdown(code, p, flow)) return true;
        }
        else if (!ScheduleProducer()) return false;
        MoveLabelsToOffset(test.Offset, test.Offset + 2, test.Offset + 2);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;

        // When an independent initialization separates the producer
        // from TST, issue that initialization first. Only move register
        // operations, with no possible entry between the three words.
        bool ScheduleProducer()
        {
            if (i < 2) return false;
            var set = code[i - 1];
            var op = code[i - 2];
            if ((set.Opcode & 0xF100) != 0x7000 || set.Length != 2 || op.Length != 2 ||
                op.Offset + 2 != set.Offset || set.Offset + 2 != test.Offset ||
                !PlainOperand(op) || !PlainOperand(set) ||
                !IsCountedLoopInstruction(op.Opcode) ||
                !SuppliesTestFlags(op.Opcode, reg, size) &&
                    ((needed & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0 ||
                     !ArithmeticSetsSign(op.Opcode, reg, size)) ||
                !flow.TryGetFacts(op.Offset, out var start) || start.Effects.IsBarrier ||
                (start.Effects.ReadsMemory | start.Effects.WritesMemory) != M68kMemorySet.None ||
                (start.Effects.UsesAddress | start.Effects.DefinesAddress) != 0 ||
                ((start.Effects.UsesData | start.Effects.DefinesData | (1 << reg)) &
                    (1 << (set.Opcode >> 9 & 7))) != 0 ||
                !CanFoldAcrossUnreferencedIlLabels(set.Offset, test.Offset + 2) ||
                _assembler.HasRequestedAlignmentInRange(set.Offset, test.Offset + 2)) return false;
            for (int n = i - 1; n <= i; n++)
                if (flow.PredecessorsOf(n) is not [var pred] || pred != n - 1 ||
                    !HasOnlyLocalEntries(code[n], code, flow.PredecessorsOf(n))) return false;
            _buffer.WriteWord(op.Offset, set.Opcode);
            _buffer.WriteWord(set.Offset, op.Opcode);
            return true;
        }

        bool Available(int at)
        {
            if (at == 0 || budget <= 0) return false;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                // Cross a back edge only at the tested header, with an
                // independent entry proof. Never use the TST being removed
                // as the producer on a path around the loop.
                if (--budget < 0 || p == i || p >= at &&
                    (at != i || code[p].TargetOffset != test.Offset || !incoming.Any(n => n < i)))
                    return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var previous) || previous.Effects.IsBarrier) return false;
                int word = op.Opcode;
                if (op.Kind == M68kInstructionKind.Dbcc)
                {
                    if (at != i || p <= i || (word & 0xFFF8) != 0x51C8 || (word & 7) == reg ||
                        !TryGetBranch(op.Offset, out _) || !Available(p)) return false;
                    continue;
                }
                // Leave copied counters and exchange loops to their own
                // reductions. For a plain branch require a direct arithmetic
                // update at the latch, independently verified below.
                if (p > at && !ArithmeticSetsSign(code[p - 1].Opcode, reg, size)) return false;
                if (op.Kind != M68kInstructionKind.Normal &&
                    (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                     (word & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _))) return false;
                if (word == test.Opcode || SuppliesTestFlags(word, reg, size)) continue;
                if ((needed & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) == 0 &&
                    ArithmeticSetsSign(word, reg, size)) continue;
                if ((previous.Effects.DefinesData & (1 << reg)) != 0 ||
                    (previous.Effects.WritesConditions & needed) != 0 || !Available(p)) return false;
            }
            return true;
        }
    }

    private static bool SuppliesTestFlags(int op, int reg, int size)
    {
        int dest = op >> 9 & 7;
        int move = size switch { 0 => 0x1000, 1 => 0x3000, _ => 0x2000 };
        // A store sets NZVC from its source just like a register copy.
        // MOVEA has no flag effects.
        if ((op & 0xF000) == move)
            return (op >> 6 & 7) == 0 && dest == reg ||
                (op >> 6 & 7) != 1 && (op & 63) == reg;
        if (size == 2 && dest == reg &&
            ((op & 0xF100) == 0x7000 || (op & 0xF0C0) == 0xC0C0)) return true; // MOVEQ, MUL[SU].W
        if ((op & 7) == reg)
        {
            // Sign extension preserves N and Z at the source width too.
            if ((op & 0xFFF8) switch
                {
                    0x4840 => size == 2, // SWAP
                    0x4880 => size <= 1, // EXT.W
                    0x48C0 => size >= 1, // EXT.L
                    0x49C0 => true,      // EXTB.L
                    _ => false
                }) return true;
        }
        if ((op >> 6 & 3) != size) return false;
        if ((op & 7) == reg && ((op & 0xFF38) is 0x0000 or 0x0200 or 0x0A00 or 0x4200 or 0x4600 ||
            (op & 0xF138) == 0xB100)) return true;
        return dest == reg && (op & 0xF100) is 0x8000 or 0xC000;
    }

    // Comparisons just outside zero and at the unsigned high-bit boundary
    // can use TST. Only the single predicate may observe the replaced flags.
    private bool TryTestBoundary(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        bool quick = (first.Opcode & 0xF100) == 0x7000;
        if (!quick && (first.Opcode & 0xFF38) != 0x0C00 || !PlainOperand(first)) return false;
        var cmp = first;
        int reg;
        if (quick)
        {
            // MOVEQ +/-1 followed by CMP can survive as two register
            // instructions, particularly at a loop entry. Only the first
            // instruction may have an independent incoming edge.
            if (i + 2 >= code.Count || (first.Opcode & 255) is not (1 or 255)) return false;
            cmp = code[++i];
            int temp = first.Opcode >> 9 & 7;
            reg = cmp.Opcode >> 9 & 7;
            if ((cmp.Opcode & 0xF13F) != (0xB000 | temp) || reg == temp ||
                !CanFoldOperands(first, cmp) || !flow.TryGetFacts(cmp.Offset, out var output) ||
                (output.LiveDataAfter & (1 << temp)) != 0) return false;
        }
        else
        {
            reg = cmp.Opcode & 7;
        }
        int size = cmp.Opcode >> 6 & 3;
        if (size == 3) return false;
        uint max = WidthMask(1 << size), sign = (max >> 1) + 1;
        uint value = quick ? unchecked((uint)(sbyte)first.Opcode) & max :
            (size == 2 ? cmp.ExtensionLong : cmp.ExtensionWord) & max;
        var use = code[i + 1];
        int condition = use.Opcode >> 8 & 15;
        int mapped = condition switch
        {
            4 or 5 when value == 1 => condition + 2,      // HS/LO 1 -> NE/EQ 0
            12 or 13 when value == 1 => condition + 2,    // GE/LT 1 -> GT/LE 0
            14 or 15 when value == max => condition - 4, // GT/LE -1 -> PL/MI
            4 or 5 when value == sign => 15 - condition, // HS/LO sign -> MI/PL
            2 or 3 when value == sign - 1 => 13 - condition,
            _ => -1
        };
        int saved = use.Offset - first.Offset - 2;
        if (mapped < 0 || RisksLoopPadding(use.Offset, saved) ||
            _assembler.HasRequestedAlignmentInRange(first.Offset + 1, use.Offset + use.Length) ||
            !TryChangeCondition(cmp, use, flow, mapped, M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend,
                out int replacement)) return false;
        _buffer.WriteWord(use.Offset, replacement);
        _buffer.WriteWord(first.Offset, 0x4A00 | size << 6 | reg);
        if (quick) MoveLabelsToOffset(cmp.Offset, use.Offset, first.Offset);
        _buffer.RemoveBytes(first.Offset + 2, saved);
        return true;
    }

    private bool TryFoldSignBit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        if ((test.Opcode & 0xFFF8) != 0x0800 || test.Length != 4 || !PlainOperand(test)) return false;
        int size = test.ExtensionWord switch { 7 => 0, 15 => 1, 31 => 2, _ => -1 };
        var use = code[i + 1];
        int condition = use.Opcode >> 8 & 15;
        if (condition is not (6 or 7)) return false;
        int reg = test.Opcode & 7;
        // The modeled 68020 shift costs a cycle more than BTST.
        if (test.ExtensionWord == 0 && _cpu != M68kCpuTarget.M68020 &&
            _assembler.GeneratedCodeSizeOptions?.PreservePollingPhase != true)
        {
            // LSR.B #1 puts the low bit in C. The tested byte must be
            // dead or overwritten by the same Scc. All other bits of
            // the register survive, and no new scratch register is needed.
            bool clobbered = reg < 2 || (use.Opcode & 0xF0FF) == (0x50C0 | reg);
            for (int p = i - 1; !clobbered && p >= 0 && p >= i - 4; p--)
            {
                if (!CanFoldOperands(code[p], code[p + 1]) ||
                    !flow.TryGetFacts(code[p].Offset, out var prior) || prior.Effects.IsBarrier) return false;
                clobbered = (prior.Effects.DefinesData & (1 << reg)) != 0;
            }
            if (!clobbered || !flow.TryGetFacts(use.Offset, out var after) ||
                (after.LiveDataAfter & (1 << reg)) != 0 && (use.Opcode & 0xF0FF) != (0x50C0 | reg) ||
                RisksLoopPadding(use.Offset, 2) ||
                !TryChangeCondition(test, use, flow, condition == 6 ? 5 : 4,
                    M68kConditionCodeSet.All, out int carryTest)) return false;
            _buffer.WriteWord(use.Offset, carryTest);
            _buffer.WriteWord(test.Offset, 0xE208 | reg);
            _buffer.RemoveBytes(test.Offset + 2, 2);
            return true;
        }
        if (size < 0) return false;
        int move = size switch { 0 => 0x1000, 1 => 0x3000, _ => 0x2000 };
        bool supplied = i > 0 &&
            ((code[i - 1].Opcode & 0xFFC0) == (move | reg << 9) ||
             ArithmeticSetsSign(code[i - 1].Opcode, reg, size)) &&
            CanFoldOperands(code[i - 1], test);
        // BTST changes only Z. With an existing N producer all other
        // flags survive. A new TST changes NZVC but leaves X alone.
        var changed = supplied ? M68kConditionCodeSet.Zero :
            M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend;
        if (RisksLoopPadding(use.Offset, supplied ? 4 : 2) ||
            !TryChangeCondition(test, use, flow, condition == 6 ? 11 : 10, changed, out int replacement))
            return false;

        _buffer.WriteWord(use.Offset, replacement);
        if (supplied)
        {
            MoveLabelsToOffset(test.Offset, use.Offset, code[i - 1].Offset);
            _buffer.RemoveBytes(test.Offset, 4);
        }
        else
        {
            _buffer.WriteWord(test.Offset, 0x4A00 | size << 6 | reg);
            _buffer.RemoveBytes(test.Offset + 2, 2);
        }
        return true;
    }

    // Match the exact result width. An address-register adjustment does
    // not set N, and ADDX/SUBX have different zero-flag semantics.
    private static bool ArithmeticSetsSign(int op, int reg, int size)
    {
        if ((op >> 6 & 3) != size) return false;
        if ((op & 0xF100) is 0xD000 or 0x9000) return (op >> 9 & 7) == reg;
        if ((op & 0xF000) == 0xE000) return (op & 7) == reg;
        return (op & 7) == reg && ((op & 0xF038) == 0x5000 ||
            (op & 0xFF38) is 0x4400 or 0x0400 or 0x0600);
    }

    private bool TryFuseArithmeticSign(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        if (i == 0 || (test.Opcode & 0xFF38) != 0x4A00 || test.Length != 2) return false;
        var producer = code[i - 1];
        var use = code[i + 1];
        int size = test.Opcode >> 6 & 3;
        int condition = use.Opcode >> 8 & 15;
        if (size == 3 || condition is not (12 or 13) ||
            ((producer.Opcode & 0xF018) == 0xE018 &&
                _assembler.GeneratedCodeSizeOptions?.PreserveRotateOverflowTests == true) ||
            !ArithmeticSetsSign(producer.Opcode, test.Opcode & 7, size) ||
            !CanFoldOperands(producer, test) || RisksLoopPadding(use.Offset, 2) ||
            !TryChangeCondition(test, use, flow, condition - 2,
                M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow, out int replacement)) return false;

        // TST clears V, so GE/LT after TST mean PL/MI even on overflow.
        _buffer.WriteWord(use.Offset, replacement);
        MoveLabelsToOffset(test.Offset, use.Offset, producer.Offset);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;
    }
}
