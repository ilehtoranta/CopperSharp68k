/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Runtime;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kCheckedProductTests(ITestOutputHelper output)
{
    private readonly record struct Cost(int Bytes, int Cycles, int Overflow, int Early = 0);

    // Independent limits for a successful product, the first overflowing
    // input and an input that failed on the first shift of the old loop.
    public static IEnumerable<object[]> ProductCases()
    {
        (string Name, uint Factor, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(CheckedProductFixture.Twice), 2u, new(18, 48, 62), new(18, 10, 14), new(18, 4, 5), new(18, 4, 5)),
            (nameof(CheckedProductFixture.Four), 4u, new(22, 64, 78, 62), new(22, 13, 17, 14), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.Seven), 7u, new(28, 80, 68), new(28, 18, 16), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.Twelve), 12u, new(30, 86, 68), new(30, 22, 16), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.Hundred), 100u, new(34, 108, 68), new(28, 35, 16), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.Byte), 256u, new(20, 68, 82), new(20, 14, 18), new(20, 5, 6), new(20, 5, 6)),
            (nameof(CheckedProductFixture.ConstantFirstSixBits), 64u, new(26, 82, 76), new(24, 16, 16), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.TripleLeft), 3u, new(30, 82, 80), new(30, 20, 19), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.MaskLeft), 0xFFFF1234u, new(28, 72, 72), new(28, 16, 17), new(26, 5, 6), new(26, 5, 6)),
            (nameof(CheckedProductFixture.NineBits), 512u, new(26, 80, 68), new(26, 18, 16), new(26, 6, 5), new(26, 6, 5)),
            (nameof(CheckedProductFixture.Halfword), 65536u, new(20, 48, 62), new(20, 12, 16), new(20, 5, 6), new(20, 5, 6)),
            (nameof(CheckedProductFixture.SeventeenBits), 0x20000u, new(26, 68, 68), new(26, 18, 16), new(26, 6, 5), new(26, 6, 5)),
            (nameof(CheckedProductFixture.TwentyTwoBits), 0x400000u, new(26, 78, 68), new(26, 18, 16), new(26, 6, 5), new(26, 6, 5)),
            (nameof(CheckedProductFixture.ConstantFirst), 0x40000000u, new(24, 70, 72), new(22, 15, 15), new(26, 5, 6), new(26, 5, 6)),
            (nameof(CheckedProductFixture.TopBit), 0x80000000u, new(22, 60, 64), new(22, 15, 15), new(24, 5, 5), new(24, 5, 5)),
            (nameof(CheckedProductFixture.AllOnes), 0xFFFFFFFFu, new(22, 56, 64), new(22, 12, 15), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.WordFactor), 65501u, new(38, 214, 68), new(30, 36, 16), new(26, 5, 6), new(26, 5, 6)),
            (nameof(CheckedProductFixture.LongFactor), 0x12345678u, new(34, 176, 64), new(30, 36, 15), new(26, 5, 6), new(26, 5, 6)),
            (nameof(CheckedProductFixture.ScaleInHelper), 4u, new(366, 108, 612, 598), new(366, 25, 141, 139), new(366, 8, 57), new(366, 8, 57)),
            (nameof(CheckedProductFixture.Variable), 4291u, new(42, 728, 724, 136), new(42, 180, 179, 31), new(24, 5, 6), new(24, 5, 6)),
            (nameof(CheckedProductFixture.VariableInHelper), 4291u, new(412, 794, 1438, 840), new(412, 196, 341, 190), new(368, 9, 58), new(368, 9, 58)),
        ];
        foreach (var (name, factor, m00, m20, m40, m60) in cases)
        {
            yield return Row(name, factor, M68kCpuTarget.M68000, m00);
            yield return Row(name, factor, M68kCpuTarget.M68020, m20);
            yield return Row(name, factor, M68kCpuTarget.M68040, m40);
            yield return Row(name, factor, M68kCpuTarget.M68060, m60);
        }
        static object[] Row(string name, uint factor, M68kCpuTarget cpu, Cost cost) =>
            [name, factor, cpu, cost.Bytes, cost.Cycles, cost.Overflow, cost.Early == 0 ? cost.Overflow : cost.Early];
    }

    public static IEnumerable<object[]> SignedScales()
    {
        (string Name, int Factor, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(CheckedProductFixture.Negate), -1, new(18, 46, 60), new(18, 10, 14), new(18, 4, 5), new(18, 4, 5)),
            (nameof(CheckedProductFixture.Triple), 3, new(24, 68, 82), new(22, 32, 36), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.NegativeTriple), -3, new(26, 74, 88), new(22, 32, 36), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.Five), 5, new(24, 72, 86), new(22, 32, 36), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.SignedSeven), 7, new(36, 100, 88), new(22, 32, 36), new(22, 5, 6), new(22, 5, 6)),
            (nameof(CheckedProductFixture.SignedSixBits), 64, new(18, 60, 74), new(18, 13, 17), new(18, 4, 5), new(18, 4, 5)),
            (nameof(CheckedProductFixture.NegativeByte), -256, new(20, 70, 84), new(20, 14, 18), new(20, 5, 6), new(20, 5, 6)),
            (nameof(CheckedProductFixture.SignedHalfword), 65536, new(20, 84, 98), new(20, 14, 18), new(20, 5, 6), new(20, 5, 6)),
            (nameof(CheckedProductFixture.NegativeFirst), -32768, new(22, 88, 102), new(22, 15, 19), new(24, 4, 5), new(24, 4, 5)),
            (nameof(CheckedProductFixture.MixedWord), 30001, new(50, 222, 88), new(24, 31, 35), new(24, 4, 5), new(24, 4, 5)),
            (nameof(CheckedProductFixture.NegativeWord), -30001, new(52, 228, 88), new(24, 31, 35), new(24, 4, 5), new(24, 4, 5)),
            (nameof(CheckedProductFixture.MixedLong), 1234567, new(46, 204, 88), new(24, 31, 35), new(24, 4, 5), new(24, 4, 5)),
            (nameof(CheckedProductFixture.SignedLargest), int.MaxValue, new(32, 94, 74), new(24, 31, 35), new(24, 4, 5), new(24, 4, 5)),
            (nameof(CheckedProductFixture.SignedSignBit), int.MinValue, new(22, 120, 134), new(22, 15, 19), new(24, 4, 5), new(24, 4, 5)),
        ];
        foreach (var row in cases)
        {
            yield return Row(row.Name, row.Factor, M68kCpuTarget.M68000, row.M00);
            yield return Row(row.Name, row.Factor, M68kCpuTarget.M68020, row.M20);
            yield return Row(row.Name, row.Factor, M68kCpuTarget.M68040, row.M40);
            yield return Row(row.Name, row.Factor, M68kCpuTarget.M68060, row.M60);
        }
        static object[] Row(string name, int factor, M68kCpuTarget cpu, Cost cost) =>
            [name, factor, cpu, cost.Bytes, cost.Cycles, cost.Overflow];
    }

    [Theory]
    [MemberData(nameof(SignedScales))]
    public void SignedScale(string name, int factor, M68kCpuTarget target, int bytes, int cycles, int overflow)
    {
        var image = Compile(name, target, M68kPeepholeOptimizationMode.Bounded);
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = Load(image);
        using var cpu = M68kCoreFactory.Default.Create(Enum.Parse<M68kCpuModel>(target.ToString()), bus);
        long a = (long)int.MinValue / factor, b = (long)int.MaxValue / factor;
        long min = Math.Max(int.MinValue, Math.Min(a, b)), max = Math.Min(int.MaxValue, Math.Max(a, b));
        long normal = 0, failed = 0;
        foreach (long value in new[] { 0, 1, -1, min, min - 1, min + 1, max, max + 1, max - 1,
            int.MinValue, int.MaxValue, short.MinValue, short.MaxValue, ushort.MaxValue })
        {
            int x = unchecked((int)value);
            long cost = Execute(cpu, bus, image.EntryPoint, unchecked((uint)x), unchecked((uint)factor), signed: true);
            if ((long)x * factor is > int.MaxValue or < int.MinValue) failed = Math.Max(failed, cost);
            else normal = Math.Max(normal, cost);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {normal} {failed}");
        Assert.InRange(normal, 1, cycles);
        Assert.InRange(failed, 1, overflow);
    }

    [Theory]
    [MemberData(nameof(ProductCases))]
    public void UnsignedProduct(string name, uint factor, M68kCpuTarget target, int bytes, int cycles, int first, int early)
    {
        var model = Enum.Parse<M68kCpuModel>(target.ToString());
        var image = Compile(name, target, M68kPeepholeOptimizationMode.Bounded);
        bool softwareLoop = target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
        M68kBudgetChecks.AssertAllocation(image,
            softwareLoop && name == nameof(CheckedProductFixture.VariableInHelper) ? 4 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = Load(image);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        uint limit = uint.MaxValue / factor;
        long hot = 0;
        foreach (var x in new uint[] { 0, 1, limit - 1, limit })
            hot = Math.Max(hot, Run(x));
        long boundary = Run(limit + 1);
        long high = Run(uint.MaxValue);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {hot} {boundary} {high}");
        Assert.InRange(hot, 1, cycles);
        Assert.InRange(boundary, 1, first);
        Assert.InRange(high, 1, early);

        long Run(uint x)
        {
            var cost = Execute(cpu, bus, image.EntryPoint, x, factor);
            if (name == nameof(CheckedProductFixture.ScaleInHelper)) Assert.Equal(0xD0000002u, cpu.State.D[2]);
            return cost;
        }
    }

    [Theory]
    [MemberData(nameof(CheckedInt32MultiplicationTests.Targets), MemberType = typeof(CheckedInt32MultiplicationTests))]
    public void VariableProductsAndUnwindMatchClr(M68kCpuTarget target, M68kPeepholeOptimizationMode mode)
    {
        var model = Enum.Parse<M68kCpuModel>(target.ToString());
        var name = nameof(CheckedProductFixture.VariableInHelper);
        var image = Compile(name, target, mode);
        var bus = Load(image);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        foreach (uint y in new uint[] { 0, 1, 2, 3, 5, 255, 0xFFFF, 0x10000, 0x10001, 0x80000000, uint.MaxValue })
        {
            uint limit = y == 0 ? uint.MaxValue : uint.MaxValue / y;
            foreach (uint x in new uint[] { 0, 1, limit - 1, limit, unchecked(limit + 1), 0x80000000, uint.MaxValue })
            {
                Execute(cpu, bus, image.EntryPoint, x, y);
                // The caller can hold its first operand in D2. Both the
                // normal return and exception dispatcher must preserve it.
                Assert.True(cpu.State.D[2] == x || cpu.State.D[2] == 0xD0000002u);
            }
        }
    }

    private static M68kCompilationResult Compile(string name, M68kCpuTarget target, M68kPeepholeOptimizationMode mode) =>
        M68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(CheckedProductFixture).Assembly.Location,
            EntryPoint = typeof(CheckedProductFixture).FullName + "::" + name, IncludedExportNames = [],
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk, PeepholeOptimization = mode,
            RuntimeProfile = M68kRuntimeProfile.Application, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Full
        });

    private const uint Address = 0x10000, Stack = 0x200000, Done = 0x1000;

    private static TestBus Load(M68kCompilationResult image)
    {
        var bus = new TestBus(0x210000);
        image.Code.CopyTo(bus.Memory.AsSpan((int)Address));
        foreach (var relocation in image.Relocations)
        {
            uint at = Address + (uint)relocation.Offset;
            bus.WriteLong(at, bus.ReadLong(at) + Address);
        }
        return bus;
    }

    private static long Execute(IM68kCore cpu, TestBus bus, uint entry, uint x, uint y, bool signed = false)
    {
        bus.WriteLong(0x4000, x);
        bus.WriteLong(0x4004, y);
        bus.WriteLong(Stack, Done);
        cpu.Reset(Address + entry, Stack);
        for (int i = 2; i < 8; i++) cpu.State.D[i] = 0xD0000000u + (uint)i;
        for (int i = 2; i < 7; i++) cpu.State.A[i] = 0xA00000u + (uint)i;
        for (int i = 0; i < 10000 && cpu.State.ProgramCounter != Done; i++) cpu.ExecuteInstruction();
        Assert.Equal(Done, cpu.State.ProgramCounter);
        Assert.Equal(Stack + 4, cpu.State.A[7]);
        uint expected;
        try
        {
            int left = unchecked((int)x), right = unchecked((int)y);
            expected = signed ? unchecked((uint)checked(left * right)) : checked(x * y);
        }
        catch (OverflowException) { expected = CheckedProductFixture.Failure; }
        Assert.Equal(expected, cpu.State.D[0]);
        for (int i = 3; i < 8; i++) Assert.Equal(0xD0000000u + (uint)i, cpu.State.D[i]);
        for (int i = 2; i < 7; i++) Assert.Equal(0xA00000u + (uint)i, cpu.State.A[i]);
        return (long)cpu.State.Cycles;
    }
}

public static unsafe class CheckedProductFixture
{
    internal const uint Failure = 0xDEAD42EF;
    public static int Negate()
    {
        try { return checked(unchecked(*(int*)0x4000) * -1); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int Triple()
    {
        try { return checked(unchecked(*(int*)0x4000) * 3); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int NegativeTriple()
    {
        try { return checked(unchecked(*(int*)0x4000) * -3); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int Five()
    {
        try { return checked(unchecked(*(int*)0x4000) * 5); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int SignedSeven()
    {
        try { return checked(unchecked(*(int*)0x4000) * 7); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int SignedSixBits()
    {
        try { return checked(unchecked(*(int*)0x4000) * 64); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int NegativeByte()
    {
        try { return checked(unchecked(*(int*)0x4000) * -256); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int SignedHalfword()
    {
        try { return checked(unchecked(*(int*)0x4000) * 65536); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int NegativeFirst()
    {
        try { return checked(-32768 * unchecked(*(int*)0x4000)); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int MixedWord()
    {
        try { return checked(unchecked(*(int*)0x4000) * 30001); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int NegativeWord()
    {
        try { return checked(unchecked(*(int*)0x4000) * -30001); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int MixedLong()
    {
        try { return checked(unchecked(*(int*)0x4000) * 1234567); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int SignedLargest()
    {
        try { return checked(unchecked(*(int*)0x4000) * 2147483647); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static int SignedSignBit()
    {
        try { return checked(unchecked(*(int*)0x4000) * -2147483648); }
        catch (OverflowException) { return unchecked((int)Failure); }
    }
    public static uint Twice()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 2u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Four()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 4u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Seven()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 7u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Twelve()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 12u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Hundred()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 100u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Byte()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 256u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint ConstantFirstSixBits()
    {
        try { return checked(64u * unchecked(*(uint*)0x4000)); }
        catch (OverflowException) { return Failure; }
    }
    public static uint NineBits()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 512u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Halfword()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 65536u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint SeventeenBits()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 131072u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint TwentyTwoBits()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 4194304u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint ConstantFirst()
    {
        try { return checked(1073741824u * unchecked(*(uint*)0x4000)); }
        catch (OverflowException) { return Failure; }
    }
    public static uint TopBit()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 2147483648u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint AllOnes()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 4294967295u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint WordFactor()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 65501u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint LongFactor()
    {
        try { return checked(unchecked(*(uint*)0x4000) * 305419896u); }
        catch (OverflowException) { return Failure; }
    }
    public static uint TripleLeft()
    {
        try { return checked(3u * unchecked(*(uint*)0x4000)); }
        catch (OverflowException) { return Failure; }
    }
    public static uint MaskLeft()
    {
        try { return checked(0xFFFF1234u * unchecked(*(uint*)0x4000)); }
        catch (OverflowException) { return Failure; }
    }
    public static uint Variable()
    {
        try { return checked(unchecked(*(uint*)0x4000) * unchecked(*(uint*)0x4004)); }
        catch (OverflowException) { return Failure; }
    }
    public static uint VariableInHelper()
    {
        try { return Product(*(uint*)0x4000, *(uint*)0x4004); }
        catch (OverflowException) { return Failure; }
    }
    public static uint ScaleInHelper()
    {
        try { return Scale(*(uint*)0x4000); }
        catch (OverflowException) { return Failure; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Product(uint x, uint y) => checked(x * y);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Scale(uint x) => checked(x * 4u);
}
