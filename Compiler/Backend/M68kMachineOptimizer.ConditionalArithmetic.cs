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
	// Distribute a final operation through a two-way choice only when
	// at least one path loses an operation. The common operand already
	// reaches the join, so evaluating it earlier cannot extend its life.
	private static bool FoldCancelledArm(M68kMachineFunction f, MutableStatistics statistics)
	{
		if (f.Blocks is not [var entry, var first, var second, var join] || !CanFoldCount(f) ||
			entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 ||
			first.Predecessors is not [var a] || second.Predecessors is not [var b] ||
			a != entry.Id || b != entry.Id || first.Successors is not [var c] ||
			second.Successors is not [var d] || c != join.Id || d != join.Id ||
			join.Predecessors.Count != 2 || join.Phis is not [var phi] ||
			join.Instructions is not [var combine, { Operation: Op.Return, Uses: [var returned] }] ||
			combine.Operation is not (Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or) ||
			combine.Definitions is not [var result] || result != returned ||
			!IsPlainInteger(f, combine) || combine.Uses is not [var left, var right]) return false;
		bool reverse = right == phi.Definition;
		int common = reverse ? left : right;
		if ((!reverse && left != phi.Definition) ||
			!entry.Instructions.Exists(op => op.Definitions.Contains(common)) ||
			!CanSubstitute(f, result, phi.Definition)) return false;
		var uses = M68kConditionFlowOptimizer.BuildUseCounts(f);
		var aliases = new Dictionary<int, int>();
		foreach (var block in f.Blocks)
		foreach (var op in block.Instructions)
			if (op.Operation == Op.Copy && IsPlainInteger(f, op))
				aliases[op.Definitions[0]] = Root(op.Uses[0]);

		int basis = Root(common);
		if (!Arm(first, out int i, out int x) || !Arm(second, out int j, out int y) ||
			x < 0 && y < 0) return false;
		join.Instructions.RemoveAt(0);
		statistics.InstructionsRemoved++;
		join.Phis[0] = new(result, new Dictionary<int, int>
		{
			[first.Id] = Emit(first, i, x),
			[second.Id] = Emit(second, j, y)
		});
		if (x >= 0 && y < 0) SkipForwardingArm(first, x);
		else if (x < 0 && y >= 0) SkipForwardingArm(second, y);
		return true;

		// If cancellation left a path containing only plain copies,
		// the original entry value can flow directly into the join.
		void SkipForwardingArm(M68kMachineBlock arm, int value)
		{
			if (arm.Instructions.Any(op => op.Definitions.Any(id => uses.GetValueOrDefault(id) > 1)) ||
				entry.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
					Uses.Length: 1, SourceInstruction: { } source, BranchCondition: null } branch ||
				entry.Successors.Count != 2 || arm.Phis.Count != 0 ||
				arm.Instructions.Any(op => op.Operation != Op.Branch &&
					(op.Operation != Op.Copy || !IsPlainInteger(f, op))) ||
				!CanSubstitute(f, result, Root(value)) ||
				!entry.Instructions.Exists(op => op.Definitions.Contains(Root(value)))) return;
			bool whenTrue = source.OpCode == OpCodes.Brtrue || source.OpCode == OpCodes.Brtrue_S;
			if (!whenTrue && source.OpCode != OpCodes.Brfalse && source.OpCode != OpCodes.Brfalse_S) return;
			if (entry.Successors[0] != arm.Id) whenTrue = !whenTrue;
			entry.Instructions[^1] = branch with
			{
				SourceInstruction = new CilInstruction(branch.IlOffset,
					whenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, join.StartIlOffset, source.NextOffset)
			};
			var previous = join.Phis[0];
			var inputs = previous.Inputs.ToDictionary(p => p.Key, p => p.Value);
			inputs.Remove(arm.Id);
			inputs[entry.Id] = Root(value);
			join.Phis[0] = previous with { Inputs = inputs };
			entry.Successors.Remove(arm.Id);
			entry.Successors.Insert(0, join.Id);
			join.Predecessors.Add(entry.Id);
			statistics.InstructionsRemoved += arm.Instructions.Count;
			statistics.BlocksRemoved++;
			f.RemoveBlocks(new HashSet<int> { arm.Id });
		}

		int Root(int id) => aliases.GetValueOrDefault(id, id);

		bool Arm(M68kMachineBlock block, out int index, out int value)
		{
			value = -1;
			index = block.Instructions.Count - 1;
			if (index >= 0 && block.Instructions[index].Operation == Op.Branch) index--;
			if (index < 0 || !phi.Inputs.TryGetValue(block.Id, out int input) ||
				uses.GetValueOrDefault(input) != 1) return false;
			var op = block.Instructions[index];
			if (op.Definitions is not [var output] || output != input ||
				!IsPlainInteger(f, op) || op.Uses is not [var m, var n]) return false;
			bool sameLeft = Root(m) == basis, sameRight = Root(n) == basis;
			if (!sameLeft && !sameRight) return true;
			// (a + b) - a, (a ^ b) ^ a, (b - a) + a, a - (a - b).
			if (combine.Operation == Op.Subtract && !reverse && op.Operation == Op.Add ||
				combine.Operation == Op.Xor && op.Operation == Op.Xor)
				value = sameLeft ? n : m;
			else if (combine.Operation == Op.Add && op.Operation == Op.Subtract && sameRight)
				value = m;
			else if (combine.Operation == Op.Subtract && reverse && op.Operation == Op.Subtract && sameLeft)
				value = n;
			else if (combine.Operation == op.Operation && op.Operation is Op.And or Op.Or)
				value = input;
			return value < 0 || CanSubstitute(f, result, value);
		}

		int Emit(M68kMachineBlock block, int index, int value)
		{
			int input = phi.Inputs[block.Id];
			if (value >= 0)
			{
				if (value != input)
				{
					block.Instructions.RemoveAt(index);
					statistics.InstructionsRemoved++;
				}
				return value;
			}
			statistics.InstructionsRemoved--;
			block.Instructions.Insert(index + 1, combine with
			{
				Uses = reverse ? [common, input] : [input, common],
				Definitions = [phi.Definition]
			});
			return phi.Definition;
		}
	}

	// Move x +/- phi(0, k) onto the nonzero edge. The other edge
	// forwards x unchanged and no register has to hold the selected k.
	private static bool FoldConditionalArithmetic(M68kMachineFunction f, MutableStatistics statistics)
	{
		if (f.HasExceptionHandlers || !f.Blocks.Any(b => b.Predecessors.Count == 2 && b.Phis.Count != 0))
			return false;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		foreach (var join in f.Blocks)
		{
			if (join.LoopDepth != 0 || join.Predecessors is not [var a, var b] || a == b ||
				join.Instructions.FirstOrDefault() is not { Operation: Op.Add or Op.Subtract,
					Uses: [var basis, var choice], Definitions: [var result] } arithmetic ||
				!IsPlainInteger(f, arithmetic) || counts.GetValueOrDefault(choice) != 1) continue;
			int at = join.Phis.FindIndex(p => p.Definition == choice);
			if (at < 0 || !CanSubstitute(f, result, choice) || !CanSubstitute(f, result, basis)) continue;
			var phi = join.Phis[at];
			if (!Tail(blocks[a], phi.Inputs[a], out var first) ||
				!Tail(blocks[b], phi.Inputs[b], out var second) || first.ConstantValue == second.ConstantValue) continue;
			if (first.ConstantValue is { Bits: 0 }) (a, b) = (b, a);
			else if (second.ConstantValue is not { Bits: 0 }) continue;
			var input = join.Phis.Find(p => p.Definition == basis);
			int active = input?.Inputs[a] ?? basis, passive = input?.Inputs[b] ?? basis;
			if (!CanSubstitute(f, basis, active) || !CanSubstitute(f, basis, passive)) continue;
			var arm = blocks[a];
			var literal = first.ConstantValue is { Bits: 0 } ? second : first;
			arm.Instructions.Insert(arm.Instructions.IndexOf(literal) + 1, arithmetic with
			{
				IlOffset = literal.IlOffset, Uses = [active, phi.Inputs[a]], Definitions = [choice]
			});
			blocks[b].Instructions.Remove(first.ConstantValue is { Bits: 0 } ? first : second);
			statistics.InstructionsRemoved++;
			join.Instructions.RemoveAt(0);
			join.Phis[at] = new(result, new Dictionary<int, int> { [a] = choice, [b] = passive });
			return true;
		}
		return false;

		bool Tail(M68kMachineBlock block, int value, out M68kMachineInstruction op)
		{
			int n = block.Instructions.Count - 1;
			if (n >= 0 && block.Instructions[n].Operation == Op.Branch) n--;
			op = n >= 0 ? block.Instructions[n] : null!;
			return n >= 0 && block.Successors.Count == 1 && block.LoopDepth == 0 &&
				op.Operation == Op.Constant && op.Definitions is [var id] && id == value &&
				IsPlainInteger(f, op) && counts.GetValueOrDefault(value) == 1 &&
				op.ConstantValue is { } c && c.TryGetIntegral(out var k) && k is >= -8 and <= 8;
		}
	}
}
