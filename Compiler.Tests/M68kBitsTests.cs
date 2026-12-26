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

public sealed class M68kBitsTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(26, 132, 26, 30, 26, 11, 26, 11, nameof(BitsFixture.Narrow))]
    [CpuBudget(34, 160, 34, 34, 34, 13, 34, 13, nameof(BitsFixture.Shared))]
    [CpuBudget(20, 102, 20, 22, 20, 8, 20, 8, nameof(BitsFixture.Pack))]
    [CpuBudget(40, 184, 40, 43, 40, 18, 40, 18, nameof(BitsFixture.Unpack))]
    [CpuBudget(30, 150, 30, 34, 30, 10, 30, 10, nameof(BitsFixture.Discard))]
    [CpuBudget(54, 268, 46, 67, 46, 18, 46, 18, nameof(BitsFixture.Consume))]
    [CpuBudget(50, 182, 48, 45, 48, 2000, 48, 2000, nameof(BitsFixture.Padded))]
    [CpuBudget(200, 2000, 200, 2000, 200, 2000, 200, 2000, nameof(BitsFixture.Both))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(BitsFixture).Assembly.Location,
            EntryPoint = typeof(BitsFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: target == M68kCpuTarget.M68000 &&
            name is nameof(BitsFixture.Both) or nameof(BitsFixture.Consume) ? 4 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 0xff, 0xffff, 0x1234abcd, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(BitsFixture.Narrow) => (byte)(x + y),
                nameof(BitsFixture.Shared) => ((x & 0x1234FFFF) + y) ^ (byte)(x + y),
                nameof(BitsFixture.Pack) => 0x12345678,
                nameof(BitsFixture.Unpack) => x,
                nameof(BitsFixture.Discard) => y,
                nameof(BitsFixture.Consume) => y ^ ((x + 12345) * 37),
                nameof(BitsFixture.Padded) => 0x12345678,
                nameof(BitsFixture.Both) => (x + 12345) * 37,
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
            bus.WriteLong(0x2010, ~(uint)i);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int k = 0; k < 5000 && cpu.State.ProgramCounter != 0x1000; k++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            if (name is nameof(BitsFixture.Discard) or nameof(BitsFixture.Consume) or nameof(BitsFixture.Both))
                Assert.Equal((uint)i, bus.ReadLong(0x2010));
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class BitsFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    public static uint Narrow() => (byte)(((X() & 0x1234FFFF) + Y()) ^ 0x12340000);

    public static uint Shared()
    {
        uint t = (X() & 0x1234FFFF) + Y();
        return t ^ (byte)t;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 2)]
    private struct Pair
    {
        public ushort High;
        public ushort Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Read(ref Pair p) => ((uint)p.High << 16) | p.Low;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Write(ref Pair p, uint x)
    {
        p.High = (ushort)(x >> 16);
        p.Low = (ushort)x;
    }

    public static uint Pack()
    {
        Pair p;
        p.High = 0x1234;
        p.Low = 0x5678;
        return Read(ref p);
    }

    public static uint Unpack()
    {
        Pair p = default;
        Write(ref p, X());
        return ((uint)p.High << 16) | p.Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Record(uint x)
    {
        APTR.WriteUInt32((APTR)0x2010, 0, x);
        return (x + 12345) * 37;
    }

    public static uint Discard()
    {
        Record(X());
        return Y();
    }

    public static uint Both()
    {
        Record(Y());
        return Record(X());
    }

    private struct PaddedPair
    {
        public ushort High;
        public ushort Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadPadded(ref PaddedPair p) => ((uint)p.High << 16) | p.Low;

    public static uint Padded()
    {
        PaddedPair p;
        p.High = 0x1234;
        p.Low = 0x5678;
        return ReadPadded(ref p);
    }

    public static uint Consume() => Record(X()) ^ Y();
}
