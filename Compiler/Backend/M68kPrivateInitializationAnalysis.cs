/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/
namespace CopperSharp.Compiler.Backend;

/// <summary>Greatest fixed point of writes-before-observation for private local bytes.
/// Unknown uses escape a home; later unknown effects can observe escaped homes.
/// An unexposed home cannot be reached by a call without a derived address argument.
/// A cycle that never observes a home does not require its entry clear. Any
/// finite path to an observation before a write still retains initialization.</summary>
internal static class M68kPrivateInitializationAnalysis
{
    internal static IReadOnlySet<(int Home, int Offset)> FindOverwrites(
        M68kMachineFunction function, Func<M68kMachineInstruction, int> writtenBytes,
        Func<int, int>? catchScalarBytes = null)
    {
        var result = new HashSet<(int Home, int Offset)>();
        if (function.HasDynamicStackAllocation ||
            function.HasExceptionHandlers && (catchScalarBytes == null ||
                function.ExceptionFrameKind == M68kExceptionFrameKind.Full) ||
            !function.HasExceptionHandlers && (function.Values.Values.Any(v => v.IsGcReference) ||
                function.LocalHomes.Values.Any(h => h.HasGcReferences) ||
                function.ArgumentHomes.Values.Any(h => h.HasGcReferences))) return result;
        // A volatile effect can observe an escaped home, as accounted for below.
        // It cannot expose a private address that has not reached that operation.
        // Keep the effect and its ordering; prove initialization separately for
        // each home instead of rejecting every home in a volatile function.
        var homes = function.LocalHomes.Values.Where(h => h.Initialize && !h.HasGcReferences).ToArray();
        var addresses = new Dictionary<int, int>();
        var instructions = function.Blocks.SelectMany(b => b.Instructions).ToArray();
        foreach (var instruction in instructions)
            if ((instruction.Operation == M68kMachineOperation.LocalAddress || WritesAggregateHome(instruction)) &&
                instruction.ArgumentIndex is { } home &&
                instruction.Definitions is [var definition]) addresses[definition] = home;
        bool changed;
        do {
            changed = false;
            foreach (var instruction in instructions)
                if (instruction.Operation == M68kMachineOperation.Copy && instruction.Uses is [var source] &&
                    instruction.Definitions is [var destination] && addresses.TryGetValue(source, out var home) &&
                    !addresses.ContainsKey(destination)) { addresses[destination] = home; changed = true; }
        } while (changed);
        // Unknown derived pointers/phis cannot be silently treated as private.
        // Direct address users are observations unless recognized as writes.
        foreach (var home in homes) {
            // A private scalar has no observable padding. A wider read or
            // an address escape would invalidate that assumption.
            int width = 4;
            if (function.HasExceptionHandlers) {
                width = catchScalarBytes!(home.Index);
                if (width is not (1 or 2 or 4) || home.Size != 4 ||
                    instructions.Any(i => i.ArgumentIndex == home.Index &&
                        (i.Operation == M68kMachineOperation.LocalAddress || WritesAggregateHome(i) ||
                         i.Operation == M68kMachineOperation.LocalLoad &&
                            (i.MemoryOffset != 0 || i.Definitions is not [var value] ||
                             (int)function.Values[value].Width > width)))) continue;
            }
            bool IsAddressUse(M68kMachineInstruction instruction) => instruction.Uses.Any(v => addresses.GetValueOrDefault(v, -1) == home.Index);
            bool IsAddressOnly(M68kMachineInstruction instruction) => instruction.Operation == M68kMachineOperation.LocalAddress ||
                instruction.Operation == M68kMachineOperation.Copy && instruction.Uses is [var source] && addresses.ContainsKey(source);
            bool WritesThroughAddress(M68kMachineInstruction instruction) => instruction switch
            {
                { Operation: M68kMachineOperation.AggregateIndirectInitialize, Uses: [var destination] } =>
                    addresses.GetValueOrDefault(destination, -1) == home.Index,
                { Operation: M68kMachineOperation.AggregateIndirectStore or M68kMachineOperation.AggregateIndirectCopy,
                    Uses: [var destination, var source] } =>
                    addresses.GetValueOrDefault(destination, -1) == home.Index &&
                    addresses.GetValueOrDefault(source, -1) != home.Index,
                _ => false
            };
            var escapedIn = function.Blocks.ToDictionary(b => b.Id, _ => false);
            var escapedOut = function.Blocks.ToDictionary(b => b.Id, _ => false);
            do {
                changed = false;
                foreach (var block in function.Blocks) {
                    var incoming = block.ControlFlowPredecessors.Any(id => escapedOut.GetValueOrDefault(id));
                    var outgoing = incoming || block.Instructions.Any(i => IsAddressUse(i) && !IsAddressOnly(i) && !WritesThroughAddress(i)) ||
                        block.Phis.Any(phi => phi.Inputs.Values.Any(v => addresses.GetValueOrDefault(v, -1) == home.Index));
                    if (incoming != escapedIn[block.Id] || outgoing != escapedOut[block.Id]) {
                        escapedIn[block.Id] = incoming; escapedOut[block.Id] = outgoing; changed = true;
                    }
                }
            } while (changed);
            var observed = new Dictionary<int, bool>();
            foreach (var block in function.Blocks) {
                var escaped = escapedIn[block.Id] || block.Phis.Any(phi => phi.Inputs.Values.Any(v => addresses.GetValueOrDefault(v, -1) == home.Index));
                foreach (var instruction in block.Instructions) {
                    observed[instruction.Id] = IsAddressUse(instruction) && !IsAddressOnly(instruction) && !WritesThroughAddress(instruction) ||
                        instruction.Operation == M68kMachineOperation.LocalLoad && instruction.ArgumentIndex == home.Index ||
                        escaped && (instruction.MemoryEffect != M68kMachineMemoryEffect.None || instruction.IsSafepoint);
                    if (IsAddressUse(instruction) && !IsAddressOnly(instruction) && !WritesThroughAddress(instruction)) escaped = true;
                }
            }
            // This is a backward must analysis: start at the top and remove
            // bytes with a path to an observation before their first write.
            // Starting at the bottom makes an unrelated loop pin every home,
            // even when all accesses follow a complete overwrite after it.
            var entryWrites = function.Blocks.ToDictionary(b => b.Id, _ => Enumerable.Repeat(true, home.Size).ToArray());
            do {
                changed = false;
                foreach (var block in function.Blocks.AsEnumerable().Reverse()) {
                    var successors = block.ControlFlowSuccessors.ToArray();
                    var state = Enumerable.Range(0, home.Size).Select(index => successors.Length == 0
                        ? !escapedOut[block.Id]
                        : successors.All(id => entryWrites.TryGetValue(id, out var next) && next[index])).ToArray();
                    foreach (var instruction in block.Instructions.AsEnumerable().Reverse()) {
                        var offset = instruction.MemoryOffset;
                        var size = 0;
                        if (WritesThroughAddress(instruction)) { offset = 0; size = writtenBytes(instruction); }
                        else if ((instruction.Operation == M68kMachineOperation.LocalStore ||
                            WritesAggregateHome(instruction)) && instruction.ArgumentIndex == home.Index)
                            size = writtenBytes(instruction);
                        // Exact reads and escapes are authoritative, even when an
                        // instruction also writes. Reads occur before its write.
                        if (offset >= 0 && size > 0 && (long)offset + size <= home.Size)
                            Array.Fill(state, true, offset, size);
                        if (observed[instruction.Id]) Array.Fill(state, false);
                        foreach (var access in instruction.ExactMemoryAccesses)
                            if (access.Object.Kind == M68kMemoryObjectKind.FrameSlot && access.Object.Identity == home.Index.ToString() &&
                                access.Kind is M68kExactMemoryAccessKind.Read or M68kExactMemoryAccessKind.Escape) Array.Fill(state, false);
                    }
                    if (!state.SequenceEqual(entryWrites[block.Id])) { entryWrites[block.Id] = state; changed = true; }
                }
            } while (changed);
            // A fault can leave the try before any of the later stores in
            // its block. Treat every handler as an independent entry.
            var entry = entryWrites[function.EntryBlockId];
            if (function.HasExceptionHandlers && function.Blocks.Any(block => block.IsExceptionEntry &&
                !entryWrites[block.Id].Take(width).All(static written => written))) continue;
            for (var offset = 0; offset + 4 <= home.Size; offset += 4)
                if (Enumerable.Range(offset, width).All(index => entry[index])) result.Add((home.Index, offset));
        }
        return result;
    }
    // These loads and copies materialize their result in the indexed local
    // before exposing its address. Their source is still observed separately.
    private static bool WritesAggregateHome(M68kMachineInstruction instruction) =>
        instruction.Operation is M68kMachineOperation.AggregateFieldLoad or
            M68kMachineOperation.AggregateArrayLoad or M68kMachineOperation.AggregateIndirectLoad or
            M68kMachineOperation.AggregateIndirectCopy;
}
