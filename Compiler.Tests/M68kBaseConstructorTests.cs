/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kBaseConstructorTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(2416, 6348, 2488, 1295, 2384, 430, 2384, 430, "Basic", 176, 168, 168, 168)]
    [CpuBudget(2512, 6584, 2584, 1351, 2480, 449, 2480, 449, "ChildCall", 188, 180, 180, 180)]
    [CpuBudget(2580, 13632, 2652, 2788, 2548, 945, 2548, 945, "Reference", 180, 172, 172, 172)]
    [CpuBudget(2328, 6088, 2392, 1238, 2296, 408, 2296, 408, "ObjectAllocation", 172, 164, 164, 164)]
    [CpuBudget(2408, 6164, 2480, 1257, 2376, 413, 2376, 413, "EmptyBody", 176, 168, 168, 168)]
    public void DirectBaseCallsPreserveAllocationAndFieldWrites(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string entry, int saved00, int saved20, int saved40, int saved60)
    {
        using var program = new M68kIntegerTestProgram(typeof(BaseConstructorFixture), entry, target,
            M68kPeepholeOptimizationMode.FixedPoint, exceptionMode: M68kExceptionMode.Yolo, collectOnAllocation: true);
        long peak = 0;
        foreach (int a in new[] { 0, 1, -1, 0x7FFF, int.MaxValue, int.MinValue, 0x12345678 })
        foreach (int b in new[] { 0, -1, int.MinValue, 0x12555555 })
        {
            int expected = entry switch
            {
                "Basic" => unchecked(a - b),
                "ChildCall" => unchecked(a + (a ^ b) - b),
                "Reference" => a ^ b,
                "ObjectAllocation" => a,
                "EmptyBody" => b,
                _ => throw new ArgumentOutOfRangeException(nameof(entry))
            };
            peak = Math.Max(peak, program.Execute(a, b, expected));
        }
        var stats = program.Image.AllocationStatistics;
        output.WriteLine($"BENCH {target} BaseCtor{entry} {program.Image.Code.Length} {peak} {stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} {stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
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

public static unsafe class BaseConstructorFixture
{
    private class Pair
    {
        public int A, B;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Pair(int a, int b) { A = a; B = b; }
    }

    private sealed class Child : Pair
    {
        public int C;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Child(int a, int b) : base(a, b) { C = a ^ b; }
    }

    private sealed class Node
    {
        public Pair Value;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Node(Pair item) { Value = item; }
    }

    private sealed class Empty
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public Empty() { }
    }

    public static int Basic() => DoBasic(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DoBasic(int a, int b)
    {
        var p = new Pair(a, b);
        return p.A - p.B;
    }

    public static int ChildCall() => DoChildCall(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DoChildCall(int a, int b)
    {
        var p = new Child(a, b);
        return p.A + p.C - p.B;
    }

    public static int Reference() => DoReference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DoReference(int a, int b)
    {
        var n = new Node(new Pair(a, b));
        return n.Value.A ^ n.Value.B;
    }

    public static int ObjectAllocation() => DoObjectAllocation(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DoObjectAllocation(int a, int b)
    {
        object p = new object();
        return p == null ? b : a;
    }

    public static int EmptyBody() => DoEmptyBody(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DoEmptyBody(int a, int b)
    {
        var p = new Empty();
        return p == null ? a : b;
    }
}
