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

public sealed class M68kRowLoopTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(28, 1736, 32, 678, 28, 164, 28, 164, nameof(RowLoopFixture.Rows), 1)]
    [CpuBudget(30, 1736, 34, 686, 30, 164, 30, 164, nameof(RowLoopFixture.Words), 2)]
    [CpuBudget(26, 1788, 28, 610, 26, 156, 26, 156, nameof(RowLoopFixture.RowSum), 4)]
    [CpuBudget(26, 1660, 28, 546, 26, 156, 26, 156, nameof(RowLoopFixture.Fill), 4)]
    [CpuBudget(28, 1736, 32, 678, 28, 164, 28, 164, nameof(RowLoopFixture.Scan), 1)]
    [CpuBudget(18, 1976, 20, 590, 18, 132, 18, 132, nameof(RowLoopFixture.Packed), 4)]
    [CpuBudget(30, 1736, 34, 686, 30, 164, 30, 164, nameof(RowLoopFixture.Pitched), 2)]
    public void CompiledRows(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int width)
    {
        var image = Compile(entry, cpuTarget);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        bool packed = entry == nameof(RowLoopFixture.Packed);
        int srcPitch = packed ? 8 : 16, dstPitch = packed ? 8 : 12;
        const int left = 0x20000;
        foreach (int right in new[] { 0xb0000, left + width, left - width, left })
        {
            var bus = new TestBus(0x110000);
            ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x2000, left);
            bus.WriteLong(0x2004, (uint)right);
            bus.WriteLong(0x100000, 0x1000);
            bus.Memory.AsSpan(right - 4, 520).Fill(0xcc);
            for (int i = 0; i < 512; i++) bus.Memory[left + i] = (byte)(13 * i + 71);
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            uint sum = 0;
            for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                int src = left + width * (srcPitch * y + x);
                int dst = right + width * (dstPitch * y + x);
                if (entry == nameof(RowLoopFixture.RowSum)) sum = unchecked(sum + expected.ReadLong((uint)src));
                else if (entry == nameof(RowLoopFixture.Fill)) expected.WriteLong((uint)src, 45);
                else Array.Copy(expected.Memory, src, expected.Memory, dst, width);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 8000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (entry == nameof(RowLoopFixture.RowSum)) Assert.Equal(sum, cpu.State.D[0]);
            Assert.True(expected.Memory.AsSpan(left - 8, 528).SequenceEqual(bus.Memory.AsSpan(left - 8, 528)));
            Assert.True(expected.Memory.AsSpan(right - 4, 520).SequenceEqual(bus.Memory.AsSpan(right - 4, 520)));
            if (right == 0xb0000)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("exit-address", false)]
    [InlineData("exit-data", false)]
    [InlineData("clobber-address", false)]
    [InlineData("read-data", false)]
    [InlineData("live-flags", false)]
    [InlineData("second-entry", false)]
    [InlineData("other-cpu", true)]
    public void CursorRequiresAnExclusiveLifetime(string guard, bool direct)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2838); a.EmitWord(0x2000); // MOVE.L $2000.w,D4
        if (guard == "live-flags") a.EmitBranch(M68kCondition.Equal, "exit");
        if (guard == "second-entry") a.Mark("external");
        if (guard == "clobber-address") a.EmitWord(0x2045);
        if (guard == "read-data") a.EmitWord(0xD684);
        a.EmitWord(0x5342); // SUBQ.W #1,D2
        a.EmitBranch(M68kCondition.CarrySet, "exit");
        a.EmitWord(0x2044);
        a.Mark("loop");
        a.EmitWord(0xD698); // ADD.L (A0)+,D3
        a.EmitDbra(2, "loop");
        a.Mark("exit");
        Return(a, guard == "exit-data" ? 24 : 8, guard == "exit-address" ? 1 : 0);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(direct, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Opcode == 0x2078));
    }

    [Theory]
    [InlineData("", 5, 7, 2)]
    [InlineData("", 4096, 16, 1)]
    [InlineData("", 4097, 16, 2)]
    [InlineData("", 65536, 16, 2)]
    [InlineData("live-column", 5, 7, 0)]
    [InlineData("live-row", 5, 7, 0)]
    [InlineData("live-cursor", 5, 7, 0)]
    [InlineData("live-temp", 5, 7, 0)]
    [InlineData("", 5, 65537, 0)]
    [InlineData("", 5, 0, 0)]
    [InlineData("extra-entry", 5, 7, 0)]
    [InlineData("wrong-column", 5, 7, 0)]
    [InlineData("other-cpu", 5, 7, 2)]
    public void NestedReductionRequiresExactBoundsAndStrides(string guard, int rows, int columns, int loops)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7800);
        a.EmitBranch(M68kCondition.True, "method:rows:BB1");
        a.Mark("method:rows:BB2");
        a.EmitWord(0x5284);
        a.Mark("method:rows:BB1");
        a.EmitWord(0x0C84); a.EmitLong((uint)rows);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x7400);
        a.Mark("inner");
        a.EmitWord(0x0C82); a.EmitLong((uint)columns);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "method:rows:BB2");
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(0x2004); a.EmitWord(0xE988); // y * 16
        a.EmitWord(guard == "wrong-column" ? (ushort)0xD084 : (ushort)0xD082);
        a.EmitWord(0xE588); a.EmitWord(0x2045); a.EmitWord(0xD1C0);
        a.EmitWord(0xD690);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "inner");
        a.Mark("exit");
        Return(a, 8 | (guard switch { "live-column" => 4, "live-row" => 16, "live-temp" => 1, _ => 0 }),
            guard == "live-cursor" ? 1 : 0);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(loops, code.Count(i => i.Kind == M68kInstructionKind.Dbcc));
        if (loops == 0) return;
        if (rows == 65536 || loops == 1)
        {
            // MOVEQ #-1 supplies $FFFF to the actual DBRA counter.
            var counter = code.Last(i => i.Kind == M68kInstructionKind.Dbcc).Opcode & 7;
            Assert.Contains(code, i => i.Opcode == (0x70FF | counter << 9));
        }
        if (rows > 4097) return;
        var bus = new TestBus(0x110000);
        a.Link(0x10000, new Dictionary<string, uint>()).Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x100000, 0x1000);
        uint expected = 0;
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < 16; column++)
        {
            uint offset = (uint)(row * 16 + column);
            bus.WriteLong(0x20000 + offset * 4, offset + 1);
            if (column < columns) expected += offset + 1;
        }
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x100000);
        cpu.State.D[5] = 0x20000;
        cpu.State.D[3] = 0;
        for (int n = 0; n < 400000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[3]);
    }

    private static void Return(M68kAssembler a, int data, int addresses)
    {
        a.SetInstructionEffects(a.Offset, new((ushort)data, 0, (ushort)(addresses | 128), 128,
            M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }

    [Theory]
    [CpuBudget(36, 5344, 40, 2326, 36, 391, 36, 391, nameof(RowLoopFixture.Q15))]
    [CpuBudget(30, 5320, 32, 2320, 30, 389, 30, 389, nameof(RowLoopFixture.Q15Fixed))]
    public void Q15WordStores(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = Compile(entry, cpuTarget);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        const int left = 0x20000;
        foreach (int count in new[] { 64, 0, 1, 13, 32768, 65535 })
        {
            if (entry == nameof(RowLoopFixture.Q15Fixed) && count != 64) continue;
            int right = count == 13 ? left + 2 : 0xb0000;
            uint gain = count switch { 1 => 0x8000, 13 => 32767, 32768 => 0xffff, _ => 0xfedc80ff };
            var bus = new TestBus(0x110000);
            ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : left);
            bus.WriteLong(0x2004, count == 0 ? uint.MaxValue : (uint)right);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)count);
            bus.WriteLong(0x200c, gain);
            bus.WriteLong(0x100000, 0x1000);
            for (int i = 0; i < count * 2; i++) bus.Memory[left + i] = (byte)(13 * i + 71);
            if (count == 1) bus.WriteWord(left, 0x8000);
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            for (uint i = 0; i < count; i++)
            {
                int product = (short)expected.ReadWord(left + 2 * i) * (short)gain;
                expected.WriteWord((uint)right + 2 * i, (ushort)(product >> 15));
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 128 + 32 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.True(expected.Memory.AsSpan(right - 2, count * 2 + 4)
                .SequenceEqual(bus.Memory.AsSpan(right - 2, count * 2 + 4)));
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [CpuBudget(16, 134, 16, 37, 16, 6, 16, 6, nameof(RowLoopFixture.Q15Full))]
    [CpuBudget(18, 108, 18, 38, 18, 7, 18, 7, nameof(RowLoopFixture.Q15Narrow))]
    public void Q15ResultWidth(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, int cycleBudget,
        string entry)
    {
        var image = Compile(entry, cpuTarget);
        Assert.InRange(image.Code.Length, 1, byteBudget);
        var bus = new TestBus(0x110000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        int[] values = [short.MinValue, -32767, -16384, -1, 0, 1, 16384, short.MaxValue];
        foreach (int a in values)
        foreach (int b in values)
        {
            bus.WriteLong(0x2000, 0x12340000u | (ushort)a);
            bus.WriteLong(0x200c, 0xabcd0000u | (ushort)b);
            bus.WriteLong(0x100000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 64 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.InRange((long)cpu.State.Cycles, 1, cycleBudget);
            output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} {cpu.State.Cycles}");
            int result = (a * b) >> 15;
            Assert.Equal(entry == nameof(RowLoopFixture.Q15Full) ? result : (short)result, (int)cpu.State.D[0]);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("extend", true)]
    [InlineData("live-upper", false)]
    [InlineData("live-x", false)]
    [InlineData("different-shift", false)]
    [InlineData("different-source", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void Q15ShortcutRequiresNarrowResult(string guard, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0xC1C1); // MULS.W D1,D0
        a.EmitWord(0xE080);
        if (guard == "extra-entry") a.Mark("external");
        a.EmitWord(guard == "different-shift" ? (ushort)0xEC80 : (ushort)0xEE80);
        a.EmitWord(guard == "extend" ? (ushort)0x48C0 :
            guard == "different-source" ? (ushort)0x3081 : (ushort)0x3080);
        a.SetInstructionEffects(a.Offset, new((ushort)(guard is "live-upper" or "extend" ? 1 : 0), 0, 128, 128,
            guard == "live-x" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Opcode == 0x4840));
    }

    private M68kCompilationResult Compile(string entry, M68kCpuTarget cpuTarget = M68kCpuTarget.M68000)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RowLoopFixture).Assembly.Location,
            EntryPoint = typeof(RowLoopFixture).FullName + "::" + entry, IncludedExportNames = [],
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
        return image;
    }
}

public static unsafe class RowLoopFixture
{
    public static void Rows()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static void Words()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[y * 12 + x] = a[y * 16 + x];
        }
    }

    public static uint RowSum()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) sum += a[y * 16 + x];
        }
        return sum;
    }

    public static void Fill()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) a[y * 16 + x] = 45;
        }
    }

    public static void Scan()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[x] = a[x];
            a += 16; b += 12;
        }
    }

    public static void Packed()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[x] = a[x];
            a += 8; b += 8;
        }
    }

    public static void Pitched()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) b[x] = a[x];
            a += 16; b += 12;
        }
    }

    public static void Q15()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        var k = (short)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) b[i] = (short)((a[i] * k) >> 15);
    }

    public static void Q15Fixed()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        var k = (short)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < 64; i++) b[i] = (short)((a[i] * k) >> 15);
    }

    public static int Q15Full() =>
        ((short)APTR.ReadUInt32((APTR)0x2000, 0) * (short)APTR.ReadUInt32((APTR)0x200c, 0)) >> 15;

    public static int Q15Narrow() =>
        (short)(((short)APTR.ReadUInt32((APTR)0x2000, 0) * (short)APTR.ReadUInt32((APTR)0x200c, 0)) >> 15);
}
