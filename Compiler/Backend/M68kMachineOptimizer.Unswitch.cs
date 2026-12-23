/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Move the existing guard, without cloning work or adding a comparison.
	// When disabled, the only observable loop state must be the initial state.
	private static void UnswitchGuardedLoop(M68kMachineFunction f, MutableStatistics statistics)
	{
		if (f.HasExceptionHandlers || f.Blocks is not [var entry, var guard, var work, var step, var head, var exit] ||
			entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 ||
			!entry.Successors.SequenceEqual([head.Id]) || !head.Successors.SequenceEqual([guard.Id, exit.Id]) ||
			!guard.Successors.SequenceEqual([step.Id, work.Id]) || !work.Successors.SequenceEqual([step.Id]) ||
			!step.Successors.SequenceEqual([head.Id]) || exit.Successors.Count != 0 || exit.Phis.Count > 1 ||
			entry.Instructions.LastOrDefault() is not { Operation: Op.Branch } jump ||
			f.Blocks.Any(b => b.StartIlOffset == jump.IlOffset) ||
			guard.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch, Uses: [var flag],
				BranchCondition: null, SourceInstruction.OpCode: var test } branch ||
			test != OpCodes.Brfalse && test != OpCodes.Brfalse_S && test != OpCodes.Brtrue && test != OpCodes.Brtrue_S ||
			head.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch, Uses: [var index, var bound],
				BranchCondition: null, SourceInstruction.OpCode: var less } ||
			less != OpCodes.Blt_Un && less != OpCodes.Blt_Un_S && less != OpCodes.Blt && less != OpCodes.Blt_S ||
			!guard.Instructions.SkipLast(1).All(PlainCopy) || !head.Instructions.SkipLast(1).All(PlainCopy) ||
			!step.Instructions.All(i => PlainCopy(i) || i.Operation == Op.Add && IsPlainInteger(f, i)) ||
			!IsPlainBranch(branch) || !IsPlainBranch(head.Instructions[^1])) return;

		bool PlainCopy(M68kMachineInstruction op) => op.Operation == Op.Copy &&
			op.Uses is [var input] && op.Definitions is [var output] &&
			(op.MemoryEffect == M68kMachineMemoryEffect.None ||
			 op.MemoryEffect == M68kMachineMemoryEffect.Write && f.LocalHomes.Count == 0 &&
			 op.SourceInstruction?.OpCode is { } store && (store == OpCodes.Stloc || store == OpCodes.Stloc_S ||
				store == OpCodes.Stloc_0 || store == OpCodes.Stloc_1 || store == OpCodes.Stloc_2 || store == OpCodes.Stloc_3)) &&
			!op.MayThrow && !op.IsSafepoint && !op.TransportsManagedByrefOwner && op.LogicalCall == null &&
			op.Clobbers.IsEmpty && !op.ProducesConditionCodes && !op.ConsumesConditionCodes &&
			f.Values[input].Kind == CilStackValueKind.Int32 && f.Values[output].Kind == CilStackValueKind.Int32 &&
			f.Values[input].PrecoloredRegister == null && f.Values[output].PrecoloredRegister == null;
		static bool IsPlainBranch(M68kMachineInstruction op) => !op.IsSafepoint && !op.MayThrow &&
			op.MemoryEffect == M68kMachineMemoryEffect.None && !op.ConsumesConditionCodes &&
			op.LogicalCall == null && op.Clobbers.IsEmpty && op.ExactMemoryAccesses.IsDefaultOrEmpty;

		var initial = entry.Instructions.SelectMany(i => i.Definitions).ToHashSet();
		var aliases = new Dictionary<int, int>();
		foreach (var block in f.Blocks)
		{
			foreach (var p in block.Phis)
				if (p.Inputs.Count == 1) aliases[p.Definition] = p.Inputs.Values.Single();
			foreach (var op in block.Instructions)
				if (PlainCopy(op)) aliases[op.Definitions[0]] = op.Uses[0];
		}
		int Root(int id) => Resolve(aliases, id);
		int invariant = Root(flag);
		if (!initial.Contains(invariant) || !initial.Contains(Root(bound))) return;

		// Prove termination even for the largest unsigned bound. A zero
		// start and unit step reach the exclusive bound without wrapping.
		var counter = head.Phis.SingleOrDefault(p => p.Definition == Root(index));
		if (counter == null || !Literal(counter.Inputs[entry.Id], 0)) return;
		var add = step.Instructions.SingleOrDefault(i => i.Definitions.Contains(Root(counter.Inputs[step.Id])));
		if (add is not { Operation: Op.Add, Uses: [var old, var one] } || !Literal(one, 1)) return;
		var carried = step.Phis.SingleOrDefault(p => p.Definition == Root(old));
		if (carried == null || carried.Inputs.Values.Any(v => Root(v) != counter.Definition)) return;
		bool Literal(int id, ulong bits) => entry.Instructions.Any(i => i.Operation == Op.Constant &&
			i.Definitions.Contains(Root(id)) && i.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } c && c.Bits == bits);

		var local = exit.Phis.Select(p => p.Definition).Concat(exit.Instructions.SelectMany(i => i.Definitions)).ToHashSet();
		if (exit.Instructions.SelectMany(i => i.Uses).Any(v => !local.Contains(v) && !initial.Contains(v))) return;
		var bypass = new Dictionary<int, int>();
		foreach (var p in exit.Phis)
		{
			var value = head.Phis.SingleOrDefault(h => h.Definition == p.Inputs[head.Id]);
			if (value == null) return;
			var next = step.Phis.SingleOrDefault(s => s.Definition == Root(value.Inputs[step.Id]));
			if (next == null || Root(next.Inputs[guard.Id]) != value.Definition) return;
			bypass[p.Definition] = value.Inputs[entry.Id];
		}

		var forward = new M68kMachineBlock(f.Blocks.Max(b => b.Id) + 1, jump.IlOffset);
		forward.Instructions.Add(jump);
		f.Blocks.Insert(1, forward);
		entry.Instructions[^1] = branch with
		{
			Uses = [invariant], SourceInstruction = branch.SourceInstruction! with { Operand = exit.StartIlOffset }
		};
		entry.Successors.Clear();
		entry.Successors.AddRange([exit.Id, forward.Id]);
		forward.Predecessors.Add(entry.Id);
		forward.Successors.Add(head.Id);
		head.Predecessors[head.Predecessors.IndexOf(entry.Id)] = forward.Id;
		for (int n = 0; n < head.Phis.Count; n++)
		{
			var p = head.Phis[n];
			var inputs = new Dictionary<int, int>(p.Inputs);
			inputs[forward.Id] = inputs[entry.Id];
			inputs.Remove(entry.Id);
			head.Phis[n] = p with { Inputs = inputs };
		}
		exit.Predecessors.Add(entry.Id);
		for (int n = 0; n < exit.Phis.Count; n++)
		{
			var p = exit.Phis[n];
			exit.Phis[n] = p with { Inputs = new Dictionary<int, int>(p.Inputs) { [entry.Id] = bypass[p.Definition] } };
		}
		guard.Instructions.RemoveAt(guard.Instructions.Count - 1);
		guard.Successors.Remove(step.Id);
		RemovePredecessor(step, guard.Id);
		f.SynchronizeNormalEdges();
		RemoveDeadInstructions(f, statistics);
		CleanControlFlow(f, statistics);
		RemoveUnreferencedValues(f);
	}
}
