/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // A forward BRA skips the other arm. Redirect it to that arm's
    // identical suffix and delete the copy immediately before the BRA.
    // The branch preserves flags and neither path gains an instruction.
    private bool TryMergeBranchSuffix(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        var jump = code[i];
        if (i == 0 || (jump.Opcode & 0xFF00) != 0x6000 ||
            jump.Kind != M68kInstructionKind.UnconditionalBranch || !jump.IsDecoded ||
            jump.TargetOffset is not int target || target <= jump.Offset + jump.Length ||
            !TryGetBranch(jump.Offset, out var branch) || HasInternalLabel(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            !TryGetInstructionIndex(code, target, out int join) || join <= i + 2 ||
            code[i - 1].Offset + 2 != jump.Offset || code[join - 1].Offset + 2 != target)
            return false;

        int count = 0;
        while (count < 8 && count < i && join - count > i + 2)
        {
            var left = code[i - 1 - count];
            var right = code[join - 1 - count];
            int op = left.Opcode;
            if (op != right.Opcode || left.Length != 2 || right.Length != 2 ||
                left.Offset + 2 != code[i - count].Offset || right.Offset + 2 != code[join - count].Offset ||
                !PlainOperand(left) || !PlainOperand(right) ||
                ((op & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0x2000) &&
                 (op & 0xF0F8) is not (0x5080 or 0xE088) &&
                 (op & 0xFFF8) is not (0x4480 or 0x4680 or 0x4880 or 0x48C0))) break;
            count++;
        }
        if (count == 0) return false;
        int saved = count * 2, start = jump.Offset - saved, shared = target - saved;
        if (!CanFoldAcrossUnreferencedIlLabels(start - 1, jump.Offset + jump.Length) ||
            _assembler.HasReturnAddressInRange(start, jump.Offset + jump.Length) ||
            _assembler.HasRequestedAlignmentInRange(start, target) || RisksLoopPadding(target, saved) ||
            !CanReachControlFlowTarget(jump.Offset, shared)) return false;

        string label = $"generated:common-suffix:{shared:X}";
        if (_buffer.Labels.ContainsKey(label)) return false;
        _assembler.AddGeneratedBranchLabel(label, shared);
        _buffer.Branches[_buffer.Branches.IndexOf(branch)] = branch with { Target = label };
        _referencedLabelNames.Add(label);
        _unrelocatableLabelNames.Add(label);
        MoveLabelsToOffset(start, jump.Offset, jump.Offset);
        _buffer.RemoveBytes(start, saved);
        return true;
    }

    // Bcc over BRA becomes the inverse condition with the BRA target.
    // Require a short final displacement: widening the conditional can
    // penalize the new fall-through path. Before an aligned header plan
    // two such reductions together, counting both pairs at linked widths.
    private bool TryFoldBranchFallthrough(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (code[i].Kind != M68kInstructionKind.ConditionalBranch || !Candidate(i)) return false;
        int end = code[i + 2].Offset;
        if (_assembler.HasRequestedAlignmentInRange(end, _assembler.GetAnalysisRange().End))
        {
            int partner = -1;
            for (int j = i + 2; j <= i + 16 && j + 2 < code.Count; j++)
            {
                if (_assembler.HasRequestedAlignmentInRange(end, code[j].Offset + 1)) break;
                if (Candidate(j)) { partner = j; break; }
            }
            if (partner < 0) return false;
            Apply(partner);
        }
        Apply(i);
        return true;

        bool Candidate(int at)
        {
            if (at + 2 >= code.Count) return false;
            var test = code[at];
            var skip = code[at + 1];
            int after = code[at + 2].Offset;
            return test.Kind == M68kInstructionKind.ConditionalBranch &&
                (test.Opcode & 0xF000) == 0x6000 && (test.Opcode & 0x0E00) != 0 &&
                skip.Kind == M68kInstructionKind.UnconditionalBranch && (skip.Opcode & 0xFF00) == 0x6000 &&
                test.IsDecoded && skip.IsDecoded && test.Length is 2 or 4 && skip.Length is 2 or 4 &&
                test.Offset + test.Length == skip.Offset && skip.Offset + skip.Length == after &&
                test.TargetOffset == after && skip.TargetOffset is int target &&
                target - after is >= 2 and <= 126 && TryGetInstructionIndex(code, target, out _) &&
                TryGetBranch(test.Offset, out var first) && first.CanRelaxToShort && !first.PreferFastFallthrough &&
                TryGetBranch(skip.Offset, out var second) && second.CanRelaxToShort &&
                !HasInternalLabel(test) && !HasInternalLabel(skip) &&
                !_assembler.TryGetInstructionEffects(test.Offset, out _) &&
                !_assembler.TryGetInstructionEffects(skip.Offset, out _) &&
                !_assembler.HasRequestedAlignmentInRange(test.Offset + 1, target + 1) &&
                !_assembler.HasReturnAddressInRange(test.Offset + 1, after) &&
                CanFoldAcrossUnreferencedIlLabels(test.Offset, after);
        }

        void Apply(int at)
        {
            var test = code[at];
            var skip = code[at + 1];
            TryGetBranch(test.Offset, out var first);
            TryGetBranch(skip.Offset, out var second);
            _buffer.Branches[_buffer.Branches.IndexOf(first)] = first with { Target = second.Target };
            _buffer.Branches.Remove(second);
            _buffer.WriteWord(test.Offset, test.Opcode ^ 0x0100);
            MoveLabelsToOffset(skip.Offset, skip.Offset + skip.Length, test.Offset);
            _buffer.RemoveBytes(skip.Offset, skip.Length);
        }
    }

    // Move one identical, non-trapping register operation from both
    // successors to just before a register test. Revisit on the next
    // round if the successors still have a common prefix.
    private bool TryHoistBranchOperation(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var jump = code[i + 1];
        if (jump.Kind != M68kInstructionKind.ConditionalBranch || (jump.Opcode & 0xF000) != 0x6000 ||
            jump.TargetOffset is not int target || i + 3 >= code.Count ||
            !TryGetBranch(jump.Offset, out var branch)) return false;
        var test = code[i];
        var left = code[i + 2];
        if ((test.Opcode & 0xFF38) != 0x4A00 && (test.Opcode & 0xF138) != 0xB000 ||
            (test.Opcode & 0xC0) == 0xC0 || !PlainOperand(test) ||
            !jump.IsDecoded || HasInternalLabel(jump) || HasAddressFixup(jump) ||
            _assembler.TryGetInstructionEffects(jump.Offset, out _) ||
            test.Offset + test.Length != jump.Offset || jump.Offset + jump.Length != left.Offset ||
            target <= left.Offset || !TryGetInstructionIndex(code, target, out int other) ||
            other + 1 >= code.Count) return false;

        var right = code[other];
        int op = left.Opcode;
        if (op != right.Opcode || left.Length != 2 || right.Length != 2 ||
            !PlainOperand(left) || !PlainOperand(right) ||
            ((op & 0xF0F8) != 0x5080 && (op & 0xF1F8) is not
                (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0x2000) &&
             (op & 0xFFF8) is not (0x4480 or 0x4680))) return false;

        int end = right.Offset + 2;
        if (!flow.TryGetFacts(test.Offset, out var predicate) ||
            !flow.TryGetFacts(left.Offset, out var a) || !flow.TryGetFacts(right.Offset, out var b) ||
            (predicate.Effects.UsesData & a.Effects.DefinesData) != 0 ||
            // TST and CMP preserve X but overwrite the operation's NZVC.
            ((a.LiveConditionsAfter | b.LiveConditionsAfter) & predicate.Effects.WritesConditions) != 0 ||
            flow.PredecessorsOf(i + 2) is not [var l] || l != i + 1 ||
            flow.PredecessorsOf(other) is not [var r] || r != i + 1 ||
            !HasOnlyLocalEntries(right, code, flow.PredecessorsOf(other)) ||
            !HasSingleLoopEntry(test.Offset, end, branch, jump.Offset, jump.Offset) ||
            _assembler.HasRequestedAlignmentInRange(test.Offset + 1, end) || RisksLoopPadding(end, 2))
            return false;

        MoveLabelsToOffset(right.Offset, end, end);
        _buffer.RemoveBytes(right.Offset, 2);
        MoveLabelsToOffset(left.Offset, left.Offset + 2, left.Offset + 2);
        _buffer.RemoveBytes(left.Offset, 2);
        _buffer.InsertBytes(test.Offset, 2);
        _buffer.WriteWord(test.Offset, op);
        return true;
    }
}
