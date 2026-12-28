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
    [CpuBudget(14, 80, 14, 32, 14, 4, 14, 4, "SmallResultExact")]
    [CpuBudget(20, 96, 20, 35, 20, 5, 20, 5, "SmallResultOver")]
    [CpuBudget(10, 72, 10, 30, 12, 4, 12, 4, "SmallResultByte")]
    [CpuBudget(16, 88, 16, 33, 18, 5, 18, 5, "SmallResultByteOver")]
    [CpuBudget(12, 72, 12, 31, 12, 4, 12, 4, "SmallResultWide")]
    [CpuBudget(18, 88, 18, 34, 18, 5, 18, 5, "SmallResultWideOver")]
    [CpuBudget(6, 66, 6, 28, 6, 3, 6, 3, "SmallResultBoth")]
    [CpuBudget(12, 72, 12, 31, 12, 4, 12, 4, "SmallResultWordMask")]
    [CpuBudget(14, 78, 14, 32, 14, 4, 14, 4, "SmallResultZero")]
    [CpuBudget(14, 80, 14, 32, 14, 4, 14, 4, "SmallResultUnknown")]
    [CpuBudget(16, 114, 16, 33, 16, 5, 16, 5, "SmallResultSigned")]
    [CpuBudget(20, 96, 20, 35, 20, 5, 20, 5, "SmallResultEntry")]
    [CpuBudget(20, 96, 20, 35, 20, 5, 20, 5, "SmallResultMaskEntry")]
    [CpuBudget(20, 96, 20, 35, 20, 5, 20, 5, "SmallResultOverride")]
    [CpuBudget(18, 96, 18, 36, 18, 7, 18, 7, "SmallResultReaching")]
    [CpuBudget(24, 128, 24, 39, 24, 8, 24, 8, "SmallResultBadEdge")]
    [CpuBudget(14, 80, 14, 32, 14, 4, 14, 4, "SmallResultReg")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SmallResultCopy")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "SmallResultCopyBit")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "SmallResultCopyNeg")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "SmallResultCopyNegDead")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "SmallResultHalf")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "SmallResultHalfNeg")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "SmallResultHalfDead")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "SmallResultHalfDirty")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SmallResultHalfUnknown")]
    public void NarrowOnlyProvenUnsignedResults(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string alternate = "method:tint:BB1", join = "method:tint:BB2";
        string variant = shape["SmallResult".Length..];
        bool copy = variant.StartsWith("Copy", StringComparison.Ordinal);
        bool half = variant.StartsWith("Half", StringComparison.Ordinal);
        var a = new M68kAssembler();
        if (copy || half)
        {
            if (variant == "Copy") a.EmitWord(0x727F);
            else if (variant == "HalfDirty") EmitSequence(a, "323C0100");
            else if (variant != "HalfUnknown")
            {
                a.EmitWord(0x0281);
                a.EmitLong(variant switch
                {
                    "CopyNeg" or "CopyNegDead" => 255, "CopyBit" => 256,
                    "Half" => 32767, _ => 65535
                });
            }
            EmitSequence(a, copy ? "70001001" : "70003001");
        }
        else
        {
            if (variant is "Reaching" or "BadEdge")
            {
                a.EmitWord(0x4A80);
                a.EmitBranch(M68kCondition.Equal, alternate);
                a.EmitWord(0x720F);
                a.EmitBranch(M68kCondition.True, join);
                a.Mark(alternate);
                a.EmitWord(variant == "BadEdge" ? (ushort)0x72FF : (ushort)0x7207);
                a.Mark(join);
            }
            else if (variant == "WordMask") EmitSequence(a, "024100FF");
            else if (variant == "Signed") a.EmitWord(0x72FF);
            else if (variant == "Both") EmitSequence(a, "720F");
            else if (variant != "Unknown")
            {
                a.EmitWord(0x0281);
                a.EmitLong(variant switch
                {
                    "Byte" or "ByteOver" => 15, "Wide" => 0xFFFF00FF, "WideOver" => 0xFFFF01FF,
                    "Zero" => 0, _ => 255
                });
            }
            if (variant == "Entry") a.Mark("public:middle");
            if (variant == "Override")
                a.SetInstructionEffects(a.Offset, new(0, 1, 0, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            if (variant != "Both")
            {
                a.EmitWord(variant == "Reg" ? (ushort)0x343C : (ushort)0x303C);
                a.EmitWord(variant switch
                {
                    "Byte" => 17, "ByteOver" => 18, "Over" => 258, "Reaching" or "BadEdge" => 272,
                    _ => 257
                });
            }
            a.EmitWord(variant switch { "Both" => 0xC2C1, "Reg" => 0xC4C1, _ => 0xC0C1 });
            if (variant == "MaskEntry") a.Mark("public:mask");
            a.EmitWord(variant switch { "Both" => 0x0281, "Reg" => 0x0282, _ => 0x0280 });
            a.EmitLong(variant is "Byte" or "ByteOver" or "Both" ? 255u : 65535u);
        }

        bool fold = variant is "Exact" or "Byte" or "Wide" or "WordMask" or "Zero" or "Reaching" or
            "Reg" or "Both" or "Copy" or "CopyNegDead" or "Half" or "HalfDead";
        var live = M68kConditionCodeSet.All;
        if (variant is "CopyNegDead" or "HalfDead") live &= ~M68kConditionCodeSet.Negative;
        // The existing MOVEQ and short-mask passes still shorten the
        // over-limit cases. Their final AND must survive.
        bool shorten = variant is "ByteOver" or "WideOver";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : 23, keepLiteral: !fold && !shorten);
        if (shorten) Assert.Contains("02800000", Convert.ToHexString(code));
        if (fold && (copy || half)) Assert.EndsWith("20014E75", Convert.ToHexString(code));
        if (fold && !copy && !half) Assert.DoesNotContain("02800000", Convert.ToHexString(code));
    }
}
