/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kMaskedArithmeticTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(14, 56, 14, 12, 14, 4, 14, 4, "ClearLowNibble", 0, 0, 0, 0)]
    [CpuBudget(20, 92, 20, 18, 20, 8, 20, 8, "ClearLowSum", 4, 4, 4, 4)]
    [CpuBudget(14, 60, 14, 12, 14, 5, 14, 5, "ForceHigh", 0, 0, 0, 0)]
    [CpuBudget(20, 92, 20, 18, 20, 8, 20, 8, "ForceHighSum", 4, 4, 4, 4)]
    [CpuBudget(18, 68, 18, 14, 18, 5, 18, 5, "AllLowBits", 0, 0, 0, 0)]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "ByteZero", 0, 0, 0, 0)]
    [CpuBudget(14, 56, 14, 12, 16, 4, 16, 4, "ByteOnes", 0, 0, 0, 0)]
    [CpuBudget(16, 64, 16, 13, 16, 4, 16, 4, "ConvertAnd", 0, 0, 0, 0)]
    [CpuBudget(20, 72, 20, 15, 20, 5, 20, 5, "ConvertOr", 0, 0, 0, 0)]
    [CpuBudget(20, 72, 20, 15, 20, 5, 20, 5, "ConvertXor", 0, 0, 0, 0)]
    [CpuBudget(20, 72, 20, 15, 20, 5, 20, 5, "ConvertShortConstant", 0, 0, 0, 0)]
    [CpuBudget(26, 80, 26, 18, 26, 9, 26, 9, "ByteShiftTop", 0, 0, 0, 0)]
    [CpuBudget(16, 64, 16, 13, 16, 4, 16, 4, "ByteMaskIdentity", 0, 0, 0, 0)]
    [CpuBudget(20, 68, 20, 15, 20, 7, 20, 7, "WideToByte", 0, 0, 0, 0)]
    [CpuBudget(18, 64, 18, 14, 18, 7, 18, 7, "OverwideOperand", 0, 0, 0, 0)]
    [CpuBudget(16, 60, 16, 13, 16, 6, 16, 6, "CancelWordMask", 0, 0, 0, 0)]
    [CpuBudget(44, 160, 44, 33, 44, 16, 44, 16, "SharedByte", 8, 8, 8, 8)]
    [CpuBudget(24, 80, 24, 17, 24, 10, 24, 10, "DoubleConsumer", 0, 0, 0, 0)]
    [CpuBudget(26, 84, 24, 18, 24, 9, 24, 9, "SignExtended", 0, 0, 0, 0)]
    [CpuBudget(26, 84, 26, 19, 26, 8, 26, 8, "SignedWord", 0, 0, 0, 0)]
    [CpuBudget(40, 120, 52, 32, 52, 15, 52, 15, "LongAnd", 4, 4, 4, 4)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "ReturnByte", 0, 0, 0, 0)]
    [CpuBudget(20, 72, 20, 15, 22, 7, 22, 7, "ReturnWord", 0, 0, 0, 0)]
    [CpuBudget(28, 108, 28, 22, 28, 10, 28, 10, "WordMaskSum", 4, 4, 4, 4)]
    public void CombineMasksWithoutExtraRegisters(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry, int saved00, int saved20, int saved40, int saved60)
    {
        using var program = new M68kIntegerTestProgram(typeof(MaskedArithmeticFixture), entry, target,
            M68kPeepholeOptimizationMode.FixedPoint, freestanding: true);
        long peak = 0;
        foreach (int a in new[] { 0, 1, -1, 15, 42, 127, 128, 255, 256, 32767, 32768, 65535, 65536,
            int.MinValue, int.MaxValue, -32769, 0x12345678, unchecked((int)0xFF00AA55) })
        foreach (int b in new[] { 0, 1, -1, int.MinValue, int.MaxValue, 0x55555555 })
        {
            int expected = unchecked(entry switch
            {
                "ClearLowNibble" => a & ~15,
                "ClearLowSum" => (a & ~127) + b,
                "ForceHigh" => a | -16,
                "ForceHighSum" => (a | -16) + b,
                "AllLowBits" => int.MaxValue + b,
                "ByteZero" => 0,
                "ByteOnes" => 0xFFFF,
                "ConvertAnd" => a & 128,
                "ConvertOr" => (byte)a | 4661,
                "ConvertXor" => (byte)a ^ 4661,
                "ConvertShortConstant" => (byte)a | 247,
                "ByteShiftTop" => (a & 63) | 0x8000,
                "ByteMaskIdentity" => (byte)a,
                "WideToByte" => 255,
                "OverwideOperand" => (ushort)(a | 1),
                "CancelWordMask" => (ushort)a,
                "SharedByte" => ((a & 85) + b) + ((byte)a | 128),
                "DoubleConsumer" => b + (a & 1),
                "SignExtended" => (sbyte)(a ^ 127) & 0x1234,
                "SignedWord" => (short)(a & 0x801F) ^ 0x123456,
                "LongAnd" => (a & 1023) > b ? b + 1 : b - 1,
                "ReturnByte" => (byte)a ^ 64,
                "ReturnWord" => a & 65532,
                "WordMaskSum" => (a & 256) + b,
                _ => throw new ArgumentOutOfRangeException(nameof(entry))
            });
            peak = Math.Max(peak, program.Execute(a, b, expected));
        }
        var stats = program.Image.AllocationStatistics;
        output.WriteLine($"BENCH {target} Masked{entry} {program.Image.Code.Length} {peak} " +
            $"{stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} " +
            $"{stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
        M68kBudgetChecks.AssertAllocation(program.Image, model switch
        {
            M68kCpuModel.M68000 => saved00,
            M68kCpuModel.M68020 => saved20,
            M68kCpuModel.M68040 => saved40,
            M68kCpuModel.M68060 => saved60,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        });
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class MaskedArithmeticFixture
{
    public static int ClearLowNibble() => RunClearLowNibble(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClearLowNibble(int a, int b) => unchecked((a | 15) ^ 15);

    public static int ClearLowSum() => RunClearLowSum(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClearLowSum(int a, int b) => unchecked(((a | 127) ^ 127) + b);

    public static int ForceHigh() => RunForceHigh(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunForceHigh(int a, int b) => unchecked((a & 15) ^ -16);

    public static int ForceHighSum() => RunForceHighSum(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunForceHighSum(int a, int b) => unchecked(((a & 15) ^ -16) + b);

    public static int AllLowBits() => RunAllLowBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunAllLowBits(int a, int b) => unchecked(((a & 1) | int.MaxValue) + b);

    public static int ByteZero() => RunByteZero(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunByteZero(int a, int b) => unchecked((ushort)((byte)(a & 15) & -16));

    public static int ByteOnes() => RunByteOnes(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunByteOnes(int a, int b) => unchecked((ushort)((byte)(a | 15) | -16));

    public static int ConvertAnd() => RunConvertAnd(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunConvertAnd(int a, int b) => unchecked((ushort)((byte)(a | 42) & 0x8080));

    public static int ConvertOr() => RunConvertOr(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunConvertOr(int a, int b) => unchecked((ushort)((byte)(a | 1) | 4660));

    public static int ConvertXor() => RunConvertXor(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunConvertXor(int a, int b) => unchecked((ushort)((byte)(a ^ 1) ^ 4660));

    public static int ConvertShortConstant() => RunConvertShortConstant(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunConvertShortConstant(int a, int b) => unchecked((ushort)((byte)(a | -16) | 7));

    public static int ByteShiftTop() => RunByteShiftTop(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunByteShiftTop(int a, int b) => unchecked((ushort)((byte)(a & 63) | 0x8000));

    public static int ByteMaskIdentity() => RunByteMaskIdentity(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunByteMaskIdentity(int a, int b) => unchecked((ushort)((byte)(a | 16384) & -1));

    public static int WideToByte() => RunWideToByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWideToByte(int a, int b) => unchecked((byte)((ushort)(a | 255) | 7));

    public static int OverwideOperand() => RunOverwideOperand(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunOverwideOperand(int a, int b) => unchecked((ushort)((ushort)(a | 1) ^ 65536));

    public static int CancelWordMask() => RunCancelWordMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunCancelWordMask(int a, int b) => unchecked((ushort)((ushort)(a ^ -256) ^ 65280));

    public static int SharedByte() => RunSharedByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSharedByte(int a, int b) => unchecked((((byte)(a | -128) & 0x55555555) + b) + (byte)(a | -128));

    public static int DoubleConsumer() => RunDoubleConsumer(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunDoubleConsumer(int a, int b) => unchecked((((byte)(a & 1) & 65536) + b) + (byte)(a & 1));

    public static int SignExtended() => RunSignExtended(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSignExtended(int a, int b) => unchecked((sbyte)(a ^ 127) & 0x1234);

    public static int SignedWord() => RunSignedWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSignedWord(int a, int b) => unchecked((short)(a & 0x801F) ^ 0x123456);

    public static int LongAnd() => RunLongAnd(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunLongAnd(int a, int b) => unchecked(((ushort)(a & 1023) & 65535) > b ? b + 1 : b - 1);

    public static int ReturnByte() => RunReturnByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunReturnByte(int a, int b) => unchecked((byte)(a ^ 63) ^ 127);

    public static int ReturnWord() => RunReturnWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunReturnWord(int a, int b) => unchecked((ushort)(a | 3) ^ 3);

    public static int WordMaskSum() => RunWordMaskSum(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWordMaskSum(int a, int b) => unchecked(((ushort)(a & 511) & 256) + b);
}
