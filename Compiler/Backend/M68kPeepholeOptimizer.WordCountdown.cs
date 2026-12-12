namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // MOVEQ #0,Dn / CMPI.L #count,Dn / BGE exit / body / ADDQ.L #1,Dn / BRA compare.
    // DBRA only updates the low word. A positive trip count through 65536
    // fits exactly when seeded with count - 1 and entered at the first move.
    private bool TryFoldCountedLoop(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 0; i + 6 < code.Count; i++)
        {
            var init = code[i];
            if ((init.Opcode & 0xF1FF) != 0x7000 || init.Length != 2) continue;
            int counter = init.Opcode >> 9 & 7;
            var compare = code[i + 1];
            var test = code[i + 2];
            if (compare.Opcode != (0x0C80 | counter) || compare.Length != 6 ||
                compare.ExtensionLong is 0 or > 65536 ||
                test.Kind != M68kInstructionKind.ConditionalBranch ||
                (test.Opcode & 0xFF00) is not (0x6C00 or 0x6400) ||
                test.TargetOffset is not { } exit || exit <= test.Offset + test.Length ||
                !TryGetBranch(test.Offset, out _)) continue;

            int end = InstructionIndexAtOrAfter(code, exit);
            if (end < i + 6 || end == code.Count || code[end].Offset != exit ||
                !dataflow.TryGetFacts(exit, out var after) ||
                after.LiveConditionsBefore != M68kConditionCodeSet.None) continue;
            var add = code[end - 2];
            var back = code[end - 1];
            int body = code[i + 3].Offset;
            if (add.Opcode != (0x5280 | counter) || add.Length != 2 ||
                back.Kind != M68kInstructionKind.UnconditionalBranch || (back.Opcode & 0xFF00) != 0x6000 ||
                back.TargetOffset != compare.Offset || !TryGetBranch(back.Offset, out var branch) ||
                body - (add.Offset + 2) < short.MinValue ||
                !IsIndependentLoopBody(code, i, end, counter, dataflow) ||
                !HasSingleLoopEntry(init.Offset, exit, branch)) continue;

            int count = (int)compare.ExtensionLong;
            bool restore = (after.LiveDataBefore & (1 << counter)) != 0;
            int setupBytes = count <= 128 ? 2 : 4;
            int restoreBytes = !restore ? 0 : count <= 127 ? 2 : 6;
            // Even two relaxed short branches take 14 bytes with the original
            // compare, initialization and increment. The replacement uses at
            // most 14, with only DBRA executed on each iteration.
            int branchIndex = _buffer.Branches.IndexOf(branch);
            MoveLabelsToOffset(add.Offset, exit, add.Offset);
            int delta = 4 + restoreBytes - (exit - add.Offset);
            if (delta > 0) _buffer.InsertBytes(back.Offset, delta);
            if (delta < 0) _buffer.RemoveBytes(add.Offset, -delta);
            _buffer.Branches[branchIndex] = new BranchFixup(add.Offset, branch.Target);
            _buffer.WriteWord(add.Offset, 0x51C8 | counter);
            _buffer.WriteWord(add.Offset + 2, 0);
            if (restoreBytes == 2) _buffer.WriteWord(add.Offset + 4, init.Opcode | count);
            if (restoreBytes == 6)
            {
                _buffer.WriteWord(add.Offset + 4, 0x203C | counter << 9);
                _buffer.WriteWord(add.Offset + 6, count >> 16);
                _buffer.WriteWord(add.Offset + 8, count);
            }

            MoveLabelsToOffset(compare.Offset, body, body);
            _buffer.RemoveBytes(init.Offset + setupBytes, body - init.Offset - setupBytes);
            if (setupBytes == 2) _buffer.WriteWord(init.Offset, init.Opcode | (count - 1));
            else
            {
                _buffer.WriteWord(init.Offset, 0x303C | counter << 9);
                _buffer.WriteWord(init.Offset + 2, count - 1);
            }
            return true;
        }
        return false;
    }

    private bool IsIndependentLoopBody(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int end, int counter, M68kInstructionDataflow dataflow)
    {
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset ||
                HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i < start + 3 || i >= end - 2) continue;
            if (op.Kind != M68kInstructionKind.Normal || !IsCountedLoopInstruction(op.Opcode) ||
                !dataflow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << counter)) != 0 ||
                ((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & 0x80) != 0) return false;
        }
        return true;
    }

    private static bool IsCountedLoopInstruction(ushort opcode)
    {
        // DBRA preserves the body's flags instead of recomputing them at the
        // header. Admit only operations independent of incoming CCR, including
        // X. Exclude indexed operands and any PC-relative address.
        int mode = opcode >> 3 & 7;
        if ((opcode >> 12) is 1 or 2 or 3) return mode <= 5 && (opcode >> 6 & 7) <= 5;
        if ((opcode & 0xF100) == 0x7000) return true; // MOVEQ
        if ((opcode & 0xFFF8) is 0x4840 or 0x0240) return true; // SWAP, ANDI.W #n,Dn
        if ((opcode & 0xF1C0) is 0xD0C0 or 0x90C0) return mode is 0 or 2 or 3 or 5; // ADDA/SUBA.W
        if ((opcode & 0xF1C0) is 0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xD1C0 or 0x91C0)
            return mode <= 5; // ADD/SUB/AND/OR/ADDA/SUBA.L <ea>,Rn
        if ((opcode & 0xF1F8) == 0xB180) return true; // EOR.L Dn,Dm
        if ((opcode & 0xF0F8) == 0x5080) return true; // ADDQ/SUBQ.L #n,Dn
        if ((opcode & 0xFFF8) is 0x0080 or 0x0280 or 0x0480 or 0x0680 or 0x0A80)
            return true; // ORI/ANDI/SUBI/ADDI/EORI.L #n,Dn
        // Immediate long shifts and rotates, excluding rotate through extend.
        return (opcode & 0xF0E0) == 0xE080 && (opcode & 0x18) != 0x10;
    }

    private bool HasSingleLoopEntry(int start, int exit, BranchFixup back)
    {
        bool Interior(string label) => _buffer.Labels.TryGetValue(label, out int at) && at > start && at < exit;
        // Keep independently named entries stable even without local callers.
        // IL positions and allocated block boundaries are compiler markers.
        IEnumerable<string> names = _assembler.AnalysisLabelNames ?? (IEnumerable<string>)_buffer.Labels.Keys;
        foreach (var name in names)
        {
            if (name == back.Target || !Interior(name)) continue;
            if (!name.StartsWith("method:", StringComparison.Ordinal) ||
                !(name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal)))
                return false;
        }
        // Only the original back edge may enter the comparison. Also protect
        // label-plus-addend references spanning any part of the shortened loop.
        var entries = _addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer);
        return !entries.BlocksReplacement(start, exit) &&
            !_assembler.HasReturnAddressInRange(start + 1, exit) &&
            !_buffer.Branches.Any(b => b != back && Interior(b.Target)) &&
            !_buffer.PcRelative.Any(p => Interior(p.Target) ||
                p.DisplacementOffset >= start && p.DisplacementOffset < exit) &&
            !_buffer.InstructionEffectOverrides.Values.Any(e => e.IndirectBranchTargets?.Any(Interior) == true);
    }

    private bool TryFoldWordCountdown(M68kInstructionDataflow dataflow)
    {
        var instructions = ExecutableCandidates(dataflow);
        for (int i = 0; i + 2 < instructions.Count; i++)
        {
            var decrement = instructions[i]; var constant = instructions[i + 1];
            bool immediate = constant.Length == 4 && (constant.Opcode & 0xFFF8) == 0x0C40 &&
                _buffer.ReadWord(constant.Offset + 2) == 0xFFFF;
            if (!immediate && i + 3 >= instructions.Count) continue;
            var compare = immediate ? constant : instructions[i + 2];
            var branch = instructions[i + (immediate ? 2 : 3)];
            int counter = decrement.Opcode & 7, scratch = (constant.Opcode >> 9) & 7;
            if (decrement.Length != 2 || (decrement.Opcode & 0xFFF8) != 0x5340 ||
                constant.Offset != decrement.Offset + 2 ||
                (immediate ? (compare.Opcode & 7) != counter :
                    constant.Length != 6 || (constant.Opcode & 0xF1FF) != 0x203C ||
                    _buffer.ReadLong(constant.Offset + 2) != 0xFFFF ||
                    compare.Offset != constant.Offset + 6 || compare.Length != 2 ||
                    compare.Opcode != (0xB040 | (counter << 9) | scratch) || counter == scratch) ||
                branch.Offset != compare.Offset + compare.Length || branch.Kind != M68kInstructionKind.ConditionalBranch ||
                (branch.Opcode & 0xFF00) != 0x6600 || branch.Length is not (2 or 4) ||
                branch.TargetOffset is not { } target || target > decrement.Offset ||
                target - (decrement.Offset + 2) < short.MinValue ||
                !TryGetBranch(branch.Offset, out _) ||
                !CanFoldAcrossUnreferencedIlLabels(decrement.Offset, branch.Offset + branch.Length, true) ||
                IsReferencedLabelAt(constant.Offset) || IsReferencedLabelAt(compare.Offset) || IsReferencedLabelAt(branch.Offset) ||
                _assembler.TryGetInstructionEffects(decrement.Offset, out _) ||
                _assembler.TryGetInstructionEffects(constant.Offset, out _) ||
                _assembler.TryGetInstructionEffects(compare.Offset, out _) ||
                _assembler.TryGetInstructionEffects(branch.Offset, out _) ||
                !dataflow.TryGetFacts(branch.Offset, out var facts) ||
                facts.LiveConditionsAfter != M68kConditionCodeSet.None ||
                (!immediate && (facts.LiveDataAfter & (1 << scratch)) != 0)) continue;
            // ushort decrement wraps exactly like DBRA's low-word update. Only
            // the -1 sentinel is recognized; this is not a 32-bit trip-count guess.
            RelocateLabels(constant.Offset, decrement.Offset);
            RelocateLabels(compare.Offset, decrement.Offset);
            RelocateLabels(branch.Offset, decrement.Offset);
            _buffer.RemoveBytes(decrement.Offset, branch.Offset - decrement.Offset);
            if (branch.Length == 2) _buffer.InsertBytes(decrement.Offset + 2, 2);
            _buffer.WriteWord(decrement.Offset, 0x51C8 | counter);
            _buffer.WriteWord(decrement.Offset + 2, 0);
            return true;
        }
        return false;
    }
}
