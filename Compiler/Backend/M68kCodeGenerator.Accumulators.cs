/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Keep the first sample in its existing Dn. Only cross operations
	// whose complete register effects are known. A reload into that Dn
	// can disappear with the repeated expression if it has no other use.
	private M68kAllocatedFunction ReuseAccumulatorSamples(M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		if (f.HasExceptionHandlers || allocated.Allocation.SpilledValues.Count != 0) return allocated;
		Dictionary<int, int>? sources = null, counts = null;
		Dictionary<int, M68kAllocatedLocation>? revised = null;
		var registers = allocated.Allocation.Registers;
		M68kRegister Reg(int id) => (revised ?? registers)[id].Register;
		foreach (var block in f.Blocks)
		{
			if (block.LoopDepth == 0) continue;
			var code = block.Instructions;
			// A full-width multiply is lowered to two operand copies, two
			// fixed-register adapters, MUL and a result copy. The clobbers
			// belong to the multiply itself. Only reuse the surviving D0.
			(int Left, int Right)? product = null;
			for (int i = 0; i + 6 < code.Count; i++)
			{
				if (code[i + 4].Operation == Op.Multiply && Product(i) is { } pair)
				{
					if (pair == product)
						for (int j = i; j < i + 6; j++) _allocatedSuppressedInstructions.Add(code[j].Id);
					product = pair;
					i += 6;
				}
				else if (code[i] is not { Operation: Op.Copy, Uses: [var src], Definitions: [var dst] } copy ||
					Reg(src) != Reg(dst) || !copy.Clobbers.IsEmpty || copy.MayThrow ||
					f.Values[src].Kind != CilStackValueKind.Int32 || f.Values[dst].Kind != CilStackValueKind.Int32 ||
					copy.MemoryEffect is not (M68kMachineMemoryEffect.None or M68kMachineMemoryEffect.Write))
					product = null;
			}

			(int, int)? Product(int i)
			{
				for (int j = i; j < i + 6; j++)
				{
					var op = code[j];
					if (op.MayThrow || op.IsSafepoint || op.MemoryEffect != M68kMachineMemoryEffect.None ||
						op.ProducesConditionCodes || op.ConsumesConditionCodes || op.LogicalCall != null ||
						op.SpillSlotIndex != null || _allocatedSuppressedInstructions.Contains(op.Id) ||
						op.Definitions is not [var d] || f.Values[d].Kind != CilStackValueKind.Int32 ||
						(counts ??= M68kConditionFlowOptimizer.BuildUseCounts(f)).GetValueOrDefault(d) != 1) return null;
					if (j != i + 4 && (op.Operation != Op.Copy || !op.Clobbers.IsEmpty ||
						op.Uses is not [var source] || f.Values[source].Kind != CilStackValueKind.Int32)) return null;
				}
				var mul = code[i + 4];
				var result = code[i + 5].Definitions[0];
				if (mul.SourceInstruction?.OpCode != System.Reflection.Emit.OpCodes.Mul ||
					mul.Uses is not [var left, var right] || code[i + 2].Definitions[0] != left ||
					code[i + 3].Definitions[0] != right || code[i + 2].Uses[0] != code[i].Definitions[0] ||
					code[i + 3].Uses[0] != code[i + 1].Definitions[0] ||
					code[i + 5].Uses[0] != mul.Definitions[0] || Reg(mul.Definitions[0]) != M68kRegister.D0 ||
					Reg(result) != M68kRegister.D0 || !Update(code[i + 6], result, M68kRegister.D0)) return null;
				return (code[i].Uses[0], code[i + 1].Uses[0]);
			}

			for (int n = 0; n + 3 < code.Count; n++)
			{
				var first = code[n];
				if (!Expression(first) || first.Uses is not [var x, var y]) continue;
				int value = first.Definitions[0];
				var sample = Reg(value);
				if (sample > M68kRegister.D7 || !Update(code[n + 1], value, sample)) continue;
				(int Destination, int Source)? deferredCopy = null;
				for (int i = n + 2; i + 1 < code.Count; i++)
				{
					var op = code[i];
					if (op is { Operation: Op.Copy, Uses: [var src], Definitions: [var dst] } &&
						f.Values[src].Kind == CilStackValueKind.Int32 && f.Values[dst].Kind == CilStackValueKind.Int32 &&
						op.Clobbers.IsEmpty && !op.MayThrow && op.SpillSlotIndex == null &&
						op.MemoryEffect is M68kMachineMemoryEffect.None or M68kMachineMemoryEffect.Write)
					{
						if (Reg(src) == Reg(dst) || Reg(dst) != sample) continue;
						if (!Plain(op) || Reg(src) > M68kRegister.D7 ||
							(counts ??= M68kConditionFlowOptimizer.BuildUseCounts(f)).GetValueOrDefault(dst) != 1) break;
						var next = code[i + 1];
						if (deferredCopy == null && Update(next, dst, sample))
						{
							// A single-use copy immediately feeding a separate
							// accumulator can read the original data register.
							deferredCopy = (dst, src);
							i++;
							continue;
						}
						if (i + 2 >= code.Count || !next.Uses.Contains(dst) || !Repeat(next, code[i + 2])) break;
						CommitCopy();
						_allocatedSuppressedInstructions.Add(op.Id);
						_allocatedSuppressedInstructions.Add(next.Id);
						i += 2;
						continue;
					}
					if (!Expression(op)) break;
					if (Reg(op.Definitions[0]) != sample) continue;
					if (!Repeat(op, code[i + 1])) break;
					CommitCopy();
					_allocatedSuppressedInstructions.Add(op.Id);
					i++;
				}

				void CommitCopy()
				{
					if (deferredCopy is not { } pair) return;
					revised ??= new(registers);
					revised[pair.Destination] = registers[pair.Source];
					deferredCopy = null;
				}

				bool Repeat(M68kMachineInstruction op, M68kMachineInstruction consumer) =>
					op.Operation == first.Operation && Expression(op) && op.Uses is [var u, var v] &&
					Reg(op.Definitions[0]) == sample && Update(consumer, op.Definitions[0], sample) &&
					(SameInput(x, u) && SameInput(y, v) ||
					 first.Operation != Op.Subtract && SameInput(x, v) && SameInput(y, u));
			}
		}
		return revised == null ? allocated : allocated with { Allocation = allocated.Allocation with { Registers = revised } };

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

		bool Expression(M68kMachineInstruction op) => Binary(op) ||
			op is { Operation: Op.Multiply, Uses.Length: 2, Definitions: [var result],
				MayThrow: false, IsSafepoint: false, MemoryEffect: M68kMachineMemoryEffect.None,
				ProducesConditionCodes: false, ConsumesConditionCodes: false, LogicalCall: null,
				SourceInstruction.OpCode: var code } && code == System.Reflection.Emit.OpCodes.Mul &&
			op.Clobbers.IsEmpty && f.Values[result].Kind == CilStackValueKind.Int32 &&
			!_allocatedSuppressedInstructions.Contains(op.Id) && _integerArithmeticPlans.TryGetValue(op.Id, out var plan) &&
			plan.Kind is M68kIntegerArithmeticKind.SignedWordMultiply or M68kIntegerArithmeticKind.UnsignedWordMultiply;

		bool Binary(M68kMachineInstruction op) =>
			op.Operation is Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or && Plain(op) &&
			!_allocatedQuickArithmetic.ContainsKey(op.Id) && !_integerArithmeticPlans.ContainsKey(op.Id) &&
			!_allocatedOneHotCountCopies.ContainsKey(op.Id);

		bool Update(M68kMachineInstruction op, int input, M68kRegister sample) =>
			Binary(op) && op.Uses is [var left, var right] && right == input &&
			Reg(left) != sample && Reg(op.Definitions[0]) == Reg(left);
	}
}
