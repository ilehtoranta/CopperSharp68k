/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	private static bool FactorIntegerExpressions(M68kMachineFunction function, MutableStatistics statistics)
	{
		Dictionary<int, int>? counts = null;
		var positions = new Dictionary<int, int>();
		var copies = new Dictionary<int, int>();
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			var code = block.Instructions;
			if (block.IsExceptionEntry || block.ActiveExceptionRegionIds.Count != 0 || code.Count < 3) continue;
			positions.Clear();
			copies.Clear();
			for (int n = 0; n < code.Count; n++)
			{
				var outer = code[n];
				if (outer.Definitions is [var dest]) positions[dest] = n;
				if (outer.Operation == Op.Copy && IsPlainInteger(function, outer))
					copies[outer.Definitions[0]] = Resolve(copies, outer.Uses[0]);
				if (outer.Operation is not (Op.Add or Op.Subtract or Op.Or or Op.Xor) ||
					!IsPlainInteger(function, outer) || outer.Uses is not [var x, var y] ||
					!positions.TryGetValue(x, out int left) || !positions.TryGetValue(y, out int right) ||
					left >= right || right != n - 1) continue;

				int start;
				if (outer.Operation is Op.Or or Op.Xor)
				{
					// (a & m) ^ (b & m) => (a ^ b) & m, also for OR.
					var a = code[left];
					var b = code[right];
					if (a.Operation != Op.And || b.Operation != Op.And || !IsPlainInteger(function, a) ||
						!IsPlainInteger(function, b) || !Single(x) || !Single(y) ||
						!Common(a.Uses[0], a.Uses[1], b.Uses[0], b.Uses[1], out int i, out int j)) continue;
					start = left;
					code[right] = outer with { Definitions = a.Definitions, Uses = [a.Uses[1-i], b.Uses[1-j]] };
					code[n] = b with { Definitions = outer.Definitions, Uses = [x, b.Uses[j]] };
				}
				else
				{
					// Lowering wraps MUL and immediate SHL in fixed-register
					// copies. Keep the second bundle's register and clobber contract.
					if (left < 2 || code[left].Operation != Op.Copy || code[right].Operation != Op.Copy) continue;
					var a = code[left - 1];
					var b = code[right - 1];
					if (a.Operation != b.Operation || a.Immediate != b.Immediate) continue;
					int arity = a.Operation switch
					{
						Op.Multiply when a.SourceInstruction?.OpCode == OpCodes.Mul &&
							b.SourceInstruction?.OpCode == OpCodes.Mul && a.Immediate == null => 2,
						Op.Shift when a.SourceInstruction?.OpCode == OpCodes.Shl &&
							b.SourceInstruction?.OpCode == OpCodes.Shl && a.Immediate is > 0 and < 32 => 1,
						_ => 0
					};
					start = left - 1 - arity;
					int second = right - 1 - arity;
					if (arity == 0 || start < 0 || second <= left ||
						!Bundle(start, a, arity) || !Bundle(second, b, arity)) continue;
					int p = start, q = second;
					if (arity == 2)
					{
						if (!Common(Input(p), Input(p+1), Input(q), Input(q+1), out int i, out int j)) continue;
						p += 1 - i;
						q += 1 - j;
					}
					var combined = outer with { Definitions = code[left].Definitions, Uses = [Input(p), Input(q)] };
					code[q] = code[q] with { Uses = [x] };
					code[right] = code[right] with { Definitions = outer.Definitions };
					code.RemoveAt(n);
					code.Insert(second, combined);
				}
				code.RemoveRange(start, left - start + 1);
				statistics.InstructionsRemoved += left - start + 1;
				changed = true;
				break; // Rebuild local positions in the next optimizer round.
			}

			int Input(int index) => code[index].Uses[0];

			bool Bundle(int start, M68kMachineInstruction op, int arity)
			{
				if (op.Uses.Length != arity || op.Definitions is not [var result] ||
					code[start + arity + 1].Uses is not [var output] || output != result) return false;
				for (int k = 0; k < arity + 2; k++)
				{
					var part = code[start + k];
					if (part.Definitions is not [var id] || !Single(id) || !Scalar(id) ||
						part.MayThrow || part.IsSafepoint || part.LogicalCall != null || part.RequiresLiveCallerFrame ||
						part.ProducesConditionCodes || part.ConsumesConditionCodes || part.TransportsManagedByrefOwner ||
						part.ManagedByrefProjection != M68kManagedByrefProjection.None || part.SpillSlotIndex != null ||
						part.MemoryEffect != M68kMachineMemoryEffect.None || !part.ExactMemoryAccesses.IsDefaultOrEmpty ||
						part.SourceInstruction?.IsVolatile == true) return false;
					if (k == arity) continue;
					if (part.Operation != Op.Copy || !part.Clobbers.IsEmpty || !part.AllowCopyCoalescing ||
						part.Uses is not [var input] || !Scalar(input) ||
						k < arity && (id != op.Uses[k] || function.Values[input].PrecoloredRegister != null)) return false;
				}
				return true;
			}

			bool Common(int a, int b, int c, int d, out int i, out int j)
			{
				for (i = 0; i < 2; i++)
				for (j = 0; j < 2; j++)
				{
					int u = Resolve(copies, i == 0 ? a : b), v = Resolve(copies, j == 0 ? c : d);
					if (u == v || positions.TryGetValue(u, out int m) && positions.TryGetValue(v, out int n) &&
						code[m].Operation == Op.Constant && IsPlainInteger(function, code[m]) &&
						code[n].Operation == Op.Constant && IsPlainInteger(function, code[n]) &&
						code[m].ConstantValue == code[n].ConstantValue) return true;
				}
				j = 0;
				return false;
			}
		}
		return changed;

		bool Single(int id) => (counts ??= M68kConditionFlowOptimizer.BuildUseCounts(function)).GetValueOrDefault(id) == 1;
		bool Scalar(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false,
			  IsSpillTemporary: false } && !function.ManagedByrefTypes.ContainsKey(id);
	}
}
