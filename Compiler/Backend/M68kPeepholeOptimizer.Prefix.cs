/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Keep the full running value even when each store truncates it.
    // ADDA.W and SUBA.W sign extend a signed delta directly from RAM.
    private ArithmeticStream? PlanPrefix(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int end, int at, int step, int index, int bound, int live, int written,
        M68kInstructionDataflow flow, out int bases)
    {
        bases = 0;
        if (!TryStreamPointer(code, ref at, step, index, out var src) || src.Offset != 0 ||
            src.Stride is not (1 or 2 or 4) || at >= step) return null;
        int sample = code[at].Opcode >> 9 & 7;
        bool clear = code[at].Opcode == (0x7000 | sample << 9);
        if (clear) at++;
        if (at >= step) return null;
        bool loaded = code[at].Opcode == (StreamMove(src.Stride) | sample << 9 | src.LoadMode);
        if (loaded) at++;
        else if (clear || src.Stride == 1) return null;
        bool signed = !clear && src.Stride < 4;
        bool extend = signed && loaded && ReadSampleExtension(code, ref at, step, src.Stride, sample);
        if (signed && !extend && src.Stride == 1 &&
            (at >= step || code[at++].Opcode != (0x4880 | sample))) return null;
        if (at >= step) return null;
        int update = at, op = code[at++].Opcode;
        int acc = op >> 9 & 7;
        int source = loaded ? sample : src.LoadMode;
        int arithmetic = (op & 0xF000) | acc << 9;
        if ((op & 0xF000) is not (0x9000 or 0xD000)) return null;
        if (op == (arithmetic | (signed && !extend ? 0xC0 : 0x1C0) | source)) acc += 8;
        else if (op != (arithmetic | 0x80 | source) || signed && !extend) return null;
        if (acc == 15 || !TryStreamPointer(code, ref at, step, index, out var dst) || dst.Offset != 0 ||
            dst.Scratch == 0 || dst.Stride is not (1 or 2 or 4) || at >= step) return null;
        int stored = acc;
        if (at + 2 == step && (code[at].Opcode & 0xF1FF) == (0x2000 | acc))
            stored = code[at++].Opcode >> 9 & 7;
        if (at + 1 != step || dst.Stride == 1 && stored >= 8 ||
            code[at].Opcode != (StreamMove(dst.Stride) | dst.Cursor << 9 | 0x80 | stored)) return null;
        bases = (1 << src.Base) | (1 << dst.Base);
        if (!CheckAccumulatorRegisters(code, start, end, update, acc, bases, live, written, flow)) return null;

        var plan = new ArithmeticStream();
        int used = (live | (1 << acc)) >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        bool inPlace = src.Base == dst.Base && src.Stride == dst.Stride;
        int write = inPlace ? read : AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return null;
        // A shared cursor advances on the store, after the read.
        int load = (inPlace ? 0x10 : 0x18) | read;
        if (src.Stride == 4 || signed && src.Stride == 2 && acc >= 8)
            plan.Body.Add(arithmetic | (acc < 8 ? 0x80 : signed ? 0xC0 : 0x1C0) | load);
        else
        {
            if (clear)
            {
                // A byte store from An needs a data register. Keep it
                // separate from the zero-extended sample when possible.
                if (dst.Stride == 1 && acc >= 8 && stored == sample)
                {
                    int spare = 255 & ~(live | bases | (1 << index) | (1 << sample));
                    if (bound >= 0) spare &= ~(1 << bound);
                    if (spare != 0) stored = System.Numerics.BitOperations.TrailingZeroCount((uint)spare);
                }
                var zero = dst.Stride == 1 && acc >= 8 && stored == sample ? plan.Body : plan.Setup;
                zero.Add(0x7000 | sample << 9);
            }
            plan.Body.Add(StreamMove(src.Stride) | sample << 9 | load);
            if (extend && acc < 8) plan.Body.AddRange(SampleExtensions(src.Stride, sample));
            else if (signed && src.Stride == 1) plan.Body.Add(0x4880 | sample);
            plan.Body.Add(arithmetic | (acc < 8 ? 0x80 : signed ? 0xC0 : 0x1C0) | sample);
        }
        if (dst.Stride == 1 && acc >= 8) plan.Body.Add(0x2000 | stored << 9 | acc);
        else stored = acc;
        plan.Body.Add(StreamMove(dst.Stride) | write << 9 | 0xC0 | stored);
        return plan;
    }

    // Prefix sums can arrive in an address register because the return
    // register was used to zero-extend each input. Exchange the input
    // with an existing byte-store temporary or a dead volatile register.
    private bool TryAssignPrefixResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i < 8 || (code[i].Opcode & 0xF1F8) != 0x2008 ||
            (code[i - 1].Opcode & 0xFFF8) != 0x51C8) return false;
        var copy = code[i];
        var latch = code[i - 1];
        var store = code[i - 2];
        int acc = copy.Opcode & 7, result = copy.Opcode >> 9 & 7, count = latch.Opcode & 7;
        bool bytes = (store.Opcode & 0xF1F8) == 0x10C0;
        int sample = bytes ? store.Opcode & 7 : result ^ 1;
        if (acc == 7 || result > 1 || !RunBody.Distinct(result, count, sample) ||
            (store.Opcode >> 9 & 7) == acc || (store.Opcode >> 9 & 7) == 7 ||
            (bytes ? i < 9 || code[i - 3].Opcode != (0x2008 | sample << 9 | acc) :
                (store.Opcode & 0xF1F8) is not (0x20C8 or 0x30C8) || (store.Opcode & 7) != acc))
            return false;

        int start = i - (bytes ? 9 : 8);
        var init = code[start];
        var guard = code[start + 2];
        var clear = code[start + 3];
        var load = code[start + 4];
        var update = code[start + 5];
        bool zero = init.Opcode == (0x91C8 | acc << 9 | acc);
        int end = copy.Offset + 2;
        if (!zero && (init.Opcode & 0xFFFE) != (0x2078 | acc << 9) ||
            code[start + 1].Opcode != (0x5340 | count) ||
            (guard.Opcode & 0xFF00) != 0x6500 || guard.TargetOffset != copy.Offset ||
            clear.Opcode != (0x7000 | result << 9) ||
            (load.Opcode & 0xF1F0) is not (0x1010 or 0x3010) ||
            (load.Opcode >> 9 & 7) != result || (load.Opcode & 7) == acc || (load.Opcode & 7) == 7 ||
            (update.Opcode & 0xBFFF) != (0x91C0 | acc << 9 | result) ||
            latch.TargetOffset != load.Offset || !TryGetBranch(guard.Offset, out _) ||
            !TryGetBranch(latch.Offset, out var back) ||
            !flow.TryGetFacts(copy.Offset, out var output) || output.LiveConditionsAfter != M68kConditionCodeSet.None ||
            (output.LiveDataAfter & (1 << sample)) != 0 || (output.LiveAddressAfter & (1 << acc)) != 0 ||
            !HasSingleLoopEntry(init.Offset, end, back, guard.Offset, latch.Offset) ||
            HasNamedEntry(init.Offset, end) || RisksLoopPadding(end, bytes ? 4 : 2) ||
            _assembler.HasRequestedAlignmentInRange(update.Offset + 2, end)) return false;
        for (int p = start; p <= i; p++)
        {
            var op = code[p];
            if (op.Offset + op.Length != code[p + 1].Offset || !op.IsDecoded ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _))
                return false;
        }

        _buffer.WriteWord(init.Offset, (zero ? 0x7000 : 0x2000 | (init.Opcode & 63)) | result << 9);
        _buffer.WriteWord(clear.Offset, 0x7000 | sample << 9);
        _buffer.WriteWord(load.Offset, (load.Opcode & 0xF1FF) | sample << 9);
        _buffer.WriteWord(update.Offset, (update.Opcode & 0xF000) | result << 9 | 0x80 | sample);
        _buffer.WriteWord(store.Offset, (store.Opcode & 0xFFF0) | result);
        MoveLabelsToOffset(copy.Offset, end, end);
        _buffer.RemoveBytes(copy.Offset, 2);
        if (bytes)
        {
            MoveLabelsToOffset(store.Offset - 2, store.Offset, store.Offset);
            _buffer.RemoveBytes(store.Offset - 2, 2);
        }
        return true;
    }
}
