/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(28, 94, 28, 20, 28, 9, 28, 9, nameof(GuardedCountFixture.Limit))]
    [CpuBudget(26, 86, 26, 19, 26, 8, 26, 8, nameof(GuardedCountFixture.EqualThreshold))]
    [CpuBudget(38, 108, 36, 23, 38, 10, 38, 10, nameof(GuardedCountFixture.Underflow))]
    [CpuBudget(32, 108, 32, 24, 32, 11, 32, 11, nameof(GuardedCountFixture.WiderStep))]
    [CpuBudget(34, 116, 34, 25, 34, 12, 34, 12, nameof(GuardedCountFixture.VaryingLimit))]
    [CpuBudget(42, 118, 40, 25, 42, 12, 42, 12, nameof(GuardedCountFixture.SignedInput))]
    [CpuBudget(42, 122, 40, 23, 42, 12, 42, 12, nameof(GuardedCountFixture.LiveLimit))]
    [CpuBudget(50, 2412, 54, 569, 50, 235, 50, 235, nameof(GuardedCountFixture.ReadOnUpdate))]
    [CpuBudget(32, 102, 32, 24, 32, 10, 32, 10, nameof(GuardedCountFixture.IncrementTwo))]
    [CpuBudget(46, 1840, 52, 442, 40, 15, 40, 15, nameof(GuardedCountFixture.Weighted))]
    [CpuBudget(28, 92, 28, 19, 28, 9, 28, 9, nameof(GuardedCountFixture.LimitedCaller))]
    [CpuBudget(26, 84, 26, 18, 26, 8, 26, 8, nameof(GuardedCountFixture.Unguarded))]
    [CpuBudget(24, 94, 24, 22, 24, 8, 24, 8, nameof(GuardedCountFixture.ZeroBias))]
    [CpuBudget(34, 116, 34, 26, 34, 11, 34, 11, nameof(GuardedCountFixture.CrossThreshold))]
    [CpuBudget(28, 1552, 32, 339, 28, 200, 28, 200, nameof(GuardedCountFixture.TripleStep))]
    [CpuBudget(34, 118, 34, 28, 34, 13, 34, 13, nameof(GuardedCountFixture.WrapStep))]
    [CpuBudget(34, 114, 34, 26, 34, 11, 34, 11, nameof(GuardedCountFixture.LastWord))]
    [CpuBudget(20, 78, 20, 18, 20, 7, 20, 7, nameof(GuardedCountFixture.PlainStep))]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, nameof(GuardedCountFixture.ToZero))]
    [CpuBudget(22, 76, 22, 19, 22, 7, 22, 7, nameof(GuardedCountFixture.CountDown))]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, nameof(GuardedCountFixture.ThroughOne))]
    [CpuBudget(34, 102, 32, 21, 34, 10, 34, 10, nameof(GuardedCountFixture.ThroughTwelve))]
    [CpuBudget(24, 92, 24, 22, 24, 8, 24, 8, nameof(GuardedCountFixture.SubtractFour))]
    [CpuBudget(36, 116, 36, 25, 38, 12, 38, 12, nameof(GuardedCountFixture.AboveWord))]
    [CpuBudget(32, 98, 32, 21, 34, 10, 34, 10, nameof(GuardedCountFixture.AboveByte))]
    [CpuBudget(28, 94, 28, 20, 28, 9, 28, 9, nameof(GuardedCountFixture.StrictGuard))]
    [CpuBudget(20, 76, 20, 16, 20, 7, 20, 7, nameof(GuardedCountFixture.NonzeroBarrier))]
    [CpuBudget(28, 1552, 32, 339, 28, 200, 28, 200, nameof(GuardedCountFixture.VaryingStep))]
    public void CompiledGuardedCounts(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(GuardedCountFixture).Assembly.Location,
            EntryPoint = typeof(GuardedCountFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name == nameof(GuardedCountFixture.LimitedCaller) ? 4 : 0);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 15, 16, 17, 255, 256, 65535, 65536, 65544, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 5, 15, 32 })
            Check(x, n);
        bool repeated = name is nameof(GuardedCountFixture.ReadOnUpdate) or nameof(GuardedCountFixture.TripleStep) or
            nameof(GuardedCountFixture.VaryingStep) ||
            name == nameof(GuardedCountFixture.Weighted) &&
            model is M68kCpuModel.M68000 or M68kCpuModel.M68020;
        if (!repeated)
        {
            foreach (uint x in new uint[] { 0, 3, 5, 6, 8, 9, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
            foreach (uint n in new uint[] { 0x10000, 0x10001, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
                Check(x, n);
        }
        Assert.Equal(0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        static uint Variable(uint value, uint count)
        {
            uint result = 0;
            while (count != 0 && value > 3)
            {
                value = unchecked(value - ++result);
                count--;
            }
            return result;
        }

        static uint Wrap(uint value, uint count)
        {
            if (count > 32)
                return (value & 3) == 3 ? 2 * count : 2 * Math.Min(count, value / 4);
            uint result = 0;
            while (count != 0 && value > 2)
            {
                value = unchecked(value - 4);
                result += 2;
                count--;
            }
            return result;
        }

        void Check(uint x, uint n)
        {
            uint total = x < 5 ? 7 : Math.Min(n, x - 2);
            uint expected = name switch
            {
                nameof(GuardedCountFixture.EqualThreshold) => x < 6 ? 9 : Math.Min(n, x - 6),
                nameof(GuardedCountFixture.Underflow) => x < 5 ? 7 : x <= 7 ? 0u : Math.Min(n, x - 7),
                nameof(GuardedCountFixture.WiderStep) => x < 5 ? 7 : Math.Min(n, (x - 1) / 2),
                nameof(GuardedCountFixture.VaryingLimit) => x < 5 ? 7 : Math.Min(n - n / 2, x - 2),
                nameof(GuardedCountFixture.SignedInput) => (int)x < 0 ? 0 : total,
                nameof(GuardedCountFixture.LiveLimit) => x < 5 ? 7 : total ^ (x - total),
                nameof(GuardedCountFixture.IncrementTwo) => x < 5 ? 7 : total * 2,
                nameof(GuardedCountFixture.Weighted) => x < 5 ? 7 : unchecked((uint)((ulong)total * (total - 1) / 2)),
                nameof(GuardedCountFixture.Unguarded) => x <= 2 ? 0u : Math.Min(n, x - 2),
                nameof(GuardedCountFixture.ZeroBias) => Math.Min(n, (x >> 2)) * 8,
                nameof(GuardedCountFixture.CrossThreshold) => Math.Min(n, (x <= 7 ? 0u : (x - 4) >> 2)) * 4,
                nameof(GuardedCountFixture.TripleStep) => Math.Min(n, (x / 3)),
                nameof(GuardedCountFixture.WrapStep) => Wrap(x, n),
                nameof(GuardedCountFixture.LastWord) => Math.Min(n, (x <= 8 ? 0u : (x - 1) >> 3)) * 2,
                nameof(GuardedCountFixture.PlainStep) => Math.Min(n, (x >> 1)),
                nameof(GuardedCountFixture.ToZero) => Math.Min(x, n),
                nameof(GuardedCountFixture.CountDown) => Math.Min(x, n) * 2,
                nameof(GuardedCountFixture.ThroughOne) => Math.Min(x, n),
                nameof(GuardedCountFixture.ThroughTwelve) => x < 12 ? 0u : Math.Min(n, x - 11),
                nameof(GuardedCountFixture.SubtractFour) => Math.Min(n, x >> 2) * 4,
                nameof(GuardedCountFixture.AboveWord) => x <= 65535 ? 0u : Math.Min(n, (x - 65528) >> 3),
                nameof(GuardedCountFixture.AboveByte) => x <= 255 ? 0u : Math.Min(n, x - 255),
                nameof(GuardedCountFixture.StrictGuard) => x <= 4 ? 7 : x == 5 ? 0u : Math.Min(n, x - 5),
                nameof(GuardedCountFixture.NonzeroBarrier) => Math.Min(n, unchecked(x - 3)),
                nameof(GuardedCountFixture.VaryingStep) => Variable(x, n),
                _ => total
            };
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x3044, n);
            bus.Inner.WriteLong(0x3048, 1);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int k = 0; k < 1500 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            int reads = name == nameof(GuardedCountFixture.ReadOnUpdate) && x >= 5 ? (int)total : 0;
            Assert.Equal(reads + 2, bus.Accesses.Count);
            Assert.Equal((0x3040u, 4, false), bus.Accesses[0]);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[1]);
            for (int i = 2; i < bus.Accesses.Count; i++)
                Assert.Equal((0x3048u, 4, false), bus.Accesses[i]);
        }
    }
}

public static class GuardedCountFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint Limit()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x--; }
        return total;
    }

    public static uint EqualThreshold()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 6) return 9;
        for (uint i = 0; i < n; i++)
            if (x > 6) { total++; x--; }
        return total;
    }

    public static uint Underflow()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 7) { total++; x--; }
        return total;
    }

    public static uint WiderStep()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x -= 2; }
        return total;
    }

    public static uint VaryingLimit()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x--; n--; }
        return total;
    }

    public static uint SignedInput()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if ((int)x > 2) { total++; x--; }
        return total;
    }

    public static uint LiveLimit()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x--; }
        return total ^ x;
    }

    public static uint ReadOnUpdate()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total += APTR.ReadUInt32((APTR)0x3048, 0); x--; }
        return total;
    }

    public static uint IncrementTwo()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total += 2; x--; }
        return total;
    }

    public static uint Weighted()
    {
        uint x = X(), n = N(), total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total += i; x--; }
        return total;
    }

    public static uint LimitedCaller()
        => Limited(X(), N());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Limited(uint x, uint n)
    {
        uint total = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x--; }
        return total;
    }

    public static uint Unguarded()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x--; }
        return total;
    }

    public static uint ZeroBias()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total += 8; x -= 4; }
        return total;
    }

    public static uint CrossThreshold()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 7) { total += 4; x -= 4; }
        return total;
    }

    public static uint TripleStep()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total++; x -= 3; }
        return total;
    }

    public static uint WrapStep()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total += 2; x -= 4; }
        return total;
    }

    public static uint LastWord()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 8) { total += 2; x -= 8; }
        return total;
    }

    public static uint PlainStep()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 1) { total++; x -= 2; }
        return total;
    }

    public static uint ToZero()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 0) { total++; x--; }
        return total;
    }

    public static uint CountDown()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) { total += 2; x--; }
        return total;
    }

    public static uint ThroughOne()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x >= 1) { total++; x--; }
        return total;
    }

    public static uint ThroughTwelve()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x >= 12) { total++; x--; }
        return total;
    }

    public static uint SubtractFour()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x >= 4) { total += 4; x -= 4; }
        return total;
    }

    public static uint AboveWord()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 65535) { total++; x -= 8; }
        return total;
    }

    public static uint AboveByte()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 255) { total++; x--; }
        return total;
    }

    public static uint StrictGuard()
    {
        uint x = X(), n = N(), total = 0;
        if (x <= 4) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 5) { total++; x--; }
        return total;
    }

    public static uint NonzeroBarrier()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 3) { total++; x--; }
        return total;
    }

    public static uint VaryingStep()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total++; x -= i + 1; }
        return total;
    }
}
