/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Transport one bit through X. Keep its producer adjacent to ADDX
    // or SUBX, and require dead flags at the exit (including X and Z).
    private ArithmeticStream? PlanPackedBits(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int end, int first, int step, int index, int count, int live, int written,
        M68kInstructionDataflow flow, out int inputs)
    {
        inputs = 0;
        if (index >= 8 || step - first < 5) return null;
        int acc = code[first].Opcode & 7;
        // The shifted prefix may be doubled by ADD.L or a single
        // immediate ASL.L/LSL.L. The scan requires dead exit flags.
        bool pack = code[first].Opcode == (0xD080 | acc << 9 | acc) ||
            (code[first].Opcode & 0xFFF7) == (0xE380 | acc);
        int at = pack ? first + 1 : first;
        if (!TryStreamPointer(code, ref at, step, index, out var p) || p.Stride != 1 || p.Offset != 0 ||
            at >= step) return null;
        inputs = 1 << p.Base;
        if ((written & inputs) != 0) return null;
        var plan = new ArithmeticStream();
        int used = live >> 8;
        int cursor = AllocateStreamCursor(p, inputs, p.Scratch, ref used, plan.Setup);
        if (cursor < 0) return null;

        if (pack)
        {
            if (!ReadStreamSample(code, ref at, step, p, out var sample) || sample.Signed || at >= step)
                return null;
            int value = sample.Value, bit = -1;
            if ((code[at].Opcode & 0xF1FF) == (0x2000 | value)) value = code[at++].Opcode >> 9 & 7;
            if (at < step && (code[at].Opcode & 0xF1F7) == (0xE080 | value))
            {
                bit = code[at++].Opcode >> 9 & 7;
                if (bit == 0) return null; // encoded count eight
            }
            if (at + 3 == step)
            {
                int one = code[at].Opcode >> 9 & 7;
                if (one == value || code[at++].Opcode != (0x7001 | one << 9)) return null;
                int and = code[at++].Opcode;
                if (and == (0xC080 | one << 9 | value)) value = one;
                else if (and != (0xC080 | value << 9 | one)) return null;
                if (bit < 0) bit = 0;
            }
            else if (bit != 7) return null;
            if (at + 1 != step || code[at].Opcode != (0x8080 | acc << 9 | value) ||
                (written & live & ~(1 << acc)) != 0 || index == acc ||
                !PreservesSamples(code, start, first, 1 << acc, flow) ||
                !PreservesSamples(code, first + 1, at, 1 << acc, flow) ||
                !PreservesSamples(code, step, end, 1 << acc, flow)) return null;
            inputs |= 1 << acc;
            int temp = sample.Value;
            plan.Body.Add(0x1018 | temp << 9 | cursor);
            plan.Body.Add(bit == 7 ? 0xD000 | temp << 9 | temp : 0xE008 | (bit + 1) << 9 | temp);
            // A narrow ADDX leaves the high bits untouched. Only use it
            // when the complete result, including the prefix, fits.
            bool small = count is > 0 and <= 16 &&
                flow.GetDataValueBefore(code[start].Offset, acc).KnownZeroMask == uint.MaxValue;
            int extend = !small ? 0xD180 : count <= 8 ? 0xD100 : 0xD140;
            plan.Body.Add(extend | acc << 9 | acc);
            return plan;
        }

        if (p.Scratch == 0 || (written & live) != 0) return null;
        int bits, result, shift;
        bool mask = false;
        if (step - at is 8 or 10 && count is 8 or 16 or 32 &&
            (code[at].Opcode & 0xF1FF) == (0x7000 | (count - 1)))
        {
            // (bits >> ((count - 1 - i) & 31)) & 1
            int distance = code[at].Opcode >> 9 & 7, temp = code[at + 2].Opcode >> 9 & 7;
            // The shift mask can disappear when range analysis proves
            // that count - 1 - i is already in [0,31] on every iteration.
            bool masked = step - at == 10;
            int source = code[at + (masked ? 4 : 2)].Opcode & 15;
            if (distance == temp || (written & (1 << source)) != 0 || source == 15 ||
                code[at++].Opcode != (0x7000 | distance << 9 | (count - 1)) ||
                code[at++].Opcode != (0x9080 | distance << 9 | index) ||
                (masked && (code[at++].Opcode != (0x701F | temp << 9) ||
                    code[at++].Opcode != (0xC080 | distance << 9 | temp))) ||
                code[at++].Opcode != (0x2000 | temp << 9 | source) ||
                code[at++].Opcode != (0xE0A8 | distance << 9 | temp) ||
                !ReadLowBit(code, ref at, temp, distance, temp)) return null;
            inputs |= 1 << source;
            bits = temp;
            result = distance;
            // Capture an An source before cursor setup can reuse it.
            plan.Setup.Insert(0, 0x2000 | bits << 9 | source);
            shift = (count == 8 ? 0xD000 : count == 16 ? 0xD040 : 0xD080) | bits << 9 | bits;
        }
        else
        {
            // Emit the low bit, then consume it with an unsigned shift.
            if (step - at is not (5 or 8)) return null;
            mask = step - at == 8;
            int zero = code[at].Opcode >> 9 & 7;
            if (mask && code[at++].Opcode != (0x7000 | zero << 9)) return null;
            bits = code[at].Opcode & 7;
            result = code[at].Opcode >> 9 & 7;
            int one = code[at + 1].Opcode >> 9 & 7;
            if (bits == result || bits == one || (mask && (zero == bits || zero == one || zero == result)) ||
                !ReadLowBit(code, ref at, bits, result, one)) return null;
            if (mask)
            {
                int move = code[at++].Opcode;
                if (move != (0x1000 | one << 9 | zero) && move != (0x2000 | one << 9 | zero) ||
                    (code[at++].Opcode & ~0x0080) != (0x9000 | one << 9 | result)) return null;
                result = one;
            }
            if (code[step - 1].Opcode != (0xE288 | bits) ||
                !CheckAccumulatorRegisters(code, start, end, step - 1, bits, inputs, live, written, flow))
                return null;
            shift = (count is > 0 and <= 8 ? 0xE208 : count is > 8 and <= 16 ? 0xE248 : 0xE288) | bits;
            inputs |= 1 << bits;
        }
        if (code[at].Opcode != (0x1080 | p.Cursor << 9 | result)) return null;
        if (!mask) plan.Body.Add(0x7000 | result << 9);
        plan.Body.Add(shift);
        // LSR #1 puts the outgoing bit in both C and X. Store the
        // all-bits mask directly on cores with write-only memory Scc.
        if (mask && CanStoreCondition)
            plan.Body.Add(0x55D8 | cursor); // SCS (An)+
        else
        {
            plan.Body.Add((mask ? 0x9100 : 0xD100) | result << 9 | result);
            plan.Body.Add(0x10C0 | cursor << 9 | result);
        }
        return plan;
    }

    private static bool ReadLowBit(IReadOnlyList<M68kEmittedInstruction> code, ref int at,
        int bits, int result, int one)
    {
        int move = code[at++].Opcode;
        return result != one && (move == (0x1000 | result << 9 | bits) || move == (0x2000 | result << 9 | bits)) &&
            code[at++].Opcode == (0x7001 | one << 9) &&
            (code[at++].Opcode & ~0x0080) == (0xC000 | result << 9 | one);
    }
}
