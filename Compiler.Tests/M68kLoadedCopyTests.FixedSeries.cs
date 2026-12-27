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
    [CpuBudget(12, 60, 12, 13, 14, 4, 14, 4, nameof(FixedSeriesFixture.All))]
    [CpuBudget(12, 60, 12, 13, 14, 4, 14, 4, nameof(FixedSeriesFixture.Split))]
    [CpuBudget(14, 70, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.Large))]
    [CpuBudget(16, 70, 16, 15, 18, 6, 18, 6, nameof(FixedSeriesFixture.Odd))]
    [CpuBudget(20, 82, 20, 17, 20, 7, 20, 7, nameof(FixedSeriesFixture.Even))]
    [CpuBudget(18, 78, 18, 16, 18, 6, 18, 6, nameof(FixedSeriesFixture.Over))]
    [CpuBudget(20, 84, 20, 17, 16, 6, 16, 6, nameof(FixedSeriesFixture.Prime))]
    [CpuBudget(14, 66, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.First))]
    [CpuBudget(14, 64, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.Signed))]
    [CpuBudget(14, 68, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.Offset))]
    [CpuBudget(14, 66, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.Diff))]
    [CpuBudget(16, 72, 16, 15, 16, 7, 16, 7, nameof(FixedSeriesFixture.NegDiff))]
    [CpuBudget(22, 682, 28, 170, 22, 85, 22, 85, nameof(FixedSeriesFixture.Reverse))]
    [CpuBudget(16, 72, 16, 15, 16, 7, 16, 7, nameof(FixedSeriesFixture.Negative))]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, nameof(FixedSeriesFixture.Step1))]
    [CpuBudget(10, 48, 10, 9, 10, 4, 10, 4, nameof(FixedSeriesFixture.Step2))]
    [CpuBudget(14, 72, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.End))]
    [CpuBudget(14, 66, 14, 14, 14, 4, 14, 4, nameof(FixedSeriesFixture.Seed))]
    [CpuBudget(26, 750, 30, 171, 26, 102, 26, 102, nameof(FixedSeriesFixture.XSeed))]
    [CpuBudget(30, 1024, 30, 191, 30, 136, 30, 136, nameof(FixedSeriesFixture.Extra))]
    [CpuBudget(24, 2220, 24, 427, 26, 229, 26, 229, nameof(FixedSeriesFixture.Reload))]
    [CpuBudget(32, 1674, 36, 354, 32, 217, 32, 217, nameof(FixedSeriesFixture.Guard))]
    [CpuBudget(22, 4042, 28, 1010, 18, 5, 18, 5, nameof(FixedSeriesFixture.Hard))]
    [CpuBudget(24, 60, 26, 16, 24, 7, 24, 7, nameof(FixedSeriesFixture.Under))]
    public void CompiledFixedSeries(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(FixedSeriesFixture).Assembly.Location,
            EntryPoint = typeof(FixedSeriesFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        (int first, int end) = name switch
        {
            nameof(FixedSeriesFixture.All) or
            nameof(FixedSeriesFixture.Split) or
            nameof(FixedSeriesFixture.NegDiff) or
            nameof(FixedSeriesFixture.Reverse) or
            nameof(FixedSeriesFixture.Negative) or
            nameof(FixedSeriesFixture.XSeed) or
            nameof(FixedSeriesFixture.Extra) => (0, 16),
            nameof(FixedSeriesFixture.Large) => (0, 128),
            nameof(FixedSeriesFixture.Odd) => (0, 7),
            nameof(FixedSeriesFixture.Even) => (0, 18),
            nameof(FixedSeriesFixture.Over) => (0, 33),
            nameof(FixedSeriesFixture.Prime) => (0, 11),
            nameof(FixedSeriesFixture.First) => (1, 33),
            nameof(FixedSeriesFixture.Signed) => (8, 24),
            nameof(FixedSeriesFixture.Offset) => (7, 71),
            nameof(FixedSeriesFixture.Diff) or
            nameof(FixedSeriesFixture.Seed) or
            nameof(FixedSeriesFixture.Reload) or
            nameof(FixedSeriesFixture.Guard) => (0, 32),
            nameof(FixedSeriesFixture.Step1) => (0, 1),
            nameof(FixedSeriesFixture.Step2) => (0, 2),
            nameof(FixedSeriesFixture.End) => (0, 256),
            nameof(FixedSeriesFixture.Hard) => (0, 100),
            nameof(FixedSeriesFixture.Under) => (8, 8),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        {
            uint expected = name switch
            {
                nameof(FixedSeriesFixture.XSeed) => x,
                nameof(FixedSeriesFixture.Seed) => 4u,
                _ => 0u
            };
            for (uint i = (uint)first; i < end; i++)
            {
                if (name == nameof(FixedSeriesFixture.Guard) && i >= 16) continue;
                uint term = name switch
                {
                    nameof(FixedSeriesFixture.Diff) or nameof(FixedSeriesFixture.NegDiff) => x - i,
                    nameof(FixedSeriesFixture.Reverse) or nameof(FixedSeriesFixture.Under) => i - x,
                    nameof(FixedSeriesFixture.Extra) => (x ^ 37) + i,
                    _ => x + i
                };
                expected = name is nameof(FixedSeriesFixture.Negative) or nameof(FixedSeriesFixture.NegDiff)
                    ? expected - term : expected + term;
            }
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int step = 0; step < 4500 && cpu.State.ProgramCounter != 0x1000; step++)
            {
                cpu.ExecuteInstruction();
                Assert.True(cpu.State.A[7] >= 0x18000);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            Assert.Equal(name == nameof(FixedSeriesFixture.Reload) ? 32 : 1, bus.Accesses.Count);
            Assert.All(bus.Accesses, access => Assert.Equal((0x3040u, 4, false), access));
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}

public static class FixedSeriesFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);

    public static uint All()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            value += x + i;
        return value;
    }

    public static uint Split()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            if (i < 32) value += x + i;
        return value;
    }

    public static uint Large()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 128; i++)
            value += x + i;
        return value;
    }

    public static uint Odd()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 7; i++)
            value += x + i;
        return value;
    }

    public static uint Even()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 18; i++)
            value += x + i;
        return value;
    }

    public static uint Over()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 33; i++)
            value += x + i;
        return value;
    }

    public static uint Prime()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 11; i++)
            value += x + i;
        return value;
    }

    public static uint First()
    {
        uint x = X(), value = 0;
        for (uint i = 1; i < 33; i++)
            value += x + i;
        return value;
    }

    public static uint Signed()
    {
        uint x = X(), value = 0;
        for (uint i = 8; i < 24; i++)
            value += x + i;
        return value;
    }

    public static uint Offset()
    {
        uint x = X(), value = 0;
        for (uint i = 7; i < 71; i++)
            value += i + x;
        return value;
    }

    public static uint Diff()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 32; i++)
            value += x - i;
        return value;
    }

    public static uint NegDiff()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            value -= x - i;
        return value;
    }

    public static uint Reverse()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            value += i - x;
        return value;
    }

    public static uint Negative()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            value -= x + i;
        return value;
    }

    public static uint Step1()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 1; i++)
            value += x + i;
        return value;
    }

    public static uint Step2()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 2; i++)
            value += x + i;
        return value;
    }

    public static uint End()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 256; i++)
            value += x + i;
        return value;
    }

    public static uint Seed()
    {
        uint x = X(), value = 4;
        for (uint i = 0; i < 32; i++)
            value += x + i;
        return value;
    }

    public static uint XSeed()
    {
        uint x = X(), value = x;
        for (uint i = 0; i < 16; i++)
            value += x + i;
        return value;
    }

    public static uint Extra()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 16; i++)
            value += (x ^ 37) + i;
        return value;
    }

    public static uint Reload()
    {
        uint value = 0;
        for (uint i = 0; i < 32; i++)
            value += APTR.ReadUInt32((APTR)0x3040, 0) + i;
        return value;
    }

    public static uint Guard()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 32; i++)
            if (i < 16) value += x + i;
        return value;
    }

    public static uint Hard()
    {
        uint x = X(), value = 0;
        for (uint i = 0; i < 100; i++)
            value += x + i;
        return value;
    }

    public static uint Under()
    {
        uint x = X(), value = 0;
        for (uint i = 8; i < 8; i++)
            value += i - x;
        return value;
    }
}
