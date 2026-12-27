using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kArithmeticLoopTests(ITestOutputHelper output)
{
    private static M68kCompilationResult Compile(string entry, bool compact, M68kCpuTarget cpuTarget = M68kCpuTarget.M68000,
        Type? fixture = null) =>
        AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ArithmeticLoopFixture).Assembly.Location,
            EntryPoint = (fixture ?? typeof(ArithmeticLoopFixture)).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            CodeSizeOptimizations = compact ? new() { SizeFirstCosts = true } : null,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });

    [Theory]
    [CpuBudget(22, 4008, 24, 971, 22, 387, 22, 387, nameof(ArithmeticLoopFixture.Mix))]
    [CpuBudget(18, 1584, 20, 525, 18, 132, 18, 132, nameof(ArithmeticLoopFixture.Sum))]
    [CpuBudget(22, 2480, 24, 845, 22, 260, 22, 260, nameof(ArithmeticLoopFixture.Fold))]
    [CpuBudget(28, 3248, 26, 845, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.HighBits))]
    [CpuBudget(28, 3376, 26, 909, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.LowBits))]
    [CpuBudget(26, 3632, 26, 845, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.TopThreeMix))]
    [CpuBudget(28, 3888, 26, 909, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.BottomThreeMix))]
    [CpuBudget(26, 3888, 26, 845, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.SignedByteMix))]
    [CpuBudget(24, 4656, 26, 845, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.HighBits), true)]
    [CpuBudget(24, 4656, 26, 909, 24, 324, 24, 324, nameof(ArithmeticLoopFixture.LowBits), true)]
    public void CompiledArithmeticMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, int cycleBudget,
        string entry, bool compact = false)
    {
        var image = Compile(entry, compact, cpuTarget);
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertStackFree(a);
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
                    nameof(ArithmeticLoopFixture.TopThreeMix) => (expected >> 29) ^ x,
                    nameof(ArithmeticLoopFixture.BottomThreeMix) => (expected << 29) ^ x,
                    nameof(ArithmeticLoopFixture.SignedByteMix) => (uint)((int)expected >> 24) ^ x,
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
    [CpuBudget(16, 1580, 16, 522, 16, 132, 16, 132, nameof(ArithmeticLoopFixture.Indexed))]
    [CpuBudget(16, 1572, 16, 521, 16, 132, 16, 132, nameof(ArithmeticLoopFixture.IndexedConstant))]
    [CpuBudget(16, 1404, 16, 465, 16, 118, 16, 118, nameof(ArithmeticLoopFixture.Nonzero))]
    [CpuBudget(26, 1604, 28, 529, 26, 136, 26, 136, nameof(ArithmeticLoopFixture.Variable))]
    [CpuBudget(12, 56, 12, 13, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.TimesFive))]
    [CpuBudget(12, 56, 12, 13, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.DivideEight))]
    [CpuBudget(20, 80, 14, 48, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.DivideNegative))]
    [CpuBudget(24, 58, 14, 50, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.RemainderEight))]
    [CpuBudget(26, 80, 14, 50, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.QuotientFirst))]
    [CpuBudget(28, 82, 16, 52, 16, 6, 16, 6, nameof(ArithmeticLoopFixture.RemainderFirst))]
    [CpuBudget(12, 58, 12, 13, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.TimesNegative))]
    [CpuBudget(8, 48, 8, 11, 8, 3, 8, 3, nameof(ArithmeticLoopFixture.TimesSixteen))]
    [CpuBudget(10, 54, 10, 12, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.TimesMinusSixteen))]
    [CpuBudget(12, 56, 14, 14, 14, 4, 14, 4, nameof(ArithmeticLoopFixture.TimesMin))]
    [CpuBudget(14, 60, 14, 15, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.DivideMin))]
    [CpuBudget(12, 52, 12, 13, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.TimesThree), true)]
    [CpuBudget(12, 58, 12, 13, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.TimesSeven), true)]
    [CpuBudget(12, 66, 12, 13, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.Times129), true)]
    [CpuBudget(32, 246, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLarge), true)]
    [CpuBudget(14, 100, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesUpper), true)]
    [CpuBudget(32, 162, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLower), true)]
    [CpuBudget(26, 168, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesSignedLower), true)]
    [CpuBudget(18, 102, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLowOne), true)]
    [CpuBudget(26, 168, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesUpperOne), true)]
    [CpuBudget(20, 106, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLowMinusOne), true)]
    [CpuBudget(32, 248, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesWideNegative), true)]
    [CpuBudget(22, 118, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesDense), true)]
    [CpuBudget(36, 194, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesShortHigh), true)]
    [CpuBudget(32, 264, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesHighFirst), true)]
    [CpuBudget(26, 172, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesRepeated), true)]
    [CpuBudget(28, 192, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesOpposite), true)]
    [CpuBudget(28, 160, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesNear), true)]
    [CpuBudget(22, 136, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLowShift), true)]
    [CpuBudget(24, 140, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLowNegative), true)]
    [CpuBudget(24, 156, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLowEdge), true)]
    [CpuBudget(14, 86, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesHighRun), true)]
    [CpuBudget(36, 192, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesHighByte), true)]
    [CpuBudget(28, 172, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesTwiceHigh), true)]
    [CpuBudget(36, 186, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLeftShort), true)]
    [CpuBudget(30, 232, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLeftSparse), true)]
    [CpuBudget(24, 150, 14, 29, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.TimesLeftDense), true)]
    [CpuBudget(46, 606, 14, 48, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.LargeDivisor), true)]
    [CpuBudget(20, 66, 14, 45, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.UnsignedLargeDivisor), true)]
    [CpuBudget(38, 526, 16, 49, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.LargeResidue), true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, nameof(ArithmeticLoopFixture.UnitQuotient), true)]
    [CpuBudget(8, 38, 8, 8, 8, 3, 8, 3, nameof(ArithmeticLoopFixture.UnitResidue), true)]
    [CpuBudget(34, 356, 16, 46, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.RemainderWord), true)]
    [CpuBudget(54, 418, 14, 50, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.SignedWordPair), true)]
    [CpuBudget(40, 374, 16, 46, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.UnsignedWordPair), true)]
    [CpuBudget(26, 86, 18, 48, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.HighPair), true)]
    [CpuBudget(54, 870, 18, 51, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.WideRemainderFirst), true)]
    [CpuBudget(34, 864, 16, 46, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.UnsignedWidePair), true)]
    [CpuBudget(32, 352, 12, 46, 12, 4, 12, 4, nameof(ArithmeticLoopFixture.DivideByThree), true)]
    [CpuBudget(20, 150, 14, 45, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.DivideHigh), true)]
    [CpuBudget(44, 364, 14, 50, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.SignedRemainder), true)]
    [CpuBudget(46, 842, 14, 48, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.NegativeWideQuotient), true)]
    [CpuBudget(44, 222, 18, 51, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.NegativeLargePair), true)]
    [CpuBudget(20, 342, 16, 46, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.NarrowQuotientRemainder), true)]
    [CpuBudget(34, 102, 14, 48, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.OnlyHighBit), true)]
    [CpuBudget(66, 1618, 24, 55, 24, 8, 24, 8, nameof(ArithmeticLoopFixture.VariableUnsignedQuotient), true)]
    [CpuBudget(64, 1562, 26, 56, 26, 9, 26, 9, nameof(ArithmeticLoopFixture.VariableUnsignedRemainder), true)]
    [CpuBudget(72, 1626, 26, 56, 26, 9, 26, 9, nameof(ArithmeticLoopFixture.VariableUnsignedPair), true)]
    [CpuBudget(88, 1540, 24, 58, 24, 8, 24, 8, nameof(ArithmeticLoopFixture.VariableSignedQuotient), true)]
    [CpuBudget(82, 1528, 26, 59, 26, 9, 26, 9, nameof(ArithmeticLoopFixture.VariableSignedRemainder), true)]
    [CpuBudget(104, 1574, 28, 61, 28, 10, 28, 10, nameof(ArithmeticLoopFixture.VariableSignedPair), true)]
    [CpuBudget(8, 56, 8, 11, 8, 3, 8, 3, nameof(ArithmeticLoopFixture.AdjustedFactor), true)]
    [CpuBudget(14, 58, 14, 13, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.ByteWrapped), true)]
    [CpuBudget(14, 58, 14, 13, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.WordWrapped), true)]
    [CpuBudget(16, 60, 16, 13, 16, 6, 16, 6, nameof(ArithmeticLoopFixture.DynamicByteSum), true)]
    [CpuBudget(14, 56, 14, 13, 14, 5, 14, 5, nameof(ArithmeticLoopFixture.DynamicShortSum), true)]
    [CpuBudget(58, 230, 54, 59, 54, 25, 54, 25, nameof(ArithmeticLoopFixture.DynamicNarrow), true)]
    [CpuBudget(14, 66, 12, 14, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.RemainderMin), true)]
    [CpuBudget(20, 84, 16, 49, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.MinQuotientPair), true)]
    [CpuBudget(18, 78, 18, 17, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.MinRemainderPair), true)]
    [CpuBudget(10, 40, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.HighSigned), true)]
    [CpuBudget(18, 64, 14, 48, 14, 3, 14, 3, nameof(ArithmeticLoopFixture.DivideSignedWordBase), true)]
    [CpuBudget(32, 100, 18, 51, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.SignedWordRemainderFirst), true)]
    [CpuBudget(32, 102, 16, 49, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.NegativeWordBasePair), true)]
    [CpuBudget(32, 100, 18, 51, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.NegativeWordRemainderFirst), true)]
    [CpuBudget(16, 56, 16, 46, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.UnsignedWordBasePair), true)]
    [CpuBudget(18, 60, 18, 48, 18, 5, 18, 5, nameof(ArithmeticLoopFixture.UnsignedWordRemainderFirst), true)]
    [CpuBudget(26, 208, 18, 49, 20, 6, 20, 6, nameof(ArithmeticLoopFixture.BoundedUnsignedPair), true)]
    [CpuBudget(24, 204, 20, 51, 22, 7, 22, 7, nameof(ArithmeticLoopFixture.BoundedUnsignedRemainderFirst), true)]
    [CpuBudget(30, 96, 16, 49, 16, 4, 16, 4, nameof(ArithmeticLoopFixture.SignedWordBasePair), true)]
    [CpuBudget(12, 62, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.HighSignedByte), true)]
    [CpuBudget(12, 58, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.TopThree), true)]
    [CpuBudget(14, 62, 10, 12, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.BottomThree), true)]
    [CpuBudget(12, 54, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.TopTwelve), true)]
    [CpuBudget(12, 54, 10, 12, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.BottomTwelve), true)]
    [CpuBudget(14, 72, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.SignFive), true)]
    [CpuBudget(12, 54, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.SignTwelve), true)]
    [CpuBudget(10, 62, 10, 11, 10, 4, 10, 4, nameof(ArithmeticLoopFixture.ShiftNine), true)]
    public void ReducedArithmeticMatchesReference(M68kCpuTarget cpuTarget, M68kCpuModel model, int byteBudget, long cycleBudget,
        string entry, bool allInputs = false)
    {
        var image = Compile(entry, false, cpuTarget);
        M68kBudgetChecks.AssertAllocation(image);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertStackFree(a);
        output.WriteLine(a.RenderAssembly(cpuTarget));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x2000, 0x3000);
        foreach (uint seed in new uint[] { 64, 0, 1, 7, 8, 9, 0x7fffffff, 0x80000000, 0x80000001,
            0xfffffff7, 0xfffffff8, 0xfffffff9, uint.MaxValue, 0x58fed305, 0xa357fc89,
            65535, 65536, 65537, 196607, 196608, 196609, 458751, 458752, 458753, 0xfff90000,
            0xfffeffff, 0xffff0000, 0xffff0001, 0xf1234566, 0xf1234567, 0xf1234568 })
        {
            bus.WriteLong(0x2004, seed);
            // Exercise both quotient widths, both signs and the divide
            // boundary without invoking the exceptional INT_MIN / -1.
            uint divisor = seed switch
            {
                0 or 64 => 1,
                7 or 0xfffffff7 => 3,
                8 or 0xfffffff8 => 0xfffffffd,
                9 or 0xfffffff9 => 0xffffffff,
                0x7fffffff or 0x80000000 => 0x80000000,
                0x80000001 or 0x58fed305 => 0x80000001,
                196607 or 196608 or 196609 => 3,
                0xfff90000 or 458751 or 458752 or 458753 => 7,
                0xffff0000 or 0xffff0001 or 0xfffeffff => 65535,
                0xf1234567 => 0x10000,
                0xf1234568 => 0x40000001,
                _ => 65537
            };
            bus.WriteLong(0x2008, divisor);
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
                nameof(ArithmeticLoopFixture.RemainderWord) => seed % 65535,
                nameof(ArithmeticLoopFixture.SignedWordPair) => (uint)(signed / -7 - signed % -7),
                nameof(ArithmeticLoopFixture.UnsignedWordPair) => seed / 65535 - seed % 65535,
                nameof(ArithmeticLoopFixture.HighPair) => seed % 0x80000001u - seed / 0x80000001u,
                nameof(ArithmeticLoopFixture.WideRemainderFirst) => (uint)(signed % -65537 - signed / -65537),
                nameof(ArithmeticLoopFixture.UnsignedWidePair) => seed / 65537 - seed % 65537,
                nameof(ArithmeticLoopFixture.DivideByThree) => seed / 3,
                nameof(ArithmeticLoopFixture.DivideHigh) => seed / 0x40000001u,
                nameof(ArithmeticLoopFixture.SignedRemainder) => (uint)(signed % 99),
                nameof(ArithmeticLoopFixture.NegativeWideQuotient) => (uint)(signed / -65537),
                nameof(ArithmeticLoopFixture.NegativeLargePair) => (uint)(signed % -536870913 - signed / -536870913),
                nameof(ArithmeticLoopFixture.NarrowQuotientRemainder) => seed % 0x10000001u,
                nameof(ArithmeticLoopFixture.OnlyHighBit) => (uint)(signed / -1073741825),
                nameof(ArithmeticLoopFixture.VariableUnsignedQuotient) => seed / divisor,
                nameof(ArithmeticLoopFixture.VariableUnsignedRemainder) => seed % divisor,
                nameof(ArithmeticLoopFixture.VariableUnsignedPair) => seed / divisor - seed % divisor,
                nameof(ArithmeticLoopFixture.VariableSignedQuotient) => (uint)(signed / (int)divisor),
                nameof(ArithmeticLoopFixture.VariableSignedRemainder) => (uint)(signed % (int)divisor),
                nameof(ArithmeticLoopFixture.VariableSignedPair) => (uint)(signed % (int)divisor - signed / (int)divisor),
                nameof(ArithmeticLoopFixture.AdjustedFactor) => seed * 129 + seed * 127,
                nameof(ArithmeticLoopFixture.ByteWrapped) => (seed + divisor) & 255,
                nameof(ArithmeticLoopFixture.WordWrapped) => (seed - divisor) & 65535,
                nameof(ArithmeticLoopFixture.DynamicByteSum) => (byte)(seed + divisor),
                nameof(ArithmeticLoopFixture.DynamicShortSum) => (uint)(short)(seed + divisor),
                nameof(ArithmeticLoopFixture.DynamicNarrow) => (uint)((sbyte)((sbyte)seed + (sbyte)divisor) + (ushort)(seed - divisor) +
                    (byte)(seed * divisor) + ((short)seed >> 1) + (sbyte)-(sbyte)seed),
                nameof(ArithmeticLoopFixture.RemainderMin) => (uint)(signed % int.MinValue),
                nameof(ArithmeticLoopFixture.MinQuotientPair) => (uint)(signed / int.MinValue - signed % int.MinValue),
                nameof(ArithmeticLoopFixture.MinRemainderPair) => (uint)(signed % int.MinValue - signed / int.MinValue),
                nameof(ArithmeticLoopFixture.HighSigned) => (uint)(signed >> 16),
                nameof(ArithmeticLoopFixture.DivideSignedWordBase) => (uint)(signed / 65536),
                nameof(ArithmeticLoopFixture.SignedWordRemainderFirst) => (uint)(signed % 65536 - signed / 65536),
                nameof(ArithmeticLoopFixture.NegativeWordBasePair) => (uint)(signed / -65536 - signed % -65536),
                nameof(ArithmeticLoopFixture.NegativeWordRemainderFirst) => (uint)(signed % -65536 - signed / -65536),
                nameof(ArithmeticLoopFixture.UnsignedWordBasePair) => seed / 65536 - seed % 65536,
                nameof(ArithmeticLoopFixture.UnsignedWordRemainderFirst) => seed % 65536 - seed / 65536,
                nameof(ArithmeticLoopFixture.BoundedUnsignedPair) => (uint)(ushort)seed / 13 - (uint)(ushort)seed % 13,
                nameof(ArithmeticLoopFixture.BoundedUnsignedRemainderFirst) => (uint)(ushort)seed % 13 - (uint)(ushort)seed / 13,
                nameof(ArithmeticLoopFixture.SignedWordBasePair) => (uint)(signed / 65536 - signed % 65536),
                nameof(ArithmeticLoopFixture.HighSignedByte) => (uint)(signed >> 24),
                nameof(ArithmeticLoopFixture.TopThree) => seed >> 29,
                nameof(ArithmeticLoopFixture.BottomThree) => seed << 29,
                nameof(ArithmeticLoopFixture.TopTwelve) => seed >> 20,
                nameof(ArithmeticLoopFixture.BottomTwelve) => seed << 20,
                nameof(ArithmeticLoopFixture.SignFive) => (uint)(signed >> 27),
                nameof(ArithmeticLoopFixture.SignTwelve) => (uint)(signed >> 20),
                nameof(ArithmeticLoopFixture.TimesThree) => seed * 3,
                nameof(ArithmeticLoopFixture.TimesSeven) => seed * 7,
                nameof(ArithmeticLoopFixture.Times129) => seed * 129,
                nameof(ArithmeticLoopFixture.TimesLarge) => seed * 0x12345678u,
                nameof(ArithmeticLoopFixture.TimesUpper) => seed * 0x35670000u,
                nameof(ArithmeticLoopFixture.TimesLower) => seed * 0x573bu,
                nameof(ArithmeticLoopFixture.TimesSignedLower) => seed * 0xffffa8c5u,
                nameof(ArithmeticLoopFixture.TimesLowOne) => seed * 0x54320001u,
                nameof(ArithmeticLoopFixture.TimesUpperOne) => seed * 0x0001a8c5u,
                nameof(ArithmeticLoopFixture.TimesLowMinusOne) => seed * 0x57afffffu,
                nameof(ArithmeticLoopFixture.TimesWideNegative) => seed * 0xcc29f865u,
                nameof(ArithmeticLoopFixture.TimesDense) => seed * 0x5367fffeu,
                nameof(ArithmeticLoopFixture.TimesShortHigh) => seed * 0x007fa8c5u,
                nameof(ArithmeticLoopFixture.TimesHighFirst) => seed * 0xea17819bu,
                nameof(ArithmeticLoopFixture.TimesRepeated) => seed * 0x55555555u,
                nameof(ArithmeticLoopFixture.TimesOpposite) => seed * 0xaaaa5555u,
                nameof(ArithmeticLoopFixture.TimesNear) => seed * 0xeeee1111u,
                nameof(ArithmeticLoopFixture.TimesLowShift) => seed * 0xabcd0101u,
                nameof(ArithmeticLoopFixture.TimesLowNegative) => seed * 0x5531ff81u,
                nameof(ArithmeticLoopFixture.TimesLowEdge) => seed * 0x56318000u,
                nameof(ArithmeticLoopFixture.TimesHighRun) => seed * 0x3fff0000u,
                nameof(ArithmeticLoopFixture.TimesHighByte) => seed * 0x0080a8c5u,
                nameof(ArithmeticLoopFixture.TimesTwiceHigh) => seed * 0x0002a8c5u,
                nameof(ArithmeticLoopFixture.TimesLeftShort) => seed * 0x0010a8c5u,
                nameof(ArithmeticLoopFixture.TimesLeftSparse) => seed * 0x8001a8c5u,
                nameof(ArithmeticLoopFixture.TimesLeftDense) => seed * 0x12341fffu,
                nameof(ArithmeticLoopFixture.LargeDivisor) => (uint)(signed / 1234567),
                nameof(ArithmeticLoopFixture.UnsignedLargeDivisor) => seed / 0xF1234567u,
                nameof(ArithmeticLoopFixture.LargeResidue) => (uint)(signed % -1234567),
                nameof(ArithmeticLoopFixture.UnitQuotient) => seed,
                nameof(ArithmeticLoopFixture.UnitResidue) => 0 - seed,
                nameof(ArithmeticLoopFixture.ShiftNine) => seed >> 9,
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
            if (seed == 64 || allInputs)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.True(image.Code.Length <= byteBudget, $"{entry} uses {image.Code.Length} bytes");
                Assert.True(cpu.State.Cycles <= cycleBudget, $"{entry} took {cpu.State.Cycles} cycles");
            }
        }
    }

    [Theory]
    [CpuBudget(30, 256, 10, 26, 10, 2, 10, 2, nameof(ArithmeticLoopFixture.WideRight), 0x0012D687u, 1)]
    [CpuBudget(22, 156, 10, 26, 10, 2, 10, 2, nameof(ArithmeticLoopFixture.RepeatedProduct), 0x55555555u, 0)]
    [CpuBudget(18, 120, 10, 26, 10, 2, 10, 2, nameof(ArithmeticLoopFixture.SplitProduct), 0xABCD0101u, 0)]
    [CpuBudget(38, 300, 10, 26, 10, 2, 10, 2, nameof(ArithmeticLoopFixture.WideLeft), 0xEA17819Bu, 2)]
    [CpuBudget(14, 86, 10, 26, 10, 2, 10, 2, nameof(ArithmeticLoopFixture.SingleProduct), 0x54320001u, 0)]
    public void ConstantProductPreservesCallerRegisters(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string name, uint factor, int saved)
    {
        var image = Compile(nameof(ArithmeticLoopFixture.CallProducts), false, target);
        var method = Assert.Single(image.Symbols, s => s.Name.EndsWith("::" + name, StringComparison.Ordinal));
        var stats = Assert.Single(image.AllocationStatistics, s => s.Method.Contains("::" + name, StringComparison.Ordinal));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        long peak = 0;
        uint deepest = 0x80000;
        foreach (var value in new uint[] { 0, 1, 0xFFFF, 0x12345678, 0x80000000, uint.MaxValue })
        {
            bus.WriteLong(0x80000, 0x1000);
            cpu.Reset(0x10000 + method.Address, 0x80000);
            cpu.State.D[0] = value;
            for (int i = 2; i < 8; i++) cpu.State.D[i] = 0xA1234560u + (uint)i;
            for (int i = 0; i < 64 && cpu.State.ProgramCounter != 0x1000; i++)
            {
                cpu.ExecuteInstruction();
                deepest = Math.Min(deepest, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal(unchecked(value * factor), cpu.State.D[0]);
            for (int i = 2; i < 8; i++) Assert.Equal(0xA1234560u + (uint)i, cpu.State.D[i]);
            peak = Math.Max(peak, cpu.State.Cycles);
        }
        int maxSaves = target == M68kCpuTarget.M68000 ? saved : 0;
        output.WriteLine($"{target} {name} {method.Size} bytes, {peak} cycles, {0x80000 - deepest} stack bytes");
        Assert.Equal(0, stats.SpillFrameBytes);
        Assert.InRange(stats.CalleeSavedRegisters, 0, maxSaves);
        Assert.InRange(0x80000 - deepest, 0u, (uint)(4 * maxSaves));
        Assert.InRange(method.Size, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, nameof(CompilerFixtures.NarrowByteArithmeticEntry), 4u)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, nameof(CompilerFixtures.NarrowShortArithmeticEntry), 0xFFFF9C40u)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, nameof(CompilerFixtures.NarrowArithmeticOperationsEntry), 64215u)]
    public void ConstantNarrowCalculationsPreserveWrapping(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry, uint expected)
    {
        var image = Compile(entry, false, target, typeof(CompilerFixtures));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
        for (int i = 0; i < 32 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(expected, cpu.State.D[0]);
        Assert.Equal(0x80004u, cpu.State.A[7]);
        output.WriteLine($"{target} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
        // Allocation counts include candidate registers before the final
        // rewrites. The emitted leaf must only load the result and return.
        Assert.Equal(expected == 4 ? "70044E75" : $"203C{expected:X8}4E75", Convert.ToHexString(image.Code));
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange((long)cpu.State.Cycles, 1, cycles);
    }

    [Fact]
    public void LowProductSelectionMatchesEvery68000Immediate()
    {
        var bus = new TestBus(0x81000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        var unsigned = new int[65536];
        var signed = new int[65536];
        for (uint factor = 0; factor <= ushort.MaxValue; factor++)
        {
            bus.WriteLong(0x10000, 0xC0FC0000u | factor); // MULU.W #factor,D0
            bus.WriteLong(0x10004, 0xC3FC0000u | factor); // MULS.W #factor,D1
            cpu.Reset(0x10000, 0x80000);
            cpu.State.D[0] = cpu.State.D[1] = unchecked(factor * 0x9E3779B9u);
            long start = cpu.State.Cycles;
            cpu.ExecuteInstruction();
            unsigned[factor] = checked((int)(cpu.State.Cycles - start));
            cpu.ExecuteInstruction();
            signed[factor] = checked((int)(cpu.State.Cycles - start - unsigned[factor]));
            Assert.Equal((ushort)cpu.State.D[0], (ushort)cpu.State.D[1]);
        }
        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            int best = Math.Min(unsigned[i], signed[i]);
            var direct = M68kTargetCostModel.PlanM68000LowProduct((ushort)i, false);
            Assert.Equal(unsigned[i], M68kTargetCostModel.M68000UnsignedWordMultiply((ushort)i));
            Assert.Equal(best, direct.Cycles);
            Assert.Equal(best, direct.Signed ? signed[i] : unsigned[i]);
            Assert.Equal(i, (int)direct.Factor);
            Assert.False(direct.Subtract);

            int opposite = (-i) & 65535;
            var plan = M68kTargetCostModel.PlanM68000LowProduct((ushort)i, true);
            Assert.Equal(plan.Subtract ? opposite : i, (int)plan.Factor);
            Assert.Equal(Math.Min(best, Math.Min(unsigned[opposite], signed[opposite])), plan.Cycles);
            Assert.Equal(plan.Signed ? signed[plan.Factor] : unsigned[plan.Factor], plan.Cycles);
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
        M68kBudgetChecks.AssertAllocation(image);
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
    public static uint CallProducts()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return WideRight(x) + WideLeft(x) + SingleProduct(x) + RepeatedProduct(x) + SplitProduct(x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint WideRight(uint x) => x * 0x0012D687u;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint WideLeft(uint x) => 0xEA17819Bu * x;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint SingleProduct(uint x) => x * 0x54320001u;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint RepeatedProduct(uint x) => x * 0x55555555u;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint SplitProduct(uint x) => 0xABCD0101u * x;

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

    public static uint TimesThree() => APTR.ReadUInt32((APTR)0x2004, 0) * 3;
    public static uint TimesSeven() => APTR.ReadUInt32((APTR)0x2004, 0) * 7;
    public static uint Times129() => APTR.ReadUInt32((APTR)0x2004, 0) * 129;
    public static uint TimesLarge() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x12345678u;
    public static uint TimesUpper() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x35670000u;
    public static uint TimesLower() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x573bu;
    public static uint TimesSignedLower() => APTR.ReadUInt32((APTR)0x2004, 0) * 0xffffa8c5u;
    public static uint TimesLowOne() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x54320001u;
    public static uint TimesUpperOne() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x0001a8c5u;
    public static uint TimesLowMinusOne() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x57afffffu;
    public static uint TimesWideNegative() => APTR.ReadUInt32((APTR)0x2004, 0) * 0xcc29f865u;
    public static uint TimesDense() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x5367fffeu;
    public static uint TimesShortHigh() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x007fa8c5u;
    public static uint TimesHighFirst() => 0xea17819bu * APTR.ReadUInt32((APTR)0x2004, 0);
    public static uint TimesRepeated() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x55555555u;
    public static uint TimesOpposite() => 0xaaaa5555u * APTR.ReadUInt32((APTR)0x2004, 0);
    public static uint TimesNear() => APTR.ReadUInt32((APTR)0x2004, 0) * 0xeeee1111u;
    public static uint ShiftNine() => APTR.ReadUInt32((APTR)0x2004, 0) >> 9;
    public static uint TimesLowShift() => APTR.ReadUInt32((APTR)0x2004, 0) * 0xabcd0101u;
    public static uint TimesLowNegative() => 0x5531ff81u * APTR.ReadUInt32((APTR)0x2004, 0);
    public static uint TimesLowEdge() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x56318000u;
    public static uint TimesHighRun() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x3fff0000u;
    public static uint TimesHighByte() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x0080a8c5u;
    public static uint TimesTwiceHigh() => APTR.ReadUInt32((APTR)0x2004, 0) * 0x0002a8c5u;
    public static uint TimesLeftShort() => 0x0010a8c5u * APTR.ReadUInt32((APTR)0x2004, 0);
    public static uint TimesLeftSparse() => 0x8001a8c5u * APTR.ReadUInt32((APTR)0x2004, 0);
    public static uint TimesLeftDense() => 0x12341fffu * APTR.ReadUInt32((APTR)0x2004, 0);
    public static int LargeDivisor() => (int)APTR.ReadUInt32((APTR)0x2004, 0) / 1234567;
    public static uint UnsignedLargeDivisor() => APTR.ReadUInt32((APTR)0x2004, 0) / 0xF1234567u;
    public static int LargeResidue() => (int)APTR.ReadUInt32((APTR)0x2004, 0) % -1234567;
    public static int UnitQuotient()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        int one = 1;
        return x / one - x % one;
    }
    public static uint UnitResidue()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint one = 1;
        return x % one - x / one;
    }

    public static uint RemainderWord()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 65535;
    }

    public static int SignedWordPair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / -7 - x % -7;
    }

    public static uint UnsignedWordPair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 65535 - x % 65535;
    }

    public static uint HighPair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 0x80000001u - x / 0x80000001u;
    }

    public static int WideRemainderFirst()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % -65537 - x / -65537;
    }

    public static uint UnsignedWidePair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 65537 - x % 65537;
    }

    public static uint DivideByThree()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 3;
    }

    public static uint DivideHigh()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 0x40000001u;
    }

    public static int SignedRemainder()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 99;
    }

    public static int NegativeWideQuotient()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / -65537;
    }

    public static int NegativeLargePair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % -536870913 - x / -536870913;
    }

    public static uint NarrowQuotientRemainder()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 0x10000001u;
    }

    public static int OnlyHighBit()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / -1073741825;
    }

    public static uint VariableUnsignedQuotient()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        return x / y;
    }

    public static uint VariableUnsignedRemainder()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        return x % y;
    }

    public static uint VariableUnsignedPair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        return x / y - x % y;
    }

    public static int VariableSignedQuotient()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        int y = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return x / y;
    }

    public static int VariableSignedRemainder()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        int y = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return x % y;
    }

    public static int VariableSignedPair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        int y = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        return x % y - x / y;
    }

    public static uint AdjustedFactor()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x * 129 + x * 127;
    }

    public static uint ByteWrapped()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        return (x + y) & 255;
    }

    public static uint DynamicByteSum()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        byte left = (byte)x, right = (byte)y;
        return (byte)(left + right);
    }

    public static int DynamicShortSum()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        short left = (short)x, right = (short)y;
        return (short)(left + right);
    }

    public static int DynamicNarrow()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        sbyte signedLeft = (sbyte)x, signedRight = (sbyte)y;
        var signedSum = (sbyte)(signedLeft + signedRight);
        ushort left = (ushort)x, right = (ushort)y;
        var difference = (ushort)(left - right);
        byte a = (byte)x, b = (byte)y;
        var product = (byte)(a * b);
        var shifted = (short)((short)x >> 1);
        var negated = (sbyte)-signedLeft;
        return signedSum + difference + product + shifted + negated;
    }

    public static uint WordWrapped()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        uint y = APTR.ReadUInt32((APTR)0x2008, 0);
        return (x - y) & 65535;
    }

    public static int RemainderMin()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % int.MinValue;
    }

    public static int MinQuotientPair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / int.MinValue - x % int.MinValue;
    }

    public static int MinRemainderPair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % int.MinValue - x / int.MinValue;
    }

    public static int HighSigned()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x >> 16;
    }

    public static int DivideSignedWordBase()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 65536;
    }

    public static int SignedWordBasePair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 65536 - x % 65536;
    }

    public static int SignedWordRemainderFirst()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 65536 - x / 65536;
    }

    public static int NegativeWordBasePair()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / -65536 - x % -65536;
    }

    public static int NegativeWordRemainderFirst()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % -65536 - x / -65536;
    }

    public static uint UnsignedWordBasePair()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 65536 - x % 65536;
    }

    public static uint UnsignedWordRemainderFirst()
    {
        uint x = APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 65536 - x / 65536;
    }

    public static uint BoundedUnsignedPair()
    {
        uint x = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        return x / 13 - x % 13;
    }

    public static uint BoundedUnsignedRemainderFirst()
    {
        uint x = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        return x % 13 - x / 13;
    }

    public static int HighSignedByte()
    {
        int x = (int)APTR.ReadUInt32((APTR)0x2004, 0);
        return x >> 24;
    }

    public static uint Mask() => 0x80000000;
    public static uint NegativeMask() => 0xfffffeff;
    public static uint HighWord() => 0x70000;
    public static uint MiddleByte() => 0x7f00;

    public static uint TopThree() => APTR.ReadUInt32((APTR)0x2004, 0) >> 29;
    public static uint BottomThree() => APTR.ReadUInt32((APTR)0x2004, 0) << 29;
    public static uint TopTwelve() => APTR.ReadUInt32((APTR)0x2004, 0) >> 20;
    public static uint BottomTwelve() => APTR.ReadUInt32((APTR)0x2004, 0) << 20;
    public static uint SignFive() => (uint)((int)APTR.ReadUInt32((APTR)0x2004, 0) >> 27);
    public static uint SignTwelve() => (uint)((int)APTR.ReadUInt32((APTR)0x2004, 0) >> 20);

    public static uint TopThreeMix()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            value = (value >> 29) ^ APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return value;
    }

    public static uint BottomThreeMix()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            value = (value << 29) ^ APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return value;
    }

    public static uint SignedByteMix()
    {
        var value = APTR.ReadUInt32((APTR)0x2000, 0);
        var p = (APTR)0x3000;
        for (int i = 0; i < 64; i++)
        {
            value = (uint)((int)value >> 24) ^ APTR.ReadUInt32(p, 0);
            p = APTR.FromPointer(p.Raw + 4);
        }
        return value;
    }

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
