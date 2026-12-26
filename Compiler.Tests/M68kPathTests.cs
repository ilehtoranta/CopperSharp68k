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

public sealed class M68kPathTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(42, 168, 40, 36, 42, 14, 42, 14, nameof(PathFixture.Thread))]
    [CpuBudget(60, 304, 60, 63, 60, 28, 60, 28, nameof(PathFixture.Guard))]
    [CpuBudget(32, 220, 32, 48, 32, 17, 32, 17, nameof(PathFixture.Uniform))]
    [CpuBudget(52, 262, 52, 61, 52, 25, 52, 25, nameof(PathFixture.Mixed))]
    [CpuBudget(32, 220, 32, 48, 32, 17, 32, 17, nameof(PathFixture.Masked))]
    [CpuBudget(58, 320, 58, 74, 58, 30, 58, 30, nameof(PathFixture.Dynamic))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(PathFixture).Assembly.Location,
            EntryPoint = typeof(PathFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name == nameof(PathFixture.Guard) ? 8 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        long early = 0;
        foreach (uint x in new uint[] { 0, 1, 2, 6, 7, 8, 31, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 3, 17 })
        {
            uint expected = name switch
            {
                nameof(PathFixture.Thread) => x < 8 ? x + 1 : (x ^ y) + 3,
                nameof(PathFixture.Guard) => x == 0 ? 0 : (x + y) ^ (x - y) ^ (x | y) ^ (x & y),
                nameof(PathFixture.Uniform) or nameof(PathFixture.Masked) => (x + 9) ^ (y + 9),
                nameof(PathFixture.Dynamic) => (x + 9) ^ (x == 0 ? y - 9 : y + 9),
                _ => (x + 9) ^ (y - 9)
            };
            Check((int)x, (int)y, expected);
        }
        output.WriteLine($"EARLY {target} {name} {early}");
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
        if (name == nameof(PathFixture.Guard))
            Assert.InRange(early, 1, target switch
            {
                M68kCpuTarget.M68000 => 82,
                M68kCpuTarget.M68020 => 19,
                _ => 7
            });

        void Check(int i, int n, uint expected)
        {
            bus.WriteLong(0x2004, (uint)n);
            bus.WriteLong(0x2008, (uint)i);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int k = 0; k < 2500 + 80 * n && cpu.State.ProgramCounter != 0x1000; k++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            if (name == nameof(PathFixture.Guard))
                for (int r = 2; r < 8; r++) Assert.Equal(0xCAFE0000u + (uint)r, cpu.State.D[r]);
            if (i == 0) early = Math.Max(early, (long)cpu.State.Cycles);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class PathFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    public static uint Thread()
    {
        uint x = X(), y = Y();
        if (x < 8) return x + 1;
        uint a = x ^ y;
        if (x == 0) return a - 7;
        return a + 3;
    }

    public static uint Guard() => Compute();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Compute()
    {
        if (X() == 0) return 0;
        uint x = X(), y = Y();
        return (x + y) ^ (x - y) ^ (x | y) ^ (x & y);
    }

    public static uint Uniform() => Adjust(X(), 1) ^ Adjust(Y(), 1);
    public static uint Mixed() => Adjust(X(), 1) ^ Adjust(Y(), 0);
    public static uint Dynamic() => Adjust(X(), 1) ^ Adjust(Y(), (int)X());
    public static uint Masked() => Select(X(), 6) ^ Select(Y(), 6);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Select(uint x, int mode) => (mode & 3) >= 2 ? x + 9 : x - 9;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Adjust(uint x, int mode) => mode == 0 ? x - 9 : x + 9;
}
