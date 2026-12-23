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
	// A top-tested loop carries the field value in a header phi. On a
	// zero-trip path the exit writes back the original private frame bits.
	internal static bool PromoteLoopStore(M68kMachineFunction f, CompilationModule module)
	{
		if (f.HasExceptionHandlers || f.HasDynamicStackAllocation || f.LocalHomes.Count == 0 ||
			f.Blocks.Count < 4 || f.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair) ||
			!f.Blocks.Any(b => b.LoopDepth == 1 && b.Instructions.Any(i => i.Operation == Op.Store))) return false;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var defs = f.Blocks.SelectMany(b => b.Instructions).Where(i => i.Definitions.Length == 1)
			.ToDictionary(i => i.Definitions[0]);
		var memory = new M68kArithmeticFrameMemory(f, module, defs);
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		foreach (var body in f.Blocks)
		{
			if (body.LoopDepth != 1 || body.Predecessors is not [var h] ||
				body.Successors is not [var back] || back != h || body.Id == h) continue;
			var head = blocks[h];
			if (head.Id == f.EntryBlockId || head.Predecessors.Count != 2 || !head.Predecessors.Contains(body.Id) ||
				head.Successors is not [var work, var finish] || work != body.Id ||
				head.Instructions.LastOrDefault()?.Operation != Op.ConditionalBranch ||
				!head.Instructions.All(Scalar)) continue;
			var pre = blocks[head.Predecessors.First(p => p != body.Id)];
			var exit = blocks[finish];
			if (pre.LoopDepth != 0 || pre.Successors.Count != 1 || exit.Predecessors.Count != 1 ||
				pre.Instructions.LastOrDefault()?.Operation != Op.Branch || exit.LoopDepth != 0) continue;

			var code = body.Instructions;
			if (code.Where(i => !Scalar(i)).ToArray() is not [
				{ Operation: Op.Load, Uses: [var reader], Definitions: [var value], MemorySize: 0,
					MemoryEffect: M68kMachineMemoryEffect.Read, SourceInstruction: { IsVolatile: false } read } load,
				{ Operation: Op.Store, Uses: [var writer, var next], MemorySize: 0,
					MemoryEffect: M68kMachineMemoryEffect.Write, SourceInstruction: { IsVolatile: false } write } store] ||
				read.OpCode != OpCodes.Ldfld || write.OpCode != OpCodes.Stfld || load.IsSafepoint || store.IsSafepoint ||
				!Integer(value) || !Integer(next) || value == next ||
				!defs.TryGetValue(next, out var update) || !code.Contains(update) || !update.Uses.Contains(value) ||
				!IsPlainInteger(f, update) || counts.GetValueOrDefault(value) != 1 ||
				!Address(reader, code, out var readBase, out var readCopy) ||
				!Address(writer, code, out var writeBase, out var writeCopy) ||
				memory.AccessesFor(load) is not [{ Object: { Kind: M68kMemoryObjectKind.FrameSlot, Size: 4,
					IsManagedRoot: false } location }] ||
				memory.AccessesFor(store) is not [{ Object: var destination }] || destination != location ||
				!pre.Instructions.Any(i => i.Operation == Op.AggregateIndirectInitialize &&
					i.Uses is [var owner] && memory.FieldAt(owner, location.Offset, 4) == location)) continue;

			int initial = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
				f.Values[value].AllowedRegisters).Id;
			code.RemoveAll(i => i == readBase || i == readCopy || i == load ||
				i == writeBase || i == writeCopy || i == store);
			pre.Instructions.InsertRange(pre.Instructions.Count - 1, [readBase, readCopy,
				load with { Definitions = [initial], ExactMemoryAccesses = [] }]);
			head.Phis.Add(new(value, new Dictionary<int, int> { [pre.Id] = initial, [body.Id] = next }));
			exit.Instructions.InsertRange(0, [writeBase, writeCopy,
				store with { Uses = [writer, value], ExactMemoryAccesses = [] }]);
			return true;
		}
		return false;

		bool Integer(int id) => f.Values[id] is { Kind: CilStackValueKind.Int32,
			Width: M68kMachineValueWidth.Long, PrecoloredRegister: null };

		bool Address(int id, List<M68kMachineInstruction> code, out M68kMachineInstruction address,
			out M68kMachineInstruction copy)
		{
			address = copy = null!;
			return defs.TryGetValue(id, out copy!) && copy is { Operation: Op.Copy, Uses: [var local],
				MemoryEffect: M68kMachineMemoryEffect.None } && counts.GetValueOrDefault(id) == 1 &&
				defs.TryGetValue(local, out address!) && address.Operation == Op.LocalAddress &&
				counts.GetValueOrDefault(local) == 1 && code.Contains(copy) && code.Contains(address);
		}

		static bool Scalar(M68kMachineInstruction i) => !i.MayThrow && !i.IsSafepoint && i.LogicalCall == null &&
			(i.ExactMemoryAccesses.IsDefaultOrEmpty || i.Operation == Op.LocalAddress) &&
			i.SourceInstruction?.IsVolatile != true &&
			(i.MemoryEffect == M68kMachineMemoryEffect.None ||
				i.Operation == Op.Copy && i.MemoryEffect == M68kMachineMemoryEffect.Write) &&
			i.Operation is Op.LocalAddress or Op.Copy or Op.Constant or Op.Add or Op.Subtract or
				Op.And or Op.Or or Op.Xor or Op.Branch or Op.ConditionalBranch;
	}
}
