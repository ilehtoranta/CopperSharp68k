/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Move only the last store on each edge. No access can observe a
	// different ordering, and the address must be the same private slice.
	internal static bool SinkFieldStores(M68kMachineFunction f, CompilationModule module)
	{
		if (f.HasExceptionHandlers || f.HasDynamicStackAllocation || f.LocalHomes.Count == 0 ||
			f.Blocks.Count < 3 || !f.Blocks.Any(b => b.Predecessors.Count == 2) ||
			f.Values.Values.Any(v => v.IsGcReference)) return false;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var defs = f.Blocks.SelectMany(b => b.Instructions).Where(i => i.Definitions.Length == 1)
			.ToDictionary(i => i.Definitions[0]);
		var memory = new M68kArithmeticFrameMemory(f, module, defs);
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		bool changed = false;
		foreach (var join in f.Blocks)
		{
			if (join.LoopDepth != 0 || join.Predecessors is not [var a, var b] || a == b ||
				a == join.Id || b == join.Id || join.Id == f.EntryBlockId) continue;
			var left = blocks[a];
			var right = blocks[b];
			if (Tail(left) is not { } x || Tail(right) is not { } y || x.Location != y.Location) continue;
			int merged = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
			join.Phis.Add(new(merged, new Dictionary<int, int> { [a] = x.Store.Uses[1], [b] = y.Store.Uses[1] }));
			left.Instructions.Remove(x.Address);
			left.Instructions.Remove(x.Copy);
			left.Instructions.Remove(x.Store);
			right.Instructions.Remove(y.Store);
			join.Instructions.InsertRange(0, [x.Address, x.Copy, x.Store with
			{
				Uses = [x.Store.Uses[0], merged], ExactMemoryAccesses = []
			}]);
			changed = true;
		}
		return changed;

		(M68kMachineInstruction Address, M68kMachineInstruction Copy, M68kMachineInstruction Store,
			M68kMemoryObject Location)? Tail(M68kMachineBlock block)
		{
			int n = block.Instructions.Count - 1;
			if (n >= 0 && block.Instructions[n].Operation == Op.Branch) n--;
			if (n < 2 || block.LoopDepth != 0 || block.Successors.Count != 1 ||
				block.Instructions[n] is not { Operation: Op.Store, Uses: [var owner, var value],
					SourceInstruction: { IsVolatile: false } source, MemoryEffect: M68kMachineMemoryEffect.Write,
					MemorySize: 0, IsSafepoint: false } store || source.OpCode != OpCodes.Stfld ||
				f.Values[value] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
					PrecoloredRegister: null } ||
				block.Instructions[n - 1] is not { Operation: Op.Copy, Uses: [var local], Definitions: [var dest],
					MemoryEffect: M68kMachineMemoryEffect.None } copy || dest != owner ||
				!defs.TryGetValue(local, out var address) || address.Operation != Op.LocalAddress ||
				!block.Instructions.Contains(address) || counts.GetValueOrDefault(local) != 1 ||
				counts.GetValueOrDefault(owner) != 1 ||
				!memory.TryField(store, out var offset, out var size) || size != 4 ||
				memory.FieldAt(owner, offset, size) is not { Kind: M68kMemoryObjectKind.FrameSlot,
					IsManagedRoot: false } location) return null;
			return (address, copy, store, location);
		}
	}
}
