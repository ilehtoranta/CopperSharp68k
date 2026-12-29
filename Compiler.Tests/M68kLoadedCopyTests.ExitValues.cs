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
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "JoinedOperand")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "JoinedReload")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "ChangedPath")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "LiveOperand")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "IndependentJoin")]
    public void JoinedQuickConstant(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string join = "method:constant:BB2";
        EmitSequence(a, "740F4A80");
        a.EmitBranch(M68kCondition.Equal, join);
        a.EmitWord(shape switch { "ChangedPath" => (ushort)0xD481, "JoinedReload" => (ushort)0xD882, _ => (ushort)0xD881 });
        a.Mark(join);
        if (shape == "IndependentJoin") a.Mark("external_entry");
        EmitSequence(a, shape == "JoinedReload" ? "740FC082" : "760FC083");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: shape is "ChangedPath" or "LiveOperand" or "IndependentJoin",
            deadData: shape == "LiveOperand" ? 0 : 8);
        if (shape.StartsWith("Joined", StringComparison.Ordinal))
            Assert.EndsWith(shape == "JoinedReload" ? "D882C0824E75" : "D881C0824E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "Partition", "26014683C6802400C4818682", 4, "2600")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "MaskedXor", "26014683C680B780", 8, "C081")]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "Blend", "26024683C681C0828083", 8, "B380C082B380")]
    [CpuBudget(12, 50, 12, 9, 12, 6, 12, 6, "LiveBlend", "26024683C681C0828083", 0, "26024683C681C0828083")]
    public void MinimizeLogic(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, int dead, string expected) =>
        CheckStaged(target, model, bytes, cycles, shape, input, 31, dead, expected);

    [Theory]
    [CpuBudget(12, 100, 12, 31, 12, 11, 12, 11, "ExitPlus", "7400", "5882", "7410")]
    [CpuBudget(14, 1840, 14, 611, 14, 204, 14, 204, "ExitScaled", "7400", "5882", "7464")]
    [CpuBudget(12, 100, 12, 31, 12, 11, 12, 11, "ExitMinus", "7402", "5182", "74E2")]
    [CpuBudget(16, 108, 16, 33, 16, 11, 16, 11, "ExitWrap", "243C7FFFFFFF", "5282", "243C80000003")]
    [CpuBudget(14, 132, 14, 35, 14, 15, 14, 15, "ExitFlags", "7400", "5882", "")]
    [CpuBudget(14, 132, 14, 35, 14, 15, 14, 15, "ExitRead", "7400", "5882", "")]
    [CpuBudget(14, 132, 14, 35, 14, 15, 14, 15, "ExitEntry", "7400", "5882", "")]
    [CpuBudget(14, 132, 14, 35, 14, 15, 14, 15, "ExitGrowth", "747F", "5882", "")]
    public void ReconstructExit(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string seed, string step, string expected)
    {
        var a = new M68kAssembler();
        const string loop = "method:exit:BB1";
        bool scaled = shape == "ExitScaled";
        EmitSequence(a, seed + (scaled ? "7263" : "7203"));
        a.Mark(loop);
        if (shape == "ExitEntry") a.Mark("external_entry");
        EmitSequence(a, (shape == "ExitRead" ? "D082" : "D083") + step);
        a.EmitDbra(1, loop);
        bool flags = shape == "ExitFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            keepLiteral: expected == "", sameSize: scaled);
        if (scaled) Assert.Equal(expected + "7263D08351C9FFFCE58A4E75", Convert.ToHexString(code));
        else if (expected != "") Assert.Equal(expected + "7203D08351C9FFFC4E75", Convert.ToHexString(code));
    }
}
