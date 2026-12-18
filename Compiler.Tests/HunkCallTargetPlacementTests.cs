/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class HunkCallTargetPlacementTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void MovesOneClosedMethodOnlyWhenExistingRelativeCallsStillReach(bool hasNearCaller)
	{
		const string target = "method:target";
		const string dependency = "method:dependency";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		if (hasNearCaller)
		{
			a.EmitJsr(target, external: false);
			a.EmitWord(0x4E75);
		}
		Pad(0x1000 - 2);
		a.EmitWord(0x4E75);
		a.Mark(target);
		a.EmitJsr(dependency, external: false);
		Pad(0x1000 + 178);
		a.EmitWord(0x4E75);
		a.Mark(target + ":end");
		Pad(0x11A00);
		a.Mark("callers");
		for (var i = 0; i < 3; i++)
			a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		Pad(0x16000);
		a.Mark(dependency);
		a.EmitWord(0x4E75);
		var codeEnd = a.Offset;
		a.MarkDataStart();
		a.EmitLong(0);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		var entry = image.Labels[target];
		Assert.Equal(180, image.Labels[target + ":end"] - entry);
		Assert.Equal(image.Labels[dependency], (int)BinaryPrimitives.ReadUInt32BigEndian(image.Bytes.AsSpan(entry + 2)));
		Assert.Equal(hasNearCaller ? 4 : 1, image.Relocations.Count);
		Assert.Equal(originalBytes - (hasNearCaller ? 2 : 6), image.Bytes.Length);
		if (hasNearCaller)
		{
			Assert.Equal(0x1000 - 2, entry);
			AssertCall(0);
			return;
		}

		Assert.Equal(codeEnd - 180 - 6, entry);
		for (var i = 0; i < 3; i++) AssertCall(image.Labels["callers"] + 4 * i);

		void AssertCall(int source)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(entry, source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Fact]
	public void MovesAPrivateCalleeAndReusesALateLeafCopy()
	{
		const string target = "method:target";
		const string helper = "method:helper";
		const string leaf = "method:leaf";
		const string copy = "generated:hunk-far-call-leaf:" + leaf;
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.Mark(leaf);
		EmitLeaf();
		Pad(0x1000 - 2);
		a.EmitWord(0x4E75);
		a.Mark(target);
		a.EmitBsr(helper);
		a.EmitWord(0x4E75);
		a.Mark(target + ":end");
		a.Mark(helper);
		a.EmitBsr(leaf);
		a.EmitWord(0x4E75);
		a.Mark(helper + ":end");
		Pad(0x11000);
		a.Mark("callers");
		a.EmitJsr(target, external: false);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		Pad(0x14000);
		a.Mark(copy);
		EmitLeaf();
		a.MarkDataStart();

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Empty(image.Relocations);
		Assert.True(image.Labels[target] > image.Labels[copy]);
		AssertCall(image.Labels["callers"], target, word: true);
		AssertCall(image.Labels[target], helper, word: false);
		AssertCall(image.Labels[helper], copy, word: true);

		void AssertCall(int source, string destination, bool word)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x61, bytes[0]);
			Assert.Equal(word, bytes[1] == 0);
			var displacement = word ? BinaryPrimitives.ReadInt16BigEndian(bytes[2..]) : unchecked((sbyte)bytes[1]);
			Assert.Equal(image.Labels[destination], source + 2 + displacement);
		}

		void EmitLeaf()
		{
			a.EmitWord(0x7001); // MOVEQ #1,D0
			a.EmitWord(0x4E75);
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
