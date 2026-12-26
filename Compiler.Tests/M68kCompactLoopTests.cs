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

public sealed class M68kCompactLoopTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(20, 6456, 22, 1678, 20, 388, 20, 388, nameof(CompactLoopFixture.Copy256), 4, 4, 256)]
    [CpuBudget(18, 128, 18, 26, 18, 7, 18, 7, nameof(CompactLoopFixture.CopyFour), 4, 4, 4)]
    [CpuBudget(20, 3320, 22, 1262, 20, 292, 20, 292, nameof(CompactLoopFixture.Copy192), 1, 1, 192)]
    [CpuBudget(28, 1748, 30, 659, 28, 199, 28, 199, nameof(CompactLoopFixture.ByteToWord), 1, 2, 0)]
    [CpuBudget(28, 2004, 30, 659, 28, 199, 28, 199, nameof(CompactLoopFixture.ByteToLong), 1, 4, 0)]
    [CpuBudget(28, 2000, 32, 723, 28, 262, 28, 262, nameof(CompactLoopFixture.SignedByteToWord), -1, 2, 0)]
    [CpuBudget(30, 2512, 32, 787, 28, 262, 28, 262, nameof(CompactLoopFixture.SignedByteToLong), -1, 4, 0)]
    [CpuBudget(28, 2004, 30, 659, 28, 199, 28, 199, nameof(CompactLoopFixture.WordToLong), 2, 4, 0)]
    [CpuBudget(26, 2000, 26, 657, 26, 198, 26, 198, nameof(CompactLoopFixture.SignedWordToLong), -2, 4, 0)]
    [CpuBudget(26, 1744, 30, 659, 26, 198, 26, 198, nameof(CompactLoopFixture.WordToByte), 2, 1, 0)]
    [CpuBudget(26, 2000, 26, 657, 26, 198, 26, 198, nameof(CompactLoopFixture.LongToByte), 4, 1, 0)]
    [CpuBudget(26, 2000, 26, 657, 26, 198, 26, 198, nameof(CompactLoopFixture.LongToWord), 4, 2, 0)]
    [CpuBudget(22, 1980, 22, 653, 22, 197, 22, 197, nameof(CompactLoopFixture.FixedExpand), 1, 4, 64)]
    [CpuBudget(20, 1976, 22, 654, 20, 196, 20, 196, nameof(CompactLoopFixture.FixedTruncate), 4, 2, 64)]
    [CpuBudget(72, 1042, 80, 314, 72, 107, 72, 107, nameof(CompactLoopFixture.ByteRows), 0, 1, 0)]
    [CpuBudget(62, 1226, 70, 389, 62, 121, 62, 121, nameof(CompactLoopFixture.WordRows), 0, 2, 0)]
    [CpuBudget(34, 434, 36, 104, 34, 42, 34, 42, nameof(CompactLoopFixture.FixedByteRows), 0, 1, 8)]
    [CpuBudget(34, 596, 34, 136, 34, 55, 34, 55, nameof(CompactLoopFixture.FixedWordRows), 0, 2, 8)]
    [CpuBudget(48, 1488, 54, 557, 48, 165, 48, 165, nameof(CompactLoopFixture.ByteRows), 0, 1, 0, false)]
    [CpuBudget(50, 1496, 58, 559, 50, 166, 50, 166, nameof(CompactLoopFixture.WordRows), 0, 2, 0, false)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int source, int dest, int fixedCount,
        bool widen = true)
    {
        bool rows = source == 0;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(CompactLoopFixture).Assembly.Location,
            EntryPoint = typeof(CompactLoopFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = new() { WidenAlignedRamTransfers = rows && widen },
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
        var bus = new TestBus(0x110000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int a = 0x20000;
        int benchmark = fixedCount != 0 ? fixedCount : rows ? 8 : 64;
        var sample = (benchmark, rows ? 8 : 1);
        (int, int)[] sizes = fixedCount != 0 ? [sample] : rows
            ? [sample, (0, 4), (5, 0), (1, 3), (2, 3), (3, 3), (4, 3), (5, 3), (6, 3), (7, 3), (19, 3), (65535, 1)]
            : [sample, (0, 1), (1, 1), (13, 1), (32768, 1), (65535, 1)];
        foreach (var (count, height) in sizes)
        {
            // The overlapping case makes read/write order observable.
            int b = count == 13 ? a + 2 : 0x90000;
            if (rows && !widen && dest == 1) b++;
            uint pattern = count switch { 2 => 0xabcd0000, 3 => 0x1234ffff, 5 => 0x80000080, _ => 0xdead80f1 };
            bool empty = count == 0 || height == 0;
            bus.WriteLong(0x2000, empty ? uint.MaxValue : a);
            bus.WriteLong(0x2004, empty ? uint.MaxValue : (uint)b);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)count);
            bus.WriteLong(0x200c, 0xbeef0000u | (uint)height);
            bus.WriteLong(0x2018, pattern);
            bus.WriteLong(0x100000, 0x1000);
            bus.Memory.AsSpan(0x90000, 0x60000).Fill(0xcc);
            for (int i = 0; i < 0x40000; i++) bus.Memory[a + i] = (byte)(13 * i + 71);
            bus.WriteLong(a, 0xff008001);
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            for (int y = 0; y < height; y++)
            for (int i = 0; i < count; i++)
            {
                uint src = (uint)(a + i * Math.Abs(source));
                uint dst = (uint)(b + dest * (16 * y + i));
                uint value = source switch
                {
                    0 => pattern,
                    -1 => unchecked((uint)(sbyte)expected.Memory[src]),
                    -2 => unchecked((uint)(short)expected.ReadWord(src)),
                    1 => expected.Memory[src],
                    2 => expected.ReadWord(src),
                    _ => expected.ReadLong(src)
                };
                if (dest == 1) expected.Memory[dst] = (byte)value;
                else if (dest == 2) expected.WriteWord(dst, (ushort)value);
                else expected.WriteLong(dst, value);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 8000 + 100 * count * height && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x100004u, cpu.State.A[7]);
            Assert.True(expected.Memory.AsSpan(a - 4, 0xd0008).SequenceEqual(bus.Memory.AsSpan(a - 4, 0xd0008)),
                $"Unexpected memory at {count} columns and {height} rows");
            if ((count, height) == sample)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry}{(widen ? "" : "Narrow")} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData(192, false, 2)]
    [InlineData(193, false, 1)]
    [InlineData(192, true, 0)]
    [InlineData(65537, false, 0)]
    public void BottomTestedCopyRespectsMaterializedLimit(int count, bool live, int moves)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:copy:BB1");
        a.Mark("body");
        a.EmitWord(0x2243); a.EmitWord(0xD3C2);
        a.EmitWord(0x2044); a.EmitWord(0xD1C2);
        a.EmitWord(0x1010); a.EmitWord(0x1280);
        a.EmitWord(0x5282);
        a.Mark("method:copy:BB1");
        a.EmitWord(0x203C); a.EmitLong((uint)count);
        a.EmitWord(0xB480);
        a.EmitBranch(M68kCondition.LessThan, "body");
        Exit(a, live ? 1 : 0, 128);
        a.OptimizeForM68000();
        output.WriteLine(a.RenderAssembly(M68kCpuTarget.M68000));
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(moves, code.Count(i => i.Opcode == 0x12D8));
        var bus = new TestBus(0x60000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x50000, 0x1000);
        bus.Memory[0x20000] = 0xa5;
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x50000);
        cpu.State.D[3] = 0x20001;
        cpu.State.D[4] = 0x20000;
        for (int n = 0; n < 16 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        if (live) Assert.Equal((uint)count, cpu.State.D[0]);
        Assert.True(bus.Memory.AsSpan(0x20001, count).IndexOfAnyExcept((byte)0xa5) < 0);
        Assert.Equal(0, bus.Memory[0x20001 + count]);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("counter-read", false)]
    [InlineData("counter-live", false)]
    [InlineData("seed-flags", false)]
    [InlineData("entry", false)]
    [InlineData("other-cpu", true)]
    public void FullUnrollRequiresIndependentBody(string guard, bool unroll)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7403);
        a.Mark("loop");
        if (guard == "entry") a.Mark("external");
        a.EmitWord(guard switch
        {
            "counter-read" => (ushort)0x10C2, // MOVE.B D2,(A0)+
            "seed-flags" => (ushort)0xD1C3,   // ADDA.L D3,A0
            _ => (ushort)0x10C3
        });
        a.EmitDbra(2, "loop");
        Exit(a, guard == "counter-live" ? 4 : 0, 129, guard == "seed-flags");
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(!unroll, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
        if (unroll) Assert.Equal(4, code.Count(i => i.Opcode == 0x10C3));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("stride", false)]
    [InlineData("high-bits", false)]
    [InlineData("live-value", false)]
    [InlineData("live-cursor", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void ConversionRequiresMatchingWidthsAndDeadScratch(string guard, bool convert)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2002); a.EmitWord(guard == "stride" ? (ushort)0xD080 : (ushort)0xE588);
        a.EmitWord(0x2243); a.EmitWord(0xD3C0); // A1 = D3 + 4*i
        a.EmitWord(0x2044); a.EmitWord(0xD1C2); // A0 = D4 + i
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(guard == "high-bits" ? (ushort)0x70FF : (ushort)0x7000);
        a.EmitWord(0x1010); a.EmitWord(0x2280);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        Exit(a, guard == "live-value" ? 1 : 0, guard == "live-cursor" ? 129 : 128);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(convert, code.Any(i => i.Opcode == 0x1018));
        Assert.Equal(convert, code.Any(i => i.Opcode == 0x22C0));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("disabled", false)]
    [InlineData("no-spare", false)]
    [InlineData("small", false)]
    [InlineData("other-cpu", true)]
    public void RegisterFillPreservesLivePattern(string guard, bool wide)
    {
        var a = new M68kAssembler
        {
            GeneratedCodeSizeOptions = new() { WidenAlignedRamTransfers = guard != "disabled" },
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        int height = guard == "small" ? 2 : 8;
        a.Mark("start");
        a.EmitWord(0x7800);
        a.EmitBranch(M68kCondition.True, "method:rows:BB1");
        a.Mark("method:rows:BB2");
        a.EmitWord(0x5284);
        a.Mark("method:rows:BB1");
        a.EmitWord(0x0C84); a.EmitLong((uint)height);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x7400);
        a.Mark("inner");
        a.EmitWord(0x0C82); a.EmitLong(8);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "method:rows:BB2");
        a.EmitWord(0x2004); a.EmitWord(0xE988); a.EmitWord(0xD082);
        a.EmitWord(0x2045); a.EmitWord(0xD1C0);
        a.EmitWord(0x1083); // MOVE.B D3,(A0)
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "inner");
        Exit(a, guard == "no-spare" ? 0xEA : 8, 128);
        a.Mark("end");
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(wide, code.Any(i => (i.Opcode & 0xF1F8) == 0x20C0));
        if (guard == "other-cpu") return;
        var bus = new TestBus(0x40000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x30000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x30000);
        cpu.State.D[3] = 0xdead80f1;
        cpu.State.D[5] = 0x20000;
        for (int n = 0; n < 3000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0xdead80f1u, cpu.State.D[3]);
        for (int i = 0; i < 128; i++)
            Assert.Equal(i / 16 < height && i % 16 < 8 ? 0xf1 : 0, bus.Memory[0x20000 + i]);
    }

    private static void Exit(M68kAssembler a, int data, int addresses, bool flags = false)
    {
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)addresses, 128,
            flags ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }
}

public static unsafe class CompactLoopFixture
{
    public static void Copy256()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 256; i++) dst[i] = src[i];
    }

    public static void CopyFour()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 4; i++) dst[i] = src[i];
    }

    public static void Copy192()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 192; i++) dst[i] = src[i];
    }

    public static void ByteToWord()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void ByteToLong()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void SignedByteToWord()
    {
        var src = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void SignedByteToLong()
    {
        var src = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void WordToLong()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void SignedWordToLong()
    {
        var src = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = src[i];
    }

    public static void WordToByte()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = (byte)src[i];
    }

    public static void LongToByte()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = (byte)src[i];
    }

    public static void LongToWord()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) dst[i] = (ushort)src[i];
    }

    public static void FixedExpand()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) dst[i] = src[i];
    }

    public static void FixedTruncate()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) dst[i] = (ushort)src[i];
    }

    public static void ByteRows()
    {
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        var value = (byte)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int y = 0; y < rows; y++)
            for (int i = 0; i < count; i++) dst[y * 16 + i] = value;
    }

    public static void WordRows()
    {
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        var value = (ushort)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int y = 0; y < rows; y++)
            for (int i = 0; i < count; i++) dst[y * 16 + i] = value;
    }

    public static void FixedByteRows()
    {
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var value = (byte)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int y = 0; y < 8; y++)
            for (int i = 0; i < 8; i++) dst[y * 16 + i] = value;
    }

    public static void FixedWordRows()
    {
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var value = (ushort)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int y = 0; y < 8; y++)
            for (int i = 0; i < 8; i++) dst[y * 16 + i] = value;
    }
}
