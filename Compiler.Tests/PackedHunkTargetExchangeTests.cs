/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class PackedHunkTargetExchangeTests
{
	[Theory]
	[InlineData(false, 0)]
	[InlineData(true, 0)]
	[InlineData(false, 2)]
	public void MovesCallTargetWithinRangeOfAnInterveningWordBranch(bool moveCallee, int extraBytes)
	{
		const string target = "method:target";
		const string partner = "method:partner";
		const string pinned = "method:pinned";
		const string callee = "method:callee";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp("late", external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		if (moveCallee)
		{
			FenceAt(0x1000, "method:callee-fence");
			a.Mark(callee);
			CloseAt(0x1002, callee);
		}
		Pad(0x2500);
		a.Mark("early");
		a.EmitBsr(target);
		a.EmitBsr(target);
		a.EmitWord(0x4E75);
		if (moveCallee)
		{
			FenceAt(0x2800, "method:callee-landing");
			Pad(0x2FE0);
			a.Mark("near");
			a.EmitBsr(target);
			a.EmitWord(0x4E75);
		}
		Pad(0x3000 - 2);
		a.Mark("method:target-fence");
		CloseAt(0x3000, "method:target-fence");
		a.Mark(target);
		if (moveCallee) a.EmitBsr(callee);
		a.EmitWord(0x7001);
		CloseAt(0x3008, target);
		Pad(0x5000);
		a.Mark("crossing");
		a.EmitBsr(pinned);
		a.EmitWord(0x4E75);
		Pad(0xA000 - 2);
		a.Mark("method:partner-fence");
		CloseAt(0xA000, "method:partner-fence");
		a.Mark(partner);
		a.EmitWord(0x7007);
		CloseAt(0xA008 + extraBytes, partner);
		Pad(0xCFFC);
		a.Mark(pinned);
		CloseAt(0xCFFE, pinned);
		Pad(0x11E00);
		a.Mark("late");
		a.EmitJsr(target, external: false);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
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
		a.EmitAddress(target);
		a.EmitAddress(partner);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(image.Labels["method:target-fence:end"], image.Labels[partner]);
		Assert.Equal(image.Labels["method:partner-fence:end"], image.Labels[target]);
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		AssertCall(image.Labels["crossing"], pinned);
		AssertCall(image.Labels["early"], target);
		AssertCall(image.Labels["early"] + 4, target);
		AssertCall(image.Labels["late"], target);
		AssertCall(image.Labels["late"] + 4, target);
		if (moveCallee)
		{
			Assert.Equal(image.Labels["method:callee-landing:end"], image.Labels[callee]);
			AssertCall(image.Labels[target], callee);
			AssertCall(image.Labels["near"], target);
		}

		void AssertCall(int source, string destination)
		{
			var code = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(code));
			Assert.Equal(image.Labels[destination],
				source + 2 + BinaryPrimitives.ReadInt16BigEndian(code[2..]));
		}

		void FenceAt(int fence, string label)
		{
			Pad(fence - 2);
			a.Mark(label);
			CloseAt(fence, label);
		}

		void CloseAt(int fence, string label)
		{
			Pad(fence - 2);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
