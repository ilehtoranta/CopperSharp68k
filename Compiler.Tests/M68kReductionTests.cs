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
    [InlineData(nameof(ReductionFixture.ReloadLong), 4, "max", -2147483648L, 36, 2596)]
    [InlineData(nameof(ReductionFixture.ReloadSigned), -2, "min", 32767L, 42, 2170)]
    [InlineData(nameof(ReductionFixture.MaxSByte), -1, "max", -128L, 36, 2144)]
    [InlineData(nameof(ReductionFixture.CountLiteral), 1, "literal", 0L, 30, 1974)]
    [InlineData(nameof(ReductionFixture.CountAtMost), 2, "le", 0L, 32, 2088)]
    [InlineData(nameof(ReductionFixture.CountDifferent), 1, "ne", 0L, 32, 2006)]
    [InlineData(nameof(ReductionFixture.MaxByte), 1, "max", 0L, 30, 2126)]
    [InlineData(nameof(ReductionFixture.MinByte), 1, "min", 255L, 34, 2132)]
    [InlineData(nameof(ReductionFixture.MinWord), 2, "min", 65535L, 34, 2132)]
    [InlineData(nameof(ReductionFixture.MaxWord), 2, "max", 0L, 30, 2126)]
    [InlineData(nameof(ReductionFixture.MinSigned), -2, "min", 32767L, 36, 2138)]
    [InlineData(nameof(ReductionFixture.MaxSigned), -2, "max", -32768L, 36, 2140)]
    [InlineData(nameof(ReductionFixture.MaxLong), 4, "max", -2147483648L, 34, 2524)]
    [InlineData(nameof(ReductionFixture.MinLong), 4, "min", 4294967295L, 30, 2508)]
    [InlineData(nameof(ReductionFixture.FixedMin), 2, "min", 65535L, 28, 2108)]
    [InlineData(nameof(ReductionFixture.FixedMax), 4, "max", -2147483648L, 28, 2500)]
    [InlineData(nameof(ReductionFixture.ReloadMax), 2, "max", 0L, 34, 2154)]
    [InlineData(nameof(ReductionFixture.ReloadMin), 1, "min", 255L, 38, 2152)]
    [InlineData(nameof(ReductionFixture.OrBytes), 1, "or", 0L, 24, 1224)]
    [InlineData(nameof(ReductionFixture.OrWords), 2, "or", 0L, 24, 1224)]
    [InlineData(nameof(ReductionFixture.AndBytes), 1, "and", -1L, 30, 1240)]
    [InlineData(nameof(ReductionFixture.AndWords), 2, "and", -1L, 30, 1240)]
    [InlineData(nameof(ReductionFixture.XorBytes), 1, "xor", 0L, 28, 1484)]
    [InlineData(nameof(ReductionFixture.XorWords), 2, "xor", 0L, 28, 1484)]
    [InlineData(nameof(ReductionFixture.XorLongs), 4, "xor", 1234L, 30, 2000)]
    [InlineData(nameof(ReductionFixture.OrLongs), 4, "or", 0L, 26, 1992)]
    [InlineData(nameof(ReductionFixture.FixedXor), 2, "xor", 0L, 22, 1460)]
    [InlineData(nameof(ReductionFixture.FixedAnd), 1, "and", 255L, 22, 1208)]
    [InlineData(nameof(ReductionFixture.CountHigh), 1, "gt", 0L, 32, 1944)]
    [InlineData(nameof(ReductionFixture.CountLow), 2, "lt", 0L, 32, 2076)]
    [InlineData(nameof(ReductionFixture.CountSigned), -2, "gt", 0L, 32, 2076)]
    [InlineData(nameof(ReductionFixture.CountLong), 4, "lt", 0L, 32, 2326)]
    [InlineData(nameof(ReductionFixture.CountEqual), 2, "eq", 0L, 32, 1896)]
    [InlineData(nameof(ReductionFixture.CountNonzero), 1, "nz", 0L, 28, 1990)]
    [InlineData(nameof(ReductionFixture.CountZero), 4, "zero", 0L, 28, 2122)]
    [InlineData(nameof(ReductionFixture.FixedCount), 1, "gt", 0L, 26, 1920)]
    [InlineData(nameof(ReductionFixture.FixedFullCount), 1, "gt", 0L, 28, 2300000)]
    [InlineData(nameof(ReductionFixture.CountConstant), 1, "const", 0L, 28, 1928)]
    [InlineData(nameof(ReductionFixture.WideSeed), 2, "min", 70000L, 36, 2264)]
    [InlineData(nameof(ReductionFixture.SeededOr), 1, "or", 0x12340000L, 28, 1232)]
    [InlineData(nameof(ReductionFixture.SeededXor), 2, "xor", 0x12340000L, 32, 1492)]
    [InlineData(nameof(ReductionFixture.SignedXor), -2, "xor", 0L, 30, 1996)]
    public void CompiledLoop(string entry, int width, string operation, long initial, int maxBytes, int maxCycles)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ReductionFixture).Assembly.Location,
            EntryPoint = typeof(ReductionFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        string assembly = asm.RenderAssembly(M68kCpuTarget.M68000);
        output.WriteLine(assembly);
        if (entry.StartsWith("Reload", StringComparison.Ordinal))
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
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal((uint)expected, cpu.State.D[0]);
            if (count is 64 or 65536)
            {
                output.WriteLine($"BENCH {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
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
    [InlineData("other-cpu", false)]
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
