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

public sealed class M68kUnswitchTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(44, 996, 48, 200, 44, 112, 44, 112, nameof(UnswitchFixture.Guard))]
    [CpuBudget(34, 156, 34, 36, 34, 14, 34, 14, nameof(UnswitchFixture.Changing))]
    [CpuBudget(40, 180, 40, 41, 40, 16, 40, 16, nameof(UnswitchFixture.Join))]
    [CpuBudget(44, 1450, 48, 265, 44, 176, 44, 176, nameof(UnswitchFixture.Chain))]
    [CpuBudget(38, 176, 38, 41, 38, 16, 38, 16, nameof(UnswitchFixture.Select))]
    [CpuBudget(44, 1180, 46, 262, 44, 142, 44, 142, nameof(UnswitchFixture.Rotate))]
    [CpuBudget(52, 216, 52, 49, 52, 20, 52, 20, nameof(UnswitchFixture.Mix))]
    [CpuBudget(48, 1466, 54, 268, 48, 178, 48, 178, nameof(UnswitchFixture.Twin))]
    [CpuBudget(34, 178, 34, 40, 34, 15, 34, 15, nameof(UnswitchFixture.ReadPair))]
    [CpuBudget(26, 122, 26, 27, 26, 11, 26, 11, nameof(UnswitchFixture.WritePair))]
    [CpuBudget(60, 314, 60, 79, 60, 34, 60, 34, nameof(UnswitchFixture.MixedOrigins))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(UnswitchFixture).Assembly.Location,
            EntryPoint = typeof(UnswitchFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name switch
        {
            nameof(UnswitchFixture.Changing) or nameof(UnswitchFixture.Rotate) or nameof(UnswitchFixture.Guard) => 12,
            nameof(UnswitchFixture.Twin) or nameof(UnswitchFixture.Chain) => 8,
            nameof(UnswitchFixture.Mix) => 4,
            _ => 0
        });
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        // One caller forwards a byref parameter of unknown alignment. Keep
        // the second word read at displacement 2 in the shared helper.
        if (name == nameof(UnswitchFixture.MixedOrigins))
            Assert.Contains("30280002", Convert.ToHexString(image.Code));
        long peak = 0;
        long? disabledCycles = null;
        foreach (uint x in new uint[] { 0, 1, 0xff, 0xffff, 0x1234abcd, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(UnswitchFixture.Guard) => UnswitchFixture.GuardImpl(x, y),
                nameof(UnswitchFixture.Changing) => UnswitchFixture.ChangingImpl(x, y),
                nameof(UnswitchFixture.Join) => UnswitchFixture.JoinImpl(x, y),
                nameof(UnswitchFixture.Chain) => UnswitchFixture.ChainImpl(x, y),
                nameof(UnswitchFixture.Select) => UnswitchFixture.SelectImpl(x, y),
                nameof(UnswitchFixture.Rotate) => UnswitchFixture.RotateImpl(x, y),
                nameof(UnswitchFixture.Mix) => UnswitchFixture.MixImpl(x, y),
                nameof(UnswitchFixture.Twin) => UnswitchFixture.TwinImpl(x, y),
                nameof(UnswitchFixture.ReadPair) => x,
                nameof(UnswitchFixture.WritePair) => 0x12345678,
                nameof(UnswitchFixture.MixedOrigins) => x + x,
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
            bool leaf = name is nameof(UnswitchFixture.Chain) or nameof(UnswitchFixture.Rotate) or
                nameof(UnswitchFixture.Twin);
            for (int k = 0; k < 5000 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                uint pc = cpu.State.ProgramCounter, sp = cpu.State.A[7];
                cpu.ExecuteInstruction();
                // Only a call to X or Y may push its return address.
                if (leaf && cpu.State.A[7] < sp)
                    Assert.Equal(0x6100, bus.ReadWord(pc) & 0xFF00);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            if (name == nameof(UnswitchFixture.Guard) && i == 0)
            {
                disabledCycles ??= (long)cpu.State.Cycles;
                Assert.Equal(disabledCycles.Value, (long)cpu.State.Cycles);
            }
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class UnswitchFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    public static uint Guard() => GuardImpl(X(), Y());

    internal static uint GuardImpl(uint x, uint n)
    {
        uint sum = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) sum += i + 1;
        return sum;
    }

    public static uint Changing() => ChangingImpl(X(), Y());

    internal static uint ChangingImpl(uint x, uint n)
    {
        uint sum = 0;
        for (uint i = 0; i < n; i++)
            if (x != 0) { sum++; x--; }
        return sum;
    }

    public static uint Join() => JoinImpl(X(), Y());

    internal static uint JoinImpl(uint x, uint n)
    {
        if (x > n) x -= n;
        else x += n;
        return x ^ n;
    }

    public static uint Chain() => ChainImpl(X(), Y());

    internal static uint ChainImpl(uint x, uint n)
    {
        for (uint i = 0; i < n; i++) x = (x + 3) ^ i;
        return x;
    }

    public static uint Select() => SelectImpl(X(), Y());

    internal static uint SelectImpl(uint x, uint n)
    {
        return (x > n ? n : x) + 7;
    }

    public static uint Rotate() => RotateImpl(X(), Y());

    internal static uint RotateImpl(uint x, uint n)
    {
        uint a = 1;
        for (uint i = 0; i < n; i++) (a, x) = (x, a + x);
        return x;
    }

    public static uint Mix() => MixImpl(X(), Y());

    internal static uint MixImpl(uint x, uint n)
    {
        uint t = (x & 1) == 0 ? x + n : x ^ n;
        return t - x;
    }

    public static uint Twin() => TwinImpl(X(), Y());

    internal static uint TwinImpl(uint x, uint n)
    {
        uint a = 0;
        for (uint i = 0; i < n; i++) { a += x; x ^= i; }
        return x + a;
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
    private static void Write(ref Pair p)
    {
        p.High = 0x1234;
        p.Low = 0x5678;
    }

    public static uint ReadPair()
    {
        uint x = X();
        Pair p;
        p.High = (ushort)(x >> 16);
        p.Low = (ushort)x;
        return Read(ref p);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Forward(ref Pair p) => Read(ref p);

    public static uint MixedOrigins()
    {
        uint x = X();
        Pair p;
        p.High = (ushort)(x >> 16);
        p.Low = (ushort)x;
        return Read(ref p) + Forward(ref p);
    }

    public static uint WritePair()
    {
        Pair p = default;
        Write(ref p);
        return ((uint)p.High << 16) | p.Low;
    }
}
