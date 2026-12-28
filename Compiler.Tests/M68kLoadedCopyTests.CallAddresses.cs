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

    [Theory]
    [CpuBudget(16, 60, 16, 14, 16, 5, 16, 5, "FrameAliasPush")]
    [CpuBudget(24, 112, 24, 26, 24, 9, 24, 9, "FrameAliasCall")]
    [CpuBudget(32, 164, 32, 43, 32, 11, 32, 11, "FrameAliasNested")]
    [CpuBudget(16, 60, 16, 14, 16, 5, 16, 5, "FrameAliasSub")]
    [CpuBudget(16, 60, 16, 14, 16, 5, 16, 5, "FrameAliasLong")]
    [CpuBudget(16, 60, 16, 14, 16, 5, 16, 5, "FrameAliasLargeSub")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "FrameAliasReg")]
    [CpuBudget(14, 56, 14, 14, 14, 5, 14, 5, "FrameAliasAbsolute")]
    [CpuBudget(16, 56, 16, 12, 16, 5, 16, 5, "FrameAliasBias")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasWrong")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasX")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasOverflow")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasCarry")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasEntry")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasInside")]
    [CpuBudget(26, 120, 26, 27, 26, 10, 26, 10, "FrameAliasScratch")]
    [CpuBudget(26, 120, 26, 27, 26, 10, 26, 10, "FrameAliasOpaque")]
    [CpuBudget(26, 116, 26, 27, 26, 10, 26, 10, "FrameAliasClobber")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasOverride")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "FrameAliasStackEntry")]
    [CpuBudget(14, 56, 14, 14, 14, 5, 14, 5, "FrameAliasStackIndex")]
    public void ReuseOnlyProvenFrameAddresses(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:leaf", entry = "method:frame";
        string variant = shape["FrameAlias".Length..];
        bool call = variant is "Call" or "Nested" or "Scratch" or "Opaque" or "Clobber";
        bool fold = variant is "Push" or "Call" or "Nested" or "Sub" or "Long" or "LargeSub" or
            "Reg" or "Absolute" or "Bias" or "StackIndex";
        var a = new M68kAssembler();
        if (call)
        {
            a.EmitBranch(M68kCondition.True, entry);
            a.Mark(helper);
            a.EmitWord(variant == "Clobber" ? (ushort)0x2640 : (ushort)0x5281);
            a.EmitWord(0x4E75);
            a.Mark(helper + ":end");
        }
        a.Mark(entry);
        a.EmitWord(variant == "Scratch" ? (ushort)0x43EF : (ushort)0x47EF); // LEA d16(SP),A1 or A3
        a.EmitWord(variant switch
        {
            "Wrong" => 6, "Long" => 324, "LargeSub" => 0xFEBC,
            "Sub" => 0xFFF8, _ => 4
        });
        if (variant == "Inside") a.Mark("public:middle");
        if (variant == "Absolute") EmitSequence(a, "48781234");
        else if (variant == "Reg") a.EmitWord(0x4850);
        else if (variant == "StackIndex") EmitSequence(a, "486F0004");
        else
        {
            a.EmitWord(0x4879);
            a.EmitAddress("literal", external: true);
        }
        if (variant == "Nested") EmitSequence(a, "48E72200");
        if (call)
        {
            if (variant != "Opaque")
                a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(3, 3, 0xFC,
                    variant == "Clobber" ? (ushort)11 : (ushort)3, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
            a.EmitBsr(helper);
        }
        if (variant == "Nested") EmitSequence(a, "4CDF0044");
        if (variant != "Bias") a.EmitWord(0x281F); // MOVE.L (SP)+,D4
        if (variant == "Entry") a.Mark("public:argument");
        a.EmitWord(0x200F);
        if (variant == "StackEntry") a.Mark("public:add");
        if (variant == "Override")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(1, 1, 0, 0,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, variant switch
        {
            "Bias" => "5080", "Sub" => "5180", "Long" => "068000000144", "LargeSub" => "048000000144", _ => "5880"
        });
        if (variant == "Bias") a.EmitWord(0x588F);
        var live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | (variant switch
        {
            "X" => M68kConditionCodeSet.Extend, "Overflow" => M68kConditionCodeSet.Overflow,
            "Carry" => M68kConditionCodeSet.Carry, _ => M68kConditionCodeSet.None
        });
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, (int)live,
            keepLiteral: !fold, symbols: new Dictionary<string, uint> { ["literal"] = 0x80004000 }, method: entry);
        if (fold) Assert.Contains("200B", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(20, 68, 20, 13, 20, 7, 20, 7, "FrameShiftSub")]
    [CpuBudget(20, 68, 20, 13, 20, 7, 20, 7, "FrameShiftAdd")]
    [CpuBudget(22, 72, 22, 14, 22, 8, 22, 8, "FrameShiftAddress")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "FrameShiftClear")]
    public void InvalidateAliasesOnUnknownStackAdjustments(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        if (shape == "FrameShiftClear")
        {
            EmitSequence(a, "224093C9"); // MOVEA.L D0,A1 and SUBA.L A1,A1
            var clear = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
            Assert.Equal("93C94E75", Convert.ToHexString(clear));
            return;
        }
        EmitSequence(a, "47EF00040280000000FE"); // LEA 4(SP),A3 and ANDI.L #254,D0
        bool address = shape == "FrameShiftAddress", subtract = shape != "FrameShiftAdd";
        if (address) a.EmitWord(0x2040);
        a.EmitWord(address ? (ushort)0x9FC8 : subtract ? (ushort)0x9FC0 : (ushort)0xDFC0);
        EmitSequence(a, "240F5882"); // New SP + 4 is independent of A3.
        a.EmitWord(address ? (ushort)0xDFC8 : subtract ? (ushort)0xDFC0 : (ushort)0x9FC0);
        const M68kConditionCodeSet live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, 6, keepLiteral: true);
    }

    [Theory]
    [CpuBudget(14, 46, 14, 12, 14, 6, 14, 6, "IndexedStackLea")]
    [CpuBudget(14, 46, 14, 12, 14, 6, 14, 6, "IndexedStackReg")]
    [CpuBudget(18, 62, 18, 15, 18, 7, 18, 7, "IndexedStackOffset")]
    [CpuBudget(14, 58, 14, 13, 14, 6, 14, 6, "IndexedStackClear")]
    [CpuBudget(22, 168, 22, 50, 22, 18, 22, 18, "IndexedStackLoop")]
    [CpuBudget(14, 46, 14, 12, 14, 6, 14, 6, "IndexedStackSplit")]
    [CpuBudget(24, 72, 24, 19, 24, 10, 24, 10, "IndexedStackMixed")]
    [CpuBudget(18, 58, 18, 14, 18, 8, 18, 8, "IndexedStackShift")]
    [CpuBudget(16, 50, 16, 13, 16, 7, 16, 7, "IndexedStackLive")]
    [CpuBudget(16, 50, 16, 13, 16, 7, 16, 7, "IndexedStackExport")]
    [CpuBudget(16, 50, 16, 13, 16, 7, 16, 7, "IndexedStackReturn")]
    [CpuBudget(20, 66, 20, 16, 20, 8, 20, 8, "IndexedStackRead")]
    [CpuBudget(16, 50, 16, 13, 16, 7, 16, 7, "IndexedStackOverride")]
    [CpuBudget(18, 54, 18, 14, 18, 8, 18, 8, "IndexedStackAddrIndex")]
    public void DirectIndexedStoresRequireOneStableStackBase(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string body = "method:store:BB1", other = "method:store:BB2";
        string variant = shape["IndexedStack".Length..];
        bool split = variant is "Split" or "Mixed";
        var a = new M68kAssembler();
        // Keep the original SP in D5. Temporarily base the frame in
        // traced memory to check the address and order of each write.
        EmitSequence(a, "2A0F2E487600"); // MOVE.L SP,D5 / MOVEA.L A0,SP / MOVEQ #0,D3
        if (variant == "Loop") a.EmitWord(0x7203);
        if (variant == "AddrIndex") a.EmitWord(0x2443); // MOVEA.L D3,A2
        if (split)
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, other);
            a.EmitWord(0x224F);
            a.EmitBranch(M68kCondition.True, body);
            a.Mark(other);
        }
        a.EmitWord(variant switch { "Reg" => 0x224F, "Mixed" => 0x2248, _ => 0x43D7 });
        a.Mark(body);
        if (variant == "Export") a.Mark("public:write");
        if (variant == "Return") a.MarkReturnAddress("generated:unwind_site:1");
        if (variant == "Shift") a.EmitWord(0x548F);
        if (variant == "Offset") EmitSequence(a, "23400008");
        if (variant == "Read") EmitSequence(a, "2429000C");
        if (variant == "Override")
            a.SetInstructionEffects(a.Offset, new(9, 0, 2, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.Indirect, 0, false, false));
        EmitSequence(a, variant switch
        {
            "AddrIndex" => "1380A804", "Clear" => "42B13804", _ => "13803804"
        });
        if (variant == "Loop")
        {
            a.EmitWord(0x5283);
            a.EmitDbra(1, body);
        }
        a.EmitWord(0x2E45); // MOVEA.L D5,SP

        bool fold = variant is "Lea" or "Reg" or "Offset" or "Clear" or "Loop" or "Split";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: variant != "Live", keepLiteral: !fold);
        if (fold) Assert.Contains(variant == "Clear" ? "42B73804" : "1F803804", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(22, 88, 22, 18, 22, 7, 22, 7, "PushTagTwo")]
    [CpuBudget(26, 112, 26, 22, 26, 8, 26, 8, "PushTagThree")]
    [CpuBudget(30, 136, 30, 26, 30, 9, 30, 9, "PushTagFour")]
    [CpuBudget(22, 88, 22, 18, 22, 7, 22, 7, "PushTagSecond")]
    [CpuBudget(22, 88, 22, 18, 22, 7, 22, 7, "PushTagAddress")]
    [CpuBudget(22, 88, 22, 18, 22, 7, 22, 7, "PushTagFlags")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagPressure")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagMixed")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagEntry")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagOverride")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagInside")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagWrong")]
    [CpuBudget(24, 92, 24, 19, 24, 8, 24, 8, "PushTagLow")]
    [CpuBudget(22, 88, 22, 18, 22, 8, 22, 8, "PushTagBottom")]
    [CpuBudget(22, 88, 22, 18, 24, 8, 24, 8, "PushTagAllBottom")]
    [CpuBudget(24, 92, 22, 18, 24, 8, 24, 8, "PushTagMixedData")]
    public void ReuseTagOnlyForCompatibleStackPairs(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        string variant = shape["PushTag".Length..];
        bool fold = variant is "Two" or "Three" or "Four" or "Second" or "Address" or "Flags" or "Bottom" ||
            variant == "AllBottom" && target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 ||
            variant == "MixedData" && target == M68kCpuTarget.M68020;
        var a = new M68kAssembler();
        EmitSequence(a, "2A0F2E48"); // Run the stack pushes in traced RAM.
        int count = variant switch { "Three" => 3, "Four" => 4, _ => 2 };
        for (int i = 0; i < count; i++)
        {
            if (i == 1 && variant == "Entry") a.Mark("public:middle");
            if (i == 1 && variant == "Override")
                a.SetInstructionEffects(a.Offset, new(8, 0, 128, 128,
                    M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.None, M68kMemorySet.Stack, -4, false, false));
            int value = i == 0 ? variant switch { "AllBottom" => 0, "MixedData" => 1, _ => 2 } : variant switch
            {
                "Address" => 9, "Low" or "Bottom" or "AllBottom" or "MixedData" => 0, "Mixed" => 1, _ => 3
            };
            a.EmitWord((ushort)(0x2F00 | value));
            a.EmitWord(0x2F3C);
            if (i == 1 && variant == "Inside") a.Mark("public:extension");
            a.EmitLong(i == 1 && variant == "Wrong" ? 0x804226E7u :
                variant == "Flags" ? 0x12345678u : 0x804226E6u);
        }
        a.EmitWord(0x2E45);
        int dead = variant switch { "Pressure" => 0, "Second" or "Mixed" or "Bottom" or "AllBottom" => 2, _ => 1 };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: variant is "Bottom" or "AllBottom" or "MixedData", keepLiteral: !fold, deadData: dead);
        if (fold)
        {
            string hex = Convert.ToHexString(code);
            if (target == M68kCpuTarget.M68020)
            {
                Assert.DoesNotContain("48E7", hex);
                if (variant is "Bottom" or "AllBottom" or "MixedData") Assert.Contains("227C804226E6", hex);
            }
            else if (variant != "AllBottom") Assert.Contains("48E7", hex);
        }
    }
}
