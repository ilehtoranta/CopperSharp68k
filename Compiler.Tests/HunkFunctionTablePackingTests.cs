/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class HunkFunctionTablePackingTests
{
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void PacksLookupAndTableOnlyWhenRelativeReferencesStillFit(bool lookupHasNearCaller, bool entryNearWordLimit)
	{
		var assembler = new M68kAssembler();
		assembler.EmitJmp("main", external: false);
		var slot = assembler.Offset;
		assembler.Mark(M68kAssembler.HunkTableInsertionLabel);
		PadUntil(entryNearWordLimit ? short.MaxValue - 7 : ushort.MaxValue + 1);
		assembler.Mark("main");
		if (lookupHasNearCaller)
		{
			assembler.EmitWord(0x41FA); // LEA lookup(PC),A0
			assembler.EmitPcRelativeWord("lookup");
		}
		assembler.EmitWord(0x4E75); // RTS
		PadUntil(ushort.MaxValue + 1);
		var originalLookup = assembler.Offset;
		assembler.Mark("lookup");
		assembler.EmitWord(0x41FA); // LEA table(PC),A0
		assembler.EmitPcRelativeWord("table");
		assembler.EmitWord(0x7000); // MOVEQ #0,D0
		assembler.EmitWord(0x4E75); // RTS
		assembler.Mark("lookup:end");
		assembler.MarkDataStart();
		assembler.EmitLong(0);
		assembler.Mark("table");
		for (var i = 0; i < 4; i++) assembler.EmitAddress("main");
		assembler.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 4);
		var size = assembler.Offset;

		var image = assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Equal(size, image.Bytes.Length);
		var lookup = image.Labels["lookup"];
		Assert.Equal(lookupHasNearCaller ? originalLookup : slot, lookup);
		Assert.Equal(lookup + 8, image.Labels["lookup:end"]);
		Assert.Equal(0x41FA, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(lookup)));
		var table = image.Labels["table"];
		Assert.Equal(table - (lookup + 2), BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(lookup + 2)));
		Assert.All(image.Relocations.Where(relocation => relocation.Offset >= table),
			relocation => Assert.Equal(lookupHasNearCaller, relocation.Offset > ushort.MaxValue));
		Assert.Equal(5, image.Relocations.Count);
		Assert.Equal(image.Labels["main"], BinaryPrimitives.ReadInt32BigEndian(image.Bytes.AsSpan(2)));
		for (var entry = 0; entry < 4; entry++)
			Assert.Equal(image.Labels["main"], BinaryPrimitives.ReadInt32BigEndian(image.Bytes.AsSpan(table + entry * 4)));

		void PadUntil(int end)
		{
			while (assembler.Offset < end) assembler.EmitWord(0x4E71);
		}
	}
}
