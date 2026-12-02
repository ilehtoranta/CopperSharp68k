/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class HunkWrapperPlacementTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void MovesIndirectWrappersAndPreservesTheirTableEntries(bool enable)
	{
		const string target = "method:target";
		const string first = "method:first";
		const string second = "method:second";
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { ClusterIndirectCallWrappers = enable },
		};
		a.Mark(target);
		a.EmitWord(0x7000);
		a.EmitWord(0x4E75);
		a.Mark(target + ":end");
		while (a.Offset < 0x9000 - 2) a.EmitWord(0x4E71);
		a.EmitWord(0x4E75);
		EmitWrapper(first, 0x7001);
		EmitWrapper(second, 0x7002);
		a.MarkDataStart();
		a.Mark("entries");
		a.EmitAddress(first);
		a.EmitAddress(second);

		var result = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(enable ? 2 : 4, result.Relocations.Count);
		var table = result.Labels["entries"];
		var firstBody = result.Labels[first];
		var secondBody = result.Labels[second];
		Assert.Equal((uint)firstBody, BinaryPrimitives.ReadUInt32BigEndian(result.Bytes.AsSpan(table)));
		Assert.Equal((uint)secondBody, BinaryPrimitives.ReadUInt32BigEndian(result.Bytes.AsSpan(table + 4)));
		Assert.Equal((ushort)0x7001, Word(firstBody));
		Assert.Equal((ushort)0x7002, Word(secondBody));
		Assert.Equal(firstBody + (enable ? 8 : 10), result.Labels[first + ":end"]);

		foreach (var call in new[] { firstBody + 2, secondBody + 2 })
		{
			Assert.Equal((ushort)(enable ? 0x6100 : 0x4EB9), Word(call));
			var destination = enable
				? call + 2 + unchecked((short)Word(call + 2))
				: (int)BinaryPrimitives.ReadUInt32BigEndian(result.Bytes.AsSpan(call + 2));
			Assert.Equal(result.Labels[target], destination);
		}

		ushort Word(int offset) => BinaryPrimitives.ReadUInt16BigEndian(result.Bytes.AsSpan(offset));
		void EmitWrapper(string label, ushort opcode)
		{
			a.Mark(label);
			a.EmitWord(opcode);
			a.EmitJsr(target, external: false);
			a.EmitWord(0x4E75);
			a.Mark(label + ":end");
		}
	}
}
