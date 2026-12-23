/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Two accumulators can consume the same sample even if SSA produced
	// separate expressions. Reuse it only when final allocation has already
	// put both results in the same register, with all three registers intact.
	private void ReuseAccumulatorSamples(M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		if (f.HasExceptionHandlers || allocated.Allocation.SpilledValues.Count != 0) return;
		Dictionary<int, int>? sources = null;
		var registers = allocated.Allocation.Registers;
		M68kRegister Reg(int id) => registers[id].Register;
		foreach (var block in f.Blocks)
		{
			if (block.LoopDepth == 0) continue;
			var code = block.Instructions;
			for (int n = 0; n + 3 < code.Count; n++)
			{
				var first = code[n];
				if (first.Operation is not (Op.Add or Op.Subtract or Op.Xor) ||
					!Plain(first) || first.Uses is not [var x, var y]) continue;
				var a = Reg(x);
				var b = Reg(y);
				var sample = Reg(first.Definitions[0]);
				if (a > M68kRegister.D7 || b > M68kRegister.D7 || sample > M68kRegister.D7 ||
					sample == a || sample == b) continue;
				int i = n + 1;
				if (!Update(code[i++], sample, out var acc)) continue;
				if (acc == a || acc == b) continue;
				while (i < code.Count && code[i] is { Operation: Op.Copy, Uses: [var src], Definitions: [var dst] } copy &&
					f.Values[src].Kind == CilStackValueKind.Int32 && f.Values[dst].Kind == CilStackValueKind.Int32 &&
					copy.Clobbers.IsEmpty && !copy.MayThrow && Reg(src) == Reg(dst)) i++;
				if (i + 1 >= code.Count || code[i].Operation != first.Operation ||
					!Plain(code[i]) || code[i].Uses is not [var u, var v] ||
					!SameInput(x, u) || !SameInput(y, v) || Reg(u) != a || Reg(v) != b || Reg(code[i].Definitions[0]) != sample ||
					!Update(code[i + 1], sample, out var other) || other == acc) continue;
				_allocatedSuppressedInstructions.Add(code[i].Id);
			}
		}

		bool SameInput(int x, int y)
		{
			if (x == y) return true;
			sources ??= f.Blocks.SelectMany(b => b.Instructions)
				.Where(op => op.Operation == Op.Copy && M68kMachineOptimizer.IsPlainInteger(f, op))
				.ToDictionary(op => op.Definitions[0], op => op.Uses[0]);
			return sources.GetValueOrDefault(x, x) == sources.GetValueOrDefault(y, y);
		}

		bool Plain(M68kMachineInstruction op) => !_allocatedSuppressedInstructions.Contains(op.Id) &&
			M68kMachineOptimizer.IsPlainInteger(f, op);

		bool Update(M68kMachineInstruction op, M68kRegister sample, out M68kRegister accumulator)
		{
			accumulator = default;
			if (op.Operation is not (Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or) ||
				!Plain(op) || op.Uses is not [var left, var right] || Reg(right) != sample) return false;
			accumulator = Reg(left);
			return accumulator <= M68kRegister.D7 && accumulator != sample && Reg(op.Definitions[0]) == accumulator;
		}
	}
}
