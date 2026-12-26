/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kValueFlowTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0xffffu, 1, 65536u)]
    [InlineData(0x1234ffffu, 8, 65543u)]
    [InlineData(0x1234ffffu, 37, 65572u)]
    [InlineData(0xffff0000u, 7, 7u)]
    public void MaskedAdditionPreservesCarry(uint input, int amount, uint expected)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0281); a.EmitLong(65535);
        a.EmitWord((ushort)(0x7000 | amount));
        a.EmitWord(0xD081);
        a.EmitWord(0x7200);
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var bus = new TestBus(0x81000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.D[1] = input;
        for (int j = 0; j < 20 && cpu.State.ProgramCounter != 0x1000; j++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[0]);
    }

    [Theory]
    [InlineData(0x10004u, 3, false, true)]
    [InlineData(0x10000u, 3, false, false)]
    [InlineData(0x10004u, 3, true, false)]
    [InlineData(0x10004u, -1, false, true)]
    [InlineData(0x1ffffu, -1, false, false)]
    public void WordSubtractionRequiresStableUpperBitsAndDeadFlags(uint left, int right, bool liveFlags, bool narrow)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x203C); a.EmitLong(left);
        a.EmitWord((ushort)(0x7200 | (byte)right));
        a.EmitWord(0x9081);
        if (liveFlags)
            a.SetInstructionEffects(a.Offset, new(3, 0, 128, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Contains(code, op => op.Opcode == (narrow ? 0x9041 : 0x9081));
    }

    [Theory]
    [InlineData("dynamic", true)]
    [InlineData("relaxed", true)]
    [InlineData("constant", true)]
    [InlineData("entry", false)]
    [InlineData("other-cpu", true)]
    [InlineData("metadata", false)]
    public void RotationPreservesTheFirstTestAndActualIndex(string scenario, bool rotate)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        if (scenario == "constant") { a.EmitWord(0x0C82); a.EmitLong(7); }
        else a.EmitWord(0xB483); // CMP.L D3,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.Mark(scenario == "entry" ? "other" : "method:rotate:BB0001");
        a.EmitWord(0xD082); // ADD.L D2,D0
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.EmitWord(0x4E75);
        if (scenario == "metadata") { a.MarkDataStart(); a.EmitAddress("test", addend: 2); }
        if (scenario == "relaxed") a.RelaxBranches();
        int size = a.Offset;
        a.OptimizeForCpu(scenario == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(rotate, code.Any(op => (op.Opcode & 0xFF00) == 0x6D00 && op.TargetOffset < op.Offset));
        Assert.True(a.Offset <= size);
        var bytes = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        foreach (int limit in new[] { -1, 0, 1, 7, 45 })
        {
            var bus = new TestBus(0x81000);
            bytes.CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000, 0x80000);
            cpu.State.D[0] = 0;
            cpu.State.D[3] = unchecked((uint)limit);
            for (int j = 0; j < 500 && cpu.State.ProgramCounter != 0x1000; j++) cpu.ExecuteInstruction();
            int n = scenario == "constant" ? 7 : Math.Max(0, limit);
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal((uint)n, cpu.State.D[2]);
            Assert.Equal((uint)(n * (n - 1) / 2), cpu.State.D[0]);
        }
    }

    [Theory]
    [CpuBudget(26, 2498, 28, 462, 24, 327, 24, 327, nameof(ValueFlowFixture.Dynamic))]
    [CpuBudget(16, 72, 16, 15, 16, 6, 16, 6, nameof(ValueFlowFixture.Index))]
    [CpuBudget(12, 62, 12, 13, 12, 5, 12, 5, nameof(ValueFlowFixture.MaskIndex))]
    [CpuBudget(22, 84, 22, 18, 22, 7, 22, 7, nameof(ValueFlowFixture.MergeIndex))]
    [CpuBudget(12, 64, 12, 13, 12, 4, 12, 4, nameof(ValueFlowFixture.PermuteBytes))]
    [CpuBudget(14, 70, 14, 14, 14, 6, 14, 6, nameof(ValueFlowFixture.MaskBytes))]
    [CpuBudget(14, 64, 14, 14, 14, 6, 14, 6, nameof(ValueFlowFixture.ShortPermutation))]
    [CpuBudget(14, 52, 14, 11, 14, 5, 14, 5, nameof(ValueFlowFixture.MergePair))]
    [CpuBudget(24, 76, 24, 17, 24, 9, 24, 9, nameof(ValueFlowFixture.Truncated))]
    [CpuBudget(24, 76, 24, 17, 26, 9, 26, 9, nameof(ValueFlowFixture.Bounded))]
    [CpuBudget(24, 84, 24, 17, 24, 8, 24, 8, nameof(ValueFlowFixture.Repeated))]
    [CpuBudget(26, 92, 28, 18, 26, 9, 26, 9, nameof(ValueFlowFixture.Join))]
    public void CompiledCodeMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ValueFlowFixture).Assembly.Location,
            EntryPoint = typeof(ValueFlowFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(a);
        output.WriteLine(a.RenderAssembly(cpuTarget));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        foreach (uint seed in new uint[] { 64, 0, 1, 7, 63, 65, 127, 255, 0x7fff, 0xffff, 0x10000, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            uint x = entry == nameof(ValueFlowFixture.Dynamic) ? seed & 255 : seed;
            uint y = unchecked(seed * 0x23456789 + 0x98765432);
            bus.WriteLong(0x2000, x);
            bus.WriteLong(0x2004, y);
            uint expected = 0;
            unchecked
            {
                if (entry == nameof(ValueFlowFixture.Dynamic))
                    for (uint j = 0; j < x; j++) expected += j ^ y;
                if (entry == nameof(ValueFlowFixture.Index))
                    for (uint j = 0; j < 64; j++) expected += j ^ x;
                if (entry == nameof(ValueFlowFixture.MaskIndex))
                    for (uint j = 0; j < 64; j++) expected += j & x;
                if (entry == nameof(ValueFlowFixture.MergeIndex))
                {
                    expected = 9;
                    for (uint j = 0; j < 32; j++) expected += j | x;
                }
                if (entry == nameof(ValueFlowFixture.PermuteBytes))
                {
                    expected = 13;
                    for (uint j = 0; j < 256; j++) expected += j ^ x;
                }
                if (entry == nameof(ValueFlowFixture.MaskBytes))
                {
                    expected = 1;
                    for (uint j = 0; j < 256; j++) expected += j & x;
                }
                if (entry == nameof(ValueFlowFixture.ShortPermutation))
                    for (uint j = 0; j < 4; j++) expected += j ^ x;
                if (entry == nameof(ValueFlowFixture.MergePair))
                    for (uint j = 0; j < 2; j++) expected += j | x;
                if (entry == nameof(ValueFlowFixture.Truncated)) expected = (ushort)(((x + y) ^ 0x4321) - x);
                if (entry == nameof(ValueFlowFixture.Bounded)) expected = (x & 255) + (y & 255) + 37;
                if (entry == nameof(ValueFlowFixture.Repeated)) expected = (x + 37 < y ? y : x) ^ (x + 37);
                if (entry == nameof(ValueFlowFixture.Join)) expected = ((x & 1) == 0 ? (x + y) ^ 7 : x + y) + (x + y);
            }
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            if (seed == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange(image.Code.Length, 1, maxBytes);
                Assert.InRange(cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
}

public static class ValueFlowFixture
{
    public static uint Dynamic()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        uint sum = 0;
        for (uint i = 0; i < x; i++) sum += i ^ y;
        return sum;
    }

    public static uint Index()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (uint i = 0; i < 64; i++) sum += i ^ x;
        return sum;
    }

    public static uint MaskIndex()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (uint i = 0; i < 64; i++) sum += i & x;
        return sum;
    }

    public static uint MergeIndex()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 9;
        for (uint i = 0; i < 32; i++) sum += i | x;
        return sum;
    }

    public static uint PermuteBytes()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 13;
        for (uint i = 0; i < 256; i++) sum += i ^ x;
        return sum;
    }

    public static uint MaskBytes()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 1;
        for (uint i = 0; i < 256; i++) sum += i & x;
        return sum;
    }

    public static uint ShortPermutation()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (uint i = 0; i < 4; i++) sum += i ^ x;
        return sum;
    }

    public static uint MergePair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (uint i = 0; i < 2; i++) sum += i | x;
        return sum;
    }

    public static uint Truncated()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        return unchecked((ushort)(((x + y) ^ 0x4321) - x));
    }

    public static uint Bounded()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        return (x & 255) + (y & 255) + 37;
    }

    public static uint Repeated()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        return (x + 37 < y ? y : x) ^ (x + 37);
    }

    public static uint Join()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        uint z;
        if ((x & 1) == 0) z = (x + y) ^ 7;
        else z = x + y;
        return z + (x + y);
    }
}
