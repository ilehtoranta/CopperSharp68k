/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class FarLeafCallHunkTests
{
	[Theory]
	[InlineData(0x2011, true)]
	[InlineData(0x2017, true)]
	[InlineData(0x2011, false)]
	[InlineData(0x5280, true)]
	[InlineData(0x41D1, true)]
	public void InlinesOnlyEligibleStackIndependentFarLeaves(int opcode, bool eligible)
	{
		const string leaf = "method:leaf";
		var assembler = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { InlineFarLeafCalls = true },
			FarLeafCallTargets = eligible ? new HashSet<string> { leaf } : null,
		};
		assembler.EmitJsr(leaf, external: false);
		assembler.Mark("after");
		while (assembler.Offset < 0x9000) assembler.EmitWord(0x4E71); // NOP
		assembler.Mark("near");
		assembler.EmitJsr(leaf, external: false);
		assembler.EmitWord(0x4E75); // RTS
		assembler.Mark(leaf);
		var instruction = (ushort)opcode;
		assembler.EmitWord(instruction);
		assembler.EmitWord(0x4E75); // RTS
		assembler.Mark(leaf + ":end");
		assembler.MarkDataStart();

		var image = assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		var inlined = eligible && opcode != 0x2017;
		Assert.Equal(inlined ? instruction : (ushort)0x4EB9,
			BinaryPrimitives.ReadUInt16BigEndian(image.Bytes));
		Assert.Equal(inlined ? 2 : 6, image.Labels["after"]);
		Assert.Equal(inlined ? 0 : 1, image.Relocations.Count);
		Assert.Equal(0x61, image.Bytes[image.Labels["near"]]); // BSR
		Assert.Equal(instruction, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(image.Labels[leaf])));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OnlyReadsWritableSlotsPcRelativelyWhenTheyShareTheCodeHunk(bool separateBss)
	{
		var assembler = new M68kAssembler { CompactHunkAddresses = true };
		assembler.EmitWord(0x2C79); // MOVEA.L slot.L,A6
		assembler.EmitAddress("slot");
		assembler.EmitWord(0x4E75); // RTS
		assembler.MarkDataStart();
		assembler.MarkWritableDataStart();
		if (separateBss) assembler.MarkBssStart();
		assembler.Mark("slot");
		assembler.EmitLong(0);

		var image = assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Equal(separateBss ? (ushort)0x2C79 : (ushort)0x2C7A,
			BinaryPrimitives.ReadUInt16BigEndian(image.Bytes));
		Assert.Equal(separateBss ? 1 : 0, image.Relocations.Count);
		if (!separateBss)
			Assert.Equal(image.Labels["slot"] - 2,
				BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(2)));
	}
}
