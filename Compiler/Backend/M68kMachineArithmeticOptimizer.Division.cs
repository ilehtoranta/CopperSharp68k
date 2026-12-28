/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineArithmeticOptimizer
{
	// If every possible divisor is larger in magnitude than the
	// dividend, both results are known. Substitute the original
	// dividend for the remainder and leave evaluation of effectful
	// operands in place, even when the quotient is the only result.
	private static void SimplifyBoundedDivisions(M68kMachineFunction function)
	{
		M68kIntegerRangeAnalysis? ranges = null;
		M68kKnownBits? known = null;
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			for (int i = 0; i < block.Instructions.Count; i++)
			{
				var op = block.Instructions[i];
				if (op.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
					op.IsSafepoint || op.ProducesConditionCodes || op.ConsumesConditionCodes ||
					op.MemoryEffect != M68kMachineMemoryEffect.None || op.LogicalCall != null ||
					op.SourceInstruction is not { IsVolatile: false, OpCode: var code } ||
					code != OpCodes.Div && code != OpCodes.Div_Un && code != OpCodes.Rem && code != OpCodes.Rem_Un ||
					op.Uses is not [var left, var right] || op.Definitions is not [var result] ||
					!Int32(result) || !Integer(left) || !Integer(right)) continue;

				ranges ??= new(function);
				known ??= new(function);
				bool unsigned = IsUnsigned(op);
				var x = ranges.Get(left);
				var y = ranges.Get(right);
				var bits = known.Get(right);
				long high, low;
				if (unsigned)
				{
					high = ~known.Get(left).Zero;
					if (x is { Minimum: >= 0 } or { Maximum: < 0 })
						high = Math.Min(high, unchecked((uint)x.Value.Maximum));
					low = bits.One;
					if (y is { Minimum: >= 0 } or { Maximum: < 0 })
						low = Math.Max(low, unchecked((uint)y.Value.Minimum));
				}
				else
				{
					if (x is not { } signed) continue;
					high = Math.Max(Math.Abs(signed.Minimum), Math.Abs(signed.Maximum));
					low = y is { Minimum: > 0 } ? y.Value.Minimum : y is { Maximum: < 0 } ? -y.Value.Maximum : 0;
					// A positive value must contain the known ones. For
					// a negative value, negate the largest possible bit pattern.
					low = Math.Max(low, Math.Min(bits.One, (long)bits.Zero + 1));
				}
				(int Value, uint Mask)? part = null;
				if (unsigned && y is { } bound && bound.Minimum == bound.Maximum &&
					BitOperations.IsPow2(unchecked((uint)bound.Minimum)))
				{
					block.Instructions[i] = op with { MayThrow = false };
					if (high >= low)
						part = ExtractPackedPart(function, ranges, known, left, unchecked((uint)bound.Minimum),
							op.Operation == M68kMachineOperation.Remainder);
				}
				if (high >= low && part == null) continue;

				function.Values[result] = function.Values[result] with
				{
					AllowedRegisters = M68kRegisterSet.Data, PrecoloredRegister = null
				};
				if (IsPrivateOperandCopy(function, left, op.Id))
					function.Values[left] = function.Values[left] with
					{
						AllowedRegisters = M68kRegisterSet.Data, PrecoloredRegister = null
					};

				block.Instructions[i] = part == null && op.Operation == M68kMachineOperation.Divide
					? M68kMachineOptimizer.AsConstant(op, M68kMachineConstant.Int32(0))
					: M68kMachineOptimizer.AsCopy(op, part?.Value ?? left);
				if (part is { Mask: not uint.MaxValue } masked)
				{
					var literal = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data);
					var constant = function.CreateInstruction(M68kMachineOperation.Constant, op.IlOffset,
						definitions: [literal.Id]);
					block.Instructions.Insert(i++, M68kMachineOptimizer.AsConstant(constant,
						M68kMachineConstant.Int32(unchecked((int)masked.Mask))));
					block.Instructions[i] = block.Instructions[i] with
					{
						Operation = M68kMachineOperation.And, Uses = [masked.Value, literal.Id],
						SourceInstruction = new CilInstruction(op.IlOffset, OpCodes.And, null, op.SourceInstruction.NextOffset)
					};
				}
				changed = true;
			}
		}
		if (changed) M68kMachineOptimizer.CleanAfterDivisionFold(function);

		bool Integer(int id) => Int32(id) ||
			CilStackValueLayout.IsSmall(function.Values[id].Kind) &&
			!function.Values[id].IsGcReference && !function.ManagedByrefTypes.ContainsKey(id);
		bool Int32(int id) => function.Values[id] is { Kind: CilStackValueKind.Int32,
			Width: M68kMachineValueWidth.Long, IsGcReference: false } && !function.ManagedByrefTypes.ContainsKey(id);
	}

	// Use a consumed divisor as the secondary result in a leaf
	// with no values crossing the division or additional register pressure.
	private static void ReuseDivisor(M68kMachineFunction function, M68kCpuTarget cpu,
		Dictionary<int, M68kIntegerArithmeticPlan> plans, M68kIntegerRangeAnalysis ranges)
	{
		// The entry point can use D2/D3 for free. Keep D1 for long
		// shift counts when there is no register save to eliminate.
		if (!function.RequiresCalleeSaves && cpu == M68kCpuTarget.M68000 ||
			function.Blocks is not [var block] || block.LoopDepth != 0) return;
		for (int i = 0; i < block.Instructions.Count; i++)
		{
			var div = block.Instructions[i];
			if (div.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
				(div.Operation == M68kMachineOperation.Divide && div.Definitions.Length != 2) ||
				div.Definitions.Length == 0 || function.Values[div.Definitions[0]].Kind != CilStackValueKind.Int32 ||
				div.Uses is not [var x, var y] ||
				!IsPrivateOperandCopy(function, y, div.Id)) continue;
			// A second division, a value live across this one or the
			// evaluation of two compound operands can already need D2.
			// In that case reusing D1 may only add a register shuffle.
			if (block.Instructions.Take(i).Any(op => op.Operation == M68kMachineOperation.Shift && op.Immediate == null) ||
				block.Instructions.Any(op => op.Id != div.Id && op.Operation is
				M68kMachineOperation.Divide or M68kMachineOperation.Remainder or M68kMachineOperation.Call)) return;
			bool native = !plans.TryGetValue(div.Id, out var plan);
			if (native ? cpu == M68kCpuTarget.M68000 :
				div.Definitions.Length != 2 || plan!.Kind is not (
					M68kIntegerArithmeticKind.UnsignedPowerOfTwoDivision or M68kIntegerArithmeticKind.SignedWordDivision or
					M68kIntegerArithmeticKind.UnsignedWordDivision or M68kIntegerArithmeticKind.SignedRegisterWordDivision or
					M68kIntegerArithmeticKind.UnsignedRegisterWordDivision)) return;
			if (native && !IsUnsigned(div) && ranges.Get(x) is not { Minimum: > int.MinValue } &&
				ranges.Get(y) is not ({ Minimum: >= 0 } or { Maximum: < -1 })) return;
			var defs = block.Instructions.Take(i).SelectMany(op => op.Definitions.Select(id => (id, op)))
				.ToDictionary(p => p.id, p => p.op);
			if (block.Instructions.Skip(i + 1).SelectMany(op => op.Uses).Any(defs.ContainsKey) ||
				(Compound(x) && Compound(y))) return;

			bool Compound(int id)
			{
				while (defs.TryGetValue(id, out var op))
				{
					if (op.Uses.Length != 1) return op.Uses.Length > 1;
					id = op.Uses[0];
				}
				return false;
			}
			if (div.Definitions is [_, var secondary])
				function.Values[secondary] = function.Values[secondary] with
				{
					AllowedRegisters = M68kRegisterSet.From(M68kRegister.D1), PrecoloredRegister = M68kRegister.D1
				};
			block.Instructions[i] = div with { Clobbers = div.Definitions.Length == 2
				? M68kRegisterSet.None : M68kRegisterSet.From(M68kRegister.D1) };
			if (native) plans.Add(div.Id, new(M68kIntegerArithmeticKind.NativeDivisorRemainder));
		}
	}

	// A forced bit proves the divisor nonzero even when it may
	// have either sign. Otherwise retain the interval proof.
	private static M68kIntegerRangeAnalysis.Bounds? DivisionBounds(M68kKnownBits.Bits bits,
		M68kIntegerRangeAnalysis.Bounds? range, out bool nonzero)
	{
		nonzero = bits.One != 0 || range is { Minimum: > 0 } or { Maximum: < 0 };
		if (range is not { Minimum: >= 0 } && (bits.Zero & 0x80000000u) == 0) return range;
		long lower = Math.Max(bits.One, range?.Minimum ?? 0L);
		long upper = Math.Min(~bits.Zero, range?.Maximum ?? int.MaxValue);
		return lower <= upper ? new(lower, upper) : range;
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

	// Long division in base 2^n often constructs a new dividend
	// from the previous remainder and the next digit. DIVU.W is safe
	// exactly when the high word is smaller than the divisor.
	private static bool FitsWordQuotient(M68kMachineFunction function, int dividend, int divisor,
		M68kIntegerRangeAnalysis ranges, M68kKnownBits known)
	{
		if ((~known.Get(dividend).Zero >> 16) < divisor) return true;
		if (Producer(function, known, dividend) is not { Operation: M68kMachineOperation.Or or M68kMachineOperation.Add or
			M68kMachineOperation.Xor, Uses: [var a, var b], MayThrow: false }) return false;
		return Fits(a, b) || Fits(b, a);

		bool Fits(int high, int low)
		{
			if (Producer(function, known, high) is not { Operation: M68kMachineOperation.Shift,
				SourceInstruction.OpCode: var shift, Uses: [var input], Immediate: int count } ||
				shift != OpCodes.Shl || count is < 1 or > 31 ||
				ranges.Get(input) is not { Minimum: >= 0 } upper || upper.Maximum > int.MaxValue ||
				ranges.Get(low) is not { Minimum: >= 0 } lower)
				return false;
			// OR and XOR cannot exceed the sum of nonnegative inputs.
			return (upper.Maximum << count) + lower.Maximum < ((long)divisor << 16);
		}
	}

	private static (int Value, uint Mask)? ExtractPackedPart(M68kMachineFunction function, M68kIntegerRangeAnalysis ranges,
		M68kKnownBits known, int value, uint divisor, bool remainder)
	{
		if (function.Blocks is not [var block] || block.LoopDepth != 0 || divisor == 1 ||
			Producer(function, known, value) is not { Operation: M68kMachineOperation.Or or
			M68kMachineOperation.Xor or M68kMachineOperation.Add, Uses: [var a, var b], MayThrow: false,
			Definitions: [var packed] }) return null;
		// If the caller also uses the assembled value, keeping both
		// original fields live can cost more than dividing the result.
		var aliases = new HashSet<int> { packed };
		foreach (var use in block.Instructions)
		{
			if (!use.Uses.Any(aliases.Contains)) continue;
			if (use is { Operation: M68kMachineOperation.Copy, Definitions: [var id] }) aliases.Add(id);
			else if (use.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
				!IsUnsigned(use) || use.Uses is not [var x, var y] || !aliases.Contains(x) ||
				!ranges.TryGetConstant(y, out var d) || unchecked((uint)d) != divisor) return null;
		}
		return Match(a, b) ?? Match(b, a);

		(int, uint)? Match(int high, int low)
		{
			if (!Fits(low, divisor - 1)) return null;
			if (remainder)
				return (known.Get(high).Zero & (divisor - 1)) == divisor - 1 &&
					function.Values[low].PrecoloredRegister == null ? (low, uint.MaxValue) : null;
			if (Producer(function, known, high) is not { Operation: M68kMachineOperation.Shift,
				SourceInstruction.OpCode: var shift, Immediate: int n, Uses: [var input] } ||
				shift != OpCodes.Shl || (1u << n) != divisor || !Fits(input, uint.MaxValue)) return null;
			if (function.Values[input].PrecoloredRegister != null &&
				known.Definitions.TryGetValue(input, out var copy) && copy is { Operation: M68kMachineOperation.Copy,
					Uses: [var original], MayThrow: false, MemoryEffect: M68kMachineMemoryEffect.None } &&
				function.Values[original].Kind == function.Values[input].Kind &&
				function.Values[original].Width == function.Values[input].Width)
				input = original;
			if (function.Values[input].PrecoloredRegister != null) return null;
			return (input, Fits(input, uint.MaxValue >> n) ? uint.MaxValue : uint.MaxValue >> n);
		}

		bool Fits(int id, uint mask) =>
			function.Values[id] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false } &&
			!function.ManagedByrefTypes.ContainsKey(id) &&
			(~known.Get(id).Zero <= mask || ranges.Get(id) is { Minimum: >= 0 } range && range.Maximum <= mask);
	}

	private static M68kMachineInstruction? Producer(M68kMachineFunction function, M68kKnownBits known, int value)
	{
		while (function.Values[value] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } &&
			known.Definitions.TryGetValue(value, out var op))
		{
			if (op.Operation != M68kMachineOperation.Copy || op.Uses is not [var source]) return op;
			value = source;
		}
		return null;
	}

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

	// Unsigned division by 1 << k partitions the dividend at bit k.
	// Keep the original argument evaluation. Replace only a private
	// staging copy of the power by its unshifted count.
	private static void SelectBitPartitions(M68kMachineFunction function, M68kCpuTarget cpu, bool optimizeDivisions)
	{
		Dictionary<int, int>? uses = null;
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			var ops = block.Instructions;
			if (!ops.Any(static i => i.Operation == M68kMachineOperation.Shift && i.Immediate == null) ||
				!ops.Any(static i => i.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder))
				continue;
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			var defs = new Dictionary<int, int>();
			for (int i = 0; i < ops.Count; i++)
			{
				var div = ops[i];
				foreach (int result in div.Definitions) defs[result] = i;
				if (div.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
					!IsUnsigned(div) || div.IsSafepoint || div.ProducesConditionCodes || div.ConsumesConditionCodes ||
					div.Uses is not [var x, var y] || !Int32(x) || div.Definitions.Length is < 1 or > 2 ||
					!Int32(div.Definitions[0]) || !Int32(y) || !defs.TryGetValue(y, out int where) ||
					ops[where] is not { Operation: M68kMachineOperation.Copy, Uses.Length: 1 } copy ||
					!defs.TryGetValue(Source(y, out bool exclusive), out int at) ||
					ops[at] is not { Operation: M68kMachineOperation.Shift, Immediate: null, MayThrow: false,
						ProducesConditionCodes: false, ConsumesConditionCodes: false,
						SourceInstruction.OpCode: var shift, Uses: [var baseValue, var count] } ||
					!Int32(baseValue) || !Int32(count) || !defs.TryGetValue(Source(baseValue, out _), out int start) ||
					ops[start] is not { Operation: M68kMachineOperation.Constant, ConstantValue: { } literal })
					continue;
				bool reverse = shift == OpCodes.Shr_Un;
				if (reverse ? (uint)literal.Bits != 0x80000000u : shift != OpCodes.Shl || literal.Bits != 1) continue;
				// Recomputing a shared power on the 040/060 can cost
				// more than retaining the original native divide.
				if (!optimizeDivisions || !exclusive && cpu is (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
					uses.GetValueOrDefault(y) != 1 || function.Values[y].PrecoloredRegister != M68kRegister.D1 ||
					!defs.TryGetValue(count, out int staging) ||
					ops[staging] is not { Operation: M68kMachineOperation.Copy, Uses: [var raw], MayThrow: false,
						MemoryEffect: M68kMachineMemoryEffect.None } || !Int32(raw))
				{
					ops[i] = div with { DivisorKnownNonZero = true };
					continue;
				}

				// The low five bits of ~k and (31 - k) both name the
				// complementary shift. Do not retain a separate subtraction.
				if (defs.TryGetValue(Source(raw, out _), out int expression) &&
					ops[expression] is { SourceInstruction.OpCode: var op, MayThrow: false,
						MemoryEffect: M68kMachineMemoryEffect.None } transform &&
					(transform is { Operation: M68kMachineOperation.Not, Uses.Length: 1 } && op == OpCodes.Not ||
					 transform is { Operation: M68kMachineOperation.Subtract, Uses: [var top, _] } &&
					 op == OpCodes.Sub && Int32(top) && defs.TryGetValue(Source(top, out _), out int limit) &&
					 ops[limit] is { Operation: M68kMachineOperation.Constant, ConstantValue: { } amount } &&
					 (amount.Bits & 31) == 31) && Int32(transform.Uses[^1]))
				{
					raw = transform.Uses[^1];
					reverse = !reverse;
				}

				ops[where] = copy with { Uses = [raw] };
				ops[i] = div with
				{
					Operation = div.Operation == M68kMachineOperation.Remainder
						? M68kMachineOperation.ShiftRemainder : M68kMachineOperation.ShiftQuotient,
					Immediate = reverse ? 1 : 0, MayThrow = false,
					Clobbers = div.Operation == M68kMachineOperation.Remainder && div.Definitions.Length == 1 && cpu == M68kCpuTarget.M68000
						? M68kRegisterSet.From(M68kRegister.D1, M68kRegister.D2) : M68kRegisterSet.From(M68kRegister.D1)
				};
				changed = true;
			}

			int Source(int value, out bool exclusive)
			{
				exclusive = uses.GetValueOrDefault(value) == 1;
				while (defs.TryGetValue(value, out int index) && ops[index] is
					{ Operation: M68kMachineOperation.Copy, Uses: [var source], MayThrow: false,
						MemoryEffect: M68kMachineMemoryEffect.None } && Int32(source))
				{
					value = source;
					exclusive &= uses.GetValueOrDefault(value) == 1;
				}
				return value;
			}
			bool Int32(int id) => function.Values[id] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long };
		}
		if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(function);
	}
}
