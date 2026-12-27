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
    [CpuBudget(42, 228, 42, 46, 42, 17, 42, 17, nameof(LocalClearFixture.Whole))]
    [CpuBudget(42, 228, 42, 46, 42, 17, 42, 17, nameof(LocalClearFixture.Reversed))]
    [CpuBudget(32, 182, 32, 34, 32, 12, 32, 12, nameof(LocalClearFixture.Direct))]
    [CpuBudget(32, 182, 32, 34, 32, 12, 32, 12, nameof(LocalClearFixture.TwoStores))]
    [CpuBudget(36, 190, 36, 38, 36, 14, 36, 14, nameof(LocalClearFixture.SecondOnly))]
    [CpuBudget(44, 232, 42, 48, 42, 18, 42, 18, nameof(LocalClearFixture.FirstOnly))]
    [CpuBudget(60, 308, 58, 63, 58, 24, 58, 24, nameof(LocalClearFixture.ReadThen))]
    [CpuBudget(56, 284, 54, 58, 54, 23, 54, 23, nameof(LocalClearFixture.RepeatWrite))]
    [CpuBudget(64, 312, 62, 64, 62, 26, 62, 26, nameof(LocalClearFixture.Maybe))]
    [CpuBudget(58, 370, 58, 76, 58, 29, 58, 29, nameof(LocalClearFixture.Escape))]
    [CpuBudget(76, 414, 80, 91, 80, 34, 80, 34, nameof(LocalClearFixture.TwoHomes))]
    [CpuBudget(52, 240, 52, 52, 52, 18, 52, 18, nameof(LocalClearFixture.Third))]
    [CpuBudget(48, 218, 48, 48, 48, 15, 48, 15, nameof(LocalClearFixture.LastGap))]
    [CpuBudget(44, 194, 44, 44, 44, 14, 44, 14, nameof(LocalClearFixture.MiddleField))]
    [CpuBudget(36, 154, 36, 37, 36, 15, 36, 15, nameof(LocalClearFixture.HighHalf))]
    [CpuBudget(46, 200, 44, 47, 44, 18, 44, 18, nameof(LocalClearFixture.LowHalf))]
    [CpuBudget(48, 182, 46, 44, 46, 19, 46, 19, nameof(LocalClearFixture.Joined))]
    [CpuBudget(44, 182, 44, 43, 44, 17, 44, 17, nameof(LocalClearFixture.DifferentWords))]
    [CpuBudget(42, 228, 42, 46, 42, 17, 42, 17, nameof(LocalClearFixture.AlwaysRead))]
    [CpuBudget(76, 430, 76, 88, 76, 32, 76, 32, nameof(LocalClearFixture.CopyBefore))]
    [CpuBudget(42, 228, 42, 46, 42, 17, 42, 17, nameof(LocalClearFixture.NativeWhole))]
    [CpuBudget(42, 228, 42, 46, 42, 17, 42, 17, nameof(LocalClearFixture.NativeReversed))]
    [CpuBudget(32, 182, 32, 34, 32, 12, 32, 12, nameof(LocalClearFixture.NativeDirect))]
    [CpuBudget(32, 182, 32, 34, 32, 12, 32, 12, nameof(LocalClearFixture.NativeTwoStores))]
    [CpuBudget(36, 190, 36, 38, 36, 14, 36, 14, nameof(LocalClearFixture.NativeSecondOnly))]
    [CpuBudget(44, 232, 42, 48, 42, 18, 42, 18, nameof(LocalClearFixture.NativeFirstOnly))]
    [CpuBudget(60, 308, 58, 63, 58, 24, 58, 24, nameof(LocalClearFixture.NativeReadThen))]
    [CpuBudget(56, 284, 54, 58, 54, 23, 54, 23, nameof(LocalClearFixture.NativeRepeatWrite))]
    [CpuBudget(64, 312, 62, 64, 62, 26, 62, 26, nameof(LocalClearFixture.NativeMaybe))]
    [CpuBudget(52, 240, 52, 52, 52, 18, 52, 18, nameof(LocalClearFixture.NativeThird))]
    [CpuBudget(48, 218, 48, 48, 48, 15, 48, 15, nameof(LocalClearFixture.NativeLastGap))]
    [CpuBudget(48, 182, 46, 44, 46, 19, 46, 19, nameof(LocalClearFixture.NativeJoined))]
    [CpuBudget(76, 430, 76, 88, 76, 32, 76, 32, nameof(LocalClearFixture.NativeCopyBefore))]
    public void CompiledLocalClears(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LocalClearFixture).Assembly.Location,
            EntryPoint = typeof(LocalClearFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        // Exercise the same reads and poisoned-frame expectations for
        // pointer loads and for the corresponding guest memory helpers.
        string scenario = name.StartsWith("Native", StringComparison.Ordinal) ? name[6..] : name;
        M68kBudgetChecks.AssertAllocation(image, savedBytes: scenario is
            nameof(LocalClearFixture.ReadThen) or nameof(LocalClearFixture.Maybe) ? 4 : 0);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 0x1234FFFF, uint.MaxValue })
            Check(x, n);
        uint stackBudget = scenario switch
        {
            nameof(LocalClearFixture.TwoHomes) or nameof(LocalClearFixture.CopyBefore) => 20,
            nameof(LocalClearFixture.Maybe) or nameof(LocalClearFixture.ReadThen) or
                nameof(LocalClearFixture.Third) or nameof(LocalClearFixture.MiddleField) or
                nameof(LocalClearFixture.LastGap) => 16,
            _ => 12
        };
        Assert.InRange(low, 0x18000u - stackBudget, 0x18000u);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        void Check(uint x, uint n)
        {
            uint expected = scenario switch
            {
                nameof(LocalClearFixture.Whole) => (x << 8) ^ n,
                nameof(LocalClearFixture.Reversed) => (x << 8) ^ n,
                nameof(LocalClearFixture.Direct) => (x << 8) ^ n,
                nameof(LocalClearFixture.TwoStores) => (x << 8) ^ n,
                nameof(LocalClearFixture.SecondOnly) => n,
                nameof(LocalClearFixture.FirstOnly) => x << 8,
                nameof(LocalClearFixture.ReadThen) => (x << 8) ^ n,
                nameof(LocalClearFixture.RepeatWrite) => (x + n) << 8,
                nameof(LocalClearFixture.Maybe) => (x << 8) ^ ((x & 1) != 0 ? n : 0u),
                nameof(LocalClearFixture.Escape) => (x << 8) ^ n,
                nameof(LocalClearFixture.TwoHomes) => (x << 8) + n,
                nameof(LocalClearFixture.Third) => x + (x ^ n) + n,
                nameof(LocalClearFixture.LastGap) => x + n,
                nameof(LocalClearFixture.MiddleField) => x,
                nameof(LocalClearFixture.HighHalf) => x << 16,
                nameof(LocalClearFixture.LowHalf) => x & 65535,
                nameof(LocalClearFixture.Joined) => x,
                nameof(LocalClearFixture.DifferentWords) => (x << 16) | (n & 65535),
                nameof(LocalClearFixture.AlwaysRead) => (x << 8) ^ n,
                nameof(LocalClearFixture.CopyBefore) => (x << 8) ^ n,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x3044, n);
            // Poison the whole frame so a missed clear remains visible.
            bus.Inner.Memory.AsSpan(0x17F00, 256).Fill(0xA5);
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
            uint[] reads = scenario switch
            {
                nameof(LocalClearFixture.Reversed) or nameof(LocalClearFixture.TwoStores) => [0x3044u, 0x3040u],
                nameof(LocalClearFixture.SecondOnly) => [0x3044u],
                nameof(LocalClearFixture.FirstOnly) or nameof(LocalClearFixture.MiddleField) or
                    nameof(LocalClearFixture.HighHalf) or nameof(LocalClearFixture.LowHalf) or
                    nameof(LocalClearFixture.Joined) => [0x3040u],
                _ => [0x3040u, 0x3044u]
            };
            Assert.Equal(reads, bus.Accesses.Select(a => a.Item1));
            Assert.All(bus.Accesses, a => Assert.True(a.Item2 == 4 && !a.Item3));
        }
    }
}

public static class LocalClearFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    private struct Pair
    {
        public uint A, B;
    }

    private struct Large
    {
        public uint A, B, C;
    }

    private struct Halves
    {
        public ushort High, Low;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(ref Pair p, uint x, uint y)
    {
        p.A = x;
        p.B = y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillBackwards(uint y, ref Pair p, uint x)
    {
        p.B = y;
        p.A = x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillThree(ref Large p, uint x, uint y)
    {
        p.A = x;
        p.B = y;
        p.C = x ^ y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillLow(ref Halves p, uint x) => p.Low = (ushort)x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OnlyFirst(ref Pair p, uint x, uint y)
    {
        p.A = x;
        p.A += y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Partial(ref Pair p, uint x) => p.A = x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReadFirst(ref Pair p, uint x, uint y)
    {
        p.B = p.A + y;
        p.A = x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Conditional(ref Pair p, uint x, uint y)
    {
        p.A = x;
        if ((x & 1) != 0) p.B = y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Different(ref Pair p, ref Pair q, uint x, uint y)
    {
        p.A = x;
        q.B = y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Read(ref Pair p) => (p.A << 8) ^ p.B;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadThree(ref Large p) => p.A + p.C + p.B;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadHalves(ref Halves p) => ((uint)p.High << 16) | p.Low;

    public static uint Whole()
    {
        Pair p = default;
        Fill(ref p, X(), N());
        return Read(ref p);
    }

    public static uint Reversed()
    {
        Pair p = default;
        FillBackwards(N(), ref p, X());
        return Read(ref p);
    }

    public static uint Direct()
    {
        Pair p = default;
        p.A = X();
        p.B = N();
        return Read(ref p);
    }

    public static uint TwoStores()
    {
        Pair p = default;
        p.B = N();
        p.A = X();
        return Read(ref p);
    }

    public static uint SecondOnly()
    {
        Pair p = default;
        p.B = N();
        return Read(ref p);
    }

    public static uint FirstOnly()
    {
        Pair p = default;
        Partial(ref p, X());
        return Read(ref p);
    }

    public static uint ReadThen()
    {
        Pair p = default;
        ReadFirst(ref p, X(), N());
        return Read(ref p);
    }

    public static uint RepeatWrite()
    {
        Pair p = default;
        OnlyFirst(ref p, X(), N());
        return Read(ref p);
    }

    public static uint Maybe()
    {
        Pair p = default;
        Conditional(ref p, X(), N());
        return Read(ref p);
    }

    public static uint Escape()
    {
        Pair p = default;
        uint before = Read(ref p);
        Fill(ref p, X(), N());
        return before + Read(ref p);
    }

    public static uint TwoHomes()
    {
        Pair p = default;
        Pair q = default;
        Different(ref p, ref q, X(), N());
        return Read(ref p) + Read(ref q);
    }

    public static uint Third()
    {
        Large p = default;
        FillThree(ref p, X(), N());
        return ReadThree(ref p);
    }

    public static uint LastGap()
    {
        Large p = default;
        p.A = X();
        p.C = N();
        return ReadThree(ref p);
    }

    public static uint MiddleField()
    {
        Large p = default;
        p.B = X();
        return ReadThree(ref p);
    }

    public static uint HighHalf()
    {
        Halves p = default;
        p.High = (ushort)X();
        return ReadHalves(ref p);
    }

    public static uint LowHalf()
    {
        Halves p = default;
        FillLow(ref p, X());
        return ReadHalves(ref p);
    }

    public static uint Joined()
    {
        Halves p = default;
        uint x = X();
        p.High = (ushort)(x >> 16);
        p.Low = (ushort)x;
        return ReadHalves(ref p);
    }

    public static uint DifferentWords()
    {
        Halves p = default;
        p.High = (ushort)X();
        p.Low = (ushort)N();
        return ReadHalves(ref p);
    }

    public static uint AlwaysRead()
    {
        Pair p = default;
        uint x = X();
        Fill(ref p, x, N());
        return Read(ref p);
    }

    public static uint CopyBefore()
    {
        Pair p = default;
        Pair q = p;
        Fill(ref p, X(), N());
        return Read(ref p) ^ Read(ref q);
    }

    public static unsafe uint NativeWhole()
    {
        Pair p = default;
        Fill(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return Read(ref p);
    }

    public static unsafe uint NativeReversed()
    {
        Pair p = default;
        FillBackwards(*(uint*)0x3044, ref p, unchecked((uint)*(int*)0x3040));
        return Read(ref p);
    }

    public static unsafe uint NativeDirect()
    {
        Pair p = default;
        p.A = *(uint*)0x3040;
        p.B = *(uint*)0x3044;
        return Read(ref p);
    }

    public static unsafe uint NativeTwoStores()
    {
        Pair p = default;
        p.B = *(uint*)0x3044;
        p.A = *(uint*)0x3040;
        return Read(ref p);
    }

    public static unsafe uint NativeSecondOnly()
    {
        Pair p = default;
        p.B = *(uint*)0x3044;
        return Read(ref p);
    }

    public static unsafe uint NativeFirstOnly()
    {
        Pair p = default;
        Partial(ref p, *(uint*)0x3040);
        return Read(ref p);
    }

    public static unsafe uint NativeReadThen()
    {
        Pair p = default;
        ReadFirst(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return Read(ref p);
    }

    public static unsafe uint NativeRepeatWrite()
    {
        Pair p = default;
        OnlyFirst(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return Read(ref p);
    }

    public static unsafe uint NativeMaybe()
    {
        Pair p = default;
        Conditional(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return Read(ref p);
    }

    public static unsafe uint NativeThird()
    {
        Large p = default;
        FillThree(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return ReadThree(ref p);
    }

    public static unsafe uint NativeLastGap()
    {
        Large p = default;
        p.A = *(uint*)0x3040;
        p.C = *(uint*)0x3044;
        return ReadThree(ref p);
    }

    public static unsafe uint NativeJoined()
    {
        Halves p = default;
        uint x = *(uint*)0x3040;
        p.High = (ushort)(x >> 16);
        p.Low = (ushort)x;
        return ReadHalves(ref p);
    }

    public static unsafe uint NativeCopyBefore()
    {
        Pair p = default;
        Pair q = p;
        Fill(ref p, *(uint*)0x3040, *(uint*)0x3044);
        return Read(ref p) ^ Read(ref q);
    }
}
