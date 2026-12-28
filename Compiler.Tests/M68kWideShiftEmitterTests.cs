/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kWideShiftEmitterTests
{
	[Theory]
	[CpuBudget(912, 4944, 894, 1248, 882, 441, 882, 441, nameof(OpCodes.Shl), true, false, false)]
	[CpuBudget(962, 5290, 874, 1148, 918, 459, 918, 459, nameof(OpCodes.Shr), true, false, false)]
	[CpuBudget(900, 4974, 812, 1053, 856, 428, 856, 428, nameof(OpCodes.Shr_Un), true, false, false)]
	[CpuBudget(58, 10626, 50, 1874, 54, 782, 54, 782, nameof(OpCodes.Shl), false, false, false)]
	[CpuBudget(60, 10970, 52, 1913, 44, 815, 44, 815, nameof(OpCodes.Shr), false, false, false)]
	[CpuBudget(58, 10650, 50, 1817, 54, 782, 54, 782, nameof(OpCodes.Shr_Un), false, false, false)]
	[CpuBudget(52, 9142, 44, 1665, 40, 691, 40, 691, nameof(OpCodes.Shr), false, true, false)]
	[CpuBudget(52, 9142, 44, 1665, 40, 691, 40, 691, nameof(OpCodes.Shr_Un), false, true, false)]
	[CpuBudget(910, 4574, 890, 1092, 882, 409, 882, 409, nameof(OpCodes.Shl), true, false, true)]
	[CpuBudget(958, 5034, 860, 1036, 904, 434, 904, 434, nameof(OpCodes.Shr), true, false, true)]
	[CpuBudget(898, 4598, 812, 918, 856, 398, 856, 398, nameof(OpCodes.Shr_Un), true, false, true)]
	[CpuBudget(58, 10316, 50, 1781, 54, 751, 54, 751, nameof(OpCodes.Shl), false, false, true)]
	[CpuBudget(60, 10660, 52, 1820, 44, 784, 44, 784, nameof(OpCodes.Shr), false, false, true)]
	[CpuBudget(58, 10340, 50, 1724, 54, 751, 54, 751, nameof(OpCodes.Shr_Un), false, false, true)]
	[CpuBudget(52, 8832, 44, 1572, 40, 660, 40, 660, nameof(OpCodes.Shr), false, true, true)]
	[CpuBudget(52, 8832, 44, 1572, 40, 660, 40, 660, nameof(OpCodes.Shr_Un), false, true, true)]
	public void EveryBitAndCountMatchesClrWithinBoundedInstructionBudget(
		M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name,
		bool immediate, bool lowOnly, bool optimize)
	{
		var operation = name switch
		{
			nameof(OpCodes.Shl) => OpCodes.Shl,
			nameof(OpCodes.Shr) => OpCodes.Shr,
			nameof(OpCodes.Shr_Un) => OpCodes.Shr_Un,
			_ => throw new ArgumentOutOfRangeException(nameof(name))
		};
		var values = Enumerable.Range(0, 64).Select(bit => 1UL << bit)
			.Concat(new ulong[] { 0, ulong.MaxValue, 0x89abcdef01234567, 0x0123456789abcdef, 0x8000000000ffffff }).ToArray();
		var counts = Enumerable.Range(0, 64).Concat(new[] { -65, -1, 64, 65, 127, int.MinValue, int.MaxValue });
		var bus = new TestBus(0x4000);
		using var cpu = M68kCoreFactory.Default.Create(model, bus);
		// Count each immediate body and the single variable body once.
		// Sum the worst execution for each of the 64 distinct counts.
		int size = 0;
		long total = 0;
		foreach (var count in counts)
		{
			var assembler = new M68kAssembler();
			M68kWideShiftEmitter.Emit(assembler, operation, immediate ? count : null, label => label, lowOnly, target);
			assembler.EmitWord(0x4E75);
			if (optimize) assembler.OptimizeForCpu(target);
			var code = assembler.Link(0x100, new Dictionary<string, uint>()).Bytes;
			code.CopyTo(bus.Memory, 0x100);
			long peak = 0;
			foreach (var value in values)
			{
				bus.WriteLong(0x3F00, 0x20);
				cpu.Reset(0x100, 0x3F00);
				for (var register = 0; register < 8; register++) cpu.State.D[register] = 0xA5A50000u + (uint)register;
				for (var register = 0; register < 7; register++) cpu.State.A[register] = 0x2000u + (uint)register * 4;
				cpu.State.D[0] = (uint)(value >> 32);
				cpu.State.D[1] = (uint)value;
				cpu.State.D[2] = unchecked((uint)count) | 0x65FFFFC0u;
				for (var instruction = 0; instruction < 40 && cpu.State.ProgramCounter != 0x20; instruction++)
					cpu.ExecuteInstruction();
				Assert.False(cpu.State.Halted);
				Assert.Equal(0x20u, cpu.State.ProgramCounter);
				var expected = operation == OpCodes.Shl ? value << count
					: operation == OpCodes.Shr ? unchecked((ulong)((long)value >> count)) : value >> count;
				peak = Math.Max(peak, (long)cpu.State.Cycles);
				if (lowOnly) Assert.Equal((uint)expected, cpu.State.D[1]);
				else Assert.Equal(expected, ((ulong)cpu.State.D[0] << 32) | cpu.State.D[1]);
				for (var register = immediate || lowOnly ? 3 : 4; register < 8; register++)
					Assert.Equal(0xA5A50000u + (uint)register, cpu.State.D[register]);
				for (var register = 0; register < 7; register++)
					Assert.Equal(0x2000u + (uint)register * 4, cpu.State.A[register]);
				Assert.Equal(0x3F04u, cpu.State.A[7]);
			}
			if (count is < 0 or >= 64) continue;
			if (immediate || count == 0) size += code.Length;
			total += peak;
		}
		Assert.InRange(size, 1, bytes);
		Assert.InRange(total, 1, cycles);
	}
}
