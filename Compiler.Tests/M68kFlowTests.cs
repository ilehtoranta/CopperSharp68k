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

public sealed class M68kFlowTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void ScalarSpillUsesSeparateRegisterSegmentsAcrossCalls(bool call, int loads)
    {
        var f = new M68kMachineFunction("split", 0);
        var block = new M68kMachineBlock(0, 0);
        f.Blocks.Add(block);
        int Scalar() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        int x = Scalar(), y = Scalar();
        block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
        block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [y], argumentIndex: 1));
        for (int i = 0; i < 4; i++)
        {
            if (call && i == 2) block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Call, 1));
            int next = Scalar();
            block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Add, 2, uses: [y, x], definitions: [next]));
            y = next;
        }
        block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 3, uses: [y]));
        var live = M68kLivenessAnalysis.Analyze(f);
        var layout = M68kSpillSlotAllocator.Allocate(f, M68kInterferenceBuilder.Build(f, live), new HashSet<int> { x });
        M68kSpillRewriter.Rewrite(f, layout, M68kLivenessAnalysis.AnalyzeInstructions(f, live));
        M68kMachineIrVerifier.Verify(f);
        Assert.Equal(loads, block.Instructions.Count(i => i.Operation == M68kMachineOperation.SpillLoad));
        Assert.Equal(loads, block.Instructions.Where(i => i.Operation == M68kMachineOperation.Add)
            .Select(i => i.Uses[1]).Distinct().Count());
    }

    [Theory]
    [CpuBudget(36, 1172, 42, 209, 38, 163, 38, 163, nameof(FlowFixture.Loop))]
    [CpuBudget(126, 520, 126, 93, 126, 45, 126, 45, nameof(FlowFixture.Pressure))]
    [CpuBudget(30, 110, 30, 23, 30, 11, 30, 11, nameof(FlowFixture.Diamond))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(FlowFixture).Assembly.Location,
            EntryPoint = typeof(FlowFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 13, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 6, 17 })
        {
            uint expected = 0;
            if (name == nameof(FlowFixture.Loop))
                for (uint k = 0; k < y; k++) expected ^= (x + k) * 3;
            else if (name == nameof(FlowFixture.Diamond))
                expected = ((x & 1) != 0 ? (x + y) ^ x : y | x) ^ (x + y);
            else
            {
                for (uint k = 0; k < 10; k++) bus.WriteLong(0x3000 + k * 4, x + k);
                expected = x;
                for (uint k = 1; k < 10; k++) expected = (expected + (x + k)) ^ (x + k);
            }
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
            for (int k = 0; k < 2500 + 80 * n && cpu.State.ProgramCounter != 0x1000; k++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class FlowFixture
{
    public static uint Loop()
    {
        uint x = APTR.ReadUInt32((APTR)0x2008, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        uint sum = 0;
        for (uint i = 0; i < y; i++)
        {
            uint t = x + i;
            sum ^= t + t + t;
        }
        return sum;
    }

    public static uint Pressure()
    {
        uint a = APTR.ReadUInt32((APTR)0x3000, 0), b = APTR.ReadUInt32((APTR)0x3004, 0);
        uint c = APTR.ReadUInt32((APTR)0x3008, 0), d = APTR.ReadUInt32((APTR)0x300C, 0);
        uint e = APTR.ReadUInt32((APTR)0x3010, 0), f = APTR.ReadUInt32((APTR)0x3014, 0);
        uint g = APTR.ReadUInt32((APTR)0x3018, 0), h = APTR.ReadUInt32((APTR)0x301C, 0);
        uint i = APTR.ReadUInt32((APTR)0x3020, 0), j = APTR.ReadUInt32((APTR)0x3024, 0);
        uint t = (a + b) ^ b;
        t = (t + c) ^ c;
        t = (t + d) ^ d;
        t = (t + e) ^ e;
        t = (t + f) ^ f;
        t = (t + g) ^ g;
        t = (t + h) ^ h;
        t = (t + i) ^ i;
        return (t + j) ^ j;
    }

    public static uint Diamond()
    {
        uint x = APTR.ReadUInt32((APTR)0x2008, 0), y = APTR.ReadUInt32((APTR)0x2004, 0);
        uint t = (x & 1) != 0 ? (x + y) ^ x : y | x;
        return t ^ (x + y);
    }
}
