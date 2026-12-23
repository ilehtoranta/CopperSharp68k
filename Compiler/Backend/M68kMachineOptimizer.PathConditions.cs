/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	private readonly record struct PathTest(int Value, M68kCondition Condition, uint Bound)
	{
		public bool Matches(uint x) => Condition switch
		{
			M68kCondition.Equal => x == Bound,
			M68kCondition.NotEqual => x != Bound,
			M68kCondition.Higher => x > Bound,
			M68kCondition.LowerOrSame => x <= Bound,
			M68kCondition.CarryClear => x >= Bound,
			M68kCondition.CarrySet => x < Bound,
			M68kCondition.GreaterOrEqual => (int)x >= (int)Bound,
			M68kCondition.LessThan => (int)x < (int)Bound,
			M68kCondition.GreaterThan => (int)x > (int)Bound,
			M68kCondition.LessOrEqual => (int)x <= (int)Bound,
			_ => throw new InvalidOperationException()
		};

		public bool? Over(M68kKnownBits.Bits bits)
		{
			if (Condition is M68kCondition.Equal or M68kCondition.NotEqual)
			{
				if ((Bound & bits.Zero) != 0 || (~Bound & bits.One) != 0)
					return Condition == M68kCondition.NotEqual;
				return (bits.Zero | bits.One) == uint.MaxValue ? Matches(bits.One) : null;
			}
			// Choose the sign bit first when finding signed extrema.
			bool signed = Condition is M68kCondition.GreaterOrEqual or M68kCondition.GreaterThan
				or M68kCondition.LessThan or M68kCondition.LessOrEqual;
			uint sign = signed ? 0x80000000u & ~(bits.Zero | bits.One) : 0;
			bool low = Matches(bits.One | sign);
			return low == Matches(~bits.Zero & ~sign) ? low : null;
		}

		public bool? Over(M68kIntegerRangeAnalysis.Bounds range)
		{
			// In signed order a predicate can change only at zero (unsigned
			// comparisons), the bound, or immediately after the bound.
			if (range.Minimum < int.MinValue || range.Maximum > int.MaxValue) return null;
			bool result = Matches(unchecked((uint)range.Minimum));
			ReadOnlySpan<long> cuts = [0, (int)Bound, (long)(int)Bound + 1];
			foreach (long cut in cuts)
				if (cut > range.Minimum && cut <= range.Maximum && Matches(unchecked((uint)cut)) != result)
					return null;
			return result;
		}

		public bool? Implies(bool taken, PathTest next)
		{
			// In unsigned order both predicates are constant between these
			// cut points, including the signed discontinuity at INT_MIN.
			ReadOnlySpan<uint> starts = [0, 0x80000000, Bound, unchecked(Bound + 1),
				next.Bound, unchecked(next.Bound + 1)];
			bool? result = null;
			foreach (uint x in starts)
			{
				if (Matches(x) != taken) continue;
				bool match = next.Matches(x);
				if (result.HasValue && result.Value != match) return null;
				result = match;
			}
			return result;
		}
	}

	internal static void FoldRangeBranches(M68kMachineFunction function, M68kIntegerRangeAnalysis ranges,
		M68kCpuTarget cpu, M68kKnownBits? knownBits)
	{
		var statistics = new MutableStatistics();
		bool changed = knownBits != null && FoldConstantsAndIdentities(function, statistics, knownBits);
		if (!FoldConstantBranches(function, statistics, null, ranges, knownBits) && !changed) return;
		RemoveUnreachableBlocks(function, statistics);
		CleanControlFlow(function, statistics);
		RemoveUnreferencedValues(function);
		function.OptimizationStatistics = Run(function, cpu);
	}

	private static Dictionary<int, bool> FindImpliedBranches(M68kMachineFunction function,
		Dictionary<int, M68kMachineBlock> blocks, Dictionary<int, M68kMachineConstant> constants,
		MutableStatistics statistics, M68kIntegerRangeAnalysis? ranges, M68kKnownBits? knownBits, out bool threaded)
	{
		threaded = false;
		var result = new Dictionary<int, bool>();
		if (function.HasExceptionHandlers || blocks.Count < 2) return result;
		var copies = new Dictionary<int, int>();
		foreach (var block in blocks.Values)
		foreach (var op in block.Instructions)
			if (op.Operation == M68kMachineOperation.Copy && op.Uses is [var input] &&
				op.Definitions is [var output] && Scalar(input) && Scalar(output))
				copies[output] = input;

		bool Scalar(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false };
		var tests = new Dictionary<int, PathTest>();
		var loopTests = new Dictionary<int, (int Left, int Right, M68kCondition Condition)>();
		foreach (var block in blocks.Values)
		{
			if (block.Successors is not [var a, var b] || a == b ||
				block.Instructions.LastOrDefault() is not
				{ Operation: M68kMachineOperation.ConditionalBranch, BranchCondition: null,
				  SourceInstruction.OpCode: var op, MayThrow: false, IsSafepoint: false,
				  MemoryEffect: M68kMachineMemoryEffect.None, LogicalCall: null } branch ||
				!branch.Clobbers.IsEmpty || !branch.ExactMemoryAccesses.IsDefaultOrEmpty ||
				branch.RequiresLiveCallerFrame || branch.TransportsManagedByrefOwner ||
				branch.Uses.Length is < 1 or > 2 || !Scalar(branch.Uses[0])) continue;
			if (block.LoopDepth > 0 && branch.Uses is [var lhs, var rhs] && Scalar(rhs) &&
				!branch.ConsumesConditionCodes && M68kCodeGenerator.TryGetRelationalBranch(op, out var relation))
				loopTests[block.Id] = (lhs, rhs, relation);
			uint bound = 0;
			if (branch.Uses.Length == 2)
			{
				if (!Scalar(branch.Uses[1]) ||
					!constants.TryGetValue(Resolve(copies, branch.Uses[1]), out var c) ||
					!c.TryGetIntegral(out var n)) continue;
				bound = unchecked((uint)n);
			}
			M68kCondition condition;
			if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S) condition = M68kCondition.Equal;
			else if (op == OpCodes.Brtrue || op == OpCodes.Brtrue_S) condition = M68kCondition.NotEqual;
			else if (branch.Uses.Length != 2 || !M68kCodeGenerator.TryGetRelationalBranch(op, out condition)) continue;
			int value = Resolve(copies, branch.Uses[0]);
			var test = new PathTest(value, condition, bound);
			if (constants.TryGetValue(value, out var known) && known.TryGetIntegral(out var bits))
				result[block.Id] = test.Matches(unchecked((uint)bits));
			else if (ranges?.Get(value) is { } range && test.Over(range) is bool proven)
				result[block.Id] = proven;
			else if (!branch.ConsumesConditionCodes && test.Over((knownBits ??= new(function)).Get(value)) is bool decided)
				result[block.Id] = decided;
			else tests[block.Id] = test;
		}
		// At a shared test, redirect just the proven taken edge. Other
		// incoming paths still execute the original test. No code cloning,
		// fall-through changes or new phi inputs are needed.
		foreach (var (id, prior) in tests)
		{
			var source = blocks[id];
			var join = blocks[source.Successors[0]];
			if (source.LoopDepth != 0 || join.LoopDepth != 0) continue;
			if (join.Id == id || join.Id == function.EntryBlockId || join.Predecessors.Count < 2 ||
				join.Instructions.Count != 1 || join.Phis.Count != 0 ||
				!tests.TryGetValue(join.Id, out var test) || prior.Value != test.Value ||
				prior.Implies(true, test) is not bool take) continue;
			var target = blocks[join.Successors[take ? 0 : 1]];
			if (target.Id == id || target.Phis.Count != 0 || target.LoopDepth != 0 ||
				source.Successors.Contains(target.Id)) continue;
			var branch = source.Instructions[^1];
			source.Instructions[^1] = branch with
			{
				SourceInstruction = branch.SourceInstruction! with { Operand = target.StartIlOffset }
			};
			source.Successors[0] = target.Id;
			join.Predecessors.Remove(id);
			target.Predecessors.Add(id);
			statistics.BranchesFolded++;
			threaded = true;
		}
		if (threaded) function.SynchronizeNormalEdges();

		foreach (var (id, test) in tests)
		{
			var child = blocks[id];
			if (child.LoopDepth != 0) continue;
			for (int depth = 0; depth < 8 && child.Id != function.EntryBlockId &&
				child.Predecessors is [var parent]; depth++)
			{
				if (blocks[parent].LoopDepth != 0) break;
				if (tests.TryGetValue(parent, out var prior) && prior.Value == test.Value &&
					prior.Implies(blocks[parent].Successors[0] == child.Id, test) is bool taken)
				{
					result[id] = taken;
					break;
				}
				child = blocks[parent];
			}
		}
		// A guard inside a loop applies on the edge into this iteration,
		// not on the next backedge. Only trace copies and single-input phis
		// on a chain with one entrance. Stop at any merge or updated value.
		if (loopTests.Count > 1)
		{
			var aliases = new Dictionary<int, int>(copies);
			foreach (var b in blocks.Values)
			{
				if (b.Predecessors is not [var pred] || b.Id == function.EntryBlockId) continue;
				foreach (var phi in b.Phis)
					if (phi.Inputs.Count == 1 && phi.Inputs.TryGetValue(pred, out int source) &&
						Scalar(source) && Scalar(phi.Definition)) aliases[phi.Definition] = source;
			}
			foreach (var (id, current) in loopTests)
			{
				var child = blocks[id];
				for (int depth = 0; depth < 8 && child.Id != function.EntryBlockId &&
					child.Predecessors is [var parent] && parent != id && blocks[parent].LoopDepth > 0; depth++)
				{
					if (loopTests.TryGetValue(parent, out var guard) &&
						Resolve(aliases, current.Left) == Resolve(aliases, guard.Left))
					{
						bool taken = blocks[parent].Successors[0] == child.Id;
						int left = Resolve(aliases, guard.Right), right = Resolve(aliases, current.Right);
						if (left == right)
						{
							// The low bit in the 68k condition code selects its complement.
							if (guard.Condition == current.Condition) result[id] = taken;
							else if (((int)guard.Condition ^ 1) == (int)current.Condition) result[id] = !taken;
						}
						else if (constants.TryGetValue(left, out var first) && first.TryGetIntegral(out var x) &&
							constants.TryGetValue(right, out var second) && second.TryGetIntegral(out var y))
						{
							var prior = new PathTest(current.Left, guard.Condition, unchecked((uint)x));
							var next = new PathTest(current.Left, current.Condition, unchecked((uint)y));
							if (prior.Implies(taken, next) is bool proven) result[id] = proven;
						}
						if (result.ContainsKey(id)) break;
					}
					child = blocks[parent];
				}
			}
		}
		if (!tests.Keys.Any(id => blocks[id].LoopDepth != 0) ||
			!tests.Keys.Any(id => blocks[id].LoopDepth == 0)) return result;

		var dominators = M68kControlFlowAnalysis.ComputeDominators(function);
		var phis = blocks.Values.SelectMany(b => b.Phis).ToDictionary(p => p.Definition);
		foreach (var (id, test) in tests)
		{
			if (blocks[id].LoopDepth == 0) continue;
			foreach (int parent in dominators[id])
			{
				if (blocks[parent].LoopDepth != 0 || !tests.TryGetValue(parent, out var prior)) continue;
				// A dominating block alone is insufficient. Every entry must
				// traverse the same edge of its conditional.
				var successors = blocks[parent].Successors;
				bool EdgeDominates(int edge) => edge != function.EntryBlockId &&
					blocks[edge].Predecessors is [var from] && from == parent && dominators[id].Contains(edge);
				bool taken = EdgeDominates(successors[0]);
				if (!taken && !EdgeDominates(successors[1])) continue;
				if (prior.Implies(taken, test) is bool outcome && Unchanged(test.Value, prior.Value))
				{
					result[id] = outcome;
					break;
				}
			}
		}
		return result;

		// Follow all backedges through copy/phi cycles. Any other definition,
		// including an updated induction variable, invalidates the proof.
		bool Unchanged(int value, int original)
		{
			var pending = new Stack<int>();
			var seen = new HashSet<int>();
			pending.Push(value);
			while (pending.TryPop(out int input))
			{
				int root = Resolve(copies, input);
				if (!seen.Add(root) || root == original) continue;
				if (!Scalar(root) || !phis.TryGetValue(root, out var phi) || phi.Inputs.Count == 0) return false;
				foreach (int incoming in phi.Inputs.Values) pending.Push(incoming);
			}
			return seen.Contains(original);
		}
	}
}
