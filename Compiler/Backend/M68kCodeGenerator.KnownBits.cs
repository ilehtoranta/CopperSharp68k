/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly record struct KnownBits(uint Zero, uint One);

	// After coloring, an identity mask can disappear without extending any
	// live interval when its input and result already occupy the same Dn.
	private void RemoveKnownMasks(M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		if (f.HasExceptionHandlers || allocated.Allocation.SpilledValues.Count != 0 ||
			!f.Blocks.Any(b => b.Instructions.Any(i => i.Operation is Op.And or Op.Or))) return;
		var registers = allocated.Allocation.Registers;
		var defs = f.Blocks.SelectMany(b => b.Instructions).Where(i => i.Definitions.Length == 1)
			.ToDictionary(i => i.Definitions[0]);
		var phis = f.Blocks.SelectMany(b => b.Phis).ToDictionary(p => p.Definition);
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		var facts = new Dictionary<int, KnownBits>();
		foreach (var op in defs.Values)
		{
			if (op.Operation is not (Op.And or Op.Or) || !M68kMachineOptimizer.IsPlainInteger(f, op) ||
				_allocatedSuppressedInstructions.Contains(op.Id)) continue;
			int input = op.Uses[0], mask = op.Uses[1];
			if (!Literal(mask)) (input, mask) = (mask, input);
			if (!Literal(mask) || counts.GetValueOrDefault(mask) != 1 ||
				registers[input].Register > M68kRegister.D7 || registers[input] != registers[op.Definitions[0]] ||
				_allocatedSuppressedInstructions.Contains(defs[mask].Id)) continue;
			var bits = Get(input);
			uint value = Get(mask).One;
			if (op.Operation == Op.And ? (~value & ~bits.Zero) != 0 : (value & ~bits.One) != 0) continue;
			_allocatedSuppressedInstructions.Add(defs[mask].Id);
			_allocatedSuppressedInstructions.Add(op.Id);
		}

		bool Literal(int id) => defs.TryGetValue(id, out var op) && op.Operation == Op.Constant &&
			M68kMachineOptimizer.IsPlainInteger(f, op);

		KnownBits Get(int id, int depth = 0)
		{
			if (facts.TryGetValue(id, out var known)) return known;
			if (depth >= 48 || f.Values[id] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
				return default;
			facts[id] = default; // A cyclic input contributes no proof.
			return facts[id] = Compute(id, depth + 1);
		}

		KnownBits Compute(int id, int depth)
		{
			if (phis.TryGetValue(id, out var phi) && phi.Inputs.Count > 0)
			{
				uint zero = uint.MaxValue, one = uint.MaxValue;
				foreach (int input in phi.Inputs.Values)
				{
					var incoming = Get(input, depth);
					zero &= incoming.Zero;
					one &= incoming.One;
				}
				return new(zero, one);
			}
			if (!defs.TryGetValue(id, out var op)) return default;
			if (op is { Operation: Op.Shift, Uses: [var src], Immediate: int n, SourceInstruction.OpCode: var shift }
				&& n is > 0 and < 32)
			{
				var x = Get(src, depth);
				if (shift == OpCodes.Shl) return new(~(~x.Zero << n), x.One << n);
				if (shift == OpCodes.Shr_Un) return new(~(~x.Zero >> n), x.One >> n);
			}
			if (!M68kMachineOptimizer.IsPlainInteger(f, op)) return default;
			if (op.Operation == Op.Constant && op.ConstantValue is { } literal)
			{
				uint value = unchecked((uint)literal.Bits);
				return new(~value, value);
			}
			if (op.Operation == Op.Copy) return Get(op.Uses[0], depth);
			if (op.Operation is not (Op.And or Op.Or or Op.Xor)) return default;
			var a = Get(op.Uses[0], depth);
			var b = Get(op.Uses[1], depth);
			return op.Operation switch
			{
				Op.And => new(a.Zero | b.Zero, a.One & b.One),
				Op.Or => new(a.Zero & b.Zero, a.One | b.One),
				_ => new((a.Zero & b.Zero) | (a.One & b.One), (a.One & b.Zero) | (a.Zero & b.One))
			};
		}
	}
}
