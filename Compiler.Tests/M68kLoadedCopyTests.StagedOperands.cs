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
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "SplitLoadedMasks", "720F7407", "C0010280000000FFC082")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "SplitHeldOperand", "720F", "7407C0010280000000FFC082")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "SplitLoopClip", "720F7407C001", "0280000000FFC082")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "SplitHighWord", "700F", "B34002800000FFFF")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SplitWordSteps", "5848", "5348")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "SplitFrameAdd", "122F0008", "D2001F410008162F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "SplitFrameStore", "122F0008D200", "1F410008162F0008")]
    public void KeepIndependentEntryToStagedOperation(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string first, string last)
    {
        var a = new M68kAssembler();
        EmitSequence(a, first);
        a.Mark("other_entry");
        EmitSequence(a, last);
        // A mask defined after the second entry can still replace the
        // truncation, but the operation reading D1 must survive.
        bool foldTail = shape == "SplitHeldOperand";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.All, 31,
            keepLiteral: !foldTail);
        if (foldTail) Assert.Equal("720F7407C001C0824E75", Convert.ToHexString(code));
        Assert.Equal(first.Length / 2, a.Labels["other_entry"]);
    }

    [Theory]
    [CpuBudget(22, 68, 22, 15, 22, 9, 22, 9, "PathChange", "720F74074A806B027402C0010280000000FFC0824E75")]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "PathSame", "720F74074A806B027407C0824E75")]
    [CpuBudget(18, 56, 18, 12, 18, 7, 18, 7, "NotEntry", "720F74074602C0010280000000FFC0824E75")]
    [CpuBudget(16, 76, 16, 22, 16, 10, 16, 10, "BackEdgeSame", "720F74077601C082740751CBFFFA4E75")]
    [CpuBudget(24, 116, 24, 30, 24, 14, 24, 14, "BackEdgeChange", "720F74077601C0010280000000FFC082740251CBFFF24E75")]
    [CpuBudget(18, 84, 18, 24, 18, 12, 18, 12, "BackEdgeLeft", "720F74077601C001C082720251CBFFF84E75")]
    public void CheckMaskDefinitionsOnEveryEdge(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string expected)
    {
        var a = new M68kAssembler();
        EmitMaskPaths(a, shape);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: shape is "PathChange" or "NotEntry" or "BackEdgeChange");
        Assert.Equal(expected, Convert.ToHexString(code));
    }

    private static void EmitMaskPaths(M68kAssembler a, string shape)
    {
        const string join = "method:masks:BB2";
        EmitSequence(a, "720F7407");
        switch (shape)
        {
            case "PathChange":
            case "PathSame":
                a.EmitWord(0x4A80); // TST.L D0
                a.EmitBranch(M68kCondition.Minus, join);
                a.EmitWord((ushort)(shape == "PathChange" ? 0x7402 : 0x7407));
                break;
            case "NotEntry":
                a.Mark("other_entry");
                a.EmitWord(0x4602);
                break;
            default:
                a.EmitWord(0x7601); // two iterations
                break;
        }
        a.Mark(join);
        EmitSequence(a, "C0010280000000FFC082");
        if (shape is "BackEdgeSame" or "BackEdgeChange" or "BackEdgeLeft")
        {
            a.EmitWord((ushort)(shape switch
            {
                "BackEdgeChange" => 0x7402,
                "BackEdgeLeft" => 0x7202,
                _ => 0x7407
            }));
            a.EmitDbra(3, join);
        }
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
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "MaskPairAnd", "720F7407C0010280000000FFC082", 31, 0, "720F7407C082")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "MaskPairOrAnd", "720F74F080010280000000FFC082", 31, 0, "720F74F00280000000F0")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "MaskPairXorAnd", "720F74F0B3000280000000FFC082", 31, 0, "720F74F00280000000F0")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "MaskPairClear", "7201740180010280000000FFB580", 31, 0, "720174010280000000FE")]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "MaskPairHigh", "72F0243C00001234C0010280000000FFC082", 31, 0, "72F0243C00001234028000000030")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "MaskPairSame", "720FC04102800000FFFFC081", 31, 0, "720FC081")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "MaskPairConstant", "720F74F0C0010280000000FFC082", 31, 0, "720F74F07000")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "MaskPairOnes", "72FF7401804102800000FFFF8082", 31, 0, "72FF7401203C0000FFFF")]
    [CpuBudget(14, 48, 14, 10, 14, 5, 14, 5, "MaskPairForce", "720F740780010280000000FF8082", 31, 0, "720F74070280000000FF8081")]
    [CpuBudget(14, 48, 14, 10, 14, 5, 14, 5, "MaskPairFlip", "7200740FB34002800000FFFFB580", 31, 0, "7200740F02800000FFFFB580")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "MaskPairSigned", "720F74F080010280000000FFB580", 31, 0, "720F74F080010280000000FFB580")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "MaskPairTooNarrow", "720F7407C00102800000FFFFC082", 31, 0, "720F7407C001C082")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "MaskPairWrongResult", "720F7407C2000280000000FFC082", 31, 0, "720F7407C200C082")]
    [CpuBudget(14, 48, 14, 10, 14, 5, 14, 5, "MaskPairUnknown", "720FC0010280000000FFC082", 31, 0, "720FC0010280000000FFC082")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "MaskPairSelf", "720F7407C0010280000000FFC080", 31, 0, "720F7407C0010280000000FFC080")]
    [CpuBudget(18, 60, 18, 12, 18, 7, 18, 7, "MaskPairChange", "720F7407C0010280000000FF5282C082", 31, 0, "720F7407C0010280000000FF5282C082")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "MaskPairDead", "720F7407C0010280000000FFC082", 0, 6, "7407C082")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "MaskPairReuse", "720F7407C0010280000000FFC082D081", 12, 4, "720F7407C082D081")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordHighXor", "700FB34002800000FFFF", 31, 0, "700FB3404A80")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "WordHighOr", "700F804102800000FFFF", 0, 0, "700F8041")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "WordHighSub", "7011904102800000FFFF", 16, 0, "70119041")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordHighAdd", "7001D04102800000FFFF", 31, 0, "7001D0414A80")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordHighCarry", "7001D04102800000FFFF", 1, 0, "7001D0414A80")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "WordHighByteRotate", "70F0E3180080FFFFFF00", 31, 0, "70F0E3184A80")]
    [CpuBudget(8, 126, 8, 10, 8, 4, 8, 4, "WordHighVariable", "70F0E2380080FFFFFF00", 31, 0, "70F0E2384A80")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "WordHighDirty", "70FFB34002800000FFFF", 31, 0, "70FFB34002800000FFFF")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "WordHighOverlapping", "7001B3400280000000FF", 31, 0, "7001B3400280000000FF")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordHighPartial", "7001B30002800000FFFF", 31, 0, "7001B3004A80")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ForceSignedOr", "720F74F0C0010280000000FF8082", 31, 0, "720F74F08082")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ForceSignedXor", "720F74F0C0010280000000FFB580", 31, 0, "720F74F08082")]
    [CpuBudget(14, 46, 14, 10, 14, 5, 14, 5, "ForceSignedNot", "720F74F0B3000280000000FFB580", 31, 0, "720F74F00280000000FF4680")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "ForceSignedLeft", "72F0740180010280000000FF8082", 31, 0, "72F0740180010280000000FF8082")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ForceSignedAll", "72FF74F080010280000000FF8082", 31, 0, "72FF74F070FF")]
    [CpuBudget(16, 44, 16, 11, 16, 4, 16, 4, "ForceWideConstant", "72FF243C1234000080010280000000FF8082", 31, 0, "72FF243C12340000203C123400FF")]
    [CpuBudget(20, 60, 20, 13, 20, 6, 20, 6, "MixedHighXor", "720F243C00008000B3000280000000FFB580", 31, 0, "720F243C00008000B3000280000000FFB580")]
    [CpuBudget(20, 60, 20, 13, 20, 6, 20, 6, "MixedHighAnd", "720F243C00008000C0010280000000FF8082", 31, 0, "720F243C00008000C0010280000000FF8082")]
    [CpuBudget(20, 60, 20, 13, 20, 6, 20, 6, "HighMaskNotAll", "720F243C0000800080010280000000FF8082", 31, 0, "720F243C0000800080010280000000FF8082")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "NarrowSourceMask", "720F0280000000FFC081", 31, 0, "720FC081")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "SignedSourceMask", "72F00280000000FFC081", 31, 0, "72F00280000000F0")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "FullSignMask", "72F00280000000FF8081", 31, 0, "72F08081")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "HighOrConstant", "223C123400FF0280000000FF8081", 31, 0, "223C123400FF2001")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "HighOrDead", "223C123400FF0280000000FF8081", 31, 2, "203C123400FF")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LowClipOnes", "720046010280000000FFC081", 31, 0, "72004601C081")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "HighClipOnes", "7200464102800000FFFF8081", 31, 0, "720046412001")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LowClipDirty", "720146010280000000FFC081", 31, 0, "72014601C081")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "HighClipCarry", "720046410280000000FF8081", 1, 0, "720046412001")]
    [CpuBudget(14, 48, 14, 10, 14, 5, 14, 5, "SelfClipOnes", "720046410280000000FFC080", 31, 0, "720046410280000000FFC080")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "OverlappingClip", "720046410280000000FFC081", 31, 0, "720046410280000000FF")]
    [CpuBudget(12, 36, 12, 9, 12, 6, 12, 6, "ClippedTwice", "720046017400464280010280000000FFC082", 31, 0, "72004601740046422001")]
    [CpuBudget(14, 52, 14, 10, 14, 5, 14, 5, "DirtyMaskFlow", "720F52810280000000FFC081", 31, 0, "720F52810280000000FFC081")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "ClipRepeated", "720F0280000000FFC081D081", 12, 0, "720FC081D081")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "ClipMaskWrong", "720F0280000000FFC280", 31, 0, "720F0280000000FFC280")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "ClipMaskPartial", "720F0280000000FFC041", 31, 0, "720F0280000000FFC041")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "ClipMaskDirtyOr", "728002800000FFFFB380", 31, 0, "728002800000FFFFB380")]
    [CpuBudget(14, 50, 14, 11, 14, 5, 14, 5, "ClipMaskSwap", "7200C1410280000000FFC081", 31, 0, "7200C1410280000000FFC081")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "NarrowAndCost", "7E001E00223CFFA40000283CC54D404E8E810287000000FFCE84", 0, 18, "7E001E000247404E")]
    [CpuBudget(14, 44, 14, 10, 14, 7, 14, 7, "KnownWordOr", "7E001E00741A7AFC8E4202870000FFFFCE85", 4, 0, "7E001E00741A7AFC8E42CE85")]
    [CpuBudget(12, 40, 12, 9, 12, 6, 12, 6, "KnownByteFirst", "7A677C8E708A8A0602850000FFFFCA80", 4, 0, "7A677C8E708A8A06CA80")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "ClipKnownNegative", "74001403223CFFD4000070EBB3820282000000FFC480", 2, 2, "7400140370EBC480")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "PreserveLongSource", "780018052C3CFFDE0000243C7CF24F3B88860284000000FFC882", 2, 64, "78001805243C7CF24F3BC882")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "RetainSignedMask", "760016062A3CFFA2000078D4BB830283000000FFC684", 1, 32, "7600160678D4C684")]
    [CpuBudget(14, 44, 14, 10, 14, 3, 14, 3, "PreferHeldWordDead", "223C0000FFFF2A3CBF97386002800000FFFFC085", 31, 2, "2A3CBF973860028000003860")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "InvertLowByte", "72F0740FB3000280000000FFB580", 31, 0, "72F0740F46000280000000FF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "InvertLowWord", "72F0740FB34002800000FFFFB580", 31, 0, "72F0740F464002800000FFFF")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "InvertLowByteDead", "72F0740FB3000280000000FFB580", 31, 6, "46000280000000FF")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "InvertLowWordDead", "72F0740FB34002800000FFFFB580", 0, 6, "464002800000FFFF")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "InvertOnlyLow", "72FF74FFB3000280000000FFC082", 12, 4, "72FF46000280000000FF")]
    [CpuBudget(10, 38, 10, 8, 10, 3, 10, 3, "InvertFlags", "720F74F0B34002800000FFFFB580", 31, 6, "02800000FFFF4680")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "InvertTooNarrow", "72F0740FB30002800000FFFFB580", 31, 0, "72F0740FB30002800000FFFFB580")]
    [CpuBudget(20, 60, 20, 13, 20, 6, 20, 6, "InvertPreserveHigh", "72F0243C0001000FB34002800000FFFFB580", 31, 0, "72F0243C0001000FB34002800000FFFFB580")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "InvertCopiedByte", "72F0740F1003B3000280000000FFB580", 31, 6, "70FF10034680")]
    [CpuBudget(12, 38, 12, 9, 12, 6, 12, 6, "InvertCopiedWord", "72F0740F3003B34002800000FFFFB580", 31, 0, "72F0740F70FF30034680")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "CopyThenInvertLong", "720F74F01003B3000280000000FFB580", 31, 6, "700010034680")]
    [CpuBudget(12, 38, 12, 9, 12, 6, 12, 6, "CopyThenInvertLongWord", "720F74F03003B34002800000FFFFB580", 31, 0, "720F74F0700030034680")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "KeepPartialWord", "72F0740F1003B34002800000FFFFB580", 31, 0, "72F0740F1003464002800000FFFF")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "PreserveSelfCopy", "72F0740F1000B3000280000000FFB580", 31, 6, "46000280000000FF")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyXorBack", "2A004601BB812001", 31, 34, "4601B380")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyOrBack", "2A00460182852001", 31, 34, "46018081")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyAndBack", "2A004601C2852001", 31, 34, "4601C081")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyAddBack", "2A004601D2852001", 16, 34, "4601D081")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "CopyBackCarry", "2A004601D2852001", 1, 34, "4601D2802001")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "CopyBackOverflow", "2A004601D2852001", 2, 34, "4601D2802001")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "CopyBackLiveTemp", "2A004601BB812001", 31, 2, "2A004601BB812001")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "CopyBackLiveResult", "2A004601BB812001", 31, 32, "4601B1812001")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CopyBackTouchInput", "2A005280BB812001", 31, 34, "2A005280BB812001")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "CopyBackNonCommutative", "2A00460192852001", 31, 34, "460192802001")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "KeepConstantCopy", "72F674091001B3000280000000FFB580", 31, 6, "72F6100146000280000000FF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "UseRightLiteral", "72F974061002B3000280000000FFB580", 31, 6, "7406100246000280000000FF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "KeepKnownSource", "76F672F674091003B3000280000000FFB580", 31, 14, "76F6100346000280000000FF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "KeepKnownWordSource", "76F672F674093003B34002800000FFFFB580", 31, 14, "76F63003464002800000FFFF")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "InvertSourceWord", "72F0740F3003B34002800000FFFFB580", 31, 6, "70FF30034680")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "SharedClipLiteral", "160570004600B1030283000000FFC680", 31, 0, "16057000460046030283000000FF")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "SharedClipDead", "160570004600B1030283000000FFC680", 31, 1, "76FF16054683")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "CopyThenInvertSameMask", "72FF1003B3000280000000FFC081", 31, 2, "70FF10034680")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "CopiedSelfWord", "72F0740F3000B34002800000FFFFB580", 31, 0, "72F0740F464002800000FFFF")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "LeaInsideLong", "203C4FEFFFFF", 31, 0, "203C4FEFFFFF")]
    [CpuBudget(20, 62, 20, 13, 20, 8, 20, 8, "LeaStackInsideLong", "203C4FEFFFFF2E0446873600B1030283000000FFBF83", 1, 129, "70FF2E0446873600B1030283000000FFBF83")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LeaInsideXor", "0A8041E80008", 31, 0, "0A8041E80008")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "AddaInsideLong", "223CD0FC0001", 31, 0, "223CD0FC0001")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "QuickPairInsideLong", "203C58885988", 31, 0, "203C58885988")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "QuickAcrossLiteral", "303C58885888", 31, 0, "303C58885888")]
    [CpuBudget(12, 44, 12, 10, 12, 3, 12, 3, "AddressAddEmbedded", "203C1000D0011F400008162F0008", 31, 1, "1F7C00010008162F0008")]
    [CpuBudget(10, 44, 10, 12, 10, 3, 10, 3, "FrameLoadAndAdd", "102F0008D0011F400008162F0008", 31, 1, "D32F0008162F0008")]
    [CpuBudget(10, 44, 10, 12, 10, 3, 10, 3, "FrameAddReversed", "122F0008D0011F400008162F0008", 31, 3, "D12F0008162F0008")]
    [CpuBudget(12, 44, 12, 11, 12, 4, 12, 4, "FrameAddExisting", "D0011F400008162F0008", 31, 1, "D0011F400008162F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "FrameAddDistinct", "102F000AD0011F400008162F0008", 31, 1, "102F000AD0011F400008162F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "FrameAddKeepLoad", "122F0008D0011F400008162F0008", 31, 1, "122F0008D0011F400008162F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "FrameAddLiveResult", "102F0008D0011F400008162F0008", 31, 0, "102F0008D0011F400008162F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "FrameAddSelf", "102F0008D0001F400008162F0008", 31, 1, "102F0008D0001F400008162F0008")]
    [CpuBudget(12, 44, 12, 11, 12, 4, 12, 4, "FrameAddCarry", "102F0008D0011F400008", 1, 1, "102F0008D0011F400008")]
    [CpuBudget(12, 44, 12, 11, 12, 4, 12, 4, "FrameAddOverflow", "102F0008D0011F400008", 2, 1, "102F0008D0011F400008")]
    [CpuBudget(6, 32, 6, 9, 6, 2, 6, 2, "FrameAddExtend", "102F0008D0011F400008", 16, 1, "D32F0008")]
    [CpuBudget(16, 56, 16, 14, 16, 5, 16, 5, "FrameAddUnrelated", "142F0008D0011F400008162F0008", 31, 1, "142F0008D0011F400008162F0008")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "QuickInsideAddress", "203C508850885288", 31, 0, "203C508850885288")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "WordQuickPair", "58485348", 31, 0, "5688")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "ZeroWordStep", "43D1D2FC0000", 31, 0, "")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SubtractWord", "90FC0007", 31, 0, "5F88")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "NegativeImmediate", "90FCFFFC", 31, 0, "5888")]
    [CpuBudget(6, 28, 6, 6, 6, 2, 6, 2, "CrossSignedLimit", "90FC800053885288", 31, 0, "90FC8000")]
    [CpuBudget(6, 28, 6, 6, 6, 2, 6, 2, "WordOverflow", "41E87FFF5288", 31, 0, "90FC8000")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "PositiveOverflowReturn", "41E87FFF52885388", 31, 0, "41E87FFF")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "WrapAddress", "D1FC7FFFFFFFD1FC80000001", 31, 0, "")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "MixedLong", "D1FC1234567891FC12345674", 31, 0, "5888")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "CollapseLong", "D1FC123456785288", 31, 0, "D1FC12345679")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "EqualCostThree", "49EC0000548C504C", 31, 0, "49EC000A")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "KeepSeparateRegs", "58485349", 31, 0, "58485349")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AddressSubtractBase", "43D092FC0123", 31, 0, "43E8FEDD")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "SignedAddQuick", "5B4EDCFC0000DCFC8000", 31, 0, "DDFCFFFF7FFB")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "IdentityLea", "41D0", 31, 0, "")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "ObservePartialStep", "584820085348", 31, 0, "584820085348")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "CancelWordLong", "D0FCFFFD5688", 31, 0, "")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "MaxWordFromLong", "D1FC1234567891FC1233D679", 31, 0, "41E87FFF")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "SubtractToMin", "91FC7FFFFFFF5348", 31, 0, "D1FC80000000")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "NegativeSignedLimit", "41E8800053485288", 31, 0, "41E88000")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "NetZeroThenLarge", "5348524890FC7FFF", 31, 0, "41E88001")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "LongZero", "D1FC00000000", 31, 0, "")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "QuickPositiveLong", "D1FC00000005", 31, 0, "5A88")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "QuickNegativeLong", "91FC00000008", 31, 0, "5188")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroThenQuick", "41E800005048", 31, 0, "5088")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SignExtendedWordWithLong", "D0FC800091FCFFFF7FFF", 31, 0, "5288")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AddBaseAndWord", "43E8000992FC0004", 31, 0, "43E80005")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AddBaseAndLong", "43E8000993FC0000000A", 31, 0, "43E8FFFF")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "RetainLongBoundary", "91FC00008000", 31, 0, "91FC00008000")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "KeepAddressSource", "43D05248", 31, 0, "43D05248")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "PreserveQuickFlags", "700158485348", 31, 0, "70015688")]
    [CpuBudget(6, 28, 6, 6, 6, 2, 6, 2, "PreserveWordSubtractMax", "90FC8000", 31, 0, "90FC8000")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SelfAddressAfterRead", "20485848", 31, 0, "5848")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LeaveBaseWhenRead", "43D052482009", 31, 0, "43D052482009")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AddressWithLongOffset", "207C0000080090FC0001", 31, 0, "307C07FF")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LongStepIntoLiteral", "207C1234567891FC12345674", 31, 0, "307C0004")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AfterLongStep", "43D0D3FC00000009", 31, 0, "43E80009")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "OverflowingQuickSteps", "41E87FFF5048", 31, 0, "41E87FFF5048")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "TwoWordToLong", "D0FC7FFF90FC8000", 31, 0, "D1FC0000FFFF")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "SeedWordFromPartial", "323C1234243C0000EDCB3003B34002800000FFFFB580", 31, 6, "70FF30034680")]
    [CpuBudget(18, 50, 18, 12, 18, 6, 18, 6, "SeedFromLiveWord", "323C1234243C0000EDCB3003B34002800000FFFFB580", 31, 0, "323C1234243C0000EDCB70FF30034680")]
    [CpuBudget(22, 64, 22, 14, 22, 7, 22, 7, "RejectPartialRight", "223C0000EDCB343C12343003B34002800000FFFFB580", 31, 6, "323CEDCB343C12343003B34002800000FFFFB580")]
    [CpuBudget(18, 50, 18, 12, 18, 6, 18, 6, "RejectPartialHigh", "323C1234243CFFFFEDCB3003B34002800000FFFFB580", 31, 0, "323C1234243CFFFFEDCB700030034680")]
    [CpuBudget(14, 42, 14, 10, 14, 7, 14, 7, "SeedFromAddQuick", "727F5241747F1003B3000280000000FFB580", 31, 0, "727F5241747F70FF10034680")]
    [CpuBudget(12, 38, 12, 9, 12, 6, 12, 6, "AddQuickPreservesExtend", "72FF524174FF3003B34002800000FFFFB580", 31, 6, "72FF5241700030034680")]
    [CpuBudget(12, 38, 12, 9, 12, 6, 12, 6, "SubQuickPreservesExtend", "7207740051423003B34002800000FFFFB580", 31, 6, "7400514270FF30034680")]
    [CpuBudget(16, 46, 16, 11, 16, 6, 16, 6, "SeedFromCopiedMask", "223C000100FF24011003B3000280000000FFC082", 31, 0, "223C000100FF240170FF10034680")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "SeedHighMixedFromWord", "323C5678243CEDCBA9873003B34002800000FFFFB580", 31, 6, "203C1234000030034680")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "SeedHighMixedFromByte", "7278243CEDCBA9871003B3000280000000FFB580", 31, 6, "203C1234560010034680")]
    [CpuBudget(20, 56, 20, 13, 20, 6, 20, 6, "PreferDirectXor", "223C0FC0B200243C507FBCFF1003B3000280000000FFB580", 31, 0, "223C0FC0B200243C507FBCFF70001003B580")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "SeedFromLong", "72F0740F2003B3000280000000FFB580", 31, 6, "70FF10034680")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "SeedFromWideCopy", "72F0740F3003B3000280000000FFB580", 31, 6, "70FF10034680")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "SeedFromAddress", "72F0740F2008B34002800000FFFFB580", 31, 6, "70FF30084680")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "KeepAddressLowByte", "72F0740F2008B3000280000000FFB580", 31, 6, "200846000280000000FF")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "KeepMoveWidth", "72F0740F1003B34002800000FFFFB580", 31, 6, "1003464002800000FFFF")]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, "PreferWordMaskPair", "768055437A75C2830281000000FFC285", 31, 0, "768055437A75C283C285")]
    [CpuBudget(16, 48, 16, 11, 16, 8, 16, 8, "PreferMaskOr", "70297A7F564574E6460280450280000000FF8082", 31, 0, "70297A7F564574E6460280458082")]
    [CpuBudget(18, 56, 18, 12, 18, 7, 18, 7, "KeepNoncomplement", "727F5C417600B3400280000000FFB380", 31, 0, "727F5C417600B3400280000000FFB380")]
    [CpuBudget(18, 52, 18, 12, 18, 7, 18, 7, "SharedLongByte", "223C12345678240146821003B3000280000000FFB580", 31, 0, "223C1234567824014682200110034680")]
    [CpuBudget(18, 52, 18, 12, 18, 7, 18, 7, "SharedLongWord", "223C12345678240146823003B34002800000FFFFB580", 31, 0, "223C1234567824014682200130034680")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "SharedDeadWord", "223C12345678240146822003B34002800000FFFFB580", 31, 6, "203C1234567830034680")]
    [CpuBudget(18, 52, 18, 12, 18, 7, 18, 7, "SharedLongInverse", "223C12345678240146823003B54002800000FFFFB380", 31, 0, "223C1234567824014682200230034680")]
    [CpuBudget(24, 68, 24, 15, 24, 8, 24, 8, "SharedPartialNot", "223C12345678240146423003B34002800000FFFFB580", 31, 0, "223C12345678240146423003B34002800000FFFFB580")]
    [CpuBudget(22, 66, 22, 14, 22, 8, 22, 8, "SharedUnknownHigh", "323C5678240146823003B34002800000FFFFB580", 31, 0, "323C5678240146823003B34002800000FFFFB580")]
    [CpuBudget(24, 70, 24, 15, 24, 8, 24, 8, "SharedUnknownSource", "223C12345678240446823003B34002800000FFFFB580", 31, 0, "223C12345678240446823003B34002800000FFFFB580")]
    [CpuBudget(26, 78, 26, 16, 26, 9, 26, 9, "SharedOverwrite", "223C123456782401548146823003B34002800000FFFFB580", 31, 0, "223C123456782401548146823003B34002800000FFFFB580")]
    [CpuBudget(18, 52, 18, 12, 18, 7, 18, 7, "SharedWordFromAddr", "223C12345678240146822008B34002800000FFFFB580", 31, 0, "223C1234567824014682200130084680")]
    [CpuBudget(24, 70, 24, 15, 24, 8, 24, 8, "SharedByteFromAddr", "223C12345678240146822008B3000280000000FFB580", 31, 0, "223C12345678240146822008B3000280000000FFB580")]
    [CpuBudget(24, 70, 24, 15, 24, 8, 24, 8, "SharedMaskAsInput", "223C12345678240146822001B34002800000FFFFB580", 31, 0, "223C12345678240146822001B34002800000FFFFB580")]
    [CpuBudget(12, 38, 12, 9, 12, 6, 12, 6, "SharedLiveExtend", "727F5241747F1003B3000280000000FFB580", 16, 6, "727F524170FF10034680")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "CursorAcrossAdd", "5888D0815888", 31, 0, "5088D081")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "CursorAcrossTwo", "41E80074740BD0815988", 31, 0, "41E80070740BD081")]
    [CpuBudget(10, 64, 10, 16, 10, 5, 10, 5, "CursorFourLongs", "201022280004242800082628000C41E80010", 31, 0, "2018221824182618")]
    [CpuBudget(8, 40, 8, 13, 8, 4, 8, 4, "CursorBytes", "101012280001142800025688", 31, 0, "101812181418")]
    [CpuBudget(8, 44, 8, 13, 8, 4, 8, 4, "CursorMixed", "201032280004142800065E88", 31, 0, "201832181418")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "CursorCancellation", "5888D0815988", 31, 0, "D081")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "CursorReadBarrier", "588820085888", 31, 0, "588820085888")]
    [CpuBudget(8, 40, 8, 13, 8, 4, 8, 4, "CursorWordReads", "301032280002342800045C88", 31, 0, "301832183418")]
    [CpuBudget(14, 56, 14, 14, 14, 5, 14, 5, "CursorWrongEnd", "301032280002342800045E88", 31, 0, "301032280002342800045E88")]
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
    [CpuBudget(8, 28, 12, 9, 12, 4, 12, 4, "WordHighLong", "7001B38002800000FFFF", 31, 0, "7001B3404A80", "7001B38002800000FFFF", "7001B38002800000FFFF")]
    [CpuBudget(12, 40, 12, 9, 14, 5, 14, 5, "ForceWideOr", "720F243CFFFF0000800102800000FFFF8082", 31, 0, "720F74FF464280018082", "720F74FF464280018082", "720F243CFFFF000080018082")]
    [CpuBudget(10, 36, 10, 8, 12, 4, 12, 4, "ForceFromHigh", "7200243CFFFFFF00B3000280000000FFB580", 31, 0, "720074FF46028082", "720074FF46028082", "7200243CFFFFFF008082")]
    [CpuBudget(18, 52, 22, 14, 22, 7, 22, 7, "NarrowBeforeClip", "7A001A06203C7851F35176C68A8002850000FFFFCA83", 0, 0, "7A001A06203C7851F35176C68A40CA83", "7A001A06203C7851F35176C68A8002850000FFC6", "7A001A06203C7851F35176C68A8002850000FFC6")]
    [CpuBudget(16, 48, 16, 11, 20, 6, 20, 6, "KeepKnownWord", "7A742C3C0000FFAA283C0000FFEC8A8602850000FFFFCA84", 1, 0, "7A747C554646781346448A46CA84", "7A747C554646781346448A86CA84", "7A742C3C0000FFAA283C0000FFEC8A86CA84")]
    [CpuBudget(14, 44, 16, 11, 16, 6, 16, 6, "NarrowBeforeAnd", "7E001E007A1972CE8E8502870000FFFFCE81", 12, 2, "7E001E007A1972CE8E45CE81", "7E001E007A198E8502870000FFCE", "7E001E007A198E8502870000FFCE")]
    [CpuBudget(14, 44, 14, 10, 14, 7, 14, 7, "KeepFasterWord", "70001001763A7A42808302800000FFFFC085", 12, 0, "70001001763A7A428043C085", "70001001763A7A428083C085", "70001001763A7A428083C085")]
    [CpuBudget(14, 44, 18, 12, 20, 6, 20, 6, "DropOnlyClearedBits", "7E04724C263CFFFF007C8E8102870000FFFFCE83", 12, 0, "7E04724C768346438E41CE83", "7E04724C768346438E8102870000007C", "7E04724C263CFFFF007C8E8102870000007C")]
    [CpuBudget(14, 44, 18, 12, 20, 6, 20, 6, "PriorLongOr", "7C112E3CFFFF007078A98C8702860000FFFFCC84", 4, 0, "7C117E8F464778A98C47CC84", "7C117E8F464778A98C8702860000FFA9", "7C112E3CFFFF007078A98C8702860000FFA9")]
    [CpuBudget(12, 40, 14, 10, 14, 5, 14, 5, "PreferWordOverImmediate", "7A7A72A370D48A8102850000FFFF8A80", 1, 0, "7A7A72A370D48A418A80", "7A7A72A370D40085FFFFFFF7", "7A7A72A370D40085FFFFFFF7")]
    [CpuBudget(14, 44, 16, 11, 18, 5, 18, 5, "PreferWordOverSignedMask", "76097A4D243CFFFF0064868502830000FFFF8682", 16, 0, "76097A4D749B464286458682", "76097A4D749B46420083FFFF006D", "76097A4D243CFFFF00640083FFFF006D")]
    [CpuBudget(12, 40, 14, 10, 14, 5, 14, 5, "PreferShortPair", "741B7EBC7CE2848702820000FFFF8486", 0, 0, "741B7EBC7CE284478486", "741B7EBC7CE20082FFFFFFFE", "741B7EBC7CE20082FFFFFFFE")]
    [CpuBudget(14, 44, 16, 11, 18, 5, 18, 5, "PreferNarrowMask", "76722C3CFFFF001E789C868602830000FFFF8684", 12, 0, "76727CE14646789C86468684", "76727CE14646789C0083FFFFFF9E", "76722C3CFFFF001E789C0083FFFFFF9E")]
    [CpuBudget(18, 52, 18, 12, 18, 5, 18, 5, "PreferHeldWord", "223C0000FFFF2A3CBF97386002800000FFFFC085", 31, 0, "720046412A3CBF973860028000003860", "720046412A3CBF973860028000003860", "223C0000FFFF2A3CBF973860C081C085")]
    [CpuBudget(18, 52, 18, 12, 18, 5, 18, 5, "PreferHeldByte", "223C000000FF2A3CBF9738600280000000FFC085", 31, 0, "720046012A3CBF973860028000000060", "720046012A3CBF973860028000000060", "223C000000FF2A3CBF973860C081C085")]
    [CpuBudget(10, 36, 10, 8, 18, 5, 18, 5, "PreferHeldByteDead", "223C000000FF2A3CBF9738600280000000FFC085", 31, 32, "720046017A60C085", "720046017A60C085", "223C000000FF2A3CBF973860C081C085")]
    [CpuBudget(10, 36, 10, 8, 12, 4, 12, 4, "PreferAndRegister", "223C0000FFFF7A0F02800000FFFFC085", 31, 0, "720046417A0FC085", "720046417A0FC085", "223C0000FFFF7A0FC085")]
    [CpuBudget(10, 36, 10, 8, 12, 4, 12, 4, "PreferOrRegister", "223C000000FF7AF00280000000FF8085", 31, 0, "720046017AF08085", "720046017AF08085", "223C000000FF7AF08085")]
    [CpuBudget(14, 40, 14, 10, 16, 4, 16, 4, "PreferHeldOr", "223C000000FF2A3C012300FF0280000000FF8085", 31, 0, "720046012A3C012300FF2005", "720046012A3C012300FF2005", "223C000000FF2A3C012300FF2005")]
    [CpuBudget(16, 44, 16, 11, 18, 5, 18, 5, "PreferHeldPair", "223C000000FF2A3C0123000776F0C0030280000000FFC085", 31, 0, "720046012A3C0123000776F07000", "720046012A3C0123000776F07000", "223C000000FF2A3C0123000776F07000")]
    [CpuBudget(10, 36, 10, 8, 12, 4, 12, 4, "PreferHighOr", "223C0000FFFF7AF002800000FFFF8085", 31, 0, "720046417AF08085", "720046417AF08085", "223C0000FFFF7AF08085")]
    [CpuBudget(16, 48, 16, 11, 18, 5, 18, 5, "PreferReuseKnown", "223C000000FF7A7F2C3C0123007F0280000000FFC086", 31, 0, "720046017A7F2C3C0123007FC085", "720046017A7F2C3C0123007FC085", "223C000000FF7A7F2C3C0123007FC085")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "IdentityFirst", "43D05249", 31, 0, "43E80001", "43D05249", "43E80001")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FasterWordAdd", "D0FC007F", 31, 0, "41E8007F", "D0FC007F", "D0FC007F")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FasterWordSubtract", "90FC7FFF", 31, 0, "41E88001", "90FC7FFF", "90FC7FFF")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "WordPairToLea", "50485048", 31, 0, "41E80010", "50485048", "41E80010")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "PositiveQuickBoundary", "50485248", 31, 0, "41E80009", "50485248", "41E80009")]
    [CpuBudget(16, 46, 16, 13, 18, 7, 18, 7, "SeedFromSwappedMask", "72FE4841243C000100003003B34002800000FFFFB580", 31, 0, "72FE484174014842200130034680", "72FE484174014842200130034680", "72FE4841243C00010000200130034680")]
    [CpuBudget(14, 44, 14, 11, 16, 6, 16, 6, "RetainLiveSwappedMask", "72FE4841243CFFFF0000B34002800000FFFFB580", 31, 0, "72FE484174FF4642B3408082", "72FE484174FF4642B3408082", "72FE4841243CFFFF0000B3408082")]
    [CpuBudget(14, 44, 14, 10, 16, 5, 16, 5, "PreferLiveWordMask", "323CFFFF243C0000FFFFB34002800000FFFFC082", 31, 0, "323CFFFF74004642B340C082", "323CFFFF74004642B340C082", "323CFFFF243C0000FFFFB340C082")]
    [CpuBudget(18, 52, 18, 12, 20, 6, 20, 6, "SeedFromHighMask", "223C12345678243CEDCBA9871003B3000280000000FFB580", 31, 0, "223C1234567824014682200110034680", "223C1234567824014682200110034680", "223C12345678243CEDCBA987200110034680")]
    [CpuBudget(24, 70, 24, 15, 26, 7, 26, 7, "KeepLiveMaskSource", "223C12345678243CEDCBA9872001B3000280000000FFB580", 31, 0, "223C12345678240146822001B3000280000000FFB580", "223C12345678240146822001B3000280000000FFB580", "223C12345678243CEDCBA9872001B3000280000000FFB580")]
    [CpuBudget(8, 46, 16, 14, 8, 4, 8, 4, "CursorReverseReads", "3028FFFE3228FFFC3428FFFA5D88", 31, 0, "302032203420", "3028FFFE3228FFFC3428FFFA5D88", "302032203420")]
    public void SelectStagedOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string classic, string twenty, string later) =>
        CheckStaged(target, model, bytes, cycles, shape, input, flags, dead, target switch
        {
            M68kCpuTarget.M68000 => classic,
            M68kCpuTarget.M68020 => twenty,
            _ => later
        });

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BoundedKnownByte", "72F674091001B3000280000000FFB580", 1, 6, "7009")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "BoundedKnownWord", "72F674093001B34002800000FFFFB580", 31, 6, "72F63001464002800000FFFF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "BoundedIndependentSource", "76F672F674091003B3000280000000FFB580", 31, 14, "76F6100346000280000000FF")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "BoundedKnownRight", "72F974061002B3000280000000FFB580", 31, 6, "7406100246000280000000FF")]
    [CpuBudget(22, 76, 22, 14, 22, 9, 22, 9, "BoundedCopyPair", "2A071200B9010281000000FFB781BB812E012A002207D288BB812001", 31, 34, "1200B9010281000000FFB781B3872207D288B380")]
    [CpuBudget(16, 58, 16, 11, 16, 8, 16, 8, "BoundedFoldXor", "78FE76012A071200B9010281000000FFB781BB812E012A002207D288BB812001", 31, 58, "72FF12004681B3872207D288B380")]
    public void CombineStagedOperandsWithinBudget(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string expected) =>
        CheckStaged(target, model, bytes, cycles, shape, input, flags, dead, expected,
            M68kPeepholeOptimizationMode.Bounded);

    [Theory]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, 2, 2, "3F400008")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, 0, 2, "3F40000A")]
    [CpuBudget(14, 56, 14, 13, 14, 4, 14, 4, 3, 1, "3F4000081F40000A")]
    public void PartialFrameClear(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        int start, int width, string writes)
    {
        var a = new M68kAssembler();
        M68kCodeGenerator.EmitPartialFrameClear(a, 8 + start, width);
        EmitSequence(a, writes + "4E75");
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        var before = Convert.FromHexString("42AF0008" + writes + "4E75");
        Assert.Equal(bytes, code.Length);
        Assert.Equal(before.Length, code.Length);
        foreach (uint value in new uint[] { 0, 1, 0xAA55, uint.MaxValue })
        {
            var old = Execute(before, model, 128, 31, value);
            var result = Execute(code, model, 128, 31, value);
            Assert.Equal(old.Memory, result.Memory);
            Assert.Equal(old.Registers, result.Registers);
            Assert.Equal(old.Flags, result.Flags);
            Assert.InRange(result.Cycles, 1, Math.Min(old.Cycles, cycles));
            output.WriteLine($"BENCH {target} Partial{start} {bytes} {result.Cycles} {bytes} {old.Cycles}");
        }
    }

    private void CheckStaged(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int flags, int dead, string expected,
        M68kPeepholeOptimizationMode mode = M68kPeepholeOptimizationMode.FixedPoint)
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
            extra: [0x80000001, 0x7FFFFFFE, 0xFFFF0000, 0xAAAA5555, 0xFFFFFF80], mode: mode);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
        Assert.All(a.GetInstructionStream(), op => Assert.True(op.IsDecoded));
    }
}
