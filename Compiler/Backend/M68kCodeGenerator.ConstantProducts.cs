/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly record struct ConstantProduct(int Factor, int SourceValue, int FirstFactor,
		PartialProductLayout? Partial = null);

	private static ConstantProduct PlanConstantProduct(int factor, int value, M68kRegister source)
	{
		int firstFactor = 1;
		if (factor is 0 or 1 or -1) return new(factor, value, firstFactor);
		if (factor == int.MinValue) return new(factor, value, firstFactor, new(0, -1, -1));
		int magnitude = Math.Abs(factor);
		var direct = SelectConstantMultiplyPlan(magnitude);
		int bytes = direct.EncodedBytes, cycles = direct.Cycles;
		// Form (2^k +/- 1) * q in the existing D2/D0 pair. Each stage
		// writes the next stage's input directly, saving both final moves.
		// Allow for a final ADD folding into D0 on the direct path.
		if (bytes >= 14)
		{
			ReadOnlySpan<int> divisors = [3, 5, 7, 9, 15, 17, 31, 33, 63, 65, 127, 129, 255, 257];
			foreach (int divisor in divisors)
			{
				if (divisor >= magnitude || magnitude % divisor != 0) continue;
				var left = SelectConstantMultiplyPlan(divisor);
				var right = SelectConstantMultiplyPlan(magnitude / divisor);
				int size = left.EncodedBytes + right.EncodedBytes - 4;
				int cost = left.Cycles + right.Cycles - 8;
				if (size > direct.EncodedBytes - 2 || cost >= direct.Cycles - 4 ||
					size > bytes || size == bytes && cost >= cycles) continue;
				(bytes, cycles, firstFactor) = (size, cost, divisor);
			}
		}

		bool useChain = factor < 0 ? bytes + 2 <= 22 : direct.EncodedBytes <= 32 || bytes <= 22;
		if (useChain && bytes < 12) return new(factor, value, firstFactor);

		var layout = PlanPartialProducts(source, factor, out int sizeLimit, out int worstCycles);
		// A folded final ADD and an incoming move can each save one
		// instruction. The whole-product chain never needs D3.
		if (useChain && (layout.Writes(3) || sizeLimit + 4 > bytes || worstCycles + 8 >= cycles))
			return new(factor, value, firstFactor);
		return new(factor, value, firstFactor, layout);
	}

	// Unchecked 32-bit multiplication on the 68000. In base 65536,
	// (H:L)*(h:l) = L*l + ((H*l + L*h) << 16) modulo 2^32.
	// Use the suppressed constant's register before reaching for a
	// callee-saved temporary. Frame cleanup uses this same assignment.
	private readonly record struct PartialProductLayout(int Input, int Middle, int Upper,
		int InputTerms = 0, int ProductTerms = 0, ConstantMultiplyPlan? LowChain = null)
	{
		public bool Writes(int register) => Middle == register || Upper == register;
	}

	private static PartialProductLayout PlanPartialProducts(M68kRegister source, int factor,
		out int bytes, out int worstCycles)
	{
		ushort low = unchecked((ushort)factor);
		int high = factor >> 16;
		if (low == 0)
		{
			bytes = 8;
			worstCycles = M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), false).Cycles + 8;
			return new(0, -1, -1);
		}

		// Alternatively round the coefficient to a multiple of 65536.
		// Use a short shift/add chain for the signed residue and just
		// one truncated multiply for the upper coefficient.
		int residue = unchecked((short)low);
		int rounded = unchecked((short)(high + (residue < 0 ? 1 : 0)));
		int magnitude = Math.Abs(residue);
		var chain = SelectConstantMultiplyPlan(magnitude);
		int terms = Math.Abs(rounded);
		// Copy the input once into D0/D1. The chain includes two moves
		// in its estimate. Drop the redundant final transfer.
		int splitBytes = magnitude == 1 ? 2 : chain.EncodedBytes - 2;
		int splitCycles = magnitude == 1 ? 4 : chain.Cycles - 4;
		if (residue < 0)
		{
			splitBytes += 2;
			splitCycles += 6;
		}
		if (rounded != 0)
		{
			// SWAP, contribution to the high word, SWAP.
			splitBytes += 4 + (terms <= 3 ? 2 * terms : 6);
			splitCycles += 8 + (terms <= 3 ? 4 * terms :
				4 + M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)rounded), true).Cycles);
		}

		// For two or three word products, budget the variable source at
		// its cheapest when replacing it, and at its most expensive when
		// comparing with a fixed-cost whole-product shift/add chain.
		if (magnitude != 1)
		{
			var words = PlanCrossProducts(source, low, high);
			bool left = words.Input == 1;
			bool quick = residue is >= -128 and <= 127;
			int extra = Math.Abs(words.InputTerms) + Math.Abs(words.ProductTerms);
			bytes = 18 + extra * 2 - (left && quick ? 2 : 0);
			int best = 20 + extra * 4 + M68kTargetCostModel.PlanM68000LowProduct(low, !left).Cycles;
			best += left ? (quick ? 38 : 42) : M68kTargetCostModel.M68000UnsignedWordMultiply(low);
			int variable = left ? 1 : 0;
			if (words.Upper >= 0)
			{
				if (words.Upper == words.Input)
				{
					bytes += 6;
					best += 4 + M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), true).Cycles;
				}
				else
				{
					bool shortHigh = high is >= -128 and <= 128;
					bytes += shortHigh ? 6 : 8;
					best += shortHigh ? 46 : 50;
					variable++;
				}
			}
			worstCycles = best + 32 * variable;
			if (splitBytes > bytes || splitCycles > best) return words;
		}
		bytes = splitBytes;
		worstCycles = splitCycles;
		return new(0, 1, -1, LowChain: chain);
	}

	private static PartialProductLayout PlanCrossProducts(M68kRegister source, ushort low, int high)
	{
		// MULU timing depends on the source. Keep a variable right
		// operand in D1 even for inputs with few set bits.
		int input = source == M68kRegister.D1 ? 1 : 0;
		// On the left-constant path D1 dies at the full product. Reuse
		// it for L*h when an immediate multiply costs no more than loading
		// h and multiplying by even the cheapest variable input.
		bool quick = high is >= -128 and <= 128;
		bool reuse = input == 1 && M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), true).Cycles
			<= (quick ? 42 : 46);

		// L*h can also be formed from L and the low word of the full
		// product L*l. Spend at most the words of the omitted load, MULU
		// and ADD. Prefer fewer operations even when the sizes tie.
		int limit = quick || reuse ? 3 : 4;
		int before = 0, after = 0, best = limit + 1;
		for (int b = -limit; b <= limit; b++)
		{
			int a = unchecked((short)(high - b * low));
			int count = Math.Abs(a) + Math.Abs(b);
			if (count < best)
			{
				before = a;
				after = b;
				best = count;
			}
		}
		if (high == 0 || before != 0 || after != 0)
			return new(input, input + 1, -1, before, after);
		return new(input, input + 1, reuse ? input : input + 2);
	}

	private void EmitCrossTerms(int source, int middle, int count, bool subtract)
	{
		bool minus = subtract ^ (count < 0);
		int opcode = (minus ? 0x9040 : 0xD040) | middle << 9 | source;
		for (int i = Math.Abs(count); i > 0; i--) _assembler.EmitWord((ushort)opcode);
	}

	private void EmitLowProduct(int register, M68kTargetCostModel.LowProduct plan)
	{
		_assembler.EmitWord((ushort)((plan.Signed ? 0xC1FC : 0xC0FC) | register << 9));
		_assembler.EmitWord(plan.Factor);
	}

	private void EmitWordFactor(int register, short value)
	{
		if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
			_assembler.EmitWord((ushort)(0x7000 | register << 9 | (value & 255))); // MOVEQ
		else
		{
			_assembler.EmitWord((ushort)(0x303C | register << 9)); // MOVE.W
			_assembler.EmitWord(unchecked((ushort)value));
		}
	}

	private void EmitSplitProduct(M68kRegister source, int factor, ConstantMultiplyPlan chain)
	{
		int residue = unchecked((short)factor);
		int high = unchecked((short)((factor >> 16) + (residue < 0 ? 1 : 0)));
		EmitAllocatedMove(source, M68kRegister.D0, M68kMachineValueWidth.Long);
		EmitAllocatedMove(source, M68kRegister.D1, M68kMachineValueWidth.Long);
		EmitMultiplySteps(M68kRegister.D1, M68kRegister.D0, chain);
		if (residue < 0) _assembler.EmitWord(0x4480); // NEG.L D0
		if (high == 0) return;

		bool addSmall = high is >= -3 and <= 3;
		if (!addSmall)
		{
			var plan = M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), true);
			EmitLowProduct(1, plan);
			high = plan.Subtract ? -1 : 1;
		}
		_assembler.EmitWord(0x4840); // SWAP D0
		EmitCrossTerms(1, 0, high, false);
		_assembler.EmitWord(0x4840); // SWAP D0
	}

	private void EmitConstantPartialProducts(M68kRegister source, int factor, PartialProductLayout layout)
	{
		if (layout.LowChain is { } chain)
		{
			EmitSplitProduct(source, factor, chain);
			return;
		}

		int input = layout.Input, middle = layout.Middle, upper = layout.Upper;
		ushort low = unchecked((ushort)factor);
		short high = (short)(factor >> 16);
		bool left = input == 1;
		if (!left) EmitAllocatedMove(source, M68kRegister.D0, M68kMachineValueWidth.Long);
		if (low == 0)
		{
			EmitLowProduct(0, M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), false));
			_assembler.EmitWord(0x4840); // SWAP D0
			_assembler.EmitWord(0x4240); // CLR.W D0
			return;
		}

		int target = middle << 9;
		_assembler.EmitWord((ushort)(0x2000 | target | input)); // MOVE.L input,middle
		// Keep L*l unsigned and unnegated. On the left the same
		// coefficient is shared with the truncated product H*l.
		var plan = M68kTargetCostModel.PlanM68000LowProduct(low, !left);
		bool subtract = plan.Subtract;
		_assembler.EmitWord((ushort)(0x4840 | middle)); // SWAP middle
		if (left)
		{
			EmitWordFactor(0, unchecked((short)low));
			_assembler.EmitWord((ushort)((plan.Signed ? 0xC1C0 : 0xC0C0) | target));
		}
		else EmitLowProduct(middle, plan);

		EmitCrossTerms(input, middle, layout.InputTerms, subtract);
		if (upper >= 0)
		{
			bool minus;
			if (upper == input)
			{
				_assembler.EmitWord(0xC0C1); // MULU.W D1,D0 before reusing D1
				var cross = M68kTargetCostModel.PlanM68000LowProduct(unchecked((ushort)high), true);
				EmitLowProduct(upper, cross);
				minus = cross.Subtract;
			}
			else
			{
				// -128 fits MOVEQ. Absorb the sign in the combination.
				EmitWordFactor(upper, high == 128 ? (short)-128 : high);
				_assembler.EmitWord((ushort)(0xC0C0 | upper << 9 | input)); // MULU.W input,upper
				minus = subtract ^ (high == 128);
			}
			_assembler.EmitWord((ushort)((minus ? 0x9040 : 0xD040) | target | upper));
		}
		if (!left)
		{
			_assembler.EmitWord(0xC0FC); // MULU.W #low,D0
			_assembler.EmitWord(low);
		}
		else if (upper != input) _assembler.EmitWord(0xC0C1); // MULU.W D1,D0
		EmitCrossTerms(0, middle, layout.ProductTerms, subtract);
		_assembler.EmitWord(0x4840); // SWAP D0
		_assembler.EmitWord((ushort)((subtract ? 0x9040 : 0xD040) | middle));
		_assembler.EmitWord(0x4840); // SWAP D0
	}
}
