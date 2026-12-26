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

public sealed class M68kLoopAndCallTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(18, 1836, 18, 586, 18, 132, 18, 132, nameof(LoopAndCallFixture.FixedField))]
    [CpuBudget(24, 3372, 24, 842, 24, 260, 24, 260, nameof(LoopAndCallFixture.TwoFields))]
    [CpuBudget(32, 168, 32, 36, 32, 15, 32, 15, nameof(LoopAndCallFixture.AcrossCalls))]
    [CpuBudget(30, 4412, 30, 1101, 30, 389, 30, 389, nameof(LoopAndCallFixture.CallLoop))]
    [CpuBudget(24, 70, 26, 18, 24, 7, 24, 7, nameof(LoopAndCallFixture.Compare))]
    [CpuBudget(28, 3158, 32, 851, 28, 262, 28, 262, nameof(LoopAndCallFixture.Combine))]
    [CpuBudget(28, 3268, 32, 850, 28, 326, 28, 326, nameof(LoopAndCallFixture.DotSum))]
    [CpuBudget(20, 998, 20, 354, 20, 92, 20, 92, nameof(LoopAndCallFixture.FindZero))]
    public void CompiledCodeMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LoopAndCallFixture).Assembly.Location,
            EntryPoint = typeof(LoopAndCallFixture).FullName + "::" + entry, IncludedExportNames = [],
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
        foreach (uint seed in new uint[] { 17, 0, 1, 41, 42, 43, 63, 64, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            const uint other = 0x12345678;
            bus.WriteLong(0x2000, 0x3000);
            bus.WriteLong(0x300c, seed);
            bus.WriteLong(0x3010, other);
            bus.WriteLong(0x2004, 0x4000);
            // Write one element ahead for one seed. Every subsequent left
            // input then depends on the preceding iteration's store.
            bool overlap = entry == nameof(LoopAndCallFixture.Combine) && seed == 17;
            uint destination = overlap ? 0x3004u : 0x5000u;
            bus.WriteLong(0x2008, destination);
            uint[]? sums = entry == nameof(LoopAndCallFixture.Combine) ? new uint[64] : null;
            bool arrays = entry is nameof(LoopAndCallFixture.Combine) or nameof(LoopAndCallFixture.DotSum) or nameof(LoopAndCallFixture.FindZero);
            if (arrays)
                for (uint j = 0; j < 64; j++)
                {
                    uint left = j == seed ? 0u : j + 1;
                    uint right = unchecked(seed - 3 * j);
                    bus.WriteLong(0x3000 + 4 * j, left);
                    bus.WriteLong(0x4000 + 4 * j, right);
                    if (sums != null)
                        sums[j] = unchecked((overlap && j > 0 ? sums[j - 1] : left) + right);
                }
            uint expected = 0;
            unchecked
            {
                for (int i = 0; i < 64; i++)
                    expected = entry switch
                    {
                        nameof(LoopAndCallFixture.FixedField) => expected + seed,
                        nameof(LoopAndCallFixture.TwoFields) => (expected + seed) ^ other,
                        nameof(LoopAndCallFixture.CallLoop) => ((expected + seed) ^ 7) + other,
                        nameof(LoopAndCallFixture.DotSum) => expected + ((i == seed ? 0u : (uint)i + 1) ^ (seed - 3 * (uint)i)),
                        _ => expected
                    };
                if (entry == nameof(LoopAndCallFixture.AcrossCalls))
                    expected = ((seed ^ 7) + (other ^ 7)) ^ (seed + other);
                if (entry == nameof(LoopAndCallFixture.Compare))
                    expected = seed < 42 ? 3u : seed == 42 ? 4u : 5u;
                if (entry == nameof(LoopAndCallFixture.FindZero)) expected = seed < 64 ? 1u : 0u;
                if (sums != null) expected = sums[^1];
            }
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int i = 0; i < 5000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            if (sums != null)
                for (uint j = 0; j < 64; j++)
                    Assert.Equal(sums[j], bus.ReadLong(destination + 4 * j));
            if (seed == 42)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange(image.Code.Length, 1, maxBytes);
                Assert.InRange(cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("hit-index", true)]
    [InlineData("miss-index", false)]
    [InlineData("pointer", false)]
    [InlineData("entry", false)]
    [InlineData("zero", false)]
    [InlineData("too-many", false)]
    [InlineData("cpu", true)]
    public void IndexedSearchChecksBothExits(string scenario, bool optimized)
    {
        var a = new M68kAssembler();
        const string test = "method:search:BB0002";
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark("repeat");
        a.EmitWord(0x1030); a.EmitWord(0x2800); // MOVE.B (A0,D2.L),D0
        if (scenario == "entry") a.Mark("independent");
        a.EmitBranch(M68kCondition.NotEqual, "found");
        a.EmitWord(0x5282);
        a.Mark(test);
        a.EmitWord(0x0C82); a.EmitLong(scenario == "zero" ? 0u : scenario == "too-many" ? 65537u : 65536u);
        a.EmitBranch(M68kCondition.LessThan, "repeat");
        Return("miss-index");
        a.Mark("found");
        Return("hit-index");
        a.OptimizeForCpu(scenario == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(optimized, code.Any(i => i.Opcode == 0x56CA));
        if (scenario == "hit-index")
        {
            var bus = new TestBus(0x81000);
            a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x80000, 0x1000);
            bus.Memory[0x2ffff] = 1;
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000, 0x80000);
            cpu.State.A[0] = 0x20000;
            cpu.State.D[2] = 0xdeadbeef;
            for (int n = 0; n < 140000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(65535u, cpu.State.D[2]);
        }
        else if (optimized) Assert.Contains(code, i => i.Opcode == 0x74FF); // MOVEQ #-1,D2

        void Return(string use)
        {
            a.SetInstructionEffects(a.Offset, new((ushort)(scenario == use ? 5 : 1), 0,
                (ushort)(scenario == "pointer" ? 129 : 128), 128, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    public void ConditionalCountdownPreservesCounterAndExit(bool zero, bool shared, bool relaxed)
    {
        var a = new M68kAssembler();
        a.Mark("repeat");
        a.EmitWord(0x1018); // MOVE.B (A0)+,D0
        a.EmitBranch(zero ? M68kCondition.Equal : M68kCondition.NotEqual, "found");
        a.EmitDbra(2, "repeat");
        if (!shared) { a.EmitWord(0x7200); a.EmitWord(0x4E75); }
        a.Mark("found");
        a.EmitWord(0x7201); a.EmitWord(0x4E75);
        if (relaxed) a.RelaxBranches();
        int originalSize = a.Offset;
        a.OptimizeForM68000();
        var result = a.RenderAssembly(M68kCpuTarget.M68000);
        Assert.Contains(zero ? "dbeq" : "dbne", result);
        Assert.True(shared ? a.Offset < originalSize : a.Offset <= originalSize);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        foreach (int match in new[] { 0, 1, 7, 8 })
        {
            var bus = new TestBus(0x81000);
            code.CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x80000, 0x1000);
            for (int j = 0; j < 8; j++) bus.Memory[0x3000 + j] = (j == match) == zero ? (byte)0 : (byte)1;
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000, 0x80000);
            cpu.State.A[0] = 0x3000;
            cpu.State.D[2] = 0xABCD0007;
            for (int n = 0; n < 64 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(shared || match < 8 ? 1u : 0u, cpu.State.D[1]);
            Assert.Equal(0x3000u + (uint)Math.Min(match + 1, 8), cpu.State.A[0]);
            Assert.Equal(match == 8 ? 0xABCDFFFFu : 0xABCD0007u - (uint)match, cpu.State.D[2]);
        }
    }

    [Theory]
    [InlineData("jsr", true)]
    [InlineData("bsr", true)]
    [InlineData("unknown", false)]
    [InlineData("external", false)]
    [InlineData("bound", false)]
    [InlineData("index", false)]
    [InlineData("argument", false)]
    [InlineData("flags", false)]
    [InlineData("stack", false)]
    [InlineData("entry", false)]
    [InlineData("live-bound", false)]
    [InlineData("live-flags", false)]
    [InlineData("wide", false)]
    [InlineData("frame", true)]
    [InlineData("direct-frame", true)]
    [InlineData("direct-store", true)]
    [InlineData("frame-bound", false)]
    [InlineData("other-base", false)]
    [InlineData("different-source", false)]
    [InlineData("postincrement", false)]
    [InlineData("alias-counter", false)]
    public void RotatedCallsPreserveVariableLoopState(string guard, bool countdown)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            a.EmitWord(guard == "wide" ? (ushort)0x72FF : (ushort)0x721F);
            a.EmitWord(0xC681);
            a.EmitWord(0x7400);
            a.Mark("method:loop:BB1");
            a.EmitWord(0xB483);
            a.EmitBranch(M68kCondition.CarryClear, "method:loop:BB3");
            a.Mark("method:loop:BB2");
            if (guard == "entry") a.Mark("external_entry");
            if (guard is "frame" or "different-source" or "postincrement" or "alias-counter")
            {
                a.EmitWord(guard == "different-source" ? (ushort)0x43D0 : (ushort)0x43D7); // LEA (SP),A1
                if (guard == "postincrement") a.EmitWord(0x201F);
                else { a.EmitWord(0x202F); a.EmitWord(4); }
                a.EmitWord(0xD082);
                a.EmitWord(guard == "alias-counter" ? (ushort)0x2343 : (ushort)0x2340);
                a.EmitWord(4);
                a.EmitWord(0x41D7);
            }
            if (guard is "direct-frame" or "direct-store" or "frame-bound" or "other-base")
            {
                a.EmitWord(guard switch
                {
                    "direct-store" => 0x2F42, // MOVE.L D2,4(SP)
                    "frame-bound" => 0xD7AF, // ADD.L D3,4(SP)
                    "other-base" => 0xD5A8, // ADD.L D2,4(A0)
                    _ => 0xD5AF // ADD.L D2,4(SP)
                });
                a.EmitWord(4);
            }
            a.EmitWord(0x2002); // expose the ascending index to the callee
            if (guard != "unknown")
                a.SetInstructionEffects(a.Offset, new((ushort)(guard == "argument" ? 9 : 1),
                    (ushort)(guard == "index" ? 7 : guard == "bound" ? 11 : 3), 0xFC, 3,
                    guard == "flags" ? M68kConditionCodeSet.Carry : M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All,
                    guard == "stack" ? 4 : 0, true, false));
            if (guard == "bsr") a.EmitBsr("method:step");
            else a.EmitJsr("method:step", external: guard == "external");
            a.EmitWord(0xD880);
            a.EmitWord(0x5282);
            a.EmitBranch(M68kCondition.True, "method:loop:BB1");
            a.Mark("method:loop:BB3");
            a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live-bound" ? 24 : 16), 0, 128, 128,
                guard == "live-flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.Mark("method:step");
            a.EmitWord(0x5680);
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            var code = M68kInstructionDataflow.Analyze(a).Instructions;
            var call = Assert.Single(code, op => op.Kind == M68kInstructionKind.Call);
            Assert.Equal(guard != "unknown", a.TryGetInstructionEffects(call.Offset, out _));
            Assert.Equal(countdown && target != M68kCpuTarget.M68020, code.Any(op => op.Kind == M68kInstructionKind.Dbcc));
            Assert.DoesNotContain(code, op => op.Kind == M68kInstructionKind.ConditionalBranch &&
                op.TargetOffset < op.Offset);
        }
    }

    [Theory]
    [InlineData("jsr", true)]
    [InlineData("bsr", true)]
    [InlineData("unknown", false)]
    [InlineData("clobber", false)]
    [InlineData("argument", false)]
    [InlineData("flags", false)]
    [InlineData("stack", false)]
    [InlineData("external", false)]
    [InlineData("live-limit", false)]
    [InlineData("frame", true)]
    [InlineData("postincrement", false)]
    [InlineData("adjust-sp", false)]
    public void CountedCallsRequireAnIndependentCounter(string scenario, bool optimized)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x7240);
        a.EmitWord(0xB481);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        if (scenario == "live-limit") a.EmitWord(0xD081);
        if (scenario is "frame" or "postincrement" or "adjust-sp")
        {
            a.EmitWord(scenario == "postincrement" ? (ushort)0x201F : (ushort)0x2017);
            if (scenario == "adjust-sp") { a.EmitWord(0x4FEF); a.EmitWord(4); }
            else a.EmitWord(0x41D7);
        }
        if (scenario != "unknown")
            a.SetInstructionEffects(a.Offset, new((ushort)(scenario == "argument" ? 5 : 1),
                (ushort)(scenario == "clobber" ? 7 : 3), 0xFC, 3,
                scenario == "flags" ? M68kConditionCodeSet.Carry : M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All,
                scenario == "stack" ? 4 : 0, true, false));
        if (scenario == "bsr") a.EmitBsr("method:step");
        else a.EmitJsr("method:step", external: scenario == "external");
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.EmitWord(0x7200);
        a.EmitWord(0x4E75);
        a.Mark("method:step");
        a.EmitWord(0x5280);
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(optimized, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
        Assert.Single(code, i => i.Kind == M68kInstructionKind.Call);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(4, "")]
    [InlineData(4, "live-address")]
    [InlineData(4, "wrong-stride")]
    [InlineData(4, "live-temp")]
    [InlineData(4, "mutable-base")]
    [InlineData(4, "shared-scratch")]
    [InlineData(4, "entry")]
    public void ParallelStreamsRequireIndependentRegisters(int width, string guard)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        for (int stream = 0; stream < 2; stream++)
        {
            int address = guard == "shared-scratch" ? 0 : stream;
            a.EmitWord(0x2002); // MOVE.L D2,D0
            if (width > 1)
                a.EmitWord(width == 2 || guard == "wrong-stride" && stream == 1 ? (ushort)0xE388 : (ushort)0xE588);
            if (guard == "entry" && stream == 1) a.Mark("other");
            a.EmitWord((ushort)(0x2044 | address << 9 | stream)); // MOVEA.L D4/D5,An
            a.EmitWord((ushort)(0xD1C0 | address << 9));
            int size = width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
            a.EmitWord((ushort)(size | (stream == 0 ? 0x0610 : 0x0083 | address << 9)));
        }
        if (guard == "mutable-base") a.EmitWord(0x5284);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live-temp" ? 1 : 0), 0,
            (ushort)(guard == "live-address" ? 129 : 128), 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var result = a.RenderAssembly(M68kCpuTarget.M68000);
        Assert.Equal(guard == "", result.Contains("dbra"));
        if (guard == "")
        {
            Assert.Contains("(a0)+", result);
            Assert.Contains("(a1)+", result);
        }
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("live-address")]
    [InlineData("live-factor")]
    [InlineData("live-product")]
    [InlineData("negative")]
    [InlineData("base-overlap")]
    [InlineData("alternate-entry")]
    [InlineData("cpu")]
    public void ScaledOffsetsNeedDeadTemporariesAndAnIndependentBase(string scenario)
    {
        var a = new M68kAssembler();
        a.EmitWord(scenario == "negative" ? (ushort)0x72FF : (ushort)0x7203);
        a.EmitWord(0x7004);
        a.EmitWord(0xC0C1); // MULU.W D1,D0
        if (scenario == "alternate-entry") a.Mark("other");
        a.EmitWord(scenario == "base-overlap" ? (ushort)0x2041 : (ushort)0x2044);
        a.EmitWord(0xD1C0); // ADDA.L D0,A0
        a.EmitWord(0xD690); // ADD.L (A0),D3
        ushort live = scenario switch { "live-factor" => 10, "live-product" => 9, _ => 8 };
        a.SetInstructionEffects(a.Offset, new(live, 0, (ushort)(scenario == "live-address" ? 129 : 128), 128,
            M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(scenario == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(scenario is "stable" or "cpu", code.Any(i => i.Opcode == 0xD6A8 && i.ExtensionWord == 12));
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("changed-base")]
    [InlineData("postincrement")]
    [InlineData("self")]
    [InlineData("different-offset")]
    public void OnlyStableAddressesStayOutsideTheBackEdge(string scenario)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        // LEA 12(A1),A0 or LEA 12(A0),A0
        ushort setup = scenario == "self" ? (ushort)0x41E8 : (ushort)0x41E9;
        a.EmitWord(setup); a.EmitWord(12);
        a.EmitWord(scenario == "postincrement" ? (ushort)0xD698 : (ushort)0xD690);
        if (scenario == "changed-base") a.EmitWord(0xD3C4); // ADDA.L D4,A1
        a.EmitWord(setup); a.EmitWord(scenario == "different-offset" ? (ushort)16 : (ushort)12);
        a.EmitWord(0xD690); // ADD.L (A0),D3
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        var back = Assert.Single(code, i => i.Kind == M68kInstructionKind.Dbcc);
        var setups = code.Where(i => i.Opcode == setup).ToArray();
        if (scenario is "changed-base" or "different-offset")
        {
            // The first LEA can fold into the read, but the live second
            // address must still be recomputed inside each iteration.
            var read = Assert.Single(code, i => i.Opcode == 0xD6A9 && i.ExtensionWord == 12);
            Assert.Equal(read.Offset, back.TargetOffset);
            var second = Assert.Single(setups);
            Assert.True(second.Offset > read.Offset && second.Offset < back.Offset);
            Assert.Equal(scenario == "different-offset" ? 16 : 12, second.ExtensionWord);
            if (scenario == "changed-base")
                Assert.Contains(code, i => i.Opcode == 0xD3C4 && read.Offset < i.Offset && i.Offset < second.Offset);
            Assert.Contains(code, i => i.Opcode == 0xD690 && second.Offset < i.Offset && i.Offset < back.Offset);

            var bus = new TestBus(0x81000);
            a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x80000, 0x1000);
            for (uint n = 0; n <= 64; n++) bus.WriteLong(0x300C + 4 * n, n + 1);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000, 0x80000);
            cpu.State.A[1] = 0x3000;
            cpu.State.D[3] = 0;
            cpu.State.D[4] = 4;
            for (int n = 0; n < 1000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(64u, cpu.State.D[2]);
            Assert.Equal(scenario == "changed-base" ? 4224u : 192u, cpu.State.D[3]);
            Assert.Equal(scenario == "changed-base" ? 0x310Cu : 0x3010u, cpu.State.A[0]);
        }
        else
        {
            Assert.Equal(scenario == "stable" ? 1 : 2, setups.Length);
            Assert.Equal(setups[0].Offset + (scenario == "stable" ? 4 : 0), back.TargetOffset);
        }
        Assert.Contains(code, i => i.Opcode == 0x7440); // Restore the live final index after DBRA.
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    public void RuntimeTripCountGuardsSetupAndKeepsAliasingReadsInLoop(int trips)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0283); a.EmitLong(0xffff);
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0xB483); // CMP.L D3,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x41E9); a.EmitWord(12);
        a.EmitWord(0xD890); // ADD.L (A0),D4
        a.EmitWord(0x41E9); a.EmitWord(12);
        a.EmitWord(0x2084); // MOVE.L D4,(A0)
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.EmitWord(0x7400);
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        var setup = Assert.Single(code, i => i.Opcode == 0x41E9);
        Assert.Equal(setup.Offset + 4, Assert.Single(code, i => i.Kind == M68kInstructionKind.Dbcc).TargetOffset);
        var bus = new TestBus(0x81000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        bus.WriteLong(0x300c, 1);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.A[0] = 0x2000;
        cpu.State.A[1] = 0x3000;
        cpu.State.D[3] = 0xABCD0000 | (uint)trips;
        cpu.State.D[4] = 1;
        for (int i = 0; i < 100 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(trips == 0 ? 0x2000u : 0x300cu, cpu.State.A[0]);
        Assert.Equal(1u << trips, bus.ReadLong(0x300c));
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("opposite-equal", true)]
    [InlineData("opposite-carry", true)]
    [InlineData("other-width", false)]
    [InlineData("other-source", false)]
    [InlineData("other-immediate", false)]
    [InlineData("same-immediate", true)]
    [InlineData("entry", false)]
    [InlineData("address", false)]
    [InlineData("clobber", false)]
    [InlineData("join", true)]
    [InlineData("cpu", true)]
    public void ReusingBranchFlagsRequiresAgreementOnEveryPath(string scenario, bool reuse)
    {
        var a = new M68kAssembler();
        const string target = "method:fixture:BB0001";
        bool immediate = scenario is "other-immediate" or "same-immediate";
        if (immediate) { a.EmitWord(0x0C81); a.EmitLong(12345); }
        else a.EmitWord(0xB280); // CMP.L D0,D1
        a.EmitBranch(M68kCondition.CarryClear, target);
        if (scenario == "clobber") a.EmitWord(0x5281);
        else if (scenario == "join") a.EmitWord(0x2043); // MOVEA.L D3,A0 preserves flags
        else { a.EmitWord(0x7003); a.EmitWord(0x4E75); }
        a.Mark(target);
        if (scenario == "entry") a.Mark("another_entry");
        a.EmitWord(scenario switch
        {
            "opposite-equal" or "opposite-carry" => 0xB081,
            "other-width" => 0xB240,
            "other-source" => 0xB282,
            "other-immediate" or "same-immediate" => 0x0C81,
            _ => 0xB280
        });
        if (immediate) a.EmitLong(scenario == "other-immediate" ? 12346u : 12345u);
        a.EmitBranch(scenario == "opposite-carry" ? M68kCondition.CarrySet : M68kCondition.Equal, "equal");
        a.EmitWord(0x7005); a.EmitWord(0x4E75);
        a.Mark("equal");
        a.EmitWord(0x7004); a.EmitWord(0x4E75);
        if (scenario == "address") { a.MarkDataStart(); a.EmitAddress(target); }
        a.OptimizeForCpu(scenario == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(reuse ? 1 : 2, code.Count(i => (i.Opcode & 0xF000) == 0xB000 || i.Opcode == 0x0C81));
        if (scenario == "opposite-carry")
        {
            // D0 < D1 uses HI after CMP.L D0,D1. Equality must fall through.
            Assert.Contains(code, i => (i.Opcode & 0xFF00) == 0x6200);
            Assert.DoesNotContain(code, i => (i.Opcode & 0xFF00) == 0x6500);
        }
    }
}

public static class LoopAndCallFixture
{
    public static unsafe uint Combine()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        var d = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < 64; i++) d[i] = a[i] + b[i];
        return d[63];
    }

    public static unsafe uint DotSum()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i] ^ b[i];
        return sum;
    }

    public static unsafe uint FindZero()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        for (int i = 0; i < 64; i++)
            if (a[i] == 0) return 1;
        return 0;
    }

    public static unsafe uint FixedField()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += p[3];
        return sum;
    }

    public static unsafe uint TwoFields()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum = (sum + p[3]) ^ p[4];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Step(uint x) => x ^ 7;

    public static uint AcrossCalls()
    {
        uint x = APTR.ReadUInt32((APTR)0x300c, 0);
        uint y = APTR.ReadUInt32((APTR)0x3010, 0);
        return (Step(x) + Step(y)) ^ (x + y);
    }

    public static uint CallLoop()
    {
        uint x = APTR.ReadUInt32((APTR)0x300c, 0);
        uint y = APTR.ReadUInt32((APTR)0x3010, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum = Step(sum + x) + y;
        return sum;
    }

    public static uint Compare()
    {
        var x = APTR.ReadUInt32((APTR)0x300c, 0);
        if (x < 42) return 3;
        return x == 42 ? 4u : 5u;
    }
}
