/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Xunit.Abstractions;
using Fixture = CopperSharp.Compiler.Tests.ShiftAndUnaryFixture;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kShiftAndUnaryTests(ITestOutputHelper output)
{
    private readonly record struct Cost(int Bytes, int Typical, int Peak, int Saved = 0);

    public static IEnumerable<object[]> Cases()
    {
        (string Name, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(Fixture.ShiftLeft), new(18, 94, 130), new(18, 17, 17), new(18, 6, 6), new(18, 6, 6)),
            (nameof(Fixture.ShiftRight), new(18, 94, 130), new(18, 16, 16), new(18, 6, 6), new(18, 6, 6)),
            (nameof(Fixture.LogicalRight), new(18, 94, 130), new(18, 16, 16), new(18, 6, 6), new(18, 6, 6)),
            (nameof(Fixture.OneHot), new(16, 62, 64), new(16, 14, 14), new(16, 6, 6), new(16, 6, 6)),
            (nameof(Fixture.LowMask), new(18, 70, 72), new(18, 15, 15), new(18, 7, 7), new(18, 7, 7)),
            (nameof(Fixture.ReadBit), new(22, 106, 142), new(22, 18, 18), new(22, 8, 8), new(22, 8, 8)),
            (nameof(Fixture.Nibble), new(30, 142, 146, 4), new(30, 25, 25, 4), new(30, 13, 13, 4), new(30, 13, 13, 4)),
            (nameof(Fixture.SmallCount), new(22, 102, 106, 4), new(22, 22, 22, 4), new(22, 9, 9, 4), new(22, 9, 9, 4)),
            (nameof(Fixture.OffsetCount), new(24, 130, 162, 4), new(24, 23, 23, 4), new(24, 9, 9, 4), new(24, 9, 9, 4)),
            (nameof(Fixture.LiveCount), new(26, 130, 166, 4), new(26, 24, 24, 4), new(26, 10, 10, 4), new(26, 10, 10, 4)),
            (nameof(Fixture.LiveInputs), new(34, 166, 202, 8), new(34, 30, 30, 8), new(34, 14, 14, 8), new(34, 14, 14, 8)),
            (nameof(Fixture.ShiftWord), new(24, 110, 146), new(24, 20, 20), new(24, 7, 7), new(24, 7, 7)),
            (nameof(Fixture.LowWord), new(24, 110, 146), new(24, 19, 19), new(24, 7, 7), new(24, 7, 7)),
            (nameof(Fixture.SignedWordShift), new(20, 96, 132), new(20, 18, 18), new(20, 7, 7), new(20, 7, 7)),
            (nameof(Fixture.Repeated), new(46, 216, 288, 8), new(46, 39, 39, 8), new(46, 19, 19, 8), new(46, 19, 19, 8)),
            (nameof(Fixture.WideRight), new(96, 318, 356, 8), new(98, 57, 72, 8), new(96, 27, 32, 8), new(96, 27, 32, 8)),
            (nameof(Fixture.WideLeft), new(106, 396, 434, 8), new(110, 63, 80, 8), new(106, 30, 35, 8), new(106, 30, 35, 8)),
            (nameof(Fixture.UnsignedWide), new(96, 314, 350, 8), new(96, 57, 74, 8), new(96, 27, 31, 8), new(96, 27, 31, 8)),
            (nameof(Fixture.Twice), new(30, 152, 236, 4), new(30, 29, 29, 4), new(30, 11, 11, 4), new(30, 11, 11, 4)),
            (nameof(Fixture.SharedMask), new(30, 142, 178, 4), new(30, 25, 25, 4), new(30, 12, 12, 4), new(30, 12, 12, 4)),
            (nameof(Fixture.SignedByteNeg), new(18, 66, 66), new(16, 14, 14), new(16, 6, 6), new(16, 6, 6)),
            (nameof(Fixture.SignedWordNeg), new(16, 62, 62), new(16, 14, 14), new(16, 6, 6), new(16, 6, 6)),
            (nameof(Fixture.ByteNeg), new(20, 74, 74), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.WordNeg), new(20, 74, 74), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.ByteNot), new(20, 74, 74), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.WordNot), new(20, 74, 74), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.SignedByteNot), new(18, 64, 64), new(16, 14, 14), new(16, 6, 6), new(16, 6, 6)),
            (nameof(Fixture.SignedWordNot), new(16, 60, 60), new(16, 14, 14), new(16, 6, 6), new(16, 6, 6)),
            (nameof(Fixture.WordMasked), new(20, 72, 72), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.ByteMasked), new(20, 72, 72), new(20, 15, 15), new(20, 6, 6), new(20, 6, 6)),
            (nameof(Fixture.WidenedByte), new(18, 64, 64), new(18, 16, 16), new(18, 7, 7), new(18, 7, 7)),
            (nameof(Fixture.WidenedNot), new(20, 68, 68), new(20, 16, 16), new(20, 7, 7), new(20, 7, 7)),
        ];
        foreach (var (name, m00, m20, m40, m60) in cases)
        {
            yield return Row(name, M68kCpuTarget.M68000, m00);
            yield return Row(name, M68kCpuTarget.M68020, m20);
            yield return Row(name, M68kCpuTarget.M68040, m40);
            yield return Row(name, M68kCpuTarget.M68060, m60);
        }
        static object[] Row(string name, M68kCpuTarget cpu, Cost cost) =>
            [name, cpu, cost.Bytes, cost.Typical, cost.Peak, cost.Saved];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void PreservePromotedBits(string name, M68kCpuTarget target, int bytes, int typical, int peak, int saved)
    {
        using var program = new M68kIntegerTestProgram(typeof(Fixture), name, target);
        M68kBudgetChecks.AssertAllocation(program.Image, saved);
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        long hot = Check(7, 13);
        long maximum = hot;
        for (int count = -70; count <= 75; count++)
            maximum = Math.Max(maximum, Check(unchecked((int)0x83A6F281), count));
        foreach (int value in new[] { int.MinValue, -32768, -128, -1, 0, 1, 127, 128, 255, 256,
            32767, 32768, 65535, 65536, int.MaxValue })
            maximum = Math.Max(maximum, Check(value, value));
        output.WriteLine($"BENCH {target} Bits{name} {program.Image.Code.Length} {hot} {maximum}");
        Assert.InRange(hot, 1, typical);
        Assert.InRange(maximum, 1, peak);

        long Check(int left, int right) => program.Execute(left, right, Fixture.Expected(name, left, right));
    }
}

public static unsafe class ShiftAndUnaryFixture
{
    internal static int Expected(string name, int left, int right) => name switch
    {
        nameof(ShiftLeft) => ComputeShiftLeft(left, right),
        nameof(ShiftRight) => ComputeShiftRight(left, right),
        nameof(LogicalRight) => ComputeLogicalRight(left, right),
        nameof(OneHot) => ComputeOneHot(left, right),
        nameof(LowMask) => ComputeLowMask(left, right),
        nameof(ReadBit) => ComputeReadBit(left, right),
        nameof(Nibble) => ComputeNibble(left, right),
        nameof(SmallCount) => ComputeSmallCount(left, right),
        nameof(OffsetCount) => ComputeOffsetCount(left, right),
        nameof(LiveCount) => ComputeLiveCount(left, right),
        nameof(LiveInputs) => ComputeLiveInputs(left, right),
        nameof(ShiftWord) => ComputeShiftWord(left, right),
        nameof(LowWord) => ComputeLowWord(left, right),
        nameof(SignedWordShift) => ComputeSignedWordShift(left, right),
        nameof(Repeated) => ComputeRepeated(left, right),
        nameof(WideRight) => ComputeWideRight(left, right),
        nameof(WideLeft) => ComputeWideLeft(left, right),
        nameof(UnsignedWide) => ComputeUnsignedWide(left, right),
        nameof(Twice) => ComputeTwice(left, right),
        nameof(SharedMask) => ComputeSharedMask(left, right),
        nameof(SignedByteNeg) => ComputeSignedByteNeg(left, right),
        nameof(SignedWordNeg) => ComputeSignedWordNeg(left, right),
        nameof(ByteNeg) => ComputeByteNeg(left, right),
        nameof(WordNeg) => ComputeWordNeg(left, right),
        nameof(ByteNot) => ComputeByteNot(left, right),
        nameof(WordNot) => ComputeWordNot(left, right),
        nameof(SignedByteNot) => ComputeSignedByteNot(left, right),
        nameof(SignedWordNot) => ComputeSignedWordNot(left, right),
        nameof(WordMasked) => ComputeWordMasked(left, right),
        nameof(ByteMasked) => ComputeByteMasked(left, right),
        nameof(WidenedByte) => ComputeWidenedByte(left, right),
        nameof(WidenedNot) => ComputeWidenedNot(left, right),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static int ShiftLeft() => ComputeShiftLeft(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftLeft(int left, int right) => unchecked(left << right);

    public static int ShiftRight() => ComputeShiftRight(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftRight(int left, int right) => unchecked(left >> right);

    public static int LogicalRight() => ComputeLogicalRight(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLogicalRight(int left, int right) => unchecked((int)((uint)left >> right));

    public static int OneHot() => ComputeOneHot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOneHot(int left, int right) => unchecked(1 << right);

    public static int LowMask() => ComputeLowMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLowMask(int left, int right) => unchecked((1 << right) - 1);

    public static int ReadBit() => ComputeReadBit(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeReadBit(int left, int right) => unchecked((left >> right) & 1);

    public static int Nibble() => ComputeNibble(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeNibble(int left, int right) => unchecked((left >> (right & 15)) & 15);

    public static int SmallCount() => ComputeSmallCount(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallCount(int left, int right) => unchecked(left << (right & 7));

    public static int OffsetCount() => ComputeOffsetCount(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOffsetCount(int left, int right) => unchecked(left << (right + 2));

    public static int LiveCount() => ComputeLiveCount(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveCount(int left, int right) => unchecked((left << right) + right);

    public static int LiveInputs() => ComputeLiveInputs(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveInputs(int left, int right) => unchecked((left >> right) + left + right);

    public static int ShiftWord() => ComputeShiftWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftWord(int left, int right) => unchecked((ushort)left << right);

    public static int LowWord() => ComputeLowWord(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLowWord(int left, int right) => unchecked((ushort)(left >> right));

    public static int SignedWordShift() => ComputeSignedWordShift(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedWordShift(int left, int right) => unchecked((short)((short)left >> right));

    public static int Repeated() => ComputeRepeated(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeRepeated(int left, int right) => unchecked((left << right) + (left >> right));

    public static int WideRight() => ComputeWideRight(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWideRight(int left, int right) => unchecked((int)((long)left >> right));

    public static int WideLeft() => ComputeWideLeft(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWideLeft(int left, int right) => unchecked((int)(((long)left << right) >> 32));

    public static int UnsignedWide() => ComputeUnsignedWide(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnsignedWide(int left, int right) => unchecked((int)(((ulong)(uint)left << right) >> 32));

    public static int Twice() => ComputeTwice(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeTwice(int left, int right) => unchecked((left << right) << left);

    public static int SharedMask() => ComputeSharedMask(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSharedMask(int left, int right) => unchecked((left >> (right & 31)) + (right & 31));

    public static int SignedByteNeg() => ComputeSignedByteNeg(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedByteNeg(int left, int right) => unchecked(-(sbyte)left);

    public static int SignedWordNeg() => ComputeSignedWordNeg(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedWordNeg(int left, int right) => unchecked(-(short)left);

    public static int ByteNeg() => ComputeByteNeg(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeByteNeg(int left, int right) => unchecked(-(byte)left);

    public static int WordNeg() => ComputeWordNeg(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordNeg(int left, int right) => unchecked(-(ushort)left);

    public static int ByteNot() => ComputeByteNot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeByteNot(int left, int right) => unchecked(~(byte)left);

    public static int WordNot() => ComputeWordNot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordNot(int left, int right) => unchecked(~(ushort)left);

    public static int SignedByteNot() => ComputeSignedByteNot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedByteNot(int left, int right) => unchecked(~(sbyte)left);

    public static int SignedWordNot() => ComputeSignedWordNot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedWordNot(int left, int right) => unchecked(~(short)left);

    public static int WordMasked() => ComputeWordMasked(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordMasked(int left, int right) => unchecked((ushort)(-(ushort)left));

    public static int ByteMasked() => ComputeByteMasked(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeByteMasked(int left, int right) => unchecked((byte)(-(byte)left));

    public static int WidenedByte() => ComputeWidenedByte(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWidenedByte(int left, int right) => unchecked((short)(-(sbyte)left));

    public static int WidenedNot() => ComputeWidenedNot(*(int*)0x4000, *(int*)0x4004);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWidenedNot(int left, int right) => unchecked((short)(~(byte)left));
}
