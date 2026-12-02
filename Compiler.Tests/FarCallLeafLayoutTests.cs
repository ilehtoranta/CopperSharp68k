/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class FarCallLeafLayoutTests
{
	[Fact]
	public void CopiesMultipleLeavesWithoutCrossingTheirTargets()
	{
		string[] leaves = ["method:first", "method:second"];
		var assembler = new M68kAssembler
		{
			FarLeafCallTargets = leaves.ToHashSet(),
			GeneratedCodeSizeOptions = new() { DuplicateFarCallLeaf = true },
		};
		for (var i = 0; i < leaves.Length; i++)
		{
			assembler.Mark(leaves[i]);
			assembler.EmitWord((ushort)(0x7000 | i));
			assembler.EmitWord(0x4E75);
			assembler.Mark(leaves[i] + ":end");
		}
		while (assembler.Offset < 0x9000) assembler.EmitWord(0x4E71);
		for (var i = 0; i < leaves.Length; i++)
		{
			assembler.Mark("calls:" + i);
			assembler.EmitJsr(leaves[i], external: false);
			assembler.EmitJmp(leaves[i], external: false);
		}
		assembler.MarkDataStart();
		assembler.EmitLong(0);

		var image = assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Empty(image.Relocations);
		Assert.Equal(0x9000 + 24 + 4, image.Bytes.Length);
		for (var i = 0; i < leaves.Length; i++)
		{
			var copy = image.Labels["generated:hunk-far-call-leaf:" + leaves[i]];
			var call = image.Labels["calls:" + i];
			Assert.Equal(copy, BranchTarget(call, 0x6100));
			Assert.Equal(copy, BranchTarget(call + 4, 0x6000));
			Assert.Equal(0x7000 | i, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(copy)));
		}

		int BranchTarget(int source, ushort opcode)
		{
			Assert.Equal(opcode, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(source)));
			return source + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(source + 2));
		}
	}

	[Theory]
	[InlineData(8, false, 0, true)]
	[InlineData(7, false, 0, true)]
	[InlineData(6, false, 0, false)]
	[InlineData(6, false, 2, true)]
	[InlineData(8, true, 0, false)]
	public void CopiesClosedLeafOnlyWhenSizeAndRelativeReferencesPermit(
		int count, bool nearRangeLimit, int credit, bool copied)
	{
		const string leaf = "method:leaf";
		const string duplicate = "generated:hunk-far-call-leaf:" + leaf;
		var baseline = Link(false);
		var image = Link(true);
		Assert.Equal(copied, image.Labels.ContainsKey(duplicate));
		Assert.Equal(copied ? 0 : count, image.Relocations.Count);
		Assert.Equal(copied ? baseline.Bytes.Length - (count * 2 - 14) : baseline.Bytes.Length,
			image.Bytes.Length);
		Assert.Equal(baseline.Labels[leaf], image.Labels[leaf]);
		if (copied)
		{
			var copy = image.Labels[duplicate];
			Assert.True(image.Bytes.AsSpan(copy, 14).SequenceEqual(
				image.Bytes.AsSpan(image.Labels[leaf], 14)));
			for (var i = 0; i < count; i++)
			{
				var call = image.Labels["caller:" + i];
				var opcode = BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(call));
				Assert.Equal(i == count - 1 ? 0x6000 : 0x6100, opcode);
				Assert.Equal(copy, call + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(call + 2)));
			}
		}

		LinkedCode Link(bool optimize)
		{
			var assembler = new M68kAssembler
			{
				FarLeafCallTargets = new HashSet<string> { leaf },
				GeneratedCodeSizeOptions = new() { DuplicateFarCallLeaf = optimize },
			};
			if (credit != 0)
				assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldMemoryChecks), credit);
			assembler.Mark(leaf);
			assembler.EmitWord(0x4A28); // TST.B 28(A0)
			assembler.EmitWord(28);
			assembler.EmitBranch(M68kCondition.Equal, "leaf:zero");
			assembler.EmitWord(0x7001); // MOVEQ #1,D0
			assembler.EmitWord(0x4E75); // RTS
			assembler.Mark("leaf:zero");
			assembler.EmitWord(0x7000); // MOVEQ #0,D0
			assembler.EmitWord(0x4E75); // RTS
			assembler.Mark(leaf + ":end");
			if (nearRangeLimit)
			{
				var slot = 0x9000 + count * 6;
				while (assembler.Offset < slot - 32764) assembler.EmitWord(0x4E71);
				assembler.EmitWord(0x41FA); // LEA data(PC),A0
				assembler.EmitPcRelativeWord("data");
			}
			while (assembler.Offset < 0x9000) assembler.EmitWord(0x4E71);

			for (var i = 0; i < count; i++)
			{
				assembler.Mark("caller:" + i);
				if (i == count - 1) assembler.EmitJmp(leaf, external: false);
				else assembler.EmitJsr(leaf, external: false);
			}
			assembler.MarkDataStart();
			assembler.Mark("data");
			assembler.EmitLong(0);
			return assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		}
	}
}
