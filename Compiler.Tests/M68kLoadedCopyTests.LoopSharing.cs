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
    [CpuBudget(16, 140, 16, 40, 16, 16, 16, 16, "HeaderAdd", "D481", true)]
    [CpuBudget(18, 270, 18, 58, 18, 27, 18, 27, "HeaderBranch", "D6985382", true)]
    [CpuBudget(16, 156, 16, 48, 16, 16, 16, 16, "HeaderLoad", "2418", true)]
    [CpuBudget(20, 188, 20, 48, 20, 24, 20, 24, "HeaderClobber", "D4815283", false)]
    [CpuBudget(18, 156, 18, 44, 18, 20, 18, 20, "HeaderEntry", "D481", false)]
    [CpuBudget(18, 156, 18, 44, 18, 20, 18, 20, "HeaderSeed", "D481", false)]
    [CpuBudget(16, 148, 16, 43, 16, 19, 16, 19, "HeaderCarry", "D481", false)]
    [CpuBudget(18, 176, 18, 44, 18, 18, 18, 18, "HeaderShift", "D698E28A", true)]
    public void LoopHeaderFlags(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string update, bool fold)
    {
        const string head = "method:hdr:BB1", done = "method:hdr:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, shape switch {
            "HeaderSeed" => "24007803", "HeaderBranch" or "HeaderShift" => "7207C0812400", _ => "78032400"
        });
        a.Mark(head);
        if (shape == "HeaderEntry") a.Mark("external_entry");
        a.EmitWord(0x4A82);
        a.EmitBranch(M68kCondition.Equal, done);
        EmitSequence(a, update);
        if (shape is "HeaderBranch" or "HeaderShift") a.EmitBranch(M68kCondition.True, head);
        else a.EmitDbra(4, head);
        a.Mark(done);
        if (shape != "HeaderCarry") a.EmitWord(0xDA82);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !fold, extra: [0x5AAAFFFFu]);
        Assert.Equal(!fold, a.GetInstructionStream().Any(op => op.Opcode == 0x4A82));
    }

    [Theory]
    [CpuBudget(24, 130, 24, 34, 24, 15, 24, 15, "SetupScale", "2400E58A", "2A00E58D", true)]
    [CpuBudget(22, 210, 22, 67, 22, 23, 22, 23, "SetupSame", "2400E58A", "2400E58A", true)]
    [CpuBudget(34, 234, 34, 70, 34, 25, 34, 25, "SetupLiteral", "2400028200001234", "2A00028500001235", false)]
    [CpuBudget(28, 218, 28, 67, 28, 24, 28, 24, "SetupMask", "2400028200001234", "2A00028500001234", true)]
    [CpuBudget(24, 210, 24, 65, 24, 24, 24, 24, "SetupDown", "24005382", "2A005385", true)]
    [CpuBudget(24, 260, 24, 83, 24, 23, 24, 23, "SetupEnd", "45E80010", "47E80010", true)]
    [CpuBudget(28, 274, 28, 78, 28, 31, 28, 31, "SetupChanged", "2400E58A", "2A00E58D", false)]
    [CpuBudget(28, 274, 28, 78, 28, 31, 28, 31, "SetupSource", "2400E58A", "2A00E58D", false)]
    [CpuBudget(26, 228, 26, 72, 26, 25, 26, 25, "SetupShift", "2400E58A", "2A00E78D", false)]
    [CpuBudget(26, 226, 26, 72, 26, 25, 26, 25, "SetupEntry", "2400E58A", "2A00E58D", false)]
    public void SharedTraversalSetup(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string first, string second, bool fold)
    {
        const string one = "method:setup:BB1", two = "method:setup:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, first + (shape == "SetupScale" ? "7803" : "7805"));
        a.Mark(one);
        if (shape == "SetupEntry") a.Mark("external_entry");
        EmitSequence(a, shape switch {
            "SetupChanged" => "D6825282", "SetupSource" => "D6825280",
            "SetupEnd" => "D692", _ => "D682"
        });
        a.EmitDbra(4, one);
        EmitSequence(a, second + "7802");
        a.Mark(two);
        EmitSequence(a, shape switch { "SetupEnd" => "DC93", "SetupSame" => "DC82", _ => "DC85" });
        a.EmitDbra(4, two);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(18, 70, 18, 17, 18, 8, 18, 8, "PrefixScale", "E58A", "E58B", 12)]
    [CpuBudget(18, 70, 18, 17, 18, 8, 18, 8, "PrefixPredicate", "E588", "E58B", 9)]
    [CpuBudget(22, 84, 22, 19, 22, 10, 22, 10, "PrefixChain", "5282E58A4682", "5283E58B4683", 12)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "PrefixLive", "E58A", "E58B", 8)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "PrefixDifferent", "E58A", "E78B", 12)]
    [CpuBudget(22, 70, 22, 17, 22, 8, 22, 8, "PrefixEntry", "E58A", "E58B", 12)]
    public void RenamedArithmeticPrefix(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string left, string right, int dead)
    {
        const string other = "method:prefix:BB1", join = "method:prefix:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x4A80);
        a.EmitBranch(M68kCondition.Equal, other);
        EmitSequence(a, shape == "PrefixPredicate" ? "2001" + left + "D880" : "2401" + left + "D882");
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(other);
        if (shape == "PrefixEntry") a.Mark("external_entry");
        EmitSequence(a, "2601" + right + "9A83");
        a.Mark(join);
        a.EmitWord(0xDC84);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: dead,
            keepLiteral: shape is not ("PrefixScale" or "PrefixChain" or "PrefixPredicate"));
    }
}
