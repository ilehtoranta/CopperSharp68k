/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Xunit.Abstractions;
using Fixture = CopperSharp.Compiler.Tests.ScalarControlFlowFixture;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kScalarControlFlowTests(ITestOutputHelper output)
{
    private readonly record struct Cost(int Bytes, int Normal, int Negative, int Wide, int Zero,
        int Saved = 0, int Spills = 0, int Reloads = 0, int Frame = 0);

    public static IEnumerable<object[]> Cases()
    {
        (string Name, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(Fixture.DeadSum),
                new(12, 52, 52, 52, 52), new(12, 11, 11, 11, 11), new(12, 4, 4, 4, 4), new(12, 4, 4, 4, 4)),
            (nameof(Fixture.DeadUntilEqual),
                new(12, 52, 52, 52, 52), new(12, 11, 11, 11, 11), new(12, 4, 4, 4, 4), new(12, 4, 4, 4, 4)),
            (nameof(Fixture.DeadStride),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.StridePastLimit),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.LastDescending),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.SignedExit),
                new(34, 142, 140, 142, 140, 4), new(32, 33, 33, 33, 33, 4), new(32, 14, 13, 14, 13, 4), new(32, 14, 13, 14, 13, 4)),
            (nameof(Fixture.NonnegativeExit),
                new(16, 64, 64, 64, 64), new(16, 13, 13, 13, 13), new(16, 6, 6, 6, 6), new(16, 6, 6, 6, 6)),
            (nameof(Fixture.LastSigned),
                new(22, 80, 70, 80, 70), new(20, 17, 16, 17, 16), new(20, 8, 6, 8, 6), new(20, 8, 6, 8, 6)),
            (nameof(Fixture.LastBeforeEqual),
                new(24, 88, 88, 88, 78), new(24, 18, 18, 18, 17), new(24, 8, 8, 8, 6), new(24, 8, 8, 8, 6)),
            (nameof(Fixture.LastBeforeZero),
                new(30, 134, 132, 134, 132, 4), new(28, 31, 31, 31, 31, 4), new(28, 12, 11, 12, 11, 4), new(28, 12, 11, 12, 11, 4)),
            (nameof(Fixture.LastUnsigned),
                new(26, 92, 92, 92, 82), new(26, 19, 19, 19, 18), new(26, 11, 11, 11, 9), new(26, 11, 11, 11, 9)),
            (nameof(Fixture.SignedMinimum),
                new(18, 64, 64, 64, 64), new(18, 14, 14, 14, 14), new(18, 5, 5, 5, 5), new(18, 5, 5, 5, 5)),
            (nameof(Fixture.SignedMaximum),
                new(18, 64, 64, 64, 64), new(18, 14, 14, 14, 14), new(18, 5, 5, 5, 5), new(18, 5, 5, 5, 5)),
            (nameof(Fixture.UnsignedMaximum),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.LastUnsignedStride),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.AlwaysEmpty),
                new(12, 52, 52, 52, 52), new(12, 11, 11, 11, 11), new(12, 4, 4, 4, 4), new(12, 4, 4, 4, 4)),
            (nameof(Fixture.UnsignedLowerBound),
                new(32, 96, 106, 96, 96), new(32, 21, 22, 21, 21), new(32, 10, 12, 10, 10), new(32, 10, 12, 10, 10)),
            (nameof(Fixture.UnsignedUpperBound),
                new(34, 110, 100, 110, 110), new(34, 23, 22, 23, 23), new(36, 12, 10, 12, 12), new(36, 12, 10, 12, 12)),
            (nameof(Fixture.SignedVariableBounds),
                new(32, 102, 92, 102, 92), new(28, 22, 21, 22, 21), new(28, 12, 10, 12, 10), new(28, 12, 10, 12, 10)),
            (nameof(Fixture.UnsignedVariableBounds),
                new(36, 108, 108, 118, 108), new(36, 23, 23, 24, 23), new(36, 10, 10, 12, 10), new(36, 10, 10, 12, 10)),
            (nameof(Fixture.LiveAccumulator),
                new(50, 1026, 194, 322, 194, 12), new(48, 220, 51, 77, 51, 12), new(48, 132, 15, 33, 15, 12), new(48, 132, 15, 33, 15, 12)),
            (nameof(Fixture.BothValuesLive),
                new(46, 1554, 882, 1026, 930, 4), new(46, 358, 204, 237, 215, 4), new(44, 220, 122, 143, 129, 4), new(44, 220, 122, 143, 129, 4)),
            (nameof(Fixture.CallInBody),
                new(504, 1500, 1354, 1482, 1222, 8), new(492, 359, 341, 359, 277, 8), new(494, 79, 118, 79, 105, 8), new(494, 79, 118, 79, 105, 8)),
            (nameof(Fixture.TrapInBody),
                new(494, 1568, 1730, 8638, 934, 24), new(454, 318, 256, 318, 203, 12), new(452, 65, 87, 65, 77, 12), new(452, 65, 87, 65, 77, 12)),
            (nameof(Fixture.EarlyReturn),
                new(54, 368, 368, 272, 196, 8), new(58, 87, 87, 64, 46, 8), new(54, 41, 41, 28, 18, 8), new(54, 41, 41, 28, 18, 8)),
            (nameof(Fixture.DependentLimit),
                new(38, 502, 502, 502, 502, 4), new(40, 108, 108, 108, 108, 4), new(38, 63, 63, 63, 63, 4), new(38, 63, 63, 63, 63, 4)),
            (nameof(Fixture.ChangingLimit),
                new(46, 542, 1842, 230, 178, 8), new(48, 112, 362, 52, 42, 8), new(46, 65, 240, 23, 16, 8), new(46, 65, 240, 23, 16, 8)),
            (nameof(Fixture.ThrowingLimit),
                new(454, 794, 204, 3874, 822, 8), new(450, 198, 98, 898, 201, 16), new(444, 35, 19, 147, 73, 16), new(444, 35, 19, 147, 73, 16)),
            (nameof(Fixture.ByteRecurrence),
                new(56, 326, 2458, 222, 222, 12), new(60, 83, 575, 59, 59, 12), new(58, 41, 410, 23, 23, 12), new(58, 41, 410, 23, 23, 12)),
            (nameof(Fixture.VolatileStore),
                new(96, 1660, 3604, 472, 256, 4), new(96, 385, 835, 110, 60, 4), new(96, 192, 426, 49, 23, 4), new(96, 192, 426, 49, 23, 4)),
            (nameof(Fixture.VariableStride),
                new(48, 258, 162, 210, 162, 4), new(44, 60, 38, 49, 38, 4), new(44, 31, 17, 24, 17, 4), new(44, 31, 17, 24, 17, 4)),
            (nameof(Fixture.NegativeArgument),
                new(22, 70, 68, 70, 70), new(22, 16, 15, 16, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.NonnegativeWord),
                new(22, 68, 70, 70, 68, 4), new(22, 16, 17, 17, 16, 4), new(22, 7, 7, 7, 7, 4), new(22, 7, 7, 7, 7, 4)),
            (nameof(Fixture.PositiveXor),
                new(22, 72, 72, 72, 74), new(22, 15, 15, 15, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.NonpositiveMask),
                new(22, 74, 72, 74, 72), new(22, 16, 15, 16, 15), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.ZeroBeforeArgument),
                new(22, 70, 68, 70, 68), new(22, 16, 15, 16, 15), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.ZeroBeforeSecond),
                new(22, 68, 70, 68, 70), new(22, 15, 16, 15, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.NegativeProduct),
                new(40, 186, 180, 180, 178, 4), new(38, 55, 55, 54, 55, 4), new(38, 14, 14, 14, 14, 4), new(38, 14, 14, 14, 14, 4)),
            (nameof(Fixture.NegativeSum),
                new(22, 74, 72, 72, 74), new(22, 16, 15, 15, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.ZeroBeforeDifference),
                new(28, 88, 88, 86, 86), new(28, 19, 19, 18, 18), new(28, 10, 10, 10, 10), new(28, 10, 10, 10, 10)),
            (nameof(Fixture.NonnegativeNegation),
                new(22, 72, 70, 72, 70), new(22, 16, 15, 16, 15), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.LiveOnBothPaths),
                new(36, 144, 144, 144, 142, 4), new(36, 32, 32, 32, 31, 4), new(36, 13, 13, 13, 13, 4), new(36, 13, 13, 13, 13, 4)),
            (nameof(Fixture.NegativeShift),
                new(40, 174, 210, 150, 148, 4), new(40, 37, 37, 36, 37, 4), new(40, 14, 14, 14, 14, 4), new(40, 14, 14, 14, 14, 4)),
            (nameof(Fixture.NegativeCall),
                new(46, 190, 188, 188, 190, 4), new(46, 43, 42, 42, 43, 4), new(46, 18, 18, 18, 18, 4), new(46, 18, 18, 18, 18, 4)),
            (nameof(Fixture.NegativeResultLive),
                new(22, 78, 72, 72, 78), new(22, 17, 15, 15, 17), new(22, 8, 7, 7, 8), new(22, 8, 7, 7, 8)),
            (nameof(Fixture.GuardedDivision),
                new(482, 210, 210, 210, 888, 20), new(432, 30, 30, 30, 184, 4), new(432, 12, 12, 12, 73, 4), new(432, 12, 12, 12, 73, 4)),
            (nameof(Fixture.CallWithinLoop),
                new(68, 528, 564, 552, 528, 12), new(80, 127, 136, 133, 127, 12), new(72, 56, 59, 58, 56, 12), new(72, 56, 59, 58, 56, 12)),
            (nameof(Fixture.SeveralInputsLive),
                new(146, 648, 480, 748, 440, 16), new(90, 108, 83, 108, 83, 12), new(90, 31, 28, 31, 28, 12), new(90, 31, 28, 31, 28, 12)),
            (nameof(Fixture.ReuseStackValue),
                new(16, 62, 68, 62, 68), new(16, 14, 14, 14, 14), new(16, 5, 6, 5, 6), new(16, 5, 6, 5, 6)),
            (nameof(Fixture.ReuseStackValueForCall),
                new(24, 60, 88, 60, 60), new(28, 13, 21, 13, 13), new(28, 5, 10, 5, 5), new(28, 5, 10, 5, 5)),
            (nameof(Fixture.SafeCall),
                new(14, 60, 60, 60, 60), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.SafeSecondArgument),
                new(12, 56, 56, 56, 56), new(12, 11, 11, 11, 11), new(12, 4, 4, 4, 4), new(12, 4, 4, 4, 4)),
            (nameof(Fixture.SharedReturn),
                new(24, 60, 84, 60, 60), new(24, 13, 19, 13, 13), new(24, 5, 8, 5, 5), new(24, 5, 8, 5, 5)),
            (nameof(Fixture.EarlyEquality),
                new(24, 86, 86, 86, 62), new(24, 19, 19, 19, 13), new(24, 8, 8, 8, 5), new(24, 8, 8, 8, 5)),
            (nameof(Fixture.ThrowingCall),
                new(408, 270, 136, 272, 620), new(396, 66, 66, 66, 144), new(396, 11, 11, 11, 59), new(396, 11, 11, 11, 59)),
            (nameof(Fixture.StackArguments),
                new(78, 366, 366, 366, 366, 20), new(78, 80, 80, 80, 80, 20), new(78, 29, 29, 29, 29, 20), new(78, 29, 29, 29, 29, 20)),
            (nameof(Fixture.TransitiveCall),
                new(22, 136, 136, 136, 136), new(22, 30, 30, 30, 30), new(22, 10, 10, 10, 10), new(22, 10, 10, 10, 10)),
            (nameof(Fixture.MultipleReturns),
                new(30, 92, 92, 72, 62), new(36, 24, 24, 17, 14), new(36, 11, 11, 7, 6), new(36, 11, 11, 7, 6)),
            (nameof(Fixture.GuardedStackArguments),
                new(92, 394, 394, 394, 88, 20), new(92, 86, 86, 86, 20, 20), new(92, 34, 34, 34, 9, 20), new(92, 34, 34, 34, 9, 20)),
            (nameof(Fixture.ProtectedWord),
                new(34, 104, 64, 104, 64), new(36, 25, 16, 25, 16), new(36, 11, 7, 11, 7), new(36, 11, 7, 11, 7)),
            (nameof(Fixture.ProtectedSign),
                new(30, 92, 64, 92, 64), new(32, 24, 16, 24, 16), new(32, 11, 7, 11, 7), new(32, 11, 7, 11, 7)),
            (nameof(Fixture.ProtectedCall),
                new(26, 128, 118, 128, 128), new(26, 28, 26, 28, 28), new(26, 12, 11, 12, 12), new(26, 12, 11, 12, 12)),
            (nameof(Fixture.ProtectedFault),
                new(422, 304, 168, 168, 624), new(410, 73, 75, 73, 145), new(410, 17, 16, 17, 60), new(410, 17, 16, 17, 60)),
            (nameof(Fixture.ProtectedAssign),
                new(504, 400, 346, 402, 882), new(496, 95, 111, 95, 207), new(496, 24, 31, 24, 82), new(496, 24, 31, 24, 82)),
            (nameof(Fixture.ProtectedAddress),
                new(504, 492, 358, 494, 994), new(498, 113, 113, 113, 229), new(498, 30, 30, 30, 90), new(498, 30, 30, 30, 90)),
            (nameof(Fixture.ProtectedLoop),
                new(530, 644, 842, 812, 960), new(526, 144, 212, 178, 222), new(522, 45, 73, 59, 89), new(522, 45, 73, 59, 89)),
            (nameof(Fixture.CallerSign),
                new(44, 170, 182, 182, 170), new(46, 37, 41, 41, 37), new(46, 18, 19, 19, 18), new(46, 18, 19, 19, 18)),
            (nameof(Fixture.CallerWord),
                new(48, 182, 182, 182, 182), new(50, 38, 38, 38, 38), new(50, 18, 18, 18, 18), new(50, 18, 18, 18, 18)),
            (nameof(Fixture.CallerResult),
                new(42, 166, 178, 178, 166, 4), new(42, 35, 39, 39, 35, 4), new(42, 17, 18, 18, 17, 4), new(42, 17, 18, 18, 17, 4)),
            (nameof(Fixture.CallerTwoCalls),
                new(582, 536, 372, 508, 1166, 4), new(570, 120, 115, 115, 271, 4), new(570, 38, 34, 34, 108, 4), new(570, 38, 34, 34, 108, 4)),
            (nameof(Fixture.CallerPressure),
                new(164, 604, 604, 604, 604, 8), new(166, 120, 120, 120, 120, 8), new(166, 66, 66, 66, 66, 8), new(166, 66, 66, 66, 66, 8)),
            (nameof(Fixture.HandlerReads),
                new(578, 548, 432, 550, 1244, 8), new(568, 122, 125, 122, 283, 8), new(566, 37, 39, 37, 113, 8), new(566, 37, 39, 37, 113, 8)),
            (nameof(Fixture.HandlerAddress),
                new(558, 434, 300, 436, 1160, 4), new(546, 97, 97, 97, 262, 4), new(546, 27, 27, 27, 105, 4), new(546, 27, 27, 27, 105, 4)),
            (nameof(Fixture.ThreeArms),
                new(38, 108, 108, 108, 108), new(44, 27, 27, 27, 27), new(54, 14, 14, 14, 14), new(54, 14, 14, 14, 14)),
            (nameof(Fixture.ThreeArmsSum),
                new(42, 118, 118, 118, 118), new(46, 28, 28, 28, 28), new(54, 14, 14, 14, 14), new(54, 14, 14, 14, 14)),
        ];
        foreach (var (name, m00, m20, m40, m60) in cases)
        {
            yield return Row(name, M68kCpuTarget.M68000, m00);
            yield return Row(name, M68kCpuTarget.M68020, m20);
            yield return Row(name, M68kCpuTarget.M68040, m40);
            yield return Row(name, M68kCpuTarget.M68060, m60);
        }
        static object[] Row(string name, M68kCpuTarget cpu, Cost cost) =>
            [name, cpu, cost.Bytes, cost.Normal, cost.Negative, cost.Wide, cost.Zero,
                cost.Saved, cost.Spills, cost.Reloads, cost.Frame];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void PreserveBranchesAndLoopResults(string name, M68kCpuTarget target, int bytes, int normal, int negative,
        int wide, int zero, int saved, int spills, int reloads, int frame)
    {
        using var program = new M68kIntegerTestProgram(typeof(Fixture), name, target);
        M68kBudgetChecks.AssertAllocation(program.Image, saved, spills, frame, reloads);
        Assert.InRange(program.Image.Code.Length, 1, bytes);

        var compute = typeof(Fixture).GetMethod("Compute" + name)!.CreateDelegate<Func<int, int, int>>();
        long ordinary = Check(7, 13);
        long descending = Check(-32768, -1);
        long high = Check(int.MaxValue, 2);
        long empty = Check(0, 0);
        output.WriteLine($"BENCH {target} ScalarFlow{name} {program.Image.Code.Length} {ordinary} {descending} {high} {empty}");
        Assert.InRange(ordinary, 1, normal);
        Assert.InRange(descending, 1, negative);
        Assert.InRange(high, 1, wide);
        Assert.InRange(empty, 1, zero);

        int[] values = [int.MinValue, -32768, -129, -128, -16, -4, -1, 0, 1, 2, 3, 5,
            12, 13, 14, 127, 128, 239, 240, 241, 255, 256, int.MaxValue];
        foreach (int left in values)
            foreach (int right in values)
                Check(left, right);

        long Check(int left, int right)
        {
            int expected;
            try { expected = compute(left, right); }
            catch (DivideByZeroException) { expected = Fixture.Failure; }
            return program.Execute(left, right, expected);
        }
    }
}
