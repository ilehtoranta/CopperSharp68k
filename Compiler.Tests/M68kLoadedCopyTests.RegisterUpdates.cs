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
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReturnOpQuick", "5681")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReturnOpSubtract", "5181")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "ReturnOpNegative", "4481")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "ReturnOpInvert", "4681")]
    [CpuBudget(4, 28, 4, 8, 4, 2, 4, 2, "ReturnOpRotate", "E599")]
    [CpuBudget(4, 20, 4, 6, 4, 2, 4, 2, "ReturnOpSign", "48C1")]
    [CpuBudget(4, 20, 4, 6, 4, 2, 4, 2, "ReturnOpSwap", "4841")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ReturnOpImmediate", "02810000FFFC")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ReturnOpWord", "5241")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "ReturnOpByte", "06010011")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ReturnOpFlags", "5681")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ReturnOpCopied", "5681")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "ReturnOpPartial", "5241")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ReturnOpExtend", "D181")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ReturnOpOther", "5682")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ReturnOpEntry", "5681")]
    [CpuBudget(8, 30, 8, 7, 8, 4, 8, 4, "ReturnOpChain", "4081")]
    [CpuBudget(4, 26, 4, 7, 4, 2, 4, 2, "ReturnOpShift", "E289")]
    [CpuBudget(6, 30, 6, 8, 6, 3, 6, 3, "ReturnOpShiftFlags", "E289")]
    [CpuBudget(6, 30, 6, 8, 6, 3, 6, 3, "ReturnOpShiftCopy", "E289")]
    [CpuBudget(6, 30, 6, 8, 6, 3, 6, 3, "ReturnOpShiftBoth", "E289")]
    public void InPlaceReturnOperationsPreserveWidthAndFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string operation)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2200); // MOVE.L D0,D1
        if (shape == "ReturnOpEntry") a.Mark("entry:alu");
        EmitSequence(a, operation);
        a.EmitWord(0x2001);
        bool literal = shape is "ReturnOpExtend" or "ReturnOpOther" or "ReturnOpEntry" or "ReturnOpChain";
        bool flags = literal || shape is "ReturnOpFlags" or "ReturnOpPartial" or "ReturnOpShiftFlags" or "ReturnOpShiftBoth";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape is not ("ReturnOpCopied" or "ReturnOpShiftCopy" or "ReturnOpShiftBoth"),
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend,
            flags ? 31 : 16, keepLiteral: literal);
        if (shape == "ReturnOpQuick") Assert.Equal("56804E75", Convert.ToHexString(code));
        if (shape is "ReturnOpFlags" or "ReturnOpCopied") Assert.Equal("568022004E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "ParkedTwo")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "ParkedThree")]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, "ParkedFlags")]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, "ParkedLive")]
    [CpuBudget(16, 56, 16, 11, 16, 8, 16, 8, "ParkedWrite")]
    [CpuBudget(18, 60, 18, 12, 18, 9, 18, 9, "ParkedSource")]
    [CpuBudget(14, 48, 14, 10, 14, 7, 14, 7, "ParkedEntry")]
    [CpuBudget(14, 52, 14, 10, 14, 7, 14, 7, "ParkedRead")]
    public void BypassIntegerCopiesThroughAnAddressRegister(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "224024095282"); // park D0 in A1, copy to D2, increment D2
        if (shape == "ParkedEntry") a.Mark("entry:copies");
        if (shape == "ParkedSource") EmitSequence(a, "52802800");
        if (shape == "ParkedWrite") a.EmitWord(0x5489);
        if (shape == "ParkedRead") a.EmitWord(0xD5C9); // ADDA.L A1,A2
        EmitSequence(a, "2609B782");
        if (shape is not ("ParkedTwo" or "ParkedLive" or "ParkedRead")) a.EmitWord(0x2009);
        bool flags = shape == "ParkedFlags";
        bool fold = flags || shape is "ParkedTwo" or "ParkedThree";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            deadBase: shape != "ParkedLive", keepLiteral: !fold);
        if (fold) Assert.DoesNotContain("2240", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "MaskScratchOr", "70018280")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "MaskScratchAnd", "70F8C280")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "MaskScratchXor", "707FB181")]
    [CpuBudget(12, 40, 12, 9, 12, 5, 12, 5, "MaskScratchFlags", "701F8280")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "MaskScratchAddress", "70038280")]
    [CpuBudget(12, 40, 12, 9, 12, 5, 12, 5, "MaskScratchAddressFlags", "7080C280")]
    [CpuBudget(14, 48, 14, 10, 14, 7, 14, 7, "MaskScratchLive", "70018280")]
    [CpuBudget(12, 48, 12, 9, 12, 6, 12, 6, "MaskScratchWritten", "70018280")]
    [CpuBudget(16, 56, 16, 11, 16, 8, 16, 8, "MaskScratchSource", "70018280")]
    [CpuBudget(12, 48, 12, 9, 12, 6, 12, 6, "MaskScratchRead", "70018280")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "MaskScratchNegativeOr", "70FF8280")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "MaskScratchPositiveAnd", "701FC280")]
    [CpuBudget(8, 34, 8, 7, 8, 4, 8, 4, "MaskScratchNegativeXor", "70FFB181")]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, "MaskScratchTarget", "70018680")]
    [CpuBudget(14, 48, 14, 10, 14, 7, 14, 7, "MaskScratchEntry", "70018280")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "MaskScratchWrongSource", "70018282")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "MaskScratchOther", "7001D280")]
    public void MaskOperandCanFreeTheSavedRegister(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string operand)
    {
        bool address = shape is "MaskScratchAddress" or "MaskScratchAddressFlags" or "MaskScratchOr" or
            "MaskScratchAnd" or "MaskScratchXor";
        var a = new M68kAssembler();
        // Keep D0 in A1 or D3 while a derived copy in D2 is modified.
        EmitSequence(a, address ? "224024095682" : "260024035682");
        if (shape == "MaskScratchRead") a.EmitWord(0xD483);
        if (shape == "MaskScratchWritten") a.EmitWord(0x5483);
        if (shape == "MaskScratchSource") EmitSequence(a, "54802800");
        EmitSequence(a, operand[..4]);
        if (shape == "MaskScratchEntry") a.Mark("entry:mask");
        EmitSequence(a, operand[4..]);
        a.EmitWord(address ? (ushort)0x2009 : (ushort)0x2003);
        bool flags = shape is "MaskScratchFlags" or "MaskScratchAddressFlags";
        // Other passes can still coalesce copies in the negative cases.
        bool literal = shape is "MaskScratchLive" or "MaskScratchEntry";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            deadBase: address, keepLiteral: literal, deadData: address || shape == "MaskScratchLive" ? 0 : 8);
        if (shape == "MaskScratchOr") Assert.Equal("24005682004100014E75", Convert.ToHexString(code));
        if (flags) Assert.EndsWith("4A804E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RelayByte")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RelayWord")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RelayLong")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RelayLoad")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RelayAlias")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayLive")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayWrongRegister")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayNarrower")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayWider")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayIndependent")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RelayObservable")]
    public void ReuseMoveFlagsOnlyAtTheSameWidth(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int width = shape switch
        {
            "RelayByte" or "RelayWider" => 0x1000,
            "RelayWord" => 0x3000,
            _ => 0x2000
        };
        bool other = shape == "RelayWrongRegister";
        a.EmitWord((ushort)(width | (other ? 1 : 0x800) | (shape == "RelayLoad" ? 0x18 : 0)));
        if (shape == "RelayIndependent") a.Mark("entry:consume");
        if (shape == "RelayObservable")
            a.SetInstructionEffects(a.Offset, new(16, 2, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        int final = shape switch { "RelayNarrower" => 0x3000, "RelayWider" => 0x2000, _ => width };
        a.EmitWord((ushort)(final | (shape == "RelayAlias" ? 4 : 0x204)));
        bool literal = shape is "RelayLive" or "RelayWrongRegister" or "RelayNarrower" or
            "RelayWider" or "RelayIndependent" or "RelayObservable";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape is not ("RelayAlias" or "RelayLive"),
            M68kConditionCodeSet.All, 31, keepLiteral: literal, deadData: shape == "RelayAlias" ? 1 : 0);
    }

    [Theory]
    [CpuBudget(10, 50, 10, 12, 10, 5, 10, 5, "ShiftPrefixRight")]
    [CpuBudget(10, 50, 10, 14, 10, 5, 10, 5, "ShiftPrefixLeft")]
    [CpuBudget(10, 50, 10, 12, 10, 5, 10, 5, "ShiftPrefixSigned")]
    [CpuBudget(10, 50, 10, 14, 10, 5, 10, 5, "ShiftPrefixRotateLeft")]
    [CpuBudget(10, 50, 10, 14, 10, 5, 10, 5, "ShiftPrefixRotateRight")]
    [CpuBudget(10, 56, 10, 12, 10, 5, 10, 5, "ShiftPrefixEight")]
    [CpuBudget(10, 62, 10, 12, 10, 5, 10, 5, "ShiftPrefixLargerFirst")]
    [CpuBudget(10, 54, 10, 13, 10, 5, 10, 5, "ShiftPrefixDifferentDirection")]
    [CpuBudget(10, 54, 10, 12, 10, 5, 10, 5, "ShiftPrefixOtherSource")]
    [CpuBudget(8, 50, 8, 11, 8, 4, 8, 4, "ShiftPrefixSelf")]
    [CpuBudget(10, 54, 10, 12, 10, 5, 10, 5, "ShiftPrefixEntry")]
    [CpuBudget(10, 54, 10, 14, 10, 5, 10, 5, "ShiftPrefixExtend")]
    [CpuBudget(10, 50, 10, 10, 10, 5, 10, 5, "ShiftPrefixWord")]
    public void ReuseOnlyCompatibleImmediateShifts(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        int kind = shape switch
        {
            "ShiftPrefixLeft" => 0xE188,
            "ShiftPrefixSigned" => 0xE080,
            "ShiftPrefixRotateLeft" => 0xE198,
            "ShiftPrefixRotateRight" => 0xE098,
            "ShiftPrefixExtend" => 0xE090,
            "ShiftPrefixWord" => 0xE048,
            _ => 0xE088
        };
        int initial = shape == "ShiftPrefixLargerFirst" ? 6 : 2;
        int final = shape == "ShiftPrefixEight" ? 8 : 5;
        int tmp = shape == "ShiftPrefixSelf" ? 0 : 1;
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x2000 | tmp << 9));
        a.EmitWord((ushort)(kind | initial << 9 | tmp));
        if (shape == "ShiftPrefixEntry") a.Mark("entry:second");
        a.EmitWord(shape == "ShiftPrefixOtherSource" ? (ushort)0x2403 : (ushort)0x2400);
        if (shape == "ShiftPrefixDifferentDirection") kind ^= 0x100;
        a.EmitWord((ushort)(kind | (final & 7) << 9 | 2));
        bool shared = target == M68kCpuTarget.M68000 && shape is
            "ShiftPrefixRight" or "ShiftPrefixLeft" or "ShiftPrefixSigned" or
            "ShiftPrefixRotateLeft" or "ShiftPrefixRotateRight" or "ShiftPrefixEight";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, sameSize: shared, keepLiteral: !shared && tmp != 0);
        if (shared) Assert.Contains($"2401{kind | (final - initial) << 9 | 2:X4}", Convert.ToHexString(code));
    }
}
