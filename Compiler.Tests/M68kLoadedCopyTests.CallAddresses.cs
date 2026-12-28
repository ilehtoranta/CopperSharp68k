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
    [CpuBudget(18, 88, 18, 21, 18, 9, 18, 9, "KeepBaseArgument")]
    [CpuBudget(14, 76, 14, 19, 14, 7, 14, 7, "KeepBaseInverse")]
    [CpuBudget(14, 76, 14, 19, 14, 7, 14, 7, "KeepBaseStack")]
    [CpuBudget(20, 130, 20, 31, 20, 12, 20, 12, "KeepBasePair")]
    [CpuBudget(22, 100, 22, 24, 22, 11, 22, 11, "KeepBasePath")]
    [CpuBudget(20, 92, 20, 22, 20, 10, 20, 10, "KeepBaseWritten")]
    [CpuBudget(24, 108, 24, 25, 24, 12, 24, 12, "KeepBaseHidden")]
    [CpuBudget(22, 100, 22, 25, 22, 11, 22, 11, "KeepBaseUnknown")]
    [CpuBudget(22, 100, 22, 23, 22, 11, 22, 11, "KeepBaseChange")]
    [CpuBudget(24, 104, 24, 24, 24, 12, 24, 12, "KeepBaseUse")]
    [CpuBudget(20, 92, 20, 22, 20, 10, 20, 10, "KeepBaseOpaque")]
    [CpuBudget(20, 92, 20, 22, 20, 10, 20, 10, "KeepBasePublic")]
    [CpuBudget(20, 92, 20, 22, 20, 10, 20, 10, "KeepBaseUnbalanced")]
    [CpuBudget(24, 130, 24, 30, 24, 12, 24, 12, "KeepBaseNested")]
    [CpuBudget(28, 142, 28, 32, 28, 14, 28, 14, "KeepBaseNestedWrite")]
    [CpuBudget(22, 106, 22, 25, 22, 11, 22, 11, "KeepBaseTail")]
    [CpuBudget(26, 118, 26, 27, 26, 13, 26, 13, "KeepBaseTailWrite")]
    [CpuBudget(24, 108, 24, 25, 24, 12, 24, 12, "KeepBaseJoin")]
    [CpuBudget(28, 116, 28, 27, 28, 14, 28, 14, "KeepBaseJoinWrite")]
    [CpuBudget(26, 112, 26, 26, 26, 13, 26, 13, "KeepBaseJoinSource")]
    [CpuBudget(26, 218, 26, 60, 26, 20, 26, 20, "KeepBaseLoop")]
    [CpuBudget(32, 266, 32, 69, 32, 29, 32, 29, "KeepBaseLoopWrite")]
    [CpuBudget(24, 218, 24, 60, 24, 21, 24, 21, "KeepBaseLoopFirst")]
    [CpuBudget(16, 80, 16, 20, 16, 8, 16, 8, "KeepBaseStackStage")]
    public void ReuseArgumentAddressesOnlyAcrossInspectedPaths(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:store", entry = "method:forward", done = "method:store:BB1";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        a.EmitWord(0x3080); // MOVE.W D0,(A0)
        if (shape is "KeepBasePath" or "KeepBaseHidden")
        {
            a.EmitBranch(M68kCondition.NotEqual, done);
            a.EmitWord(shape == "KeepBaseHidden" ? (ushort)0x5488 : (ushort)0x7201);
            a.Mark(done);
        }
        if (shape == "KeepBaseWritten") a.EmitWord(0x5488);
        if (shape is "KeepBaseNestedWrite" or "KeepBaseTailWrite") a.EmitWord(0x5888);
        if (shape == "KeepBaseUnknown") a.EmitWord(0x3218);
        a.EmitWord(0x4E75);
        a.Mark(helper + ":end");
        string targetName = helper;
        if (shape is "KeepBaseNested" or "KeepBaseNestedWrite" or "KeepBaseTail" or "KeepBaseTailWrite")
        {
            targetName = "method:wrapper";
            a.Mark(targetName);
            if (shape is "KeepBaseTail" or "KeepBaseTailWrite")
            {
                a.EmitWord(0x5280);
                a.EmitBranch(M68kCondition.True, helper);
            }
            else
            {
                a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                    1, 3, 0xFD, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
                a.EmitBsr(helper);
                a.EmitWord(0x5280);
                a.EmitWord(0x4E75);
            }
            a.Mark(targetName + ":end");
        }
        a.Mark(entry);
        bool sp = shape is "KeepBaseStack" or "KeepBaseStackStage";
        bool loop = shape is "KeepBaseLoop" or "KeepBaseLoopWrite" or "KeepBaseLoopFirst";
        ushort load = sp ? (ushort)0x43D7 : (ushort)0x2044;
        if (shape == "KeepBaseInverse") a.EmitWord(0x2808);
        else
        {
            if (!sp) EmitSequence(a, "28095280"); // D4 = A1, D0++
            if (shape != "KeepBaseLoopFirst") a.EmitWord(load);
        }
        if (shape == "KeepBaseStackStage") a.EmitWord(0x45D7); // LEA (A7),A2
        if (loop)
        {
            if (shape != "KeepBaseLoopFirst") a.EmitWord(0x3080); // observe the preheader base
            a.EmitWord(0x7602);
            a.Mark("method:forward:BB1");
            a.EmitWord(load);
        }
        for (int i = 0; i < (shape == "KeepBasePair" ? 2 : 1); i++)
        {
            if (shape != "KeepBaseOpaque")
                a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                    1, 3, 0xFD, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.All, M68kMemorySet.All, shape == "KeepBaseUnbalanced" ? null : 0, true, false));
            a.EmitBsr(targetName);
        }
        if (loop)
        {
            if (shape == "KeepBaseLoopWrite") EmitSequence(a, "54882408");
            a.EmitDbra(3, "method:forward:BB1");
        }
        if (shape is "KeepBaseJoin" or "KeepBaseJoinWrite" or "KeepBaseJoinSource")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, "method:forward:BB2");
            if (shape == "KeepBaseJoinWrite") EmitSequence(a, "54882408");
            else a.EmitWord(shape == "KeepBaseJoinSource" ? (ushort)0x5484 : (ushort)0x5280);
            a.Mark("method:forward:BB2");
        }
        if (shape == "KeepBaseChange") a.EmitWord(0x5484);
        if (shape == "KeepBaseUse") EmitSequence(a, "54882608");
        if (shape == "KeepBasePublic") a.Mark("second_entry");
        if (!loop) a.EmitWord(shape == "KeepBaseStackStage" ? (ushort)0x224A : load);
        a.EmitWord(0x7201);
        bool remove = shape is "KeepBaseArgument" or "KeepBaseInverse" or "KeepBaseStack" or "KeepBasePath" or
            "KeepBasePair" or "KeepBaseNested" or "KeepBaseTail" or "KeepBaseJoin" or "KeepBaseLoop" or "KeepBaseStackStage";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !remove && shape != "KeepBaseWritten", method: entry);
        if (shape == "KeepBaseWritten") Assert.EndsWith("204472014E75", Convert.ToHexString(code));
        if (shape == "KeepBaseLoop") Assert.DoesNotContain("76022044", Convert.ToHexString(code));
        if (shape == "KeepBaseLoopWrite") Assert.Contains("76022044", Convert.ToHexString(code));
        if (remove && !loop)
            Assert.False(Convert.ToHexString(code).EndsWith($"{load:X4}72014E75", StringComparison.Ordinal));
    }

    [Theory]
    [CpuBudget(16, 72, 16, 17, 16, 6, 16, 6, "StagedFrameOverwritten")]
    [CpuBudget(18, 72, 18, 18, 18, 7, 18, 7, "StagedFrameRead")]
    [CpuBudget(16, 72, 16, 17, 16, 6, 16, 6, "StagedFrameReturned")]
    [CpuBudget(24, 92, 24, 22, 24, 10, 24, 10, "StagedFrameSomePath")]
    [CpuBudget(18, 114, 18, 26, 18, 9, 18, 9, "StagedFrameAcrossTwo")]
    [CpuBudget(20, 114, 20, 27, 20, 10, 20, 10, "StagedFrameSecond")]
    [CpuBudget(18, 76, 18, 18, 18, 7, 18, 7, "StagedFrameUnknown")]
    public void RemoveFrameAddressesOnlyWhenAllCallsIgnoreTheInput(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:adjust", observer = "method:read", entry = "method:stage";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        a.EmitWord(0x5280);
        a.EmitWord(0x4E75);
        a.Mark(helper + ":end");
        a.Mark(observer);
        a.EmitWord(0x220A); // MOVE.L A2,D1
        a.EmitWord(0x4E75);
        a.Mark(observer + ":end");
        a.Mark(entry);
        a.EmitWord(0x45D7);
        Invoke(shape == "StagedFrameRead" ? observer : helper);
        if (shape == "StagedFrameAcrossTwo") Invoke(helper);
        if (shape == "StagedFrameSecond") Invoke(observer);
        if (shape == "StagedFrameSomePath")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, "method:stage:BB1");
            a.EmitWord(0x220A);
            a.Mark("method:stage:BB1");
        }
        if (shape != "StagedFrameReturned") a.EmitWord(0x2449);
        bool remove = shape is "StagedFrameOverwritten" or "StagedFrameAcrossTwo";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !remove, method: entry);
        if (remove) Assert.DoesNotContain("45D7", Convert.ToHexString(code));

        void Invoke(string name)
        {
            if (shape != "StagedFrameUnknown")
                a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                    1, 3, 0xFC, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
            a.EmitBsr(name);
        }
    }

    [Theory]
    [CpuBudget(22, 94, 22, 24, 22, 9, 22, 9, "LeafBitsWord")]
    [CpuBudget(20, 90, 20, 23, 20, 9, 20, 9, "LeafBitsByte")]
    [CpuBudget(18, 86, 18, 22, 18, 8, 18, 8, "LeafBitsMask")]
    [CpuBudget(22, 94, 22, 24, 22, 9, 22, 9, "LeafBitsIndex")]
    [CpuBudget(24, 102, 24, 25, 24, 9, 24, 9, "LeafBitsLong")]
    [CpuBudget(24, 102, 24, 25, 24, 9, 24, 9, "LeafBitsSameLong")]
    [CpuBudget(24, 98, 24, 25, 24, 9, 24, 9, "LeafBitsLongIndex")]
    [CpuBudget(26, 110, 26, 27, 26, 10, 26, 10, "LeafBitsReadBack")]
    [CpuBudget(22, 94, 22, 24, 22, 8, 22, 8, "LeafBitsReturned")]
    [CpuBudget(24, 98, 24, 25, 24, 9, 24, 9, "LeafBitsOpaque")]
    [CpuBudget(24, 98, 24, 25, 24, 9, 24, 9, "LeafBitsPublic")]
    [CpuBudget(24, 98, 24, 25, 24, 9, 24, 9, "LeafBitsPartial")]
    [CpuBudget(24, 98, 24, 25, 24, 9, 24, 9, "LeafBitsFlags")]
    [CpuBudget(26, 102, 26, 26, 26, 10, 26, 10, "LeafBitsAliased")]
    [CpuBudget(28, 140, 28, 34, 28, 12, 28, 12, "LeafBitsNested")]
    [CpuBudget(28, 140, 28, 34, 28, 11, 28, 11, "LeafBitsEscapes")]
    public void NarrowArgumentsNeedAnExactEntryAndNoObservedHighBits(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:store", entry = "method:pass";
        var a = new M68kAssembler();
        if (shape != "LeafBitsPublic") a.InductionHelpers.Add(helper);
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        EmitSequence(a, shape switch
        {
            "LeafBitsIndex" => "31800000", // MOVE.W D0,(A0,D0.W)
            "LeafBitsSameLong" => "21800000",
            "LeafBitsLongIndex" => "31800800",
            "LeafBitsLong" => "21801800",
            "LeafBitsByte" => "11801800",
            _ => "31801800" // MOVE.W D0,(A0,D1.L)
        });
        if (shape == "LeafBitsReadBack") a.EmitWord(0x2280);
        if (shape == "LeafBitsAliased") a.EmitWord(0x2240); // MOVEA.L D0,A1
        if (shape == "LeafBitsPartial") a.EmitWord(0x4240);
        else if (shape is not ("LeafBitsReturned" or "LeafBitsEscapes")) a.EmitWord(0x7001);
        a.EmitWord(0x4E75);
        a.Mark(helper + ":end");
        string targetName = helper;
        if (shape is "LeafBitsNested" or "LeafBitsEscapes")
        {
            targetName = "method:wrap";
            a.InductionHelpers.Add(targetName);
            a.Mark(targetName);
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                3, 3, 3, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
            a.EmitBsr(helper);
            a.EmitWord(0x2280);
            a.EmitWord(0x4E75);
            a.Mark(targetName + ":end");
        }
        a.Mark(entry);
        a.EmitWord(0x7202);
        EmitSequence(a, shape == "LeafBitsMask" ? "02800000FFFF" : "203C00010180");
        if (shape != "LeafBitsOpaque")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                3, 3, 3, 3, shape == "LeafBitsFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr(targetName);
        a.EmitWord(0x7201);
        bool narrow = shape is "LeafBitsWord" or "LeafBitsByte" or "LeafBitsMask" or "LeafBitsIndex" or "LeafBitsNested";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            keepLiteral: !narrow, method: entry);
        string hex = Convert.ToHexString(code);
        if (narrow)
        {
            Assert.DoesNotContain("02800000FFFF", hex);
            Assert.DoesNotContain("203C00010180", hex);
        }
    }

    [Theory]
    [CpuBudget(20, 106, 20, 24, 20, 8, 20, 8, "KeepPointerSimple")]
    [CpuBudget(20, 106, 20, 24, 20, 8, 20, 8, "KeepPointerMovem")]
    [CpuBudget(20, 106, 20, 24, 20, 8, 20, 8, "KeepPointerSingle")]
    [CpuBudget(46, 202, 46, 45, 46, 18, 46, 18, "KeepPointerStack")]
    [CpuBudget(44, 190, 44, 43, 44, 18, 44, 18, "KeepPointerScratch")]
    [CpuBudget(42, 186, 42, 42, 42, 17, 42, 17, "KeepPointerData")]
    [CpuBudget(42, 186, 42, 42, 42, 17, 42, 17, "KeepPointerNamed")]
    [CpuBudget(26, 122, 26, 27, 26, 9, 26, 9, "KeepPointerMask")]
    [CpuBudget(40, 182, 40, 41, 40, 16, 40, 16, "KeepPointerLive")]
    [CpuBudget(40, 182, 40, 41, 40, 16, 40, 16, "KeepPointerFlags")]
    [CpuBudget(42, 186, 42, 42, 42, 17, 42, 17, "KeepPointerOpaque")]
    [CpuBudget(40, 182, 40, 41, 40, 16, 40, 16, "KeepPointerSecondRestore")]
    [CpuBudget(42, 140, 42, 33, 42, 13, 42, 13, "KeepPointerUnreachable")]
    [CpuBudget(40, 182, 40, 41, 40, 16, 40, 16, "KeepPointerHiddenCall")]
    public void KeepPointersOnlyAcrossInspectedIntegerLeaves(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:leaf", entry = "method:forward";
        bool movem = shape == "KeepPointerMovem", single = shape == "KeepPointerSingle";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        if (shape == "KeepPointerStack") EmitSequence(a, "222F0004B340"); // include saved A2
        if (shape == "KeepPointerScratch") a.EmitWord(0x2040); // change A0
        if (shape == "KeepPointerData") a.EmitWord(0xB540); // EOR.W D2,D0
        if (shape == "KeepPointerUnreachable") a.EmitWord(0x4E75);
        EmitSequence(a, "E148524002800000FFFF4E75");
        a.Mark(helper + ":end");
        a.Mark(entry);
        if (movem) EmitSequence(a, "48E720202449");
        else if (single) a.EmitWord(0x2F02);
        else EmitSequence(a, "2F0248522449");
        a.EmitWord(0x2408);
        if (shape == "KeepPointerNamed") a.Mark("public:middle");
        if (shape != "KeepPointerOpaque")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                shape == "KeepPointerData" ? (ushort)5 : (ushort)1, 3,
                shape == "KeepPointerHiddenCall" ? (ushort)0xFD : (ushort)0xFC, 3,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr(helper);
        a.EmitWord(0x2042);
        if (!single) a.EmitWord(shape == "KeepPointerSecondRestore" ? (ushort)0x2242 : (ushort)0x224A);
        EmitSequence(a, shape == "KeepPointerMask" ? "0280000000FF" : "02800000FFFF");
        a.EmitWord(shape == "KeepPointerLive" ? (ushort)0x2202 : (ushort)0x7201);
        if (movem) EmitSequence(a, "4CDF0404");
        else if (single) a.EmitWord(0x241F);
        else EmitSequence(a, "245F241F");
        bool flags = shape == "KeepPointerFlags";
        bool unchanged = shape is "KeepPointerScratch" or "KeepPointerOpaque" or "KeepPointerNamed";
        bool removed = shape is "KeepPointerSimple" or "KeepPointerSingle" or "KeepPointerMovem" or "KeepPointerMask";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            keepLiteral: unchanged, method: entry);
        string hex = Convert.ToHexString(code);
        if (removed)
        {
            Assert.DoesNotContain("2408", hex);
            if (shape == "KeepPointerMask") Assert.Contains("0280000000FF", hex);
            else Assert.EndsWith("72014E75", hex);
        }
        else if (!unchanged)
        {
            // A0 survives the call, but the live data, mask and stack slots remain.
            Assert.Contains("2F0248522449240861", hex);
            Assert.DoesNotContain("2042", hex);
            Assert.Contains("02800000FFFF", hex);
            Assert.EndsWith("245F241F4E75", hex);
        }
    }
}
