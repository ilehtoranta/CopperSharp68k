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

public sealed class M68kReductionTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(32, 2336, 34, 734, 32, 204, 32, 204, nameof(ReductionFixture.ReloadLong), 4, "max", -2147483648L)]
    [CpuBudget(36, 2158, 38, 794, 36, 266, 36, 266, nameof(ReductionFixture.ReloadSigned), -2, "min", 32767L)]
    [CpuBudget(32, 2136, 36, 789, 30, 269, 30, 269, nameof(ReductionFixture.MaxSByte), -1, "max", -128L)]
    [CpuBudget(28, 1970, 32, 723, 28, 252, 28, 252, nameof(ReductionFixture.CountLiteral), 1, "literal", 0L)]
    [CpuBudget(30, 2080, 32, 723, 30, 233, 30, 233, nameof(ReductionFixture.CountAtMost), 2, "le", 0L)]
    [CpuBudget(30, 2002, 32, 723, 30, 262, 30, 262, nameof(ReductionFixture.CountDifferent), 1, "ne", 0L)]
    [CpuBudget(28, 2122, 30, 784, 28, 265, 28, 265, nameof(ReductionFixture.MaxByte), 1, "max", 0L)]
    [CpuBudget(30, 2124, 34, 786, 32, 264, 32, 264, nameof(ReductionFixture.MinByte), 1, "min", 255L)]
    [CpuBudget(30, 2124, 34, 786, 32, 264, 32, 264, nameof(ReductionFixture.MinWord), 2, "min", 65535L)]
    [CpuBudget(28, 2122, 30, 784, 28, 265, 28, 265, nameof(ReductionFixture.MaxWord), 2, "max", 0L)]
    [CpuBudget(34, 2134, 36, 788, 34, 266, 34, 266, nameof(ReductionFixture.MinSigned), -2, "min", 32767L)]
    [CpuBudget(34, 2136, 36, 788, 34, 267, 34, 267, nameof(ReductionFixture.MaxSigned), -2, "max", -32768L)]
    [CpuBudget(32, 2520, 34, 786, 32, 268, 32, 268, nameof(ReductionFixture.MaxLong), 4, "max", -2147483648L)]
    [CpuBudget(28, 2504, 30, 784, 28, 264, 28, 264, nameof(ReductionFixture.MinLong), 4, "min", 4294967295L)]
    [CpuBudget(24, 2100, 26, 780, 26, 262, 26, 262, nameof(ReductionFixture.FixedMin), 2, "min", 65535L)]
    [CpuBudget(26, 2496, 26, 780, 26, 266, 26, 266, nameof(ReductionFixture.FixedMax), 4, "max", -2147483648L)]
    [CpuBudget(30, 2146, 32, 790, 30, 265, 30, 265, nameof(ReductionFixture.ReloadMax), 2, "max", 0L)]
    [CpuBudget(32, 2140, 36, 790, 34, 264, 34, 264, nameof(ReductionFixture.ReloadMin), 1, "min", 255L)]
    [CpuBudget(22, 1220, 24, 528, 22, 134, 22, 134, nameof(ReductionFixture.OrBytes), 1, "or", 0L)]
    [CpuBudget(22, 1220, 24, 528, 22, 134, 22, 134, nameof(ReductionFixture.OrWords), 2, "or", 0L)]
    [CpuBudget(26, 1228, 28, 530, 28, 135, 28, 135, nameof(ReductionFixture.AndBytes), 1, "and", -1L)]
    [CpuBudget(26, 1228, 28, 530, 28, 135, 28, 135, nameof(ReductionFixture.AndWords), 2, "and", -1L)]
    [CpuBudget(24, 1476, 26, 592, 24, 198, 24, 198, nameof(ReductionFixture.XorBytes), 1, "xor", 0L)]
    [CpuBudget(24, 1476, 26, 592, 24, 198, 24, 198, nameof(ReductionFixture.XorWords), 2, "xor", 0L)]
    [CpuBudget(28, 1996, 30, 594, 28, 198, 28, 198, nameof(ReductionFixture.XorLongs), 4, "xor", 1234L)]
    [CpuBudget(22, 1604, 24, 528, 22, 134, 22, 134, nameof(ReductionFixture.OrLongs), 4, "or", 0L)]
    [CpuBudget(18, 1452, 18, 586, 18, 196, 18, 196, nameof(ReductionFixture.FixedXor), 2, "xor", 0L)]
    [CpuBudget(18, 1200, 20, 524, 20, 132, 20, 132, nameof(ReductionFixture.FixedAnd), 1, "and", 255L)]
    [CpuBudget(30, 1940, 32, 723, 30, 231, 30, 231, nameof(ReductionFixture.CountHigh), 1, "gt", 0L)]
    [CpuBudget(30, 2068, 32, 723, 30, 231, 30, 231, nameof(ReductionFixture.CountLow), 2, "lt", 0L)]
    [CpuBudget(30, 2068, 32, 723, 30, 231, 30, 231, nameof(ReductionFixture.CountSigned), -2, "gt", 0L)]
    [CpuBudget(30, 2322, 32, 723, 30, 230, 30, 230, nameof(ReductionFixture.CountLong), 4, "lt", 0L)]
    [CpuBudget(30, 1888, 32, 723, 30, 201, 30, 201, nameof(ReductionFixture.CountEqual), 2, "eq", 0L)]
    [CpuBudget(26, 1986, 28, 720, 26, 261, 26, 261, nameof(ReductionFixture.CountNonzero), 1, "nz", 0L)]
    [CpuBudget(26, 2118, 28, 720, 26, 199, 26, 199, nameof(ReductionFixture.CountZero), 4, "zero", 0L)]
    [CpuBudget(24, 1916, 24, 717, 24, 229, 24, 229, nameof(ReductionFixture.FixedCount), 1, "gt", 0L)]
    [CpuBudget(24, 2228284, 24, 720909, 24, 262149, 24, 262149, nameof(ReductionFixture.FixedFullCount), 1, "gt", 0L)]
    [CpuBudget(26, 1924, 28, 720, 26, 230, 26, 230, nameof(ReductionFixture.CountConstant), 1, "const", 0L)]
    [CpuBudget(34, 2260, 38, 789, 34, 265, 34, 265, nameof(ReductionFixture.WideSeed), 2, "min", 70000L)]
    [CpuBudget(26, 1228, 28, 530, 26, 134, 26, 134, nameof(ReductionFixture.SeededOr), 1, "or", 0x12340000L)]
    [CpuBudget(28, 1484, 30, 594, 28, 198, 28, 198, nameof(ReductionFixture.SeededXor), 2, "xor", 0x12340000L)]
    [CpuBudget(26, 1480, 28, 594, 26, 199, 26, 199, nameof(ReductionFixture.SignedXor), -2, "xor", 0L)]
    [CpuBudget(24, 1224, 26, 530, 24, 135, 24, 135, nameof(ReductionFixture.SignedAnd), -2, "and", -1L)]
    [CpuBudget(24, 1224, 26, 530, 24, 135, 24, 135, nameof(ReductionFixture.SignedOr), -2, "or", 0L)]
    [CpuBudget(30, 1996, 32, 722, 30, 262, 30, 262, nameof(ReductionFixture.WideSignedXor), -2, "xor", 0x12340000L)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int width, string operation, long initial)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ReductionFixture).Assembly.Location,
            EntryPoint = typeof(ReductionFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(asm);
        string assembly = asm.RenderAssembly(cpuTarget);
        output.WriteLine(assembly);
        if (cpuTarget == M68kCpuTarget.M68000 && entry.StartsWith("Reload", StringComparison.Ordinal))
            Assert.Contains($"-{Math.Abs(width)}(a", assembly);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x90000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint address = 0x20000;
        int stride = Math.Abs(width);
        int[] counts = entry == nameof(ReductionFixture.FixedFullCount) ? [65536]
            : entry.StartsWith("Fixed", StringComparison.Ordinal)
            ? [64] : [64, 0, 1, 2, 3, 5, 15, 16, 32768, 65535];
        foreach (int count in counts)
        {
            long threshold = width == 1 ? 127 : width == 2 ? 32768 : -1;
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : address);
            bus.WriteLong(0x2004, 0xdead0000u | (uint)count);
            bus.WriteLong(0x2008, (uint)threshold);
            bus.WriteLong(0x80000, 0x1000);
            long expected = initial;
            for (int i = 0; i < count; i++)
            {
                uint at = address + (uint)(i * stride);
                uint raw = unchecked((uint)(i * 0x9e3779b9 + 71));
                if (i == 1) raw = (uint)threshold;
                if (i == 2) raw = 0;
                if (i == 3) raw = uint.MaxValue;
                if (i == 4) raw = 1u << (stride * 8 - 1);
                if (count == 15) raw = (uint)(15 - i);
                if (count == 16) raw = (uint)i;
                if (count >= 65535) raw = operation switch
                {
                    "gt" or "const" => width == 1 ? 255u : 32767u,
                    "lt" => width == 2 ? 0u : 0x80000000u,
                    "eq" => (uint)threshold, "nz" => 1u, "zero" => 0u, _ => raw
                };
                if (stride == 1) bus.Memory[at] = (byte)raw;
                else if (stride == 2) bus.WriteWord(at, (ushort)raw);
                else bus.WriteLong(at, raw);
                long sample = width switch
                {
                    1 => (byte)raw, -1 => (sbyte)raw, 2 => (ushort)raw, -2 => (short)raw,
                    _ when entry == "MinLong" => raw, _ => (int)raw
                };
                expected = operation switch
                {
                    "min" => Math.Min(expected, sample), "max" => Math.Max(expected, sample),
                    "or" => expected | sample, "and" => expected & sample, "xor" => expected ^ sample,
                    "gt" => expected + (sample > threshold ? 1 : 0),
                    "lt" => expected + (sample < threshold ? 1 : 0),
                    "eq" => expected + (sample == threshold ? 1 : 0),
                    "nz" => expected + (sample != 0 ? 1 : 0),
                    "zero" => expected + (sample == 0 ? 1 : 0),
                    "const" => expected + (sample > 127 ? 1 : 0),
                    "literal" => expected + (sample > 42 ? 1 : 0),
                    "le" => expected + (sample <= threshold ? 1 : 0),
                    "ne" => expected + (sample != threshold ? 1 : 0),
                    _ => throw new InvalidOperationException()
                };
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal((uint)expected, cpu.State.D[0]);
            if (count is 64 or 65536)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("count", true)]
    [InlineData("live-bound", true)]
    [InlineData("live-index", false)]
    [InlineData("live-value", false)]
    [InlineData("live-cursor", false)]
    [InlineData("live-flags", false)]
    [InlineData("wide-bound", false)]
    [InlineData("wrong-update", false)]
    [InlineData("changing-threshold", false)]
    [InlineData("different-source", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void GuardedLoopRequiresStableInputsAndPrivateScratch(string guard, bool fold)
    {
        var a = new M68kAssembler();
        if (guard != "wide-bound") { a.EmitWord(0x0285); a.EmitLong(65535); }
        a.EmitWord(0x7600); // D3 = result
        a.EmitWord(0x7400); // D2 = index
        a.EmitBranch(M68kCondition.True, "method:reduce:BB1");
        a.Mark("method:reduce:BB2");
        a.EmitWord(0x5282);
        a.Mark("method:reduce:BB1");
        a.EmitWord(0xB485); // CMP.L D5,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2044); a.EmitWord(0xD1C2);
        a.EmitWord(0x1210); // MOVE.B (A0),D1
        if (guard == "extra-entry") a.Mark("external");
        if (guard is "count" or "changing-threshold")
        {
            a.EmitWord(guard == "count" ? (ushort)0xB206 : (ushort)0xB203);
            a.EmitBranch(M68kCondition.LowerOrSame, "method:reduce:BB2");
            a.EmitWord(0x5283);
        }
        else
        {
            a.EmitWord(0x7000); a.EmitWord(0x1001);
            a.EmitWord(0xB083);
            a.EmitBranch(M68kCondition.LessOrEqual, "method:reduce:BB2");
            if (guard == "different-source")
            {
                a.EmitWord(0x2046); a.EmitWord(0xD1C2); a.EmitWord(0x1210);
            }
            a.EmitWord(0x7600);
            a.EmitWord(guard == "wrong-update" ? (ushort)0x1606 : (ushort)0x1601);
        }
        a.EmitBranch(M68kCondition.True, "method:reduce:BB2");
        a.Mark("exit");
        int data = guard switch { "live-index" => 12, "live-value" => 10, "live-bound" => 40, _ => 8 };
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)(guard == "live-cursor" ? 129 : 128), 128,
            guard == "live-flags" ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
        if (guard == "live-bound") Assert.Contains(code, i => i.Opcode == 0x51CA);
    }

    [Theory]
    [InlineData(0x8018, "or.b", true)]
    [InlineData(0x8058, "or.w", true)]
    [InlineData(0xC018, "and.b", true)]
    [InlineData(0xC058, "and.w", true)]
    [InlineData(0xB018, "cmp.b", false)]
    [InlineData(0xB058, "cmp.w", false)]
    [InlineData(0x4A18, "tst.b", false)]
    [InlineData(0x4A58, "tst.w", false)]
    [InlineData(0x4A98, "tst.l", false)]
    public void PostincrementEffectsIncludeReadAndCursor(int opcode, string mnemonic, bool updatesValue)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)opcode);
        a.EmitWord(0x4E75);
        Assert.Contains(mnemonic + "\t(a0)+", a.RenderAssembly(M68kCpuTarget.M68000));
        Assert.True(M68kInstructionDataflow.Analyze(a).TryGetFacts(0, out var facts));
        var effects = facts.Effects;
        Assert.False(effects.IsBarrier);
        Assert.Equal(1, effects.UsesAddress);
        Assert.Equal(1, effects.DefinesAddress);
        Assert.Equal(updatesValue ? 1 : 0, effects.DefinesData);
        Assert.Equal(M68kMemorySet.Indirect, effects.ReadsMemory);
        Assert.Equal(M68kMemorySet.None, effects.WritesMemory);
        Assert.Equal(M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, effects.WritesConditions);
    }
}

public static unsafe class ReductionFixture
{
    public static int ReloadLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -2147483648;
        for (int i = 0; i < count; i++) if (p[i] > result) result = p[i];
        return result;
    }

    public static int ReloadSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 32767;
        for (int i = 0; i < count; i++) if (p[i] < result) result = p[i];
        return result;
    }

    public static int MaxSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -128;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static int CountLiteral()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] > 42) result++;
        return result;
    }

    public static int CountAtMost()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] <= threshold) result++;
        return result;
    }

    public static int CountDifferent()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] != threshold) result++;
        return result;
    }

    public static int WideSeed()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 70000;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int SeededOr()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0x12340000;
        for (int i = 0; i < count; i++) result |= p[i];
        return result;
    }

    public static int SeededXor()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0x12340000;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int SignedXor()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int SignedAnd()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -1;
        for (int i = 0; i < count; i++) result &= p[i];
        return result;
    }

    public static int SignedOr()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++)
        {
            int value = p[i];
            result |= value;
        }
        return result;
    }

    public static int WideSignedXor()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0x12340000;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int MaxByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static int MinByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 255;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int MinWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 65535;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int MaxWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static int MinSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 32767;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int MaxSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -32768;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static int MaxLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -2147483648;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static uint MinLong()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint result = 4294967295;
        for (int i = 0; i < count; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int FixedMin()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int result = 65535;
        for (int i = 0; i < 64; i++)
        {
            var sample = p[i];
            if (sample < result) result = sample;
        }
        return result;
    }

    public static int FixedMax()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int result = -2147483648;
        for (int i = 0; i < 64; i++)
        {
            var sample = p[i];
            if (sample > result) result = sample;
        }
        return result;
    }

    public static int ReloadMax()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] > result) result = p[i];
        return result;
    }

    public static int ReloadMin()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 255;
        for (int i = 0; i < count; i++) if (p[i] < result) result = p[i];
        return result;
    }

    public static int OrBytes()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result |= p[i];
        return result;
    }

    public static int OrWords()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result |= p[i];
        return result;
    }

    public static int AndBytes()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -1;
        for (int i = 0; i < count; i++) result &= p[i];
        return result;
    }

    public static int AndWords()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = -1;
        for (int i = 0; i < count; i++) result &= p[i];
        return result;
    }

    public static int XorBytes()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int XorWords()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int XorLongs()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 1234;
        for (int i = 0; i < count; i++) result ^= p[i];
        return result;
    }

    public static int OrLongs()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) result |= p[i];
        return result;
    }

    public static int FixedXor()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int result = 0;
        for (int i = 0; i < 64; i++) result ^= p[i];
        return result;
    }

    public static int FixedAnd()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int result = 255;
        for (int i = 0; i < 64; i++) result &= p[i];
        return result;
    }

    public static int CountHigh()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] > threshold) result++;
        return result;
    }

    public static int CountLow()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] < threshold) result++;
        return result;
    }

    public static int CountSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (short)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] > threshold) result++;
        return result;
    }

    public static int CountLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] < threshold) result++;
        return result;
    }

    public static int CountEqual()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] == threshold) result++;
        return result;
    }

    public static int CountNonzero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] != 0) result++;
        return result;
    }

    public static int CountZero()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] == 0) result++;
        return result;
    }

    public static int FixedCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < 64; i++) if (p[i] > threshold) result++;
        return result;
    }

    public static int FixedFullCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2008, 0);
        int result = 0;
        for (int i = 0; i < 65536; i++) if (p[i] > threshold) result++;
        return result;
    }

    public static int CountConstant()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int result = 0;
        for (int i = 0; i < count; i++) if (p[i] > 127) result++;
        return result;
    }
}
