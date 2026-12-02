/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kUnsignedAdditionCheckTests
{
	[Theory]
	[InlineData(0, 0, 0)]
	[InlineData(0xFFFFFFFEu, 1, uint.MaxValue)]
	[InlineData(0xFFFFFFFEu, 2, 0)]
	[InlineData(0x80000000u, 0x7FFFFFFFu, uint.MaxValue)]
	[InlineData(0x80000000u, 0x80000000u, 0)]
	public void CarryReplacesTheUnsignedBoundsCheck(uint address, uint offset, uint expected)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { FoldUnsignedAdditionChecks = true },
			GeneratedCodeSizeRanges = [("start", "end")],
		};
		a.Mark("start");
		a.EmitWord(0x70FF); // MOVEQ #-1,D0
		a.EmitWord(0x9082); // SUB.L D2,D0
		a.EmitWord(0xB280); // CMP.L D0,D1
		a.EmitBranch(M68kCondition.Higher, "overflow");
		a.EmitWord(0xD282); // ADD.L D2,D1
		a.EmitWord(0x2001); // MOVE.L D1,D0
		EmitReturn();
		a.Mark("overflow");
		a.EmitWord(0x7000);
		EmitReturn();
		a.Mark("end");

		a.OptimizeForCpu(M68kCpuTarget.M68000, peepholeOptimization: M68kPeepholeOptimizationMode.Bounded);
		var image = a.Link(0x10000, new Dictionary<string, uint>());
		Assert.Equal(0xD282, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes));
		Assert.Equal(0x6500, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(2)) & 0xFF00);

		var bus = new TestBus(0x20000);
		image.Bytes.CopyTo(bus.Memory, 0x10000);
		bus.WriteLong(0x18000, 0x1000);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(0x10000, 0x18000);
		cpu.State.D[1] = address;
		cpu.State.D[2] = offset;
		for (var i = 0; i < 12 && cpu.State.ProgramCounter != 0x1000; i++)
			cpu.ExecuteInstruction();
		Assert.Equal(0x1000u, cpu.State.ProgramCounter);
		Assert.Equal(expected, cpu.State.D[0]);

		void EmitReturn()
		{
			var position = a.Offset;
			a.EmitWord(0x4E75);
			a.SetInstructionEffects(position, new(1, 0, 0, 0x80,
				M68kConditionCodeSet.None, M68kConditionCodeSet.None,
				M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
		}
	}
}
