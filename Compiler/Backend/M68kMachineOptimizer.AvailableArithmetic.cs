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
			int first = block.Predecessors[0];
			bool left = Available(first, out int a);
			if (block.Predecessors.Count == 1)
			{
				if (!left) continue;
				substitutions[value] = a;
			}
			else
			{
				int second = block.Predecessors[1];
				if (second == first) continue;
				bool right = Available(second, out int b);
				if (!left && !right) continue;
				if (left != right)
				{
					int source = left ? a : b;
					if (removed.Contains(source) ||
						!LiftPartial(blocks[left ? first : second], blocks[left ? second : first], source))
						continue;
					substitutions[value] = source;
				}
				else if (a == b) substitutions[value] = a;
				else
				{
					if (blocks[first].Successors.Count != 1 || blocks[second].Successors.Count != 1) continue;
					block.Phis.Add(new M68kMachinePhi(value, new Dictionary<int, int> { [first] = a, [second] = b }));
				}
			}
			removed.Add(value);

			// A short diamond executes the join on both paths. Lift the one
			// existing computation to the fork, where it replaces both copies
			// without an edge block, a new phi, or speculative execution.
			bool LiftPartial(M68kMachineBlock arm, M68kMachineBlock other, int source)
			{
				if (arm.Predecessors is not [var parent] || other.Predecessors is not [var sibling] ||
					parent != sibling || !transparent.ContainsKey(arm.Id) || !transparent.ContainsKey(other.Id) ||
					arm.Successors.Count != 1 || other.Successors.Count != 1 ||
					arm.Instructions.Count > 5 || other.Instructions.Count > 5 ||
					arm.Phis.Count != 0 || other.Phis.Count != 0) return false;
				var fork = blocks[parent];
				if (fork.LoopDepth != 0 || fork.Successors.Count != 2 ||
					fork.Instructions.LastOrDefault() is not
						{ Operation: M68kMachineOperation.ConditionalBranch, ConsumesConditionCodes: false } branch ||
					Boundary(branch) || !dominators[block.Id].Contains(parent)) return false;
				var op = arm.Instructions.FirstOrDefault(i => i.Definitions is [var id] && id == source);
				// Arm-local staging copies need not dominate the fork. Use the
				// join's actual operands, never the canonical alias IDs.
				var duplicate = block.Instructions.First(i => i.Definitions is [var id] && id == value);
				if (op == null || block.Phis.Any(p => duplicate.Uses.Contains(p.Definition)) ||
					block.Instructions.Any(i => i.Definitions.Any(duplicate.Uses.Contains)) ||
					branch.Definitions.Any(duplicate.Uses.Contains)) return false;
				// Keep compare/test producers adjacent to the branch so the
				// selector can still fuse them (including AND into BTST).
				int insert = fork.Instructions.Count - 1;
				if (insert > 0 && fork.Instructions[insert - 1] is { Definitions: [var condition] } test &&
					branch.Uses.Contains(condition) && !Boundary(test) &&
					!duplicate.Uses.Contains(condition))
				{
					insert--;
					while (insert > 0 && fork.Instructions[insert - 1] is
						{ Operation: M68kMachineOperation.Constant or M68kMachineOperation.Copy,
						  Definitions: [var input] } setup && test.Uses.Contains(input) &&
						!Boundary(setup) && !duplicate.Uses.Contains(input))
						insert--;
				}
				arm.Instructions.Remove(op);
				fork.Instructions.Insert(insert, duplicate with { Definitions = op.Definitions });
				return true;
			}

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
