/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static unsafe partial class ScalarControlFlowFixture
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Change(ref int x, int delta) => x = unchecked(x + delta);

    public static int ComputeProtectedWord(int left, int right)
    {
        unchecked
        {
            int a = (ushort)left;
            return left > 0 ? Step(a) : right;
        }
    }

    public static int ProtectedWord()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = (ushort)left;
                return left > 0 ? Step(a) : right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedSign(int left, int right)
    {
        unchecked
        {
            int a = (short)left;
            return left > 0 ? Step(a) : right;
        }
    }

    public static int ProtectedSign()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = (short)left;
                return left > 0 ? Step(a) : right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedCall(int left, int right)
    {
        unchecked
        {
            int a = Step(left + right);
            return right < 0 ? a : Step(a);
        }
    }

    public static int ProtectedCall()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = Step(left + right);
                return right < 0 ? a : Step(a);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedFault(int left, int right)
    {
        unchecked
        {
            int a = Divide(left);
            return left < 0 ? left : a + right;
        }
    }

    public static int ProtectedFault()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = Divide(left);
                return left < 0 ? left : a + right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedAssign(int left, int right)
    {
        unchecked
        {
            int a = left;
            if (right < 0) a = Step(left);
            return Divide(right) + a;
        }
    }

    public static int ProtectedAssign()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = left;
                if (right < 0) a = Step(left);
                return Divide(right) + a;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedAddress(int left, int right)
    {
        unchecked
        {
            int a = left;
            Change(ref a, right);
            return a + Divide(right);
        }
    }

    public static int ProtectedAddress()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = left;
                Change(ref a, right);
                return a + Divide(right);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeProtectedLoop(int left, int right)
    {
        unchecked
        {
            int a = left;
            for (int i = 0; i < (right & 3); i++) a = Step(a);
            return Divide(right) + a;
        }
    }

    public static int ProtectedLoop()
    {
        try
        {
            unchecked
            {
                int left = *(int*)0x4000, right = *(int*)0x4004;
                int a = left;
                for (int i = 0; i < (right & 3); i++) a = Step(a);
                return Divide(right) + a;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkCallerSign(int left, int right)
    {
        try
        {
            unchecked
            {
                int a = (short)left;
                return a < 0 ? a + right : a ^ right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeCallerSign(int left, int right) =>
        unchecked(WorkCallerSign(left, right) + (left ^ right));

    public static int CallerSign()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkCallerSign(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkCallerWord(int left, int right)
    {
        try
        {
            unchecked
            {
                int a = (ushort)left;
                return a < 0 ? a + right : a ^ right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeCallerWord(int left, int right) =>
        unchecked(WorkCallerWord(left, right) + (left ^ right));

    public static int CallerWord()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkCallerWord(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkCallerResult(int left, int right)
    {
        try
        {
            unchecked
            {
                int a = left + 3;
                return a < 0 ? a + right : a ^ right;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeCallerResult(int left, int right) =>
        unchecked(WorkCallerResult(left, right) + (left ^ right));

    public static int CallerResult()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkCallerResult(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkCallerTwoCalls(int left, int right)
    {
        try
        {
            unchecked
            {
                int a = Step(left);
                int b = Divide(right);
                return a < 0 ? b : Step(a + right);
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeCallerTwoCalls(int left, int right) =>
        unchecked(WorkCallerTwoCalls(left, right) + (left ^ right));

    public static int CallerTwoCalls()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkCallerTwoCalls(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkCallerPressure(int left, int right)
    {
        try
        {
            unchecked
            {
                int a = (left + 1) ^ (right - 3);
                int b = (left + 14) ^ (right - 12);
                int c = (left + 27) ^ (right - 21);
                int d = (left + 40) ^ (right - 30);
                int e = (left + 53) ^ (right - 39);
                return Step(right) + a + b + c + d + e;
            }
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeCallerPressure(int left, int right) =>
        unchecked(WorkCallerPressure(left, right) + (left ^ right));

    public static int CallerPressure()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkCallerPressure(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkHandlerReads(int left, int right)
    {
        int x = left;
        try
        {
            unchecked
            {
                x = Step(x);
                if (left < 0) x = 7;
                return x + Divide(right);
            }
        }
        catch (DivideByZeroException) { return unchecked(x + 3); }
    }

    public static int ComputeHandlerReads(int left, int right) =>
        unchecked(WorkHandlerReads(left, right) + (left ^ right));

    public static int HandlerReads()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkHandlerReads(left, right) + (left ^ right));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WorkHandlerAddress(int left, int right)
    {
        int x = left;
        try
        {
            unchecked
            {
                x += 13;
                return Divide(right);
            }
        }
        catch (DivideByZeroException) { return Change(ref x, 3); }
    }

    public static int ComputeHandlerAddress(int left, int right) =>
        unchecked(WorkHandlerAddress(left, right) + (left ^ right));

    public static int HandlerAddress()
    {
        int left = *(int*)0x4000, right = *(int*)0x4004;
        return unchecked(WorkHandlerAddress(left, right) + (left ^ right));
    }

    public static int ComputeThreeArms(int left, int right)
    {
        if (left == 3) return Step(right);
        if (right == 5) return left;
        return Step(left);
    }

    public static int ThreeArms()
    {
        try
        {
            int left = *(int*)0x4000, right = *(int*)0x4004;
            if (left == 3) return Step(right);
            if (right == 5) return left;
            return Step(left);
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ComputeThreeArmsSum(int left, int right)
    {
        if (left == 3) return Step(right);
        if (right == 5) return left;
        return Step(unchecked(left + right));
    }

    public static int ThreeArmsSum()
    {
        try
        {
            int left = *(int*)0x4000, right = *(int*)0x4004;
            if (left == 3) return Step(right);
            if (right == 5) return left;
            return Step(unchecked(left + right));
        }
        catch (DivideByZeroException) { return Failure; }
    }
}
