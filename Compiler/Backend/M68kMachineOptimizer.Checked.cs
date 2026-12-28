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
	// Retain the existing operand staging and result constraints. This
	// removes only the check, or the checked multiply helper itself when
	// both operands fit a native word multiply on every CPU.
	internal static bool RemoveProvenOverflowChecks(M68kMachineFunction f,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod> methods)
	{
		if (f.HasExceptionHandlers) return false;
		M68kIntegerRangeAnalysis? ranges = null;
		bool changed = false;
		foreach (var block in f.Blocks)
		for (int n = 0; n < block.Instructions.Count; n++)
		{
			var op = block.Instructions[n];
			if (op.SourceInstruction is not { } source || op.Uses is not [var x, var y] ||
				op.Definitions is not [var result] || f.Values[result] is not
					{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long }) continue;
			bool add = op.Operation == Op.Add && source.OpCode == OpCodes.Add_Ovf;
			bool unsigned = op.Operation == Op.Multiply && source.OpCode == OpCodes.Mul_Ovf_Un;
			bool helper = op.Operation == Op.Call && source.OpCode == OpCodes.Call && source.Operand is 0 &&
				op.LogicalCall is { DispatchKind: M68kMachineCallDispatchKind.Direct, ResolvedTargets: [var target] } &&
				methods.TryGetValue(target, out var method) &&
				method.DisplayName == "CopperSharp.Runtime.Integer32Arithmetic::MultiplyCheckedSigned" &&
				f.Values[x].PrecoloredRegister == M68kRegister.D0 &&
				f.Values[y].PrecoloredRegister == M68kRegister.D1 &&
				f.Values[result].PrecoloredRegister == M68kRegister.D0;
			// A synthesized helper may already have been lowered to a
			// checked product. Run the same signed range proof in either form.
			bool signed = op.Operation == Op.Multiply && source.OpCode == OpCodes.Mul_Ovf;
			if (!add && !unsigned && !signed && !helper) continue;
			ranges ??= new(f);
			if (ranges.Get(x) is not { } a || ranges.Get(y) is not { } b) continue;
			if (add)
			{
				if (a.Minimum < int.MinValue || b.Minimum < int.MinValue ||
					a.Maximum > int.MaxValue || b.Maximum > int.MaxValue ||
					a.Minimum + b.Minimum < int.MinValue || a.Maximum + b.Maximum > int.MaxValue) continue;
			}
			else if (unsigned)
			{
				if (!a.IsUnsignedWord || !b.IsUnsignedWord) continue;
			}
			else if (!(a.IsSignedWord && b.IsSignedWord) &&
				!(a.IsUnsignedWord && b.IsUnsignedWord && a.Maximum * b.Maximum <= int.MaxValue)) continue;

			block.Instructions[n] = op with
			{
				Operation = add ? Op.Add : Op.Multiply,
				SourceInstruction = source with { OpCode = add ? OpCodes.Add : OpCodes.Mul, Operand = null },
				MayThrow = false, IsSafepoint = false, LogicalCall = null,
				MemoryEffect = M68kMachineMemoryEffect.None, ExactMemoryAccesses = [],
				Clobbers = M68kRegisterSet.None
			};
			changed = true;
			// A later checked add can now use the proven product range.
			if (!add) ranges = null;
		}
		return changed;
	}
}
