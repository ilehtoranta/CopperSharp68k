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
    [CpuBudget(16, 224, 16, 72, 16, 20, 16, 20, "RuntimeUnit", 1, false)]
    [CpuBudget(20, 340, 20, 109, 20, 30, 20, 30, "RuntimeScale", 4, true)]
    [CpuBudget(20, 332, 20, 106, 20, 30, 20, 30, "RuntimeDouble", 2, true)]
    [CpuBudget(20, 342, 20, 109, 20, 30, 20, 30, "RuntimeEight", 8, true)]
    [CpuBudget(18, 280, 18, 79, 18, 27, 18, 27, "RuntimeShort", 4, false)]
    [CpuBudget(18, 238, 18, 65, 18, 27, 18, 27, "RuntimeUse", 1, false)]
    [CpuBudget(18, 280, 18, 79, 18, 27, 18, 27, "RuntimeFlags", 1, false)]
    [CpuBudget(18, 280, 18, 79, 18, 27, 18, 27, "RuntimeEntry", 1, false)]
    public void RuntimeExitValue(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int stride, bool bias)
    {
        string body = shape == "RuntimeEntry" ? "external_entry" : "method:runtime:BB1";
        const string latch = "method:runtime:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "7207C081");
        if (bias) a.EmitWord(0x5880);
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, latch);
        a.Mark(body);
        EmitSequence(a, shape == "RuntimeUse" ? "D682" : "D698");
        a.EmitWord((ushort)(0x5082 | (stride & 7) << 9));
        a.Mark(latch);
        a.EmitDbra(0, body);
        bool flags = shape == "RuntimeFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            sameSize: bias, keepLiteral: flags || shape is "RuntimeUse" or "RuntimeShort" or "RuntimeEntry");
    }

    [Theory]
    [CpuBudget(22, 340, 22, 107, 22, 31, 22, 31, "ExitDown", "5880", "740C", "5382", true)]
    [CpuBudget(22, 344, 22, 107, 22, 31, 22, 31, "ExitOffset", "5880", "74F8", "5282", true)]
    [CpuBudget(28, 266, 28, 82, 28, 24, 28, 24, "ExitGuard", "0C8000000004", "7400", "5882", true)]
    [CpuBudget(20, 236, 20, 74, 20, 22, 20, 22, "ExitPair", "", "7A007400", "52855282", true)]
    [CpuBudget(22, 248, 22, 78, 22, 23, 22, 23, "ExitScaled", "2800E58C", "7400", "5882", true)]
    [CpuBudget(24, 306, 24, 85, 24, 30, 24, 30, "ExitWrongScale", "2800E78C", "7400", "5882", false)]
    [CpuBudget(20, 288, 20, 80, 20, 28, 20, 28, "ExitShort", "", "740C", "5382", false)]
    [CpuBudget(28, 310, 28, 85, 28, 30, 28, 30, "ExitWeakGuard", "0C8000000002", "7400", "5882", false)]
    public void RuntimeExitValueExtended(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string prefix, string seeds, string steps, bool fold)
    {
        const string body = "method:ext:BB1", latch = "method:ext:BB2", done = "method:ext:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "7207C081" + prefix);
        if (prefix.StartsWith("0C", StringComparison.Ordinal)) a.EmitBranch(M68kCondition.CarrySet, done);
        EmitSequence(a, seeds);
        a.EmitBranch(M68kCondition.True, latch);
        a.Mark(body);
        EmitSequence(a, "D698" + steps);
        a.Mark(latch);
        a.EmitDbra(0, body);
        a.Mark(done);
        a.EmitWord(0xDC82);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            sameSize: fold && shape is not ("ExitPair" or "ExitScaled"), keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "RamLea", "208043E9000C4A90", true)]
    [CpuBudget(10, 48, 10, 11, 10, 4, 10, 4, "RamEntry", "208043E9000C4A90", false)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "RamGap", "1210244958894A10", true)]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamBase", "208054884A90", false)]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamFlags", "208052824A90", false)]
    [CpuBudget(8, 52, 8, 11, 8, 4, 8, 4, "RamAlias", "208022824A90", false)]
    [CpuBudget(4, 28, 4, 6, 4, 2, 4, 2, "RamLong", "20804A90", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "RamWord", "314000044A680004", true)]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "RamByte", "12104A10", true)]
    [CpuBudget(6, 40, 6, 9, 6, 3, 6, 3, "RamDisabled", "20804A90", false)]
    [CpuBudget(6, 40, 6, 9, 6, 3, 6, 3, "RamOutside", "20804A90", false)]
    [CpuBudget(10, 40, 10, 10, 10, 3, 10, 3, "RamOffset", "314000044A680006", false)]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "RamWidth", "20804A50", false)]
    [CpuBudget(6, 40, 6, 9, 6, 3, 6, 3, "RamAdvance", "20C04A90", false)]
    public void StableRamComparison(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, bool fold)
    {
        var a = new M68kAssembler {
            GeneratedCodeSizeOptions = new() { FoldNativeRamUpdates = shape != "RamDisabled" },
            GeneratedCodeSizeRanges = shape == "RamOutside" ? [] : [("start", "end")]
        };
        a.Mark("start");
        if (shape == "RamEntry")
        {
            EmitSequence(a, input[..4]);
            a.Mark("external_entry");
            EmitSequence(a, input[4..]);
        }
        else EmitSequence(a, input);
        a.Mark("end");
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        a.OptimizeForCpu(target);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        long peak = 0, prior = 0;
        var bus = new TraceBus();
        foreach (uint value in new uint[] { 0, 1, 128, 32768, 0x80000000, uint.MaxValue })
        {
            var original = Execute(before, model, 128, (ushort)(value & 31), value, bus);
            var result = Execute(code, model, 128, (ushort)(value & 31), value, bus);
            Assert.Equal(original.Registers, result.Registers);
            Assert.Equal(original.Flags, result.Flags);
            Assert.Equal(original.Memory, result.Memory);
            if (fold)
            {
                (uint, int, bool)[] reads = shape switch {
                    "RamLong" or "RamLea" when target == M68kCpuTarget.M68000 =>
                        [(0x3040u, 2, false), (0x3042u, 2, false)],
                    "RamLong" or "RamLea" => [(0x3040u, 4, false)],
                    "RamWord" => [(0x3044u, 2, false)],
                    _ => [(0x3040u, 1, false)]
                };
                Assert.Equal(result.Accesses.Concat(reads), original.Accesses);
                Assert.True(result.Cycles < original.Cycles);
            }
            else Assert.Equal(original.Accesses, result.Accesses);
            peak = Math.Max(peak, result.Cycles);
            prior = Math.Max(prior, original.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {code.Length} {peak} {before.Length} {prior}");
        int testDigits = shape == "RamWord" ? 8 : 4;
        Assert.Equal((fold ? input[..^testDigits] : input) + "4E75", Convert.ToHexString(code));
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(22, 86, 22, 19, 22, 10, 22, 10, "TailBinary", 12, "D486E58A9487", "D686E58B9687")]
    [CpuBudget(20, 78, 20, 18, 20, 9, 20, 9, "TailSwap", 12, "D486E58A", "D681E58B")]
    [CpuBudget(18, 66, 18, 14, 18, 8, 18, 8, "TailXor", 12, "BD82", "BD83")]
    [CpuBudget(26, 78, 26, 18, 26, 9, 26, 9, "TailOrdered", 12, "9486E58A", "9681E58B")]
    [CpuBudget(26, 78, 26, 18, 26, 9, 26, 9, "TailConflict", 12, "D483E58A", "D683E58B")]
    [CpuBudget(26, 78, 26, 18, 26, 9, 26, 9, "TailMismatch", 12, "D486E58A", "D687E58B")]
    [CpuBudget(18, 70, 18, 17, 18, 8, 18, 8, "TailShift", 12)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "TailLiveLeft", 8)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "TailLiveRight", 4)]
    public void RenamedBranchTail(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int dead, string left = "E58A", string right = "E58B")
    {
        const string other = "method:tail:BB1", join = "method:tail:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x4A80);
        a.EmitBranch(M68kCondition.Equal, other);
        EmitSequence(a, "2401" + left + "D882");
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(other);
        EmitSequence(a, "2605" + right + "D883");
        a.Mark(join);
        a.EmitWord(0xDA84);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: dead,
            keepLiteral: dead != 12 || shape is "TailOrdered" or "TailConflict" or "TailMismatch");
    }
}
