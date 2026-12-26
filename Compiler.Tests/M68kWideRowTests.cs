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

public sealed class M68kWideRowTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(66, 1204, 74, 346, 66, 111, 66, 111, typeof(RuntimeRowFixture), nameof(RuntimeRowFixture.Rows), 1)]
    [CpuBudget(64, 1554, 72, 460, 64, 129, 64, 129, typeof(RuntimeRowFixture), nameof(RuntimeRowFixture.Words), 2)]
    [CpuBudget(76, 1594, 80, 468, 78, 132, 78, 132, typeof(RuntimeRowFixture), nameof(RuntimeRowFixture.Pitched), 2)]
    [CpuBudget(24, 584, 26, 134, 24, 44, 24, 44, typeof(WideRowFixture), nameof(WideRowFixture.FixedBytes), 1)]
    [CpuBudget(30, 904, 88, 3741, 30, 60, 30, 60, typeof(WideRowFixture), nameof(WideRowFixture.FixedWords), 2)]
    [CpuBudget(24, 388, 24, 92, 24, 36, 24, 36, typeof(WideRowFixture), nameof(WideRowFixture.FixedByteFill), 1)]
    [CpuBudget(30, 580, 30, 132, 30, 52, 30, 52, typeof(WideRowFixture), nameof(WideRowFixture.FixedWordFill), 2)]
    [CpuBudget(62, 996, 72, 304, 62, 101, 62, 101, typeof(WideRowFixture), nameof(WideRowFixture.ByteFill), 1)]
    [CpuBudget(58, 1210, 66, 385, 58, 118, 58, 118, typeof(WideRowFixture), nameof(WideRowFixture.WordFill), 2)]
    [CpuBudget(58, 910, 68, 268, 58, 79, 58, 79, typeof(WideRowFixture), nameof(WideRowFixture.Grouped), 1)]
    [CpuBudget(54, 1820, 64, 697, 54, 175, 54, 175, typeof(WideRowFixture), nameof(WideRowFixture.OddPitch), 1)]
    [CpuBudget(28, 616, 30, 174, 28, 52, 28, 52, typeof(WideRowFixture), nameof(WideRowFixture.FixedTail), 1)]
    [CpuBudget(26, 1736, 30, 595, 26, 199, 26, 199, typeof(WideRowFixture), nameof(WideRowFixture.SumBytes), 1)]
    [CpuBudget(26, 1736, 30, 595, 26, 199, 26, 199, typeof(WideRowFixture), nameof(WideRowFixture.SumWords), 2)]
    [CpuBudget(30, 1744, 34, 597, 30, 199, 30, 199, typeof(WideRowFixture), nameof(WideRowFixture.SubBytes), 1)]
    [CpuBudget(30, 1744, 34, 597, 30, 199, 30, 199, typeof(WideRowFixture), nameof(WideRowFixture.SubWords), 2)]
    [CpuBudget(20, 1712, 22, 589, 20, 197, 20, 197, typeof(WideRowFixture), nameof(WideRowFixture.FixedSumBytes), 1)]
    [CpuBudget(20, 1712, 22, 589, 20, 197, 20, 197, typeof(WideRowFixture), nameof(WideRowFixture.FixedSumWords), 2)]
    [CpuBudget(22, 1604, 24, 528, 22, 134, 22, 134, typeof(WideRowFixture), nameof(WideRowFixture.SumLongs), 4)]
    [CpuBudget(24, 1488, 24, 593, 24, 134, 24, 134, typeof(WideRowFixture), nameof(WideRowFixture.Copy), 1)]
    [CpuBudget(26, 1484, 30, 532, 26, 136, 26, 136, typeof(WideRowFixture), nameof(WideRowFixture.Signed), 2)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        Type fixture, string entry, int width)
    {
        bool sum = entry.Contains("Sum") || entry.StartsWith("Sub", StringComparison.Ordinal) || entry == "Signed";
        bool rectangle = !sum && entry != "Copy";
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = fixture.Assembly.Location,
            EntryPoint = fixture.FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = new() { WidenAlignedRamTransfers = rectangle },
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
        var bus = new TestBus(0x160000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int a = 0x20000, b = 0xb0000;
        var benchmark = rectangle ? (entry == "FixedTail" ? 7 : 8, 8) : (64, 1);
        (int, int)[] sizes = entry.StartsWith("Fixed", StringComparison.Ordinal) ? [benchmark] : rectangle
            ? [benchmark, (0, 5), (3, 0), (1, 3), (2, 3), (3, 3), (4, 3), (5, 3), (6, 3), (7, 3),
                (13, 4), (257, 2), (65535, 1)]
            : [benchmark, (0, 1), (1, 1), (2, 1), (13, 1), (32768, 1), (65535, 1)];
        if (entry == "Pitched") sizes = [.. sizes, (3, 65535)];
        foreach (var (count, rows) in sizes)
        {
            int columns = entry == "Grouped" ? count & ~3 : count;
            int pitch = 16, destPitch = entry == "OddPitch" ? 1 : 12;
            if (entry == "Pitched" && count == 257) { pitch = 65535; destPitch = 32769; }
            if (rows == 65535) pitch = destPitch = 3;
            bool empty = columns == 0 || rows == 0;
            bus.WriteLong(0x2000, empty ? uint.MaxValue : a);
            bus.WriteLong(0x2004, empty ? uint.MaxValue : b);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)count);
            bus.WriteLong(0x200c, 0xbeef0000u | (uint)rows);
            bus.WriteLong(0x2010, (uint)pitch);
            bus.WriteLong(0x2014, (uint)destPitch);
            bus.WriteLong(0x150000, 0x1000);
            bus.Memory.AsSpan(b, 0x50000).Fill(0xcc);
            for (int n = 0; n < 0x50000; n++) bus.Memory[a + n] = (byte)(13 * n + 71);
            bus.WriteWord(a, 0xffff);
            bus.WriteWord(a + 2, 0x8000);
            if (sum && width == 2 && count == 65535)
                bus.Memory.AsSpan(a, count * width).Fill(0xff); // Force 32-bit wraparound.
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            bool subtract = entry.StartsWith("Sub", StringComparison.Ordinal);
            int result = subtract ? 1234 : 0;
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                int src = a + width * (pitch * y + x);
                int dst = b + width * (destPitch * y + x);
                if (sum)
                {
                    int sample = width switch
                    {
                        1 => expected.Memory[src],
                        2 when entry == "Signed" => (short)expected.ReadWord((uint)src),
                        2 => expected.ReadWord((uint)src),
                        _ => (int)expected.ReadLong((uint)src)
                    };
                    result = unchecked(subtract ? result - sample : result + sample);
                }
                else if (entry.Contains("Fill"))
                {
                    if (width == 1) expected.Memory[src] = 45;
                    else expected.WriteWord((uint)src, entry == "FixedWordFill" ? (ushort)0x9abc : (ushort)45);
                }
                else Array.Copy(expected.Memory, src, expected.Memory, dst, width);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x150000);
            for (int n = 0; n < 8000 + 100 * count * rows && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x150004u, cpu.State.A[7]);
            if (sum) Assert.Equal(result, (int)cpu.State.D[0]);
            Assert.True(expected.Memory.AsSpan(a - 4, 0x120008).SequenceEqual(bus.Memory.AsSpan(a - 4, 0x120008)),
                $"Unexpected memory at {count} columns and {rows} rows");
            if ((count, rows) == benchmark)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("live-sample", false)]
    [InlineData("live-cursor", false)]
    [InlineData("live-flags", false)]
    [InlineData("uncleared", false)]
    [InlineData("wrong-stride", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void UnsignedSumRequiresZeroHighBitsAndDeadScratch(string guard, bool fold)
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
        a.EmitWord(guard == "uncleared" ? (ushort)0x70FF : (ushort)0x7000);
        a.EmitWord(0x3010); a.EmitWord(0xD680);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        Exit(a, guard == "live-sample" ? 9 : 8, guard == "live-cursor" ? 129 : 128, guard == "live-flags");
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Opcode == 0x3018));
        Assert.DoesNotContain(code, i => (i.Opcode & 0xF1F8) == 0xD0D8);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("mask", 0)]
    [InlineData("partial-mask", 4)]
    [InlineData("live-source", 2)]
    [InlineData("uses-source", 2)]
    [InlineData("live-counter", 4)]
    [InlineData("reads-counter", 4)]
    [InlineData("extra-entry", 4)]
    [InlineData("other-cpu", 0)]
    public void DbraSetupRequiresWordOnlyCounter(string guard, int setupBytes)
    {
        var a = new M68kAssembler();
        if (guard is "mask" or "partial-mask")
        {
            a.EmitWord(0x0283);
            a.EmitLong(guard == "mask" ? 65535u : 65532u);
        }
        else
        {
            a.EmitWord(0x7600); // MOVEQ #0,D3
            if (guard == "extra-entry") a.Mark("external");
            a.EmitWord(0x3600); // MOVE.W D0,D3
        }
        a.EmitWord(0x5343);
        a.EmitBranch(M68kCondition.CarrySet, "exit");
        a.Mark("body");
        a.EmitWord(guard switch
        {
            "reads-counter" => (ushort)0xD483, // ADD.L D3,D2
            "uses-source" => (ushort)0xD480,   // ADD.L D0,D2
            _ => (ushort)0xD498               // ADD.L (A0)+,D2
        });
        a.EmitDbra(3, "body");
        Exit(a, guard switch { "live-source" => 5, "live-counter" => 12, _ => 4 });
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        // DBRA observes the low word. Keep the two cleared low bits
        // even though the unused high word can now be left alone.
        if (guard == "partial-mask")
            Assert.Contains(code, i => i.Opcode == 0x0243 && i.ExtensionWord == 0xFFFC);
        int counter = setupBytes == 0 && guard != "mask" ? 0 : 3;
        Assert.Equal(setupBytes, code.Single(i => i.Opcode == (0x5340 | counter)).Offset);
        Assert.Contains(code, i => i.Opcode == (0x51C8 | counter));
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

public static unsafe class WideRowFixture
{
    public static void FixedBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void FixedWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void FixedByteFill()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) a[y * 16 + x] = 45;
        }
    }

    public static void FixedWordFill()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) a[y * 16 + x] = 0x9abc;
        }
    }

    public static void ByteFill()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < count; x++) a[y * 16 + x] = 45;
        }
    }

    public static void WordFill()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < count; x++) a[y * 16 + x] = 45;
        }
    }

    public static void Grouped()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (int)(APTR.ReadUInt32((APTR)0x2008, 0) & 0xfffc);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < count; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void OddPitch()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int rows = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < count; x++) b[y + x] = a[y * 16 + x];
        }
    }

    public static void FixedTail()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 7; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static int SumBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++) sum += a[i];
        return sum;
    }

    public static int SumWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++) sum += a[i];
        return sum;
    }

    public static int SubBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 1234;
        for (int i = 0; i < count; i++) sum -= a[i];
        return sum;
    }

    public static int SubWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 1234;
        for (int i = 0; i < count; i++) sum -= a[i];
        return sum;
    }

    public static int FixedSumBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i];
        return sum;
    }

    public static int FixedSumWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i];
        return sum;
    }

    public static int SumLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++) sum += (int)a[i];
        return sum;
    }

    public static void Copy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) b[i] = a[i];
    }

    public static int Signed()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++) sum += a[i];
        return sum;
    }
}
