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

public sealed class M68kCallFlowTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(36, 186, 36, 42, 36, 15, 36, 15, nameof(CallFlowFixture.Keep))]
    [CpuBudget(38, 174, 38, 39, 38, 15, 38, 15, nameof(CallFlowFixture.Sink))]
    [CpuBudget(40, 984, 40, 195, 40, 110, 40, 110, nameof(CallFlowFixture.Sum))]
    [CpuBudget(46, 232, 48, 54, 46, 22, 46, 22, nameof(CallFlowFixture.Swap))]
    [CpuBudget(48, 2932, 48, 618, 48, 272, 48, 272, nameof(CallFlowFixture.NonTail))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(CallFlowFixture).Assembly.Location,
            EntryPoint = typeof(CallFlowFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name is nameof(CallFlowFixture.NonTail) or
            nameof(CallFlowFixture.Swap) or nameof(CallFlowFixture.Sum) ? 4 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 2, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(CallFlowFixture.Keep) => y ^ ~x,
                nameof(CallFlowFixture.Sink) => ((x & 1) != 0 ? x ^ y : x + y) + 7,
                nameof(CallFlowFixture.Sum) => x + y * (y + 1) / 2,
                nameof(CallFlowFixture.Swap) => (y & 1) == 0 ? x : ~x,
                _ => x + y
            };
            Check((int)x, (int)y, expected);
        }
        if (name == nameof(CallFlowFixture.Swap))
        {
            // The original tail count is a full unsigned longword.
            foreach (uint n in new uint[] { 0x10000, 0x10001, 0x80000000, uint.MaxValue })
                Check(51, unchecked((int)n), (n & 1) == 0 ? 51u : ~51u);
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
            uint low = 0x18000;
            int steps = name == nameof(CallFlowFixture.Swap) ? 128 : 2500 + 80 * n;
            for (int k = 0; k < steps && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            if (name is nameof(CallFlowFixture.Sum) or nameof(CallFlowFixture.Swap))
                Assert.Equal(0x17FFCu, low); // only the return address of X or Y
            if (name == nameof(CallFlowFixture.NonTail) && n == 32)
                Assert.True(low < 0x17FF0u);
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class CallFlowFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    public static uint Keep() => Across(X(), Y());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Across(uint x, uint y) => y ^ Complement(x);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Complement(uint x) => ~x;

    public static uint Sink()
    {
        uint x = X(), y = Y();
        uint a;
        if ((x & 1) != 0) a = (x ^ y) + 7;
        else a = (x + y) + 7;
        return a ^ 0u;
    }

    public static uint Sum() => Accumulate(Y(), X());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Accumulate(uint n, uint sum) => n == 0 ? sum : Accumulate(n - 1, sum + n);

    public static uint Swap() => Exchange(Y(), X(), ~X());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Exchange(uint n, uint a, uint b) => n == 0 ? a : Exchange(n - 1, b, a);

    public static uint NonTail() => Count(Y(), X());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Count(uint n, uint x) => n == 0 ? x : Count(n - 1, x) + 1;
}
