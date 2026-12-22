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
    [CpuBudget(44, 3046, 48, 1047, 44, 398, 44, 398, nameof(ScanFixture.RangeByte), 1, "range")]
    [CpuBudget(50, 3062, 54, 1051, 50, 401, 50, 401, nameof(ScanFixture.RangeWord), 2, "range")]
    [CpuBudget(52, 3066, 56, 1052, 52, 403, 52, 403, nameof(ScanFixture.RangeSigned), -2, "range")]
    [CpuBudget(50, 3578, 54, 1050, 50, 403, 50, 403, nameof(ScanFixture.RangeLong), 4, "range")]
    [CpuBudget(38, 3022, 40, 1041, 38, 396, 38, 396, nameof(ScanFixture.FixedRange), 1, "range")]
    [CpuBudget(50, 3066, 70, 1538, 64, 933, 64, 933, nameof(ScanFixture.RangeSByte), -1, "range")]
    [CpuBudget(50, 3314, 52, 1048, 50, 399, 50, 399, nameof(ScanFixture.RangeWide), 1, "range")]
    [CpuBudget(44, 3046, 48, 1047, 44, 398, 44, 398, nameof(ScanFixture.RangeReverse), 2, "range")]
    [CpuBudget(30, 2184, 32, 721, 30, 231, 30, 231, nameof(ScanFixture.CountSet), 1, "count")]
    [CpuBudget(30, 2188, 32, 721, 30, 233, 30, 233, nameof(ScanFixture.CountClear), 1, "count")]
    [CpuBudget(28, 1928, 30, 721, 28, 231, 28, 231, nameof(ScanFixture.CountTop), 1, "count")]
    [CpuBudget(32, 2564, 34, 849, 32, 293, 32, 293, nameof(ScanFixture.CountWordBit), 2, "count")]
    [CpuBudget(32, 2408, 34, 849, 32, 279, 32, 279, nameof(ScanFixture.CountMask), 1, "count")]
    [CpuBudget(34, 2640, 58, 1254, 34, 331, 34, 331, nameof(ScanFixture.CountPattern), 1, "count")]
    [CpuBudget(24, 2160, 24, 715, 24, 229, 24, 229, nameof(ScanFixture.FixedSet), 1, "count")]
    [CpuBudget(40, 1504, 40, 532, 40, 140, 40, 140, nameof(ScanFixture.FindBit), 1, "find")]
    [CpuBudget(40, 1504, 40, 532, 40, 140, 40, 140, nameof(ScanFixture.FindClear), 1, "find")]
    [CpuBudget(28, 1468, 28, 524, 28, 134, 28, 134, nameof(ScanFixture.FixedBit), 1, "find")]
    [CpuBudget(42, 1888, 44, 660, 42, 204, 42, 204, nameof(ScanFixture.FindWordBit), 2, "find")]
    [CpuBudget(44, 2016, 54, 1168, 44, 268, 44, 268, nameof(ScanFixture.FindPattern), 1, "find")]
    [CpuBudget(32, 1488, 36, 528, 32, 136, 32, 136, nameof(ScanFixture.AnySet), 1, "any")]
    [CpuBudget(40, 1252, 40, 533, 40, 141, 40, 141, nameof(ScanFixture.FindZero), 1, "find")]
    [CpuBudget(40, 1252, 40, 533, 40, 141, 40, 141, nameof(ScanFixture.FindNonzero), 2, "find")]
    [CpuBudget(40, 1508, 40, 533, 40, 141, 40, 141, nameof(ScanFixture.FindLongZero), 4, "find")]
    [CpuBudget(44, 1268, 44, 536, 44, 142, 44, 142, nameof(ScanFixture.FindTarget), 1, "find")]
    [CpuBudget(44, 1268, 44, 536, 44, 142, 44, 142, nameof(ScanFixture.FindWord), 2, "find")]
    [CpuBudget(44, 1268, 44, 536, 44, 142, 44, 142, nameof(ScanFixture.FindHigh), 1, "find")]
    [CpuBudget(44, 1268, 44, 536, 44, 142, 44, 142, nameof(ScanFixture.FindLow), -2, "find")]
    [CpuBudget(44, 1652, 44, 536, 44, 142, 44, 142, nameof(ScanFixture.FindLong), 4, "find")]
    [CpuBudget(42, 1256, 44, 534, 42, 142, 42, 142, nameof(ScanFixture.FindConst), 1, "find")]
    [CpuBudget(34, 1240, 36, 530, 34, 138, 34, 138, nameof(ScanFixture.AnyNonzero), 1, "any")]
    [CpuBudget(38, 1256, 40, 533, 38, 139, 38, 139, nameof(ScanFixture.AllBelow), 2, "all")]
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
        a.EmitWord(0x0801); a.EmitWord(guard == "outside-byte" ? (ushort)8 : (ushort)3);
        a.EmitBranch(M68kCondition.NotEqual, "hit");
        a.EmitWord(0x5282);
        a.Mark("method:scan:BB1");
        a.EmitWord(0xB484);
        a.EmitBranch(M68kCondition.LessThan, "method:scan:BB2");
        a.EmitWord(0x70FF);
        Return(1, 128);
        a.Mark("hit");
        a.EmitWord(0x2002);
        Return(guard switch { "live-sample" => 3, "live-bound" => 17, _ => 1 },
            guard == "live-cursor" ? 129 : 128);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Opcode == 0x56CA));
        if (fold)
        {
            Assert.Contains(code, i => i.Opcode == 0x0818 && i.ExtensionWord == 3);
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
