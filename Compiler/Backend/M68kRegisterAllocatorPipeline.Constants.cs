/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kRegisterAllocatorPipeline
{
	// A repeated long immediate can stay live into either arm of a split.
	// Trial-color the shortened code, retaining the old allocation on any
	// spill, new save or additional broken copy preference.
	private static void ShareLargeConstants(M68kMachineFunction function, ref M68kLivenessInfo liveness,
		ref M68kInstructionLiveness instructions, ref M68kInterferenceGraph graph, ref M68kAllocationResult allocation)
	{
		if (function.HasExceptionHandlers || function.Blocks.Count == 0 ||
			function.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair)) return;
		var changes = new List<(M68kMachineBlock Block, int Index, M68kMachineInstruction Literal,
			M68kMachineInstruction Use)>();
		Dictionary<int, int>? counts = null;
		foreach (var target in function.Blocks)
		{
			if (target.Id == function.EntryBlockId || target.Predecessors is not [var parent] ||
				target.LoopDepth != 0 || target.Instructions.Count < 2 ||
				!target.Instructions.Any(Large)) continue;
			var source = function.Blocks.Single(b => b.Id == parent);
			if (source.LoopDepth != 0 || source.Successors.Count != 2) continue;
			counts ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			for (int n = 0; n + 1 < target.Instructions.Count; n++)
			{
				var literal = target.Instructions[n];
				if (Barrier(literal)) break;
				if (!Large(literal) || !ConsumedByArithmetic(target, n)) continue;
				int dest = literal.Definitions[0];
				if (counts.GetValueOrDefault(dest) != 1) continue;
				for (int i = source.Instructions.Count - 2; i >= 0; i--)
				{
					var prior = source.Instructions[i];
					if (Barrier(prior)) break;
					if (prior.ConstantValue != literal.ConstantValue || !Large(prior) ||
						!ConsumedByArithmetic(source, i)) continue;
					int value = prior.Definitions[0];
					if (function.Values[value].AllowedRegisters != function.Values[dest].AllowedRegisters ||
						allocation.Registers[value].Register > M68kRegister.D7) continue;
					var use = target.Instructions[n + 1];
					changes.Add((target, n, literal, use));
					target.Instructions[n + 1] = use with { Uses = use.Uses.Replace(dest, value) };
					target.Instructions.RemoveAt(n);
					counts[value] = counts.GetValueOrDefault(value) + 1;
					break;
				}
			}
		}
		// Traverse definitions before dominated uses. Across a join the
		// original definition must be available on every incoming path.
		// Recoloring below forbids all registers clobbered by intervening
		// calls. Neither endpoint may be in a loop. No new load is inserted.
		var shared = new HashSet<int>();
		if (function.Blocks.Where(b => b.LoopDepth == 0)
			.SelectMany(b => b.Instructions).Where(Large).Take(2).Count() == 2)
		{
			var dominators = M68kControlFlowAnalysis.ComputeDominators(function);
			var available = new Dictionary<M68kMachineConstant, List<(int Block, int Value, int Barrier)>>();
			foreach (var target in function.Blocks.Where(b => b.LoopDepth == 0)
				.OrderBy(b => dominators[b.Id].Count))
			{
				var code = target.Instructions;
				int barrier = 0;
				for (int n = 0; n + 1 < code.Count; n++)
				{
					var literal = code[n];
					if (Barrier(literal)) barrier++;
					if (!Large(literal) || literal.ConstantValue is not { } key ||
						!ConsumedByArithmetic(target, n)) continue;
					var use = code[n + 1];
					int dest = literal.Definitions[0];
					if (use.Uses is not [_, var right] || right != dest ||
						(counts ??= M68kConditionFlowOptimizer.BuildUseCounts(function)).GetValueOrDefault(dest) != 1)
						continue;
					if (!available.TryGetValue(key, out var candidates)) available[key] = candidates = [];
					int prior = candidates.FindLastIndex(c => dominators[target.Id].Contains(c.Block) &&
						function.Values[c.Value].AllowedRegisters == function.Values[dest].AllowedRegisters);
					if (prior < 0)
					{
						candidates.Add((target.Id, dest, barrier));
						continue;
					}
					var (origin, source, priorBarrier) = candidates[prior];
					// On a single incoming edge, the late immediate pass can
					// already remove a reload into the same register. Recoloring
					// can cost a return move without saving a load.
					if (origin != target.Id && target.Predecessors.Count == 1 &&
						allocation.Registers[source] == allocation.Registers[dest]) continue;
					if (origin == target.Id && barrier == priorBarrier) continue;
					shared.Add(source);
					changes.Add((target, n, literal, use));
					code[n + 1] = use with { Uses = use.Uses.Replace(dest, source) };
					code.RemoveAt(n);
				}
			}
		}

		// In a two-block loop, move a repeated long literal to the
		// unique preheader. Keep the loop unchanged if coloring needs
		// another save, a spill or extra register transfers.
		var hoisted = new List<(M68kMachineBlock Body, int Index, M68kMachineBlock Preheader,
			M68kMachineInstruction Literal)>();
		foreach (var body in function.Blocks)
		{
			if (body.LoopDepth != 1 || body.Predecessors is not [var edge] ||
				body.Successors is not [var head] || head == body.Id || !body.Instructions.Any(Large)) continue;
			// Phi lowering may already have split the incoming edge.
			if (edge != head && !function.Blocks.Any(b => b.Id == edge && b.Predecessors is [var p] &&
				p == head && b.Instructions is [{ Operation: Op.Branch }])) continue;
			var header = function.Blocks.Single(b => b.Id == head);
			if (header.Predecessors.Count != 2 || !header.Predecessors.Contains(body.Id) ||
				header.LoopDepth != 1 || header.Id == function.EntryBlockId) continue;
			var pre = function.Blocks.Single(b => b.Id == header.Predecessors.First(p => p != body.Id));
			if (pre.LoopDepth != 0 || pre.Successors.Count != 1 || pre.Instructions.Count == 0 ||
				pre.Instructions[^1].Operation != Op.Branch ||
				changes.Any(c => c.Block == pre)) continue;
			counts ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			var code = body.Instructions;
			for (int n = 0; n + 1 < code.Count; n++)
			{
				var literal = code[n];
				if (!Large(literal) || !ConsumedByArithmetic(body, n) ||
					counts.GetValueOrDefault(literal.Definitions[0]) != 1) continue;
				int value = literal.Definitions[0];
				int j = code.FindIndex(n + 2, i => i.ConstantValue == literal.ConstantValue && Large(i));
				if (j < 0 || j + 1 >= code.Count || !ConsumedByArithmetic(body, j)) continue;
				// EOR reads the mask without destroying it. AND/OR can
				// otherwise use a dying mask as their destination and
				// need an extra move once it becomes loop invariant.
				if (code[n + 1].Operation != Op.Xor || code[j + 1].Operation != Op.Xor ||
					code[n + 1].Uses is not [_, var firstMask] || firstMask != value ||
					code[j + 1].Uses is not [_, var nextMask] || nextMask != code[j].Definitions[0]) continue;
				int dest = code[j].Definitions[0];
				if (counts.GetValueOrDefault(dest) != 1 ||
					function.Values[dest].AllowedRegisters != function.Values[value].AllowedRegisters) continue;
				var use = code[j + 1];
				changes.Add((body, j, code[j], use));
				code[j + 1] = use with { Uses = use.Uses.Replace(dest, value) };
				code.RemoveAt(j);
				hoisted.Add((body, n, pre, literal));
				code.RemoveAt(n);
				pre.Instructions.Insert(pre.Instructions.Count - 1, literal);
				break;
			}
		}
		if (changes.Count == 0) return;
		var removed = changes.Select(c => function.Values[c.Literal.Definitions[0]]).ToArray();
		foreach (var value in removed) function.Values.Remove(value.Id);
		var blocks = M68kLivenessAnalysis.Analyze(function);
		var trial = M68kInterferenceBuilder.Build(function, blocks);
		var colored = M68kGraphColoringAllocator.Allocate(function, trial);
		if (colored.SpilledValues.Count == 0 &&
			((hoisted.Count > 0 || shared.Count > 0) && !function.RequiresCalleeSaves || Saves(colored).IsSubsetOf(Saves(allocation))) &&
			shared.All(v => colored.Registers[v].Register <= M68kRegister.D7) &&
			hoisted.All(h => colored.Registers[h.Literal.Definitions[0]].Register <= M68kRegister.D7) &&
			Moves(trial, colored) <= Moves(graph, allocation))
		{
			liveness = blocks;
			instructions = M68kLivenessAnalysis.AnalyzeInstructions(function, blocks);
			graph = trial;
			allocation = colored;
			return;
		}
		foreach (var value in removed) function.Values.Add(value.Id, value);
		foreach (var (body, index, pre, literal) in hoisted)
		{
			pre.Instructions.Remove(literal);
			body.Instructions.Insert(index, literal);
		}
		for (int n = changes.Count - 1; n >= 0; n--)
		{
			var (block, index, literal, use) = changes[n];
			block.Instructions[index] = use;
			block.Instructions.Insert(index, literal);
		}

		bool Large(M68kMachineInstruction op) => op.Operation == Op.Constant &&
			M68kMachineOptimizer.IsPlainInteger(function, op) && op.ConstantValue is { } c &&
			c.TryGetIntegral(out var bits) && bits is < short.MinValue or > ushort.MaxValue;
		bool ConsumedByArithmetic(M68kMachineBlock b, int n) =>
			b.Instructions[n + 1] is { Operation: Op.Add or Op.Subtract or Op.And or Op.Or or Op.Xor } use &&
			M68kMachineOptimizer.IsPlainInteger(function, use) && use.Uses.Contains(b.Instructions[n].Definitions[0]);
		static bool Barrier(M68kMachineInstruction i) => i.IsSafepoint || i.LogicalCall != null ||
			i.Operation == Op.Call || !i.Clobbers.IsEmpty;
	}

	private static HashSet<M68kRegister> Saves(M68kAllocationResult result) => result.Registers.Values
			.Select(loc => loc.Register).Where(r => r is >= M68kRegister.D2 and <= M68kRegister.D7 or
				>= M68kRegister.A2 and <= M68kRegister.A6).ToHashSet();
	private static int Moves(M68kInterferenceGraph g, M68kAllocationResult result) =>
			g.CopyPreferences.Count(p => result.Registers[p.Left].Register != result.Registers[p.Right].Register);
}
