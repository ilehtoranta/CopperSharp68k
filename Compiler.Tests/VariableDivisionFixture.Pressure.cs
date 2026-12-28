/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static unsafe partial class VariableDivisionFixture
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Step(int value) => unchecked(value + 3);

    internal static int ExpectedUnderPressure(string name, int left, int right) => name switch
    {
        nameof(SignedQuotientWithThree) => ComputeSignedQuotientWithThree(left, right),
        nameof(SignedQuotientWithFive) => ComputeSignedQuotientWithFive(left, right),
        nameof(SignedRemainderWithThree) => ComputeSignedRemainderWithThree(left, right),
        nameof(UnsignedQuotientWithFive) => ComputeUnsignedQuotientWithFive(left, right),
        nameof(UnsignedRemainderWithThree) => ComputeUnsignedRemainderWithThree(left, right),
        nameof(DecimalDivisorWithFive) => ComputeDecimalDivisorWithFive(left, right),
        nameof(HighDivisorWithFive) => ComputeHighDivisorWithFive(left, right),
        nameof(RemainderBy31WithThree) => ComputeRemainderBy31WithThree(left, right),
        nameof(WordDivisorWithFive) => ComputeWordDivisorWithFive(left, right),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static int SignedQuotientWithThree() =>
        ComputeSignedQuotientWithThree(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedQuotientWithThree(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int mask = Step(left / (right | 1));
            return mask + (((a & mask) ^ (b & mask)) + (c & mask));
        }
    }

    public static int SignedQuotientWithFive() =>
        ComputeSignedQuotientWithFive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedQuotientWithFive(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int d = left - right, e = left + 2 * right;
            int mask = Step(left / (right | 1));
            return mask + (((((a & mask) ^ (b & mask)) + (c & mask)) ^ (d & mask)) + (e & mask));
        }
    }

    public static int SignedRemainderWithThree() =>
        ComputeSignedRemainderWithThree(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedRemainderWithThree(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int mask = Step(left % (right | 1));
            return mask + (((a & mask) ^ (b & mask)) + (c & mask));
        }
    }

    public static int UnsignedQuotientWithFive() =>
        ComputeUnsignedQuotientWithFive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnsignedQuotientWithFive(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int d = left - right, e = left + 2 * right;
            int mask = Step((int)((uint)left / ((uint)right | 1)));
            return mask + (((((a & mask) ^ (b & mask)) + (c & mask)) ^ (d & mask)) + (e & mask));
        }
    }

    public static int UnsignedRemainderWithThree() =>
        ComputeUnsignedRemainderWithThree(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnsignedRemainderWithThree(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int mask = Step((int)((uint)left % ((uint)right | 1)));
            return mask + (((a & mask) ^ (b & mask)) + (c & mask));
        }
    }

    public static int DecimalDivisorWithFive() =>
        ComputeDecimalDivisorWithFive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeDecimalDivisorWithFive(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int d = left - right, e = left + 2 * right;
            int mask = Step(left / 100_000);
            return mask + (((((a & mask) ^ (b & mask)) + (c & mask)) ^ (d & mask)) + (e & mask));
        }
    }

    public static int HighDivisorWithFive() =>
        ComputeHighDivisorWithFive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeHighDivisorWithFive(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int d = left - right, e = left + 2 * right;
            int mask = Step((int)((uint)left / 0x8000_0007u));
            return mask + (((((a & mask) ^ (b & mask)) + (c & mask)) ^ (d & mask)) + (e & mask));
        }
    }

    public static int RemainderBy31WithThree() =>
        ComputeRemainderBy31WithThree(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRemainderBy31WithThree(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int mask = Step(left % 31);
            return mask + (((a & mask) ^ (b & mask)) + (c & mask));
        }
    }

    public static int WordDivisorWithFive() =>
        ComputeWordDivisorWithFive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordDivisorWithFive(int left, int right)
    {
        unchecked
        {
            int a = left + 3, b = right - 5, c = left ^ right;
            int d = left - right, e = left + 2 * right;
            int mask = Step((int)((uint)left / 65535u));
            return mask + (((((a & mask) ^ (b & mask)) + (c & mask)) ^ (d & mask)) + (e & mask));
        }
    }
}
