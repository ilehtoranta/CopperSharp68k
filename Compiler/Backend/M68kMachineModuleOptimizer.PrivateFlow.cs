/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineModuleOptimizer
{
	// A short single-use helper can share the caller's frame. Keep the
	// physical ABI of every nested call, including its precolored operands.
	private static bool InlinePrivateFlow(CilMethod method, M68kMachineFunction caller,
		M68kMachineInstruction call, M68kMachineFunction target)
	{
		if (!target.OptimizeCopyChains || target.HasDynamicStackAllocation || target.HasExceptionHandlers ||
			target.LocalHomes.Count != 0 || target.ArgumentHomes.Count != 0 ||
			target.Blocks.Count > 28 || InstructionCount(target) > 220 || InstructionCount(caller) > 1200 ||
			target.Blocks[0].Id != target.EntryBlockId || target.Blocks[0].Predecessors.Count != 0 ||
			target.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair || v.IsSpillTemporary) ||
			call.Origin == null || call.SourceInstruction?.OpCode != OpCodes.Call || call.HasExplicitPlatformBase ||
			call.StackVarargsRegister != null || call.RequiresLiveCallerFrame || call.ProducesConditionCodes ||
			call.ConsumesConditionCodes || call.LogicalCall is not { ArgumentValueIds: var args,
				ResultValueIds: var results } || results.Length > 1 || results.Length != call.Definitions.Length ||
			call.SourceInstruction.ConstrainedTypeToken is not null ||
			args.Length != call.Uses.Length || args.Any(i => caller.Values[i].IsRegisterPair)) return false;
		var block = caller.Blocks.Single(b => b.Instructions.Contains(call));
		int site = block.Instructions.IndexOf(call);
		if (site < 0 || target.ReservedRegisters.Bits != 0 || caller.ReservedRegisters.Bits != 0) return false;
		int first = site - args.Length;
		int next = site + 1 + results.Length;
		if (first < 0 || next >= block.Instructions.Count || block.LoopDepth != 0 && InstructionCount(target) > 40) return false;
		for (int i = first; i < site; i++)
		{
			var prefix = block.Instructions[i];
			if (!IsCallAbiPrefix(prefix, call, args) || prefix.Operation != Op.Copy ||
				prefix.Definitions is not [var staged] || !call.Uses.Contains(staged) ||
				prefix.Uses is not [var source] || source != args[call.Uses.IndexOf(staged)]) return false;
		}
		if (results.Length > 0 && (block.Instructions[site + 1] is not { Operation: Op.Copy,
			Uses: [var raw], Definitions: [var result] } || raw != call.Definitions[0] || result != results[0] ||
			caller.Values[result].PrecoloredRegister != null)) return false;

		var ids = new Dictionary<int, int>();
		var entry = target.Blocks[0];
		int returns = 0;
		foreach (var part in target.Blocks)
		{
			if (part.LoopDepth != 0 || part.IsExceptionEntry || part.ActiveExceptionRegionIds.Count != 0)
				return false;
			foreach (var op in part.Instructions)
			{
				if (op.Operation == Op.Argument)
				{
					if (part != entry || op.ArgumentIndex is not int arg || (uint)arg >= args.Length ||
						op.Definitions is not [var formal] || caller.Values[args[arg]].Width != target.Values[formal].Width ||
						caller.Values[args[arg]].IsGcReference) return false;
					ids.Add(formal, args[arg]);
					continue;
				}
				if (op.Operation == Op.Return)
				{
					if (op.Uses.Length != results.Length || op.ReturnBufferWritten ||
						op.Uses.Length != 0 && target.Values[op.Uses[0]].Width != caller.Values[results[0]].Width) return false;
					returns++;
					continue;
				}
				if (op.Operation == Op.Call &&
					!(op.SourceInstruction?.ConstrainedTypeToken != null && op.LogicalCall is
						{ DispatchKind: M68kMachineCallDispatchKind.Constrained, ResolvedTargets.Length: 1 }) &&
					(op.SourceInstruction?.OpCode != OpCodes.Call ||
					op.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct or
						M68kMachineCallDispatchKind.Import, RequiresNullCheck: false })) return false;
				if (op.ArgumentIndex != null || op.SpillSlotIndex != null ||
					op.BranchCondition?.SourceKind == M68kMachineConditionSourceKind.Predicate ||
					op.HasExplicitPlatformBase || op.RequiresLiveCallerFrame || op.StackVarargsRegister != null ||
					op.ManagedByrefProjection != M68kManagedByrefProjection.None || op.TransportsManagedByrefOwner ||
					op.CopiesAggregateArgument || op.BulkCopy != null || op.PushedFrameAddress != null ||
					op.SourceInstruction?.IsVolatile == true || (op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 ||
					!op.ExactMemoryAccesses.IsDefaultOrEmpty ||
					op.Operation is not (Op.Copy or Op.Constant or Op.Load or Op.Store or Op.Add or Op.Subtract or
						Op.Multiply or Op.And or Op.Or or Op.Xor or Op.Negate or Op.Not or Op.Shift or Op.Compare or
						Op.Convert or Op.Call or Op.Branch or Op.ConditionalBranch)) return false;
			}
		}
		if (returns == 0) return false;
		foreach (var (old, v) in target.Values)
		{
			if (ids.ContainsKey(old)) continue;
			var fresh = caller.CreateValue(v.Kind, v.Width, v.AllowedRegisters, v.PrecoloredRegister,
				isRematerializable: v.IsRematerializable, spillWeight: v.SpillWeight);
			ids.Add(old, fresh.Id);
			if (target.ManagedByrefTypes.TryGetValue(old, out var type)) caller.ManagedByrefTypes.Add(fresh.Id, type);
		}

		// Move the untouched continuation to a join. Only the predecessor
		// identity changes in its successor phis, even on a back edge.
		int nextBlock = caller.Blocks.Max(b => b.Id) + 1;
		var blocks = new Dictionary<int, M68kMachineBlock> { [entry.Id] = block };
		int insert = caller.Blocks.IndexOf(block) + 1;
		foreach (var part in target.Blocks.Skip(1))
		{
			var copy = new M68kMachineBlock(nextBlock++, call.IlOffset) { LoopDepth = block.LoopDepth };
			blocks.Add(part.Id, copy);
			caller.Blocks.Insert(insert++, copy);
		}
		var join = new M68kMachineBlock(nextBlock, block.Instructions[next].IlOffset) { LoopDepth = block.LoopDepth };
		caller.Blocks.Insert(insert, join);
		join.Instructions.AddRange(block.Instructions.Skip(next));
		block.Instructions.RemoveRange(first, block.Instructions.Count - first);
		join.Successors.AddRange(block.Successors);
		block.Successors.Clear();
		foreach (int id in join.Successors)
		{
			var dest = caller.Blocks.Single(b => b.Id == id);
			dest.Predecessors[dest.Predecessors.IndexOf(block.Id)] = join.Id;
			for (int j = 0; j < dest.Phis.Count; j++)
			{
				var phi = dest.Phis[j];
				var inputs = new Dictionary<int, int>(phi.Inputs);
				if (!inputs.Remove(block.Id, out int source)) continue;
				inputs.Add(join.Id, source);
				dest.Phis[j] = phi with { Inputs = inputs };
			}
		}
		var returned = new Dictionary<int, int>();
		foreach (var part in target.Blocks)
		{
			var current = blocks[part.Id];
			foreach (var phi in part.Phis)
				current.Phis.Add(new(ids[phi.Definition], phi.Inputs.ToDictionary(p => blocks[p.Key].Id, p => ids[p.Value])));
			foreach (int id in part.Successors) caller.AddEdge(current, blocks[id]);
			foreach (var op in part.Instructions)
			{
				if (op.Operation == Op.Argument) continue;
				var origin = (op.Origin ?? target.OriginAt(op.IlOffset, op.SourceInstruction))?
					.AtInlineSite(method, call.Origin.SourceInstruction);
				if (op.Operation == Op.Return)
				{
					if (results.Length != 0) returned.Add(current.Id, ids[op.Uses[0]]);
					current.Instructions.Add(caller.CreateInstruction(Op.Branch, call.IlOffset,
						sourceInstruction: new CilInstruction(call.IlOffset, OpCodes.Br, join.StartIlOffset, call.IlOffset + 1),
						origin: origin));
					caller.AddEdge(current, join);
					continue;
				}
				var logical = op.LogicalCall is { } nested ? nested with
				{
					ArgumentValueIds = Map(nested.ArgumentValueIds),
					ResultValueIds = Map(nested.ResultValueIds),
					Origin = origin!
				} : null;
				current.Instructions.Add(op with { Id = caller.CreateInstruction(op.Operation, call.IlOffset).Id,
					IlOffset = call.IlOffset, Uses = Map(op.Uses), Definitions = Map(op.Definitions),
					Origin = origin, LogicalCall = logical });
			}
		}
		if (results.Length != 0) join.Phis.Add(new(results[0], returned));
		caller.SynchronizeNormalEdges();
		return true;

		ImmutableArray<int> Map(ImmutableArray<int> values) => values.Select(v => ids[v]).ToImmutableArray();
	}
}
