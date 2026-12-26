/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private readonly record struct PointerInduction(int Initialize, int Load, int End, int AddressMask, int BaseMask,
        int Advance = 0, int Displacement = 0);

    private sealed record ParallelPointers(List<int> Setup, List<int> Body, bool Transfer = false, int Finish = 0);

    private ParallelPointers? PlanStreamBody(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int limit, bool variable, ushort liveAddresses,
        int liveData, M68kInstructionDataflow flow, int start)
    {
        if (index < 8 && PlanCopyOrFill(code, first, end, index, limit, liveAddresses, liveData) is { } transfer)
            return transfer;
        // The transfer matcher proves that any partial MOVE into the bound
        // scratch consumes only the loaded bits. Other bodies need it dead.
        if (limit >= 0 && (!flow.TryGetFacts(code[first].Offset, out var entry) ||
            ((entry.LiveDataBefore | liveData) & (1 << limit)) != 0)) return null;
        if (PlanStreamConversion(code, first, end, index, counter, liveAddresses, liveData) is { } conversion)
            return conversion;
        if (PlanWindow(code, first, end, index, counter, liveAddresses, liveData, 0) is { } window)
            return window;
        if (PlanSharedSample(code, first, end, index, counter, liveAddresses, liveData, start) is { } shared)
            return shared;
        if (PlanNarrowReduction(code, first, end, index, counter, liveAddresses, liveData, start) is { } reduction)
            return reduction;
        if (PlanLookup(code, first, end, index, counter, liveAddresses, liveData) is { } lookup)
            return lookup;
        if (PlanByteReversal(code, first, end, index, counter, liveAddresses, liveData) is { } reverse)
            return reverse;
        if (PlanChannelPair(code, first, end, index, counter, liveAddresses, liveData) is { } channels)
            return channels;
        if (index < 8 && PlanInPlaceUpdate(code, first, end, index, liveAddresses, liveData) is { } update)
            return update;
        if (index < 8 && PlanWordScale(code, first, end, index, liveAddresses, liveData) is { } scale)
            return scale;
        if (index < 8 && PlanWordProduct(code, first, end, index, liveAddresses, liveData) is { } product)
            return product;
        if (index < 8 && PlanRecordSums(code, first, end, index, liveAddresses, liveData) is { } pair)
            return pair;
        if (PlanParallelPointers(code, first, end, index, counter, liveAddresses, flow) is { } streams)
            return streams;
        return !variable || index >= 8 ? null :
            PlanCursorAndRegisterTail(code, first, end, counter, liveAddresses, flow);
    }

    private static ParallelPointers? PlanCursorAndRegisterTail(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int counter, ushort liveAddresses, M68kInstructionDataflow flow,
        int comparedIndex = -1)
    {
        if (PlanPointerInduction(code, first, end, counter, liveAddresses, flow,
            allowStride: true, comparedIndex: comparedIndex) is not { } p) return null;

        var plan = new ParallelPointers([], [p.Load]);
        if (p.Initialize != 0) plan.Setup.Add(p.Initialize);
        if (p.Displacement != 0) plan.Body.Add(p.Displacement);
        SkipPadding(plan.Body, p.Load & 7, p.Advance);
        // Only retain independent register work after the indexed read.
        for (int i = first; i < end; i++)
        {
            var op = code[i];
            if (op.Offset < p.End) continue;
            if (op.Kind != M68kInstructionKind.Normal || op.Length != 2 || !IsCountedLoopInstruction(op.Opcode) ||
                !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                (facts.Effects.UsesAddress | facts.Effects.DefinesAddress) != 0 ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << counter)) != 0 ||
                (facts.Effects.DefinesData & p.BaseMask) != 0) return null;
            plan.Body.Add(op.Opcode);
        }
        return (plan.Setup.Count + plan.Body.Count) * 2 <= code[end].Offset - code[first].Offset ? plan : null;
    }

    // Consecutive array expressions often reuse one scratch An. Keep a dead
    // address base in its own register where possible. A store address can
    // be formed before either input is read, so track pending uses by An.
    private static ParallelPointers? PlanParallelPointers(IReadOnlyList<M68kEmittedInstruction> code,
        int body, int latch, int index, int counter, ushort liveAddresses, M68kInstructionDataflow dataflow)
    {
        if (latch - body < 4 || (code[body].Opcode & 0xF1FF) != (0x2000 | index)) return null;
        var plan = new ParallelPointers([], []);
        var pending = new Dictionary<int, (int Pointer, int Width)>();
        int streams = 0, scratch = 0, pointers = 0, addressBases = 0, otherAddresses = 0;
        int dataBases = 0, written = 1 << counter;
        int reserved = 0x80 | (index >= 8 ? 1 << (index - 8) : 0);
        for (int i = body; i < latch; i++)
        {
            var op = code[i];
            if (op.Kind != M68kInstructionKind.Normal || op.Length != 2 ||
                !dataflow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                facts.Effects.ReadsConditions != M68kConditionCodeSet.None) return null;
            int word = op.Opcode;
            if ((word & 0xF1FF) == (0x2000 | index))
            {
                int temp = word >> 9 & 7;
                if (temp == counter || i + 1 >= latch) return null;
                written |= 1 << temp;
                int width = 1;
                int shift = code[i + 1].Opcode;
                if (shift == (0xE588 | temp) || shift == (0xE388 | temp) ||
                    shift == (0xD080 | temp << 9 | temp))
                {
                    width = shift == (0xE588 | temp) ? 4 : 2;
                    i++;
                }
                if (i + 1 >= latch) return null;
                var copy = code[++i];
                // Earlier address selection can already have folded one
                // stream to a brief (An,Dt.L) operand with zero displacement.
                if (copy.Length == 4 && copy.ExtensionWord == (temp << 12 | 0x0800) &&
                    (copy.Opcode & 0xF1F8) is 0x1030 or 0x3030 or 0x2030 or 0xD0B0 or 0x90B0 or 0x80B0 or 0xC0B0)
                {
                    int baseReg = copy.Opcode & 7, destination = copy.Opcode >> 9 & 7;
                    int indexedWidth = (copy.Opcode >> 12) switch { 1 => 1, 3 => 2, _ => 4 };
                    if (width != indexedWidth || destination == counter ||
                        (destination == temp && (copy.Opcode & 0xF1F8) != 0x2030) ||
                        ((pointers | liveAddresses) & (1 << baseReg)) != 0 ||
                        !dataflow.TryGetFacts(copy.Offset, out var read) ||
                        (read.LiveDataAfter & (1 << temp)) != 0 && destination != temp) return null;
                    pointers |= 1 << baseReg;
                    addressBases |= 1 << baseReg;
                    written |= 1 << destination;
                    streams++;
                    plan.Body.Add((copy.Opcode & ~0x38) | 0x18);
                    continue;
                }
                if (i + 1 >= latch) return null;
                var add = code[++i];
                int target = copy.Opcode >> 9 & 7, source = copy.Opcode & 15;
                if ((copy.Opcode & 0xF1F0) != 0x2040 || add.Opcode != (0xD1C0 | target << 9 | temp) ||
                    !dataflow.TryGetFacts(add.Offset, out var afterAdd) ||
                    (afterAdd.LiveDataAfter & (1 << temp)) != 0) return null;
                scratch |= 1 << target;
                if (source < 8) dataBases |= 1 << source;
                else addressBases |= 1 << (source - 8);
                int pointer = target;
                if (source >= 8 && ((liveAddresses | pointers) & (1 << (source - 8))) == 0)
                    pointer = source - 8;
                else
                {
                    // When a store uses its dead base directly, its original
                    // address scratch is free for a second input sharing An.
                    // Only borrow registers already clobbered by this loop.
                    if ((pointers & (1 << pointer)) != 0)
                    {
                        int free = scratch & ~(pointers | reserved | liveAddresses);
                        if (free == 0) return null;
                        pointer = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
                    }
                    plan.Setup.Add(0x2040 | pointer << 9 | source);
                }
                if ((pointers & (1 << pointer)) != 0 || !pending.TryAdd(target, (pointer, width))) return null;
                pointers |= 1 << pointer;
                streams++;
                continue;
            }

            if (((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << counter)) != 0) return null;
            written |= facts.Effects.DefinesData;
            bool store = (word & 0xF1F8) is 0x1080 or 0x2080 or 0x3080;
            bool load = (word & 0xF1F8) is 0x1010 or 0x2010 or 0x3010 or 0xD090 or 0x9090 or 0x8090 or 0xC090;
            if (store || load)
            {
                int address = store ? word >> 9 & 7 : word & 7;
                int size = (word >> 12) switch { 1 => 1, 3 => 2, _ => 4 };
                if (!pending.Remove(address, out var access) || access.Width != size) return null;
                plan.Body.Add(store ? (word & 0xF1FF) | access.Pointer << 9 | 0x40 :
                    (word & ~7) | access.Pointer | 8);
            }
            else
            {
                if (!IsCountedLoopInstruction(op.Opcode) || facts.Effects.ReadsMemory != M68kMemorySet.None ||
                    facts.Effects.WritesMemory != M68kMemorySet.None) return null;
                otherAddresses |= facts.Effects.UsesAddress | facts.Effects.DefinesAddress;
                plan.Body.Add(word);
            }
        }
        if (streams < 2 || pending.Count != 0 || (written & dataBases) != 0 ||
            (scratch & (liveAddresses | addressBases)) != 0 ||
            ((scratch | addressBases) & (otherAddresses | reserved)) != 0 ||
            (otherAddresses & reserved) != 0) return null;
        return plan;
    }

    // Track the byte stride and displacement of a zero-based index as
    // the emitter scales it for the record and then for the element.
    private static bool TryScaledIndex(IReadOnlyList<M68kEmittedInstruction> code, ref int pos,
        int limit, int counter, bool allowStride, out int index, out int scale, out int displacement,
        bool allowDecrement = false, int comparedIndex = -1, bool allowDestructive = false)
    {
        index = counter;
        scale = 1;
        displacement = 0;
        if (pos >= limit) return false;
        // A copy in the header can feed both the loop comparison and
        // the first address calculation. The caller proves it dies here.
        if (comparedIndex >= 0) index = comparedIndex;
        else if ((code[pos].Opcode & 0xF1FF) == (0x2000 | counter))
        {
            index = code[pos++].Opcode >> 9 & 7;
            if (index == counter || pos >= limit) return false;
        }
        else if (allowStride && (code[pos].Opcode & 0xF180) == 0x7000)
        {
            // MOVEQ #stride,Dt / MULU.W Di,Dt. A zero-based DBRA
            // candidate visits only 0..65535, so the word product is exact.
            index = code[pos].Opcode >> 9 & 7;
            scale = code[pos++].Opcode & 127;
            if (scale == 0 || index == counter || pos >= limit ||
                code[pos++].Opcode != (0xC0C0 | index << 9 | counter)) return false;
        }
        // A terminal address calculation can consume the index itself.
        // Inside an induction loop the original index must survive.
        if (index != counter || allowDestructive)
        {
            while (pos < limit)
            {
                int op = code[pos].Opcode;
                int immediate = op >> 9 & 7;
                if (immediate == 0) immediate = 8;
                if (op == (0xD080 | index << 9 | index) || (op & 0xF1FF) == (0xE188 | index))
                {
                    int shift = (op >> 12) == 0xD ? 1 : immediate;
                    scale <<= shift;
                    displacement <<= shift;
                }
                else if (allowStride && (op & 0xF1FF) == (0x5080 | index)) displacement += immediate;
                else if (allowDecrement && (op & 0xF1FF) == (0x5180 | index)) displacement -= immediate;
                else if (allowDecrement && (op == (0x0480 | index) || op == (0x0680 | index)) &&
                    code[pos].Length == 6 && code[pos].ExtensionLong <= short.MaxValue)
                {
                    int delta = (int)code[pos].ExtensionLong;
                    displacement += (op & 0x0200) != 0 ? delta : -delta;
                }
                else break;
                if (scale > short.MaxValue || displacement is < short.MinValue or > short.MaxValue) return false;
                pos++;
            }
        }
        return pos < limit;
    }

    // Keep the address in the original An across the back edge. No additional
    // register, speculative read or change to the order of accesses is needed.
    private static PointerInduction? PlanPointerInduction(IReadOnlyList<M68kEmittedInstruction> code,
        int body, int limit, int counter, ushort liveAddresses, M68kInstructionDataflow dataflow,
        bool allowStride = false, int comparedIndex = -1)
    {
        int pos = body, temporaries = 0;
        if (!TryScaledIndex(code, ref pos, limit, counter, allowStride,
            out int index, out int scale, out int displacement, comparedIndex: comparedIndex)) return null;
        if (index != counter)
        {
            temporaries = 1 << index;
            if ((code[pos].Opcode & 0xF1FF) == (0x2000 | index))
            {
                index = code[pos++].Opcode >> 9 & 7;
                if (index == counter || pos >= limit) return null;
                temporaries |= 1 << index;
            }
        }

        int initialize = 0, baseMask = 0;
        if ((code[pos].Opcode & 0xF1F8) == 0x2040)
        {
            // MOVEA.L Db,An / ADDA.L Di,An / MOVE (An),Dn.
            initialize = code[pos++].Opcode;
            baseMask = 1 << (initialize & 7);
            int address = initialize >> 9 & 7;
            if ((baseMask & (temporaries | 1 << counter)) != 0 || pos + 1 >= limit ||
                code[pos++].Opcode != (0xD1C0 | address << 9 | index) ||
                (code[pos].Opcode & 0x3F) != (0x10 | address)) return null;
        }
        else
        {
            // A brief MC68000 index must be long, unscaled and have no displacement.
            if ((code[pos].Opcode & 0x38) != 0x30 || code[pos].Length != 4 ||
                code[pos].ExtensionWord != (index << 12 | 0x0800)) return null;
        }

        var load = code[pos];
        // Earlier load fusion may already have selected a memory source
        // for the arithmetic. Its destination is also an input.
        bool arithmetic = (load.Opcode & 0xF1C0) is 0xD080 or 0x9080 or 0xC080 or 0x8080;
        int width = arithmetic ? 4 : (load.Opcode >> 12) switch { 1 => 1, 2 => 4, 3 => 2, _ => 0 };
        int pointer = load.Opcode & 7, destination = load.Opcode >> 9 & 7;
        if (width == 0 || scale < width || !arithmetic && (load.Opcode & 0x01C0) != 0 || pointer == 7 ||
            arithmetic && (temporaries & (1 << destination)) != 0 ||
            destination == counter || (baseMask & (1 << destination)) != 0 ||
            !dataflow.TryGetFacts(load.Offset, out var facts) ||
            (liveAddresses & (1 << pointer)) != 0) return null;

        // A long load replaces all bits of its destination. A narrow load
        // still needs any live upper bits left by the original computation.
        if (!arithmetic && width == 4) temporaries &= ~(1 << destination);
        if ((temporaries & facts.LiveDataAfter) != 0) return null;
        for (int i = body; i <= pos; i++)
            if (code[i].Kind != M68kInstructionKind.Normal ||
                code[i].Length != (i == pos && initialize == 0 ? 4 : 2)) return null;
        int end = load.Offset + load.Length;
        if (scale == width && displacement == 0)
            return new(initialize, (load.Opcode & ~0x38) | 0x18, end, 1 << pointer, baseMask);
        int bytes = (displacement == 0 ? 2 : 4) + (scale <= 8 ? 2 : 4);
        if (!allowStride || bytes > end - code[body].Offset) return null;
        int mode = displacement == 0 ? 0x10 : 0x28;
        int operation = load.Opcode & ~0x38;
        // Inserting the advance between MOVE and its consumer would prevent
        // the ordinary load fold. Select the memory operand first.
        if (!arithmetic && width == 4 && pos + 1 < limit)
        {
            var use = code[pos + 1];
            int accumulator = use.Opcode >> 9 & 7;
            if (use.Length == 2 && use.Kind == M68kInstructionKind.Normal &&
                (use.Opcode & 0xF1F8) is 0xD080 or 0x9080 or 0x8080 or 0xC080 &&
                (use.Opcode & 7) == destination && accumulator != destination && accumulator != counter &&
                (baseMask & (1 << accumulator)) == 0 && dataflow.TryGetFacts(use.Offset, out var result) &&
                (result.LiveDataAfter & (1 << destination)) == 0)
            {
                operation = (use.Opcode & ~7) | pointer;
                end += 2;
            }
        }
        return new(initialize, operation | mode, end, 1 << pointer, baseMask, scale, displacement);
    }
}
