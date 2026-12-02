/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class HunkRelativeFunctionAddressTableTests
{
	[Theory]
	[InlineData(false, 4)]
	[InlineData(true, 2)]
	public void EncodesTaggedAndUntaggedEntriesWithoutGrowingCode(bool enable, int relocations)
	{
		const string method = "method:lookup";
		const string table = "table";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { RelativeFunctionAddressTables = enable },
		};
		a.Mark(method);
		a.EmitWord(0x43F9); // LEA table,A1
		a.EmitAddress(table);
		a.EmitWord(0x2031); // MOVE.L (A1,D0.W),D0
		a.EmitWord(0);
		a.EmitBranch(M68kCondition.True, "return");
		a.EmitWord(0x203C); // MOVE.L #first,D0
		a.EmitAddress("first");
		a.Mark("return");
		a.EmitWord(0x2040); // MOVEA.L D0,A0
		a.EmitWord(0x4E75);
		a.Mark(method + ":end");
		a.Mark("first");
		a.EmitWord(0x4E75);
		a.Mark("second");
		a.EmitWord(0x4E75);
		while (a.Offset < 0x10010) a.EmitWord(0x4E71);
		a.MarkDataStart();
		a.Mark(table);
		a.EmitAddress("first", addend: 1);
		a.EmitAddress("second");
		a.TrackHunkFunctionAddressTable(method, method + ":end", table, 2);
		var length = a.Offset;

		var result = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(relocations, result.Relocations.Count);
		Assert.Equal(length - 2, result.Bytes.Length);
		Assert.Equal((ushort)(enable ? 0x41F9 : 0x43F9), BinaryPrimitives.ReadUInt16BigEndian(result.Bytes));
		Assert.Equal((ushort)(enable ? 0xD1F0 : 0x2031), BinaryPrimitives.ReadUInt16BigEndian(result.Bytes.AsSpan(6)));
		var basis = enable ? result.Labels[table] : 0;
		Assert.Equal(result.Labels["first"] + 1 - basis, Entry(0));
		Assert.Equal(result.Labels["second"] - basis, Entry(1));

		int Entry(int index) => BinaryPrimitives.ReadInt32BigEndian(
			result.Bytes.AsSpan(result.Labels[table] + index * 4));
	}
}
