/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static unsafe partial class VariableDivisionFixture
{
    public static int OddByteDivisor()
    {
        try { return ComputeOddByteDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOddByteDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (byte)(right * 2 + 1);
            return (int)(x / y);
        }
    }

    public static int SetWordBit()
    {
        try { return ComputeSetWordBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSetWordBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (ushort)(right | 512);
            return (int)(x / y);
        }
    }

    public static int SetBitAfterMask()
    {
        try { return ComputeSetBitAfterMask(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSetBitAfterMask(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (byte)((ushort)(right | 2) & 254);
            return (int)(x / y);
        }
    }

    public static int DroppedWordBit()
    {
        try { return ComputeDroppedWordBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDroppedWordBit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (ushort)((right | 65_536) & 255);
            return (int)(x % y);
        }
    }

    public static int CarryIntoByte()
    {
        try { return ComputeCarryIntoByte(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCarryIntoByte(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (ushort)((right | 16) + 3);
            return (int)(x / y);
        }
    }

    public static int Sixteen()
    {
        try { return ComputeSixteen(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSixteen(int left, int right)
    {
        unchecked
        {
            var x = left;
            var y = 16;
            return x / y;
        }
    }

    public static int NegativeEightRemainder()
    {
        try { return ComputeNegativeEightRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeNegativeEightRemainder(int left, int right)
    {
        unchecked
        {
            var x = left;
            var y = -8;
            return x % y;
        }
    }

    public static int SignedMask()
    {
        try { return ComputeSignedMask(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedMask(int left, int right)
    {
        unchecked
        {
            var x = left;
            var y = 128;
            return x % y;
        }
    }

    public static int LowTwelve()
    {
        try { return ComputeLowTwelve(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLowTwelve(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = 4096u;
            return (int)(x % y);
        }
    }

    public static int ShiftByNineteen()
    {
        try { return ComputeShiftByNineteen(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftByNineteen(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = 524288u;
            return (int)(x / y);
        }
    }

    public static int RemainderThenQuotient()
    {
        try { return ComputeRemainderThenQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRemainderThenQuotient(int left, int right)
    {
        unchecked
        {
            var x = (uint)left;
            var y = 8388608u;
            return (int)(x % y - x / y);
        }
    }

    public static int UnusedBitTest()
    {
        try { return ComputeUnusedBitTest(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnusedBitTest(int left, int right)
    {
        unchecked
        {
            int x = (byte)((left | 16) & 239);
            return (x & 16) != 0 ? right - x : right;
        }
    }

    public static int KnownLowBit()
    {
        try { return ComputeKnownLowBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeKnownLowBit(int left, int right)
    {
        unchecked
        {
            int x = (byte)(left | 16);
            return (x & 16) != 0 ? right - x : right;
        }
    }

    public static int OddLoop()
    {
        try { return ComputeOddLoop(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOddLoop(int left, int right)
    {
        unchecked
        {
            int x = (byte)(left | 1);
            for (int i = 0; i < 5; i++) x = (byte)(x + right * 2);
            return x == 0 ? 5 : 6;
        }
    }

    public static int SmallerByte()
    {
        try { return ComputeSmallerByte(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallerByte(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = (right & 255) + 256;
            return x / y;
        }
    }

    public static int SmallerBytePair()
    {
        try { return ComputeSmallerBytePair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallerBytePair(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = (right & 255) + 256;
            return (x / y) ^ (x % y);
        }
    }

    public static int PossibleEqual()
    {
        try { return ComputePossibleEqual(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputePossibleEqual(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = (right & 255) + 255;
            return (x % y) ^ (x / y);
        }
    }

    public static int SmallerWord()
    {
        try { return ComputeSmallerWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallerWord(int left, int right)
    {
        unchecked
        {
            int x = (ushort)left;
            int y = (right & 255) + 65_536;
            return x / y;
        }
    }

    public static int SmallNegative()
    {
        try { return ComputeSmallNegative(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallNegative(int left, int right)
    {
        unchecked
        {
            int x = (left & 255);
            int y = -256 - (right & 255);
            return x % y;
        }
    }

    public static int UnsignedLarge()
    {
        try { return ComputeUnsignedLarge(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnsignedLarge(int left, int right)
    {
        unchecked
        {
            uint x = (byte)left;
            uint y = (uint)right | 0x8000_0000u;
            return (int)((x / y) ^ (x % y));
        }
    }

    public static int VariableByteBounds()
    {
        try { return ComputeVariableByteBounds(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeVariableByteBounds(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = (right & 255);
            return (x / y) ^ (x % y);
        }
    }

    public static int ByteParity()
    {
        try { return ComputeByteParity(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeByteParity(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = 2;
            return x % y;
        }
    }

    public static int WordNibble()
    {
        try { return ComputeWordNibble(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordNibble(int left, int right)
    {
        unchecked
        {
            int x = (ushort)left;
            int y = 16;
            return x % y;
        }
    }

    public static int BoundedHalves()
    {
        try { return ComputeBoundedHalves(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBoundedHalves(int left, int right)
    {
        unchecked
        {
            int x = (byte)left;
            int y = 2;
            return (x / y) ^ (x % y);
        }
    }

    public static int SignExtendedPair()
    {
        try { return ComputeSignExtendedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignExtendedPair(int left, int right)
    {
        unchecked
        {
            int x = (short)left;
            int y = 65_536;
            return (x / y) ^ (x % y);
        }
    }

    public static int DecimalLimb()
    {
        try { return ComputeDecimalLimb(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDecimalLimb(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 10_000;
            uint high = x % d;
            uint part = (high << 16) | (low & 0xffff);
            return (int)((part / d) ^ (part % d));
        }
    }

    public static int UpperLimb()
    {
        try { return ComputeUpperLimb(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUpperLimb(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 10_000;
            uint high = x % d;
            uint part = (high << 16) | (low >> 16);
            return (int)((part / d) ^ (part % d));
        }
    }

    public static int OverlappingLimb()
    {
        try { return ComputeOverlappingLimb(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOverlappingLimb(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 10_000;
            uint high = x % d;
            uint part = (high << 16) | (low & 131071);
            return (int)((part / d) ^ (part % d));
        }
    }

    public static int LargeHighWord()
    {
        try { return ComputeLargeHighWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLargeHighWord(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 10_000;
            uint high = x % d;
            uint part = ((high + 1) << 16) | (low & 0xffff);
            return (int)((part / d) ^ (part % d));
        }
    }

    public static int MaximumDivisor()
    {
        try { return ComputeMaximumDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeMaximumDivisor(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 0xffff;
            uint high = x % d;
            uint part = (high << 16) | (low & 0xffff);
            return (int)((part / d) ^ (part % d));
        }
    }

    public static int LowWord()
    {
        try { return ComputeLowWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLowWord(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 65_536;
            uint high = x % d;
            uint part = (high << 16) | (low & 0xffff);
            return (int)(part % d);
        }
    }

    public static int AlreadySplit()
    {
        try { return ComputeAlreadySplit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeAlreadySplit(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, low = (uint)right;
            const uint d = 65_536;
            uint high = x % d;
            uint part = (high << 16) | (low >> 16);
            return (int)((part / d) ^ (part % d));
        }
    }

    private static int DecimalReference(ulong value)
    {
        ulong quotient = value / 10_000;
        return unchecked((int)((quotient >> 32) ^ quotient ^ (value % 10_000)));
    }

    public static int DecimalPair()
    {
        try { return ComputeDecimalPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDecimalPair(int left, int right)
    {
        unchecked
        {
            uint x = (uint)left, y = (uint)right;
            const uint d = 10_000;
            uint part = x >> 16;
            uint q = part / d;
            uint high = part - q * d;
            uint qa = q << 16;

            part = (high << 16) | (x & 0xffffu);
            q = part / d;
            high = part - q * d;
            qa |= q;

            part = (high << 16) | (y >> 16);
            q = part / d;
            high = part - q * d;
            uint qb = q << 16;

            part = (high << 16) | (y & 0xffffu);
            q = part / d;
            high = part - q * d;
            qb |= q;
            return (int)(qa ^ qb ^ high);
        }
    }

    public static int RejoinedSum()
    {
        try { return ComputeRejoinedSum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRejoinedSum(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 4;
            const uint d = 1u << k, mask = d - 1;
            uint v = (a << k) + (b & mask);
            return (int)((v / d) ^ (v % d));
        }
    }

    public static int RejoinedXor()
    {
        try { return ComputeRejoinedXor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRejoinedXor(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 8;
            const uint d = 1u << k, mask = d - 1;
            uint v = (a << k) ^ (b & mask);
            return (int)((v % d) ^ (v / d));
        }
    }

    public static int LiveComposite()
    {
        try { return ComputeLiveComposite(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveComposite(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 16;
            const uint d = 1u << k, mask = d - 1;
            uint v = (a << k) | (b & mask);
            return (int)((v / d) + (v % d) + v);
        }
    }

    public static int OverlappingBit()
    {
        try { return ComputeOverlappingBit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOverlappingBit(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 1;
            const uint d = 1u << k, mask = d - 1;
            uint v = a | (b & mask);
            return (int)(v % d);
        }
    }

    public static int SignedField()
    {
        try { return ComputeSignedField(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedField(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 16;
            const uint d = 1u << k, mask = d - 1;
            uint low = (uint)(short)(b & mask);
            uint v = (a << k) | low;
            return (int)(v % d);
        }
    }

    public static int BranchOnParts()
    {
        try { return ComputeBranchOnParts(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBranchOnParts(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 8;
            const uint d = 1u << k, mask = d - 1;
            uint v = (a << k) + (b & mask);
            return (int)((v / d) == (v % d) ? v : b);
        }
    }

    public static int LowSourceLive()
    {
        try { return ComputeLowSourceLive(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLowSourceLive(int left, int right)
    {
        unchecked
        {
            uint a = (uint)left, b = (uint)right;
            const int k = 8;
            const uint d = 1u << k, mask = d - 1;
            uint v = (a << k) | (b & mask);
            return (int)((v / d) + (v % d) + b);
        }
    }

    // Either operand may call a throwing helper, even when its quotient is zero.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Sensor(int x) => unchecked((int)(0xFFF80001u / (uint)x));

    public static int CalledByteRemainder()
    {
        try { return ComputeCalledByteRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledByteRemainder(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return x % y + (left & 3);
        }
    }

    public static int CalledAgainAfterRemainder()
    {
        try { return ComputeCalledAgainAfterRemainder(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledAgainAfterRemainder(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return x % y + Sensor(left);
        }
    }

    public static int CalledByteQuotient()
    {
        try { return ComputeCalledByteQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledByteQuotient(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return x / y;
        }
    }

    public static int TwoCallsBeforeZero()
    {
        try { return ComputeTwoCallsBeforeZero(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTwoCallsBeforeZero(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = (Sensor(right) & 255) + 256;
            return x / y;
        }
    }

    public static int CalledDivisorBeforeCopy()
    {
        try { return ComputeCalledDivisorBeforeCopy(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledDivisorBeforeCopy(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = (Sensor(right) & 255) + 256;
            return x % y;
        }
    }

    public static int CalledBeforeCopy()
    {
        try { return ComputeCalledBeforeCopy(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledBeforeCopy(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return Sensor(right) + (x % y);
        }
    }

    public static int CalledAfterZero()
    {
        try { return ComputeCalledAfterZero(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeCalledAfterZero(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return (x / y) + Sensor(x);
        }
    }

    public static int BothInputsAcrossCall()
    {
        try { return ComputeBothInputsAcrossCall(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBothInputsAcrossCall(int left, int right)
    {
        unchecked
        {
            int x = (byte)Sensor(left);
            int y = 256;
            return (x / y) + (x % y) + left + right;
        }
    }
}
