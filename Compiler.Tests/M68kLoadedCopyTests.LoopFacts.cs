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
    [CpuBudget(16, 238, 16, 75, 16, 20, 16, 20, "InvariantLea", "45E80010", "D692", true)]
    [CpuBudget(14, 234, 14, 74, 14, 20, 14, 20, "InvariantCopy", "2448", "D692", true)]
    [CpuBudget(18, 298, 18, 90, 18, 27, 18, 27, "InvariantPost", "45E80010", "D69A", false)]
    [CpuBudget(20, 362, 20, 98, 20, 35, 20, 35, "InvariantBase", "45E80010", "D6925488", false)]
    [CpuBudget(18, 298, 18, 90, 18, 27, 18, 27, "InvariantEntry", "45E80010", "D692", false)]
    [CpuBudget(18, 298, 18, 90, 18, 27, 18, 27, "InvariantOffset", "45E80010", "D692", false)]
    public void InvariantLoopAddress(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string address, string body, bool fold)
    {
        const string head = "method:addresses:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, (shape == "InvariantOffset" ? "45E80008" : address) + "DA927807");
        a.Mark(head);
        if (shape == "InvariantEntry") a.Mark("external_entry");
        EmitSequence(a, address + body);
        a.EmitDbra(4, head);
        // A separate address fold can consume the preheader LEA when
        // the loop still needs its own copy. Check the actual back edge.
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31);
        var ops = a.GetInstructionStream();
        int? targetOffset = Assert.Single(ops, op => op.Opcode == 0x51CC).TargetOffset;
        var first = Assert.Single(ops, op => op.Offset == targetOffset);
        Assert.Equal(Convert.ToUInt16((fold ? body : address)[..4], 16), first.Opcode);
    }

    [Theory]
    [CpuBudget(20, 280, 20, 89, 20, 37, 20, 37, "PartialByte", "7400", "14185202", true)]
    [CpuBudget(20, 280, 20, 89, 20, 37, 20, 37, "PartialWord", "7400", "34185242", true)]
    [CpuBudget(20, 280, 20, 113, 20, 37, 20, 37, "PartialHigh", "74FF", "1418E30A", true)]
    [CpuBudget(20, 280, 20, 89, 20, 37, 20, 37, "PartialOnce", "", "14185202", true)]
    [CpuBudget(22, 312, 22, 97, 22, 45, 22, 45, "PartialDirty", "7400", "14185242", false)]
    [CpuBudget(22, 344, 22, 97, 22, 45, 22, 45, "PartialFull", "7400", "34185282", false)]
    public void PartialLoopValue(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string initial, string body, bool fold)
    {
        const string head = "method:partial:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, initial + "1400DA827807");
        a.Mark(head);
        EmitSequence(a, (shape == "PartialHigh" ? "74FF" : "7400") + body + "D682");
        a.EmitDbra(4, head);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !fold, sameSize: shape == "PartialOnce");
    }

    [Theory]
    [CpuBudget(10, 46, 10, 9, 10, 5, 10, 5, "EdgeAnd", "B280", "C280", true)]
    [CpuBudget(10, 46, 10, 9, 10, 5, 10, 5, "EdgeOr", "B081", "8280", true)]
    [CpuBudget(12, 50, 12, 10, 12, 6, 12, 6, "EdgeSub", "B280", "C2809280", true)]
    [CpuBudget(12, 50, 12, 10, 12, 6, 12, 6, "EdgeXor", "B280", "C280B181", true)]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "EdgeAdd", "4A80", "D280", true)]
    [CpuBudget(14, 54, 14, 11, 14, 5, 14, 5, "EdgeOnes", "0C80FFFFFFFF", "C280", true)]
    [CpuBudget(12, 52, 12, 10, 12, 6, 12, 6, "EdgeNarrow", "B240", "C280", false)]
    [CpuBudget(12, 54, 12, 10, 12, 6, 12, 6, "EdgeUnequal", "B280", "C280", false)]
    [CpuBudget(12, 54, 12, 10, 12, 6, 12, 6, "EdgeChanged", "B280", "C280", false)]
    [CpuBudget(10, 46, 10, 9, 10, 5, 10, 5, "EdgeExtend", "B280", "9280", false)]
    [CpuBudget(14, 56, 14, 12, 14, 6, 14, 6, "EdgeTaken", "B280", "C280", true)]
    [CpuBudget(14, 62, 14, 11, 14, 7, 14, 7, "EdgeJoin", "B280", "C280", false)]
    public void ArithmeticEdgeFact(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string compare, string arithmetic, bool fold)
    {
        const string done = "method:edge:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, compare);
        if (shape is "EdgeTaken" or "EdgeJoin")
        {
            const string equal = "method:edge:BB1";
            a.EmitBranch(M68kCondition.Equal, equal);
            a.EmitWord(0x5284);
            if (shape == "EdgeTaken") a.EmitBranch(M68kCondition.True, done);
            a.Mark(equal);
        }
        else a.EmitBranch(shape == "EdgeUnequal" ? M68kCondition.Equal : M68kCondition.NotEqual, done);
        EmitSequence(a, (shape == "EdgeChanged" ? "5280" : "5283") + arithmetic);
        a.Mark(done);
        if (shape != "EdgeExtend") a.EmitWord(0xDA81);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !fold);
        if (shape is "EdgeSub" or "EdgeXor") Assert.Contains("7200", Convert.ToHexString(code));
    }
}
