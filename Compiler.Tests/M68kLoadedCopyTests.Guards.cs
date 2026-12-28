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
}
