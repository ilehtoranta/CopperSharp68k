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
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Flag))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(LastValueFixture.Set))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(LastValueFixture.Clear))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Change))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Select))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Reverse))]
    [CpuBudget(18, 52, 18, 12, 18, 4, 18, 4, nameof(LastValueFixture.Big))]
    [CpuBudget(18, 66, 18, 15, 18, 6, 18, 6, nameof(LastValueFixture.ConstantInput))]
    [CpuBudget(14, 48, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Last))]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, nameof(LastValueFixture.Previous))]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, nameof(LastValueFixture.LastPlusOne))]
    [CpuBudget(12, 46, 12, 11, 12, 4, 12, 4, nameof(LastValueFixture.LastPlus))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(LastValueFixture.FromOne))]
    [CpuBudget(20, 632, 20, 141, 20, 86, 20, 86, nameof(LastValueFixture.OtherStep))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.Signed))]
    [CpuBudget(20, 1244, 20, 277, 20, 171, 20, 171, nameof(LastValueFixture.Inclusive))]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, nameof(LastValueFixture.Counter))]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, nameof(LastValueFixture.Toggle))]
    [CpuBudget(18, 1130, 22, 236, 18, 100, 18, 100, nameof(LastValueFixture.Reads))]
    [CpuBudget(12, 46, 12, 11, 12, 5, 12, 5, nameof(LastValueFixture.ChangingBound))]
    [CpuBudget(28, 1240, 30, 244, 28, 169, 28, 169, nameof(LastValueFixture.SecondOutput))]
    [CpuBudget(14, 54, 14, 12, 14, 6, 14, 6, nameof(LastValueFixture.MaySkip))]
    [CpuBudget(18, 64, 18, 14, 18, 6, 18, 6, nameof(LastValueFixture.Keep))]
    [CpuBudget(16, 52, 16, 11, 16, 5, 16, 5, nameof(LastValueFixture.Arith))]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, nameof(LastValueFixture.Always))]
    [CpuBudget(12, 52, 12, 10, 12, 5, 12, 5, nameof(LastValueFixture.Dec))]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, nameof(LastValueFixture.Inc))]
    [CpuBudget(12, 52, 12, 10, 12, 5, 12, 5, nameof(LastValueFixture.Prod3))]
    [CpuBudget(12, 58, 12, 13, 12, 5, 12, 5, nameof(LastValueFixture.Prod7))]
    [CpuBudget(12, 58, 12, 13, 12, 5, 12, 5, nameof(LastValueFixture.Prod9))]
    [CpuBudget(14, 70, 14, 15, 14, 5, 14, 5, nameof(LastValueFixture.Prod8X))]
    [CpuBudget(16, 72, 16, 13, 16, 6, 16, 6, nameof(LastValueFixture.Prod3X))]
    [CpuBudget(8, 56, 8, 11, 8, 3, 8, 3, nameof(LastValueFixture.Prod256))]
    [CpuBudget(20, 80, 20, 17, 20, 8, 20, 8, nameof(LastValueFixture.Prod11))]
    [CpuBudget(16, 68, 16, 13, 16, 6, 16, 6, nameof(LastValueFixture.ToggleOne))]
    [CpuBudget(16, 58, 16, 13, 16, 7, 16, 7, nameof(LastValueFixture.ToggleEven))]
    [CpuBudget(12, 54, 10, 12, 10, 4, 10, 4, nameof(LastValueFixture.ToggleSign))]
    [CpuBudget(18, 58, 18, 13, 18, 6, 18, 6, nameof(LastValueFixture.ToggleSeed))]
    [CpuBudget(16, 58, 16, 13, 16, 7, 16, 7, nameof(LastValueFixture.ToggleMask))]
    [CpuBudget(22, 894, 24, 175, 14, 4, 14, 4, nameof(LastValueFixture.AccX))]
    [CpuBudget(12, 46, 12, 11, 12, 4, 12, 4, nameof(LastValueFixture.PlusOneSigned))]
    [CpuBudget(14, 52, 14, 11, 14, 5, 14, 5, nameof(LastValueFixture.DecSigned))]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, nameof(LastValueFixture.EqEnd))]
    [CpuBudget(16, 56, 16, 12, 16, 5, 16, 5, nameof(LastValueFixture.NearStart))]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, nameof(LastValueFixture.DeadGuard))]
    [CpuBudget(20, 1134, 24, 237, 20, 101, 20, 101, nameof(LastValueFixture.ReadMore))]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, nameof(LastValueFixture.AndMask))]
    [CpuBudget(22, 72, 22, 15, 22, 7, 22, 7, nameof(LastValueFixture.OrMask))]
    public void CompiledLastValues(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LastValueFixture).Assembly.Location,
            EntryPoint = typeof(LastValueFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        bool repeated = name is nameof(LastValueFixture.Reads) or nameof(LastValueFixture.ReadMore) or
            nameof(LastValueFixture.Inclusive) or
            nameof(LastValueFixture.OtherStep) or nameof(LastValueFixture.SecondOutput) ||
            name == nameof(LastValueFixture.AccX) && model is M68kCpuModel.M68000 or M68kCpuModel.M68020;
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        foreach (uint x in new uint[] { 0, 1, 7, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint n in new uint[] { 0, 1, 2, 3, 5, 15, 32 })
            Check(x, n);
        if (!repeated)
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
                nameof(LastValueFixture.Flag) => n == 0 ? 3u : 7u,
                nameof(LastValueFixture.Set) => n == 0 ? 0u : 9u,
                nameof(LastValueFixture.Clear) => n == 0 ? 17u : 0u,
                nameof(LastValueFixture.Change) => n == 0 ? 13u : 111u,
                nameof(LastValueFixture.Select) => n != 0 ? 3u : 7u,
                nameof(LastValueFixture.Reverse) => n == 0 ? 111u : 55u,
                nameof(LastValueFixture.Big) => n == 0 ? 0u : 0xDEADBEEFu,
                nameof(LastValueFixture.ConstantInput) => n == 0 ? 0u : x,
                nameof(LastValueFixture.Last) => n == 0 ? 0u : n - 1,
                nameof(LastValueFixture.Previous) => n == 0 ? uint.MaxValue : n - 1,
                nameof(LastValueFixture.LastPlusOne) => n,
                nameof(LastValueFixture.LastPlus) => n == 0 ? 7u : n,
                nameof(LastValueFixture.FromOne) => n <= 1 ? 0u : 11u,
                nameof(LastValueFixture.OtherStep) => n == 0 ? 0u : 22u,
                nameof(LastValueFixture.Signed) => (int)n <= 0 ? 3u : 31u,
                nameof(LastValueFixture.Inclusive) => 44u,
                nameof(LastValueFixture.Counter) => 5 * n,
                nameof(LastValueFixture.Toggle) => n & 1,
                nameof(LastValueFixture.Reads) => n == 0 ? 0u : 1u,
                nameof(LastValueFixture.ChangingBound) => n == 0 ? 0u : 5u,
                nameof(LastValueFixture.SecondOutput) => (n == 0 ? 0u : 9u) + x + n * (n - 1) / 2,
                nameof(LastValueFixture.MaySkip) => n < 2 ? 0u : 13u,
                nameof(LastValueFixture.Keep) => n == 0 ? x : 0u,
                nameof(LastValueFixture.Arith) => n == 0 ? 0u : n + 30,
                nameof(LastValueFixture.Always) => 3u,
                nameof(LastValueFixture.Dec) => 7u - 2 * n,
                nameof(LastValueFixture.Inc) => n,
                nameof(LastValueFixture.Prod3) => n * 3,
                nameof(LastValueFixture.Prod7) => n * 7,
                nameof(LastValueFixture.Prod9) => n * 9,
                nameof(LastValueFixture.Prod8X) => x + n * 8,
                nameof(LastValueFixture.Prod3X) => x + n * 3,
                nameof(LastValueFixture.Prod256) => n * 256,
                nameof(LastValueFixture.Prod11) => n * 11,
                nameof(LastValueFixture.ToggleOne) => x ^ (n & 1),
                nameof(LastValueFixture.ToggleEven) => (n & 1) * 16,
                nameof(LastValueFixture.ToggleSign) => n << 31,
                nameof(LastValueFixture.ToggleSeed) => 7u ^ ((n & 1) * 4),
                nameof(LastValueFixture.ToggleMask) => (n & 1) * 7,
                nameof(LastValueFixture.AccX) => n * x,
                nameof(LastValueFixture.PlusOneSigned) => (int)n <= 0 ? 0u : n,
                nameof(LastValueFixture.DecSigned) => (int)n <= 0 ? 3u : 3u - n,
                nameof(LastValueFixture.EqEnd) => n,
                nameof(LastValueFixture.NearStart) => n <= 8 ? 4u : n - 1,
                nameof(LastValueFixture.DeadGuard) => n == 0 ? uint.MaxValue : 1u,
                nameof(LastValueFixture.ReadMore) => n == 0 ? 0u : 5u,
                nameof(LastValueFixture.AndMask) => n == 0 ? x : x & 255,
                nameof(LastValueFixture.OrMask) => n == 0 ? x : x | 7,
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
            bool readsX = name is nameof(LastValueFixture.AccX) or nameof(LastValueFixture.AndMask) or
                nameof(LastValueFixture.ConstantInput) or nameof(LastValueFixture.Keep) or
                nameof(LastValueFixture.OrMask) or nameof(LastValueFixture.Prod3X) or
                nameof(LastValueFixture.Prod8X) or nameof(LastValueFixture.SecondOutput) or
                nameof(LastValueFixture.ToggleOne);
            int extra = name is nameof(LastValueFixture.Reads) or nameof(LastValueFixture.ReadMore) ? (int)n : 0;
            Assert.Equal((readsX ? 2 : 1) + extra, bus.Accesses.Count);
            Assert.Equal((0x3044u, 4, false), bus.Accesses[0]);
            if (readsX) Assert.Equal((0x3040u, 4, false), bus.Accesses[1]);
            for (int i = 1; i <= extra; i++) Assert.Equal((0x3048u, 4, false), bus.Accesses[i]);
        }
    }
}

public static class LastValueFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint N() => APTR.ReadUInt32((APTR)0x3044, 0);

    public static uint Flag()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = 1;
        return value == 0 ? 3u : 7u;
    }

    public static uint Set()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = 9;
        return value;
    }

    public static uint Clear()
    {
        uint n = N(), value = 17;
        for (uint i = 0; i < n; i++) value = 0;
        return value;
    }

    public static uint Change()
    {
        uint n = N(), value = 13;
        for (uint i = 0; i < n; i++) value = 111;
        return value;
    }

    public static uint Select()
    {
        uint n = N(), value = 1;
        for (uint i = 0; i < n; i++) value = 0;
        return value == 0 ? 3u : 7u;
    }

    public static uint Reverse()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = 1;
        return value != 0 ? 55u : 111u;
    }

    public static uint Big()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = 0xDEADBEEF;
        return value;
    }

    public static uint ConstantInput()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++) value = x;
        return value;
    }

    public static uint Last()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = i;
        return value;
    }

    public static uint Previous()
    {
        uint n = N(), value = uint.MaxValue;
        for (uint i = 0; i < n; i++) value = i;
        return value;
    }

    public static uint LastPlusOne()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = i + 1;
        return value;
    }

    public static uint LastPlus()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++) value = i + 1;
        return value;
    }

    public static uint FromOne()
    {
        uint n = N(), value = 0;
        for (uint i = 1; i < n; i++) value = 11;
        return value;
    }

    public static uint OtherStep()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i += 2) value = 22;
        return value;
    }

    public static uint Signed()
    {
        uint n = N(), value = 3;
        for (uint i = 0; (int)i < (int)n; i++) value = 31;
        return value;
    }

    public static uint Inclusive()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i <= n; i++) value = 44;
        return value;
    }

    public static uint Counter()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 5;
        return value;
    }

    public static uint Toggle()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value ^= 1;
        return value;
    }

    public static uint Reads()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = APTR.ReadUInt32((APTR)0x3048, 0);
        return value;
    }

    public static uint ChangingBound()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) { value = 5; n--; }
        return value;
    }

    public static uint SecondOutput()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++) { value = 9; x += i; }
        return value + x;
    }

    public static uint MaySkip()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) if ((i & 1) != 0) value = 13;
        return value;
    }

    public static uint Keep()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value = 0;
        return value;
    }

    public static uint Arith()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value = i + 31;
        return value;
    }

    public static uint Always()
    {
        uint n = N(), value = 3;
        for (uint i = 0; i < n; i++) value = 3;
        return value;
    }

    public static uint Dec()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++) value -= 2;
        return value;
    }

    public static uint Inc()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 1;
        return value;
    }

    public static uint Prod3()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 3;
        return value;
    }

    public static uint Prod7()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 7;
        return value;
    }

    public static uint Prod9()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 9;
        return value;
    }

    public static uint Prod8X()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value += 8;
        return value;
    }

    public static uint Prod3X()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value += 3;
        return value;
    }

    public static uint Prod256()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 256;
        return value;
    }

    public static uint Prod11()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value += 11;
        return value;
    }

    public static uint ToggleOne()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value ^= 1;
        return value;
    }

    public static uint ToggleEven()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value ^= 16;
        return value;
    }

    public static uint ToggleSign()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value ^= 0x80000000;
        return value;
    }

    public static uint ToggleSeed()
    {
        uint n = N(), value = 7;
        for (uint i = 0; i < n; i++) value ^= 4;
        return value;
    }

    public static uint ToggleMask()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) value ^= 7;
        return value;
    }

    public static uint AccX()
    {
        uint n = N(), x = X(), value = 0;
        for (uint i = 0; i < n; i++) value += x;
        return value;
    }

    public static uint PlusOneSigned()
    {
        uint n = N(), value = 0;
        for (uint i = 0; (int)i < (int)n; i++) value = i + 1;
        return value;
    }

    public static uint DecSigned()
    {
        uint n = N(), value = 3;
        for (uint i = 0; (int)i < (int)n; i++) value -= 1;
        return value;
    }

    public static uint EqEnd()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i != n; i++) value = i + 1;
        return value;
    }

    public static uint NearStart()
    {
        uint n = N(), value = 4;
        for (uint i = 8; i < n; i++) value = i;
        return value;
    }

    public static uint DeadGuard()
    {
        uint n = N(), value = uint.MaxValue;
        for (uint i = 0; i < n; i++) value = 1;
        return value;
    }

    public static uint ReadMore()
    {
        uint n = N(), value = 0;
        for (uint i = 0; i < n; i++) { value = APTR.ReadUInt32((APTR)0x3048, 0); value = 5; }
        return value;
    }

    public static uint AndMask()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value &= 0xff;
        return value;
    }

    public static uint OrMask()
    {
        uint n = N(), x = X(), value = x;
        for (uint i = 0; i < n; i++) value |= 7;
        return value;
    }
}
