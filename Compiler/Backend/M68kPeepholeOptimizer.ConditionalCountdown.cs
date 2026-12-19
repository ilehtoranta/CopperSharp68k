/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private bool TryFoldConditionalCountdown(M68kInstructionDataflow dataflow)
    {
        if (_cpu != M68kCpuTarget.M68000) return false;
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var stop = code[i];
            if (stop.Kind != M68kInstructionKind.ConditionalBranch || (stop.Opcode & 0xF000) != 0x6000 ||
                stop.TargetOffset is not { } target || target <= stop.Offset ||
                !TryGetBranch(stop.Offset, out var found)) continue;
            var next = code[i + 1];
            if ((next.Opcode & 0xFFF8) == 0x51C8 && next.Kind == M68kInstructionKind.Dbcc)
            {
                // Bcc found / DBRA repeat -> DBcc repeat / Bcc found.
                // A true condition skips the decrement. On exhaustion the
                // flags still distinguish a match from the last failed test.
                int end = next.Offset + 4;
                if (target < end || next.TargetOffset is not { } loop || loop >= stop.Offset ||
                    !TryGetBranch(next.Offset, out var repeat) || !TryInstructionAt(code, loop, out _) ||
                    !CanFoldCountdownBranches(stop, next)) continue;
                MoveLabelsToOffset(stop.Offset + 2, end, stop.Offset);
                _buffer.Branches.Remove(found);
                _buffer.Branches.Remove(repeat);
                EmitConditionalCountdown(stop.Offset, next.Opcode & 7, repeat, stop, found, target == end);
                if (target == end) _buffer.RemoveBytes(stop.Offset + 4, stop.Length);
                return true;
            }
            if ((next.Opcode & 0xFFF8) == 0x5280 && i + 4 < code.Count &&
                TryFoldIndexedSearch(code, i, dataflow, found)) return true;
        }
        return false;
    }

    private bool CanFoldCountdownBranches(M68kEmittedInstruction stop, M68kEmittedInstruction next)
    {
        int end = next.Offset + next.Length;
        return stop.IsDecoded && next.IsDecoded && stop.Offset + stop.Length == next.Offset &&
            next.Length == 4 && !HasAddressFixup(stop) && !HasAddressFixup(next) &&
            !_assembler.TryGetInstructionEffects(stop.Offset, out _) &&
            !_assembler.TryGetInstructionEffects(next.Offset, out _) &&
            !_assembler.HasReturnAddressInRange(stop.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(stop.Offset, end);
    }

    // MOVEQ #0,Dn / BRA test / indexed load / Bcc found / ADDQ / CMPI / BLT body
    private bool TryFoldIndexedSearch(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow dataflow, BranchFixup found)
    {
        var stop = code[i];
        var compare = code[i + 2];
        var back = code[i + 3];
        int exit = code[i + 4].Offset, counter = code[i + 1].Opcode & 7;
        if (compare.Opcode != (0x0C80 | counter) || compare.Length != 6 ||
            compare.ExtensionLong is 0 or > 65536 || (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500) ||
            back.TargetOffset is not { } body || body >= stop.Offset || !TryGetBranch(back.Offset, out var repeat) ||
            stop.TargetOffset is not { } match || match < exit || !TryInstructionAt(code, match, out _) ||
            !dataflow.TryGetFacts(exit, out var miss) || !dataflow.TryGetFacts(match, out var hit) ||
            (miss.LiveConditionsBefore | hit.LiveConditionsBefore) != M68kConditionCodeSet.None ||
            ((miss.LiveDataBefore | hit.LiveDataBefore) & (1 << counter)) != 0) return false;
        int first = InstructionIndexAtOrAfter(code, body);
        if (first < 2 || code[first].Offset != body) return false;
        var init = code[first - 2];
        var jump = code[first - 1];
        if (init.Opcode != (0x7000 | counter << 9) || jump.Kind != M68kInstructionKind.UnconditionalBranch ||
            (jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != compare.Offset ||
            !TryGetBranch(jump.Offset, out var initial) ||
            !HasSingleLoopEntry(init.Offset, exit, repeat, jump.Offset, back.Offset)) return false;
        for (int n = first - 2; n <= i + 3; n++)
        {
            var op = code[n];
            if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        var pointer = PlanPointerInduction(code, first, i, counter,
            (ushort)(miss.LiveAddressBefore | hit.LiveAddressBefore), dataflow);
        if (pointer is not { } plan || plan.End != stop.Offset ||
            (plan.Load >> 12) is not (1 or 2 or 3)) return false;
        // MOVE supplies NZVC directly. The original scaling shift may have
        // changed X, which neither exit observes.
        MoveLabelsToOffset(init.Offset + 2, exit, init.Offset);
        _buffer.Branches.Remove(initial);
        _buffer.Branches.Remove(found);
        _buffer.Branches.Remove(repeat);
        int at = init.Offset;
        int seed = (int)compare.ExtensionLong - 1;
        if (seed <= 127) Write(0x7000 | counter << 9 | seed);
        else { Write(0x303C | counter << 9); Write(seed); }
        if (plan.Initialize != 0) Write(plan.Initialize);
        _buffer.Labels[repeat.Target] = at;
        Write(plan.Load);
        EmitConditionalCountdown(at, counter, repeat, stop, found, match == exit);
        at += 4 + (match == exit ? 0 : stop.Length);
        _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    private void EmitConditionalCountdown(int at, int counter, BranchFixup repeat,
        M68kEmittedInstruction stop, BranchFixup found, bool sharedExit)
    {
        _buffer.WriteWord(at, 0x50C8 | (stop.Opcode & 0x0F00) | counter);
        _buffer.WriteWord(at + 2, 0);
        _buffer.Branches.Add(new BranchFixup(at, repeat.Target, CanRelaxToShort: false));
        if (sharedExit) return;
        _buffer.WriteWord(at + 4, stop.Opcode);
        if (stop.Length == 4) _buffer.WriteWord(at + 6, 0);
        _buffer.Branches.Add(found with { OpcodeOffset = at + 4 });
    }
}
