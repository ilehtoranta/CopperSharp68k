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

public sealed class M68kRuntimeRowTests(ITestOutputHelper output)
{
    [Theory]
    // The three-column case deliberately overlaps the two rectangles.
    [CpuBudget(54, 1820, 56, 693, 54, 175, 54, 175, nameof(RuntimeRowFixture.Rows), 1, false)]
    [CpuBudget(56, 1828, 60, 695, 56, 176, 56, 176, nameof(RuntimeRowFixture.Words), 2, false)]
    [CpuBudget(52, 1816, 56, 693, 52, 174, 52, 174, nameof(RuntimeRowFixture.EqualWords), 2, false)]
    [CpuBudget(50, 1808, 56, 693, 50, 173, 50, 173, nameof(RuntimeRowFixture.EqualBytes), 1, false)]
    [CpuBudget(56, 1828, 64, 697, 56, 176, 56, 176, nameof(RuntimeRowFixture.ReversePitch), 2, false)]
    [CpuBudget(56, 2344, 64, 703, 56, 176, 56, 176, nameof(RuntimeRowFixture.LongRows), 4, false)]
    [CpuBudget(56, 2344, 64, 703, 56, 176, 56, 176, nameof(RuntimeRowFixture.LongStride), 4, false)]
    [CpuBudget(58, 2356, 64, 703, 58, 177, 58, 177, nameof(RuntimeRowFixture.WideStride), 4, false)]
    [CpuBudget(58, 1836, 64, 697, 58, 177, 58, 177, nameof(RuntimeRowFixture.WordStride), 2, false)]
    [CpuBudget(52, 2332, 56, 696, 52, 174, 52, 174, nameof(RuntimeRowFixture.EqualLongs), 4, false)]
    [CpuBudget(38, 1660, 28, 552, 36, 139, 36, 139, nameof(RuntimeRowFixture.Packed), 1)]
    [CpuBudget(70, 1876, 74, 689, 72, 180, 72, 180, nameof(RuntimeRowFixture.Pitched), 2, false)]
    [CpuBudget(66, 1860, 66, 685, 66, 179, 66, 179, nameof(RuntimeRowFixture.Advance), 1)]
    [CpuBudget(48, 1744, 50, 557, 48, 166, 48, 166, nameof(RuntimeRowFixture.RowFill), 4)]
    [CpuBudget(48, 1872, 54, 624, 48, 166, 48, 166, nameof(RuntimeRowFixture.RowSum), 4)]
    [CpuBudget(26, 1484, 30, 532, 26, 136, 26, 136, nameof(RuntimeRowFixture.Sum), 2)]
    [CpuBudget(30, 1492, 34, 534, 30, 136, 30, 136, nameof(RuntimeRowFixture.Subtract), 2)]
    [CpuBudget(18, 1460, 18, 523, 18, 133, 18, 133, nameof(RuntimeRowFixture.FixedSum), 2)]
    [CpuBudget(50, 520, 50, 154, 50, 49, 50, 46, nameof(RuntimeRowFixture.FillByte), 1)]
    [CpuBudget(34, 812, 36, 252, 34, 74, 34, 74, nameof(RuntimeRowFixture.FillWord), 2)]
    [CpuBudget(30, 450, 32, 136, 30, 42, 30, 39, nameof(RuntimeRowFixture.FixedFillByte), 1)]
    [CpuBudget(24, 772, 24, 240, 24, 71, 24, 71, nameof(RuntimeRowFixture.FixedFillWord), 2)]
    [CpuBudget(24, 1232, 24, 465, 24, 134, 24, 134, nameof(RuntimeRowFixture.FillByte), 1, false)]
    [CpuBudget(24, 1232, 24, 465, 24, 134, 24, 134, nameof(RuntimeRowFixture.FillWord), 2, false)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int width, bool widen = true)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RuntimeRowFixture).Assembly.Location,
            EntryPoint = typeof(RuntimeRowFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = new() { WidenAlignedRamTransfers = widen },
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        bool pitchedFrame = cpuTarget == M68kCpuTarget.M68000 && entry == nameof(RuntimeRowFixture.Pitched);
        M68kBudgetChecks.AssertAllocation(image, spills: pitchedFrame ? 2 : 0, spillBytes: pitchedFrame ? 8 : 0);
        if (entry == nameof(RuntimeRowFixture.Pitched)) M68kBudgetChecks.AssertStackFree(asm);
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        (int, int)? pitches = entry switch
        {
            "EqualWords" or "EqualBytes" => (16, 16),
            "ReversePitch" => (12, 16),
            "LongRows" => (16, 12),
            "LongStride" => (8, 40),
            "WideStride" => (64, 16),
            "WordStride" => (96, 32),
            "EqualLongs" => (12, 12),
            _ => null
        };
        if (pitches.HasValue) M68kBudgetChecks.AssertStackFree(asm);
        bool rectangle = pitches.HasValue ||
            entry is "Rows" or "Words" or "Advance" or "Pitched" or "Packed" or "RowSum" or "RowFill";
        var bus = new TestBus(0x160000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int a = 0x20000;
        (int, int)[] sizes = rectangle
            ? [(8, 8), (0, 0), (0, 5), (7, 0), (1, 1), (3, 5), (13, 4), (257, 2), (65535, 1)]
            : entry.StartsWith("Fixed", StringComparison.Ordinal) ? [(64, 1)]
            : [(64, 1), (0, 1), (1, 1), (2, 1), (3, 1), (4, 1), (5, 1), (6, 1), (7, 1), (32768, 1), (65535, 1)];
        if (entry is "Packed" or "Pitched" or "Advance") sizes = [.. sizes, (1, 65535)];
        if (entry == "Packed") sizes = [.. sizes, (256, 256), (256, 257)];
        foreach (var (columns, rows) in sizes)
        {
            int b = columns == 3 ? a + width : 0xb0000;
            var (pitch, destPitch) = entry == "Packed" ? (columns, columns) : pitches ?? (16, 12);
            if (entry is "Advance" or "Pitched")
            {
                if (rows == 65535) pitch = destPitch = 1;
                if (columns == 257) { pitch = 65535; destPitch = 32769; }
                if (columns == 13) { pitch = 0; destPitch = 7; }
            }
            uint value = columns switch { 2 => 0xdead0000, 3 => 0xabcdffff, 4 => 0x80000080, _ => 0xdead80f1 };
            bool empty = rows == 0 || columns == 0;
            bus.WriteLong(0x2000, empty ? uint.MaxValue : (uint)a);
            bus.WriteLong(0x2004, empty ? uint.MaxValue : (uint)b);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)columns);
            bus.WriteLong(0x200c, 0xbeef0000u | (uint)rows);
            bus.WriteLong(0x2010, 0xaff00000u | (uint)pitch);
            bus.WriteLong(0x2014, 0xbad00000u | (uint)destPitch);
            bus.WriteLong(0x2018, value);
            bus.WriteLong(0x150000, 0x1000);
            bus.Memory.AsSpan(0xb0000, 0x50000).Fill(0xcc);
            for (int n = 0; n < 0x50000; n++) bus.Memory[a + n] = (byte)(13 * n + 71);
            if (width == 2) { bus.WriteWord(a, 0x8000); bus.WriteWord(a + 2, 0x7fff); }
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            int sum = entry == "Subtract" ? 1234 : 0;
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                int src = a + width * (pitch * y + x);
                int dst = b + width * (destPitch * y + x);
                if (entry == "RowSum") sum = unchecked(sum + (int)expected.ReadLong((uint)src));
                else if (entry == "RowFill") expected.WriteLong((uint)src, 45);
                else if (rectangle) Array.Copy(expected.Memory, src, expected.Memory, dst, width);
                else if (entry.Contains("Fill"))
                {
                    if (width == 1) expected.Memory[src] = (byte)value;
                    else expected.WriteWord((uint)src, (ushort)value);
                }
                else sum = unchecked(sum + (entry == "Subtract" ? -1 : 1) * (short)expected.ReadWord((uint)src));
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x150000);
            for (int n = 0; n < 8000 + 80 * columns * rows && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x150004u, cpu.State.A[7]);
            if (entry.Contains("Sum") || entry == "Subtract") Assert.Equal(sum, (int)cpu.State.D[0]);
            Assert.True(expected.Memory.AsSpan(a - 4, 0x120008).SequenceEqual(bus.Memory.AsSpan(a - 4, 0x120008)),
                $"Unexpected memory at {columns} columns and {rows} rows");
            if (columns * rows == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("wide-height", false)]
    [InlineData("wide-width", false)]
    [InlineData("live-width", false)]
    [InlineData("live-height", false)]
    [InlineData("modified-width", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void RowsRequireStableWordBounds(string guard, bool fold)
    {
        var a = new M68kAssembler();
        if (guard != "wide-height") { a.EmitWord(0x0286); a.EmitLong(65535); }
        if (guard != "wide-width") { a.EmitWord(0x0287); a.EmitLong(65535); }
        a.EmitWord(0x7800);
        a.EmitBranch(M68kCondition.True, "method:rows:BB1");
        a.Mark("method:rows:BB2");
        a.EmitWord(0x5284);
        a.Mark("method:rows:BB1");
        a.EmitWord(0xB886); // CMP.L D6,D4
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x7400);
        a.Mark("inner");
        a.EmitWord(0xB487); // CMP.L D7,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, "method:rows:BB2");
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(0x2004); a.EmitWord(0xE988); // y * 16
        a.EmitWord(0xD082); a.EmitWord(0xE588);
        a.EmitWord(0x2045); a.EmitWord(0xD1C0);
        a.EmitWord(0xD690);
        if (guard == "modified-width") a.EmitWord(0x5287);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "inner");
        Exit(a, guard switch { "live-height" => 72, "live-width" => 136, _ => 8 });
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Count(i => i.Kind == M68kInstructionKind.Dbcc) == 2);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("unsigned", false)]
    [InlineData("live-sample", false)]
    [InlineData("live-flags", false)]
    [InlineData("live-cursor", false)]
    [InlineData("no-accumulator", false)]
    [InlineData("wrong-stride", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void RequireSignedWordAndFreeAccumulator(string guard, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0285); a.EmitLong(65535);
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0xB485);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2002); a.EmitWord(guard == "wrong-stride" ? (ushort)0xE588 : (ushort)0xD080);
        a.EmitWord(0x2044); a.EmitWord(0xD1C0);
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(0x3010);
        if (guard == "unsigned") { a.EmitWord(0x0280); a.EmitLong(65535); }
        else a.EmitWord(0x48C0);
        a.EmitWord(0xD680);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        Exit(a, guard == "live-sample" ? 9 : 8,
            guard switch { "live-cursor" => 129, "no-accumulator" => 254, _ => 128 }, guard == "live-flags");
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & 0xF1F8) == 0xD0D8));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(0, false, true)]
    [InlineData(8, true, false)]
    [InlineData(65, false, false)]
    [InlineData(64, true, true)]
    [InlineData(64, false, true)]
    [InlineData(512, true, true)]
    [InlineData(65536, false, true)]
    public void PreserveRegisterFillSource(int count, bool bytes, bool widen)
    {
        var a = new M68kAssembler
        {
            GeneratedCodeSizeOptions = new() { WidenAlignedRamTransfers = true },
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        a.Mark("start");
        if (count == 0)
        {
            a.EmitWord(0x0282); a.EmitLong(65535);
            a.EmitWord(0x5342);
            a.EmitBranch(M68kCondition.CarrySet, "exit");
        }
        else if (count <= 128) a.EmitWord((ushort)(0x7400 | (count - 1)));
        else { a.EmitWord(0x343C); a.EmitWord((ushort)(count - 1)); }
        a.Mark("body");
        a.EmitWord(bytes ? (ushort)0x10C0 : (ushort)0x30C0);
        a.EmitDbra(2, "body");
        Exit(a, 1, 129);
        a.Mark("end");
        a.OptimizeForM68000();
        Assert.Equal(widen, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & 0xFFF8) == 0x20C0));
        var bus = new TestBus(0x110000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x100000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x100000);
        cpu.State.D[0] = 0x1234fedc;
        cpu.State.D[2] = 0xbaad0017;
        cpu.State.A[0] = 0x20000;
        for (int n = 0; n < 150000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0x1234fedcu, cpu.State.D[0]);
        int length = (count == 0 ? 23 : count) * (bytes ? 1 : 2);
        Assert.Equal(0x20000u + (uint)length, cpu.State.A[0]);
        for (int i = 0; i < length; i++)
            Assert.Equal(bytes || i % 2 == 1 ? (byte)0xdc : (byte)0xfe, bus.Memory[0x20000 + i]);
    }

    private static void Exit(M68kAssembler a, int data, int addresses = 128, bool flags = false)
    {
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)addresses, 128,
            flags ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }
}

public static unsafe class RuntimeRowFixture
{
    public static void Rows()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void Words()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void EqualWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 16 + x] = a[y * 16 + x];
        }
    }

    public static void EqualBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 16 + x] = a[y * 16 + x];
        }
    }

    public static void ReversePitch()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 16 + x] = a[y * 12 + x];
        }
    }

    public static void LongRows()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void LongStride()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 40 + x] = a[y * 8 + x];
        }
    }

    public static void WideStride()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 16 + x] = a[y * 64 + x];
        }
    }

    public static void WordStride()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 32 + x] = a[y * 96 + x];
        }
    }

    public static void EqualLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * 12 + x] = a[y * 12 + x];
        }
    }

    public static void Packed()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * columns + x] = a[y * columns + x];
        }
    }

    public static void Pitched()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int pitch = (ushort)APTR.ReadUInt32((APTR)0x2010, 0);
        int destPitch = (ushort)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[y * destPitch + x] = a[y * pitch + x];
        }
    }

    public static void Advance()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int pitch = (ushort)APTR.ReadUInt32((APTR)0x2010, 0);
        int destPitch = (ushort)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) b[x] = a[x];
            a += pitch;
            b += destPitch;
        }
    }

    public static void RowFill()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) a[y * 16 + x] = 45;
        }
    }

    public static uint RowSum()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        uint sum = 0;
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++) sum += a[y * 16 + x];
        }
        return sum;
    }

    public static int Sum()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < columns; i++) sum += a[i];
        return sum;
    }

    public static int Subtract()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 1234;
        for (int i = 0; i < columns; i++) sum -= a[i];
        return sum;
    }

    public static int FixedSum()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i];
        return sum;
    }

    public static void FillByte()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        var value = (byte)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int i = 0; i < columns; i++) a[i] = value;
    }

    public static void FillWord()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int columns = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        var value = (ushort)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int i = 0; i < columns; i++) a[i] = value;
    }

    public static void FixedFillByte()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var value = (byte)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int i = 0; i < 64; i++) a[i] = value;
    }

    public static void FixedFillWord()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var value = (ushort)APTR.ReadUInt32((APTR)0x2018, 0);
        for (int i = 0; i < 64; i++) a[i] = value;
    }
}
