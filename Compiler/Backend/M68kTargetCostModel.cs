/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal readonly record struct M68kTargetCost(
	long Bytes,
	long Cycles,
	long AddedLiveValuePressure)
{
	public static M68kTargetCost operator +(
		M68kTargetCost left,
		M68kTargetCost right) =>
		new(
			left.Bytes + right.Bytes,
			left.Cycles + right.Cycles,
			left.AddedLiveValuePressure + right.AddedLiveValuePressure);
}

internal static class M68kTargetCostModel
{
	// Use a single accumulator for n * x. The original source may be
	// needed once after the first shift, and dies before the bias is added.
	// Keep both immediate counts in the 1..8 range on all four targets.
	internal static bool TryPlanProgressionScale(int count, out int shift, out int adjust, out int tail)
	{
		shift = adjust = tail = 0;
		if (count is < 2 or > 256) return false;
		uint scale = (uint)count;
		if (!System.Numerics.BitOperations.IsPow2(scale))
		{
			tail = System.Numerics.BitOperations.TrailingZeroCount(scale);
			scale >>= tail;
			if (System.Numerics.BitOperations.IsPow2(scale - 1)) adjust = 1;
			else if (System.Numerics.BitOperations.IsPow2(scale + 1)) adjust = -1;
			else return false;
			scale = (uint)((int)scale - adjust);
		}
		shift = System.Numerics.BitOperations.Log2(scale);
		return true;
	}

	// Only the low 16 bits of the two cross products reach the result.
	// Signed and unsigned multiplication agree on these bits. The 68000
	// charges two clocks per one bit (MULU) or bit transition (MULS),
	// including the transition from an implicit zero below bit zero.
	internal readonly record struct LowProduct(ushort Factor, bool Signed, bool Subtract, int Cycles);

	internal static int M68000UnsignedWordMultiply(ushort immediate) =>
		42 + 2 * System.Numerics.BitOperations.PopCount((uint)immediate);

	internal static LowProduct PlanM68000LowProduct(ushort factor, bool allowNegation)
	{
		var direct = Select(factor, false);
		if (!allowNegation) return direct;
		// Subtraction in place of addition absorbs the change of sign.
		var opposite = Select(unchecked((ushort)-factor), true);
		return opposite.Cycles < direct.Cycles ? opposite : direct;

		static LowProduct Select(ushort value, bool subtract)
		{
			int ones = System.Numerics.BitOperations.PopCount((uint)value);
			int transitions = System.Numerics.BitOperations.PopCount((uint)((value ^ value << 1) & 0xFFFF));
			return new(value, transitions < ones, subtract, 42 + 2 * Math.Min(ones, transitions));
		}
	}

	// Both alternatives use just the result register. On the MC68000 an
	// immediate long shift/rotate takes 8 + 2n clocks, SWAP takes 4, and
	// ANDI to Dn takes 8 (word) or 16 (long). Only a hot loop can buy speed
	// with extra instruction words. Compare unweighted costs per iteration.
	internal static bool PreferM68000RotatedShift(int count, bool left, bool hotLoop)
	{
		if (!hotLoop || count is < 9 or > 15) return false;
		var shifts = new M68kTargetCost(4, 16 + 2 * count, 0);
		var rotateAndMask = new M68kTargetCost(left ? 8 : 10,
			4 + 8 + 2 * (16 - count) + (left ? 8 : 16), 0);
		return Accept(shifts, rotateAndMask, M68kCpuTarget.M68000);
	}

	public static M68kTargetCost Estimate(
		IEnumerable<M68kMachineInstruction> instructions,
		M68kCpuTarget cpu,
		int loopDepth = 0, bool sizeFirstEncodings = false)
	{
		var cost = new M68kTargetCost();
		var values = new HashSet<int>();
		foreach (var instruction in instructions)
		{
			var bytes = sizeFirstEncodings && cpu == M68kCpuTarget.M68000 &&
				instruction.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder
					? instruction.SourceInstruction?.OpCode == System.Reflection.Emit.OpCodes.Div_Un ||
						instruction.SourceInstruction?.OpCode == System.Reflection.Emit.OpCodes.Rem_Un ? 22 : 60
					: EstimatedBytes(instruction);
			var cycles = EstimatedCycles(instruction, cpu);
			var loopWeight = 1L;
			for (var depth = 0; depth < loopDepth && loopWeight < 1_000_000; depth++)
			{
				loopWeight *= 10;
			}
			values.UnionWith(instruction.Uses);
			values.UnionWith(instruction.Definitions);
			cost += new M68kTargetCost(bytes, cycles * loopWeight, 0);
		}
		return cost with
		{
			AddedLiveValuePressure = Math.Max(0, values.Count - 4)
		};
	}

	public static bool Accept(
		M68kTargetCost before,
		M68kTargetCost after,
		M68kCpuTarget cpu, bool sizeFirst = false)
	{
		if (sizeFirst) return after.Bytes < before.Bytes;
		if (after.Bytes <= before.Bytes && after.Cycles <= before.Cycles &&
			after.AddedLiveValuePressure <= before.AddedLiveValuePressure)
		{
			return true;
		}
		var sizeWeight = cpu switch
		{
			M68kCpuTarget.M68000 => 2.0,
			M68kCpuTarget.M68020 => 1.0,
			_ => 0.5
		};
		return Score(after, sizeWeight) < Score(before, sizeWeight);
	}

	public static long Score(M68kTargetCost cost, M68kCpuTarget cpu)
	{
		var sizeWeight = cpu switch
		{
			M68kCpuTarget.M68000 => 2.0,
			M68kCpuTarget.M68020 => 1.0,
			_ => 0.5
		};
		return checked((long)Math.Ceiling(Score(cost, sizeWeight)));
	}

	private static double Score(M68kTargetCost cost, double sizeWeight) =>
		cost.Cycles + sizeWeight * cost.Bytes +
		cost.AddedLiveValuePressure * 16.0;

	private static int EstimatedBytes(M68kMachineInstruction instruction) =>
		instruction.Operation switch
		{
			M68kMachineOperation.Copy => 2,
			M68kMachineOperation.Constant =>
				instruction.ConstantValue is { } constant &&
				constant.TryGetIntegral(out var value) && value is >= -128 and <= 127
					? 2
					: 6,
			M68kMachineOperation.Call => 4,
			M68kMachineOperation.Multiply or M68kMachineOperation.Divide or
				M68kMachineOperation.Remainder => 4,
			M68kMachineOperation.Branch or M68kMachineOperation.ConditionalBranch => 2,
			M68kMachineOperation.Switch => 8,
			M68kMachineOperation.Return => 2,
			_ => 2
		};

	private static int EstimatedCycles(
		M68kMachineInstruction instruction,
		M68kCpuTarget cpu)
	{
		var classic = instruction.Operation switch
		{
			M68kMachineOperation.Copy => 4,
			M68kMachineOperation.Constant => 8,
			M68kMachineOperation.Multiply => 42,
			M68kMachineOperation.Divide or M68kMachineOperation.Remainder => 140,
			M68kMachineOperation.Call => 32,
			M68kMachineOperation.Branch => 10,
			M68kMachineOperation.ConditionalBranch => 10,
			M68kMachineOperation.Return => 16,
			_ => 8
		};
		return cpu == M68kCpuTarget.M68000
			? classic
			: cpu == M68kCpuTarget.M68020
				? Math.Max(2, classic / 2)
				: Math.Max(1, classic / 3);
	}
}
