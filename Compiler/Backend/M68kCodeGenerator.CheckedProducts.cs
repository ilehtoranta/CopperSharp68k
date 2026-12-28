/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Numerics;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// The 68000 software product needs D2 and D3. Keep the helper
	// boundary if those clobbers could displace a live caller value.
	private static bool HasLiveAcrossProduct(M68kMachineFunction function)
	{
		var products = function.Blocks.SelectMany(static b => b.Instructions)
			.Where(static op => op.SourceInstruction?.OpCode == OpCodes.Mul_Ovf &&
				op.Operation == M68kMachineOperation.Multiply);
		var live = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		return products.Any(op => live.LiveAfter[op.Id].Overlaps(live.LiveBefore[op.Id]));
	}

	// Keep the call's IL offset and operand order. Count explicit calls
	// to the same verified body too. Two short sites can share a local
	// catch and eliminate the helper and its exception dispatch together.
	private (CilMethod? Caller, int Offset, int? Second) FindCheckedProductSite(IReadOnlyList<CilMethod> methods)
	{
		if (_memoryManagement != M68kMemoryManagement.None || !methods.Any(static m =>
			m.DisplayName == "CopperSharp.Runtime.Integer32Arithmetic::MultiplyCheckedSigned")) return default;
		(CilMethod? Caller, int Offset, int? Second) site = default;
		foreach (var caller in methods)
		foreach (var op in caller.Instructions)
		{
			if ((!IsCallInstruction(op) && op.OpCode != OpCodes.Ldftn && op.OpCode != OpCodes.Ldvirtftn) ||
				op.Operand is not int token ||
				_module.ResolveMethodToken(token, caller, op.Offset).Definition is not { } target ||
				ReferenceEquals(SelectCheckedProductBody(target), target)) continue;
			// An address-taken or exported helper still needs its own body.
			if (op.OpCode != OpCodes.Call || _exports.Any(e => e.Method.Identity == target.Identity))
				return default;
			if (site.Caller == null)
			{
				site = (caller, op.Offset, null);
				continue;
			}
			if (!ReferenceEquals(caller, site.Caller) ||
				site.Second != null || caller.ExceptionRegions is not [var region] ||
				!region.IsCatch || region.TryOffset > site.Offset || op.Offset >= region.TryEnd ||
				region.TryEnd - region.TryOffset > 80 || !caller.Instructions.Any(i => i.Offset == region.HandlerOffset &&
					i.OpCode == OpCodes.Pop)) return default;
			site.Second = op.Offset;
		}
		return site;
	}

	// Keep the numeric helper's call boundary and normal ABI. Its checked
	// product needs neither a 64-bit temporary nor two long comparisons.
	private CilMethod SelectCheckedProductBody(CilMethod method)
	{
		if (method.ModuleName != "CopperSharp.Runtime.Managed" ||
			method.DisplayName != "CopperSharp.Runtime.Integer32Arithmetic::MultiplyCheckedSigned" ||
			method.Signature.Header.IsInstance || method.Signature.ParameterTypes is not
				[{ Kind: CilTypeKind.SignedInteger, Size: 4 }, { Kind: CilTypeKind.SignedInteger, Size: 4 }] ||
			method.Signature.ReturnType is not { Kind: CilTypeKind.SignedInteger, Size: 4 } ||
			method.ExceptionRegions.Count != 0 ||
			method.Instructions is not [var x, var sx, var y, var sy, var mul, var save,
				var a, var min, var lo, var lt, var b, var max, var hi, var le,
				var fail, var c, var truncate, var ret] ||
			x.OpCode != OpCodes.Ldarg_0 || y.OpCode != OpCodes.Ldarg_1 ||
			sx.OpCode != OpCodes.Conv_I8 || sy.OpCode != OpCodes.Conv_I8 ||
			mul.OpCode != OpCodes.Mul || save.OpCode != OpCodes.Stloc_0 ||
			a.OpCode != OpCodes.Ldloc_0 || b.OpCode != OpCodes.Ldloc_0 || c.OpCode != OpCodes.Ldloc_0 ||
			min.OpCode != OpCodes.Ldc_I4 || min.Operand is not int.MinValue || lo.OpCode != OpCodes.Conv_I8 ||
			max.OpCode != OpCodes.Ldc_I4 || max.Operand is not int.MaxValue || hi.OpCode != OpCodes.Conv_I8 ||
			lt.OpCode != OpCodes.Blt_S || !Equals(lt.Operand, fail.Offset) ||
			le.OpCode != OpCodes.Ble_S || !Equals(le.Operand, c.Offset) ||
			truncate.OpCode != OpCodes.Conv_I4 || ret.OpCode != OpCodes.Ret ||
			fail.OpCode != OpCodes.Call || fail.Operand is not int token ||
			_module.ResolveMethodToken(token, method, fail.Offset).ImportName != "intrinsic:runtime-throw-overflow")
			return method;
		return method with
		{
			Locals = [],
			Instructions = [x with { NextOffset = y.Offset }, y with { NextOffset = mul.Offset },
				mul with { OpCode = OpCodes.Mul_Ovf, NextOffset = ret.Offset }, ret]
		};
	}

	private enum WordProduct { None, Signed, Unsigned, CheckSign }

	private readonly record struct CheckedProduct(uint Factor, bool ConstantLeft,
		ConstantMultiplyPlan? Steps, WordProduct Word = WordProduct.None);

	private readonly Dictionary<int, CheckedProduct> _checkedProducts = new();

	private void PrepareCheckedProducts(M68kAllocatedFunction allocated)
	{
		_checkedProducts.Clear();
		var function = allocated.Function;
		var all = function.Blocks.SelectMany(static b => b.Instructions);
		M68kMachineInstruction[]? instructions = null;
		HashSet<int>? phiInputs = null;
		// On the 020 a small multiplier can end the software loop early.
		// Use a native product unconditionally only on the 040 and 060.
		bool native = _request.Cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
		foreach (var op in all)
		{
			if (op.Operation != M68kMachineOperation.Multiply ||
				op.SourceInstruction is not { OpCode: var code } ||
				(code != OpCodes.Mul_Ovf && code != OpCodes.Mul_Ovf_Un) ||
				op.Uses.Length != 2 || op.Definitions is not [var product] ||
				function.Values[product].Kind is CilStackValueKind.Float32 or CilStackValueKind.Float64) continue;

			bool signed = code == OpCodes.Mul_Ovf;
			if (signed)
			{
				var left = function.Values[op.Uses[0]].Kind;
				var right = function.Values[op.Uses[1]].Kind;
				var word = (left, right) switch
				{
					(CilStackValueKind.UnsignedWord, CilStackValueKind.UnsignedWord) => WordProduct.CheckSign,
					(CilStackValueKind.SignedWord or CilStackValueKind.SignedByte,
						CilStackValueKind.SignedWord or CilStackValueKind.SignedByte) => WordProduct.Signed,
					(CilStackValueKind.UnsignedByte, CilStackValueKind.UnsignedWord or CilStackValueKind.UnsignedByte)
						or (CilStackValueKind.UnsignedWord, CilStackValueKind.UnsignedByte) => WordProduct.Unsigned,
					_ => WordProduct.None
				};
				if (word != WordProduct.None)
				{
					_checkedProducts.Add(op.Id, new(0, false, null, word));
					continue;
				}
			}
			if (function.Values[product].Width != M68kMachineValueWidth.Long) continue;
			// A multiply with a zero multiplier exits the software loop early.
			// Keep that bound when the unknown input is already in D1.
			for (int operand = 1; operand >= 0; operand--)
			{
				int value = op.Uses[operand];
				if (!IsAllocatedScalarIntegerConstant(function, value) ||
					!TryGetAllocatedConstant(function, value, out int constant)) continue;
				uint factor = unchecked((uint)constant);
				ConstantMultiplyPlan? steps = null;
				if (signed)
				{
					uint magnitude = (uint)Math.Abs((long)constant);
					// A register count or an extra move plus negation costs
					// more than MULS.L on the 040 and 060.
					if (native && constant < -1 && (operand == 0 || magnitude > 256)) continue;
					if (magnitude > 1 && !BitOperations.IsPow2(magnitude))
					{
						if (_request.Cpu != M68kCpuTarget.M68000) continue;
						var plan = SelectConstantMultiplyPlan((int)magnitude);
						if (plan.EncodedBytes <= (magnitude <= ushort.MaxValue ? 20 : 16)) steps = plan;
					}
				}
				else if (factor == 0 || native && factor > 2 &&
					(factor <= 127 || operand == 0 || !BitOperations.IsPow2(factor))) continue;
				else if (!BitOperations.IsPow2(factor))
				{
					// With a variable multiplier, zero and one take only
					// one trip through the software loop. Keep only a
					// short shift/add pair or a mask on this path.
					if (operand == 0 && factor > int.MaxValue && (factor & 0xFFFF) == 0) continue;
					if (factor <= int.MaxValue)
					{
						var plan = SelectConstantMultiplyPlan(constant, _request.Cpu == M68kCpuTarget.M68000);
						if (operand == 0 && (plan.EncodedBytes > 8 ||
							_request.Cpu == M68kCpuTarget.M68000 && plan.Cycles > 34)) continue;
						if (plan.EncodedBytes <= (_request.Cpu == M68kCpuTarget.M68000 ? 16 : 12)) steps = plan;
						if (steps == null && factor <= 127 && _request.Cpu == M68kCpuTarget.M68000) continue;
					}
				}

				instructions ??= all.ToArray();
				phiInputs ??= function.Blocks.SelectMany(static b => b.Phis)
					.SelectMany(static phi => phi.Inputs.Values).ToHashSet();
				if (op.Uses[0] == op.Uses[1] ||
					!TryCollectExclusiveConstantChain(instructions, value, op, out var chain) ||
					chain.Any(part => part.Definitions is not [var id] || phiInputs.Contains(id) ||
						function.Values[id].Width != M68kMachineValueWidth.Long)) continue;
				_checkedProducts.Add(op.Id, new(factor, operand == 0, steps));
				foreach (var part in chain)
				{
					_allocatedSuppressedInstructions.Add(part.Id);
					_allocatedFoldedCopyConstants.Remove(part.Id);
				}
				break;
			}
		}
	}

	private void EmitCheckedProduct(CheckedProduct plan)
	{
		// The fixed multiply ABI stages inputs in D0/D1 and returns D0.
		// A zero factor in the plan denotes the native two-register case.
		uint factor = plan.Factor;
		string? zero = null;
		if (plan.ConstantLeft)
		{
			_assembler.EmitWord(0x2001); // MOVE.L D1,D0
			if (_request.Cpu == M68kCpuTarget.M68000 && factor >= 16 || !BitOperations.IsPow2(factor))
			{
				zero = UniqueLabel("checked-zero");
				_assembler.EmitBranch(M68kCondition.Equal, zero);
			}
		}
		if (factor == 1) return;
		var safe = UniqueLabel("checked-product");
		bool bounded = false;
		string? failed = null;
		if (factor == 0)
		{
			_assembler.EmitWord(0x4C01); // MULU.L D1,D0
			_assembler.EmitWord(0);
			_assembler.EmitBranch(M68kCondition.OverflowClear, safe);
		}
		else if (factor is 256 or 65536)
		{
			// A byte or word rotation moves every overflow bit into a
			// testable low field. If that field is zero, D0 is the result.
			_assembler.EmitWord(factor == 256 ? (ushort)0xE198 : (ushort)0x4840); // ROL.L #8,D0 or SWAP D0
			_assembler.EmitWord(factor == 256 ? (ushort)0x4A00 : (ushort)0x4A40); // TST.B/W D0
			_assembler.EmitBranch(M68kCondition.Equal, safe);
		}
		else if (factor is 2 or 4)
		{
			if (factor == 4)
			{
				failed = UniqueLabel("checked-scale-overflow");
				_assembler.EmitWord(0xD080); // ADD.L D0,D0
				_assembler.EmitBranch(M68kCondition.CarrySet, failed);
			}
			_assembler.EmitWord(0xD080); // ADD.L D0,D0
			_assembler.EmitBranch(M68kCondition.CarryClear, safe);
		}
		else
		{
			uint limit = uint.MaxValue / factor;
			if (limit <= 127)
			{
				EmitAllocatedImmediate((int)limit, M68kRegister.D1);
				_assembler.EmitWord(0xB081); // CMP.L D1,D0
			}
			else
			{
				_assembler.EmitWord(0x0C80); // CMPI.L #limit,D0
				_assembler.EmitLong(limit);
			}
			_assembler.EmitBranch(M68kCondition.LowerOrSame, safe);
			bounded = true;
		}

		EmitExceptionRaise(reason: 4, hasException: false, alternate: failed);
		_assembler.Mark(safe);
		if (bounded) EmitBoundedProduct(plan);
		if (zero != null) _assembler.Mark(zero);
	}

	private void EmitBoundedProduct(CheckedProduct plan, bool signed = false)
	{
		uint factor = plan.Factor;
		if (BitOperations.IsPow2(factor))
		{
			// The guard proved every bit that would wrap is zero.
			int shift = BitOperations.TrailingZeroCount(factor);
			if (shift <= 8)
			{
				EmitImmediateShift(OpCodes.Shl, 4, shift);
				return;
			}
			int rotate = shift - 32;
			if (shift < 24)
			{
				_assembler.EmitWord(0x4840); // SWAP D0
				rotate = shift - 16;
			}
			if (rotate != 0)
				_assembler.EmitWord((ushort)((rotate < 0 ? 0xE098 : 0xE198) | ((Math.Abs(rotate) & 7) << 9)));
		}
		else if (plan.Steps is { } steps)
		{
			if (signed || !plan.ConstantLeft || uint.MaxValue / factor <= 127)
				_assembler.EmitWord(0x2200); // MOVE.L D0,D1
			EmitMultiplySteps(M68kRegister.D1, M68kRegister.D0, steps);
		}
		else if ((factor & 0xFFFF) == 0)
		{
			_assembler.EmitWord(0xC0FC); // MULU.W #high,D0
			_assembler.EmitWord((ushort)(factor >> 16));
			_assembler.EmitWord(0x4840); // SWAP D0
		}
		else if (factor > int.MaxValue)
		{
			// Only inputs zero and one pass the guard.
			_assembler.EmitWord(0x4480); // NEG.L D0
			_assembler.EmitWord(0x0280); // ANDI.L #factor,D0
			_assembler.EmitLong(factor);
		}
		else if (_request.Cpu == M68kCpuTarget.M68020)
		{
			EmitAllocatedImmediate((int)factor, M68kRegister.D1);
			_assembler.EmitWord(0x4C01); // MULU.L D1,D0
			_assembler.EmitWord(0);
		}
		else
		{
			// For an unsigned result the guard bounds the high product
			// to a word. A negative multiplicand needs explicit truncation.
			_assembler.EmitWord(0x2200); // MOVE.L D0,D1
			var zero = signed ? UniqueLabel("checked-zero") : null;
			if (zero != null) _assembler.EmitBranch(M68kCondition.Equal, zero);
			if (factor <= ushort.MaxValue) _assembler.EmitWord(0x4841); // SWAP D1
			_assembler.EmitWord(0xC2FC); // MULU.W #high,D1
			_assembler.EmitWord((ushort)(factor <= ushort.MaxValue ? factor : factor >> 16));
			_assembler.EmitWord(0x4841); // SWAP D1
			if (signed) _assembler.EmitWord(0x4241); // CLR.W D1
			_assembler.EmitWord(0xC0FC); // MULU.W #low,D0
			_assembler.EmitWord(unchecked((ushort)factor));
			_assembler.EmitWord(0xD081); // ADD.L D1,D0
			if (zero != null) _assembler.Mark(zero);
		}
	}

	private void EmitCheckedSignedScale(CheckedProduct product)
	{
		if (product.Word != WordProduct.None)
		{
			_assembler.EmitWord(product.Word == WordProduct.Signed ? (ushort)0xC1C1 : (ushort)0xC0C1);
			if (product.Word == WordProduct.CheckSign)
			{
				// Two unsigned words cannot wrap 32 bits. Bit 31 is the
				// entire signed overflow test, even when only a byte is used.
				var fits = UniqueLabel("checked-word-product");
				_assembler.EmitBranch(M68kCondition.Plus, fits);
				EmitExceptionRaise(reason: 4, hasException: false);
				_assembler.Mark(fits);
			}
			return;
		}
		int factor = unchecked((int)product.Factor);
		if (factor == 0)
		{
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			return;
		}
		if (product.ConstantLeft) _assembler.EmitWord(0x2001); // MOVE.L D1,D0
		if (factor == 1) return;
		var safe = UniqueLabel("checked-signed-scale");
		uint magnitude = (uint)Math.Abs((long)factor);
		if (BitOperations.IsPow2(magnitude) || factor is -3 or 3 or 5 or 9)
		{
			bool addInput = !BitOperations.IsPow2(magnitude);
			if (addInput && !product.ConstantLeft) _assembler.EmitWord(0x2200); // MOVE.L D0,D1
			// ASL reports every change of sign, even if the final sign
			// matches the input. NEG of Int32.MinValue also overflows
			// every following nonzero shift.
			int count = BitOperations.Log2(magnitude);
			if (factor < 0) _assembler.EmitWord(0x4480); // NEG.L D0
			if (count == 1) _assembler.EmitWord(0xD080); // ADD.L D0,D0
			else if (count is >= 2 and <= 8)
				_assembler.EmitWord((ushort)(0xE180 | (count & 7) << 9)); // ASL.L #count,D0
			else if (count > 8)
			{
				EmitAllocatedImmediate(count, M68kRegister.D1);
				_assembler.EmitWord(0xE3A0); // ASL.L D1,D0
			}
			string? failed = null;
			if (addInput)
			{
				failed = UniqueLabel("checked-scale-overflow");
				_assembler.EmitBranch(M68kCondition.OverflowSet, failed);
				_assembler.EmitWord(factor < 0 ? (ushort)0x9081 : (ushort)0xD081); // SUB/ADD.L D1,D0
			}
			_assembler.EmitBranch(M68kCondition.OverflowClear, safe);
			EmitExceptionRaise(reason: 4, hasException: false, alternate: failed);
			_assembler.Mark(safe);
			return;
		}

		// Map the exact signed interval to [0,high-low] with wrapping
		// addition. The single unsigned comparison covers both tails.
		int low = (factor > 0 ? int.MinValue : int.MaxValue) / factor;
		int high = (factor > 0 ? int.MaxValue : int.MinValue) / factor;
		EmitAllocatedImmediate(-low, M68kRegister.D1);
		_assembler.EmitWord(0xD280); // ADD.L D0,D1
		_assembler.EmitWord(0x0C81); // CMPI.L #span,D1
		_assembler.EmitLong((uint)(high - low));
		_assembler.EmitBranch(M68kCondition.LowerOrSame, safe);
		EmitExceptionRaise(reason: 4, hasException: false);
		_assembler.Mark(safe);

		if (product.Steps != null || magnitude <= ushort.MaxValue)
		{
			EmitBoundedProduct(product with { Factor = magnitude }, signed: true);
			if (factor < 0) _assembler.EmitWord(0x4480); // NEG.L D0
		}
		else
		{
			// The input now fits a signed word. Treat the low half as
			// signed and compensate its sign bit in the high coefficient.
			_assembler.EmitWord(0x2200); // MOVE.L D0,D1
			_assembler.EmitWord(0xC3FC); // MULS.W #high,D1
			_assembler.EmitWord(unchecked((ushort)(((long)factor + 0x8000) >> 16)));
			_assembler.EmitWord(0x4841); // SWAP D1
			_assembler.EmitWord(0x4241); // CLR.W D1
			_assembler.EmitWord(0xC1FC); // MULS.W #low,D0
			_assembler.EmitWord(unchecked((ushort)factor));
			_assembler.EmitWord(0xD081); // ADD.L D1,D0
		}
	}

	private void EmitCheckedSignedProduct()
	{
		var done = UniqueLabel("checked-signed-product");
		string? overflow = null;
		if (_request.Cpu != M68kCpuTarget.M68000)
		{
			_assembler.EmitWord(0x4C01); // MULS.L D1,D0
			_assembler.EmitWord(0x0800);
			_assembler.EmitBranch(M68kCondition.OverflowClear, done);
		}
		else
		{
			var left = UniqueLabel("checked-left-magnitude");
			var right = UniqueLabel("checked-right-magnitude");
			var small = UniqueLabel("checked-word-factor");
			var combine = UniqueLabel("checked-combine");
			var check = UniqueLabel("checked-sign");
			overflow = UniqueLabel("checked-signed-overflow");

			// D2 retains the result sign. The unsigned magnitudes also
			// represent abs(Int32.MinValue) exactly.
			_assembler.EmitWord(0x2400); // MOVE.L D0,D2
			_assembler.EmitBranch(M68kCondition.Plus, left);
			_assembler.EmitWord(0x4480); // NEG.L D0
			_assembler.Mark(left);
			_assembler.EmitWord(0xB382); // EOR.L D1,D2
			_assembler.EmitWord(0x4A81); // TST.L D1
			_assembler.EmitBranch(M68kCondition.Plus, right);
			_assembler.EmitWord(0x4481); // NEG.L D1
			_assembler.Mark(right);

			// At least one factor must fit a word. Put it in D1.
			_assembler.EmitWord(0x7601); // MOVEQ #1,D3
			_assembler.EmitWord(0x4843); // SWAP D3
			_assembler.EmitWord(0xB283); // CMP.L D3,D1
			_assembler.EmitBranch(M68kCondition.CarrySet, small);
			_assembler.EmitWord(0xC141); // EXG D0,D1
			_assembler.EmitWord(0xB283); // CMP.L D3,D1
			_assembler.EmitBranch(M68kCondition.CarryClear, overflow);
			_assembler.Mark(small);

			_assembler.EmitWord(0x2600); // MOVE.L D0,D3
			_assembler.EmitWord(0xC0C1); // MULU.W D1,D0
			_assembler.EmitWord(0x4243); // CLR.W D3
			_assembler.EmitWord(0x4843); // SWAP D3
			_assembler.EmitBranch(M68kCondition.Equal, combine);
			_assembler.EmitWord(0xC6C1); // MULU.W D1,D3
			_assembler.EmitWord(0x4843); // SWAP D3
			_assembler.EmitWord(0x4A43); // TST.W D3
			_assembler.EmitBranch(M68kCondition.NotEqual, overflow);
			_assembler.Mark(combine);
			_assembler.EmitWord(0xD083); // ADD.L D3,D0
			_assembler.EmitBranch(M68kCondition.CarrySet, overflow);
			_assembler.EmitBranch(M68kCondition.Equal, done);

			// A nonzero product must have the sign of the original XOR.
			// Negation leaves $80000000 negative, as required for MinValue.
			_assembler.EmitWord(0x4A82); // TST.L D2
			_assembler.EmitBranch(M68kCondition.Plus, check);
			_assembler.EmitWord(0x4480); // NEG.L D0
			_assembler.Mark(check);
			_assembler.EmitWord(0xB182); // EOR.L D0,D2
			_assembler.EmitBranch(M68kCondition.Plus, done);
		}

		EmitExceptionRaise(reason: 4, hasException: false, alternate: overflow);
		_assembler.Mark(done);
	}

	private void EmitAllocatedCheckedUnsignedMultiply()
	{
		var loop = UniqueLabel("checked-unsigned-multiply-loop");
		var skipAdd = UniqueLabel("checked-unsigned-multiply-skip-add");
		var done = UniqueLabel("checked-unsigned-multiply-done");
		var overflow = UniqueLabel("checked-unsigned-multiply-overflow");

		_assembler.EmitWord(0x7400); // MOVEQ #0,D2 accumulator
		_assembler.Mark(loop);
		_assembler.EmitWord(0xE289); // LSR.L #1,D1
		_assembler.EmitBranch(M68kCondition.CarryClear, skipAdd);
		_assembler.EmitWord(0xD480); // ADD.L D0,D2
		_assembler.EmitBranch(M68kCondition.CarrySet, overflow);
		_assembler.EmitWord(0x4A81); // TST.L D1
		_assembler.Mark(skipAdd); // LSR already set Z on the no-add path.
		_assembler.EmitBranch(M68kCondition.Equal, done);
		_assembler.EmitWord(0xD080); // ADD.L D0,D0 (shift left)
		_assembler.EmitBranch(M68kCondition.CarryClear, loop);
		_assembler.Mark(overflow);
		EmitExceptionRaise(reason: 4, hasException: false);
		_assembler.Mark(done);
		_assembler.EmitWord(0x2002); // MOVE.L D2,D0
	}
}
