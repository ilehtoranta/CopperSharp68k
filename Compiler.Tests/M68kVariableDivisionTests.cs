/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Xunit.Abstractions;
using Fixture = CopperSharp.Compiler.Tests.VariableDivisionFixture;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kVariableDivisionTests(ITestOutputHelper output)
{
    private readonly record struct Cost(int Bytes, int Normal, int Minimum, int Wide, int Zero,
        int Saved = 0, int Spills = 0, int Reloads = 0, int Frame = 0);

    public static IEnumerable<object[]> Cases()
    {
        (string Name, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(Fixture.Ten),
                new(34, 220, 218, 218, 58), new(22, 51, 51, 51, 14), new(22, 5, 5, 5, 5), new(22, 5, 5, 5, 5)),
            (nameof(Fixture.SignedByLong),
                new(60, 114, 284, 118, 82), new(30, 57, 57, 57, 20), new(30, 8, 8, 8, 8), new(30, 8, 8, 8, 8)),
            (nameof(Fixture.SignedByLongRemainder),
                new(54, 126, 278, 134, 82), new(32, 58, 58, 58, 20), new(32, 9, 9, 9, 8), new(32, 9, 9, 9, 8)),
            (nameof(Fixture.SignedByteRemainder),
                new(40, 242, 244, 248, 98), new(36, 52, 52, 52, 23), new(36, 11, 11, 11, 10), new(36, 11, 11, 11, 10)),
            (nameof(Fixture.SignedWord),
                new(38, 236, 238, 242, 86), new(34, 61, 61, 61, 24), new(34, 10, 10, 10, 10), new(34, 10, 10, 10, 10)),
            (nameof(Fixture.SignedWordRemainder),
                new(40, 240, 236, 246, 86), new(36, 62, 62, 62, 24), new(36, 11, 11, 11, 10), new(36, 11, 11, 11, 10)),
            (nameof(Fixture.UnsignedFields),
                new(38, 224, 224, 196, 90), new(40, 61, 61, 61, 24), new(40, 10, 10, 10, 10), new(40, 10, 10, 10, 10)),
            (nameof(Fixture.UnsignedFieldsRemainder),
                new(36, 220, 220, 192, 90), new(36, 43, 43, 43, 21), new(42, 11, 11, 11, 10), new(42, 11, 11, 11, 10)),
            (nameof(Fixture.SmallByLong),
                new(44, 92, 92, 206, 86), new(32, 55, 55, 55, 21), new(32, 9, 9, 9, 9), new(32, 9, 9, 9, 9)),
            (nameof(Fixture.SmallByLongRemainder),
                new(38, 88, 88, 202, 86), new(34, 56, 56, 56, 21), new(34, 10, 10, 10, 9), new(34, 10, 10, 10, 9)),
            (nameof(Fixture.LongByWord),
                new(50, 222, 392, 336, 78), new(34, 55, 55, 55, 21), new(34, 8, 8, 8, 8), new(34, 8, 8, 8, 8)),
            (nameof(Fixture.LongByWordRemainder),
                new(44, 218, 378, 322, 78), new(36, 56, 56, 56, 21), new(36, 9, 9, 9, 8), new(36, 9, 9, 9, 8)),
            (nameof(Fixture.LongByByte),
                new(54, 230, 396, 344, 86), new(32, 54, 54, 54, 20), new(32, 9, 9, 9, 9), new(32, 9, 9, 9, 9)),
            (nameof(Fixture.Mixed),
                new(56, 102, 106, 106, 86), new(38, 61, 61, 61, 24), new(38, 10, 10, 10, 10), new(38, 10, 10, 10, 10)),
            (nameof(Fixture.MixedRemainder),
                new(50, 114, 122, 122, 86), new(40, 62, 62, 62, 24), new(40, 11, 11, 11, 10), new(40, 11, 11, 11, 10)),
            (nameof(Fixture.Zero),
                new(18, 44, 44, 44, 58), new(18, 10, 10, 10, 14), new(18, 4, 4, 4, 5), new(18, 4, 4, 4, 5)),
            (nameof(Fixture.ZeroRemainder),
                new(18, 44, 44, 44, 58), new(18, 10, 10, 10, 14), new(18, 4, 4, 4, 5), new(18, 4, 4, 4, 5)),
            (nameof(Fixture.One),
                new(26, 76, 76, 76, 58), new(22, 51, 51, 51, 14), new(22, 5, 5, 5, 5), new(22, 5, 5, 5, 5)),
            (nameof(Fixture.OneRemainder),
                new(26, 76, 76, 76, 58), new(24, 52, 52, 52, 14), new(24, 6, 6, 6, 5), new(24, 6, 6, 6, 5)),
            (nameof(Fixture.UnsignedOneRemainder),
                new(24, 60, 60, 60, 58), new(24, 49, 49, 49, 14), new(24, 6, 6, 6, 5), new(24, 6, 6, 6, 5)),
            (nameof(Fixture.LongQuotient),
                new(468, 396, 928, 1902, 862, 20), new(390, 63, 63, 63, 141), new(390, 10, 10, 10, 58), new(390, 10, 10, 10, 58)),
            (nameof(Fixture.SignedPair),
                new(456, 336, 330, 342, 802, 4), new(430, 77, 77, 77, 181, 4), new(430, 16, 16, 16, 70, 4), new(430, 16, 16, 16, 70, 4)),
            (nameof(Fixture.BiasedPair),
                new(456, 372, 374, 366, 850, 8), new(448, 86, 86, 86, 190, 4), new(448, 22, 22, 22, 76, 4), new(448, 22, 22, 22, 76, 4)),
            (nameof(Fixture.ZeroPair),
                new(428, 156, 156, 156, 790, 4), new(428, 35, 35, 35, 179, 4), new(428, 16, 16, 16, 70, 4), new(428, 16, 16, 16, 70, 4)),
            (nameof(Fixture.OnePair),
                new(438, 196, 196, 196, 790, 4), new(428, 75, 75, 75, 179, 4), new(428, 16, 16, 16, 70, 4), new(428, 16, 16, 16, 70, 4)),
            (nameof(Fixture.WideRemainderFirst),
                new(446, 298, 468, 412, 786, 4), new(434, 76, 76, 76, 180, 4), new(434, 17, 17, 17, 69, 4), new(434, 17, 17, 17, 69, 4)),
            (nameof(Fixture.BytePair),
                new(454, 320, 486, 434, 802, 4), new(432, 74, 74, 74, 180, 4), new(432, 16, 16, 16, 69, 4), new(432, 16, 16, 16, 69, 4)),
            (nameof(Fixture.SignedRemainderFirst),
                new(456, 328, 326, 334, 790, 4), new(432, 80, 80, 80, 181, 4), new(432, 18, 18, 18, 70, 4), new(432, 18, 18, 18, 70, 4)),
            (nameof(Fixture.MixedRemainderFirst),
                new(460, 208, 212, 212, 814, 8), new(436, 81, 81, 81, 182, 4), new(436, 18, 18, 18, 70, 4), new(436, 18, 18, 18, 70, 4)),
            (nameof(Fixture.SmallUnsignedPair),
                new(462, 188, 188, 310, 806, 4), new(428, 72, 72, 72, 181, 4), new(428, 14, 14, 14, 70, 4), new(428, 14, 14, 14, 70, 4)),
            (nameof(Fixture.SmallSignedPair),
                new(460, 344, 346, 350, 794, 4), new(426, 76, 76, 76, 180, 4), new(426, 15, 15, 15, 70, 4), new(426, 15, 15, 15, 70, 4)),
            (nameof(Fixture.UnsignedUnitPair),
                new(434, 172, 172, 172, 790, 4), new(426, 72, 72, 72, 179, 4), new(426, 15, 15, 15, 70, 4), new(426, 15, 15, 15, 70, 4)),
            (nameof(Fixture.WordRemainderFirst),
                new(470, 244, 422, 248, 834, 12), new(426, 76, 76, 76, 180, 4), new(426, 15, 15, 15, 70, 4), new(426, 15, 15, 15, 70, 4)),
            (nameof(Fixture.LiveInputs),
                new(500, 508, 1040, 2014, 948, 24, 1, 2, 4), new(426, 71, 71, 71, 179, 4), new(436, 16, 16, 16, 71, 12), new(436, 16, 16, 16, 71, 12)),
            (nameof(Fixture.ChangedDivisor),
                new(530, 496, 660, 510, 862, 12), new(504, 156, 156, 156, 201, 12), new(502, 35, 35, 35, 77, 12), new(502, 35, 35, 35, 77, 12)),
            (nameof(Fixture.ChangedWidth),
                new(1502, 51772, 52308, 57194, 956, 80, 4, 6, 20), new(1502, 9968, 10028, 10868, 228, 84, 4, 6, 20), new(1482, 4679, 4707, 5097, 81, 84, 4, 6, 20), new(1482, 4679, 4707, 5097, 81, 84, 4, 6, 20)),
            (nameof(Fixture.InterveningProduct),
                new(600, 994, 1648, 2636, 952, 24, 1, 3, 4), new(486, 209, 209, 209, 194, 12), new(484, 37, 37, 37, 72, 12), new(484, 37, 37, 37, 72, 12)),
            (nameof(Fixture.SignedChangedDivisor),
                new(510, 596, 600, 608, 826, 8), new(496, 151, 151, 151, 199, 12), new(494, 30, 30, 30, 74, 12), new(494, 30, 30, 30, 74, 12)),
            (nameof(Fixture.ChangedDividend),
                new(532, 500, 638, 506, 874, 12), new(506, 156, 156, 156, 204, 12), new(504, 34, 34, 34, 78, 12), new(504, 34, 34, 34, 78, 12)),
            (nameof(Fixture.ChangedUnsignedDivisor),
                new(518, 454, 454, 554, 878, 12), new(516, 152, 152, 152, 205, 12), new(514, 37, 37, 37, 79, 12), new(514, 37, 37, 37, 79, 12)),
            (nameof(Fixture.LiveDividend),
                new(472, 424, 956, 1930, 882, 24), new(424, 70, 70, 70, 179, 4), new(424, 14, 14, 14, 70, 4), new(424, 14, 14, 14, 70, 4)),
            (nameof(Fixture.LivePair),
                new(462, 396, 396, 368, 862, 12), new(462, 101, 101, 101, 202, 12), new(460, 27, 27, 27, 78, 12), new(460, 27, 27, 27, 78, 12)),
            (nameof(Fixture.ScaledPair),
                new(508, 512, 1034, 1808, 512, 20), new(454, 108, 108, 108, 108, 4), new(448, 24, 24, 24, 24, 4), new(448, 24, 24, 24, 24, 4)),
            (nameof(Fixture.ShiftPair),
                new(490, 476, 1034, 1930, 886, 20), new(438, 78, 78, 78, 184, 4), new(438, 19, 19, 19, 72, 4), new(438, 19, 19, 19, 72, 4)),
            (nameof(Fixture.ProductPair),
                new(512, 610, 1184, 2138, 1028, 20), new(438, 97, 97, 97, 201, 4), new(438, 19, 19, 19, 71, 4), new(438, 19, 19, 19, 71, 4)),
            (nameof(Fixture.NegatedWord),
                new(480, 246, 420, 242, 820, 8), new(432, 79, 79, 79, 182, 4), new(432, 18, 18, 18, 71, 4), new(432, 18, 18, 18, 71, 4)),
            (nameof(Fixture.MaskedShift),
                new(452, 386, 386, 374, 858, 8), new(442, 85, 85, 85, 188, 4), new(442, 21, 21, 21, 74, 4), new(442, 21, 21, 21, 74, 4)),
        ];
        foreach (var (name, m00, m20, m40, m60) in cases)
        {
            yield return Row(name, M68kCpuTarget.M68000, m00);
            yield return Row(name, M68kCpuTarget.M68020, m20);
            yield return Row(name, M68kCpuTarget.M68040, m40);
            yield return Row(name, M68kCpuTarget.M68060, m60);
        }
        static object[] Row(string name, M68kCpuTarget cpu, Cost cost) =>
            [name, cpu, cost.Bytes, cost.Normal, cost.Minimum, cost.Wide, cost.Zero,
                cost.Saved, cost.Spills, cost.Reloads, cost.Frame];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RegisterDivisor(string name, M68kCpuTarget target, int bytes, int normal, int minimum,
        int wide, int zero, int saved, int spills, int reloads, int frame)
    {
        using var program = new M68kIntegerTestProgram(typeof(Fixture), name, target);
        M68kBudgetChecks.AssertAllocation(program.Image, saved, spills, frame, reloads);
        Assert.InRange(program.Image.Code.Length, 1, bytes);

        // A cheap common path must not hide a regression in the overflow
        // recovery or the managed divide-by-zero path.
        long ordinary = Check(7, 13);
        long limit = Check(-32768, -1);
        long high = Check(int.MaxValue, 2);
        long fault = Check(0, 0);
        output.WriteLine($"BENCH {target} Div{name} {program.Image.Code.Length} {ordinary} {limit} {high} {fault}");
        Assert.InRange(ordinary, 1, normal);
        Assert.InRange(limit, 1, minimum);
        Assert.InRange(high, 1, wide);
        Assert.InRange(fault, 1, zero);

        foreach (var (x, y) in Inputs()) Check(x, y);
        long Check(int x, int y) => program.Execute(x, y, Fixture.Expected(name, x, y));
    }

    private static IEnumerable<(int, int)> Inputs()
    {
        int[] values = [int.MinValue, -65536, -32768, -128, -1, 0, 1, 2, 127, 128, 255, 256,
            32767, 32768, 65535, 65536, int.MaxValue];
        foreach (int left in values)
            foreach (int right in values)
                yield return (left, right);

        var random = new Random(42);
        for (int i = 0; i < 80; i++)
            yield return ((int)random.NextInt64(int.MinValue, 1L << 31),
                (int)random.NextInt64(int.MinValue, 1L << 31));
    }
}
