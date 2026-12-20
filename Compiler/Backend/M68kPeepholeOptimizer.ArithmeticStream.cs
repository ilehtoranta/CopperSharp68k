/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // One entry, one DBRA and short local branches. Keep setup outside
    // both the back edge and the empty-input path.
    private sealed class ArithmeticStream
    {
        public readonly List<int> Setup = [];
        public readonly List<int> Body = [];
        public readonly List<(int Site, int Target, string Label)> Branches = [];

        public int Branch(int condition)
        {
            int site = Body.Count;
            Body.Add(0x6002 | condition << 8);
            return site;
        }

        public void Join(int site, string label) => Branches.Add((site, Body.Count, label));
    }

    private bool ReadScanLimit(IReadOnlyList<M68kEmittedInstruction> code, int start, int index,
        ref int at, M68kInstructionDataflow flow, out int bound, out int count)
    {
        bound = -1;
        count = 0;
        if (at + 4 >= code.Count) return false;
        int left = index;
        if ((code[at].Opcode & 0xF1FF) == (0x2000 | index))
        {
            left = code[at++].Opcode >> 9 & 7;
            if (left == index) return false;
        }
        if (left >= 8) return false;
        if (code[at].Opcode == (0x0C80 | left))
            count = (int)code[at++].ExtensionLong;
        else if (TryReadLoopLimit(code[at], out int limit, out count))
        {
            at++;
            if (limit == index || limit == left || code[at++].Opcode != (0xB080 | left << 9 | limit)) return false;
        }
        else
        {
            int right = code[at].Opcode & 7;
            bound = right;
            if ((code[at].Opcode & 0xF1F8) == 0x2000)
            {
                right = code[at++].Opcode >> 9 & 7;
                if (right == index || right == left) return false;
            }
            return bound != index && bound != left && code[at++].Opcode == (0xB080 | left << 9 | right) &&
                HasUnsignedWordBound(code, start, bound, flow, out _, 16);
        }
        return count is > 0 and <= 65536;
    }

    private bool ScanRegisters(IReadOnlyList<M68kEmittedInstruction> code, int start, int end,
        int index, int step, int bound, M68kInstructionDataflow flow, List<BranchFixup> branches,
        out int live, out int written)
    {
        live = written = 0;
        if (!flow.TryGetFacts(code[end].Offset, out var after) ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        live = after.LiveDataBefore | after.LiveAddressBefore << 8;
        if ((live & (1 << index)) != 0) return false;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
            {
                if (!TryGetBranch(op.Offset, out var branch) || !branches.Contains(branch)) return false;
                continue;
            }
            if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
            int defs = facts.Effects.DefinesData | facts.Effects.DefinesAddress << 8;
            if (i != start && i != step && (defs & (1 << index)) != 0) return false;
            written |= defs;
        }
        return bound < 0 || (written & (1 << bound)) == 0;
    }

    private bool EmitArithmeticStream(int begin, int exit, int counter, int bound, int count,
        ArithmeticStream plan, string loop, string done, List<BranchFixup> branches,
        int cold = 0, int coldEnd = 0)
    {
        int seed = bound >= 0 ? (counter == bound ? 6 : 8) : count <= 128 ? 2 : 4;
        if (counter >= 8 || seed + 2 * (plan.Setup.Count + plan.Body.Count) + 4 > exit - begin ||
            plan.Body.Count > 60 || plan.Branches.Any(b => b.Target <= b.Site + 1)) return false;
        MoveLabelsToOffset(begin + 2, exit, begin);
        foreach (var branch in branches) _buffer.Branches.Remove(branch);
        if (coldEnd > cold)
        {
            MoveLabelsToOffset(cold, coldEnd, begin);
            _buffer.RemoveBytes(cold, coldEnd - cold);
        }
        int at = begin;
        if (bound >= 0)
        {
            if (bound != counter) Write(0x2000 | counter << 9 | bound);
            Write(0x5340 | counter);
            _buffer.Labels[done] = exit;
            _buffer.Branches.Add(new(at, done));
            Write(0x6500); Write(0);
        }
        else if (count <= 128) Write(0x7000 | counter << 9 | (count - 1));
        else { Write(0x303C | counter << 9); Write(count - 1); }
        foreach (int word in plan.Setup) Write(word);
        _buffer.Labels[loop] = at;
        foreach (var (site, target, label) in plan.Branches)
        {
            if (_buffer.Labels.ContainsKey(label)) _buffer.Labels[label] = at + 2 * target;
            else
            {
                _assembler.AddGeneratedBranchLabel(label, at + 2 * target);
                _referencedLabelNames.Add(label);
                _unrelocatableLabelNames.Add(label);
            }
            _buffer.Branches.Add(new(at + 2 * site, label));
        }
        foreach (int word in plan.Body) Write(word);
        _buffer.Branches.Add(new(at, loop, CanRelaxToShort: false));
        Write(0x51C8 | counter); Write(0);
        if (at < exit) _buffer.RemoveBytes(at, exit - at);
        return true;

        void Write(int word) { _buffer.WriteWord(at, word); at += 2; }
    }

    private static int StreamMove(int stride) => stride switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };

    // An indexed destination uses the MOVE destination fields, unlike
    // the indexed source accepted by TryStreamPointer.
    private static bool ReadStreamStore(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, out StreamPointer output, out int value)
    {
        value = -1;
        int at = first;
        int store = code[end - 1].Opcode;
        if ((store & 0x01F8) == 0x0180)
        {
            output = default;
            int address = store >> 9 & 7;
            if (!TryScaledIndex(code, ref at, end, index, true, out int temp, out int stride,
                out int offset) || offset != 0 || address == 7 || temp >= 8 ||
                code[end - 1].ExtensionWord != (temp << 12 | 0x0800)) return false;
            output = new(8 + address, address, stride, 0, temp == index ? 0 : 1 << temp);
        }
        else if (!TryStreamPointer(code, ref at, end, index, out output) || output.Offset != 0 ||
            output.Scratch == 0) return false;
        if (output.Stride is not (1 or 2 or 4) || at >= end) return false;
        int size = StreamMove(output.Stride);
        int source = store & 7;
        if (store != (size | output.Cursor << 9 | (output.Scratch == 0 ? 0x180 : 0x80) | source)) return false;
        value = source;
        if (at + 2 == end && (code[at].Opcode & 0xFFF8) == (size | source << 9))
            value = code[at++].Opcode & 7;
        return at + 1 == end && (output.Temp & (1 << value)) == 0;
    }
}
