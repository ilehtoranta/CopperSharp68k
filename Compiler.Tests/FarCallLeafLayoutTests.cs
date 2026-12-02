/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class FarCallLeafLayoutTests
{
	[Theory]
	[InlineData(7, false, true)]
	[InlineData(6, false, true)]
	[InlineData(5, false, false)]
	[InlineData(7, true, false)]
	public void CopiesOneClosedLeafOnlyWhenSizeAndRelativeReferencesPermit(
		int count, bool nearRangeLimit, bool copied)
	{
		const string leaf = "method:leaf";
		const string duplicate = "generated:hunk-far-call-leaf";
		var baseline = Link(false);
		var image = Link(true);
		Assert.Equal(copied, image.Labels.ContainsKey(duplicate));
		Assert.Equal(copied ? 0 : count, image.Relocations.Count);
		Assert.Equal(copied ? baseline.Bytes.Length - (count * 2 - 12) : baseline.Bytes.Length,
			image.Bytes.Length);
		Assert.Equal(baseline.Labels[leaf], image.Labels[leaf]);
		if (copied)
		{
			var copy = image.Labels[duplicate];
			Assert.True(image.Bytes.AsSpan(copy, 12).SequenceEqual(
				image.Bytes.AsSpan(image.Labels[leaf], 12)));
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
			assembler.Mark(leaf);
			assembler.EmitWord(0x4A80); // TST.L D0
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
