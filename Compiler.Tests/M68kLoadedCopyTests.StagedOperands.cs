/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "SplitNarrow", "720FC001", "7207C001")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "SplitMask", "720FC280", "70F0B380")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "SplitCount", "7203", "E2A8")]
    [CpuBudget(6, 38, 6, 12, 6, 3, 6, 3, "SplitShifts", "E548", "E748")]
    [CpuBudget(18, 52, 18, 12, 18, 6, 18, 6, "SplitZeroExtend", "72001200", "303C8080C04102800000FFFF")]
    public void KeepIndependentEntryToStagedOperation(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string first, string last)
    {
        var a = new M68kAssembler();
        EmitSequence(a, first);
        a.Mark("other_entry");
        EmitSequence(a, last);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.All, 31,
            keepLiteral: true);
        Assert.Equal(first.Length / 2, a.Labels["other_entry"]);
    }

    // The effect on RTS distinguishes consumed flags and observable
    // temporaries. CheckRegisterSequence compares the architectural
    // state, memory traffic and cycles with the original on every input.
    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedAndByte", "720FC0017207C001", 31, 2, "02000007")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedOrWord", "720F804172308041", 31, 2, "0040003F")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedXorByte", "720FB30072FFB300", 31, 2, "0A0000F0")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedSubWord", "7207904172019041", 12, 2, "5140")]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "StagedSubCarry", "7207904172019041", 1, 2, "7207904172019041")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedAddZero", "7207D08172F9D081", 12, 2, "4A80")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "StagedAddExtend", "7207D08172F9D081", 16, 2, "5E8072F9D081")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "StagedSubOverflow", "727F908172019081", 2, 2, "727F90815380")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "StagedAddLong", "720FD081068000001234", 12, 2, "068000001243")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "StagedAndMask", "723FC081720FC081", 31, 2, "720FC081")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedOrSaturate", "72F0808100800000000F", 31, 2, "70FF")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedByteClear", "72F0C0010200000F", 31, 2, "4200")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedWordConstant", "7200C04100401234", 31, 2, "303C1234")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedByteConstant", "720F80010200000F", 31, 2, "103C000F")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedAndConstant", "720FC08102800000FF00", 31, 2, "7000")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "StagedOrConstant", "72F080810280000000F0", 31, 2, "203C000000F0")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "StagedWordToLong", "72FFB34072FFC081", 31, 2, "46404A80")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "StagedLowerWrite", "720FC08102000007", 31, 2, "720FC08102000007")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "StagedXorLong", "72FFB3800280FFFFFFFF", 31, 2, "4680")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedDeadFlags", "72F0C08172008081", 0, 2, "0240FFF0")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "StagedReversedMask", "7280C2800281FFFFFFFF", 31, 0, "7280C280")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "StagedAddFlip", "7207D2807001D081", 12, 2, "5080")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "StagedSubReversed", "720F92807001D081", 12, 2, "720F92807001D081")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "StagedMaskTempLive", "720FC0817207C081", 31, 0, "7207C081")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "StagedOtherScratch", "720FC0817407C082", 31, 6, "7207C081")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "StagedFirstLive", "720FC0817407C082", 31, 4, "720FC0817407C082")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "StagedSecondLive", "720FC0817407C082", 31, 2, "720FC0817407C082")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "StagedDifferentWidths", "72FFD0017201D081", 12, 2, "72FFD0015280")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedSplitDestination", "720F8280028100000007", 31, 0, "7207")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedConstantPartial", "004000FF024000FF", 31, 2, "303C00FF")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "StagedByteLogic", "0000000F0200000F", 31, 2, "103C000F")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "StagedTruthTable", "00800000FFFF028000001234", 31, 2, "203C00001234")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountByteZero", "7200E228", 31, 2, "4A00")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "CountZeroUnused", "7200E2A8", 0, 2, "")]
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, "CountExtendRing", "7209E230", 31, 2, "7209E230")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountExtendRingDead", "7209E230", 12, 2, "4A00")]
    [CpuBudget(4, 34, 4, 8, 4, 2, 4, 2, "CountExtendImmediate", "7205E2B0", 31, 2, "EA90")]
    [CpuBudget(4, 26, 4, 8, 4, 2, 4, 2, "CountRotateReverse", "721FE2B8", 12, 2, "E398")]
    [CpuBudget(6, 90, 6, 9, 6, 3, 6, 3, "CountRotateCarry", "721FE2B8", 1, 2, "721FE2B8")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "CountRotateWord", "7211E378", 31, 2, "E358")]
    [CpuBudget(4, 20, 4, 6, 4, 2, 4, 2, "CountRotateSwap", "7210E3B8", 12, 2, "4840")]
    [CpuBudget(4, 38, 4, 7, 4, 2, 4, 2, "CountASRByte", "7209E220", 31, 2, "E000")]
    [CpuBudget(4, 28, 4, 8, 4, 2, 4, 2, "CountASLByte", "7203E320", 31, 2, "E700")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "CountLSRLong", "7203E2A8", 31, 2, "E688")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "CountASRWord", "7207E260", 31, 2, "EE40")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "CountPastLong", "7221E2A8", 31, 2, "9080")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountPastByte", "7213E328", 31, 2, "9000")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountPastWord", "7210E368", 12, 2, "4240")]
    [CpuBudget(6, 60, 6, 9, 6, 3, 6, 3, "CountLeftHalfZero", "7210E3A8", 4, 2, "7210E3A8")]
    [CpuBudget(4, 26, 4, 7, 4, 2, 4, 2, "CountLongWrap", "72C1E2A8", 31, 2, "E288")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "CountLongTempLive", "7203E2A8", 31, 0, "7203E2A8")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "CountRotateCancel", "E558E458", 0, 2, "")]
    [CpuBudget(6, 36, 6, 12, 6, 3, 6, 3, "CountRotateCancelCarry", "E558E458", 1, 2, "E558E458")]
    [CpuBudget(4, 32, 4, 8, 4, 2, 4, 2, "CountWordCombined", "E548E748", 31, 2, "EB48")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountSignFill", "E148E040", 12, 2, "4880")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "CountLowShift", "E048E148", 12, 2, "0240FF00")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CountLongLow", "E088E188", 0, 2, "4200")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "CountRightMask", "E740E648", 12, 2, "02401FFF")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "CountRotateAcrossX", "E550E250", 31, 2, "E350")]
    [CpuBudget(6, 36, 6, 12, 6, 3, 6, 3, "CountROXBack", "E550E450", 31, 2, "E550E450")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "CountByteReverseDead", "E418E318", 0, 2, "E218")]
    [CpuBudget(6, 38, 6, 12, 6, 3, 6, 3, "CountKeepOverflow", "E540E740", 2, 2, "E540E740")]
    [CpuBudget(6, 60, 6, 11, 6, 3, 6, 3, "CountKeepX", "E148E040", 16, 2, "E148E040")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ClipInputMask", "72001200303C8080C04102800000FFFF", 31, 2, "028000000080")]
    [CpuBudget(12, 40, 12, 9, 12, 3, 12, 3, "ClipInputNoSign", "72001200303C8080804102800000FFFF", 0, 2, "0280000000FF00408080")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ClipMaskedSource", "723FC240303C8000804102800000FFFF", 0, 2, "723FC08100408000")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ClipIncrement", "72001200707F5240C04102800000FFFF", 12, 2, "028000000080")]
    [CpuBudget(18, 52, 18, 12, 18, 7, 18, 7, "ClipIncrementExtend", "72001200707F5240C04102800000FFFF", 16, 2, "72001200707F5240C04102800000FFFF")]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "ClipCarryDead", "72001200303CFFFF5040804102800000FFFF", 0, 2, "7200120070078041")]
    [CpuBudget(18, 52, 18, 12, 18, 6, 18, 6, "ClipNeedsTemp", "72001200303C8080C04102800000FFFF", 31, 0, "72001200303C8080C04102800000FFFF")]
    [CpuBudget(12, 40, 12, 9, 12, 3, 12, 3, "ClipWideToByte", "72003200303C7FFF80410280000000FF", 31, 2, "0280000000FF004000FF")]
    [CpuBudget(12, 36, 12, 9, 12, 6, 12, 6, "ClipIdentity", "72001200700F804102800000FFFF", 31, 2, "72001200700F80414A80")]
    [CpuBudget(18, 52, 18, 12, 18, 6, 18, 6, "ClipPreserveHigh", "72FF1200303C8000804102800000FFFF", 0, 2, "72FF1200303C8000804102800000FFFF")]
    public void CombineStagedOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string expected) =>
        CheckStaged(target, model, bytes, cycles, shape, input, flags, dead, expected);

    [Theory]
    [CpuBudget(6, 24, 6, 6, 8, 2, 8, 2, "StagedSameNarrow", "0280FFFFFF0072FFC081", 31, 2, "42004A80", "42004A80", "0280FFFFFF00")]
    [CpuBudget(6, 24, 6, 6, 8, 2, 8, 2, "StagedMaskIdentity", "72FFC0810280FFFF0000", 31, 2, "42404A80", "42404A80", "0280FFFF0000")]
    [CpuBudget(6, 28, 6, 6, 8, 2, 8, 2, "StagedXorFlip", "720FC28070F0B380", 31, 2, "72F08081", "72F08081", "0080FFFFFFF0")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "CountLeftLong", "7201E3A8", 12, 2, "D080", "E388", "E388")]
    [CpuBudget(6, 24, 6, 8, 6, 3, 6, 3, "CountWordSign", "7210E260", 0, 2, "D0409140", "7210E260", "7210E260")]
    [CpuBudget(6, 90, 6, 6, 6, 3, 6, 3, "CountSignZeros", "721FE2A0", 12, 2, "721FE2A0", "EBC00001", "721FE2A0")]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "CountSignExtend", "7220E2A0", 16, 2, "D0809180", "7220E2A0", "7220E2A0")]
    [CpuBudget(6, 24, 6, 8, 6, 3, 6, 3, "CountHighWord", "7210E2A8", 12, 2, "42404840", "7210E2A8", "7210E2A8")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "CountSignWord", "7210E2A0", 12, 2, "484048C0", "EBC00010", "7210E2A0")]
    [CpuBudget(6, 24, 6, 9, 6, 3, 6, 3, "CountLeftHalf", "7210E3A8", 0, 2, "48404240", "7210E3A8", "7210E3A8")]
    [CpuBudget(6, 24, 4, 8, 4, 2, 4, 2, "CountBothQuick", "E308E308", 0, 2, "D000D000", "E508", "E508")]
    [CpuBudget(6, 24, 4, 8, 4, 2, 4, 2, "CountWordDouble", "E348E348", 0, 2, "D040D040", "E548", "E548")]
    [CpuBudget(6, 34, 4, 7, 4, 2, 4, 2, "CountByteReverse", "E418E318", 1, 2, "E418E318", "EF18", "EF18")]
    [CpuBudget(14, 44, 14, 10, 14, 3, 14, 3, "ClipInputWord", "72003200303C1234804102800000FFFF", 31, 2, "02800000FFFF004012344A80", "02800000FFFF008000001234", "02800000FFFF008000001234")]
    [CpuBudget(14, 44, 14, 10, 14, 3, 14, 3, "ClipInputSign", "72001200303C8080804102800000FFFF", 31, 2, "0280000000FF004080804A80", "0280000000FF008000008080", "0280000000FF008000008080")]
    [CpuBudget(14, 44, 14, 10, 14, 3, 14, 3, "ClipBitwiseFlip", "720032007080B34002800000FFFF", 12, 2, "02800000FFFF0A40FF804A80", "02800000FFFF0A800000FF80", "02800000FFFF0A800000FF80")]
    public void SelectStagedOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string classic, string twenty, string later) =>
        CheckStaged(target, model, bytes, cycles, shape, input, flags, dead, target switch
        {
            M68kCpuTarget.M68000 => classic,
            M68kCpuTarget.M68020 => twenty,
            _ => later
        });

    private void CheckStaged(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var live = flags switch
        {
            0 => M68kConditionCodeSet.None,
            1 => M68kConditionCodeSet.Carry,
            2 => M68kConditionCodeSet.Overflow,
            4 => M68kConditionCodeSet.Zero,
            12 => M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero,
            16 => M68kConditionCodeSet.Extend,
            31 => M68kConditionCodeSet.All,
            _ => throw new ArgumentOutOfRangeException(nameof(flags))
        };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, flags,
            sameSize: input != expected && input.Length == expected.Length,
            keepLiteral: input == expected, deadData: dead,
            extra: [0x80000001, 0x7FFFFFFE, 0xFFFF0000, 0xAAAA5555, 0xFFFFFF80]);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
        Assert.All(a.GetInstructionStream(), op => Assert.True(op.IsDecoded));
    }
}
