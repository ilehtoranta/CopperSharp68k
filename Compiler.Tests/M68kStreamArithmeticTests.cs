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

public sealed class M68kStreamArithmeticTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(22, 1604, 24, 528, 22, 134, 22, 134, nameof(StreamArithmeticFixture.Sum))]
    [CpuBudget(24, 2116, 26, 592, 24, 198, 24, 198, nameof(StreamArithmeticFixture.Stride))]
    [CpuBudget(34, 3292, 36, 853, 34, 328, 34, 328, nameof(StreamArithmeticFixture.SumBoth))]
    [CpuBudget(24, 1488, 24, 593, 24, 134, 24, 134, nameof(StreamArithmeticFixture.Copy))]
    [CpuBudget(22, 1220, 24, 464, 22, 134, 22, 134, nameof(StreamArithmeticFixture.Fill))]
    [CpuBudget(32, 5404, 38, 2071, 32, 264, 32, 264, nameof(StreamArithmeticFixture.Signed))]
    [CpuBudget(32, 5466, 38, 2071, 32, 264, 32, 264, nameof(StreamArithmeticFixture.Unsigned))]
    [CpuBudget(26, 5380, 30, 2065, 26, 262, 26, 262, nameof(StreamArithmeticFixture.FixedDot))]
    [CpuBudget(30, 2520, 34, 725, 30, 201, 30, 201, nameof(StreamArithmeticFixture.Interleaved))]
    [CpuBudget(22, 2488, 24, 718, 22, 198, 22, 198, nameof(StreamArithmeticFixture.FixedPair))]
    [CpuBudget(24, 3000, 26, 782, 24, 262, 24, 262, nameof(StreamArithmeticFixture.Padded))]
    [CpuBudget(20, 5484, 20, 2058, 20, 260, 20, 260, nameof(StreamArithmeticFixture.Stereo))]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(StreamArithmeticFixture).Assembly.Location,
            EntryPoint = typeof(StreamArithmeticFixture).FullName + "::" + entry, IncludedExportNames = [],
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
        var bus = new TestBus(0x110000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int left = 0x20000, right = 0xb0000;
        bool fixedLength = entry is nameof(StreamArithmeticFixture.FixedDot) or nameof(StreamArithmeticFixture.FixedPair)
            or nameof(StreamArithmeticFixture.Padded) or nameof(StreamArithmeticFixture.Stereo);
        foreach (int count in fixedLength ? new[] { 64 } : new[] { 64, 0, 1, 13, 32768, 65535 })
        {
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : left);
            bus.WriteLong(0x2004, count == 0 ? uint.MaxValue : right);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)count);
            bus.WriteLong(0x100000, 0x1000);
            int strideBytes = entry == nameof(StreamArithmeticFixture.Padded) ? 12 : 8;
            for (int i = 0; i < strideBytes * count; i++) bus.Memory[left + i] = (byte)(13 * i + 71);
            for (int i = 0; i < 4 * count; i++) bus.Memory[right + i] = (byte)(37 * i + 185);
            if (count == 1)
            {
                bus.WriteWord(left, 0x8000);
                bus.WriteWord(right, 0xffff);
            }
            uint x = 0, y = 0;
            bool copy = entry == nameof(StreamArithmeticFixture.Copy);
            bool fill = entry == nameof(StreamArithmeticFixture.Fill);
            int destination = copy ? right : left;
            byte[] expected = bus.Memory.AsSpan(destination - 1, count + 2).ToArray();
            for (int i = 0; i < count; i++)
            {
                if (copy || fill) expected[i + 1] = copy ? bus.Memory[left + i] : (byte)45;
                else if (entry is nameof(StreamArithmeticFixture.Interleaved) or nameof(StreamArithmeticFixture.FixedPair)
                    or nameof(StreamArithmeticFixture.Padded))
                {
                    x = unchecked(x + bus.ReadLong((uint)(left + strideBytes * i)));
                    y = unchecked(y + bus.ReadLong((uint)(left + strideBytes * i + 4)));
                }
                else x = unchecked(x + (entry switch
                {
                    nameof(StreamArithmeticFixture.Sum) => bus.ReadLong((uint)(left + i * 4)),
                    nameof(StreamArithmeticFixture.Stride) => bus.ReadLong((uint)(left + i * 8)),
                    nameof(StreamArithmeticFixture.SumBoth) => bus.ReadLong((uint)(left + i * 4)) ^
                        bus.ReadLong((uint)(right + i * 4)),
                    nameof(StreamArithmeticFixture.Unsigned) => (uint)bus.ReadWord((uint)(left + i * 2)) *
                        bus.ReadWord((uint)(right + i * 2)),
                    nameof(StreamArithmeticFixture.Signed) or nameof(StreamArithmeticFixture.FixedDot) =>
                        (uint)((short)bus.ReadWord((uint)(left + i * 2)) * (short)bus.ReadWord((uint)(right + i * 2))),
                    nameof(StreamArithmeticFixture.Stereo) => (uint)((short)bus.ReadWord((uint)(left + i * 4)) *
                        (short)bus.ReadWord((uint)(left + i * 4 + 2))),
                    _ => throw new InvalidOperationException()
                }));
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 8000 + 32 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (copy || fill) Assert.Equal(expected, bus.Memory.AsSpan(destination - 1, count + 2).ToArray());
            else Assert.Equal(x ^ y, cpu.State.D[0]);
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("sum", "", true)]
    [InlineData("sum", "full-width", false)]
    [InlineData("sum", "live-bound", true)]
    [InlineData("sum", "modified-bound", false)]
    [InlineData("sum", "live-index", false)]
    [InlineData("sum", "other-cpu", true)]
    [InlineData("multiply", "", true)]
    [InlineData("multiply", "live-input", false)]
    [InlineData("multiply", "modified-bound", false)]
    [InlineData("multiply", "live-cursor", false)]
    [InlineData("multiply", "same-cursor", false)]
    [InlineData("multiply", "extra-entry", false)]
    [InlineData("pair", "", true)]
    [InlineData("pair", "different-base", false)]
    [InlineData("pair", "different-stride", false)]
    [InlineData("pair", "wrong-offset", false)]
    [InlineData("pair", "live-cursor", false)]
    [InlineData("pair", "live-scratch", false)]
    public void StreamLoopRequiresStableOperands(string kind, string guard, bool fold)
    {
        var a = new M68kAssembler();
        if (guard != "full-width") { a.EmitWord(0x0285); a.EmitLong(65535); }
        a.EmitWord(0x7400); // MOVEQ #0,D2
        a.Mark("test");
        a.EmitWord(0xB485); // CMP.L D5,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2002); // MOVE.L D2,D0
        if (kind == "multiply")
        {
            a.EmitWord(0xD080); // ADD.L D0,D0
            a.EmitWord(0x2044); a.EmitWord(0xD1C0); a.EmitWord(0x3210); // MOVE.W (A0),D1
            if (guard == "extra-entry") a.Mark("external");
            a.EmitWord(0x2002); a.EmitWord(0xD080);
            a.EmitWord(guard == "same-cursor" ? (ushort)0x3030 : (ushort)0x3031);
            a.EmitWord(0x0800); // MOVE.W (An,D0.L),D0
            a.EmitWord(0xC1C1); a.EmitWord(0xD680); // MULS.W D1,D0 / ADD.L D0,D3
        }
        else
        {
            a.EmitWord(kind == "pair" ? (ushort)0xE788 : (ushort)0xE588);
            a.EmitWord(0x2044); a.EmitWord(0xD1C0); a.EmitWord(0xD690);
            if (kind == "pair")
            {
                a.EmitWord(0x2002);
                a.EmitWord(guard == "different-stride" ? (ushort)0xE588 : (ushort)0xE788);
                a.EmitWord(guard == "wrong-offset" ? (ushort)0x5480 : (ushort)0x5880);
                a.EmitWord(guard == "different-base" ? (ushort)0x2047 : (ushort)0x2044);
                a.EmitWord(0xD1C0); a.EmitWord(0xDC90); // ADD.L (A0),D6
            }
        }
        if (guard == "modified-bound") a.EmitWord(0x5285);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        int live = 0x48 | (guard switch
        {
            "live-input" => 2, "live-scratch" => 1, "live-index" => 4, "live-bound" => 32, _ => 0
        });
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, (ushort)(guard == "live-cursor" ? 129 : 128),
            128, M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
        if (!fold) return;
        Assert.Contains(code, i => i.Opcode == (guard == "live-bound" ? 0x51CA : 0x51CD));
        Assert.Contains(code, i => i.Opcode == (kind == "multiply" ? 0xC1D9 : 0xD698));
        if (kind == "pair") Assert.Contains(code, i => i.Opcode == 0xDC98);
    }
}

public static unsafe class StreamArithmeticFixture
{
    public static uint Sum()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += a[i];
        return sum;
    }

    public static uint Stride()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += a[2 * i];
        return sum;
    }

    public static uint SumBoth()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += a[i] ^ b[i];
        return sum;
    }

    public static void Copy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) b[i] = a[i];
    }

    public static void Fill()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i] = 45;
    }

    public static uint Signed()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += (uint)(a[i] * b[i]);
        return sum;
    }

    public static uint Unsigned()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += (uint)(a[i] * b[i]);
        return sum;
    }

    public static uint FixedDot()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += (uint)(a[i] * b[i]);
        return sum;
    }

    public static uint Interleaved()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0, y = 0;
        for (int i = 0; i < count; i++) { sum += a[i * 2]; y += a[i * 2 + 1]; }
        return sum ^ y;
    }

    public static uint FixedPair()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0, y = 0;
        for (int i = 0; i < 64; i++) { sum += a[i * 2]; y += a[i * 2 + 1]; }
        return sum ^ y;
    }

    public static uint Padded()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0, y = 0;
        for (int i = 0; i < 64; i++) { sum += a[i * 3]; y += a[i * 3 + 1]; }
        return sum ^ y;
    }

    public static uint Stereo()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += (uint)(a[i * 2] * a[i * 2 + 1]);
        return sum;
    }
}
