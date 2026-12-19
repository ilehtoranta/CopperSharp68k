/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Physical staging copies may be essential even when they carry the
	// same scalar. Canonicalize operands only for expression lookup. Never
	// substitute a constant or a copy from a different control-flow path.
	private static bool ReuseAvailableArithmetic(
		M68kMachineFunction function,
		MutableStatistics statistics,
		IReadOnlyDictionary<int, HashSet<int>> dominators)
	{
		if (function.Blocks.Count < 2 || function.HasExceptionHandlers) return false;
		var aliases = new Dictionary<int, int>();
		var constants = new Dictionary<M68kMachineConstant, int>();
		foreach (var block in function.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op.Operation is not (M68kMachineOperation.Copy or M68kMachineOperation.Constant) ||
				op.Definitions is not [var id] || !Scalar(id) || Boundary(op)) continue;
			if (op.Operation == M68kMachineOperation.Copy && op.AllowCopyCoalescing &&
				op.Uses is [var input] && Scalar(input))
				aliases[id] = input;
			else if (op.Operation == M68kMachineOperation.Constant &&
				op.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } constant &&
				!constants.TryAdd(constant, id))
				aliases[id] = constants[constant];
		}

		// Record expressions available on block exit and potential consumers
		// before the first barrier. Build both tables before rewriting, so the
		// result does not depend on the layout order of the blocks.
		var exits = new Dictionary<(int Block, ExpressionKey Key), int>();
		var consumers = new List<(M68kMachineBlock Block, ExpressionKey Key, int Value)>();
		var transparent = new Dictionary<int, int>();
		foreach (var block in function.Blocks)
		{
			if (block.IsExceptionEntry || block.LoopDepth != 0 || block.ActiveExceptionRegionIds.Count != 0 ||
				block.PredecessorEdges.Any(e => e.Kind != M68kMachineEdgeKind.Normal)) continue;
			int lastBarrier = block.Instructions.FindLastIndex(Boundary);
			bool open = block.Id != function.EntryBlockId && block.Predecessors.Count is 1 or 2 &&
				!block.Predecessors.Any(p => dominators[p].Contains(block.Id));
			if (open && lastBarrier < 0 && block.Predecessors is [var parent])
				transparent.Add(block.Id, parent);
			for (int n = 0; n < block.Instructions.Count; n++)
			{
				var op = block.Instructions[n];
				if (Boundary(op)) { open = false; continue; }
				if (op.Operation is not (M68kMachineOperation.Add or M68kMachineOperation.Subtract or
					M68kMachineOperation.And or M68kMachineOperation.Or or M68kMachineOperation.Xor or
					M68kMachineOperation.Multiply) ||
					op.Uses is not [var left, var right] || op.Definitions is not [var result] ||
					!Scalar(result) || !Scalar(left) || !Scalar(right) ||
					!TryCreateExpressionKey(op, aliases, out var key)) continue;
				if (n > lastBarrier) exits[(block.Id, key)] = result;
				if (open) consumers.Add((block, key, result));
			}
		}
		if (consumers.Count == 0) return false;
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var substitutions = new Dictionary<int, int>();
		var removed = new HashSet<int>();
		foreach (var (block, key, value) in consumers)
		{
			// A single incoming definition must reach every predecessor. If
			// each arm computed its own result, merge those results using the
			// original destination. No computation is inserted on a new path.
			int first = block.Predecessors[0];
			if (!Available(first, out int a)) continue;
			if (block.Predecessors.Count == 1) substitutions[value] = a;
			else
			{
				int second = block.Predecessors[1];
				if (second == first || !Available(second, out int b)) continue;
				if (a == b) substitutions[value] = a;
				else
				{
					if (blocks[first].Successors.Count != 1 || blocks[second].Successors.Count != 1) continue;
					block.Phis.Add(new M68kMachinePhi(value, new Dictionary<int, int> { [first] = a, [second] = b }));
				}
			}
			removed.Add(value);

			bool Available(int predecessor, out int result)
			{
				// Stop at joins, exceptional edges and backedges. Keeping the
				// live-range extension short limits pressure on the eight Dn.
				result = -1;
				for (int depth = 0; depth < 8; depth++)
				{
					if (exits.TryGetValue((predecessor, key), out result))
						return CanSubstitute(function, value, result);
					if (!transparent.TryGetValue(predecessor, out predecessor)) break;
				}
				return false;
			}
		}
		if (removed.Count == 0) return false;
		if (substitutions.Count != 0) ApplySubstitutions(function, substitutions);
		foreach (var block in function.Blocks)
			statistics.CommonExpressionsRemoved += block.Instructions.RemoveAll(op =>
				op.Definitions is [var result] && removed.Contains(result));
		return true;

		bool Scalar(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			  PrecoloredRegister: null, IsGcReference: false, IsSpillTemporary: false };

		static bool Boundary(M68kMachineInstruction op) =>
			op.Operation == M68kMachineOperation.Call || op.LogicalCall != null ||
			op.MayThrow || op.IsSafepoint || op.RequiresLiveCallerFrame || op.TransportsManagedByrefOwner ||
			!op.Clobbers.IsEmpty || op.MemoryEffect != M68kMachineMemoryEffect.None ||
			!op.ExactMemoryAccesses.IsDefaultOrEmpty;
	}
}
