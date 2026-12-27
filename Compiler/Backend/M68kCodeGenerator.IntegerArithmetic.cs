/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using System.Reflection.Emit;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private IReadOnlyDictionary<int, M68kIntegerArithmeticPlan> _integerArithmeticPlans =
		new Dictionary<int, M68kIntegerArithmeticPlan>();

	private readonly HashSet<int> _allocatedDivisorImmediates = [];

	private void PrepareAllocatedIntegerArithmetic(M68kAllocatedFunction allocated)
	{
		_allocatedDivisorImmediates.Clear();
		var instructions = allocated.Function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		foreach (var instruction in instructions)
		{
			_integerArithmeticPlans.TryGetValue(instruction.Id, out var plan);
			if (plan == null)
			{
				if (_request.Cpu != M68kCpuTarget.M68000 ||
					instruction.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
					instruction.Uses is not [_, var right] || instruction.Definitions.Length == 0 ||
					allocated.Function.Values[instruction.Definitions[0]].Kind != CilStackValueKind.Int32 ||
					!TryGetAllocatedConstant(allocated.Function, right, out int divisor) ||
					!CanEmitConstantDivision(divisor, IsSignedDivision(instruction))) continue;
			}
			else if (plan.Kind is M68kIntegerArithmeticKind.SignedWordMultiply or M68kIntegerArithmeticKind.UnsignedWordMultiply or
				M68kIntegerArithmeticKind.SignedRegisterWordDivision or M68kIntegerArithmeticKind.UnsignedRegisterWordDivision)
				continue;
			var constantOperand = plan?.Kind is M68kIntegerArithmeticKind.FactoredWordMultiply or
				M68kIntegerArithmeticKind.PowerOfTwoMultiply or M68kIntegerArithmeticKind.ShiftSubtractMultiply or
				M68kIntegerArithmeticKind.LogicalMaskImmediate
				? 1 - plan.SourceOperand : 1;
			if (!TryCollectExclusiveConstantChain(instructions, instruction.Uses[constantOperand], instruction, out var chain))
				continue;
			if (plan == null) _allocatedDivisorImmediates.Add(instruction.Id);
			foreach (var constant in chain)
			{
				_allocatedSuppressedInstructions.Add(constant.Id);
				_allocatedFoldedCopyConstants.Remove(constant.Id);
			}
		}
	}

	private bool TryEmitAllocatedIntegerMultiply(M68kAllocatedFunction allocated, M68kMachineInstruction instruction)
	{
		if (!_integerArithmeticPlans.TryGetValue(instruction.Id, out var plan)) return false;
		switch (plan.Kind)
		{
			case M68kIntegerArithmeticKind.PowerOfTwoMultiply:
			case M68kIntegerArithmeticKind.ShiftSubtractMultiply:
				var input = allocated.Allocation.Registers[instruction.Uses[plan.SourceOperand]].Register;
				EmitAllocatedMove(input, M68kRegister.D0, M68kMachineValueWidth.Long);
				if (plan.Kind == M68kIntegerArithmeticKind.ShiftSubtractMultiply)
				{
					EmitAllocatedMove(M68kRegister.D0, M68kRegister.D2, M68kMachineValueWidth.Long);
					EmitAllocatedShiftImmediate(M68kRegister.D2, true,
						BitOperations.TrailingZeroCount((uint)(1 - plan.Constant)));
					_assembler.EmitWord(0x9082); // SUB.L D2,D0
					return true;
				}
				int count = BitOperations.TrailingZeroCount((uint)Math.Abs((long)plan.Constant));
				if (count == 31 && _request.Cpu == M68kCpuTarget.M68000)
				{
					// Only bit zero survives. MOVEQ preserves the X bit
					// transferred by LSR, so rotate it into the sign bit.
					_assembler.EmitWord(0xE288); // LSR.L #1,D0
					_assembler.EmitWord(0x7000); // MOVEQ #0,D0
					_assembler.EmitWord(0xE290); // ROXR.L #1,D0
				}
				else if (count >= 25)
				{
					// Rotate and mask cost the same eight bytes as four shifts.
					_assembler.EmitWord((ushort)(0xE098 | (32 - count) << 9));
					_assembler.EmitWord(0x0280);
					_assembler.EmitLong(uint.MaxValue << count);
				}
				else if (!TryEmitM68000LogicalShift(OpCodes.Shl, count, M68kRegister.D0, hotLoop: false))
					EmitImmediateShift(OpCodes.Shl, 4, count);
				if (plan.Constant < 0 && plan.Constant != int.MinValue)
					_assembler.EmitWord(0x4480); // NEG.L D0
				return true;
			case M68kIntegerArithmeticKind.SignedWordMultiply:
			case M68kIntegerArithmeticKind.UnsignedWordMultiply:
				var left = allocated.Allocation.Registers[instruction.Uses[0]].Register;
				var right = allocated.Allocation.Registers[instruction.Uses[1]].Register;
				var result = allocated.Allocation.Registers[instruction.Definitions[0]].Register;
				if (result == right) (left, right) = (right, left);
				EmitAllocatedMove(left, result, M68kMachineValueWidth.Long);
				_assembler.EmitWord((ushort)((plan.Kind == M68kIntegerArithmeticKind.SignedWordMultiply
					? 0xC1C0 : 0xC0C0) | ((int)result << 9) | (int)right));
				return true;
			case M68kIntegerArithmeticKind.FactoredWordMultiply:
				var source = allocated.Allocation.Registers[instruction.Uses[plan.SourceOperand]].Register;
				EmitAllocatedMove(source, M68kRegister.D0, M68kMachineValueWidth.Long);
				_assembler.EmitWord(0xC1FC); // MULS.W #wordFactor,D0
				_assembler.EmitWord(checked((ushort)plan.WordFactor));
				EmitAllocatedMultiplyByConstant(M68kRegister.D0, M68kRegister.D2, plan.RemainingFactor);
				EmitAllocatedMove(M68kRegister.D2, M68kRegister.D0, M68kMachineValueWidth.Long);
				return true;
			default:
				return false;
		}
	}

	private bool TryEmitAllocatedIntegerDivide(M68kMachineInstruction instruction)
	{
		if (!_integerArithmeticPlans.TryGetValue(instruction.Id, out var plan)) return false;
		var remainder = instruction.Operation == M68kMachineOperation.Remainder;
		var paired = instruction.Definitions.Length == 2;
		if (plan.Constant == 1 && plan.Kind is M68kIntegerArithmeticKind.SignedPowerOfTwoDivision or
			M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision)
		{
			// Pointer differences in bytes also arrive here. The quotient
			// is already in D0. Honor the precolored secondary result on
			// each CPU, including a remainder-first pair.
			if (paired && remainder)
				EmitAllocatedMove(M68kRegister.D0, M68kRegister.D2, M68kMachineValueWidth.Long);
			if (remainder) EmitAllocatedImmediate(0, M68kRegister.D0);
			else if (paired)
				EmitAllocatedImmediate(0, _request.Cpu == M68kCpuTarget.M68000 ? M68kRegister.D3 : M68kRegister.D2);
			return true;
		}
		switch (plan.Kind)
		{
			case M68kIntegerArithmeticKind.SignedPowerOfTwoDivision:
				if (plan.Constant == int.MinValue) EmitMinimumDivision(remainder, paired);
				else if (paired) EmitSignedPowerPair(plan.Constant, remainder);
				else EmitSignedPowerOfTwo(plan.Constant, remainder);
				return true;
			case M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision:
				var shift = BitOperations.TrailingZeroCount(unchecked((uint)plan.Constant));
				var mask = unchecked((uint)plan.Constant) - 1;
				if (paired && shift == 16 && _request.Cpu == M68kCpuTarget.M68000)
				{
					EmitUnsignedHalves(remainder ? M68kRegister.D2 : M68kRegister.D3, highInD0: !remainder);
				}
				else if (paired)
				{
					if (remainder)
					{
						EmitAllocatedMove(M68kRegister.D0, M68kRegister.D2, M68kMachineValueWidth.Long);
						EmitLogicalShift(M68kRegister.D2, shift);
						EmitMask(M68kRegister.D0, mask);
					}
					else
					{
						EmitAllocatedMove(M68kRegister.D0, M68kRegister.D3, M68kMachineValueWidth.Long);
						EmitMask(M68kRegister.D3, mask);
						EmitLogicalShift(M68kRegister.D0, shift);
					}
				}
				else if (remainder) EmitMask(M68kRegister.D0, mask);
				else EmitLogicalShift(M68kRegister.D0, shift);
				return true;
			case M68kIntegerArithmeticKind.SignedWordDivision:
			case M68kIntegerArithmeticKind.UnsignedWordDivision:
			case M68kIntegerArithmeticKind.SignedRegisterWordDivision:
			case M68kIntegerArithmeticKind.UnsignedRegisterWordDivision:
				var signed = plan.Kind is M68kIntegerArithmeticKind.SignedWordDivision or M68kIntegerArithmeticKind.SignedRegisterWordDivision;
				if (plan.Kind is M68kIntegerArithmeticKind.SignedRegisterWordDivision or M68kIntegerArithmeticKind.UnsignedRegisterWordDivision)
				{
					_assembler.EmitWord(signed ? (ushort)0x81C1 : (ushort)0x80C1); // DIVS.W / DIVU.W D1,D0
					_assembler.RecordCodeSizeRewrite("BoundedRegisterDivision", 0);
				}
				else
				{
					_assembler.EmitWord(signed ? (ushort)0x81FC : (ushort)0x80FC);
					_assembler.EmitWord(unchecked((ushort)plan.Constant));
				}
				if (paired)
				{
					var other = remainder ? M68kRegister.D2 : M68kRegister.D3;
					if (!signed && _request.Cpu == M68kCpuTarget.M68000)
					{
						// DIVU.W packs the remainder above the quotient.
						EmitUnsignedHalves(other, highInD0: remainder);
						return true;
					}
					EmitAllocatedMove(M68kRegister.D0, other, M68kMachineValueWidth.Long);
					if (remainder) _assembler.EmitWord(0x4840); // SWAP D0
					else _assembler.EmitWord((ushort)(0x4840 | (int)other));
					NormalizeWord(other, signed);
				}
				else if (remainder) _assembler.EmitWord(0x4840); // SWAP D0
				NormalizeWord(M68kRegister.D0, signed);
				return true;
			default:
				return false;
		}

		void EmitMask(M68kRegister register, uint mask)
		{
			_assembler.EmitWord((ushort)(0x0280 | (int)register)); // ANDI.L #mask,Dn
			_assembler.EmitLong(mask);
		}
		void EmitLogicalShift(M68kRegister register, int count)
		{
			while (count != 0)
			{
				var part = Math.Min(8, count);
				EmitAllocatedShiftImmediate(register, left: false, part);
				count -= part;
			}
		}
		void NormalizeWord(M68kRegister register, bool signed)
		{
			if (signed) _assembler.EmitWord((ushort)(0x48C0 | (int)register)); // EXT.L Dn
			else EmitMask(register, ushort.MaxValue);
		}
	}

	// Split D0 into two unsigned words in the existing result registers.
	// Clearing the low half before SWAP zero-extends the high one.
	private void EmitUnsignedHalves(M68kRegister other, bool highInD0)
	{
		if (!highInD0) _assembler.EmitWord(0x4840); // SWAP D0
		_assembler.EmitWord((ushort)(0x7000 | (int)other << 9));
		_assembler.EmitWord((ushort)(0x3000 | (int)other << 9)); // MOVE.W D0,other
		_assembler.EmitWord(0x4240); // CLR.W D0
		_assembler.EmitWord(0x4840); // SWAP D0
	}

	private void EmitMinimumDivision(bool remainder, bool paired)
	{
		// x / INT_MIN is one for INT_MIN and zero otherwise. NEG
		// signals precisely that input and leaves its value unchanged.
		var done = UniqueLabel("div_minimum");
		if (!paired && !remainder)
		{
			_assembler.EmitWord(0x4480); // NEG.L D0
			_assembler.EmitBranch(M68kCondition.OverflowSet, done);
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			_assembler.Mark(done);
			_assembler.EmitWord(0xE398); // ROL.L #1,D0
			return;
		}

		// Doubling maps zero and INT_MIN to zero and saves the sign
		// in X. For the pair, ADDX collects this bit as the quotient
		// and clears X. ROXR restores every other dividend unchanged.
		int q = remainder ? 2 : 3;
		if (paired) _assembler.EmitWord((ushort)(0x7000 | q << 9));
		else if (_request.Cpu == M68kCpuTarget.M68000)
		{
			// A nonnegative dividend is already the remainder. Keep
			// this path cheaper than the signed power-of-two mask.
			_assembler.EmitWord(0x4A80); // TST.L D0
			_assembler.EmitBranch(M68kCondition.Plus, done);
		}
		_assembler.EmitWord(0xD080); // ADD.L D0,D0
		if (paired)
		{
			_assembler.EmitBranch(M68kCondition.NotEqual, done);
			_assembler.EmitWord((ushort)(0xD180 | q << 9 | q)); // ADDX.L Dq,Dq
			_assembler.Mark(done);
		}
		else _assembler.EmitBranch(M68kCondition.Equal, done);
		_assembler.EmitWord(0xE290); // ROXR.L #1,D0
		if (!paired) _assembler.Mark(done);
		else if (!remainder) _assembler.EmitWord(0xC143); // EXG D0,D3
	}

	private void EmitSignedPowerPair(int divisor, bool remainderFirst)
	{
		// Form floor quotient and unsigned residue in the two result homes.
		// Correct both together only for a negative, non-exact dividend.
		var quotient = remainderFirst ? M68kRegister.D2 : M68kRegister.D0;
		var residue = remainderFirst ? M68kRegister.D0 : M68kRegister.D3;
		uint magnitude = (uint)Math.Abs((long)divisor);
		var done = UniqueLabel("signed-power-pair");
		bool halves = magnitude == 65536 && _request.Cpu == M68kCpuTarget.M68000;
		if (halves && !remainderFirst)
		{
			// The low word is the unsigned residue. EXT.L on the
			// quotient also tests the sign of the original dividend.
			_assembler.EmitWord(0x7600); // MOVEQ #0,D3
			_assembler.EmitWord(0x3600); // MOVE.W D0,D3
			_assembler.EmitWord(0x4840); // SWAP D0
			_assembler.EmitWord(0x48C0); // EXT.L D0
			_assembler.EmitBranch(M68kCondition.Plus, done);
			_assembler.EmitWord(0x4A43); // TST.W D3
			_assembler.EmitBranch(M68kCondition.Equal, done);
		}
		else
		{
			if (halves)
			{
				_assembler.EmitWord(0x4840); // SWAP D0
				_assembler.EmitWord(0x3400); // MOVE.W D0,D2
				_assembler.EmitWord(0x48C2); // EXT.L D2
				_assembler.EmitWord(0x4240); // CLR.W D0
				_assembler.EmitWord(0x4840); // SWAP D0
			}
			else
			{
				EmitAllocatedMove(M68kRegister.D0, remainderFirst ? quotient : residue, M68kMachineValueWidth.Long);
				EmitImmediateShift(OpCodes.Shr, 4, BitOperations.TrailingZeroCount(magnitude), quotient);
				_assembler.EmitWord((ushort)(0x0280 | (int)residue)); // ANDI.L
				_assembler.EmitLong(magnitude - 1);
			}
			_assembler.EmitBranch(M68kCondition.Equal, done);
			_assembler.EmitWord((ushort)(0x4A80 | (int)quotient));
			_assembler.EmitBranch(M68kCondition.Plus, done);
		}
		_assembler.EmitWord((ushort)(0x5280 | (int)quotient)); // ADDQ.L #1
		if (halves)
		{
			// The residue's high half is zero. Invert only that half
			// to subtract 65536 in the same six bytes as ADDI.L.
			_assembler.EmitWord((ushort)(0x4840 | (int)residue));
			_assembler.EmitWord((ushort)(0x4640 | (int)residue));
			_assembler.EmitWord((ushort)(0x4840 | (int)residue));
		}
		else if (magnitude <= 8)
			_assembler.EmitWord((ushort)(0x5180 | ((int)magnitude & 7) << 9 | (int)residue));
		else
		{
			_assembler.EmitWord((ushort)(0x0680 | (int)residue)); // ADDI.L #-magnitude
			_assembler.EmitLong(unchecked(0u - magnitude));
		}
		_assembler.Mark(done);
		if (divisor < 0) _assembler.EmitWord((ushort)(0x4480 | (int)quotient));
	}

	private void EmitSignedPowerOfTwo(int divisor, bool remainder)
	{
		uint magnitude = (uint)Math.Abs((long)divisor);
		uint mask = magnitude - 1;
		if (remainder)
		{
			// Keep the sign and the low k bits. For a negative dividend,
			// sign-extend (low - 1) and add one. This also maps a negative
			// exact multiple to zero, independent of the divisor's sign.
			var done = UniqueLabel("signed-remainder-done");
			_assembler.EmitWord(0x0280); // ANDI.L
			_assembler.EmitLong(0x80000000u | mask);
			_assembler.EmitBranch(M68kCondition.Plus, done);
			_assembler.EmitWord(0x5380); // SUBQ.L #1
			_assembler.EmitWord(0x0080); // ORI.L
			_assembler.EmitLong(~mask);
			_assembler.EmitWord(0x5280); // ADDQ.L #1
			_assembler.Mark(done);
			return;
		}

		// ASR rounds down. Bias negative inputs by |divisor| - 1 to
		// implement truncation toward zero without negating INT_MIN.
		var shift = UniqueLabel("signed-division-shift");
		_assembler.EmitWord(0x4A80);
		_assembler.EmitBranch(M68kCondition.Plus, shift);
		if (mask <= 8) _assembler.EmitWord((ushort)(0x5080 | ((int)mask & 7) << 9));
		else
		{
			_assembler.EmitWord(0x0680); // ADDI.L
			_assembler.EmitLong(mask);
		}
		_assembler.Mark(shift);
		EmitImmediateShift(OpCodes.Shr, 4, BitOperations.TrailingZeroCount(magnitude));
		if (divisor < 0) _assembler.EmitWord(0x4480);
	}

	// Specialize the existing software core without changing its register
	// contract. D0 and D1 contain the operands. D3 holds the remainder.
	private void EmitConstantDivision(int divisor, bool signed, bool quotient, bool remainder, bool immediate)
	{
		uint magnitude = signed ? (uint)Math.Abs((long)divisor) : unchecked((uint)divisor);
		uint subtractLimit = signed ? 0x08000000u : 0x0FFFFFFFu;
		int bit = 0;
		if (immediate)
		{
			// A private divisor can start already aligned with the
			// highest possible quotient bit. This also folds its sign.
			if (magnitude > ushort.MaxValue && magnitude <= subtractLimit)
				bit = BitOperations.Log2((signed ? 0x80000000u : uint.MaxValue) / magnitude);
			EmitAllocatedImmediate(unchecked((int)(magnitude << bit)), M68kRegister.D1);
		}
		if (signed)
		{
			if (!immediate && divisor < 0) _assembler.EmitWord(0x4481); // NEG.L D1
			var positive = UniqueLabel("dividend_positive");
			_assembler.EmitWord(0x2C00); // MOVE.L D0,D6, also sets N
			_assembler.EmitBranch(M68kCondition.Plus, positive);
			_assembler.EmitWord(0x4480); // NEG.L D0, INT_MIN becomes unsigned 2^31
			_assembler.Mark(positive);
		}

		if (magnitude > (signed ? 0x40000000u : 0x7FFFFFFFu))
		{
			// Only zero and one are possible quotients.
			var done = UniqueLabel("div_large_done");
			_assembler.EmitWord(0x2600); // MOVE.L D0,D3
			if (quotient) _assembler.EmitWord(0x7000);
			_assembler.EmitWord(0xB681); // CMP.L D1,D3
			_assembler.EmitBranch(M68kCondition.CarrySet, done);
			if (remainder) _assembler.EmitWord(0x9681); // SUB.L D1,D3
			if (quotient) _assembler.EmitWord(0x7001);
			_assembler.Mark(done);
		}
		else if (magnitude > subtractLimit)
		{
			// At most 15 successful subtractions, even for the largest
			// dividend. The failing subtraction needs undoing only when
			// the remainder survives.
			var loop = UniqueLabel("div_small_quotient");
			_assembler.EmitWord(0x2600); // MOVE.L D0,D3
			if (quotient) _assembler.EmitWord(0x70FF); // MOVEQ #-1,D0
			_assembler.Mark(loop);
			if (quotient) _assembler.EmitWord(0x5280); // ADDQ.L #1,D0
			_assembler.EmitWord(0x9681); // SUB.L D1,D3
			_assembler.EmitBranch(M68kCondition.CarryClear, loop);
			if (remainder) _assembler.EmitWord(0xD681); // ADD.L D1,D3
		}
		else if (magnitude > ushort.MaxValue)
		{
			var loop = UniqueLabel("div_loop");
			var skip = UniqueLabel("div_no_sub");
			int rem = immediate && !quotient ? 0 : 3;
			if (immediate)
			{
				if (quotient)
				{
					_assembler.EmitWord(0x2600); // MOVE.L D0,D3
					_assembler.EmitWord(0x7000); // MOVEQ #0,D0
				}
				_assembler.EmitWord((ushort)(0x7800 | bit)); // MOVEQ #bit,D4
				_assembler.Mark(loop);
				if (quotient) _assembler.EmitWord(0xD040); // ADD.W D0,D0
			}
			else
			{
				// Leave a shared divisor in place. Its magnitude exceeds
				// the high dividend word, so only 16 steps are needed.
				_assembler.EmitWord(0x4840); // SWAP D0
				_assembler.EmitWord(0x7600); // MOVEQ #0,D3
				_assembler.EmitWord(0x3600); // MOVE.W D0,D3
				if (quotient) _assembler.EmitWord(0x4240); // CLR.W D0
				_assembler.EmitWord(0x780F); // MOVEQ #15,D4
				_assembler.Mark(loop);
				_assembler.EmitWord(0xD080); // ADD.L D0,D0
				_assembler.EmitWord(0xD783); // ADDX.L D3,D3
			}
			_assembler.EmitWord((ushort)(0xB081 | rem << 9)); // CMP.L D1,rem
			_assembler.EmitBranch(M68kCondition.CarrySet, skip);
			_assembler.EmitWord((ushort)(0x9081 | rem << 9)); // SUB.L D1,rem
			if (quotient) _assembler.EmitWord(0x5240); // ADDQ.W #1,D0
			_assembler.Mark(skip);
			if (immediate) _assembler.EmitWord(0xE289); // LSR.L #1,D1
			_assembler.EmitDbra(4, loop);
		}
		else EmitConstantWordDivision(quotient, remainder);
		if (!quotient && magnitude > ushort.MaxValue && (!immediate || magnitude > subtractLimit))
			_assembler.EmitWord(0x2003); // MOVE.L D3,D0

		if (signed)
		{
			// The remainder follows the dividend. With a negative divisor
			// the quotient alone needs the opposite sign.
			if (quotient && remainder && divisor < 0) _assembler.EmitWord(0x4480); // NEG.L D0
			var done = UniqueLabel("div_sign_done");
			_assembler.EmitWord(0x4A86); // TST.L D6
			_assembler.EmitBranch(!remainder && divisor < 0 ? M68kCondition.Minus : M68kCondition.Plus, done);
			_assembler.EmitWord(0x4480); // NEG.L D0 (primary result)
			if (quotient && remainder) _assembler.EmitWord(0x4483); // NEG.L D3
			_assembler.Mark(done);
		}
	}

	// Divide the high word only when it contributes quotient bits.
	// Combining the resulting remainder with the original low word
	// guarantees the second DIVU.W cannot overflow.
	private void EmitConstantWordDivision(bool quotient, bool remainder)
	{
		// Keep the low dividend in D0's high word during the first
		// division. D3 starts with a zero high quotient on the fast
		// path, or receives it via SWAP on the two-division path.
		var ready = UniqueLabel("div_ready");
		_assembler.EmitWord(0x4840); // SWAP D0
		_assembler.EmitWord(0x7600); // MOVEQ #0,D3
		_assembler.EmitWord(0xB041); // CMP.W D1,D0
		_assembler.EmitBranch(M68kCondition.CarrySet, ready);
		_assembler.EmitWord(0x3600); // MOVE.W D0,D3
		_assembler.EmitWord(0x86C1); // DIVU.W D1,D3
		_assembler.EmitWord(0x4843); // SWAP D3
		_assembler.EmitWord(0x3003); // MOVE.W D3,D0
		_assembler.Mark(ready);
		_assembler.EmitWord(0x4840); // SWAP D0
		_assembler.EmitWord(0x80C1); // DIVU.W D1,D0
		if (quotient) _assembler.EmitWord(0x3600); // MOVE.W D0,D3
		if (remainder)
		{
			_assembler.EmitWord(0x4240); // CLR.W D0
			_assembler.EmitWord(0x4840); // SWAP D0
		}
		if (quotient)
			_assembler.EmitWord(remainder ? (ushort)0xC143 : (ushort)0x2003); // EXG D0,D3 or MOVE.L D3,D0
	}

	private static bool IsSignedDivision(M68kMachineInstruction instruction) =>
		instruction.SourceInstruction!.OpCode != OpCodes.Div_Un && instruction.SourceInstruction.OpCode != OpCodes.Rem_Un;

	private bool CanEmitConstantDivision(int divisor, bool signed) =>
		_request.Cpu == M68kCpuTarget.M68000 && divisor != 0 && (!signed || divisor != -1) &&
		!(SupportsGeneratedCodeSizeProfile && _request.CodeSizeOptimizations!.ShareArithmeticCores);

	private void EmitAllocatedGeneralDivide(M68kMachineInstruction instruction, bool divisorKnownNonZero,
		int? constant)
	{
		var signed = IsSignedDivision(instruction);
		var remainder = instruction.Operation == M68kMachineOperation.Remainder;
		var paired = instruction.Definitions.Length == 2;
		if (constant is int divisor && CanEmitConstantDivision(divisor, signed))
			EmitConstantDivision(divisor, signed, !remainder || paired, remainder || paired,
				_allocatedDivisorImmediates.Contains(instruction.Id));
		else
			EmitDivide(signed, remainder && !paired, divisorKnownNonZero, paired);
		if (paired && remainder)
		{
			if (_request.Cpu == M68kCpuTarget.M68000)
			{
				_assembler.EmitWord(0x2400); // MOVE.L D0,D2; preserve quotient for the second definition
				_assembler.EmitWord(0x2003); // MOVE.L D3,D0; primary remainder result
			}
			else _assembler.EmitWord(0xC142); // EXG D0,D2; native quotient/remainder become secondary/primary
		}
	}
}
