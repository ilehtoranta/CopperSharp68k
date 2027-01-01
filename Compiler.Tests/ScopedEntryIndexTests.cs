/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class ScopedEntryIndexTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedAddressSpansAndDestinationsMatchWholeImageAfterRebases(bool addendsOnly)
    {
        var buffer = new M68kAssemblyBuffer();
        buffer.Bytes.AddRange(new byte[256]);
        for (int i = 0; i < 80; i++)
        {
            buffer.Labels.Add($"label:{i}", i * 3);
            buffer.Addresses.Add(new(i, $"label:{i}", i % 11 == 0,
                i % 5 == 0 ? 0 : (i % 7 - 3) * 13));
        }

        for (int round = 0; round < 3; round++)
        {
            var full = new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(buffer, addendsOnly);
            var scoped = new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(buffer, addendsOnly, (63, 128));
            for (int start = 0; start < 240; start++)
                for (int end = start; end <= start + 8; end++)
                    Assert.Equal(full.BlocksReplacement(start, end), scoped.BlocksReplacement(start, end));
            if (round == 1) { buffer.Addresses.Add(new(90, "label:5", false, int.MaxValue)); buffer.Addresses.Add(new(94, "label:60", false, int.MinValue)); }
            buffer.InsertBytes(54, 6);
            buffer.RemoveBytes(139, 4);
        }
    }

    [Fact]
    public void ScopedAddressBoundariesRetainExactEndpointSemantics()
    {
        var buffer = new M68kAssemblyBuffer();
        buffer.Labels.Add("target", 40);
        buffer.Labels.Add("from-outside", 10);
        buffer.Labels.Add("external", 54);
        buffer.Addresses.AddRange([new(0, "target", false), new(4, "from-outside", false, 25),
            new(8, "external", true)]);
        var scoped = new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(buffer, bounds: (30, 60));
        Assert.False(scoped.BlocksReplacement(36, 40)); // open destination endpoint
        Assert.True(scoped.BlocksReplacement(39, 41));
        Assert.False(scoped.BlocksReplacement(40, 42));
        Assert.True(scoped.BlocksReplacement(35, 36)); // inclusive span end
        Assert.False(scoped.BlocksReplacement(36, 39));
        Assert.False(scoped.BlocksReplacement(53, 55)); // external address is not local
        Assert.True(scoped.BlocksReplacement(15, 16)); // whole-image fallback
    }

    [Fact]
    public void ScopedLocalEntriesIncludeAliasesAndGlobalIncomingSources()
    {
        var buffer = new M68kAssemblyBuffer();
        for (int i = 0; i < 60; i++) buffer.Labels.Add($"method:x:IL_{i:X4}", i * 4);
        buffer.Labels.Add("independent-alias", 100);
        buffer.Labels.Add("left-boundary", 64);
        buffer.Labels.Add("right-boundary", 128);
        buffer.Branches.AddRange([new(8, "method:x:IL_0012"), new(76, "method:x:IL_0013"),
            new(160, "method:x:IL_0030")]);
        buffer.PcRelative.Add(new(220, "method:x:IL_001B"));
        buffer.InstructionEffectOverrides.Add(8, new M68kInstructionEffects { IndirectBranchTargets = ["method:x:IL_001D"] });
        var code = Enumerable.Range(0, 60).Select(i => new M68kEmittedInstruction(i * 4,
            4, 0x4E71, 0, 0, true, M68kInstructionKind.Normal, null, false, false)).ToArray();
        var full = new M68kPeepholeOptimizer.LocalEntryIndex(buffer);
        var scoped = new M68kPeepholeOptimizer.LocalEntryIndex(buffer, (64, 128));
        foreach (var instruction in code)
        {
            Assert.Equal(full.Allows(instruction.Offset, code, []), scoped.Allows(instruction.Offset, code, []));
            Assert.Equal(full.Allows(instruction.Offset, code, [2,19,40]), scoped.Allows(instruction.Offset, code, [2,19,40]));
        }
        Assert.False(scoped.Allows(100, code, []));
        Assert.False(scoped.Allows(72, code, []));
        Assert.True(scoped.Allows(72, code, [2]));
        Assert.False(scoped.Allows(108, code, []));
        Assert.False(scoped.Allows(116, code, []));
        Assert.False(scoped.Allows(64, code, []));
        Assert.False(scoped.Allows(128, code, []));
    }
}
