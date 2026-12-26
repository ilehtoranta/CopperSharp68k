/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kThroughputTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("plain", 8, true)]
    [InlineData("plain", 4, false)]
    [InlineData("call", 8, false)]
    [InlineData("volatile", 8, false)]
    [InlineData("checked", 8, false)]
    [InlineData("other-cpu", 8, true)]
    public void SchedulingReducesPeakWithinPureRegions(string scenario, int count, bool schedule)
    {
        var f = new M68kMachineFunction("pressure", 0);
        var block = new M68kMachineBlock(0, 0);
        f.Blocks.Add(block);
        int Value() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        var code = block.Instructions;
        int x = Value();
        code.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
        var inputs = new int[count];
        for (int i = 0; i < count; i++)
        {
            int literal = Value();
            inputs[i] = Value();
            code.Add(f.CreateInstruction(M68kMachineOperation.Constant, code.Count, definitions: [literal],
                constantValue: M68kMachineConstant.Int32(i + 10)));
            code.Add(f.CreateInstruction(M68kMachineOperation.Add, code.Count, uses: [x, literal], definitions: [inputs[i]]));
        }
        if (scenario == "call") code.Add(f.CreateInstruction(M68kMachineOperation.Call, code.Count));
        if (scenario == "volatile") code.Add(f.CreateInstruction(M68kMachineOperation.Store, code.Count, uses: [x],
            memoryEffect: M68kMachineMemoryEffect.Write | M68kMachineMemoryEffect.Volatile));
        int sum = inputs[0];
        for (int i = 1; i < count; i++)
        {
            int next = Value();
            code.Add(f.CreateInstruction(M68kMachineOperation.Add, code.Count, uses: [sum, inputs[i]], definitions: [next],
                sourceInstruction: new CilInstruction(code.Count, scenario == "checked" ? OpCodes.Add_Ovf : OpCodes.Add, null, code.Count + 1)));
            sum = next;
        }
        code.Add(f.CreateInstruction(M68kMachineOperation.Return, code.Count, uses: [sum]));
        var ids = code.Select(i => i.Id).ToArray();
        int Peak() => M68kLivenessAnalysis.AnalyzeInstructions(f, M68kLivenessAnalysis.Analyze(f))
            .LiveBefore.Values.Max(live => live.Count);
        int peak = Peak();
        M68kMachineArithmeticOptimizer.Run(f, scenario == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(ids.Order(), code.Select(i => i.Id).Order());
        if (schedule) Assert.True(Peak() < peak);
        else Assert.Equal(ids, code.Select(i => i.Id));
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("checked", false)]
    [InlineData("shared", false)]
    [InlineData("flags", false)]
    [InlineData("barrier", false)]
    [InlineData("other-cpu", true)]
    public void ReassociationRequiresPrivateUncheckedIntegers(string scenario, bool fold)
    {
        var f = new M68kMachineFunction("offsets", 0);
        var block = new M68kMachineBlock(0, 0);
        f.Blocks.Add(block);
        int Value() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        int x = Value(), a = Value(), b = Value(), sum = Value(), result = Value();
        var code = block.Instructions;
        code.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
        code.Add(f.CreateInstruction(M68kMachineOperation.Constant, 1, definitions: [a], constantValue: M68kMachineConstant.Int32(12345)));
        code.Add(f.CreateInstruction(M68kMachineOperation.Add, 2, uses: [x, a], definitions: [sum],
            sourceInstruction: new CilInstruction(2, scenario == "checked" ? OpCodes.Add_Ovf : OpCodes.Add, null, 3),
            producesConditionCodes: scenario == "flags"));
        if (scenario == "barrier") code.Add(f.CreateInstruction(M68kMachineOperation.Call, 3));
        code.Add(f.CreateInstruction(M68kMachineOperation.Constant, 4, definitions: [b], constantValue: M68kMachineConstant.Int32(12341)));
        code.Add(f.CreateInstruction(M68kMachineOperation.Subtract, 5, uses: [sum, b], definitions: [result]));
        if (scenario == "shared")
        {
            int combined = Value();
            code.Add(f.CreateInstruction(M68kMachineOperation.Xor, 6, uses: [sum, result], definitions: [combined]));
            result = combined;
        }
        code.Add(f.CreateInstruction(M68kMachineOperation.Return, 7, uses: [result]));
        M68kMachineOptimizer.Run(f, scenario == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, code.Any(i => i.ConstantValue == M68kMachineConstant.Int32(4)));
        Assert.Equal(fold ? 1 : 2, code.Count(i => i.Operation is M68kMachineOperation.Add or M68kMachineOperation.Subtract));
    }

    [Theory]
    [InlineData(0xB308, 0)]
    [InlineData(0xB348, 0)]
    [InlineData(0xB388, 0)]
    [InlineData(0xB30F, 2)]
    [InlineData(0xBF8F, 8)]
    public void CmpmReadsAndAdvancesBothOperands(int word, int stackDelta)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)word);
        a.EmitWord(0x4E75);
        var flow = M68kInstructionDataflow.Analyze(a);
        Assert.True(flow.TryGetFacts(0, out var facts));
        var effects = facts.Effects;
        int addresses = (1 << (word & 7)) | (1 << (word >> 9 & 7));
        Assert.Equal(addresses, effects.UsesAddress);
        Assert.Equal(addresses, effects.DefinesAddress);
        Assert.Equal(0, effects.UsesData | effects.DefinesData);
        Assert.Equal(stackDelta, effects.StackDelta);
        Assert.Equal(M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, effects.WritesConditions);
        Assert.NotEqual(M68kMemorySet.None, effects.ReadsMemory);
        Assert.Equal(M68kMemorySet.None, effects.WritesMemory);
    }

    [Theory]
    [InlineData("equal", true)]
    [InlineData("ordered", false)]
    [InlineData("address-live", false)]
    [InlineData("index-live", true)]
    [InlineData("other-cpu", true)]
    [InlineData("extra-entry", false)]
    public void ComparisonNeedsDeadPointersAndEquality(string scenario, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:pair:BB0002");
        a.Mark("body");
        a.EmitWord(0x2044); a.EmitWord(0xD1C2); a.EmitWord(0x1210);
        if (scenario == "extra-entry") a.Mark("other");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2); a.EmitWord(0xB210);
        a.EmitBranch(scenario == "ordered" ? M68kCondition.Higher : M68kCondition.Equal, "found");
        a.EmitWord(0x5282);
        a.Mark("method:pair:BB0002");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.LessThan, "body");
        a.EmitWord(0x7000);
        Return();
        a.Mark("found");
        a.EmitWord(scenario switch { "address-live" => (ushort)0x2009, "index-live" => (ushort)0x2002, _ => (ushort)0x7001 });
        Return();
        a.OptimizeForCpu(scenario == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, a.RenderAssembly(M68kCpuTarget.M68000).Contains("cmpm.b"));

        void Return()
        {
            a.SetInstructionEffects(a.Offset, new(1, 0, 128, 128, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }

    [Theory]
    [CpuBudget(24, 1478, 24, 656, 24, 135, 24, 135, nameof(ThroughputFixture.Bytes), 1)]
    [CpuBudget(24, 1478, 24, 656, 24, 135, 24, 135, nameof(ThroughputFixture.Words), 2)]
    [CpuBudget(24, 1990, 24, 656, 24, 135, 24, 135, nameof(ThroughputFixture.Longs), 4)]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, nameof(ThroughputFixture.Offsets), 0)]
    [CpuBudget(14, 52, 14, 11, 14, 4, 14, 4, nameof(ThroughputFixture.Masks), 0)]
    [CpuBudget(10, 48, 10, 10, 10, 3, 10, 3, nameof(ThroughputFixture.Cancel), 0)]
    [CpuBudget(56, 200, 56, 33, 56, 26, 56, 26, nameof(ThroughputFixture.Pressure), 0)]
    public void CompiledCodeMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int width)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ThroughputFixture).Assembly.Location,
            EntryPoint = typeof(ThroughputFixture).FullName + "::" + entry, IncludedExportNames = [],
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
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        foreach (uint seed in new uint[] { 64, 0, 1, 31, 63, 65, 255, 0xffff, 0x10000, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            uint x = seed, y = unchecked(seed * 0x23456789 + 0x98765432);
            bus.WriteLong(0x2000, width == 0 ? x : 0x3000);
            bus.WriteLong(0x2004, width == 0 ? y : seed == 65 ? 0x3000u : 0x4000u);
            uint expected;
            unchecked
            {
                if (width > 0)
                {
                    for (int i = 0; i < width * 64; i++)
                        bus.Memory[0x3000 + i] = bus.Memory[0x4000 + i] = (byte)(i * 197 + seed);
                    if (seed < 64) bus.Memory[0x4000 + seed * width + width - 1] ^= 128;
                    expected = seed < 64 ? 0u : 1u;
                }
                else expected = entry switch
                {
                    nameof(ThroughputFixture.Offsets) => x + 4,
                    nameof(ThroughputFixture.Masks) => x & 0x00ff00ff,
                    nameof(ThroughputFixture.Cancel) => x,
                    nameof(ThroughputFixture.Pressure) => ((x + 13) ^ (y + 17)) + ((x + 19) ^ (y + 23)) +
                        ((x + 29) ^ (y + 31)) + ((x + 37) ^ (y + 41)),
                    _ => throw new InvalidOperationException()
                };
            }
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            if (width > 0)
            {
                uint advance = (uint)width * (seed < 64 ? seed + 1 : 64);
                Assert.Equal(0x3000 + advance, cpu.State.A[0]);
                Assert.Equal((seed == 65 ? 0x3000u : 0x4000u) + advance, cpu.State.A[1]);
            }
            if (seed == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
}

public static unsafe class ThroughputFixture
{
    public static uint Bytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }

    public static uint Words()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }

    public static uint Longs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }

    public static uint Offsets()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        return (x + 12345) - 12341;
    }

    public static uint Masks()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        return (x & 0x0fff00ff) & 0x00ffffff;
    }

    public static uint Cancel()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        return (x + y) - y;
    }

    public static uint Pressure()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        uint a = x + 13, b = y + 17, c = x + 19, d = y + 23;
        uint e = x + 29, f = y + 31, g = x + 37, h = y + 41;
        return (a ^ b) + (c ^ d) + (e ^ f) + (g ^ h);
    }
}
