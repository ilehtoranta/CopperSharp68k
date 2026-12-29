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

	// For (byte)(x op a) op b, the inner mask affects only the low
	// byte. Compose on zero and on the widest possible unsigned
	// input to the second operation. Preserve the conversion and the
	// lifetime of x. Reject checked or signed truncations and shared uses.
	private static bool FoldTruncatedMasks(M68kMachineFunction function, MutableStatistics statistics)
	{
		Dictionary<int, int>? uses = null;
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			if (block.IsExceptionEntry || block.ActiveExceptionRegionIds.Count != 0) continue;
			var code = block.Instructions;
			for (int i = 2; i + 2 < code.Count; i++)
			{
				var truncate = code[i];
				if (truncate is not { Operation: Op.Convert, SourceInstruction.OpCode: var op,
						Definitions: [var narrowed], Uses: [var inner], MayThrow: false,
						IsSafepoint: false, LogicalCall: null, Clobbers.IsEmpty: true,
						ProducesConditionCodes: false, ConsumesConditionCodes: false, SpillSlotIndex: null,
						MemoryEffect: M68kMachineMemoryEffect.None, SourceInstruction.IsVolatile: false } ||
					op != OpCodes.Conv_U1 && op != OpCodes.Conv_U2) continue;
				var first = code[i - 1];
				var last = code[i + 2];
				if (first is not { Operation: Op.And or Op.Or or Op.Xor, Definitions: [var p], Uses: [var x, var a] } ||
					last is not { Operation: Op.And or Op.Or or Op.Xor, Uses: [var q, var b] } ||
					p != inner || q != narrowed || !CanSubstitute(function, inner, x) ||
					!IsPlainInteger(function, first, allowNarrow: true) ||
					!IsPlainInteger(function, last, allowNarrow: true) ||
					!Constant(code[i - 2], a, out int left) || !Constant(code[i + 1], b, out int right)) continue;

				uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
				if (uses[x] != 1 || uses[inner] != 1 || uses[narrowed] != 1 || uses[a] != 1 || uses[b] != 1) continue;
				int mask = op == OpCodes.Conv_U1 ? 255 : 65535;
				int observed = function.Values[last.Definitions[0]].Width switch
				{
					M68kMachineValueWidth.Byte => 255,
					M68kMachineValueWidth.Word => 65535,
					_ => -1
				};
				// Let demanded-bit elimination remove a redundant last
				// operation before changing the earlier, cheaper literal.
				if ((observed & mask) != mask ||
					(last.Operation == Op.And ? (right & mask) == mask : (right & observed) == 0) ||
					!MergeMasks(first.Operation, left, last.Operation, right, mask, out var kind, out int value)) continue;
				if (kind == Op.Constant)
					code[i + 2] = AsConstant(last, M68kMachineConstant.Int32(value));
				else
				{
					if (kind == Op.And && value == mask) continue;
					if (i >= 3 && code[i - 3] is { Operation: Op.Copy, Definitions: [var copy], Uses: [var source] } &&
						copy == x && uses[source] != 1)
					{
						// AND clears the high bits itself. Reuse an already shared
						// full-width input if every needed bit survived the copy.
						// In loops the new literal can cost a saved register.
						if (kind != Op.And || block.LoopDepth != 0 ||
							!IsPlainInteger(function, code[i - 3], allowNarrow: true) ||
							function.Values[x].Width == M68kMachineValueWidth.Byte && value > 255 ||
							function.Values[source].Width != M68kMachineValueWidth.Long ||
							!CanSubstitute(function, last.Definitions[0], source)) continue;
						last = last with { Uses = [source, b] };
					}
					else
					{
						// AND ignores every zero-filled bit. Retain a signed
						// MOVEQ mask when truncating it would need a long literal.
						if (kind == Op.And && right is >= -128 and < 0 && value == (right & mask))
							value = right;
						code[i] = truncate with { Uses = [x] };
					}
					code[i + 1] = AsConstant(code[i + 1], M68kMachineConstant.Int32(value));
					code[i + 2] = AsLogical(last, kind);
				}
				statistics.ConstantsFolded++;
				changed = true;
			}
		}
		return changed;

		bool Constant(M68kMachineInstruction op, int id, out int value)
		{
			value = 0;
			if (op.Operation != Op.Constant || !IsPlainInteger(function, op) || op.Definitions[0] != id) return false;
			value = unchecked((int)op.ConstantValue!.Value.Bits);
			return true;
		}
	}

	private static M68kMachineInstruction AsLogical(M68kMachineInstruction op, Op kind) => op with
	{
		Operation = kind,
		SourceInstruction = op.SourceInstruction is { } source
			? source with { OpCode = kind switch { Op.And => OpCodes.And, Op.Or => OpCodes.Or, _ => OpCodes.Xor } }
			: null
	};

	private static bool MergeMasks(Op first, int left, Op last, int right, int mask, out Op kind, out int value)
	{
		int zero = Apply(last, Apply(first, 0, left) & mask, right);
		int ones = Apply(last, Apply(first, mask, left) & mask, right);
		if (zero == ones) (kind, value) = (Op.Constant, zero);
		else if (zero == 0) (kind, value) = (Op.And, ones);
		else if (ones == (mask | zero)) (kind, value) = (Op.Or, zero);
		else if ((zero ^ ones) == mask) (kind, value) = (Op.Xor, zero);
		else { kind = default; value = 0; return false; }
		return true;

		static int Apply(Op kind, int value, int mask) => kind switch
		{
			Op.And => value & mask, Op.Or => value | mask, _ => value ^ mask
		};
	}

	private static bool ReassociateIntegerExpressions(M68kMachineFunction function, MutableStatistics statistics)
	{
		Dictionary<int, int>? uses = null;
		var positions = new Dictionary<int, int>();
		var aliases = new Dictionary<int, int>();
		bool changed = FoldTruncatedMasks(function, statistics);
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
						else if (inner.Operation is Op.And or Op.Or or Op.Xor && outer.Operation is Op.And or Op.Or or Op.Xor)
						{
							if (!MergeMasks(inner.Operation, a, outer.Operation, b, -1, out Op kind, out combined)) continue;
							if (kind == Op.Constant)
							{
								code[n] = AsConstant(outer, M68kMachineConstant.Int32(combined));
								statistics.ConstantsFolded++;
								changed = true;
								break;
							}
							outer = AsLogical(outer, kind);
						}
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
