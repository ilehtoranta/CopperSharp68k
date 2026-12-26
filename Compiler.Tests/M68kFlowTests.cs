/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFlowTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("plain", true)]
    [InlineData("call", false)]
    [InlineData("volatile", false)]
    [InlineData("checked", false)]
    [InlineData("low-pressure", false)]
    [InlineData("still-spills", false)]
    public void ReductionSchedulingPreservesReadOrderAndRejectsUnsafeMoves(string variant, bool scheduled)
    {
        var f = new M68kMachineFunction("ordered", 0);
        var block = new M68kMachineBlock(0, 0);
        f.Blocks.Add(block);
        int Scalar() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        int n = variant == "low-pressure" ? 3 : 12;
        var samples = new int[n];
        var reads = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int addr = Scalar();
            samples[i] = Scalar();
            block.Instructions.Add(f.CreateInstruction(Op.Constant, i, definitions: [addr],
                constantValue: M68kMachineConstant.Int32(0x3000 + 4 * i)));
            var mode = M68kMachineMemoryEffect.Read;
            if (variant == "volatile" && i == n - 1) mode |= M68kMachineMemoryEffect.Volatile;
            var read = f.CreateInstruction(Op.Call, i, [addr], [samples[i]], memoryEffect: mode,
                isSafepoint: true, mayThrow: true) with { AllowsAddressRegisterResult = variant != "call" || i != n - 1 };
            block.Instructions.Add(read);
            reads.Add(read.Id);
        }
        // Keep the remaining inputs live until the last read in the
        // rollback case, even after moving the first pair of operations.
        if (variant == "still-spills") (samples[2], samples[^1]) = (samples[^1], samples[2]);
        int acc = samples[0];
        for (int i = 1; i < n; i++)
        {
            int sum = Scalar(), next = Scalar();
            block.Instructions.Add(f.CreateInstruction(Op.Add, n + i, [acc, samples[i]], [sum],
                mayThrow: variant == "checked" && i == 2));
            block.Instructions.Add(f.CreateInstruction(Op.Xor, n + i, [sum, samples[i]], [next]));
            acc = next;
        }
        block.Instructions.Add(f.CreateInstruction(Op.Return, n * 2, [acc]));
        var compiled = M68kRegisterAllocatorPipeline.Run(f);
        M68kMachineIrVerifier.Verify(f);
        var code = block.Instructions;
        Assert.Equal(reads, code.Where(op => op.Operation == Op.Call).Select(op => op.Id));
        Assert.Equal(scheduled, code.FindIndex(op => op.Operation == Op.Add) <
            code.FindLastIndex(op => op.Operation == Op.Call));
        if (scheduled || variant == "low-pressure") Assert.Equal(0, compiled.Statistics.SpilledValues);
        else Assert.True(compiled.Statistics.SpilledValues > 0);
    }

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
    [CpuBudget(34, 1168, 40, 208, 34, 161, 34, 161, nameof(FlowFixture.Loop))]
    [CpuBudget(78, 320, 78, 52, 78, 29, 78, 29, nameof(FlowFixture.Pressure))]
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
        M68kBudgetChecks.AssertAllocation(image);
        if (name == nameof(FlowFixture.Pressure))
        {
            var a = new M68kAssembler();
            for (int i = 0; i < image.Code.Length; i += 2)
                a.EmitWord((ushort)(image.Code[i] << 8 | image.Code[i + 1]));
            M68kBudgetChecks.AssertStackFree(a);
            // Preserve all ten ordered reads. Only register arithmetic
            // may move between them, even though no values spill.
            var reads = a.GetInstructionStream().Where(op => (op.Opcode & 0xF1FF) == 0x2038);
            Assert.Equal(Enumerable.Range(0, 10).Select(k => (ushort)(0x3000 + 4 * k)),
                reads.Select(op => op.ExtensionWord));
        }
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
        if (name == nameof(FlowFixture.Pressure))
        {
            uint state = 0xD150B3C9;
            for (int i = 0; i < 64; i++)
            {
                uint expected = 0;
                for (uint k = 0; k < 10; k++)
                {
                    state = unchecked(state * 1664525u + 1013904223u);
                    bus.WriteLong(0x3000 + k * 4, state);
                    expected = k == 0 ? state : unchecked(expected + state) ^ state;
                }
                Check(0, 0, expected);
            }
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
