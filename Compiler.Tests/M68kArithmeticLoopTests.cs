using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kArithmeticLoopTests(ITestOutputHelper output)
{
    private static M68kCompilationResult Compile(string entry, bool compact) =>
        AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ArithmeticLoopFixture).Assembly.Location,
            EntryPoint = typeof(ArithmeticLoopFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            CodeSizeOptimizations = compact ? new() { SizeFirstCosts = true } : null,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });

    [Theory]
    [InlineData(nameof(ArithmeticLoopFixture.Mix), 24, 4012)]
    [InlineData(nameof(ArithmeticLoopFixture.Sum), 20, 1588)]
    [InlineData(nameof(ArithmeticLoopFixture.Fold), 24, 2484)]
    [InlineData(nameof(ArithmeticLoopFixture.HighBits), 32, 3892)]
    [InlineData(nameof(ArithmeticLoopFixture.LowBits), 30, 3380)]
    [InlineData(nameof(ArithmeticLoopFixture.HighBits), 26, 4916, true)]
    [InlineData(nameof(ArithmeticLoopFixture.LowBits), 26, 4916, true)]
    public void CompiledArithmeticMatchesReference(string entry, int byteBudget, long cycleBudget, bool compact = false)
    {
        var image = Compile(entry, compact);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(M68kCpuTarget.M68000));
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
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int i = 0; i < 5000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            Assert.True(cpu.State.Cycles <= cycleBudget, $"{entry} took {cpu.State.Cycles} cycles");
            output.WriteLine($"{entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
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
    [InlineData(nameof(ArithmeticLoopFixture.Mask), 0x80000000u)]
    [InlineData(nameof(ArithmeticLoopFixture.NegativeMask), 0xfffffeffu)]
    [InlineData(nameof(ArithmeticLoopFixture.HighWord), 0x70000u)]
    [InlineData(nameof(ArithmeticLoopFixture.MiddleByte), 0x7f00u)]
    public void CompactConstantsReconstructAllBits(string entry, uint expected)
    {
        var image = Compile(entry, compact: true);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
        for (int i = 0; i < 10 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[0]);
        Assert.Equal(6, image.Code.Length); // MOVEQ, transform, RTS
    }
}

public static class ArithmeticLoopFixture
{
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
