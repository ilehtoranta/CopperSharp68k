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
    [CpuBudget(16, 368, 16, 81, 16, 44, 16, 44, "HeaderShort")]
    [CpuBudget(16, 418, 16, 92, 16, 50, 16, 50, "HeaderNegative")]
    [CpuBudget(16, 418, 16, 92, 16, 50, 16, 50, "HeaderBorrow")]
    [CpuBudget(16, 68, 16, 15, 16, 8, 16, 8, "HeaderOnce")]
    [CpuBudget(18, 372, 18, 83, 18, 45, 18, 45, "HeaderHeadAlignment")]
    [CpuBudget(24, 438, 24, 100, 24, 52, 24, 52, "HeaderBodyAlignment")]
    [CpuBudget(26, 438, 24, 100, 26, 52, 26, 52, "HeaderTwoAlignments")]
    [CpuBudget(20, 438, 20, 100, 20, 52, 20, 52, "HeaderNamedHead")]
    [CpuBudget(20, 438, 20, 100, 20, 52, 20, 52, "HeaderNamedBody")]
    [CpuBudget(20, 438, 20, 100, 20, 52, 20, 52, "HeaderInnerEntry")]
    [CpuBudget(20, 438, 20, 100, 20, 52, 20, 52, "HeaderEffect")]
    [CpuBudget(22, 442, 22, 101, 22, 53, 22, 53, "HeaderIncoming")]
    [CpuBudget(22, 462, 22, 108, 22, 55, 22, 55, "HeaderBetween")]
    public void RotateTwoPrivateBlocksInExecutionOrder(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string body = "method:split:BB1", head = "method:split:BB2", end = "method:split:BB3";
        var a = new M68kAssembler();
        a.EmitWord(0x7407); // MOVEQ #7,D2
        if (shape == "HeaderIncoming")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Minus, body);
        }
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(body);
        if (shape == "HeaderNamedBody") a.Mark("entry:body");
        if (shape is "HeaderBodyAlignment" or "HeaderTwoAlignments") a.RequestLongAlignment(body);
        a.EmitWord(0x12C0); // MOVE.B D0,(A1)+
        if (shape == "HeaderInnerEntry") a.Mark("entry:sum");
        if (shape == "HeaderEffect")
            a.SetInstructionEffects(a.Offset, new(17, 16, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        EmitSequence(a, "D8805382"); // ADD.L D0,D4 / SUBQ.L #1,D2
        a.EmitBranch(shape switch
        {
            "HeaderNegative" => M68kCondition.Minus,
            "HeaderBorrow" => M68kCondition.CarrySet,
            "HeaderOnce" => M68kCondition.OverflowClear,
            _ => M68kCondition.Equal
        }, end);
        a.Mark(head);
        if (shape == "HeaderNamedHead") a.Mark("entry:head");
        if (shape is "HeaderHeadAlignment" or "HeaderTwoAlignments") a.RequestLongAlignment(head);
        a.EmitWord(0x1018); // MOVE.B (A0)+,D0
        if (shape == "HeaderBetween") a.EmitBranch(M68kCondition.Minus, body);
        a.EmitWord(0xB580); // EOR.L D2,D0
        a.EmitBranch(M68kCondition.True, body);
        a.Mark(end);
        bool rotated = shape is "HeaderShort" or "HeaderNegative" or "HeaderBorrow" or
            "HeaderOnce" or "HeaderHeadAlignment";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !rotated && shape != "HeaderIncoming" &&
                !(target == M68kCpuTarget.M68020 && shape == "HeaderTwoAlignments"));
        if (target == M68kCpuTarget.M68020 && shape == "HeaderTwoAlignments")
            Assert.Equal("74076000000C4E7112C0D880538267061018B58060F24E75", Convert.ToHexString(code));
        if (rotated) Assert.Contains("1018B58012C0D8805382", Convert.ToHexString(code));
        if (shape == "HeaderIncoming") Assert.Contains("6A0812C0D880538267061018B58060F2", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(16, 80, 16, 21, 16, 5, 16, 5, "AddressPushExternal")]
    [CpuBudget(16, 80, 16, 21, 16, 5, 16, 5, "AddressPushOffset")]
    [CpuBudget(14, 76, 14, 21, 14, 5, 14, 5, "AddressPushInternal")]
    [CpuBudget(14, 60, 14, 17, 14, 4, 14, 4, "AddressPushAdjacent")]
    [CpuBudget(18, 84, 18, 22, 18, 6, 18, 6, "AddressPushLive")]
    [CpuBudget(16, 80, 16, 21, 16, 5, 16, 5, "AddressPushFlags")]
    [CpuBudget(20, 88, 20, 23, 20, 7, 20, 7, "AddressPushRead")]
    [CpuBudget(14, 76, 14, 20, 14, 6, 14, 6, "AddressPushReplace")]
    [CpuBudget(18, 84, 18, 22, 18, 6, 18, 6, "AddressPushEntry")]
    [CpuBudget(24, 102, 24, 27, 24, 8, 24, 8, "AddressPushCondition")]
    [CpuBudget(20, 104, 20, 26, 20, 7, 20, 7, "AddressPushStack")]
    [CpuBudget(18, 88, 18, 22, 18, 6, 18, 6, "AddressPushClear")]
    [CpuBudget(20, 92, 20, 24, 20, 7, 20, 7, "AddressPushWord")]
    [CpuBudget(20, 92, 20, 23, 20, 7, 20, 7, "AddressPushDifferent")]
    public void PushSymbolicAddressesWithTheOriginalRelocation(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool local = shape == "AddressPushInternal";
        if (local) a.Mark("literal");
        a.EmitWord(0x227C); // MOVEA.L #literal,A1
        a.EmitAddress("literal", external: !local, addend: shape == "AddressPushOffset" ? 22 : 0);
        if (shape == "AddressPushEntry") a.Mark("entry:push");
        if (shape == "AddressPushRead") a.EmitWord(0x2409);
        if (shape == "AddressPushReplace") a.EmitWord(0x2240);
        if (shape != "AddressPushAdjacent") a.EmitWord(0x2F00);
        if (shape == "AddressPushCondition") a.EmitBranch(M68kCondition.Minus, "method:args:BB2");
        if (shape == "AddressPushStack") a.EmitWord(0x2F09);
        a.EmitWord(0x2F09); // MOVE.L A1,-(A7)
        if (shape == "AddressPushCondition")
        {
            a.EmitBranch(M68kCondition.True, "method:args:BB3");
            a.Mark("method:args:BB2");
            a.EmitWord(0x2F01);
            a.Mark("method:args:BB3");
        }
        if (shape != "AddressPushFlags") a.EmitWord(0x7601);
        if (shape == "AddressPushClear") a.EmitWord(0x93C9); // SUBA.L A1,A1
        if (shape == "AddressPushWord") a.EmitWord(0x92C9); // SUBA.W A1,A1
        if (shape == "AddressPushDifferent") a.EmitWord(0x93C8); // SUBA.L A0,A1
        a.EmitWord(0x4CDF);
        a.EmitWord(shape switch
        {
            "AddressPushAdjacent" => (ushort)0x0010,
            "AddressPushStack" => (ushort)0x0070,
            _ => (ushort)0x0030
        });
        bool folded = shape is "AddressPushExternal" or "AddressPushOffset" or "AddressPushInternal"
            or "AddressPushAdjacent" or "AddressPushClear";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: shape is not ("AddressPushLive" or "AddressPushClear" or "AddressPushWord" or "AddressPushDifferent"),
            keepLiteral: !folded && shape != "AddressPushReplace",
            symbols: local ? null : new Dictionary<string, uint> { ["literal"] = 0x80003040 });
        string hex = Convert.ToHexString(code);
        if (shape == "AddressPushReplace") Assert.Contains("22402F002F09", hex);
        if (shape == "AddressPushAdjacent") Assert.Contains("2F3C80003040", hex);
        if (shape == "AddressPushInternal") Assert.Contains("487AFFFC", hex);
        if (shape is "AddressPushExternal" or "AddressPushClear") Assert.Contains("487980003040", hex);
        if (shape == "AddressPushOffset") Assert.Contains("487980003056", hex);
    }
}
