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
                new(46, 144, 140, 144, 140), new(48, 32, 29, 32, 29), new(48, 13, 13, 13, 13), new(48, 13, 13, 13, 13)),
            (nameof(Fixture.ReuseStackValueForCall),
                new(52, 132, 192, 132, 132), new(58, 29, 46, 29, 29), new(58, 12, 19, 12, 12), new(58, 12, 19, 12, 12)),
            (nameof(Fixture.SafeCall),
                new(26, 134, 134, 134, 134), new(30, 30, 30, 30, 30), new(30, 13, 13, 13, 13), new(30, 13, 13, 13, 13)),
            (nameof(Fixture.SafeSecondArgument),
                new(12, 56, 56, 56, 56), new(12, 11, 11, 11, 11), new(12, 4, 4, 4, 4), new(12, 4, 4, 4, 4)),
            (nameof(Fixture.SharedReturn),
                new(46, 132, 170, 132, 132), new(54, 29, 41, 29, 29), new(54, 12, 17, 12, 12), new(54, 12, 17, 12, 12)),
            (nameof(Fixture.EarlyEquality),
                new(42, 188, 188, 188, 138), new(48, 45, 45, 45, 30), new(48, 19, 19, 19, 13), new(48, 19, 19, 19, 13)),
            (nameof(Fixture.ThrowingCall),
                new(408, 270, 136, 272, 620), new(396, 66, 66, 66, 144), new(396, 11, 11, 11, 59), new(396, 11, 11, 11, 59)),
            (nameof(Fixture.StackArguments),
                new(86, 406, 406, 406, 406, 20), new(92, 91, 91, 91, 91, 20), new(92, 35, 35, 35, 35, 20), new(92, 35, 35, 35, 35, 20)),
            (nameof(Fixture.TransitiveCall),
                new(22, 136, 136, 136, 136), new(22, 30, 30, 30, 30), new(22, 10, 10, 10, 10), new(22, 10, 10, 10, 10)),
            (nameof(Fixture.MultipleReturns),
                new(56, 236, 236, 176, 126), new(62, 54, 54, 40, 28), new(62, 22, 22, 17, 13), new(62, 22, 22, 17, 13)),
            (nameof(Fixture.GuardedStackArguments),
                new(114, 462, 462, 462, 140, 20), new(120, 102, 102, 102, 33, 20), new(120, 41, 41, 41, 15, 20), new(120, 41, 41, 41, 15, 20)),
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

        int[] values = [int.MinValue, -32768, -129, -128, -16, -4, -1, 0, 1, 2, 3,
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
