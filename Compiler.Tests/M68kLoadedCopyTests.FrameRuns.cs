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
    [CpuBudget(16, 60, 16, 13, 16, 8, 16, 8, "FrameRunPair")]
    [CpuBudget(16, 76, 16, 15, 16, 8, 16, 8, "FrameRunMixed")]
    [CpuBudget(30, 184, 30, 33, 30, 14, 30, 14, "FrameRunLate")]
    [CpuBudget(20, 84, 20, 17, 20, 9, 20, 9, "FrameRunOffset")]
    [CpuBudget(20, 68, 20, 15, 20, 8, 20, 8, "FrameRunPreRead")]
    [CpuBudget(14, 56, 14, 12, 14, 7, 14, 7, "FrameRunAlias")]
    [CpuBudget(18, 64, 18, 14, 18, 7, 18, 7, "FrameRunGap")]
    [CpuBudget(18, 64, 18, 14, 18, 7, 18, 7, "FrameRunEntry")]
    [CpuBudget(20, 68, 20, 16, 20, 8, 20, 8, "FrameRunAligned")]
    [CpuBudget(22, 104, 22, 20, 30, 10, 30, 10, "FrameRunScratch")]
    [CpuBudget(18, 72, 18, 15, 20, 7, 20, 7, "FrameRunThree")]
    [CpuBudget(20, 84, 20, 17, 24, 8, 24, 8, "FrameRunFour")]
    [CpuBudget(24, 156, 24, 27, 32, 10, 32, 10, "FrameRunClear")]
    [CpuBudget(30, 120, 30, 24, 30, 10, 30, 10, "FrameRunDeadEnd")]
    public void FrameRunsPreserveArgumentValuesAndOrderedWrites(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        // Map A7 into the traced RAM region and put it back before RTS.
        a.EmitWord(0x2C4F); // MOVEA.L A7,A6
        a.EmitWord(0x2E48); // MOVEA.L A0,A7
        bool scratch = shape is "FrameRunScratch" or "FrameRunThree" or "FrameRunFour" or "FrameRunClear";
        bool clear = shape is "FrameRunLate" or "FrameRunClear";
        int start = shape is "FrameRunOffset" or "FrameRunThree" or "FrameRunFour" or "FrameRunClear" ? 8 : 0;
        int count = shape switch
        {
            "FrameRunLate" or "FrameRunScratch" or "FrameRunClear" or "FrameRunDeadEnd" => 6,
            "FrameRunMixed" or "FrameRunThree" => 3,
            "FrameRunOffset" or "FrameRunFour" => 4,
            _ => 2
        };
        for (int n = 0; n < count; n++)
        {
            if (n == 1 && shape == "FrameRunEntry") a.Mark("another_entry");
            if (n == 1 && shape == "FrameRunAligned")
            {
                a.RequestLongAlignment("method:frame:BB1");
                a.Mark("method:frame:BB1");
            }
            int displacement = start + 4 * n + (shape == "FrameRunGap" && n != 0 ? 4 : 0);
            bool zero = clear || shape == "FrameRunMixed" && n == 1;
            a.EmitWord((ushort)(zero ? displacement == 0 ? 0x4297 : 0x42AF :
                (displacement == 0 ? 0x2E80 : 0x2F40) | n));
            if (displacement != 0) a.EmitWord((ushort)displacement);
        }
        if (!scratch && shape != "FrameRunDeadEnd")
        {
            if (shape == "FrameRunAlias") a.EmitWord(0x43D7); // LEA (A7),A1
            if (shape == "FrameRunPreRead") a.EmitWord(0x2409); // MOVE.L A1,D2
            if (shape == "FrameRunPair") a.EmitWord(0x41D7);
            if (shape == "FrameRunLate")
            {
                a.EmitWord(0x41D7);
                a.EmitWord(0x2080); // MOVE.L D0,(A0)
                a.EmitWord(0x4A81);
                a.EmitWord(0x2017); // MOVE.L (A7),D0
            }
            a.EmitWord(0x43EF); // LEA d(A7),A1
            a.EmitWord((ushort)(shape == "FrameRunLate" ? 16 : start + 4 * (count - 1)));
        }
        a.EmitWord(0x2E4E);
        bool unchanged = shape is "FrameRunPreRead" or "FrameRunGap" or
            "FrameRunEntry" or "FrameRunAligned" or "FrameRunDeadEnd" ||
            scratch && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: scratch, keepLiteral: unchanged);
    }

    [Theory]
    [CpuBudget(32, 772, 32, 196, 32, 99, 32, 99, "SelectLoopByte")]
    [CpuBudget(32, 774, 32, 196, 32, 100, 32, 100, "SelectLoopWord")]
    [CpuBudget(40, 1062, 40, 256, 40, 124, 40, 124, "SelectLoopIndexed")]
    [CpuBudget(32, 768, 32, 196, 32, 97, 32, 97, "SelectLoopInverse")]
    [CpuBudget(32, 62, 32, 16, 32, 8, 32, 8, "SelectLoopEmpty")]
    [CpuBudget(32, 122, 32, 31, 32, 16, 32, 16, "SelectLoopOnce")]
    [CpuBudget(34, 804, 34, 202, 34, 104, 34, 104, "SelectLoopNamed")]
    [CpuBudget(42, 824, 42, 207, 42, 104, 42, 104, "SelectLoopAligned")]
    [CpuBudget(34, 804, 34, 202, 34, 104, 34, 104, "SelectLoopOverride")]
    [CpuBudget(38, 820, 38, 206, 38, 106, 38, 106, "SelectLoopExternal")]
    [CpuBudget(32, 774, 34, 196, 32, 100, 32, 100, "SelectLoopHeader")]
    [CpuBudget(32, 774, 42, 240, 38, 124, 38, 124, "SelectLoopScaled")]
    public void RotateSampleAndConditionalFallback(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string fill = "method:select:BB1", store = "method:select:BB2",
            test = "method:select:BB3", sample = "method:select:BB4", exit = "method:select:BB5";
        var a = new M68kAssembler();
        a.EmitWord((ushort)(shape == "SelectLoopEmpty" ? 0x7800 : shape == "SelectLoopOnce" ? 0x7801 : 0x780C));
        if (shape == "SelectLoopExternal") a.EmitBranch(M68kCondition.Equal, exit);
        a.EmitBranch(M68kCondition.True, "method:select:BB6");
        a.Mark(fill);
        a.EmitWord(0x703F); // replacement byte
        a.Mark(store);
        if (shape == "SelectLoopNamed") a.Mark("entry:store");
        if (shape == "SelectLoopIndexed") EmitSequence(a, "13802800"); // MOVE.B D0,(A1,D2.L)
        else a.EmitWord(0x12C0);
        a.EmitWord(0x5282);
        a.Mark(test);
        if (target == M68kCpuTarget.M68020 && shape is "SelectLoopHeader" or "SelectLoopScaled") a.RequestLongAlignment(test);
        if (shape == "SelectLoopAligned") a.RequestLongAlignment(sample);
        a.EmitWord(0xB484); // CMP.L D4,D2
        a.EmitBranch(M68kCondition.GreaterOrEqual, exit);
        a.Mark(sample);
        if (shape == "SelectLoopOverride")
            a.SetInstructionEffects(a.Offset, new(0, 1, 1, 1, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Unknown, M68kMemorySet.None, 0, true, false));
        if (shape == "SelectLoopByte") EmitSequence(a, "10180C000065");
        else if (shape == "SelectLoopScaled" && target != M68kCpuTarget.M68000)
            EmitSequence(a, "2002528330300A000C406500"); // MOVE.W (A0,D0.L*2),D0
        else if (shape == "SelectLoopIndexed") EmitSequence(a, "2002D080303008000C406500");
        else EmitSequence(a, "30180C406500");
        a.EmitBranch(shape == "SelectLoopInverse" ? M68kCondition.CarrySet : M68kCondition.CarryClear, fill);
        a.EmitBranch(M68kCondition.True, store);
        a.Mark(exit);
        a.EmitWord(0x2602);
        a.EmitBranch(M68kCondition.True, "method:select:BB7");
        a.Mark("method:select:BB6");
        a.EmitWord(0x7400);
        if (shape == "SelectLoopExternal") a.EmitBranch(M68kCondition.Minus, store);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark("method:select:BB7");
        bool blocked = shape is "SelectLoopNamed" or "SelectLoopAligned" or "SelectLoopOverride" or "SelectLoopExternal";
        // A separate return fold can still shorten the exit path.
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, sameSize: blocked);
        if (blocked) Assert.Contains("703F12C05282B4846C", Convert.ToHexString(result));
    }

    [Theory]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "RetainFrameBase")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "RetainFrameAddress")]
    [CpuBudget(16, 52, 16, 12, 16, 5, 16, 5, "RetainFrameDisp")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "RetainFrameAddressTest")]
    [CpuBudget(16, 68, 16, 16, 16, 6, 16, 6, "RetainFrameNamed")]
    [CpuBudget(18, 76, 18, 17, 18, 7, 18, 7, "RetainFrameIntervening")]
    [CpuBudget(18, 56, 18, 13, 18, 6, 18, 6, "RetainFrameOther")]
    public void StackStoresRetainTheValueAndFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "4FEFFFF4"); // LEA -12(A7),A7
        bool address = shape is "RetainFrameAddress" or "RetainFrameAddressTest";
        bool displaced = shape is "RetainFrameDisp" or "RetainFrameOther";
        if (address) EmitSequence(a, "43D72280"); // LEA (A7),A1 / MOVE.L D0,(A1)
        else if (displaced) EmitSequence(a, "2F400004");
        else a.EmitWord(0x2E80);
        if (shape == "RetainFrameNamed") a.Mark("entry:read");
        if (shape is "RetainFrameBase" or "RetainFrameAddressTest") a.EmitWord(0x4A81);
        if (shape == "RetainFrameIntervening") a.EmitWord(0x5280);
        if (displaced) EmitSequence(a, shape == "RetainFrameOther" ? "222F0004" : "202F0004");
        else a.EmitWord(0x2017);
        // MOVEA reads the resulting slot without replacing the flags.
        if (displaced) EmitSequence(a, "246F0004");
        else a.EmitWord(0x2457);
        EmitSequence(a, "4FEF000C");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: address, keepLiteral: shape is "RetainFrameNamed" or "RetainFrameIntervening");
    }

    [Theory]
    [CpuBudget(38, 946, 40, 221, 38, 113, 38, 113, "SelectIndexWord")]
    [CpuBudget(38, 944, 40, 221, 38, 112, 38, 112, "SelectIndexByte")]
    [CpuBudget(38, 946, 40, 221, 38, 113, 38, 113, "SelectIndexSub")]
    [CpuBudget(38, 930, 40, 221, 38, 105, 38, 105, "SelectIndexMin")]
    [CpuBudget(40, 994, 44, 241, 40, 125, 40, 125, "SelectIndexHigh")]
    [CpuBudget(42, 1042, 52, 256, 42, 137, 42, 137, "SelectIndexReadAfter")]
    [CpuBudget(40, 994, 44, 241, 40, 125, 40, 125, "SelectIndexIndexWord")]
    [CpuBudget(40, 978, 44, 233, 40, 117, 40, 117, "SelectIndexRange")]
    [CpuBudget(40, 1042, 44, 241, 40, 125, 40, 125, "SelectIndexLong")]
    [CpuBudget(40, 996, 48, 237, 40, 122, 40, 122, "SelectIndexJoined")]
    [CpuBudget(42, 1066, 44, 245, 42, 125, 42, 125, "SelectIndexWideCompare")]
    public void RebaseOnlyNarrowSelectedLoads(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string fill = "method:pick:BB1", store = "method:pick:BB2",
            test = "method:pick:BB3", sample = "method:pick:BB4", exit = "method:pick:BB5";
        string variant = shape["SelectIndex".Length..];
        bool small = variant == "Byte", down = variant == "Sub";
        bool scaled = !small && target != M68kCpuTarget.M68000;
        int offset = variant switch { "Min" => -126, "Range" => -128, _ => 0 };
        var a = new M68kAssembler();
        a.EmitWord(0x780C); // MOVEQ #12,D4
        a.EmitBranch(M68kCondition.True, "method:pick:BB6");
        a.Mark(fill);
        a.EmitWord(variant == "Joined" ? (ushort)0x763F : (ushort)0x703F);
        a.Mark(store);
        a.EmitWord(variant == "Long" ? (ushort)0x22C0 : (ushort)0x12C0);
        if (variant == "ReadAfter") a.EmitWord(0x2C00);
        a.EmitWord(0x5282);
        a.Mark(test);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(test);
        a.EmitWord(0xB484);
        a.EmitBranch(M68kCondition.GreaterOrEqual, exit);
        a.Mark(sample);
        a.EmitWord(0x2005); // old index
        a.EmitWord((ushort)((down ? 0x5185 : 0x5085) | (scaled || small ? 0x200 : 0x400)));
        a.EmitWord(small ? (ushort)0x1030 : (ushort)0x3030);
        a.EmitWord((ushort)((variant == "IndexWord" ? 0 : 0x0800) | (scaled ? 0x0200 : 0) | (offset & 255)));
        EmitSequence(a, variant == "WideCompare" ? "0C8000006500" : small ? "0C000065" : "0C406500");
        a.EmitBranch(M68kCondition.CarryClear, fill);
        a.EmitBranch(M68kCondition.True, store);
        a.Mark(exit);
        a.EmitWord(0x2602);
        a.EmitBranch(M68kCondition.True, "method:pick:BB7");
        a.Mark("method:pick:BB6");
        a.EmitWord(0x7400);
        a.EmitWord((ushort)(down ? scaled ? 0x7A0B : 0x7A16 : 0x7A00));
        a.EmitBranch(M68kCondition.True, test);
        a.Mark("method:pick:BB7");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, sameSize: target == M68kCpuTarget.M68020 && variant is "ReadAfter" or "Joined",
            deadData: variant == "High" ? 0 : 1);
        string hex = Convert.ToHexString(code);
        if (variant is "Word" or "Byte" or "Sub" or "Min")
        {
            Assert.DoesNotContain("2005", hex);
            int displacement = offset + (down ? 2 : small ? -1 : -2);
            Assert.Contains($"{(small ? 0x1030 : 0x3030):X4}{(scaled ? 0x5A : 0x58):X2}{displacement & 255:X2}", hex);
            Assert.Contains("6502", hex);
        }
        else Assert.Contains("2005", hex);
    }
}
