/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Both arms of a mask expression write one byte. Only use a memory
    // Scc when the target can store without first reading the destination.
    private bool CanStoreCondition =>
        _cpu is M68kCpuTarget.M68020 or M68kCpuTarget.M68040 or M68kCpuTarget.M68060;

    private bool TryFoldThresholdMask(IReadOnlyList<M68kEmittedInstruction> code, int start,
        int end, int at, int step, int index, int bound, int count, BranchFixup stop,
        BranchFixup repeat, M68kInstructionDataflow flow)
    {
        int begin = code[start].Offset, exit = code[end].Offset, cold = 0, coldEnd = 0;
        int store = code[step - 1].Opcode, value = store & 7;
        if ((store & 0xF1F8) != 0x1080) return false;
        bool split = code[step - 3].Kind == M68kInstructionKind.ConditionalBranch;
        int test = step - (split ? 3 : code[step - 3].Opcode == (0x49C0 | value) ? 4 : 5);
        if (test < at) return false;
        bool invert = false, boolean = !split;
        List<BranchFixup> branches = [stop, repeat];
        if (split)
        {
            // The alternate literal follows RTS and jumps back to the
            // common store. Neither edge may have a second entry.
            int arm = end + (code[end].Opcode == 0x4E75 ? 1 : 2);
            if (at != start + 2 || arm + 1 >= code.Count || code[arm - 1].Opcode != 0x4E75 ||
                code[arm - 1].Offset + 2 != code[arm].Offset ||
                (code[test].Opcode & 0xF000) != 0x6000 || code[test].TargetOffset != code[arm].Offset ||
                !TryGetBranch(code[test].Offset, out var select) ||
                !ReadScanConstant(code[test + 1], value, out int low) ||
                !ReadScanConstant(code[arm], value, out int high) ||
                (code[arm + 1].Opcode & 0xFF00) != 0x6000 ||
                code[arm + 1].TargetOffset != code[step - 1].Offset ||
                !TryGetBranch(code[arm + 1].Offset, out var join)) return false;
            cold = code[arm].Offset;
            coldEnd = code[arm + 1].Offset + code[arm + 1].Length;
            if (cold + code[arm].Length != code[arm + 1].Offset ||
                !HasSingleLoopEntry(begin, exit, join, begin, exit) || HasNamedEntry(cold - 1, coldEnd) ||
                !HasSingleLoopEntry(cold - 1, coldEnd, select, cold, coldEnd)) return false;
            for (int i = arm; i <= arm + 1; i++)
                if (!code[i].IsDecoded || HasInternalLabel(code[i]) || HasAddressFixup(code[i]) ||
                    _assembler.TryGetInstructionEffects(code[i].Offset, out _)) return false;
            branches.Add(select);
            branches.Add(join);
            invert = (low & 255) != 0;
            int mask = (invert ? low : high) & 255;
            if (((invert ? high : low) & 255) != 0 || mask is not (1 or 255)) return false;
            boolean = mask == 1;
        }
        else
        {
            int ext = test + 1;
            if ((code[test].Opcode & 0xF0FF) != (0x50C0 | value) ||
                !ReadSampleExtension(code, ref ext, step - 2, 1, value) || ext != step - 2 ||
                code[ext].Opcode != (0x4480 | value) ||
                !HasSingleLoopEntry(begin, exit, repeat, begin, code[end - 1].Offset)) return false;
        }

        if (!TryStreamPointer(code, ref at, test, index, out var dst) || dst.Scratch == 0 ||
            dst.Offset != 0 || dst.Stride != 1 || dst.Cursor != (store >> 9 & 7) ||
            !TryStreamPointer(code, ref at, test, index, out var src) || src.Offset != 0 ||
            src.Cursor == dst.Cursor || src.Stride is not (1 or 2 or 4) || at >= test ||
            !ScanRegisters(code, start, end, index, step, bound, flow, branches,
                out int live, out int written, split ? -1 : test)) return false;
        var plan = new ArithmeticStream();
        int bases = (1 << src.Base) | (1 << dst.Base);
        int used = live >> 8;
        int read = AllocateStreamCursor(src, bases, src.Scratch, ref used, plan.Setup);
        bool inPlace = src.Base == dst.Base && src.Stride == 1;
        int write = inPlace ? read : AllocateStreamCursor(dst, bases, dst.Scratch, ref used, plan.Setup);
        if (read < 0 || write < 0) return false;
        var predicate = PlanMaskTest(code, at, test, src, read) ?? PlanSampleTest(code, at, test, src, read);
        if (predicate == null || (predicate.Scratch & (1 << value)) != 0 && predicate.Setup.Count != 0)
            return false;
        int inputs = bases | predicate.Inputs;
        if ((written & inputs) != 0) return false;
        // A fixed comparison can also materialize the return value.
        // Restore it once, after DBRA has finished using the counter.
        int restore = 0;
        if (count > 0 && step + 4 == end && (code[step + 1].Opcode & 0xF180) == 0x7000 &&
            TryReadLoopLimit(code[step + 1], out int limit, out int trips) && trips == count &&
            (live & (1 << limit)) != 0)
        {
            restore = 1 << limit;
            plan.Finish = code[step + 1].Opcode;
        }
        if ((written & live & ~restore) != 0) return false;
        int counter = bound >= 0 && ((live | inputs) & (1 << bound)) == 0 ? bound : index;
        if (counter >= 8)
        {
            int free = 255 & ~(live | inputs | predicate.Scratch | (1 << value));
            if (free == 0) return false;
            counter = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        }
        plan.Setup.AddRange(predicate.Setup);
        plan.Body.AddRange(predicate.Test);
        if (inPlace)
        {
            // Replace the predicate's (An)+ with (An). The byte
            // store below advances the shared cursor exactly once.
            if ((plan.Body[0] & 0x3F) != (0x18 | read)) return false;
            plan.Body[0] &= ~8;
        }
        int condition = predicate.Condition ^ (invert ? 1 : 0);
        if (!boolean && CanStoreCondition)
            plan.Body.Add(0x50D8 | condition << 8 | write);
        else
        {
            plan.Body.Add(0x50C0 | condition << 8 | value);
            if (boolean) plan.Body.Add(0x4400 | value);
            plan.Body.Add(0x10C0 | write << 9 | value);
        }
        return EmitArithmeticStream(begin, exit, counter, bound, count, plan, repeat.Target,
            stop.Target, branches, cold, coldEnd);
    }
}
