/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static class M68kControlFlowAnalysis
{
	public static IReadOnlyDictionary<int, HashSet<int>> ComputeDominators(
		M68kMachineFunction function)
	{
		using var profile = M68kOptimizationProfiler.Measure("control-flow.dominators");
		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		var roots = function.Blocks
			.Where(block =>
				block.Id == function.EntryBlockId ||
				block.IsExceptionEntry)
			.Select(static block => block.Id)
			.ToHashSet();
		var reachable = new HashSet<int>();
		var work = new Stack<int>(roots);
		while (work.TryPop(out var blockId))
		{
			if (!reachable.Add(blockId))
			{
				continue;
			}
			foreach (var successor in blocks[blockId].ControlFlowSuccessors)
			{
				work.Push(successor);
			}
		}
		if (reachable.Count != blocks.Count)
		{
			var missing = blocks.Keys.Where(id => !reachable.Contains(id));
			throw new InvalidOperationException(
				$"Invalid machine IR for '{function.DisplayName}': " +
				$"unreachable blocks {string.Join(",", missing)}.");
		}

		// Block IDs need not be dense or ordered. Compact indices keep the same
		// fixed-point equations and sweep order without copying and intersecting
		// a full hash set for every block. Only the final sets escape this call.
		var count = function.Blocks.Count;
		var wordCount = (count + 63) / 64;
		var indices = function.Blocks.Select((block, index) => (block.Id, index))
			.ToDictionary(static item => item.Id, static item => item.index);
		var predecessors = new int[count][];
		var rootBlocks = new bool[count];
		var bits = new ulong[checked(count * wordCount)];
		var intersection = new ulong[wordCount];
		for (var index = 0; index < count; index++)
		{
			var block = function.Blocks[index];
			predecessors[index] = block.ControlFlowPredecessors.Select(id => indices[id]).ToArray();
			var row = bits.AsSpan(index * wordCount, wordCount);
			if (rootBlocks[index] = roots.Contains(block.Id)) row[index / 64] = 1UL << (index & 63);
			else
			{
				row.Fill(ulong.MaxValue);
				row[^1] >>= wordCount * 64 - count;
			}
		}
		var changed = true;
		while (changed)
		{
			changed = false;
			for (var index = 0; index < count; index++)
			{
				if (rootBlocks[index]) continue;
				intersection.AsSpan().Clear();
				var firstPredecessor = true;
				foreach (var predecessor in predecessors[index])
				{
					var input = bits.AsSpan(predecessor * wordCount, wordCount);
					if (firstPredecessor)
					{
						input.CopyTo(intersection);
						firstPredecessor = false;
					}
					else
						for (var word = 0; word < wordCount; word++) intersection[word] &= input[word];
				}
				intersection[index / 64] |= 1UL << (index & 63);
				var row = bits.AsSpan(index * wordCount, wordCount);
				if (!row.SequenceEqual(intersection))
				{
					intersection.CopyTo(row);
					changed = true;
				}
			}
		}
		var dominators = new Dictionary<int, HashSet<int>>(count);
		for (var index = 0; index < count; index++)
		{
			var result = new HashSet<int>();
			for (var word = 0; word < wordCount; word++)
			{
				var remaining = bits[index * wordCount + word];
				while (remaining != 0)
				{
					result.Add(function.Blocks[word * 64 + BitOperations.TrailingZeroCount(remaining)].Id);
					remaining &= remaining - 1;
				}
			}
			dominators.Add(function.Blocks[index].Id, result);
		}
		return dominators;
	}

	public static void ComputeLoopDepths(M68kMachineFunction function)
	{
		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		var dominators = ComputeDominators(function);
		foreach (var block in function.Blocks)
		{
			block.LoopDepth = 0;
		}
		foreach (var source in function.Blocks)
		{
			foreach (var headerId in source.Successors)
			{
				if (!dominators[source.Id].Contains(headerId))
				{
					continue;
				}
				var loop = new HashSet<int> { headerId, source.Id };
				var work = new Stack<int>();
				if (source.Id != headerId)
				{
					work.Push(source.Id);
				}
				while (work.TryPop(out var blockId))
				{
					foreach (var predecessor in blocks[blockId].Predecessors)
					{
						if (loop.Add(predecessor))
						{
							work.Push(predecessor);
						}
					}
				}
				foreach (var blockId in loop)
				{
					blocks[blockId].LoopDepth++;
				}
			}
		}
	}
}

internal static class M68kMachineCostAnalysis
{
	private const long MaximumBlockWeight = 1_000_000_000;

	public static void Apply(M68kMachineFunction function)
	{
		var weights = function.Values.Keys.ToDictionary(
			static value => value,
			static _ => 0L);
		var rematerializable = new HashSet<int>();
		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		foreach (var block in function.Blocks)
		{
			var blockWeight = LoopWeight(block.LoopDepth);
			foreach (var phi in block.Phis)
			{
				weights[phi.Definition] = SaturatingAdd(
					weights[phi.Definition],
					blockWeight);
				foreach (var (predecessor, input) in phi.Inputs)
				{
					weights[input] = SaturatingAdd(
						weights[input],
						LoopWeight(blocks[predecessor].LoopDepth));
				}
			}
			foreach (var instruction in block.Instructions)
			{
				foreach (var use in instruction.Uses)
				{
					weights[use] = SaturatingAdd(
						weights[use],
						checked(blockWeight * 2));
				}
				foreach (var definition in instruction.Definitions)
				{
					weights[definition] = SaturatingAdd(
						weights[definition],
						blockWeight);
					if (instruction.Operation is
						M68kMachineOperation.Constant or
						M68kMachineOperation.Address)
					{
						rematerializable.Add(definition);
					}
				}
			}
		}

		foreach (var valueId in function.Values.Keys.ToArray())
		{
			var value = function.Values[valueId];
			function.Values[valueId] = value with
			{
				IsRematerializable =
					value.IsRematerializable ||
					rematerializable.Contains(valueId),
				// A reload is the result of an earlier spill decision. Selecting the
				// short-lived reload again cannot reduce pressure and makes iterative
				// allocation cycle forever around large outgoing calls. Prefer spilling
				// one of its still-live neighbors so the reload has a usable scratch.
				SpillWeight = value.IsSpillTemporary
					? long.MaxValue
					: Math.Max(1, weights[valueId])
			};
		}
	}

	private static long LoopWeight(int depth)
	{
		var result = 1L;
		for (var index = 0; index < depth; index++)
		{
			if (result >= MaximumBlockWeight / 10)
			{
				return MaximumBlockWeight;
			}
			result *= 10;
		}
		return result;
	}

	private static long SaturatingAdd(long left, long right) =>
		left >= long.MaxValue - right ? long.MaxValue : left + right;
}

internal static class M68kAddressRegisterEligibility
{
	public static void Apply(M68kMachineFunction function)
	{
		var candidates = new HashSet<int>();
		// Limit this to the known integer D0 return ABI. Transparent structs
		// have separate carrier and clobber decisions at their call boundaries.
		var integerReturn = function.SourceMethod?.Signature.ReturnType is
			{ Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger or CilTypeKind.NativeInteger, Size: 4 };
		// A scalar transported in an address register need not be copied into
		// a data register merely to forward it to address-compatible uses.
		foreach (var copy in function.Blocks.SelectMany(block => block.Instructions))
			if (copy.Operation == M68kMachineOperation.Copy && copy.Uses is [var source] &&
				copy.Definitions is [var destination] &&
				function.Values[source].PrecoloredRegister is >= M68kRegister.A0 and <= M68kRegister.A6)
				AddCandidate(destination);

		foreach (var instruction in function.Blocks
			.SelectMany(static block => block.Instructions))
		{
			if (instruction.AllowsAddressRegisterResult && instruction.Definitions is [var loaded])
				AddCandidate(loaded);
			// A pointer read into an integer can often flow straight to an
			// address operand. The use checks below still reject narrow and
			// condition-code-dependent operations.
			if (function.OptimizeCopyChains && instruction.Operation == M68kMachineOperation.Copy &&
				instruction.Uses is [var source] && instruction.Definitions is [var dest] &&
				function.Values[dest].AllowedRegisters == M68kRegisterSet.Address)
				AddCandidate(source);
			if (!IsFlagIndependentLongArithmetic(instruction) ||
				instruction.Uses.Length < 1 ||
				instruction.Definitions.Length != 1)
			{
				continue;
			}
			AddCandidate(instruction.Uses[0]);
			AddCandidate(instruction.Definitions[0]);
		}

		bool changed;
		do
		{
			changed = false;
			foreach (var instruction in function.Blocks
				.SelectMany(static block => block.Instructions)
				.Where(static instruction =>
					instruction.Operation == M68kMachineOperation.Copy &&
					instruction.Uses.Length == 1 &&
					instruction.Definitions.Length == 1))
			{
				if (candidates.Contains(instruction.Uses[0]) ||
					candidates.Contains(instruction.Definitions[0]))
				{
					changed |= AddCandidate(instruction.Uses[0]);
					changed |= AddCandidate(instruction.Definitions[0]);
				}
			}
			foreach (var phi in function.Blocks.SelectMany(static block => block.Phis))
			{
				var values = phi.Inputs.Values.Append(phi.Definition).Distinct().ToArray();
				if (!values.Any(candidates.Contains))
				{
					continue;
				}
				foreach (var value in values)
				{
					changed |= AddCandidate(value);
				}
			}
		}
		while (changed);

		foreach (var block in function.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				for (var index = 0; index < instruction.Uses.Length; index++)
				{
					if (candidates.Contains(instruction.Uses[index]) &&
						!CanUseAddressRegister(instruction, index, integerReturn) &&
						!(function.OptimizeCopyChains &&
							instruction.Operation is M68kMachineOperation.ConditionalBranch or M68kMachineOperation.Compare &&
							instruction.BranchCondition?.SourceKind is null or M68kMachineConditionSourceKind.Compare or M68kMachineConditionSourceKind.Test &&
							!instruction.ConsumesConditionCodes && instruction.Uses.Length is 1 or 2 &&
							instruction.Uses.All(v => function.Values[v].Width == M68kMachineValueWidth.Long)))
					{
						candidates.Remove(instruction.Uses[index]);
					}
				}
				foreach (var definition in instruction.Definitions)
				{
					if (candidates.Contains(definition) &&
						!CanDefineAddressRegister(instruction))
					{
						candidates.Remove(definition);
					}
				}
			}
		}

		foreach (var valueId in candidates)
		{
			var value = function.Values[valueId];
			function.Values[valueId] = value with
			{
				AllowedRegisters = M68kRegisterSet.DataOrAddress
			};
		}

		bool AddCandidate(int valueId)
		{
			var value = function.Values[valueId];
			return value.Kind == CilStackValueKind.Int32 &&
				value.Width == M68kMachineValueWidth.Long &&
				value.PrecoloredRegister is null &&
				value.AllowedRegisters == M68kRegisterSet.Data &&
				candidates.Add(valueId);
		}
	}

	private static bool IsFlagIndependentLongArithmetic(
		M68kMachineInstruction instruction)
	{
		if (instruction.Operation is not
			M68kMachineOperation.Add and not M68kMachineOperation.Subtract)
		{
			return false;
		}
		var op = instruction.SourceInstruction?.OpCode;
		return op != System.Reflection.Emit.OpCodes.Add_Ovf &&
			op != System.Reflection.Emit.OpCodes.Add_Ovf_Un &&
			op != System.Reflection.Emit.OpCodes.Sub_Ovf &&
			op != System.Reflection.Emit.OpCodes.Sub_Ovf_Un;
	}

	private static bool CanUseAddressRegister(
		M68kMachineInstruction instruction,
		int useIndex, bool integerReturn) =>
		instruction.Operation switch
		{
			// Long scalar returns already copy their allocated carrier into D0.
			// MOVE.L An,D0 costs the same as MOVE.L Dn,D0 and needs no saved Dn.
			M68kMachineOperation.Copy => true,
			M68kMachineOperation.Return => integerReturn,
			M68kMachineOperation.Add or M68kMachineOperation.Subtract =>
				useIndex == 0 && IsFlagIndependentLongArithmetic(instruction),
			M68kMachineOperation.LocalStore or
			M68kMachineOperation.ArgumentStore or
			M68kMachineOperation.Store or
			M68kMachineOperation.OutgoingArgumentPush => true,
			_ => false
		};

	private static bool CanDefineAddressRegister(
		M68kMachineInstruction instruction) =>
		instruction.Operation == M68kMachineOperation.Copy ||
		instruction.AllowsAddressRegisterResult && !instruction.ProducesConditionCodes && !instruction.ConsumesConditionCodes ||
		IsFlagIndependentLongArithmetic(instruction);
}

internal sealed class M68kLivenessInfo
{
	public Dictionary<int, HashSet<int>> Use { get; } = new();

	public Dictionary<int, HashSet<int>> Def { get; } = new();

	public Dictionary<int, HashSet<int>> LiveIn { get; } = new();

	public Dictionary<int, HashSet<int>> LiveOut { get; } = new();
}

internal sealed record M68kInstructionLiveness(
	IReadOnlyDictionary<int, HashSet<int>> LiveBefore,
	IReadOnlyDictionary<int, HashSet<int>> LiveAfter);

internal static class M68kLivenessAnalysis
{
	public static M68kLivenessInfo Analyze(M68kMachineFunction function)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.block-liveness");
		M68kMachineIrVerifier.Verify(function);
		var result = new M68kLivenessInfo();
		foreach (var block in function.Blocks)
		{
			var use = new HashSet<int>();
			var def = block.Phis
				.Select(static phi => phi.Definition)
				.ToHashSet();
			foreach (var instruction in block.Instructions)
			{
				foreach (var value in instruction.Uses)
				{
					if (!def.Contains(value))
					{
						use.Add(value);
					}
				}
				def.UnionWith(instruction.Definitions);
			}

			result.Use.Add(block.Id, use);
			result.Def.Add(block.Id, def);
			result.LiveIn.Add(block.Id, new HashSet<int>());
			result.LiveOut.Add(block.Id, new HashSet<int>());
		}

		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		// Scratch sets never alias retained results. Exchange storage only when
		// a block changes; keep the original sweep and fixed-point equations.
		var liveOut = new HashSet<int>();
		var liveIn = new HashSet<int>();
		var edgeLive = new HashSet<int>();
		var changed = true;
		while (changed)
		{
			M68kOptimizationProfiler.Count("allocation.liveness-rounds");
			changed = false;
			for (var index = function.Blocks.Count - 1; index >= 0; index--)
			{
				var block = function.Blocks[index];
				M68kOptimizationProfiler.Count("allocation.liveness-block-visits");
				liveOut.Clear();
				foreach (var edge in block.SuccessorEdges)
				{
					var successorId = edge.TargetBlockId;
					var successor = blocks[successorId];
					edgeLive.Clear();
					edgeLive.UnionWith(result.LiveIn[successorId]);
					foreach (var phi in successor.Phis) edgeLive.Remove(phi.Definition);
					if (edge.Kind == M68kMachineEdgeKind.Normal)
					{
						foreach (var phi in successor.Phis)
						{
							if (phi.Inputs.TryGetValue(block.Id, out var input))
							{
								edgeLive.Add(input);
							}
						}
					}
					liveOut.UnionWith(edgeLive);
				}

				liveIn.Clear();
				liveIn.UnionWith(liveOut);
				liveIn.ExceptWith(result.Def[block.Id]);
				liveIn.UnionWith(result.Use[block.Id]);
				if (!liveOut.SetEquals(result.LiveOut[block.Id]))
				{
					var previous = result.LiveOut[block.Id];
					result.LiveOut[block.Id] = liveOut;
					liveOut = previous;
					changed = true;
				}
				if (!liveIn.SetEquals(result.LiveIn[block.Id]))
				{
					var previous = result.LiveIn[block.Id];
					result.LiveIn[block.Id] = liveIn;
					liveIn = previous;
					changed = true;
				}
			}
		}

		return result;
	}

	public static M68kInstructionLiveness AnalyzeInstructions(
		M68kMachineFunction function,
		M68kLivenessInfo blockLiveness)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.instruction-liveness");
		var liveBefore = new Dictionary<int, HashSet<int>>();
		var liveAfter = new Dictionary<int, HashSet<int>>();
		foreach (var block in function.Blocks)
		{
			var live = new HashSet<int>(blockLiveness.LiveOut[block.Id]);
			for (var index = block.Instructions.Count - 1; index >= 0; index--)
			{
				var instruction = block.Instructions[index];
				liveAfter.Add(instruction.Id, new HashSet<int>(live));
				live.ExceptWith(instruction.Definitions);
				live.UnionWith(instruction.Uses);
				liveBefore.Add(instruction.Id, new HashSet<int>(live));
			}
		}
		return new M68kInstructionLiveness(liveBefore, liveAfter);
	}
}

internal sealed class M68kInterferenceGraph
{
	private readonly Dictionary<int, HashSet<int>> _neighbors;
	private readonly HashSet<(int Left, int Right)> _coalescableCopies = new();
	private readonly HashSet<(int Left, int Right)> _equivalentCopies = new();
	private readonly HashSet<(int Left, int Right)> _wholePairOverlaps = new();
	private readonly Dictionary<(int Left, int Right), int> _copyPreferenceWeights = new();

	public M68kInterferenceGraph(IEnumerable<int> values)
	{
		_neighbors = values.ToDictionary(
			static value => value,
			static _ => new HashSet<int>());
	}

	public Dictionary<int, M68kRegisterSet> ForbiddenRegisters { get; } = new();
	public HashSet<int> LoopQuickConstants { get; } = new();

	public HashSet<(int Left, int Right)> CopyPreferences { get; } = new();
	public int CopyPreferenceWeight(int left, int right) =>
		_copyPreferenceWeights.GetValueOrDefault(Order(left, right));
	public IReadOnlySet<(int Left, int Right)> EquivalentCopies => _equivalentCopies;
	public IReadOnlySet<(int Left, int Right)> WholePairOverlaps => _wholePairOverlaps;

	public void RequireWholePairOverlap(int left, int right)
	{
		if (left != right) _wholePairOverlaps.Add(Order(left, right));
	}

	public IReadOnlySet<int> Neighbors(int value) => _neighbors[value];

	public void AddEdge(int left, int right)
	{
		if (left == right || _coalescableCopies.Contains(Order(left, right)))
		{
			return;
		}
		_neighbors[left].Add(right);
		_neighbors[right].Add(left);
	}

	public void AddForbidden(int value, M68kRegisterSet registers)
	{
		ForbiddenRegisters.TryGetValue(value, out var prior);
		ForbiddenRegisters[value] = new M68kRegisterSet(
			(ushort)(prior.Bits | registers.Bits));
	}

	public void AddCopyPreference(int left, int right)
	{
		if (left != right)
		{
			var pair = Order(left, right);
			CopyPreferences.Add(pair);
			_copyPreferenceWeights.TryGetValue(pair, out var prior);
			_copyPreferenceWeights[pair] = prior == int.MaxValue ? prior : prior + 1;
		}
	}

	public void AddCoalescableCopy(int left, int right)
	{
		if (left == right)
		{
			return;
		}
		var pair = Order(left, right);
		_coalescableCopies.Add(pair);
		AddCopyPreference(left, right);
		_neighbors[left].Remove(right);
		_neighbors[right].Remove(left);
	}

	public void FinalizeCoalescableCopies()
	{
		var adjacency = _neighbors.Keys.ToDictionary(
			static value => value,
			static _ => new List<int>());
		foreach (var (left, right) in _coalescableCopies)
		{
			adjacency[left].Add(right);
			adjacency[right].Add(left);
		}
		var visited = new HashSet<int>();
		foreach (var start in adjacency.Keys.Order())
		{
			if (!visited.Add(start) || adjacency[start].Count == 0)
			{
				continue;
			}
			var component = new List<int>();
			var pending = new Stack<int>();
			pending.Push(start);
			while (pending.TryPop(out var value))
			{
				component.Add(value);
				foreach (var neighbor in adjacency[value])
				{
					if (visited.Add(neighbor))
					{
						pending.Push(neighbor);
					}
				}
			}
			foreach (var left in component)
			{
				foreach (var right in component)
				{
					_neighbors[left].Remove(right);
					if (left != right) _equivalentCopies.Add(Order(left, right));
				}
			}
		}
	}

	private static (int Left, int Right) Order(int left, int right) =>
		left < right ? (left, right) : (right, left);
}

internal static class M68kInterferenceBuilder
{
	internal static (int Input, int Result, bool ForBranch)? NarrowCopy(
		M68kMachineFunction function, M68kMachineBlock block, int index)
	{
		var ops = block.Instructions;
		if (index + 1 >= ops.Count || ops[index] is not
			{ Operation: M68kMachineOperation.Convert, Uses: [var input], Definitions: [var result] } ||
			ops[index + 1] is not { Operation: M68kMachineOperation.Convert, Uses: [var next] } ||
			next != result || function.Values[input] is not
				{ Width: M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word } narrow ||
			function.Values[result].Kind != narrow.Kind || function.Values[result].Width != narrow.Width)
			return null;
		bool branch = index + 2 < ops.Count && ops[index + 1].Definitions is [var widened] &&
			ops[index + 2].Operation == M68kMachineOperation.ConditionalBranch &&
			ops[index + 2].Uses.Contains(widened);
		return (input, result, branch);
	}

	public static M68kInterferenceGraph Build(
		M68kMachineFunction function,
		M68kLivenessInfo liveness)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.interference");
		var graph = new M68kInterferenceGraph(function.Values.Keys);
		if (!function.ReservedRegisters.IsEmpty)
		{
			foreach (var value in function.Values.Values)
			{
				if (value.PrecoloredRegister is null)
				{
					graph.AddForbidden(value.Id, function.ReservedRegisters);
				}
			}
		}
		foreach (var block in function.Blocks)
		{
			var live = new HashSet<int>(liveness.LiveOut[block.Id]);
			for (var index = block.Instructions.Count - 1; index >= 0; index--)
			{
				var instruction = block.Instructions[index];
				var liveAfter = new HashSet<int>(live);
				M68kOptimizationProfiler.Count("allocation.interference-instructions");
				// An adjacent constant that dies at this instruction can become
				// an immediate. A second use (including a phi edge) needs a home.
				if (function.DeferLoopQuickConstants && block.LoopDepth > 0 && index > 0 &&
					instruction.Operation is M68kMachineOperation.Add or M68kMachineOperation.Subtract &&
					!instruction.MayThrow && instruction.Uses is [var left, var right] && left != right &&
					!liveAfter.Contains(right) && block.Instructions[index - 1] is
						{ Operation: M68kMachineOperation.Constant, Definitions: [var constant],
							ConstantValue: { Kind: M68kMachineConstantKind.Int32 } literal } &&
					constant == right && literal.TryGetIntegral(out var n) && n is >= -8 and <= 8 and not 0)
					graph.LoopQuickConstants.Add(right);
				var copySource = instruction.Operation == M68kMachineOperation.Copy &&
					instruction.AllowCopyCoalescing &&
					instruction.Uses.Length == 1 &&
					instruction.Definitions.Length == 1
						? instruction.Uses[0]
						: (int?)null;
				var equivalentCopy = copySource is { } equivalentSource &&
					function.Values[equivalentSource].Kind ==
						function.Values[instruction.Definitions[0]].Kind &&
					function.Values[equivalentSource].Width ==
						function.Values[instruction.Definitions[0]].Width;
				var canShareCopyLocation = copySource is not null && equivalentCopy;
				for (var leftIndex = 0; leftIndex < instruction.Uses.Length; leftIndex++)
				{
					for (var rightIndex = leftIndex + 1;
						rightIndex < instruction.Uses.Length;
						rightIndex++)
					{
						graph.AddEdge(
							instruction.Uses[leftIndex],
							instruction.Uses[rightIndex]);
					}
				}

				foreach (var definition in instruction.Definitions)
				{
					foreach (var other in live)
					{
						if (!canShareCopyLocation || other != copySource)
						{
							graph.AddEdge(definition, other);
						}
					}
				}
				if (copySource is { } source)
				{
					if (equivalentCopy)
					{
						graph.AddCoalescableCopy(instruction.Definitions[0], source);
					}
					else
					{
						graph.AddCopyPreference(instruction.Definitions[0], source);
					}
				}
				else if (function.OptimizeCallArguments &&
					instruction.Operation == M68kMachineOperation.Copy &&
					!instruction.AllowCopyCoalescing &&
					instruction.Uses is [var stagedSource] &&
					instruction.Definitions is [var stagedDestination] &&
					!liveAfter.Contains(stagedSource) &&
					function.Values[stagedSource] is { IsRegisterPair: false } sourceValue &&
					function.Values[stagedDestination] is { IsRegisterPair: false } destinationValue &&
					sourceValue.Kind == destinationValue.Kind &&
					sourceValue.Width == destinationValue.Width)
				{
					// A non-coalescing staging copy protects a source that remains
					// live while its destination is consumed destructively. If this
					// copy is the final use of the source, its physical location may
					// instead flow directly into the fixed ABI register. Keep this
					// as an affinity, not an equivalent-copy interference exception.
					graph.AddCopyPreference(stagedDestination, stagedSource);
				}
				// Widen a dying byte or word in place for a branch. In
				// arithmetic this preference can force a longer mask on
				// another live value instead of a zero-filled register.
				if (instruction.Operation == M68kMachineOperation.Convert &&
					NarrowCopy(function, block, index) is { } conversion &&
					!liveAfter.Contains(conversion.Input) && (conversion.ForBranch || function.PreferNarrowArithmeticCopies))
					graph.AddCopyPreference(conversion.Result, conversion.Input);
				if (instruction.Operation == M68kMachineOperation.Subtract &&
					instruction.Uses.Length == 2 &&
					instruction.Definitions.Length == 1 &&
					instruction.Uses[0] != instruction.Uses[1])
				{
					graph.AddEdge(
						instruction.Definitions[0],
						instruction.Uses[1]);
				}
				if (instruction.Operation is
						M68kMachineOperation.Add or
						M68kMachineOperation.Subtract or
						M68kMachineOperation.And or
						M68kMachineOperation.Or or
						M68kMachineOperation.NativeMemoryAnd or
						M68kMachineOperation.NativeMemoryOr or
						M68kMachineOperation.Xor &&
					instruction.Uses.Length != 0 &&
					instruction.Definitions.Length == 1)
				{
					graph.AddCopyPreference(
						instruction.Definitions[0],
						instruction.Uses[0]);
					if (instruction.Operation != M68kMachineOperation.Subtract &&
						instruction.Uses.Length == 2 &&
						function.Values[instruction.Definitions[0]].IsRegisterPair &&
						function.Values[instruction.Uses[1]].IsRegisterPair)
					{
						// The result may reuse the entire right pair (the emitter swaps
						// commutative operands), but a shifted overlap destroys a word
						// when the left pair is copied into the result first.
						graph.RequireWholePairOverlap(instruction.Definitions[0], instruction.Uses[1]);
					}
				}
				if (function.PreferInPlaceImmediateShifts && (block.LoopDepth > 0 || function.OptimizeCopyChains) &&
					instruction.Operation is M68kMachineOperation.Shift or M68kMachineOperation.RotateImmediate &&
					instruction.Immediate.HasValue && instruction.Clobbers.IsEmpty &&
					instruction.Uses is [var shifted] && instruction.Definitions is [var result] &&
					!liveAfter.Contains(shifted) &&
					function.Values[shifted] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } &&
					function.Values[result] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
				{
					// The scalar emitter copies to the destination before shifting.
					// A dying input can share it, subject to normal interference checks.
					graph.AddCopyPreference(result, shifted);
				}
				if (instruction.Operation is M68kMachineOperation.Not or M68kMachineOperation.Negate &&
					instruction.Uses is [var unarySource] && instruction.Definitions is [var unaryResult] &&
					!function.Values[unaryResult].IsRegisterPair)
				{
					// Native unary operations update one data register in place.
					// Interference still keeps a source that remains live afterward
					// separate from the result; a dying source needs no new register.
					graph.AddCopyPreference(unaryResult, unarySource);
				}
				live.ExceptWith(instruction.Definitions);
				live.UnionWith(instruction.Uses);
				if (!instruction.Clobbers.IsEmpty)
				{
					var liveAcross = new HashSet<int>(liveAfter);
					liveAcross.IntersectWith(live);
					foreach (var value in liveAcross)
					{
						graph.AddForbidden(value, instruction.Clobbers);
					}
				}
			}

			var phiDefinitions = block.Phis
				.Select(static phi => phi.Definition)
				.ToArray();
			for (var leftIndex = 0; leftIndex < phiDefinitions.Length; leftIndex++)
			{
				for (var rightIndex = leftIndex + 1;
					rightIndex < phiDefinitions.Length;
					rightIndex++)
				{
					graph.AddEdge(
						phiDefinitions[leftIndex],
						phiDefinitions[rightIndex]);
				}
				foreach (var value in liveness.LiveIn[block.Id])
				{
					if (!phiDefinitions.Contains(value))
					{
						graph.AddEdge(phiDefinitions[leftIndex], value);
					}
				}
			}
			foreach (var phi in block.Phis)
			{
				foreach (var input in phi.Inputs.Values)
				{
					graph.AddCopyPreference(phi.Definition, input);
				}
			}
		}

		// Incoming arguments are materialized together by the allocated prologue.
		// Their post-entry homes must therefore remain distinct even when their
		// first managed uses occur at different points in the entry block. A
		// spill-generated Argument scratch is not such a home: its adjacent
		// SpillStore ends the value immediately, so normal liveness may reuse it.
		var entry = function.Blocks.Single(block =>
			block.Id == function.EntryBlockId);
		var incomingHomeList = new List<int>();
		var scalarSpills = M68kIncomingArgumentSpills.FindScalarSpills(function);
		for (var index = 0; index < entry.Instructions.Count; index++)
		{
			var argument = entry.Instructions[index];
			if (argument.Operation != M68kMachineOperation.Argument ||
				argument.Definitions.Length != 1) continue;
			var incoming = argument.Definitions[0];
			var incomingValue = function.Values[incoming];
			if (scalarSpills.ContainsKey(argument.Id)) continue;
			if (incomingValue.PrecoloredRegister is null)
			{
				incomingHomeList.Add(incoming);
				continue;
			}

			var copies = entry.Instructions.Where(instruction =>
				instruction.Operation == M68kMachineOperation.Copy &&
				instruction.IlOffset == Math.Max(0, entry.StartIlOffset) &&
				instruction.Uses is [var source] &&
				source == incoming &&
				instruction.Definitions.Length == 1).ToArray();
			if (copies.Length != 1)
			{
				throw new InvalidOperationException(
					"Register argument does not have one canonical entry copy.");
			}
			incomingHomeList.Add(copies[0].Definitions[0]);
		}
		var incomingHomes = incomingHomeList.Distinct().ToArray();
		for (var left = 0; left < incomingHomes.Length; left++)
		{
			for (var right = left + 1; right < incomingHomes.Length; right++)
			{
				graph.AddEdge(incomingHomes[left], incomingHomes[right]);
			}
		}

		graph.FinalizeCoalescableCopies();
		return graph;
	}
}

internal readonly record struct M68kAllocatedLocation(
	M68kRegister Register,
	bool IsPair)
{
	public M68kRegisterSet OccupiedRegisters =>
		IsPair
			? M68kRegisterSet.From(Register, Register + 1)
			: M68kRegisterSet.From(Register);
}

internal sealed record M68kAllocationResult(
	IReadOnlyDictionary<int, M68kAllocatedLocation> Registers,
	IReadOnlySet<int> SpilledValues)
{
	public bool IsSpilled(int value) => SpilledValues.Contains(value);
}

internal sealed record M68kMethodAllocationStatistics(
	string Method,
	int VirtualValues,
	int RegisterValues,
	int SpilledValues,
	int Reloads,
	int RematerializedValues,
	int CoalescedCopies,
	int BankTransfers,
	int CalleeSavedRegisters,
	int SpillFrameBytes,
	int GcRootSlots,
	int AllocationIterations,
	int CodeBytes,
	int StackMemoryInstructions)
{
	public int FrameBytes { get; init; }
	public int SavedBytes { get; init; }
	public IReadOnlyList<M68kFrameSlotStatistics> FrameSlots { get; init; } = [];
	public IReadOnlyDictionary<string, int> OperationCounts { get; init; } = new Dictionary<string, int>();
}

internal sealed record M68kFrameSlotStatistics(string Kind, int Index, int Offset, int Size, bool AddressTaken);

internal sealed record M68kAllocatedFunction(
	M68kMachineFunction Function,
	M68kLivenessInfo BlockLiveness,
	M68kInstructionLiveness InstructionLiveness,
	M68kInterferenceGraph Interference,
	M68kAllocationResult Allocation,
	M68kSpillLayout Spills,
	M68kSafepointPlan Safepoints,
	M68kParallelCopyPlan ParallelCopies,
	M68kAllocatedFramePlan Frame,
	M68kFinalDestinationPlan FinalDestinations,
	M68kBlockLayoutPlan BlockLayout,
	M68kMethodAllocationStatistics Statistics);

internal static partial class M68kRegisterAllocatorPipeline
{
	private const int MaximumAllocationIterations = 32;

	// Recover a spilled scalar that is still in a register after coloring.
	// Only private spill slots participate. Every definition, including a
	// pair's low half and implicit call clobbers, kills its old register.
	// Recheck interference and last uses before emission.
	internal static bool ReuseSpillValues(M68kMachineFunction function, M68kAllocationResult allocation)
	{
		if (!function.OptimizeCopyChains || function.HasExceptionHandlers || function.HasDynamicStackAllocation ||
			function.Values.Values.Any(v => v.IsGcReference)) return false;
		var changed = false;
		var locations = allocation.Registers;
		// Incoming arguments can go straight from their ABI homes to
		// memory. The prologue never loads the temporary register in
		// that case. Its first real reload is the earliest usable value.
		var entry = function.Blocks.Single(b => b.Id == function.EntryBlockId);
		var incoming = entry.Instructions.Where(i => i.Operation == M68kMachineOperation.Argument)
			.SelectMany(i => i.Definitions).ToHashSet();
		foreach (var spill in M68kIncomingArgumentSpills.FindScalarSpills(function).Values)
			incoming.Add(spill.Store.Uses[0]);
		var exits = new Dictionary<int, Dictionary<int, int>>();
		foreach (var block in function.Blocks)
		{
			// A single incoming edge with no phis has no parallel copies.
			var values = block.Predecessors is [var pred] && block.Id != function.EntryBlockId &&
				block.Phis.Count == 0 && exits.TryGetValue(pred, out var from)
				? new Dictionary<int, int>(from) : new Dictionary<int, int>();
			var ops = block.Instructions;
			for (int i = 0; i < ops.Count; i++)
			{
				var op = ops[i];
				if (op.IsSafepoint || op.TransportsManagedByrefOwner) values.Clear();
				if (op is { Operation: M68kMachineOperation.SpillLoad, SpillSlotIndex: int slot,
						Definitions: [var dest], Uses: [], MemoryEffect: M68kMachineMemoryEffect.Read } &&
					Scalar(dest) && values.TryGetValue(slot, out int source) &&
					function.Values[source].Kind == function.Values[dest].Kind)
				{
					ops[i] = op with
					{
						Operation = M68kMachineOperation.Copy, Uses = [source], SpillSlotIndex = null,
						MemoryEffect = M68kMachineMemoryEffect.None
					};
					changed = true;
				}

				if (values.Count != 0)
				{
					ushort killed = op.Clobbers.Bits;
					foreach (int result in op.Definitions) killed |= locations[result].OccupiedRegisters.Bits;
					if (killed != 0)
						foreach (var (index, value) in values)
							if ((killed & locations[value].OccupiedRegisters.Bits) != 0) values.Remove(index);
				}
				if (op.SpillSlotIndex is not int at) continue;
				if (op is { Operation: M68kMachineOperation.SpillLoad, Definitions: [var read] } && Scalar(read))
					values[at] = read;
				else if (op is { Operation: M68kMachineOperation.SpillStore, Uses: [var written] } &&
					!incoming.Contains(written) && Scalar(written))
					values[at] = written;
				else values.Remove(at);
			}
			if (values.Count != 0) exits[block.Id] = values;
		}
		return changed;

		bool Scalar(int id) => function.Values[id] is
			{ Width: M68kMachineValueWidth.Long, Kind: CilStackValueKind.Int32 or CilStackValueKind.ManagedPointer } &&
			!function.ManagedByrefTypes.ContainsKey(id);
	}

	public static M68kAllocatedFunction Run(
		M68kMachineFunction function,
		bool allowUntrackedManagedByrefs = false,
		bool allowCallerBorrowedByrefs = false,
		bool rejectManagedByrefReturn = false,
		IReadOnlyList<M68kRegister?>? argumentRegisters = null,
		M68kCpuTarget cpu = M68kCpuTarget.M68000)
	{
		using var profile = M68kOptimizationProfiler.Measure("machine.register-allocation");
		M68kArgumentHomeOptimizer.Run(function, argumentRegisters);
		M68kByrefOwnerRooting.Insert(
			function,
			allowUntrackedManagedByrefs,
			allowCallerBorrowedByrefs,
			rejectManagedByrefReturn);
		M68kCriticalEdgeSplitter.SplitPhiEdges(function);
		M68kAddressRegisterEligibility.Apply(function);
		var originalValueCount = function.Values.Count;
		var allSlots = new Dictionary<int, M68kSpillSlot>();
		var allRematerialized = new HashSet<int>();
		var frameBytes = 0;
		var spilledValueCount = 0;
		for (var iteration = 1;
			iteration <= MaximumAllocationIterations;
			iteration++)
		{
			M68kOptimizationProfiler.Count("allocation.iterations");
			M68kControlFlowAnalysis.ComputeLoopDepths(function);
			M68kMachineCostAnalysis.Apply(function);
			var blockLiveness = M68kLivenessAnalysis.Analyze(function);
			var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(
				function,
				blockLiveness);
			var interference = M68kInterferenceBuilder.Build(
				function,
				blockLiveness);
			var allocation = M68kGraphColoringAllocator.Allocate(
				function,
				interference);
			if (iteration == 1 && allocation.SpilledValues.Count != 0)
				ScheduleSpilledReduction(function, ref blockLiveness, ref instructionLiveness, ref interference, ref allocation);
			else if (iteration == 1)
			{
				ShareLargeConstants(function, ref blockLiveness, ref instructionLiveness, ref interference, ref allocation);
				HoistInvariantTerm(function, ref blockLiveness, ref instructionLiveness, ref interference, ref allocation);
			}
			if (iteration == 1 && allocation.SpilledValues.Count == 0)
				allocation = ReuseArithmeticOperands(function, instructionLiveness, interference, allocation);
			if (allSlots.Count != 0 && allocation.SpilledValues.Count == 0 &&
				ReuseSpillValues(function, allocation))
			{
				M68kMachineIrVerifier.Verify(function);
				blockLiveness = M68kLivenessAnalysis.Analyze(function);
				instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(function, blockLiveness);
				interference = M68kInterferenceBuilder.Build(function, blockLiveness);
			}
			M68kGraphColoringAllocator.VerifyAllocation(
				function,
				interference,
				allocation,
				instructionLiveness);
			if (allocation.SpilledValues.Count == 0)
			{
				var safepoints = M68kSafepointPlanner.Create(
					function,
					instructionLiveness,
					allSlots.Count);
				var parallelCopies = M68kParallelCopyPlanner.Create(
					function,
					blockLiveness,
					allocation,
					cpu);
				var spills = new M68kSpillLayout(
					allSlots,
					allRematerialized,
					frameBytes);
				var frame = M68kAllocatedFramePlanner.Create(
					function,
					allocation,
					spills,
					safepoints,
					parallelCopies);
				M68kRootSynchronizer.Insert(function, safepoints, instructionLiveness);
				var finalDestinations = M68kFinalDestinationPlan.Create(
					function,
					parallelCopies);
				var blockLayout = M68kBlockLayoutPlan.Create(
					function,
					finalDestinations);
				var statistics = M68kAllocationStatistics.Create(
					function,
					interference,
					allocation,
					spills,
					safepoints,
					iteration,
					originalValueCount,
					spilledValueCount);
				return new M68kAllocatedFunction(
					function,
					blockLiveness,
					instructionLiveness,
					interference,
					allocation,
					spills,
					safepoints,
					parallelCopies,
					frame,
					finalDestinations,
					blockLayout,
					statistics);
			}
			if (iteration == MaximumAllocationIterations)
			{
				var spilled = string.Join(
					", ",
					allocation.SpilledValues
						.Order()
						.Take(12)
						.Select(value =>
						{
							var machineValue = function.Values[value];
							var sites = function.Blocks
								.SelectMany(block => block.Instructions
									.Where(instruction => instruction.Uses.Contains(value) ||
										instruction.Definitions.Contains(value))
									.Select(instruction =>
										$"B{block.Id}:I{instruction.Id}:{instruction.Operation}"));
							var neighbors = interference.Neighbors(value)
								.Order()
								.Take(12)
								.Select(neighbor =>
								{
									var adjacent = function.Values[neighbor];
									return $"V{neighbor}:{adjacent.AllowedRegisters}:" +
										$"temp={adjacent.IsSpillTemporary}";
								});
							return $"V{value}[allowed={machineValue.AllowedRegisters};" +
								$"temp={machineValue.IsSpillTemporary};" +
								$"sites={string.Join("/", sites)};" +
								$"neighbors={string.Join("/", neighbors)}]";
						}));
				throw new InvalidOperationException(
					$"Register allocation for '{function.DisplayName}' did not converge " +
					$"after {MaximumAllocationIterations} iterations; " +
					$"{allocation.SpilledValues.Count} values still spill: {spilled}.");
			}

			var spillBatch = M68kSpillSlotAllocator.Allocate(
				function,
				interference,
				allocation.SpilledValues,
				frameBytes,
				allSlots.Count,
				instructionLiveness);
			M68kSpillSlotAllocator.Verify(
				function,
				interference,
				allocation.SpilledValues,
				spillBatch);
			foreach (var (value, slot) in spillBatch.Slots)
			{
				allSlots.Add(value, slot);
			}
			allRematerialized.UnionWith(spillBatch.RematerializedValues);
			frameBytes = spillBatch.FrameBytes;
			spilledValueCount = checked(
				spilledValueCount + allocation.SpilledValues.Count);
			M68kSpillRewriter.Rewrite(
				function,
				spillBatch,
				instructionLiveness);
		}

		throw new InvalidOperationException(
			$"Register allocation for '{function.DisplayName}' did not converge " +
			$"after {MaximumAllocationIterations} iterations.");
	}
}

internal static class M68kAllocationStatistics
{
	public static M68kMethodAllocationStatistics Create(
		M68kMachineFunction function,
		M68kInterferenceGraph graph,
		M68kAllocationResult allocation,
		M68kSpillLayout spills,
		M68kSafepointPlan safepoints,
		int allocationIterations = 1,
		int? virtualValues = null,
		int? spilledValues = null)
	{
		var coalescedCopies = 0;
		var bankTransfers = 0;
		foreach (var (left, right) in graph.CopyPreferences)
		{
			if (!allocation.Registers.TryGetValue(left, out var leftLocation) ||
				!allocation.Registers.TryGetValue(right, out var rightLocation))
			{
				continue;
			}
			if (leftLocation == rightLocation)
			{
				coalescedCopies++;
			}
			else if (IsData(leftLocation.Register) != IsData(rightLocation.Register))
			{
				bankTransfers++;
			}
		}
		var calleeSaved = allocation.Registers.Values
			.SelectMany(static location =>
				location.OccupiedRegisters.Enumerate())
			.Where(static register =>
				register is >= M68kRegister.D2 and <= M68kRegister.D7 or
					>= M68kRegister.A2 and <= M68kRegister.A6)
			.Distinct()
			.Count();
		return new M68kMethodAllocationStatistics(
			function.DisplayName,
			virtualValues ?? function.Values.Count,
			allocation.Registers.Count,
			spilledValues ?? allocation.SpilledValues.Count,
			function.Blocks
				.SelectMany(static block => block.Instructions)
				.Count(static instruction =>
					instruction.Operation == M68kMachineOperation.SpillLoad),
			spills.RematerializedValues.Count,
			coalescedCopies,
			bankTransfers,
			calleeSaved,
			spills.FrameBytes,
			safepoints.RootSlotCount,
			allocationIterations,
			0,
			0);
	}

	private static bool IsData(M68kRegister register) =>
		register <= M68kRegister.D7;
}

internal static partial class M68kGraphColoringAllocator
{
	private sealed class AllocationGroup
	{
		public required int Id { get; init; }

		public HashSet<int> Members { get; } = new();

		public required M68kRegisterSet AllowedRegisters { get; set; }

		public required M68kRegisterSet ForbiddenRegisters { get; set; }

		public required M68kMachineValueWidth Width { get; init; }

		public M68kRegister? PrecoloredRegister { get; set; }

		public long SpillWeight { get; set; }

		public bool IsRematerializable { get; set; }

		public bool IsSpillTemporary { get; set; }

		public bool PreferAddressRegisters { get; set; }

		public bool IsPair => Width == M68kMachineValueWidth.LongPair;
	}

	private static readonly M68kRegister[] CallerSavedPreference =
	[
		M68kRegister.D0,
		M68kRegister.D1,
		M68kRegister.A0,
		M68kRegister.A1,
		M68kRegister.D2,
		M68kRegister.D3,
		M68kRegister.D4,
		M68kRegister.D5,
		M68kRegister.D6,
		M68kRegister.D7,
		M68kRegister.A2,
		M68kRegister.A3,
		M68kRegister.A4,
		M68kRegister.A5,
		M68kRegister.A6
	];

	private static readonly M68kRegister[] AddressPreference =
	[
		M68kRegister.A0,
		M68kRegister.A1,
		M68kRegister.A2,
		M68kRegister.A3,
		M68kRegister.A4,
		M68kRegister.A5,
		M68kRegister.A6,
		M68kRegister.D0,
		M68kRegister.D1,
		M68kRegister.D2,
		M68kRegister.D3,
		M68kRegister.D4,
		M68kRegister.D5,
		M68kRegister.D6,
		M68kRegister.D7
	];

	public static M68kAllocationResult Allocate(
		M68kMachineFunction function,
		M68kInterferenceGraph graph)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.coloring");
		M68kMachineIrVerifier.Verify(function);
		var first = Color(function, graph, Order.Normal);
		if (!function.OptimizeCopyChains || graph.CopyPreferences.Count < 4 ||
			function.HasExceptionHandlers) return first;

		// Different choices at equal pressure can leave a volatile register
		// free for a whole chain of copies. All trials use the same live
		// ranges and interference, including every fixed or forbidden color.
		var best = first;
		var baseline = first.SpilledValues.Count == 0 ? Cost(first) :
			(Moves: int.MaxValue, Hot: long.MaxValue, Saves: int.MaxValue);
		var score = baseline;
		if (score.Moves == 0) return best;
		foreach (var order in new[] { Order.Flexible, Order.Reversed, Order.Forward, Order.Backward })
		{
			var trial = Color(function, graph, order);
			if (trial.SpilledValues.Count != 0) continue;
			var next = Cost(trial);
			if (next.Moves >= score.Moves || next.Saves > baseline.Saves || next.Hot > baseline.Hot)
				continue;
			best = trial;
			score = next;
			if (score.Moves == 0) break;
		}
		return best;

		(int Moves, long Hot, int Saves) Cost(M68kAllocationResult result)
		{
			int moves = 0;
			long hot = 0;
			ushort written = 0;
			var locations = result.Registers;
			foreach (var (left, right) in graph.CopyPreferences)
			{
				if (locations[left] == locations[right]) continue;
				moves++;
				hot += graph.CopyPreferenceWeight(left, right);
			}
			foreach (var block in function.Blocks)
			{
				foreach (var phi in block.Phis)
					written |= locations[phi.Definition].OccupiedRegisters.Bits;
				foreach (var op in block.Instructions)
				{
					if (op.Operation == M68kMachineOperation.Return && op.Uses is [var value] &&
						function.Values[value].Kind == CilStackValueKind.Int32 &&
						locations[value].Register != M68kRegister.D0) moves++;
					if (op.Operation == M68kMachineOperation.Argument ||
						op.Operation == M68kMachineOperation.Copy && op.AllowCopyCoalescing &&
						op.Uses is [var source] && op.Definitions is [var dest] &&
						locations[source] == locations[dest]) continue;
					foreach (int definition in op.Definitions)
						written |= locations[definition].OccupiedRegisters.Bits;
				}
			}
			var saves = new M68kRegisterSet(written).Except(M68kRegisterSet.From(
				M68kRegister.A0, M68kRegister.A1, M68kRegister.D0, M68kRegister.D1)).Count;
			return (moves + Math.Min(saves, 2) * 2, hot, saves);
		}
	}

	private enum Order { Normal, Flexible, Reversed, Forward, Backward }

	private static M68kAllocationResult Color(
		M68kMachineFunction function, M68kInterferenceGraph graph, Order order)
	{
		var groups = BuildCoalescedGroups(function, graph, order);
		var groupForValue = groups.Values
			.SelectMany(group => group.Members.Select(value => (value, group.Id)))
			.ToDictionary(static item => item.value, static item => item.Id);
		var copyPreferences = new CopyPreferenceIndex(graph, groupForValue);
		var groupNeighbors = groups.Keys.ToDictionary(
			static group => group,
			static _ => new HashSet<int>());
		foreach (var value in function.Values.Keys)
		{
			var leftGroup = groupForValue[value];
			foreach (var neighbor in graph.Neighbors(value))
			{
				var rightGroup = groupForValue[neighbor];
				if (leftGroup != rightGroup)
				{
					groupNeighbors[leftGroup].Add(rightGroup);
					groupNeighbors[rightGroup].Add(leftGroup);
				}
			}
		}

		// Equivalent pairs may share their complete location. A shifted overlap
		// corrupts one word of the original when the copy is materialized.
		var pairAliases = groups.Keys.ToDictionary(id => id, _ => new HashSet<int>());
		foreach (var (left, right) in graph.EquivalentCopies.Concat(graph.WholePairOverlaps))
		{
			var leftGroup = groupForValue[left]; var rightGroup = groupForValue[right];
			if (leftGroup != rightGroup && groups[leftGroup].IsPair && groups[rightGroup].IsPair)
			{
				pairAliases[leftGroup].Add(rightGroup);
				pairAliases[rightGroup].Add(leftGroup);
			}
		}
		var remaining = groups.Values
			.Where(static group => group.PrecoloredRegister is null)
			.Select(static group => group.Id)
			.ToHashSet();
		var stack = new Stack<int>();
		// The coalesced graph and color constraints do not change while
		// simplifying. Only removal of a neighbor changes an effective degree.
		// Preserve the original ordering while updating those degrees locally.
		var degrees = remaining.ToDictionary(id => id,
			id => EffectiveDegree(groups, groupNeighbors, remaining, groups[id], function.SimplifyLoopPhis));
		var colors = remaining.ToDictionary(id => id, id => AvailableColorCount(groups[id]));
		// Coloring pops the stack in reverse. Push likely ADDQ/SUBQ operands
		// first so loop-carried values and real temporaries get D0/D1 first.
		// Keep every interference edge in case emission needs the constant.
		(int Priority, int Id) SimplificationKey(int id) =>
			(groups[id].IsSpillTemporary ? 2 :
				groups[id].Members.Count == 1 && graph.LoopQuickConstants.Contains(id) ? 0 : 1, id);
		var simplifiableGroups = new SortedSet<(int Priority, int Id)>(order is Order.Reversed or Order.Flexible or Order.Backward
			? Comparer<(int Priority, int Id)>.Create(static (left, right) =>
				left.Priority == right.Priority ? right.Id.CompareTo(left.Id) : left.Priority.CompareTo(right.Priority))
			: null);
		var spillCandidates = new SortedSet<(double Priority, int Id)>();
		double Rank(AllocationGroup group, int degree) => function.TemperSpillDegree
			? SpillPriority(group, 1) / (Math.Sqrt(Math.Max(1, degree)))
			: SpillPriority(group, degree);
		foreach (var id in remaining)
		{
			if (degrees[id] < colors[id]) simplifiableGroups.Add(SimplificationKey(id));
			spillCandidates.Add((Rank(groups[id], degrees[id]), id));
		}
		while (remaining.Count != 0)
		{
			// Push spill temporaries last so they are colored first, as before.
			var selected = simplifiableGroups.Count != 0
				? simplifiableGroups.Min.Id : spillCandidates.Min.Id;
			simplifiableGroups.Remove(SimplificationKey(selected));
			spillCandidates.Remove((Rank(groups[selected], degrees[selected]), selected));
			remaining.Remove(selected);
			foreach (var neighbor in groupNeighbors[selected])
			{
				if (!remaining.Contains(neighbor) ||
					!ColorDomainsOverlap(groups[neighbor], groups[selected], function.SimplifyLoopPhis)) continue;
				spillCandidates.Remove((Rank(groups[neighbor], degrees[neighbor]), neighbor));
				degrees[neighbor]--;
				spillCandidates.Add((Rank(groups[neighbor], degrees[neighbor]), neighbor));
				if (degrees[neighbor] < colors[neighbor])
					simplifiableGroups.Add(SimplificationKey(neighbor));
			}
			stack.Push(selected);
		}

		var allocatedGroups = new Dictionary<int, M68kAllocatedLocation>();
		var spilledGroups = new HashSet<int>();
		foreach (var group in groups.Values
			.Where(static group => group.PrecoloredRegister is not null))
		{
			allocatedGroups.Add(
				group.Id,
				new M68kAllocatedLocation(
					group.PrecoloredRegister!.Value,
					group.IsPair));
		}

		while (stack.TryPop(out var groupId))
		{
			var group = groups[groupId];
			var forbidden = group.ForbiddenRegisters;
			foreach (var neighbor in groupNeighbors[groupId])
			{
				if (allocatedGroups.TryGetValue(neighbor, out var location))
				{
					forbidden = new M68kRegisterSet(
						(ushort)(forbidden.Bits | location.OccupiedRegisters.Bits));
				}
			}

			var preferredCopyRegisters = copyPreferences.AllocatedRegisters(
				allocatedGroups, groupId,
				function.OptimizeRegisterCopies);
			var selected = preferredCopyRegisters
				.Concat(CandidateRegisters(group))
				.Distinct()
				.FirstOrDefault(register =>
					CandidateIsAvailable(group, register, forbidden) && PairAliasesAllow(register));
			if (!CandidateIsAvailable(group, selected, forbidden) || !PairAliasesAllow(selected) ||
				!group.AllowedRegisters.Contains(selected))
			{
				if (function.SimplifyLoopPhis &&
					pairAliases.Values.All(static aliases => aliases.Count == 0) &&
					TryReassignScalarNeighbor(
					function, group, groups, groupNeighbors, allocatedGroups,
					stack, copyPreferences, out selected))
				{
					allocatedGroups.Add(groupId, new M68kAllocatedLocation(selected, false));
					continue;
				}

				// A spill reload must get a location to make progress. Pair locations
				// can be fragmented even when the graph's color count looks sufficient.
				// Evict ordinary live-through values instead of spilling the reload again.
				var eviction = group.IsSpillTemporary
					? CandidateRegisters(group)
						.Where(register => CandidateIsAvailable(group, register, group.ForbiddenRegisters))
						.Select(register =>
						{
							var occupied = new M68kAllocatedLocation(register, group.IsPair).OccupiedRegisters;
							var conflicts = groupNeighbors[groupId]
								.Concat(pairAliases[groupId].Where(alias =>
									allocatedGroups.TryGetValue(alias, out var aliasLocation) &&
									aliasLocation.Register != register))
								.Distinct()
								.Where(neighbor => allocatedGroups.TryGetValue(neighbor, out var location) &&
									location.OccupiedRegisters.Overlaps(occupied))
								.ToArray();
							return (Register: register, Conflicts: conflicts);
						})
						.Where(candidate => candidate.Conflicts.Length != 0 &&
							candidate.Conflicts.All(neighbor =>
								!groups[neighbor].IsSpillTemporary && groups[neighbor].PrecoloredRegister is null))
						.OrderBy(candidate => candidate.Conflicts.Length)
						.ThenBy(candidate => candidate.Conflicts.Sum(neighbor => (double)groups[neighbor].SpillWeight))
						.ThenBy(candidate => candidate.Register)
						.FirstOrDefault()
					: default;
				if (eviction.Conflicts is not null)
				{
					foreach (var neighbor in eviction.Conflicts)
					{
						allocatedGroups.Remove(neighbor);
						spilledGroups.Add(neighbor);
					}
					allocatedGroups.Add(groupId, new M68kAllocatedLocation(eviction.Register, group.IsPair));
					continue;
				}
				spilledGroups.Add(groupId);
				continue;
			}
			allocatedGroups.Add(
				groupId,
				new M68kAllocatedLocation(selected, group.IsPair));

			bool PairAliasesAllow(M68kRegister register)
			{
				var candidate = new M68kAllocatedLocation(register, group.IsPair);
				return pairAliases[groupId].All(alias =>
					!allocatedGroups.TryGetValue(alias, out var location) ||
					location.Register == register || !location.OccupiedRegisters.Overlaps(candidate.OccupiedRegisters));
			}
		}
		if (function.OptimizeRegisterCopies && spilledGroups.Count == 0)
		{
			ImproveCopyLocations(function, groups, groupForValue, groupNeighbors,
				pairAliases, graph, allocatedGroups);
		}
		if (function.OptimizeCallArguments && spilledGroups.Count == 0)
		{
			ImproveCallArgumentLocations(function, groups, groupForValue,
				groupNeighbors, graph, allocatedGroups);
		}

		if (function.PreferLoopCallRegisters && spilledGroups.Count == 0)
			ImproveLoopCallLocations(function, groups, groupForValue, groupNeighbors, graph, allocatedGroups);
		if (spilledGroups.Count == 0)
			ImproveFlexibleLoadLocations(function, groups, groupForValue, groupNeighbors, graph, allocatedGroups);
		if (spilledGroups.Count == 0 && function.Blocks.Count > 1)
			CoalesceArgumentReturns(function, groups, groupForValue, groupNeighbors, graph, allocatedGroups);
		if (spilledGroups.Count == 0 && function.Blocks.Any(b => b.LoopDepth > 0 && b.Phis.Count >= 2))
			PlaceAccumulatorResult(function, groups, groupForValue, groupNeighbors, graph, allocatedGroups);
		if (function.OptimizeCopyChains && spilledGroups.Count == 0)
			RecolorCopyChains(function, groups, groupForValue, groupNeighbors, pairAliases, graph, allocatedGroups);
		var allocated = new Dictionary<int, M68kAllocatedLocation>();
		var spilled = new HashSet<int>();
		foreach (var group in groups.Values)
		{
			if (spilledGroups.Contains(group.Id))
			{
				spilled.UnionWith(group.Members);
				continue;
			}
			var location = allocatedGroups[group.Id];
			foreach (var value in group.Members)
			{
				allocated.Add(value, location);
			}
		}
		return new M68kAllocationResult(allocated, spilled);
	}

	private static void ImproveLoopCallLocations(M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups, IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> neighbors, M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		// A loop accumulator can miss its ABI register because several short-lived
		// temporaries use it at different points. Exchange the two volatile colors
		// on the entire connected component, or leave every assignment alone.
		var calls = function.Blocks.Where(b => b.LoopDepth > 0)
			.SelectMany(b => b.Instructions).Where(i => i.Operation == M68kMachineOperation.Call &&
				i.Definitions.Length == 1 && function.Values[i.Definitions[0]].PrecoloredRegister != null)
			.ToArray();
		if (calls.Length == 0) return;
		var inputs = new Dictionary<int, int>();
		var outputs = new Dictionary<int, int>();
		foreach (var copy in function.Blocks.Where(b => b.LoopDepth > 0).SelectMany(b => b.Instructions))
		{
			if (copy.Operation != M68kMachineOperation.Copy || !copy.AllowCopyCoalescing ||
				copy.Uses is not [var input] || copy.Definitions is not [var output]) continue;
			if (function.Values[output].PrecoloredRegister != null) inputs[output] = groupForValue[input];
			if (function.Values[input].PrecoloredRegister != null) outputs[input] = groupForValue[output];
		}
		var attempts = 0;
		foreach (var call in calls)
		{
			var result = call.Definitions[0];
			var destination = groupForValue[result];
			if (!outputs.TryGetValue(result, out var source) ||
				!call.Uses.Any(arg => function.Values[arg].PrecoloredRegister == function.Values[result].PrecoloredRegister &&
					inputs.TryGetValue(arg, out var group) && group == source)) continue;
			var from = allocated[source];
			var to = allocated[destination];
			if (from == to || groups[destination].IsPair ||
				!((IsData(from.Register) && IsData(to.Register)) ||
				  (IsAddress(from.Register) && IsAddress(to.Register)))) continue;
			if (++attempts > 64) break;
			var component = new HashSet<int> { source };
			var queue = new Queue<int>();
			queue.Enqueue(source);
			bool legal = true;
			while (queue.TryDequeue(out var id))
			{
				var group = groups[id];
				var replacement = Swap(id);
				if (group.IsPair || group.IsSpillTemporary || group.PrecoloredRegister != null ||
					!CandidateIsAvailable(group, replacement.Register, group.ForbiddenRegisters))
				{
					legal = false;
					break;
				}
				foreach (var neighbor in neighbors[id])
					if (allocated[neighbor].OccupiedRegisters.Contains(replacement.Register) && component.Add(neighbor))
						queue.Enqueue(neighbor);
			}
			// The requested copy disappears. Never break an existing affinity,
			// even on a different path or at the loop's phi edges.
			if (!legal || graph.CopyPreferences.Any(p =>
				allocated[groupForValue[p.Left]] == allocated[groupForValue[p.Right]] &&
				component.Contains(groupForValue[p.Left]) != component.Contains(groupForValue[p.Right]))) continue;
			foreach (var id in component) allocated[id] = Swap(id);

			M68kAllocatedLocation Swap(int id) => allocated[id] == from ? to : from;
		}

		static bool IsData(M68kRegister r) => r is M68kRegister.D0 or M68kRegister.D1;
		static bool IsAddress(M68kRegister r) => r is M68kRegister.A0 or M68kRegister.A1;
	}

	// Keep an incoming D0 argument in its return register across a phi
	// or both exits of a short conditional. Short-lived constants on
	// different paths can share D1 once the condition is dead.
	private static void CoalesceArgumentReturns(M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups, IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> neighbors, M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		if (function.HasExceptionHandlers || groups.Values.Any(g => g.IsPair) ||
			function.Blocks[^1].Instructions.LastOrDefault() is not
				{ Operation: M68kMachineOperation.Return, Uses: [var result] } ||
			function.Values[result].Kind != CilStackValueKind.Int32) return;
		var target = groups[groupForValue[result]];
		var current = allocated[target.Id];
		if (target.PrecoloredRegister != null || target.IsSpillTemporary ||
			current.Register is < M68kRegister.D2 or > M68kRegister.D7 ||
			!CandidateIsAvailable(target, M68kRegister.D0, target.ForbiddenRegisters) ||
			!function.Blocks[0].Instructions.Any(i => i is
				{ Operation: M68kMachineOperation.Copy, Uses: [var arg], Definitions: [var copy] } &&
				function.Values[arg].PrecoloredRegister == M68kRegister.D0 && target.Members.Contains(copy))) return;

		bool phi = function.Blocks.Any(b => b.Phis.Any(p => target.Members.Contains(p.Definition)));
		if (!phi && (function.Blocks is not [var entry, var leftArm, var rightArm] ||
			entry.Instructions.LastOrDefault()?.Operation != M68kMachineOperation.ConditionalBranch ||
			!ReturnsTarget(leftArm) || !ReturnsTarget(rightArm))) return;

		bool ReturnsTarget(M68kMachineBlock b) => b.Phis.Count == 0 && b.LoopDepth == 0 &&
			b.Instructions.LastOrDefault() is { Operation: M68kMachineOperation.Return, Uses: [var value] } &&
			target.Members.Contains(value);

		var blockers = neighbors[target.Id].Where(id => allocated[id].Register == M68kRegister.D0).ToArray();
		if (blockers.Length > (phi ? 1 : 2)) return;
		var replacement = current.Register;
		foreach (var blocker in blockers)
		{
			var literal = groups[blocker];
			if (literal.PrecoloredRegister != null || literal.IsSpillTemporary || literal.Members.Count != 1 ||
				!function.Blocks.Any(b => b.Instructions.Any(i => i is
					{ Operation: M68kMachineOperation.Constant, Definitions: [var id] } && literal.Members.Contains(id)))) return;
			bool Free(M68kRegister reg) => CandidateIsAvailable(literal, reg, literal.ForbiddenRegisters) &&
				neighbors[blocker].All(n => n == target.Id || allocated[n].Register != reg);
			if (Free(M68kRegister.D1)) replacement = M68kRegister.D1;
			else if (!phi || !Free(replacement)) return;
		}

		// Preserve every already coalesced edge, including backedge copies.
		foreach (var (left, right) in graph.CopyPreferences)
		{
			int x = groupForValue[left], y = groupForValue[right];
			if (x != y && allocated[x].Register == allocated[y].Register &&
				(x == target.Id || y == target.Id || blockers.Contains(x) || blockers.Contains(y))) return;
		}
		foreach (var move in blockers) allocated[move] = new M68kAllocatedLocation(replacement, false);
		allocated[target.Id] = new M68kAllocatedLocation(M68kRegister.D0, false);
	}

	private static void ImproveFlexibleLoadLocations(M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups, IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> neighbors, M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		// Saving an address register costs more than one long register copy.
		// A flexible load may stay in a volatile data register instead, freeing
		// its address register for a value otherwise requiring a save/restore.
		// Reject loops: an added copy there could outweigh the entry/exit saving.
		if (function.Blocks.Any(b => b.LoopDepth != 0)) return;
		var loads = function.Blocks.SelectMany(b => b.Instructions)
			.Where(i => i.AllowsAddressRegisterResult).SelectMany(i => i.Definitions)
			.Select(v => groupForValue[v]).Distinct().ToArray();
		if (loads.Length == 0) return;
		var edges = graph.CopyPreferences.Select(p => (Left: groupForValue[p.Left], Right: groupForValue[p.Right],
			Weight: graph.CopyPreferenceWeight(p.Left, p.Right))).Where(p => p.Left != p.Right).ToArray();
		var edgesByGroup = groups.Keys.ToDictionary(id => id, _ => new List<int>());
		for (var i = 0; i < edges.Length; i++)
		{
			edgesByGroup[edges[i].Left].Add(i); edgesByGroup[edges[i].Right].Add(i);
		}
		foreach (var id in loads)
		{
			var load = groups[id]; var oldLoad = allocated[id];
			if (load.PrecoloredRegister is not null || load.IsPair ||
				oldLoad.Register is not (M68kRegister.A0 or M68kRegister.A1)) continue;
			foreach (var otherId in neighbors[id])
			{
				var other = groups[otherId]; var oldOther = allocated[otherId];
				if (other.PrecoloredRegister is not null || other.IsPair ||
					other.AllowedRegisters.Overlaps(M68kRegisterSet.Data) ||
					oldOther.Register is < M68kRegister.A2 or > M68kRegister.A6 ||
					allocated.Values.Count(l => l.OccupiedRegisters.Contains(oldOther.Register)) != 1) continue;
				var movedOther = new M68kAllocatedLocation(oldLoad.Register, false);
				foreach (var data in new[] { M68kRegister.D0, M68kRegister.D1 })
				{
					var movedLoad = new M68kAllocatedLocation(data, false);
					if (!Legal(load, movedLoad, otherId, movedOther) || !Legal(other, movedOther, id, movedLoad)) continue;
					var before = CopyCost(id, oldLoad, otherId, oldOther);
					var after = CopyCost(id, movedLoad, otherId, movedOther);
					// At most one added copy on any acyclic path; no new saved
					// registers or spills. Both replacements remain interference-safe.
					if (after > before + 1) continue;
					allocated[id] = movedLoad; allocated[otherId] = movedOther;
					goto NextLoad;
				}
			}
		NextLoad:;
		}

		bool Legal(AllocationGroup group, M68kAllocatedLocation location, int replaced, M68kAllocatedLocation replacement) =>
			CandidateIsAvailable(group, location.Register, group.ForbiddenRegisters) &&
			neighbors[group.Id].All(n => !(n == replaced ? replacement : allocated[n]).OccupiedRegisters.Overlaps(location.OccupiedRegisters));
		long CopyCost(int left, M68kAllocatedLocation a, int right, M68kAllocatedLocation b)
		{
			M68kAllocatedLocation At(int id) => id == left ? a : id == right ? b : allocated[id];
			return edgesByGroup[left].Union(edgesByGroup[right]).Select(i => edges[i])
				.Where(e => At(e.Left) != At(e.Right)).Sum(e => (long)e.Weight);
		}
	}

	private sealed class CopyPreferenceIndex(
		M68kInterferenceGraph graph, IReadOnlyDictionary<int, int> groupForValue)
	{
		private Dictionary<int, List<int>>? _original;
		private Dictionary<int, List<int>>? _weighted;

		internal IEnumerable<M68kRegister> AllocatedRegisters(
			IReadOnlyDictionary<int, M68kAllocatedLocation> allocated, int groupId,
			bool optimizeRegisterCopies = false)
		{
			var index = optimizeRegisterCopies ? _weighted ??= Build(true) : _original ??= Build(false);
			if (!index.TryGetValue(groupId, out var neighbors)) yield break;
			foreach (var neighbor in neighbors)
				if (allocated.TryGetValue(neighbor, out var location)) yield return location.Register;
		}

		private static void Add(Dictionary<int, List<int>> index, int group, int other)
		{
			if (!index.TryGetValue(group, out var neighbors)) index.Add(group, neighbors = new());
			neighbors.Add(other);
		}

		private Dictionary<int, List<int>> Build(bool weighted)
		{
			using var profile = M68kOptimizationProfiler.Measure("allocation.copy-preferences");
			M68kOptimizationProfiler.Count("allocation.copy-preference-index-builds");
			IEnumerable<(int Left, int Right)> preferences = weighted
				? graph.CopyPreferences.OrderByDescending(pair => graph.CopyPreferenceWeight(pair.Left, pair.Right))
				: graph.CopyPreferences;
			var index = new Dictionary<int, List<int>>();
			// Preserve edge order, stable weight ties and duplicate preferences.
			// Only membership/order is indexed; colors are read at each query.
			foreach (var (left, right) in preferences)
			{
				var leftGroup = groupForValue[left];
				var rightGroup = groupForValue[right];
				if (leftGroup == rightGroup) continue; // Queried groups are not colored yet.
				Add(index, leftGroup, rightGroup);
				Add(index, rightGroup, leftGroup);
			}
			return index;
		}
	}

	// A move can survive single-value recoloring because its desired register
	// is occupied. Exchange the two colors on the entire interference component.
	// The exchange preserves interference and cannot introduce another spill.
	private static void RecolorCopyChains(
		M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> neighbors,
		IReadOnlyDictionary<int, HashSet<int>> pairAliases,
		M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		var edges = new Dictionary<int, List<(int Other, int Depth)>>();
		foreach (var block in function.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				if (instruction is { Operation: M68kMachineOperation.Copy,
						Uses: [var input], Definitions: [var output] })
					Connect(input, output, block.LoopDepth);
			}
			foreach (var phi in block.Phis)
			foreach (var value in phi.Inputs.Values)
				Connect(value, phi.Definition, block.LoopDepth);
		}
		if (edges.Count == 0) return;
		void Connect(int input, int output, int depth)
		{
			int left = groupForValue[input], right = groupForValue[output];
			if (left == right || groups[left].IsPair || groups[right].IsPair ||
				!graph.CopyPreferences.Contains((Math.Min(input, output), Math.Max(input, output)))) return;
			if (!edges.TryGetValue(left, out var l)) edges.Add(left, l = []);
			if (!edges.TryGetValue(right, out var r)) edges.Add(right, r = []);
			l.Add((right, depth));
			r.Add((left, depth));
		}
		var changed = new HashSet<int>();
		var pending = new Stack<int>();
		// Each exchange must remove copies overall without adding weighted
		// loop copies. Bound the number of visits to a connected graph.
		for (int round = 0; round < 3; round++)
		{
			bool progress = false;
			foreach (var (id, links) in edges)
			{
				if (groups[id].PrecoloredRegister != null) continue;
				foreach (var (other, _) in links)
				{
					var a = allocated[id];
					var b = allocated[other];
					if (a == b || neighbors[id].Contains(other)) continue;
					changed.Clear();
					pending.Clear();
					pending.Push(id);
					if (!CanSwap(a, b) || changed.Contains(other)) continue;
					int saving = 0, hotSaving = 0;
					foreach (var here in changed)
					{
						if (!edges.TryGetValue(here, out var moves)) continue;
						foreach (var (there, depth) in moves)
						{
							if (changed.Contains(there)) continue;
							var peer = allocated[there];
							if (peer != a && peer != b) continue;
							int direction = allocated[here] == peer ? -1 : 1;
							saving += direction;
							hotSaving += direction * depth;
						}
					}
					if (saving <= 0 || hotSaving < 0) continue;
					foreach (var moved in changed) allocated[moved] = allocated[moved] == a ? b : a;
					progress = true;
				}
			}
			if (!progress) break;
		}

		bool CanSwap(M68kAllocatedLocation a, M68kAllocatedLocation b)
		{
			while (pending.TryPop(out int id))
			{
				if (!changed.Add(id)) continue;
				var group = groups[id];
				var destination = allocated[id] == a ? b : a;
				if (group.PrecoloredRegister != null || group.IsPair || group.IsSpillTemporary ||
					pairAliases[id].Count != 0 ||
					!CandidateIsAvailable(group, destination.Register, group.ForbiddenRegisters))
					return false;
				foreach (var neighbor in neighbors[id])
				{
					if (allocated[neighbor].OccupiedRegisters.Contains(destination.Register))
						pending.Push(neighbor);
				}
			}
			return true;
		}
	}

	private static void ImproveCopyLocations(
		M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> groupNeighbors,
		IReadOnlyDictionary<int, HashSet<int>> pairAliases,
		M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		// Recoloring a group cannot create a spill. Keep the existing save mask
		// as an upper bound: a new callee-saved register can cost more at entry
		// and return than the copy it removes.
		var referencedValues = function.Blocks
			.SelectMany(static block =>
				block.Phis.SelectMany(static phi =>
					phi.Inputs.Values.Append(phi.Definition))
				.Concat(block.Instructions.SelectMany(static instruction =>
					instruction.Uses.Concat(instruction.Definitions))))
			.ToHashSet();
		var usedCalleeSaved = allocated
			.Where(location => groups[location.Key].Members.Overlaps(referencedValues))
			.Select(static location => location.Value)
			.SelectMany(static location => location.OccupiedRegisters.Enumerate())
			.Where(static register => register is
				>= M68kRegister.D2 and <= M68kRegister.D7 or
				>= M68kRegister.A2 and <= M68kRegister.A6)
			.ToHashSet();
		var preferences = groups.Keys.ToDictionary(static id => id,
			static _ => new List<(int Other, int Weight)>());
		foreach (var (left, right) in graph.CopyPreferences)
		{
			var leftGroup = groupForValue[left];
			var rightGroup = groupForValue[right];
			if (leftGroup == rightGroup) continue;
			var weight = graph.CopyPreferenceWeight(left, right);
			preferences[leftGroup].Add((rightGroup, weight));
			preferences[rightGroup].Add((leftGroup, weight));
		}
		if (preferences.Values.All(static related => related.Count == 0)) return;

		for (var pass = 0; pass < 4; pass++)
		{
			var changed = false;
			foreach (var group in groups.Values.OrderBy(static group => group.Id))
			{
				if (group.PrecoloredRegister is not null || group.IsSpillTemporary)
					continue;
				var related = preferences[group.Id];
				if (related.Count == 0) continue;
				var current = allocated[group.Id];
				var currentCost = CopyCost(current);
				if (currentCost == 0) continue;
				var forbidden = group.ForbiddenRegisters;
				foreach (var neighbor in groupNeighbors[group.Id])
				{
					forbidden = new M68kRegisterSet((ushort)(forbidden.Bits |
						allocated[neighbor].OccupiedRegisters.Bits));
				}
				foreach (var candidateRegister in CandidateRegisters(group))
				{
					if (candidateRegister == current.Register ||
						!CandidateIsAvailable(group, candidateRegister, forbidden))
						continue;
					var candidate = new M68kAllocatedLocation(candidateRegister,
						group.IsPair);
					if (candidate.OccupiedRegisters.Enumerate().Any(register =>
						(register is >= M68kRegister.D2 and <= M68kRegister.D7 or
							>= M68kRegister.A2 and <= M68kRegister.A6) &&
						!usedCalleeSaved.Contains(register)))
						continue;
					if (pairAliases[group.Id].Any(alias =>
						allocated[alias].Register != candidateRegister &&
						allocated[alias].OccupiedRegisters.Overlaps(candidate.OccupiedRegisters)))
						continue;
					var cost = CopyCost(candidate);
					if (cost >= currentCost) continue;
					allocated[group.Id] = candidate;
					currentCost = cost;
					changed = true;
				}

				long CopyCost(M68kAllocatedLocation location)
				{
					var cost = 0L;
					foreach (var (otherId, weight) in related)
					{
						var other = allocated[otherId];
						if (location != other) cost += weight;
					}
					return cost;
				}
			}
			if (!changed) break;
		}
	}

	private static void ImproveCallArgumentLocations(
		M68kMachineFunction function,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> groupNeighbors,
		M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		var callArguments = function.Blocks
			.SelectMany(static block => block.Instructions)
			.Where(static instruction => instruction.Operation == M68kMachineOperation.Call)
			.SelectMany(static instruction => instruction.Uses)
			.ToHashSet();
		if (callArguments.Count == 0) return;
		var staging = function.Blocks
			.SelectMany(static block => block.Instructions)
			.Where(instruction => instruction.Operation == M68kMachineOperation.Copy &&
				instruction.Uses is [var source] &&
				instruction.Definitions is [var destination] &&
				callArguments.Contains(destination) &&
				function.Values[destination].PrecoloredRegister is not null &&
				!function.Values[source].IsRegisterPair &&
				!function.Values[destination].IsRegisterPair &&
				function.Values[source].Kind == function.Values[destination].Kind &&
				function.Values[source].Width == function.Values[destination].Width &&
				graph.CopyPreferences.Contains((Math.Min(source, destination),
					Math.Max(source, destination))))
			.ToArray();
		if (staging.Length == 0) return;

		var referencedValues = function.Blocks
			.SelectMany(static block =>
				block.Phis.SelectMany(static phi =>
					phi.Inputs.Values.Append(phi.Definition))
				.Concat(block.Instructions.SelectMany(static instruction =>
					instruction.Uses.Concat(instruction.Definitions))))
			.ToHashSet();
		var usedCalleeSaved = allocated
			.Where(location => groups[location.Key].Members.Overlaps(referencedValues))
			.SelectMany(static location => location.Value.OccupiedRegisters.Enumerate())
			.Where(static register => register is
				>= M68kRegister.D2 and <= M68kRegister.D7 or
				>= M68kRegister.A2 and <= M68kRegister.A6)
			.ToHashSet();
		var copyEdges = graph.CopyPreferences
			.Select(pair => (Left: groupForValue[pair.Left],
				Right: groupForValue[pair.Right],
				Weight: graph.CopyPreferenceWeight(pair.Left, pair.Right)))
			.Where(static edge => edge.Left != edge.Right)
			.ToArray();
		var attempts = 0;
		for (var pass = 0; pass < 2; pass++)
		{
			var changed = false;
			foreach (var copy in staging)
			{
				var targetId = groupForValue[copy.Uses[0]];
				var fixedId = groupForValue[copy.Definitions[0]];
				if (targetId == fixedId) continue;
				var target = groups[targetId];
				var preferred = allocated[fixedId].Register;
				if (target.IsPair || target.IsSpillTemporary ||
					target.PrecoloredRegister is not null ||
					allocated[targetId].Register == preferred ||
					!CandidateIsAvailable(target, preferred, target.ForbiddenRegisters) ||
					IntroducesCalleeSave(preferred))
					continue;
				var blockers = groupNeighbors[targetId]
					.Where(id => allocated[id].OccupiedRegisters.Contains(preferred))
					.Take(2)
					.ToArray();
				if (blockers.Length != 1) continue;
				var blockerId = blockers[0];
				var blocker = groups[blockerId];
				if (blocker.IsPair || blocker.IsSpillTemporary ||
					blocker.PrecoloredRegister is not null) continue;
				var before = CopyCost();
				foreach (var alternative in CandidateRegisters(blocker))
				{
					if (++attempts > 128) return;
					if (alternative == preferred || IntroducesCalleeSave(alternative))
						continue;
					var forbidden = blocker.ForbiddenRegisters;
					foreach (var neighbor in groupNeighbors[blockerId])
					{
						if (neighbor != targetId)
							forbidden = new M68kRegisterSet((ushort)(forbidden.Bits |
								allocated[neighbor].OccupiedRegisters.Bits));
					}
					if (!CandidateIsAvailable(blocker, alternative, forbidden))
						continue;
					var targetLocation = new M68kAllocatedLocation(preferred, false);
					var blockerLocation = new M68kAllocatedLocation(alternative, false);
					var after = CopyCost(targetId, targetLocation,
						blockerId, blockerLocation);
					if (after >= before) continue;
					allocated[targetId] = targetLocation;
					allocated[blockerId] = blockerLocation;
					changed = true;
					break;
				}
			}
			if (!changed) break;
		}

		bool IntroducesCalleeSave(M68kRegister register) =>
			(register is >= M68kRegister.D2 and <= M68kRegister.D7 or
				>= M68kRegister.A2 and <= M68kRegister.A6) &&
			!usedCalleeSaved.Contains(register);

		long CopyCost(int firstId = -1,
			M68kAllocatedLocation first = default,
			int secondId = -1,
			M68kAllocatedLocation second = default)
		{
			var cost = 0L;
			foreach (var (left, right, weight) in copyEdges)
			{
				var leftLocation = left == firstId ? first :
					left == secondId ? second : allocated[left];
				var rightLocation = right == firstId ? first :
					right == secondId ? second : allocated[right];
				if (leftLocation != rightLocation) cost += weight;
			}
			return cost;
		}
	}

	private static bool TryReassignScalarNeighbor(
		M68kMachineFunction function,
		AllocationGroup group,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, HashSet<int>> neighbors,
		Dictionary<int, M68kAllocatedLocation> allocated,
		IEnumerable<int> pendingGroups,
		CopyPreferenceIndex copyPreferences,
		out M68kRegister selected)
	{
		selected = default;
		if (group.Width is not (M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word) ||
			group.AllowedRegisters.Overlaps(M68kRegisterSet.Address))
		{
			return false;
		}
		// Repair one greedy color choice only after ordinary coloring fails.
		// A scalar eligible for both banks can occupy the last data register
		// while a data-only neighbor spills, even though an address color is free.
		// Do not move fixed values, pairs, reload temporaries or GC/byref values.
		AllocationGroup? bestBlocker = null;
		var bestAlternative = default(M68kRegister);
		var bestAddressDemand = long.MaxValue;
		var pending = pendingGroups.ToHashSet();
		foreach (var candidate in CandidateRegisters(group))
		{
			if (!CandidateIsAvailable(group, candidate, group.ForbiddenRegisters))
			{
				continue;
			}
			var blockers = neighbors[group.Id]
				.Where(id => allocated.TryGetValue(id, out var location) &&
					location.OccupiedRegisters.Contains(candidate))
				.OrderBy(static id => id)
				.Take(2)
				.ToArray();
			if (blockers.Length != 1)
			{
				continue;
			}
			var blocker = groups[blockers[0]];
			if (blocker.Width != M68kMachineValueWidth.Long ||
				blocker.PrecoloredRegister is not null || blocker.IsSpillTemporary ||
				!blocker.AllowedRegisters.Overlaps(M68kRegisterSet.Data) ||
				!blocker.AllowedRegisters.Overlaps(M68kRegisterSet.Address) ||
				blocker.Members.Any(id => function.Values[id].IsGcReference ||
					function.Values[id].Kind != CilStackValueKind.Int32))
			{
				continue;
			}
			var forbidden = new M68kRegisterSet((ushort)(
				blocker.ForbiddenRegisters.Bits | M68kRegisterSet.From(candidate).Bits));
			foreach (var neighbor in neighbors[blocker.Id])
			{
				if (allocated.TryGetValue(neighbor, out var location))
				{
					forbidden = new M68kRegisterSet((ushort)(
						forbidden.Bits | location.OccupiedRegisters.Bits));
				}
			}
			foreach (var alternative in CandidateRegisters(blocker))
			{
				if (!M68kRegisterSet.Address.Contains(alternative) ||
					!CandidateIsAvailable(blocker, alternative, forbidden))
				{
					continue;
				}
				// An can require Dn transfers at arithmetic consumers. Prefer the
				// scalar with the least loop-weighted demand, not the first color.
				// Preserve an upcoming neighbor's preferred copy home when a
				// different legal An is equally good for this scalar. Domain size
				// alone misses long values with an already colored phi/copy source.
				var addressDemand = PendingAddressDemand(alternative, blocker.Id,
					groups, neighbors, allocated, pending, copyPreferences);
				if (bestBlocker is null || blocker.SpillWeight < bestBlocker.SpillWeight ||
					(blocker.SpillWeight == bestBlocker.SpillWeight && addressDemand < bestAddressDemand))
				{
					bestBlocker = blocker;
					bestAlternative = alternative;
					bestAddressDemand = addressDemand;
					selected = candidate;
				}
			}
		}
		if (bestBlocker is null)
		{
			return false;
		}
		allocated[bestBlocker.Id] = new M68kAllocatedLocation(bestAlternative, false);
		return true;
	}

	private static long PendingAddressDemand(
		M68kRegister candidate,
		int blocker,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, HashSet<int>> neighbors,
		IReadOnlyDictionary<int, M68kAllocatedLocation> allocated,
		IReadOnlySet<int> pending,
		CopyPreferenceIndex copyPreferences)
	{
		var demand = 0L;
		foreach (var neighbor in neighbors[blocker].Where(pending.Contains))
		{
			var future = groups[neighbor];
			var forbidden = future.ForbiddenRegisters;
			foreach (var occupied in neighbors[neighbor])
			{
				if (allocated.TryGetValue(occupied, out var location))
				{
					forbidden = new M68kRegisterSet((ushort)(
						forbidden.Bits | location.OccupiedRegisters.Bits));
				}
			}
			var preferred = copyPreferences.AllocatedRegisters(allocated, future.Id)
				.Concat(CandidateRegisters(future)).Distinct().FirstOrDefault(register =>
					CandidateIsAvailable(future, register, forbidden));
			if (preferred == candidate && CandidateIsAvailable(future, preferred, forbidden))
			{
				demand = Math.Min(long.MaxValue - future.SpillWeight, demand) + future.SpillWeight;
			}
		}
		return demand;
	}

	private static Dictionary<int, AllocationGroup> BuildCoalescedGroups(
		M68kMachineFunction function,
		M68kInterferenceGraph graph, Order order)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.coalescing");
		var groups = new Dictionary<int, AllocationGroup>();
		var groupForValue = new Dictionary<int, int>();
		foreach (var value in function.Values.Values)
		{
			var forbidden = graph.ForbiddenRegisters.TryGetValue(
				value.Id,
				out var registers)
					? registers
					: M68kRegisterSet.None;
			if (value.PrecoloredRegister is null)
			{
				foreach (var neighborId in graph.Neighbors(value.Id))
				{
					var neighbor = function.Values[neighborId];
					if (neighbor.PrecoloredRegister is not { } fixedRegister)
					{
						continue;
					}
					var occupied = neighbor.IsRegisterPair
						? M68kRegisterSet.From(fixedRegister, fixedRegister + 1)
						: M68kRegisterSet.From(fixedRegister);
					forbidden = new M68kRegisterSet(
						(ushort)(forbidden.Bits | occupied.Bits));
				}
			}
			var group = new AllocationGroup
			{
				Id = value.Id,
				AllowedRegisters = value.AllowedRegisters,
				ForbiddenRegisters = forbidden,
				Width = value.Width,
				PrecoloredRegister = value.PrecoloredRegister,
				SpillWeight = value.SpillWeight,
				IsRematerializable = value.IsRematerializable,
				IsSpillTemporary = value.IsSpillTemporary,
				PreferAddressRegisters = value.Kind is
					CilStackValueKind.Reference or
					CilStackValueKind.ManagedPointer
			};
			group.Members.Add(value.Id);
			groups.Add(group.Id, group);
			groupForValue.Add(value.Id, group.Id);
		}

		// Scratch membership only: recompute after every merge, since group
		// ownership and allowed registers may have changed. No set escapes this run.
		var neighborGroups = new HashSet<int>();
		var degreeNeighbors = new HashSet<int>();
		// Retaining a nonvolatile incoming home avoids both an entry move and
		// a save/restore when it is read-only. Prefer that affinity over a
		// transient outgoing argument copy. Explicit internal ABIs also prefer
		// their volatile input homes; interference and clobbers decide legality.
		var incomingPreferred = function.Blocks.SelectMany(block => block.Instructions)
			.Where(instruction => instruction.Operation == M68kMachineOperation.Argument)
			.SelectMany(instruction => instruction.Definitions)
			.Where(id => function.Values[id].PrecoloredRegister is { } register &&
				(function.SourceMethod?.InternalRegisterAbi is not null || register is
					>= M68kRegister.D2 and <= M68kRegister.D7 or >= M68kRegister.A2 and <= M68kRegister.A6))
			.ToHashSet();
		foreach (var (left, right) in graph.CopyPreferences
			.OrderByDescending(pair => incomingPreferred.Contains(pair.Left) || incomingPreferred.Contains(pair.Right))
			.ThenByDescending(pair => order is not (Order.Forward or Order.Backward) && (
				function.Values[pair.Left].AllowedRegisters == M68kRegisterSet.Address ||
				function.Values[pair.Right].AllowedRegisters == M68kRegisterSet.Address))
			.ThenByDescending(pair => function.OptimizeRegisterCopies
				? graph.CopyPreferenceWeight(pair.Left, pair.Right) : 0)
			.ThenBy(pair => order == Order.Backward ? -pair.Left : pair.Left)
			.ThenBy(pair => order == Order.Backward ? -pair.Right : pair.Right))
		{
			var leftId = groupForValue[left];
			var rightId = groupForValue[right];
			if (leftId == rightId)
			{
				continue;
			}
			var leftGroup = groups[leftId];
			var rightGroup = groups[rightId];
			if (order == Order.Flexible && leftGroup.PrecoloredRegister == null && rightGroup.PrecoloredRegister == null &&
				(leftGroup.AllowedRegisters == M68kRegisterSet.DataOrAddress && rightGroup.AllowedRegisters == M68kRegisterSet.Address ||
				 rightGroup.AllowedRegisters == M68kRegisterSet.DataOrAddress && leftGroup.AllowedRegisters == M68kRegisterSet.Address))
				continue;
			if (!CanCoalesce(
					function,
					graph,
					groups,
					groupForValue,
					leftGroup,
					rightGroup,
					neighborGroups,
					degreeNeighbors))
			{
				continue;
			}

			var keep = leftGroup.PrecoloredRegister is not null
				? leftGroup
				: rightGroup.PrecoloredRegister is not null
					? rightGroup
					: leftGroup.Id < rightGroup.Id
						? leftGroup
						: rightGroup;
			var remove = ReferenceEquals(keep, leftGroup)
				? rightGroup
				: leftGroup;
			keep.AllowedRegisters = keep.AllowedRegisters.Intersect(
				remove.AllowedRegisters);
			keep.ForbiddenRegisters = new M68kRegisterSet(
				(ushort)(keep.ForbiddenRegisters.Bits |
					remove.ForbiddenRegisters.Bits));
			keep.PrecoloredRegister ??= remove.PrecoloredRegister;
			keep.SpillWeight = keep.SpillWeight >= long.MaxValue - remove.SpillWeight
				? long.MaxValue
				: keep.SpillWeight + remove.SpillWeight;
			keep.IsRematerializable &=
				remove.IsRematerializable;
			keep.IsSpillTemporary |= remove.IsSpillTemporary;
			keep.PreferAddressRegisters |= remove.PreferAddressRegisters;
			foreach (var member in remove.Members)
			{
				keep.Members.Add(member);
				groupForValue[member] = keep.Id;
			}
			groups.Remove(remove.Id);
		}
		return groups;
	}

	private static bool CanCoalesce(
		M68kMachineFunction function,
		M68kInterferenceGraph graph,
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, int> groupForValue,
		AllocationGroup left,
		AllocationGroup right,
		HashSet<int> neighborGroups,
		HashSet<int> degreeNeighbors)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.coalescing-candidate");
		if (left.Width != right.Width ||
			(left.PrecoloredRegister is { } leftRegister &&
			 right.PrecoloredRegister is { } rightRegister &&
			 leftRegister != rightRegister))
		{
			return false;
		}
		var allowed = left.AllowedRegisters
			.Intersect(right.AllowedRegisters)
			.Except(new M68kRegisterSet(
				(ushort)(left.ForbiddenRegisters.Bits |
					right.ForbiddenRegisters.Bits)));
		if (allowed.IsEmpty)
		{
			return false;
		}
		var fixedRegister = left.PrecoloredRegister ?? right.PrecoloredRegister;
		if (fixedRegister is { } required && !allowed.Contains(required))
		{
			return false;
		}
		foreach (var leftMember in left.Members)
		{
			if (graph.Neighbors(leftMember).Overlaps(right.Members))
			{
				return false;
			}
		}
		// Loop-phi cleanup exposes long-lived invariants. Merging their short
		// An constraints unconditionally can restrict them to the few address
		// registers surviving calls. Use the conservative test below in that
		// opt-in policy; preserve the legacy address shortcut otherwise.
		neighborGroups.Clear();
		AddNeighborGroups(left);
		AddNeighborGroups(right);
		neighborGroups.Remove(left.Id);
		neighborGroups.Remove(right.Id);
		if (fixedRegister is { } fixedColor)
		{
			var occupied = left.IsPair
				? M68kRegisterSet.From(fixedColor, fixedColor + 1)
				: M68kRegisterSet.From(fixedColor);
			foreach (var id in neighborGroups)
			{
				if (groups[id].PrecoloredRegister is { } neighborColor &&
					occupied.Overlaps(groups[id].IsPair
						? M68kRegisterSet.From(neighborColor, neighborColor + 1)
						: M68kRegisterSet.From(neighborColor)))
				{
					return false;
				}
			}
		}
		// Explicit internal ABIs deliberately choose their register homes.
		// The checks above prove the merge legal. Do not apply the generic
		// singleton-color pressure heuristic, which otherwise rejects a long-
		// lived argument and creates an extra home plus an unnecessary save frame.
		if (function.SourceMethod?.InternalRegisterAbi is not null && fixedRegister is
			>= M68kRegister.D0 and <= M68kRegister.A6)
			return true;
		if (!function.SimplifyLoopPhis &&
			(left.AllowedRegisters == M68kRegisterSet.Address ||
			right.AllowedRegisters == M68kRegisterSet.Address))
		{
			// Account for colors acquired by neighboring groups through earlier
			// coalescing before merging an address copy into a fixed ABI register.
			return true;
		}
		var highDegree = 0;
		foreach (var groupId in neighborGroups)
		{
			var neighbor = groups[groupId];
			if (!allowed.Overlaps(neighbor.AllowedRegisters))
			{
				continue;
			}
			degreeNeighbors.Clear();
			foreach (var member in neighbor.Members)
			{
				foreach (var value in graph.Neighbors(member))
				{
					degreeNeighbors.Add(groupForValue[value]);
					if (degreeNeighbors.Count >= allowed.Count) break;
				}
				if (degreeNeighbors.Count >= allowed.Count) break;
			}
			// Only these thresholds affect the conservative coalescing decision.
			// Further neighbors cannot lower either count or change rejection.
			if (degreeNeighbors.Count >= allowed.Count && ++highDegree >= allowed.Count) return false;
		}
		return highDegree < allowed.Count;

		void AddNeighborGroups(AllocationGroup group)
		{
			foreach (var member in group.Members)
			{
				foreach (var value in graph.Neighbors(member))
				{
					neighborGroups.Add(groupForValue[value]);
				}
			}
		}
	}

	public static void VerifyAllocation(
		M68kMachineFunction function,
		M68kInterferenceGraph graph,
		M68kAllocationResult allocation,
		M68kInstructionLiveness? instructionLiveness = null)
	{
		using var profile = M68kOptimizationProfiler.Measure("allocation.verification");
		foreach (var (valueId, location) in allocation.Registers)
		{
			var value = function.Values[valueId];
			if (!value.AllowedRegisters.Contains(location.Register) ||
				location.IsPair != value.IsRegisterPair)
			{
				throw new InvalidOperationException(
					$"Allocator assigned illegal register {location.Register} to v{valueId}.");
			}
			if (graph.ForbiddenRegisters.TryGetValue(valueId, out var forbidden) &&
				location.OccupiedRegisters.Overlaps(forbidden))
			{
				var sites = DescribeValueSites(function, valueId);
				var clobberSites = instructionLiveness is null
					? string.Empty
					: string.Join("|", function.Blocks
						.SelectMany(block => block.Instructions.Select(instruction =>
							(block.Id, Instruction: instruction)))
						.Where(item =>
							item.Instruction.Clobbers.Overlaps(
								location.OccupiedRegisters) &&
							instructionLiveness.LiveBefore[item.Instruction.Id]
								.Contains(valueId) &&
							instructionLiveness.LiveAfter[item.Instruction.Id]
								.Contains(valueId))
						.Select(item =>
							$"b{item.Id}:i{item.Instruction.Id}:" +
							$"{item.Instruction.Operation}"));
				throw new InvalidOperationException(
					$"{function.DisplayName}: allocator assigned clobbered register " +
					$"{location.Register} to v{valueId}; sites={sites}; " +
					$"live-across-clobbers={clobberSites}.");
			}
			foreach (var neighbor in graph.Neighbors(valueId))
			{
				if (allocation.Registers.TryGetValue(neighbor, out var other) &&
					location.OccupiedRegisters.Overlaps(other.OccupiedRegisters))
				{
					var leftSites = DescribeValueSites(function, valueId);
					var rightSites = DescribeValueSites(function, neighbor);
					throw new InvalidOperationException(
						$"{function.DisplayName}: interfering values v{valueId} " +
						$"({value.Kind}, {value.Width}) and v{neighbor} " +
						$"({function.Values[neighbor].Kind}, {function.Values[neighbor].Width}) " +
						$"share {location.Register}; precolored=" +
						$"{value.PrecoloredRegister?.ToString() ?? "none"}/" +
						$"{function.Values[neighbor].PrecoloredRegister?.ToString() ?? "none"}; " +
						$"v{valueId} sites={leftSites}; v{neighbor} sites={rightSites}.");
				}
			}
		}

		foreach (var (left, right) in graph.WholePairOverlaps)
		{
			if (allocation.Registers.TryGetValue(left, out var leftLocation) &&
				allocation.Registers.TryGetValue(right, out var rightLocation) &&
				leftLocation.Register != rightLocation.Register &&
				leftLocation.OccupiedRegisters.Overlaps(rightLocation.OccupiedRegisters))
				throw new InvalidOperationException($"{function.DisplayName}: pair result v{left} partially overlaps operand v{right}.");
		}

		VerifySimultaneouslyLiveLocations(
			function,
			allocation,
			instructionLiveness ?? M68kLivenessAnalysis.AnalyzeInstructions(
				function,
				M68kLivenessAnalysis.Analyze(function)));
	}

	private static string DescribeValueSites(M68kMachineFunction function, int value)
	{
		var sites = new List<string>();
		foreach (var block in function.Blocks)
		{
			foreach (var phi in block.Phis)
			{
				if (phi.Definition == value || phi.Inputs.Values.Contains(value))
					sites.Add($"b{block.Id}:phi:d{phi.Definition}:u({string.Join(",", phi.Inputs.Values)})");
			}
			foreach (var instruction in block.Instructions)
			{
				if (instruction.Definitions.Contains(value) || instruction.Uses.Contains(value))
					sites.Add($"b{block.Id}:i{instruction.Id}:{instruction.Operation}:u({string.Join(",", instruction.Uses)}):d({string.Join(",", instruction.Definitions)})");
			}
		}
		return string.Join("|", sites);
	}

	private static void VerifySimultaneouslyLiveLocations(
		M68kMachineFunction function,
		M68kAllocationResult allocation,
		M68kInstructionLiveness liveness)
	{
		var equivalentParent = function.Values.Keys.ToDictionary(
			static value => value,
			static value => value);

		int Find(int value)
		{
			var parent = equivalentParent[value];
			if (parent != value)
			{
				equivalentParent[value] = Find(parent);
			}
			return equivalentParent[value];
		}

		void Union(int left, int right)
		{
			left = Find(left);
			right = Find(right);
			if (left != right)
			{
				equivalentParent[Math.Max(left, right)] = Math.Min(left, right);
			}
		}

		foreach (var copy in function.Blocks
			.SelectMany(static block => block.Instructions)
			.Where(static instruction =>
				instruction.Operation == M68kMachineOperation.Copy &&
				instruction.AllowCopyCoalescing &&
				instruction.Uses.Length == 1 &&
				instruction.Definitions.Length == 1))
		{
			var source = function.Values[copy.Uses[0]];
			var destination = function.Values[copy.Definitions[0]];
			if (source.Kind == destination.Kind && source.Width == destination.Width)
			{
				Union(source.Id, destination.Id);
			}
		}

		foreach (var block in function.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				VerifySet(instruction, liveness.LiveBefore[instruction.Id], "before");
				VerifySet(instruction, liveness.LiveAfter[instruction.Id], "after");
			}
		}

		void VerifySet(
			M68kMachineInstruction instruction,
			IReadOnlySet<int> live,
			string position)
		{
			var allocated = live
				.Where(allocation.Registers.ContainsKey)
				.Order()
				.ToArray();
			for (var leftIndex = 0; leftIndex < allocated.Length; leftIndex++)
			{
				var left = allocated[leftIndex];
				var leftLocation = allocation.Registers[left];
				for (var rightIndex = leftIndex + 1;
					rightIndex < allocated.Length;
					rightIndex++)
				{
					var right = allocated[rightIndex];
					var rightLocation = allocation.Registers[right];
					if ((Find(left) == Find(right) && leftLocation == rightLocation) ||
						!leftLocation.OccupiedRegisters.Overlaps(
							rightLocation.OccupiedRegisters))
					{
						continue;
					}
					throw new InvalidOperationException(
						$"{function.DisplayName}: non-equivalent values v{left} and " +
						$"v{right} are simultaneously live {position} instruction " +
						$"{instruction.Id} ({instruction.Operation}) and share " +
						$"{leftLocation.Register}. " +
						$"v{left} sites: {DescribeValueSites(function, left)}; " +
						$"v{right} sites: {DescribeValueSites(function, right)}.");
				}
			}
		}
	}

	// Use the same domain test for initial pressure and cached degree updates.
	private static bool ColorDomainsOverlap(AllocationGroup left, AllocationGroup right, bool feasibleDomains) =>
		feasibleDomains && !left.IsPair && !right.IsPair
			? left.AllowedRegisters.Except(left.ForbiddenRegisters).Overlaps(
				right.AllowedRegisters.Except(right.ForbiddenRegisters))
			: left.AllowedRegisters.Overlaps(right.AllowedRegisters);

	private static int EffectiveDegree(
		IReadOnlyDictionary<int, AllocationGroup> groups,
		IReadOnlyDictionary<int, HashSet<int>> neighbors,
		IReadOnlySet<int> remaining,
		AllocationGroup group, bool feasibleDomains) =>
		neighbors[group.Id].Count(neighbor =>
			(remaining.Contains(neighbor) || groups[neighbor].PrecoloredRegister is not null) &&
			ColorDomainsOverlap(group, groups[neighbor], feasibleDomains));

	private static int AvailableColorCount(
		AllocationGroup group) =>
		group.AllowedRegisters
			.Enumerate()
			.Count(register => CandidateIsAvailable(
				group,
				register,
				group.ForbiddenRegisters));

	private static double SpillPriority(AllocationGroup group, int degree) =>
		((double)group.SpillWeight /
			(group.IsRematerializable ? 4 : 1)) /
		Math.Max(1, degree);

	private static IEnumerable<M68kRegister> CandidateRegisters(
		AllocationGroup group)
	{
		var preference = group.PreferAddressRegisters
			? AddressPreference
			: CallerSavedPreference;
		foreach (var register in preference)
		{
			if (group.AllowedRegisters.Contains(register))
			{
				yield return register;
			}
		}
	}

	private static bool CandidateIsAvailable(
		AllocationGroup group,
		M68kRegister register,
		M68kRegisterSet forbidden)
	{
		if (!group.AllowedRegisters.Contains(register) ||
			forbidden.Contains(register))
		{
			return false;
		}
		return !group.IsPair ||
			(register < M68kRegister.D7 &&
			 !forbidden.Contains(register + 1));
	}
}
