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
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamAddByte", "121052011081", "5210")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamDecWord", "321051413081", "5150")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "RamQuickLong", "221058812081", "5890")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "RamSubLong", "221053812081", "5390")]
    [CpuBudget(4, 36, 4, 9, 4, 2, 4, 2, "RamAddReg", "2210D2802081", "D190")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamSubReg", "321092403081", "9150")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamAddRegByte", "1210D2001081", "D110")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamNeg", "321044413081", "4450")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "RamInvert", "221046812081", "4690")]
    [CpuBudget(8, 44, 8, 7, 8, 2, 8, 2, "RamAddLiteral", "221006811234FEDC2081", "06901234FEDC")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "RamSubLiteral", "3210044112343081", "04501234")]
    [CpuBudget(8, 44, 8, 8, 8, 2, 8, 2, "RamMask", "2210028100AA55002081", "029000AA5500")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "RamTag", "32100041F0F03081", "0050F0F0")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "RamXorImmediate", "12100A0100801081", "0A100080")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamOptOut", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamCarry", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamOverflow", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamLive", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamEntry", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamScope", "221058812081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamOtherBase", "221058812281", "")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "RamMixed", "221058413081", "")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamSelf", "2210D2812081", "")]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "RamBorrow", "321092403081", "")]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "RamNegFlags", "321044413081", "")]
    public void NativeRamArithmeticKeepsWidthsAndLiveFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string words, string folded)
    {
        var a = new M68kAssembler
        {
            GeneratedCodeSizeOptions = new() { FoldNativeRamUpdates = shape != "RamOptOut" },
            GeneratedCodeSizeRanges = shape == "RamScope" ? [] : [("start", "end")]
        };
        a.Mark("start");
        EmitSequence(a, words[..4]);
        if (shape == "RamEntry") a.Mark("public:update");
        EmitSequence(a, words[4..]);
        a.Mark("end");
        var live = M68kConditionCodeSet.Extend | M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
        int mask = 28;
        if (shape is "RamCarry" or "RamBorrow") { live |= M68kConditionCodeSet.Carry; mask |= 1; }
        if (shape is "RamOverflow" or "RamNegFlags") { live |= M68kConditionCodeSet.Overflow; mask |= 2; }
        if (shape is "RamInvert" or "RamMask" or "RamTag" or "RamXorImmediate") { live = M68kConditionCodeSet.All; mask = 31; }
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "RamLive",
            live, mask, keepLiteral: folded.Length == 0, extra: [0x80000080, 0x7FFFFF7F, 0x81000000]);
        if (folded.Length != 0) Assert.Equal(folded + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(16, 88, 16, 21, 16, 6, 16, 6, "PairWriteWords")]
    [CpuBudget(16, 88, 16, 21, 16, 6, 16, 6, "PairWriteWide")]
    [CpuBudget(16, 88, 16, 21, 16, 6, 16, 6, "PairWriteBytes")]
    [CpuBudget(16, 96, 16, 21, 16, 6, 16, 6, "PairWriteLongs")]
    [CpuBudget(16, 88, 16, 21, 16, 6, 16, 6, "PairWriteBack")]
    [CpuBudget(24, 104, 24, 25, 24, 8, 24, 8, "PairWriteAlias")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteFlags")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteOffset")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteValue")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteAddress")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteNamed")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteEntry")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteIndex")]
    [CpuBudget(26, 130, 26, 27, 26, 12, 26, 12, "PairWriteChangedCursor")]
    [CpuBudget(24, 110, 24, 24, 24, 11, 24, 11, "PairWriteScratch")]
    [CpuBudget(28, 118, 32, 27, 28, 13, 28, 13, "PairWriteStoredBase")]
    public void PairedStoresReloadTheOffsetInMemoryOrder(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool wide = shape is "PairWriteWide" or "PairWriteStoredBase";
        bool alias = shape == "PairWriteAlias";
        if (alias)
        {
            // A1 points at the low word of the cursor at (A0). The
            // first store changes the offset used by the second one.
            EmitSequence(a, "0280000000FC224854894290");
        }
        else EmitSequence(a, "4290");
        EmitSequence(a, "24012200"); // stage D1 in D2 and D0 in D1
        int family = shape switch { "PairWriteBytes" => 0x1000, "PairWriteLongs" => 0x2000, _ => 0x3000 };
        if (wide)
        {
            EmitSequence(a, "260920102243D3C032812210548122432001");
        }
        else
        {
            a.EmitWord(0x2010);
            if (shape == "PairWriteEntry") a.Mark("public:first");
            a.EmitWord((ushort)(family | 0x381));
            a.EmitWord(shape == "PairWriteIndex" ? (ushort)0x0804 : (ushort)0x0800);
            if (shape == "PairWriteChangedCursor") EmitSequence(a, "5890");
            a.EmitWord(0x2010);
            a.EmitWord(shape switch
            {
                "PairWriteBack" => (ushort)0x5580, "PairWriteLongs" => (ushort)0x5880,
                "PairWriteBytes" => (ushort)0x5280, _ => (ushort)0x5480
            });
        }
        a.EmitWord((ushort)(family | 0x202));
        if (shape == "PairWriteNamed") a.Mark("public:second");
        a.EmitWord(0xD3C0);
        a.EmitWord((ushort)(family | 0x281));
        bool folded = shape is "PairWriteWords" or "PairWriteWide" or "PairWriteLongs" or
            "PairWriteBytes" or "PairWriteBack" or "PairWriteAlias";
        bool flags = shape == "PairWriteFlags";
        int dead = (shape == "PairWriteOffset" ? 0 : 1) | (shape == "PairWriteScratch" ? 0 : 4) |
            (wide && shape != "PairWriteStoredBase" ? 8 : 0);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "PairWriteValue", flags ? M68kConditionCodeSet.All :
                M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, flags ? 31 : 15,
            deadBase: shape != "PairWriteAddress", keepLiteral: !folded &&
                (shape != "PairWriteStoredBase" || target == M68kCpuTarget.M68020), deadData: dead);
        if (shape == "PairWriteStoredBase") Assert.Contains("2609", Convert.ToHexString(code));
        if (folded)
        {
            int bias = shape switch
            {
                "PairWriteBack" => 254, "PairWriteLongs" => 4, "PairWriteBytes" => 1, _ => 2
            };
            Assert.EndsWith($"2410{family | 0x380:X4}28002010{family | 0x381:X4}08{bias:X2}4E75",
                Convert.ToHexString(code));
        }
    }

    [Theory]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "RootCopyAddress")]
    [CpuBudget(12, 48, 12, 11, 12, 5, 12, 5, "RootCopyBranch")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "RootCopyOther")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "RootCopyName")]
    [CpuBudget(16, 68, 16, 14, 16, 6, 16, 6, "RootCopySource")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "RootCopyMemory")]
    [CpuBudget(16, 76, 16, 16, 16, 5, 16, 5, "RootCopyWrite")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "RootCopyWord")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "RootCopyNegative")]
    public void KeepRootPublicationWhileReusingAnAddressResult(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string done = "method:root:BB1";
        var a = new M68kAssembler();
        a.Mark("method:root");
        bool other = shape == "RootCopyMemory", branch = shape is "RootCopyBranch" or "RootCopySource";
        ushort offset = shape == "RootCopyNegative" ? (ushort)0xFFF8 : (ushort)8;
        a.EmitWord(0x2040); // MOVEA.L D0,A0
        a.EmitWord(other ? (ushort)0x2348 : (ushort)0x2F48);
        a.EmitWord(offset);
        if (shape == "RootCopySource") a.EmitWord(0x5488); // change A0 before Bcc
        if (shape == "RootCopyWrite") EmitSequence(a, "52AF0008");
        if (branch) a.EmitBranch(M68kCondition.Equal, done);
        if (shape == "RootCopyName") a.Mark("export:again");
        a.EmitWord(other ? (ushort)0x2229 : shape == "RootCopyWord" ? (ushort)0x322F : (ushort)0x222F);
        a.EmitWord(shape == "RootCopyOther" ? (ushort)12 : offset);
        a.Mark(done);
        bool forward = shape is "RootCopyAddress" or "RootCopyBranch";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !forward, method: "method:root");
        if (forward)
        {
            string hex = Convert.ToHexString(code);
            Assert.Contains("2F480008", hex);
            Assert.DoesNotContain("222F0008", hex);
        }
    }

    [Theory]
    [CpuBudget(6, 42, 6, 9, 6, 3, 6, 3, "TagWord", "E14872018041", "5240")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "TagByte", "E70800000003", "5600")]
    [CpuBudget(6, 40, 6, 9, 6, 3, 6, 3, "TagLong", "E9807208B380", "5080")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "TagXor", "E5480A400002", "5440")]
    [CpuBudget(6, 40, 6, 9, 6, 3, 6, 3, "TagOr", "E988008000000008", "5080")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "TagAnd", "0240FFF072078041", "5E40")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "TagPartial", "E74872078081", "5E80")]
    [CpuBudget(8, 34, 8, 10, 8, 4, 8, 4, "TagOverlap", "E54872048041", "")]
    [CpuBudget(8, 34, 8, 10, 8, 4, 8, 4, "TagMixed", "E54872078041", "")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "TagOverflow", "E14872098041", "")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "TagRotate", "E15872018041", "")]
    [CpuBudget(8, 46, 8, 8, 8, 4, 8, 4, "TagRight", "E04872018041", "")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "TagLiveX", "E14872018041", "")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "TagLiveSource", "E14872018041", "")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "TagAlternate", "E14872018041", "")]
    public void AddDisjointLowBits(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string words, string quick)
    {
        var a = new M68kAssembler();
        if (shape == "TagAlternate")
        {
            EmitSequence(a, words[..4]);
            a.Mark("public:insert");
            EmitSequence(a, words[4..]);
        }
        else EmitSequence(a, words);
        bool liveX = shape == "TagLiveX";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "TagLiveSource", liveX ? M68kConditionCodeSet.All :
                M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, liveX ? 31 : 15,
            keepLiteral: quick.Length == 0, extra: [0x80FF, 0x7FFFFF, 0x81234567]);
        if (quick.Length != 0) Assert.EndsWith(quick + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(18, 62, 18, 13, 18, 6, 18, 6, "BriefStore", "2243D3C03282")]
    [CpuBudget(18, 62, 18, 14, 18, 6, 18, 6, "BriefLoad", "2243D3C03411")]
    [CpuBudget(16, 54, 16, 13, 16, 6, 16, 6, "BriefWord", "2243D2C03411")]
    [CpuBudget(18, 62, 18, 13, 18, 6, 18, 6, "BriefAlias", "2243D3C03280")]
    [CpuBudget(18, 64, 18, 13, 18, 7, 18, 7, "BriefLive", "2243D3C03282")]
    [CpuBudget(18, 64, 18, 13, 18, 7, 18, 7, "BriefNamed", "2243D3C03282")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "BriefUpdate", "22005080D3C13282")]
    [CpuBudget(16, 62, 16, 13, 16, 5, 16, 5, "BriefGap", "220050805282D3C13282")]
    [CpuBudget(18, 68, 18, 13, 18, 7, 18, 7, "BriefRead", "22005080D481D3C13282")]
    [CpuBudget(18, 68, 18, 13, 18, 7, 18, 7, "BriefWrite", "22005080D082D3C13282")]
    [CpuBudget(18, 68, 18, 15, 18, 7, 18, 7, "BriefFault", "220050803410D3C13282")]
    [CpuBudget(16, 60, 16, 12, 16, 6, 16, 6, "BriefNarrow", "22005080D2C13282")]
    [CpuBudget(16, 60, 16, 12, 16, 6, 16, 6, "BriefOld", "22005080D3C13281")]
    public void DirectAndUpdatedBriefAddress(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string words)
    {
        var a = new M68kAssembler();
        // Keep D0 even, while allowing a nonzero upper half on ADDA.W.
        EmitSequence(a, shape == "BriefWord" ? "024000FC" : "0280000000FC");
        if (words.StartsWith("2243", StringComparison.Ordinal))
            EmitSequence(a, "26095883"); // D3 = A1 + 4
        if (shape == "BriefNamed")
        {
            EmitSequence(a, words[..4]);
            a.Mark("public:add");
            EmitSequence(a, words[4..]);
        }
        else EmitSequence(a, words);
        bool paired = shape is "BriefUpdate" or "BriefGap";
        bool indexed = target != M68kCpuTarget.M68020 &&
            shape is "BriefStore" or "BriefLoad" or "BriefWord" or "BriefAlias";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            words.StartsWith("2200", StringComparison.Ordinal), M68kConditionCodeSet.All,
            31, deadBase: shape != "BriefLive", sameSize: indexed, keepLiteral: !indexed && !paired);
        if (paired) Assert.EndsWith("338208F84E75", Convert.ToHexString(code));
    }
}
