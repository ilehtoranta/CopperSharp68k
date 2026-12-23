/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// After coloring, an identity mask can disappear without extending any
	// live interval when its input and result already occupy the same Dn.
	private void RemoveKnownMasks(M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		if (f.HasExceptionHandlers || allocated.Allocation.SpilledValues.Count != 0 ||
			!f.Blocks.Any(b => b.Instructions.Any(i => i.Operation is Op.And or Op.Or))) return;
		var registers = allocated.Allocation.Registers;
		var analysis = new M68kKnownBits(f);
		var defs = analysis.Definitions;
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		foreach (var op in defs.Values)
		{
			if (op.Operation is not (Op.And or Op.Or) || !M68kMachineOptimizer.IsPlainInteger(f, op) ||
				_allocatedSuppressedInstructions.Contains(op.Id)) continue;
			int input = op.Uses[0], mask = op.Uses[1];
			if (!Literal(mask)) (input, mask) = (mask, input);
			if (!Literal(mask) || counts.GetValueOrDefault(mask) != 1 ||
				registers[input].Register > M68kRegister.D7 || registers[input] != registers[op.Definitions[0]] ||
				_allocatedSuppressedInstructions.Contains(defs[mask].Id)) continue;
			var bits = analysis.Get(input);
			uint value = analysis.Get(mask).One;
			if (op.Operation == Op.And ? (~value & ~bits.Zero) != 0 : (value & ~bits.One) != 0) continue;
			_allocatedSuppressedInstructions.Add(defs[mask].Id);
			_allocatedSuppressedInstructions.Add(op.Id);
		}

		bool Literal(int id) => defs.TryGetValue(id, out var op) && op.Operation == Op.Constant &&
			M68kMachineOptimizer.IsPlainInteger(f, op);
	}
}
