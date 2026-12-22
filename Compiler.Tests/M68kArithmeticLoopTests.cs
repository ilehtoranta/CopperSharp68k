using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kArithmeticLoopTests(ITestOutputHelper output)
{
    private static M68kCompilationResult Compile(string entry, bool compact, M68kCpuTarget cpuTarget = M68kCpuTarget.M68000) =>
        AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ArithmeticLoopFixture).Assembly.Location,
            EntryPoint = typeof(ArithmeticLoopFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            CodeSizeOptimizations = compact ? new() { SizeFirstCosts = true } : null,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });

    [Theory]
    [CpuBudget(24, 4012, 26, 972, 24, 388, 24, 388, nameof(ArithmeticLoopFixture.Mix))]
    [CpuBudget(20, 1588, 24, 590, 24, 198, 24, 198, nameof(ArithmeticLoopFixture.Sum))]
    [CpuBudget(24, 2484, 26, 846, 24, 261, 24, 261, nameof(ArithmeticLoopFixture.Fold))]
    [CpuBudget(32, 3892, 36, 1234, 36, 583, 36, 583, nameof(ArithmeticLoopFixture.HighBits))]
    [CpuBudget(30, 3380, 36, 1362, 36, 583, 36, 583, nameof(ArithmeticLoopFixture.LowBits))]
    [CpuBudget(26, 4916, 36, 1234, 36, 583, 36, 583, nameof(ArithmeticLoopFixture.HighBits), true)]
    [CpuBudget(26, 4916, 36, 1362, 36, 583, 36, 583, nameof(ArithmeticLoopFixture.LowBits), true)]
    public void CompiledArithmeticMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, int cycleBudget,
        string entry, bool compact = false)
    {
        var image = Compile(entry, compact, cpuTarget);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(cpuTarget));
        Assert.True(image.Code.Length <= byteBudget, $"{entry} uses {image.Code.Length} bytes");
        foreach (var seed in new uint[] { 0x12345678, 0, 0x80000000, uint.MaxValue })
        {
            uint expected = seed;
            bus.WriteLong(0x2000, seed);
            for (int i = 0; i < 64; i++)
            {
                uint x = unchecked(seed * (uint)(i + 1) + (uint)i);
                bus.WriteLong((uint)(0x3000 + i * 4), x);
                expected = entry switch
                {
                    nameof(ArithmeticLoopFixture.Mix) => unchecked(((expected << 3) ^ (expected >> 5)) + 7),
                    nameof(ArithmeticLoopFixture.Sum) => unchecked(expected + x),
                    nameof(ArithmeticLoopFixture.HighBits) => (expected >> 15) ^ x,
                    nameof(ArithmeticLoopFixture.LowBits) => (expected << 15) ^ x,
                    _ => unchecked((expected ^ x) << 1)
                };
            }
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int i = 0; i < 5000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            Assert.True(cpu.State.Cycles <= cycleBudget, $"{entry} took {cpu.State.Cycles} cycles");
            output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} {cpu.State.Cycles}");
        }
    }

    [Theory]
    [CpuBudget(18, 1584, 18, 523, 18, 133, 18, 133, nameof(ArithmeticLoopFixture.Indexed))]
    [CpuBudget(18, 1576, 18, 522, 18, 133, 18, 133, nameof(ArithmeticLoopFixture.IndexedConstant))]
    [CpuBudget(18, 1408, 26, 698, 28, 349, 28, 349, nameof(ArithmeticLoopFixture.Nonzero))]
    [CpuBudget(28, 1608, 32, 722, 32, 394, 32, 394, nameof(ArithmeticLoopFixture.Variable))]
    [CpuBudget(12, 56, 14, 32, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.TimesFive))]
    [CpuBudget(12, 56, 14, 51, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.DivideEight))]
    [CpuBudget(20, 84, 18, 53, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.DivideNegative))]
    [CpuBudget(24, 58, 16, 52, 16, 6, 16, 6, nameof(ArithmeticLoopFixture.RemainderEight))]
    [CpuBudget(36, 100, 24, 56, 24, 10, 24, 10, nameof(ArithmeticLoopFixture.QuotientFirst))]
    [CpuBudget(42, 108, 26, 58, 26, 11, 26, 11, nameof(ArithmeticLoopFixture.RemainderFirst))]
    [CpuBudget(12, 58, 14, 32, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.TimesNegative))]
    [CpuBudget(8, 48, 8, 11, 8, 3, 8, 3, nameof(ArithmeticLoopFixture.TimesSixteen))]
    [CpuBudget(10, 54, 10, 12, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.TimesMinusSixteen))]
    [CpuBudget(14, 58, 14, 14, 14, 4, 14, 4, nameof(ArithmeticLoopFixture.TimesMin))]
    [CpuBudget(24, 142, 18, 53, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.DivideMin))]
    public void ReducedArithmeticMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, long cycleBudget,
        string entry)
    {
        var image = Compile(entry, false, cpuTarget);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(cpuTarget));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x2000, 0x3000);
        foreach (uint seed in new uint[] { 64, 0, 1, 7, 8, 9, 0x7fffffff, 0x80000000, 0x80000001,
            0xfffffff7, 0xfffffff8, 0xfffffff9, uint.MaxValue, 0x58fed305, 0xa357fc89 })
        {
            bus.WriteLong(0x2004, seed);
            uint expected = 0;
            for (int i = 0; i < 256; i++)
            {
                uint x = unchecked((seed + 1) * (uint)(i + 1) + (uint)i);
                bus.WriteLong(0x3000 + (uint)i * 4, x);
                if (i < (entry == nameof(ArithmeticLoopFixture.Variable) ? (byte)seed : 64) &&
                    (entry != nameof(ArithmeticLoopFixture.Nonzero) || i >= 7))
                    expected = unchecked(expected + x);
            }
            int signed = unchecked((int)seed);
            expected = unchecked(entry switch
            {
                nameof(ArithmeticLoopFixture.TimesFive) => seed * 5,
                nameof(ArithmeticLoopFixture.TimesNegative) => (uint)(signed * -7),
                nameof(ArithmeticLoopFixture.TimesSixteen) => seed * 16,
                nameof(ArithmeticLoopFixture.TimesMinusSixteen) => (uint)(signed * -16),
                nameof(ArithmeticLoopFixture.TimesMin) => seed * 0x80000000,
                nameof(ArithmeticLoopFixture.DivideEight) => (uint)(signed / 8),
                nameof(ArithmeticLoopFixture.DivideMin) => (uint)(signed / int.MinValue),
                nameof(ArithmeticLoopFixture.DivideNegative) => (uint)(signed / -1024),
                nameof(ArithmeticLoopFixture.RemainderEight) => (uint)(signed % 8),
                nameof(ArithmeticLoopFixture.QuotientFirst) => (uint)((signed / 8) - (signed % 8)),
                nameof(ArithmeticLoopFixture.RemainderFirst) => (uint)((signed % -16) - (signed / -16)),
                _ => expected
            });
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int i = 0; i < 10000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            if (seed == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.True(image.Code.Length <= byteBudget, $"{entry} uses {image.Code.Length} bytes");
                Assert.True(cpu.State.Cycles <= cycleBudget, $"{entry} took {cpu.State.Cycles} cycles");
            }
        }
    }

    [Theory]
    [InlineData(11, true, false)]
    [InlineData(12, true, true)]
    [InlineData(14, false, false)]
    [InlineData(15, false, true)]
    [InlineData(16, false, false)]
    public void RotationRequiresACycleWinAfterChargingForExtraBytes(int count, bool left, bool wins)
    {
        Assert.Equal(wins, M68kTargetCostModel.PreferM68000RotatedShift(count, left, true));
        Assert.False(M68kTargetCostModel.PreferM68000RotatedShift(count, left, false));
    }

    [Theory]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, nameof(ArithmeticLoopFixture.Mask), 0x80000000u)]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, nameof(ArithmeticLoopFixture.NegativeMask), 0xfffffeffu)]
    [CpuBudget(6, 24, 6, 7, 6, 3, 6, 3, nameof(ArithmeticLoopFixture.HighWord), 0x70000u)]
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, nameof(ArithmeticLoopFixture.MiddleByte), 0x7f00u)]
    public void CompactConstantsReconstructAllBits(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, int cycleBudget,
        string entry, uint expected)
    {
        var image = Compile(entry, true, cpuTarget);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
        for (int i = 0; i < 10 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[0]);
        Assert.InRange(image.Code.Length, 1, byteBudget);
        Assert.InRange((long)cpu.State.Cycles, 1, cycleBudget);
        output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} {cpu.State.Cycles}");
    }
}

public static class ArithmeticLoopFixture
{
    public static unsafe uint Indexed()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += p[i];
        return sum;
    }

    public static unsafe uint IndexedConstant()
    {
        var p = (uint*)0x3000;
        uint sum = 0;
        for (int i = 0; i < 64; i++) sum += p[i];
        return sum;
    }

    public static uint Nonzero()
    {
        var p = (APTR)0x301c;
        uint sum = 0;
        for (int i = 7; i < 64; i++)
        {
            sum += APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return sum;
    }

    public static uint Variable()
    {
        var p = (APTR)0x3000;
        int count = (byte)APTR.ReadUInt32((APTR)0x2004, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return sum;
    }

    public static uint TimesFive() => APTR.ReadUInt32((APTR)0x2004, 0) * 5;
    public static int DivideEight() => (int)APTR.ReadUInt32((APTR)0x2004, 0) / 8;
    public static int DivideNegative() => (int)APTR.ReadUInt32((APTR)0x2004, 0) / -1024;
    public static int DivideMin() => (int)APTR.ReadUInt32((APTR)0x2004, 0) / int.MinValue;
    public static int RemainderEight() => (int)APTR.ReadUInt32((APTR)0x2004, 0) % 8;
    public static int TimesNegative() => unchecked((int)APTR.ReadUInt32((APTR)0x2004, 0) * -7);
    public static uint TimesSixteen() => APTR.ReadUInt32((APTR)0x2004, 0) * 16;
    public static int TimesMinusSixteen() => unchecked((int)APTR.ReadUInt32((APTR)0x2004, 0) * -16);
    public static uint TimesMin() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x80000000;
    public static int QuotientFirst()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 8 - x % 8;
    }

    public static int RemainderFirst()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % -16 - x / -16;
    }

    public static uint Mask() => 0x80000000;
    public static uint NegativeMask() => 0xfffffeff;
    public static uint HighWord() => 0x70000;
    public static uint MiddleByte() => 0x7f00;

    public static uint HighBits()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            value = (value >> 15) ^ APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return value;
    }

    public static uint LowBits()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            value = (value << 15) ^ APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return value;
    }

    public static uint Mix()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        for (int i = 0; i < 64; i++)
            value = ((value << 3) ^ (value >> 5)) + 7;
        return value;
    }

    public static uint Sum()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            var x = APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
            value += x;
        }
        return value;
    }

    public static uint Fold()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            var x = APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
            value = (value ^ x) << 1;
        }
        return value;
    }
}
