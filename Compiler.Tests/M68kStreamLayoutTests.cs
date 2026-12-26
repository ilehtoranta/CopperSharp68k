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

public sealed class M68kStreamLayoutTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(34, 2404, 36, 854, 34, 200, 34, 200, nameof(StreamLayoutFixture.Lookup))]
    [CpuBudget(28, 2380, 28, 848, 28, 198, 28, 198, nameof(StreamLayoutFixture.FixedLookup))]
    [CpuBudget(36, 2912, 36, 854, 34, 200, 34, 200, nameof(StreamLayoutFixture.Palette))]
    [CpuBudget(36, 3808, 36, 854, 34, 200, 34, 200, nameof(StreamLayoutFixture.Colors))]
    [CpuBudget(30, 2272, 30, 852, 30, 199, 30, 199, nameof(StreamLayoutFixture.Split))]
    [CpuBudget(30, 2272, 34, 855, 30, 199, 30, 199, nameof(StreamLayoutFixture.Join))]
    [CpuBudget(24, 2248, 26, 849, 24, 197, 24, 197, nameof(StreamLayoutFixture.FixedSplit))]
    [CpuBudget(24, 2248, 26, 849, 24, 197, 24, 197, nameof(StreamLayoutFixture.FixedJoin))]
    [CpuBudget(30, 2272, 30, 852, 30, 199, 30, 199, nameof(StreamLayoutFixture.SplitBytes))]
    [CpuBudget(30, 2272, 30, 852, 30, 199, 30, 199, nameof(StreamLayoutFixture.JoinBytes))]
    [CpuBudget(30, 3296, 30, 852, 30, 199, 30, 199, nameof(StreamLayoutFixture.SplitLongs))]
    [CpuBudget(30, 3296, 34, 855, 30, 199, 30, 199, nameof(StreamLayoutFixture.JoinLongs))]
    [CpuBudget(38, 606, 42, 176, 38, 43, 38, 43, nameof(StreamLayoutFixture.Copy))]
    [CpuBudget(28, 1056, 32, 312, 28, 71, 28, 71, nameof(StreamLayoutFixture.CopyWords))]
    [CpuBudget(40, 474, 46, 144, 40, 43, 40, 43, nameof(StreamLayoutFixture.Fill))]
    [CpuBudget(36, 466, 42, 142, 36, 43, 36, 43, nameof(StreamLayoutFixture.FillZero))]
    [CpuBudget(30, 796, 36, 248, 30, 71, 30, 71, nameof(StreamLayoutFixture.FillWords))]
    [CpuBudget(28, 586, 36, 172, 28, 40, 28, 40, nameof(StreamLayoutFixture.GroupedCopy))]
    [CpuBudget(26, 796, 32, 250, 26, 72, 26, 72, nameof(StreamLayoutFixture.GroupedFill))]
    [CpuBudget(24, 1488, 24, 593, 24, 134, 24, 134, nameof(StreamLayoutFixture.Copy), false)]
    [CpuBudget(24, 1488, 24, 593, 24, 134, 24, 134, nameof(StreamLayoutFixture.CopyWords), false)]
    [CpuBudget(22, 1220, 24, 464, 22, 134, 22, 134, nameof(StreamLayoutFixture.Fill), false)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, bool widen = true)
    {
        bool transfer = entry.Contains("Copy") || entry.Contains("Fill");
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(StreamLayoutFixture).Assembly.Location,
            EntryPoint = typeof(StreamLayoutFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = transfer && widen ? new() { WidenAlignedRamTransfers = true } : null,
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
        var bus = new TestBus(0x180000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int a = 0x20000;
        int width = entry switch
        {
            nameof(StreamLayoutFixture.Colors) or nameof(StreamLayoutFixture.SplitLongs)
                or nameof(StreamLayoutFixture.JoinLongs) => 4,
            nameof(StreamLayoutFixture.Palette) or nameof(StreamLayoutFixture.Split)
                or nameof(StreamLayoutFixture.FixedSplit) or nameof(StreamLayoutFixture.Join)
                or nameof(StreamLayoutFixture.FixedJoin) or nameof(StreamLayoutFixture.CopyWords)
                or nameof(StreamLayoutFixture.FillWords) or nameof(StreamLayoutFixture.GroupedFill) => 2,
            _ => 1
        };
        bool split = entry.Contains("Split"), join = entry.Contains("Join");
        int[] counts = entry.StartsWith("Fixed", StringComparison.Ordinal)
            ? [64] : [64, 0, 1, 2, 3, 4, 5, 6, 7, 8, 13, 257, 32768, 65535];
        foreach (int count in counts)
        {
            int b = (!transfer || !widen) && count == 13 ? a + width : 0xb0000;
            int c = !transfer && count == 7 ? b + width : 0x100000;
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : a);
            bus.WriteLong(0x2004, count == 0 ? uint.MaxValue : (uint)b);
            bus.WriteLong(0x2008, count == 0 ? uint.MaxValue : (uint)c);
            bus.WriteLong(0x200c, 0xdead0000u | (uint)count);
            bus.WriteLong(0x170000, 0x1000);
            for (int i = 0; i < Math.Max(1024, count * width); i++)
            {
                bus.Memory[a + i] = (byte)(13 * i + 71);
                bus.Memory[a + i + count * width] = (byte)(19 * i + 207);
                bus.Memory[b + i] = (byte)(37 * i + 185);
                bus.Memory[c + i] = (byte)(57 * i + 94);
            }
            byte[] expected = (byte[])bus.Memory.Clone();
            int elements = entry.StartsWith("Grouped", StringComparison.Ordinal) ? count & -(4 / width) : count;
            for (int i = 0; i < elements; i++)
            {
                int offset = i * width;
                if (split)
                {
                    Array.Copy(expected, a + 2 * offset, expected, b + offset, width);
                    Array.Copy(expected, a + 2 * offset + width, expected, c + offset, width);
                }
                else if (join)
                {
                    Array.Copy(expected, b + offset, expected, a + 2 * offset, width);
                    Array.Copy(expected, c + offset, expected, a + 2 * offset + width, width);
                }
                else if (!transfer)
                    Array.Copy(expected, b + width * expected[a + i], expected, c + offset, width);
                else if (entry.Contains("Copy"))
                    Array.Copy(expected, a + offset, expected, b + offset, width);
                else if (width == 1)
                    expected[a + offset] = entry == nameof(StreamLayoutFixture.Fill) ? (byte)45 : (byte)0;
                else
                {
                    expected[a + offset] = entry == nameof(StreamLayoutFixture.FillWords) ? (byte)0x12 : (byte)0xff;
                    expected[a + offset + 1] = entry == nameof(StreamLayoutFixture.FillWords) ? (byte)0x34 : (byte)0xff;
                }
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x170000);
            for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.True(expected.AsSpan(a - 4, 0x140008).SequenceEqual(bus.Memory.AsSpan(a - 4, 0x140008)),
                $"Unexpected memory at count {count}");
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
    [Theory]
    [InlineData("lookup", "", true)]
    [InlineData("lookup", "signed-key", false)]
    [InlineData("lookup", "live-cursor", false)]
    [InlineData("lookup", "no-cursor", false)]
    [InlineData("lookup", "live-scratch", false)]
    [InlineData("lookup", "other-cpu", true)]
    [InlineData("split", "", true)]
    [InlineData("split", "wrong-offset", false)]
    [InlineData("split", "wrong-stride", false)]
    [InlineData("split", "different-base", false)]
    [InlineData("split", "extra-entry", false)]
    [InlineData("split", "live-cursor", false)]
    [InlineData("split", "live-scratch", false)]
    public void RequireExactStreamLayout(string kind, string guard, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0285); a.EmitLong(65535);
        a.EmitWord(0x7800); // D4 = index
        a.Mark("test");
        a.EmitWord(0xB885);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2243); a.EmitWord(0xD3C4); // A1 = D3 + index
        if (kind == "lookup")
        {
            a.EmitWord(0x2042); a.EmitWord(0xD1C4); // A0 = D2 + index
            a.EmitWord(guard == "signed-key" ? (ushort)0x70FF : (ushort)0x7000);
            a.EmitWord(0x1010);
            a.EmitWord(0x2041); a.EmitWord(0xD1C0); // A0 = D1 + key
            a.EmitWord(0x1010); a.EmitWord(0x1280);
        }
        else
        {
            a.EmitWord(0x2004); a.EmitWord(0xD080);
            a.EmitWord(0x2041); a.EmitWord(0xD1C0);
            a.EmitWord(0x1010); a.EmitWord(0x1280);
            if (guard == "extra-entry") a.Mark("external");
            a.EmitWord(0x2242); a.EmitWord(0xD3C4); // A1 = D2 + index
            a.EmitWord(0x2004);
            a.EmitWord(guard == "wrong-stride" ? (ushort)0xE588 : (ushort)0xD080);
            a.EmitWord(guard == "wrong-offset" ? (ushort)0x5480 : (ushort)0x5280);
            a.EmitWord(guard == "different-base" ? (ushort)0x2046 : (ushort)0x2041);
            a.EmitWord(0xD1C0);
            a.EmitWord(0x1010); a.EmitWord(0x1280);
        }
        a.EmitWord(0x5284);
        a.EmitBranch(M68kCondition.True, "test");
        int addresses = guard switch { "live-cursor" => 129, "no-cursor" => 0xFC, _ => 128 };
        Exit(a, guard == "live-scratch" ? 1 : 0, addresses);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        output.WriteLine(a.RenderAssembly(M68kCpuTarget.M68000));
        int mode = kind == "lookup" ? 0x10F0 : 0x10D8;
        Assert.Equal(fold, code.Any(i => (i.Opcode & 0xF1F8) == mode));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("disabled", false)]
    [InlineData("unowned", false)]
    [InlineData("other-cpu", true)]
    [InlineData("live-count", false)]
    [InlineData("live-flags", false)]
    [InlineData("full-width", false)]
    [InlineData("extra-entry", false)]
    [InlineData("same-cursor", false)]
    [InlineData("register-fill", true)]
    [InlineData("no-scratch", false)]
    public void WidenOnlyGuardedRamTransfers(string guard, bool widen)
    {
        var a = new M68kAssembler
        {
            GeneratedCodeSizeOptions = new() { WidenAlignedRamTransfers = guard != "disabled" },
            GeneratedCodeSizeRanges = guard == "unowned" ? [] : [("start", "end")]
        };
        a.Mark("start");
        if (guard != "full-width") { a.EmitWord(0x0282); a.EmitLong(65535); }
        a.EmitWord(0x5342);
        if (guard == "extra-entry") a.Mark("external");
        a.EmitBranch(M68kCondition.CarrySet, "exit");
        a.Mark("body");
        a.EmitWord(guard switch { "same-cursor" => 0x12D9, "register-fill" or "no-scratch" => 0x12C0, _ => 0x12D8 });
        a.EmitDbra(2, "body");
        Exit(a, guard switch { "live-count" => 4, "no-scratch" => 0xFB, _ => 0 }, 128, guard == "live-flags");
        a.Mark("end");
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(widen, code.Any(i => (i.Opcode & 0xF1C0) == 0x20C0));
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

public static unsafe class StreamLayoutFixture
{
    public static void Lookup()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = b[a[i]];
    }

    public static void FixedLookup()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < 64; i++) c[i] = b[a[i]];
    }

    public static void Palette()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = b[a[i]];
    }

    public static void Colors()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = b[a[i]];
    }

    public static void Split()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            b[i] = a[2 * i];
            c[i] = a[2 * i + 1];
        }
    }

    public static void Join()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            a[2 * i] = b[i];
            a[2 * i + 1] = c[i];
        }
    }

    public static void FixedSplit()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < 64; i++)
        {
            b[i] = a[2 * i];
            c[i] = a[2 * i + 1];
        }
    }

    public static void FixedJoin()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < 64; i++)
        {
            a[2 * i] = b[i];
            a[2 * i + 1] = c[i];
        }
    }

    public static void SplitBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            b[i] = a[2 * i];
            c[i] = a[2 * i + 1];
        }
    }

    public static void JoinBytes()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            a[2 * i] = b[i];
            a[2 * i + 1] = c[i];
        }
    }

    public static void SplitLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            b[i] = a[2 * i];
            c[i] = a[2 * i + 1];
        }
    }

    public static void JoinLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            a[2 * i] = b[i];
            a[2 * i + 1] = c[i];
        }
    }

    public static void Copy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = a[i];
    }

    public static void CopyWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = a[i];
    }

    public static void Fill()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) a[i] = 45;
    }

    public static void FillZero()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) a[i] = 0;
    }

    public static void FillWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) a[i] = 0x1234;
    }

    public static void GroupedCopy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (int)(APTR.ReadUInt32((APTR)0x200c, 0) & 0xfffc);
        for (int i = 0; i < count; i++) b[i] = a[i];
    }

    public static void GroupedFill()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (int)(APTR.ReadUInt32((APTR)0x200c, 0) & 0xfffe);
        for (int i = 0; i < count; i++) a[i] = 0xffff;
    }
}
