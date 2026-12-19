/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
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
	[InlineData(false)]
	[InlineData(true)]
	public void PacksTheFunctionTableAndPreservesTheInitializerTiming(bool hasScratch)
	{
		const string slot = "_TestBase";
		const string boundary = "method:boundary";
		const string lookup = "method:lookup";
		const string first = "method:read-first";
		const string second = "method:read-second";
		const string initialize = "method:initialize";
		var a = new M68kAssembler
		{
			CompactHunkAddresses = true,
			GeneratedCodeSizeOptions = new() { PlaceHunkPlatformBaseSlots = true },
		};
		a.EmitJmp(initialize, external: false);
		var entryEnd = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x10800);
		a.Mark(boundary);
		a.EmitWord(0x4E75);
		a.Mark(boundary + ":end");
		Pad(0x11100);
		EmitRead(first);
		Pad(0x11200);
		a.Mark(initialize);
		a.EmitWord(0x23CE); // MOVE.L A6,abs.l
		a.EmitAddress(slot, storeAddressScratchRegister: hasScratch ? M68kRegister.A2 : null);
		a.EmitWord(0x4E75);
		a.Mark(initialize + ":end");
		Pad(0x11800);
		EmitRead(second);
		Pad(0x19000);
		a.Mark(lookup);
		a.EmitWord(0x41FA); // LEA table(PC),A0
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000); // MOVEQ #0,D0
		a.EmitWord(0x4E75);
		a.Mark(lookup + ":end");
		Pad(0x1B000);
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(first);
		a.EmitAddress(second);
		a.TrackHunkFunctionAddressTable(lookup, lookup + ":end", "table", 2);
		a.MarkWritableDataStart();
		a.Mark(slot);
		a.EmitLong(0x11223344);
		a.TrackHunkPlatformBaseSlot(slot);
		var originalBytes = a.Offset;

		const uint origin = 0x21000, stack = 0x3F000, sentinel = 0x800;
		var image = a.Link(origin, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.Equal(entryEnd, image.Labels[lookup]);
		Assert.Equal(image.Labels[boundary + ":end"], image.Labels[slot]);
		Assert.All(new[] { first, second }, label =>
			Assert.Equal(0x2C7A, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(image.Labels[label]))));
		var initializer = image.Bytes.AsSpan(image.Labels[initialize]);
		Assert.Equal(hasScratch ? 0x45FA : 0x23CE, BinaryPrimitives.ReadUInt16BigEndian(initializer));
		var longRelocations = image.Relocations.Where(relocation => relocation.Offset > ushort.MaxValue);
		if (hasScratch)
		{
			Assert.Equal(0x248E, BinaryPrimitives.ReadUInt16BigEndian(initializer[4..]));
			Assert.Empty(longRelocations);
		}
		else
		{
			Assert.Equal(origin + (uint)image.Labels[slot],
				BinaryPrimitives.ReadUInt32BigEndian(initializer[2..]));
			Assert.Single(longRelocations);
		}

		var bus = new TestBus(0x40000);
		image.Bytes.CopyTo(bus.Memory, (int)origin);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		Assert.Equal(0x11223344u, Run(first, 0));
		Assert.Equal(0xCAFEBABEu, Run(initialize, 0xCAFEBABE));
		Assert.Equal(0xCAFEBABEu, Run(second, 0));

		uint Run(string entry, uint input)
		{
			bus.WriteLong(stack, sentinel);
			cpu.Reset(origin + (uint)image.Labels[entry], stack);
			cpu.State.A[6] = input;
			var startCycles = cpu.State.Cycles;
			for (var i = 0; i < 10 && cpu.State.ProgramCounter != sentinel; i++)
				cpu.ExecuteInstruction();
			Assert.Equal(sentinel, cpu.State.ProgramCounter);
			if (entry == initialize) Assert.Equal(36, cpu.State.Cycles - startCycles);
			return cpu.State.A[6];
		}

		void EmitRead(string label)
		{
			a.Mark(label);
			a.EmitWord(0x2C79); // MOVEA.L abs.l,A6
			a.EmitAddress(slot);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Theory]
	[InlineData(1, true)]
	[InlineData(2, false)]
	public void MovesALateBaseReaderOnlyWhenWidenedCallsFitItsSizeSavings(int calls, bool moves)
	{
		const string slot = "_TestBase";
		const string caller = "method:caller";
		const string reader = "method:reader";
		const string lookup = "method:lookup";
		var a = new M68kAssembler
		{
			CompactHunkAddresses = true,
			GeneratedCodeSizeOptions = new() { PlaceHunkPlatformBaseSlots = true },
		};
		a.EmitJmp(caller, external: false);
		var entryEnd = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x107E0);
		a.Mark(caller);
		for (var i = 0; i < calls; i++) a.EmitBsr(reader);
		a.EmitWord(0x4E75);
		a.Mark(caller + ":end");
		Pad(0x107FE);
		a.Mark("method:before-reader");
		a.EmitWord(0x4E75);
		a.Mark("method:before-reader:end");
		a.Mark(reader);
		a.EmitWord(0x2C79); // MOVEA.L abs.l,A6
		a.EmitAddress(slot);
		a.EmitWord(0x4E75);
		a.Mark(reader + ":end");
		Pad(0x12000);
		a.Mark("method:boundary");
		a.EmitWord(0x4E75);
		a.Mark("method:boundary:end");
		Pad(0x19100);
		a.Mark(slot);
		a.EmitLong(0x11223344);
		a.TrackHunkPlatformBaseSlot(slot);
		Pad(0x1A000);
		a.Mark(lookup);
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark(lookup + ":end");
		Pad(0x1B000);
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(caller);
		a.EmitAddress(reader);
		a.TrackHunkFunctionAddressTable(lookup, lookup + ":end", "table", 2);

		const uint origin = 0x21000, stack = 0x3F000, sentinel = 0x800;
		var image = a.Link(origin, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(entryEnd, image.Labels[lookup]);
		Assert.Equal(moves ? 0x2C7A : 0x2C79,
			BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(image.Labels[reader])));
		Assert.Equal(moves, image.Labels[reader] == image.Labels["method:boundary:end"]);
		Assert.Equal(moves ? 0 : 1, image.Relocations.Count(relocation => relocation.Offset > ushort.MaxValue));
		Assert.Equal(moves, image.Bytes[image.Labels[caller] + 1] == 0);

		var bus = new TestBus(0x40000);
		image.Bytes.CopyTo(bus.Memory, (int)origin);
		bus.WriteLong(stack, sentinel);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(origin + (uint)image.Labels[caller], stack);
		var before = cpu.State.Cycles;
		for (var i = 0; i < 10 && cpu.State.ProgramCounter != sentinel; i++) cpu.ExecuteInstruction();
		Assert.Equal(sentinel, cpu.State.ProgramCounter);
		Assert.Equal(0x11223344u, cpu.State.A[6]);
		Assert.Equal(16 + calls * (18 + 16 + (moves ? 16 : 20)), cpu.State.Cycles - before);

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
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
