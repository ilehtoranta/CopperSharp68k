/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class PackedHunkBranchClusterTests
{
	[Fact]
	public void MovesALateCallTargetWithItsShortCallAndTailBranch()
	{
		const string wrapper = "method:wrapper";
		const string target = "method:target";
		const string helper = "method:helper";
		const string late = "late";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(late, external: false);
		var slot = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x6000 - 2);
		a.Mark("method:before-wrapper");
		Return("method:before-wrapper");
		a.Mark(wrapper);
		a.EmitBranch(M68kCondition.True, target);
		Pad(0x6020);
		a.Mark(wrapper + ":end");
		a.Mark(target);
		a.EmitBsr(helper);
		Return(target);
		Pad(0x6040 - 2);
		a.Mark("method:before-helper");
		Return("method:before-helper");
		a.Mark(helper);
		Return(helper);
		Pad(0xA100 - 2);
		a.Mark("method:landing");
		Return("method:landing");
		Pad(0x12000);
		a.Mark(late);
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
		a.EmitAddress(wrapper);
		a.EmitAddress(late);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(slot, image.Labels["lookup"]);
		Assert.Equal(originalBytes - 8, image.Bytes.Length);
		Assert.Equal(image.Labels["method:landing:end"], image.Labels[wrapper]);
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		AssertByteBranch(wrapper, 0x60, target);
		AssertByteBranch(target, 0x61, helper);
		AssertCall(image.Labels[late]);
		AssertCall(image.Labels[late] + 4);

		void AssertByteBranch(string source, byte opcode, string destination)
		{
			var start = image.Labels[source];
			Assert.Equal(opcode, image.Bytes[start]);
			var relative = unchecked((sbyte)image.Bytes[start + 1]);
			Assert.NotEqual(0, relative);
			Assert.Equal(image.Labels[destination], start + 2 + relative);
		}

		void AssertCall(int source)
		{
			var code = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(code));
			Assert.Equal(image.Labels[target], source + 2 + BinaryPrimitives.ReadInt16BigEndian(code[2..]));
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
