/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitOdd))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(IndexPredicateFixture.HitEven))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitAny))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(IndexPredicateFixture.HitZero))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitEqual))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(IndexPredicateFixture.HitNotEqual))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(IndexPredicateFixture.HitLower))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitHigher))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitAtLeast))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(IndexPredicateFixture.HitAtMost))]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, nameof(IndexPredicateFixture.HitInput))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.HitBitValue))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(IndexPredicateFixture.HitBitSkip))]
    [CpuBudget(18, 60, 18, 14, 18, 6, 18, 6, nameof(IndexPredicateFixture.HitHigh))]
    [CpuBudget(18, 68, 20, 15, 18, 6, 18, 6, nameof(IndexPredicateFixture.HitPreseed))]
    [CpuBudget(18, 70, 20, 16, 18, 6, 18, 6, nameof(IndexPredicateFixture.HitReplace))]
    [CpuBudget(20, 596, 22, 126, 20, 53, 20, 53, nameof(IndexPredicateFixture.HitOrdered))]
    [CpuBudget(28, 96, 28, 20, 28, 10, 28, 10, nameof(IndexPredicateFixture.HitVariable))]
    [CpuBudget(32, 94, 32, 18, 32, 10, 32, 10, nameof(IndexPredicateFixture.HitChanging))]
    [CpuBudget(8, 42, 8, 10, 8, 3, 8, 3, nameof(IndexPredicateFixture.CountOdd))]
    [CpuBudget(12, 54, 12, 12, 12, 5, 12, 5, nameof(IndexPredicateFixture.CountEven))]
    [CpuBudget(14, 54, 14, 12, 14, 5, 14, 5, nameof(IndexPredicateFixture.CountHigher))]
    [CpuBudget(18, 62, 18, 14, 18, 7, 18, 7, nameof(IndexPredicateFixture.CountLower))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(IndexPredicateFixture.CountEqual))]
    [CpuBudget(18, 62, 16, 12, 18, 5, 18, 5, nameof(IndexPredicateFixture.CountUnequal))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(IndexPredicateFixture.CountZero))]
    [CpuBudget(18, 68, 18, 14, 18, 6, 18, 6, nameof(IndexPredicateFixture.CountMultiple))]
    [CpuBudget(8, 44, 8, 10, 8, 3, 8, 3, nameof(IndexPredicateFixture.CountOffset))]
    [CpuBudget(20, 78, 20, 15, 20, 7, 20, 7, nameof(IndexPredicateFixture.CountMiddle))]
    [CpuBudget(14, 66, 14, 16, 14, 6, 14, 6, nameof(IndexPredicateFixture.CountScaled))]
    [CpuBudget(24, 74, 22, 14, 24, 7, 24, 7, nameof(IndexPredicateFixture.HitLastOdd))]
    [CpuBudget(18, 60, 18, 12, 18, 6, 18, 6, nameof(IndexPredicateFixture.HitLastEven))]
    [CpuBudget(22, 76, 22, 14, 22, 8, 22, 8, nameof(IndexPredicateFixture.HitLastOffset))]
    [CpuBudget(24, 74, 22, 14, 24, 7, 24, 7, nameof(IndexPredicateFixture.HitLastHigh))]
    [CpuBudget(16, 56, 16, 12, 16, 5, 16, 5, nameof(IndexPredicateFixture.HitLastAfter))]
    [CpuBudget(16, 56, 16, 13, 16, 6, 16, 6, nameof(IndexPredicateFixture.HitLastEqual))]
    [CpuBudget(20, 62, 20, 14, 20, 5, 20, 5, nameof(IndexPredicateFixture.HitLastHot))]
    [CpuBudget(26, 74, 24, 15, 26, 7, 26, 7, nameof(IndexPredicateFixture.HitLastLower))]
    [CpuBudget(26, 72, 24, 15, 26, 6, 26, 6, nameof(IndexPredicateFixture.HitLastExcept))]
    [CpuBudget(32, 94, 32, 18, 32, 10, 32, 10, nameof(IndexPredicateFixture.HitLastChange))]
    [CpuBudget(28, 80, 28, 16, 28, 9, 28, 9, nameof(IndexPredicateFixture.HitLastAll))]
    [CpuBudget(28, 80, 28, 16, 28, 9, 28, 9, nameof(IndexPredicateFixture.HitLastAlt))]
    public void CompiledIndexPredicates(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(IndexPredicateFixture).Assembly.Location,
            EntryPoint = typeof(IndexPredicateFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus { AdvanceSample = true };
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32 })
            Check(x, n);
        if (name != nameof(IndexPredicateFixture.HitOrdered))
        {
            foreach (uint x in new uint[] { 0, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
            foreach (uint n in new uint[] { 0xFFFF, 0x10000, 0x10001, 0x7FFFFFFF, 0x80000000, 0x80000001, uint.MaxValue })
                Check(x, n);
        }
        Assert.Equal(0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        void Check(uint x, uint n)
        {
            uint expected = name switch
            {
                nameof(IndexPredicateFixture.HitOdd) => n > 1 ? 11u : 0u,
                nameof(IndexPredicateFixture.HitEven) => n > 0 ? 13u : 1u,
                nameof(IndexPredicateFixture.HitAny) => n > 4 ? 11u : 0u,
                nameof(IndexPredicateFixture.HitZero) => n > 0 ? 7u : 0u,
                nameof(IndexPredicateFixture.HitEqual) => n > 4 ? 19u : 0u,
                nameof(IndexPredicateFixture.HitNotEqual) => n > 0 ? 17u : 7u,
                nameof(IndexPredicateFixture.HitLower) => n > 0 ? 11u : 0u,
                nameof(IndexPredicateFixture.HitHigher) => n > 4 ? 11u : 0u,
                nameof(IndexPredicateFixture.HitAtLeast) => n > 3 ? 11u : 0u,
                nameof(IndexPredicateFixture.HitAtMost) => n > 0 ? 12u : 0u,
                nameof(IndexPredicateFixture.HitInput) => n > x ? 33u : 0u,
                nameof(IndexPredicateFixture.HitBitValue) => n > 3 ? 77u : 0u,
                nameof(IndexPredicateFixture.HitBitSkip) => n > 0 ? 7u : 0u,
                nameof(IndexPredicateFixture.HitHigh) => n > 0x80000000 ? 7u : 0u,
                nameof(IndexPredicateFixture.HitPreseed) => n > 4 ? 23u : x,
                nameof(IndexPredicateFixture.HitReplace) => n > 1 ? x : 0,
                nameof(IndexPredicateFixture.HitOrdered) => n >> 1,
                nameof(IndexPredicateFixture.HitVariable) => x != 0 && n > (x & (0u - x)) ? 11u : 0u,
                nameof(IndexPredicateFixture.HitChanging) => n <= 4 ? 0u : ((n - 1) & 4) != 0 ? n - 1 : (n & ~7u) - 1,
                nameof(IndexPredicateFixture.CountOdd) => n / 2,
                nameof(IndexPredicateFixture.CountEven) => n - n / 2,
                nameof(IndexPredicateFixture.CountHigher) => n > 4 ? n - 4 : 0u,
                nameof(IndexPredicateFixture.CountLower) => n < 4 ? n : 4u,
                nameof(IndexPredicateFixture.CountEqual) => n > 3 ? 1u : 0u,
                nameof(IndexPredicateFixture.CountUnequal) => n > 3 ? n - 1 : n,
                nameof(IndexPredicateFixture.CountZero) => n > 0 ? 1u : 0u,
                nameof(IndexPredicateFixture.CountMultiple) => (uint)(((ulong)n + 3) >> 2),
                nameof(IndexPredicateFixture.CountOffset) => n >> 2,
                nameof(IndexPredicateFixture.CountMiddle) => (uint)(((ulong)n + 3) >> 3),
                nameof(IndexPredicateFixture.CountScaled) => (n - n / 2) * 4,
                nameof(IndexPredicateFixture.HitLastOdd) => n > 1 ? ((n & ~1u) - 1) : 0u,
                nameof(IndexPredicateFixture.HitLastEven) => n != 0 ? (n - 1) & ~1u : 7u,
                nameof(IndexPredicateFixture.HitLastOffset) => n > 3 ? (n - 4) / 8 * 8 + 3 : 7u,
                nameof(IndexPredicateFixture.HitLastHigh) => n > 7 ? n / 8 * 8 - 1 : 0u,
                nameof(IndexPredicateFixture.HitLastAfter) => n > 4 ? n - 1 : 0u,
                nameof(IndexPredicateFixture.HitLastEqual) => n > 9 ? 9u : 7u,
                nameof(IndexPredicateFixture.HitLastHot) => n > 0x80000000u ? n - 1 : 7u,
                nameof(IndexPredicateFixture.HitLastLower) => n == 0 ? 11u : Math.Min(n, 9u) - 1,
                nameof(IndexPredicateFixture.HitLastExcept) => n == 0 ? 11u : n == 6 ? 4u : n - 1,
                nameof(IndexPredicateFixture.HitLastChange) => n <= 8 ? 7u : ((n - 1) & 8) != 0 ? n - 1 : n / 16 * 16 - 1,
                nameof(IndexPredicateFixture.HitLastAll) => n <= 1 ? 0u : (n - 1) % 16 == 0 ? n - 2 : n - 1,
                nameof(IndexPredicateFixture.HitLastAlt) => n <= 1 ? 0u : ((n - 1) & 5) == 0 ? n - 2 : n - 1,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x3044, n);
            bus.Inner.WriteLong(0x3048, 1);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xA555FFFFu - (uint)r;
            for (int k = 0; k < 1500 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            int samples = name == nameof(IndexPredicateFixture.HitOrdered) ? (int)(n >> 1) : 0;
            bool readsX = name is nameof(IndexPredicateFixture.HitInput) or nameof(IndexPredicateFixture.HitPreseed) or
                nameof(IndexPredicateFixture.HitReplace) or nameof(IndexPredicateFixture.HitVariable);
            Assert.Equal((readsX ? 2 : 1) + samples, bus.Accesses.Count);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[0]);
            if (readsX) Assert.Equal((0x3040u, 4, false), bus.Accesses[1]);
            for (int j = 1; j <= samples; j++) Assert.Equal((0x3048u, 4, false), bus.Accesses[j]);
        }
    }
}

public static class IndexPredicateFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint HitOdd()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) != 0) value = 11;
        return value;
    }

    public static uint HitEven()
    {
        uint n = N(), value = 1;
        for (uint i = 0; i < n; i++)
            if ((i & 1) == 0) value = 13;
        return value;
    }

    public static uint HitAny()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 12) != 0) value = 11;
        return value;
    }

    public static uint HitZero()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i == 0) value = 7;
        return value;
    }

    public static uint HitEqual()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i == 4) value = 19;
        return value;
    }

    public static uint HitNotEqual()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if (i != 5) value = 17;
        return value;
    }

    public static uint HitLower()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i < 9) value = 11;
        return value;
    }

    public static uint HitHigher()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i > 3) value = 11;
        return value;
    }

    public static uint HitAtLeast()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i >= 3) value = 11;
        return value;
    }

    public static uint HitAtMost()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i <= 3) value = 12;
        return value;
    }

    public static uint HitInput()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i == x) value = 33;
        return value;
    }

    public static uint HitBitValue()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 7) == 3) value = 77;
        return value;
    }

    public static uint HitBitSkip()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 7) != 3) value = 7;
        return value;
    }

    public static uint HitHigh()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 0x80000000u) != 0) value = 7;
        return value;
    }

    public static uint HitPreseed()
    {
        uint n = N(), value = X();
        for (uint i = 0; i < n; i++)
            if ((i & 4) != 0) value = 23;
        return value;
    }

    public static uint HitReplace()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 3) != 0) value = x;
        return value;
    }

    public static uint HitOrdered()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) != 0) value = APTR.ReadUInt32((APTR)0x3048, 0);
        return value;
    }

    public static uint HitVariable()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & x) != 0) value = 11;
        return value;
    }

    public static uint HitChanging()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 4) != 0) value = i;
        return value;
    }

    public static uint CountOdd()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) != 0) value++;
        return value;
    }

    public static uint CountEven()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) == 0) value++;
        return value;
    }

    public static uint CountHigher()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i >= 4) value++;
        return value;
    }

    public static uint CountLower()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i < 4) value++;
        return value;
    }

    public static uint CountEqual()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i == 3) value++;
        return value;
    }

    public static uint CountUnequal()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i != 3) value++;
        return value;
    }

    public static uint CountZero()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i == 0) value++;
        return value;
    }

    public static uint CountMultiple()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 3) == 0) value++;
        return value;
    }

    public static uint CountOffset()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 3) == 3) value++;
        return value;
    }

    public static uint CountMiddle()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 7) == 4) value++;
        return value;
    }

    public static uint CountScaled()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) == 0) value += 4;
        return value;
    }

    public static uint HitLastOdd()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 1) != 0) value = i;
        return value;
    }

    public static uint HitLastEven()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if ((i & 1) == 0) value = i;
        return value;
    }

    public static uint HitLastOffset()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if ((i & 7) == 3) value = i;
        return value;
    }

    public static uint HitLastHigh()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 7) == 7) value = i;
        return value;
    }

    public static uint HitLastAfter()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if (i > 3) value = i;
        return value;
    }

    public static uint HitLastEqual()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if (i == 9) value = i;
        return value;
    }

    public static uint HitLastHot()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if ((i & 0x80000000u) != 0) value = i;
        return value;
    }

    public static uint HitLastLower()
    {
        uint n = N(), value = 11;
        for (uint i = 0; i < n; i++)
            if (i < 9) value = i;
        return value;
    }

    public static uint HitLastExcept()
    {
        uint n = N(), value = 11;
        for (uint i = 0; i < n; i++)
            if (i != 5) value = i;
        return value;
    }

    public static uint HitLastChange()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++)
            if ((i & 8) != 0) value = i;
        return value;
    }

    public static uint HitLastAll()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 15) != 0) value = i;
        return value;
    }

    public static uint HitLastAlt()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            if ((i & 5) != 0) value = i;
        return value;
    }
}
