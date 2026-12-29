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
        EmitSequence(a, input);
        a.Mark("end");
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
                    "RamLong" when target == M68kCpuTarget.M68000 =>
                        [(0x3040u, 2, false), (0x3042u, 2, false)],
                    "RamLong" => [(0x3040u, 4, false)],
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
        Assert.Equal((fold ? input[..(input.Length / 2)] : input) + "4E75", Convert.ToHexString(code));
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(18, 70, 18, 17, 18, 8, 18, 8, "TailShift", 12)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "TailLiveLeft", 8)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "TailLiveRight", 4)]
    public void RenamedBranchTail(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int dead)
    {
        const string other = "method:tail:BB1", join = "method:tail:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x4A80);
        a.EmitBranch(M68kCondition.Equal, other);
        EmitSequence(a, "2401E58AD882");
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(other);
        EmitSequence(a, "2605E58BD883");
        a.Mark(join);
        a.EmitWord(0xDA84);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: dead, keepLiteral: dead != 12);
    }
}
