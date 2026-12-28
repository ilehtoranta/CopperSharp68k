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
    [CpuBudget(20, 76, 20, 15, 20, 9, 20, 9, "StoredConstant")]
    [CpuBudget(20, 76, 20, 15, 20, 9, 20, 9, "StoredQuick")]
    [CpuBudget(20, 76, 20, 15, 20, 9, 20, 9, "StoredSigned")]
    [CpuBudget(20, 76, 20, 15, 20, 9, 20, 9, "StoredEight")]
    [CpuBudget(20, 76, 20, 15, 20, 9, 20, 9, "StoredFlags")]
    [CpuBudget(22, 78, 22, 16, 16, 7, 16, 7, "StoredCarry")]
    [CpuBudget(22, 78, 22, 16, 24, 9, 24, 9, "StoredExtend")]
    [CpuBudget(22, 78, 22, 16, 22, 8, 22, 8, "StoredValue")]
    [CpuBudget(22, 78, 22, 16, 24, 9, 24, 9, "StoredEntry")]
    public void GuardedStoreComparison(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string skip = "method:store:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "518F2200"); // SUBQ.L #8,A7 / MOVE.L D0,D1
        a.Mark("method:store:BB1");
        if (shape == "StoredEntry") a.Mark("public:save");
        EmitSequence(a, "2F410004");
        int constant = shape switch { "StoredEight" => -8, "StoredFlags" => 3, _ => -1 };
        if (shape == "StoredQuick") EmitSequence(a, "70FFB280");
        else
        {
            a.EmitWord(0x0C81);
            a.EmitLong(unchecked((uint)constant));
        }
        var condition = shape switch
        {
            "StoredCarry" or "StoredFlags" => M68kCondition.Higher,
            "StoredSigned" => M68kCondition.LessThan,
            _ => M68kCondition.Equal
        };
        a.EmitBranch(condition, skip);
        a.Mark("method:store:BB2");
        EmitSequence(a, "242F0004"); // MOVE.L 4(A7),D2
        a.Mark(skip);
        if (shape != "StoredValue") a.EmitWord(0x2001);
        a.EmitWord(0x508F);
        bool extend = shape == "StoredExtend";
        var flags = M68kConditionCodeSet.All;
        if (!extend) flags &= ~M68kConditionCodeSet.Extend;
        byte[] code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            false, flags, extend ? 31 : 15);
        string hex = Convert.ToHexString(code);
        Assert.DoesNotContain("242F0004", hex);
        if (shape is "StoredCarry" or "StoredExtend" or "StoredValue" or "StoredEntry")
            Assert.DoesNotContain("5280", hex);
        else Assert.Contains(constant switch { -8 => "5080", 3 => "5780", _ => "5280" }, hex);
    }

    [Theory]
    [CpuBudget(10, 40, 8, 8, 8, 4, 8, 4, "WordSum")]
    [CpuBudget(14, 52, 12, 11, 12, 6, 12, 6, "WordSumByte")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "WordSumEntry")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "WordSumAddress")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "WordSumFlags")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "WordSumRepeat")]
    public void SignedWordSum(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(shape == "WordSumRepeat" ? (ushort)0x2240 : (ushort)0x2241);
        if (shape == "WordSumEntry") a.Mark("public:middle");
        a.EmitWord(0xD3C3); // ADDA.L D3,A1
        if (shape == "WordSumByte")
            EmitSequence(a, target == M68kCpuTarget.M68000 ? "4882D2C2" : "49C2D3C2");
        EmitSequence(a, "D2C02009"); // ADDA.W D0,A1 / MOVE.L A1,D0
        bool fold = target != M68kCpuTarget.M68000 && shape is "WordSum" or "WordSumByte";
        bool flags = shape == "WordSumFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero,
            flags ? 31 : 12, deadBase: shape != "WordSumAddress", keepLiteral: !fold);
        if (fold) Assert.StartsWith("48C0D081D083", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "BackStore")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "BackEntry")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "BackFlags")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "BackUpdate")]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "BackDestination")]
    public void AddressCopyBack(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "24402082"); // MOVEA.L D0,A2 / MOVE.L D2,(A0)
        if (shape == "BackEntry") a.Mark("public:restore");
        if (shape == "BackUpdate") a.EmitWord(0x588A);
        if (shape == "BackDestination") EmitSequence(a, "2018");
        a.EmitWord(0x200A);
        if (shape != "BackFlags") a.EmitWord(0x76FF);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: shape != "BackStore");
    }

    [Theory]
    [CpuBudget(14, 60, 14, 12, 14, 6, 14, 6, "ReloadFall")]
    [CpuBudget(18, 60, 18, 12, 18, 6, 18, 6, "ReloadTaken")]
    [CpuBudget(16, 64, 16, 13, 16, 7, 16, 7, "ReloadOther")]
    [CpuBudget(20, 80, 20, 16, 20, 8, 20, 8, "ReloadChange")]
    [CpuBudget(22, 88, 22, 18, 22, 8, 22, 8, "ReloadAlias")]
    [CpuBudget(18, 76, 18, 15, 18, 7, 18, 7, "ReloadJoin")]
    [CpuBudget(18, 76, 18, 15, 18, 7, 18, 7, "ReloadEntry")]
    [CpuBudget(18, 76, 18, 15, 18, 7, 18, 7, "ReloadEffects")]
    public void GuardedStoreReload(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string skip = "method:reload:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "518F2F400004");
        if (shape == "ReloadChange") a.EmitWord(0x5200); // ADDQ.B #1,D0
        if (shape == "ReloadAlias") EmitSequence(a, "1F410007");
        bool taken = shape is "ReloadTaken" or "ReloadJoin";
        a.EmitBranch(M68kCondition.Equal, skip);
        if (taken)
        {
            a.EmitWord(0x2441); // MOVEA leaves the stored flags intact
            if (shape != "ReloadJoin")
            {
                a.EmitWord(0x508F);
                a.EmitWord(0x4E75);
            }
            a.Mark(skip);
        }
        if (shape == "ReloadEntry") a.Mark("public:reload");
        if (shape == "ReloadEffects")
            a.SetInstructionEffects(a.Offset, new(0, 1, 128, 0,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Stack, M68kMemorySet.None, 0, true, false));
        EmitSequence(a, shape == "ReloadOther" ? "242F0004" : "202F0004");
        if (!taken)
        {
            a.EmitWord(0x2441);
            a.Mark(skip);
        }
        a.EmitWord(0x508F);
        bool fold = shape is "ReloadFall" or "ReloadTaken" or "ReloadOther";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "BiasLong")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BiasWord")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BiasByte")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "BiasNegative")]
    [CpuBudget(8, 38, 8, 7, 8, 4, 8, 4, "BiasOverflow")]
    [CpuBudget(8, 38, 8, 7, 8, 4, 8, 4, "BiasCarry")]
    [CpuBudget(8, 38, 8, 7, 8, 4, 8, 4, "BiasExtend")]
    [CpuBudget(8, 38, 8, 7, 8, 4, 8, 4, "BiasEntry")]
    [CpuBudget(8, 38, 8, 7, 8, 4, 8, 4, "BiasDifferent")]
    public void CancelNegationBias(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int quick = shape switch
        {
            "BiasByte" => 0x5200, "BiasWord" => 0x5040, "BiasNegative" => 0x5F80, _ => 0x5280
        };
        a.EmitWord((ushort)quick);
        if (shape == "BiasEntry") a.Mark("public:middle");
        a.EmitWord((ushort)(0x4400 | (quick & 0xC0))); // NEG.B/W/L D0
        a.EmitWord((ushort)(shape == "BiasDifferent" ? 0x5480 : quick));
        var (extra, bit) = shape switch
        {
            "BiasCarry" => (M68kConditionCodeSet.Carry, 1),
            "BiasOverflow" => (M68kConditionCodeSet.Overflow, 2),
            "BiasExtend" => (M68kConditionCodeSet.Extend, 16),
            _ => (M68kConditionCodeSet.None, 0)
        };
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | extra, 12 | bit,
            keepLiteral: bit != 0 || shape is "BiasEntry" or "BiasDifferent");
    }

    [Theory]
    [CpuBudget(20, 138, 20, 36, 20, 17, 20, 17, "PadBackedge")]
    [CpuBudget(24, 180, 24, 48, 24, 20, 24, 20, "PadBriefIndex")]
    [CpuBudget(20, 138, 20, 42, 20, 17, 20, 17, "PadExport")]
    [CpuBudget(20, 138, 20, 42, 20, 17, 20, 17, "PadReturn")]
    [CpuBudget(26, 150, 26, 45, 26, 18, 26, 18, "PadAddress")]
    [CpuBudget(24, 162, 24, 48, 24, 17, 24, 17, "PadExtension")]
    public void SkipLoopPadding(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string body = "method:pad:BB1", head = "method:pad:BB2", test = "method:pad:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "72037600"); // MOVEQ #3,D1 / MOVEQ #0,D3
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        if (shape == "PadExport") a.Mark("public:alternate");
        if (shape == "PadReturn") a.MarkReturnAddress("generated:unwind_site:1");
        if (shape == "PadExtension") EmitSequence(a, "D0BC00000001");
        else if (shape == "PadBriefIndex") EmitSequence(a, "118038005280"); // MOVE.B D0,(A0,D3.L) / ADDQ.L #1,D0
        else a.EmitWord(0x5280); // ADDQ.L #1,D0
        a.Mark(head);
        a.RequestLongAlignment(head);
        a.EmitWord(0x5483); // ADDQ.L #2,D3
        a.Mark(test);
        a.EmitDbra(1, body);
        if (shape == "PadAddress")
        {
            a.EmitWord(0x203C);
            a.EmitAddress(body);
        }
        bool moved = target == M68kCpuTarget.M68020 && shape is "PadBackedge" or "PadBriefIndex";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, sameSize: moved, keepLiteral: !moved);
        Assert.Equal(0, a.Labels[head] & 3);
        Assert.Equal(0x4E, code[moved ? a.Labels[body] - 2 : a.Labels[head] - 2]);
        Assert.Equal(0x71, code[moved ? a.Labels[body] - 1 : a.Labels[head] - 1]);
    }

    [Theory]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "ExtractImmediate")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "ExtractRegister")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "ExtractLong")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "ExtractCompact")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "ExtractLowWord")]
    [CpuBudget(12, 36, 12, 9, 12, 5, 12, 5, "ExtractFlags")]
    [CpuBudget(20, 56, 20, 13, 20, 7, 20, 7, "ExtractEntry")]
    [CpuBudget(20, 56, 20, 13, 22, 7, 22, 7, "ExtractWrongMask")]
    [CpuBudget(12, 40, 12, 9, 14, 4, 14, 4, "ExtractSame")]
    public void ExtractByteAndReplaceMask(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "72003200"); // MOVEQ #0,D1 / MOVE.W D0,D1
        if (shape == "ExtractEntry") a.Mark("public:middle");
        EmitSequence(a, shape switch
        {
            "ExtractCompact" => "74004602", // MOVEQ #0,D2 / NOT.B D2
            "ExtractSame" => "223C000000FF",
            _ => "243C000000FF"
        });
        EmitSequence(a, shape switch
        {
            "ExtractRegister" => "C242", // AND.W D2,D1
            "ExtractLong" => "C282", // AND.L D2,D1
            "ExtractWrongMask" => "0241007F",
            _ => "024100FF"
        });
        EmitSequence(a, shape switch
        {
            "ExtractSame" => "323CFF00",
            "ExtractLowWord" => "343C7FFF",
            _ => "343CFF00"
        });
        if (shape != "ExtractFlags") a.EmitWord(0xC480); // AND.L D0,D2
        bool fold = shape is not ("ExtractEntry" or "ExtractWrongMask" or "ExtractSame");
        // Literal shortening and a register AND are independent of
        // replacing the word copy by a byte copy.
        bool keep = shape == "ExtractWrongMask" && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            false, M68kConditionCodeSet.All, 31, keepLiteral: keep);
        Assert.Equal(fold, Convert.ToHexString(code).StartsWith("72001200", StringComparison.Ordinal));
    }

    [Theory]
    [CpuBudget(8, 34, 8, 9, 8, 3, 8, 3, "IndexByte")]
    [CpuBudget(8, 34, 8, 9, 8, 3, 8, 3, "IndexWord")]
    [CpuBudget(8, 38, 8, 9, 8, 3, 8, 3, "IndexLong")]
    [CpuBudget(8, 34, 8, 9, 8, 3, 8, 3, "IndexTemp")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "IndexAddressLive")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "IndexRegisterLive")]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "IndexSourceLive")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "IndexEntry")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "IndexTooWide")]
    public void StagedIndexStore(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7404); // MOVEQ #4,D2
        bool staged = shape is "IndexTemp" or "IndexSourceLive";
        if (staged) a.EmitWord(0x7200);
        EmitSequence(a, shape switch
        {
            "IndexLong" => "2200",
            "IndexWord" => "3200",
            _ => "1200"
        });
        if (shape == "IndexEntry") a.Mark("public:setup");
        a.EmitWord(0x2248); // MOVEA.L A0,A1
        EmitSequence(a, staged ? "2002D3C0" : "D3C2");
        EmitSequence(a, shape switch
        {
            "IndexLong" => "2281",
            "IndexWord" or "IndexTooWide" => "3281",
            _ => "1281"
        });
        bool keep = shape is "IndexSourceLive" or "IndexRegisterLive" or "IndexEntry" or "IndexTooWide";
        int dead = (shape == "IndexRegisterLive" ? 0 : 2) | (shape == "IndexTemp" ? 1 : 0);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: !keep && shape != "IndexAddressLive", keepLiteral: keep && !staged, deadData: dead);
        if (shape == "IndexSourceLive") Assert.Contains("2002D3C01281", Convert.ToHexString(code));
        if (shape is "IndexTemp" or "IndexByte") Assert.Contains("11802800", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "StagedCmpLeft")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "StagedCmpRight")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "StagedCmpPair")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "StagedCmpClash")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedCmpWord")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StagedCmpByte")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "StagedCmpEntry")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "StagedCmpLive")]
    public void StagedComparison(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2200); // MOVE.L D0,D1
        if (shape == "StagedCmpEntry") a.Mark("public:compare");
        EmitSequence(a, shape switch
        {
            "StagedCmpRight" => "B681",
            "StagedCmpByte" => "B203",
            "StagedCmpWord" => "B243",
            "StagedCmpPair" => "2403B282", // MOVE.L D3,D2 / CMP.L D2,D1
            "StagedCmpClash" => "2003B280", // Second copy overwrites D0
            _ => "B283"
        });
        int dead = shape switch { "StagedCmpPair" => 6, "StagedCmpClash" => 3, "StagedCmpLive" => 0, _ => 2 };
        bool keep = shape is "StagedCmpEntry" or "StagedCmpLive";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: dead, keepLiteral: keep);
        if (!keep) Assert.Equal(4, code.Length);
    }

    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "WordLiteralAfterFlags")]
    [CpuBudget(12, 36, 12, 9, 12, 5, 12, 5, "WordLiteralLowLive")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "WordLiteralHighLive")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "WordLiteralMaskLive")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "WordLiteralCopyLive")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "WordLiteralEntry")]
    public void WordLiteralLiveness(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "243C00004123"); // MOVE.L #$4123,D2
        if (shape == "WordLiteralEntry") a.Mark("public:use");
        EmitSequence(a, shape switch
        {
            "WordLiteralAfterFlags" => "7600B042", // MOVEQ sets NZ before CMP.W
            "WordLiteralLowLive" => "C24236027400", // AND.W / consume low half before overwrite
            "WordLiteralHighLive" => "82423400", // OR.W / MOVE.W D0,D2 keeps upper half
            "WordLiteralCopyLive" => "3202",
            "WordLiteralMaskLive" => "C480", // AND.L D0,D2, return all 32 bits
            _ => "B042"
        });
        bool dead = shape is "WordLiteralAfterFlags" or "WordLiteralEntry";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: dead ? 4 : 0, keepLiteral: !dead && shape != "WordLiteralLowLive");
        if (shape == "WordLiteralEntry")
            Assert.Equal("B042", Convert.ToHexString(code.AsSpan(a.Labels["public:use"], 2)));
        if (shape == "WordLiteralLowLive")
            Assert.Contains("C2423602", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 40, 12, 10, 12, 5, 12, 5, "HighMaskWord")]
    [CpuBudget(12, 40, 12, 10, 12, 5, 12, 5, "HighMaskEqual")]
    [CpuBudget(14, 46, 14, 11, 14, 5, 14, 5, "HighMaskLong")]
    [CpuBudget(12, 40, 12, 10, 12, 5, 12, 5, "HighMaskByte")]
    [CpuBudget(12, 40, 12, 10, 12, 5, 12, 5, "HighMaskNibble")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "HighMaskFlags")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "HighMaskLive")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "HighMaskEntry")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "HighMaskHoles")]
    public void HighMaskGuard(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string skip = "method:guard:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x243C); // MOVE.L #mask,D2
        a.EmitLong(shape switch
        {
            "HighMaskLong" => 0xFFE00000, "HighMaskByte" => 0xF0,
            "HighMaskNibble" => 0xF000, "HighMaskHoles" => 0xD000, _ => 0xFF00
        });
        a.EmitWord(0xC480); // AND.L D0,D2
        if (shape == "HighMaskEntry") a.Mark("public:test");
        a.EmitBranch(shape == "HighMaskEqual" ? M68kCondition.Equal : M68kCondition.NotEqual, skip);
        a.EmitWord(0x7609);
        a.Mark(skip);
        if (shape != "HighMaskFlags") a.EmitWord(0x2803);
        bool reject = shape is "HighMaskFlags" or "HighMaskLive" or "HighMaskEntry" or "HighMaskHoles";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: shape == "HighMaskLive" ? 0 : 4, keepLiteral: reject,
            extra: [15, 16, 17, 256, 257, 4095, 4096, 4097, 0x1FFFFF, 0x200000, 0x200001]);
        if (!reject) Assert.Equal(0x0C, code[0]);
    }

    [Theory]
    [CpuBudget(12, 42, 12, 10, 12, 4, 12, 4, "RangeCopyByte")]
    [CpuBudget(12, 42, 12, 10, 12, 4, 12, 4, "RangeCopyWord")]
    [CpuBudget(14, 44, 14, 11, 14, 6, 14, 6, "RangeCopyBound")]
    [CpuBudget(14, 44, 14, 11, 14, 6, 14, 6, "RangeCopyHigh")]
    [CpuBudget(16, 50, 16, 12, 16, 6, 16, 6, "RangeCopyLimit")]
    [CpuBudget(12, 42, 12, 10, 12, 4, 12, 4, "RangeCopyFlags")]
    [CpuBudget(16, 50, 16, 12, 16, 6, 16, 6, "RangeCopyLive")]
    [CpuBudget(16, 50, 16, 12, 16, 6, 16, 6, "RangeCopyEntry")]
    public void GuardedRangeCopy(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string skip = "method:range:BB2";
        var a = new M68kAssembler();
        if (shape == "RangeCopyBound") EmitSequence(a, "74003400"); // unsigned word in D2
        a.EmitWord(0x7200);
        EmitSequence(a, shape switch
        {
            "RangeCopyWord" => "32000C8000010000", // CMP.L #65536,D0
            "RangeCopyBound" => "12020C420100", // CMP.W #256,D2
            "RangeCopyHigh" => "12000C400100", // upper word unknown
            "RangeCopyLimit" => "12000C8000000101", // 256 can reach the copy
            "RangeCopyFlags" => "12000C80000000FF",
            _ => "12000C8000000100"
        });
        a.EmitBranch(shape == "RangeCopyFlags" ? M68kCondition.Higher : M68kCondition.CarryClear, skip);
        if (shape == "RangeCopyEntry") a.Mark("public:copy");
        a.EmitWord(0x2601); // MOVE.L D1,D3
        a.Mark(skip);
        bool reject = shape is "RangeCopyHigh" or "RangeCopyLimit" or "RangeCopyLive" or "RangeCopyEntry";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "RangeCopyLive",
            M68kConditionCodeSet.All, 31, keepLiteral: reject, extra: [256, 257, 65535, 65536, 65537]);
        if (!reject) Assert.DoesNotContain("2601", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 40, 12, 10, 12, 4, 12, 4, "MaskStoreDead")]
    [CpuBudget(14, 44, 14, 11, 14, 5, 14, 5, "MaskStoreLive")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskStoreLong")]
    [CpuBudget(18, 54, 18, 14, 18, 6, 18, 6, "MaskStoreIndex")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "MaskTerminalDead")]
    [CpuBudget(12, 44, 12, 10, 12, 3, 12, 3, "MaskTerminalLive")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "MaskTerminalIndex")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MaskTerminalFlags")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "MaskLongDead")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "MaskWordDead")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "MaskLongLive")]
    [CpuBudget(12, 40, 12, 9, 12, 5, 12, 5, "MaskWordLive")]
    [CpuBudget(14, 48, 14, 10, 14, 6, 14, 6, "MaskEarlierUse")]
    [CpuBudget(12, 40, 12, 9, 12, 5, 12, 5, "MaskIncoming")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "MaskLowAnd")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MaskLowSign")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "MaskLowOr")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "MaskLowEor")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "MaskLowZero")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MaskHighWord")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "MaskHighSign")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MaskHighZero")]
    [CpuBudget(14, 50, 14, 12, 14, 4, 14, 4, "MaskIndexWrite")]
    [CpuBudget(16, 58, 16, 13, 16, 4, 16, 4, "MaskIndexRead")]
    [CpuBudget(18, 62, 18, 15, 18, 5, 18, 5, "MaskIndexSum")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "MaskIndexWord")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "MaskAddressWord")]
    public void MaskedWordLiveness(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        string sequence = shape switch
        {
            "MaskIndexWrite" => "243C00003330C48033822800",
            "MaskIndexRead" => "243C00003330C4803431280033420004",
            "MaskIndexSum" => "243C00003330C480D471280033420004",
            "MaskIndexWord" => "02820000FFFF31822000",
            "MaskAddressWord" => "02820000FFFF3242",
            "MaskStoreDead" => "7400340002427FFF0042800031420004",
            "MaskStoreLive" => "7400340002427FFF0042800031420004",
            "MaskStoreLong" => "7400340002427FFF0042800021420004",
            "MaskStoreIndex" => "740034000242000C0042000231822800",
            "MaskTerminalDead" => "02820000FFFF31420004",
            "MaskTerminalLive" => "02820000FFFF31420004",
            "MaskTerminalIndex" => "02820000FFFF31822800",
            "MaskTerminalFlags" => "02820000FFFF3242",
            "MaskLongDead" => "74003400223C00003333C481",
            "MaskWordDead" => "74003400323C3333C481",
            "MaskLongLive" => "74003400223C00003333C481",
            "MaskWordLive" => "74003400323C3333C481",
            "MaskEarlierUse" => "74003400323C3333D681C481",
            "MaskIncoming" => "74003400323C3333C481",
            "MaskLowAnd" => "74003400028200007373",
            "MaskLowSign" => "7400340002820000F373",
            "MaskLowOr" => "74001400008200007373",
            "MaskLowEor" => "740014000A8200007373",
            "MaskLowZero" => "740034000A820000F373",
            "MaskHighWord" => "3400028200007373",
            "MaskHighSign" => "7400140000820000F373",
            "MaskHighZero" => "34000A8200007373",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        if (shape == "MaskIncoming")
        {
            EmitSequence(a, sequence[..^4]);
            a.Mark("public:and");
            sequence = sequence[^4..];
        }
        EmitSequence(a, sequence);
        bool deadMask = shape is "MaskLongDead" or "MaskWordDead" or "MaskEarlierUse" or "MaskIncoming";
        bool index = shape.StartsWith("MaskIndex", StringComparison.Ordinal);
        bool deadValue = index || shape is "MaskAddressWord" or "MaskStoreDead" or "MaskStoreLong" or "MaskStoreIndex" or
            "MaskTerminalDead" or "MaskTerminalIndex" or "MaskTerminalFlags";
        bool shorten = shape is "MaskIndexRead" or "MaskIndexWord" or "MaskAddressWord" or "MaskStoreDead" or "MaskTerminalDead" or "MaskLongDead" or
            "MaskWordDead" or "MaskLowAnd" or "MaskLowOr" or "MaskLowEor" or "MaskLowZero" or
            "MaskLowSign" or "MaskStoreLive" or "MaskStoreLong";
        bool zeroOnly = shape is "MaskLowZero" or "MaskHighZero";
        var live = shape == "MaskAddressWord" || index ? M68kConditionCodeSet.None :
            zeroOnly ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.All;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, deadMask,
            live, live == M68kConditionCodeSet.None ? 0 : zeroOnly ? 4 : 31,
            keepLiteral: !shorten, deadData: deadValue ? 4 : 0);
        if (shape == "MaskIndexRead") Assert.StartsWith("243C00003330C480", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "StoreAddress")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "StoreAddressLong")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "StoreAddressData")]
    [CpuBudget(4, 28, 4, 6, 4, 2, 4, 2, "StoreOtherPost")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "StoreFromInput")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "StoreDataLong")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "StoreDataWord")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "StoreDataByte")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "StoreTestWidth")]
    [CpuBudget(10, 38, 8, 9, 8, 3, 8, 3, "StoreTestShort")]
    [CpuBudget(8, 38, 6, 8, 6, 3, 6, 3, "StoreTestPre")]
    [CpuBudget(8, 38, 6, 8, 6, 3, 6, 3, "StoreTestPost")]
    [CpuBudget(10, 42, 8, 9, 8, 3, 8, 3, "StoreTestOther")]
    [CpuBudget(10, 42, 10, 9, 10, 3, 10, 3, "StoreTestNonzero")]
    [CpuBudget(10, 42, 8, 9, 8, 3, 8, 3, "StoreTestEntry")]
    [CpuBudget(8, 30, 6, 7, 6, 3, 6, 3, "StoreTestAddress")]
    [CpuBudget(12, 46, 10, 10, 10, 4, 10, 4, "StoreTestFlags")]
    public void StoredSourceFlags(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        var (move, test) = shape switch
        {
            "StoreAddress" => ("234A0004", "B4FC0000"),
            "StoreAddressLong" => ("234A0004", "B5FC00000000"),
            "StoreAddressData" => ("260A", "B4FC0000"),
            "StoreOtherPost" => ("22CA", "B4FC0000"),
            "StoreFromInput" => ("2440234A0004", "B4FC0000"),
            "StoreDataLong" => ("23400004", "4A80"),
            "StoreDataWord" => ("33400004", "4A40"),
            "StoreDataByte" => ("13400004", "4A00"),
            "StoreTestWidth" => ("23400004", "4A40"),
            "StoreTestShort" => ("334A0004", "B4FC0000"),
            "StoreTestPre" => ("2309", "B2FC0000"),
            "StoreTestPost" => ("22C9", "B2FC0000"),
            "StoreTestOther" => ("234A0004", "B6FC0000"),
            "StoreTestNonzero" => ("234A0004", "B4FC0001"),
            "StoreTestEntry" => ("234A0004", "B4FC0000"),
            "StoreTestAddress" => ("264A", "B4FC0000"),
            "StoreTestFlags" => ("234A00047200", "B4FC0000"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        EmitSequence(a, move);
        if (shape == "StoreTestEntry") a.Mark("public:test");
        EmitSequence(a, test);
        bool needsTest = shape.StartsWith("StoreTest", StringComparison.Ordinal);
        bool testAddress = needsTest && target != M68kCpuTarget.M68000 &&
            shape is not ("StoreTestNonzero" or "StoreTestWidth");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: needsTest && !testAddress);
        if (testAddress)
        {
            // The test must remain, even though its immediate can go away.
            int reg = (Convert.ToUInt16(test[..4], 16) >> 9) & 7;
            Assert.EndsWith($"{0x4A88 | reg:X4}4E75", Convert.ToHexString(code));
        }
    }

    [Theory]
    [CpuBudget(18, 48, 18, 12, 18, 7, 18, 7, "SharedMaskPair")]
    [CpuBudget(18, 48, 18, 12, 18, 7, 18, 7, "SharedMaskLong")]
    [CpuBudget(26, 64, 26, 16, 26, 10, 26, 10, "SharedMaskTriple")]
    [CpuBudget(32, 92, 32, 19, 32, 14, 32, 14, "SharedMaskFour")]
    [CpuBudget(24, 72, 24, 15, 24, 11, 24, 11, "SharedMaskGrowth")]
    [CpuBudget(18, 56, 18, 12, 18, 8, 18, 8, "SharedMaskSign")]
    [CpuBudget(18, 56, 18, 12, 18, 8, 18, 8, "SharedMaskLive")]
    [CpuBudget(20, 64, 20, 13, 20, 9, 20, 9, "SharedMaskRead")]
    [CpuBudget(18, 56, 18, 12, 18, 8, 18, 8, "SharedMaskEntry")]
    [CpuBudget(16, 52, 16, 11, 16, 7, 16, 7, "SharedMaskHigh")]
    [CpuBudget(26, 64, 26, 16, 26, 9, 26, 9, "SharedMaskChain")]
    public void SharedWordMasks(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        // Removing the two later register uses releases D1's earlier high word.
        if (shape == "SharedMaskChain") EmitSequence(a, "7C003C00223C000007FFCC81");
        EmitSequence(a, "74003400"); // MOVEQ #0,D2 / MOVE.W D0,D2
        bool longMask = shape is "SharedMaskLong" or "SharedMaskTriple" or "SharedMaskFour";
        EmitSequence(a, longMask ? "223C00003333" : shape == "SharedMaskSign" ? "323CF333" : "323C3333");
        a.EmitWord(0xC481); // AND.L D1,D2
        if (shape == "SharedMaskEntry") a.Mark("public:middle");
        if (shape != "SharedMaskHigh") a.EmitWord(0x7600);
        EmitSequence(a, "3600C681"); // MOVE.W D0,D3 / AND.L D1,D3
        if (shape is "SharedMaskTriple" or "SharedMaskFour" or "SharedMaskGrowth")
            EmitSequence(a, "78003800C881"); // Third use costs two more bytes.
        if (shape == "SharedMaskFour") EmitSequence(a, "7A003A00CA81");
        if (shape == "SharedMaskRead") a.EmitWord(0xD881); // ADD.L D1,D4

        bool even = shape is "SharedMaskPair" or "SharedMaskTriple";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "SharedMaskLive",
            M68kConditionCodeSet.All, 31, sameSize: even && target != M68kCpuTarget.M68020,
            keepLiteral: shape is not ("SharedMaskLong" or "SharedMaskChain") && (!even || target == M68kCpuTarget.M68020));
    }

    [Theory]
    [CpuBudget(16, 52, 16, 13, 16, 6, 16, 6, "CopyBackStaged")]
    [CpuBudget(14, 48, 14, 12, 14, 5, 14, 5, "CopyBackDirect")]
    [CpuBudget(12, 44, 12, 11, 12, 5, 12, 5, "CopyBackByte")]
    [CpuBudget(16, 52, 16, 13, 16, 6, 16, 6, "CopyBackShort")]
    [CpuBudget(18, 58, 18, 14, 18, 6, 18, 6, "CopyBackLong")]
    [CpuBudget(22, 72, 22, 17, 22, 8, 22, 8, "CopyBackMask")]
    [CpuBudget(30, 92, 30, 21, 30, 10, 30, 10, "CopyBackMaskRead")]
    [CpuBudget(30, 92, 30, 21, 30, 10, 30, 10, "CopyBackMaskEdge")]
    [CpuBudget(20, 62, 20, 16, 20, 7, 20, 7, "CopyBackEntry")]
    [CpuBudget(22, 66, 22, 18, 22, 8, 22, 8, "CopyBackFlags")]
    [CpuBudget(20, 62, 20, 16, 20, 7, 20, 7, "CopyBackLive")]
    [CpuBudget(20, 66, 20, 16, 20, 7, 20, 7, "CopyBackWider")]
    [CpuBudget(22, 68, 22, 18, 22, 8, 22, 8, "CopyBackIndex")]
    [CpuBudget(16, 52, 16, 13, 16, 6, 16, 6, "CopyBackUnsignedByte")]
    [CpuBudget(12, 44, 12, 11, 12, 5, 12, 5, "CopyBackZero")]
    public void GuardedCopyBack(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string other = "method:copy:BB2", join = "method:copy:BB3";
        var a = new M68kAssembler();
        if (shape.StartsWith("CopyBackMask", StringComparison.Ordinal))
        {
            EmitSequence(a, "02800000FFFF720023410004"); // Zero extend and clear the scratch slot.
            if (shape == "CopyBackMaskRead") a.EmitWord(0x2600); // Keep the entire value in D3.
        }
        if (shape == "CopyBackIndex") a.EmitWord(0x7200);
        EmitSequence(a, shape switch
        {
            "CopyBackByte" => "12000C010080",
            "CopyBackUnsignedByte" => "12000C010081",
            "CopyBackZero" => "3200",
            "CopyBackLong" => "22000C8100000100",
            _ => "32000C410100" // MOVE.W D0,D1 / CMPI.W #256,D1
        });
        a.EmitBranch(shape == "CopyBackZero" ? M68kCondition.Equal : M68kCondition.CarryClear, other);
        if (shape == "CopyBackEntry") a.Mark("public:copy");
        a.EmitWord((ushort)(shape == "CopyBackShort" ? 0x3001 : 0x2001));
        if (shape == "CopyBackFlags") a.EmitWord(0x57C2); // SEQ D2 reads the copy's Z.
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(other);
        if (shape == "CopyBackMaskEdge") a.EmitWord(0x2600);
        a.EmitWord(0x703F);
        a.Mark(join);
        EmitSequence(a, shape switch
        {
            "CopyBackWider" => "23400004", // MOVE.L D0,4(A1)
            "CopyBackIndex" => "13800800", // MOVE.B D0,(A1,D0.L)
            _ => "13400004"
        });
        bool reject = shape is "CopyBackEntry" or "CopyBackFlags" or "CopyBackLive" or
            "CopyBackWider" or "CopyBackIndex";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape == "CopyBackDirect", M68kConditionCodeSet.All, 31, keepLiteral: reject,
            deadData: shape is "CopyBackLive" or "CopyBackShort" or "CopyBackLong" ? 0 : 1,
            extra: [256, 257, 65535, 65536, 65537]);
        if (shape is "CopyBackMaskRead" or "CopyBackMaskEdge")
            Assert.Contains("02800000FFFF", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedLoad")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedStore")]
    [CpuBudget(14, 58, 14, 12, 14, 4, 14, 4, "UpdatedInPlace")]
    [CpuBudget(20, 70, 20, 15, 20, 5, 20, 5, "UpdatedMasked")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedWrap")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedMin")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedMax")]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "UpdatedLong")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedLive")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedSame")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedPartial")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedUnder")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedOver")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedWord")]
    [CpuBudget(16, 58, 16, 13, 16, 5, 16, 5, "UpdatedEntry")]
    [CpuBudget(18, 62, 18, 14, 18, 5, 18, 5, "UpdatedIndexMask")]
    public void UpdatedIndexDisplacement(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        if (shape == "UpdatedIndexMask")
        {
            // MOVEA.L A1,A2 / MOVE.L #$3330,D2 / AND.L D0,D2 /
            // ANDI.W #$77,(A2,D2.L). The base number also happens to be two.
            EmitSequence(a, "2449243C00003330C480027200772800");
            CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
                M68kConditionCodeSet.All, 31, keepLiteral: true);
            return;
        }

        EmitSequence(a, shape == "UpdatedWrap" ? "0080FFFFFFFC" : "0280000000FC");
        a.EmitWord(0x2200); // MOVE.L D0,D1
        a.EmitWord(shape switch
        {
            "UpdatedOver" or "UpdatedMax" => (ushort)0x5380, // SUBQ.L #1,D0
            "UpdatedWrap" => (ushort)0x5880,
            _ => (ushort)0x5280
        });
        if (shape == "UpdatedEntry") a.Mark("public:index");
        EmitSequence(a, shape switch
        {
            "UpdatedStore" => "1383180C",
            "UpdatedSame" => "1381180C", // store the old index
            "UpdatedInPlace" => "2231180C", // MOVE.L 12(A1,D1.L),D1
            "UpdatedMasked" => "3231180C0281000000FF",
            "UpdatedPartial" => "3231180C", // D1 high word survives
            "UpdatedWrap" => "16311800",
            "UpdatedMax" => "1631187E",
            "UpdatedMin" => "16311881",
            "UpdatedUnder" => "16311880",
            "UpdatedOver" => "1631187F",
            "UpdatedWord" => "1631100C",
            "UpdatedLong" when target != M68kCpuTarget.M68000 => "26311C0C",
            "UpdatedLoad" when target != M68kCpuTarget.M68000 => "36311A0C",
            _ => "3631180C"
        });
        bool reject = shape is "UpdatedLive" or "UpdatedSame" or "UpdatedPartial" or "UpdatedUnder" or
            "UpdatedOver" or "UpdatedWord" or "UpdatedEntry";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape is not ("UpdatedLive" or "UpdatedPartial" or "UpdatedMasked" or "UpdatedInPlace"),
            M68kConditionCodeSet.All, 31, keepLiteral: reject);
        if (!reject) Assert.DoesNotContain("2200", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 48, 14, 12, 14, 5, 14, 5, "NarrowGuardStore")]
    [CpuBudget(16, 54, 16, 14, 16, 6, 16, 6, "NarrowGuardIndex")]
    [CpuBudget(20, 62, 20, 16, 20, 8, 20, 8, "NarrowGuardFlags")]
    [CpuBudget(16, 56, 16, 13, 16, 6, 16, 6, "NarrowGuardWide")]
    [CpuBudget(18, 56, 18, 14, 18, 7, 18, 7, "NarrowGuardLive")]
    [CpuBudget(14, 48, 14, 12, 14, 5, 14, 5, "NarrowGuardWord")]
    public void RangeCopyIntoNarrowStore(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string skip = "method:narrow:BB2";
        EmitSequence(a, shape == "NarrowGuardWord" ? "720032000C404001" : "720012000C400100");
        a.EmitBranch(M68kCondition.CarryClear, skip);
        a.EmitWord(0x2601); // MOVE.L D1,D3
        if (shape == "NarrowGuardFlags") a.EmitWord(0x57C2);
        EmitSequence(a, shape switch
        {
            "NarrowGuardWord" => "33430004",
            "NarrowGuardIndex" => "13833800",
            "NarrowGuardWide" => "23430004",
            _ => "13430004"
        });
        a.Mark(skip);
        bool reject = shape is "NarrowGuardLive" or "NarrowGuardFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, keepLiteral: reject, deadData: shape == "NarrowGuardLive" ? 0 : 8,
            extra: [256, 257, 65535, 65536, 65537]);
        if (shape is "NarrowGuardWide" or "NarrowGuardIndex")
            Assert.StartsWith("72001200", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 48, 14, 12, 14, 5, 14, 5, "CheckedZeroCopy")]
    [CpuBudget(16, 56, 16, 15, 16, 6, 16, 6, "CheckedLoad")]
    [CpuBudget(16, 56, 16, 15, 16, 6, 16, 6, "CheckedWord")]
    [CpuBudget(12, 48, 12, 13, 12, 5, 12, 5, "CheckedByte")]
    [CpuBudget(18, 66, 18, 16, 18, 6, 18, 6, "CheckedLong")]
    [CpuBudget(24, 78, 24, 19, 24, 7, 24, 7, "CheckedIndex")]
    [CpuBudget(30, 84, 30, 21, 30, 8, 30, 8, "CheckedTemp")]
    [CpuBudget(22, 66, 22, 18, 22, 7, 22, 7, "CheckedOther")]
    [CpuBudget(22, 70, 22, 20, 22, 8, 22, 8, "CheckedFlags")]
    [CpuBudget(20, 70, 20, 18, 20, 7, 20, 7, "CheckedHigh")]
    [CpuBudget(20, 66, 20, 18, 20, 7, 20, 7, "CheckedLive")]
    [CpuBudget(20, 66, 20, 18, 20, 7, 20, 7, "CheckedEntry")]
    [CpuBudget(18, 60, 18, 15, 18, 6, 18, 6, "CheckedOffset")]
    public void GuardedLoadDestination(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string other = "method:load:BB2", join = "method:load:BB3";
        var a = new M68kAssembler();
        if (shape is "CheckedIndex" or "CheckedTemp") EmitSequence(a, "0280000000FC");
        if (shape == "CheckedTemp") a.EmitWord(0x2200);
        EmitSequence(a, shape switch
        {
            "CheckedZeroCopy" => "02800000FFFF72003200",
            "CheckedByte" => "1210",
            "CheckedLong" => "2210",
            "CheckedOffset" => "32290004",
            "CheckedIndex" => "32310804", // original destination is the load index
            "CheckedTemp" => "32311804", // the temporary is also an input
            _ => "3210"
        });
        EmitSequence(a, shape switch
        {
            "CheckedByte" => "0C010080",
            "CheckedLong" => "0C8100000100",
            _ => "0C410100"
        });
        a.EmitBranch(M68kCondition.CarryClear, other);
        if (shape == "CheckedEntry") a.Mark("public:load");
        a.EmitWord((ushort)(shape == "CheckedWord" ? 0x3001 : 0x2001));
        if (shape == "CheckedFlags") a.EmitWord(0x57C2);
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(other);
        if (shape == "CheckedOther") a.EmitWord(0x2600);
        a.EmitWord(0x703F);
        a.Mark(join);
        EmitSequence(a, shape == "CheckedHigh" ? "23400004" : "13400004");
        bool reject = shape is "CheckedTemp" or "CheckedOther" or "CheckedFlags" or "CheckedHigh" or
            "CheckedLive" or "CheckedEntry";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "CheckedLive", M68kConditionCodeSet.All, 31, keepLiteral: reject, deadData: 1,
            extra: [256, 257, 65535, 65536, 65537]);
        if (!reject) Assert.DoesNotContain("2001", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 8, 4, 2, 4, 2, "DoubleByte")]
    [CpuBudget(4, 20, 4, 8, 4, 2, 4, 2, "DoubleWord")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "DoubleLong")]
    [CpuBudget(4, 24, 4, 8, 4, 2, 4, 2, "DoubleSigned")]
    [CpuBudget(4, 20, 4, 8, 4, 2, 4, 2, "DoubleCarry")]
    [CpuBudget(4, 26, 4, 8, 4, 2, 4, 2, "DoubleOverflow")]
    [CpuBudget(4, 28, 4, 8, 4, 2, 4, 2, "DoubleCount")]
    public void OneBitShiftCost(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(shape switch
        {
            "DoubleByte" => (ushort)0xE308,
            "DoubleWord" => (ushort)0xE348,
            "DoubleSigned" => (ushort)0xE380,
            "DoubleCarry" => (ushort)0xE340,
            "DoubleCount" => (ushort)0xE588,
            _ => (ushort)0xE388
        });
        bool overflow = shape is "DoubleSigned" or "DoubleCarry" or "DoubleOverflow" or "DoubleCount";
        bool change = target == M68kCpuTarget.M68000 && shape is not ("DoubleOverflow" or "DoubleCount");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            overflow ? M68kConditionCodeSet.All : M68kConditionCodeSet.All & ~M68kConditionCodeSet.Overflow,
            overflow ? 31 : 29, sameSize: change, keepLiteral: !change,
            extra: [0x40, 0x4000, 0x40000000, 0xC0000000]);
    }

    [Theory]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "AddressWord")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "AddressLong")]
    [CpuBudget(10, 38, 8, 8, 8, 4, 8, 4, "AddressBusy")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "AddressScratchD1")]
    [CpuBudget(10, 38, 10, 8, 10, 4, 10, 4, "AddressNumber")]
    public void FullAddressZeroTest(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2440); // MOVEA.L D0,A2
        a.EmitWord(0x528A); // ADDQ.L #1,A2 makes its value distinct from D0.
        EmitSequence(a, shape switch
        {
            "AddressNumber" => "B4FCFFFF",
            "AddressLong" => "B5FC00000000",
            _ => "B4FC0000"
        });
        int dead = shape switch { "AddressBusy" => 0, "AddressScratchD1" => 2, _ => 1 };
        bool reject = shape == "AddressNumber" || target == M68kCpuTarget.M68000 && dead == 0;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: reject, deadData: dead, extra: [65535, 0x7FFFFFFF, 0xFFFEFFFF, uint.MaxValue]);
        if (reject) return;
        string expected = target != M68kCpuTarget.M68000 ? "4A8A" : dead == 1 ? "200A" : "220A";
        Assert.EndsWith(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(32, 240, 32, 63, 32, 29, 32, 29, "PadSelectBoth")]
    [CpuBudget(32, 240, 32, 69, 32, 29, 32, 29, "PadSelectExport")]
    [CpuBudget(32, 240, 32, 69, 32, 29, 32, 29, "PadSelectReturn")]
    [CpuBudget(36, 264, 32, 72, 36, 32, 36, 32, "PadSelectExit")]
    public void MovePaddingOnlyWithPrivateSelectorTargets(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string body = "method:pad:BB1", head = "method:pad:BB2", test = "method:pad:BB3", join = "method:pad:BB4";
        var a = new M68kAssembler();
        EmitSequence(a, "72037600");
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        EmitSequence(a, "343038000C420100"); // MOVE.W (A0,D3.L),D2 / CMPI.W #256,D2
        a.EmitBranch(M68kCondition.CarrySet, shape == "PadSelectExit" ? head : join);
        a.EmitWord(0x743F);
        a.Mark(join);
        if (shape == "PadSelectExport") a.Mark("public:alternate");
        if (shape == "PadSelectReturn") a.MarkReturnAddress("generated:unwind_site:1");
        // Both branches across the header can shorten without moving the padding.
        if (shape == "PadSelectExit") a.EmitWord(0x2800);
        a.EmitWord(0x5280);
        a.Mark(head);
        a.RequestLongAlignment(head);
        a.EmitWord(0x5483);
        a.Mark(test);
        a.EmitDbra(1, body);
        bool moved = target == M68kCpuTarget.M68020 && shape == "PadSelectBoth";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, sameSize: moved, keepLiteral: !moved &&
                !(target == M68kCpuTarget.M68020 && shape == "PadSelectExit"));
        if (target == M68kCpuTarget.M68020 && shape == "PadSelectExit")
            Assert.Equal("720376006014343038000C4201006508743F280052804E71548351C9FFEA4E75", Convert.ToHexString(code));
        Assert.Equal(0, a.Labels[head] & 3);
        Assert.Equal(0x4E, code[moved ? a.Labels[body] - 2 : a.Labels[head] - 2]);
        Assert.Equal(0x71, code[moved ? a.Labels[body] - 1 : a.Labels[head] - 1]);
    }

    [Theory]
    [CpuBudget(24, 126, 24, 34, 24, 13, 24, 13, "PreLoopGuard")]
    [CpuBudget(24, 126, 24, 34, 24, 13, 24, 13, "PreLoopLiteral")]
    [CpuBudget(26, 162, 26, 43, 26, 17, 26, 17, "PreLoopTaken")]
    [CpuBudget(26, 134, 28, 36, 26, 14, 26, 14, "PreLoopCopy")]
    [CpuBudget(30, 86, 32, 19, 30, 8, 30, 8, "PreLoopBoth")]
    [CpuBudget(28, 138, 28, 36, 28, 15, 28, 15, "PreLoopLive")]
    [CpuBudget(24, 126, 28, 36, 24, 13, 24, 13, "PreLoopFast")]
    [CpuBudget(24, 126, 24, 34, 24, 13, 24, 13, "PreLoopExport")]
    [CpuBudget(24, 126, 24, 34, 24, 13, 24, 13, "PreLoopReturn")]
    [CpuBudget(24, 126, 28, 36, 24, 13, 24, 13, "PreLoopEffects")]
    [CpuBudget(88, 382, 92, 84, 88, 29, 88, 29, "PreLoopTooFar")]
    public void ShortenLoadsAndBranchesTogetherBeforeAlignedLoops(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string head = "method:pair:BB1", exit = "method:pair:BB2";
        string variant = shape["PreLoop".Length..];
        var a = new M68kAssembler();
        EmitSequence(a, "20807401"); // Write input to $3040 and seed D2.
        if (variant == "Literal")
            EmitSequence(a, "327C30402811"); // MOVEA.W #$3040,A1 / MOVE.L (A1),D4
        else if (variant == "Both")
            EmitSequence(a, "327C30402611327C30442811");
        else if (variant is "Copy" or "Live")
            EmitSequence(a, "2239000030403801"); // MOVE.L $3040.L,D1 / MOVE.W D1,D4
        else
            EmitSequence(a, "283900003040");
        EmitSequence(a, "02440003"); // ANDI.W #3,D4
        if (variant == "Taken") a.EmitWord(0x7600);
        else a.EmitWord(0x5344); // SUBQ.W #1,D4
        if (variant == "Export") a.Mark("public:guard");
        if (variant == "Return") a.MarkReturnAddress("generated:unwind_site:1");
        if (variant == "Effects")
            a.SetInstructionEffects(a.Offset, new(0, 0, 0, 0, M68kConditionCodeSet.Carry,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitBranch(variant == "Taken" ? M68kCondition.True : M68kCondition.CarrySet,
            exit, preferFastFallthrough: variant == "Fast");
        if (variant is "Copy" or "Live" or "Both") a.EmitWord(0x5282);
        a.Mark(head);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(head);
        a.EmitWord(0x5282);
        if (variant == "Taken")
        {
            a.EmitWord(0xD682); // ADD.L D2,D3
            a.Mark(exit);
        }
        a.EmitDbra(4, head);
        if (variant == "TooFar")
        {
            for (int j = 0; j < 16; j++)
            {
                a.EmitWord(0x2142);
                a.EmitWord((ushort)(4 + 8 * j));
            }
        }
        if (variant != "Taken") a.Mark(exit);
        bool literal = target == M68kCpuTarget.M68020 && variant is "Effects" or "Fast" or "TooFar";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, variant == "Copy",
            M68kConditionCodeSet.All, 31, deadBase: variant is "Literal" or "Both",
            keepLiteral: literal, deadData: 16);
        if (variant == "Live") Assert.Contains("3801", Convert.ToHexString(code));
    }
}
