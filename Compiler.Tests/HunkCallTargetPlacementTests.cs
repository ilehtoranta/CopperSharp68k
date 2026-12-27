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
	[InlineData(0xB090, false, true)]  // CMP.L (A0),D0
	[InlineData(0xB098, false, false)] // CMP.L (A0)+,D0
	[InlineData(0x4A90, false, true)]  // TST.L (A0)
	[InlineData(0x7200, false, true)]  // MOVEQ #0,D1
	[InlineData(0x7000, false, false)] // MOVEQ #0,D0
	[InlineData(0xD280, false, true)]  // ADD.L D0,D1
	[InlineData(0xD001, false, false)] // ADD.B D1,D0
	[InlineData(0xB380, false, false)] // EOR.L D1,D0
	[InlineData(0xB090, true, false)]
	[InlineData(0x2210, false, true)]  // MOVE.L (A0),D1
	[InlineData(0x2218, false, false)] // MOVE.L (A0)+,D1
	[InlineData(0x2001, false, false)] // MOVE.L D1,D0
	[InlineData(0x2210, true, false)]
	public void RemovesOnlyProvenRedundantAddressCopies(int middle, bool entry, bool removed)
	{
		Assert.Equal(removed ? 0x4E75 : 0x2040, LinkSequence(0x2040, middle, 0x2040, entry));
	}

	[Theory]
	[InlineData(0xC081, 0x4A80, false, true)]  // AND.L D1,D0
	[InlineData(0x8280, 0x4A81, false, true)]  // OR.L D0,D1
	[InlineData(0x1200, 0x4A01, false, true)]  // MOVE.B D0,D1
	[InlineData(0x3210, 0x4A41, false, true)]  // MOVE.W (A0),D1
	[InlineData(0x7001, 0x4A80, false, true)]  // MOVEQ
	[InlineData(0xC081, 0x4A80, true, false)]  // alternate entry
	[InlineData(0xC081, 0x4A00, false, false)] // narrower test
	[InlineData(0xC081, 0x4A81, false, false)] // other register
	[InlineData(0x2041, 0x4A80, false, false)] // MOVEA preserves flags
	[InlineData(0xD081, 0x4A80, false, false)] // ADD sets V/C
	[InlineData(0xC081, 0x4A90, false, false)] // memory test
	[InlineData(0xC081, 0x4AC0, false, false)] // TAS
	public void RemovesOnlyTestsWithIdenticalFlags(int producer, int test, bool entry, bool removed)
	{
		Assert.Equal(removed ? 0x4E75 : test, LinkSequence(0x4E71, producer, test, entry));
	}

	[Theory]
	[InlineData(true, 0x52C0, false, 0x4480, true)]
	[InlineData(true, 0x57C0, true, 0x4480, false)]
	[InlineData(false, 0x57C0, false, 0x4480, true)]
	[InlineData(false, 0x56C0, false, 0x4480, true)]
	[InlineData(false, 0x52C0, false, 0x4480, false)] // needs carry
	[InlineData(false, 0x57C1, false, 0x4480, false)] // different output
	[InlineData(false, 0x57C0, false, 0x4E71, false)] // X remains live
	[InlineData(false, 0x57C0, true, 0x4480, false)]
	public void FoldsOnlyOverwrittenBooleanInputs(bool mask, int set, bool entry, int end, bool removed)
	{
		ushort[] prefix = mask ? [0x4E71, 0x4E71, 0x0280, 0, 255, 0x4A00]
			: [0x4E71, 0x4880, 0x48C0, 0x4480, 0x4A80];
		var word = LinkSequence(prefix, [(ushort)set, 0x4880, 0x48C0, (ushort)end], entry);
		Assert.Equal(removed ? (mask ? 0x4A00 : set) : (mask ? 0x0280 : 0x48C0), word);
	}

	[Theory]
	[InlineData(0x4483, 0x0283, 255, false, 0x4403)]
	[InlineData(0x4483, 0x0283, 255, true, 0x4883)]
	[InlineData(0x4482, 0x0283, 255, false, 0x4883)]
	[InlineData(0x4483, 0x0282, 255, false, 0x4883)]
	[InlineData(0x4483, 0x0283, 511, false, 0x4883)]
	public void NarrowsOnlyIsolatedMaskedNegations(int neg, int and, int mask, bool entry, int expected)
	{
		Assert.Equal(expected, LinkSequence([0x4E71, 0x4E71, 0x4883, 0x48C3],
			[(ushort)neg, (ushort)and, 0, (ushort)mask], entry));
	}

	[Theory]
	[InlineData(0xB5FC, 0, false, 0xB4FC)]
	[InlineData(0xB5FC, -32768, false, 0xB4FC)]
	[InlineData(0xB5FC, 32767, false, 0xB4FC)]
	[InlineData(0xB5FC, 32768, false, 0xB5FC)]
	[InlineData(0xB5FC, -32769, false, 0xB5FC)]
	[InlineData(0xB5FC, 0, true, 0xB5FC)]
	[InlineData(0x227C, -1, false, 0x327C)]
	[InlineData(0x227C, 65535, false, 0x227C)]
	[InlineData(0x223C, 0, false, 0x223C)] // MOVE.L to D1
	public void NarrowsOnlySignExtendedAddressImmediates(int op, int value, bool entry, int expected)
	{
		Assert.Equal(expected, LinkSequence([0x4E71, 0x4E71, (ushort)op],
			[unchecked((ushort)(value >> 16)), unchecked((ushort)value)], entry));
	}

	[Theory]
	[InlineData(0x347C, 0, false, 0x95CA)] // MOVEA.W #0,A2
	[InlineData(0x347C, 1, false, 0x347C)]
	[InlineData(0x347C, 0, true, 0x347C)]
	[InlineData(0x45EA, 4, false, 0x588A)] // LEA 4(A2),A2
	[InlineData(0x4FEF, 8, false, 0x508F)]
	[InlineData(0x4FEF, -8, false, 0x518F)]
	[InlineData(0x4FEF, 9, false, 0x4FEF)]
	[InlineData(0x4FEF, 0, false, 0x4FEF)]
	[InlineData(0x45E9, 4, false, 0x45E9)] // different base
	public void CompactsOnlyEquivalentAddressUpdates(int op, int value, bool entry, int expected)
	{
		Assert.Equal(expected, LinkSequence([0x4E71, 0x4E71, (ushort)op],
			[unchecked((ushort)value)], entry));
	}

	[Theory]
	[InlineData(255, 0x1081, 0x7200, true)]  // MOVE.B D1,(A0) then MOVEQ
	[InlineData(65535, 0x3081, 0x220A, true)] // MOVE.W D1,(A0) then MOVE.L A2,D1
	[InlineData(255, 0x3081, 0x7200, false)] // wider store
	[InlineData(255, 0x1080, 0x7200, false)] // different store source
	[InlineData(255, 0x1081, 0x2201, false)] // reads masked value
	[InlineData(255, 0x1081, 0x3200, false)] // partial overwrite
	[InlineData(255, 0x1081, 0x7000, false)] // D1 remains live
	public void DropsOnlyDeadStoreMasks(int mask, int store, int write, bool removed)
	{
		Assert.Equal(removed ? store : 0x0281, LinkSequence([0x4E71, 0x4E71, 0x0281, 0, (ushort)mask],
			[(ushort)store, 0x204B, (ushort)write], false));
	}

	[Theory]
	[InlineData(0x1210, 255, false, true)] // MOVE.B (A0),D1
	[InlineData(0x3202, 65535, false, true)] // MOVE.W D2,D1
	[InlineData(0x1201, 255, false, false)] // D1 is also the source
	[InlineData(0x3210, 255, false, false)]
	[InlineData(0x1210, 255, true, false)] // alternate entry at mask
	public void ZeroExtendsIndependentLoads(int op, int mask, bool entry, bool folded)
	{
		var code = LinkWords([0x4E71, 0x4E71, (ushort)op], [0x0281, 0, (ushort)mask], entry);
		if (folded)
			Assert.Equal(new ushort[] { 0x7200, (ushort)op, 0x4A81, 0x4E75 }, code[..4]);
		else
			Assert.Equal(new ushort[] { (ushort)op, 0x0281, 0, (ushort)mask }, code[..4]);
	}

	[Fact]
	public void PreservesSignedLoadDisplacement()
	{
		var code = LinkWords([0x4E71, 0x4E71, 0x322B, 0xFFF8], [0x0281, 0, 65535], false);
		Assert.Equal(new ushort[] { 0x7200, 0x322B, 0xFFF8, 0x4A81, 0x4E75 }, code[..5]);
	}

	[Theory]
	[InlineData(0x56C3, 0x4403, 255, false, true)]
	[InlineData(0x57C3, 0x4403, 255, true, false)]
	[InlineData(0x56C2, 0x4403, 255, false, false)]
	[InlineData(0x56C3, 0x4402, 255, false, false)]
	[InlineData(0x1602, 0x4403, 255, false, false)]
	[InlineData(0x56C3, 0x4403, 254, false, false)]
	public void ExtendsOnlyProvenBooleanBytes(int set, int neg, int mask, bool entry, bool folded)
	{
		var words = LinkWords([0x4E71, 0x4E71, (ushort)set, (ushort)neg],
			[0x0283, 0, (ushort)mask], entry);
		Assert.Equal(folded ? new ushort[] { 0x4883, 0x48C3, 0x4E75 }
			: new ushort[] { 0x0283, 0, (ushort)mask }, words[2..]);
	}

	[Theory]
	[InlineData(0x4A80, 0x7208, false, true)] // MOVEQ
	[InlineData(0x4A40, 0x220B, false, true)] // MOVE.L A3,D1
	[InlineData(0x4A00, 0xC280, false, true)] // AND.L D0,D1
	[InlineData(0x4A80, 0x48C0, false, true)] // EXT.L
	[InlineData(0x4A80, 0x4A00, false, true)] // TST.B
	[InlineData(0x4A80, 0x7208, true, false)] // alternate entry
	[InlineData(0x4A90, 0x7208, false, false)] // memory read
	[InlineData(0x4AC0, 0x7208, false, false)] // TAS
	[InlineData(0x4A80, 0x57C0, false, false)] // SEQ consumes Z
	[InlineData(0x4A80, 0xD380, false, false)] // ADDX consumes Z
	[InlineData(0x4A80, 0xD3C0, false, false)] // ADDA preserves flags
	public void DropsRegisterTestsOnlyBeforeFullFlagReplacement(int test, int op, bool entry, bool removed)
	{
		var words = LinkWords([0x4E71, 0x4E71], [(ushort)test, 0x204A, (ushort)op], entry);
		Assert.Equal(removed ? 0x204A : test, words[0]);
	}

	private static int LinkSequence(int first, int middle, int last, bool entry) =>
		LinkSequence([(ushort)first, (ushort)middle], [(ushort)last], entry);

	private static int LinkSequence(ushort[] prefix, ushort[] suffix, bool entry) =>
		LinkWords(prefix, suffix, entry)[0];

	private static ushort[] LinkWords(ushort[] prefix, ushort[] suffix, bool entry)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp("caller", external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		while (a.Offset < 0x10000) a.EmitWord(0x4E71);
		a.Mark("caller");
		foreach (var word in prefix) a.EmitWord(word);
		if (entry) a.Mark("alternate");
		foreach (var word in suffix) a.EmitWord(word);
		a.EmitWord(0x4E75);
		a.Mark("lookup");
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark("lookup:end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress("caller");
		a.EmitAddress(entry ? "alternate" : "caller");
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var code = image.Bytes.AsSpan(image.Labels["caller"]);
		var words = new ushort[Math.Min(5, (code.Length - 4) / 2)];
		for (var i = 0; i < words.Length; i++)
			words[i] = BinaryPrimitives.ReadUInt16BigEndian(code[(4 + i * 2)..]);
		return words;
	}

	[Fact]
	public void ExchangesCallerAndRetargetsItsCopiedLeaf()
	{
		const string leaf = "method:leaf";
		const string copy = "generated:hunk-far-call-leaf:" + leaf;
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp("caller", external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0xF000);
		a.Mark(leaf);
		a.EmitWord(0x7001);
		a.EmitWord(0x4E75);
		a.Mark(leaf + ":end");
		Pad(0x10400);
		a.Mark("target");
		a.EmitWord(0x4E75);
		Fence(0x11000, "method:landing");
		Fence(0x1100C, "method:swap");
		Fence(0x19000, "method:before");
		a.Mark("method:range");
		a.Mark("caller");
		a.EmitBsr(copy);
		a.EmitJsr("target", external: false);
		a.EmitWord(0x4E75);
		a.Mark("method:range:end");
		Pad(0x1A000);
		a.Mark(copy);
		a.EmitWord(0x7001);
		a.EmitWord(0x4E75);
		Pad(0x1B000);
		a.Mark("lookup");
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark("lookup:end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress("caller");
		a.EmitAddress("target");
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var source = image.Labels["caller"];
		Assert.Equal(image.Labels["method:landing:end"], source);
		AssertCall(source, leaf);
		AssertCall(source + 4, "target");

		void AssertCall(int pc, string label)
		{
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(pc)));
			Assert.Equal(image.Labels[label], pc + 2 + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(pc + 2)));
		}
		void Fence(int end, string label)
		{
			a.Mark(label);
			Pad(end - 2);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}
		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void MovesTheTargetOfASingleLongHunkCall(bool forward, bool exchange)
	{
		const string target = "method:target";
		const string caller = "caller";
		const string leaf = "method:leaf";
		const string copy = "generated:hunk-far-call-leaf:" + leaf;
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(caller, external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		if (forward)
		{
			Pad(0xF000);
			EmitLeaf(leaf);
			a.Mark(leaf + ":end");
		}
		else
		{
			EmitTargetAt(0x3000);
			FenceAt(0xA000, "method:landing");
		}
		Pad(forward ? 0x10400 : 0x11E00);
		a.Mark(caller);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		if (forward)
		{
			FenceAt(0x11000, "method:landing");
			if (exchange)
			{
				a.Mark("method:swap");
				Pad(0x11006);
				a.EmitWord(0x4E75);
				a.Mark("method:swap:end");
			}
			EmitTargetAt(0x19000);
			Pad(0x1A000);
			EmitLeaf(copy);
		}
		Pad(forward ? 0x1B000 : 0x17000);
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
		a.EmitAddress(caller);
		a.TrackHunkFunctionAddressTable("lookup", "lookup:end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var source = image.Labels[caller];
		var code = image.Bytes.AsSpan(source);
		Assert.Equal(originalBytes - 2, image.Bytes.Length);
		Assert.Equal(image.Labels["method:landing:end"], image.Labels[target]);
		Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(code));
		Assert.Equal(image.Labels[target], source + 2 + BinaryPrimitives.ReadInt16BigEndian(code[2..]));
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		if (forward)
		{
			var operand = image.Labels[target] + 2;
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(image.Bytes.AsSpan(operand - 2)));
			Assert.Equal(image.Labels[leaf], operand + BinaryPrimitives.ReadInt16BigEndian(image.Bytes.AsSpan(operand)));
		}

		void EmitLeaf(string label)
		{
			a.Mark(label);
			a.EmitWord(0x7001);
			a.EmitWord(0x4E75);
		}

		void EmitTargetAt(int offset)
		{
			FenceAt(offset, "method:before-target");
			// A second entry in a closed range cannot move independently.
			if (exchange) a.Mark("method:range");
			a.Mark(target);
			if (forward) a.EmitBsr(copy);
			a.EmitWord(0x7001);
			a.EmitWord(0x4E75);
			a.Mark(exchange ? "method:range:end" : target + ":end");
		}

		void FenceAt(int end, string label)
		{
			Pad(end - 2);
			a.Mark(label);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Theory]
	[InlineData(false, false, false)]
	[InlineData(true, false, false)]
	[InlineData(true, true, false)]
	[InlineData(true, false, true)]
	public void ExchangesFarTargetsAcrossAPinnedWordBranch(bool forward, bool fundWidening, bool movePair)
	{
		const string target = "method:target";
		const string partner = "method:partner";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp("caller", external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		if (fundWidening) EmitBody(0x7000, "method:early");
		if (!forward) EmitBody(0x8000, target);

		// Inserting the target anywhere near the caller would put the
		// crossing BSR.W out of range. The exchange preserves its span.
		Pad(0xF000);
		a.Mark("crossing");
		a.EmitBsr("pinned");
		a.EmitWord(0x4E75);
		if (fundWidening)
		{
			Pad(0xFC00);
			a.Mark("compact");
			a.EmitJsr("method:early", external: false);
			a.EmitWord(0x4E75);
		}
		Pad(0x10400);
		a.Mark("caller");
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		EmitBody(0x13000, partner);
		if (fundWidening) EmitBody(0x14000, "method:second");
		Pad(0x16FFC);
		a.Mark("pinned");
		a.EmitWord(0x4E75);
		if (forward) EmitBody(0x19000, target);

		if (fundWidening)
		{
			// Moving the target widens two byte calls. Shortening the
			// long call pays for one and the compact call for the other.
			a.Mark("near1");
			a.EmitBsr(target);
			a.Mark("near2");
			a.EmitBsr(target);
			a.EmitWord(0x4E75);
		}

		if (movePair)
		{
			// Widening both calls would cost more than shortening the JSR.
			a.Mark("method:neighbor");
			a.EmitBsr(target);
			a.EmitBsr(target);
			a.EmitWord(0x4E75);
			a.Mark("method:neighbor:end");
		}

		Pad(0x1B000);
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

		Assert.Equal(originalBytes - (movePair ? 6 : fundWidening ? 4 : 2), image.Bytes.Length);
		if (fundWidening)
		{
			Assert.True(image.Labels["compact"] + 2 <= ushort.MaxValue);
			AssertCall("compact", "method:early");
			AssertCall("near1", target);
			AssertCall("near2", target);
		}
		else
		{
			Assert.Equal(image.Labels[partner + "-fence:end"], image.Labels[target]);
			Assert.Equal(image.Labels[target + "-fence:end"], image.Labels[partner]);
		}
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		if (movePair)
		{
			var neighbor = image.Labels["method:neighbor"];
			Assert.Equal(image.Labels[target + ":end"], neighbor);
			foreach (var source in new[] { neighbor, neighbor + 2 })
			{
				Assert.Equal(0x61, image.Bytes[source]);
				Assert.Equal(image.Labels[target], source + 2 + unchecked((sbyte)image.Bytes[source + 1]));
			}
		}
		AssertCall("caller", target);
		AssertCall("crossing", "pinned");

		void AssertCall(string from, string to)
		{
			var source = image.Labels[from];
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(image.Labels[to], source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void EmitBody(int start, string name)
		{
			Pad(start - 2);
			a.Mark(name + "-fence");
			a.EmitWord(0x4E75);
			a.Mark(name + "-fence:end");
			a.Mark(name);
			a.EmitWord(name == target ? (ushort)0x7001 : (ushort)0x7002);
			Pad(start + (movePair && name == partner ? 20 : 14));
			a.EmitWord(0x4E75);
			a.Mark(name + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Fact]
	public void PackedLookupRelaxesACallBelowTheShortRelocationCeiling()
	{
		const string lookup = "lookup";
		const string caller = "caller";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(caller, external: false);
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x6800);
		a.Mark(caller);
		a.EmitJsr(lookup, external: false);
		a.EmitWord(0x4E75);
		Pad(0x16000);
		a.Mark(lookup);
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark(lookup + ":end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(caller);
		a.EmitAddress(caller);
		a.TrackHunkFunctionAddressTable(lookup, lookup + ":end", "table", 2);

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var source = image.Labels[caller];
		var code = image.Bytes.AsSpan(source);
		var placedLookup = image.Labels[lookup];
		Assert.True(placedLookup < source);
		Assert.True(source + 2 <= ushort.MaxValue);
		Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(code));
		Assert.Equal(placedLookup, source + 2 + BinaryPrimitives.ReadInt16BigEndian(code[2..]));
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset == source + 2);

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Theory]
	[InlineData(false, false, false)]
	[InlineData(true, false, false)]
	[InlineData(true, true, false)]
	[InlineData(true, false, true)]
	public void PackedHunkMovesALateCallerEarlierWithoutBreakingItsIncomingBranch(bool singleCall, bool exchange, bool afterCopy)
	{
		const string caller = "method:caller";
		const string first = "first";
		const string second = "second";
		const string observer = "observer";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(observer, external: false);
		var slot = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(singleCall ? 0x9000 : 0x5000);
		a.Mark(first);
		a.EmitWord(0x4E75);
		if (exchange)
		{
			Pad(0x9400);
			a.Mark("crossing");
			a.EmitBsr("pinned");
			a.EmitWord(0x4E75);
		}
		Pad(singleCall ? 0x9800 : 0x8000);
		a.Mark(second);
		a.EmitWord(0x4E75);
		CloseMethodAt((singleCall ? 0x10100 : 0xC000) - 2, "method:landing");
		if (exchange)
		{
			// A straight insertion would overflow the crossing BSR.W.
			a.Mark("method:partner");
			Pad(0x10106);
			a.EmitWord(0x4E75);
			a.Mark("method:partner:end");
			Pad(0x113FC);
			a.Mark("pinned");
			a.EmitWord(0x4E75);
		}
		if (afterCopy)
		{
			Pad(0x11800 - 2);
			a.Mark("generated:hunk-far-call-leaf:previous");
			a.EmitWord(0x4E75);
		}
		else CloseMethodAt(0x11800 - 2, "method:before-caller");
		a.Mark(caller);
		a.EmitJsr(first, external: false);
		if (!singleCall) a.EmitJsr(second, external: false);
		a.EmitWord(0x4E75);
		a.Mark(caller + ":end");
		if (exchange)
		{
			a.Mark("near");
			a.EmitBsr(caller);
			a.EmitWord(0x4E75);
		}
		Pad(0x13000);
		a.Mark(observer);
		a.EmitBsr(caller);
		a.EmitWord(0x4E75);
		Pad(0x16000);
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
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		var callCount = singleCall ? 1 : 2;
		Assert.Equal(slot, image.Labels["lookup"]);
		Assert.Equal(originalBytes - 2 * callCount, image.Bytes.Length);
		Assert.Equal(image.Labels["method:landing:end"], image.Labels[caller]);
		Assert.Equal(image.Labels[caller] + 4 * callCount + 2, image.Labels[caller + ":end"]);
		Assert.DoesNotContain(image.Relocations, relocation => relocation.Offset > ushort.MaxValue);
		AssertCall(image.Labels[observer], caller);
		AssertCall(image.Labels[caller], first);
		if (!singleCall) AssertCall(image.Labels[caller] + 4, second);
		if (exchange)
		{
			Assert.Equal(image.Labels["method:before-caller:end"], image.Labels["method:partner"]);
			AssertCall(image.Labels["crossing"], "pinned");
			AssertCall(image.Labels["near"], caller);
		}

		void AssertCall(int source, string destination)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(image.Labels[destination],
				source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void CloseMethodAt(int offset, string name)
		{
			Pad(offset);
			a.Mark(name);
			a.EmitWord(0x4E75);
			a.Mark(name + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Fact]
	public void PackedHunkMovesAnEarlyCallerToKeepItsRelativeCallWhenTheCalleeMoves()
	{
		const string target = "method:target";
		const string early = "method:early";
		const string near = "method:near";
		const string late = "method:late";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(late, external: false);
		var slot = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		CloseMethodAt(0x37FE, "method:before-early");
		var originalEarly = a.Offset;
		a.Mark(early);
		a.EmitBsr(target);
		a.EmitWord(0x4E75);
		a.Mark(early + ":end");
		CloseMethodAt(0x5000, "method:caller-slot");
		Pad(0x8FE0);
		a.Mark(near);
		a.EmitBsr(target);
		a.EmitWord(0x4E75);
		a.Mark(near + ":end");
		CloseMethodAt(0x8FFE, "method:before-target");
		a.Mark(target);
		a.EmitWord(0x7001); // MOVEQ #1,D0
		a.EmitWord(0x4E75);
		a.Mark(target + ":end");
		CloseMethodAt(0xC000, "method:target-slot");
		Pad(0x13B00);
		a.Mark(late);
		a.EmitJsr(target, external: false);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		a.Mark(late + ":end");
		Pad(0x1B000);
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
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.True(image.Labels[early] > originalEarly + slot);
		Assert.Equal(image.Labels["method:target-slot:end"], image.Labels[target]);
		Assert.All(image.Relocations, relocation => Assert.True(relocation.Offset <= ushort.MaxValue));
		AssertCall(image.Labels[early]);
		AssertCall(image.Labels[near]);
		AssertCall(image.Labels[late]);
		AssertCall(image.Labels[late] + 4);

		void AssertCall(int source)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(image.Labels[target], source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void CloseMethodAt(int offset, string name)
		{
			Pad(offset);
			a.Mark(name);
			a.EmitWord(0x4E75);
			a.Mark(name + ":end");
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

	[Fact]
	public void PackedHunkMovesACalleeWithinReachOfSomeButNotAllCallers()
	{
		const string target = "method:target";
		const string near = "method:near";
		const string late = "method:late";
		const string far = "method:far";
		const string lookup = "method:lookup";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { PlaceHunkCallTargets = true },
			CompactHunkAddresses = true,
		};
		a.EmitJmp(late, external: false);
		var slot = a.Offset;
		a.Mark(M68kAssembler.HunkTableInsertionLabel);
		Pad(0x7FE0);
		a.Mark(near);
		a.EmitBsr(target);
		a.EmitWord(0x4E75);
		a.Mark(near + ":end");
		Pad(0x7FFE);
		a.Mark("method:before-target");
		a.EmitWord(0x4E75);
		a.Mark("method:before-target:end");
		a.Mark(target);
		a.EmitWord(0x7001); // MOVEQ #1,D0
		a.EmitWord(0x4E75);
		a.Mark(target + ":end");
		Pad(0xC000);
		a.Mark("method:boundary");
		a.EmitWord(0x4E75);
		a.Mark("method:boundary:end");
		Pad(0x13000);
		a.Mark(late);
		a.EmitJsr(target, external: false);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		a.Mark(late + ":end");
		Pad(0x18000);
		a.Mark(far);
		a.EmitJsr(target, external: false);
		a.EmitWord(0x4E75);
		a.Mark(far + ":end");
		Pad(0x1B000);
		a.Mark(lookup);
		a.EmitWord(0x41FA);
		a.EmitPcRelativeWord("table");
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark(lookup + ":end");
		a.MarkDataStart();
		a.EmitLong(0);
		a.Mark("table");
		a.EmitAddress(near);
		a.EmitAddress(late);
		a.TrackHunkFunctionAddressTable(lookup, lookup + ":end", "table", 2);
		var originalBytes = a.Offset;

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);

		var moved = image.Labels[target];
		Assert.Equal(slot, image.Labels[lookup]);
		Assert.Equal(originalBytes - 4, image.Bytes.Length);
		Assert.Equal(moved, image.Labels["method:boundary:end"]);
		AssertCall(image.Labels[near]);
		AssertCall(image.Labels[late]);
		AssertCall(image.Labels[late] + 4);
		var relocation = Assert.Single(image.Relocations.Where(relocation => relocation.Offset > ushort.MaxValue));
		Assert.Equal(image.Labels[far] + 2, relocation.Offset);
		Assert.Equal(moved, (int)BinaryPrimitives.ReadUInt32BigEndian(image.Bytes.AsSpan(relocation.Offset)));

		void AssertCall(int source)
		{
			var bytes = image.Bytes.AsSpan(source);
			Assert.Equal(0x6100, BinaryPrimitives.ReadUInt16BigEndian(bytes));
			Assert.Equal(moved, source + 2 + BinaryPrimitives.ReadInt16BigEndian(bytes[2..]));
		}

		void Pad(int end)
		{
			while (a.Offset < end) a.EmitWord(0x4E71);
		}
	}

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
