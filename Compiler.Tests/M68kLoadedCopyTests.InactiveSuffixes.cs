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
    [CpuBudget(26, 96, 26, 22, 26, 9, 26, 9, nameof(SuffixFixture.ResidueZero))]
    [CpuBudget(34, 124, 34, 28, 34, 13, 34, 13, nameof(SuffixFixture.ResidueFour))]
    [CpuBudget(34, 126, 34, 28, 34, 13, 34, 13, nameof(SuffixFixture.ResidueOdd))]
    [CpuBudget(24, 88, 24, 20, 24, 8, 24, 8, nameof(SuffixFixture.UnsignedBarrier))]
    [CpuBudget(38, 118, 36, 27, 38, 11, 38, 11, nameof(SuffixFixture.SignedStride))]
    [CpuBudget(36, 112, 34, 26, 36, 10, 36, 10, nameof(SuffixFixture.SignedCeiling))]
    [CpuBudget(28, 100, 28, 20, 28, 10, 28, 10, nameof(SuffixFixture.TightenBoth))]
    [CpuBudget(30, 116, 30, 27, 30, 11, 30, 11, nameof(SuffixFixture.TightenScaled))]
    [CpuBudget(42, 140, 42, 32, 42, 15, 42, 15, nameof(SuffixFixture.TightenOdd))]
    [CpuBudget(32, 1812, 36, 372, 32, 13, 32, 13, nameof(SuffixFixture.WeightTwo))]
    [CpuBudget(30, 1744, 36, 371, 30, 12, 30, 12, nameof(SuffixFixture.WeightToZero))]
    [CpuBudget(34, 1076, 50, 249, 38, 16, 38, 16, nameof(SuffixFixture.WeightShort))]
    [CpuBudget(32, 1812, 46, 409, 32, 233, 32, 233, nameof(SuffixFixture.OddStride))]
    [CpuBudget(32, 1936, 36, 403, 32, 264, 32, 264, nameof(SuffixFixture.Nonlinear))]
    [CpuBudget(36, 2384, 40, 499, 36, 232, 36, 232, nameof(SuffixFixture.ReadStride))]
    [CpuBudget(54, 3746, 62, 806, 54, 367, 54, 367, nameof(SuffixFixture.ThresholdRead))]
    [CpuBudget(50, 2158, 64, 426, 50, 272, 50, 272, nameof(SuffixFixture.ExtraReturn))]
    [CpuBudget(60, 3872, 68, 838, 60, 335, 60, 335, nameof(SuffixFixture.ReadAfter))]
    [CpuBudget(50, 2154, 58, 422, 50, 271, 50, 271, nameof(SuffixFixture.OnSkip))]
    [CpuBudget(40, 2208, 50, 474, 40, 299, 40, 299, nameof(SuffixFixture.StepHasInput))]
    public void CompiledInactiveSuffixes(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(SuffixFixture).Assembly.Location,
            EntryPoint = typeof(SuffixFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 15, 16, 17, 255, 256, 65535, 65536, 65544, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 5, 15, 32 })
            Check(x, n);
        bool direct = name is nameof(SuffixFixture.ResidueFour) or nameof(SuffixFixture.ResidueOdd) or
            nameof(SuffixFixture.ResidueZero) or nameof(SuffixFixture.SignedCeiling) or
            nameof(SuffixFixture.SignedStride) or nameof(SuffixFixture.TightenBoth) or
            nameof(SuffixFixture.TightenOdd) or nameof(SuffixFixture.TightenScaled) or
            nameof(SuffixFixture.UnsignedBarrier) ||
            (name is nameof(SuffixFixture.WeightShort) or nameof(SuffixFixture.WeightToZero) or
            nameof(SuffixFixture.WeightTwo)) &&
            model is M68kCpuModel.M68040 or M68kCpuModel.M68060;
        if (direct)
        {
            foreach (uint x in new uint[] { 0, 3, 5, 6, 8, 9, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
            foreach (uint n in new uint[] { 0x10000, 0x10001, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
                Check(x, n);
        }
        bool usesStack = name is nameof(SuffixFixture.ExtraReturn) or nameof(SuffixFixture.OnSkip) or
            nameof(SuffixFixture.ReadAfter) or nameof(SuffixFixture.ThresholdRead);
        Assert.Equal(usesStack ? 0x17FFCu : 0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        static uint Triangle(uint value) => (uint)((ulong)value * unchecked(value - 1u) / 2);

        static uint Vary(uint value, uint count)
        {
            uint total = 0;
            for (uint j = 0; j < count && value > 3; j++)
            {
                value = unchecked(value - (j + 2));
                total++;
            }
            return total;
        }

        static uint Skipped(uint value, uint count)
        {
            uint total = 0;
            while (count-- != 0)
            {
                if (value <= 1) value += 2;
                else { total++; value--; }
            }
            return total;
        }

        static uint Mask(uint value, uint count)
        {
            if (value < 3) return 0;
            uint total = 0;
            for (uint j = 0; j < Math.Min(count, value - 2); j++) total += j ^ 7;
            return total;
        }

        void Check(uint x, uint n)
        {
            uint expected = name switch
            {
                nameof(SuffixFixture.ResidueZero) => (x & 1) != 0 ? n : Math.Min(n, x / 2),
                nameof(SuffixFixture.ResidueFour) => 4 * ((x & 7) >= 4 ? n : Math.Min(n, x / 8)),
                nameof(SuffixFixture.ResidueOdd) => 8 * ((x & 7) > 5 ? n : Math.Min(n, x / 8)),
                nameof(SuffixFixture.UnsignedBarrier) => 4 * Math.Min(n, unchecked(x - 7)),
                nameof(SuffixFixture.SignedStride) => (int)x < 8 ? 0u : Math.Min(n, (x - 4) / 4) * 2,
                nameof(SuffixFixture.SignedCeiling) => (int)x <= 1 ? 0u : Math.Min(n, x / 2) * 4,
                nameof(SuffixFixture.TightenBoth) => Math.Min(x, n - n / 2) ^ (x - Math.Min(x, n - n / 2)),
                nameof(SuffixFixture.TightenScaled) => Math.Min(n - n / 2, x / 4) * 8,
                nameof(SuffixFixture.TightenOdd) => x <= 5 ? 0u : Math.Min(n - n / 2, (x - 4) / 2) * 4,
                nameof(SuffixFixture.WeightTwo) => Triangle(Math.Min(n, x / 2)),
                nameof(SuffixFixture.WeightToZero) => Triangle(Math.Min(x, n)),
                nameof(SuffixFixture.WeightShort) => Triangle(Math.Min(x, n - n / 2)),
                nameof(SuffixFixture.OddStride) => 4 * Math.Min(n, x / 7),
                nameof(SuffixFixture.Nonlinear) => Vary(x, n),
                nameof(SuffixFixture.ReadStride) => x <= 3 ? 0u : Math.Min(n, (x - 2) / 2),
                nameof(SuffixFixture.ThresholdRead) => x <= 1 ? 0u : Math.Min(n, x - 1),
                nameof(SuffixFixture.ExtraReturn) => (x <= 2 ? 0u : Math.Min(n, x - 2)) ^ n,
                nameof(SuffixFixture.ReadAfter) => n + (x <= 3 ? 0u : Math.Min(n, x - 3)),
                nameof(SuffixFixture.OnSkip) => Skipped(x, n),
                nameof(SuffixFixture.StepHasInput) => Mask(x, n),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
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
            int reads = name switch
            {
                nameof(SuffixFixture.ReadStride) => (int)expected,
                nameof(SuffixFixture.ThresholdRead) => (int)n,
                nameof(SuffixFixture.ReadAfter) => (int)(2 * n - expected),
                _ => 0
            };
            Assert.Equal(reads + 2, bus.Accesses.Count);
            Assert.Equal((0x3040u, 4, false), bus.Accesses[0]);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[1]);
            for (int i = 2; i < bus.Accesses.Count; i++)
                Assert.Equal((0x3048u, 4, false), bus.Accesses[i]);
        }
    }
}

public static class SuffixFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    private static uint Read() => APTR.ReadUInt32((APTR)0x3048, 0);

    public static uint ResidueZero()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) { total++; x -= 2; }
        return total;
    }

    public static uint ResidueFour()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x >= 4) { total += 4; x -= 8; }
        return total;
    }

    public static uint ResidueOdd()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 5) { total += 8; x -= 8; }
        return total;
    }

    public static uint UnsignedBarrier()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 7) { total += 4; x--; }
        return total;
    }

    public static uint SignedStride()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if ((int)x >= 8) { total += 2; x -= 4; }
        return total;
    }

    public static uint SignedCeiling()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if ((int)x > 1) { total += 4; x -= 2; }
        return total;
    }

    public static uint TightenBoth()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) { total++; x--; n--; }
        return total ^ x;
    }

    public static uint TightenScaled()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total += 8; x -= 4; n--; }
        return total;
    }

    public static uint TightenOdd()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 5) { total += 4; x -= 2; n--; }
        return total;
    }

    public static uint WeightTwo()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x >= 2) { total += i; x -= 2; }
        return total;
    }

    public static uint WeightToZero()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) { total += i; x--; }
        return total;
    }

    public static uint WeightShort()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 0) { total += i; x--; n--; }
        return total;
    }

    public static uint OddStride()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 6) { total += 4; x -= 7; }
        return total;
    }

    public static uint Nonlinear()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total++; x -= i + 2; }
        return total;
    }

    public static uint ReadStride()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total += Read(); x -= 2; }
        return total;
    }

    public static uint ThresholdRead()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > Read()) { total++; x--; }
        return total;
    }

    public static uint ExtraReturn()
    {
        uint x = X(), n = N(), total = 0;
        uint i;
        for (i = 0; i < n; i++)
            if (x > 2) { total++; x--; }
        return total ^ i;
    }

    public static uint ReadAfter()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 3) { total += 2; x--; } else total += Read();
        return total;
    }

    public static uint OnSkip()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 1) { total++; x--; } else x += 2;
        return total;
    }

    public static uint StepHasInput()
    {
        uint x = X(), n = N(), total = 0;
        for (uint i = 0; i < n; i++)
            if (x > 2) { total += i ^ 7; x--; }
        return total;
    }
}
