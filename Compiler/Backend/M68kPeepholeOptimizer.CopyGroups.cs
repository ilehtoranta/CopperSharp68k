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
            // A long ALU memory source has the same effective-address
            // field as MOVE. Keep the operation and its flag effects intact.
            bool arithmetic = (move.Opcode & 0xF1F8) is 0x8090 or 0x9090 or 0xB090 or 0xC090 or 0xD090;
            int width = arithmetic ? 4 : (move.Opcode >> 12) switch { 1 => 1, 2 => 4, 3 => 2, _ => 0 };
            if (width == 0 || move.Length != 2) continue;
            int source = move.Opcode >> 3 & 7, destination = move.Opcode >> 6 & 7;
            int registerMode = width == 1 ? 0 : 1;
            bool load = arithmetic || source == 2 && destination <= registerMode;
            bool store = destination == 2 && source <= registerMode;
            int address = load ? move.Opcode & 7 : move.Opcode >> 9 & 7;
            if (!(load || store) || address == 7 ||
                load && destination == 1 && (move.Opcode >> 9 & 7) == address ||
                store && source == 1 && (move.Opcode & 7) == address || !Plain(move)) continue;

            if (Fold(1) || Fold(-1)) return true;

            bool Fold(int direction)
            {
                bool reverse = direction < 0;
                // MOVE.L Dn,-(An) writes the low word first on 68000.
                // Keep the original bus transactions even for unmarked memory.
                if (reverse && store && width == 4 && _cpu == M68kCpuTarget.M68000) return false;
                for (int distance = 1; distance <= 4; distance++)
                {
                    int j = n + direction * distance;
                    if ((uint)j >= (uint)code.Count) break;
                    var op = code[j];
                    if (!Plain(op)) break;
                    if (op.Length == 2 && op.Opcode == ((reverse ? 0x5188 : 0x5088) | width << 9 | address) ||
                        op.Length == 4 && op.Opcode == (0x41E8 | address << 9 | address) &&
                        unchecked((short)op.ExtensionWord) == direction * width)
                    {
                        int start = Math.Min(move.Offset, op.Offset);
                        int end = Math.Max(move.Offset + 2, op.Offset + op.Length);
                        if (_assembler.HasReturnAddressInRange(start + 1, end) ||
                            !CanFoldAcrossUnreferencedIlLabels(start, end)) break;
                        // Mode 2 becomes 3 (postincrement) or 4 (predecrement).
                        // ADDQ/SUBQ on An and LEA leave the flags unchanged.
                        int delta = (reverse ? 2 : 1) << (load ? 3 : 6);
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

        bool Plain(M68kEmittedInstruction op) => op.IsDecoded && op.Kind == M68kInstructionKind.Normal &&
            !HasInternalLabel(op) && !HasAddressFixup(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _);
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
