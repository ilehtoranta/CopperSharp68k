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
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.SumOrXor))]
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.Cancel))]
    [CpuBudget(24, 94, 24, 20, 24, 8, 24, 8, nameof(BitBranchFixture.AddBoth))]
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.RemoveXor))]
    [CpuBudget(22, 88, 22, 19, 22, 8, 22, 8, nameof(BitBranchFixture.RemoveAnd))]
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.RemoveOr))]
    [CpuBudget(24, 94, 24, 20, 24, 8, 24, 8, nameof(BitBranchFixture.High))]
    [CpuBudget(22, 88, 22, 19, 22, 8, 22, 8, nameof(BitBranchFixture.Middle))]
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.Top))]
    [CpuBudget(30, 108, 30, 23, 30, 10, 30, 10, nameof(BitBranchFixture.Sign))]
    [CpuBudget(24, 96, 24, 20, 24, 9, 24, 9, nameof(BitBranchFixture.Multiple))]
    [CpuBudget(24, 96, 24, 20, 24, 9, 24, 9, nameof(BitBranchFixture.Variable))]
    [CpuBudget(28, 96, 28, 21, 28, 10, 28, 10, nameof(BitBranchFixture.Another))]
    [CpuBudget(32, 108, 36, 25, 32, 12, 32, 12, nameof(BitBranchFixture.Truncated))]
    [CpuBudget(24, 94, 24, 20, 24, 8, 24, 8, nameof(BitBranchFixture.SameOther))]
    [CpuBudget(30, 102, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.OtherOrder))]
    [CpuBudget(28, 104, 28, 22, 28, 9, 28, 9, nameof(BitBranchFixture.LongMask))]
    [CpuBudget(24, 94, 24, 20, 24, 8, 24, 8, nameof(BitBranchFixture.NextRead))]
    [CpuBudget(28, 100, 28, 21, 28, 10, 28, 10, nameof(BitBranchFixture.DeadSource))]
    [CpuBudget(24, 96, 24, 20, 24, 9, 24, 9, nameof(BitBranchFixture.KeepMask))]
    [CpuBudget(26, 102, 26, 21, 26, 9, 26, 9, nameof(BitBranchFixture.Different))]
    [CpuBudget(24, 92, 24, 20, 24, 9, 24, 9, nameof(BitBranchFixture.CondOnly))]
    [CpuBudget(30, 106, 30, 22, 30, 10, 30, 10, nameof(BitBranchFixture.Shared))]
    [CpuBudget(34, 102, 34, 22, 34, 11, 34, 11, nameof(BitBranchFixture.WithAdd))]
    public void CompiledBitBranches(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(BitBranchFixture).Assembly.Location,
            EntryPoint = typeof(BitBranchFixture).FullName + "::" + name, IncludedExportNames = [],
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
        foreach (uint x in new uint[] { 0, 1, 2, 4, 8, 16, 32, 127, 128, 256, 511, 1024,
            0x8000, 0x10000, 0x80000, 0x40000000, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 8, 127, 128, 0xAAAAAAAA, uint.MaxValue })
            Check(x, n);
        Assert.Equal(0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        void Check(uint x, uint n)
        {
            uint expected = name switch
            {
                nameof(BitBranchFixture.SumOrXor) => ((x & 1) != 0 ? x + n : x ^ n) - x,
                nameof(BitBranchFixture.Cancel) => ((x & 1) == 0 ? x + n : x ^ n) - x,
                nameof(BitBranchFixture.AddBoth) => ((x & 16) != 0 ? x - n : x ^ n) + n,
                nameof(BitBranchFixture.RemoveXor) => ((x & 8) == 0 ? x + n : x ^ n) ^ x,
                nameof(BitBranchFixture.RemoveAnd) => ((x & 128) == 0 ? x + n : x & n) & n,
                nameof(BitBranchFixture.RemoveOr) => ((x & 256) != 0 ? x + n : x | n) | x,
                nameof(BitBranchFixture.High) => ((x & 0x10000) != 0 ? x + n : x ^ n) + 1,
                nameof(BitBranchFixture.Middle) => ((x & 0x8000) == 0 ? x + n : x ^ n) + 7,
                nameof(BitBranchFixture.Top) => ((x & 0x40000000) != 0 ? x - n : n - x) - 1,
                nameof(BitBranchFixture.Sign) => ((x & 0x80000000) == 0 ? x + n : x ^ n) + 11,
                nameof(BitBranchFixture.Multiple) => ((x & 7) == 0 ? x + n : x ^ n) + 1,
                nameof(BitBranchFixture.Variable) => ((x & n) == 0 ? x + n : x ^ n) + 7,
                nameof(BitBranchFixture.Another) => ((n & 128) != 0 ? x + n : n ^ x) - n,
                nameof(BitBranchFixture.Truncated) => (((byte)x & 1) != 0 ? x + n : x | n) - x,
                nameof(BitBranchFixture.SameOther) => ((x & 0x80000) == 0 ? x + n : x ^ n) ^ n,
                nameof(BitBranchFixture.OtherOrder) => x - ((x & 0x400) != 0 ? x + n : x ^ n),
                nameof(BitBranchFixture.LongMask) => ((x & 0x40000001) != 0 ? x + n : x | n) + n,
                nameof(BitBranchFixture.NextRead) => ((x & 2) != 0 ? x + n : x ^ n) + 1,
                nameof(BitBranchFixture.DeadSource) => ((x & 2) != 0 ? n + 4 : n ^ 7) + 7,
                nameof(BitBranchFixture.KeepMask) => ((x & 1) == 0 ? x + n : x ^ n) + (x & 1),
                nameof(BitBranchFixture.Different) => ((x & 1) == 0 ? x + n : x ^ n) - (n + 1),
                nameof(BitBranchFixture.CondOnly) => ((x & 1) != 0 ? 1u : 7u) + n,
                nameof(BitBranchFixture.Shared) => ((x & 1) != 0 ? x + n : x ^ n) - x + n,
                nameof(BitBranchFixture.WithAdd) => ((x & 32) == 0 ? x + n : (n + x) ^ 7) - n,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            bus.Inner.WriteLong(0x3040, x);
            bus.Inner.WriteLong(0x3044, n);
            bus.Inner.WriteLong(0x3048, 1);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int k = 0; k < 64 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            uint[] expectedReads = name == nameof(BitBranchFixture.NextRead)
                ? [0x3044u, 0x3040u] : [0x3040u, 0x3044u];
            Assert.Equal(expectedReads, bus.Accesses.Select(a => a.Item1));
            Assert.All(bus.Accesses, a => Assert.True(a.Item2 == 4 && !a.Item3));
        }
    }
}

public static class BitBranchFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint SumOrXor()
    {
        uint x = X(), n = N();
        uint t = (x & 1) != 0 ? x + n : x ^ n;
        return t - x;
    }

    public static uint Cancel()
    {
        uint x = X(), n = N();
        uint t = (x & 1) == 0 ? x + n : x ^ n;
        return t - x;
    }

    public static uint AddBoth()
    {
        uint x = X(), n = N();
        uint t = (x & 16) != 0 ? x - n : x ^ n;
        return t + n;
    }

    public static uint RemoveXor()
    {
        uint x = X(), n = N();
        uint t = (x & 8) == 0 ? x + n : x ^ n;
        return t ^ x;
    }

    public static uint RemoveAnd()
    {
        uint x = X(), n = N();
        uint t = (x & 128) == 0 ? x + n : x & n;
        return t & n;
    }

    public static uint RemoveOr()
    {
        uint x = X(), n = N();
        uint t = (x & 256) != 0 ? x + n : x | n;
        return t | x;
    }

    public static uint High()
    {
        uint x = X(), n = N();
        uint t = (x & 0x10000) != 0 ? x + n : x ^ n;
        return t + 1;
    }

    public static uint Middle()
    {
        uint x = X(), n = N();
        uint t = (x & 0x8000) == 0 ? x + n : x ^ n;
        return t + 7;
    }

    public static uint Top()
    {
        uint x = X(), n = N();
        uint t = (x & 0x40000000) != 0 ? x - n : n - x;
        return t - 1;
    }

    public static uint Sign()
    {
        uint x = X(), n = N();
        uint t = (x & 0x80000000) == 0 ? x + n : x ^ n;
        return t + 11;
    }

    public static uint Multiple()
    {
        uint x = X(), n = N();
        uint t = (x & 7) == 0 ? x + n : x ^ n;
        return t + 1;
    }

    public static uint Variable()
    {
        uint x = X(), n = N();
        uint t = (x & n) == 0 ? x + n : x ^ n;
        return t + 7;
    }

    public static uint Another()
    {
        uint x = X(), n = N();
        uint t = (n & 128) != 0 ? x + n : n ^ x;
        return t - n;
    }

    public static uint Truncated()
    {
        uint x = X(), n = N();
        uint t = ((byte)x & 1) != 0 ? x + n : x | n;
        return t - x;
    }

    public static uint SameOther()
    {
        uint x = X(), n = N();
        uint t = (x & 0x80000) == 0 ? x + n : x ^ n;
        return t ^ n;
    }

    public static uint OtherOrder()
    {
        uint x = X(), n = N();
        uint t = (x & 0x400) != 0 ? x + n : x ^ n;
        return x - t;
    }

    public static uint LongMask()
    {
        uint x = X(), n = N();
        uint t = (x & 0x40000001) != 0 ? x + n : x | n;
        return t + n;
    }

    public static uint NextRead()
    {
        uint n = N(), x = X();
        uint t = (x & 2) != 0 ? x + n : x ^ n;
        return t + 1;
    }

    public static uint DeadSource()
    {
        uint x = X(), n = N();
        uint t = (x & 2) != 0 ? n + 4 : n ^ 7;
        return t + 7;
    }

    public static uint KeepMask()
    {
        uint x = X(), n = N();
        uint t = (x & 1) == 0 ? x + n : x ^ n;
        return t + (x & 1);
    }

    public static uint Different()
    {
        uint x = X(), n = N();
        uint t = (x & 1) == 0 ? x + n : x ^ n;
        return t - (n + 1);
    }

    public static uint CondOnly()
    {
        uint x = X(), n = N();
        uint t = (x & 1) != 0 ? 1u : 7u;
        return t + n;
    }

    public static uint Shared()
    {
        uint x = X(), n = N();
        uint t = (x & 1) != 0 ? x + n : x ^ n;
        return t - x + n;
    }

    public static uint WithAdd()
    {
        uint x = X(), n = N();
        uint t = (x & 32) == 0 ? x + n : (n + x) ^ 7;
        return t - n;
    }
}
