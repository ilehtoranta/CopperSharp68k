/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class RepeatedSignExtensionTests
{
	[Theory]
	[InlineData(0x4880, 0x4880, false, 4)]
	[InlineData(0x48C7, 0x48C7, false, 4)]
	[InlineData(0x48C0, 0x48C1, false, 6)]
	[InlineData(0x4880, 0x48C0, false, 6)]
	[InlineData(0x48C0, 0x48C0, true, 6)]
	public void FoldsOnlyTheSameExtensionWithoutAnAlternateEntry(
		int first, int second, bool alternateEntry, int bodyBytes)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { FoldRepeatedSignExtensions = true },
		};
		if (alternateEntry) a.EmitBranch(M68kCondition.Equal, "repeat");
		a.Mark("body");
		a.EmitWord((ushort)first);
		a.Mark("repeat");
		a.EmitWord((ushort)second);
		a.EmitWord(0x4E75);
		a.Mark("end");
		a.MarkDataStart();

		var image = a.Link(0, new Dictionary<string, uint>(), accountForRelocations: true);
		Assert.Equal(bodyBytes, image.Labels["end"] - image.Labels["body"]);
	}
}
