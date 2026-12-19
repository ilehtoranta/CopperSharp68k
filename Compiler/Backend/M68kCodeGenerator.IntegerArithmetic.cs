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

	private void PrepareAllocatedIntegerArithmetic(M68kAllocatedFunction allocated)
	{
		var instructions = allocated.Function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		foreach (var instruction in instructions)
		{
			if (!_integerArithmeticPlans.TryGetValue(instruction.Id, out var plan) ||
				plan.Kind is M68kIntegerArithmeticKind.SignedWordMultiply or M68kIntegerArithmeticKind.UnsignedWordMultiply or
					M68kIntegerArithmeticKind.SignedRegisterWordDivision or M68kIntegerArithmeticKind.UnsignedRegisterWordDivision)
				continue;
			var constantOperand = plan.Kind is M68kIntegerArithmeticKind.FactoredWordMultiply or
				M68kIntegerArithmeticKind.PowerOfTwoMultiply or M68kIntegerArithmeticKind.ShiftSubtractMultiply or
				M68kIntegerArithmeticKind.LogicalMaskImmediate
				? 1 - plan.SourceOperand : 1;
			if (!TryCollectExclusiveConstantChain(instructions, instruction.Uses[constantOperand], instruction, out var chain))
				continue;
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
				if (count >= 25)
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
		switch (plan.Kind)
		{
			case M68kIntegerArithmeticKind.SignedPowerOfTwoDivision:
				if (paired) EmitSignedPowerPair(plan.Constant, remainder);
				else EmitSignedPowerOfTwo(plan.Constant, remainder);
				return true;
			case M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision:
				var shift = BitOperations.TrailingZeroCount(unchecked((uint)plan.Constant));
				var mask = unchecked((uint)plan.Constant) - 1;
				if (paired)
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

	private void EmitSignedPowerPair(int divisor, bool remainderFirst)
	{
		// Form floor quotient and unsigned residue in the two result homes.
		// Correct both together only for a negative, non-exact dividend.
		var quotient = remainderFirst ? M68kRegister.D2 : M68kRegister.D0;
		var residue = remainderFirst ? M68kRegister.D0 : M68kRegister.D3;
		uint magnitude = (uint)Math.Abs((long)divisor);
		EmitAllocatedMove(M68kRegister.D0, remainderFirst ? quotient : residue, M68kMachineValueWidth.Long);
		EmitImmediateShift(OpCodes.Shr, 4, BitOperations.TrailingZeroCount(magnitude), quotient);
		_assembler.EmitWord((ushort)(0x0280 | (int)residue)); // ANDI.L
		_assembler.EmitLong(magnitude - 1);
		var done = UniqueLabel("signed-power-pair");
		_assembler.EmitBranch(M68kCondition.Equal, done);
		_assembler.EmitWord((ushort)(0x4A80 | (int)quotient));
		_assembler.EmitBranch(M68kCondition.Plus, done);
		_assembler.EmitWord((ushort)(0x5280 | (int)quotient)); // ADDQ.L #1
		if (magnitude <= 8)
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
		if (magnitude == 1)
		{
			if (remainder) EmitAllocatedImmediate(0, M68kRegister.D0);
			return;
		}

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

	private void EmitAllocatedGeneralDivide(M68kMachineInstruction instruction, bool divisorKnownNonZero)
	{
		var signed = instruction.SourceInstruction!.OpCode != OpCodes.Div_Un &&
			instruction.SourceInstruction.OpCode != OpCodes.Rem_Un;
		var remainder = instruction.Operation == M68kMachineOperation.Remainder;
		var paired = instruction.Definitions.Length == 2;
		EmitDivide(signed, remainder && !paired, divisorKnownNonZero);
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
