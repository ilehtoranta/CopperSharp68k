/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static unsafe partial class ScalarControlFlowFixture
{
    internal const int Failure = unchecked((int)0xDEAD42EF);
    private static volatile int _seen;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Probe(int y) => 4537u / (uint)y;

    public static int DeadSum()
    {
        try { return ComputeDeadSum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeDeadSum(int left, int right)
    {
        unchecked
        {
            int sum = left;
            for (int i = 0; i < (sbyte)right; i++) sum += right;
            return left;
        }
    }

    public static int DeadUntilEqual()
    {
        try { return ComputeDeadUntilEqual(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeDeadUntilEqual(int left, int right)
    {
        unchecked
        {
            int sum = left;
            for (int i = 0; i != (byte)right; i++) sum += right;
            return left;
        }
    }

    public static int DeadStride()
    {
        try { return ComputeDeadStride(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeDeadStride(int left, int right)
    {
        unchecked
        {
            int sum = left;
            for (int i = 0; i < (sbyte)right; i += 2) sum += i;
            return 42;
        }
    }

    public static int StridePastLimit()
    {
        try { return ComputeStridePastLimit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeStridePastLimit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            for (; i < 32; i += 3) { }
            return i;
        }
    }

    public static int LastDescending()
    {
        try { return ComputeLastDescending(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastDescending(int left, int right)
    {
        unchecked
        {
            int last = left;
            for (int i = 13; i > 0; i--) last = i;
            return last;
        }
    }

    public static int SignedExit()
    {
        try { return ComputeSignedExit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeSignedExit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            for (; i < (sbyte)right; i++) { }
            return i;
        }
    }

    public static int NonnegativeExit()
    {
        try { return ComputeNonnegativeExit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNonnegativeExit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            for (; i < (right & 31); i++) { }
            return i;
        }
    }

    public static int LastSigned()
    {
        try { return ComputeLastSigned(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastSigned(int left, int right)
    {
        unchecked
        {
            int last = left;
            for (int i = 0; i < (sbyte)right; i++) last = i;
            return last;
        }
    }

    public static int LastBeforeEqual()
    {
        try { return ComputeLastBeforeEqual(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastBeforeEqual(int left, int right)
    {
        unchecked
        {
            int last = left;
            for (int i = 0; i != (byte)right; i++) last = i;
            return last;
        }
    }

    public static int LastBeforeZero()
    {
        try { return ComputeLastBeforeZero(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastBeforeZero(int left, int right)
    {
        unchecked
        {
            int last = left;
            for (int i = (sbyte)right; i > 0; i--) last = i;
            return last;
        }
    }

    public static int LastUnsigned()
    {
        try { return ComputeLastUnsigned(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastUnsigned(int left, int right)
    {
        unchecked
        {
            int last = left;
            for (uint i = 0; i < (uint)(right & 63); i++) last = (int)i;
            return last;
        }
    }

    public static int SignedMinimum()
    {
        try { return ComputeSignedMinimum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeSignedMinimum(int left, int right)
    {
        unchecked
        {
            int i = int.MinValue + 13;
            for (; i > int.MinValue; i--) { }
            return i;
        }
    }

    public static int SignedMaximum()
    {
        try { return ComputeSignedMaximum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeSignedMaximum(int left, int right)
    {
        unchecked
        {
            int i = int.MaxValue - 12;
            for (; i < int.MaxValue; i++) { }
            return i;
        }
    }

    public static int UnsignedMaximum()
    {
        try { return ComputeUnsignedMaximum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeUnsignedMaximum(int left, int right)
    {
        unchecked
        {
            int last = left;
            uint i = 0xfffffff0;
            for (; i < uint.MaxValue; i++) last = (int)i;
            return last;
        }
    }

    public static int LastUnsignedStride()
    {
        try { return ComputeLastUnsignedStride(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLastUnsignedStride(int left, int right)
    {
        unchecked
        {
            int last = left;
            uint i = 120;
            for (; i > 12; i -= 5) last = (int)i;
            return last;
        }
    }

    public static int AlwaysEmpty()
    {
        try { return ComputeAlwaysEmpty(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeAlwaysEmpty(int left, int right)
    {
        unchecked
        {
            int last = left;
            int i = -11;
            for (; i > 11; i--) last = i;
            return last;
        }
    }

    public static int UnsignedLowerBound()
    {
        try { return ComputeUnsignedLowerBound(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeUnsignedLowerBound(int left, int right)
    {
        unchecked
        {
            int last = left;
            uint i = 13;
            for (; i < (uint)(byte)right; i++) last = (int)i;
            return last;
        }
    }

    public static int UnsignedUpperBound()
    {
        try { return ComputeUnsignedUpperBound(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeUnsignedUpperBound(int left, int right)
    {
        unchecked
        {
            int last = left;
            uint i = 240;
            for (; i > (uint)(byte)right; i--) last = (int)i;
            return last;
        }
    }

    public static int SignedVariableBounds()
    {
        try { return ComputeSignedVariableBounds(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeSignedVariableBounds(int left, int right)
    {
        unchecked
        {
            int last = left;
            int i = (sbyte)left;
            for (; i < (sbyte)right; i++) last = i;
            return last;
        }
    }

    public static int UnsignedVariableBounds()
    {
        try { return ComputeUnsignedVariableBounds(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeUnsignedVariableBounds(int left, int right)
    {
        unchecked
        {
            int last = left;
            uint i = (byte)left;
            for (; i > (uint)(byte)right; i--) last = (int)i;
            return last;
        }
    }

    public static int LiveAccumulator()
    {
        try { return ComputeLiveAccumulator(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLiveAccumulator(int left, int right)
    {
        unchecked
        {
            int x = left;
            for (int i = 0; i < (sbyte)right; i++) x ^= i & left;
            return x;
        }
    }

    public static int BothValuesLive()
    {
        try { return ComputeBothValuesLive(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeBothValuesLive(int left, int right)
    {
        unchecked
        {
            int last = left;
            int i = -16;
            for (; i < (sbyte)right; i++) last = i;
            return last + i;
        }
    }

    public static int CallInBody()
    {
        try { return ComputeCallInBody(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeCallInBody(int left, int right)
    {
        unchecked
        {
            for (int i = 0; i < 5; i++) _ = Probe(right + i);
            return 42;
        }
    }

    public static int TrapInBody()
    {
        try { return ComputeTrapInBody(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeTrapInBody(int left, int right)
    {
        unchecked
        {
            for (int i = 0; i < 5; i++) _ = (uint)left / (uint)(right + i);
            return 42;
        }
    }

    public static int EarlyReturn()
    {
        try { return ComputeEarlyReturn(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeEarlyReturn(int left, int right)
    {
        unchecked
        {
            for (int i = 0; i < 5; i++)
                if (i == right) return i;
            return 7;
        }
    }

    public static int DependentLimit()
    {
        try { return ComputeDependentLimit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeDependentLimit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            while (i < 15 - i) i++;
            return i;
        }
    }

    public static int ChangingLimit()
    {
        try { return ComputeChangingLimit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeChangingLimit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            while (i < (right & 63))
            {
                right--;
                i++;
            }
            return i;
        }
    }

    public static int ThrowingLimit()
    {
        try { return ComputeThrowingLimit(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeThrowingLimit(int left, int right)
    {
        unchecked
        {
            int i = 0;
            for (; i < (int)(32u / (uint)right); i++) { }
            return left;
        }
    }

    public static int ByteRecurrence()
    {
        try { return ComputeByteRecurrence(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeByteRecurrence(int left, int right)
    {
        unchecked
        {
            byte i = (byte)(left & 15);
            while (i < ((byte)right & 127)) i += 3;
            return i;
        }
    }

    public static int VolatileStore()
    {
        try { return ComputeVolatileStore(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeVolatileStore(int left, int right)
    {
        unchecked
        {
            _seen = left;
            int i = 0;
            while (i < (right & 31))
            {
                _seen += i;
                i++;
            }
            return _seen;
        }
    }

    public static int VariableStride()
    {
        try { return ComputeVariableStride(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeVariableStride(int left, int right)
    {
        unchecked
        {
            int last = left;
            int i = (sbyte)left;
            for (; i < (sbyte)right; i += 4) last = i;
            return last;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Read(int v) => unchecked(v + 13);

    public static int NegativeArgument()
    {
        try { return ComputeNegativeArgument(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeArgument(int left, int right)
    {
        unchecked
        {
            int a = left;
            if (a < 0) return right;
            return 42;
        }
    }

    public static int NonnegativeWord()
    {
        try { return ComputeNonnegativeWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNonnegativeWord(int left, int right)
    {
        unchecked
        {
            int a = (short)left;
            if (a >= 0) return right;
            return 42;
        }
    }

    public static int PositiveXor()
    {
        try { return ComputePositiveXor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputePositiveXor(int left, int right)
    {
        unchecked
        {
            int a = left ^ right;
            if (a > 0) return right;
            return 42;
        }
    }

    public static int NonpositiveMask()
    {
        try { return ComputeNonpositiveMask(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNonpositiveMask(int left, int right)
    {
        unchecked
        {
            int a = left & right;
            if (a <= 0) return right;
            return 42;
        }
    }

    public static int ZeroBeforeArgument()
    {
        try { return ComputeZeroBeforeArgument(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeZeroBeforeArgument(int left, int right)
    {
        unchecked
        {
            int a = left;
            if (0 >= a) return right;
            return 42;
        }
    }

    public static int ZeroBeforeSecond()
    {
        try { return ComputeZeroBeforeSecond(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeZeroBeforeSecond(int left, int right)
    {
        unchecked
        {
            int a = right;
            if (0 < a) return right;
            return 42;
        }
    }

    public static int NegativeProduct()
    {
        try { return ComputeNegativeProduct(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeProduct(int left, int right)
    {
        unchecked
        {
            int a = (short)left * (short)right;
            if (a < 0) return right;
            return 42;
        }
    }

    public static int NegativeSum()
    {
        try { return ComputeNegativeSum(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeSum(int left, int right)
    {
        unchecked
        {
            int a = left + right;
            if (a < 0) return right;
            return 42;
        }
    }

    public static int ZeroBeforeDifference()
    {
        try { return ComputeZeroBeforeDifference(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeZeroBeforeDifference(int left, int right)
    {
        unchecked
        {
            int a = right - left;
            if (0 >= a) return right;
            return 42;
        }
    }

    public static int NonnegativeNegation()
    {
        try { return ComputeNonnegativeNegation(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNonnegativeNegation(int left, int right)
    {
        unchecked
        {
            int a = -left;
            if (a >= 0) return right;
            return 42;
        }
    }

    public static int LiveOnBothPaths()
    {
        try { return ComputeLiveOnBothPaths(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeLiveOnBothPaths(int left, int right)
    {
        unchecked
        {
            int a = left ^ right;
            if (a <= 0) return a + left;
            return a ^ right;
        }
    }

    public static int NegativeShift()
    {
        try { return ComputeNegativeShift(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeShift(int left, int right)
    {
        unchecked
        {
            int a = left << right;
            if (a < 0) return right;
            return 42;
        }
    }

    public static int NegativeCall()
    {
        try { return ComputeNegativeCall(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeCall(int left, int right)
    {
        unchecked
        {
            int a = Read(left + right);
            if (a < 0) return right;
            return 42;
        }
    }

    public static int NegativeResultLive()
    {
        try { return ComputeNegativeResultLive(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeNegativeResultLive(int left, int right)
    {
        unchecked
        {
            int a = left + right;
            if (a < 0) return a;
            return left;
        }
    }

    public static int GuardedDivision()
    {
        try { return ComputeGuardedDivision(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeGuardedDivision(int left, int right)
    {
        unchecked
        {
            int a = left ^ right;
            if (a > 0) return a;
            return (int)((uint)left / (uint)right);
        }
    }

    public static int CallWithinLoop()
    {
        try { return ComputeCallWithinLoop(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeCallWithinLoop(int left, int right)
    {
        unchecked
        {
            int x = left, y = right;
            for (int i = 0; i < 3; i++)
            {
                int a = Read(x + y);
                if (a > 0) x += y;
                else y += a;
            }
            return x ^ y;
        }
    }

    public static int SeveralInputsLive()
    {
        try { return ComputeSeveralInputsLive(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ComputeSeveralInputsLive(int left, int right)
    {
        unchecked
        {
            int x = left + right, y = left - right, z = left | right, w = left & right;
            int a = (x - y) ^ (z - w);
            if (a <= 0) return w + z * y - a;
            return x + y * z + x * a;
        }
    }
}
