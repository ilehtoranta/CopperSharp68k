/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFactorTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(50, 1586, 62, 363, 50, 209, 50, 209, nameof(FactorFixture.Guard))]
    [CpuBudget(66, 2318, 78, 527, 66, 308, 66, 310, nameof(FactorFixture.Changing))]
    [CpuBudget(30, 146, 30, 33, 30, 12, 30, 12, nameof(FactorFixture.Reverse))]
    [CpuBudget(50, 342, 34, 54, 34, 14, 34, 14, nameof(FactorFixture.Products))]
    [CpuBudget(26, 150, 26, 33, 26, 11, 26, 11, nameof(FactorFixture.Scale))]
    [CpuBudget(32, 152, 32, 33, 32, 12, 32, 12, nameof(FactorFixture.Masks))]
    [CpuBudget(200, 2000, 200, 2000, 200, 2000, 200, 2000, nameof(FactorFixture.Mixed))]
    [CpuBudget(100, 1000, 100, 1000, 100, 1000, 100, 1000, nameof(FactorFixture.Unequal))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(FactorFixture).Assembly.Location,
            EntryPoint = typeof(FactorFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name == nameof(FactorFixture.Mixed) ? 4 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 2, 4, 5, 6, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(FactorFixture.Guard) => x < 5 ? 7 : y * (y + 1) / 2,
                nameof(FactorFixture.Changing) => x < 5 ? 7 : Math.Min(y, x - 2),
                nameof(FactorFixture.Reverse) => x - y,
                nameof(FactorFixture.Products) => x * y + x * (y ^ 17),
                nameof(FactorFixture.Scale) => (x << 5) - (y << 5),
                nameof(FactorFixture.Masks) => (x & 0x12345678) ^ (y & 0x12345678),
                nameof(FactorFixture.Mixed) => (x - y) ^ (y - x),
                nameof(FactorFixture.Unequal) => (x << 5) - (y << 4),
                _ => throw new InvalidOperationException()
            };
            Check((int)x, (int)y, expected);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
        void Check(int i, int n, uint expected)
        {
            bus.WriteLong(0x2004, (uint)n);
            bus.WriteLong(0x2008, (uint)i);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int k = 0; k < 5000 && cpu.State.ProgramCounter != 0x1000; k++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class FactorFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    public static uint Guard()
    {
        uint x = X(), n = Y(), sum = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) sum += i + 1;
        return sum;
    }

    public static uint Changing()
    {
        uint x = X(), n = Y(), sum = 0;
        if (x < 5) return 7;
        for (uint i = 0; i < n; i++)
            if (x > 2) { sum++; x--; }
        return sum;
    }

    public static uint Reverse() => Wrapper(X(), Y());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Wrapper(uint x, uint y) => Difference(y, x);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Difference(uint x, uint y) => y - x;

    public static uint Mixed()
    {
        uint x = X(), y = Y();
        return Wrapper(x, y) ^ Difference(x, y);
    }

    public static uint Unequal() => (X() << 5) - (Y() << 4);

    public static uint Products()
    {
        uint x = X(), y = Y();
        return x * y + x * (y ^ 17);
    }

    public static uint Scale() => (X() << 5) - (Y() << 5);

    public static uint Masks() => (X() & 0x12345678) ^ (Y() & 0x12345678);
}
