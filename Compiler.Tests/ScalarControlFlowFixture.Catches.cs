/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static unsafe partial class ScalarControlFlowFixture
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Step(int x) => unchecked(x + 3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Divide(int x) => (int)(395u / (uint)x);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Twice(int x) => Step(Step(x));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Accumulate(int a, int b, int c, int d, int e, int f, int g) =>
        unchecked((a ^ b) + (c ^ d) + (e ^ f) + g);

    public static int ComputeReuseStackValue(int left, int right) => unchecked(left > 0 ? right : left ^ right);

    public static int ReuseStackValue()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return left > 0 ? right : left ^ right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeReuseStackValueForCall(int left, int right) => unchecked(left < 0 ? Step(left + right) : right);

    public static int ReuseStackValueForCall()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return left < 0 ? Step(left + right) : right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeSafeCall(int left, int right) => unchecked(Step(left));

    public static int SafeCall()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return Step(left);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeSafeSecondArgument(int left, int right) => unchecked(Step(right));

    public static int SafeSecondArgument()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return Step(right);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeSharedReturn(int left, int right) => unchecked(left < 0 ? Step(left) : right);

    public static int SharedReturn()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return left < 0 ? Step(left) : right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeEarlyEquality(int left, int right) => unchecked(left == right ? right : Step(left));

    public static int EarlyEquality()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                if (left == right) return right;
                return Step(left);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeThrowingCall(int left, int right) => unchecked(Divide(right));

    public static int ThrowingCall()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return Divide(right);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeStackArguments(int left, int right) => unchecked(Accumulate(left, right, 3, 4, 5, 6, 7));

    public static int StackArguments()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return Accumulate(left, right, 3, 4, 5, 6, 7);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeGuardedStackArguments(int left, int right) =>
        unchecked((left == 0 ? 13 : Accumulate(left, right, 3, 4, 5, 6, 7)) + 1);

    public static int GuardedStackArguments()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int value = left == 0 ? 13 : Accumulate(left, right, 3, 4, 5, 6, 7);
                return value + 1;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeTransitiveCall(int left, int right) => unchecked(Twice(right));

    public static int TransitiveCall()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                return Twice(right);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeMultipleReturns(int left, int right) => unchecked(left == right ? 42 : left > right ? 13 : Step(left));

    public static int MultipleReturns()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                if (left == right) return 42;
                if (left > right) return 13;
                return Step(left);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }
}
