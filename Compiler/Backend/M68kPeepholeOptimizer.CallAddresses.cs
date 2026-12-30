/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Keep the address dependency during cursor selection. Late copy
    // and address folding can see that SUBA.L An,An sets An to zero.
    // SUBA.W would sign-extend the low word instead.
    private bool ClearsAddress(M68kEmittedInstruction op, int reg) =>
        reg != 7 && op.Opcode == (0x91C8 | reg << 9 | reg) && PlainOperand(op);

    private bool AddressClearedBeforeUse(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int reg)
    {
        for (int p = i + 1; p < code.Count && p <= i + 5; p++)
        {
            var op = code[p];
            if (op.Offset != code[p - 1].Offset + code[p - 1].Length || !PlainOperand(op) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if (ClearsAddress(op, reg)) return true;
            if (((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & (1 << reg)) != 0) return false;
        }
        return false;
    }

    // Some native argument lists alternate values with the same tag.
    // Use a dead scratch and preserve the original stack order. When
    // MOVEM is profitable, the tag has to be the lower register.
    // The setup load leaves the flags of the last tag push in place.
    private bool TrySharePushedTag(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 3 >= code.Count || code[i + 1].Opcode != 0x2F3C ||
            code[i + 3].Opcode != 0x2F3C) return false;
        uint literal = code[i + 1].ExtensionLong;
        int n = i, used = 0, highest = 0;
        for (; n + 1 < code.Count && n - i < 32; n += 2)
        {
            var push = code[n];
            var tag = code[n + 1];
            if ((push.Opcode & 0xFFF0) != 0x2F00 || (push.Opcode & 15) == 15 ||
                push.Length != 2 || tag.Opcode != 0x2F3C || tag.Length != 6 ||
                tag.ExtensionLong != literal || !PlainOperand(push) || !PlainOperand(tag)) break;
            int value = push.Opcode & 15;
            used |= 1 << value;
            highest = Math.Max(highest, value);
        }
        if (n - i < 4 || !flow.TryGetFacts(code[n - 1].Offset, out var endFacts)) return false;
        // A data value in D0 can join the preceding pair as a
        // slower three-register MOVEM on the 020. For a run of
        // data-register values, an address scratch prevents this.
        int unavailable = used | endFacts.LiveDataAfter | endFacts.LiveAddressAfter << 8;
        int reg;
        if ((unavailable & 1) == 0) reg = 0;
        else if ((unavailable & 2) == 0 && (_cpu != M68kCpuTarget.M68020 || (used & 1) == 0)) reg = 1;
        else if (_cpu == M68kCpuTarget.M68020 && highest < 8 && (unavailable & 0x300) != 0x300)
            reg = (unavailable & 0x100) == 0 ? 8 : 9;
        else return false;

        int start = code[i].Offset, end = code[n - 1].Offset + 6;
        int size = 6 + (n - i) * 2;
        if (RisksLoopPadding(end, end - start - size) ||
            !CanRewriteRegisterWindow(code, i, n - 1, flow) ||
            !CanFoldAcrossUnreferencedIlLabels(start, end, allowUnreferencedMarkers: true)) return false;
        // The extra load must replace at least one instruction on
        // the 040 and 060. On the 020 a pair of pushes costs less than
        // a two-register MOVEM, even when both encodings fit.
        if (_cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 && highest < reg) return false;
        MoveLabelsToOffset(start + 1, end, start);
        _buffer.WriteWord(start, (reg < 8 ? 0x203C : 0x207C) | (reg & 7) << 9);
        _buffer.WriteWord(start + 2, (ushort)(literal >> 16));
        _buffer.WriteWord(start + 4, (ushort)literal);
        int pos = start + 6;
        for (int j = i; j < n; j += 2, pos += 4)
        {
            int value = code[j].Opcode & 15;
            if (_cpu == M68kCpuTarget.M68020 || value < reg)
            {
                _buffer.WriteWord(pos, 0x2F00 | value);
                _buffer.WriteWord(pos + 2, 0x2F00 | reg);
            }
            else
            {
                _buffer.WriteWord(pos, 0x48E7);
                _buffer.WriteWord(pos + 2, 0x8000 >> reg | 0x8000 >> value);
            }
        }
        _buffer.RemoveBytes(pos, end - pos);
        return true;
    }

    // An SP-relative buffer can be written through SP directly. Follow
    // both sides of each join and loop edge, including the path after a
    // call which re-establishes the base. The live range must contain
    // only fixed or brief indexed stores and no stack adjustments.
    private bool TryUseStackBase(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int reg = code[i].Opcode >> 9 & 7, mask = 1 << reg;
        if (reg > 1 || (code[i].Opcode & 0xF1FF) is not (0x41D7 or 0x204F) ||
            !flow.TryGetFacts(code[i].Offset, out var initial) || (initial.LiveAddressAfter & mask) == 0)
            return false;
        var pending = new Stack<int>();
        var seen = new HashSet<int>();
        var loads = new List<int>();
        var stores = new List<(int At, int Word)>();
        bool indexed = false;
        pending.Push(i);
        while (pending.TryPop(out int n))
        {
            if (!seen.Add(n)) continue;
            var op = code[n];
            if (seen.Count > 96 || !op.IsDecoded || HasInternalLabel(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            var e = facts.Effects;
            if (e.IsBarrier || op.Kind == M68kInstructionKind.Normal && e.StackDelta != 0 ||
                (e.DefinesAddress & 128) != 0) return false;
            if ((e.DefinesAddress & mask) != 0)
            {
                if (op.Length != 2 || !PlainOperand(op) ||
                    (op.Opcode & 0xF1FF) is not (0x41D7 or 0x204F) ||
                    _assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 2) ||
                    _assembler.HasReturnAddressInRange(op.Offset, op.Offset + 2) ||
                    !CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + 2)) return false;
                loads.Add(op.Offset);
            }
            else
            {
                var incoming = flow.PredecessorsOf(n);
                if (n == 0 || incoming.Count == 0 || incoming.Any(p => p >= code.Count) ||
                    !HasOnlyLocalEntries(op, code, incoming, generatedMarker: "generated:allocated_nonnull:",
                        afterRaise: code[n - 1] is { Kind: M68kInstructionKind.Call, IsNonReturning: true } call &&
                            call.Offset + call.Length == op.Offset))
                    return false;
                foreach (int p in incoming)
                {
                    if (code[p].Offset + code[p].Length != op.Offset && code[p].TargetOffset != op.Offset)
                        return false;
                    pending.Push(p);
                }
                if ((e.UsesAddress & mask) != 0)
                {
                    int word = op.Opcode, mode, replacement;
                    if (!PlainOperand(op)) return false;
                    if (word >> 12 is 1 or 2 or 3 && (word & 0x38) == 0 && (word >> 9 & 7) == reg)
                    {
                        mode = word >> 6 & 7;
                        replacement = word | 0xE00;
                    }
                    else if ((word & 0xFF00) == 0x4200 && (word & 0xC0) != 0xC0 && (word & 7) == reg)
                    {
                        mode = word >> 3 & 7;
                        replacement = word | 7;
                    }
                    else return false;
                    if (mode is not (2 or 5 or 6) || mode == 6 && (op.ExtensionWord & 0x8100) != 0)
                        return false;
                    indexed |= mode == 6;
                    stores.Add((op.Offset, replacement));
                }
            }

            var successors = flow.SuccessorsOf(n);
            if (op.Kind != M68kInstructionKind.Normal &&
                (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch or
                    M68kInstructionKind.Dbcc) || !TryGetBranch(op.Offset, out _) ||
                    op.TargetOffset is not int target || !TryGetInstructionIndex(code, target, out _))) return false;
            if ((facts.LiveAddressAfter & mask) == 0) continue;
            if (successors.Count == 0) return false;
            foreach (int s in successors)
            {
                if (s >= code.Count || !flow.TryGetFacts(code[s].Offset, out var next)) return false;
                if ((next.LiveAddressBefore & mask) != 0 && !ClearsAddress(code[s], reg)) pending.Push(s);
            }
        }
        if (!indexed || loads.Count == 0) return false;
        foreach (var (offset, word) in stores) _buffer.WriteWord(offset, word);
        foreach (int at in loads.OrderDescending()) _buffer.RemoveBytes(at, 2);
        return true;
    }

    // A prior LEA of a local can outlive a whole sequence of argument
    // pushes, calls and stack cleanup. MOVE.L reproduces N and Z from
    // the sum, but clears V and C and leaves X unchanged.
    private bool TryReuseFrameAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var move = code[i];
        if ((move.Opcode & 0xF1FF) != 0x200F || move.Length != 2) return false;
        int dest = move.Opcode >> 9 & 7;
        var add = code[i + 1];
        int delta;
        if (TryGetQuickReadModifyWriteArithmetic(add, out bool sub, out int amount, out int reg) &&
            reg == dest) delta = sub ? -amount : amount;
        else if (add.Length == 6 && (add.Opcode == (0x0680 | dest) || add.Opcode == (0x0480 | dest)))
            delta = unchecked((int)add.ExtensionLong * (add.Opcode == (0x0680 | dest) ? 1 : -1));
        else return false;
        if (!CanRewriteRegisterWindow(code, i, i + 1, flow) ||
            !flow.TryGetFacts(add.Offset, out var facts) ||
            (facts.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow |
                M68kConditionCodeSet.Extend)) != 0 || RisksLoopPadding(add.Offset + add.Length, add.Length))
            return false;

        var target = flow.GetAddressAliasBefore(move.Offset, 7).Add(delta);
        if (target.Kind != M68kAddressAliasKind.Stack) return false;
        int aliases = 0;
        for (int a = 0; a < 7; a++)
            if (flow.GetAddressAliasBefore(move.Offset, a) == target) aliases |= 1 << a;

        // Verify a unique reaching definition locally. A named entry
        // inside the range could have an unrelated SP or register value.
        for (int j = i - 1; aliases != 0 && j >= 0 && i - j <= 64; j--)
        {
            var op = code[j];
            var incoming = flow.PredecessorsOf(j + 1);
            if (incoming is not [var prior] || prior != j || !HasOnlyLocalEntries(code[j + 1], code, incoming) ||
                !op.IsDecoded || op.Offset + op.Length != code[j + 1].Offset || HasInternalLabel(op) ||
                !flow.TryGetFacts(op.Offset, out var before)) break;
            var effects = before.Effects;
            if (effects.StackDelta is not int change) break;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (!_assembler.TryGetInstructionEffects(op.Offset, out _) || change != 0) break;
                aliases &= ~3;
            }
            else if (op.Kind != M68kInstructionKind.Normal || effects.IsBarrier ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) break;
            int source = op.Opcode >> 9 & 7;
            if ((aliases & (1 << source)) != 0 && (op.Opcode & 0xF1FF) == 0x41EF &&
                op.Length == 4 && unchecked((short)op.ExtensionWord) == delta && PlainOperand(op))
            {
                _buffer.WriteWord(move.Offset, 0x2008 | dest << 9 | source);
                MoveLabelsToOffset(add.Offset, add.Offset + add.Length, add.Offset + add.Length);
                _buffer.RemoveBytes(add.Offset, add.Length);
                return true;
            }
            aliases &= ~effects.DefinesAddress;
            delta = unchecked(delta + change);
        }
        return false;
    }

    // The register ABI allows a callee to change A0/A1. When its whole
    // body is available, check the actual writes on every path before
    // keeping an argument pointer in that register across a call.
    private bool TryReuseCallAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var reload = code[i];
        int dest = reload.Opcode >> 9 & 7, mask = 1 << dest;
        int source = AddressSource(reload.Opcode);
        if (dest > 1 || source < 0 || source == 8 + dest || !PlainOperand(reload) ||
            _assembler.HasRequestedAlignmentInRange(reload.Offset, reload.Offset + 2)) return false;

        if (_buffer.InstructionEffectOverrides.Count == 0) return false;
        // Walk back to a reaching definition on every incoming edge.
        // Revisiting the candidate through a loop cannot count as a
        // definition of the value that we propose to remove.
        var pending = new Stack<(int Index, int Source)>();
        var seen = new HashSet<(int, int)>();
        bool defined = false, called = false;
        pending.Push((i, source));
        while (pending.TryPop(out var state))
        {
            if (!seen.Add(state)) continue;
            var (index, value) = state;
            var next = code[index];
            var incoming = flow.PredecessorsOf(index);
            if (index == 0 || seen.Count > 96 || incoming.Count == 0 ||
                !HasOnlyLocalEntries(next, code, incoming)) return false;
            foreach (int p in incoming)
            {
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) ||
                    op.Offset + op.Length != next.Offset && op.TargetOffset != next.Offset ||
                    !flow.TryGetFacts(op.Offset, out var facts)) return false;
                if (p == i)
                {
                    pending.Push((p, value));
                    continue;
                }

                var effects = facts.Effects;
                if (op.Kind == M68kInstructionKind.Call)
                {
                    if (op.TargetOffset is not int target || !TryGetRegisterCallEffects(op, out effects) ||
                        !CalleeAvoidsAddress(target, 0, mask)) return false;
                    called = true;
                }
                else
                {
                    if (op.Kind is M68kInstructionKind.ConditionalBranch or
                        M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc)
                    {
                        if (!TryGetBranch(op.Offset, out _) ||
                            _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                    }
                    else if (!PlainOperand(op)) return false;
                    if (effects.IsBarrier) return false;
                    int from = AddressSource(op.Opcode), to = op.Opcode >> 9 & 7;
                    if (to == dest && from == value ||
                        value < 8 && op.Opcode == (0x2008 | value << 9 | dest))
                    {
                        defined = true;
                        continue;
                    }
                    if ((effects.DefinesAddress & mask) != 0) return false;
                    if (value is >= 10 and <= 14 && to == value - 8 && from == 15)
                    {
                        // LEA (A7),An can stage a local's address for a call.
                        pending.Push((p, 15));
                        continue;
                    }
                }
                if (((effects.DefinesData | effects.DefinesAddress << 8) & (1 << value)) != 0)
                    return false;
                pending.Push((p, value));
            }
        }
        if (!called || !defined) return false;
        // Keep the earlier definition live through later folds.
        foreach (var (index, _) in seen)
            if (code[index].Kind == M68kInstructionKind.Call &&
                _assembler.TryGetInstructionEffects(code[index].Offset, out var abi))
                _assembler.SetInstructionEffects(code[index].Offset,
                    abi with { DefinesAddress = (ushort)(abi.DefinesAddress & ~mask) });
        RecordAddressSaving(code, i);
        _buffer.RemoveBytes(reload.Offset, 2);
        return true;

        static int AddressSource(int opcode) => (opcode & 0xF1F0) == 0x2040 ? opcode & 15 :
            (opcode & 0xF1F8) == 0x41D0 ? 8 + (opcode & 7) : -1;
    }

    // After forwarding a frame address across a call the earlier LEA
    // can remain live only because the ABI mentions every saved An.
    // Prove all reachable paths overwrite it before any physical read.
    private bool TryRemoveUnusedFrameAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var setup = code[i];
        int reg = setup.Opcode >> 9 & 7, mask = 1 << reg;
        if ((setup.Opcode & 0xF1FF) != 0x41D7 || reg is < 2 or 7 || !PlainOperand(setup) ||
            setup.Offset + 2 != code[i + 1].Offset ||
            !CanFoldAcrossUnreferencedIlLabels(setup.Offset, setup.Offset + 2) ||
            _assembler.HasRequestedAlignmentInRange(setup.Offset, setup.Offset + 2)) return false;

        bool called = false;
        var pending = new Stack<int>();
        var seen = new HashSet<int>();
        pending.Push(i + 1);
        while (pending.TryPop(out int n))
        {
            if (!seen.Add(n)) continue;
            var op = code[n];
            if (seen.Count > 96 || !op.IsDecoded || HasInternalLabel(op) ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (!TryGetRegisterCallEffects(op, out _) || op.TargetOffset is not int target ||
                    !CalleeAvoidsAddress(target, mask, 0)) return false;
                called = true;
            }
            else
            {
                var effects = facts.Effects;
                if (effects.IsBarrier || (effects.UsesAddress & mask) != 0 ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or
                    M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc)
                {
                    if (!TryGetBranch(op.Offset, out _) || op.TargetOffset is not int label ||
                        !TryGetInstructionIndex(code, label, out int branch)) return false;
                    pending.Push(branch);
                    if (op.Kind == M68kInstructionKind.UnconditionalBranch) continue;
                }
                else if (op.Kind != M68kInstructionKind.Normal) return false;
                else if ((effects.DefinesAddress & mask) != 0) continue;
            }
            if (n + 1 >= code.Count || op.Offset + op.Length != code[n + 1].Offset) return false;
            pending.Push(n + 1);
        }
        if (!called) return false;
        RecordAddressSaving(code, i);
        _buffer.RemoveBytes(setup.Offset, 2);
        return true;
    }

    // Prove the physical D0 representation, independent of the declared
    // return type. Unknown calls or externally supplied code cannot qualify.
    private bool TryRemoveReturnedMask(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var call = code[i];
        var mask = code[i + 1];
        if (call.Kind != M68kInstructionKind.Call || call.TargetOffset is not int target ||
            !(mask.Opcode == 0x0280 && mask.Length == 6 ||
              mask.Opcode is 0x4880 or 0x48C0 or 0x49C0 && mask.Length == 2) ||
            mask.Opcode == 0x49C0 && _cpu == M68kCpuTarget.M68000 ||
            !PlainOperand(mask) ||
            call.Offset + call.Length != mask.Offset || flow.PredecessorsOf(i + 1) is not [var prior] || prior != i ||
            !HasOnlyLocalEntries(mask, code, flow.PredecessorsOf(i + 1)) ||
            !flow.TryGetFacts(mask.Offset, out var output) ||
            (output.LiveConditionsAfter & output.Effects.WritesConditions) != 0 ||
            !TryGetRegisterCallEffects(call, out _) ||
            RisksLoopPadding(mask.Offset + mask.Length, mask.Length) ||
            _assembler.HasRequestedAlignmentInRange(mask.Offset, mask.Offset + mask.Length))
            return false;
        var body = GetCallTargetInstructions(target, out int end);
        int budget = 48;
        if (body == null || !TryGetInstructionIndex(body, target, out int first) ||
            !ReturnsNormalized(first, uint.MaxValue, false, false)) return false;
        _buffer.RemoveBytes(mask.Offset, mask.Length);
        return true;

        bool ReturnsNormalized(int n, uint possible, bool byteToWord, bool wordToLong)
        {
            for (; n < body.Count && --budget >= 0; n++)
            {
                var op = body[n];
                if (!op.IsDecoded || op.Offset + op.Length > end || HasInternalLabel(op) ||
                    HasAddressFixup(op)) return false;
                if (op.Opcode == 0x4E75)
                {
                    // The allocated return emitter annotates RTS with the live
                    // result and callee-saved registers. The canonical annotation
                    // reads the return address and advances A7, but cannot change D0.
                    // Do not admit other custom effects into the representation proof.
                    if (op.Kind != M68kInstructionKind.Return || op.Length != 2 ||
                        _assembler.TryGetInstructionEffects(op.Offset, out var ret) &&
                        ret is not { DefinesData: 0, DefinesAddress: 0x80,
                            WritesConditions: M68kConditionCodeSet.None,
                            ReadsMemory: M68kMemorySet.Stack, WritesMemory: M68kMemorySet.None,
                            StackDelta: 4, IsBarrier: true, CanRemoveWhenOutputsDead: false,
                            IndirectBranchTargets: null, IsRegisterTailCall: false }) return false;
                    bool low = byteToWord || (possible & 0xFF80) == 0;
                    bool high = wordToLong || (possible & 0xFFFF8000) == 0;
                    return mask.Opcode switch
                    {
                        0x4880 => low,
                        0x48C0 => high,
                        0x49C0 => low && high,
                        _ => (possible & ~mask.ExtensionLong) == 0
                    };
                }
                if (_assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    n + 1 >= body.Count || body[n + 1].Offset != op.Offset + op.Length) return false;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                {
                    if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _) ||
                        op.TargetOffset is not int dest || dest <= op.Offset || dest >= end ||
                        !TryGetInstructionIndex(body, dest, out int branch) ||
                        !ReturnsNormalized(branch, possible, byteToWord, wordToLong)) return false;
                    if (op.Kind == M68kInstructionKind.UnconditionalBranch) return true;
                    continue;
                }
                if (op.Kind != M68kInstructionKind.Normal) return false;
                var effects = M68kInstructionDataflow.GetEffects(op);
                if (effects.IsBarrier || (effects.DefinesAddress & 128) != 0 ||
                    effects.WritesMemory != M68kMemorySet.None) return false;
                if ((effects.DefinesData & 1) == 0) continue;
                switch (op.Opcode)
                {
                    case 0x4880: // EXT.W
                        byteToWord = true;
                        wordToLong = false;
                        possible |= 0xFF00;
                        break;
                    case 0x48C0: // EXT.L
                        wordToLong = true;
                        possible |= 0xFFFF0000;
                        break;
                    case 0x49C0: // EXTB.L
                        byteToWord = wordToLong = true;
                        possible |= 0xFFFFFF00;
                        break;
                    default:
                        byteToWord = wordToLong = false;
                        possible = op.Opcode switch
                        {
                            0x0280 when op.Length == 6 => possible & op.ExtensionLong,
                            0x4280 => 0,
                            0x203C when op.Length == 6 => op.ExtensionLong,
                            >= 0x7000 and <= 0x70FF => unchecked((uint)(sbyte)op.Opcode),
                            _ when DataMoveWidth(op.Opcode) == 1 => possible | 255u,
                            _ when DataMoveWidth(op.Opcode) == 2 => possible | 65535u,
                            _ => uint.MaxValue
                        };
                        break;
                }
            }
            return false;
        }
    }

    // Integer leaf calls often have pointers live across them. Match
    // the complete save/copy/call/restore sequence so the temporary
    // registers and their stack slots can disappear together.
    private bool TryKeepLeafPointers(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var call = code[i];
        if (call.Kind != M68kInstructionKind.Call || call.TargetOffset is not int target ||
            i < 2 || i + 2 >= code.Count || !flow.TryGetFacts(call.Offset, out var facts) ||
            !TryGetInductionEffects(call, facts, out var abi) || (abi.UsesAddress & 3) != 0 ||
            (abi.UsesData & ~3) != 0 || !IsDataRegisterLeaf(target, 3)) return false;

        int saved = 0, reversed = 0, inputs = 0, count = 0;
        for (; count < 2 && i > count && i + count + 1 < code.Count; count++)
        {
            int move = code[i - 1 - count].Opcode;
            if ((move & 0xF1BE) != 0x2008) break; // MOVE.L A0/A1,Dn or An
            int temp = (move >> 9 & 7) | (move >> 3 & 8), input = move & 1;
            if ((temp & 7) < 2 || temp == 15 || (saved & 1 << temp) != 0 ||
                (inputs & 1 << input) != 0 || code[i + count + 1].Opcode != (0x2040 | input << 9 | temp))
                return false;
            inputs |= 1 << input;
            saved |= 1 << temp;
            reversed |= 1 << (15 - temp);
        }
        bool multiple = i > count && code[i - count - 1].Opcode == 0x48E7;
        int saves = multiple ? 1 : count;
        int first = i - count - saves;
        if (count == 0 || first < 0) return false;
        int tail = i + count + 1, pop = tail;
        for (; pop < code.Count && pop < tail + 6; pop++)
        {
            var op = code[pop];
            if (multiple ? op.Opcode == 0x4CDF : (op.Opcode & 0xF1BF) == 0x201F) break;
            if (!flow.TryGetFacts(op.Offset, out var body)) return false;
            var fx = body.Effects;
            if (fx.IsBarrier || (fx.UsesAddress | fx.DefinesAddress) != 0 ||
                ((fx.UsesData | fx.DefinesData) & ~3) != 0 ||
                fx.ReadsMemory != M68kMemorySet.None || fx.WritesMemory != M68kMemorySet.None) return false;
        }
        int next = pop + saves;
        if (next >= code.Count || !flow.TryGetFacts(code[next].Offset, out var after) ||
            (after.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) != 0) return false;
        if (multiple && (code[first].ExtensionWord != reversed || code[pop].Opcode != 0x4CDF ||
            code[pop].ExtensionWord != saved)) return false;
        for (int j = 0; !multiple && j < count; j++)
        {
            int push = code[first + j].Opcode;
            int reg = (push & 0xFFF0) == 0x2F00 ? push & 15 :
                (push & 0xFFF8) == 0x4850 ? (push & 7) + 8 : -1;
            if (reg < 0 || (saved & 1 << reg) == 0 ||
                code[next - j - 1].Opcode != (0x201F | (reg & 7) << 9 | (reg & 8) << 3))
                return false;
            saved &= ~(1 << reg);
        }
        int start = code[first].Offset, end = code[next].Offset;
        if (_assembler.HasRequestedAlignmentInRange(start + 1, end)) return false;
        for (int j = first; j < next; j++)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || j != i && !PlainOperand(op)) return false;
            if (j != first && (flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
                !HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j)))) return false;
        }

        _assembler.SetInstructionEffects(call.Offset,
            abi with { DefinesAddress = (ushort)(abi.DefinesAddress & ~inputs) });
        Drop(code[pop].Offset, end);
        Drop(call.Offset + call.Length, code[tail].Offset);
        Drop(start, call.Offset);
        return true;

        void Drop(int begin, int limit)
        {
            MoveLabelsToOffset(begin, limit, limit);
            _buffer.RemoveBytes(begin, limit - begin);
        }
    }
}
