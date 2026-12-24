/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Intersect physical registers carrying the requested value on every
    // incoming path. A bound on edges keeps the search local even at joins.
    private int KnownDataRegisters(IReadOnlyList<M68kEmittedInstruction> code, int index,
        M68kInstructionDataflow flow, uint? constant, int source = -1)
    {
        // For a register query the source always equals itself, even at
        // an unknown entry. No other equivalence crosses that boundary.
        int seed = source < 0 ? 0 : 1 << source;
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

                bool copy = (op.Opcode & 0xF1F8) == 0x2000;
                int input = 1 << (op.Opcode & 7), dest = 1 << (op.Opcode >> 9 & 7);
                int writes = facts.Effects.DefinesData;
                if ((writes & seed) != 0)
                {
                    // A partial write also invalidates every old alias.
                    common &= copy ? seed | input : seed;
                }
                else if (constant is uint value &&
                    ((op.Opcode & 0xF1FF) == 0x203C && op.Length == 6 && op.ExtensionLong == value ||
                     (op.Opcode & 0xF100) == 0x7000 && unchecked((uint)(sbyte)op.Opcode) == value))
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

    // The 020 defers loop alignment until after peephole optimization.
    // Saving one word can insert an executed NOP at the next header.
    private bool RisksLoopPadding(int end, int saved) =>
        _cpu == M68kCpuTarget.M68020 && (saved & 2) != 0 &&
        _assembler.HasRequestedAlignmentInRange(end, _assembler.GetAnalysisRange().End);

    private bool TryRemoveEqualDataCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        if (i == 0 || (op.Opcode & 0xF1F8) != 0x2000 || !PlainOperand(op) ||
            !flow.TryGetFacts(op.Offset, out var facts) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0) return false;
        int source = op.Opcode & 7, target = op.Opcode >> 9 & 7;
        if (source == target || (KnownDataRegisters(code, i, flow, null, source) & (1 << target)) == 0 ||
            RisksLoopPadding(op.Offset + op.Length, op.Length))
            return false;
        MoveLabelsToOffset(op.Offset, op.Offset + op.Length, op.Offset + op.Length);
        _buffer.RemoveBytes(op.Offset, op.Length);
        return true;
    }

    private bool TryReuseConstantRegister(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        if (i == 0 || op.Length != 6) return false;
        int kind = (op.Opcode & 0xFFF8) switch
        {
            0x0080 => 0x8080, // OR
            0x0280 => 0xC080, // AND
            0x0480 => 0x9080, // SUB
            0x0680 => 0xD080, // ADD
            0x0A80 => 0xB180, // EOR
            0x0C80 => 0xB080, // CMP
            _ => 0
        };
        if (kind == 0 || !PlainOperand(op) ||
            !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + op.Length) ||
            _assembler.HasReturnAddressInRange(op.Offset + 1, op.Offset + op.Length)) return false;
        int holders = KnownDataRegisters(code, i, flow, op.ExtensionLong);
        if (holders == 0) return false;
        int source = System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
        int target = op.Opcode & 7;
        int fields = kind == 0xB180 ? source << 9 | target : target << 9 | source;
        _buffer.WriteWord(op.Offset, kind | fields);
        _buffer.RemoveBytes(op.Offset + 2, 4);
        return true;
    }
}
