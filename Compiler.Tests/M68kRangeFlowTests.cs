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

public sealed class M68kRangeFlowTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(22, 96, 22, 22, 22, 7, 22, 7, nameof(RangeFlowFixture.Argument))]
    [CpuBudget(20, 96, 20, 21, 20, 8, 20, 8, nameof(RangeFlowFixture.Result))]
    [CpuBudget(52, 248, 52, 56, 54, 24, 54, 24, nameof(RangeFlowFixture.Mixed))]
    [CpuBudget(22, 106, 22, 23, 22, 9, 22, 9, nameof(RangeFlowFixture.Clear))]
    [CpuBudget(24, 114, 24, 26, 24, 11, 24, 11, nameof(RangeFlowFixture.Partial))]
    [CpuBudget(34, 150, 34, 34, 34, 13, 34, 13, nameof(RangeFlowFixture.Correlated))]
    [CpuBudget(52, 230, 52, 67, 52, 21, 52, 21, nameof(RangeFlowFixture.Different))]
    [CpuBudget(34, 160, 34, 37, 34, 14, 34, 14, nameof(RangeFlowFixture.Converge))]
    [CpuBudget(26, 104, 24, 24, 22, 7, 22, 7, nameof(RangeFlowFixture.Signed))]
    [CpuBudget(40, 124, 38, 30, 38, 11, 38, 11, nameof(RangeFlowFixture.CrossZero))]
    [CpuBudget(60, 192, 60, 45, 60, 17, 60, 17, nameof(RangeFlowFixture.FullSplit))]
    [CpuBudget(60, 214, 56, 48, 56, 19, 56, 19, nameof(RangeFlowFixture.PartialSplit))]
    [CpuBudget(36, 1014, 44, 285, 36, 141, 36, 141, nameof(RangeFlowFixture.LoopPhi))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RangeFlowFixture).Assembly.Location,
            EntryPoint = typeof(RangeFlowFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 0xff, 256, 511, 512, 0xffff, 0x1234abcd, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(RangeFlowFixture.Argument) => (x & 255) + 3,
                nameof(RangeFlowFixture.Result) => (x & 127) + 7,
                nameof(RangeFlowFixture.Mixed) => (x & 255) + 3 + (x >= 512 ? 12345 : x + 3),
                nameof(RangeFlowFixture.Clear) => 0x12345678,
                nameof(RangeFlowFixture.Partial) => 0x12340000,
                nameof(RangeFlowFixture.Correlated) => x == 0 ? 64 : y + 32,
                nameof(RangeFlowFixture.Different) => y == 0 ? (x == 0 ? 64u : 128u) : y + (x == 0 ? 16u : 32u),
                nameof(RangeFlowFixture.Converge) => x == 0 ? 15 : y + 15,
                nameof(RangeFlowFixture.Signed) => unchecked((uint)((sbyte)x + 130)),
                nameof(RangeFlowFixture.CrossZero) => (sbyte)x < 0 ? 12345u : (byte)x + 3u,
                nameof(RangeFlowFixture.FullSplit) => x == 0 ? 0x12345678u : 0x9abcdef0u,
                nameof(RangeFlowFixture.PartialSplit) => x == 0 ? 0x12345678u : 0x9abc0000u,
                nameof(RangeFlowFixture.LoopPhi) => y == 0 ? 3u : 7u,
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
            Array.Fill(bus.Memory, (byte)0xa5, 0x17f00, 0x100);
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

public static class RangeFlowFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Checked(uint value) => value >= 512 ? 12345 : value + 3;

    public static uint Argument() => Checked(X() & 255);

    public static uint Mixed()
    {
        uint x = X();
        return Checked(x & 255) + Checked(x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Limit(uint value) => (value & 127) + 7;

    public static uint Result()
    {
        uint value = Limit(X());
        return value > 255 ? 12345 : value;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 2)]
    private struct Pair
    {
        public ushort High;
        public ushort Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(ref Pair p)
    {
        p.High = 0x1234;
        p.Low = 0x5678;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Half(ref Pair p) => p.High = 0x1234;

    public static uint Clear()
    {
        Pair p = default;
        Fill(ref p);
        return ((uint)p.High << 16) | p.Low;
    }

    public static uint Partial()
    {
        Pair p = default;
        Half(ref p);
        return ((uint)p.High << 16) | p.Low;
    }

    public static uint Correlated()
    {
        uint x = X(), y = Y();
        uint t = x == 0 ? 16u : 32u;
        if (x == 0) return t + 48;
        return y + t;
    }

    public static uint Different()
    {
        uint x = X(), y = Y();
        uint t = x == 0 ? 16u : 32u;
        if (y == 0) return t + 48 + (t - 16) * 3;
        return y + t;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Bias(int x) => x < -128 ? 12345u : (uint)(x + 130);

    public static uint Signed() => Bias((sbyte)X());
    public static uint CrossZero() => Checked(unchecked((uint)(sbyte)X()));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Either(ref Pair p, uint x)
    {
        if (x == 0) { p.High = 0x1234; p.Low = 0x5678; }
        else { p.High = 0x9abc; p.Low = 0xdef0; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Sometimes(ref Pair p, uint x)
    {
        if (x == 0) { p.High = 0x1234; p.Low = 0x5678; }
        else p.High = 0x9abc;
    }

    public static uint FullSplit() => Full(X());
    public static uint PartialSplit() => Some(X());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Full(uint x)
    {
        Pair p = default;
        Either(ref p, x);
        return ((uint)p.High << 16) | p.Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Some(uint x)
    {
        Pair p = default;
        Sometimes(ref p, x);
        return ((uint)p.High << 16) | p.Low;
    }

    public static uint LoopPhi()
    {
        uint n = Y(), value = 0;
        for (uint i = 0; i < n; i++) value = 1;
        return value == 0 ? 3u : 7u;
    }

    public static uint Converge()
    {
        uint x = X(), y = Y();
        uint t;
        if (x == 0) { y = 0; t = 5; }
        else t = 5;
        return y + t + 10;
    }
}
