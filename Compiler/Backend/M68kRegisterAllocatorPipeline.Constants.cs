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
		if (function.HasExceptionHandlers || function.Blocks.Count < 2 ||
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
					break;
				}
			}
		}
		if (changes.Count == 0) return;
		var removed = changes.Select(c => function.Values[c.Literal.Definitions[0]]).ToArray();
		foreach (var value in removed) function.Values.Remove(value.Id);
		var blocks = M68kLivenessAnalysis.Analyze(function);
		var trial = M68kInterferenceBuilder.Build(function, blocks);
		var colored = M68kGraphColoringAllocator.Allocate(function, trial);
		if (colored.SpilledValues.Count == 0 && Saves(colored).IsSubsetOf(Saves(allocation)) &&
			Moves(trial, colored) <= Moves(graph, allocation))
		{
			liveness = blocks;
			instructions = M68kLivenessAnalysis.AnalyzeInstructions(function, blocks);
			graph = trial;
			allocation = colored;
			return;
		}
		foreach (var value in removed) function.Values.Add(value.Id, value);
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
		static HashSet<M68kRegister> Saves(M68kAllocationResult result) => result.Registers.Values
			.Select(loc => loc.Register).Where(r => r is >= M68kRegister.D2 and <= M68kRegister.D7 or
				>= M68kRegister.A2 and <= M68kRegister.A6).ToHashSet();
		static int Moves(M68kInterferenceGraph g, M68kAllocationResult result) =>
			g.CopyPreferences.Count(p => result.Registers[p.Left].Register != result.Registers[p.Right].Register);
	}
}
