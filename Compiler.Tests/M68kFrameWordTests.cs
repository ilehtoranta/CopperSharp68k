/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFrameWordTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(120, 562, 120, 122, 120, 46, 120, 46, "FrameWordsDirect", 12, 12, 12, 12)]
    [CpuBudget(126, 604, 128, 130, 126, 50, 126, 50, "FrameWordsPass", 12, 12, 12, 12)]
    [CpuBudget(136, 656, 136, 142, 136, 53, 136, 53, "FrameWordsStack", 16, 16, 16, 16)]
    [CpuBudget(120, 1630, 120, 332, 120, 136, 120, 136, "FrameWordsRepeat", 12, 12, 12, 12)]
    [CpuBudget(112, 554, 112, 120, 112, 47, 112, 47, "FrameWordsLowAlias", 12, 12, 12, 12)]
    [CpuBudget(114, 558, 116, 121, 114, 47, 114, 47, "FrameWordsHighAlias", 12, 12, 12, 12)]
    [CpuBudget(102, 518, 104, 113, 102, 45, 102, 45, "FrameWordsSame", 12, 12, 12, 12)]
    [CpuBudget(156, 626, 156, 138, 156, 53, 156, 53, "FrameWordsOneAlias", 12, 12, 12, 12)]
    [CpuBudget(130, 652, 132, 141, 130, 54, 130, 54, "FrameWordsThroughAlias", 16, 16, 16, 16)]
    [CpuBudget(118, 570, 120, 126, 118, 52, 118, 52, "FrameWordsNative", 12, 12, 12, 12)]
    [CpuBudget(92, 1178, 92, 236, 92, 104, 92, 104, "FrameWordsPair", 8, 8, 8, 8)]
    [CpuBudget(84, 1226, 86, 250, 84, 109, 84, 109, "FrameWordsPairAlias", 8, 8, 8, 8)]
    [CpuBudget(152, 2098, 152, 422, 152, 172, 152, 172, "FrameWordsFour", 16, 16, 16, 16)]
    [CpuBudget(118, 592, 120, 128, 118, 50, 118, 50, "FrameWordsMixed", 12, 12, 12, 12)]
    [CpuBudget(118, 592, 120, 128, 118, 50, 118, 50, "FrameWordsWrapperAlias", 12, 12, 12, 12)]
    [CpuBudget(130, 610, 132, 137, 130, 58, 130, 58, "FrameWordsUnknownAlias", 12, 12, 12, 12)]
    [CpuBudget(130, 610, 132, 137, 130, 58, 130, 58, "FrameWordsUnsignedAlias", 12, 12, 12, 12)]
    public void PreservePossiblyOverlappingWords(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int saved00, int saved20, int saved40, int saved60)
    {
        string entry = shape["FrameWords".Length..];
        using var program = new M68kIntegerTestProgram(typeof(FrameWordFixture), entry, target, M68kPeepholeOptimizationMode.FixedPoint, freestanding: true);
        long peak = 0;
        uint seed = 0x01234567;
        for (int i = 0; i < 72; i++)
        {
            uint a = i switch { 0 => 0, 1 => uint.MaxValue, 2 => 0x80000000, _ => seed };
            seed = unchecked(seed * 1664525 + 1013904223);
            uint b = i == 0 ? 0u : seed ^ (seed >> 11);
            uint[] words = [a, b, a ^ b, a + b];
            int second = entry switch
            {
                "LowAlias" or "Same" or "PairAlias" or "WrapperAlias" => 0,
                "OneAlias" or "UnknownAlias" or "UnsignedAlias" when (a & 1) != 0 => 0,
                _ => 1
            };
            int third = entry switch { "HighAlias" or "ThroughAlias" => 1, "Same" => 0, _ => 2 };
            int count = entry is "Repeat" or "Pair" or "PairAlias" or "Four" ? 7 : 1;
            for (int n = 0; n < count; n++)
            {
                if (entry == "Four") words[3] = (words[3] >> 8) | (words[2] << 24);
                if (entry is not ("Pair" or "PairAlias"))
                    words[third] = (words[third] >> 8) | (words[second] << 24);
                words[second] = (words[second] >> 8) | (words[0] << 24);
                words[0] = (words[0] >> 8) | ((a + 9) << 24);
            }
            int expected = unchecked((int)(words[0] ^ (words[1] + words[2] * 3)));
            if (entry == "Four") expected ^= (int)words[3];
            peak = Math.Max(peak, program.Execute(unchecked((int)a), unchecked((int)b), expected));
        }
        var stats = program.Image.AllocationStatistics;
        output.WriteLine($"BENCH {target} {shape} {program.Image.Code.Length} {peak} {stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} {stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
        M68kBudgetChecks.AssertAllocation(program.Image, model switch
        {
            M68kCpuModel.M68000 => saved00,
            M68kCpuModel.M68020 => saved20,
            M68kCpuModel.M68040 => saved40,
            M68kCpuModel.M68060 => saved60,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        });
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000)]
    [InlineData(M68kCpuTarget.M68020)]
    [InlineData(M68kCpuTarget.M68040)]
    [InlineData(M68kCpuTarget.M68060)]
    public void ReuseNeedsBothProofsAndDeadScratchAndFlags(M68kCpuTarget target)
    {
        foreach (string guard in new[] { "none", "first", "second", "entry", "scratch", "flags" })
        {
            var a = new M68kAssembler();
            a.EmitWord(0x2212); // MOVE.L (A2),D1
            a.EmitWord(0x2011); // MOVE.L (A1),D0
            Lane(0x2541, 0x2229, guard != "first");
            a.EmitWord(0x2010); // MOVE.L (A0),D0
            Lane(0x2341, 0x2228, guard != "second");
            var live = guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend;
            a.SetInstructionEffects(a.Offset, new((ushort)(guard == "scratch" ? 255 : 254), 0, 127, 128, live,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.Equal(guard == "none"
                ? "221220111200E099248122101001E09822804E75"
                : "221220111200E0992481221120101200E099228122104E75", Convert.ToHexString(code));

            void Lane(ushort store, ushort load, bool independent)
            {
                a.EmitWord(0x1200); // MOVE.B D0,D1
                a.EmitWord(0xE099); // ROR.L #8,D1
                int start = a.Offset;
                a.EmitWord(store);
                a.EmitWord(0);
                if (guard == "entry" && store == 0x2541) a.Mark("public:frame-reload");
                a.EmitWord(load);
                a.EmitWord(0);
                if (independent) a.RecordSeparateFrameWords(start, start + 4);
            }
        }
    }
}

public static unsafe class FrameWordFixture
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Prepend(uint next, int count, ref uint lo, ref uint middle, ref uint hi)
    {
        do
        {
            hi = (hi >> 8) | (middle << 24);
            middle = (middle >> 8) | (lo << 24);
            lo = (lo >> 8) | (next << 24);
        } while (--count > 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Forward(uint next, ref uint lo, ref uint middle, ref uint hi) =>
        Prepend(next, 1, ref lo, ref middle, ref hi);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void StackForward(uint next, int count, ref uint lo, ref uint middle, ref uint hi) =>
        Prepend(next, count, ref lo, ref middle, ref hi);

    public static int Direct()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Prepend(a + 9, 1, ref a, ref b, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int Pass()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Forward(a + 9, ref a, ref b, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int Stack()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        StackForward(a + 9, 1, ref a, ref b, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int Repeat()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Prepend(a + 9, 7, ref a, ref b, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int LowAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Prepend(a + 9, 1, ref a, ref a, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int HighAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Prepend(a + 9, 1, ref a, ref b, ref b);
        return (int)(a ^ (b + c * 3));
    }

    public static int Same()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        Prepend(a + 9, 1, ref a, ref a, ref a);
        return (int)(a ^ (b + c * 3));
    }

    public static int OneAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        if ((a & 1) == 0) Prepend(a + 9, 1, ref a, ref b, ref c);
        else Prepend(a + 9, 1, ref a, ref a, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int ThroughAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        StackForward(a + 9, 1, ref a, ref b, ref b);
        return (int)(a ^ (b + c * 3));
    }

    public static int Native()
    {
        uint* p = (uint*)0x4000;
        uint c = p[0] ^ p[1];
        Prepend(p[0] + 9, 1, ref p[0], ref p[1], ref c);
        return (int)(p[0] ^ (p[1] + c * 3));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrependTwo(uint next, int count, ref uint lo, ref uint hi)
    {
        do
        {
            hi = (hi >> 8) | (lo << 24);
            lo = (lo >> 8) | (next << 24);
        } while (--count > 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrependFour(uint next, int count, ref uint lo, ref uint m1, ref uint m2, ref uint hi)
    {
        do
        {
            hi = (hi >> 8) | (m2 << 24);
            m2 = (m2 >> 8) | (m1 << 24);
            m1 = (m1 >> 8) | (lo << 24);
            lo = (lo >> 8) | (next << 24);
        } while (--count > 0);
    }

    public static int Pair()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        PrependTwo(a + 9, 7, ref a, ref b);
        return (int)(a ^ (b + c * 3));
    }

    public static int PairAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        PrependTwo(a + 9, 7, ref a, ref a);
        return (int)(a ^ (b + c * 3));
    }

    public static int Four()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b, d = a + b;
        PrependFour(a + 9, 7, ref a, ref b, ref c, ref d);
        return (int)(a ^ (b + c * 3) ^ d);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint WithLocal(uint next, uint value, ref uint lo, ref uint middle)
    {
        uint hi = value;
        Prepend(next, 1, ref lo, ref middle, ref hi);
        return hi;
    }

    public static int Mixed()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        c = WithLocal(a + 9, c, ref a, ref b);
        return (int)(a ^ (b + c * 3));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AliasInWrapper(uint next, ref uint lo, ref uint hi) =>
        Prepend(next, 1, ref lo, ref lo, ref hi);

    public static int WrapperAlias()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004, c = a ^ b;
        AliasInWrapper(a + 9, ref a, ref c);
        return (int)(a ^ (b + c * 3));
    }

    public static int UnknownAlias()
    {
        uint* p = (uint*)0x4000;
        uint c = p[0] ^ p[1];
        Prepend(p[0] + 9, 1, ref p[0], ref p[1 - (int)(p[0] & 1)], ref c);
        return (int)(p[0] ^ (p[1] + c * 3));
    }

    public static int UnsignedAlias()
    {
        uint* p = (uint*)0x4000;
        uint c = p[0] ^ p[1];
        Prepend(p[0] + 9, 1, ref p[0], ref p[1 - (p[0] & 1)], ref c);
        return (int)(p[0] ^ (p[1] + c * 3));
    }
}
