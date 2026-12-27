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
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, nameof(RecursiveOffsetFixture.ByOne))]
    [CpuBudget(14, 64, 14, 12, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.ByTwo))]
    [CpuBudget(14, 70, 14, 15, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.ByEight))]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, nameof(RecursiveOffsetFixture.Back))]
    [CpuBudget(14, 68, 14, 15, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.BackFour))]
    [CpuBudget(14, 64, 14, 12, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.CountSecond))]
    [CpuBudget(14, 68, 14, 15, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.Prefix))]
    [CpuBudget(16, 72, 16, 13, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.ByThree))]
    [CpuBudget(22, 76, 24, 16, 22, 7, 22, 7, nameof(RecursiveOffsetFixture.OtherSign))]
    [CpuBudget(16, 74, 16, 15, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.DifferentStep))]
    [CpuBudget(14, 64, 14, 12, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.Vary))]
    [CpuBudget(20, 890, 20, 172, 20, 101, 20, 101, nameof(RecursiveOffsetFixture.LiveDepth))]
    [CpuBudget(24, 1214, 24, 269, 24, 102, 24, 102, nameof(RecursiveOffsetFixture.ExtraRead))]
    [CpuBudget(16, 64, 16, 13, 16, 5, 16, 5, nameof(RecursiveOffsetFixture.WrongBase))]
    [CpuBudget(16, 76, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.ByFive))]
    [CpuBudget(18, 80, 18, 14, 18, 7, 18, 7, nameof(RecursiveOffsetFixture.BySix))]
    [CpuBudget(16, 78, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.BackSeven))]
    [CpuBudget(16, 78, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.ByNine))]
    [CpuBudget(18, 86, 18, 17, 18, 7, 18, 7, nameof(RecursiveOffsetFixture.Back14))]
    [CpuBudget(16, 80, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.By15))]
    [CpuBudget(16, 82, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.By31))]
    [CpuBudget(16, 82, 16, 16, 16, 6, 16, 6, nameof(RecursiveOffsetFixture.Back33))]
    [CpuBudget(14, 78, 14, 15, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.By128))]
    [CpuBudget(14, 80, 14, 15, 14, 5, 14, 5, nameof(RecursiveOffsetFixture.By256))]
    [CpuBudget(30, 116, 30, 25, 30, 11, 30, 11, nameof(RecursiveOffsetFixture.By44))]
    [CpuBudget(20, 86, 20, 20, 20, 8, 20, 8, nameof(RecursiveOffsetFixture.MaxDelta))]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, nameof(RecursiveOffsetFixture.Increment))]
    public void CompiledRecursiveOffsets(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RecursiveOffsetFixture).Assembly.Location,
            EntryPoint = typeof(RecursiveOffsetFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        bool saves = name is nameof(RecursiveOffsetFixture.ExtraRead) or nameof(RecursiveOffsetFixture.LiveDepth) or
            nameof(RecursiveOffsetFixture.OtherSign) or nameof(RecursiveOffsetFixture.WrongBase);
        M68kBudgetChecks.AssertAllocation(image, savedBytes: saves ? 4 : 0);
        var bus = new TraceBus { AdvanceSample = true };
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 5, 15, 32 })
            Check(x, n);
        if (name is not (nameof(RecursiveOffsetFixture.ExtraRead) or nameof(RecursiveOffsetFixture.LiveDepth)))
        {
            // High counts exercise full-width arithmetic and wrapping without iterating.
            foreach (uint x in new uint[] { 0, 7, 0x80000000, uint.MaxValue })
            foreach (uint n in new uint[] { 0x10000, 0x10001, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
                Check(x, n);
        }
        Assert.Equal(0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        void Check(uint x, uint n)
        {
            uint expected = name switch
            {
                nameof(RecursiveOffsetFixture.ByOne) => x + n,
                nameof(RecursiveOffsetFixture.ByTwo) => x + n * 2,
                nameof(RecursiveOffsetFixture.ByEight) => x + n * 8,
                nameof(RecursiveOffsetFixture.Back) => x - n,
                nameof(RecursiveOffsetFixture.BackFour) => x - n * 4,
                nameof(RecursiveOffsetFixture.CountSecond) => x + n * 2,
                nameof(RecursiveOffsetFixture.Prefix) => x + n * 4,
                nameof(RecursiveOffsetFixture.ByThree) => x + n * 3,
                nameof(RecursiveOffsetFixture.OtherSign) => (n & 1) == 0 ? x : 7u - x,
                nameof(RecursiveOffsetFixture.DifferentStep) => x + n + n / 2,
                nameof(RecursiveOffsetFixture.Vary) => x + n * 2,
                nameof(RecursiveOffsetFixture.LiveDepth) => x + n * (n + 1) / 2,
                nameof(RecursiveOffsetFixture.ExtraRead) => x + n * (n + 1) / 2,
                nameof(RecursiveOffsetFixture.WrongBase) => (x ^ 3u) + n,
                nameof(RecursiveOffsetFixture.ByFive) => x + n * 5u,
                nameof(RecursiveOffsetFixture.BySix) => x + n * 6u,
                nameof(RecursiveOffsetFixture.BackSeven) => x - n * 7u,
                nameof(RecursiveOffsetFixture.ByNine) => x + n * 9u,
                nameof(RecursiveOffsetFixture.Back14) => x - n * 14u,
                nameof(RecursiveOffsetFixture.By15) => x + n * 15u,
                nameof(RecursiveOffsetFixture.By31) => x + n * 31u,
                nameof(RecursiveOffsetFixture.Back33) => x - n * 33u,
                nameof(RecursiveOffsetFixture.By128) => x + n * 128u,
                nameof(RecursiveOffsetFixture.By256) => x + n * 256u,
                nameof(RecursiveOffsetFixture.By44) => x + n * 44u,
                nameof(RecursiveOffsetFixture.MaxDelta) => x + n * 2147483647u,
                nameof(RecursiveOffsetFixture.Increment) => x - n,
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
            bool reversed = name == nameof(RecursiveOffsetFixture.CountSecond);
            int extra = name == nameof(RecursiveOffsetFixture.ExtraRead) ? (int)n : 0;
            Assert.Equal(2 + extra, bus.Accesses.Count);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[reversed ? 1 : 0]);
            Assert.Equal((0x3040u, 4, false), bus.Accesses[reversed ? 0 : 1]);
            for (int i = 2; i < bus.Accesses.Count; i++) Assert.Equal((0x3048u, 4, false), bus.Accesses[i]);
        }
    }
}

public static class RecursiveOffsetFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint ByOne() => CountByOne(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByOne(uint n, uint x) =>
        n == 0 ? x : CountByOne(n - 1, x) + 1;

    public static uint ByTwo() => CountByTwo(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByTwo(uint n, uint x) =>
        n == 0 ? x : CountByTwo(n - 1, x) + 2;

    public static uint ByEight() => CountByEight(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByEight(uint n, uint x) =>
        n == 0 ? x : CountByEight(n - 1, x) + 8;

    public static uint Back() => CountBack(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBack(uint n, uint x) =>
        n == 0 ? x : CountBack(n - 1, x) - 1;

    public static uint BackFour() => CountBackFour(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBackFour(uint n, uint x) =>
        n == 0 ? x : CountBackFour(n - 1, x) - 4;

    public static uint CountSecond() => CountCountSecond(X(), N());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountCountSecond(uint x, uint n) =>
        n == 0 ? x : CountCountSecond(x, n - 1) + 2;

    public static uint Prefix() => CountPrefix(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountPrefix(uint n, uint x) =>
        n == 0 ? x : 4 + CountPrefix(n - 1, x);

    public static uint ByThree() => CountByThree(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByThree(uint n, uint x) =>
        n == 0 ? x : CountByThree(n - 1, x) + 3;

    public static uint OtherSign() => CountOtherSign(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountOtherSign(uint n, uint x) =>
        n == 0 ? x : 7 - CountOtherSign(n - 1, x);

    public static uint DifferentStep() => CountDifferentStep(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountDifferentStep(uint n, uint x) =>
        n <= 1 ? x + n : CountDifferentStep(n - 2, x) + 3;

    public static uint Vary() => CountVary(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountVary(uint n, uint x) =>
        n == 0 ? x : CountVary(n - 1, x + 1) + 1;

    public static uint LiveDepth() => CountLiveDepth(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountLiveDepth(uint n, uint x) =>
        n == 0 ? x : CountLiveDepth(n - 1, x) + n;

    public static uint ExtraRead() => CountExtraRead(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountExtraRead(uint n, uint x) =>
        n == 0 ? x : CountExtraRead(n - 1, x) + APTR.ReadUInt32((APTR)0x3048, 0);

    public static uint WrongBase() => CountWrongBase(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountWrongBase(uint n, uint x) =>
        n == 0 ? x ^ 3u : CountWrongBase(n - 1, x) + 1;

    public static uint ByFive() => CountByFive(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByFive(uint n, uint x) =>
        n == 0 ? x : CountByFive(n - 1, x) + 5u;

    public static uint BySix() => CountBySix(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBySix(uint n, uint x) =>
        n == 0 ? x : CountBySix(n - 1, x) + 6u;

    public static uint BackSeven() => CountBackSeven(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBackSeven(uint n, uint x) =>
        n == 0 ? x : CountBackSeven(n - 1, x) - 7u;

    public static uint ByNine() => CountByNine(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountByNine(uint n, uint x) =>
        n == 0 ? x : CountByNine(n - 1, x) + 9u;

    public static uint Back14() => CountBack14(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBack14(uint n, uint x) =>
        n == 0 ? x : CountBack14(n - 1, x) - 14u;

    public static uint By15() => CountBy15(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBy15(uint n, uint x) =>
        n == 0 ? x : CountBy15(n - 1, x) + 15u;

    public static uint By31() => CountBy31(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBy31(uint n, uint x) =>
        n == 0 ? x : CountBy31(n - 1, x) + 31u;

    public static uint Back33() => CountBack33(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBack33(uint n, uint x) =>
        n == 0 ? x : CountBack33(n - 1, x) - 33u;

    public static uint By128() => CountBy128(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBy128(uint n, uint x) =>
        n == 0 ? x : CountBy128(n - 1, x) + 128u;

    public static uint By256() => CountBy256(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBy256(uint n, uint x) =>
        n == 0 ? x : CountBy256(n - 1, x) + 256u;

    public static uint By44() => CountBy44(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountBy44(uint n, uint x) =>
        n == 0 ? x : CountBy44(n - 1, x) + 44u;

    public static uint MaxDelta() => CountMaxDelta(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountMaxDelta(uint n, uint x) =>
        n == 0 ? x : CountMaxDelta(n - 1, x) + 2147483647u;

    public static uint Increment() => CountIncrement(N(), X());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CountIncrement(uint n, uint x) =>
        n == 0 ? x : CountIncrement(n - 1, x) + uint.MaxValue;
}
