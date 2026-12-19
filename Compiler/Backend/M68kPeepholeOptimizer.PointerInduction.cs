/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private readonly record struct PointerInduction(int Initialize, int Load, int End, int AddressMask, int BaseMask);

    private sealed record ParallelPointers(List<int> Setup, List<int> Body);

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
                else plan.Setup.Add(copy.Opcode);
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

    // For a zero-based, unit-stride loop, recognize base + i * sizeof(T).
    // Keep the address in the original An across the back edge. No additional
    // register, speculative read or change to the order of accesses is needed.
    private static PointerInduction? PlanPointerInduction(IReadOnlyList<M68kEmittedInstruction> code,
        int body, int limit, int counter, ushort liveAddresses, M68kInstructionDataflow dataflow)
    {
        int pos = body, index = counter, scale = 1, temporaries = 0;
        if ((code[pos].Opcode & 0xF1FF) == (0x2000 | counter))
        {
            index = code[pos++].Opcode >> 9 & 7;
            if (index == counter || pos >= limit) return null;
            temporaries = 1 << index;
            int op = code[pos].Opcode;
            if (op == (0xE588 | index)) scale = 4;
            else if (op == (0xE388 | index) || op == (0xD080 | index << 9 | index)) scale = 2;
            if (scale != 1 && ++pos >= limit) return null;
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
        if (width != scale || !arithmetic && (load.Opcode & 0x01C0) != 0 || pointer == 7 ||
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
        return new(initialize, (load.Opcode & ~0x38) | 0x18, load.Offset + load.Length, 1 << pointer, baseMask);
    }
}
