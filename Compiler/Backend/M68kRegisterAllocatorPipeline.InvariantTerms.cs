/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kRegisterAllocatorPipeline
{
	// An invariant local whose only body use is a pure expression can
	// carry the expression result instead. This keeps the same number
	// of loop-carried values even when the body contains a call.
	private static void HoistInvariantTerm(M68kMachineFunction f, ref M68kLivenessInfo liveness,
		ref M68kInstructionLiveness instructions, ref M68kInterferenceGraph graph, ref M68kAllocationResult allocation)
	{
		if (f.HasExceptionHandlers || f.HasDynamicStackAllocation || f.LocalHomes.Count != 0 ||
			!f.Blocks.Any(b => b.LoopDepth == 1 && b.Phis.Count != 0) ||
			f.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair)) return;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		bool Single(int id) => counts.GetValueOrDefault(id) == 1;
		bool Scalar(int id) => f.Values[id] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			IsSpillTemporary: false } && !f.ManagedByrefTypes.ContainsKey(id);
		foreach (var body in f.Blocks)
		{
			if (body.LoopDepth != 1 || body.Predecessors is not [var edge] ||
				body.Successors is not [var head] || head == body.Id) continue;
			var header = blocks[head];
			if (edge != head && !(blocks[edge].Predecessors is [var from] && from == head &&
				blocks[edge].Instructions is [{ Operation: Op.Branch }])) continue;
			if (header.Predecessors.Count != 2 || !header.Predecessors.Contains(body.Id) ||
				header.LoopDepth != 1 || header.Id == f.EntryBlockId) continue;
			var pre = blocks[header.Predecessors.Single(p => p != body.Id)];
			if (pre.LoopDepth != 0 || pre.Successors.Count != 1 || pre.Instructions.Count == 0 ||
				pre.Instructions[^1].Operation != Op.Branch) continue;
			foreach (var inner in body.Phis)
			{
				int input = inner.Definition;
				if (!Scalar(input) || counts.GetValueOrDefault(input) != 2 ||
					!inner.Inputs.TryGetValue(edge, out int outer) || !Scalar(outer) || !Single(outer)) continue;
				int at = header.Phis.FindIndex(p => p.Definition == outer);
				if (at < 0) continue;
				var phi = header.Phis[at];
				if (!phi.Inputs.TryGetValue(body.Id, out int back) || back != input ||
					!phi.Inputs.TryGetValue(pre.Id, out int seed) || !Single(seed) || !Scalar(seed)) continue;
				int site = pre.Instructions.FindIndex(i => i.Definitions is [var d] && d == seed);
				if (site < 0 || f.Values[seed].PrecoloredRegister != null ||
					instructions.LiveAfter[pre.Instructions[site].Id].Any(v => f.Values[v].PrecoloredRegister != null))
					continue;
				var code = body.Instructions;
				int start = code.FindIndex(i => i.Operation == Op.Copy && i.Uses is [var src] && src == input);
				if (start < 0 || !M68kMachineOptimizer.IsPlainInteger(f, code[start])) continue;
				int end = start + 1, value = code[start].Definitions[0];
				bool computed = false;
				while (end + 1 < code.Count && Single(value))
				{
					var op = code[end];
					if (op.Operation == Op.Constant && M68kMachineOptimizer.IsPlainInteger(f, op) &&
						Single(op.Definitions[0]) && code[end + 1] is { Operation: Op.And or Op.Or or Op.Xor or Op.Add or Op.Subtract,
							Uses: [var x, var y] } binary && x == value && y == op.Definitions[0] &&
						M68kMachineOptimizer.IsPlainInteger(f, binary))
					{
						value = binary.Definitions[0];
						computed = true;
						end += 2;
						continue;
					}
					if (op.Uses is not [var operand] || operand != value || op.Definitions is not [var dest] ||
						!Scalar(dest) || op.MayThrow || op.IsSafepoint || op.MemoryEffect != M68kMachineMemoryEffect.None ||
						op.ProducesConditionCodes || op.ConsumesConditionCodes || op.LogicalCall != null ||
						op.RequiresLiveCallerFrame || op.TransportsManagedByrefOwner || op.SpillSlotIndex != null ||
						!op.ExactMemoryAccesses.IsDefaultOrEmpty) break;
					if (op is { Operation: Op.Shift, Immediate: >= 1 and <= 8, SourceInstruction.OpCode: var shift } &&
						(shift == OpCodes.Shl || shift == OpCodes.Shr_Un || shift == OpCodes.Shr)) computed = true;
					else if (op.Operation != Op.Copy || !op.Clobbers.IsEmpty) break;
					value = dest;
					end++;
				}
				if (!computed || end >= code.Count || !Single(value) ||
					f.Values[value].PrecoloredRegister != null || f.Values[value].AllowedRegisters != f.Values[input].AllowedRegisters ||
					code[end] is not { Operation: Op.Add or Op.Subtract or Op.Xor or Op.Or or Op.And, Uses: [_, var term] } use ||
					term != value || !M68kMachineOptimizer.IsPlainInteger(f, use)) continue;

				// A shifted term can otherwise need an extra input move
				// and a longer loop branch. Require a single-use result
				// arriving in D0 so the consumer can update it in place.
				var chain = code.GetRange(start, end - start);
				if (chain.Any(op => op.Operation == Op.Shift) &&
					(start == 0 || code[start - 1] is not { Operation: Op.Copy, Uses: [var fixedInput],
						Definitions: [var left] } || left != use.Uses[0] || !Single(left) ||
						f.Values[fixedInput].PrecoloredRegister != M68kRegister.D0)) continue;
				code[end] = use with { Uses = use.Uses.SetItem(1, input) };
				code.RemoveRange(start, chain.Count);
				pre.Instructions.InsertRange(site + 1, chain);
				pre.Instructions[site + 1] = chain[0] with { Uses = [seed] };
				header.Phis[at] = new(outer, new Dictionary<int, int> { [pre.Id] = value, [body.Id] = input });

				var live = M68kLivenessAnalysis.Analyze(f);
				var trial = M68kInterferenceBuilder.Build(f, live);
				var colored = M68kGraphColoringAllocator.Allocate(f, trial);
				if (colored.SpilledValues.Count == 0 &&
					(!f.RequiresCalleeSaves || Saves(colored).IsSubsetOf(Saves(allocation))) &&
					Moves(trial, colored) <= Moves(graph, allocation))
				{
					liveness = live;
					instructions = M68kLivenessAnalysis.AnalyzeInstructions(f, live);
					graph = trial;
					allocation = colored;
					return;
				}
				header.Phis[at] = phi;
				pre.Instructions.RemoveRange(site + 1, chain.Count);
				code.InsertRange(start, chain);
				code[end] = use;
				return;
			}
		}
	}
}
