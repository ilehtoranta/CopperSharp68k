/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private static int ReverseComparisonCondition(int condition) => condition switch
    {
        2 => 5, 3 => 4, 4 => 3, 5 => 2, 6 or 7 => condition,
        12 => 15, 13 => 14, 14 => 13, 15 => 12, _ => -1
    };

    // Swapping CMP operands preserves X and Z. Rewrite one relational
    // consumer only when no other user observes the changed N, V or C.
    private bool TryReverseConsumer(M68kEmittedInstruction compare, M68kEmittedInstruction use,
        M68kInstructionDataflow flow, out int replacement) =>
        TryChangeCondition(compare, use, flow, ReverseComparisonCondition(use.Opcode >> 8 & 15),
            M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry,
            out replacement);

    private bool TryChangeCondition(M68kEmittedInstruction test, M68kEmittedInstruction use,
        M68kInstructionDataflow flow, int condition, M68kConditionCodeSet changed, out int replacement)
    {
        replacement = 0;
        if (condition < 0 || use.Offset != test.Offset + test.Length ||
            !use.IsDecoded || HasInternalLabel(use) || HasAddressFixup(use) ||
            _assembler.TryGetInstructionEffects(use.Offset, out _) ||
            !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & changed) != 0 ||
            !CanFoldAcrossUnreferencedIlLabels(test.Offset, use.Offset + use.Length) ||
            _assembler.HasReturnAddressInRange(test.Offset + 1, use.Offset + use.Length)) return false;
        if (use.Kind == M68kInstructionKind.ConditionalBranch)
        {
            if ((use.Opcode & 0xF000) != 0x6000 || !TryGetBranch(use.Offset, out _)) return false;
        }
        else if (use.Kind != M68kInstructionKind.Normal || (use.Opcode & 0xF0F8) != 0x50C0) return false;
        replacement = (use.Opcode & 0xF0FF) | condition << 8;
        return true;
    }

    private bool TryReverseMemoryComparison(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int size)
    {
        var load = code[i];
        var compare = code[i + 1];
        int other = compare.Opcode & 7;
        if (i + 2 >= code.Count || other == temp ||
            compare.Opcode != (0xB000 | temp << 9 | size << 6 | other) ||
            !CanFoldOperands(load, compare) || !flow.TryGetFacts(compare.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 ||
            !TryReverseConsumer(compare, code[i + 2], flow, out int replacement) ||
            !CanFoldAcrossUnreferencedIlLabels(load.Offset, code[i + 2].Offset + code[i + 2].Length)) return false;

        // Only the opcode changes at the read. Keep its displacement and
        // predecrement/postincrement, and the original branch fixup.
        _buffer.WriteWord(load.Offset, 0xB000 | other << 9 | size << 6 | (load.Opcode & 63));
        _buffer.WriteWord(code[i + 2].Offset, replacement);
        MoveLabelsToOffset(compare.Offset, code[i + 2].Offset, load.Offset);
        _buffer.RemoveBytes(compare.Offset, compare.Length);
        return true;
    }

    // A branch can use one relation and leave the same comparison available
    // for a different relation in a successor. Check every incoming path.
    private bool TryReuseComparisonFlags(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var test = code[i];
            bool registers = (test.Opcode & 0xF1F8) is 0xB000 or 0xB040 or 0xB080;
            if (!registers && (test.Opcode & 0xFFF8) is not (0x0C00 or 0x0C40 or 0x0C80)) continue;
            if (!test.IsDecoded || test.Kind != M68kInstructionKind.Normal ||
                HasInternalLabel(test) || HasAddressFixup(test) ||
                _assembler.TryGetInstructionEffects(test.Offset, out _) ||
                !dataflow.TryGetFacts(test.Offset, out var facts)) continue;
            var needed = facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend;
            if (needed == M68kConditionCodeSet.None) continue;
            int budget = 16;
            bool reverse = false, sawSwapped = false;
            if (!AvailableAt(i))
            {
                if (!sawSwapped || !TryReverseConsumer(test, code[i + 1], dataflow, out int replacement))
                    continue;
                // Require the same orientation along every edge. The new
                // predicate can also read Z where the original used only C.
                budget = 16;
                reverse = true;
                needed = M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend;
                if (!AvailableAt(i)) continue;
                _buffer.WriteWord(code[i + 1].Offset, replacement);
            }
            MoveLabelsToOffset(test.Offset, test.Offset + test.Length, test.Offset + test.Length);
            _buffer.RemoveBytes(test.Offset, test.Length);
            return true;

            // MOVE.x original,tmp / SUB.x rhs,tmp sets the same NZVC as
            // CMP.x rhs,original. CMP leaves X intact. Both inputs must
            // still be available, including along every incoming edge.
            bool MatchesDifference(int previous, M68kEmittedInstruction sub)
            {
                if (previous == 0 || (sub.Opcode & 0xC0) != (test.Opcode & 0xC0)) return false;
                int original = registers ? test.Opcode >> 9 & 7 : test.Opcode & 7;
                int temp = registers ? sub.Opcode >> 9 & 7 : sub.Opcode & 7;
                if (temp == original) return false;
                if (registers)
                {
                    if ((sub.Opcode & 0xF13F) != (0x9000 | (test.Opcode & 7)) ||
                        temp == (test.Opcode & 7)) return false;
                }
                else if ((sub.Opcode & 0xFF38) != 0x0400 || sub.Length != test.Length ||
                    (sub.Length == 6 ? sub.ExtensionLong != test.ExtensionLong :
                        sub.ExtensionWord != test.ExtensionWord)) return false;
                var copy = code[previous - 1];
                int move = (test.Opcode & 0xC0) switch { 0 => 0x1000, 64 => 0x3000, _ => 0x2000 };
                return copy.Opcode == (move | temp << 9 | original) &&
                    dataflow.PredecessorsOf(previous) is [var pred] && pred == previous - 1 &&
                    CanFoldOperands(copy, sub);
            }

            bool AvailableAt(int index)
            {
                var incoming = dataflow.PredecessorsOf(index);
                if (index == 0 || incoming.Count == 0) return false;
                foreach (int previous in incoming)
                {
                    if (--budget < 0 || previous >= index) return false;
                    var op = code[previous];
                    if (!op.IsDecoded || HasAddressFixup(op) || HasInternalLabel(op) ||
                        _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                    if (!reverse && op.Opcode == test.Opcode && op.Length == test.Length &&
                        (registers || (test.Length == 6 ? op.ExtensionLong == test.ExtensionLong :
                            op.ExtensionWord == test.ExtensionWord))) continue;
                    if (!reverse && MatchesDifference(previous, op)) continue;
                    if (registers &&
                        op.Opcode == ((test.Opcode & 0xF1F8) | (test.Opcode & 7) << 9 | (test.Opcode >> 9 & 7)))
                    {
                        if (reverse || needed == M68kConditionCodeSet.Zero) continue;
                        sawSwapped = true;
                        return false;
                    }
                    if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                    {
                        if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
                    }
                    else if (op.Kind != M68kInstructionKind.Normal) return false;
                    if (!dataflow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier ||
                        (prior.Effects.DefinesData & facts.Effects.UsesData) != 0 ||
                        (prior.Effects.WritesConditions & needed) != 0 || !AvailableAt(previous)) return false;
                }
                return HasOnlyLocalEntries(code[index], code, incoming);
            }
        }
        return false;
    }

    private bool HasOnlyLocalEntries(M68kEmittedInstruction op,
        IReadOnlyList<M68kEmittedInstruction> code, IReadOnlyList<int> incoming)
    {
        int at = op.Offset, end = at + op.Length;
        var entries = _addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer);
        if (entries.BlocksReplacement(at - 1, end) || _assembler.HasReturnAddressInRange(at, end)) return false;
        if (!_buffer.Labels.HasOffset(at)) return true;
        // Named entries, indirect destinations and branches from outside this
        // analysis range can arrive with independent register and flag values.
        bool Here(string name) => _buffer.Labels.TryGetValue(name, out int offset) && offset == at;
        foreach (var (name, offset) in _buffer.Labels)
            if (offset == at && (!name.StartsWith("method:", StringComparison.Ordinal) ||
                !(name.Contains(":IL_", StringComparison.Ordinal) || name.Contains(":BB", StringComparison.Ordinal))))
                return false;
        return !_buffer.Branches.Any(b => Here(b.Target) && !incoming.Any(p => code[p].Offset == b.OpcodeOffset)) &&
            !_buffer.PcRelative.Any(p => Here(p.Target)) &&
            !_buffer.InstructionEffectOverrides.Values.Any(e => e.IndirectBranchTargets?.Any(Here) == true);
    }
}
