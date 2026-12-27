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
    [CpuBudget(22, 92, 22, 18, 22, 10, 22, 10, nameof(InvariantSumFixture.Factored))]
    [CpuBudget(14, 68, 14, 14, 14, 6, 14, 6, nameof(InvariantSumFixture.Difference))]
    [CpuBudget(14, 62, 14, 15, 14, 6, 14, 6, nameof(InvariantSumFixture.OtherSide))]
    [CpuBudget(16, 64, 16, 12, 16, 7, 16, 7, nameof(InvariantSumFixture.SumOr))]
    [CpuBudget(10, 50, 10, 13, 10, 4, 10, 4, nameof(InvariantSumFixture.Masked))]
    [CpuBudget(12, 58, 12, 13, 12, 5, 12, 5, nameof(InvariantSumFixture.Invert))]
    [CpuBudget(14, 66, 14, 14, 14, 6, 14, 6, nameof(InvariantSumFixture.Bias))]
    [CpuBudget(10, 56, 10, 12, 10, 4, 10, 4, nameof(InvariantSumFixture.Double))]
    [CpuBudget(18, 88, 18, 22, 12, 4, 12, 4, nameof(InvariantSumFixture.Input84))]
    [CpuBudget(18, 86, 18, 19, 12, 4, 12, 4, nameof(InvariantSumFixture.Input27))]
    [CpuBudget(16, 74, 16, 15, 12, 4, 12, 4, nameof(InvariantSumFixture.Input25))]
    [CpuBudget(18, 80, 18, 19, 12, 4, 12, 4, nameof(InvariantSumFixture.Input22))]
    [CpuBudget(16, 76, 16, 18, 12, 4, 12, 4, nameof(InvariantSumFixture.Input21))]
    [CpuBudget(16, 74, 16, 15, 12, 4, 12, 4, nameof(InvariantSumFixture.Input19))]
    [CpuBudget(16, 72, 16, 15, 12, 4, 12, 4, nameof(InvariantSumFixture.Input13))]
    [CpuBudget(16, 72, 16, 15, 12, 4, 12, 4, nameof(InvariantSumFixture.Input11))]
    [CpuBudget(18, 90, 18, 19, 18, 7, 18, 7, nameof(InvariantSumFixture.Pure2))]
    [CpuBudget(22, 102, 22, 21, 22, 9, 22, 9, nameof(InvariantSumFixture.Pure3))]
    [CpuBudget(22, 108, 22, 24, 22, 9, 22, 9, nameof(InvariantSumFixture.Pure7))]
    [CpuBudget(18, 96, 18, 22, 18, 7, 18, 7, nameof(InvariantSumFixture.Pure8))]
    [CpuBudget(22, 108, 22, 24, 22, 9, 22, 9, nameof(InvariantSumFixture.Pure9))]
    [CpuBudget(18, 98, 18, 22, 18, 7, 18, 7, nameof(InvariantSumFixture.Pure16))]
    [CpuBudget(26, 120, 26, 26, 26, 11, 26, 11, nameof(InvariantSumFixture.Pure24))]
    [CpuBudget(22, 112, 22, 24, 22, 9, 22, 9, nameof(InvariantSumFixture.Pure31))]
    [CpuBudget(18, 104, 18, 22, 18, 7, 18, 7, nameof(InvariantSumFixture.Pure128))]
    [CpuBudget(22, 118, 22, 24, 22, 9, 22, 9, nameof(InvariantSumFixture.Pure255))]
    [CpuBudget(18, 106, 18, 22, 18, 7, 18, 7, nameof(InvariantSumFixture.Pure256))]
    [CpuBudget(26, 122, 26, 26, 26, 11, 26, 11, nameof(InvariantSumFixture.Pure11))]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, nameof(InvariantSumFixture.Input2))]
    [CpuBudget(12, 56, 12, 13, 12, 4, 12, 4, nameof(InvariantSumFixture.Input5))]
    [CpuBudget(12, 58, 12, 13, 12, 4, 12, 4, nameof(InvariantSumFixture.Input7))]
    [CpuBudget(12, 58, 12, 13, 12, 4, 12, 4, nameof(InvariantSumFixture.Input9))]
    [CpuBudget(8, 48, 8, 11, 8, 3, 8, 3, nameof(InvariantSumFixture.Input16))]
    [CpuBudget(14, 70, 14, 17, 12, 4, 12, 4, nameof(InvariantSumFixture.Input28))]
    [CpuBudget(12, 64, 12, 13, 12, 4, 12, 4, nameof(InvariantSumFixture.Input63))]
    [CpuBudget(8, 56, 8, 11, 8, 3, 8, 3, nameof(InvariantSumFixture.Input256))]
    [CpuBudget(16, 78, 16, 16, 16, 6, 16, 6, nameof(InvariantSumFixture.Seed))]
    [CpuBudget(10, 54, 10, 12, 10, 4, 10, 4, nameof(InvariantSumFixture.FromTwo))]
    [CpuBudget(12, 60, 12, 13, 12, 5, 12, 5, nameof(InvariantSumFixture.Sub))]
    [CpuBudget(16, 78, 16, 16, 16, 6, 16, 6, nameof(InvariantSumFixture.SubSeed))]
    [CpuBudget(24, 112, 24, 25, 24, 10, 24, 10, nameof(InvariantSumFixture.SubPure))]
    [CpuBudget(28, 130, 28, 25, 28, 11, 28, 11, nameof(InvariantSumFixture.PureSeed))]
    [CpuBudget(14, 68, 14, 14, 14, 6, 14, 6, nameof(InvariantSumFixture.FixedValue))]
    [CpuBudget(22, 644, 22, 161, 22, 49, 22, 49, nameof(InvariantSumFixture.Reload))]
    [CpuBudget(36, 826, 36, 169, 38, 85, 38, 85, nameof(InvariantSumFixture.MixedIndex))]
    [CpuBudget(12, 58, 12, 13, 14, 4, 14, 4, nameof(InvariantSumFixture.PlainIndex))]
    [CpuBudget(32, 720, 32, 171, 32, 69, 32, 69, nameof(InvariantSumFixture.Side))]
    [CpuBudget(12, 60, 12, 13, 12, 5, 12, 5, nameof(InvariantSumFixture.SignedFixed))]
    public void CompiledInvariantSums(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(InvariantSumFixture).Assembly.Location,
            EntryPoint = typeof(InvariantSumFixture).FullName + "::" + name, IncludedExportNames = [],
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
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 7, uint.MaxValue })
            Check(x, n);
        bool called = name.StartsWith("Pure", StringComparison.Ordinal) || name is
            nameof(InvariantSumFixture.SubPure) or nameof(InvariantSumFixture.MixedIndex) or
            nameof(InvariantSumFixture.Reload) or nameof(InvariantSumFixture.Side);
        Assert.Equal(called ? 0x17FFCu : 0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        static uint Reference(uint x, bool mix)
        {
            uint sum = 0;
            for (uint i = 0; i < 8; i++) sum += mix ? ((x + i) ^ 37) + 3 : x + i;
            return sum;
        }

        void Check(uint x, uint n)
        {
            uint expected = name switch
            {
                nameof(InvariantSumFixture.Pure2) => 2u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure3) => 3u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure7) => 7u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure8) => 8u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure9) => 9u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure16) => 16u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure24) => 24u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure31) => 31u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure128) => 128u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure255) => 255u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure256) => 256u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Pure11) => 11u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.Input2) => 2u * x,
                nameof(InvariantSumFixture.Input5) => 5u * x,
                nameof(InvariantSumFixture.Input7) => 7u * x,
                nameof(InvariantSumFixture.Input9) => 9u * x,
                nameof(InvariantSumFixture.Input16) => 16u * x,
                nameof(InvariantSumFixture.Input28) => 28u * x,
                nameof(InvariantSumFixture.Input63) => 63u * x,
                nameof(InvariantSumFixture.Input256) => 256u * x,
                nameof(InvariantSumFixture.Seed) => n + 7u * x,
                nameof(InvariantSumFixture.FromTwo) => 3u + 8u * x,
                nameof(InvariantSumFixture.Sub) => 0u - 16u * x,
                nameof(InvariantSumFixture.SubSeed) => n - 9u * x,
                nameof(InvariantSumFixture.SubPure) => 0u - 8u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.PureSeed) => n + 6u * ((x ^ 37) + 3),
                nameof(InvariantSumFixture.FixedValue) => 15u * (x + 5),
                nameof(InvariantSumFixture.Reload) => 9u,
                nameof(InvariantSumFixture.MixedIndex) => Reference(x, true),
                nameof(InvariantSumFixture.PlainIndex) => Reference(x, false),
                nameof(InvariantSumFixture.Side) => 8u * (x + 1),
                nameof(InvariantSumFixture.SignedFixed) => 15u * x,
                nameof(InvariantSumFixture.Input11) => 11u * x,
                nameof(InvariantSumFixture.Input13) => 13u * x,
                nameof(InvariantSumFixture.Input19) => 19u * x,
                nameof(InvariantSumFixture.Input21) => 21u * x,
                nameof(InvariantSumFixture.Input22) => 22u * x,
                nameof(InvariantSumFixture.Input25) => 25u * x,
                nameof(InvariantSumFixture.Input27) => 27u * x,
                nameof(InvariantSumFixture.Input84) => 84u * x,
                nameof(InvariantSumFixture.Double) => 16u * (x + x),
                nameof(InvariantSumFixture.Bias) => 9u * (x - 3),
                nameof(InvariantSumFixture.Invert) => 8u * (x ^ 37),
                nameof(InvariantSumFixture.Masked) => 4u * (x & 63),
                nameof(InvariantSumFixture.SumOr) => 3u * (x | 127),
                nameof(InvariantSumFixture.OtherSide) => 5u * (3 - x),
                nameof(InvariantSumFixture.Difference) => 0u - 15u * (x + 5),
                nameof(InvariantSumFixture.Factored) => 11u * ((x ^ 37) + 3),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x3044, n);
            bus.Inner.WriteLong(0x3048, 1);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int k = 0; k < 6000 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            int reads = 0;
            if (name != nameof(InvariantSumFixture.Reload))
                Assert.Equal((0x3040u, 4, false), bus.Accesses[reads++]);
            if (name is nameof(InvariantSumFixture.Seed) or nameof(InvariantSumFixture.SubSeed) or
                nameof(InvariantSumFixture.PureSeed))
                Assert.Equal((0x3044u, 4, false), bus.Accesses[reads++]);
            int extra = name == nameof(InvariantSumFixture.Side) ? 8 :
                name == nameof(InvariantSumFixture.Reload) ? 9 : 0;
            Assert.Equal(reads + extra, bus.Accesses.Count);
            for (int i = reads; i < bus.Accesses.Count; i++)
                Assert.Equal((0x3048u, 4, false), bus.Accesses[i]);
        }
    }
}

public static class InvariantSumFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    private static uint Load() => APTR.ReadUInt32((APTR)0x3048, 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Mix(uint x) => (x ^ 37) + 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadAgain(uint x) => x + Load();

    public static uint Pure2()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 2; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure3()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 3; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure7()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 7; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure8()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure9()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 9; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure16()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 16; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure24()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 24; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure31()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 31; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure128()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 128; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure255()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 255; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure256()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 256; i++) sum += Mix(x);
        return sum;
    }

    public static uint Pure11()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 11; i++) sum += Mix(x);
        return sum;
    }

    public static uint Input2()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 2; i++) sum += x;
        return sum;
    }

    public static uint Input5()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 5; i++) sum += x;
        return sum;
    }

    public static uint Input7()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 7; i++) sum += x;
        return sum;
    }

    public static uint Input9()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 9; i++) sum += x;
        return sum;
    }

    public static uint Input16()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 16; i++) sum += x;
        return sum;
    }

    public static uint Input28()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 28; i++) sum += x;
        return sum;
    }

    public static uint Input63()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 63; i++) sum += x;
        return sum;
    }

    public static uint Input256()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 256; i++) sum += x;
        return sum;
    }

    public static uint Seed()
    {
        uint x = X(), sum = N();
        for (uint i = 0; i < 7; i++) sum += x;
        return sum;
    }

    public static uint FromTwo()
    {
        uint x = X(), sum = 3;
        for (uint i = 2; i < 10; i++) sum += x;
        return sum;
    }

    public static uint Sub()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 16; i++) sum -= x;
        return sum;
    }

    public static uint SubSeed()
    {
        uint x = X(), sum = N();
        for (uint i = 0; i < 9; i++) sum -= x;
        return sum;
    }

    public static uint SubPure()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum -= Mix(x);
        return sum;
    }

    public static uint PureSeed()
    {
        uint x = X(), sum = N();
        for (uint i = 0; i < 6; i++) sum += Mix(x);
        return sum;
    }

    public static uint FixedValue()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 15; i++) sum += x + 5;
        return sum;
    }

    public static uint Reload()
    {
        uint sum = 0;
        for (uint i = 0; i < 9; i++) sum += Load();
        return sum;
    }

    public static uint MixedIndex()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += Mix(x + i);
        return sum;
    }

    public static uint PlainIndex()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += x + i;
        return sum;
    }

    public static uint Side()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += ReadAgain(x);
        return sum;
    }

    public static uint SignedFixed()
    {
        uint x = X(), sum = 0;
        for (int i = 0; i < 15; i++) sum += x;
        return sum;
    }

    public static uint Input11()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 11; i++) sum += x;
        return sum;
    }

    public static uint Input13()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 13; i++) sum += x;
        return sum;
    }

    public static uint Input19()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 19; i++) sum += x;
        return sum;
    }

    public static uint Input21()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 21; i++) sum += x;
        return sum;
    }

    public static uint Input22()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 22; i++) sum += x;
        return sum;
    }

    public static uint Input25()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 25; i++) sum += x;
        return sum;
    }

    public static uint Input27()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 27; i++) sum += x;
        return sum;
    }

    public static uint Input84()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 84; i++) sum += x;
        return sum;
    }

    public static uint Double()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 16; i++) sum += x + x;
        return sum;
    }

    public static uint Bias()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 9; i++) sum += x - 3;
        return sum;
    }

    public static uint Invert()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += x ^ 37;
        return sum;
    }

    public static uint Masked()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 4; i++) sum += x & 63;
        return sum;
    }

    public static uint SumOr()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 3; i++) sum += x | 127;
        return sum;
    }

    public static uint OtherSide()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 5; i++) sum += 3 - x;
        return sum;
    }

    public static uint Difference()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 15; i++) sum -= x + 5;
        return sum;
    }

    public static uint Factored()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 11; i++) sum += (x ^ 37) + 3;
        return sum;
    }
}
