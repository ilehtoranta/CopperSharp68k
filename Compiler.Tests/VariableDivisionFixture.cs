/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

// Direct entries catch a local divide fault. The helpers also exercise
// nonlocal unwind, result order and live values across the division.
public static unsafe partial class VariableDivisionFixture
{
    private const int Failure = unchecked((int)0xDEAD42EF);

    internal static int Expected(string name, int left, int right)
    {
        try
        {
            return unchecked(name switch
            {
                nameof(Ten) => 10 / right,
                nameof(SignedByLong) => (short)left / right,
                nameof(SignedByLongRemainder) => (short)left % right,
                nameof(SignedByteRemainder) => (sbyte)left % (sbyte)right,
                nameof(SignedWord) => (short)left / (short)right,
                nameof(SignedWordRemainder) => (short)left % (short)right,
                nameof(UnsignedFields) => (ushort)left / (ushort)right,
                nameof(UnsignedFieldsRemainder) => (ushort)left % (ushort)right,
                nameof(SmallByLong) => (int)((uint)(ushort)left / (uint)right),
                nameof(SmallByLongRemainder) => (int)((uint)(ushort)left % (uint)right),
                nameof(LongByWord) => (int)((uint)left / (ushort)right),
                nameof(LongByWordRemainder) => (int)((uint)left % (ushort)right),
                nameof(LongByByte) => (int)((uint)left / (byte)right),
                nameof(Mixed) => (short)left / (ushort)right,
                nameof(MixedRemainder) => (short)left % (ushort)right,
                nameof(Zero) => 0 / right,
                nameof(ZeroRemainder) => 0 % right,
                nameof(One) => 1 / right,
                nameof(OneRemainder) => 1 % right,
                nameof(UnsignedOneRemainder) => (int)(1u % (uint)right),
                nameof(LongQuotient) => ComputeLongQuotient(left, right),
                nameof(SignedPair) => ComputeSignedPair(left, right),
                nameof(BiasedPair) => ComputeBiasedPair(left, right),
                nameof(ZeroPair) => ComputeZeroPair(left, right),
                nameof(OnePair) => ComputeOnePair(left, right),
                nameof(WideRemainderFirst) => ComputeWideRemainderFirst(left, right),
                nameof(BytePair) => ComputeBytePair(left, right),
                nameof(SignedRemainderFirst) => ComputeSignedRemainderFirst(left, right),
                nameof(MixedRemainderFirst) => ComputeMixedRemainderFirst(left, right),
                nameof(SmallUnsignedPair) => ComputeSmallUnsignedPair(left, right),
                nameof(SmallSignedPair) => ComputeSmallSignedPair(left, right),
                nameof(UnsignedUnitPair) => ComputeUnsignedUnitPair(left, right),
                nameof(WordRemainderFirst) => ComputeWordRemainderFirst(left, right),
                nameof(LiveInputs) => ComputeLiveInputs(left, right),
                nameof(ChangedDivisor) => ComputeChangedDivisor(left, right),
                nameof(ChangedWidth) => ComputeChangedWidth(left, right),
                nameof(InterveningProduct) => ComputeInterveningProduct(left, right),
                nameof(SignedChangedDivisor) => ComputeSignedChangedDivisor(left, right),
                nameof(ChangedDividend) => ComputeChangedDividend(left, right),
                nameof(ChangedUnsignedDivisor) => ComputeChangedUnsignedDivisor(left, right),
                nameof(LiveDividend) => ComputeLiveDividend(left, right),
                nameof(LivePair) => ComputeLivePair(left, right),
                nameof(ScaledPair) => ComputeScaledPair(left, right),
                nameof(ShiftPair) => ComputeShiftPair(left, right),
                nameof(ProductPair) => ComputeProductPair(left, right),
                nameof(NegatedWord) => ComputeNegatedWord(left, right),
                nameof(MaskedShift) => ComputeMaskedShift(left, right),
                nameof(RecoveredRemainder) => ComputeRecoveredRemainder(left, right),
                nameof(RecoveredPair) => ComputeRecoveredPair(left, right),
                nameof(RecoveredSignedWord) => ComputeRecoveredSignedWord(left, right),
                nameof(RecoveredConstantPair) => ComputeRecoveredConstantPair(left, right),
                nameof(RecoveredWordRemainder) => ComputeRecoveredWordRemainder(left, right),
                nameof(RecoveredSignedPair) => ComputeRecoveredSignedPair(left, right),
                nameof(RepeatedQuotient) => ComputeRepeatedQuotient(left, right),
                nameof(SplitBit) => ComputeSplitBit(left, right),
                nameof(SplitSeven) => ComputeSplitSeven(left, right),
                nameof(SplitByte) => ComputeSplitByte(left, right),
                nameof(SplitWord) => ComputeSplitWord(left, right),
                nameof(SplitAtSeventeen) => ComputeSplitAtSeventeen(left, right),
                nameof(SplitTop) => ComputeSplitTop(left, right),
                nameof(OddDivisor) => ComputeOddDivisor(left, right),
                nameof(OddWordPair) => ComputeOddWordPair(left, right),
                nameof(MaskedWordPair) => ComputeMaskedWordPair(left, right),
                nameof(SecondDividend) => ComputeSecondDividend(left, right),
                nameof(TruncatedSecondDivisor) => ComputeTruncatedSecondDivisor(left, right),
                nameof(MutatedSecondDivisor) => ComputeMutatedSecondDivisor(left, right),
                nameof(ClearedBit) => ComputeClearedBit(left, right),
                nameof(RetainedBit) => ComputeRetainedBit(left, right),
                nameof(TruncatedByteBit) => ComputeTruncatedByteBit(left, right),
                nameof(TruncatedWordBit) => ComputeTruncatedWordBit(left, right),
                nameof(DynamicQuotient) => ComputeDynamicQuotient(left, right),
                nameof(DynamicRemainder) => ComputeDynamicRemainder(left, right),
                nameof(DynamicPair) => ComputeDynamicPair(left, right),
                nameof(DynamicReversePair) => ComputeDynamicReversePair(left, right),
                nameof(BoundedPair) => ComputeBoundedPair(left, right),
                nameof(ComplementaryCount) => ComputeComplementaryCount(left, right),
                nameof(TopBitPair) => ComputeTopBitPair(left, right),
                nameof(TopBitRemainder) => ComputeTopBitRemainder(left, right),
                nameof(OriginalLive) => ComputeOriginalLive(left, right),
                nameof(LivePower) => ComputeLivePower(left, right),
                nameof(TruncatedPower) => ComputeTruncatedPower(left, right),
                nameof(ShiftToZero) => ComputeShiftToZero(left, right),
                nameof(WideShiftDivisor) => ComputeWideShiftDivisor(left, right),
                nameof(DistinctPowers) => ComputeDistinctPowers(left, right),
                nameof(RecoveredPowerRemainder) => ComputeRecoveredPowerRemainder(left, right),
                nameof(LiveDivisorInputs) => ComputeLiveDivisorInputs(left, right),
                nameof(WordPairBranch) => ComputeWordPairBranch(left, right),
                nameof(ComputedOperands) => ComputeComputedOperands(left, right),
                nameof(TestRemainderZero) => ComputeTestRemainderZero(left, right),
                nameof(TestQuotientSign) => ComputeTestQuotientSign(left, right),
                nameof(ConditionalQuotient) => ComputeConditionalQuotient(left, right),
                nameof(ChangedLeftOperand) => ComputeChangedLeftOperand(left, right),
                nameof(ChangedRightOperand) => ComputeChangedRightOperand(left, right),
                nameof(LiveIntermediateProduct) => ComputeLiveIntermediateProduct(left, right),
                nameof(NarrowedQuotient) => ComputeNarrowedQuotient(left, right),
                nameof(NarrowedProduct) => ComputeNarrowedProduct(left, right),
                nameof(ComplementedPair) => ComputeComplementedPair(left, right),
                nameof(TruncatedCount) => ComputeTruncatedCount(left, right),
                nameof(DirectBytePair) => (int)((uint)left % 256u - (uint)left / 256u),
                nameof(DirectLongShift) => (int)((uint)left / 16384u - (uint)left % 16384u),
                nameof(DirectReverseShift) => (int)((uint)left % 16384u - (uint)left / 16384u),
                nameof(OddByteDivisor) => ComputeOddByteDivisor(left, right),
                nameof(SetWordBit) => ComputeSetWordBit(left, right),
                nameof(SetBitAfterMask) => ComputeSetBitAfterMask(left, right),
                nameof(DroppedWordBit) => ComputeDroppedWordBit(left, right),
                nameof(CarryIntoByte) => ComputeCarryIntoByte(left, right),
                nameof(Sixteen) => ComputeSixteen(left, right),
                nameof(NegativeEightRemainder) => ComputeNegativeEightRemainder(left, right),
                nameof(SignedMask) => ComputeSignedMask(left, right),
                nameof(LowTwelve) => ComputeLowTwelve(left, right),
                nameof(ShiftByNineteen) => ComputeShiftByNineteen(left, right),
                nameof(RemainderThenQuotient) => ComputeRemainderThenQuotient(left, right),
                nameof(UnusedBitTest) => ComputeUnusedBitTest(left, right),
                nameof(KnownLowBit) => ComputeKnownLowBit(left, right),
                nameof(OddLoop) => ComputeOddLoop(left, right),
                nameof(SmallerByte) => ComputeSmallerByte(left, right),
                nameof(SmallerBytePair) => ComputeSmallerBytePair(left, right),
                nameof(PossibleEqual) => ComputePossibleEqual(left, right),
                nameof(SmallerWord) => ComputeSmallerWord(left, right),
                nameof(SmallNegative) => ComputeSmallNegative(left, right),
                nameof(UnsignedLarge) => ComputeUnsignedLarge(left, right),
                nameof(VariableByteBounds) => ComputeVariableByteBounds(left, right),
                nameof(ByteParity) => ComputeByteParity(left, right),
                nameof(WordNibble) => ComputeWordNibble(left, right),
                nameof(BoundedHalves) => ComputeBoundedHalves(left, right),
                nameof(SignExtendedPair) => ComputeSignExtendedPair(left, right),
                nameof(DecimalLimb) => ComputeDecimalLimb(left, right),
                nameof(UpperLimb) => ComputeUpperLimb(left, right),
                nameof(OverlappingLimb) => ComputeOverlappingLimb(left, right),
                nameof(LargeHighWord) => ComputeLargeHighWord(left, right),
                nameof(MaximumDivisor) => ComputeMaximumDivisor(left, right),
                nameof(LowWord) => ComputeLowWord(left, right),
                nameof(AlreadySplit) => ComputeAlreadySplit(left, right),
                nameof(DecimalPair) => DecimalReference((ulong)(uint)left << 32 | (uint)right),
                nameof(RejoinedSum) => ComputeRejoinedSum(left, right),
                nameof(RejoinedXor) => ComputeRejoinedXor(left, right),
                nameof(LiveComposite) => ComputeLiveComposite(left, right),
                nameof(OverlappingBit) => ComputeOverlappingBit(left, right),
                nameof(SignedField) => ComputeSignedField(left, right),
                nameof(BranchOnParts) => ComputeBranchOnParts(left, right),
                nameof(LowSourceLive) => ComputeLowSourceLive(left, right),
                nameof(CalledByteRemainder) => ComputeCalledByteRemainder(left, right),
                nameof(CalledAgainAfterRemainder) => ComputeCalledAgainAfterRemainder(left, right),
                nameof(CalledByteQuotient) => ComputeCalledByteQuotient(left, right),
                nameof(TwoCallsBeforeZero) => ComputeTwoCallsBeforeZero(left, right),
                nameof(CalledDivisorBeforeCopy) => ComputeCalledDivisorBeforeCopy(left, right),
                nameof(CalledBeforeCopy) => ComputeCalledBeforeCopy(left, right),
                nameof(CalledAfterZero) => ComputeCalledAfterZero(left, right),
                nameof(BothInputsAcrossCall) => ComputeBothInputsAcrossCall(left, right),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            });
        }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int Ten()
    {
        try { return unchecked(10 / *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SignedByLong()
    {
        try { return unchecked((short)*(int*)0x4000 / *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SignedByLongRemainder()
    {
        try { return unchecked((short)*(int*)0x4000 % *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SignedByteRemainder()
    {
        try { return unchecked((sbyte)*(int*)0x4000 % (sbyte)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SignedWord()
    {
        try { return unchecked((short)*(int*)0x4000 / (short)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SignedWordRemainder()
    {
        try { return unchecked((short)*(int*)0x4000 % (short)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int UnsignedFields()
    {
        try { return unchecked((ushort)*(int*)0x4000 / (ushort)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int UnsignedFieldsRemainder()
    {
        try { return unchecked((ushort)*(int*)0x4000 % (ushort)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SmallByLong()
    {
        try { return unchecked((int)((uint)(ushort)*(int*)0x4000 / (uint)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int SmallByLongRemainder()
    {
        try { return unchecked((int)((uint)(ushort)*(int*)0x4000 % (uint)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int LongByWord()
    {
        try { return unchecked((int)((uint)*(int*)0x4000 / (ushort)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int LongByWordRemainder()
    {
        try { return unchecked((int)((uint)*(int*)0x4000 % (ushort)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int LongByByte()
    {
        try { return unchecked((int)((uint)*(int*)0x4000 / (byte)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int Mixed()
    {
        try { return unchecked((short)*(int*)0x4000 / (ushort)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int MixedRemainder()
    {
        try { return unchecked((short)*(int*)0x4000 % (ushort)*(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int Zero()
    {
        try { return unchecked(0 / *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int ZeroRemainder()
    {
        try { return unchecked(0 % *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int One()
    {
        try { return unchecked(1 / *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int OneRemainder()
    {
        try { return unchecked(1 % *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int UnsignedOneRemainder()
    {
        try { return unchecked((int)(1u % (uint)*(int*)0x4004)); }
        catch (DivideByZeroException) { return Failure; }
    }

    public static int LongQuotient()
    {
        try { return ComputeLongQuotient(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLongQuotient(int left, int right) =>
        unchecked((int)((uint)left / (uint)right));

    public static int SignedPair()
    {
        try { return ComputeSignedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedPair(int left, int right) =>
        unchecked((short)left / (short)right + (short)left % (short)right);

    public static int BiasedPair()
    {
        try { return ComputeBiasedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBiasedPair(int left, int right) =>
        unchecked(((left & 255) + 32) / (short)right + ((left & 255) + 32) % (short)right);

    public static int ZeroPair()
    {
        try { return ComputeZeroPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeZeroPair(int left, int right) =>
        unchecked(0 / right + 0 % right);

    public static int OnePair()
    {
        try { return ComputeOnePair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeOnePair(int left, int right) =>
        unchecked(1 / right + 1 % right);

    public static int WideRemainderFirst()
    {
        try { return ComputeWideRemainderFirst(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWideRemainderFirst(int left, int right) =>
        unchecked((int)((uint)left % (ushort)right - (uint)left / (ushort)right));

    public static int BytePair()
    {
        try { return ComputeBytePair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeBytePair(int left, int right) =>
        unchecked((int)((uint)left / (byte)right - (uint)left % (byte)right));

    public static int SignedRemainderFirst()
    {
        try { return ComputeSignedRemainderFirst(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedRemainderFirst(int left, int right) =>
        unchecked((short)left % (short)right - (short)left / (short)right);

    public static int MixedRemainderFirst()
    {
        try { return ComputeMixedRemainderFirst(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeMixedRemainderFirst(int left, int right) =>
        unchecked((short)left % (ushort)right - (short)left / (ushort)right);

    public static int SmallUnsignedPair()
    {
        try { return ComputeSmallUnsignedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallUnsignedPair(int left, int right) =>
        unchecked((int)((uint)(ushort)left / (uint)right - (uint)(ushort)left % (uint)right));

    public static int SmallSignedPair()
    {
        try { return ComputeSmallSignedPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSmallSignedPair(int left, int right) =>
        unchecked((sbyte)left % right - (sbyte)left / right);

    public static int UnsignedUnitPair()
    {
        try { return ComputeUnsignedUnitPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeUnsignedUnitPair(int left, int right) =>
        unchecked((int)(1u % (uint)right - 1u / (uint)right));

    public static int WordRemainderFirst()
    {
        try { return ComputeWordRemainderFirst(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeWordRemainderFirst(int left, int right) =>
        unchecked((short)left % right - (short)left / right);

    public static int LiveInputs()
    {
        try { return ComputeLiveInputs(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveInputs(int left, int right) =>
        unchecked((int)((uint)left / (uint)right) + left + right);

    public static int ChangedDivisor()
    {
        try { return ComputeChangedDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedDivisor(int left, int right) =>
        unchecked((short)left / (short)right + (short)left % ((short)right | 1));

    public static int ChangedWidth()
    {
        try { return ComputeChangedWidth(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedWidth(int left, int right) =>
        unchecked((int)((int)((uint)left / (ushort)right) + (uint)left % ((ushort)right | 1)));

    public static int InterveningProduct()
    {
        try { return ComputeInterveningProduct(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeInterveningProduct(int left, int right) =>
        unchecked((int)((uint)left / (uint)right) +
            (int)((uint)(left * 17 + 42) * (uint)(right * 11 + 23) / 31u) + (int)((uint)left % (uint)right));

    public static int SignedChangedDivisor()
    {
        try { return ComputeSignedChangedDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeSignedChangedDivisor(int left, int right) =>
        unchecked((sbyte)left / right + (sbyte)left % (right | 1));

    public static int ChangedDividend()
    {
        try { return ComputeChangedDividend(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedDividend(int left, int right) =>
        unchecked((short)left / (short)right - ((short)left + 1) % (short)right);

    public static int ChangedUnsignedDivisor()
    {
        try { return ComputeChangedUnsignedDivisor(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeChangedUnsignedDivisor(int left, int right) =>
        unchecked((int)((uint)(ushort)left / (ushort)right + (uint)(ushort)left % ((ushort)right | 1u)));

    public static int LiveDividend()
    {
        try { return ComputeLiveDividend(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLiveDividend(int left, int right) =>
        unchecked((int)((uint)left / (uint)right) + left);

    public static int LivePair()
    {
        try { return ComputeLivePair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeLivePair(int left, int right) =>
        unchecked((int)((uint)(ushort)left / (ushort)right) - (int)((uint)(ushort)left % (ushort)right) + left - right);

    public static int ScaledPair()
    {
        try { return ComputeScaledPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeScaledPair(int left, int right) =>
        unchecked((int)(((uint)left * 9 + 1) / ((uint)right * 3 + 1) -
            ((uint)left * 9 + 1) % ((uint)right * 3 + 1)));

    public static int ShiftPair()
    {
        try { return ComputeShiftPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeShiftPair(int left, int right) =>
        unchecked((int)(((uint)left >> right) / (uint)right - ((uint)left >> right) % (uint)right));

    public static int ProductPair()
    {
        try { return ComputeProductPair(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeProductPair(int left, int right) =>
        unchecked((int)((uint)left * (uint)right % (uint)right - (uint)left * (uint)right / (uint)right));

    public static int NegatedWord()
    {
        try { return ComputeNegatedWord(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeNegatedWord(int left, int right) =>
        unchecked(-(short)left / (short)right - -(short)left % (short)right);

    public static int MaskedShift()
    {
        try { return ComputeMaskedShift(*(int*)0x4000, *(int*)0x4004); }
        catch (DivideByZeroException) { return Failure; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ComputeMaskedShift(int left, int right) =>
        unchecked(((left >> 8) & 255) / (short)right - ((left >> 8) & 255) % (short)right);
}
