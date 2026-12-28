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
                new(38, 238, 240, 244, 94), new(34, 51, 51, 51, 22), new(34, 10, 10, 10, 9), new(34, 10, 10, 10, 9)),
            (nameof(Fixture.SignedWord),
                new(38, 236, 238, 242, 86), new(32, 59, 59, 59, 22), new(32, 9, 9, 9, 9), new(32, 9, 9, 9, 9)),
            (nameof(Fixture.SignedWordRemainder),
                new(40, 240, 236, 246, 86), new(34, 60, 60, 60, 22), new(34, 10, 10, 10, 9), new(34, 10, 10, 10, 9)),
            (nameof(Fixture.UnsignedFields),
                new(34, 216, 216, 188, 82), new(38, 61, 61, 61, 24), new(38, 10, 10, 10, 10), new(38, 10, 10, 10, 10)),
            (nameof(Fixture.UnsignedFieldsRemainder),
                new(32, 212, 212, 184, 82), new(34, 43, 43, 43, 21), new(40, 11, 11, 11, 10), new(40, 11, 11, 11, 10)),
            (nameof(Fixture.SmallByLong),
                new(42, 88, 88, 202, 82), new(30, 53, 53, 53, 19), new(30, 8, 8, 8, 8), new(30, 8, 8, 8, 8)),
            (nameof(Fixture.SmallByLongRemainder),
                new(36, 84, 84, 198, 82), new(32, 54, 54, 54, 19), new(32, 9, 9, 9, 8), new(32, 9, 9, 9, 8)),
            (nameof(Fixture.LongByWord),
                new(48, 218, 388, 332, 74), new(32, 54, 54, 54, 20), new(32, 7, 7, 7, 7), new(32, 7, 7, 7, 7)),
            (nameof(Fixture.LongByWordRemainder),
                new(42, 214, 374, 318, 74), new(34, 55, 55, 55, 20), new(34, 8, 8, 8, 7), new(34, 8, 8, 8, 7)),
            (nameof(Fixture.LongByByte),
                new(54, 230, 396, 344, 86), new(32, 54, 54, 54, 20), new(32, 9, 9, 9, 9), new(32, 9, 9, 9, 9)),
            (nameof(Fixture.Mixed),
                new(56, 102, 106, 106, 86), new(36, 60, 60, 60, 23), new(36, 9, 9, 9, 9), new(36, 9, 9, 9, 9)),
            (nameof(Fixture.MixedRemainder),
                new(50, 114, 122, 122, 86), new(38, 61, 61, 61, 23), new(38, 10, 10, 10, 9), new(38, 10, 10, 10, 9)),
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
                new(442, 316, 310, 322, 790, 4), new(394, 70, 70, 70, 144), new(394, 12, 12, 12, 59), new(394, 12, 12, 12, 59)),
            (nameof(Fixture.BiasedPair),
                new(438, 320, 322, 314, 806, 4), new(438, 81, 81, 81, 187, 4), new(438, 19, 19, 19, 75, 4), new(438, 19, 19, 19, 75, 4)),
            (nameof(Fixture.ZeroPair),
                new(418, 132, 132, 132, 790, 4), new(420, 32, 32, 32, 179, 4), new(420, 13, 13, 13, 70, 4), new(420, 13, 13, 13, 70, 4)),
            (nameof(Fixture.OnePair),
                new(432, 184, 184, 184, 790, 4), new(394, 68, 68, 68, 142), new(394, 12, 12, 12, 59), new(394, 12, 12, 12, 59)),
            (nameof(Fixture.WideRemainderFirst),
                new(446, 298, 468, 412, 786, 4), new(398, 68, 68, 68, 143), new(398, 12, 12, 12, 58), new(398, 12, 12, 12, 58)),
            (nameof(Fixture.BytePair),
                new(454, 320, 486, 434, 802, 4), new(396, 66, 66, 66, 143), new(396, 11, 11, 11, 58), new(396, 11, 11, 11, 58)),
            (nameof(Fixture.SignedRemainderFirst),
                new(444, 316, 314, 322, 790, 4), new(396, 72, 72, 72, 144), new(396, 13, 13, 13, 59), new(396, 13, 13, 13, 59)),
            (nameof(Fixture.MixedRemainderFirst),
                new(460, 208, 212, 212, 814, 8), new(400, 73, 73, 73, 145), new(400, 13, 13, 13, 59), new(400, 13, 13, 13, 59)),
            (nameof(Fixture.SmallUnsignedPair),
                new(450, 176, 176, 294, 802, 4), new(398, 67, 67, 67, 144), new(398, 12, 12, 12, 59), new(398, 12, 12, 12, 59)),
            (nameof(Fixture.SmallSignedPair),
                new(444, 332, 334, 338, 794, 4), new(396, 71, 71, 71, 143), new(396, 13, 13, 13, 59), new(396, 13, 13, 13, 59)),
            (nameof(Fixture.UnsignedUnitPair),
                new(428, 160, 160, 160, 790, 4), new(396, 67, 67, 67, 142), new(396, 13, 13, 13, 59), new(396, 13, 13, 13, 59)),
            (nameof(Fixture.WordRemainderFirst),
                new(470, 244, 422, 248, 834, 12), new(396, 71, 71, 71, 143), new(396, 13, 13, 13, 59), new(396, 13, 13, 13, 59)),
            (nameof(Fixture.LiveInputs),
                new(494, 496, 1028, 2002, 936, 24, 1, 2, 4), new(426, 71, 71, 71, 179, 4), new(434, 16, 16, 16, 71, 12), new(434, 16, 16, 16, 71, 12)),
            (nameof(Fixture.ChangedDivisor),
                new(498, 478, 642, 492, 858, 12), new(470, 151, 151, 151, 200, 12), new(468, 32, 32, 32, 76, 12), new(468, 32, 32, 32, 76, 12)),
            (nameof(Fixture.ChangedWidth),
                new(1458, 48934, 49428, 53742, 952, 80, 3, 6, 20), new(1458, 9459, 9513, 10273, 228, 84, 3, 6, 20), new(1440, 4547, 4573, 4935, 81, 84, 3, 6, 20), new(1440, 4547, 4573, 4935, 81, 84, 3, 6, 20)),
            (nameof(Fixture.InterveningProduct),
                new(598, 990, 1644, 2632, 948, 24, 1, 3, 4), new(484, 208, 208, 208, 193, 12), new(482, 36, 36, 36, 71, 12), new(482, 36, 36, 36, 71, 12)),
            (nameof(Fixture.SignedChangedDivisor),
                new(478, 578, 582, 590, 822, 8), new(460, 144, 144, 144, 195, 12), new(458, 27, 27, 27, 72, 12), new(458, 27, 27, 27, 72, 12)),
            (nameof(Fixture.ChangedDividend),
                new(494, 470, 608, 476, 858, 12), new(470, 150, 150, 150, 201, 12), new(468, 32, 32, 32, 77, 12), new(468, 32, 32, 32, 77, 12)),
            (nameof(Fixture.ChangedUnsignedDivisor),
                new(480, 424, 424, 524, 862, 12), new(482, 147, 147, 147, 202, 12), new(480, 34, 34, 34, 78, 12), new(480, 34, 34, 34, 78, 12)),
            (nameof(Fixture.LiveDividend),
                new(472, 424, 956, 1930, 882, 24), new(424, 70, 70, 70, 179, 4), new(424, 14, 14, 14, 70, 4), new(424, 14, 14, 14, 70, 4)),
            (nameof(Fixture.LivePair),
                new(458, 388, 388, 360, 858, 12), new(454, 97, 97, 97, 201, 12), new(452, 23, 23, 23, 77, 12), new(452, 23, 23, 23, 77, 12)),
            (nameof(Fixture.ScaledPair),
                new(498, 492, 1014, 1788, 492, 20), new(448, 88, 88, 88, 88, 4), new(448, 24, 24, 24, 24, 4), new(448, 24, 24, 24, 24, 4)),
            (nameof(Fixture.ShiftPair),
                new(482, 460, 1018, 1914, 882, 20), new(430, 75, 75, 75, 184, 4), new(430, 16, 16, 16, 72, 4), new(430, 16, 16, 16, 72, 4)),
            (nameof(Fixture.ProductPair),
                new(502, 590, 1164, 2118, 1016, 20), new(430, 94, 94, 94, 201, 4), new(430, 16, 16, 16, 71, 4), new(430, 16, 16, 16, 71, 4)),
            (nameof(Fixture.NegatedWord),
                new(474, 234, 408, 230, 820, 8), new(396, 71, 71, 71, 145), new(396, 13, 13, 13, 60), new(396, 13, 13, 13, 60)),
            (nameof(Fixture.MaskedShift),
                new(440, 348, 348, 336, 832, 4), new(434, 81, 81, 81, 187, 4), new(434, 17, 17, 17, 73, 4), new(434, 17, 17, 17, 73, 4)),

            // Reconstructed remainders
            (nameof(Fixture.RecoveredRemainder),
                new(466, 400, 928, 1786, 862, 20), new(392, 64, 64, 64, 141), new(392, 11, 11, 11, 58), new(392, 11, 11, 11, 58)),
            (nameof(Fixture.RecoveredPair),
                new(474, 414, 936, 1910, 862, 20), new(392, 64, 64, 64, 141), new(392, 11, 11, 11, 58), new(392, 11, 11, 11, 58)),
            (nameof(Fixture.RecoveredSignedWord),
                new(442, 316, 310, 322, 790, 4), new(394, 70, 70, 70, 144), new(394, 12, 12, 12, 59), new(394, 12, 12, 12, 59)),
            (nameof(Fixture.RecoveredConstantPair),
                new(62, 390, 516, 518, 390, 20), new(28, 60, 60, 60, 60), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),
            (nameof(Fixture.RecoveredWordRemainder),
                new(442, 298, 458, 402, 802, 4), new(396, 66, 66, 66, 143), new(396, 11, 11, 11, 58), new(396, 11, 11, 11, 58)),
            (nameof(Fixture.RecoveredSignedPair),
                new(438, 326, 328, 300, 810, 4), new(444, 93, 93, 93, 183, 4), new(432, 16, 16, 16, 72, 4), new(432, 16, 16, 16, 72, 4)),
            (nameof(Fixture.RepeatedQuotient),
                new(496, 546, 742, 720, 850, 12), new(452, 105, 105, 105, 187, 8), new(452, 23, 23, 23, 73, 12), new(452, 23, 23, 23, 73, 12)),

            // Power-of-two pairs
            (nameof(Fixture.SplitBit),
                new(20, 82, 82, 82, 82), new(20, 17, 17, 17, 17), new(26, 10, 10, 10, 10), new(26, 10, 10, 10, 10)),
            (nameof(Fixture.SplitSeven),
                new(22, 100, 100, 100, 100), new(22, 19, 19, 19, 19), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.SplitByte),
                new(20, 92, 92, 92, 92), new(20, 17, 17, 17, 17), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),
            (nameof(Fixture.SplitWord),
                new(24, 80, 80, 80, 80), new(22, 16, 16, 16, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.SplitAtSeventeen),
                new(28, 96, 96, 96, 96), new(22, 16, 16, 16, 16), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),
            (nameof(Fixture.SplitTop),
                new(26, 94, 94, 94, 94), new(22, 16, 16, 16, 16), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),

            // Nonzero divisors and narrowing conversions
            (nameof(Fixture.OddDivisor),
                new(80, 402, 934, 1758, 402, 20), new(34, 68, 68, 68, 68, 4), new(34, 14, 14, 14, 14, 4), new(34, 14, 14, 14, 14, 4)),
            (nameof(Fixture.OddWordPair),
                new(72, 350, 508, 490, 350, 8), new(42, 72, 72, 72, 72, 4), new(42, 16, 16, 16, 16, 4), new(42, 16, 16, 16, 16, 4)),
            (nameof(Fixture.MaskedWordPair),
                new(72, 210, 362, 350, 210, 8), new(48, 75, 75, 75, 75, 4), new(48, 18, 18, 18, 18, 4), new(48, 18, 18, 18, 18, 4)),
            (nameof(Fixture.SecondDividend),
                new(528, 640, 1704, 3372, 882, 24), new(446, 119, 119, 119, 185, 8), new(446, 21, 21, 21, 71, 8), new(446, 21, 21, 21, 71, 8)),
            (nameof(Fixture.TruncatedSecondDivisor),
                new(540, 624, 1326, 2298, 886, 24), new(486, 127, 127, 127, 185, 8), new(486, 25, 25, 25, 71, 8), new(486, 25, 25, 25, 71, 8)),
            (nameof(Fixture.MutatedSecondDivisor),
                new(560, 700, 1388, 2308, 936, 24, 1, 2, 4), new(498, 143, 143, 143, 196, 12), new(496, 28, 28, 28, 72, 12), new(496, 28, 28, 28, 72, 12)),
            (nameof(Fixture.ClearedBit),
                new(456, 330, 486, 444, 830, 8), new(428, 72, 72, 72, 182, 4), new(428, 14, 14, 14, 71, 4), new(428, 14, 14, 14, 71, 4)),
            (nameof(Fixture.RetainedBit),
                new(66, 328, 494, 470, 328, 8), new(36, 69, 69, 69, 69, 4), new(36, 13, 13, 13, 13, 4), new(36, 13, 13, 13, 13, 4)),
            (nameof(Fixture.TruncatedByteBit),
                new(448, 302, 468, 416, 802, 4), new(394, 65, 65, 65, 143), new(394, 10, 10, 10, 58), new(394, 10, 10, 10, 58)),
            (nameof(Fixture.TruncatedWordBit),
                new(448, 302, 472, 416, 802, 4), new(394, 65, 65, 65, 143), new(394, 10, 10, 10, 58), new(394, 10, 10, 10, 58)),

            // Variable powers of two
            (nameof(Fixture.DynamicQuotient),
                new(18, 94, 130, 72, 68), new(18, 14, 14, 14, 14), new(18, 6, 6, 6, 6), new(18, 6, 6, 6, 6)),
            (nameof(Fixture.DynamicRemainder),
                new(30, 140, 142, 140, 140, 4), new(18, 14, 14, 14, 14), new(18, 6, 6, 6, 6), new(18, 6, 6, 6, 6)),
            (nameof(Fixture.DynamicPair),
                new(38, 190, 228, 168, 164, 4), new(36, 34, 34, 34, 34, 4), new(36, 14, 14, 14, 14, 4), new(36, 14, 14, 14, 14, 4)),
            (nameof(Fixture.DynamicReversePair),
                new(40, 196, 234, 174, 170, 4), new(34, 32, 32, 32, 32, 4), new(34, 13, 13, 13, 13, 4), new(34, 13, 13, 13, 13, 4)),
            (nameof(Fixture.BoundedPair),
                new(46, 226, 230, 204, 200, 8), new(42, 39, 39, 39, 39, 4), new(42, 19, 19, 19, 19, 4), new(42, 19, 19, 19, 19, 4)),
            (nameof(Fixture.ComplementaryCount),
                new(20, 108, 72, 130, 134), new(18, 14, 14, 14, 14), new(18, 6, 6, 6, 6), new(18, 6, 6, 6, 6)),
            (nameof(Fixture.TopBitPair),
                new(42, 212, 174, 234, 238, 4), new(34, 32, 32, 32, 32, 4), new(34, 13, 13, 13, 13, 4), new(34, 13, 13, 13, 13, 4)),
            (nameof(Fixture.TopBitRemainder),
                new(32, 146, 144, 146, 146, 4), new(18, 14, 14, 14, 14), new(18, 6, 6, 6, 6), new(18, 6, 6, 6, 6)),
            (nameof(Fixture.OriginalLive),
                new(48, 232, 270, 210, 206, 8), new(42, 39, 39, 39, 39, 8), new(42, 15, 15, 15, 15, 8), new(42, 15, 15, 15, 15, 8)),
            (nameof(Fixture.LivePower),
                new(56, 268, 308, 246, 242, 12), new(46, 78, 78, 78, 78, 8), new(46, 18, 18, 18, 18, 8), new(46, 18, 18, 18, 18, 8)),
            (nameof(Fixture.TruncatedPower),
                new(464, 870, 906, 464, 344, 8), new(436, 189, 189, 79, 79, 4), new(436, 76, 76, 19, 19, 4), new(436, 76, 76, 19, 19, 4)),
            (nameof(Fixture.ShiftToZero),
                new(492, 480, 956, 1934, 454, 20), new(438, 81, 188, 81, 81, 4), new(438, 20, 75, 20, 20, 4), new(438, 20, 75, 20, 20, 4)),
            (nameof(Fixture.WideShiftDivisor),
                new(532, 606, 1022, 2020, 434, 20), new(494, 121, 218, 123, 94, 12), new(492, 31, 84, 30, 19, 12), new(492, 31, 84, 30, 19, 12)),
            (nameof(Fixture.DistinctPowers),
                new(52, 222, 258, 200, 196, 4), new(50, 40, 40, 40, 40, 4), new(50, 21, 21, 21, 21, 4), new(50, 21, 21, 21, 21, 4)),

            // Live values and branches
            (nameof(Fixture.RecoveredPowerRemainder),
                new(30, 140, 142, 140, 140, 4), new(18, 14, 14, 14, 14), new(18, 6, 6, 6, 6), new(18, 6, 6, 6, 6)),
            (nameof(Fixture.LiveDivisorInputs),
                new(514, 554, 1076, 2050, 936, 24, 1, 3, 4), new(442, 92, 92, 92, 193, 12), new(440, 19, 19, 19, 71, 12), new(440, 19, 19, 19, 71, 12)),
            (nameof(Fixture.WordPairBranch),
                new(462, 362, 362, 332, 838, 8), new(456, 95, 95, 96, 196, 12), new(454, 21, 21, 21, 74, 12), new(454, 21, 21, 21, 74, 12)),
            (nameof(Fixture.ComputedOperands),
                new(478, 436, 898, 1732, 436, 20), new(414, 98, 151, 98, 98), new(434, 18, 74, 18, 18, 4), new(434, 18, 74, 18, 18, 4)),
            (nameof(Fixture.TestRemainderZero),
                new(40, 152, 154, 152, 154, 4), new(28, 18, 18, 18, 19), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),
            (nameof(Fixture.TestQuotientSign),
                new(28, 124, 88, 148, 150), new(26, 19, 19, 19, 19), new(26, 10, 10, 10, 10), new(26, 10, 10, 10, 10)),
            (nameof(Fixture.ConditionalQuotient),
                new(584, 482, 1028, 1978, 484, 20), new(502, 101, 101, 101, 101, 12), new(500, 23, 23, 23, 24, 12), new(500, 23, 23, 23, 24, 12)),

            // Expressions that must retain intermediate values
            (nameof(Fixture.ChangedLeftOperand),
                new(504, 610, 1194, 2140, 882, 24), new(440, 98, 98, 98, 180, 4), new(446, 21, 21, 21, 71, 8), new(446, 21, 21, 21, 71, 8)),
            (nameof(Fixture.ChangedRightOperand),
                new(504, 594, 1114, 2128, 870, 20), new(410, 93, 93, 93, 143), new(440, 21, 21, 21, 71, 4), new(440, 21, 21, 21, 71, 4)),
            (nameof(Fixture.LiveIntermediateProduct),
                new(536, 792, 1428, 2346, 890, 24), new(460, 141, 141, 141, 197, 16), new(456, 24, 24, 24, 71, 16), new(456, 24, 24, 24, 71, 16)),
            (nameof(Fixture.NarrowedQuotient),
                new(504, 610, 1194, 2140, 882, 24), new(406, 91, 91, 91, 142), new(446, 19, 19, 19, 71, 8), new(446, 19, 19, 19, 71, 8)),
            (nameof(Fixture.NarrowedProduct),
                new(482, 488, 1046, 1990, 882, 24), new(440, 100, 100, 100, 180, 4), new(446, 20, 20, 20, 71, 8), new(446, 20, 20, 20, 71, 8)),

            // Complemented and truncated shift counts
            (nameof(Fixture.ComplementedPair),
                new(40, 206, 168, 228, 232, 4), new(36, 34, 34, 34, 34, 4), new(36, 14, 14, 14, 14, 4), new(36, 14, 14, 14, 14, 4)),
            (nameof(Fixture.TruncatedCount),
                new(34, 178, 142, 200, 204, 4), new(36, 33, 33, 33, 33, 4), new(36, 15, 15, 15, 15, 4), new(36, 15, 15, 15, 15, 4)),

            // Direct entry points
            (nameof(Fixture.DirectBytePair),
                new(16, 76, 76, 76, 76), new(16, 15, 15, 15, 15), new(16, 5, 5, 5, 5), new(16, 5, 5, 5, 5)),
            (nameof(Fixture.DirectLongShift),
                new(20, 100, 100, 100, 100), new(16, 12, 12, 12, 12), new(16, 4, 4, 4, 4), new(16, 4, 4, 4, 4)),
            (nameof(Fixture.DirectReverseShift),
                new(20, 100, 100, 100, 100), new(16, 12, 12, 12, 12), new(16, 5, 5, 5, 5), new(16, 5, 5, 5, 5)),
            (nameof(Fixture.OddByteDivisor),
                new(68, 368, 534, 512, 368, 8), new(42, 94, 94, 94, 94, 4), new(42, 16, 16, 16, 16, 4), new(42, 16, 16, 16, 16, 4)),
            (nameof(Fixture.SetWordBit),
                new(62, 320, 490, 466, 320, 8), new(40, 71, 71, 71, 71, 4), new(40, 14, 14, 14, 14, 4), new(40, 14, 14, 14, 14, 4)),
            (nameof(Fixture.SetBitAfterMask),
                new(68, 328, 484, 442, 328, 8), new(42, 72, 72, 72, 72, 4), new(42, 18, 18, 18, 18, 4), new(42, 18, 18, 18, 18, 4)),
            (nameof(Fixture.DroppedWordBit),
                new(450, 326, 482, 430, 830, 8), new(432, 74, 74, 74, 183, 4), new(432, 16, 16, 16, 72, 4), new(432, 16, 16, 16, 72, 4)),
            (nameof(Fixture.CarryIntoByte),
                new(464, 346, 484, 496, 346, 8), new(436, 76, 76, 76, 76, 4), new(436, 18, 18, 18, 18, 4), new(436, 18, 18, 18, 18, 4)),
            (nameof(Fixture.Sixteen),
                new(22, 82, 92, 82, 82), new(24, 63, 63, 63, 63), new(24, 9, 9, 9, 9), new(24, 9, 9, 9, 9)),
            (nameof(Fixture.NegativeEightRemainder),
                new(28, 78, 104, 78, 78), new(26, 64, 64, 64, 64), new(26, 10, 10, 10, 10), new(26, 10, 10, 10, 10)),
            (nameof(Fixture.SignedMask),
                new(28, 78, 104, 78, 78), new(28, 63, 63, 63, 63), new(28, 9, 9, 9, 9), new(28, 9, 9, 9, 9)),
            (nameof(Fixture.LowTwelve),
                new(18, 68, 68, 68, 68), new(16, 13, 13, 13, 13), new(16, 5, 5, 5, 5), new(16, 5, 5, 5, 5)),
            (nameof(Fixture.ShiftByNineteen),
                new(18, 72, 72, 72, 72), new(16, 13, 13, 13, 13), new(16, 5, 5, 5, 5), new(16, 5, 5, 5, 5)),
            (nameof(Fixture.RemainderThenQuotient),
                new(28, 108, 108, 108, 108), new(22, 16, 16, 16, 16), new(22, 7, 7, 7, 7), new(22, 7, 7, 7, 7)),
            (nameof(Fixture.UnusedBitTest),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.KnownLowBit),
                new(34, 142, 142, 142, 142, 4), new(34, 32, 32, 32, 32, 4), new(34, 15, 15, 15, 15, 4), new(34, 15, 15, 15, 15, 4)),
            (nameof(Fixture.OddLoop),
                new(14, 56, 56, 56, 56, 4), new(14, 12, 12, 12, 12, 4), new(14, 5, 5, 5, 5, 4), new(14, 5, 5, 5, 5, 4)),
            (nameof(Fixture.SmallerByte),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.SmallerBytePair),
                new(18, 68, 68, 68, 68), new(18, 14, 14, 14, 14), new(18, 5, 5, 5, 5), new(18, 5, 5, 5, 5)),
            (nameof(Fixture.PossibleEqual),
                new(48, 320, 320, 320, 320, 4), new(44, 77, 77, 77, 77, 4), new(46, 18, 18, 18, 18, 4), new(46, 18, 18, 18, 18, 4)),
            (nameof(Fixture.SmallerWord),
                new(14, 56, 56, 56, 56), new(14, 12, 12, 12, 12), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.SmallNegative),
                new(18, 64, 64, 64, 64), new(18, 14, 14, 14, 14), new(18, 5, 5, 5, 5), new(18, 5, 5, 5, 5)),
            (nameof(Fixture.UnsignedLarge),
                new(18, 68, 68, 68, 68), new(18, 14, 14, 14, 14), new(18, 5, 5, 5, 5), new(18, 5, 5, 5, 5)),
            (nameof(Fixture.VariableByteBounds),
                new(440, 316, 316, 304, 814, 4), new(434, 78, 78, 78, 184, 4), new(434, 17, 17, 17, 73, 4), new(434, 17, 17, 17, 73, 4)),
            (nameof(Fixture.ByteParity),
                new(22, 80, 80, 80, 80), new(22, 16, 16, 16, 16), new(22, 6, 6, 6, 6), new(22, 6, 6, 6, 6)),
            (nameof(Fixture.WordNibble),
                new(22, 80, 80, 80, 80), new(22, 16, 16, 16, 16), new(22, 6, 6, 6, 6), new(22, 6, 6, 6, 6)),
            (nameof(Fixture.BoundedHalves),
                new(26, 98, 98, 98, 98), new(26, 20, 20, 20, 20), new(32, 11, 11, 11, 11), new(32, 11, 11, 11, 11)),
            (nameof(Fixture.SignExtendedPair),
                new(14, 56, 56, 56, 56), new(14, 13, 13, 13, 13), new(14, 5, 5, 5, 5), new(14, 5, 5, 5, 5)),
            (nameof(Fixture.DecimalLimb),
                new(86, 586, 700, 702, 592, 24), new(62, 122, 122, 122, 122, 8), new(54, 17, 17, 17, 17, 8), new(54, 17, 17, 17, 17, 8)),
            (nameof(Fixture.UpperLimb),
                new(88, 586, 700, 702, 592, 24), new(60, 122, 122, 122, 122, 8), new(58, 19, 19, 19, 19, 8), new(58, 19, 19, 19, 19, 8)),
            (nameof(Fixture.OverlappingLimb),
                new(104, 614, 724, 730, 620, 24), new(62, 122, 122, 122, 122, 8), new(60, 18, 18, 18, 18, 8), new(60, 18, 18, 18, 18, 8)),
            (nameof(Fixture.LargeHighWord),
                new(110, 630, 740, 748, 632, 24), new(66, 127, 127, 127, 127, 8), new(66, 21, 21, 21, 21, 8), new(66, 21, 21, 21, 21, 8)),
            (nameof(Fixture.MaximumDivisor),
                new(88, 588, 738, 538, 596, 24), new(62, 122, 122, 122, 122, 8), new(54, 17, 17, 17, 17, 8), new(54, 17, 17, 17, 17, 8)),
            (nameof(Fixture.LowWord),
                new(16, 60, 60, 60, 60), new(16, 13, 13, 13, 13), new(16, 6, 6, 6, 6), new(16, 6, 6, 6, 6)),
            (nameof(Fixture.AlreadySplit),
                new(36, 146, 146, 146, 146, 4), new(36, 34, 34, 34, 34, 4), new(36, 15, 15, 15, 15, 4), new(36, 15, 15, 15, 15, 4)),
            (nameof(Fixture.DecimalPair),
                new(164, 1038, 1010, 998, 1054, 16), new(138, 272, 272, 272, 272, 16), new(130, 47, 47, 47, 47, 16), new(130, 47, 47, 47, 47, 16)),
            (nameof(Fixture.RejoinedSum),
                new(34, 150, 150, 150, 150, 4), new(34, 32, 32, 32, 32, 4), new(34, 13, 13, 13, 13, 4), new(34, 13, 13, 13, 13, 4)),
            (nameof(Fixture.RejoinedXor),
                new(40, 162, 162, 162, 162, 4), new(40, 35, 35, 35, 35, 4), new(40, 14, 14, 14, 14, 4), new(40, 14, 14, 14, 14, 4)),
            (nameof(Fixture.LiveComposite),
                new(48, 190, 190, 190, 190, 8), new(54, 48, 48, 48, 48, 8), new(46, 16, 16, 16, 16, 8), new(46, 16, 16, 16, 16, 8)),
            (nameof(Fixture.OverlappingBit),
                new(32, 146, 146, 146, 146, 4), new(32, 31, 31, 31, 31, 4), new(30, 13, 13, 13, 13, 4), new(30, 13, 13, 13, 13, 4)),
            (nameof(Fixture.SignedField),
                new(24, 80, 80, 80, 80, 4), new(26, 25, 25, 25, 25, 4), new(26, 9, 9, 9, 9, 4), new(26, 9, 9, 9, 9, 4)),
            (nameof(Fixture.BranchOnParts),
                new(60, 260, 260, 260, 262, 12), new(60, 61, 61, 61, 62, 12), new(62, 20, 20, 20, 20, 12), new(62, 20, 20, 20, 20, 12)),
            (nameof(Fixture.LowSourceLive),
                new(42, 182, 182, 182, 182, 8), new(42, 39, 39, 39, 39, 8), new(42, 15, 15, 15, 15, 8), new(42, 15, 15, 15, 15, 8)),
            (nameof(Fixture.CalledByteRemainder),
                new(534, 1808, 1034, 1044, 1264, 24), new(482, 87, 87, 87, 265, 4), new(482, 23, 23, 23, 100, 4), new(482, 23, 23, 23, 100, 4)),
            (nameof(Fixture.CalledAgainAfterRemainder),
                new(558, 3486, 1938, 1958, 1328, 28), new(506, 144, 144, 144, 281, 8), new(506, 28, 28, 28, 104, 8), new(506, 28, 28, 28, 104, 8)),
            (nameof(Fixture.CalledByteQuotient),
                new(516, 1756, 982, 992, 1236, 20), new(438, 76, 76, 76, 199), new(438, 15, 15, 15, 80), new(438, 15, 15, 15, 80)),
            (nameof(Fixture.TwoCallsBeforeZero),
                new(548, 3490, 1902, 2716, 1304, 24), new(494, 137, 137, 137, 276, 4), new(494, 26, 26, 26, 104, 4), new(494, 26, 26, 26, 104, 4)),
            (nameof(Fixture.CalledDivisorBeforeCopy),
                new(558, 3522, 1934, 2748, 1328, 28), new(504, 144, 144, 144, 281, 8), new(504, 28, 28, 28, 104, 8), new(504, 28, 28, 28, 104, 8)),
            (nameof(Fixture.CalledBeforeCopy),
                new(558, 3526, 1938, 2752, 1328, 28), new(504, 144, 144, 144, 281, 8), new(504, 28, 28, 28, 104, 8), new(504, 28, 28, 28, 104, 8)),
            (nameof(Fixture.CalledAfterZero),
                new(518, 3406, 1822, 2672, 1236, 20), new(440, 124, 213, 124, 199), new(440, 20, 72, 20, 80), new(440, 20, 72, 20, 80)),
            (nameof(Fixture.BothInputsAcrossCall),
                new(540, 1840, 1066, 1076, 1292, 28), new(486, 92, 92, 92, 271, 8), new(486, 21, 21, 21, 101, 8), new(486, 21, 21, 21, 101, 8)),
        ];
        return Rows(cases);
    }

    public static IEnumerable<object[]> PressureCases()
    {
        foreach (var row in Rows(
            [
                (nameof(Fixture.SignedQuotientWithThree),
                    new(118, 536, 1760, 1892, 536, 24, 0, 0, 0), new(56, 98, 98, 98, 98, 16, 0, 0, 0),
                    new(56, 22, 22, 22, 22, 16, 0, 0, 0), new(56, 22, 22, 22, 22, 16, 0, 0, 0)),
                (nameof(Fixture.SignedQuotientWithFive),
                    new(156, 684, 1908, 2040, 684, 24, 2, 2, 8), new(78, 113, 113, 113, 113, 20, 0, 0, 0),
                    new(78, 34, 34, 34, 34, 20, 0, 0, 0), new(78, 34, 34, 34, 34, 20, 0, 0, 0)),
                (nameof(Fixture.SignedRemainderWithThree),
                    new(112, 528, 1748, 1824, 528, 24, 0, 0, 0), new(60, 100, 100, 100, 100, 16, 0, 0, 0),
                    new(60, 25, 25, 25, 25, 16, 0, 0, 0), new(60, 25, 25, 25, 25, 16, 0, 0, 0)),
                (nameof(Fixture.UnsignedQuotientWithFive),
                    new(128, 602, 1818, 1958, 602, 24, 1, 1, 4), new(78, 110, 110, 110, 110, 20, 0, 0, 0),
                    new(78, 34, 34, 34, 34, 20, 0, 0, 0), new(78, 34, 34, 34, 34, 20, 0, 0, 0)),
                (nameof(Fixture.UnsignedRemainderWithThree),
                    new(94, 470, 1682, 1766, 470, 20, 0, 0, 0), new(60, 97, 97, 97, 97, 16, 0, 0, 0),
                    new(60, 25, 25, 25, 25, 16, 0, 0, 0), new(60, 25, 25, 25, 25, 16, 0, 0, 0)),
                (nameof(Fixture.DecimalDivisorWithFive),
                    new(122, 1078, 1166, 1158, 1078, 24, 2, 2, 8), new(76, 110, 110, 110, 110, 20, 0, 0, 0),
                    new(76, 31, 31, 31, 31, 20, 0, 0, 0), new(76, 31, 31, 31, 31, 20, 0, 0, 0)),
                (nameof(Fixture.HighDivisorWithFive),
                    new(92, 430, 430, 430, 430, 24, 1, 1, 4), new(76, 107, 107, 107, 107, 20, 0, 0, 0),
                    new(76, 31, 31, 31, 31, 20, 0, 0, 0), new(76, 31, 31, 31, 31, 20, 0, 0, 0)),
                (nameof(Fixture.RemainderBy31WithThree),
                    new(88, 492, 636, 628, 492, 24, 0, 0, 0), new(58, 99, 99, 99, 99, 16, 0, 0, 0),
                    new(58, 24, 24, 24, 24, 16, 0, 0, 0), new(58, 24, 24, 24, 24, 16, 0, 0, 0)),
                (nameof(Fixture.WordDivisorWithFive),
                    new(104, 572, 568, 570, 572, 24, 1, 1, 4), new(76, 107, 107, 107, 107, 20, 0, 0, 0),
                    new(76, 31, 31, 31, 31, 20, 0, 0, 0), new(76, 31, 31, 31, 31, 20, 0, 0, 0)),
            ])) yield return [M68kPeepholeOptimizationMode.Bounded, ..row];
        foreach (var row in Rows(
            [
                (nameof(Fixture.SignedQuotientWithThree),
                    new(118, 536, 1760, 1892, 536, 24, 0, 0, 0), new(56, 98, 98, 98, 98, 16, 0, 0, 0),
                    new(56, 22, 22, 22, 22, 16, 0, 0, 0), new(56, 22, 22, 22, 22, 16, 0, 0, 0)),
                (nameof(Fixture.SignedQuotientWithFive),
                    new(156, 684, 1908, 2040, 684, 24, 2, 2, 8), new(78, 113, 113, 113, 113, 20, 0, 0, 0),
                    new(78, 34, 34, 34, 34, 20, 0, 0, 0), new(78, 34, 34, 34, 34, 20, 0, 0, 0)),
                (nameof(Fixture.SignedRemainderWithThree),
                    new(112, 528, 1748, 1824, 528, 24, 0, 0, 0), new(60, 100, 100, 100, 100, 16, 0, 0, 0),
                    new(60, 25, 25, 25, 25, 16, 0, 0, 0), new(60, 25, 25, 25, 25, 16, 0, 0, 0)),
                (nameof(Fixture.UnsignedQuotientWithFive),
                    new(128, 602, 1818, 1958, 602, 24, 1, 1, 4), new(78, 110, 110, 110, 110, 20, 0, 0, 0),
                    new(78, 34, 34, 34, 34, 20, 0, 0, 0), new(78, 34, 34, 34, 34, 20, 0, 0, 0)),
                (nameof(Fixture.UnsignedRemainderWithThree),
                    new(94, 470, 1682, 1766, 470, 20, 0, 0, 0), new(60, 97, 97, 97, 97, 16, 0, 0, 0),
                    new(60, 25, 25, 25, 25, 16, 0, 0, 0), new(60, 25, 25, 25, 25, 16, 0, 0, 0)),
                (nameof(Fixture.DecimalDivisorWithFive),
                    new(122, 1078, 1166, 1158, 1078, 24, 2, 2, 8), new(74, 109, 109, 109, 109, 20, 0, 0, 0),
                    new(74, 30, 30, 30, 30, 20, 0, 0, 0), new(74, 30, 30, 30, 30, 20, 0, 0, 0)),
                (nameof(Fixture.HighDivisorWithFive),
                    new(92, 430, 430, 430, 430, 24, 1, 1, 4), new(74, 106, 106, 106, 106, 20, 0, 0, 0),
                    new(74, 30, 30, 30, 30, 20, 0, 0, 0), new(74, 30, 30, 30, 30, 20, 0, 0, 0)),
                (nameof(Fixture.RemainderBy31WithThree),
                    new(88, 492, 636, 628, 492, 24, 0, 0, 0), new(58, 99, 99, 99, 99, 16, 0, 0, 0),
                    new(58, 24, 24, 24, 24, 16, 0, 0, 0), new(58, 24, 24, 24, 24, 16, 0, 0, 0)),
                (nameof(Fixture.WordDivisorWithFive),
                    new(104, 572, 568, 570, 572, 24, 1, 1, 4), new(74, 106, 106, 106, 106, 20, 0, 0, 0),
                    new(74, 30, 30, 30, 30, 20, 0, 0, 0), new(74, 30, 30, 30, 30, 20, 0, 0, 0)),
            ])) yield return [M68kPeepholeOptimizationMode.FixedPoint, ..row];
    }

    private static IEnumerable<object[]> Rows((string Name, Cost M00, Cost M20, Cost M40, Cost M60)[] cases)
    {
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

    [Theory]
    [MemberData(nameof(PressureCases))]
    public void LiveAcrossDivisionAndCall(M68kPeepholeOptimizationMode mode, string name,
        M68kCpuTarget target, int bytes, int normal, int minimum, int wide, int zero, int saved, int spills, int reloads, int frame)
    {
        using var program = new M68kIntegerTestProgram(typeof(Fixture), name, target, mode,
            exceptionMode: M68kExceptionMode.Yolo);
        long ordinary = Check(7, 13);
        long limit = Check(int.MinValue, 1);
        long high = Check(int.MaxValue, 2);
        long low = Check(0, 0);
        output.WriteLine($"BENCH {target} Div{mode}{name} {program.Image.Code.Length} {ordinary} {limit} {high} {low}");
        M68kBudgetChecks.AssertAllocation(program.Image, saved, spills, frame, reloads);
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        Assert.InRange(ordinary, 1, normal);
        Assert.InRange(limit, 1, minimum);
        Assert.InRange(high, 1, wide);
        Assert.InRange(low, 1, zero);

        foreach (var (left, right) in Inputs())
        {
            // The input divisor is odd. Avoid signed division overflow
            // for signed quotients and remainders.
            if (left == int.MinValue && (right | 1) == -1 &&
                name is nameof(Fixture.SignedQuotientWithThree) or nameof(Fixture.SignedQuotientWithFive)
                    or nameof(Fixture.SignedRemainderWithThree)) continue;
            Check(left, right);
        }

        long Check(int x, int y) => program.Execute(x, y, Fixture.ExpectedUnderPressure(name, x, y));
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
