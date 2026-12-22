/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Interpret only straight-line register arithmetic. An expression
    // represents scale * Dn + offset modulo 2^32, or a literal (input -1).
    private readonly record struct IndexExpression(int Input, int Scale, int Offset);

    private bool TryFoldIndexExpressions(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        // A shorter indexed instruction can cost more on every iteration
        // or hide a pointer induction opportunity in a later optimization
        // round. Leave back-edge regions to the stream matchers.
        int loopStart = int.MaxValue;
        for (int i = code.Count - 1; i >= 1; i--)
        {
            if (code[i].TargetOffset is int target && target <= code[i].Offset)
                loopStart = Math.Min(loopStart, target);
            if (code[i].Offset >= loopStart || i + 3 >= code.Count) continue;
            int move = code[i].Opcode, addr = move >> 9 & 7, basis = move & 7;
            int add = code[i + 1].Opcode;
            if ((move & 0xF1F8) != 0x2040 || addr == 7 || (add & 0xFFF8) != (0xD1C0 | addr << 9)) continue;
            int last = i + 2;
            bool clear = (code[last].Opcode & 0xF1FF) == 0x7000;
            if (clear) last++;
            if (last + 1 >= code.Count) continue;
            int access = code[last].Opcode, result = access >> 9 & 7;
            int family = access & 0xF000;
            bool store = (access & 0x1F8) == 0x80 && result == addr;
            if (family is not (0x1000 or 0x2000 or 0x3000) ||
                store && clear || !store && ((access & 0x1FF) != (0x10 | addr) ||
                    clear && (code[last - 1].Opcode >> 9 & 7) != result || !clear && family != 0x2000) ||
                !flow.TryGetFacts(code[last + 1].Offset, out var after) ||
                (after.LiveAddressBefore & 1 << addr) != 0 ||
                (after.LiveConditionsBefore & M68kConditionCodeSet.Extend) != 0) continue;

            int live = store ? after.LiveDataBefore | 1 << (access & 7) : after.LiveDataBefore & ~(1 << result);
            for (int start = Math.Max(0, i - 8); start < i; start++)
            {
                if (!TryReadIndex(code, start, i, add & 7, live | 1 << basis, out var expression, out int writes) ||
                    !CanFoldRegisterTransfer(code, start, last) ||
                    HasNamedEntry(code[start].Offset, code[last + 1].Offset)) continue;
                int index = expression.Input;
                int scale = expression.Scale;
                int displacement = expression.Offset;
                if (index < 0 || displacement is < -128 or > 127 ||
                    scale is not (1 or 2 or 3 or 4 or 6 or 8 or 12 or 24)) continue;

                // Later CPUs can scale the index in the extension word.
                // For three-field records compute 3*i first using two adds.
                bool triple = scale % 3 == 0;
                if (triple) scale /= 3;
                int encoded = _cpu == M68kCpuTarget.M68000 ? 0 : scale switch { 2 => 1, 4 => 2, 8 => 3, _ => 0 };
                int scratch = writes & ~(clear ? 1 << result : 0);
                List<int> words = [];
                if (triple || clear && index == result ||
                    encoded == 0 && scale > 1 && (scratch & 1 << index) == 0)
                {
                    scratch &= ~(1 << index);
                    if (scratch == 0) continue;
                    int copy = System.Numerics.BitOperations.TrailingZeroCount((uint)scratch);
                    words.Add(0x2000 | copy << 9 | index);
                    if (triple)
                    {
                        words.Add(0xD080 | copy << 9 | copy);
                        words.Add(0xD080 | copy << 9 | index);
                    }
                    index = copy;
                }
                if (encoded == 0 && scale > 1)
                    words.Add(scale == 2 ? 0xD080 | index << 9 | index : (scale == 4 ? 0xE588 : 0xE788) | index);
                words.Add(move);
                if (clear) words.Add(code[last - 1].Opcode);
                words.Add(store ? access | 0x100 : access | 0x20);
                words.Add(index << 12 | 0x800 | encoded << 9 | (byte)displacement);
                int at = code[start].Offset, end = code[last + 1].Offset;
                if (2 * words.Count >= end - at) continue;
                MoveLabelsToOffset(at + 2, end, at);
                foreach (int word in words) { _buffer.WriteWord(at, word); at += 2; }
                _buffer.RemoveBytes(at, end - at);
                return true;
            }
        }
        return false;
    }

    private bool TryReadIndex(IReadOnlyList<M68kEmittedInstruction> code, int start, int end,
        int output, int keep, out IndexExpression expression, out int writes)
    {
        Span<IndexExpression> regs = stackalloc IndexExpression[8];
        for (int d = 0; d < 8; d++) regs[d] = new(d, 1, 0);
        writes = 0;
        expression = default;
        for (int j = start; j < end; j++)
        {
            int op = code[j].Opcode, x = op >> 9 & 7, y = op & 7;
            int dest = x;
            if ((op & 0xF1F8) == 0x2000) regs[x] = regs[y];
            else if ((op & 0xF100) == 0x7000) regs[x] = new(-1, 0, (sbyte)op);
            else if ((op & 0xF0F8) == 0x5080)
            {
                dest = y;
                int delta = (x == 0 ? 8 : x) * ((op & 0x100) == 0 ? 1 : -1);
                regs[y] = regs[y] with { Offset = regs[y].Offset + delta };
            }
            else if ((op & 0xF1F8) == 0xD080 && regs[x].Input == regs[y].Input)
                regs[x] = new(regs[x].Input, regs[x].Scale + regs[y].Scale, regs[x].Offset + regs[y].Offset);
            else if ((op & 0xF1F8) == 0xE188 && x is >= 1 and <= 3)
            {
                dest = y;
                regs[y] = new(regs[y].Input, regs[y].Scale << x, regs[y].Offset << x);
            }
            else if (IsChannelMultiply(code[j]) && regs[1].Input == -1 && regs[1].Offset is >= 2 and <= 8)
            {
                dest = 0;
                regs[0] = new(regs[0].Input, regs[0].Scale * regs[1].Offset, regs[0].Offset * regs[1].Offset);
            }
            else return false;
            writes |= 1 << dest;
            if ((writes & keep) != 0 || regs[dest].Scale > 24) return false;
        }
        expression = regs[output];
        return (writes & (1 << output)) != 0;
    }
}
