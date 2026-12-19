/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class PackedTailCopyTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CopiesATailRoutineOnlyWhenIdempotentMasksPayForIt(bool fundCopy)
	{
		const string target = "method:target";
		const string tail = "tail";
		const string check = "check";
		const string first = "first";
		const string second = "second";
		const string copy = "generated:hunk-far-call-leaf:" + target;
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new()
			{
				PlaceHunkCallTargets = true,
				FoldRepeatedRegisterMasks = true,
				DuplicateFarCallLeaf = true,
			},
			CompactHunkAddresses = true,
		};
		a.EmitJmp("masks", external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x2000);
		a.Mark(tail);
		a.EmitWord(0x4E75);
		Pad(0x3000);
		a.Mark("masks");
		a.EmitWord(0x0280); // ANDI.L #$FFFF,D0
		a.EmitLong(ushort.MaxValue);
		if (fundCopy)
		{
			a.Mark("method:mask-region:IL_0001");
			a.EmitWord(0x0280);
			a.EmitLong(ushort.MaxValue);
			a.Mark("method:mask-region:IL_0002");
			a.EmitWord(0x0280);
			a.EmitLong(ushort.MaxValue);
		}
		a.EmitWord(0x4E75);
		Pad(0x5000);
		a.Mark(target);
		a.EmitWord(0x4290); // CLR.L (A0)
		a.EmitJsr(check, external: false);
		a.EmitBranch(M68kCondition.True, tail);
		a.Mark(target + ":end");
		Pad(0x16000);
		EmitCaller(first);
		Pad(0x17000);
		a.Mark(check);
		a.EmitWord(0x4E75);
		Pad(0x18000 - 2);
		CloseMethod("method:before-copy");
		Pad(0x19500);
		EmitCaller(second);
		Pad(0x1C000);
		a.Mark("lookup");
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark("lookup:end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(first);
		a.EmitAddress(second);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var before = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		if (!fundCopy)
		{
			Assert.False(image.Labels.ContainsKey(copy));
			Assert.Equal(0x4EB9, ReadWord(image.Labels[first]));
			Assert.Equal(0x4EB9, ReadWord(image.Labels[second]));
			return;
		}

		var entry = image.Labels[copy];
		Assert.Equal(image.Labels["masks"] + 6, image.Labels["method:mask-region:IL_0001"]);
		Assert.Equal(image.Labels["masks"] + 6, image.Labels["method:mask-region:IL_0002"]);
		Assert.True(image.Bytes.Length <= before);
		AssertCall(image.Labels[first], copy);
		AssertCall(image.Labels[second], copy);
		Assert.Equal(0x4290, ReadWord(entry));
		AssertCall(entry + 2, check);
		Assert.Equal(0x4EF9, ReadWord(entry + 6));
		Assert.Equal(image.Labels[tail], (int)BinaryPrimitives.ReadUInt32BigEndian(image.Bytes.AsSpan(entry + 8)));
		var relocation = Assert.Single(image.Relocations.Where(relocation => relocation.Offset > ushort.MaxValue));
		Assert.Equal(entry + 8, relocation.Offset);

		void EmitCaller(string label)
		{
			a.Mark(label);
			a.EmitJsr(target, external: false);
			a.EmitWord(0x4E75);
		}

		void CloseMethod(string label)
		{
			a.Mark(label);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		int ReadWord(int offset) => BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(offset));

		void AssertCall(int source, string destination)
		{
			Assert.Equal(0x6100, ReadWord(source));
			Assert.Equal(image.Labels[destination],
				source + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(source + 2)));
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}
}
