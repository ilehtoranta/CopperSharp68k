/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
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
