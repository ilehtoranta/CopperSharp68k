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
    [CpuBudget(22, 72, 22, 16, 22, 8, 22, 8, "DeltaCmpLiteral")]
    [CpuBudget(22, 72, 22, 16, 22, 8, 22, 8, "DeltaCmpReg")]
    [CpuBudget(22, 72, 22, 16, 22, 8, 22, 8, "DeltaCmpNegative")]
    [CpuBudget(26, 74, 26, 18, 26, 8, 26, 8, "DeltaCmpEight")]
    [CpuBudget(22, 72, 24, 17, 22, 8, 22, 8, "DeltaCmpMixed")]
    [CpuBudget(22, 72, 22, 16, 22, 8, 22, 8, "DeltaCmpLast")]
    [CpuBudget(28, 78, 28, 18, 28, 8, 28, 8, "DeltaCmpLive")]
    [CpuBudget(30, 84, 30, 20, 30, 8, 30, 8, "DeltaCmpFlags")]
    [CpuBudget(28, 78, 28, 18, 28, 8, 28, 8, "DeltaCmpCarry")]
    [CpuBudget(26, 78, 26, 18, 26, 8, 26, 8, "DeltaCmpEntry")]
    [CpuBudget(26, 78, 26, 18, 26, 8, 26, 8, "DeltaCmpInside")]
    [CpuBudget(30, 84, 30, 20, 30, 8, 30, 8, "DeltaCmpDistance")]
    [CpuBudget(26, 74, 26, 17, 26, 9, 26, 9, "DeltaCmpScratch")]
    [CpuBudget(26, 78, 26, 18, 26, 8, 26, 8, "DeltaCmpOverride")]
    [CpuBudget(28, 78, 28, 19, 28, 8, 28, 8, "DeltaCmpHalf")]
    [CpuBudget(26, 78, 26, 18, 26, 8, 26, 8, "DeltaCmpZero")]
    public void CompareSuccessiveDifferencesOnlyOnExclusiveEdges(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string first = "method:diff:BB1", next = "method:diff:BB2",
            second = "method:diff:BB3", done = "method:diff:BB4";
        string variant = shape["DeltaCmp".Length..];
        var a = new M68kAssembler();
        int one = variant switch { "Eight" => 8, "Negative" => -3, _ => 7 };
        int two = variant switch { "Eight" => 0, "Negative" => 5, "Distance" => 27, "Zero" => 7, _ => 1 };
        bool register = variant is "Reg" or "Mixed" or "Scratch";
        if (register) EmitSequence(a, "7207B081"); // MOVEQ #7,D1 and CMP.L D1,D0
        else
        {
            a.EmitWord(0x0C80);
            a.EmitLong(unchecked((uint)one));
        }
        if (variant == "Inside") a.Mark("public:flags");
        a.EmitBranch(M68kCondition.NotEqual, next);
        a.Mark(first);
        if (variant == "Live") a.EmitWord(0x2400);
        if (variant == "Carry") a.EmitWord(0x55C2); // SCS D2
        if (variant == "Scratch") a.EmitWord(0x2401);
        a.EmitWord(0x7041);
        a.EmitBranch(M68kCondition.True, done);
        a.Mark(next);
        if (variant == "Entry") a.Mark("public:second");
        if (variant == "Override")
            a.SetInstructionEffects(a.Offset, new(1, 0, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        if (variant == "Reg") EmitSequence(a, "7201B081");
        else if (variant == "Last") a.EmitWord(0x5380);
        else if (variant == "Half") EmitSequence(a, "0C400001");
        else
        {
            a.EmitWord(0x0C80);
            a.EmitLong((uint)two);
        }
        a.EmitBranch(M68kCondition.Equal, second);
        a.EmitWord(0x7042);
        a.EmitBranch(M68kCondition.True, done);
        a.Mark(second);
        a.EmitWord(0x7043);
        a.Mark(done);
        a.EmitWord(0xB780); // EOR.L D3,D0
        bool x = variant == "Flags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, register,
            x ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, x ? 31 : 0,
            keepLiteral: variant is "Flags" or "Distance" or "Half",
            extra: [4, 5, 6, 7, 8, 26, 27, 28, 0x10001, 0xFFFFFFFC]);
        string hex = Convert.ToHexString(code);
        if (variant == "Mixed" && target == M68kCpuTarget.M68020)
            Assert.StartsWith("7207B08166", hex); // keep the next loop aligned
        else if (variant is "Literal" or "Reg" or "Mixed" or "Last")
        {
            Assert.StartsWith("5F8066", hex);
            Assert.Contains("5C8067", hex);
        }
        if (variant == "Negative") Assert.StartsWith("568066", hex);
        if (variant is "Live" or "Carry" or "Inside" or "Entry" or "Flags" or "Scratch" or
            "Distance" or "Zero" or "Override" or "Half") Assert.False(hex.StartsWith("5F8066", StringComparison.Ordinal));
    }
}
