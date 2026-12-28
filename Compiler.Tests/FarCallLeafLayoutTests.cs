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

	[Fact]
	public void PlacesFundedCopyBetweenCallersOutsideTailRange()
	{
		const string leaf = "method:leaf";
		var assembler = new M68kAssembler
		{
			FarLeafCallTargets = new HashSet<string> { leaf },
			GeneratedCodeSizeOptions = new() { DuplicateFarCallLeaf = true },
		};
		assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldWordMemoryComparisons), 2);
		assembler.Mark(leaf);
		assembler.EmitWord(0xB268); // CMP.W 6(A0),D1
		assembler.EmitWord(6);
		assembler.EmitWord(0x4E75);
		assembler.Mark(leaf + ":end");
		PadTo(0x9000);
		assembler.Mark("caller:first");
		assembler.EmitJsr(leaf, external: false);
		PadTo(0x9800);
		assembler.EmitWord(0x4E75);
		assembler.Mark("method:middle:end");
		PadTo(0xA000);
		assembler.Mark("caller:last");
		assembler.EmitJsr(leaf, external: false);
		PadTo(0x14000);
		assembler.EmitWord(0x4E75);
		assembler.MarkDataStart();
		assembler.EmitLong(0);

		var image = assembler.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Empty(image.Relocations);
		var copy = image.Labels["generated:hunk-far-call-leaf:" + leaf];
		Assert.Equal(image.Labels["method:middle:end"], copy);
		Assert.InRange(copy, image.Labels["caller:first"] + 4, image.Labels["caller:last"] - 6);
		foreach (var caller in new[] { "caller:first", "caller:last" })
		{
			var source = image.Labels[caller];
			var instruction = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(instruction));
			Assert.Equal(copy, source + 2 + BinaryPrimitives.ReadInt16BigEndian(instruction[2..]));
		}

		void PadTo(int end)
		{
			while (assembler.Offset < end) assembler.EmitWord(0x4E71);
		}
	}

	[Theory]
	[InlineData(0x7800, true)]
	[InlineData(0x8800, false)]
	public void CopiesRoutineOnlyWhenBothOutgoingWordBranchesStillReach(int boundary, bool copied)
	{
		const string wrapper = "method:wrapper";
		var a = new M68kAssembler { FarLeafCallTargets = new HashSet<string> { wrapper } };
		a.Mark("check");
		a.EmitWord(0x4E75);
		Pad(0x7000);
		a.Mark(wrapper);
		a.EmitJsr("check", external: false);
		a.EmitJmp("body", external: false);
		a.Mark(wrapper + ":end");
		Pad(boundary - 2);
		a.EmitWord(0x4E75);
		a.Mark("method:boundary:end");
		Pad(0x9000);
		a.Mark("body");
		a.EmitWord(0x4E75);
		Pad(0xF200);
		a.Mark("caller");
		a.EmitJsr(wrapper, external: false);
		a.EmitWord(0x4E75);
		a.MarkDataStart();
		a.EmitLong(0);
		a.GeneratedCodeSizeOptions = new()
		{
			DuplicateFarCallLeaf = true,
			HunkCodeSizeLimitForCallCopies = a.Offset + 8,
		};

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Equal(copied ? 0 : 1, image.Relocations.Count);
		if (!copied) return;
		var copy = image.Labels["generated:hunk-far-call-leaf:" + wrapper];
		Assert.Equal(copy, Target(image.Labels["caller"], 0x6100));
		Assert.Equal(image.Labels["check"], Target(copy, 0x6100));
		Assert.Equal(image.Labels["body"], Target(copy + 4, 0x6000));

		int Target(int source, ushort opcode)
		{
			var instruction = image.Bytes.AsSpan(source);
			Assert.Equal(opcode, BinaryPrimitives.ReadUInt16BigEndian(instruction));
			return source + 2 + BinaryPrimitives.ReadInt16BigEndian(instruction[2..]);
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Fact]
	public void RedirectsFarTailThunkCallsToAnExistingLeafCopy()
	{
		const string leaf = "method:leaf";
		const string thunk = "method:thunk";
		var a = new M68kAssembler
		{
			FarLeafCallTargets = new HashSet<string> { leaf, thunk },
			GeneratedCodeSizeOptions = new() { DuplicateFarCallLeaf = true },
		};
		a.Mark(leaf);
		a.EmitWord(0x7001);
		a.EmitWord(0x4E75);
		a.Mark(leaf + ":end");
		a.Mark(thunk);
		a.EmitJmp(leaf, external: false);
		a.Mark(thunk + ":end");
		while (a.Offset < 0x9000) a.EmitWord(0x4E71);
		a.Mark("thunk-caller");
		a.EmitJsr(thunk, external: false);
		a.EmitJsr(leaf, external: false);
		a.EmitJmp(leaf, external: false);
		a.MarkDataStart();
		a.EmitLong(0);

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		Assert.Empty(image.Relocations);
		var caller = image.Labels["thunk-caller"];
		var copy = image.Labels["generated:hunk-far-call-leaf:" + leaf];
		Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(caller)));
		Assert.Equal(copy, caller + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(caller + 2)));
		var jump = image.Labels[thunk];
		Assert.Equal(0x60, image.Bytes[jump]);
		Assert.Equal(jump + 2, image.Labels[thunk + ":end"]);
		Assert.Equal(image.Labels[leaf], jump + 2 + unchecked((sbyte)image.Bytes[jump + 1]));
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
