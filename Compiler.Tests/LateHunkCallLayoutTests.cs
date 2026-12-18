/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class LateHunkCallLayoutTests
{
	[Theory]
	[InlineData(0x4A81, false, 4)]
	[InlineData(0x4A41, false, 6)]
	[InlineData(0x4A81, true, 6)]
	public void RemovesOnlySameWidthTestsWithoutSeparateEntries(
		int test, bool separateEntry, int expectedBytes)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { CompactLateHunkCalls = true },
		};
		if (separateEntry) a.EmitBranch(M68kCondition.Equal, "test");
		a.Mark("body");
		a.EmitWord(0x2200); // MOVE.L D0,D1
		a.Mark("test");
		a.EmitWord((ushort)test);
		a.EmitWord(0x4E75);
		a.Mark("body:end");
		a.MarkDataStart();

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(expectedBytes, image.Labels["body:end"] - image.Labels["body"]);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ACopyRelaxesOnlyDecodedAbsoluteTransfersWithinTheResidentLimit(bool isCall)
	{
		const string wrapper = "method:wrapper";
		const string dependency = "method:dependency";
		var a = new M68kAssembler { FarLeafCallTargets = new HashSet<string> { wrapper } };
		for (var i = 0; i < (isCall ? 4 : 6); i++)
		{
			a.EmitWord(0x2200); // MOVE.L D0,D1
			a.EmitWord(0x4A81); // TST.L D1
		}
		Pad(0x1000);
		a.Mark(wrapper);
		a.EmitWord(0x0803); // BTST #0,D3
		a.EmitWord(0);
		if (isCall)
		{
			a.EmitJsr(dependency, external: false);
		}
		else
		{
			a.EmitWord(0x23FC); // MOVE.L #$4EB9,abs.l
			a.EmitLong(0x4EB9);
			a.EmitAddress(dependency);
		}
		a.EmitWord(0x4E75);
		a.Mark(wrapper + ":end");
		Pad(0xA000 - 2);
		a.EmitWord(0x4E75);
		a.Mark("method:boundary:end");
		Pad(0xB000);
		a.Mark(dependency);
		a.EmitWord(0x4E75);
		Pad(0x11A00);
		a.Mark("caller");
		a.EmitJsr(wrapper, external: false);
		a.EmitWord(0x4E75);
		a.MarkDataStart();
		a.EmitLong(0);
		var originalBytes = a.Offset;
		a.GeneratedCodeSizeOptions = new()
		{
			CompactLateHunkCalls = true,
			DuplicateFarCallLeaf = true,
			CompactRelativeFunctionAddressTables = true,
			HunkCodeSizeLimitForCallCopies = originalBytes,
		};

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		var copyLabel = "generated:hunk-far-call-leaf:" + wrapper;
		Assert.Equal(isCall ? 1 : 2, image.Relocations.Count);
		Assert.Equal(isCall, image.Labels.ContainsKey(copyLabel));
		Assert.True(image.Bytes.Length <= originalBytes);
		if (!isCall) return;

		var copy = image.Labels[copyLabel];
		Assert.Equal(copy, BranchTarget(image.Labels["caller"]));
		Assert.Equal(image.Labels[dependency], BranchTarget(copy + 4));

		int BranchTarget(int source)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			return source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]);
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
