/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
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
	LogicalMaskImmediate
}

internal sealed record M68kIntegerArithmeticPlan(
	M68kIntegerArithmeticKind Kind,
	int Constant = 0,
	int SourceOperand = 0,
	int WordFactor = 0,
	int RemainingFactor = 0,
	bool GuardDivisor = false)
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
internal static class M68kMachineArithmeticOptimizer
{
	public static IReadOnlyDictionary<int, M68kIntegerArithmeticPlan> Run(
		M68kMachineFunction function, M68kCpuTarget cpu, CompilationModule? module = null,
		bool narrowOperations = false, bool shareCore = false)
	{
		var plans = new Dictionary<int, M68kIntegerArithmeticPlan>();
		// Pairing is also useful for native long division on 68020 and later.
		CombineDivisions(function, cpu, module);
		FoldShiftCountMasks(function);
		if (cpu != M68kCpuTarget.M68000 && function.Blocks is [var leaf] && leaf.LoopDepth == 0)
			ReleaseQuotientScratch(function, leaf, cpu);
		if (module != null) M68kMachineLoopOptimizer.HoistLoopLoads(function, module);
		M68kMachineOptimizer.FoldFixedSum(function, cpu);
		M68kMachineOptimizer.FoldTerminalProgression(function);
		var ranges = new M68kIntegerRangeAnalysis(function);
		ranges.ProveArrayAccesses();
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
				if (instruction.Operation == M68kMachineOperation.Shift && instruction.Immediate is null &&
					ranges.Get(right) is { Minimum: >= 0, Maximum: <= 31 })
				{
					plans.Add(instruction.Id, new(M68kIntegerArithmeticKind.BoundedShiftCount));
					continue;
				}
				M68kIntegerArithmeticPlan? plan = null;
				if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					ranges.TryGetConstant(right, out var divisor) && divisor != 0)
				{
					var unsigned = IsUnsigned(instruction);
					if (divisor == 1)
						plan = new(unsigned ? M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision :
							M68kIntegerArithmeticKind.SignedPowerOfTwoDivision, divisor);
					else if (unsigned && BitOperations.IsPow2(unchecked((uint)divisor)))
						plan = new(M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision, divisor);
					else if (ranges.Get(left) is { } dividend &&
						CanUseWordDivision(dividend, new(divisor, divisor), unsigned))
						plan = new(unsigned ? M68kIntegerArithmeticKind.UnsignedWordDivision :
							M68kIntegerArithmeticKind.SignedWordDivision, divisor);
					// Prefer a proven single DIVS.W where available. Otherwise
					// replace the full software routine. Preserve MIN_VALUE / -1.
					if (plan is null && !unsigned && divisor != -1 &&
						BitOperations.IsPow2((uint)Math.Abs((long)divisor)))
						plan = new(M68kIntegerArithmeticKind.SignedPowerOfTwoDivision, divisor);
				}
				else if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					ranges.Get(left) is { } numerator && ranges.Get(right) is { } denominator &&
					CanUseWordDivision(numerator, denominator, IsUnsigned(instruction)))
					plan = new(IsUnsigned(instruction) ? M68kIntegerArithmeticKind.UnsignedRegisterWordDivision :
						M68kIntegerArithmeticKind.SignedRegisterWordDivision);
				else if (instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
					!ranges.TryGetConstant(right, out _))
					plan = SelectVariableDivision(cpu, instruction, ranges.Get(left), ranges.Get(right), shareCore);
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
				if (plan is null || cpu != M68kCpuTarget.M68000 && !unitDivisor && !minimumDivisor &&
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
						M68kIntegerArithmeticKind.MixedShortDividend => M68kRegisterSet.From(M68kRegister.D3, M68kRegister.D4),
						M68kIntegerArithmeticKind.SignedByUnsignedWord => M68kRegisterSet.From(M68kRegister.D4),
						M68kIntegerArithmeticKind.SignedShortDividend or M68kIntegerArithmeticKind.UnsignedWordDivisor
							when instruction.Definitions.Length == 1 => M68kRegisterSet.From(M68kRegister.D3),
						_ => M68kRegisterSet.None
					}
				};
			}
		}
		M68kMachineOptimizer.ScheduleIntegerExpressions(function);
		M68kMachineIrVerifier.Verify(function);
		return plans;
	}

	private static M68kIntegerArithmeticPlan? SelectVariableDivision(
		M68kCpuTarget cpu, M68kMachineInstruction op,
		M68kIntegerRangeAnalysis.Bounds? input, M68kIntegerRangeAnalysis.Bounds? divisor, bool shareCore)
	{
		bool guard = divisor is not { Minimum: > 0 } and not { Maximum: < 0 };
		if (input is { Minimum: 0, Maximum: 0 })
			return new(M68kIntegerArithmeticKind.ZeroDividend, GuardDivisor: guard);
		if (op.Definitions.Length == 2 && cpu != M68kCpuTarget.M68000) return null;
		if (cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 || shareCore) return null;
		bool unsigned = IsUnsigned(op);
		if (input is { IsUnsignedWord: true } && divisor is { IsUnsignedWord: true })
		{
			if (cpu == M68kCpuTarget.M68000 || op.Operation == M68kMachineOperation.Remainder)
				return new(M68kIntegerArithmeticKind.UnsignedRegisterWordDivision, GuardDivisor: guard);
		}
		if (!unsigned && input is { IsSignedWord: true } value && divisor is { IsSignedWord: true } bound)
		{
			if (value.Minimum > short.MinValue || bound.Minimum >= 0)
				return new(M68kIntegerArithmeticKind.SignedRegisterWordDivision, GuardDivisor: guard);
			if (cpu == M68kCpuTarget.M68000)
				return new(M68kIntegerArithmeticKind.SignedWordOverflow, GuardDivisor: guard);
		}
		if (cpu != M68kCpuTarget.M68000) return null;
		if (input is { Minimum: 1, Maximum: 1 })
			return new(unsigned ? M68kIntegerArithmeticKind.UnsignedUnitDividend :
				M68kIntegerArithmeticKind.SignedUnitDividend, GuardDivisor: guard);
		if (unsigned && divisor is { IsUnsignedWord: true })
			return new(M68kIntegerArithmeticKind.UnsignedWordDivisor, GuardDivisor: guard);
		if (unsigned && input is { IsUnsignedWord: true })
			return new(M68kIntegerArithmeticKind.UnsignedShortDividend, GuardDivisor: guard);
		if (!unsigned && input is { Minimum: >= -65535, Maximum: <= 65535 } && divisor is { IsUnsignedWord: true })
			return new(M68kIntegerArithmeticKind.SignedByUnsignedWord, GuardDivisor: guard);
		if (!unsigned && input is { Minimum: > short.MinValue, Maximum: <= short.MaxValue })
			return new(M68kIntegerArithmeticKind.SignedShortDividend, GuardDivisor: guard);
		if (!unsigned && input is { Minimum: >= -65535, Maximum: <= 65535 })
			return new(M68kIntegerArithmeticKind.MixedShortDividend, GuardDivisor: guard);
		return null;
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

	internal static bool CanUseWordDivision(M68kIntegerRangeAnalysis.Bounds dividend,
		M68kIntegerRangeAnalysis.Bounds divisor, bool unsigned)
	{
		// DIVx.W takes a long dividend but packs the quotient and remainder
		// into two words. Even a remainder-only use needs a fitting quotient.
		if (unsigned)
			return divisor.IsUnsignedWord && divisor.Minimum > 0 && dividend.Minimum >= 0 &&
				dividend.Maximum / divisor.Minimum <= ushort.MaxValue;
		if (!divisor.IsSignedWord || divisor.Minimum <= 0 && divisor.Maximum >= 0 ||
			dividend.Minimum < int.MinValue || dividend.Maximum > int.MaxValue) return false;
		// The divisor closest to zero maximizes the quotient magnitude.
		// Use long arithmetic so MinValue / -1 fails the fit test safely.
		long closest = divisor.Minimum > 0 ? divisor.Minimum : divisor.Maximum;
		return FitsSignedWord(dividend.Minimum / closest) && FitsSignedWord(dividend.Maximum / closest);
	}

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
			if (!ops.Any(static i => i.Operation == M68kMachineOperation.Shift && i.Immediate == null)) continue;
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			var definitions = new Dictionary<int, int>();
			for (int index = 0; index < ops.Count; index++)
			{
				var shift = ops[index];
				foreach (var id in shift.Definitions) definitions[id] = index;
				if (shift is not { Operation: M68kMachineOperation.Shift, Immediate: null,
						Uses: [_, var count], Definitions: [var result] }) continue;
				int mask = function.Values[result].Kind == CilStackValueKind.Int64 ? 63 : 31;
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
	}

	// Native DIVx.L can discard the remainder. Release D2 only for an
	// isolated quotient after pairing so other divisions keep their ABI.
	private static void ReleaseQuotientScratch(M68kMachineFunction function, M68kMachineBlock block, M68kCpuTarget cpu)
	{
		int at = block.Instructions.FindIndex(static i => i.Operation == M68kMachineOperation.Divide);
		if (at < 0 || block.Instructions[at] is not { Definitions: [var result] } divide ||
			function.Values[result].Kind != CilStackValueKind.Int32 ||
			block.Instructions.Any(i => i.Id != divide.Id && i.Operation is
				M68kMachineOperation.Divide or M68kMachineOperation.Remainder or M68kMachineOperation.Call)) return;

		// On the 040/060 replacing a three-register MOVEM with two
		// individual saves can increase modeled cost. Keep the existing
		// allocation if more than one value spans the division.
		if (cpu != M68kCpuTarget.M68020 && function.PreserveCalleeSavedRegisters)
		{
			var before = block.Instructions.Take(at).SelectMany(static i => i.Definitions).ToHashSet();
			if (block.Instructions.Skip(at + 1).SelectMany(static i => i.Uses)
				.Where(before.Contains).Distinct().Skip(1).Any()) return;
		}
		// D0 is the explicit output and native DIVx.L leaves D1 intact.
		block.Instructions[at] = divide with { Clobbers = M68kRegisterSet.None };
	}

	private readonly record struct DivisionKey(int Left, int Right, bool Unsigned);

	private static void CombineDivisions(M68kMachineFunction function, M68kCpuTarget cpu, CompilationModule? module)
	{
		if (!function.Blocks.SelectMany(static block => block.Instructions).Where(static i =>
			i.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder).Skip(1).Any()) return;
		var definitions = function.Blocks.SelectMany(static block => block.Instructions)
			.SelectMany(instruction => instruction.Definitions.Select(value => (value, instruction)))
			.ToDictionary(static pair => pair.value, static pair => pair.instruction);
		var constants = new Dictionary<(CilStackValueKind, M68kMachineValueWidth, ulong), int>();
		var frameMemory = module is null ? null : new M68kArithmeticFrameMemory(function, module, definitions);
		var nextIdentity = -1;
		var available = new Dictionary<(int Block, DivisionKey Key), (M68kMachineInstruction First, int? Other)>();
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		M68kIntegerRangeAnalysis? ranges = null;
		bool combinedAny = false, registerDivisor = false, combinedExpression = false;
		foreach (var block in function.Blocks)
		{
			// Repeated pure integer expressions share a value number only
			// within the block. The operation, width, signedness and exact
			// input versions distinguish truncations and different masks.
			var expressions = new Dictionary<(M68kMachineOperation Operation, OpCode Code, CilStackValueKind Kind,
				M68kMachineValueWidth Width, int? Immediate, int X, int? Y), int>();
			var repeated = new HashSet<int>();
			var aliases = new Dictionary<int, int>();
			var memory = new Dictionary<M68kMemoryObject, int>();
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var instruction = block.Instructions[index];
				TrackFrameValues(instruction);
				TrackExpression(instruction);
				if (instruction.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
					instruction.Uses is not [var left, var right] ||
					instruction.Definitions is not [var result] ||
					function.Values[result].Kind is CilStackValueKind.Float32 or CilStackValueKind.Float64 ||
					function.Values[result].Width != M68kMachineValueWidth.Long)
					continue;
				var key = new DivisionKey(Canonical(left), Canonical(right), IsUnsigned(instruction));
				var owner = block;
				if (!available.TryGetValue((block.Id, key), out var previous))
				{
					// Only inherit a matching computation on a unique incoming
					// edge. Never hoist the first divide or speculate a fault.
					if (function.HasExceptionHandlers || block.LoopDepth != 0 ||
						block.Predecessors is not [var parent] || blocks[parent].LoopDepth != 0 ||
						!available.TryGetValue((parent, key), out previous) ||
						previous.First.Operation == instruction.Operation ||
						!ProfitablePair(blocks[parent], previous.First, instruction, index))
					{
						available.Add((block.Id, key), (instruction, null));
						continue;
					}
					owner = blocks[parent];
				}
				var first = previous.First;
				int reused;
				if (first.Operation == instruction.Operation)
				{
					// Its output is fixed to D0; keep an ordinary SSA copy if it must
					// survive another operation rather than extending that fixed live range.
					reused = PreserveResult(owner, first, first.Definitions[0]);
				}
				else if (previous.Other is { } saved) reused = saved;
				else
				{
					// The software core returns its remainder in D3; native long
					// division returns it in D2. Remainder-first pairs keep D0 as
					// the primary result and preserve their quotient in D2.
					var secondaryRegister = first.Operation == M68kMachineOperation.Divide && cpu == M68kCpuTarget.M68000
						? M68kRegister.D3 : M68kRegister.D2;
					var secondary = function.CreateValue(CilStackValueKind.Int32,
						M68kMachineValueWidth.Long, M68kRegisterSet.From(secondaryRegister), secondaryRegister);
					var combined = first with { Definitions = first.Definitions.Add(secondary.Id) };
					var firstIndex = owner.Instructions.FindIndex(candidate => candidate.Id == first.Id);
					owner.Instructions[firstIndex] = combined;
					definitions[secondary.Id] = combined;
					reused = PreserveResult(owner, combined, secondary.Id);
					available[(owner.Id, key)] = (combined, reused);
				}
				// PreserveResult inserts before the current position, so locate the
				// consumer again. The operand-evaluation instructions stay in place.
				index = block.Instructions.FindIndex(candidate => candidate.Id == instruction.Id);
				block.Instructions[index] = instruction with
				{
					Operation = M68kMachineOperation.Copy,
					Uses = ImmutableArray.Create(reused),
					Clobbers = M68kRegisterSet.None,
					MayThrow = false,
					SourceInstruction = null,
					ProducesConditionCodes = false
				};
				definitions[result] = block.Instructions[index];
				combinedAny = true;
				combinedExpression |= repeated.Contains(key.Left) || repeated.Contains(key.Right);
				registerDivisor |= !constants.ContainsValue(key.Right);
			}

			bool ProfitablePair(M68kMachineBlock parent, M68kMachineInstruction first, M68kMachineInstruction second, int at)
			{
				static bool Barrier(M68kMachineInstruction i) => i.IsSafepoint || i.LogicalCall != null ||
					i.Operation == M68kMachineOperation.Call;
				if (parent.Instructions.SkipWhile(i => i.Id != first.Id).Skip(1).Any(Barrier) ||
					block.Instructions.Take(at).Any(Barrier) ||
					first.MemoryEffect != M68kMachineMemoryEffect.None || second.MemoryEffect != M68kMachineMemoryEffect.None ||
					first.IsSafepoint || second.IsSafepoint) return false;
				ranges ??= new M68kIntegerRangeAnalysis(function);
				return ranges.Get(first.Uses[0]) is { } dividend && ranges.Get(first.Uses[1]) is { } divisor &&
					CanUseWordDivision(dividend, divisor, IsUnsigned(first)) &&
					(divisor.Minimum != divisor.Maximum || !BitOperations.IsPow2((uint)Math.Abs(divisor.Minimum)));
			}

			int PreserveResult(M68kMachineBlock owner, M68kMachineInstruction producer, int output)
			{
				var saved = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
					M68kRegisterSet.DataOrAddress);
				var copy = function.CreateInstruction(M68kMachineOperation.Copy, producer.IlOffset,
					uses: [output], definitions: [saved.Id], origin: producer.Origin);
				var producerIndex = owner.Instructions.FindIndex(candidate => candidate.Id == producer.Id);
				owner.Instructions.Insert(producerIndex + 1, copy);
				definitions[saved.Id] = copy;
				return saved.Id;
			}

			int Canonical(int value)
			{
				var visited = new HashSet<int>();
				while (value >= 0 && visited.Add(value))
				{
					if (aliases.TryGetValue(value, out var alias)) { value = alias; continue; }
					if (!definitions.TryGetValue(value, out var definition)) break;
					var kind = function.Values[value];
					if (definition.Operation == M68kMachineOperation.Constant && definition.ConstantValue is { } constant)
					{
						var constantKey = (kind.Kind, kind.Width, constant.Bits);
						if (!constants.TryGetValue(constantKey, out var identity))
							constants.Add(constantKey, identity = nextIdentity--);
						return identity;
					}
					if (definition is { Operation: M68kMachineOperation.Copy, Uses: [var source] } &&
						function.Values[source].Kind == kind.Kind && function.Values[source].Width == kind.Width)
					{
						value = source;
						continue;
					}
					break;
				}
				return value;
			}

			void TrackExpression(M68kMachineInstruction i)
			{
				if (i.IsSafepoint || i.Operation == M68kMachineOperation.Call ||
					(i.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				{
					expressions.Clear();
					return;
				}
				if (i is not { Definitions: [var result], SourceInstruction.OpCode: var op,
						MemoryEffect: M68kMachineMemoryEffect.None, MayThrow: false } ||
					i.Uses.Length is < 1 or > 2 || !Integer(result) || !i.Uses.All(Integer)) return;

				var type = function.Values[result];
				var first = function.Values[i.Uses[0]];
				bool supported = i.Operation switch
				{
					M68kMachineOperation.Copy => type.Kind != first.Kind || type.Width != first.Width,
					M68kMachineOperation.Convert => op == OpCodes.Conv_U1 || op == OpCodes.Conv_I1 ||
						op == OpCodes.Conv_U2 || op == OpCodes.Conv_I2 || op == OpCodes.Conv_U4 || op == OpCodes.Conv_I4,
					M68kMachineOperation.Negate => op == OpCodes.Neg,
					M68kMachineOperation.Not => op == OpCodes.Not,
					M68kMachineOperation.Shift => op == OpCodes.Shl || op == OpCodes.Shr || op == OpCodes.Shr_Un,
					M68kMachineOperation.And => op == OpCodes.And,
					M68kMachineOperation.Or => op == OpCodes.Or,
					M68kMachineOperation.Xor => op == OpCodes.Xor,
					M68kMachineOperation.Add => op == OpCodes.Add,
					M68kMachineOperation.Subtract => op == OpCodes.Sub,
					M68kMachineOperation.Multiply => op == OpCodes.Mul,
					_ => false
				};
				if (!supported) return;
				int? rhs = i.Uses.Length == 2 ? Canonical(i.Uses[1]) : null;
				var key = (i.Operation, op, type.Kind, type.Width, i.Immediate, Canonical(i.Uses[0]), rhs);
				if (!expressions.TryGetValue(key, out var identity))
					expressions.Add(key, identity = nextIdentity--);
				else repeated.Add(identity);
				aliases[result] = identity;

				bool Integer(int value) => function.Values[value].Kind == CilStackValueKind.Int32 ||
					CilStackValueLayout.IsSmall(function.Values[value].Kind);
			}

			void TrackFrameValues(M68kMachineInstruction instruction)
			{
				if (instruction.Operation == M68kMachineOperation.Call || instruction.IsSafepoint ||
					(instruction.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				{
					memory.Clear();
					return;
				}
				var accesses = frameMemory?.AccessesFor(instruction) ??
					(instruction.ExactMemoryAccesses.IsDefault ? [] : instruction.ExactMemoryAccesses);
				var reads = accesses.Where(static access => access.Kind == M68kExactMemoryAccessKind.Read).ToArray();
				var writes = accesses.Where(static access => access.Writes).ToArray();
				if ((instruction.MemoryEffect & M68kMachineMemoryEffect.Write) != 0 && writes.Length == 0)
				{
					memory.Clear();
					return;
				}
				var copied = new List<(M68kMemoryObject Destination, int Identity)>();
				if (reads is [var read] && writes is [var write] &&
					IsPrivateFrame(read.Object) && IsPrivateFrame(write.Object) &&
					read.Object.Size == write.Object.Size && read.Object.Size % 4 == 0 &&
					instruction.Operation is M68kMachineOperation.AggregateIndirectLoad or
						M68kMachineOperation.AggregateIndirectStore or M68kMachineOperation.AggregateIndirectCopy or
						M68kMachineOperation.LocalLoad or M68kMachineOperation.LocalStore or
						M68kMachineOperation.ArgumentLoad or M68kMachineOperation.ArgumentStore or
						M68kMachineOperation.AggregateFieldLoad)
				{
					for (var offset = 0; offset < read.Object.Size; offset += 4)
						copied.Add((write.Object with { Offset = write.Object.Offset + offset, Size = 4 },
							MemoryIdentity(read.Object with { Offset = read.Object.Offset + offset, Size = 4 })));
				}
				foreach (var written in writes)
					foreach (var old in memory.Keys.Where(written.Object.Overlaps).ToArray()) memory.Remove(old);
				foreach (var copy in copied) memory[copy.Destination] = copy.Identity;
				if (reads is [var scalarRead] && writes.Length == 0 &&
					IsPrivateFrame(scalarRead.Object) && instruction.Definitions is [var loaded] &&
					function.Values[loaded].Width == M68kMachineValueWidth.Long && scalarRead.Object.Size == 4 &&
					instruction.Operation is M68kMachineOperation.Load or M68kMachineOperation.LocalLoad or
						M68kMachineOperation.ArgumentLoad)
					aliases[loaded] = MemoryIdentity(scalarRead.Object);
				if (writes is [var scalarWrite] && reads.Length == 0 &&
					IsPrivateFrame(scalarWrite.Object) && scalarWrite.Object.Size == 4 && scalarWrite.ValueId is { } stored)
					memory[scalarWrite.Object] = Canonical(stored);
			}

			int MemoryIdentity(M68kMemoryObject location)
			{
				if (!memory.TryGetValue(location, out var identity)) memory[location] = identity = nextIdentity--;
				return identity;
			}
		}
		// Dead fixed-register input copies would otherwise overwrite a live
		// result and force the allocator to save and restore it.
		// With a register divisor the extra input constraint can instead
		// help coalesce D0 with the primary result on the 68000. Repeated
		// expressions leave additional fixed inputs and must be cleaned.
		if (combinedAny && (cpu != M68kCpuTarget.M68000 || !registerDivisor || combinedExpression))
			M68kMachineOptimizer.CleanAfterModuleRewrite(function);
	}

	private static bool IsPrivateFrame(M68kMemoryObject memory) =>
		memory.Kind is M68kMemoryObjectKind.FrameSlot or M68kMemoryObjectKind.ArgumentHome && memory.Size > 0;

	private static bool IsUnsigned(M68kMachineInstruction instruction) =>
		instruction.SourceInstruction?.OpCode == OpCodes.Div_Un || instruction.SourceInstruction?.OpCode == OpCodes.Rem_Un;
}
