/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

// Keep the trapping caller separate from the arithmetic. This checks the
// nonlocal divide-by-zero path and the register cost of each callee.
// The final three methods also exercise the entry point register rules.
public static unsafe partial class VariableDivisionFixture
{
    public static int RecoveredRemainder()
    {
        try { return ComputeRecoveredRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredRemainder(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(x - q * y);
        }
    }

    public static int RecoveredPair()
    {
        try { return ComputeRecoveredPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredPair(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(q ^ (x - y * q));
        }
    }

    public static int RecoveredSignedWord()
    {
        try { return ComputeRecoveredSignedWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredSignedWord(int left, int right)
    {
        unchecked
        {
            var x = (short)left;
            var y = (short)right;
            var q = x / y;
            return (int)(q ^ (x - y * q));
        }
    }

    public static int RecoveredConstantPair()
    {
        try { return ComputeRecoveredConstantPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredConstantPair(int left, int right)
    {
        var x = unchecked((uint)left);
        var y = 10000u;
        var q = x / y;
        return unchecked((int)(q ^ (x - y * q)));
    }

    public static int RecoveredWordRemainder()
    {
        try { return ComputeRecoveredWordRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredWordRemainder(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)(ushort)right;
            var q = x / y;
            return (int)(x - q * y);
        }
    }

    public static int RecoveredSignedPair()
    {
        try { return ComputeRecoveredSignedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredSignedPair(int left, int right)
    {
        var x = left & 32767;
        var y = unchecked((short)right);
        var q = x / y;
        return unchecked((int)(q - (x - q * y)));
    }

    public static int RepeatedQuotient()
    {
        try { return ComputeRepeatedQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRepeatedQuotient(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)(ushort)right;
            var q = x / y;
            var r = x - y * q;
            return (int)(r ^ (x / y));
        }
    }

    public static int SplitBit()
    {
        try { return ComputeSplitBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitBit(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 2u;
        return unchecked((int)(x / y - x % y));
    }

    public static int SplitSeven()
    {
        try { return ComputeSplitSeven(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitSeven(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 128u;
        return unchecked((int)(x % y - x / y));
    }

    public static int SplitByte()
    {
        try { return ComputeSplitByte(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitByte(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 256u;
        return unchecked((int)(x / y - x % y));
    }

    public static int SplitWord()
    {
        try { return ComputeSplitWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitWord(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 65536u;
        return unchecked((int)(x % y - x / y));
    }

    public static int SplitAtSeventeen()
    {
        try { return ComputeSplitAtSeventeen(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitAtSeventeen(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 131072u;
        return unchecked((int)(x / y - x % y));
    }

    public static int SplitTop()
    {
        try { return ComputeSplitTop(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSplitTop(int left, int right)
    {
        uint x = unchecked((uint)left);
        const uint y = 0x8000_0000u;
        return unchecked((int)(x / y - x % y));
    }

    public static int OddDivisor()
    {
        try { return ComputeOddDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOddDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = ((uint)right | 1u);
            return (int)(x / y);
        }
    }

    public static int OddWordPair()
    {
        try { return ComputeOddWordPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOddWordPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (((uint)right & 4095u) | 1u);
            return (int)(x / y + x % y);
        }
    }

    public static int MaskedWordPair()
    {
        try { return ComputeMaskedWordPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeMaskedWordPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (((uint)right & 4095u) | 1u);
            return (int)((x & 65535u) / y ^ (x & 65535u) % y);
        }
    }

    public static int SecondDividend()
    {
        try { return ComputeSecondDividend(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSecondDividend(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            return (int)(x / y + (x + 3) / y);
        }
    }

    public static int TruncatedSecondDivisor()
    {
        try { return ComputeTruncatedSecondDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTruncatedSecondDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            return (int)(x / y + (x + 3) / (ushort)y);
        }
    }

    public static int MutatedSecondDivisor()
    {
        try { return ComputeMutatedSecondDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeMutatedSecondDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            return (int)(x / y + (x * 2) % (y & 32767));
        }
    }

    public static int ClearedBit()
    {
        try { return ComputeClearedBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeClearedBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (((uint)right | 1u) & 254u);
            return (int)(x / y);
        }
    }

    public static int RetainedBit()
    {
        try { return ComputeRetainedBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRetainedBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            return (int)(x / (byte)(y | 16));
        }
    }

    public static int TruncatedByteBit()
    {
        try { return ComputeTruncatedByteBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTruncatedByteBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)(byte)(right | 256);
            return (int)(x / y);
        }
    }

    public static int TruncatedWordBit()
    {
        try { return ComputeTruncatedWordBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTruncatedWordBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)(ushort)(right | 65536);
            return (int)(x / y);
        }
    }

    public static int DynamicQuotient()
    {
        try { return ComputeDynamicQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDynamicQuotient(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x / y);
        }
    }

    public static int DynamicRemainder()
    {
        try { return ComputeDynamicRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDynamicRemainder(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x % y);
        }
    }

    public static int DynamicPair()
    {
        try { return ComputeDynamicPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDynamicPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x / y ^ x % y);
        }
    }

    public static int DynamicReversePair()
    {
        try { return ComputeDynamicReversePair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDynamicReversePair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x % y - x / y);
        }
    }

    public static int BoundedPair()
    {
        try { return ComputeBoundedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBoundedPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << (right & 15);
            return (int)(x / y ^ x % y);
        }
    }

    public static int ComplementaryCount()
    {
        try { return ComputeComplementaryCount(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeComplementaryCount(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << (31 - right);
            return (int)(x / y);
        }
    }

    public static int TopBitPair()
    {
        try { return ComputeTopBitPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTopBitPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 0x8000_0000u >> (right & 31);
            return (int)(x % y - x / y);
        }
    }

    public static int TopBitRemainder()
    {
        try { return ComputeTopBitRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTopBitRemainder(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 0x8000_0000u >> (right & 31);
            return (int)(x % y);
        }
    }

    public static int OriginalLive()
    {
        try { return ComputeOriginalLive(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOriginalLive(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x % y - x / y + x);
        }
    }

    public static int LivePower()
    {
        try { return ComputeLivePower(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLivePower(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x / y + x % y + y);
        }
    }

    public static int TruncatedPower()
    {
        try { return ComputeTruncatedPower(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTruncatedPower(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (byte)(1u << right);
            return (int)(x / y);
        }
    }

    public static int ShiftToZero()
    {
        try { return ComputeShiftToZero(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftToZero(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 2u << right;
            return (int)(x % y - x / y);
        }
    }

    public static int WideShiftDivisor()
    {
        try { return ComputeWideShiftDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWideShiftDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left;
            return (int)(x / (uint)(1UL << right));
        }
    }

    public static int DistinctPowers()
    {
        try { return ComputeDistinctPowers(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDistinctPowers(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x / y + x % (1u << (right + 1)));
        }
    }

    public static int RecoveredPowerRemainder()
    {
        try { return ComputeRecoveredPowerRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRecoveredPowerRemainder(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return (int)(x - x / y * y);
        }
    }

    public static int LiveDivisorInputs()
    {
        try { return ComputeLiveDivisorInputs(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveDivisorInputs(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            return (int)(x % y - x / y + x + y + (uint)right);
        }
    }

    public static int WordPairBranch()
    {
        try { return ComputeWordPairBranch(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordPairBranch(int left, int right)
    {
        unchecked
        {
            uint x = (ushort)left, y = (ushort)right;
            return (int)(x % y < x / y ? x : y);
        }
    }

    public static int ComputedOperands()
    {
        try { return ComputeComputedOperands(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeComputedOperands(int left, int right)
    {
        unchecked
        {
            uint x = (uint)(left * 3), y = (uint)(right + 1);
            return (int)(x - x / y * y);
        }
    }

    public static int TestRemainderZero()
    {
        try { return ComputeTestRemainderZero(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTestRemainderZero(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return x % y == 0 ? 7 : 20;
        }
    }

    public static int TestQuotientSign()
    {
        try { return ComputeTestQuotientSign(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTestQuotientSign(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 0x8000_0000u >> right;
            return (int)(x / y) > 0 ? 5 : 6;
        }
    }

    public static int ConditionalQuotient()
    {
        try { return ComputeConditionalQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeConditionalQuotient(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = 1u << right;
            return x % y != 0 ? (int)(x / y) : (int)(x % y);
        }
    }

    public static int ChangedLeftOperand()
    {
        try { return ComputeChangedLeftOperand(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedLeftOperand(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(x + 7 - q * y);
        }
    }

    public static int ChangedRightOperand()
    {
        try { return ComputeChangedRightOperand(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedRightOperand(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(x - q * (y + 1));
        }
    }

    public static int LiveIntermediateProduct()
    {
        try { return ComputeLiveIntermediateProduct(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveIntermediateProduct(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(q * y ^ (x - q * y));
        }
    }

    public static int NarrowedQuotient()
    {
        try { return ComputeNarrowedQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeNarrowedQuotient(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(x - (ushort)q * y);
        }
    }

    public static int NarrowedProduct()
    {
        try { return ComputeNarrowedProduct(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeNarrowedProduct(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = (uint)right;
            var q = x / y;
            return (int)(x - (byte)(q * y));
        }
    }

    public static int ComplementedPair()
    {
        try { return ComputeComplementedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeComplementedPair(int left, int right)
    {
        var x = unchecked((uint)left);
        var count = ~right;
        var y = 1u << count;
        return unchecked((int)(x / y ^ x % y));
    }

    public static int TruncatedCount()
    {
        try { return ComputeTruncatedCount(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTruncatedCount(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var count = (ushort)(31 - right);
            var y = 1u << count;
            return (int)(x / y);
        }
    }

    public static int DirectBytePair()
    {
        uint x = *(uint*)0x4000;
        const uint y = 256u;
        return unchecked((int)(x % y - x / y));
    }

    public static int DirectLongShift()
    {
        uint x = *(uint*)0x4000;
        const uint y = 16384u;
        return unchecked((int)(x / y - x % y));
    }

    public static int DirectReverseShift()
    {
        uint x = *(uint*)0x4000;
        const uint y = 16384u;
        return unchecked((int)(x % y - x / y));
    }
}
