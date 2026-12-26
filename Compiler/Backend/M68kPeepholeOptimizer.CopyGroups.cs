/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldPostincrementCopy(M68kInstructionDataflow dataflow)
    {
        var instructions = dataflow.Instructions;
        for (var n = 0; n + 1 < instructions.Count; n++)
        {
            var load = instructions[n]; var store = instructions[n + 1];
            var temporary = load.Opcode >> 9 & 7;
            if (!load.IsDecoded || !store.IsDecoded || load.Length != 2 || store.Length != 2 ||
                (load.Opcode >> 12) is not (1 or 2 or 3) || (load.Opcode >> 12) != (store.Opcode >> 12) ||
                (load.Opcode & 0x01F8) != 0x0018 || (store.Opcode & 0x01F8) != 0x00C0 ||
                (store.Opcode & 7) != temporary || store.Offset != load.Offset + 2 ||
                (load.Opcode & 7) == 7 || (store.Opcode >> 9 & 7) == 7 ||
                (load.Opcode & 7) == (store.Opcode >> 9 & 7) ||
                !CanFoldAcrossUnreferencedIlLabels(load.Offset, store.Offset + 2) ||
                HasInternalLabel(load) || HasInternalLabel(store) || HasAddressFixup(load) || HasAddressFixup(store) ||
                _assembler.TryGetInstructionEffects(load.Offset, out _) || _assembler.TryGetInstructionEffects(store.Offset, out _) ||
                !dataflow.TryGetFacts(store.Offset, out var facts) || (facts.LiveDataAfter & (1 << temporary)) != 0) continue;
            // The combined MOVE reads and advances its source before writing
            // and advancing its destination. Its final CCR matches the store;
            // only the dead temporary definition is removed.
            MoveLabelsToOffset(store.Offset, store.Offset + 2, load.Offset);
            _buffer.WriteWord(load.Offset, (ushort)((store.Opcode & 0xFFC0) | (load.Opcode & 0x3F)));
            _buffer.RemoveBytes(store.Offset, 2);
            return true;
        }
        return false;
    }

    private bool TryFoldMemoryPointerAdvance(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int n = 0; n < code.Count; n++)
        {
            var move = code[n];
            int width = IndirectAccessWidth(move.Opcode, out bool moveStore, out bool writes);
            // The 040 model performs an extra read for auto-updating CLR.
            // Keep the plain write and address adjustment in that case.
            if (width == 0 || _cpu == M68kCpuTarget.M68040 && (move.Opcode & 0xFF00) == 0x4200) continue;
            int address = moveStore ? move.Opcode >> 9 & 7 : move.Opcode & 7;
            if (address == 7 || !PlainOperand(move)) continue;

            if (Fold(1) || Fold(-1)) return true;

            bool Fold(int direction)
            {
                bool reverse = direction < 0;
                // The models can split predecrement writes into low and high
                // words. Keep the original transaction even for unmarked memory.
                if (reverse && writes && width == 4 &&
                    (_cpu == M68kCpuTarget.M68000 || !moveStore && _cpu != M68kCpuTarget.M68020))
                    return false;
                for (int distance = 1; distance <= 4; distance++)
                {
                    int j = n + direction * distance;
                    if ((uint)j >= (uint)code.Count) break;
                    var op = code[j];
                    var adjacent = code[j - direction];
                    if (!PlainOperand(op) || (reverse ? op.Offset + op.Length != adjacent.Offset :
                        adjacent.Offset + adjacent.Length != op.Offset)) break;
                    if (TryGetAddressAdjustment(op.Offset, out var adjustment) &&
                        adjustment.Register == address && adjustment.Length == op.Length &&
                        adjustment.Displacement == direction * width)
                    {
                        int start = Math.Min(move.Offset, op.Offset);
                        int end = Math.Max(move.Offset + move.Length, op.Offset + op.Length);
                        if (_assembler.HasReturnAddressInRange(start + 1, end) ||
                            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
                            RisksLoopPadding(end, op.Length) ||
                            !CanFoldAcrossUnreferencedIlLabels(start, end)) break;
                        // Mode 2 becomes 3 (postincrement) or 4 (predecrement).
                        // ADDQ/SUBQ on An and LEA leave the flags unchanged.
                        int delta = (reverse ? 2 : 1) << (moveStore ? 6 : 3);
                        _buffer.WriteWord(move.Offset, move.Opcode + delta);
                        MoveLabelsToOffset(op.Offset, op.Offset + op.Length, reverse ? op.Offset + op.Length : move.Offset);
                        _buffer.RemoveBytes(op.Offset, op.Length);
                        return true;
                    }
                    // Only cross non-faulting register operations. In particular,
                    // a second memory access could observe a different An on a fault.
                    if (op.Length != 2 || !dataflow.TryGetFacts(op.Offset, out var facts) ||
                        facts.Effects.IsBarrier || facts.Effects.ReadsMemory != M68kMemorySet.None ||
                        facts.Effects.WritesMemory != M68kMemorySet.None ||
                        ((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & (1 << address)) != 0 ||
                        (op.Opcode & 0xF1F8) is not (0x2000 or 0xB180 or 0xD080 or 0x9080 or 0xC080 or
                            0x8080 or 0xB080 or 0x5080 or 0x5180 or 0x5088 or 0x5188)) break;
                }
                return false;
            }
        }
        return false;
    }

    // Only MOVE encodes the destination EA in the upper field. All other
    // accepted instructions have a single (An) operand in the low field.
    private static int IndirectAccessWidth(int op, out bool moveStore, out bool writes)
    {
        moveStore = writes = false;
        int family = op >> 12, mode = op >> 3 & 7;
        if (family is 1 or 2 or 3)
        {
            int destination = op >> 6 & 7;
            int registerMode = family == 1 ? 0 : 1;
            moveStore = writes = destination == 2 && (mode <= registerMode || (op & 63) == 0x3C);
            if (!moveStore && (mode != 2 || destination > registerMode)) return 0;
            // Do not change the order in which the other operand sees An.
            if ((moveStore ? mode : destination) == 1 && (op >> 9 & 7) == (op & 7)) return 0;
            return family == 1 ? 1 : family == 3 ? 2 : 4;
        }
        if (mode != 2) return 0;
        if ((op & 0xFFC0) == 0x0800) return 1; // BTST #bit,(An)
        int size = op >> 6 & 3;
        if (size == 3)
        {
            if (family == 12) return 2; // MULU/MULS.W
            int other = op >> 9 & 7;
            if (family is not (9 or 11 or 13) || other == 7 || other == (op & 7)) return 0;
            return (op & 0x100) == 0 ? 2 : 4; // SUBA/CMPA/ADDA
        }
        if (family is 8 or 9 or 11 or 12 or 13) writes = (op & 0x100) != 0;
        else if ((op & 0xFF00) is 0x0C00 or 0x4A00) writes = false; // CMPI, TST
        else if (family == 5 || (op & 0xFF00) is 0x4200 or 0x4400 or 0x4600) writes = true;
        else return 0;
        return 1 << size;
    }

    private bool TryGroupLoadedLongMemoryCopy(M68kInstructionDataflow dataflow)
    {
        if (_assembler.GeneratedCodeSizeOptions?.CompactGuestMemory != true) return false;
        var instructions = dataflow.Instructions;
        for (var start = 0; start + 5 < instructions.Count; start++)
        {
            var first = instructions[start];
            if (!TryLoad(first, out var source, out var sourceOffset, out _)) continue;
            var count = 0;
            ushort temporaries = 0;
            while (start + count < instructions.Count && count < 8 &&
                TryLoad(instructions[start + count], out var nextSource, out var offset, out var temporary) &&
                nextSource == source && offset == sourceOffset + count * 4 &&
                (temporaries & (1 << temporary)) == 0)
            {
                temporaries |= (ushort)(1 << temporary);
                count++;
            }
            if (count < 3 || start + count * 2 > instructions.Count || (temporaries & 0x8000) != 0 ||
                (temporaries & (1 << (source + 8))) != 0) continue;
            var store = instructions[start + count];
            if (!TryStore(store, out var destination, out var destinationOffset, out _) ||
                (temporaries & (1 << (destination + 8))) != 0) continue;
            var valid = true;
            for (var n = 0; n < count; n++)
            {
                TryLoad(instructions[start + n], out _, out _, out var temporary);
                if (!TryStore(instructions[start + count + n], out var nextDestination, out var offset, out var stored) ||
                    nextDestination != destination || offset != destinationOffset + n * 4 || stored != temporary)
                { valid = false; break; }
            }
            var last = instructions[start + count * 2 - 1];
            if (!valid || !GeneratedSizeEligible(first.Offset, last.Offset + last.Length) ||
                !CanFoldAcrossUnreferencedIlLabels(first.Offset, last.Offset + last.Length) ||
                !dataflow.TryGetFacts(last.Offset, out var facts) ||
                (facts.LiveDataAfter & (temporaries & 255)) != 0 ||
                (facts.LiveAddressAfter & (temporaries >> 8)) != 0 ||
                (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != M68kConditionCodeSet.None) continue;
            for (var n = 0; n < count * 2; n++)
            {
                var instruction = instructions[start + n];
                if (HasAddressFixup(instruction) || _assembler.TryGetInstructionEffects(instruction.Offset, out _) ||
                    HasInternalLabel(instruction) ||
                    n != 0 && instruction.Offset != instructions[start + n - 1].Offset + instructions[start + n - 1].Length)
                { valid = false; break; }
            }
            if (!valid) continue;

            // Keep scalar loads: MC68000 MOVEM loads perform an additional
            // source read. Permute only the original, dead temporaries into
            // MOVEM register order, then group their stores. This preserves
            // every memory access (including overlap) without a new register
            // or ABI clobber. NZVC must be dead; both sequences preserve X.
            var nextRegister = 0;
            for (var n = 0; n < count; n++)
            {
                while ((temporaries & (1 << nextRegister)) == 0) nextRegister++;
                var load = instructions[start + n];
                _buffer.WriteWord(load.Offset, (ushort)((load.Opcode & ~0x0FC0) |
                    (nextRegister & 7) << 9 | (nextRegister >> 3) << 6));
                nextRegister++;
            }
            MoveLabelsToOffset(store.Offset, last.Offset + last.Length, store.Offset);
            var end = WriteStoreMovem(store.Offset, destination, destinationOffset, temporaries);
            _buffer.RemoveBytes(end, last.Offset + last.Length - end);
            _assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.CompactGuestMemory), last.Offset + last.Length - end);
            return true;
        }
        return false;

        bool TryLoad(M68kEmittedInstruction instruction, out int address, out int offset, out int temporary)
        {
            address = instruction.Opcode & 7;
            offset = 0;
            temporary = (instruction.Opcode >> 9 & 7) + (instruction.Opcode >> 6 & 7) * 8;
            var mode = instruction.Opcode >> 3 & 7;
            if (!instruction.IsDecoded || (instruction.Opcode & 0xF000) != 0x2000 ||
                (instruction.Opcode >> 6 & 7) > 1 || mode is not (2 or 5) ||
                instruction.Length != (mode == 5 ? 4 : 2)) return false;
            if (mode == 5) offset = unchecked((short)instruction.ExtensionWord);
            return true;
        }

        bool TryStore(M68kEmittedInstruction instruction, out int address, out int offset, out int temporary)
        {
            address = instruction.Opcode >> 9 & 7;
            offset = 0;
            temporary = (instruction.Opcode & 7) + (instruction.Opcode >> 3 & 7) * 8;
            var mode = instruction.Opcode >> 6 & 7;
            if (!instruction.IsDecoded || (instruction.Opcode & 0xF000) != 0x2000 ||
                (instruction.Opcode >> 3 & 7) > 1 || mode is not (2 or 5) ||
                instruction.Length != (mode == 5 ? 4 : 2)) return false;
            if (mode == 5) offset = unchecked((short)instruction.ExtensionWord);
            return true;
        }

        int WriteStoreMovem(int at, int address, int offset, ushort mask)
        {
            _buffer.WriteWord(at, (ushort)(0x48C0 | (offset == 0 ? 2 : 5) << 3 | address));
            _buffer.WriteWord(at + 2, mask);
            if (offset == 0) return at + 4;
            _buffer.WriteWord(at + 4, unchecked((ushort)offset));
            return at + 6;
        }
    }
}
