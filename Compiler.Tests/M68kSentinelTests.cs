/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kSentinelTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(18, 1224, 20, 402, 18, 136, 18, 136, nameof(SentinelFixture.LengthByte), 1, "length")]
    [CpuBudget(20, 1234, 22, 405, 20, 137, 20, 137, nameof(SentinelFixture.LengthChar), 2, "length")]
    [CpuBudget(20, 1496, 22, 405, 20, 137, 20, 137, nameof(SentinelFixture.LengthLong), 4, "length")]
    [CpuBudget(18, 1224, 20, 402, 18, 136, 18, 136, nameof(SentinelFixture.LengthSByte), -1, "length")]
    [CpuBudget(16, 1216, 18, 401, 16, 135, 16, 135, nameof(SentinelFixture.EndByte), 1, "end")]
    [CpuBudget(24, 1250, 26, 407, 24, 139, 24, 139, nameof(SentinelFixture.EndWord), 2, "end")]
    [CpuBudget(20, 1228, 34, 702, 34, 333, 34, 333, nameof(SentinelFixture.PointerByte), 1, "pointer")]
    [CpuBudget(28, 1252, 34, 702, 34, 333, 34, 333, nameof(SentinelFixture.PointerWord), 2, "pointer")]
    [CpuBudget(28, 1252, 30, 410, 28, 140, 28, 140, nameof(SentinelFixture.SafeLength), 2, "safe")]
    [CpuBudget(38, 2404, 42, 857, 38, 203, 38, 203, nameof(SentinelFixture.BinsByte), 1, "inc")]
    [CpuBudget(40, 2912, 42, 918, 40, 330, 40, 330, nameof(SentinelFixture.BinsWord), 2, "inc")]
    [CpuBudget(40, 3808, 42, 1174, 40, 330, 40, 330, nameof(SentinelFixture.BinsLong), 4, "inc")]
    [CpuBudget(28, 2876, 30, 911, 28, 325, 28, 325, nameof(SentinelFixture.FixedBins), 2, "inc")]
    [CpuBudget(28, 3772, 30, 1167, 28, 325, 28, 325, nameof(SentinelFixture.FixedLongBins), 4, "inc")]
    [CpuBudget(40, 2912, 42, 918, 40, 330, 40, 330, nameof(SentinelFixture.DecBins), 2, "dec")]
    [CpuBudget(40, 3808, 42, 1174, 40, 330, 40, 330, nameof(SentinelFixture.AddBins), 4, "add")]
    [CpuBudget(44, 3172, 48, 985, 44, 331, 44, 331, nameof(SentinelFixture.Nibbles), 2, "nibble")]
    [CpuBudget(44, 4068, 48, 1241, 44, 331, 44, 331, nameof(SentinelFixture.MaskedBins), 4, "mask")]
    [CpuBudget(40, 3808, 42, 1174, 40, 330, 40, 330, nameof(SentinelFixture.Frequency), 4, "freq")]
    [CpuBudget(42, 2916, 46, 985, 42, 267, 42, 267, nameof(SentinelFixture.BinByteMask), 1, "mask")]
    [CpuBudget(56, 3666, 60, 1119, 56, 502, 56, 502, nameof(SentinelFixture.LimitByte), 1, "sad")]
    [CpuBudget(56, 4020, 60, 1119, 58, 508, 58, 508, nameof(SentinelFixture.LimitWord), 2, "sad")]
    [CpuBudget(56, 4520, 60, 1373, 58, 633, 58, 633, nameof(SentinelFixture.LimitSigned), -2, "sad")]
    [CpuBudget(58, 4172, 92, 2421, 82, 1562, 82, 1562, nameof(SentinelFixture.LimitSByte), -1, "sad")]
    [CpuBudget(50, 4116, 56, 1055, 52, 436, 52, 436, nameof(SentinelFixture.LimitLong), 4, "sad")]
    [CpuBudget(46, 3630, 48, 1111, 46, 498, 46, 498, nameof(SentinelFixture.FixedLimit), 1, "sad")]
    [CpuBudget(56, 3666, 60, 1119, 56, 502, 56, 502, nameof(SentinelFixture.LimitEqual), 1, "ge")]
    [CpuBudget(56, 3666, 60, 1119, 56, 502, 56, 502, nameof(SentinelFixture.LimitUnsigned), 1, "unsigned")]
    [CpuBudget(50, 5846, 52, 2458, 50, 524, 50, 524, nameof(SentinelFixture.SquareByte), 1, "square")]
    [CpuBudget(56, 7580, 88, 3551, 82, 1551, 82, 1551, nameof(SentinelFixture.SquareSigned), -2, "square")]
    [CpuBudget(44, 5818, 46, 2454, 44, 522, 44, 522, nameof(SentinelFixture.FixedSquare), 1, "square")]
    [CpuBudget(50, 5846, 52, 2458, 50, 524, 50, 524, nameof(SentinelFixture.SquareEqual), 1, "squarege")]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string name, int width, string operation)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(SentinelFixture).Assembly.Location,
            EntryPoint = typeof(SentinelFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bool scan = operation is "length" or "safe" or "end" or "pointer";
        bool histogram = operation is "inc" or "dec" or "add" or "mask" or "nibble" or "freq";
        bool fixedCount = name.StartsWith("Fixed", StringComparison.Ordinal);
        int stride = Math.Abs(width);
        int[] counts = fixedCount ? [64] : scan ? [64, 0, 1, 2, 127, 32768, 65536, 65537]
            : [64, 0, 1, 2, 17, 256, 32768, 65535];
        if (operation == "safe") Run(0, 0, 0, 0, 0);
        foreach (int count in counts)
        {
            if (scan)
            {
                // Place the terminator at the end of RAM so any lookahead fails.
                int start = bus.Memory.Length - (count + 1) * stride;
                for (int i = 0; i < count; i++)
                    Write(bus.Memory, start + i * stride, stride, i % 2 == 0 ? -1 : 1 << (stride * 8 - 1));
                Write(bus.Memory, start + count * stride, stride, 0);
                Run(start, 0, count, 0, operation == "end" ? start + count * stride : count, count == 64);
            }
            else if (histogram)
            {
                CheckBins(count, false);
                if (count == 64) CheckBins(count, true);
            }
            else
            {
                CheckDistance(count, int.MaxValue, count == 64);
                if (count == 64)
                    foreach (int limit in new[] { -1, 0, 1, 2, 63, 64, 127, 32767, 65535 })
                        CheckDistance(count, limit, false);
            }
        }

        void CheckBins(int count, bool overlap)
        {
            const int table = 0x80000;
            int input = overlap ? table : 0x20000;
            Array.Fill(bus.Memory, (byte)0xA5, table - 4, stride * 256 + 8);
            for (int i = 0; i < 256; i++)
                Write(bus.Memory, table + i * stride, stride, i % 3 == 0 ? -1 : i % 3 == 1 ? 0 : int.MaxValue);
            for (int i = 0; i < count; i++)
                bus.Memory[input + i] = (byte)(count == 32768 ? 255 : i % 5 == 0 ? 0 : i * 73 + 127);
            var expected = (byte[])bus.Memory.Clone();
            int mask = operation == "nibble" ? 15 : operation == "mask" ? 127 : 255;
            int change = operation == "dec" ? -1 : operation == "add" ? 3 : 1;
            for (int i = 0; i < count; i++)
            {
                int entry = table + (expected[input + i] & mask) * stride;
                Write(expected, entry, stride, unchecked(Read(expected, entry, width) + change));
            }
            Run(count == 0 ? -1 : input, count == 0 ? -1 : table, count, 0, count, count == 64 && !overlap);
            Assert.True(expected.AsSpan(table - 4, stride * 256 + 8)
                .SequenceEqual(bus.Memory.AsSpan(table - 4, stride * 256 + 8)));
        }

        void CheckDistance(int count, int limit, bool benchmark)
        {
            const int input = 0x20000;
            int[] edges = [0, 1, 2, 127, -128, 255, -1, 32767, -32768, 65535, int.MinValue, int.MaxValue];
            int sum = 0, read = 0;
            for (int i = 0; i < count; i++)
            {
                int x = edges[i % edges.Length], y = edges[(i + 1) % edges.Length];
                if (limit != int.MaxValue) { x = 1; y = 0; }
                Write(bus.Memory, input + i * stride, stride, x);
                Write(bus.Memory, 0x70000 + i * stride, stride, y);
                int delta = unchecked(Read(bus.Memory, input + i * stride, width) -
                    Read(bus.Memory, 0x70000 + i * stride, width));
                sum = unchecked(sum + (operation.StartsWith("square", StringComparison.Ordinal)
                    ? delta * delta : delta < 0 ? -delta : delta));
                read++;
                if (operation == "unsigned" ? (uint)sum > (uint)limit :
                    operation is "ge" or "squarege" ? sum >= limit : sum > limit) break;
            }
            // Only the samples through the first exceeding sum are readable.
            int right = bus.Memory.Length - read * stride;
            Array.Copy(bus.Memory, 0x70000, bus.Memory, right, read * stride);
            Run(count == 0 ? -1 : input, count == 0 ? -1 : right, count, limit, sum, benchmark);
        }

        void Run(int source, int second, int count, int limit, int expected, bool measure = false)
        {
            bus.WriteLong(0x2000, (uint)source);
            bus.WriteLong(0x2004, 0xDEAD0000u | (uint)count);
            bus.WriteLong(0x2008, (uint)second);
            bus.WriteLong(0x200C, (uint)limit);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
            for (int n = 0; n < 8000 + 100 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal((uint)expected, cpu.State.D[0]);
            if (measure)
            {
                output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("live-sample", false)]
    [InlineData("live-flags", false)]
    [InlineData("extra-entry", false)]
    [InlineData("wrong-step", false)]
    [InlineData("other-cpu", true)]
    public void ScanNeedsPrivateScratchAndUnitStep(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("method:scan:BB1");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2);
        if (variant == "extra-entry") a.Mark("external");
        a.EmitWord(0x1010); a.EmitWord(0x4A00);
        a.EmitBranch(M68kCondition.Equal, "exit");
        a.EmitWord(variant == "wrong-step" ? (ushort)0x5482 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, "method:scan:BB1");
        a.Mark("exit");
        Return(a, variant, 4);
        Assert.Equal(fold, HasOpcode(a, variant, 0xFFF8, 0x4A18));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("wrong-scale", false)]
    [InlineData("wrong-store", false)]
    [InlineData("changing-table", false)]
    [InlineData("live-sample", false)]
    [InlineData("other-cpu", true)]
    public void HistogramRequiresMatchingBinAccesses(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0285); a.EmitLong(65535);
        a.EmitWord(0x7400);
        a.Mark("method:bins:BB1");
        a.EmitWord(0xB485);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2);
        a.EmitWord(0x7000); a.EmitWord(0x1010);
        a.EmitWord(variant == "wrong-scale" ? (ushort)0xE588 : (ushort)0xD040);
        a.EmitWord(variant == "changing-table" ? (ushort)0x2040 : (ushort)0x2044);
        a.EmitWord(0xD1C0); a.EmitWord(0x3010); a.EmitWord(0x5240);
        a.EmitWord(variant == "wrong-store" ? (ushort)0x3081 : (ushort)0x3080);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "method:bins:BB1");
        a.Mark("exit");
        Return(a, variant, 32);
        Assert.Equal(fold, HasOpcode(a, variant, 0xFFF8, 0x5270));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("changing-limit", false)]
    [InlineData("wrong-negation", false)]
    [InlineData("external-arm", false)]
    [InlineData("live-flags", false)]
    [InlineData("other-cpu", true)]
    public void EarlyExitRequiresStableLimitAndPrivateNegation(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400); a.EmitWord(0x7200);
        a.EmitBranch(M68kCondition.True, "method:limit:BB1");
        a.Mark("method:limit:BB2");
        a.EmitWord(0x2045); a.EmitWord(0xD1C1);
        a.EmitWord(0x7C00); a.EmitWord(0x1C10);
        a.EmitWord(0x2044); a.EmitWord(0xD1C1);
        a.EmitWord(0x7000); a.EmitWord(0x1010);
        a.EmitWord(0x9C80); a.EmitWord(0x4A86);
        a.EmitBranch(M68kCondition.LessThan, "method:limit:BB3");
        a.Mark("method:limit:BB4");
        a.EmitWord(0xD486);
        a.EmitWord(variant == "changing-limit" ? (ushort)0xB480 : (ushort)0xB483);
        a.EmitBranch(M68kCondition.GreaterThan, "exit");
        a.EmitWord(0x5281);
        a.Mark("method:limit:BB1");
        a.EmitWord(0x0C81); a.EmitLong(64);
        a.EmitBranch(M68kCondition.LessThan, "method:limit:BB2");
        a.Mark("exit");
        a.EmitWord(0x2002);
        Return(a, variant, 1);
        a.Mark("method:limit:BB3");
        if (variant == "external-arm") a.Mark("external");
        a.EmitWord(variant == "wrong-negation" ? (ushort)0x4480 : (ushort)0x4486);
        a.EmitBranch(M68kCondition.True, "method:limit:BB4");
        Assert.Equal(fold, HasOpcode(a, variant, 0xFFF8, 0x5EC8));
    }

    private static void Return(M68kAssembler a, string variant, int live)
    {
        if (variant == "live-sample") live |= 1;
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            variant == "live-flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }

    private static bool HasOpcode(M68kAssembler a, string variant, int mask, int expected)
    {
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        return M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & mask) == expected);
    }

    private static int Read(byte[] data, int at, int width) => width switch
    {
        1 => data[at], -1 => (sbyte)data[at],
        2 => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)),
        -2 => BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(at)),
        _ => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at))
    };

    private static void Write(byte[] data, int at, int width, int value)
    {
        if (width == 1) data[at] = (byte)value;
        else if (width == 2) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), (ushort)value);
        else BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(at), value);
    }
}

public static unsafe class SentinelFixture
{
    public static int LengthByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return i;
    }

    public static int LengthChar()
    {
        var p = (char*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return i;
    }

    public static int LengthLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return i;
    }

    public static int LengthSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return i;
    }

    public static int EndByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return (int)(p + i);
    }

    public static int EndWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int i = 0;
        while (p[i] != 0) i++;
        return (int)(p + i);
    }

    public static int PointerByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var cursor = p;
        while (*cursor != 0) cursor++;
        return (int)(cursor - p);
    }

    public static int PointerWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var cursor = p;
        while (*cursor != 0) cursor++;
        return (int)(cursor - p);
    }

    public static int SafeLength()
    {
        var p = (char*)APTR.ReadUInt32((APTR)0x2000, 0);
        if (p == null) return 0;
        int i = 0;
        while (p[i] != 0) i++;
        return i;
    }

    public static int BinsByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]++;
        return count;
    }

    public static int BinsWord()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]++;
        return count;
    }

    public static int BinsLong()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]++;
        return count;
    }

    public static int FixedBins()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var bins = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]++;
        return count;
    }

    public static int FixedLongBins()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var bins = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]++;
        return count;
    }

    public static int DecBins()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]]--;
        return count;
    }

    public static int AddBins()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]] += 3;
        return count;
    }

    public static int Nibbles()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i] & 15]++;
        return count;
    }

    public static int MaskedBins()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i] & 127]++;
        return count;
    }

    public static int Frequency()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i]] += 1;
        return count;
    }

    public static int BinByteMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var bins = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) bins[p[i] & 127]++;
        return count;
    }

    public static int LimitByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int LimitWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int LimitSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int LimitSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (sbyte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int LimitLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int FixedLimit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int LimitEqual()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
            if (sum >= limit) break;
        }
        return sum;
    }

    public static int LimitUnsigned()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (uint)APTR.ReadUInt32((APTR)0x200C, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += (uint)(d < 0 ? -d : d);
            if (sum > limit) break;
        }
        return (int)sum;
    }

    public static int SquareByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int SquareSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int FixedSquare()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
            if (sum > limit) break;
        }
        return sum;
    }

    public static int SquareEqual()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var limit = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
            if (sum >= limit) break;
        }
        return sum;
    }
}
