/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class PackedHunkDependencyPlacementTests
{
	[Fact]
	public void MovesEarlyCallersAndCalleesTogetherWithALateCallTarget()
	{
		const string early = "method:early";
		const string dependency = "method:dependency";
		const string target = "method:target";
		const string late = "late";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(late, external: false);
		var slot = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		CloseAt(0x1000, "method:early-fence");
		a.Mark(early);
		a.EmitBsr(target);
		Close(early);
		CloseAt(0x1200, "method:dependency-fence");
		a.Mark(dependency);
		Close(dependency);
		CloseAt(0x3000, "method:early-landing");
		CloseAt(0x3800, "method:target-fence");
		a.Mark(target);
		a.EmitBsr(dependency);
		Close(target);
		CloseAt(0xA000, "method:target-landing");
		Pad(0x11A00);
		a.Mark(late);
		a.EmitJsr(target, external: false);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		Pad(0x18000);
		a.Mark("lookup");
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark("lookup:end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(early);
		a.EmitAddress(late);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(slot, image.Labels["lookup"]);
		Assert.True(image.Labels[target] > 0x8000);
		Assert.True(image.Labels[early] > 0x2000);
		Assert.True(image.Labels[dependency] > 0x2000);
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		AssertCall(image.Labels[early], target);
		AssertCall(image.Labels[target], dependency);
		AssertCall(image.Labels[late], target);
		AssertCall(image.Labels[late] + 4, target);

		void AssertCall(int source, string destination)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(image.Labels[destination],
				source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void Close(string label)
		{
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		void CloseAt(int fence, string label)
		{
			Pad(fence - 2);
			a.Mark(label);
			Close(label);
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
