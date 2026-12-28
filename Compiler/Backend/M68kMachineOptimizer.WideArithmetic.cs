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
	// Keep the incoming form available until allocation can compare
	// spills, reloads, frame size and the registers saved by the callee.
	internal static M68kMachineFunction? SelectWideArithmetic(M68kMachineFunction f, M68kCpuTarget cpu)
	{
		if (!f.Blocks.Any(b => b.Instructions.Any(op => op.Operation is Op.Convert or Op.Multiply &&
			op.Uses.Length != 0 && f.Values[op.Uses[0]].Kind == CilStackValueKind.Int64))) return null;

		M68kMachineFunction? original = null;
		ShareWideProducts(f, ref original);
		NarrowTruncatedArithmetic(f, cpu, ref original);
		SelectWideProducts(f, cpu, ref original);
		CollapseWideShiftWindows(f, ref original);
		SelectShiftWindows(f, ref original);
		if (original != null)
		{
			var statistics = new MutableStatistics();
			SimplifyCopiesAndPhis(f, statistics);
			FoldConstantsAndIdentities(f, statistics);
			CleanAfterModuleRewrite(f);
		}
		return original;
	}

	// Unchecked arithmetic commutes with truncation modulo 2^32. Only
	// narrow private, single-use trees ending in an explicit truncation.
	// Loads, wide arguments and checked operations retain their full width.
	private static void NarrowTruncatedArithmetic(M68kMachineFunction f, M68kCpuTarget cpu,
		ref M68kMachineFunction? original)
	{
		Dictionary<int, int>? uses = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (!code.Any(op => op.Operation == Op.Convert && op.Uses is [var input] &&
				f.Values[input].Kind == CilStackValueKind.Int64)) continue;
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(f);
			var defs = new Dictionary<int, int>();
			var plan = new List<int>();
			for (int n = 0; n < code.Count; n++)
			{
				var narrow = code[n];
				if (narrow.Definitions is [var d]) defs.Add(d, n);
				if (narrow is not { Operation: Op.Convert, Uses: [var tree], Definitions: [var result],
						SourceInstruction: { } source } || !PureArithmeticValue(narrow) ||
					f.Values[tree].Kind != CilStackValueKind.Int64) continue;
				var conv = source.OpCode;
				bool full = conv == OpCodes.Conv_I || conv == OpCodes.Conv_U ||
					conv == OpCodes.Conv_I4 || conv == OpCodes.Conv_U4;
				if (full ? !OrdinaryLong(f, result) : conv != OpCodes.Conv_I1 && conv != OpCodes.Conv_U1 &&
					conv != OpCodes.Conv_I2 && conv != OpCodes.Conv_U2) continue;
				plan.Clear();
				if (!Visit(tree, 0) || !plan.Any(i => code[i].Operation is not (Op.Copy or Op.Constant or Op.Convert)))
					continue;

				original ??= f.CopyForAllocation();
				plan.Reverse();
				foreach (int index in plan)
				{
					var op = code[index];
					int id = op.Definitions[0];
					var prior = f.Values[id];
					// The wide product starts its second pair at D2.
					// The scalar multiply takes that operand in D1.
					var next = prior.PrecoloredRegister == M68kRegister.D2 ? M68kRegister.D1 : prior.PrecoloredRegister;
					f.Values[id] = prior with
					{
						Kind = CilStackValueKind.Int32, Width = M68kMachineValueWidth.Long, PrecoloredRegister = next,
						AllowedRegisters = next is { } fixedReg ? M68kRegisterSet.From(fixedReg) : M68kRegisterSet.Data
					};
					code[index] = op.Operation switch
					{
						Op.Constant => AsConstant(op, M68kMachineConstant.Int32(unchecked((int)op.ConstantValue!.Value.Bits))),
						Op.Convert => AsCopy(op, op.Uses[0]),
						Op.Copy when f.Values[op.Uses[0]].Kind == CilStackValueKind.Int64 => op with
						{
							Operation = Op.Convert,
							SourceInstruction = new CilInstruction(op.IlOffset, OpCodes.Conv_I4, null, op.IlOffset)
						},
						Op.Shift when op.Immediate == null => op with { Operation = Op.ShiftLeftLow32,
							Clobbers = M68kRegisterSet.From(M68kRegister.D0) },
						Op.Shift when op.Immediate >= 32 => AsConstant(op, M68kMachineConstant.Int32(0)),
						Op.Shift => op with { Clobbers = M68kRegisterSet.From(M68kRegister.D0) },
						Op.Multiply => op with { Clobbers = cpu == M68kCpuTarget.M68000
							? M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1, M68kRegister.D2, M68kRegister.D3)
							: M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1) },
						_ => op
					};
				}
				if (full) code[n] = AsCopy(narrow, tree);
			}

			bool Visit(int id, int depth)
			{
				if (depth >= 24 || uses.GetValueOrDefault(id) != 1 || !defs.TryGetValue(id, out int index) ||
					f.Values[id] is not { Kind: CilStackValueKind.Int64, Width: M68kMachineValueWidth.LongPair,
						IsGcReference: false, IsSpillTemporary: false, PrecoloredRegister: null or M68kRegister.D0 or M68kRegister.D2 } ||
					f.ManagedByrefTypes.ContainsKey(id)) return false;
				var op = code[index];
				if (!PureArithmeticValue(op)) return false;
				plan.Add(index);
				var il = op.SourceInstruction?.OpCode;
				return op.Operation switch
				{
					Op.Convert => (il == OpCodes.Conv_I8 || il == OpCodes.Conv_U8) &&
						op.Uses is [var input] && OrdinaryLong(f, input),
					Op.Constant => op.ConstantValue is { Kind: M68kMachineConstantKind.Int64 },
					Op.Copy => op.Uses is [var from] && Copy(from),
					Op.Multiply => il == OpCodes.Mul && op.Uses is [var first, var second] &&
						f.Values[id].PrecoloredRegister == M68kRegister.D0 &&
						f.Values[first].PrecoloredRegister == M68kRegister.D0 &&
						f.Values[second].PrecoloredRegister == M68kRegister.D2 &&
						Visit(first, depth + 1) && Visit(second, depth + 1),
					Op.Add => il == OpCodes.Add && Binary(),
					Op.Subtract => il == OpCodes.Sub && Binary(),
					Op.And or Op.Or or Op.Xor => Binary(),
					Op.Negate or Op.Not => op.Uses is [var operand] && Visit(operand, depth + 1),
					Op.Shift => il == OpCodes.Shl && (op.Immediate is >= 0 and < 64 &&
						op.Uses is [var value] && Visit(value, depth + 1) ||
						op.Immediate == null && op.Uses is [var left, var count] &&
						f.Values[id].PrecoloredRegister == M68kRegister.D0 &&
						f.Values[left].PrecoloredRegister == M68kRegister.D0 &&
						f.Values[count] is { Width: M68kMachineValueWidth.Long, PrecoloredRegister: M68kRegister.D2 } &&
						Visit(left, depth + 1)),
					_ => false
				};
				bool Copy(int from)
				{
					int keep = plan.Count;
					if (Visit(from, depth + 1)) return true;
					plan.RemoveRange(keep, plan.Count - keep);
					// When an existing fixed input move reads a true wide
					// value, take only its low half. Leave its producer intact.
					return f.Values[id].PrecoloredRegister != null && f.Values[from] is
						{ Kind: CilStackValueKind.Int64, Width: M68kMachineValueWidth.LongPair };
				}
				bool Binary() => op.Uses is [var x, var y] && Visit(x, depth + 1) && Visit(y, depth + 1);
			}
		}
	}

	// Observing bits q..q+31 of a shifted, widened Int32 never reaches
	// above bit 63 for q <= 32. The original widening decides the sign
	// fill. The later right shift's signedness cannot affect this window.
	private static void CollapseWideShiftWindows(M68kMachineFunction f, ref M68kMachineFunction? original)
	{
		Dictionary<int, int>? uses = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (!code.Any(op => op.Operation == Op.Shift && op.Immediate is >= 1 and <= 63 &&
				op.Definitions is [var d] && f.Values[d].Kind == CilStackValueKind.Int64)) continue;
			var defs = code.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(f);
			for (int n = 0; n < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.Convert, Uses: [var tree], Definitions: [var result],
						SourceInstruction: { } source } narrow || !PureArithmeticValue(narrow) ||
					source.OpCode != OpCodes.Conv_I && source.OpCode != OpCodes.Conv_U &&
					source.OpCode != OpCodes.Conv_I4 && source.OpCode != OpCodes.Conv_U4 ||
					!OrdinaryLong(f, result) || f.Values[result].AllowedRegisters.Overlaps(M68kRegisterSet.Address) ||
					Root(tree) is not { Operation: Op.Shift, Uses: [var shifted], Immediate: int right, SourceInstruction: { } down } ||
					right is < 1 or > 63 || down.OpCode != OpCodes.Shr && down.OpCode != OpCodes.Shr_Un) continue;
				int left = 0;
				var input = Root(shifted);
				if (input is { Operation: Op.Shift, Uses: [var before], Immediate: int count } &&
					count is >= 0 and < 64 && input.SourceInstruction?.OpCode == OpCodes.Shl)
				{
					left = count;
					input = Root(before);
				}
				if (right >= 32 && (right > 32 && (left != 0 || down.OpCode == OpCodes.Shr_Un) || input?.Operation != Op.Convert))
				{
					// Only the upper longword survives. Leave the producer
					// intact, bypassing its fixed shift input copy.
					if (defs.TryGetValue(shifted, out var copy) && copy is { Operation: Op.Copy, Uses: [var other] } &&
						PureArithmeticValue(copy) && f.Values[other].Kind == CilStackValueKind.Int64)
						shifted = other;
					original ??= f.CopyForAllocation();
					code[n] = narrow with { Operation = Op.ExtractUpperLong, Uses = [shifted],
						Immediate = right - 32, SourceInstruction = down };
					continue;
				}
				if (input is not { Operation: Op.Convert, Uses: [var value], SourceInstruction: { } widen } ||
					widen.OpCode != OpCodes.Conv_I8 && widen.OpCode != OpCodes.Conv_U8 || !OrdinaryLong(f, value)) continue;

				int move = left - right;
				bool signed = widen.OpCode == OpCodes.Conv_I8;
				original ??= f.CopyForAllocation();
				code[n] = move switch
				{
					0 => AsCopy(narrow, value),
					>= 32 => AsConstant(narrow, M68kMachineConstant.Int32(0)),
					<= -32 when !signed => AsConstant(narrow, M68kMachineConstant.Int32(0)),
					_ => narrow with
					{
						Operation = Op.Shift, Uses = [value], Immediate = Math.Min(31, Math.Abs(move)),
						SourceInstruction = source with { OpCode = move > 0 ? OpCodes.Shl :
							signed ? OpCodes.Shr : OpCodes.Shr_Un }
					}
				};
			}

			M68kMachineInstruction? Root(int id)
			{
				for (int depth = 0; depth < 16 && uses.GetValueOrDefault(id) == 1 &&
					defs.TryGetValue(id, out var op) && PureArithmeticValue(op) &&
					f.Values[id] is { Kind: CilStackValueKind.Int64, Width: M68kMachineValueWidth.LongPair }; depth++)
				{
					if (op.Operation != Op.Copy || op.Uses is not [var input]) return op;
					id = input;
				}
				return null;
			}
		}
	}

	// After collapsing shift pairs, specialize any remaining single-use
	// right shift whose consumer discards the upper longword.
	private static void SelectShiftWindows(M68kMachineFunction f, ref M68kMachineFunction? original)
	{
		Dictionary<int, int>? uses = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			for (int n = 2; n < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.Convert, Uses: [var tree], Definitions: [var result],
						SourceInstruction: { } source } narrow || !PureArithmeticValue(narrow) ||
					source.OpCode != OpCodes.Conv_I && source.OpCode != OpCodes.Conv_U &&
					source.OpCode != OpCodes.Conv_I4 && source.OpCode != OpCodes.Conv_U4 ||
					!OrdinaryLong(f, result) || code[n - 1] is not { Operation: Op.Copy, Uses: [var pair],
						Definitions: [var id] } copy || id != tree || !PureArithmeticValue(copy) ||
					code[n - 2] is not { Operation: Op.Shift, Definitions: [var dest], SourceInstruction: { } right } shift ||
					pair != dest || !PureArithmeticValue(shift) || right.OpCode != OpCodes.Shr && right.OpCode != OpCodes.Shr_Un ||
					f.Values[tree] is not { Kind: CilStackValueKind.Int64, PrecoloredRegister: null } ||
					f.Values[dest] is not { Width: M68kMachineValueWidth.LongPair, PrecoloredRegister: M68kRegister.D0 } ||
					shift.Uses.Length == 0 || f.Values[shift.Uses[0]] is not { Kind: CilStackValueKind.Int64,
						PrecoloredRegister: M68kRegister.D0 }) continue;
				if (shift.Immediate is int k ? k is < 4 or > 31 || shift.Uses.Length != 1 :
					shift.Uses is not [_, var count] || f.Values[count].PrecoloredRegister != M68kRegister.D2) continue;
				uses ??= M68kConditionFlowOptimizer.BuildUseCounts(f);
				if (uses.GetValueOrDefault(tree) != 1 || uses.GetValueOrDefault(dest) != 1) continue;
				if (shift.Immediate != null && HasZeroHigh(shift.Uses[0], n - 3)) continue;
				original ??= f.CopyForAllocation();
				var reg = shift.Immediate is null or 8 or 16 ? M68kRegister.D1 : M68kRegister.D0;
				f.Values[dest] = f.Values[dest] with
				{
					Kind = CilStackValueKind.Int32, Width = M68kMachineValueWidth.Long,
					PrecoloredRegister = reg, AllowedRegisters = M68kRegisterSet.From(reg)
				};
				f.Values[tree] = f.Values[tree] with
				{
					Kind = CilStackValueKind.Int32, Width = M68kMachineValueWidth.Long,
					AllowedRegisters = M68kRegisterSet.Data
				};
				// Preserve the variable shift's register constraints. Moving a live
				// addend into D3 can lengthen the zero and small count paths.
				var scratch = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1);
				code[n - 2] = shift with { Operation = Op.ExtractShiftWindow,
					Clobbers = shift.Immediate == null ? shift.Clobbers : scratch };
				code[n] = AsCopy(narrow, tree);
			}
			// The scalar logical shift is cheaper when the high
			// half already vanishes in late known-zero propagation.
			bool HasZeroHigh(int id, int start)
			{
				for (int i = start; i >= 0; i--)
				{
					var op = code[i];
					if (op.Definitions is not [var d] || d != id) continue;
					if (op is not { Operation: Op.Copy, Uses: [var next] })
						return op is { Operation: Op.MultiplyWordPair, Immediate: 0 };
					id = next;
				}
				return false;
			}
		}
	}

	private static bool OrdinaryLong(M68kMachineFunction f, int id) => f.Values[id] is
		{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false,
			PrecoloredRegister: null, IsSpillTemporary: false } && !f.ManagedByrefTypes.ContainsKey(id);

	private static bool PureArithmeticValue(M68kMachineInstruction op) => IsDeadRemovable(op) &&
		op.MemoryEffect == M68kMachineMemoryEffect.None && op.MemoryOffset == 0 &&
		op.ManagedByrefProjection == M68kManagedByrefProjection.None && op.SourceInstruction?.IsVolatile != true &&
		op.AllowCopyCoalescing && op.LogicalCall == null && op.SpillSlotIndex == null && op.ExactMemoryAccesses.IsDefaultOrEmpty;
}
