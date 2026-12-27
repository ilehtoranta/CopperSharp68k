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
    [CpuBudget(20, 1134, 20, 202, 16, 6, 16, 6, nameof(IndexTermFixture.Twice))]
    [CpuBudget(20, 1134, 20, 202, 18, 7, 18, 7, nameof(IndexTermFixture.Fourfold))]
    [CpuBudget(20, 1134, 20, 202, 18, 7, 18, 7, nameof(IndexTermFixture.Eightfold))]
    [CpuBudget(22, 1138, 22, 203, 18, 7, 18, 7, nameof(IndexTermFixture.Beyond))]
    [CpuBudget(22, 1142, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.Thrice))]
    [CpuBudget(20, 1134, 20, 202, 18, 7, 18, 7, nameof(IndexTermFixture.SubtractTwice))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.XorTwice))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.OrTwice))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.XorFour))]
    [CpuBudget(24, 1150, 24, 205, 24, 9, 24, 9, nameof(IndexTermFixture.ScaledInput))]
    [CpuBudget(24, 1150, 24, 205, 26, 10, 26, 10, nameof(IndexTermFixture.Combines))]
    [CpuBudget(16, 874, 16, 169, 16, 100, 16, 100, nameof(IndexTermFixture.PlusTwo))]
    [CpuBudget(20, 1134, 20, 202, 20, 102, 20, 102, nameof(IndexTermFixture.PlusEight))]
    [CpuBudget(16, 874, 16, 169, 16, 100, 16, 100, nameof(IndexTermFixture.PlusOne))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.MinusTwo))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.MinusEight))]
    [CpuBudget(20, 1134, 20, 202, 18, 101, 18, 101, nameof(IndexTermFixture.Outside))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.XorPlus))]
    [CpuBudget(20, 1134, 20, 202, 20, 133, 20, 133, nameof(IndexTermFixture.OrMinus))]
    [CpuBudget(24, 1150, 24, 205, 24, 134, 24, 134, nameof(IndexTermFixture.AndMinus))]
    [CpuBudget(20, 1134, 20, 202, 20, 102, 20, 102, nameof(IndexTermFixture.SubtractMinus))]
    [CpuBudget(24, 1150, 24, 205, 24, 134, 24, 134, nameof(IndexTermFixture.UsingInput))]
    [CpuBudget(20, 1134, 20, 202, 16, 6, 16, 6, nameof(IndexTermFixture.ShiftTwice))]
    [CpuBudget(20, 1134, 20, 202, 18, 7, 18, 7, nameof(IndexTermFixture.ShiftThrice))]
    [CpuBudget(20, 1134, 20, 202, 16, 6, 16, 6, nameof(IndexTermFixture.ProductAndBias))]
    [CpuBudget(20, 1134, 20, 202, 16, 6, 16, 6, nameof(IndexTermFixture.Both))]
    [CpuBudget(20, 1134, 20, 202, 16, 6, 16, 6, nameof(IndexTermFixture.Even))]
    [CpuBudget(24, 1710, 24, 330, 24, 165, 24, 165, nameof(IndexTermFixture.ReadTwice))]
    [CpuBudget(18, 882, 18, 170, 18, 101, 18, 101, nameof(IndexTermFixture.PlusThree))]
    [CpuBudget(20, 1134, 20, 171, 20, 102, 20, 102, nameof(IndexTermFixture.PlusFour))]
    [CpuBudget(18, 886, 20, 171, 18, 101, 18, 101, nameof(IndexTermFixture.PlusFive))]
    [CpuBudget(20, 1134, 20, 202, 20, 102, 20, 102, nameof(IndexTermFixture.PlusTen))]
    [CpuBudget(20, 1134, 20, 171, 20, 102, 20, 102, nameof(IndexTermFixture.SubtractThree))]
    [CpuBudget(18, 880, 18, 170, 18, 101, 18, 101, nameof(IndexTermFixture.SubtractTwo))]
    [CpuBudget(20, 1134, 20, 171, 20, 102, 20, 102, nameof(IndexTermFixture.SubtractNegativeTwo))]
    [CpuBudget(20, 1134, 20, 171, 20, 102, 20, 102, nameof(IndexTermFixture.MinusOne))]
    public void CompiledIndexTerms(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(IndexTermFixture).Assembly.Location,
            EntryPoint = typeof(IndexTermFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus { AdvanceSample = true };
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        bool seeded = name is nameof(IndexTermFixture.ScaledInput) or
            nameof(IndexTermFixture.Combines) or
            nameof(IndexTermFixture.AndMinus) or
            nameof(IndexTermFixture.UsingInput);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 5, 15, 32 })
            Check(x, n);
        if (model is M68kCpuModel.M68040 or M68kCpuModel.M68060 &&
            name is nameof(IndexTermFixture.Twice) or
                nameof(IndexTermFixture.ShiftTwice) or
                nameof(IndexTermFixture.Even) or
                nameof(IndexTermFixture.SubtractTwice) or
                nameof(IndexTermFixture.Fourfold) or
                nameof(IndexTermFixture.Eightfold) or
                nameof(IndexTermFixture.ShiftThrice) or
                nameof(IndexTermFixture.Beyond) or
                nameof(IndexTermFixture.ProductAndBias) or
                nameof(IndexTermFixture.Both) or
                nameof(IndexTermFixture.ScaledInput) or
                nameof(IndexTermFixture.Combines))
        {
            foreach (uint x in new uint[] { 0, 7, 0x80000000, uint.MaxValue })
            foreach (uint n in new uint[] { 65535, 65536, 65537, 0x7FFFFFFF, 0x80000000, 0x80000001, uint.MaxValue })
            {
                uint triangle = (uint)((ulong)n * (n - 1) / 2);
                uint expected = unchecked(name switch
                {
                    nameof(IndexTermFixture.Twice) => 2 * triangle,
                    nameof(IndexTermFixture.ShiftTwice) => 2 * triangle,
                    nameof(IndexTermFixture.Even) => 2 * triangle,
                    nameof(IndexTermFixture.SubtractTwice) => 0u - 2 * triangle,
                    nameof(IndexTermFixture.Fourfold) => 4 * triangle,
                    nameof(IndexTermFixture.Eightfold) => 8 * triangle,
                    nameof(IndexTermFixture.ShiftThrice) => 8 * triangle,
                    nameof(IndexTermFixture.Beyond) => 16 * triangle,
                    nameof(IndexTermFixture.ProductAndBias) => 4 * triangle + 2 * n,
                    nameof(IndexTermFixture.Both) => 2 * triangle + 4 * n,
                    nameof(IndexTermFixture.ScaledInput) => x + 2 * triangle,
                    nameof(IndexTermFixture.Combines) => x + 4 * triangle,
                    _ => throw new ArgumentOutOfRangeException(nameof(name))
                });
                Run(x, n, expected);
            }
        }
        Assert.Equal(0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        void Check(uint x, uint n)
        {
            uint expected = seeded ? x : 0u;
            for (uint j = 0; j < n; j++)
            {
                uint term = name switch
                {
                    nameof(IndexTermFixture.Twice) => j * 2,
                    nameof(IndexTermFixture.Fourfold) => j * 4,
                    nameof(IndexTermFixture.Eightfold) => j * 8,
                    nameof(IndexTermFixture.Beyond) => j * 16,
                    nameof(IndexTermFixture.Thrice) => j * 3,
                    nameof(IndexTermFixture.SubtractTwice) => j * 2,
                    nameof(IndexTermFixture.XorTwice) => j * 2,
                    nameof(IndexTermFixture.OrTwice) => j * 2,
                    nameof(IndexTermFixture.XorFour) => j * 4,
                    nameof(IndexTermFixture.ScaledInput) => j * 2,
                    nameof(IndexTermFixture.Combines) => j * 4,
                    nameof(IndexTermFixture.PlusThree) => j + 3,
                    nameof(IndexTermFixture.PlusFour) => j + 4,
                    nameof(IndexTermFixture.PlusFive) => j + 5,
                    nameof(IndexTermFixture.PlusTen) => j + 10,
                    nameof(IndexTermFixture.SubtractThree) => j + 3,
                    nameof(IndexTermFixture.SubtractTwo) => j + 2,
                    nameof(IndexTermFixture.SubtractNegativeTwo) => j - 2,
                    nameof(IndexTermFixture.MinusOne) => j - 1,
                    nameof(IndexTermFixture.PlusTwo) => j + 2,
                    nameof(IndexTermFixture.PlusEight) => j + 8,
                    nameof(IndexTermFixture.PlusOne) => j + 1,
                    nameof(IndexTermFixture.MinusTwo) => j - 2,
                    nameof(IndexTermFixture.MinusEight) => j - 8,
                    nameof(IndexTermFixture.Outside) => j + 9,
                    nameof(IndexTermFixture.XorPlus) => j + 7,
                    nameof(IndexTermFixture.OrMinus) => j - 3,
                    nameof(IndexTermFixture.AndMinus) => j - 3,
                    nameof(IndexTermFixture.SubtractMinus) => j - 4,
                    nameof(IndexTermFixture.UsingInput) => j + 2,
                    nameof(IndexTermFixture.ShiftTwice) => j << 1,
                    nameof(IndexTermFixture.ShiftThrice) => j << 3,
                    nameof(IndexTermFixture.ProductAndBias) => (j << 2) + 2,
                    nameof(IndexTermFixture.Both) => (j + 2) << 1,
                    nameof(IndexTermFixture.Even) => j + j,
                    nameof(IndexTermFixture.ReadTwice) => (j << 1) + j + 1,
                    _ => throw new ArgumentOutOfRangeException(nameof(name))
                };
                expected = name switch
                {
                    nameof(IndexTermFixture.SubtractThree) or
                    nameof(IndexTermFixture.SubtractTwo) or
                    nameof(IndexTermFixture.SubtractNegativeTwo) or
                    nameof(IndexTermFixture.SubtractTwice) or
                    nameof(IndexTermFixture.SubtractMinus) => expected - term,
                    nameof(IndexTermFixture.XorTwice) or
                    nameof(IndexTermFixture.XorFour) or
                    nameof(IndexTermFixture.XorPlus) => expected ^ term,
                    nameof(IndexTermFixture.OrTwice) or
                    nameof(IndexTermFixture.OrMinus) => expected | term,
                    nameof(IndexTermFixture.AndMinus) => expected & term,
                    _ => expected + term
                };
            }
            Run(x, n, expected);
        }

        void Run(uint x, uint n, uint expected)
        {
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
            // The one-time bias calculation must also pay for itself on
            // empty and single-element inputs.
            if (n <= 1 && name is nameof(IndexTermFixture.PlusTwo) or
                nameof(IndexTermFixture.PlusEight) or
                nameof(IndexTermFixture.MinusTwo) or
                nameof(IndexTermFixture.MinusEight) or
                nameof(IndexTermFixture.Outside) or
                nameof(IndexTermFixture.SubtractMinus) or
                nameof(IndexTermFixture.PlusThree) or
                nameof(IndexTermFixture.PlusFour) or
                nameof(IndexTermFixture.PlusFive) or
                nameof(IndexTermFixture.PlusTen) or
                nameof(IndexTermFixture.SubtractThree) or
                nameof(IndexTermFixture.SubtractTwo) or
                nameof(IndexTermFixture.SubtractNegativeTwo) or
                nameof(IndexTermFixture.MinusOne))
            {
                int limit = model switch
                {
                    M68kCpuModel.M68000 => n == 0 ? 46 : 80,
                    M68kCpuModel.M68020 => n == 0 ? 11 : 16,
                    M68kCpuModel.M68040 => n == 0 ? 4 : 9,
                    M68kCpuModel.M68060 => n == 0 ? 4 : 9,
                    _ => throw new ArgumentOutOfRangeException(nameof(model))
                };
                Assert.InRange((long)cpu.State.Cycles, 1, limit);
            }
            int samples = name == nameof(IndexTermFixture.ReadTwice) ? (int)n : 0;
            Assert.Equal((seeded ? 2 : 1) + samples, bus.Accesses.Count);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[0]);
            if (seeded) Assert.Equal((0x3040u, 4, false), bus.Accesses[1]);
            for (int j = 1; j <= samples; j++) Assert.Equal((0x3048u, 4, false), bus.Accesses[j]);
        }
    }
}

public static class IndexTermFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint Twice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i * 2;
        return value;
    }

    public static uint Fourfold()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i * 4;
        return value;
    }

    public static uint Eightfold()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i * 8;
        return value;
    }

    public static uint Beyond()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i * 16;
        return value;
    }

    public static uint Thrice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i * 3;
        return value;
    }

    public static uint SubtractTwice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value -= i * 2;
        return value;
    }

    public static uint XorTwice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value ^= i * 2;
        return value;
    }

    public static uint OrTwice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value |= i * 2;
        return value;
    }

    public static uint XorFour()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value ^= i * 4;
        return value;
    }

    public static uint ScaledInput()
    {
        uint n = N(), value = X();
        for (uint i = 0; i < n; i++)
            value += i * 2;
        return value;
    }

    public static uint Combines()
    {
        uint n = N(), value = X();
        for (uint i = 0; i < n; i++)
            value += i * 4;
        return value;
    }

    public static uint PlusThree()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i + 3);
        return value;
    }

    public static uint PlusFour()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i + 4);
        return value;
    }

    public static uint PlusFive()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i + 5);
        return value;
    }

    public static uint PlusTen()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i + 10);
        return value;
    }

    public static uint SubtractThree()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value -= (i + 3);
        return value;
    }

    public static uint SubtractTwo()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value -= (i + 2);
        return value;
    }

    public static uint SubtractNegativeTwo()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value -= (i - 2);
        return value;
    }

    public static uint MinusOne()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i - 1);
        return value;
    }

    public static uint PlusTwo()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i + 2;
        return value;
    }

    public static uint PlusEight()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i + 8;
        return value;
    }

    public static uint PlusOne()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i + 1;
        return value;
    }

    public static uint MinusTwo()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i - 2;
        return value;
    }

    public static uint MinusEight()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i - 8;
        return value;
    }

    public static uint Outside()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i + 9;
        return value;
    }

    public static uint XorPlus()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value ^= i + 7;
        return value;
    }

    public static uint OrMinus()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value |= i - 3;
        return value;
    }

    public static uint AndMinus()
    {
        uint n = N(), value = X();
        for (uint i = 0; i < n; i++)
            value &= i - 3;
        return value;
    }

    public static uint SubtractMinus()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value -= i - 4;
        return value;
    }

    public static uint UsingInput()
    {
        uint n = N(), value = X();
        for (uint i = 0; i < n; i++)
            value += i + 2;
        return value;
    }

    public static uint ShiftTwice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i << 1;
        return value;
    }

    public static uint ShiftThrice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i << 3;
        return value;
    }

    public static uint ProductAndBias()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i << 2) + 2;
        return value;
    }

    public static uint Both()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i + 2) << 1;
        return value;
    }

    public static uint Even()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += i + i;
        return value;
    }

    public static uint ReadTwice()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++)
            value += (i << 1) + APTR.ReadUInt32((APTR)0x3048, 0);
        return value;
    }
}
