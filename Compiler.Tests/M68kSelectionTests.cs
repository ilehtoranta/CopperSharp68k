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
    [CpuBudget(144, 30, 144, 8, 144, 2, 144, 2, "IndexedByte", 1)]
    [CpuBudget(144, 30, 144, 8, 144, 2, 144, 2, "IndexedWord", 2)]
    [CpuBudget(144, 34, 144, 8, 144, 2, 144, 2, "IndexedLong", 4)]
    public void ExecuteLastReachableSwitchTable(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string name, int width)
    {
        bool scaled = target != M68kCpuTarget.M68000;
        ushort index = (ushort)(!scaled || width == 1 ? 0 : width == 2 ? 0x0200 : 0x0400);
        byte[] Table(bool direct)
        {
            var a = new M68kAssembler();
            if (direct) a.EmitConstantSwitchRead("values", width, index);
            else
            {
                a.EmitWord(0x41F9);
                a.EmitAddress("values");
                a.EmitWord(width switch { 1 => 0x1030, 2 => 0x3030, _ => 0x2030 });
                a.EmitWord(index);
            }
            a.EmitWord(0x4E75);
            for (int n = 0; n < 61; n++) a.EmitWord(0x4E71);
            a.MarkDataStart();
            a.Mark("values");
            a.EmitLong(0x007F80FF);
            a.EmitLong(0xFEDA1234);
            a.EmitLong(0x5A5AA5A5);
            a.EmitLong(0x80000000);
            return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        }

        var before = Table(false);
        var after = Table(true);
        Assert.Equal(before.Length - 4, after.Length);
        Assert.Equal((byte)126, after[3]);
        Assert.InRange(after.Length, 1, bytes);
        var bus = new TestBus(0x81000);
        long peak = 0;
        for (int i = 0; i < 16; i += width)
        {
            var reference = Execute(before, i);
            var result = Execute(after, i);
            Assert.Equal(reference.Value, result.Value);
            Assert.Equal(reference.Flags, result.Flags);
            Assert.True(result.Cycles <= reference.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {name} {after.Length} bytes, {peak} cycles");
        Assert.InRange(peak, 1, cycles);

        (uint Value, ushort Flags, long Cycles) Execute(byte[] code, int i)
        {
            code.CopyTo(bus.Memory.AsSpan(0x10000));
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000, 0x80000);
            cpu.State.D[0] = (uint)(scaled ? i / width : i);
            cpu.State.StatusRegister = (ushort)(0x2000 | (i % 8 == 0 ? 31 : 0));
            for (int n = 0; n < 3 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            return (cpu.State.D[0], (ushort)(cpu.State.StatusRegister & 31), (long)cpu.State.Cycles);
        }
    }

    [Theory]
    [CpuBudget(22, 48, 22, 12, 22, 4, 22, 4, "IndexedDispatch")]
    public void IndirectSwitchPreservesRelocationsAndTargets(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string name)
    {
        bool scaled = target != M68kCpuTarget.M68000;
        const uint origin = 0x10000;
        LinkedCode Dispatch(bool tagged)
        {
            var a = new M68kAssembler();
            a.EmitWord(0x43F9); // LEA addresses,A1
            a.EmitAddress("addresses");
            a.EmitWord(0x2271); // MOVEA.L (A1,D2.W),A1
            a.EmitWord((ushort)(scaled ? 0x2400 : 0x2000));
            if (tagged) a.EmitSwitchTableJump(1, ["left", "right"]);
            else a.EmitWord(0x4ED1);
            a.Mark("left");
            a.EmitWord(0x57C0); // SEQ D0
            a.EmitWord(0x4E75);
            a.Mark("right");
            a.EmitWord(0x56C0); // SNE D0
            a.EmitWord(0x4E75);
            a.MarkDataStart();
            a.Mark("addresses");
            a.EmitAddress("left");
            a.EmitAddress("right");
            var linked = a.Link(origin, new Dictionary<string, uint>());
            Assert.Equal(2, linked.Relocations.Count);
            if (tagged)
            {
                Assert.True(a.TryGetInstructionEffects(4, out var jump));
                Assert.Equal(new[] { "left", "right" }, jump.IndirectBranchTargets);
                Assert.Contains(scaled ? "(pc,d2.w*4),a1" : "(pc,d2.w),a1", a.RenderAssembly(target));
            }
            return linked;
        }

        var before = Dispatch(false);
        var after = Dispatch(true);
        Assert.Equal(before.Bytes.Length - 4, after.Bytes.Length);
        Assert.InRange(after.Bytes.Length, 1, bytes);
        var bus = new TestBus(0x81000);
        long peak = 0;
        for (int i = 0; i < 2; i++)
        foreach (ushort flags in new ushort[] { 0, 4, 27, 31 })
        {
            var reference = Execute(before, i, flags);
            var result = Execute(after, i, flags);
            Assert.Equal(reference.Value, result.Value);
            Assert.True(result.Cycles <= reference.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {name} {after.Bytes.Length} bytes, {peak} cycles");
        Assert.InRange(peak, 1, cycles);

        (uint Value, long Cycles) Execute(LinkedCode code, int i, ushort flags)
        {
            code.Bytes.CopyTo(bus.Memory.AsSpan((int)origin));
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(origin, 0x80000);
            cpu.State.D[2] = 0xFFFF0000u | (uint)(scaled ? i : 4 * i);
            cpu.State.StatusRegister = (ushort)(0x2000 | flags);
            for (int n = 0; n < 5 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal(origin + (uint)code.Labels[i == 0 ? "left" : "right"], cpu.State.A[1]);
            Assert.Equal(flags, (ushort)(cpu.State.StatusRegister & 31));
            return (cpu.State.D[0], (long)cpu.State.Cycles);
        }
    }

    [Theory]
    [InlineData(0, true, false, true)]
    [InlineData(50, true, false, true)]
    [InlineData(51, true, false, false)]
    [InlineData(0, false, false, false)]
    [InlineData(0, true, true, false)]
    public void QuickSwitchBoundRequiresReachableEndAndPrivateSelector(int padding, bool signed,
        bool secondaryEntry, bool quick)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0C80);
        a.EmitLong(8);
        if (secondaryEntry) a.Mark("other_selector");
        a.EmitBranch(M68kCondition.CarryClear, "otherwise");
        a.EmitWord(0xD040); // ADD.W D0,D0
        a.EmitConstantSwitchRead("small", 2, 0, allowNegativeIndex: signed);
        if (signed) a.EmitWord(0x48C0);
        a.EmitWord(0x4E75);
        a.Mark("otherwise");
        a.EmitWord(0x7000);
        a.EmitWord(0x4E75);
        for (int n = 0; n < padding; n++) a.EmitWord(0x4E71);
        a.MarkDataStart();
        a.Mark("small");
        for (int n = 0; n < 8; n++) a.EmitWord((ushort)(0x8000 + n));

        var imports = new Dictionary<string, uint>();
        var linked = a.Link(0x10000, imports);
        var code = Convert.ToHexString(linked.Bytes);
        Assert.StartsWith(quick ? "518064" : "0C800000000864", code);
        int extension = quick ? 8 : 12;
        int offset = linked.Labels["small"] + (quick ? 16 : 0) - extension;
        Assert.InRange(offset, 1, 127);
        if (padding == 50) Assert.Equal(126, offset);
        if (padding == 51) Assert.Equal(128, offset + 16);
        Assert.Contains($"D040303B00{offset:X2}", code);
        Assert.Equal(linked.Bytes, a.Link(0x20000, imports).Bytes);
        Assert.Equal(quick, a.RenderAssembly(M68kCpuTarget.M68000).Contains("+16(pc,d0.w)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("short", true)]
    [InlineData("live-hit", false)]
    [InlineData("live-miss", false)]
    [InlineData("live-x", false)]
    [InlineData("other-entry", false)]
    [InlineData("same-register", false)]
    [InlineData("later-alignment", false)]
    [InlineData("bss", false)]
    [InlineData("writable", false)]
    public void RegisterSwitchBoundPreservesLiveValuesAndLayout(string shape, bool quick)
    {
        var a = new M68kAssembler();
        int scratch = shape == "same-register" ? 0 : 1;
        a.EmitWord((ushort)(0x7008 | scratch << 9));
        if (shape == "other-entry") a.Mark("second_compare");
        a.EmitWord((ushort)(0xB080 | scratch));
        a.EmitBranch(M68kCondition.CarryClear, "otherwise");
        a.EmitConstantSwitchRead("small", 4, 0x400, allowNegativeIndex: true);
        EmitReturn(shape == "live-hit");
        a.Mark("otherwise");
        a.EmitWord(0x7000);
        EmitReturn(shape == "live-miss");
        if (shape == "later-alignment") a.RequestLongAlignment("otherwise");
        a.MarkDataStart();
        a.Mark("small");
        for (int n = 0; n < 8; n++) a.EmitLong((uint)(100000 + n));
        if (shape == "bss") a.MarkBssStart();
        if (shape == "writable") a.MarkWritableDataStart();
        if (shape is "bss" or "writable") a.EmitLong(0);

        var imports = new Dictionary<string, uint>();
        var linked = a.Link(0x10000, imports);
        var code = Convert.ToHexString(linked.Bytes);
        Assert.StartsWith(quick ? "518064" : scratch == 0 ? "7008B08064" : "7208B08164", code);
        int read = code.IndexOf("203B04", StringComparison.Ordinal) / 2;
        if (quick) Assert.Equal(4, read);
        else Assert.True(read is 6 or 8);
        int displacement = linked.Labels["small"] + (quick ? 32 : 0) - (read + 2);
        Assert.Contains($"203B04{displacement:X2}", code);
        if (shape == "later-alignment") Assert.Equal(0, linked.Labels["otherwise"] & 3);
        Assert.Equal(linked.Bytes, a.Link(0x20000, imports).Bytes);

        void EmitReturn(bool live)
        {
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                (ushort)(live ? 3 : 1), 0, 0, 0,
                shape == "live-x" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            a.EmitWord(0x4E75);
        }
    }

    [Theory]
    [InlineData(0, "near", true)]
    [InlineData(61, "last-even-byte", true)]
    [InlineData(62, "first-word-displacement", false)]
    [InlineData(0, "other-entry", false)]
    [InlineData(0, "ordinary-address", false)]
    public void ReadOnlySwitchUsesBriefPcIndexOnlyWhenItFits(int padding, string shape, bool direct)
    {
        const string label = "case_values";
        var a = new M68kAssembler();
        if (shape == "ordinary-address")
        {
            a.EmitWord(0x41F9);
            a.EmitAddress(label);
            a.EmitWord(0x3030);
            a.EmitWord(0x0200);
        }
        else a.EmitConstantSwitchRead(label, 2, 0x0200);
        if (shape == "other-entry") a.AddGeneratedBranchLabel("enter_at_read", 6);
        a.EmitWord(0x4E75);
        for (int n = 0; n < padding; n++) a.EmitWord(0x4E71);
        a.MarkDataStart();
        a.Mark(label);
        a.EmitWord(0x1234);
        a.EmitWord(0xFEDA);

        var imports = new Dictionary<string, uint>();
        var code = a.Link(0x10000, imports).Bytes;
        Assert.Equal(code, a.Link(0x20000, imports).Bytes);
        Assert.Equal((direct ? 10 : 14) + 2 * padding, code.Length);
        int displacement = (direct ? 4 : 8) + 2 * padding;
        string expected = direct ? $"303B02{displacement:X2}4E75" : $"41FA{displacement:X4}303002004E75";
        Assert.StartsWith(expected, Convert.ToHexString(code));
        Assert.Contains(direct ? "(pc,d0.w*2),d0" : "(a0,d0.w*2),d0", a.RenderAssembly(M68kCpuTarget.M68020));
    }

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
    [CpuBudget(30, 108, 30, 21, 30, 6, 30, 6, nameof(SelectionFixture.Config))]
    [CpuBudget(26, 90, 26, 20, 26, 6, 26, 6, nameof(SelectionFixture.ZeroBias))]
    [CpuBudget(28, 98, 28, 21, 28, 7, 28, 7, nameof(SelectionFixture.WrappedBias))]
    [CpuBudget(34, 114, 34, 24, 34, 10, 34, 10, nameof(SelectionFixture.SevenSamples))]
    [CpuBudget(38, 128, 38, 29, 38, 10, 38, 10, nameof(SelectionFixture.TwentySamples))]
    [CpuBudget(38, 130, 38, 29, 38, 10, 38, 10, nameof(SelectionFixture.OffsetSamples))]
    [CpuBudget(14, 68, 14, 14, 14, 4, 14, 4, nameof(SelectionFixture.Frame))]
    [CpuBudget(18, 80, 12, 30, 12, 4, 12, 4, nameof(SelectionFixture.Times45))]
    [CpuBudget(18, 84, 12, 30, 12, 4, 12, 4, nameof(SelectionFixture.Times85))]
    [CpuBudget(20, 86, 12, 30, 12, 4, 12, 4, nameof(SelectionFixture.TimesNegative))]
    [CpuBudget(34, 68, 32, 15, 34, 5, 34, 5, nameof(SelectionFixture.ByteTable))]
    [CpuBudget(40, 72, 36, 15, 38, 5, 38, 5, nameof(SelectionFixture.WordTable))]
    [CpuBudget(40, 76, 36, 17, 38, 6, 38, 6, nameof(SelectionFixture.SignedByte))]
    [CpuBudget(42, 70, 40, 16, 40, 6, 40, 6, nameof(SelectionFixture.SignedWord))]
    [CpuBudget(54, 74, 50, 14, 50, 5, 50, 5, nameof(SelectionFixture.LongTable))]
    [CpuBudget(54, 74, 50, 14, 50, 5, 50, 5, nameof(SelectionFixture.MixedTable))]
    [CpuBudget(92, 104, 86, 20, 88, 7, 88, 7, nameof(SelectionFixture.Effect))]
    [CpuBudget(14, 62, 14, 14, 14, 4, 14, 4, nameof(SelectionFixture.Alias))]
    [CpuBudget(34, 432, 36, 95, 34, 37, 34, 37, nameof(SelectionFixture.Changing))]
    [CpuBudget(18, 78, 12, 30, 12, 4, 12, 4, nameof(SelectionFixture.TimesMinus11))]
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
        M68kBudgetChecks.AssertAllocation(image);
        if (entry is nameof(SelectionFixture.Config) or nameof(SelectionFixture.ZeroBias) or
            nameof(SelectionFixture.WrappedBias) or nameof(SelectionFixture.Changing) or
            nameof(SelectionFixture.SevenSamples) or nameof(SelectionFixture.TwentySamples) or
            nameof(SelectionFixture.OffsetSamples) or
            nameof(SelectionFixture.Frame) or nameof(SelectionFixture.Alias))
            M68kBudgetChecks.AssertStackFree(a);
        if (entry is nameof(SelectionFixture.SignedByte) or nameof(SelectionFixture.ByteTable) or
            nameof(SelectionFixture.SignedWord) or nameof(SelectionFixture.WordTable) or
            nameof(SelectionFixture.LongTable) or nameof(SelectionFixture.MixedTable))
        {
            string width = entry switch
            {
                nameof(SelectionFixture.SignedByte) or nameof(SelectionFixture.ByteTable) => "b",
                nameof(SelectionFixture.SignedWord) or nameof(SelectionFixture.WordTable) => "w",
                _ => "l"
            };
            string scale = cpuTarget == M68kCpuTarget.M68000 ? "" :
                width == "w" ? "*2" : width == "l" ? "*4" : "";
            string suffix = System.Text.RegularExpressions.Regex.Escape($"(pc,d0.w{scale}),d0");
            Assert.Matches($@"move\.{width}\t[0-9]+{suffix}", assembly);
            Assert.Empty(image.Relocations);
        }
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
                nameof(SelectionFixture.ZeroBias) => value * 8,
                nameof(SelectionFixture.WrappedBias) => value * 8 + 3,
                nameof(SelectionFixture.SevenSamples) => value * 7 + 27,
                nameof(SelectionFixture.TwentySamples) => value * 20 + 357,
                nameof(SelectionFixture.OffsetSamples) => value * 28 + 469,
                nameof(SelectionFixture.Times45) => value * 45,
                nameof(SelectionFixture.Times85) => value * 85,
                nameof(SelectionFixture.TimesNegative) => 0u - value * 45,
                nameof(SelectionFixture.TimesMinus11) => 0u - value * 11,
                nameof(SelectionFixture.Alias) or nameof(SelectionFixture.Changing) => value * 8 + 28,
                nameof(SelectionFixture.ByteTable) => SelectionFixture.MapByte(value),
                nameof(SelectionFixture.WordTable) => SelectionFixture.MapWord(value),
                nameof(SelectionFixture.SignedByte) => (uint)SelectionFixture.MapSignedByte(value),
                nameof(SelectionFixture.SignedWord) => (uint)SelectionFixture.MapSignedWord(value),
                nameof(SelectionFixture.LongTable) => SelectionFixture.MapLong(value),
                nameof(SelectionFixture.MixedTable) => (uint)SelectionFixture.MapMixed(value),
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

    public static uint ZeroBias()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return SumOffset();
    }

    private static uint SumOffset()
    {
        uint sum = unchecked(0u - 52);
        for (uint i = 3; i < 11; i++) sum += config + i;
        return sum;
    }

    public static uint SevenSamples()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return SumSevenSamples();
    }

    private static uint SumSevenSamples()
    {
        uint sum = uint.MaxValue;
        for (uint i = 1; i < 8; i++) sum += config + i;
        return sum;
    }

    public static uint TwentySamples()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return SumTwentySamples();
    }

    private static uint SumTwentySamples()
    {
        uint sum = 7;
        for (uint i = 8; i < 28; i++) sum += config + i;
        return sum;
    }

    public static uint OffsetSamples()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return SumOffsetSamples();
    }

    private static uint SumOffsetSamples()
    {
        uint sum = 7;
        for (uint i = 3; i < 31; i++) sum += config + i;
        return sum;
    }

    public static uint WrappedBias()
    {
        config = APTR.ReadUInt32((APTR)0x2000, 0);
        return SumNearLimit();
    }

    private static uint SumNearLimit()
    {
        uint sum = 103;
        for (uint i = 0x7FFFFFF0; i < 0x7FFFFFF8; i++) sum += i + config;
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
    public static uint LongTable() => MapLong(APTR.ReadUInt32((APTR)0x2000, 0));
    public static int MixedTable() => MapMixed(APTR.ReadUInt32((APTR)0x2000, 0));

    public static uint MapLong(uint value) => value switch
    {
        0 => 0x80000000, 1 => 0x12345678, 2 => 0, 3 => 65535, 4 => int.MaxValue,
        5 => 0xDEADBEEF, 6 => 0x1234567A, 7 => 0x02000000, _ => 99
    };

    // Neither sign nor zero extension of a word covers both -1 and 65535.
    public static int MapMixed(uint value) => value switch
    {
        0 => -1, 1 => 65535, 2 => -2, 3 => 32768, 4 => 3, 5 => -65, 6 => 5, 7 => 42, _ => -7
    };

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
