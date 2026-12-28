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

public sealed class M68kTraversalTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("same", true)]
    [InlineData("disabled", false)]
    [InlineData("unowned", false)]
    [InlineData("different-source", false)]
    [InlineData("different-count", false)]
    [InlineData("dependent", false)]
    [InlineData("entry", false)]
    [InlineData("live-index", false)]
    [InlineData("live-flags", false)]
    [InlineData("write", false)]
    public void AdjacentLoopsRequireStableIndependentInputs(string variant, bool fused)
    {
        foreach (var target in Enum.GetValues<M68kCpuTarget>())
        {
            var a = new M68kAssembler
            {
                GeneratedCodeSizeOptions = new() { FuseReadOnlyLoops = variant != "disabled" },
                GeneratedCodeSizeRanges = variant == "unowned" ? [] : [("start", "end")]
            };
            a.Mark("start");
            Loop(0, 0xD280);
            if (variant == "entry") a.Mark("external");
            Loop(1, variant == "dependent" ? 0xB181 : 0xB182);
            Return(a, variant == "live-index" ? 14 : 6, 128, variant == "live-flags");
            a.Mark("end");
            a.OptimizeForCpu(target);
            var code = M68kInstructionDataflow.Analyze(a).Instructions;
            Assert.Equal(fused, code.Zip(code.Skip(1)).Any(pair =>
                pair.First.Opcode == 0xD280 && pair.Second.Opcode == 0xB182));

            void Loop(int pass, int op)
            {
                string test = $"method:pair:BB{pass}", done = $"method:pair:BB{pass + 2}";
                a.EmitWord(0x7600);
                a.Mark(test);
                a.EmitWord((ushort)(pass == 1 && variant == "different-count" ? 0x703F : 0x7040));
                a.EmitWord(0xB680);
                a.EmitBranch(M68kCondition.GreaterOrEqual, done);
                a.EmitWord(0x2003);
                a.EmitWord(0xE588);
                a.EmitWord((ushort)(pass == 1 && variant == "different-source" ? 0x2031 : 0x2030));
                a.EmitWord(0x0800);
                if (pass == 0 && variant == "write") a.EmitWord(0x2280);
                a.EmitWord((ushort)op);
                a.EmitWord(0x5283);
                a.EmitBranch(M68kCondition.True, test);
                a.Mark(done);
            }
        }
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    [InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060)]
    public void IndexedStorePreservesDataAndSignedDisplacement(M68kCpuTarget target, M68kCpuModel model)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x5581); // SUBQ.L #2,D1
        a.EmitWord(0xE589); // LSL.L #2,D1
        a.EmitWord(0x2042); // MOVEA.L D2,A0
        a.EmitWord(0xD1C1); // ADDA.L D1,A0
        a.EmitWord(0x2083); // MOVE.L D3,(A0)
        Return(a, 8, 128, false);
        a.OptimizeForCpu(target);
        var binary = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.True(binary.Length < 12);
        var bus = new TestBus(0x100000);
        binary.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x18000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000, 0x18000);
        cpu.State.D[1] = 5;
        cpu.State.D[2] = 0x30000;
        cpu.State.D[3] = 0xFEDCBA98;
        for (int i = 0; i < 16 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0xFEDCBA98u, bus.ReadLong(0x3000C));
        Assert.Equal(0u, bus.ReadLong(0x30008));
        Assert.Equal(0u, bus.ReadLong(0x30010));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("live-index", false)]
    [InlineData("live-address", false)]
    [InlineData("live-flags", false)]
    [InlineData("entry", false)]
    public void IndexedLoadRejectsObservableIntermediates(string variant, bool folded)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x5681);
        a.EmitWord(0xE589);
        if (variant == "entry") a.Mark("external");
        a.EmitWord(0x2042);
        a.EmitWord(0xD1C1);
        a.EmitWord(0x2010);
        Return(a, variant == "live-index" ? 3 : 1, variant == "live-address" ? 129 : 128,
            variant == "live-flags");
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        // Folding the final ADDA alone leaves the original increment and
        // shift visible. Only a full fold can absorb the twelve-byte bias.
        Assert.Equal(folded, code.Any(i => i.Opcode == 0x2030 && i.ExtensionWord == 0x180C));
        Assert.Equal(!folded, code.Any(i => i.Opcode == 0x5681));
        Assert.Contains(code, i => i.Opcode == 0xE589);
        if (variant == "live-address") Assert.Contains(code, i => i.Opcode == 0xD1C1);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("unknown-bound", false)]
    [InlineData("different-value", false)]
    [InlineData("entry", false)]
    [InlineData("live-flags", false)]
    [InlineData("live-value", false)]
    public void RangeRequiresMatchingComparisonsAndDeadFlags(string variant, bool folded)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)(variant == "live-value" ? 0x700A : 0x7000));
        a.EmitWord(0xB280);
        a.EmitBranch(M68kCondition.LessThan, "fail");
        if (variant == "entry") a.Mark("external");
        if (variant != "unknown-bound") a.EmitWord(0x7040);
        a.EmitWord((ushort)(variant switch { "different-value" => 0xB480, "unknown-bound" => 0xB282, _ => 0xB280 }));
        a.EmitBranch(M68kCondition.LessThan, "pass");
        a.Mark("fail");
        Return(a, variant == "live-value" ? 2 : 0, 128, variant == "live-flags");
        a.Mark("pass");
        Return(a, 0, 128, false);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        Assert.Equal(folded, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & 0xFF00) == 0x6500));
    }

    private static void Return(M68kAssembler a, int data, int address, bool flags)
    {
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)address, 128,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }

    [Theory]
    [CpuBudget(24, 2488, 26, 653, 24, 262, 24, 262, nameof(TraversalFixture.SumOr))]
    [CpuBudget(30, 2512, 34, 593, 30, 264, 30, 264, nameof(TraversalFixture.SumXor))]
    [CpuBudget(30, 2512, 34, 593, 30, 264, 30, 264, nameof(TraversalFixture.OrXor))]
    [CpuBudget(26, 2236, 26, 653, 26, 263, 26, 263, nameof(TraversalFixture.SumByte))]
    [CpuBudget(32, 2260, 38, 596, 32, 265, 32, 265, nameof(TraversalFixture.SumWord))]
    [CpuBudget(16, 80, 14, 14, 14, 4, 14, 4, nameof(TraversalFixture.LongField))]
    [CpuBudget(18, 80, 16, 15, 16, 5, 16, 5, nameof(TraversalFixture.WordField))]
    [CpuBudget(18, 80, 16, 15, 16, 5, 16, 5, nameof(TraversalFixture.ByteField))]
    [CpuBudget(16, 78, 14, 14, 14, 4, 14, 4, nameof(TraversalFixture.Offset))]
    [CpuBudget(22, 98, 20, 17, 20, 7, 20, 7, nameof(TraversalFixture.Record))]
    [CpuBudget(18, 54, 18, 12, 18, 4, 18, 4, nameof(TraversalFixture.Range))]
    [CpuBudget(22, 72, 22, 16, 22, 7, 22, 7, nameof(TraversalFixture.Bounded))]
    [CpuBudget(18, 54, 18, 12, 18, 4, 18, 4, nameof(TraversalFixture.Outside))]
    [CpuBudget(22, 68, 22, 15, 24, 7, 24, 7, nameof(TraversalFixture.Interval))]
    [CpuBudget(18, 56, 18, 13, 16, 5, 16, 5, nameof(TraversalFixture.Inclusive))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(TraversalFixture).Assembly.Location,
            EntryPoint = typeof(TraversalFixture).FullName + "::" + name, IncludedExportNames = [],
            CodeSizeOptimizations = new() { FuseReadOnlyLoops = true },
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint buffer = 0x30000;
        bus.WriteLong(0x2000, buffer);
        for (int k = 0; k < 65536 * 4; k++)
            bus.Memory[buffer + k] = (byte)(k * 73 + (k >> 5) + 171);
        long peak = 0;
        if (name.StartsWith("Sum") || name == "OrXor")
        {
            foreach (int count in new[] { 0, 1, 2, 7, 64, 65535 })
            {
                uint a = 0, b = 0;
                for (int k = 0; k < (name is "SumOr" or "SumByte" ? 64 : count); k++)
                {
                    uint x = name == "SumByte" ? bus.Memory[buffer + k] :
                        name == "SumWord" ? bus.ReadWord(buffer + (uint)k * 2) : bus.ReadLong(buffer + (uint)k * 4);
                    a = name == "OrXor" ? a | x : a + x;
                    b = name is "SumOr" or "SumByte" ? b | x : b ^ x;
                }
                Check(0, count, a + b, count == 64);
            }
        }
        else if (name.EndsWith("Field") || name is "Offset" or "Record")
        {
            foreach (int i in new[] { -3, 0, 1, 7, 31, 256, 4096 })
            {
                uint address = (uint)(buffer + (name switch
                {
                    "LongField" => i * 8 + 4, "WordField" => i * 8 + 6, "ByteField" => i * 8 + 5,
                    "Offset" => i * 4 + 12, _ => i * 12 + 8
                }));
                Check(i, 0, name == "ByteField" ? bus.Memory[address] :
                    name == "WordField" ? bus.ReadWord(address) : bus.ReadLong(address), true);
            }
        }
        else
        {
            foreach (int n in new[] { 0, 1, 65535 })
            foreach (int i in new[] { int.MinValue, -1, 0, 1, 9, 10, 63, 64, 99, 100, 255, 256, 999, 1000, 65534, 65535, int.MaxValue })
            {
                bool answer = name switch
                {
                    "Range" => i >= 0 && i < 256, "Bounded" => i >= 0 && i < n,
                    "Outside" => i < 0 || i >= 1000, "Interval" => i >= 10 && i < 100,
                    "Inclusive" => i >= 0 && i <= 63, _ => throw new InvalidOperationException()
                };
                Check(i, n, answer ? 7u : 3u, true);
            }
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);

        void Check(int i, int n, uint expected, bool measure)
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
            if (measure) peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static unsafe class TraversalFixture
{
    public static uint SumOr()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint a = 0, b = 0;
        for (int i = 0; i < 64; i++) a += p[i];
        for (int i = 0; i < 64; i++) b |= p[i];
        return a + b;
    }

    public static uint SumXor()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint a = 0, b = 0;
        for (int i = 0; i < n; i++) a += p[i];
        for (int i = 0; i < n; i++) b ^= p[i];
        return a + b;
    }

    public static uint OrXor()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint a = 0, b = 0;
        for (int i = 0; i < n; i++) a |= p[i];
        for (int i = 0; i < n; i++) b ^= p[i];
        return a + b;
    }

    public static uint SumByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint a = 0, b = 0;
        for (int i = 0; i < 64; i++) a += p[i];
        for (int i = 0; i < 64; i++) b |= p[i];
        return a + b;
    }

    public static uint SumWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint a = 0, b = 0;
        for (int i = 0; i < n; i++) a += p[i];
        for (int i = 0; i < n; i++) b ^= p[i];
        return a + b;
    }

    public static uint LongField()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return p[i * 2 + 1];
    }

    public static uint WordField()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return p[i * 4 + 3];
    }

    public static uint ByteField()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return p[i * 8 + 5];
    }

    public static uint Offset()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return p[i + 3];
    }

    public static uint Record()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return p[i * 3 + 2];
    }

    public static uint Range()
    {
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return i >= 0 && i < 256 ? 7u : 3u;
    }

    public static uint Bounded()
    {
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return i >= 0 && i < n ? 7u : 3u;
    }

    public static uint Outside()
    {
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return i < 0 || i >= 1000 ? 7u : 3u;
    }

    public static uint Interval()
    {
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return i >= 10 && i < 100 ? 7u : 3u;
    }

    public static uint Inclusive()
    {
        int i = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return i >= 0 && i <= 63 ? 7u : 3u;
    }
}
