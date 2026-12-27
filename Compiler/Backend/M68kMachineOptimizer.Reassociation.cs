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
	// Restrict both algebra and reordering to ordinary longword SSA operations.
	// A checked CIL opcode is a boundary even before lowering adds MayThrow.
	internal static bool IsPlainInteger(M68kMachineFunction function, M68kMachineInstruction op,
		bool allowNarrow = false, bool allowD0Input = false)
	{
		if (op.Operation is not (Op.Copy or Op.Constant or Op.Add or Op.Subtract or Op.And or Op.Or or Op.Xor) ||
			op.Definitions is not [var result] || op.MayThrow || op.IsSafepoint ||
			op.ProducesConditionCodes || op.ConsumesConditionCodes || !op.Clobbers.IsEmpty ||
			op.RequiresLiveCallerFrame || op.TransportsManagedByrefOwner || op.LogicalCall != null ||
			op.ManagedByrefProjection != M68kManagedByrefProjection.None || op.SpillSlotIndex != null ||
			op.MemoryEffect != M68kMachineMemoryEffect.None || !op.ExactMemoryAccesses.IsDefaultOrEmpty ||
			op.SourceInstruction?.IsVolatile == true || op.Immediate != null || !op.AllowCopyCoalescing ||
			!Scalar(result)) return false;
		var code = op.SourceInstruction?.OpCode;
		if (code == OpCodes.Add_Ovf || code == OpCodes.Add_Ovf_Un ||
			code == OpCodes.Sub_Ovf || code == OpCodes.Sub_Ovf_Un) return false;
		foreach (int input in op.Uses)
			if (!Scalar(input, allowD0Input)) return false;
		return op.Operation switch
		{
			Op.Copy => op.Uses.Length == 1,
			Op.Constant => op.Uses.Length == 0 && op.ConstantValue is { Kind: M68kMachineConstantKind.Int32 },
			_ => op.Uses.Length == 2
		};

		bool Scalar(int id, bool allowD0 = false) => function.Values[id] is
			{ Kind: var kind, Width: var width, IsGcReference: false,
			  PrecoloredRegister: var assigned, IsSpillTemporary: false } &&
			(assigned == null || allowD0 && assigned == M68kRegister.D0) && !function.ManagedByrefTypes.ContainsKey(id) &&
			(kind == CilStackValueKind.Int32 && width == M68kMachineValueWidth.Long ||
			 allowNarrow && IsBitInteger(kind) && width is M68kMachineValueWidth.Long or
				 M68kMachineValueWidth.Word or M68kMachineValueWidth.Byte);
	}

	private static bool ReassociateIntegerExpressions(M68kMachineFunction function, MutableStatistics statistics)
	{
		Dictionary<int, int>? uses = null;
		var positions = new Dictionary<int, int>();
		var aliases = new Dictionary<int, int>();
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			if (block.IsExceptionEntry || block.ActiveExceptionRegionIds.Count != 0) continue;
			positions.Clear();
			aliases.Clear();
			var code = block.Instructions;
			for (int n = 0; n < code.Count; n++)
			{
				var outer = code[n];
				if (!IsPlainInteger(function, outer))
				{
					positions.Clear();
					aliases.Clear();
					continue;
				}
				int dest = outer.Definitions[0];
				positions[dest] = n;
				if (outer.Operation == Op.Copy) aliases[dest] = Root(outer.Uses[0]);
				if (outer.Uses.Length != 2) continue;
				for (int side = 0; side < (outer.Operation == Op.Subtract ? 1 : 2); side++)
				{
					int partial = outer.Uses[side], other = outer.Uses[1 - side];
					if (!positions.TryGetValue(partial, out int at) || code[at].Uses.Length != 2) continue;
					var inner = code[at];
					uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
					if (uses[partial] != 1) continue;
					int x = inner.Uses[0], y = inner.Uses[1];
					if (inner.Operation != Op.Subtract && (Root(x) == Root(other) || Constant(x, out _)))
						(x, y) = (y, x);
					var pair = (inner.Operation, outer.Operation);
					if (Root(y) == Root(other) && pair is (Op.Add, Op.Subtract) or
						(Op.Subtract, Op.Add) or (Op.Xor, Op.Xor))
					{
						code[n] = AsCopy(outer, x);
						aliases[dest] = Root(x);
					}
					else
					{
						if (!Constant(y, out int a) || !Constant(other, out int b) ||
							uses[y] != 1 && uses[other] != 1) continue;
						int combined;
						if (inner.Operation is Op.Add or Op.Subtract && outer.Operation is Op.Add or Op.Subtract)
						{
							combined = unchecked((inner.Operation == Op.Add ? a : -a) +
								(outer.Operation == Op.Add ? b : -b));
							bool subtract = combined is >= -8 and < 0;
							if (subtract) combined = -combined;
							outer = outer with
							{
								Operation = subtract ? Op.Subtract : Op.Add,
								SourceInstruction = outer.SourceInstruction is { } source
									? source with { OpCode = subtract ? OpCodes.Sub : OpCodes.Add } : null
							};
						}
						else if (pair is (Op.And, Op.And)) combined = a & b;
						else if (pair is (Op.Or, Op.Or)) combined = a | b;
						else if (pair is (Op.Xor, Op.Xor)) combined = a ^ b;
						else continue;

						// Reuse the private intermediate as the new literal. The
						// original constants may still have users on other paths.
						code[at] = AsConstant(inner, M68kMachineConstant.Int32(combined));
						code[n] = outer with { Uses = [x, partial] };
					}
					statistics.ConstantsFolded++;
					changed = true;
					break;
				}
			}

			bool Constant(int id, out int value)
			{
				value = 0;
				if (!positions.TryGetValue(id, out int pos) || code[pos].Operation != Op.Constant) return false;
				value = unchecked((int)code[pos].ConstantValue!.Value.Bits);
				return true;
			}
		}
		return changed;

		int Root(int id) => aliases.GetValueOrDefault(id, id);
	}
}
