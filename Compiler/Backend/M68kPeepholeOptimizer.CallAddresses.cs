/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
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

    // A data-only leaf ending in ANDI already returns a value in
    // range. Do not mask it again just to forward the same low bits.
    private bool TryRemoveReturnedMask(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var call = code[i];
        var mask = code[i + 1];
        if (call.Kind != M68kInstructionKind.Call || call.TargetOffset is not int target ||
            mask.Opcode != 0x0280 || mask.Length != 6 || !PlainOperand(mask) ||
            call.Offset + call.Length != mask.Offset || flow.PredecessorsOf(i + 1) is not [var prior] || prior != i ||
            !HasOnlyLocalEntries(mask, code, flow.PredecessorsOf(i + 1)) ||
            !flow.TryGetFacts(mask.Offset, out var output) ||
            (output.LiveConditionsAfter & output.Effects.WritesConditions) != 0 ||
            !flow.TryGetFacts(call.Offset, out var facts) || !TryGetInductionEffects(call, facts, out _) ||
            !IsDataRegisterLeaf(target) || _assembler.HasRequestedAlignmentInRange(mask.Offset, mask.Offset + 6))
            return false;
        var body = GetCallTargetInstructions(target, out int end);
        if (body == null || end - target < 8 || !TryGetInstructionIndex(body, end - 8, out int n) ||
            body[n].Opcode != 0x0280 || body[n].Length != 6 || !PlainOperand(body[n]) ||
            (body[n].ExtensionLong & ~mask.ExtensionLong) != 0 ||
            n + 1 >= body.Count || body[n + 1].Opcode != 0x4E75) return false;
        _buffer.RemoveBytes(mask.Offset, 6);
        return true;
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
