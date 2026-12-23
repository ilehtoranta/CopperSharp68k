/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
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
