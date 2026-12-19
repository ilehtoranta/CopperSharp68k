/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class PackedHunkRelocationOperandTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void MovesAdjacentBodiesToUseShortRelocationsWithoutRewritingInstructions(bool exchange)
	{
		const string wrapper = "method:wrapper";
		const string target = "method:target";
		const string helper = "method:helper";
		const string landing = "method:landing";
		const string entry = "entry";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.Mark(entry);
		a.EmitJmp(wrapper, external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		if (exchange)
		{
			Pad(0x7E06);
			a.Mark("crossing");
			a.EmitBsr("pinned");
			a.EmitWord(0x4E75);
		}
		Pad(0xFD00 - 2);
		a.Mark(landing);
		Return(landing);
		if (exchange)
		{
			a.Mark("method:partner");
			Pad(0xFD14);
			Return("method:partner");
			Pad(0xFE00);
			a.Mark("pinned");
			a.EmitWord(0x4E75);
		}
		Pad(0x10300 - 2);
		a.Mark("method:before-wrapper");
		Return("method:before-wrapper");
		a.Mark(wrapper);
		a.EmitBsr(target);
		Return(wrapper);
		a.Mark(target);
		a.EmitWord(0x203C);
		a.EmitAddress(entry);
		a.EmitWord(0x223C);
		a.EmitAddress(entry);
		a.EmitBsr(helper);
		Return(target);
		a.Mark(helper);
		Return(helper);
		Pad(0x17000);
		a.Mark("lookup");
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark("lookup:end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(wrapper);
		a.EmitAddress(target);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var movedWrapper = image.Labels[wrapper];
		var movedTarget = image.Labels[target];
		Assert.Equal(image.Labels[landing + ":end"], movedWrapper);
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.Equal(0x61, image.Bytes[movedWrapper]);
		Assert.Equal(movedTarget, movedWrapper + 2 + unchecked((sbyte)image.Bytes[movedWrapper + 1]));
		Assert.Equal(0x203C, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(movedTarget)));
		Assert.Equal(0x223C, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(movedTarget + 6)));
		Assert.Equal(0x61, image.Bytes[movedTarget + 12]);
		Assert.Equal(image.Labels[helper], movedTarget + 14 + unchecked((sbyte)image.Bytes[movedTarget + 13]));
		Assert.Contains(image.Relocations, relocation => relocation.Offset == movedTarget + 2);
		Assert.Contains(image.Relocations, relocation => relocation.Offset == movedTarget + 8);
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		if (exchange)
		{
			Assert.True(image.Labels["method:partner"] > ushort.MaxValue);
			var crossing = image.Labels["crossing"];
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(crossing)));
			Assert.Equal(image.Labels["pinned"],
				crossing + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(crossing + 2)));
		}

		void Return(string label)
		{
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
