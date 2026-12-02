/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class HunkPlatformBaseSlotTests
{
	[Theory]
	[InlineData(0x1000u)]
	[InlineData(0x21000u)]
	public void ReadersAndInitializerUseTheSameMovedWord(uint origin)
	{
		const string slot = "_TestBase";
		var a = new M68kAssembler
		{
			CompactHunkAddresses = true,
			GeneratedCodeSizeOptions = new() { PlaceHunkPlatformBaseSlots = true },
		};
		a.Mark("method:early");
		EmitRead();
		a.Mark("method:early:end");
		while (a.Offset < 0x4000) a.EmitWord(0x4E71);
		a.Mark("method:boundary");
		a.EmitWord(0x4E75);
		a.Mark("method:boundary:end");
		while (a.Offset < 0x8100) a.EmitWord(0x4E71);
		a.Mark("method:initialize");
		a.EmitWord(0x23CE); // MOVE.L A6,abs.l
		a.EmitAddress(slot, storeAddressScratchRegister: M68kRegister.A2);
		a.EmitWord(0x4E75);
		a.Mark("method:initialize:end");
		a.Mark("method:late");
		EmitRead();
		a.Mark("method:late:end");
		while (a.Offset < 0x9000) a.EmitWord(0x4E71);
		a.MarkDataStart();
		a.MarkWritableDataStart();
		a.Mark(slot);
		a.EmitLong(0x11223344);
		a.TrackHunkPlatformBaseSlot(slot);

		var result = a.Link(origin, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Empty(result.Relocations);
		Assert.Equal(result.Labels["method:boundary:end"], result.Labels[slot]);

		const uint stack = 0x39000, sentinel = 0x800;
		var bus = new TestBus(0x40000);
		result.Bytes.CopyTo(bus.Memory, (int)origin);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		Assert.Equal(0x11223344u, Run("method:early", 0));
		Assert.Equal(0xCAFEBABEu, Run("method:initialize", 0xCAFEBABE));
		Assert.Equal(0xCAFEBABEu, Run("method:late", 0));
		Assert.Equal(0xCAFEBABEu, Run("method:early", 0));

		uint Run(string entry, uint input)
		{
			bus.WriteLong(stack, sentinel);
			cpu.Reset(origin + (uint)result.Labels[entry], stack);
			cpu.State.A[6] = input;
			for (var i = 0; i < 10 && cpu.State.ProgramCounter != sentinel; i++)
				cpu.ExecuteInstruction();
			Assert.Equal(sentinel, cpu.State.ProgramCounter);
			return cpu.State.A[6];
		}

		void EmitRead()
		{
			a.EmitWord(0x2C79); // MOVEA.L abs.l,A6
			a.EmitAddress(slot);
			a.EmitWord(0x4E75);
		}
	}

	[Theory]
	[InlineData(false, 6)]
	[InlineData(true, 8)]
	public void RemovesRepeatedMoveqOnlyOnTheStorePath(bool alternateEntry, int bodyBytes)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { FoldRepeatedMoveqAfterStore = true },
		};
		if (alternateEntry) a.EmitBranch(M68kCondition.Equal, "repeat");
		a.Mark("body");
		a.EmitWord(0x70FF); // MOVEQ #-1,D0
		a.EmitWord(0x2280); // MOVE.L D0,(A1)
		a.Mark("repeat");
		a.EmitWord(0x70FF);
		a.EmitWord(0x4E75);
		a.Mark("end");
		a.MarkDataStart();

		var result = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(bodyBytes, result.Labels["end"] - result.Labels["body"]);
	}
}
