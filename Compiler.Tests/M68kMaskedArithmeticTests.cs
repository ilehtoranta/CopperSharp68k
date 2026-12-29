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
    [CpuBudget(36, 110, 36, 23, 36, 11, 36, 11, "BranchMask", 4, 4, 4, 4)]
    [CpuBudget(26, 112, 26, 21, 26, 11, 26, 11, "SharedWord", 4, 4, 4, 4)]
    [CpuBudget(18, 64, 18, 14, 18, 7, 18, 7, "EorAfterByte", 0, 0, 0, 0)]
    [CpuBudget(52, 524, 52, 107, 52, 64, 52, 64, "CountLowBit", 16, 16, 16, 16)]
    [CpuBudget(52, 518, 52, 104, 52, 56, 52, 56, "ClearLowBit", 16, 16, 16, 16)]
    [CpuBudget(52, 518, 52, 104, 52, 56, 52, 56, "ExtractSignBit", 16, 16, 16, 16)]
    [CpuBudget(50, 482, 58, 117, 52, 56, 52, 56, "MaskWordLiteral", 16, 16, 16, 16)]
    [CpuBudget(50, 482, 52, 106, 52, 56, 52, 56, "MaskTwoLiterals", 16, 16, 16, 16)]
    [CpuBudget(52, 524, 52, 107, 52, 64, 52, 64, "OrUpperBits", 16, 16, 16, 16)]
    [CpuBudget(52, 524, 52, 107, 52, 64, 52, 64, "XorUpperBits", 16, 16, 16, 16)]
    [CpuBudget(56, 606, 58, 126, 56, 68, 56, 68, "InvertByte", 16, 16, 16, 16)]
    [CpuBudget(48, 528, 50, 110, 48, 62, 48, 62, "ClipLowBits", 20, 20, 20, 20)]
    [CpuBudget(50, 526, 50, 107, 50, 55, 50, 55, "ClipByteTwice", 20, 20, 20, 20)]
    [CpuBudget(56, 564, 58, 118, 56, 70, 56, 70, "FlipLowBit", 16, 16, 16, 16)]
    [CpuBudget(56, 580, 64, 125, 58, 69, 58, 69, "ForceBitsAfterClip", 16, 16, 16, 16)]
    [CpuBudget(56, 596, 58, 126, 56, 68, 56, 68, "ComplementByte", 16, 16, 16, 16)]
    [CpuBudget(56, 596, 58, 125, 56, 68, 56, 68, "KeepAlignedMask", 16, 16, 16, 16)]
    [CpuBudget(56, 596, 62, 127, 56, 68, 56, 68, "TwoWideMasks", 16, 16, 16, 16)]
    [CpuBudget(54, 500, 62, 110, 54, 58, 54, 58, "FoldByteMask", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldByteComplement", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldInvertedByte", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldWordMask", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldWordComplement", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldInvertedWord", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 62, 110, 54, 58, 54, 58, "FoldCopiedByteMask", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldQuickMask", 20, 20, 20, 20)]
    [CpuBudget(58, 532, 66, 111, 58, 58, 58, 58, "FoldHighByteBits", 20, 20, 20, 20)]
    [CpuBudget(54, 500, 54, 105, 54, 58, 54, 58, "FoldPartialWord", 20, 20, 20, 20)]
    [CpuBudget(58, 532, 66, 111, 58, 58, 58, 58, "FoldHighWordBits", 20, 20, 20, 20)]
    [CpuBudget(52, 546, 54, 116, 52, 68, 52, 68, "SumCopiedWord", 16, 16, 16, 16)]
    [CpuBudget(52, 546, 54, 116, 52, 68, 52, 68, "SumSwappedMask", 16, 16, 16, 16)]
    [CpuBudget(56, 586, 66, 122, 56, 68, 56, 68, "SumHighWordBits", 16, 16, 16, 16)]
    public void CombineMasksWithoutExtraRegisters(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry, int saved00, int saved20, int saved40, int saved60) =>
        CheckMask(target, model, bytes, cycles, entry, M68kPeepholeOptimizationMode.FixedPoint, model switch
        {
            M68kCpuModel.M68000 => saved00,
            M68kCpuModel.M68020 => saved20,
            M68kCpuModel.M68040 => saved40,
            M68kCpuModel.M68060 => saved60,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        });

    // Two literal reads precede the arithmetic in these entry points.
    // The full sequence must fit within the bounded rewrite limit.
    [Theory]
    [CpuBudget(20, 68, 20, 15, 20, 7, 20, 7, "ClearThenSet", 0)]
    [CpuBudget(20, 72, 20, 15, 20, 5, 20, 5, "ConvertShortConstant", 0)]
    [CpuBudget(20, 68, 20, 15, 20, 7, 20, 7, "ClearBelowBit", 0)]
    [CpuBudget(20, 72, 20, 15, 20, 5, 20, 5, "SetAboveBit", 0)]
    [CpuBudget(16, 64, 16, 13, 16, 4, 16, 4, "OrBeforeTruncation", 0)]
    [CpuBudget(16, 64, 16, 13, 16, 4, 16, 4, "XorBeforeTruncation", 0)]
    [CpuBudget(36, 110, 36, 23, 36, 11, 36, 11, "BothPaths", 4)]
    [CpuBudget(36, 110, 36, 23, 36, 11, 36, 11, "BranchMask", 4)]
    [CpuBudget(26, 112, 26, 21, 26, 11, 26, 11, "SharedWord", 4)]
    [CpuBudget(18, 64, 18, 14, 18, 7, 18, 7, "EorAfterByte", 0)]
    [CpuBudget(52, 524, 56, 112, 52, 64, 52, 64, "CountLowBit", 16)]
    [CpuBudget(52, 518, 60, 122, 52, 56, 52, 56, "ClearLowBit", 16)]
    [CpuBudget(52, 518, 60, 122, 52, 56, 52, 56, "ExtractSignBit", 16)]
    [CpuBudget(52, 556, 64, 124, 52, 56, 52, 56, "MaskWordLiteral", 16)]
    [CpuBudget(60, 588, 68, 126, 60, 64, 60, 64, "MaskTwoLiterals", 16)]
    [CpuBudget(52, 524, 56, 112, 52, 64, 52, 64, "OrUpperBits", 16)]
    [CpuBudget(52, 524, 56, 112, 52, 64, 52, 64, "XorUpperBits", 16)]
    [CpuBudget(56, 606, 62, 127, 56, 68, 56, 68, "InvertByte", 16)]
    [CpuBudget(48, 528, 52, 114, 48, 62, 48, 62, "ClipLowBits", 20)]
    [CpuBudget(50, 526, 56, 124, 50, 55, 50, 55, "ClipByteTwice", 20)]
    [CpuBudget(56, 564, 58, 117, 56, 70, 56, 70, "FlipLowBit", 16)]
    [CpuBudget(56, 580, 66, 129, 58, 69, 58, 69, "ForceBitsAfterClip", 16)]
    [CpuBudget(56, 596, 62, 127, 56, 68, 56, 68, "ComplementByte", 16)]
    [CpuBudget(58, 600, 66, 129, 58, 69, 58, 69, "KeepAlignedMask", 16)]
    [CpuBudget(62, 608, 70, 131, 58, 69, 58, 69, "TwoWideMasks", 16)]
    [CpuBudget(64, 536, 80, 138, 64, 65, 64, 65, "FoldByteMask", 20)]
    [CpuBudget(60, 528, 76, 136, 60, 65, 60, 65, "FoldByteComplement", 20)]
    [CpuBudget(60, 528, 76, 136, 60, 65, 60, 65, "FoldInvertedByte", 20)]
    [CpuBudget(64, 536, 80, 138, 64, 65, 64, 65, "FoldWordMask", 20)]
    [CpuBudget(60, 528, 76, 136, 60, 65, 60, 65, "FoldWordComplement", 20)]
    [CpuBudget(60, 528, 76, 136, 60, 65, 60, 65, "FoldInvertedWord", 20)]
    [CpuBudget(74, 640, 84, 146, 72, 70, 72, 70, "FoldCopiedByteMask", 20)]
    [CpuBudget(64, 536, 80, 143, 64, 65, 64, 65, "FoldQuickMask", 20)]
    [CpuBudget(72, 612, 84, 140, 72, 70, 72, 70, "FoldHighByteBits", 20)]
    [CpuBudget(68, 544, 84, 140, 68, 66, 68, 66, "FoldPartialWord", 20)]
    [CpuBudget(72, 576, 84, 140, 72, 66, 72, 66, "FoldHighWordBits", 20)]
    [CpuBudget(52, 546, 62, 119, 52, 68, 52, 68, "SumCopiedWord", 16)]
    [CpuBudget(52, 546, 62, 119, 52, 68, 52, 68, "SumSwappedMask", 16)]
    [CpuBudget(56, 586, 66, 121, 56, 68, 56, 68, "SumHighWordBits", 16)]
    public void CombineMasksAfterBoundedLoads(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry, int savedBytes) =>
        CheckMask(target, model, bytes, cycles, entry, M68kPeepholeOptimizationMode.Bounded, savedBytes);

    [Theory]
    [CpuBudget(42, 120, 42, 26, 42, 11, 42, 11, "OrBeforeTruncation")]
    [CpuBudget(42, 120, 42, 26, 42, 11, 42, 11, "XorBeforeTruncation")]
    public void KeepShortMasksWithoutPeepholes(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry) =>
        CheckMask(target, model, bytes, cycles, entry, M68kPeepholeOptimizationMode.Disabled, 0);

    private static int MaskedSum(int a, int b, int mask, int toggle = 0)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (a & mask) ^ toggle;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    private static int XorReduction(int a, int b, int mask, int toggle)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (a & mask) ^ toggle;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    private void CheckMask(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string entry,
        M68kPeepholeOptimizationMode mode, int savedBytes)
    {
        using var program = new M68kIntegerTestProgram(typeof(MaskedArithmeticFixture), entry, target,
            mode, freestanding: true);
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
                "BranchMask" => b < 0 ? (a & 1) + a : (a & 1) - a,
                "SharedWord" => ((a & 1) + (a + b)) ^ (a + b),
                "EorAfterByte" => (byte)a ^ 15,
                "CountLowBit" => MaskedSum(a, b, 1),
                "ClearLowBit" => MaskedSum(a, b, 254),
                "ExtractSignBit" => MaskedSum(a, b, 128),
                "MaskWordLiteral" => MaskedSum(a, b, 48),
                "MaskTwoLiterals" => MaskedSum(a, b, 64),
                "OrUpperBits" => MaskedSum(a, b, 15, -16),
                "XorUpperBits" => MaskedSum(a, b, 127, -128),
                "InvertByte" => MaskedSum(a, b, 255, -1),
                "ClipLowBits" => MaskedSum(a, b, 7),
                "ClipByteTwice" => MaskedSum(a, b, 255),
                "FlipLowBit" => MaskedSum(a, b, 1, 1),
                "ForceBitsAfterClip" => MaskedSum(a, b, 4, 48),
                "ComplementByte" or "KeepAlignedMask" or "TwoWideMasks" => MaskedSum(a, b, 255, 255),
                "FoldByteMask" or "FoldByteComplement" or "FoldCopiedByteMask" or "FoldQuickMask" =>
                    XorReduction(a, b, 255, 255),
                "FoldInvertedByte" => XorReduction(a, b, 255, -1),
                "FoldHighByteBits" => XorReduction(a, b, 255, 511),
                "FoldWordMask" or "FoldWordComplement" or "FoldPartialWord" => XorReduction(a, b, 65535, 65535),
                "FoldInvertedWord" => XorReduction(a, b, 65535, -1),
                "FoldHighWordBits" => XorReduction(a, b, 65535, unchecked((int)0xEDCBFFFF)),
                "SumCopiedWord" or "SumSwappedMask" => MaskedSum(a, b, 65535, 65535),
                "SumHighWordBits" => MaskedSum(a, b, 65535, unchecked((int)0xEDCBFFFF)),
                "BothPaths" => b < 0 ? (a & 3) + a : (a & 3) - a,
                "ClearThenSet" => (a & 240) | 7,
                "ClearBelowBit" => (a & 240) | 8,
                "SetAboveBit" => (byte)a | 248,
                "OrBeforeTruncation" => a & 128,
                "XorBeforeTruncation" => a & 128,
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
        string prefix = mode == M68kPeepholeOptimizationMode.FixedPoint ? "Masked" : "Masked" + mode;
        output.WriteLine($"BENCH {model} {prefix}{entry} {program.Image.Code.Length} {peak} " +
            $"{stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} " +
            $"{stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
        M68kBudgetChecks.AssertAllocation(program.Image, savedBytes);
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

    public static int BranchMask() => RunBranchMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunBranchMask(int a, int b) => unchecked(b < 0 ? ((byte)(a & 1) & 1) + a : ((byte)(a & 1) & 1) - a);

    public static int SharedWord() => RunSharedWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSharedWord(int a, int b)
    {
        int p = unchecked(a + b), q = a ^ b;
        int t = unchecked(p - q);
        int d = (ushort)(a & 1) & 1;
        return unchecked((d + p) ^ (q + t));
    }

    public static int EorAfterByte() => RunEorAfterByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunEorAfterByte(int a, int b) => unchecked((ushort)((byte)a ^ 15));

    public static int CountLowBit() => RunCountLowBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunCountLowBit(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 1) & 1;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ClearLowBit() => RunClearLowBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClearLowBit(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a | 1) ^ 1;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ExtractSignBit() => RunExtractSignBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunExtractSignBit(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a | 127) & -128;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int MaskWordLiteral() => RunMaskWordLiteral(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunMaskWordLiteral(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & -16) & 0x1234;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int MaskTwoLiterals() => RunMaskTwoLiterals(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunMaskTwoLiterals(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 837) & 1088;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int OrUpperBits() => RunOrUpperBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunOrUpperBits(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 15) | -16;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int XorUpperBits() => RunXorUpperBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunXorUpperBits(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 127) ^ -128;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int InvertByte() => RunInvertByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunInvertByte(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a ^ 15) ^ -16;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ClipLowBits() => RunClipLowBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClipLowBits(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 255) & 7;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ClipByteTwice() => RunClipByteTwice(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClipByteTwice(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a & 1023) & 65535;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int FlipLowBit() => RunFlipLowBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFlipLowBit(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a ^ 1) & 1;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ForceBitsAfterClip() => RunForceBitsAfterClip(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunForceBitsAfterClip(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a | -16) & 0x1234;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int ComplementByte() => RunComplementByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunComplementByte(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a ^ -16) ^ 15;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int KeepAlignedMask() => RunKeepAlignedMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunKeepAlignedMask(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a ^ -1) & int.MaxValue;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int TwoWideMasks() => RunTwoWideMasks(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunTwoWideMasks(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (byte)(a ^ 1023) & 65535;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int FoldByteMask() => RunFoldByteMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldByteMask(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ -1) & 0x100FF;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldByteComplement() => RunFoldByteComplement(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldByteComplement(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ -2) ^ 1;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldInvertedByte() => RunFoldInvertedByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldInvertedByte(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ 1) ^ -2;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldWordMask() => RunFoldWordMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldWordMask(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (ushort)(a ^ -1) & 65535;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldWordComplement() => RunFoldWordComplement(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldWordComplement(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (ushort)(a ^ -2) ^ 1;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldInvertedWord() => RunFoldInvertedWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldInvertedWord(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (ushort)(a ^ 1) ^ -2;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldCopiedByteMask() => RunFoldCopiedByteMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldCopiedByteMask(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ 255) & 255;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldQuickMask() => RunFoldQuickMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldQuickMask(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ 127) ^ 128;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldHighByteBits() => RunFoldHighByteBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldHighByteBits(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (byte)(a ^ -257) ^ 256;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldPartialWord() => RunFoldPartialWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldPartialWord(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (ushort)(a ^ 1023) ^ 64512;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int FoldHighWordBits() => RunFoldHighWordBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunFoldHighWordBits(int a, int b)
    {
        int total = unchecked(a + b);
        for (int i = 0; i < 4; i++)
        {
            total ^= (ushort)(a ^ 0x12345678) ^ ~0x12345678;
            a ^= unchecked(b + total);
        }
        return unchecked(a + total);
    }

    public static int SumCopiedWord() => RunSumCopiedWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSumCopiedWord(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (ushort)(a ^ -1) & 65535;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int SumSwappedMask() => RunSumSwappedMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSumSwappedMask(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (ushort)(a ^ -1) & -65537;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int SumHighWordBits() => RunSumHighWordBits(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSumHighWordBits(int a, int b)
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += (ushort)(a ^ 0x12345678) ^ ~0x12345678;
            a = unchecked(a + (b ^ total));
        }
        return total;
    }

    public static int BothPaths() => RunBothPaths(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunBothPaths(int a, int b) => unchecked(b < 0
        ? ((byte)(a & 0x33333333) & 7) + a
        : ((byte)(a & 0x33333333) & 7) - a);

    public static int ClearThenSet() => RunClearThenSet(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClearThenSet(int a, int b) => unchecked((ushort)((byte)(a & -16) | 7));

    public static int ClearBelowBit() => RunClearBelowBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunClearBelowBit(int a, int b) => unchecked((ushort)((byte)(a & -8) | 8));

    public static int SetAboveBit() => RunSetAboveBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSetAboveBit(int a, int b) => unchecked((ushort)((byte)(a | -8) | 8));

    public static int OrBeforeTruncation() => RunOrBeforeTruncation(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunOrBeforeTruncation(int a, int b) => unchecked((ushort)((byte)(a | 32768) & -128));

    public static int XorBeforeTruncation() => RunXorBeforeTruncation(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunXorBeforeTruncation(int a, int b) => unchecked((ushort)((byte)(a ^ 32768) & -128));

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
