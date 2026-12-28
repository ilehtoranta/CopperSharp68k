/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFrameAddressPushTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(188, 886, 188, 189, 188, 74, 188, 74, "RefPushLocals", 24, 24, 24, 24)]
    [CpuBudget(200, 918, 200, 193, 200, 78, 200, 78, "RefPushReverse", 24, 24, 24, 24)]
    [CpuBudget(160, 784, 160, 166, 160, 67, 160, 67, "RefPushAlias", 24, 24, 24, 24)]
    [CpuBudget(198, 914, 198, 190, 198, 79, 198, 79, "RefPushArgument", 24, 24, 24, 24)]
    [CpuBudget(192, 928, 192, 204, 192, 71, 192, 71, "RefPushMixed", 36, 36, 36, 36)]
    [CpuBudget(218, 1536, 218, 338, 220, 126, 220, 126, "RefPushReuse", 32, 32, 32, 32)]
    public void StackByrefsPreserveOrderAndInitialization(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int saved00, int saved20, int saved40, int saved60)
    {
        string entry = shape["RefPush".Length..];
        var fixture = typeof(FramePushFixture);
        var reference = fixture.GetMethod("Run" + entry)!.CreateDelegate<Func<int, int, int>>();
        using var program = new M68kIntegerTestProgram(fixture, entry, target, M68kPeepholeOptimizationMode.FixedPoint,
            freestanding: true);
        long peak = 0;
        uint state = 0x8345A5FF;
        for (int i = 0; i < 80; i++)
        {
            int a = i switch { 0 => 0, 1 => int.MinValue, 2 => int.MaxValue, _ => (int)state };
            state = unchecked(state * 1664525 + 1013904223);
            int b = i == 0 ? 0 : (int)(state ^ (state >> 7));
            peak = Math.Max(peak, program.Execute(a, b, reference(a, b)));
        }
        var stats = program.Image.AllocationStatistics;
        output.WriteLine($"BENCH {target} {shape} {program.Image.Code.Length} {peak} {stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} {stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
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

public static unsafe class FramePushFixture
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Fold(int x, int y, ref int a, ref int b, ref int c, ref int d, ref int e)
    {
        unchecked
        {
            a += x ^ y;
            b += x ^ a;
            c += x ^ b;
            d += x ^ c;
            e += x ^ d;
            return a ^ b ^ c ^ d ^ e;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Mix(int x, int y, int z, int w, int carry, ref int a, ref int b, ref int c, ref int d)
    {
        unchecked
        {
            a += x ^ z;
            b += y ^ a;
            c += w ^ b;
            d += carry ^ c;
            return a ^ b ^ c ^ d;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunLocals(int x, int y)
    {
        int a = x, b = y, c = x ^ y, d = x + 1, e = 0;
        int result = Fold(x, y, ref a, ref b, ref c, ref d, ref e);
        return result ^ (a + b + c + d + e);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunReverse(int x, int y)
    {
        int a = x, b = y, c = x ^ y, d = x + 1, e = x - y;
        int result = Fold(y, x, ref e, ref d, ref c, ref b, ref a);
        return result + (a ^ (b + c) ^ (d + e));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunAlias(int x, int y)
    {
        int a = x - y, b = x + y;
        int result = Fold(x, y, ref a, ref b, ref a, ref b, ref a);
        return result ^ (a + b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunArgument(int x, int y)
    {
        int a = x, b = y, c = x - y, d = x + 7;
        int result = Fold(x, y, ref a, ref b, ref c, ref d, ref x);
        return result + x + (a ^ b ^ c ^ d);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunMixed(int x, int y)
    {
        int a = x, b = y, c = 0;
        int result = Mix(x, y, x ^ y, x + 1, y - 1, ref a, ref b, ref c, ref y);
        return result ^ (a + b + c + y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int RunReuse(int x, int y)
    {
        int a = x, b = y, c = 0, d = 0, e = 0;
        int first = Fold(x, y, ref a, ref b, ref c, ref d, ref e);
        int next = Fold(y, x, ref e, ref a, ref b, ref c, ref d);
        return (first + next) ^ (a + b + c + d + e);
    }

    public static int Locals() => RunLocals(*(int*)0x4000, *(int*)0x4004);
    public static int Reverse() => RunReverse(*(int*)0x4000, *(int*)0x4004);
    public static int Alias() => RunAlias(*(int*)0x4000, *(int*)0x4004);
    public static int Argument() => RunArgument(*(int*)0x4000, *(int*)0x4004);
    public static int Mixed() => RunMixed(*(int*)0x4000, *(int*)0x4004);
    public static int Reuse() => RunReuse(*(int*)0x4000, *(int*)0x4004);
}
