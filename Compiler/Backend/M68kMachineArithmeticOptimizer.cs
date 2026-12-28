/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal enum M68kIntegerArithmeticKind
{
	UnsignedPowerOfTwoDivision,
	SignedPowerOfTwoDivision,
	PowerOfTwoMultiply,
	ShiftSubtractMultiply,
	SignedWordDivision,
	UnsignedWordDivision,
	SignedRegisterWordDivision,
	UnsignedRegisterWordDivision,
	ZeroDividend,
	SignedShortDividend,
	UnsignedShortDividend,
	SignedWordOverflow,
	UnsignedWordDivisor,
	SignedUnitDividend,
	UnsignedUnitDividend,
	MixedShortDividend,
	SignedByUnsignedWord,
	BoundedShiftCount,
	SignedWordMultiply,
	UnsignedWordMultiply,
	FactoredWordMultiply,
	LogicalMaskImmediate,
	NativeDivisorRemainder
}

internal sealed record M68kIntegerArithmeticPlan(
	M68kIntegerArithmeticKind Kind,
	int Constant = 0,
	int SourceOperand = 0,
	int WordFactor = 0,
	int RemainingFactor = 0,
	bool GuardDivisor = false,
	bool PreferMask = false)
{
	public bool UsesWordDivisor => Kind is
		M68kIntegerArithmeticKind.SignedRegisterWordDivision or M68kIntegerArithmeticKind.UnsignedRegisterWordDivision or
		M68kIntegerArithmeticKind.SignedWordOverflow or M68kIntegerArithmeticKind.UnsignedWordDivisor or
		M68kIntegerArithmeticKind.SignedByUnsignedWord;
}

/// <summary>
/// Arithmetic selection before allocation, so both outputs of a division and
/// their lifetimes are visible to the allocator. This pass does not move memory
/// operations or speculate a division onto a path where it did not execute.
/// </summary>
internal static partial class M68kMachineArithmeticOptimizer
{
	public static IReadOnlyDictionary<int, M68kIntegerArithmeticPlan> Run(
		M68kMachineFunction function, M68kCpuTarget cpu, CompilationModule? module = null,
		bool narrowOperations = false, bool shareCore = false, bool optimizeDivisions = true)
	{
		var plans = new Dictionary<int, M68kIntegerArithmeticPlan>();
		// Pairing is also useful for native long division on 68020 and later.
		if (optimizeDivisions)
		{
			RecoverRemainders(function, cpu);
			SimplifyBoundedDivisions(function);
		}
		CombineDivisions(function, cpu, module, optimizeDivisions);
		FoldShiftCountMasks(function);
		SelectBitPartitions(function, cpu, optimizeDivisions);
		if (cpu != M68kCpuTarget.M68000 && function.Blocks is [var leaf] && leaf.LoopDepth == 0)
			ReleaseQuotientScratch(function, leaf, cpu);
		if (module != null) M68kMachineLoopOptimizer.HoistLoopLoads(function, module);
		M68kMachineOptimizer.FoldFixedSum(function, cpu);
		M68kMachineOptimizer.FoldTerminalProgression(function);
		var ranges = new M68kIntegerRangeAnalysis(function);
		ranges.ProveArrayAccesses(module);
		M68kKnownBits? known = null;
		foreach (var block in function.Blocks)
		{
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var instruction = block.Instructions[index];
				if (instruction.Operation == M68kMachineOperation.Shift && instruction.Immediate is not null &&
					instruction.Uses is [var shifted] && instruction.Definitions is [var shiftResult] &&
					function.Values[shiftResult].Kind == CilStackValueKind.Int32 &&
					IsPrivateOperandCopy(function, shifted, instruction.Id))
				{
					foreach (var id in new[] { shifted, shiftResult })
						function.Values[id] = function.Values[id] with
						{
							PrecoloredRegister = null, AllowedRegisters = M68kRegisterSet.Data
						};
					block.Instructions[index] = instruction with { Clobbers = M68kRegisterSet.None };
					continue;
				}

				if (instruction.Uses is not [var left, var right] ||
					instruction.Definitions.Length is < 1 or > 2 ||
					function.Values[instruction.Definitions[0]].Kind is
						CilStackValueKind.Float32 or CilStackValueKind.Float64 ||
					function.Values[instruction.Definitions[0]].Width == M68kMachineValueWidth.LongPair)
					continue;
				if ((instruction.Operation == M68kMachineOperation.Shift && instruction.Immediate is null ||
					 instruction.Operation == M68kMachineOperation.ShiftQuotient && instruction.Immediate == 0) &&
					ranges.Get(right) is { Minimum: >= 0, Maximum: <= 31 })
				{
					plans.Add(instruction.Id, new(M68kIntegerArithmeticKind.BoundedShiftCount));
					continue;
				}
				M68kIntegerRangeAnalysis.Bounds? denominator = null;
				if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder)
				{
					known ??= new M68kKnownBits(function);
					denominator = DivisionBounds(known.Get(right), ranges.Get(right), out bool nonzero);
					// Keep the fast out-of-range path when a short dividend
					// already avoids a hardware divide for large divisors.
					if (!optimizeDivisions || cpu == M68kCpuTarget.M68000 &&
						 ranges.Get(left) is { Minimum: >= -65535, Maximum: <= 65535 })
						denominator = ranges.Get(right);
					if (nonzero && !instruction.DivisorKnownNonZero)
						block.Instructions[index] = instruction = instruction with { DivisorKnownNonZero = true };
				}

				M68kIntegerArithmeticPlan? plan = null;
				if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					ranges.TryGetConstant(right, out var divisor) && divisor != 0)
				{
					var unsigned = IsUnsigned(instruction);
					if (divisor == 1)
						plan = new(unsigned ? M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision :
							M68kIntegerArithmeticKind.SignedPowerOfTwoDivision, divisor);
					else if ((unsigned || optimizeDivisions && divisor > 0 && ranges.Get(left) is { Minimum: >= 0 }) &&
						BitOperations.IsPow2(unchecked((uint)divisor)))
					{
						// A low mask can share a constant or absorb a preceding
						// extension. Leave the mask visible on combined operands.
						bool mask = instruction.Operation == M68kMachineOperation.Remainder &&
							instruction.Definitions.Length == 1 && divisor is > 1 and <= 65536 &&
							Producer(function, known!, left) is { Uses.Length: 2 };
						plan = new(M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision, divisor, PreferMask: mask);
					}
					else if (ranges.Get(left) is { } dividend &&
						CanUseWordDivision(dividend, new(divisor, divisor), unsigned) ||
						optimizeDivisions && cpu == M68kCpuTarget.M68000 && unsigned &&
						divisor is > 0 and <= ushort.MaxValue && FitsWordQuotient(function, left, divisor, ranges, known!))
						plan = new(unsigned ? M68kIntegerArithmeticKind.UnsignedWordDivision :
							M68kIntegerArithmeticKind.SignedWordDivision, divisor);
					// Prefer a proven single DIVS.W where available. Otherwise
					// replace the full software routine. Preserve MIN_VALUE / -1.
					if (plan is null && !unsigned && divisor != -1 &&
						BitOperations.IsPow2((uint)Math.Abs((long)divisor)))
						plan = new(M68kIntegerArithmeticKind.SignedPowerOfTwoDivision, divisor);
				}
				else if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					ranges.Get(left) is { } numerator && denominator is { } bound &&
					CanUseWordDivision(numerator, bound, IsUnsigned(instruction)))
					plan = new(IsUnsigned(instruction) ? M68kIntegerArithmeticKind.UnsignedRegisterWordDivision :
						M68kIntegerArithmeticKind.SignedRegisterWordDivision);
				else if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					!ranges.TryGetConstant(right, out _))
					plan = SelectVariableDivision(cpu, instruction, ranges.Get(left), denominator, shareCore);
				else if (instruction.Operation == M68kMachineOperation.Multiply &&
					instruction.SourceInstruction?.OpCode != OpCodes.Mul_Ovf &&
					instruction.SourceInstruction?.OpCode != OpCodes.Mul_Ovf_Un)
				{
					var lhs = ranges.Get(left);
					var rhs = ranges.Get(right);
					// Keep scaled indices as shifts so pointer induction can
					// eliminate the scale altogether, even for word-sized indices.
					// Leave constant pairs to the fixed displacement fold.
					bool fixedLeft = ranges.TryGetConstant(left, out int leftScale);
					bool fixedRight = ranges.TryGetConstant(right, out int rightScale);
					bool unsignedWords = lhs is { IsUnsignedWord: true } && rhs is { IsUnsignedWord: true };
					bool signedWords = lhs is { IsSignedWord: true } && rhs is { IsSignedWord: true };
					bool fixedWords = fixedLeft && fixedRight && (unsignedWords || signedWords);
					if (!fixedWords && fixedRight && BitOperations.IsPow2((uint)Math.Abs((long)rightScale)))
						plan = new(M68kIntegerArithmeticKind.PowerOfTwoMultiply, rightScale, 0);
					else if (!fixedWords && fixedLeft && BitOperations.IsPow2((uint)Math.Abs((long)leftScale)))
						plan = new(M68kIntegerArithmeticKind.PowerOfTwoMultiply, leftScale, 1);
					else if (unsignedWords)
						plan = new(M68kIntegerArithmeticKind.UnsignedWordMultiply);
					else if (signedWords)
						plan = new(M68kIntegerArithmeticKind.SignedWordMultiply);
					else
					{
						for (var operand = 0; operand < 2; operand++)
						{
							if (!ranges.TryGetConstant(instruction.Uses[1 - operand], out var factor)) continue;
							// x * (1 - 2^k) fits one shift and a subtraction.
							if (factor is >= -255 and < 0 && BitOperations.IsPow2(1 - factor))
							{
								plan = new(M68kIntegerArithmeticKind.ShiftSubtractMultiply, factor, operand);
								break;
							}
							if (factor > ushort.MaxValue &&
								ranges.Get(instruction.Uses[operand]) is { IsSignedWord: true } bounded &&
								TryFactorWordMultiply(factor, bounded, out var wordFactor, out var remaining))
							{
								plan = new(M68kIntegerArithmeticKind.FactoredWordMultiply, factor,
									operand, wordFactor, remaining);
								break;
							}
						}
					}
				}
				else if (narrowOperations && instruction.Operation is
					M68kMachineOperation.And or M68kMachineOperation.Or or M68kMachineOperation.Xor &&
					function.Values[instruction.Definitions[0]] is { Kind: CilStackValueKind.Int32,
						Width: M68kMachineValueWidth.Long } result &&
					!result.AllowedRegisters.Overlaps(M68kRegisterSet.Address))
				{
					for (var operand = 0; operand < 2; operand++)
					{
						if (!ranges.TryGetConstant(instruction.Uses[1 - operand], out var mask)) continue;
						var changedBit = instruction.Operation == M68kMachineOperation.And
							? ~unchecked((uint)mask) : unchecked((uint)mask);
						if ((changedBit > ushort.MaxValue && BitOperations.IsPow2(changedBit)) ||
							(instruction.Operation == M68kMachineOperation.And && changedBit == ushort.MaxValue))
						{
							plan = new(M68kIntegerArithmeticKind.LogicalMaskImmediate, mask, operand);
							break;
						}
					}
				}
				// Paired long division uses D2 on later CPUs. Keep the native
				// divide and its result convention. Large synthesized products
				// also cost more space than a native MULS.L.
				bool unitDivisor = plan is { Constant: 1, Kind: M68kIntegerArithmeticKind.SignedPowerOfTwoDivision or
					M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision };
				// NEG detects the one dividend that can produce a nonzero
				// quotient for INT_MIN. Use native division on the 040/060
				// and when two outputs would grow the 020 sequence.
				bool minimumDivisor = cpu == M68kCpuTarget.M68020 &&
					plan is { Constant: int.MinValue, Kind: M68kIntegerArithmeticKind.SignedPowerOfTwoDivision } &&
					(instruction.Definitions.Length == 1 || instruction.Operation == M68kMachineOperation.Remainder);
				// On the 020 a pair of bit-field extractions replaces the
				// native divide and its immediate. Small low fields can
				// use a quick mask when the quotient occupies D0.
				bool unsignedFields = optimizeDivisions && (cpu == M68kCpuTarget.M68020 ||
					cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 && function.Blocks.Count == 1 &&
					instruction.Operation == M68kMachineOperation.Remainder) &&
					plan is { Kind: M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision };
				if (plan is null || cpu != M68kCpuTarget.M68000 && !unitDivisor && !minimumDivisor && !unsignedFields &&
					plan.Kind != M68kIntegerArithmeticKind.ZeroDividend &&
					(instruction.Definitions.Length == 2 || plan.Kind is M68kIntegerArithmeticKind.SignedPowerOfTwoDivision
						or M68kIntegerArithmeticKind.FactoredWordMultiply
						or M68kIntegerArithmeticKind.ShiftSubtractMultiply)) continue;
				plans.Add(instruction.Id, plan);
				if (plan.Kind is M68kIntegerArithmeticKind.SignedWordMultiply or M68kIntegerArithmeticKind.UnsignedWordMultiply &&
					instruction.Uses.All(value => IsPrivateOperandCopy(function, value, instruction.Id)))
				{
					// MULS/MULU.W accept any pair of data registers. Drop the generic
					// software multiply's D0/D1 staging constraints before allocation.
					// Only private staging copies may lose a fixed-register contract.
					foreach (var id in instruction.Uses.Concat(instruction.Definitions))
						function.Values[id] = function.Values[id] with
						{
							PrecoloredRegister = null, AllowedRegisters = M68kRegisterSet.Data
						};
				}

				// Paired divisions explicitly define D2 or D3. The short
				// and unsigned word sequences reuse that result for scratch.
				block.Instructions[index] = instruction with
				{
					Clobbers = plan.Kind switch
					{
						M68kIntegerArithmeticKind.FactoredWordMultiply or M68kIntegerArithmeticKind.ShiftSubtractMultiply =>
							M68kRegisterSet.From(M68kRegister.D2),
						M68kIntegerArithmeticKind.SignedPowerOfTwoDivision when optimizeDivisions &&
							cpu == M68kCpuTarget.M68000 && instruction.Definitions.Length == 1 &&
							Math.Abs((long)plan.Constant) <= 128 &&
							(instruction.Operation == M68kMachineOperation.Remainder || Math.Abs((long)plan.Constant) > 8) &&
							IsPrivateOperandCopy(function, right, instruction.Id) => M68kRegisterSet.From(M68kRegister.D1),
						M68kIntegerArithmeticKind.MixedShortDividend => M68kRegisterSet.From(M68kRegister.D3, M68kRegister.D4),
						M68kIntegerArithmeticKind.SignedByUnsignedWord => M68kRegisterSet.From(M68kRegister.D4),
						M68kIntegerArithmeticKind.SignedShortDividend or M68kIntegerArithmeticKind.UnsignedWordDivisor
							when instruction.Definitions.Length == 1 => M68kRegisterSet.From(M68kRegister.D3),
						_ => M68kRegisterSet.None
					}
				};
			}
		}
		if (optimizeDivisions) ReuseDivisor(function, cpu, plans, ranges);
		M68kMachineOptimizer.ScheduleIntegerExpressions(function);
		M68kMachineIrVerifier.Verify(function);
		return plans;
	}

	// The general clobber mask also accommodates a paired result and
	// both signed corrections. In a caller this can leave only D7 for
	// values that span a single 68000 division. Avoid disturbing the
	// allocation of adjacent divisions or small save sets.
	internal static M68kMachineFunction? ReleaseDivisionScratchUnderPressure(M68kMachineFunction function, M68kCpuTarget cpu,
		IReadOnlyDictionary<int, M68kIntegerArithmeticPlan> plans)
	{
		if (function.HasExceptionHandlers) return null;
		M68kMachineBlock? owner = null;
		int at = -1;
		bool caller = false;
		foreach (var block in function.Blocks)
			for (int i = 0; i < block.Instructions.Count; i++)
			{
				var op = block.Instructions[i].Operation;
				if (op == M68kMachineOperation.Call) caller = true;
				if (op is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder)) continue;
				if (owner != null) return null;
				owner = block;
				at = i;
			}
		if (owner == null || !caller) return null;
		var division = owner.Instructions[at];
		if (division.Definitions is not [var result] || function.Values[result].Kind != CilStackValueKind.Int32 ||
			plans.ContainsKey(division.Id) || division.Clobbers.IsEmpty ||
			cpu != M68kCpuTarget.M68000 && division.Operation != M68kMachineOperation.Divide) return null;

		var live = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		int pressure = live.LiveAfter[division.Id].Count(id => live.LiveBefore[division.Id].Contains(id) &&
			function.Values[id].AllowedRegisters.Overlaps(M68kRegisterSet.Data));
		if (pressure < (cpu == M68kCpuTarget.M68000 ? 2 : 4)) return null;

		// Native DIVx.L discards the remainder when Dr == Dq. The
		// software divide needs D3/D4 plus at most one saved sign.
		// Use D5 for signed quotients and D6 for signed remainders.
		var clobbers = division.Clobbers.Remove(M68kRegister.D2);
		if (cpu == M68kCpuTarget.M68000)
		{
			bool unsigned = IsUnsigned(division);
			if (unsigned || division.Operation == M68kMachineOperation.Divide)
				clobbers = clobbers.Remove(M68kRegister.D6);
			if (unsigned || division.Operation == M68kMachineOperation.Remainder)
				clobbers = clobbers.Remove(M68kRegister.D5);
		}
		if (clobbers == division.Clobbers) return null;
		var original = function.CopyForAllocation();
		owner.Instructions[at] = division with { Clobbers = clobbers };
		return original;
	}

	private static bool IsPrivateOperandCopy(M68kMachineFunction function, int value, int operationId)
	{
		bool copied = false;
		foreach (var block in function.Blocks)
		{
			if (block.Phis.Any(phi => phi.Definition == value || phi.Inputs.Values.Contains(value))) return false;
			foreach (var instruction in block.Instructions)
			{
				if (instruction.Definitions.Contains(value))
				{
					if (instruction.Operation != M68kMachineOperation.Copy || instruction.Definitions.Length != 1) return false;
					copied = true;
				}
				if (instruction.Uses.Contains(value) && instruction.Id != operationId) return false;
			}
		}
		return copied;
	}

	private static bool FitsSignedWord(long value) => value is >= short.MinValue and <= short.MaxValue;

	private static bool TryFactorWordMultiply(int factor, M68kIntegerRangeAnalysis.Bounds bounds,
		out int wordFactor, out int remaining)
	{
		// Prefer a small remaining factor; this covers time-unit factors such as
		// 20,000,000 = 15,625 * 1,280 without hard-coding application constants.
		for (var candidate = short.MaxValue; candidate >= 2; candidate--)
		{
			if (factor % candidate != 0) continue;
			var rest = factor / candidate;
			if (BitOperations.PopCount(unchecked((uint)rest)) > 2) continue;
			if (bounds.Minimum * factor < int.MinValue || bounds.Maximum * factor > int.MaxValue)
				continue;
			wordFactor = candidate;
			remaining = rest;
			return true;
		}
		wordFactor = remaining = 0;
		return false;
	}

	// C# normally masks the count before a variable shift. Both shift
	// emitters apply the same mask. Only bypass an exclusive AND in the
	// same block so shared counts retain their original value.
	private static void FoldShiftCountMasks(M68kMachineFunction function)
	{
		Dictionary<int, int>? uses = null;
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			var ops = block.Instructions;
			if (!ops.Any(static i => IsShift(i) && i.Immediate == null)) continue;
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			var definitions = new Dictionary<int, int>();
			for (int index = 0; index < ops.Count; index++)
			{
				var shift = ops[index];
				foreach (var id in shift.Definitions) definitions[id] = index;
				if (!IsShift(shift) || shift is not { Immediate: null, Uses: [_, var count], Definitions: [var result] }) continue;
				// A truncated wide shift still uses all six count bits.
				int mask = shift.Operation != M68kMachineOperation.Shift ||
					function.Values[result].Kind == CilStackValueKind.Int64 ? 63 : 31;
				int before = index;
				while (uses.GetValueOrDefault(count) == 1 && definitions.TryGetValue(count, out int i) && i < before)
				{
					var op = ops[i];
					if (op is { Operation: M68kMachineOperation.Copy, Uses: [var copy] })
					{
						before = i;
						count = copy;
						continue;
					}
					if (op is not { Operation: M68kMachineOperation.And, Uses: [var left, var right],
							Definitions.Length: 1, ProducesConditionCodes: false, ConsumesConditionCodes: false,
							MemoryEffect: M68kMachineMemoryEffect.None, MayThrow: false }) break;
					int source = Mask(left) ? right : Mask(right) ? left : -1;
					if (source < 0 || function.Values[source].Kind != CilStackValueKind.Int32) break;
					ops[i] = op with
					{
						Operation = M68kMachineOperation.Copy, Uses = [source],
						SourceInstruction = null, Clobbers = M68kRegisterSet.None
					};
					changed = true;
					break;
				}

				bool Mask(int value) => definitions.TryGetValue(value, out var at) &&
					ops[at] is { Operation: M68kMachineOperation.Constant, ConstantValue: { } c } && c.Bits == (ulong)mask;
			}
		}
		if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(function);

		static bool IsShift(M68kMachineInstruction op) => op.Operation is M68kMachineOperation.Shift or
			M68kMachineOperation.ShiftLeftLow32 or M68kMachineOperation.ExtractShiftWindow;
	}

	private static bool IsUnsigned(M68kMachineInstruction instruction) =>
		instruction.SourceInstruction?.OpCode == OpCodes.Div_Un || instruction.SourceInstruction?.OpCode == OpCodes.Rem_Un;
}
