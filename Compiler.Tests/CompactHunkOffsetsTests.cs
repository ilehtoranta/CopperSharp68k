/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;
using System.Reflection;

namespace CopperSharp.Compiler.Tests;

public sealed class CompactHunkOffsetsTests
{
	[Fact]
	public void CliUsesExactlyTheSelectedHunkSizePasses()
	{
		var directory = Directory.CreateTempSubdirectory("CopperSharp-HunkPasses-");
		try
		{
			var fixture = typeof(BulkCopyBindingFixture);
			var output = Path.Combine(directory.FullName, "test.hunk");
			var arguments = new[]
			{
				fixture.Assembly.Location,
				"--entry", $"{fixture.FullName}::{nameof(BulkCopyBindingFixture.ScalarEntry)}",
				"--output", output, "--runtime", "freestanding", "--exceptions", "yolo",
				"--memory", "none", "--exports", "none", "--code-size-optimizations", "on",
				"--code-size-passes", "CompactHunkAddresses,PlaceHunkPlatformBaseSlots",
			};
			var main = Assembly.Load("CopperSharp.Compiler.Cli").EntryPoint!;
			Assert.Equal(0, Assert.IsType<int>(main.Invoke(null, new object[] { arguments })));

			var map = File.ReadAllLines(output + ".map");
			Assert.Contains("GENERATED-SIZE passes=CompactHunkAddresses,PlaceHunkPlatformBaseSlots", map);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Theory]
	[InlineData(0u, 1u)]
	[InlineData(1u, 0u)]
	[InlineData(0xFFFFFFFEu, 1u)]
	[InlineData(0xFFFFFFFFu, 0u)]
	public void MaskedBitReturnIsCanonical(uint address, uint expected)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { FoldMaskedBooleanReturns = true }
		};
		a.EmitWord(0x2208); // MOVE.L A0,D1
		a.EmitWord(0x7001); // MOVEQ #1,D0
		a.EmitWord(0xC280); // AND.L D0,D1
		a.EmitWord(0x4A81); // TST.L D1
		a.EmitWord(0x57C0); // SEQ D0
		a.EmitWord(0x4880);
		a.EmitWord(0x48C0);
		a.EmitWord(0x4480); // NEG.L D0
		a.EmitWord(0x4E75);
		a.MarkDataStart();

		var result = a.Link(LoadAddress, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(10, result.Bytes.Length);
		var returned = Run(result.Bytes, 0, 0, address);
		Assert.Equal(expected, returned.D0);
		Assert.Equal(address & 1, returned.D1);
	}

	[Theory]
	[InlineData(false, 0)]
	[InlineData(true, 80)]
	public void FunctionTableDecodesBothSidesOfWordBias(bool compact, int savedBytes)
	{
		const string lookup = "method:lookup";
		const string table = "table";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new()
			{
				RelativeFunctionAddressTables = true,
				CompactRelativeFunctionAddressTables = compact,
			},
		};

		a.Mark("first");
		a.EmitWord(0x4E75);
		while (a.Offset < 0x9000) a.EmitWord(0x4E71);
		a.Mark(lookup);
		a.EmitWord(0xD080); // ADD.L D0,D0
		a.EmitWord(0xD080);
		a.EmitWord(0x43F9); // LEA table,A1
		a.EmitAddress(table);
		a.EmitWord(0x2031); // MOVE.L (A1,D0.W),D0
		a.EmitWord(0);
		a.EmitBranch(M68kCondition.True, "return");
		a.EmitWord(0x203C); // MOVE.L #first,D0
		a.EmitAddress("first");
		a.Mark("return");
		a.EmitWord(0x2040); // MOVEA.L D0,A0
		a.EmitWord(0x4E75);
		a.Mark(lookup + ":end");

		while (a.Offset < 0x10010 - 4) a.EmitWord(0x4E71);
		a.Mark("second");
		a.EmitWord(0x4E75);
		a.EmitWord(0x4E75);
		a.MarkDataStart();
		a.Mark(table);
		for (var i = 0; i < 51; i++)
			a.EmitAddress((i & 1) == 0 ? "first" : "second");
		a.TrackHunkFunctionAddressTable(lookup, lookup + ":end", table, 51);
		var originalBytes = a.Offset;

		var result = a.Link(LoadAddress, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Single(result.Relocations);
		Assert.Equal(originalBytes - 4 - savedBytes, result.Bytes.Length);
		Assert.Equal(LoadAddress + (uint)result.Labels["first"], Run(result.Bytes, result.Labels[lookup], 0).A0);
		Assert.Equal(LoadAddress + (uint)result.Labels["second"], Run(result.Bytes, result.Labels[lookup], 49).A0);
		Assert.Equal(LoadAddress + (uint)result.Labels["first"], Run(result.Bytes, result.Labels[lookup], 50).A0);
	}

	[Fact]
	public void RelativeSwitchRetainsSelectorFlagsAndCycles()
	{
		var absolute = Switch(false);
		var relative = Switch(true);
		Assert.Equal(2, absolute.Relocations.Count);
		Assert.Empty(relative.Relocations);
		Assert.Equal(absolute.Bytes.Length, relative.Bytes.Length);
		Assert.Equal(absolute.Labels["first"], relative.Labels["first"]);
		Assert.Equal(absolute.Labels["second"], relative.Labels["second"]);
		foreach (var selector in new uint[] { 0, 1 })
			Assert.Equal(Run(absolute.Bytes, 0, selector), Run(relative.Bytes, 0, selector));

		static LinkedCode Switch(bool enable)
		{
			var a = new M68kAssembler
			{
				GeneratedCodeSizeOptions = new() { RelativeHunkSwitchTables = enable }
			};
			a.EmitWord(0xD080); // ADD.L D0,D0
			a.EmitWord(0xD080);
			a.EmitWord(0x43F9); // LEA table,A1
			a.EmitAddress("table");
			a.Mark("load"); // Keep a label in the sequence so its stride cannot change.
			a.EmitWord(0x2271); // MOVEA.L (A1,D0.W),A1
			a.EmitWord(0);
			a.EmitWord(0x4ED1);
			a.Mark("first");
			a.EmitWord(0x57C1); // SEQ D1
			a.EmitWord(0x4E75);
			a.Mark("second");
			a.EmitWord(0x57C1);
			a.EmitWord(0x4E75);
			a.MarkDataStart();
			a.Mark("table");
			a.EmitAddress("first");
			a.EmitAddress("second");
			a.MarkCompactableSwitchTable("table", ["first", "second"]);
			return a.Link(LoadAddress, new Dictionary<string, uint>(), accountForRelocations: true);
		}
	}

	private const uint LoadAddress = 0x1000;
	private static (uint D0, uint D1, uint A0, uint A1, long Cycles) Run(
		byte[] image, int entry, uint selector, uint address = 0)
	{
		const uint stack = 0x18000, sentinel = 0x800;
		var bus = new TestBus(0x20000);
		image.CopyTo(bus.Memory, (int)LoadAddress);
		bus.WriteLong(stack, sentinel);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(LoadAddress + (uint)entry, stack);
		cpu.State.D[0] = selector;
		cpu.State.A[0] = address;
		var before = cpu.State.Cycles;
		for (var i = 0; i < 40 && cpu.State.ProgramCounter != sentinel; i++)
			cpu.ExecuteInstruction();
		Assert.Equal(sentinel, cpu.State.ProgramCounter);
		return (cpu.State.D[0], cpu.State.D[1], cpu.State.A[0], cpu.State.A[1], cpu.State.Cycles - before);
	}
}
