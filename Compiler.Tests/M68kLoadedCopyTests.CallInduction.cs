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
    [CpuBudget(44, 1072, 44, 258, 44, 107, 44, 107, "CarryWords")]
    [CpuBudget(44, 1072, 44, 258, 44, 107, 44, 107, "CarryBytes")]
    [CpuBudget(44, 1072, 44, 258, 44, 107, 44, 107, "CarryWordArg")]
    [CpuBudget(44, 1108, 44, 258, 44, 107, 44, 107, "CarryLongs")]
    [CpuBudget(44, 966, 44, 233, 44, 96, 44, 96, "CarryLess")]
    [CpuBudget(44, 1072, 44, 258, 44, 107, 44, 107, "CarryImmediate")]
    [CpuBudget(58, 1562, 58, 344, 60, 170, 60, 170, "CarryOpaque")]
    [CpuBudget(46, 1138, 46, 279, 46, 107, 46, 107, "CarryAddressLive")]
    [CpuBudget(50, 1294, 50, 286, 52, 125, 52, 125, "CarryArgumentRead")]
    [CpuBudget(50, 1294, 50, 286, 52, 125, 52, 125, "CarryIndexRead")]
    [CpuBudget(56, 1508, 58, 344, 58, 152, 58, 152, "CarryBaseRead")]
    [CpuBudget(56, 1476, 58, 336, 58, 144, 58, 144, "CarryOffsetRead")]
    [CpuBudget(48, 1190, 50, 292, 48, 116, 48, 116, "CarryOldIndex")]
    [CpuBudget(54, 880, 56, 203, 56, 83, 56, 83, "CarryOtherStride")]
    [CpuBudget(48, 1258, 48, 277, 50, 116, 50, 116, "CarryFlags")]
    [CpuBudget(50, 1284, 50, 301, 50, 125, 50, 125, "CarryStack")]
    [CpuBudget(56, 1508, 56, 335, 58, 152, 58, 152, "CarryEntry")]
    [CpuBudget(56, 1508, 56, 335, 58, 152, 58, 152, "CarryNamed")]
    [CpuBudget(54, 1490, 56, 335, 56, 143, 56, 143, "CarryAmount")]
    [CpuBudget(54, 1324, 56, 302, 56, 128, 56, 128, "CarryFirst")]
    [CpuBudget(50, 1262, 50, 278, 52, 117, 52, 117, "CarryLast")]
    [CpuBudget(46, 1080, 46, 258, 46, 98, 46, 98, "CarryDirect")]
    [CpuBudget(52, 1156, 52, 277, 52, 117, 52, 117, "CarryDirectWrite")]
    [CpuBudget(58, 1296, 58, 304, 58, 144, 58, 144, "CarryDirectRead")]
    [CpuBudget(54, 1224, 54, 286, 54, 126, 54, 126, "CarryDirectUsed")]
    [CpuBudget(56, 1300, 56, 304, 56, 126, 56, 126, "CarryDirectStack")]
    [CpuBudget(58, 1544, 58, 344, 60, 161, 60, 161, "CarryPublic")]
    [CpuBudget(44, 1072, 44, 258, 44, 107, 44, 107, "CarryUnsigned")]
    [CpuBudget(44, 966, 44, 233, 44, 96, 44, 96, "CarryBelow")]
    [CpuBudget(56, 1508, 56, 335, 58, 152, 58, 152, "CarryUnbalanced")]
    public void StridedCallsRetainValuesAndAccessOrder(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:adjust", entry = "method:store";
        bool direct = shape.StartsWith("CarryDirect", StringComparison.Ordinal);
        string loop = shape == "CarryPublic" ? "public:head" : "method:store:BB1";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        if (shape == "CarryNamed") a.Mark("helper");
        // Keep the argument, counter, base or old scaled offset observable
        // inside the callee in the corresponding negative cases.
        int reads = shape switch
        {
            "CarryArgumentRead" => 2, "CarryBaseRead" => 3, "CarryAddressLive" => 4,
            "CarryIndexRead" => 5, "CarryOldIndex" => 6, _ => 0
        };
        if (reads != 0) a.EmitWord((ushort)(0xB140 | reads << 9)); // EOR.W Dn,D0
        if (shape == "CarryDirectWrite") a.EmitWord(0x2240); // MOVEA.L D0,A1
        if (shape == "CarryDirectRead") EmitSequence(a, "2209B340"); // include A1 in the result
        if (shape is "CarryStack" or "CarryDirectStack") EmitSequence(a, "222F0014B340"); // include saved D6
        EmitSequence(a, "E148720180414E75"); // LSL.W #8,D0 / MOVEQ #1,D1 / OR.W D1,D0 / RTS
        a.Mark(helper + ":end");
        a.Mark(entry);
        EmitSequence(a, "48E73E002400"); // save D2-D6 and copy y
        if (direct) EmitSequence(a, "0280000000FC2600"); // keep an aligned starting offset
        else a.EmitWord(0x7608);
        a.EmitWord(0x2809); // original A1 base
        a.EmitWord(shape == "CarryFirst" ? (ushort)0x7A01 : (ushort)0x7A00); // i
        a.Mark(loop);
        a.EmitWord(0x2205); // redundant staging of i in D1
        if (shape == "CarryEntry") a.Mark("public:middle");
        a.EmitWord(0x2005); // i -> D0
        a.EmitWord(shape switch
        {
            "CarryBytes" => (ushort)0xE388, "CarryLongs" or "CarryWordArg" => (ushort)0xE588,
            "CarryAmount" => (ushort)0xE988, _ => (ushort)0xE788
        });
        EmitSequence(a, "2C03DC802002"); // offset + scaled i, y
        // The long store observes the high word of y across low-word wrap.
        a.EmitWord(shape == "CarryWordArg" ? (ushort)0xD045 : (ushort)0xD085);
        if (shape != "CarryOpaque")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                (ushort)(1 | 1 << reads), 3, shape == "CarryDirectRead" ? (ushort)0xFE : (ushort)0xFC, 3,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, shape == "CarryUnbalanced" ? null : 0, true, false));
        a.EmitBsr(shape == "CarryNamed" ? "helper" : helper);
        EmitSequence(a, shape is "CarryLongs" or "CarryWordArg" ? "22002244D3C6" : "32002244D3C6"); // result in D1, address in A1
        a.EmitWord(shape switch
        {
            "CarryBytes" => (ushort)0x1281, "CarryLongs" or "CarryWordArg" => (ushort)0x2281, _ => (ushort)0x3281
        });
        a.EmitWord(shape == "CarryOtherStride" ? (ushort)0x5485 : (ushort)0x5285);
        if (shape == "CarryImmediate") EmitSequence(a, "0C8500000008");
        else EmitSequence(a, "7008BA80");
        a.EmitBranch(shape switch
        {
            "CarryLess" => M68kCondition.LessThan, "CarryBelow" => M68kCondition.CarrySet,
            "CarryUnsigned" => M68kCondition.LowerOrSame, _ => M68kCondition.LessOrEqual
        }, loop);
        a.Mark("method:store:BB2");
        if (shape == "CarryOffsetRead") a.EmitWord(0x2003);
        if (shape == "CarryLast") a.EmitWord(0x2005);
        EmitSequence(a, "4CDF007C");
        bool flags = shape == "CarryFlags";
        bool live = shape is "CarryOffsetRead" or "CarryLast";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadBase: shape != "CarryDirectUsed", deadData: live ? 0 : 1,
            sameSize: shape is "CarryOpaque" or "CarryPublic" && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060,
            extra: [0x7FFFFFF8, 0xFFFFFFFB], method: entry);

        string hex = Convert.ToHexString(code);
        bool compact = shape is "CarryWords" or "CarryLongs" or "CarryWordArg" or "CarryBytes" or "CarryLess" or
            "CarryImmediate" or "CarryBelow" or "CarryUnsigned";
        bool countdown = compact || direct || shape is "CarryStack" or "CarryOldIndex" or "CarryAddressLive";
        Assert.Equal(countdown, hex.Contains("51CD", StringComparison.Ordinal));
        Assert.Equal(shape == "CarryDirect", hex.Contains("D3C0", StringComparison.Ordinal));
        if (compact)
        {
            Assert.Contains("48E73400", hex);
            Assert.EndsWith("4CDF002C4E75", hex);
        }
        if (shape is "CarryStack" or "CarryDirectStack")
        {
            Assert.Contains("48E73E00", hex);
            Assert.EndsWith("4CDF007C4E75", hex);
        }
        if (shape is "CarryEntry" or "CarryPublic" or "CarryNamed" or "CarryOpaque" or
            "CarryUnbalanced" or "CarryOffsetRead" or "CarryBaseRead" or "CarryOtherStride" or "CarryFirst")
            Assert.Contains("E788", hex);
    }

    [Theory]
    [CpuBudget(44, 394, 44, 109, 44, 44, 44, 44, "StreamHigh")]
    [CpuBudget(42, 346, 42, 100, 42, 44, 42, 44, "StreamQuick")]
    [CpuBudget(40, 390, 40, 108, 40, 43, 40, 43, "StreamUnbiased")]
    [CpuBudget(44, 386, 44, 109, 44, 44, 44, 44, "StreamLongScale")]
    [CpuBudget(44, 394, 44, 109, 44, 44, 44, 44, "StreamMinus")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamNoInline")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamDifferentMask")]
    [CpuBudget(54, 1216, 54, 284, 54, 108, 54, 108, "StreamObservable")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamD0")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamD1")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamFlags")]
    [CpuBudget(54, 1148, 54, 267, 54, 100, 54, 100, "StreamIndex")]
    [CpuBudget(52, 1180, 52, 266, 52, 99, 52, 99, "StreamWidth")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamEntry")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamAltHead")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamAmount")]
    [CpuBudget(52, 1144, 52, 266, 52, 99, 52, 99, "StreamSecondArg")]
    public void ShiftedWordStoreCallsRequireAnExactPrivateLeaf(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string helper = "method:shift", entry = "method:stream";
        string loop = shape == "StreamAltHead" ? "export:again" : "method:stream:BB1";
        var a = new M68kAssembler();
        if (shape != "StreamNoInline") a.InductionHelpers.Add(helper);
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        if (shape == "StreamObservable") a.EmitWord(0x3080); // write on every trip
        a.EmitWord(shape switch
        {
            "StreamQuick" => (ushort)0xE548, // LSL.W #2,D0
            "StreamLongScale" => (ushort)0xE988, // LSL.L #4,D0
            _ => (ushort)0xE148
        });
        if (shape != "StreamUnbiased")
            a.EmitWord(shape == "StreamMinus" ? (ushort)0x5540 : (ushort)0x5240);
        EmitSequence(a, shape == "StreamDifferentMask" ? "02800000FFFE" : "02800000FFFF");
        a.EmitWord(0x4E75);
        a.Mark(helper + ":end");
        a.Mark(entry);
        // Initial y in D1, aligned offset in D0. Keep A1 live on return.
        EmitSequence(a, "22000280000000FC48E724002401D3C07A08");
        a.Mark(loop);
        a.EmitWord(0x2002);
        a.EmitWord(shape == "StreamAmount" ? (ushort)0x5482 : (ushort)0x5282);
        a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
            shape == "StreamSecondArg" ? (ushort)3 : (ushort)1, 3,
            shape == "StreamObservable" ? (ushort)0xFD : (ushort)0xFC, 1,
            M68kConditionCodeSet.None, M68kConditionCodeSet.All,
            M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr(helper);
        if (shape == "StreamEntry") a.Mark("public:write");
        a.EmitWord(shape == "StreamWidth" ? (ushort)0x2280 : (ushort)0x3280);
        a.EmitWord(0x5089);
        a.EmitDbra(5, loop);
        if (shape == "StreamIndex") a.EmitWord(0x2002);
        EmitSequence(a, "4CDF0024");
        bool flags = shape == "StreamFlags";
        bool reduced = shape is "StreamHigh" or "StreamQuick" or "StreamUnbiased" or
            "StreamLongScale" or "StreamMinus";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "StreamD1",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: shape is "StreamD0" or "StreamIndex" ? 0 : 1,
            keepLiteral: !reduced, extra: [0x7FFFFFF8, 0xFFFFFFFB], method: entry);
        var ops = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(!reduced, ops.Any(i => i.Kind == M68kInstructionKind.Call));
        if (reduced) Assert.DoesNotContain(ops, i => i.Opcode is 0x48E7 or 0x4CDF);
    }

    [Theory]
    [CpuBudget(44, 660, 44, 176, 44, 61, 44, 61, "OuterExitCount")]
    [CpuBudget(44, 724, 44, 193, 44, 67, 44, 67, "OuterExitInclusive")]
    [CpuBudget(44, 660, 44, 176, 44, 61, 44, 61, "OuterExitUnsigned")]
    [CpuBudget(44, 660, 44, 176, 44, 61, 44, 61, "OuterExitImmediate")]
    [CpuBudget(44, 806, 44, 192, 46, 77, 46, 77, "OuterExitLive")]
    [CpuBudget(46, 812, 46, 194, 48, 78, 48, 78, "OuterExitFlags")]
    [CpuBudget(46, 810, 46, 193, 46, 87, 46, 87, "OuterExitBound")]
    [CpuBudget(46, 838, 46, 200, 48, 85, 48, 85, "OuterExitRead")]
    [CpuBudget(36, 762, 36, 178, 38, 75, 38, 75, "OuterExitNoSave")]
    [CpuBudget(44, 806, 44, 192, 46, 77, 46, 77, "OuterExitOpaque")]
    [CpuBudget(44, 806, 44, 192, 46, 77, 46, 77, "OuterExitEntry")]
    [CpuBudget(44, 724, 44, 173, 46, 69, 46, 69, "OuterExitStart")]
    [CpuBudget(44, 478, 44, 116, 46, 45, 46, 45, "OuterExitStep")]
    [CpuBudget(46, 510, 46, 120, 48, 49, 48, 49, "OuterExitWrites")]
    [CpuBudget(44, 660, 48, 192, 44, 61, 44, 61, "OuterExitAligned")]
    public void CountInnerCallsWithoutAnotherSave(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string entry = "method:outer", helper = "method:append", done = "method:outer:BB1",
            init = "method:outer:BB2", head = "method:outer:BB3", stop = "method:outer:BB4";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        if (shape == "OuterExitRead") a.EmitWord(0xBB40); // EOR.W D5,D0
        if (shape == "OuterExitWrites") a.EmitWord(0x5282);
        EmitSequence(a, "30C04E75"); // MOVE.W D0,(A0)+
        a.Mark(helper + ":end");
        a.Mark(entry);
        bool save = shape != "OuterExitNoSave";
        if (save) EmitSequence(a, "48E724005285D885"); // save D2/D5, use D5 above the loop
        else a.EmitWord(0x2F02);
        a.EmitBranch(M68kCondition.True, init);
        a.Mark(done);
        if (shape == "OuterExitFlags") a.EmitWord(0x57C1);
        if (shape == "OuterExitBound") a.EmitWord(0x2200);
        a.EmitWord(shape == "OuterExitLive" ? (ushort)0x2005 : (ushort)0x2002);
        if (save) EmitSequence(a, "4CDF0024");
        else a.EmitWord(0x241F);
        a.EmitBranch(M68kCondition.True, stop);
        a.Mark(init);
        a.EmitWord(shape == "OuterExitStart" ? (ushort)0x7401 : (ushort)0x7400);
        a.Mark(head);
        bool aligned = shape == "OuterExitAligned" && target == M68kCpuTarget.M68020;
        if (aligned) a.RequestLongAlignment(head);
        bool fold = !aligned && shape is "OuterExitCount" or "OuterExitInclusive" or "OuterExitUnsigned" or
            "OuterExitImmediate" or "OuterExitAligned";
        if (shape == "OuterExitImmediate" || !fold && shape != "OuterExitBound" &&
            target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060) EmitSequence(a, "0C8200000008");
        else EmitSequence(a, "7008B480");
        a.EmitBranch(shape switch
        {
            "OuterExitInclusive" => M68kCondition.GreaterThan,
            "OuterExitUnsigned" => M68kCondition.CarryClear,
            _ => M68kCondition.GreaterOrEqual
        }, done);
        if (shape == "OuterExitEntry") a.Mark("entry:body");
        a.EmitWord(0x2002);
        if (shape != "OuterExitOpaque")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                shape == "OuterExitRead" ? (ushort)33 : shape == "OuterExitWrites" ? (ushort)5 : (ushort)1,
                shape == "OuterExitWrites" ? (ushort)5 : (ushort)1, 0xFD, 1,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr(helper);
        a.EmitWord(shape == "OuterExitStep" ? (ushort)0x5482 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(stop);
        a.EmitWord(0xD280);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            keepLiteral: !fold && !aligned, sameSize: fold && shape != "OuterExitImmediate", method: entry);
        if (aligned) Assert.Equal("600430C04E7548E724005285D885600A20024CDF00246000001474007008B4806CEE20026100FFDC528260F0D2804E75", Convert.ToHexString(code));
        string hex = Convert.ToHexString(code);
        Assert.Equal(fold, hex.Contains("51CD", StringComparison.Ordinal));
        if (fold)
        {
            Assert.Contains("48E72400", hex);
            Assert.Contains("4CDF0024", hex);
        }
    }
}
