/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Run after loop recognition, keeping each memory access at its original width.
    private bool TryFoldAllocatedOperands(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var use = code[i + 1];
            if (TryFoldBaseDisplacement(first, use, flow) ||
                TryRemoveNormalization(code, i, flow)) return true;
            int temp = first.Opcode >> 9 & 7;
            int mode = first.Opcode >> 3 & 7;
            int size = (first.Opcode >> 12) switch { 1 => 0, 3 => 1, 2 => 2, _ => -1 };
            if (size < 0 || (first.Opcode & 0x01C0) != 0 || mode is < 2 or > 5 ||
                (first.Opcode & 7) == 7 || first.Length != (mode == 5 ? 4 : 2) ||
                use.Length != 2 || (use.Opcode & 0x01FF) != (size << 6 | temp) ||
                (use.Opcode >> 9 & 7) == temp ||
                (use.Opcode & 0xF000) is not (0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000) ||
                !CanFoldOperands(first, use) || !flow.TryGetFacts(use.Offset, out var facts) ||
                (facts.LiveDataAfter & (1 << temp)) != 0) continue;

            // MOVE does not affect X. The arithmetic consumer overwrites
            // NZVC and performs exactly the same address update as MOVE.
            _buffer.WriteWord(first.Offset, (use.Opcode & 0xFFC0) | (first.Opcode & 63));
            MoveLabelsToOffset(use.Offset, use.Offset + 2, first.Offset);
            _buffer.RemoveBytes(use.Offset, 2);
            return true;
        }
        return false;
    }

    // LEA d(An),Am or an immediate adjustment followed by an access
    // through Am. No index, relocation, stack update or second EA.
    private bool TryFoldBaseDisplacement(M68kEmittedInstruction first, M68kEmittedInstruction use,
        M68kInstructionDataflow flow)
    {
        int temp = first.Opcode >> 9 & 7, address = temp;
        int offset = unchecked((short)first.ExtensionWord);
        if ((first.Opcode & 0xF1F8) == 0x41E8 && first.Length == 4) // LEA d16(An),Am
            address = first.Opcode & 7;
        else if ((first.Opcode & 0xF1FF) is 0xD0FC or 0x90FC && first.Length == 4)
        {
            if ((first.Opcode & 0xF000) == 0x9000) offset = -offset;
        }
        else if ((first.Opcode & 0xF0F8) == 0x5088 && first.Length == 2)
        {
            // ADDQ/SUBQ encode 8 as zero in the usual destination field.
            offset = temp == 0 ? 8 : temp;
            if ((first.Opcode & 0x100) != 0) offset = -offset;
            temp = address = first.Opcode & 7;
        }
        else return false;
        if (temp == 7 || address == 7) return false;

        int op = use.Opcode;
        bool move = (op >> 12) is 1 or 2 or 3;
        bool store = move && (op & 0x38) == 0;
        bool load = move && (op & 0x1C0) == 0;
        bool arithmetic = (op >> 12) is 8 or 9 or 11 or 12 or 13 && (op >> 6 & 7) <= 2;
        if (!store && !load && !arithmetic) return false;
        int mode = store ? op >> 6 & 7 : op >> 3 & 7;
        if (mode is not (2 or 5) || (store ? op >> 9 & 7 : op & 7) != temp ||
            use.Length != (mode == 5 ? 4 : 2)) return false;
        if (mode == 5) offset += unchecked((short)use.ExtensionWord);
        int length = offset == 0 ? 2 : 4;
        if (offset is < short.MinValue or > short.MaxValue || length >= first.Length + use.Length ||
            !CanFoldOperands(first, use) || !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveAddressAfter & (1 << temp)) != 0) return false;

        int newMode = offset == 0 ? 2 : 5;
        int replacement = store ? (op & 0xF03F) | address << 9 | newMode << 6 :
            (op & 0xFFC0) | newMode << 3 | address;
        MoveLabelsToOffset(use.Offset, use.Offset + use.Length, first.Offset);
        _buffer.WriteWord(first.Offset, replacement);
        if (offset != 0) _buffer.WriteWord(first.Offset + 2, unchecked((ushort)offset));
        _buffer.RemoveBytes(first.Offset + length, first.Length + use.Length - length);
        return true;
    }

    // A word or byte write preserves the rest of Dn. Walk backwards
    // through copies and joins, requiring a proof on every incoming edge.
    private bool TryRemoveNormalization(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        int kind = test.Opcode & 0xFFF8;
        bool mask = kind == 0x0280 && test.Length == 6 && test.ExtensionLong is 255 or 65535;
        if ((!mask && kind is not (0x4880 or 0x48C0)) || !PlainOperand(test) ||
            !flow.TryGetFacts(test.Offset, out var facts) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int budget = 32;
        if (!Normalized(i, test.Opcode & 7)) return false;
        int end = test.Offset + test.Length;
        MoveLabelsToOffset(test.Offset, end, end);
        _buffer.RemoveBytes(test.Offset, test.Length);
        return true;

        bool Normalized(int at, int reg)
        {
            var incoming = flow.PredecessorsOf(at);
            if (at == 0 || incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier) return false;
                int word = op.Opcode;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                {
                    if ((word & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
                }
                else if (op.Kind != M68kInstructionKind.Normal) return false;
                int source = reg;
                if ((prior.Effects.DefinesData & (1 << reg)) != 0)
                {
                    if (((word & 0xF100) == 0x7000 && (!mask || (word & 128) == 0)) ||
                        word == (0x4280 | reg)) continue;
                    if (!mask && (word == test.Opcode || word == (0x49C0 | reg))) continue;
                    if (mask && word == (0x0280 | reg) && (op.ExtensionLong & ~test.ExtensionLong) == 0)
                        continue;
                    if ((word & 0xF1F8) == (0x2000 | reg << 9)) source = word & 7; // MOVE.L Dm,Dn
                    else if (!mask || !PreservesUpperBits(word, reg, test.ExtensionLong)) return false;
                }
                if (!Normalized(p, source)) return false;
            }
            return true;
        }
    }

    private static bool PreservesUpperBits(int word, int reg, uint mask)
    {
        if ((word & 0xFFC0) == (0x1000 | reg << 9)) return true;
        if (mask == 65535 && (word & 0xFFC0) == (0x3000 | reg << 9)) return true;
        // Byte/word ADD, SUB, AND and OR into Dn, including wraparound.
        int maxSize = mask == 255 ? 0 : 1;
        return (word >> 12) is 8 or 9 or 12 or 13 && (word >> 9 & 7) == reg &&
            (word >> 6 & 7) <= maxSize;
    }

    private bool PlainOperand(M68kEmittedInstruction op) =>
        op.IsDecoded && op.Kind == M68kInstructionKind.Normal && !HasAddressFixup(op) &&
        !HasInternalLabel(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _);

    private bool CanFoldOperands(M68kEmittedInstruction first, M68kEmittedInstruction use)
    {
        int end = use.Offset + use.Length;
        return first.Offset + first.Length == use.Offset && PlainOperand(first) && PlainOperand(use) &&
            !_assembler.HasReturnAddressInRange(first.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(first.Offset, end);
    }
}
