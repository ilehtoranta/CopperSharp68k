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

public sealed class M68kStreamLoopTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(18, 2092, 18, 586, 18, 196, 18, 196, nameof(StreamLoopFixture.Stride))]
    [CpuBudget(22, 2348, 22, 714, 22, 196, 22, 196, nameof(StreamLoopFixture.Field))]
    [CpuBudget(20, 1716, 20, 588, 20, 133, 20, 133, nameof(StreamLoopFixture.Reverse))]
    [CpuBudget(26, 2120, 28, 658, 26, 134, 26, 134, nameof(StreamLoopFixture.CopyBack))]
    [CpuBudget(32, 1500, 32, 660, 32, 136, 32, 136, nameof(StreamLoopFixture.Compare))]
    [CpuBudget(32, 1500, 32, 660, 32, 136, 32, 136, nameof(StreamLoopFixture.CompareWords))]
    [CpuBudget(32, 2012, 32, 660, 32, 136, 32, 136, nameof(StreamLoopFixture.CompareLongs))]
    public void StreamLoops(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(StreamLoopFixture).Assembly.Location,
            EntryPoint = typeof(StreamLoopFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(a);
        output.WriteLine(a.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint source = 0x30000, target = 0x80000;
        bus.WriteLong(0x2000, source);
        bus.WriteLong(0x2004, target);
        bus.WriteLong(0x2008, 64);
        for (uint i = 0; i < 192; i++)
        {
            uint value = unchecked(0xfa189405u * (i + 1) ^ i * i);
            bus.WriteLong(source + 4 * i, value);
            bus.WriteLong(target + 4 * i, value);
        }
        if (entry == nameof(StreamLoopFixture.CopyBack))
        {
            // Overlap by all but one element. Forward traversal would corrupt the copy.
            byte[] expected = bus.Memory.AsSpan((int)source, 256).ToArray();
            bus.WriteLong(0x2004, source + 4);
            Execute();
            Assert.Equal(expected, bus.Memory.AsSpan((int)source + 4, 256).ToArray());
        }
        else if (entry.StartsWith("Compare", StringComparison.Ordinal))
        {
            int width = entry switch
            {
                nameof(StreamLoopFixture.CompareWords) => 2,
                nameof(StreamLoopFixture.CompareLongs) => 4,
                _ => 1
            };
            foreach (int count in new[] { 64, 0, 1, 0x8000, 0xffff })
            {
                // Zero must take the guard even with invalid pointers. The high
                // half of the count deliberately contains unrelated bits.
                bus.WriteLong(0x2008, 0xabcd0000 | (uint)count);
                bus.WriteLong(0x2000, count == 0 ? 0x200000u : source);
                bus.WriteLong(0x2004, count == 0 ? 0x300000u : target);
                Assert.Equal(1u, Execute(count == 64));
                if (count == 0) continue;
                foreach (int mismatch in new[] { 0, count - 1 })
                {
                    int at = (int)target + (mismatch + 1) * width - 1;
                    bus.Memory[at] ^= 0x80;
                    Assert.Equal(0u, Execute(false));
                    bus.Memory[at] ^= 0x80;
                }
            }
        }
        else
        {
            uint stride = entry switch { nameof(StreamLoopFixture.Stride) => 8, nameof(StreamLoopFixture.Field) => 12, _ => 4 };
            uint offset = stride == 12 ? 4u : 0u;
            uint expected = 0;
            for (uint i = 0; i < 64; i++)
                expected = unchecked(expected + bus.ReadLong(source + stride * i + offset));
            Assert.Equal(expected, Execute());
        }

        uint Execute(bool measure = true)
        {
            bus.WriteLong(0xf0000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0xf0000);
            for (int n = 0; n < 200000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (measure)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
            return cpu.State.D[0];
        }
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("live-bound", true)]
    [InlineData("full-width", false)]
    [InlineData("changed-bound", false)]
    [InlineData("other-cpu", true)]
    public void RuntimeComparisonRequiresAnInvariantWord(string guard, bool fold)
    {
        var a = new M68kAssembler();
        int bound = guard == "changed-bound" ? 1 : 5;
        if (guard != "full-width")
        {
            a.EmitWord((ushort)(0x0280 | bound));
            a.EmitLong(0xffff);
        }
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:runtime:BB0002");
        a.Mark("body");
        a.EmitWord(0x2044); a.EmitWord(0xD1C2); a.EmitWord(0x1210);
        a.EmitWord(0x2043); a.EmitWord(0xD1C2); a.EmitWord(0xB210);
        a.EmitBranch(M68kCondition.NotEqual, "miss");
        a.EmitWord(0x5282);
        a.Mark("method:runtime:BB0002");
        a.EmitWord((ushort)(0xB480 | bound));
        a.EmitBranch(M68kCondition.LessThan, "body");
        a.EmitWord(0x7001);
        Return(a, guard == "live-bound" ? 33 : 1);
        a.Mark("miss");
        a.EmitWord(0x7000);
        Return(a, guard == "live-bound" ? 33 : 1);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        string text = a.RenderAssembly(M68kCpuTarget.M68000);
        Assert.Equal(fold, text.Contains("cmpm.b"));
        if (!fold) return;
        Assert.Contains("bcs", text);
        var bus = new TestBus(0x81000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.D[4] = cpu.State.D[3] = 0x20000;
        cpu.State.D[5] = 0x12340008;
        for (int i = 0; i < 80 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(1u, cpu.State.D[0]);
        Assert.Equal(0x20008u, cpu.State.A[0]);
        Assert.Equal(0x20008u, cpu.State.A[1]);
        if (guard == "live-bound") Assert.Equal(8u, cpu.State.D[5]);
    }

    [Theory]
    [InlineData(false, "plain", true)]
    [InlineData(false, "live-scratch", false)]
    [InlineData(false, "live-pointer", false)]
    [InlineData(false, "other-cpu", true)]
    [InlineData(true, "plain", true)]
    [InlineData(true, "live-index", false)]
    [InlineData(true, "extra-entry", false)]
    [InlineData(true, "other-cpu", true)]
    public void IndexedLoopsRespectLiveRegistersAndEntries(bool reverse, string guard, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(reverse ? (ushort)0x743f : (ushort)0x7400);
        a.Mark("test");
        if (reverse) a.EmitWord(0x4A82);
        else { a.EmitWord(0x0C82); a.EmitLong(64); }
        a.EmitBranch(reverse ? M68kCondition.LessThan : M68kCondition.GreaterOrEqual, "exit");
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(0x2002); // MOVE.L D2,D0
        a.EmitWord(reverse ? (ushort)0xE588 : (ushort)0xE788);
        a.EmitWord(0x2044); a.EmitWord(0xD1C0); a.EmitWord(0xD690);
        a.EmitWord(reverse ? (ushort)0x5382 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        Return(a, guard switch { "live-scratch" => 9, "live-index" => 12, _ => 8 },
            guard == "live-pointer" ? 129 : 128);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        string text = a.RenderAssembly(M68kCpuTarget.M68000);
        Assert.Equal(fold, text.Contains("dbra"));
        if (fold) Assert.Contains(reverse ? "-(a0)" : "#8,a0", text);
    }

    private static void Return(M68kAssembler a, int data, int addresses = 128)
    {
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)addresses, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }
}

public static unsafe class StreamLoopFixture
{
    public static uint Stride()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i * 2];
        return sum;
    }

    public static uint Field()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += a[i * 3 + 1];
        return sum;
    }

    public static uint Reverse()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 63; i >= 0; i--) sum += a[i];
        return sum;
    }

    public static void CopyBack()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 63; i >= 0; i--) b[i] = a[i];
    }

    public static uint Compare()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }

    public static uint CompareWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }

    public static uint CompareLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
            if (a[i] != b[i]) return 0;
        return 1;
    }
}
