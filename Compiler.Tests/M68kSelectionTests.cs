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

public sealed class M68kSelectionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(64, false, true)]
    [InlineData(32767, false, true)]
    [InlineData(32768, false, false)]
    [InlineData(64, true, false)]
    public void RotatedTestNeedsAnUnmodifiedSignedWordIndex(int limit, bool changed, bool narrow)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x0C82);
        a.EmitLong((uint)limit);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.Mark("method:sum:BB0001");
        a.EmitWord(0xD082);
        if (changed) a.EmitWord(0xD481); // ADD.L D1,D2
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Contains(code, op => op.Opcode == (narrow ? 0x0C42 : 0x0C82));
    }

    [Theory]
    [CpuBudget(50, 2822, 52, 541, 50, 332, 50, 332, nameof(SelectionFixture.Config))]
    [CpuBudget(26, 2862, 54, 1123, 56, 654, 56, 654, nameof(SelectionFixture.Frame))]
    [CpuBudget(18, 80, 14, 32, 14, 5, 14, 5, nameof(SelectionFixture.Times45))]
    [CpuBudget(18, 84, 14, 32, 14, 5, 14, 5, nameof(SelectionFixture.Times85))]
    [CpuBudget(20, 86, 14, 32, 14, 5, 14, 5, nameof(SelectionFixture.TimesNegative))]
    [CpuBudget(40, 80, 116, 30, 116, 13, 116, 13, nameof(SelectionFixture.ByteTable))]
    [CpuBudget(46, 84, 128, 30, 128, 13, 128, 13, nameof(SelectionFixture.WordTable))]
    [CpuBudget(46, 88, 112, 28, 112, 13, 112, 13, nameof(SelectionFixture.SignedByte))]
    [CpuBudget(52, 88, 122, 29, 124, 13, 124, 13, nameof(SelectionFixture.SignedWord))]
    [CpuBudget(102, 136, 102, 30, 102, 12, 102, 12, nameof(SelectionFixture.Effect))]
    [CpuBudget(24, 366, 64, 250, 64, 125, 64, 125, nameof(SelectionFixture.Alias))]
    [CpuBudget(48, 760, 48, 140, 48, 80, 48, 80, nameof(SelectionFixture.Changing))]
    [CpuBudget(18, 78, 14, 32, 14, 5, 14, 5, nameof(SelectionFixture.TimesMinus11))]
    public void CompiledSelection(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(SelectionFixture).Assembly.Location,
            EntryPoint = typeof(SelectionFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        string assembly = a.RenderAssembly(cpuTarget);
        output.WriteLine(assembly);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        if (cpuTarget == M68kCpuTarget.M68000 && entry == nameof(SelectionFixture.SignedByte)) Assert.Contains("move.b\t(a0,d0.w),d0", assembly);
        if (cpuTarget == M68kCpuTarget.M68000 && entry == nameof(SelectionFixture.SignedWord)) Assert.Contains("move.w\t(a0,d0.w),d0", assembly);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        foreach (uint value in new uint[] { 6, 0, 1, 2, 3, 4, 5, 7, 8, 9, 0x8000, 0xffff, 0x10000,
            0x7fffffff, 0x80000000, 0x99cc77ee, 0x13572468, uint.MaxValue })
        {
            bus.WriteLong(0x2000, value);
            bus.WriteLong(0x2004, ~value);
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 8000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (value == 6)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
        Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
            uint expected = unchecked(entry switch
            {
                nameof(SelectionFixture.Config) or nameof(SelectionFixture.Frame) => value * 64 + 2016,
                nameof(SelectionFixture.Times45) => value * 45,
                nameof(SelectionFixture.Times85) => value * 85,
                nameof(SelectionFixture.TimesNegative) => 0u - value * 45,
                nameof(SelectionFixture.TimesMinus11) => 0u - value * 11,
                nameof(SelectionFixture.Alias) or nameof(SelectionFixture.Changing) => value * 8 + 28,
                nameof(SelectionFixture.ByteTable) => SelectionFixture.MapByte(value),
                nameof(SelectionFixture.WordTable) => SelectionFixture.MapWord(value),
                nameof(SelectionFixture.SignedByte) => (uint)SelectionFixture.MapSignedByte(value),
                nameof(SelectionFixture.SignedWord) => (uint)SelectionFixture.MapSignedWord(value),
                nameof(SelectionFixture.Effect) => value == 6 ? ~value : value < 8 ? value + 11 : 0u,
                _ => throw new InvalidOperationException()
            });
            Assert.Equal(expected, cpu.State.D[0]);
        }
    }
}

public static class SelectionFixture
{
    private static uint config;
    public static uint Config()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return ConfigLoop();
    }

    private static uint ConfigLoop()
    {
        uint sum = 0;
        for (uint i = 0; i < 64; i++) sum += config + i;
        return sum;
    }

    private struct Pair { public uint X, Y; }
    public static uint Frame()
    {
        Pair pair;
        pair.X = APTR.ReadUInt32((APTR)0x2000, 0);
        pair.Y = 0;
        for (uint i = 0; i < 64; i++) pair.Y += pair.X + i;
        return pair.Y;
    }

    public static uint Times45() => APTR.ReadUInt32((APTR)0x2000, 0) * 45;
    public static uint Times85() => APTR.ReadUInt32((APTR)0x2000, 0) * 85;
    public static uint TimesNegative() => unchecked(APTR.ReadUInt32((APTR)0x2000, 0) * (uint)-45);
    public static uint TimesMinus11() => unchecked(APTR.ReadUInt32((APTR)0x2000, 0) * (uint)-11);
    public static uint Changing()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 8; i++) sum += config++;
        return sum;
    }

    public static uint Alias()
    {
        Pair pair;
        pair.X = APTR.ReadUInt32((APTR)0x2000, 0);
        pair.Y = 0;
        for (int i = 0; i < 8; i++)
        {
            pair.Y += pair.X;
            pair.X++;
        }
        return pair.Y;
    }

    public static uint ByteTable() => MapByte(APTR.ReadUInt32((APTR)0x2000, 0));
    public static uint WordTable() => MapWord(APTR.ReadUInt32((APTR)0x2000, 0));
    public static int SignedByte() => MapSignedByte(APTR.ReadUInt32((APTR)0x2000, 0));
    public static int SignedWord() => MapSignedWord(APTR.ReadUInt32((APTR)0x2000, 0));
    public static uint Effect() => APTR.ReadUInt32((APTR)0x2000, 0) switch
    {
        0 => 11, 1 => 12, 2 => 13, 3 => 14, 4 => 15, 5 => 16,
        6 => APTR.ReadUInt32((APTR)0x2004, 0), 7 => 18, _ => 0
    };

    public static int MapSignedByte(uint value) => value switch
    {
        0 => -128, 1 => 127, 2 => -1, 3 => 0, 4 => -34, 5 => 9, 6 => -42, 7 => 17, 8 => -6, _ => 777
    };

    public static int MapSignedWord(uint value)
    {
        switch (value)
        {
            case 0: return -32768;
            case 1: return 32767;
            case 2: return -1;
            case 3: return 0;
            case 4: return 42;
            case 5: return -777;
            case 6: return 1001;
            case 7: return -200;
            default: return 123456;
        }
    }

    public static uint MapByte(uint value) => value switch
    {
        0 => 10, 1 => 205, 2 => 55, 3 => 42, 4 => 151, 5 => 73, 6 => 200, 7 => 91, _ => 999
    };

    public static uint MapWord(uint value) => value switch
    {
        0 => 1010, 1 => 205, 2 => 65535, 3 => 3242, 4 => 151, 5 => 734, 6 => 62000, 7 => 91, _ => 99
    };
}
