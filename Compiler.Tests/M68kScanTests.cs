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

public sealed class M68kScanTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(40, 3038, 42, 1043, 42, 397, 42, 397, nameof(ScanFixture.RangeByte), 1, "range")]
    [CpuBudget(40, 3038, 46, 1046, 42, 397, 42, 397, nameof(ScanFixture.RangeWord), 2, "range")]
    [CpuBudget(48, 3058, 54, 1050, 48, 402, 48, 402, nameof(ScanFixture.RangeSigned), -2, "range")]
    [CpuBudget(44, 3568, 46, 1045, 46, 401, 46, 401, nameof(ScanFixture.RangeLong), 4, "range")]
    [CpuBudget(34, 3014, 38, 1040, 36, 395, 36, 395, nameof(ScanFixture.FixedRange), 1, "range")]
    [CpuBudget(44, 3050, 46, 1047, 42, 403, 42, 403, nameof(ScanFixture.RangeSByte), -1, "range")]
    [CpuBudget(48, 3310, 50, 1047, 48, 398, 48, 398, nameof(ScanFixture.RangeWide), 1, "range")]
    [CpuBudget(40, 3038, 42, 1043, 42, 397, 42, 397, nameof(ScanFixture.RangeReverse), 2, "range")]
    [CpuBudget(28, 2180, 30, 720, 28, 230, 28, 230, nameof(ScanFixture.CountSet), 1, "count")]
    [CpuBudget(28, 2184, 30, 720, 28, 232, 28, 232, nameof(ScanFixture.CountClear), 1, "count")]
    [CpuBudget(26, 1924, 28, 720, 26, 230, 26, 230, nameof(ScanFixture.CountTop), 1, "count")]
    [CpuBudget(30, 2560, 32, 848, 30, 292, 30, 292, nameof(ScanFixture.CountWordBit), 2, "count")]
    [CpuBudget(30, 2152, 32, 848, 30, 278, 30, 278, nameof(ScanFixture.CountMask), 1, "count")]
    [CpuBudget(32, 2384, 34, 912, 32, 330, 32, 330, nameof(ScanFixture.CountPattern), 1, "count")]
    [CpuBudget(34, 2886, 36, 976, 34, 327, 34, 327, nameof(ScanFixture.CountField), 1, "count")]
    [CpuBudget(42, 2264, 42, 786, 42, 266, 42, 266, nameof(ScanFixture.FindWordPattern), 2, "find")]
    [CpuBudget(36, 1496, 36, 530, 36, 138, 36, 138, nameof(ScanFixture.FindEqualMask), 1, "find")]
    [CpuBudget(40, 2008, 40, 722, 40, 266, 40, 266, nameof(ScanFixture.FindAllBits), 1, "find")]
    [CpuBudget(22, 2156, 22, 714, 22, 228, 22, 228, nameof(ScanFixture.FixedSet), 1, "count")]
    [CpuBudget(36, 1496, 36, 530, 36, 138, 36, 138, nameof(ScanFixture.FindBit), 1, "find")]
    [CpuBudget(36, 1496, 36, 530, 36, 138, 36, 138, nameof(ScanFixture.FindClear), 1, "find")]
    [CpuBudget(26, 1464, 26, 523, 26, 133, 26, 133, nameof(ScanFixture.FixedBit), 1, "find")]
    [CpuBudget(38, 1880, 38, 658, 38, 202, 38, 202, nameof(ScanFixture.FindWordBit), 2, "find")]
    [CpuBudget(40, 1756, 40, 659, 40, 266, 40, 266, nameof(ScanFixture.FindPattern), 1, "find")]
    [CpuBudget(30, 1484, 30, 527, 30, 135, 30, 135, nameof(ScanFixture.AnySet), 1, "any")]
    [CpuBudget(34, 1240, 34, 530, 34, 138, 34, 138, nameof(ScanFixture.FindZero), 1, "find")]
    [CpuBudget(34, 1240, 34, 530, 34, 138, 34, 138, nameof(ScanFixture.FindNonzero), 2, "find")]
    [CpuBudget(34, 1496, 34, 530, 34, 138, 34, 138, nameof(ScanFixture.FindLongZero), 4, "find")]
    [CpuBudget(38, 1256, 38, 533, 38, 139, 38, 139, nameof(ScanFixture.FindTarget), 1, "find")]
    [CpuBudget(38, 1256, 38, 533, 38, 139, 38, 139, nameof(ScanFixture.FindWord), 2, "find")]
    [CpuBudget(38, 1256, 38, 533, 38, 139, 38, 139, nameof(ScanFixture.FindHigh), 1, "find")]
    [CpuBudget(38, 1256, 38, 533, 38, 139, 38, 139, nameof(ScanFixture.FindLow), -2, "find")]
    [CpuBudget(38, 1640, 38, 533, 38, 139, 38, 139, nameof(ScanFixture.FindLong), 4, "find")]
    [CpuBudget(36, 1244, 36, 531, 36, 139, 36, 139, nameof(ScanFixture.FindConst), 1, "find")]
    [CpuBudget(28, 1228, 28, 527, 28, 135, 28, 135, nameof(ScanFixture.AnyNonzero), 1, "any")]
    [CpuBudget(32, 1244, 32, 530, 32, 136, 32, 136, nameof(ScanFixture.AllBelow), 2, "all")]
    public void CompiledScan(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string name, int width, string kind)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ScanFixture).Assembly.Location,
            EntryPoint = typeof(ScanFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(asm);
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x90000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint address = 0x20000;
        int stride = Math.Abs(width);
        int target = width == 1 ? 127 : width == 2 ? 32768 : -1;
        bool fixedSize = name.StartsWith("Fixed", StringComparison.Ordinal);
        int[] counts = fixedSize ? [64] : [64, 0, 1, 2, 5, 15, 16, 32768, 65535];
        foreach (int count in counts)
        {
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : address);
            bus.WriteLong(0x2004, 0xdead0000u | (uint)count);
            bus.WriteLong(0x2008, (uint)target);
            bus.WriteLong(0x80000, 0x1000);
            int min = name == "RangeWide" ? 1000 : width switch
            {
                1 => 255, -1 => 127, 2 => 65535, -2 => 32767, _ => int.MaxValue
            };
            int max = name == "RangeWide" ? -1000 : width switch
            {
                -1 => -128, -2 => -32768, 4 => int.MinValue, _ => 0
            };
            int matches = 0, first = -1;
            for (int i = 0; i < count; i++)
            {
                uint raw = unchecked((uint)(i * 0x9e3779b9 + 71));
                if (i == 1) raw = (uint)target;
                if (i == 2) raw = 0;
                if (i == 3) raw = uint.MaxValue;
                if (i == 4) raw = 1u << (stride * 8 - 1);
                if (count == 15) raw = (uint)(15 - i);
                if (count == 16) raw = (uint)i;
                if (kind is "find" or "any" or "all" && count >= 16)
                {
                    bool hit = count != 32768 && i == count - 1;
                    raw = name switch
                    {
                        "FindClear" => hit ? 0u : 64u,
                        "FindBit" or "FixedBit" or "AnySet" => hit ? 8u : 0u,
                        "FindWordBit" => hit ? 512u : 0u,
                        "FindPattern" => hit ? 0x85u : 0x84u,
                        "FindWordPattern" => hit ? 0x8B28u : 0x8928u,
                        "FindEqualMask" => hit ? 0x89u : 0x81u,
                        "FindAllBits" => hit ? 0xA5u : 0xA1u,
                        "FindZero" or "FindLongZero" => hit ? 0u : 1u,
                        "FindWord" => hit ? 0u : (uint)target,
                        "FindTarget" or "AllBelow" => hit ? (uint)target : 0u,
                        "FindHigh" => hit ? 128u : 127u,
                        "FindLow" => hit ? 0x8000u : 0xffffu,
                        "FindLong" => hit ? uint.MaxValue : 0x80000000u,
                        "FindConst" => hit ? 42u : 41u,
                        _ => hit ? 1u : 0u
                    };
                }
                uint at = address + (uint)(i * stride);
                if (stride == 1) bus.Memory[at] = (byte)raw;
                else if (stride == 2) bus.WriteWord(at, (ushort)raw);
                else bus.WriteLong(at, raw);
                int x = width switch
                {
                    1 => (byte)raw, -1 => (sbyte)raw, 2 => (ushort)raw, -2 => (short)raw, _ => (int)raw
                };
                min = Math.Min(min, x);
                max = Math.Max(max, x);
                bool match = name switch
                {
                    "CountSet" or "FindBit" or "FixedBit" or "AnySet" => (x & 8) != 0,
                    "CountClear" or "FindClear" => (x & 64) == 0,
                    "CountTop" => (x & 128) != 0,
                    "CountWordBit" or "FindWordBit" => (x & 512) != 0,
                    "CountMask" => (x & 12) == 0,
                    "CountPattern" or "FindPattern" => (x & 15) == 5,
                    "CountField" => (x & 63) == 37,
                    "FindWordPattern" => (x & 0x738) == 0x328,
                    "FindEqualMask" => (x & 8) == 8,
                    "FindAllBits" => (x & 37) == 37,
                    "FixedSet" => (x & 1) != 0,
                    "FindZero" or "FindLongZero" => x == 0,
                    "FindNonzero" or "AnyNonzero" => x != 0,
                    "FindTarget" => x == target,
                    "FindWord" => x != target,
                    "FindHigh" => x > target,
                    "FindLow" => x < target,
                    "FindLong" or "AllBelow" => x >= target,
                    "FindConst" => x == 42,
                    _ => false
                };
                if (match)
                {
                    if (first < 0) first = i;
                    matches++;
                }
            }
            int expected = kind switch
            {
                "range" => unchecked(max - min), "find" => first, "count" => matches,
                "any" => matches > 0 ? 1 : 0, "all" => matches == 0 ? 1 : 0, _ => throw new InvalidOperationException()
            };
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal((uint)expected, cpu.State.D[0]);
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Fact]
    public void PostincrementBitTestPreservesReadAndChangesOnlyZeroFlag()
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0818); a.EmitWord(3);
        Assert.True(M68kInstructionDataflow.Analyze(a).TryGetFacts(0, out var facts));
        var effects = facts.Effects;
        Assert.False(effects.IsBarrier);
        Assert.False(effects.CanRemoveWhenOutputsDead);
        Assert.Equal(1, effects.UsesAddress);
        Assert.Equal(1, effects.DefinesAddress);
        Assert.Equal(M68kConditionCodeSet.Zero, effects.WritesConditions);
        Assert.Equal(M68kMemorySet.Indirect, effects.ReadsMemory);
        Assert.Equal(M68kMemorySet.None, effects.WritesMemory);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("other-sample", false)]
    [InlineData("skip-both", false)]
    [InlineData("overwrite-min", false)]
    [InlineData("extra-entry", false)]
    [InlineData("live-sample", false)]
    public void CombinedExtremaRequireTwoIndependentUpdates(string guard, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7AFF); // Arbitrary wide seed
        a.EmitWord(0x7800);
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:pair:BB1");
        a.Mark("method:pair:BB2");
        a.EmitWord(0x5282);
        a.Mark("method:pair:BB1");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2);
        a.EmitWord(0x1210); // Sample in D1
        a.EmitWord(0x7000); a.EmitWord(0x1001); a.EmitWord(0xB085);
        a.EmitBranch(M68kCondition.GreaterOrEqual,
            guard == "skip-both" ? "method:pair:BB2" : "method:pair:BB3");
        a.EmitWord(0x7A00); a.EmitWord(0x1A01);
        a.Mark("method:pair:BB3");
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(0x7000);
        a.EmitWord(guard == "other-sample" ? (ushort)0x1006 : (ushort)0x1001);
        a.EmitWord(0xB084);
        a.EmitBranch(M68kCondition.LessOrEqual, "method:pair:BB2");
        a.EmitWord(0x7800);
        a.EmitWord(guard == "overwrite-min" ? (ushort)0x1A01 : (ushort)0x1801);
        a.EmitBranch(M68kCondition.True, "method:pair:BB2");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live-sample" ? 50 : 48), 0, 128, 128,
            M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack,
            M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Opcode == 0x51CA));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitExtremaMustPreserveTheSavedMinimum(bool overwriteSaved)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7600); a.EmitWord(0x3600); // D3 = length
        a.EmitWord(0x223C); a.EmitLong(65535);
        a.EmitWord(0x91C8);
        a.EmitWord(0x7A00); // D5 = index
        a.EmitBranch(M68kCondition.True, "method:split:BB1");
        a.Mark("method:split:BB2");
        a.EmitWord(0x7200); a.EmitWord(0x3204); // New minimum
        a.Mark("method:split:BB3");
        a.EmitWord(0x2408); a.EmitWord(0x7000); a.EmitWord(0x3004);
        a.EmitWord(0xB082);
        a.EmitBranch(M68kCondition.LessOrEqual, "method:split:BB4");
        a.EmitWord(0x0284); a.EmitLong(65535);
        a.EmitWord(0x2044); // Maximum in A0
        a.Mark("method:split:BB4");
        a.EmitWord(0x5285);
        a.Mark("method:split:BB1");
        a.EmitWord(0x2005); a.EmitWord(0xB083);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2401); // Save minimum in D2
        a.EmitWord(0x2005); a.EmitWord(0xD080);
        a.EmitWord(0x3831); a.EmitWord(0x0800); // MOVE.W (A1,D0.L),D4
        if (overwriteSaved)
        {
            a.EmitWord(0x2C02); // Compare through D6, reusing D2 for the sample.
            a.EmitWord(0x7400); a.EmitWord(0x3404); a.EmitWord(0xB486);
        }
        else
        {
            a.EmitWord(0x7000); a.EmitWord(0x3004); a.EmitWord(0xB082);
        }
        a.EmitBranch(M68kCondition.LessThan, "method:split:BB2");
        a.EmitWord(0x2202); // Restore D1 from D2
        a.EmitBranch(M68kCondition.True, "method:split:BB3");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new(2, 0, 129, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(!overwriteSaved, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("live-bound", true)]
    [InlineData("wide-bound", false)]
    [InlineData("live-sample", false)]
    [InlineData("live-cursor", false)]
    [InlineData("extra-entry", false)]
    [InlineData("outside-byte", false)]
    [InlineData("compare-register", true)]
    [InlineData("compare-immediate", true)]
    [InlineData("masked-bit", true)]
    [InlineData("clobber", false)]
    [InlineData("live-constant", false)]
    [InlineData("impossible", false)]
    [InlineData("unknown-high", false)]
    [InlineData("mismatched-mask", false)]
    [InlineData("partial-constant", true)]
    [InlineData("compare-mask", true)]
    [InlineData("other-cpu", true)]
    public void MaskedSearchRequiresPrivateScratchAndBoundedLength(string guard, bool fold)
    {
        var a = new M68kAssembler();
        if (guard != "wide-bound") { a.EmitWord(0x7800); a.EmitWord(0x3800); }
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:scan:BB1");
        a.Mark("method:scan:BB2");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2); // A0 = D3 + D2
        a.EmitWord(0x7200); a.EmitWord(0x1210); // D1 = unsigned byte
        if (guard == "extra-entry") a.Mark("external");
        bool compare = guard is "compare-register" or "compare-immediate" or "masked-bit" or
            "clobber" or "live-constant" or "impossible" or "unknown-high" or "mismatched-mask" or
            "partial-constant" or "compare-mask";
        if (compare)
        {
            if (guard is "mismatched-mask" or "partial-constant" or "compare-mask")
            {
                a.EmitWord(guard == "compare-mask" ? (ushort)0x7A25 : (ushort)0x7A3F);
                if (guard == "mismatched-mask") { a.EmitWord(0x0241); a.EmitWord(62); }
                else a.EmitWord(0xC245); // AND.W D5,D1
            }
            else { a.EmitWord(0x0281); a.EmitLong(guard == "masked-bit" ? 8u : 63u); }
            if (guard == "compare-immediate") { a.EmitWord(0x0C81); a.EmitLong(37); }
            else if (guard == "compare-mask") a.EmitWord(0xB285);
            else if (guard is "partial-constant" or "unknown-high" or "mismatched-mask")
            {
                a.EmitWord(0x3A3C); a.EmitWord(37); // MOVE.W #37,D5
                a.EmitWord(0xB285);
            }
            else
            {
                a.EmitWord(guard switch
                {
                    "clobber" => 0x7225, "impossible" => 0x7A40, "masked-bit" => 0x7A08,
                    _ => 0x7A25
                });
                a.EmitWord(guard == "clobber" ? (ushort)0xB281 : (ushort)0xB285);
            }
        }
        else
        {
            a.EmitWord(0x0801); a.EmitWord(guard == "outside-byte" ? (ushort)8 : (ushort)3);
        }
        a.EmitBranch(M68kCondition.NotEqual, "hit");
        a.EmitWord(0x5282);
        a.Mark("method:scan:BB1");
        a.EmitWord(0xB484);
        a.EmitBranch(M68kCondition.LessThan, "method:scan:BB2");
        a.EmitWord(0x70FF);
        Return(1, 128);
        a.Mark("hit");
        a.EmitWord(0x2002);
        Return(guard switch { "live-sample" => 3, "live-bound" => 17, "live-constant" => 33, _ => 1 },
            guard == "live-cursor" ? 129 : 128);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Opcode == (guard == "masked-bit" ? 0x57CA : 0x56CA)));
        if (fold)
        {
            if (guard == "compare-mask")
            {
                Assert.Contains(code, i => i.Opcode == 0x4601);
                var mask = Assert.Single(code, i => i.Opcode == 0x7A25);
                var read = Assert.Single(code, i => (i.Opcode & 0xFFF8) == 0x1218);
                Assert.True(mask.Offset < read.Offset);
                Assert.Contains(code, i => i.Opcode == 0xC205); // AND.B D5,D1
                Assert.DoesNotContain(code, i => i.Opcode == 0x0201);
                Assert.DoesNotContain(code, i => i.Opcode == 0x0C01);
            }
            else if (compare && guard != "masked-bit")
                Assert.Contains(code, i => i.Opcode == 0x0C01 && i.ExtensionWord == 37);
            else Assert.Contains(code, i => i.Opcode == 0x0818 && i.ExtensionWord == 3);
            Assert.All(code.Where(i => i.Opcode == 0x4E75),
                i => Assert.True(a.TryGetInstructionEffects(i.Offset, out _)));
        }

        void Return(int data, int addresses)
        {
            a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)addresses, 128,
                M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack,
                M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }
}

public static unsafe class ScanFixture
{
    public static int RangeByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 255, max = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 65535, max = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 32767, max = -32768;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = int.MaxValue, max = int.MinValue;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int FixedRange()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        int min = 255, max = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 127, max = -128;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeWide()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 1000, max = -1000;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < min) min = x;
            if (x > max) max = x;
        }
        return max - min;
    }

    public static int RangeReverse()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int min = 65535, max = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > max) max = x;
            if (x < min) min = x;
        }
        return max - min;
    }

    public static int CountSet()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 8) != 0) matches++;
        return matches;
    }

    public static int CountClear()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 64) == 0) matches++;
        return matches;
    }

    public static int CountTop()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 128) != 0) matches++;
        return matches;
    }

    public static int CountWordBit()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 512) != 0) matches++;
        return matches;
    }

    public static int CountMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 12) == 0) matches++;
        return matches;
    }

    public static int CountPattern()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 15) == 5) matches++;
        return matches;
    }

    public static int CountField()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 63) == 37) matches++;
        return matches;
    }

    public static int FindWordPattern()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 0x738) == 0x328) return i;
        return -1;
    }

    public static int FindEqualMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 8) == 8) return i;
        return -1;
    }

    public static int FindAllBits()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 37) == 37) return i;
        return -1;
    }

    public static int FixedSet()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        int matches = 0;
        for (int i = 0; i < count; i++) if ((p[i] & 1) != 0) matches++;
        return matches;
    }

    public static int FindBit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 8) != 0) return i;
        return -1;
    }

    public static int FindClear()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 64) == 0) return i;
        return -1;
    }

    public static int FixedBit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        for (int i = 0; i < count; i++) if ((p[i] & 8) != 0) return i;
        return -1;
    }

    public static int FindWordBit()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 512) != 0) return i;
        return -1;
    }

    public static int FindPattern()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 15) == 5) return i;
        return -1;
    }

    public static int AnySet()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if ((p[i] & 8) != 0) return 1;
        return 0;
    }

    public static int FindZero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if (p[i] == 0) return i;
        return -1;
    }

    public static int FindNonzero()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if (p[i] != 0) return i;
        return -1;
    }

    public static int FindLongZero()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if (p[i] == 0) return i;
        return -1;
    }

    public static int FindTarget()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] == target) return i;
        return -1;
    }

    public static int FindWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] != target) return i;
        return -1;
    }

    public static int FindHigh()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] > target) return i;
        return -1;
    }

    public static int FindLow()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (short)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] < target) return i;
        return -1;
    }

    public static int FindLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] >= target) return i;
        return -1;
    }

    public static int FindConst()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if (p[i] == 42) return i;
        return -1;
    }

    public static int AnyNonzero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++) if (p[i] != 0) return 1;
        return 0;
    }

    public static int AllBelow()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var target = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (p[i] >= target) return 0;
        return 1;
    }
}
