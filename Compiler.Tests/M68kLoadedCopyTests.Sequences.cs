/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    private static void EmitSequence(M68kAssembler a, string hex)
    {
        var bytes = Convert.FromHexString(hex);
        for (int i = 0; i < bytes.Length; i += 2)
            a.EmitWord(BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i)));
    }

    // The expected encoding is also a hard check against extra scratch
    // registers, saves, spills and loss of effective-address updates.
    private void CheckSequence(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch = false,
        M68kConditionCodeSet live = M68kConditionCodeSet.All, int flags = 31)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, live, flags,
            sameSize: input != expected && input.Length == expected.Length, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
        Assert.All(a.GetInstructionStream(), op => Assert.True(op.IsDecoded));
    }

    [Theory]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "CursorAddByte", "D0105288", "D018")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "CursorAndWord", "C0505488", "C058")]
    [CpuBudget(4, 26, 4, 8, 4, 2, 4, 2, "CursorSubWord", "55889050", "9060")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "CursorCompare", "B0105288", "B018")]
    [CpuBudget(4, 26, 4, 8, 4, 2, 4, 2, "CursorTest", "53884A10", "4A20")]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "CursorOrByte", "8010D6825288", "8018D682")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "CursorBit", "081000055288", "08180005")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "CursorCmpi", "0C5000805488", "0C580080")]
    [CpuBudget(4, 72, 4, 27, 4, 2, 4, 2, "CursorMul", "C1D05488", "C1D8")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "CursorUpdate", "D1505488", "D158")]
    [CpuBudget(4, 30, 4, 8, 4, 2, 4, 2, "CursorXor", "5388B110", "B120")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "CursorQuick", "52905888", "5298")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "CursorLiteral", "30BC07FF5488", "30FC07FF")]
    [CpuBudget(6, 44, 4, 8, 6, 3, 6, 3, "CursorReverseLong", "5988D190", "D1A0")]
    [CpuBudget(6, 36, 4, 6, 4, 2, 4, 2, "CursorReverseStore", "59882080", "2100")]
    [CpuBudget(4, 36, 4, 7, 4, 2, 4, 2, "CursorNegate", "44905888", "4498")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "CursorNot", "46105288", "4618")]
    [CpuBudget(4, 30, 4, 8, 4, 2, 4, 2, "CursorReverseNegate", "55884450", "4460")]
    [CpuBudget(6, 44, 4, 8, 6, 3, 6, 3, "CursorReverseNot", "59884690", "46A0")]
    [CpuBudget(4, 28, 4, 6, 6, 3, 4, 2, "CursorClear", "42505488", "4258")]
    [CpuBudget(4, 30, 4, 6, 6, 3, 4, 2, "CursorReverseClear", "53884210", "4220")]
    [CpuBudget(4, 28, 4, 6, 6, 3, 4, 2, "CursorClearByte", "42105288", "4218")]
    [CpuBudget(4, 36, 4, 7, 6, 3, 4, 2, "CursorClearLong", "42905888", "4298")]
    [CpuBudget(4, 30, 4, 6, 6, 3, 4, 2, "CursorReverseClearWord", "55884250", "4260")]
    [CpuBudget(6, 44, 4, 7, 6, 3, 6, 3, "CursorReverseClearLong", "59884290", "42A0")]
    public void IndirectUpdates(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        if (shape.Contains("Clear", StringComparison.Ordinal) && target == M68kCpuTarget.M68040 ||
            shape is "CursorReverseLong" or "CursorReverseNot" or "CursorReverseClearLong" && target != M68kCpuTarget.M68020 ||
            shape == "CursorReverseStore" && target == M68kCpuTarget.M68000) expected = input;
        CheckSequence(target, model, bytes, cycles, shape, input, expected);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 6, 4, 2, 4, 2, "FlagsStoreByte", "10C04A00", "10C0")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "FlagsStoreWord", "314000104A40", "31400010")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "FlagsSource", "220024494A80", "22002449")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FlagsEor", "B3424A42", "B342")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "FlagsOrByte", "80184A00", "8018")]
    [CpuBudget(4, 56, 4, 27, 4, 2, 4, 2, "FlagsProduct", "C0C14A80", "C0C1")]
    [CpuBudget(4, 20, 4, 6, 4, 2, 4, 2, "FlagsSwap", "48404A80", "4840")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FlagsExt", "48804A00", "4880")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "FlagsShift", "EA884A8056C4D880", "EA8856C4D880")]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "FlagsAdd", "D0584A4057C4D880", "D05857C4D880")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "FlagsShiftSign", "E8884A805DC4D880", "E8885BC4D880")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "BelowOne", "0C800000000155C4D880", "4A8057C4D880")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "AtLeastOne", "0C4000015CC4D880", "4A405EC4D880")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "AboveMinusOne", "0C0000FF5EC4D880", "4A005AC4D880")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "BelowSign", "0C808000000055C4D880", "4A805AC4D880")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "AboveMaxSigned", "0C407FFF52C4D880", "4A405BC4D880")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "FlagsWordGuard", "48804A80", "48804A80")]
    [CpuBudget(6, 38, 6, 8, 6, 3, 6, 3, "FlagsCarryGuard", "EA884A80", "EA884A80")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "FlagsWidthGuard", "10804A80", "10804A80")]
    [CpuBudget(10, 36, 10, 9, 10, 3, 10, 3, "FlagsBoundaryGuard", "0C800000000155C4", "0C800000000155C4")]
    public void ResultFlagsAndBoundaries(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected);

    [Theory]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "HighUnsigned", "2200424148413081", "220048413081")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "HighSigned", "2200484148C13081", "220048413081")]
    [CpuBudget(10, 40, 10, 10, 10, 5, 10, 5, "HighShift", "2200E081E0813081D880", "220048413081D880")]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "HighLogic", "2200E089E089D441D880", "22004841D441D880")]
    [CpuBudget(6, 24, 6, 7, 6, 3, 6, 3, "HighMask", "484002800000FFFF", "42404840")]
    [CpuBudget(6, 24, 4, 6, 4, 2, 4, 2, "ExtendByte", "488048C0", "49C0")]
    [CpuBudget(4, 20, 4, 6, 4, 2, 4, 2, "ExtendAfterMask", "02800000FFFF48C0", "48C0")]
    [CpuBudget(6, 24, 4, 6, 4, 2, 4, 2, "ExtendAfterByteMask", "0280000000FF488048C0", "49C0")]
    [CpuBudget(4, 56, 4, 27, 4, 2, 4, 2, "MultiplyMasked", "02800000FFFFC0C1", "C0C1")]
    [CpuBudget(4, 58, 4, 27, 4, 2, 4, 2, "MultiplySigned", "48C0C1C1", "C1C1")]
    [CpuBudget(6, 62, 6, 28, 6, 3, 6, 3, "ExtendGap", "48C02449C1C1", "2449C1C1")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "HighAndByte", "220048C1D481", "220048C1D481")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "HighLiveGuard", "424048403080", "424048403080")]
    [CpuBudget(10, 76, 10, 13, 10, 5, 10, 5, "HighExtendGuard", "2200E081E0813081", "2200E081E0813081")]
    public void HighWordExtraction(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        if (target == M68kCpuTarget.M68000 && expected == "49C0") expected = "488048C0";
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch:
            shape is "HighUnsigned" or "HighSigned" or "HighShift" or "HighLogic" or "HighAndByte" or "HighExtendGuard");
    }

    [Theory]
    [CpuBudget(6, 74, 6, 28, 6, 3, 6, 3, "WordSumSquare", "48C0D3C0C1C0", "D2C0C1C0", false)]
    [CpuBudget(6, 94, 6, 28, 6, 3, 6, 3, "WordDiffSquare", "48C093C0C0C0", "92C0C0C0", false)]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "WordSumLive", "48C0D3C0D480", "48C0D3C0D480", false)]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "LoadWordExtend", "2218340148C2", "241848C2", true)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "LoadWordLive", "221834012602", "221834012602", true)]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "LoadPartialReuse", "22102401320048C1", "2410320048C1", false)]
    [CpuBudget(8, 32, 6, 9, 6, 3, 6, 3, "LoadByteReuse", "32101401488248C2", "3410488248C2", true)]
    [CpuBudget(10, 44, 10, 10, 10, 5, 10, 5, "LoadPartialLive", "221024013200D481", "221024013200D481", false)]
    public void WordOperandsAndNarrowLoads(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
    {
        if (target != M68kCpuTarget.M68000 && shape == "LoadByteReuse") expected = "341049C2";
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);
    }

    [Theory]
    [CpuBudget(12, 100, 12, 31, 12, 9, 12, 9, "ReturnSum", "72007402", "D298", "70007402D09851CAFFFC")]
    [CpuBudget(14, 118, 14, 34, 14, 12, 14, 12, "ReturnSwap", "72007402", "2018B181", "700074022218B38051CAFFFA")]
    [CpuBudget(12, 82, 12, 25, 12, 9, 12, 9, "ReturnCounter", "72047002", "D280", "70047202D08151C9FFFC")]
    [CpuBudget(12, 88, 12, 34, 12, 9, 12, 9, "ReturnShift", "72047002", "E1A9", "70047202E3A851C9FFFC")]
    [CpuBudget(16, 104, 16, 35, 16, 10, 16, 10, "ReturnIndex", "720070027402", "D2700000", "700072027402D070100051CAFFFA")]
    [CpuBudget(18, 128, 18, 38, 18, 13, 18, 13, "ReturnStoreIndex", "720070027402", "528131810000", "70007202740252803180100051CAFFF8")]
    [CpuBudget(16, 118, 16, 37, 16, 15, 16, 15, "ReturnPacked", "72007402", "1018D000D381", "700074021218D201D18051CAFFF8")]
    [CpuBudget(14, 114, 14, 36, 14, 14, 14, 14, "ReturnBorrow", "72007402", "1018D0009381", "74021218D201918051CAFFF8")]
    public void LoopReturnAssignment(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string setup, string body, string expected)
    {
        var a = new M68kAssembler();
        const string loop = "method:return:BB1";
        EmitSequence(a, setup);
        a.Mark(loop);
        EmitSequence(a, body);
        a.EmitDbra(shape is "ReturnCounter" or "ReturnShift" ? 0 : 2, loop);
        a.EmitWord(0x2001);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.None, 0);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "WordLiteral", "223C12348001D4419841", "323C8001D4419841", true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordQuick", "223C5678FFFFD4419841", "72FFD4419841", true)]
    [CpuBudget(10, 74, 10, 30, 10, 4, 10, 4, "WordAddImmediate", "068012345678C1C1D480", "06405678C1C1D480", false)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "WordSubQuick", "048112340008D441", "5141D441", true)]
    [CpuBudget(8, 66, 8, 29, 8, 3, 8, 3, "WordOrImmediate", "008012345678C1C1", "00405678C1C1", false)]
    [CpuBudget(8, 66, 8, 29, 8, 3, 8, 3, "WordEorImmediate", "0A8012345678C1C1", "0A405678C1C1", false)]
    [CpuBudget(8, 66, 8, 29, 8, 3, 8, 3, "WordAndImmediate", "028012345678C1C1", "02405678C1C1", false)]
    [CpuBudget(4, 58, 4, 27, 4, 2, 4, 2, "WordAndIdentity", "02801234FFFFC1C1", "C1C1", false)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "WordInit", "72003200D441", "3200D441", true)]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "WordInitPreserved", "72FF32003081", "72FF32003081", false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "WordLiteralFlags", "203C12348001", "203C12348001", false)]
    [CpuBudget(10, 74, 10, 30, 10, 3, 10, 3, "WordAddExtend", "068012345678C1C1", "068012345678C1C1", false)]
    public void NarrowLongLiterals(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [InlineData("live")]
    [InlineData("entry")]
    [InlineData("flags")]
    [InlineData("incoming")]
    [InlineData("effects")]
    public void ReturnAssignmentGuards(string reason)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            if (reason != "incoming") a.EmitWord(0x7200);
            a.EmitWord(0x7402);
            const string loop = "method:return:BB1";
            a.Mark(loop);
            if (reason == "entry") a.Mark("external_entry");
            if (reason == "effects")
                a.SetInstructionEffects(a.Offset, new(2, 2, 1, 1, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.Indirect, M68kMemorySet.None, 0, true, false));
            a.EmitWord(0xD298); // ADD.L (A0)+,D1
            a.EmitDbra(2, loop);
            a.EmitWord(0x2001);
            a.SetInstructionEffects(a.Offset, new((ushort)(reason == "live" ? 255 : 253), 0, 127, 128,
                reason == "flags" ? M68kConditionCodeSet.Carry : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(6, 36, 6, 8, 6, 3, 6, 3, "AddressLong", "22182241D880", "2258D880", true)]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "AddressWord", "32103241D880", "3250D880", true)]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "AddressReuse", "22182241320048C1", "2258320048C1", false)]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "AddressFlags", "22182241", "22182241", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "AddressWidth", "22103241D880", "22103241D880", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "AddressLive", "22102241D881", "22102241D881", false)]
    [CpuBudget(4, 26, 4, 7, 4, 2, 4, 2, "CountOnly", "02810000FFFFE2A8", "E2A8", true)]
    [CpuBudget(6, 154, 6, 8, 6, 3, 6, 3, "CountBoundary", "0280000000FFE0A92002", "E0A92002", false)]
    [CpuBudget(12, 50, 12, 11, 12, 4, 12, 4, "CountLive", "02810000FFFFE2A8D481", "02810000FFFFE2A8D481", false)]
    [CpuBudget(10, 78, 10, 31, 10, 5, 10, 5, "SignedWordAddress", "48C0D3C0B2C056C4C1C1", "D2C0B2C056C4C1C1", false)]
    [CpuBudget(8, 70, 8, 29, 8, 4, 8, 4, "SignedWordParity", "48C0D3C0B142C1C1", "D2C0B142C1C1", false)]
    public void DirectAddressesAndCounts(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "SignedCompare", "48C1B3C1", "B2C1", true)]
    [CpuBudget(4, 26, 4, 7, 4, 2, 4, 2, "SignedCompareLoad", "321848C1B3C1", "B2D8", true)]
    [CpuBudget(6, 30, 6, 7, 6, 2, 6, 2, "SignedCompareDisp", "3228001048C1B3C1", "B2E80010", true)]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "SignedCompareLive", "48C1B3C1", "48C1B3C1", false)]
    [CpuBudget(4, 26, 4, 7, 4, 2, 4, 2, "PostCompare", "B2D05488", "B2D8", false)]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "PostAddAddress", "D2D05488", "D2D8", false)]
    [CpuBudget(4, 32, 4, 8, 4, 2, 4, 2, "PreSubAddress", "598893D0", "93E0", false)]
    [CpuBudget(6, 36, 6, 8, 6, 3, 6, 3, "PostAddressAlias", "D0D05488", "D0D05488", false)]
    public void SignedCompareAndAddressUpdate(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(6, 24, 6, 7, 8, 2, 8, 2, "QuickHigh", "203C00010000", "70014840")]
    [CpuBudget(6, 24, 6, 7, 8, 2, 8, 2, "QuickHighNegative", "203CFFE0FFFF", "70E04840")]
    [CpuBudget(8, 32, 8, 7, 10, 3, 10, 3, "QuickByteMask", "203C000000FFD480", "70004600D480")]
    [CpuBudget(8, 32, 8, 7, 10, 3, 10, 3, "QuickWordMask", "203C0000FFFFD480", "70004640D480")]
    [CpuBudget(8, 32, 8, 7, 10, 3, 10, 3, "QuickNegativeMask", "203CFFFFFF00D480", "70FF4600D480")]
    [CpuBudget(8, 32, 8, 7, 10, 3, 10, 3, "QuickPartialMask", "203C0000FF83D480", "707C4640D480")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "QuickSignLive", "203C000000FF", "203C000000FF")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "QuickZeroLive", "203CFFFFFF00", "203CFFFFFF00")]
    [CpuBudget(8, 32, 8, 7, 10, 3, 10, 3, "QuickExtendChain", "243C00000087D181", "74784602D181")]
    [CpuBudget(10, 32, 10, 8, 12, 4, 12, 4, "QuickUsedLong", "203C000000A5B70028007000", "785A4604B7047000")]
    public void QuickLiteralConstruction(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        if (target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060)
            expected = shape == "QuickUsedLong" ? "283C000000A5B7047000" : input;
        CheckSequence(target, model, bytes, cycles, shape, input, expected);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ShuffleSubtract", "2200200292802001", "9082", true, false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ShuffleSingle", "220092822001", "9082", true, false)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ShuffleCarry", "2200200292802001", "220092822001", true, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ShuffleLive", "2200200292802001", "90822200", false, false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ShuffleXor", "22002002B1812001", "B580", true, true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ShuffleAdd", "22002002D2802001", "D082", true, false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ShuffleOr", "2200200282802001", "8082", true, true)]
    public void ArithmeticCopyBack(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch, bool carry)
    {
        const M68kConditionCodeSet nzx = M68kConditionCodeSet.Negative |
            M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            carry ? M68kConditionCodeSet.All : nzx, carry ? 31 : 28);
    }

    [Theory]
    [CpuBudget(14, 46, 14, 12, 14, 5, 14, 5, "ConstantExit", false)]
    [CpuBudget(16, 50, 16, 13, 16, 6, 16, 6, "SavedExit", true)]
    public void AlternateReturn(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, bool preserve)
    {
        var a = new M68kAssembler();
        const string found = "method:search:BB3";
        EmitSequence(a, "72001218"); // MOVEQ #0,D1 / MOVE.B (A0)+,D1
        a.EmitBranch(M68kCondition.Equal, found);
        a.EmitWord(0x70FF);
        a.SetInstructionEffects(a.Offset, new((ushort)(preserve ? 255 : 253), 0, 127, 128,
            M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack,
            M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(found);
        EmitSequence(a, "52812001");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.None, 0, keepLiteral: preserve);
        if (!preserve) Assert.Equal("70001018670470FF4E7552804E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "UseDouble", "2401D482D3C22400", "D281D3C12400", true)]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "UseHalf", "2401E28A20C22400", "E28920C12400", true)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "UseSourceLive", "2401D482D3C22400", "2401D482D3C22400", false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "UseResultLive", "2401D482D3C2", "2401D482D3C2", true)]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "UseSourceClobber", "24012200D6822400", "24012200D6822400", false)]
    public void FinalUseCopy(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [InlineData("cursor")]
    [InlineData("source")]
    [InlineData("result")]
    [InlineData("pair")]
    public void GuardedLoopCursor(string shape)
    {
        const string exit = "method:min:BB3", loop = "method:min:BB1", next = "method:min:BB2";
        var a = new M68kAssembler();
        // D4 holds the source pointer, D2 the length and D3 the minimum.
        EmitSequence(a, "2838200024382004263C00010000");
        EmitSequence(a, "327CFFFF2A025345"); // A1 = -1 for an empty input, D5 = length - 1
        a.EmitBranch(M68kCondition.CarrySet, exit);
        EmitSequence(a, "204470002242"); // Set up the cursor, sample and default position.
        a.Mark(loop);
        a.RequestLongAlignment(loop);
        EmitSequence(a, "3018B083");
        a.EmitBranch(M68kCondition.GreaterOrEqual, next);
        EmitSequence(a, "26002245");
        a.Mark(next);
        a.EmitDbra(5, loop);
        EmitSequence(a, "948953822242"); // Return length - remaining - 1.
        a.Mark(exit);
        a.EmitWord(0x2009); // MOVE.L A1,D0
        ushort data = shape == "source" ? (ushort)0x11 : (ushort)1;
        ushort addresses = shape switch { "cursor" => (ushort)1, "result" => (ushort)2, _ => (ushort)0 };
        a.SetInstructionEffects(a.Offset, new(data, 0, addresses, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        if (shape == "pair") Assert.InRange(code.Length, 1, 50);
        var bus = new TestBus(0x50000);
        code.CopyTo(bus.Memory, 0x10000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68020, bus);
        foreach (int count in new[] { 0, 1, 5 })
        {
            bus.WriteLong(0x2000, 0x20000);
            bus.WriteLong(0x2004, (uint)count);
            for (int n = 0; n < count; n++)
                bus.WriteWord(0x20000u + (uint)n * 2, n is 2 or 4 ? (ushort)4 : (ushort)0xFFFF);
            bus.WriteLong(0x40000, 0x1000);
            cpu.Reset(0x10000, 0x40000);
            cpu.State.A[0] = 0x1234;
            cpu.State.D[0] = 0xDEADBEEF;
            for (int n = 0; n < 128 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x40004u, cpu.State.A[7]);
            uint expected = count == 0 ? uint.MaxValue : count == 1 ? 0u : 2u;
            Assert.Equal(expected, cpu.State.D[0]);
            if (shape == "source") Assert.Equal(0x20000u, cpu.State.D[4]);
            if (shape == "result") Assert.Equal(expected, cpu.State.A[1]);
            if (shape == "cursor") Assert.Equal(count == 0 ? 0x1234u : 0x20000u + 2u * (uint)count, cpu.State.A[0]);
        }
    }

    [Theory]
    [CpuBudget(10, 40, 10, 11, 10, 5, 10, 5, "ReturnZero", "93C9", "7000")]
    [CpuBudget(10, 40, 10, 11, 10, 5, 10, 5, "ReturnMinusOne", "327CFFFF", "70FF")]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "ReturnBaseLive", "93C9", "")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "ReturnOldD0", "93C9", "")]
    public void GuardedAddressResult(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string setup, string expected)
    {
        var a = new M68kAssembler();
        const string exit = "method:guard:BB2";
        EmitSequence(a, setup);
        a.EmitWord(shape == "ReturnOldD0" ? (ushort)0x4A80 : (ushort)0x4A18);
        a.EmitBranch(M68kCondition.Equal, exit);
        a.EmitWord(0x2243); // MOVEA.L D3,A1
        a.Mark(exit);
        a.EmitWord(0x2009);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.None, 0, deadBase: shape != "ReturnBaseLive", keepLiteral: expected == "");
        if (expected != "") Assert.Equal(expected + "4A18670220034E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 52, 14, 13, 14, 7, 14, 7, "ShareLength", "2218700030012400534232827400", "241870003002534232827400", true)]
    [CpuBudget(16, 60, 16, 14, 16, 8, 16, 8, "ShareGap", "221870003001D6862400534232827400", "241870003002D686534232827400", true)]
    [CpuBudget(14, 52, 14, 13, 14, 7, 14, 7, "ShareCounterLive", "221870003001240053423282", "221870003001240053423282", true)]
    [CpuBudget(18, 64, 18, 15, 18, 9, 18, 9, "ShareSourceLive", "2218700030012400534232827400D881", "2218700030012400534232827400D881", false)]
    [CpuBudget(18, 64, 18, 15, 18, 9, 18, 9, "ShareEarlyUse", "221870003001D6822400534232827400", "221870003001D6822400534232827400", true)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "SignedMinMax", "48C1304291C1D880", "304290C1D880", true)]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "SignedMinMaxLive", "48C1304291C1D880", "48C1304291C1D880", false)]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "SignedMinMaxFlags", "48C1304291C1", "48C1304291C1", true)]
    [CpuBudget(14, 52, 14, 13, 14, 7, 14, 7, "MaskedLength", "201802800000FFFF2400534232827400", "241870003002534232827400", false)]
    [CpuBudget(16, 60, 16, 14, 16, 8, 16, 8, "MaskedGap", "201802800000FFFFD6842400534232827400", "241870003002D684534232827400", false)]
    [CpuBudget(16, 60, 16, 14, 16, 6, 16, 6, "MaskedHighLive", "201802800000FFFF240053423282", "201802800000FFFF240053423282", false)]
    [CpuBudget(20, 68, 20, 17, 20, 8, 20, 8, "MaskedNegative", "201802800000FFFF5BC32400534232827400", "201802800000FFFF5BC32400534232827400", false)]
    [CpuBudget(16, 64, 16, 16, 16, 8, 16, 8, "OverwrittenRaw", "22187000300122112400534232827400", "2418700030022211534232827400", false)]
    [CpuBudget(20, 76, 20, 18, 20, 10, 20, 10, "ReadBeforeOverwrite", "221870003001D68122112400534232827400", "221870003001D68122112400534232827400", false)]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "DeadLength", "201802800000FFFF24005342328274007000", "24185342328274007000", false)]
    [CpuBudget(18, 64, 18, 15, 18, 9, 18, 9, "ObservedLength", "201802800000FFFFD68024005342328274007000", "241870003002D6805342328274007000", false)]
    public void WordCounterAndAddressUses(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(6, 36, 6, 8, 6, 3, 6, 3, "SeparatedBase", "2218D6842241", "2258D684", true)]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SeparatedZero", "7200D6842241", "93C9D684", true)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "SeparatedRead", "221826092241", "221826092241", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "SeparatedFlags", "2218D5C42241", "2218D5C42241", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "SeparatedData", "2218D6842241", "2218D6842241", false)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "SeparatedUse", "2218D6812241", "2218D6812241", true)]
    public void SeparatedAddressRegisters(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "DirectBase", true)]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "LiveOnEmpty", false)]
    public void GuardedAddressRegisters(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, bool deadOnEmpty)
    {
        var a = new M68kAssembler();
        const string exit = "method:base:BB2";
        EmitSequence(a, "22184A80");
        a.EmitBranch(M68kCondition.Equal, exit);
        a.Mark("method:base:BB1");
        EmitSequence(a, "2241D3C42A09");
        a.Mark(exit);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, deadBase: deadOnEmpty, keepLiteral: !deadOnEmpty);
        if (deadOnEmpty) Assert.Equal("22584A806704D3C42A094E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ClearByte", "103C0000", "4200", false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ClearWord", "303C0000", "4240", false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "QuickByte", "123C0080D801", "06040080", true)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "QuickWord", "323CFFFFD841", "0644FFFF", true)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "ByteMinimum", "323C00FFD801", "72FFD801", true)]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "WordMinimumLive", "323C00FFD801", "323C00FFD801", false)]
    [CpuBudget(10, 32, 10, 9, 10, 4, 10, 4, "NegativeLiteralFlag", "323C00FF5BC2D801", "323C00FF5BC2D801", true)]
    [CpuBudget(10, 32, 10, 9, 10, 4, 10, 4, "ZeroLiteralFlag", "323C010057C2D801", "323C010057C2D801", true)]
    public void PartialLiterals(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(20, 152, 20, 46, 20, 18, 20, 18, "ReturnCalculation", true)]
    [CpuBudget(22, 156, 22, 47, 22, 19, 22, 19, "ReturnCalculationLive", false)]
    public void ReductionWithFinalArithmetic(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, bool scratch)
    {
        var a = new M68kAssembler();
        const string loop = "method:combined:BB1";
        EmitSequence(a, "720074037000");
        a.Mark(loop);
        EmitSequence(a, "1018D280");
        a.EmitDbra(2, loop);
        EmitSequence(a, "2001D080D084");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch,
            M68kConditionCodeSet.All, 31, keepLiteral: !scratch);
        if (scratch) Assert.Equal("7000740372001218D08151CAFFFAD080D0844E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "ShortPointer", "327C30402251", "22783040", false)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "ShortSignedPointer", "327C30403251", "32783040", false)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "ShortLong", "327C30402011", "20383040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "ShortWord", "327C30403011", "30383040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "ShortByte", "327C30401011", "10383040", true)]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "ShortLive", "327C30402011", "327C30402011", false)]
    public void AbsoluteMemoryWidths(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool deadBase)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: deadBase, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(18, 68, 18, 16, 18, 8, 18, 8, "PairedLength")]
    public void PairedAddressAndCounterPreserveAlignment(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "221870003001327C3040225124005342");
        const string aligned = "method:paired:BB1";
        a.Mark(aligned);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(aligned);
        EmitSequence(a, "30827400");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31);
        Assert.Equal("241870003002227830405342308274004E75", Convert.ToHexString(code));
        Assert.Equal(12, a.Link(0x10000, new Dictionary<string, uint>()).Labels[aligned]);
    }

    [Theory]
    [CpuBudget(4, 36, 4, 9, 4, 2, 4, 2, "RamOr", "221082832081", "8790", true, true)]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamAnd", "3210C2433081", "C750", true, true)]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "RamXor", "1210B7011081", "B710", true, true)]
    [CpuBudget(8, 52, 8, 10, 8, 4, 8, 4, "RamRun", "2082214300042144000841E8000C", "20C220C320C4", false, true)]
    [CpuBudget(6, 40, 6, 8, 6, 3, 6, 3, "RamPair", "2082214300045088", "20C220C3", false, true)]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "RamOrLive", "221082832081", "221082832081", false, true)]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "NoRam", "221082832081", "221082832081", true, false)]
    [CpuBudget(16, 68, 16, 14, 16, 5, 16, 5, "NoRamRun", "2082214300042144000841E8000C", "2082214300042144000841E8000C", false, false)]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CursorWordStores", "308031410002314200045C88", "30C030C130C2", false, true)]
    [CpuBudget(8, 40, 8, 13, 8, 4, 8, 4, "CursorReadWrite", "301031410002342800045C88", "301830C13418", false, true)]
    [CpuBudget(14, 56, 14, 14, 14, 5, 14, 5, "CursorNoRam", "301031410002342800045C88", "301031410002342800045C88", false, false)]
    public void NativeRamOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch, bool enabled)
    {
        var a = new M68kAssembler {
            GeneratedCodeSizeOptions = new() { FoldNativeRamUpdates = enabled },
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        a.Mark("start");
        EmitSequence(a, input);
        a.Mark("end");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch,
            M68kConditionCodeSet.All, 31, keepLiteral: expected == input);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }
    [Theory]
    [CpuBudget(14, 132, 14, 43, 14, 15, 14, 15, "ByteSeed", "70001018D680", true)]
    [CpuBudget(14, 132, 14, 43, 14, 15, 14, 15, "WordSeed", "70003018D680", true)]
    [CpuBudget(14, 132, 14, 43, 14, 15, 14, 15, "ConstantSeed", "78073018D684", true)]
    [CpuBudget(14, 144, 14, 46, 14, 18, 14, 18, "DirtySeed", "700010188083", false)]
    [CpuBudget(16, 168, 16, 50, 16, 18, 16, 18, "IndexedSeed", "700010300000D680", false)]
    [CpuBudget(12, 112, 12, 34, 12, 14, 12, 14, "ObservedSeedFlags", "7000D784", false)]
    [CpuBudget(14, 144, 14, 46, 14, 18, 14, 18, "ExternalSeed", "70001018D680", false)]
    public void CountedLoopSeed(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string body, bool skip)
    {
        var a = new M68kAssembler();
        const string loop = "method:seed:BB1";
        a.EmitWord(0x7403);
        a.Mark(loop);
        EmitSequence(a, body[..4]);
        if (shape == "ExternalSeed") a.Mark("external_entry");
        EmitSequence(a, body[4..]);
        a.EmitDbra(2, loop);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, sameSize: skip, keepLiteral: !skip);
        int displacement = (skip ? 0 : -2) - body.Length / 2;
        Assert.Equal($"7403{body}51CA{(ushort)displacement:X4}4E75", Convert.ToHexString(code));
    }

    [Theory]
    [InlineData("cursorStride", "D0505288")]
    [InlineData("cursorStack", "D057548F")]
    [InlineData("cursorStackByteStep", "D017528F")]
    [InlineData("cursorStackLongStep", "D097548F")]
    [InlineData("cursorObserved", "D05022085488")]
    [InlineData("cursorMemory", "D05024115488")]
    [InlineData("cursorTrap", "80D05488")]
    [InlineData("cursorEntry", "D0505488")]
    [InlineData("cursorEffects", "D0505488")]
    [InlineData("highIndex", "48C024300800")]
    [InlineData("highEntry", "E080E0803080D880")]
    [InlineData("flagsEntry", "48404A80")]
    public void IndirectAndUpperBitsGuards(string shape, string words)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            EmitSequence(a, words[..4]);
            if (shape.EndsWith("Entry", StringComparison.Ordinal)) a.Mark("external_entry");
            if (shape == "cursorEffects")
                a.SetInstructionEffects(0, new(1, 1, 1, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.Indirect, M68kMemorySet.None, 0, true, false));
            EmitSequence(a, words[4..]);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            var expected = shape == "cursorStack" ? Convert.FromHexString("D05F4E75") : before;
            Assert.Equal(expected, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(10, 216, 10, 70, 10, 18, 10, 18, "AddressInputAdd", "2240", "D3D8", "", "D098")]
    [CpuBudget(10, 168, 10, 54, 10, 18, 10, 18, "AddressInputCount", "2240", "5289", "", "5280")]
    [CpuBudget(14, 176, 14, 56, 14, 20, 14, 20, "AddressInputOld", "2240", "D3C0", "", "")]
    [CpuBudget(12, 172, 12, 55, 12, 19, 12, 19, "AddressCount", "93C9", "5289", "7000", "5280")]
    [CpuBudget(12, 172, 12, 55, 12, 19, 12, 19, "AddressDown", "93C9", "5389", "7000", "5380")]
    [CpuBudget(12, 220, 12, 71, 12, 19, 12, 19, "AddressTotal", "93C9", "D3D8", "7000", "D098")]
    [CpuBudget(12, 228, 12, 73, 12, 19, 12, 19, "AddressDiff", "2258", "93D8", "2018", "9098")]
    [CpuBudget(14, 324, 14, 89, 14, 27, 14, 27, "AddressInPlace", "2258", "D3D020C9", "2018", "D09020C0")]
    [CpuBudget(12, 172, 12, 55, 12, 19, 12, 19, "AddressReg", "93C9", "D3C3", "7000", "D083")]
    [CpuBudget(12, 172, 12, 55, 12, 19, 12, 19, "AddressRegSub", "93C9", "93C3", "7000", "9083")]
    [CpuBudget(14, 212, 14, 72, 14, 20, 14, 20, "AddressWordTotal", "93C9", "D2D8", "", "")]
    [CpuBudget(14, 180, 14, 56, 14, 20, 14, 20, "AddressOldResult", "93C9", "D3C0", "", "")]
    [CpuBudget(14, 180, 14, 56, 14, 20, 14, 20, "AddressCounterLive", "93C9", "5289", "", "")]
    [CpuBudget(14, 228, 14, 72, 14, 20, 14, 20, "AddressExtend", "93C9", "D3D8", "", "")]
    [CpuBudget(16, 268, 16, 79, 16, 35, 16, 35, "AddressCompare", "93C9", "D3C3B3C456C5", "7000", "D083B08456C5")]
    [CpuBudget(16, 332, 16, 95, 16, 35, 16, 35, "AddressCompareMemory", "93C9", "D3C3B3D856C5", "7000", "D083B09856C5")]
    [CpuBudget(18, 276, 18, 80, 18, 36, 18, 36, "CompareAddressWord", "93C9", "D3C3B2C456C5", "", "")]
    [CpuBudget(18, 276, 18, 80, 18, 36, 18, 36, "CompareResultLive", "93C9", "D3C3B3C056C5", "", "")]
    public void AddressReductions(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string seed, string body, string directSeed, string directBody)
    {
        var a = new M68kAssembler();
        const string loop = "method:accumulate:BB1";
        EmitSequence(a, seed + "7407");
        a.Mark(loop);
        EmitSequence(a, body);
        a.EmitDbra(2, loop);
        a.EmitWord(0x2009); // MOVE.L A1,D0
        bool extend = shape == "AddressExtend";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            extend ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, extend ? 16 : 0,
            deadBase: shape != "AddressCounterLive", keepLiteral: directBody == "");
        if (directBody == "") return;
        var displacement = unchecked((ushort)(-2 - directBody.Length / 2));
        Assert.Equal($"{directSeed}7407{directBody}51CA{displacement:X4}4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 38, 6, 8, 6, 3, 6, 3, "AddressRead", "2218D3C1D880", "D3D8D880", true)]
    [CpuBudget(6, 36, 6, 8, 6, 3, 6, 3, "AddressReadWord", "3210D2C1D880", "D2D0D880", true)]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "AddressSubtract", "3228000692C1D880", "92E80006D880", true)]
    [CpuBudget(8, 44, 8, 9, 8, 4, 8, 4, "AddressMemoryLive", "2218D3C1D880", "2218D3C1D880", false)]
    [CpuBudget(6, 36, 6, 8, 6, 3, 6, 3, "AddressMemoryFlags", "2218D3C1", "2218D3C1", true)]
    [CpuBudget(8, 44, 8, 9, 8, 4, 8, 4, "AddressMemoryBase", "2218D1C1D880", "2218D1C1D880", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "AddressReadNarrow", "3218D3C1D880", "3218D3C1D880", true)]
    public void AddressMemoryArithmetic(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(10, 78, 12, 30, 12, 4, 12, 4, "ProductBase", "C1C1", "4C010800")]
    [CpuBudget(10, 54, 12, 49, 12, 4, 12, 4, "QuotientBase", "81C1", "4C410802")]
    [CpuBudget(10, 46, 12, 46, 12, 4, 12, 4, "UnsignedBase", "80C1", "4C410002")]
    public void ArithmeticBaseLifetime(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string word, string wide)
    {
        var a = new M68kAssembler();
        string operation = target == M68kCpuTarget.M68000 ? word : wide;
        EmitSequence(a, "327C304020117207" + operation);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: true);
        Assert.Equal("203830407207" + operation + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 112, 16, 34, 14, 11, 14, 11, "PaddedBase", false)]
    [CpuBudget(20, 320, 20, 138, 20, 20, 20, 20, "PairedBase", true)]
    [CpuBudget(16, 120, 16, 34, 16, 12, 16, 12, "RemovePadding", false)]
    public void AlignedLoopOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, bool transfer)
    {
        var a = new M68kAssembler();
        const string loop = "method:aligned:BB1";
        string extra = shape == "PaddedBase" ? "" : "D880";
        EmitSequence(a, (transfer ? "327C3040221122417403" : "327C304020117403") + extra);
        a.Mark(loop);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(loop);
        EmitSequence(a, transfer ? "3218C3C3D081" : "D083");
        a.EmitDbra(2, loop);
        bool fullAddress = target == M68kCpuTarget.M68020 && shape == "PaddedBase";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: !transfer, sameSize: fullAddress);
        string setup = transfer ? "227830407403" : fullAddress ? "2039000030407403" : "203830407403";
        string body = transfer ? "3218C3C3D08151CAFFF8" : "D08351CAFFFC";
        Assert.Equal(setup + extra + body + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 108, 16, 33, 14, 11, 14, 11, "AlignedByte", "1011", "1038")]
    [CpuBudget(14, 108, 16, 33, 14, 11, 14, 11, "AlignedWord", "3011", "3038")]
    [CpuBudget(14, 112, 16, 34, 14, 11, 14, 11, "AlignedPointer", "2251", "2278")]
    [CpuBudget(14, 108, 16, 33, 14, 11, 14, 11, "AlignedSign", "3251", "3278")]
    public void FullAddressPreservesLoopAlignment(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string indirect, string absolute)
    {
        var a = new M68kAssembler();
        const string loop = "method:alignedWidth:BB1";
        EmitSequence(a, "327C3040" + indirect + "7403");
        a.Mark(loop);
        bool aligned = target == M68kCpuTarget.M68020;
        if (aligned) a.RequestLongAlignment(loop);
        a.EmitWord(0xD083);
        a.EmitDbra(2, loop);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: shape is "AlignedByte" or "AlignedWord", sameSize: aligned);
        string read = aligned ? absolute[..3] + "900003040" : absolute + "3040";
        Assert.Equal(read + "7403D08351CAFFFC4E75", Convert.ToHexString(code));
    }

    [Fact]
    public void AlignedReadSignExtendsHighAddresses()
    {
        var a = new M68kAssembler();
        const string loop = "method:signedBase:BB1";
        EmitSequence(a, "327CF04020117403");
        a.Mark(loop);
        a.RequestLongAlignment(loop);
        a.EmitWord(0xD083);
        a.EmitDbra(2, loop);
        a.SetInstructionEffects(a.Offset, new(0xff, 0, 0x7d, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.Equal("2039FFFFF0407403D08351CAFFFC4E75", Convert.ToHexString(code));
    }

    [Fact]
    public void AlignedLoopWithAnIndependentEntryKeepsItsBase()
    {
        var a = new M68kAssembler();
        const string entry = "method:independent:BB1", loop = "method:independent:BB2";
        a.EmitBranch(M68kCondition.Equal, entry);
        EmitSequence(a, "327C30402011");
        a.Mark(entry);
        a.EmitWord(0x7403);
        a.Mark(loop);
        a.RequestLongAlignment(loop);
        a.EmitWord(0xD083);
        a.EmitDbra(2, loop);
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x327C);
    }

    [Theory]
    [CpuBudget(14, 54, 14, 13, 14, 5, 14, 5, "CarryXor", false)]
    [CpuBudget(14, 54, 14, 13, 14, 5, 14, 5, "CarryOr", true)]
    public void ShiftCarriesTheConditionIntoAConstantChoice(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool arithmetic)
    {
        var a = ShiftChoice(arithmetic, "");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, deadData: 4);
        Assert.StartsWith(arithmetic ? "E2806406008012345678" : "E28864060A8012345678",
            Convert.ToHexString(code));
    }

    [Theory]
    [InlineData("live-temp")]
    [InlineData("live-mask")]
    [InlineData("wrong-bit")]
    [InlineData("wrong-count")]
    [InlineData("public-join")]
    [InlineData("public-arm")]
    [InlineData("other-entry")]
    public void ShiftedBitChoiceRequiresPrivateArmsAndDeadTemporaries(string variant)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = ShiftChoice(false, variant);
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), op => (op.Opcode & 0xFF00) == 0x6400);
        }
    }

    private static M68kAssembler ShiftChoice(bool arithmetic, string variant)
    {
        const string join = "method:choice:BB1", arm = "method:choice:BB2", exit = "method:choice:BB3";
        var a = new M68kAssembler();
        if (variant == "other-entry") a.EmitBranch(M68kCondition.Equal, join);
        a.EmitWord(0x2200);
        a.EmitWord((ushort)(variant == "wrong-count" ? 0xE489 : arithmetic ? 0xE281 : 0xE289));
        a.EmitWord((ushort)(variant == "wrong-bit" ? 0x7402 : 0x7401));
        a.EmitWord(0xC082);
        a.EmitBranch(M68kCondition.NotEqual, arm);
        a.EmitWord(0x7400);
        a.Mark(join);
        if (variant == "public-join") a.Mark("external:join");
        a.EmitWord((ushort)(arithmetic ? 0x8282 : 0xB581));
        a.EmitWord(0x2001);
        a.EmitBranch(M68kCondition.True, exit);
        a.Mark(arm);
        if (variant == "public-arm") a.Mark("external:arm");
        EmitSequence(a, "243C12345678");
        a.EmitBranch(M68kCondition.True, join);
        a.Mark(exit);
        a.EmitWord((ushort)(variant == "live-mask" ? 0x2442 : variant == "live-temp" ? 0x2441 : 0x2445));
        return a;
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralAndByte", "C001", "02000078")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralOrByte", "8001", "00000078")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralXorByte", "B300", "0A000078")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralCmpByte", "B001", "0C000078")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralSubByte", "9001", "04000078")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralSubWord", "9041", "04405678")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralSubLong", "9081", "048012345678")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LiteralAddByte", "D001", "06000078")]
    [CpuBudget(8, 30, 8, 7, 8, 2, 8, 2, "LiteralCmpLong", "B081", "0C8012345678")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralAndLong", "C081", "028012345678")]
    public void LiteralOperandsRespectConsumerWidthAcrossIlMarkers(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string operation, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "223C12345678");
        a.Mark("method:literal:IL_0004");
        EmitSequence(a, operation);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.All, 31);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 172, 12, 55, 12, 19, 12, 19, "RotatedEntry", false, 8)]
    [CpuBudget(18, 202, 18, 64, 18, 22, 18, 22, "DisplacedEntry", true, 8)]
    [CpuBudget(18, 2362, 18, 784, 18, 262, 18, 262, "RotatedLastQuick", true, 128)]
    [CpuBudget(18, 166, 18, 52, 18, 18, 18, 18, "RegisterLimitEntry", true, 6)]
    public void RotatedCounterUsesOneBackEdge(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool displaced, int count)
    {
        var a = RotatedCounter(displaced, count, shape == "RegisterLimitEntry" ? "register" : "");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.None, 0,
            deadData: shape == "RegisterLimitEntry" ? 4 : 0);
        Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x51C9);
    }

    [Theory]
    [InlineData("limit-result")]
    [InlineData("limit-entry")]
    [InlineData("counter-read")]
    [InlineData("counter-result")]
    [InlineData("live-flags")]
    [InlineData("named")]
    [InlineData("alternate")]
    [InlineData("zero")]
    [InlineData("wide")]
    public void RotatedCounterRequiresAPrivateNonemptyLoop(string variant)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = RotatedCounter(true, variant == "zero" ? 0 : variant == "wide" ? 65537 : 8, variant);
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode == 0x51C9);
        }
    }

    private static M68kAssembler RotatedCounter(bool displaced, int count, string variant)
    {
        var a = new M68kAssembler();
        const string init = "method:counter:BB0", body = "method:counter:BB1";
        const string test = "method:counter:BB2", exit = "method:counter:BB3";
        if (variant == "alternate") a.EmitBranch(M68kCondition.Equal, test);
        if (displaced) a.EmitBranch(M68kCondition.True, init);
        else Seed();
        a.Mark(body);
        if (variant == "named") a.Mark("public:body");
        a.EmitWord((ushort)(variant == "counter-read" ? 0xD081 : 0x5480));
        a.EmitWord(0x5281);
        a.Mark(test);
        if (variant is "register" or "limit-entry" or "limit-result")
        {
            a.EmitWord((ushort)(0x7400 | count));
            if (variant == "limit-entry") a.Mark("public:compare");
            a.EmitWord(0xB282);
        }
        else
        {
            a.EmitWord(0x0C81);
            a.EmitLong((uint)count);
        }
        a.EmitBranch(M68kCondition.LessThan, body);
        if (displaced)
        {
            a.EmitBranch(M68kCondition.True, exit);
            Seed();
        }
        a.Mark(exit);
        a.EmitWord((ushort)(variant switch
        {
            "counter-result" => 0xD081, "limit-result" => 0xD082, "live-flags" => 0x57C0, _ => 0x2445
        }));
        return a;

        void Seed()
        {
            a.Mark(init);
            a.EmitWord(0x7200);
            a.EmitBranch(M68kCondition.True, test);
        }
    }

    [Theory]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsSum", "2200D282D681", "D680D682")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsDiff", "22009282D681", "D6809682")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsNegated", "2200D2829681", "96809682")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsSubtractDiff", "220092829681", "9680D682")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsLeftAlias", "2200D282D081", "D080D082")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "TermsRightAlias", "2202D280D081", "D080D082")]
    public void ReassociatedTermsKeepBothInputsAndResultFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, true,
            M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero, 12);

    [Theory]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "TermsCarry", "2200D282D681", true)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "TermsLive", "22009282D681", false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "TermsTwice", "2200D280D081", true)]
    public void ReassociatedTermsNeedDeadCarryAndScratch(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, bool scratch) =>
        CheckSequence(target, model, bytes, cycles, shape, input, input, scratch);

    [Theory]
    [CpuBudget(8, 88, 8, 33, 8, 4, 8, 4, "ProductUpperBits", "221824413218C3D0", "24583218C3D0")]
    [CpuBudget(8, 88, 8, 33, 8, 4, 8, 4, "ProductUpperPost", "221824413218C3D8", "24583218C3D8")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "ZeroBase", "327C3040201193C9", "2038304093C9")]
    public void OverwrittenPointerAndProductInputsCanShareStorage(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected);

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ZeroAdd", "7200D081", "4A80")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ZeroSubtract", "72009081", "4A80")]
    public void AddOrSubtractZeroRequiresDeadExtend(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, true,
            M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, 15);

    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ZeroAddX", "7200D081", "7200D081", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ZeroSubtractX", "72009081", "72009081", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ZeroAnd", "7200C081", "7000", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ZeroOr", "72008081", "4A80", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ZeroXor", "7200B380", "4A80", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AllAnd", "72FFC081", "4A80", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AllOr", "72FF8081", "70FF", true)]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "AllXor", "72FFB380", "4680", true)]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "ZeroSubtractLoad", "221870009081", "20184480", true)]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "ZeroSubtractLive", "221870009081", "221870009081", false)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ZeroScratchLive", "7200C081", "7200C081", false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "DeadAddress", "327C30002248224A", "224A", false)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "LiveAddress", "327C30002011224A", "20383000224A", false)]
    public void IdentityAndConstantResultsPreserveObservableEffects(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ByteModuloAdd", "2400D4810282000000FF", "74001400D401")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordModuloSub", "2400948102820000FFFF", "740034009441")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordModuloAnd", "2400C48102820000FFFF", "74003400C441")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ByteModuloOr", "240084810282000000FF", "740014008401")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ByteModuloXor", "2400B3820282000000FF", "74001400B302")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "DoubleByte", "2400D4820282000000FF", "74001400D402")]
    public void MaskedArithmeticNeedsOnlyLowInputsAndZero(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, false,
            M68kConditionCodeSet.Zero, 4);

    [Theory]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "ByteModuloExtend", "2400D4810282000000FF")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "WordModuloSign", "2400B38202820000FFFF")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "WordModuloCarry", "2400948102820000FFFF")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "IrregularMask", "2400D48102820000FF01")]
    public void MaskedArithmeticKeepsLiveFlagsAndNoncontiguousMasks(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input) =>
        CheckSequence(target, model, bytes, cycles, shape, input,
            // The final ANDI.L still sets the sign. EOR does not write X.
            target == M68kCpuTarget.M68000 && shape == "WordModuloSign" ? "2400B34202820000FFFF" : input);

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddressCopyLong", "22082001", "2008", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddressCopyWord", "22083001", "3008", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "AddressAddLong", "2208D081", "D088", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddressAddWord", "2208D041", "D048", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "AddressSubtractLong", "22089081", "9088", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddressSubtractWord", "22089041", "9048", true)]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "AddressCompareLong", "2208B081", "B088", true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddressCompareWord", "2208B041", "B048", true)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "AddressByte", "2208D001", "2208D001", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressLiveData", "2208D081", "2208D081", false)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressBitwise", "2208C081", "2208C081", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressSelf", "2208D281", "2208D281", false)]
    public void AddressRegisterSourcesNeedSupportedWidthsAndDeadScratch(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(6, 62, 8, 10, 8, 3, 8, 3, "ScaleThree", "7203", "2200E388D081", false)]
    [CpuBudget(6, 62, 8, 10, 8, 3, 8, 3, "ScaleSeven", "7207", "2200E7889081", false)]
    [CpuBudget(6, 64, 8, 10, 8, 3, 8, 3, "ScaleMinusSeven", "72F9", "2200E7899081", false)]
    [CpuBudget(8, 70, 8, 10, 10, 4, 10, 4, "ScaleAdjusted", "727F5441", "2200EF88D081", false)]
    [CpuBudget(8, 70, 10, 28, 10, 4, 10, 4, "ScaleAdjustedX", "727F5441", "", true)]
    [CpuBudget(6, 66, 8, 27, 8, 3, 8, 3, "ScaleFlags", "7205", "", true)]
    public void LongProductsSelectShiftAndAddOnlyAtACycleWin(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string literal, string shift, bool live)
    {
        var a = new M68kAssembler();
        string input = literal + (target == M68kCpuTarget.M68000 ? "C1C1" : "4C010800");
        EmitSequence(a, input);
        bool fold = target == M68kCpuTarget.M68020 && !live;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            live ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, live ? 31 : 0,
            sameSize: fold && literal.Length == 4, keepLiteral: !fold);
        Assert.Equal((fold ? shift : input) + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "DeadOperandCopy", "2202", true)]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "DeadOperandAddress", "2208", true)]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "DeadOperandQuick", "7219", true)]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "LiveOperandCopy", "2202", false)]
    public void PairedResultCopiesNeedADeadDestinationAndDeadFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string copy, bool dead)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x4A80);
        a.EmitBranch(M68kCondition.Equal, "method:paired:BB1");
        EmitSequence(a, copy + "D083");
        a.Mark("method:paired:BB1");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, dead,
            M68kConditionCodeSet.All, 31, keepLiteral: !dead);
        if (dead) Assert.Equal("4A806702D0834E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "UnusedConversion", false)]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "LiveConversion", true)]
    public void PointerDifferencesRespectIndependentEntries(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool incoming)
    {
        var a = new M68kAssembler();
        const string label = "generated:conv-i8-nonnegative:0";
        if (incoming)
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, label);
        }
        a.EmitWord(0x2208);
        a.Mark(label);
        a.EmitWord(0x2001);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, keepLiteral: incoming);
        if (!incoming) Assert.Equal("20084E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 24, 6, 8, 6, 3, 6, 3, "SignedHighFull", true, false)]
    [CpuBudget(6, 24, 6, 7, 6, 3, 6, 3, "UnsignedHighFull", false, false)]
    [CpuBudget(6, 64, 6, 10, 6, 3, 6, 3, "SignedHighCarry", true, true)]
    [CpuBudget(6, 64, 6, 10, 6, 3, 6, 3, "UnsignedHighCarry", false, true)]
    public void FullHighWordKeepsRequiredFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool signed, bool carry)
    {
        string input = signed ? "E080E080" : "E088E088";
        var live = M68kConditionCodeSet.All;
        if (!carry) live &= ~(M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend);
        string expected = !carry && target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020
            ? signed ? "484048C0" : "42404840"
            : input;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, live: live, flags: carry ? 31 : 14);
    }

    [Theory]
    [CpuBudget(10, 78, 10, 12, 10, 5, 10, 5, "LongCountASR", "2218B380E080EE80", "2218B380720FE2A0", true)]
    [CpuBudget(10, 70, 10, 12, 10, 5, 10, 5, "LongCountLSR", "2218B380E088E688", "2218B380720BE2A8", true)]
    [CpuBudget(10, 76, 10, 13, 10, 5, 10, 5, "LongCountLSL", "2218B380E188ED88", "2218B380720EE3A8", true)]
    [CpuBudget(10, 72, 10, 13, 10, 5, 10, 5, "WordCountLSL", "2218B380E148EB48", "2218B380720DE368", true)]
    [CpuBudget(8, 70, 8, 11, 8, 4, 8, 4, "CountNextDef", "E088EE882210", "720FE2A82210", false)]
    [CpuBudget(10, 82, 10, 14, 10, 5, 10, 5, "LiveCountScratch", "2218B380E080EE80", "2218B380E080EE80", false)]
    [CpuBudget(6, 62, 6, 10, 6, 3, 6, 3, "CountNoScratch", "E080EE80", "E080EE80", false)]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "SavedCount", "720FE080EE80", "720FE2A0", false)]
    [CpuBudget(10, 82, 10, 16, 10, 5, 10, 5, "CountOverflow", "2218B380E180EF80", "2218B380E180EF80", true)]
    [CpuBudget(10, 78, 10, 13, 10, 5, 10, 5, "CountVDead", "2218B380E180EF80", "2218B380720FE3A0", true)]
    public void AdjacentShiftsUseExistingRegisters(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch)
    {
        if (target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 && input.Length == expected.Length)
            expected = input;
        var live = M68kConditionCodeSet.All;
        if (shape == "CountVDead") live &= ~M68kConditionCodeSet.Overflow;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            live, shape == "CountVDead" ? 29 : 31);
    }

    [Theory]
    [CpuBudget(16, 60, 16, 16, 16, 8, 16, 8, "ReturnByteOnly", "1018B10320049083", true)]
    [CpuBudget(16, 60, 16, 16, 16, 8, 16, 8, "ReturnWordOnly", "3018B14320049083", true)]
    [CpuBudget(18, 68, 18, 17, 18, 9, 18, 9, "ReturnHighLive", "3018280020049083", false)]
    [CpuBudget(20, 76, 20, 18, 20, 10, 20, 10, "ReturnBitsConsumed", "3018D68020049083", false)]
    public void GuardedPartialResult(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string body, bool safe)
    {
        var a = new M68kAssembler();
        const string exit = "method:partial:BB2";
        EmitSequence(a, "93C94A10"); // zero result unless a sample is present
        a.EmitBranch(M68kCondition.Equal, exit);
        EmitSequence(a, body);
        a.EmitWord(0x2240); // MOVEA.L D0,A1
        a.Mark(exit);
        a.EmitWord(0x2009);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.None, 0, deadBase: true, keepLiteral: shape == "ReturnBitsConsumed");
        if (safe) Assert.Equal("70004A106708" + body + "4E75", Convert.ToHexString(code));
        if (shape == "ReturnHighLive")
            Assert.Equal("93C94A106708301828009083224020094E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "LiveReturnTemp", "28002004", "2800")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "ReturnViaBranch", "2A002005", "2A00")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ReturnAlias", "20042800", "2004")]
    public void LiveResultCopy(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        if (shape != "ReturnViaBranch")
        {
            CheckSequence(target, model, bytes, cycles, shape, input, expected);
            return;
        }

        var a = new M68kAssembler();
        EmitSequence(a, input);
        a.EmitBranch(M68kCondition.Equal, "method:returns:BB2");
        a.EmitWord(0x7A01); // the fallthrough alone kills D5
        a.Mark("method:returns:BB2");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
        Assert.Equal(expected + "67027A014E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 78, 10, 26, 10, 2, 10, 2, "LeftProduct", "2200", "4C3C0800127B56F7", true)]
    [CpuBudget(10, 90, 12, 29, 12, 3, 12, 3, "LeftProductEA", "2218", "20184C3C0800127B56F7", true)]
    [CpuBudget(10, 78, 14, 30, 14, 4, 14, 4, "LeftProductLive", "2200", "", false)]
    [CpuBudget(8, 74, 8, 10, 10, 4, 10, 4, "LeftScale", "2200", "2200E588D081", true)]
    [CpuBudget(10, 78, 14, 30, 14, 4, 14, 4, "LeftProductEntry", "2200", "", true)]
    public void LiteralLeftProduct(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string source, string direct, bool scratch)
    {
        var a = new M68kAssembler();
        bool scale = shape == "LeftScale";
        string literal = scale ? "7005" : target == M68kCpuTarget.M68000 ? "303C56F7" : "203C127B56F7";
        string product = target == M68kCpuTarget.M68000 ? "C1C1" : "4C010800";
        EmitSequence(a, source);
        if (shape == "LeftProductEntry") a.Mark("product_entry");
        if (shape == "LeftProduct") a.Mark("method:product:BB0000");
        EmitSequence(a, literal + product);
        bool fold = target != M68kCpuTarget.M68000 && direct != "" && (!scale || target == M68kCpuTarget.M68020);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch,
            scale ? M68kConditionCodeSet.None : M68kConditionCodeSet.All, scale ? 0 : 31, keepLiteral: !fold);
        Assert.Equal((fold ? direct : source + literal + product) + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "ReverseOffset", "201872003200200153413281", "22187000300153413281", true)]
    [CpuBudget(14, 52, 14, 13, 14, 7, 14, 7, "ReverseKeepHigh", "201872003200200153413281", "201872003200200153413281", false)]
    [CpuBudget(14, 52, 14, 12, 14, 7, 14, 7, "ReverseUseHigh", "20187200320020015341D481", "20187200320020015341D481", true)]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "ReverseStep", "201872003200200155413281", "22187000300155413281", true)]
    public void ReverseOffsetSharesTheRawCounter(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ExchangeAdd", "C188D1C0C188", "D088", false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ExchangeSub", "C58993C2C589", "9489", false)]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "ExchangeCompare", "C188B1C0C188", "B088", true)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "ExchangeFlags", "C188D1C0C188", "C188D1C0C188", true)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "ExchangeOther", "C188D1C2C188", "C188D1C2C188", false)]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "ExchangeWord", "C188D0C0C188", "C188D0C0C188", false)]
    public void PairedExchangesPreserveAddressAndLiveFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool flags)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0);

    [Theory]
    [CpuBudget(18, 160, 18, 35, 18, 21, 18, 21, "CarryAcrossLoop", "D483")]
    [CpuBudget(18, 160, 18, 35, 18, 21, 18, 21, "CarryAcrossXor", "B782")]
    [CpuBudget(18, 166, 18, 44, 18, 21, 18, 21, "CarryAcrossShift", "E38A")]
    public void CarryTheAccumulatorInDataUntilExit(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string update)
    {
        var a = AddressCarryLoop(update);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
        M68kBudgetChecks.AssertStackFree(a);
        Assert.EndsWith("24424E75", Convert.ToHexString(code), StringComparison.Ordinal);
        Assert.DoesNotContain("240A", Convert.ToHexString(code), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("flags")]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("data")]
    [InlineData("seed")]
    public void AddressCarryNeedsUninterruptedCopies(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = AddressCarryLoop("D483", guard);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), i => i.Opcode == 0x240A);
        }
    }

    private static M68kAssembler AddressCarryLoop(string update, string guard = "")
    {
        const string loop = "method:carry:BB1", exit = "method:carry:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "7803C084"); // 0..3 trips from D0
        a.EmitWord(guard == "seed" ? (ushort)0x2443 : (ushort)0x2442);
        a.Mark(loop);
        a.EmitWord(0x4A80); // TST.L D0
        a.EmitBranch(M68kCondition.Equal, exit);
        if (guard == "entry") a.Mark("external_entry");
        if (guard == "write") a.EmitWord(0x528A); // ADDQ.L #1,A2
        if (guard == "read") a.EmitWord(0x280A); // MOVE.L A2,D4
        if (guard == "data") a.EmitWord(0x3410); // MOVE.W (A0),D2
        a.EmitWord(0x240A); // MOVE.L A2,D2
        if (guard == "flags") a.EmitWord(0x56C5); // SNE D5
        EmitSequence(a, update);
        a.EmitWord(0x5380); // SUBQ.L #1,D0
        a.EmitWord(0x2442); // MOVEA.L D2,A2
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark(exit);
        return a;
    }

    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldSignedWord", "303C75300640271048C0", "203CFFFF9C40", false, false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FoldWordPart", "303C753006402710", "303C9C40", false, false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FoldBytePart", "103C00FC06000008", "103C0004", false, false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldWrap", "203C1234FFFF5240", "203C12340000", false, false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldPartialMix", "203C12345678103C00F85200", "203C123456F9", false, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldMoveAndAdd", "72FA700AD2001001", "7004", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldSignedProd", "720370FEC1C1", "70FA", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldUnsignedProd", "72177005C0C1", "7073", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldASR", "70C0E640", "70F8", false, false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldLSR", "70FFE24848C05280", "203C00008000", false, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldNEG", "702A4400488048C0", "70D6", false, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldOr", "700172048001", "7005", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldAnd", "700572FDC001", "7005", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldXor", "70057203B300", "7006", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldSub", "700572039001", "7002", true, false)]
    [CpuBudget(12, 40, 12, 9, 12, 3, 12, 3, "UnknownHigh", "303C0099068000020001", "303C0099068000020001", false, false)]
    [CpuBudget(8, 70, 8, 29, 8, 4, 8, 4, "ObserveFactor", "72177005C0C1", "72177005C0C1", false, false)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "ObserveCarry", "707F5200", "707F5200", false, true)]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "ObserveOverflow", "303C753006402710", "303C753006402710", false, true)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldDoubled", "203C0000012CD080", "203C00000258", false, false)]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "DoubleExtend", "203C0000012CD080D181", "203C0000012CD080D181", false, false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldLongNegative", "203C0000F3204480", "203CFFFF0CE0", false, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "FoldPartialSource", "323C007A70001001", "707A", true, false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "FoldSwap", "203C000012344840", "203C12340000", false, false)]
    [CpuBudget(10, 34, 10, 9, 10, 4, 10, 4, "FoldDirtyUpper", "103C000244804E71", "103C000244804E71", false, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BytePair", "22001002D001", "D002", true, true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "WordPair", "32003002C041", "C042", true, true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "OrPair", "120010028001", "8002", true, true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "EorPair", "22003002B340", "B540", true, true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "SubtractPair", "2200300292403001", "9042", true, false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "SubtractWidePair", "2200100292002001", "9002", true, false)]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "PairCarry", "2200300292403001", "2200300292403001", true, true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "PairTempLive", "22001002D001", "22001002D001", false, true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "PairUpperLive", "22002002D001", "22002002D001", true, true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "PairUnknownWord", "12003002D041", "12003002D041", true, true)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "PairOlderSample", "22001001D001", "2200D001", true, true)]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "ShiftRestored", "2202E2412001", "2002E240", true, false)]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ShiftLive", "2202E2412001", "2202E2412001", false, false)]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ShiftFinalFlags", "2202E2412001", "2202E2412001", true, true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ShiftLiveOperand", "2202D2802001", "2202D2802001", true, true)]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "MultiRetarget", "2208E241D2432001", "2008E240D043", true, false)]
    [CpuBudget(12, 76, 12, 33, 12, 6, 12, 6, "UpperReused", "2208E241200112034881C2C2", "2008E24012034881C2C2", false, false)]
    [CpuBudget(10, 36, 10, 10, 10, 5, 10, 5, "UpperRetained", "2208E24120011203", "2208E24120011203", false, false)]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "RetargetAndAdd", "2208D2022001", "2008D002", true, false)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "WordWithAddress", "2208924970003001", "700030089049", true, false)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "MovedWord", "2202D24370003001", "70003002D043", true, false)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "MovedOr", "2202820370001001", "700010028003", true, true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "MovedXor", "2202B70170001001", "70001002B700", true, true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "MovedTwice", "2202D24170003001", "70003002D040", true, false)]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "OlderRight", "2202924070003001", "2202924070003001", true, false)]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "OutputCarry", "2202924370003001", "2202924370003001", true, true)]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "RetainInput", "2202D24370003001", "2202D24370003001", false, false)]
    [CpuBudget(10, 32, 10, 8, 10, 5, 10, 5, "KeepAddressLow", "2208D20370001001", "2208D20370001001", true, false)]
    public void FoldKnownRegisterCalculationsAtTheirActualWidth(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch, bool flags)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0);

    [Theory]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "IndexSeries", 3, 4, 0)]
    [CpuBudget(12, 50, 12, 12, 12, 4, 12, 4, "AddressSeries", -3, 8, 0)]
    [CpuBudget(12, 50, 12, 12, 12, 4, 12, 4, "SteppedSeries", 0, 8, 3)]
    [CpuBudget(12, 50, 12, 12, 12, 4, 12, 4, "ReversedSeries", 4, 8, -2)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DoubledSeries", -1, 2, 0)]
    [CpuBudget(12, 56, 12, 12, 12, 4, 12, 4, "BoundSeries", 0, 64, 0)]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "TripleSeries", 0, 3, 0)]
    [CpuBudget(14, 56, 14, 13, 14, 5, 14, 5, "ShortSeries", 3, 5, 0)]
    [CpuBudget(14, 58, 14, 13, 14, 5, 14, 5, "MinusSeries", 0, 7, -2)]
    [CpuBudget(14, 58, 14, 13, 14, 5, 14, 5, "PlusSeries", 5, 9, 3)]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, "EvenSeries", 5, 12, 0)]
    [CpuBudget(16, 68, 16, 14, 16, 6, 16, 6, "AddressMinusSeries", 3, 30, 0)]
    [CpuBudget(14, 64, 14, 13, 14, 5, 14, 5, "LongSeries", -9, 63, 0)]
    [CpuBudget(16, 70, 16, 14, 16, 6, 16, 6, "TailSeries", -9, 96, -2)]
    public void SumAnArithmeticProgression(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int seed, int count, int step)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x7200 | (byte)seed));
        a.EmitWord(0x7400);
        bool address = shape is "AddressSeries" or "AddressMinusSeries";
        bool inRegister = address || shape == "BoundSeries";
        if (inRegister) a.EmitWord((ushort)(0x7800 | count));
        a.Mark("method:series:BB1");
        if (address)
            EmitSequence(a, "2608D682D283"); // D1 += A0 + D2
        else
        {
            a.EmitWord(0xD280); // ADD.L D0,D1
            a.EmitWord(step switch
            {
                3 => 0x5680, -2 => 0x5580, // update the sample
                _ => 0xD282 // ADD.L D2,D1
            });
        }
        a.EmitWord(0x5282);
        if (inRegister) a.EmitWord(0xB484); // CMP.L D4,D2
        else
        {
            a.EmitWord(0x0C42);
            a.EmitWord((ushort)count);
        }
        a.EmitBranch(M68kCondition.CarrySet, "method:series:BB1");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.None, 0, deadData: 4 | (step == 0 ? 0 : 1) |
                (inRegister ? 16 : 0) | (address ? 8 : 0));
        Assert.DoesNotContain(a.GetInstructionStream(), op => op.Kind is
            M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc);
        Assert.InRange(code.Length, 1, count is 2 or 4 or 8 or 64 ? 12 : 16);
    }

    [Theory]
    [InlineData("live-index")]
    [InlineData("live-sample")]
    [InlineData("live-limit")]
    [InlineData("live-flags")]
    [InlineData("entry")]
    [InlineData("interior")]
    [InlineData("count")]
    [InlineData("narrow")]
    [InlineData("side-effect")]
    [InlineData("alias")]
    public void KeepObservableProgressionSteps(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            EmitSequence(a, "72007400"); // sum and index
            a.EmitWord(guard == "count" ? (ushort)0x780B : (ushort)0x7808);
            a.Mark("method:series:BB1");
            if (guard == "entry") a.Mark("other_entry");
            a.EmitWord(guard switch
            {
                "narrow" => 0xD240, "alias" => 0xD281, _ => 0xD280
            });
            if (guard == "interior") a.Mark("export");
            if (guard == "side-effect") a.EmitWord(0x2081); // MOVE.L D1,(A0)
            a.EmitWord(0x5280);
            a.EmitWord(0x5282);
            a.EmitWord(0xB484);
            a.EmitBranch(M68kCondition.CarrySet, "method:series:BB1");
            int live = guard switch { "live-index" => 4, "live-sample" => 1, "live-limit" => 16, _ => 0 };
            a.SetInstructionEffects(a.Offset, new((ushort)(2 | live), 0, 127, 128,
                guard == "live-flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), op => op.Kind is
                M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc);
        }
    }

    [Theory]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "LoadPastBase", "22582009", "2018", true, false)]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "HoldAddress", "22582009", "22582009", false, false)]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "AddressOnEntry", "22582009", "22582009", true, true)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "DataViaAddress", "22422009", "2002", true, false)]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "KeepWordLoad", "32582009", "32582009", true, false)]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "SymbolBase", "2279", "203900003040", true, false)]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "SymbolData", "2239", "203900003040", false, false)]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "SymbolEntry", "2239", "2239000030402001", false, true)]
    public void ReturnALongLoadDirectly(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool deadBase, bool entry)
    {
        var a = new M68kAssembler();
        bool symbol = shape.StartsWith("Symbol", StringComparison.Ordinal);
        bool temp = symbol && !deadBase;
        EmitSequence(a, symbol ? input : input[..4]);
        if (symbol) a.EmitAddress("sample", external: true, addend: 64);
        if (entry) a.Mark("external_entry");
        a.EmitWord(temp ? (ushort)0x2001 : (ushort)0x2009);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, temp,
            M68kConditionCodeSet.All, 31, deadBase: deadBase, keepLiteral: entry || expected == input,
            symbols: new Dictionary<string, uint> { ["sample"] = 0x3000 });
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "CompoundSum", "2241D3C52009D085", "2001D085D085", false, false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "CompoundDifference", "224293C526099680", "260296859680", false, false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "CompoundAddress", "2242D3C82609D680", "2602D688D680", false, false)]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "CompoundInPlace", "2243D3C22609D680", "D682D680", false, false)]
    [CpuBudget(8, 50, 8, 11, 8, 4, 8, 4, "CompoundMemory", "2258D3D82609D680", "2618D698D680", false, false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "CompoundBump", "224252892609D680", "26025283D680", false, false)]
    [CpuBudget(10, 48, 10, 9, 10, 5, 10, 5, "CompoundStore", "2242D3C420C92609D680", "2602D68420C3D680", false, false)]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "CompoundOld", "2242D3C32609D680", "D682D680", false, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CompoundOldLive", "2242D3C32609D680", "2242D3C32609D680", true, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CompoundOldCarry", "2242D3C32609D780", "2242D3C32609D780", false, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CompoundLive", "2242D3C52609D680", "2242D3C52609D680", true, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CompoundCarry", "2242D3C52609D780", "2242D3C52609D780", false, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "CompoundEntry", "2242D3C52609D680", "2242D3C52609D680", false, true)]
    [CpuBudget(10, 38, 10, 8, 10, 5, 10, 5, "CompoundExtend", "2242D3C52609B680", "2242D3C52609B680", false, false)]
    public void AccumulateBeforeAnotherUse(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool live, bool entry)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input[..8]);
        if (entry) a.Mark("external_entry");
        EmitSequence(a, input[8..]);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: !live, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(18, 192, 18, 46, 18, 18, 18, 18, "StepByte", 1, false)]
    [CpuBudget(18, 192, 18, 46, 18, 18, 18, 18, "StepWord", 2, false)]
    [CpuBudget(18, 208, 18, 46, 18, 18, 18, 18, "StepLong", 4, false)]
    [CpuBudget(18, 176, 18, 46, 18, 18, 18, 18, "StepReadByte", 1, true)]
    [CpuBudget(18, 176, 18, 46, 18, 18, 18, 18, "StepReadWord", 2, true)]
    [CpuBudget(18, 192, 18, 50, 18, 18, 18, 18, "StepReadLong", 4, true)]
    public void CountAcrossRelocatedMemory(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int width, bool read)
    {
        var a = StaticLoop(width, read);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.None, 0,
            deadData: read ? 0 : 4, symbols: new Dictionary<string, uint> { ["state"] = 0x3000 });
        M68kBudgetChecks.AssertStackFree(a);
        Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x51C9);
    }

    [Theory]
    [InlineData("counter-read")]
    [InlineData("counter-write")]
    [InlineData("other-entry")]
    [InlineData("exit-flags")]
    [InlineData("skip-step")]
    public void CountRequiresAnIndependentLatchCopy(string variant)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = StaticLoop(4, false, variant);
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
        }
    }

    private static M68kAssembler StaticLoop(int width, bool read, string variant = "")
    {
        var a = new M68kAssembler();
        const string test = "method:state:BB1", exit = "method:state:BB3", copy = "method:state:BB2";
        int size = width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        a.EmitWord(0x7200);
        a.Mark(test);
        a.EmitWord(0x0C81);
        a.EmitLong(4);
        a.EmitBranch(M68kCondition.GreaterOrEqual, exit);
        if (!read) EmitSequence(a, "24005282"); // D2 = D0 + 1
        a.EmitWord((ushort)(size | (read ? 0x439 : 0x3C2)));
        a.EmitAddress("state", external: true, addend: 64);
        a.EmitWord((ushort)(read ? 0xD682 : 0xD680));
        if (variant == "skip-step") a.EmitBranch(M68kCondition.Equal, copy);
        a.EmitWord(0x5281);
        a.Mark(copy);
        if (variant == "other-entry") a.Mark("public:latch");
        a.EmitWord((ushort)(variant switch
        {
            "counter-read" => 0x2001, "counter-write" => 0x2202, _ => read ? 0x2003 : 0x2002
        }));
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(exit);
        if (variant == "exit-flags") a.EmitWord(0x57C0);
        return a;
    }

    [Theory]
    [CpuBudget(8, 44, 8, 8, 8, 4, 8, 4, "StepAdd", "220052812081D4802001", "D48052802080", true, 0)]
    [CpuBudget(8, 40, 8, 8, 8, 4, 8, 4, "StepDiff", "22005B8130C194802001", "94805B8030C0", true, 0)]
    [CpuBudget(10, 48, 10, 9, 10, 4, 10, 4, "StepOr", "220052812141000884802001", "8480528021400008", true, 31)]
    [CpuBudget(8, 44, 8, 8, 8, 4, 8, 4, "StepAnd", "220052812081C4802001", "C48052802080", true, 31)]
    [CpuBudget(8, 40, 8, 8, 8, 4, 8, 4, "StepByteCarry", "22005281108184802001", "848052801080", true, 16)]
    [CpuBudget(10, 48, 10, 9, 10, 5, 10, 5, "StepCarryObserved", "220052812081D4802001", "220052802080D481", true, 16)]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "StepSignObserved", "22005281108184802001", "22005281108184802001", true, 31)]
    [CpuBudget(12, 52, 12, 10, 12, 6, 12, 6, "StepStillLive", "220052812081D4802001", "220052812081D4802001", false, 0)]
    [CpuBudget(8, 44, 8, 8, 8, 4, 8, 4, "StepUseNew", "220052812081D4812001", "52802080D480", true, 0)]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "StepOldSum", "220052812081D0802001", "52802080", true, 0)]
    [CpuBudget(10, 48, 10, 9, 10, 5, 10, 5, "StepClobber", "220052812081D2802001", "220052812081D081", true, 0)]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "StepDirect", "2200528120812001", "52802080", true, 31)]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "StepDecrease", "2200538130C12001", "538030C0", true, 16)]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "StepNewValueLive", "2200528120812001", "2200528120812001", false, 31)]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "StepNarrowSign", "2200528130812001", "2200528130812001", true, 31)]
    public void StoredInductionValueAndReduction(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch, int flags)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            flags == 31 ? M68kConditionCodeSet.All : flags == 16 ? M68kConditionCodeSet.Extend :
                M68kConditionCodeSet.None, flags);

    [Theory]
    [CpuBudget(16, 72, 16, 15, 16, 4, 16, 4, "RelocatedInput", false, "203900003040ED880680000007E0")]
    [CpuBudget(18, 76, 18, 15, 18, 5, 18, 5, "RelocatedOutput", true, "2002ED8823C0000030400680000007E0")]
    [CpuBudget(18, 76, 18, 16, 18, 5, 18, 5, "RelocatedStillLive", false, "223900003040ED890681000007E02001")]
    [CpuBudget(18, 76, 18, 16, 18, 5, 18, 5, "RelocatedEntry", false, "223900003040ED890681000007E02001")]
    [CpuBudget(20, 80, 20, 16, 20, 6, 20, 6, "RelocatedFlags", true, "2202ED8923C1000030400681000007E02001")]
    public void ReturnCalculationKeepsAbsoluteOperand(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool store, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, store ? "2202ED8923C1" : "2239");
        a.EmitAddress("sample", external: true, addend: 64);
        if (shape == "RelocatedEntry") a.Mark("external_entry");
        if (!store) a.EmitWord(0xED89);
        EmitSequence(a, "0681000007E02001");
        bool flags = shape == "RelocatedFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "RelocatedStillLive",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            keepLiteral: shape is not ("RelocatedInput" or "RelocatedOutput"),
            symbols: new Dictionary<string, uint> { ["sample"] = 0x3000 });
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }
    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "AndByteKillsExtension", "48800240007F", "0240007F", false)]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "AndByteKeepsSign", "48800240017F", "48800240017F", false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "OrWordKillsExtension", "48800040FF12", "0040FF12", false)]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "OrWordKeepsSign", "48800040FE12", "48800040FE12", false)]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "OrLongKillsExtension", "48C00080FFFF0034", "0080FFFF0034", false)]
    [CpuBudget(10, 36, 10, 9, 10, 3, 10, 3, "OrLongKeepsSign", "48C00080FFFE0034", "48C00080FFFE0034", false)]
    [CpuBudget(8, 28, 8, 8, 8, 3, 8, 3, "NarrowMaskKeepsUpper", "48C0024003FF", "48C0024003FF", false)]
    [CpuBudget(10, 38, 10, 10, 10, 3, 10, 3, "WordIndexIgnoresUpper", "0241000648C110301000", "0241000610301000", true)]
    [CpuBudget(10, 38, 10, 10, 10, 3, 10, 3, "IndexExtensionBecomesWord", "0241000648C110301800", "0241000610301000", true)]
    [CpuBudget(10, 38, 10, 10, 10, 3, 10, 3, "WordIndexStoresByte", "0241000648C113811000", "0241000613811000", true)]
    [CpuBudget(12, 46, 12, 12, 12, 4, 12, 4, "WordIndexStoresWhole", "0241000648C123811000", "0241000648C123811000", true)]
    [CpuBudget(10, 38, 10, 10, 10, 3, 10, 3, "WordIndexAndMask", "0241000648C10241000310301000", "0241000210301000", true)]
    [CpuBudget(14, 54, 14, 12, 14, 4, 14, 4, "IndexRequiresLong", "02810000FFFF568110301800", "02810000FFFF568110301800", true)]
    public void MaskedInputsAndWordIndexes(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
    {
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);
    }


    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DirectAddAddressLong", "2208D3C12009", "D3C82009", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DirectAddAddressWord", "2208D2C12009", "D2C82009", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DirectSubAddressLong", "220893C12009", "93C82009", true)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "DirectSubAddressWord", "220892C12009", "92C82009", true)]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "DirectCmpAddressLong", "2208B3C1", "B3C8", true)]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "DirectCmpAddressWord", "2208B2C1", "B2C8", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressSourceAddFlags", "2208D3C1", "2208D3C1", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressSourceSubFlags", "220893C1", "220893C1", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "AddressSourceLiveCopy", "2208D3C12009", "2208D3C12009", false)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressSourceSameName", "2209D1C12008", "D1C92008", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressSourceSelf", "2208D1C12008", "D1C82008", true)]
    public void DirectAddressSources(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
    {
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "LeaDisplacementCopy", "43E8000441D1", "5888", true)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaSameAddress", "43E8000443D1", "43E80004", false)]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "LeaSameSource", "43D041D1", "", true)]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "LeaKeepBoth", "43E8000441D1", "43E8000441D1", false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "LeaStackSlot", "43D741D1", "41D7", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "LeaDisplacedAgain", "43E8000441E90002", "5C88", true)]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "LeaNoWrap", "43E87FFF41E97FFF", "43E87FFF41E97FFF", true)]
    public void RepeatedLea(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool deadBase)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: deadBase, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    private static M68kAssembler BoundSavedInBody(string guard)
    {
        const string head = "method:step:BB1", body = "method:step:BB2", done = "method:step:BB3";
        var a = new M68kAssembler();
        a.EmitWord(0x2600); // D3 = length
        a.EmitWord(guard == "mask" ? (ushort)0x72FF : (ushort)0x7207);
        EmitSequence(a, "C6817A00780074FC"); // mask the length, clear sum and index, mask = -4
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(body);
        if (guard == "entry") a.Mark("other_entry");
        if (guard == "index") a.EmitWord(0xDA84);
        if (guard == "saved") a.EmitWord(0xDA86);
        if (guard == "original") a.EmitWord(0xDA83);
        if (guard == "memory") a.EmitWord(0x2085);
        EmitSequence(a, "2607C682DA8356875284"); // sum += sample & mask, sample += 3, index++
        a.EmitWord(guard == "restore" ? (ushort)0x2605 : (ushort)0x2606);
        a.Mark(head);
        a.EmitWord(0xB883);
        a.EmitBranch(M68kCondition.CarryClear, done);
        a.EmitWord(guard == "save" ? (ushort)0x2C02 : (ushort)0x2C03);
        a.EmitBranch(M68kCondition.True, body);
        a.Mark(done);
        return a;
    }

    [Theory]
    [CpuBudget(30, 326, 30, 77, 30, 44, 30, 44, "RecycledBound")]
    public void RecycleLoopBound(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var a = BoundSavedInBody("");
        CheckRegisterSequence(a, target, model, bytes, cycles, name, false,
            M68kConditionCodeSet.None, 0, deadData: 4 | 8 | 16 | 64);
        Assert.Contains(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
    }

    [Theory]
    [InlineData("index")]
    [InlineData("saved")]
    [InlineData("original")]
    [InlineData("save")]
    [InlineData("restore")]
    [InlineData("mask")]
    [InlineData("memory")]
    [InlineData("entry")]
    [InlineData("live-index")]
    [InlineData("live-saved")]
    [InlineData("live-bound")]
    [InlineData("live-setup")]
    [InlineData("flags")]
    public void KeepVisibleBoundTransfers(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = BoundSavedInBody(guard);
            int live = guard switch
            {
                "live-index" => 16, "live-saved" => 64, "live-bound" => 8, "live-setup" => 4, _ => 0
            };
            a.SetInstructionEffects(a.Offset, new((ushort)(32 | live), 0, 128, 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
        }
    }

    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CommuteMask", "2001721FC081", "701FC081", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CommuteSum", "2001722FD081", "702FD081", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CommuteXor", "200172E3B380", "70E3B380", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CommuteOr", "200172908081", "70908081", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "KeepLiteralOperand", "2001721FC081", "2001721FC081", false)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "KeepHighSum", "2001722FD041", "2001722FD041", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "KeepOrder", "200172239081", "200172239081", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "KeepOtherOperand", "2001721FC082", "2001C082", true)]
    public void CommutedQuickOperand(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
    {
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);
    }

    private static M68kAssembler ScaledCount(string guard)
    {
        const string head = "method:stride:BB1", done = "method:stride:BB3";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // D4 = length
        a.EmitWord(guard == "mask" ? (ushort)0x72FF : (ushort)0x7207);
        EmitSequence(a, "C8817607"); // AND.L D1,D4 / MOVEQ #7,D3
        a.Mark(head);
        a.EmitWord(0x7003);
        a.EmitWord(guard == "signed" ? (ushort)0xC1C4 : (ushort)0xC0C4); // MULU.W D4,D0
        a.EmitWord(0x2200);
        a.EmitWord(guard == "origin" ? (ushort)0x5C81 : (ushort)0x5E81);
        a.EmitWord(0xB681);
        a.EmitBranch(M68kCondition.CarryClear, done);
        if (guard == "entry") a.Mark("other_entry");
        if (guard == "factor") a.EmitWord(0xD480);
        if (guard == "count") a.EmitWord(0xD484);
        if (guard == "bound") a.EmitWord(0xD481);
        if (guard == "index") a.EmitWord(0x5683);
        EmitSequence(a, "D483B782"); // sum = (sum + index) ^ index
        a.EmitWord(guard == "step" ? (ushort)0x5483 : (ushort)0x5683);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(done);
        return a;
    }

    [Theory]
    [CpuBudget(22, 282, 22, 67, 22, 34, 22, 34, "ScaledTripCount")]
    public void RecycleScaledBound(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var a = ScaledCount("");
        CheckRegisterSequence(a, target, model, bytes, cycles, name, true,
            M68kConditionCodeSet.None, 0, deadData: 1 | 8 | 16);
        Assert.Contains(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("step")]
    [InlineData("mask")]
    [InlineData("signed")]
    [InlineData("entry")]
    [InlineData("index")]
    [InlineData("count")]
    [InlineData("factor")]
    [InlineData("bound")]
    [InlineData("live-index")]
    [InlineData("live-count")]
    [InlineData("live-product")]
    [InlineData("live-limit")]
    [InlineData("flags")]
    public void KeepVisibleScaledBound(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = ScaledCount(guard);
            int live = guard switch
            {
                "live-index" => 8, "live-count" => 16, "live-product" => 1, "live-limit" => 2, _ => 0
            };
            a.SetInstructionEffects(a.Offset, new((ushort)(4 | live), 0, 128, 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode is 0xC0C4 or 0xC1C4);
        }
    }
    private static M68kAssembler IndexTerms(int variant, string guard)
    {
        const string loop = "method:terms:BB1", exit = "method:terms:BB3";
        var a = new M68kAssembler();
        a.EmitWord(0x2C00); // D6 = length
        a.EmitWord(guard == "mask" ? (ushort)0x72FF : (ushort)0x7207);
        EmitSequence(a, "CC817800"); // length &= 7, index = 0
        if (variant < 3) a.EmitWord(0x7604); // other = 4
        a.Mark(loop);
        a.EmitWord(0xB886);
        a.EmitBranch(M68kCondition.CarryClear, exit);
        if (guard == "entry") a.Mark("external_entry");
        if (variant < 3)
        {
            EmitSequence(a, "2203B581"); // other ^ base
            if (variant != 0)
            {
                a.EmitWord(guard == "source" ? (ushort)0x2003 : (ushort)0x2004);
                a.EmitWord(guard == "shift" ? (ushort)0xE988 : variant == 1 ? (ushort)0xD080 : (ushort)0xE788);
                a.EmitWord(guard == "bias" ? (ushort)0x5881 : (ushort)0x5880);
            }
            else a.EmitWord(0x2003);
            EmitSequence(a, "D280DA81");
            if (guard == "temporary") a.EmitWord(0xDA80);
        }
        else
        {
            if (guard == "partial") a.EmitWord(0x3202);
            else EmitSequence(a, "223C000000FF");
            a.EmitWord(guard switch
            {
                "dependent" => 0xC285, "index" => 0xC284, "count" => 0xC286,
                "load" => 0xC291, "write" => 0xD481, _ => 0xC282
            });
            EmitSequence(a, "E189D284"); // ((base & 255) << 8) + index
            a.EmitWord(variant switch { 3 => 0xDA81, 4 => 0xB385, _ => 0x9A81 });
        }
        a.EmitWord(guard == "step" ? (ushort)0x5484 : (ushort)0x5284);
        if (variant < 3) a.EmitWord(0x5683);
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark(exit);
        return a;
    }

    [Theory]
    [CpuBudget(26, 366, 26, 81, 26, 48, 26, 48, "TwinProgression", 0)]
    [CpuBudget(30, 426, 30, 89, 30, 56, 30, 56, "PairedOffset", 1)]
    [CpuBudget(30, 426, 30, 89, 30, 56, 30, 56, "PairedShift", 2)]
    [CpuBudget(24, 254, 24, 65, 24, 29, 24, 29, "FixedSeries", 3)]
    [CpuBudget(24, 254, 24, 65, 24, 29, 24, 29, "FixedSeriesXor", 4)]
    [CpuBudget(24, 254, 24, 65, 24, 29, 24, 29, "FixedSeriesMinus", 5)]
    public void ReduceIndexTerms(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string name, int variant)
    {
        var a = IndexTerms(variant, "");
        int dead = (1 << 4) | (1 << 6) | (variant < 3 ? 9 : 0);
        CheckRegisterSequence(a, target, model, bytes, cycles, name, true,
            M68kConditionCodeSet.None, 0, deadData: dead);
        Assert.Contains(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
    }

    [Theory]
    [InlineData(1, "entry")]
    [InlineData(1, "mask")]
    [InlineData(1, "step")]
    [InlineData(1, "temporary")]
    [InlineData(1, "shift")]
    [InlineData(1, "bias")]
    [InlineData(1, "live-other")]
    [InlineData(1, "live-index")]
    [InlineData(1, "live-count")]
    [InlineData(1, "live-flags")]
    [InlineData(3, "entry")]
    [InlineData(3, "mask")]
    [InlineData(3, "step")]
    [InlineData(3, "partial")]
    [InlineData(3, "dependent")]
    [InlineData(3, "index")]
    [InlineData(3, "count")]
    [InlineData(3, "load")]
    [InlineData(3, "write")]
    [InlineData(3, "live-sample")]
    [InlineData(3, "live-flags")]
    public void KeepVisibleIndexTerms(int variant, string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = IndexTerms(variant, guard);
            int live = guard switch
            {
                "live-other" => 8, "live-index" => 16, "live-count" => 64, "live-sample" => 2, _ => 0
            };
            a.SetInstructionEffects(a.Offset, new((ushort)(32 | live), 0, 128, 128,
                guard == "live-flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            if (variant == 3)
                Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0xD284);
            else Assert.DoesNotContain(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
        }
    }

    private static M68kAssembler FinalStride(int update, bool compare, string guard)
    {
        const string body = "method:stride:BB1", test = "method:stride:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // D4 = length
        a.EmitWord(guard == "mask" ? (ushort)0x72FF : (ushort)0x7207);
        EmitSequence(a, "C8817400");
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        if (guard == "entry") a.Mark("external_entry");
        if (update == 0) EmitSequence(a, "2205D282D681"); // D3 += D5 + D2
        else a.EmitWord((ushort)update);
        a.EmitWord(guard == "step" ? (ushort)0x5482 : (ushort)0x5282);
        a.Mark(test);
        if (compare)
        {
            a.EmitWord(0xB484);
            a.EmitBranch(M68kCondition.CarrySet, body);
        }
        else a.EmitDbra(4, body);
        return a;
    }

    [Theory]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "ForwardStride", 22659, false)]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "NegativeStride", 22915, false)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "SingleStride", 21123, false)]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "ReverseTwo", 21891, false)]
    [CpuBudget(10, 50, 10, 11, 10, 5, 10, 5, "ReverseEight", 20867, false)]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "CompareStride", 22659, true)]
    [CpuBudget(18, 238, 18, 65, 18, 27, 18, 27, "UseFinalIndex", 0, false)]
    public void ReduceFinalStride(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string name, int update, bool compare)
    {
        var a = FinalStride(update, compare, "");
        int dead = update == 0 ? 32 : 4;
        CheckRegisterSequence(a, target, model, bytes, cycles, name, true,
            M68kConditionCodeSet.None, 0, deadData: dead | 16);
        Assert.Equal(update == 0, a.GetInstructionStream().Any(op => op.Kind == M68kInstructionKind.Dbcc));
        if (update == 0) Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x5285);
    }

    [Theory]
    [InlineData(0x5883, "mask")]
    [InlineData(0x5883, "entry")]
    [InlineData(0x5883, "step")]
    [InlineData(0x5883, "result")]
    [InlineData(0x5883, "counter")]
    [InlineData(0x5883, "flags")]
    [InlineData(0x5683, "odd")]
    [InlineData(0x5884, "bound")]
    [InlineData(0x5843, "partial")]
    [InlineData(0x0, "mask")]
    [InlineData(0x0, "entry")]
    [InlineData(0x0, "step")]
    [InlineData(0x0, "base")]
    [InlineData(0x0, "sample")]
    [InlineData(0x0, "flags")]
    public void PreserveVisibleStride(int update, string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = FinalStride(update, false, guard);
            int live = guard switch { "counter" => 16, "result" => 4, "base" => 32, "sample" => 2, _ => 0 };
            if (update == 0) live |= 4;
            a.SetInstructionEffects(a.Offset, new((ushort)(8 | live), 0, 128, 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
            if (update == 0) Assert.Contains(a.GetInstructionStream(), op => op.Opcode is 0x5282 or 0x5482);
        }
    }

    private static M68kAssembler GuardedAccumulator(bool add, string guard)
    {
        const string body = "method:acc:BB1", exit = "method:acc:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "28007207C881");
        if (add) EmitSequence(a, "327CFFFF"); // A1 = -1
        else a.EmitWord(0x93C9); // A1 = 0
        if (guard == "seed") a.EmitWord(0xDA81);
        if (guard == "clobber") a.EmitWord(0x2210); // independent read of (A0)
        a.EmitWord(0x5344);
        a.EmitBranch(M68kCondition.CarrySet, exit);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(0x2209);
        a.Mark(body);
        if (guard == "used") a.EmitWord(0xDA89);
        if (guard == "overwritten") a.EmitWord(0x2242);
        if (guard == "skip") a.EmitBranch(M68kCondition.Equal, exit);
        a.EmitWord(add ? (ushort)0xC282 : (ushort)0x8282);
        a.EmitWord(0xD682);
        a.EmitDbra(4, body);
        a.EmitWord(0x2241);
        a.Mark(exit);
        if (guard == "join") a.Mark("side_exit");
        if (add) a.EmitWord(0xD683);
        a.EmitWord(guard == "alias" ? (ushort)0xD3C1 : add ? (ushort)0xD3C3 : (ushort)0x93C3);
        a.EmitWord(add ? (ushort)0x2209 : (ushort)0x2009);
        return a;
    }

    [Theory]
    [CpuBudget(24, 246, 24, 62, 24, 29, 24, 29, "GuardedWordSum", true)]
    [CpuBudget(22, 238, 22, 61, 22, 28, 22, 28, "GuardedDifference", false)]
    public void AccumulateAcrossGuard(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string name, bool add)
    {
        var a = GuardedAccumulator(add, "");
        CheckRegisterSequence(a, target, model, bytes, cycles, name, !add,
            M68kConditionCodeSet.None, 0, deadBase: true);
        Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode is 0x2209 or 0x2241);
    }

    [Theory]
    [InlineData("seed")]
    [InlineData("clobber")]
    [InlineData("entry")]
    [InlineData("used")]
    [InlineData("overwritten")]
    [InlineData("skip")]
    [InlineData("join")]
    [InlineData("alias")]
    [InlineData("address")]
    [InlineData("data")]
    [InlineData("flags")]
    public void KeepVisibleGuardedAccumulator(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = GuardedAccumulator(false, guard);
            a.SetInstructionEffects(a.Offset, new((ushort)(guard == "data" ? 43 : 41), 0,
                (ushort)(guard == "address" ? 130 : 128), 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x2209);
        }
    }

    private static M68kAssembler IndexReduction(ushort update, bool signed, string guard)
    {
        const string loop = "method:sum:BB1", exit = "method:sum:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // D4 = length
        a.EmitWord(0x0284);
        a.EmitLong(signed ? 0x80000007u : 7u);
        a.EmitWord(0x7600);
        a.EmitWord(guard == "seed" ? (ushort)0x2A03 : (ushort)0x2A02);
        a.Mark(loop);
        a.EmitWord(0xB684);
        a.EmitBranch(signed ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(update);
        a.EmitWord(guard == "step" ? (ushort)0x5483 : (ushort)0x5283);
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark(exit);
        return a;
    }

    [Theory]
    [CpuBudget(16, 288, 16, 60, 20, 34, 20, 34, "SumIndices", 55939, false)]
    [CpuBudget(20, 296, 20, 62, 20, 34, 20, 34, "SignedSumIndices", 55939, true)]
    [CpuBudget(20, 296, 20, 62, 20, 34, 20, 34, "SubtractIndices", 39555, true)]
    [CpuBudget(16, 288, 16, 60, 20, 34, 20, 34, "AndIndices", 51843, false)]
    [CpuBudget(20, 296, 20, 62, 20, 34, 20, 34, "OrIndices", 35459, true)]
    [CpuBudget(16, 288, 16, 60, 20, 34, 20, 34, "XorIndices", 46981, false)]
    public void ReduceDescendingIndices(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int update, bool signed)
    {
        var a = IndexReduction((ushort)update, signed, "");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            deadData: 24);
        Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x5384);
    }

    [Theory]
    [InlineData("seed")]
    [InlineData("entry")]
    [InlineData("step")]
    [InlineData("live-length")]
    [InlineData("live-index")]
    [InlineData("live-flags")]
    [InlineData("narrow")]
    [InlineData("memory")]
    [InlineData("clobber")]
    [InlineData("source")]
    public void KeepVisibleAscendingIndex(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = IndexReduction(guard switch
            {
                "narrow" => 0xDA43, "memory" => 0x2083, "clobber" => 0xD883, "source" => 0xDA84,
                _ => 0xDA83
            }, false, guard);
            int live = guard switch { "live-length" => 16, "live-index" => 8, _ => 0 };
            a.SetInstructionEffects(a.Offset, new((ushort)(32 | live), 0, 128, 128,
                guard == "live-flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode == 0x5384);
        }
    }

    [Theory]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordAdd", "D28030C1", "D24030C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordSubtract", "928030C1", "924030C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordAnd", "C28030C1", "C24030C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordOr", "828030C1", "824030C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordXor", "B18130C1", "B14130C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordNot", "468130C1", "464130C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordNegate", "448130C1", "444130C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "WordAddQuick", "528130C1", "524130C1", false)]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "StoreWordSubQuick", "518130C1", "514130C1", false)]
    [CpuBudget(6, 34, 6, 10, 6, 3, 6, 3, "WordArithmeticLeft", "E58130C1", "E54130C1", false)]
    [CpuBudget(6, 34, 6, 10, 6, 3, 6, 3, "WordLogicalLeft", "E58930C1", "E54930C1", false)]
    [CpuBudget(6, 34, 6, 9, 6, 3, 6, 3, "ByteArithmeticRight", "E48110C1", "E44110C1", false)]
    [CpuBudget(6, 34, 6, 9, 6, 3, 6, 3, "ByteLogicalRight", "E48910C1", "E44910C1", false)]
    [CpuBudget(6, 46, 6, 9, 6, 3, 6, 3, "ByteTopBits", "E08910C1", "E04910C1", false)]
    [CpuBudget(6, 48, 6, 9, 6, 3, 6, 3, "KeepMiddleBits", "E08930C1", "E08930C1", false)]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "KeepLongSum", "D28020C1", "D28020C1", false)]
    [CpuBudget(6, 158, 6, 9, 6, 3, 6, 3, "KeepShiftCount", "E0A910C1", "E0A910C1", false)]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "KeepExtendOutput", "528130C1", "528130C1", true)]
    [CpuBudget(6, 36, 6, 10, 6, 3, 6, 3, "KeepShiftExtend", "E58930C1", "E58930C1", true)]
    public void NarrowArithmeticForStore(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string word, bool extend)
    {
        CheckSequence(target, model, bytes, cycles, shape, input, target == M68kCpuTarget.M68000 ? word : input,
            true, extend ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, extend ? 16 : 0);
    }

    private static M68kAssembler LogicalBranch(int op, uint mask, int condition, string guard)
    {
        const string done = "method:checked:BB1";
        var a = new M68kAssembler();
        a.EmitWord((ushort)op);
        if (op < 0x1000)
        {
            if ((op & 0xC0) == 0x80) a.EmitLong(mask);
            else a.EmitWord((ushort)mask);
        }
        if (guard == "join") a.Mark("public_decision");
        a.EmitBranch((M68kCondition)condition, done);
        if (guard == "entry") a.Mark("public_arm");
        a.EmitWord(guard == "overflow" ? (ushort)0x4AFC : (ushort)0x5282);
        a.Mark(done);
        return a;
    }

    [Theory]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "NoMaskedOverflow", 0x0280, 0xFFFFu, 10)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "NonnegativeByte", 0x0200, 0x71u, 12)]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "NonnegativeWord", 0x0240, 0x4112u, 11)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "NegativeWord", 0x0040, 0x8234u, 13)]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "NonzeroLong", 0x0080, 0x40000000u, 6)]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "NegativeByte", 0x0000, 0x80u, 14)]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "ShiftIsNonnegative", 0xE488, 0x0u, 10)]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "ShiftDoesNotOverflow", 0xE648, 0x0u, 9)]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "MaskClearsCarry", 0x0280, 0x80000007u, 4)]
    public void ReuseKnownLogicalFlags(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int op, uint mask, int condition)
    {
        var a = LogicalBranch(op, mask, condition, shape == "NoMaskedOverflow" ? "overflow" : "");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
        Assert.DoesNotContain(a.GetInstructionStream(), i => i.Kind == M68kInstructionKind.ConditionalBranch);
    }

    [Theory]
    [InlineData(0x0280, 0x80000003u, 10, "variable-sign")]
    [InlineData(0x0280, 0xFFFFu, 6, "variable-zero")]
    [InlineData(0x0080, 0x4000u, 10, "positive-mask")]
    [InlineData(0xE488, 0u, 4, "carry")]
    [InlineData(0xE4A8, 0u, 10, "register-count")]
    [InlineData(0xE480, 0u, 10, "signed-shift")]
    [InlineData(0x0280, 0xFFFFu, 10, "entry")]
    [InlineData(0x0280, 0xFFFFu, 10, "join")]
    public void KeepConditionalLogicalBranches(int op, uint mask, int condition, string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = LogicalBranch(op, mask, condition, guard);
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), i => i.Kind == M68kInstructionKind.ConditionalBranch);
        }
    }

    [Theory]
    [CpuBudget(28, 120, 28, 24, 28, 14, 28, 14, "LongScaleInput", 3)]
    [CpuBudget(30, 124, 30, 25, 30, 15, 30, 15, "LiveScaleSource", 2)]
    [CpuBudget(30, 124, 30, 25, 30, 15, 30, 15, "LiveScaleCopy", 1)]
    public void ReuseLastInputThroughShiftAndAddChain(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int dead)
    {
        const string input = "2200B981240148424242D481D482D481E78AD481E78AD481D482D481";
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: dead != 3, deadData: dead);
        const string direct = "B980240048424242D480D482D480E78AD480E78AD480D482D480";
        Assert.Equal((dead == 3 ? direct : input) + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(22, 164, 22, 41, 22, 17, 22, 17, "PairedCursors", true)]
    [CpuBudget(26, 172, 26, 43, 26, 19, 26, 19, "LiveCursorSources", false)]
    public void KeepBothCursorLoadsAligned(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool dead)
    {
        const string loop = "method:cursors:BB1";
        const string loads = "283830402638304474037A0124442643";
        var a = new M68kAssembler();
        EmitSequence(a, loads);
        a.Mark(loop);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(loop);
        EmitSequence(a, "D5C097C1"); // ADDA.L D0,A2 and SUBA.L D1,A3
        a.EmitDbra(2, loop);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: !dead, deadData: dead ? 24 : 0);
        string setup = dead ? "247830402678304474037A01" : loads;
        Assert.Equal(setup + "D5C097C151CAFFFA4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(26, 262, 26, 83, 28, 36, 28, 36, "PackedOldTest", false)]
    [CpuBudget(26, 262, 32, 87, 28, 36, 28, 36, "PackedHeader", true)]
    public void KeepOnlyTheSurvivingLoopAlignment(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool alignBody)
    {
        const string body = "method:packing:BB1", test = "method:packing:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "2608280002840000000774007200"); // base, bounded length, prefix, index
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        EmitSequence(a, "E38A2243D3C170001011EE8084805281");
        a.Mark(test);
        a.EmitWord(0xB284);
        a.EmitBranch(M68kCondition.LessThan, body);
        if (target == M68kCpuTarget.M68020)
        {
            a.RequestLongAlignment(test);
            if (alignBody) a.RequestLongAlignment(body);
        }
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.None, 0, deadBase: true, deadData: 19);
        Assert.Contains(a.GetInstructionStream(), i => (i.Opcode & 0xFFF8) == 0x51C8);
        if (target == M68kCpuTarget.M68020)
        {
            Assert.Equal(alignBody, a.HasRequestedAlignmentInRange(0, code.Length));
            Assert.False(a.HasRequestedAlignmentInRange(code.Length - 2, code.Length));
        }
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "SubtractNegatedByte", "44009200", "D200")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "SubtractNegatedWord", "44409240", "D240")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SubtractNegatedLong", "44809280", "D280")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddNegatedByte", "4400D200", "9200")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "AddNegatedWord", "4440D240", "9240")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "AddNegatedLong", "4480D280", "9280")]
    [CpuBudget(6, 30, 6, 6, 6, 3, 6, 3, "LiveNegatedValue", "4480D280", "4480D280")]
    [CpuBudget(6, 30, 6, 6, 6, 3, 6, 3, "LiveNegateFlags", "44809280", "44809280")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "WordSignExtension", "4440D2C0", "4440D2C0")]
    [CpuBudget(6, 30, 6, 6, 6, 3, 6, 3, "NegatedTwice", "4480D080", "4480D080")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "NegateChangesWidth", "4400D280", "4400D280")]
    public void ReverseArithmeticWithNegatedSource(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        bool sideFlags = shape == "LiveNegateFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            sideFlags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero,
            sideFlags ? 31 : 12, keepLiteral: input == expected,
            deadData: shape is "LiveNegatedValue" or "NegatedTwice" ? 0 : 1);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 40, 10, 8, 12, 4, 12, 4, "PowerCorrection", "720FC0810680FFFFFFF0", "720FC08172F0D081")]
    [CpuBudget(10, 40, 10, 8, 12, 4, 12, 4, "ReleasedAddend", "720FC08106800000002A", "720FC081722AD081")]
    [CpuBudget(10, 40, 10, 8, 12, 4, 12, 4, "ReleasedSubtrahend", "720FC08104800000002A", "720FC081722A9081")]
    [CpuBudget(6, 28, 6, 6, 8, 2, 8, 2, "ReleasedOrMask", "720FC0810080FFFFFFF0", "72F08081")]
    [CpuBudget(6, 28, 6, 6, 8, 2, 8, 2, "ReleasedXorMask", "720FC0810A80FFFFFFF0", "72F08081")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "KeepActiveMask", "720FC0810680FFFFFFF0", "720FC0810680FFFFFFF0")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "NoReleasedRegister", "06800000002A", "06800000002A")]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "OutsideQuickRange", "720FC081068000000080", "720FC081068000000080")]
    public void ReuseReleasedConstantWithoutExtraScratch(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected) =>
        CheckSequence(target, model, bytes, cycles, shape, input,
            target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 ? expected :
                shape is "ReleasedOrMask" or "ReleasedXorMask" ? "0080FFFFFFF0" : input,
            shape != "KeepActiveMask");

    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SeedAddResult", "720D2400D481", "740DD480", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SeedOrResult", "72E424008481", "74E48480", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SeedAndResult", "72252400C481", "7425C480", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SeedXorResult", "72FB2400B382", "74FBB182", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyFirstAdd", "2400720DD481", "740DD480", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CopyFirstXor", "240072E4B382", "74E4B182", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LiveSeed", "720D2400D481", "720D2400D481", false)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "OrderedDifference", "720D24009481", "720D24009481", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "SeedPartialCopy", "720D3400D481", "720D3400D481", true)]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SeedWordAdd", "720D2400D441", "720D2400D441", true)]
    public void StartCommutativeResultWithItsLiteral(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch) =>
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(14, 56, 14, 13, 14, 5, 14, 5, "XorFields", "2602B183", 4, -32, true)]
    [CpuBudget(12, 56, 12, 12, 12, 5, 12, 5, "XorPermutation", "2600B583", 64, 0, true)]
    [CpuBudget(12, 58, 12, 12, 12, 5, 12, 5, "XorFullMask", "2602B183", 128, 67, true)]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "XorSmallSeed", "2602B183", 2, 4, true)]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "AndFields", "2602C680", 8, -7, true)]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "AndMask", "2600C682", 128, 0, true)]
    [CpuBudget(14, 52, 14, 10, 14, 6, 14, 6, "OrFields", "26028680", 4, 12, true)]
    [CpuBudget(14, 60, 14, 13, 14, 6, 14, 6, "OrMask", "26008682", 32, -3, true)]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "OrFieldPair", "26028680", 2, 0, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "MaskPair", "2602C680", 2, 0, true)]
    [CpuBudget(20, 344, 20, 68, 20, 45, 20, 45, "IncompleteXor", "2602B183", 7, 1, false)]
    [CpuBudget(20, 574, 20, 113, 20, 75, 20, 75, "PartialOr", "26028680", 12, -1, false)]
    [CpuBudget(20, 390, 20, 77, 20, 51, 20, 51, "LiveField", "2602B183", 8, 0, false)]
    [CpuBudget(20, 390, 20, 77, 20, 51, 20, 51, "LiveFieldIndex", "2602C680", 8, 0, false)]
    [CpuBudget(20, 390, 20, 77, 20, 51, 20, 51, "LiveFieldFlags", "26028680", 8, 0, false)]
    [CpuBudget(20, 206, 20, 41, 20, 27, 20, 27, "AliasedField", "2602B383", 4, 0, false)]
    public void ReduceCompleteIndexBitPatterns(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, int count, int seed, bool fold)
    {
        const string loop = "method:fields:BB1";
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x7200 | (byte)seed));
        a.EmitWord(0x7400);
        a.Mark(loop);
        EmitSequence(a, input); // D3 = index OP sample, in either operand order
        EmitSequence(a, "D28352820C42"); // sum += D3, ++index, CMP.W
        a.EmitWord((ushort)count);
        a.EmitBranch(M68kCondition.CarrySet, loop);
        bool flags = shape == "LiveFieldFlags";
        int dead = shape switch { "LiveField" => 4, "LiveFieldIndex" => 8, _ => 12 };
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: !fold);
        Assert.Equal(fold, !a.GetInstructionStream().Any(op => op.Kind is
            M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc));
    }

    [Theory]
    [CpuBudget(18, 320, 18, 61, 22, 41, 22, 41, "BottomXor", "2A03B185", false, true)]
    [CpuBudget(22, 328, 22, 63, 22, 41, 22, 41, "BottomAnd", "2A00CA83", true, true)]
    [CpuBudget(22, 328, 22, 63, 22, 41, 22, 41, "BottomOr", "2A038A80", true, true)]
    [CpuBudget(18, 320, 18, 61, 22, 41, 22, 41, "BottomXorRight", "2A00B785", false, true)]
    [CpuBudget(20, 300, 20, 56, 20, 34, 20, 34, "BottomAdd", "2A03DA80", true, true)]
    [CpuBudget(24, 316, 24, 59, 22, 41, 22, 41, "BottomXorTop", "2A03B185", true, true)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomActiveIndex", "2A03B185", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomActiveBound", "2A03B185", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomActiveSample", "2A03B185", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomUsesBound", "2A03B985", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomUsesSum", "2A03B585", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomExternal", "2A03B185", true, false)]
    [CpuBudget(26, 372, 26, 71, 26, 49, 26, 49, "BottomFlags", "2A03B185", true, false)]
    public void ReduceMappedIndicesInReverseOrder(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, bool signed, bool reverse)
    {
        const string test = "method:mapped:BB1", body = "method:mapped:BB2", exit = "method:mapped:BB3";
        bool top = shape == "BottomXorTop";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // D4 = masked length
        a.EmitWord(0x0284);
        a.EmitLong(signed ? 0x80000007u : 7u);
        a.EmitWord(0x7600);
        if (top)
        {
            a.Mark(test);
            a.EmitWord(0xB684);
            a.EmitBranch(M68kCondition.GreaterOrEqual, exit);
        }
        else a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        EmitSequence(a, input); // D5 = f(D3, D0)
        if (shape == "BottomExternal") a.Mark("external_entry");
        a.EmitWord(0xD485);
        a.EmitWord(0x5283);
        if (top) a.EmitBranch(M68kCondition.True, test);
        else
        {
            a.Mark(test);
            a.EmitWord(0xB684);
            a.EmitBranch(signed ? M68kCondition.LessThan : M68kCondition.CarrySet, body);
        }
        a.Mark(exit);
        int dead = shape switch
        {
            "BottomActiveIndex" => 48, "BottomActiveBound" => 40, "BottomActiveSample" => 24, _ => 56
        };
        bool flags = shape == "BottomFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: !reverse);
        Assert.Equal(reverse, a.GetInstructionStream().Any(op => op.Opcode == 0x5384));
    }

    [Theory]
    [CpuBudget(22, 166, 22, 45, 22, 18, 22, 18, "ScanQuotient", false)]
    [CpuBudget(22, 144, 22, 33, 22, 14, 22, 14, "LongScanQuotient", true)]
    [CpuBudget(26, 176, 26, 48, 26, 19, 26, 19, "OddScanDelta", false)]
    [CpuBudget(26, 178, 26, 48, 26, 19, 26, 19, "WrongScanScale", false)]
    [CpuBudget(26, 176, 26, 48, 26, 19, 26, 19, "ObserveScanCarry", false)]
    [CpuBudget(26, 176, 26, 48, 26, 19, 26, 19, "IncomingScan", false)]
    [CpuBudget(26, 154, 26, 36, 26, 15, 26, 15, "DifferentScanOrigin", true)]
    [CpuBudget(22, 166, 22, 45, 22, 18, 22, 18, "NativeScanQuotient", false)]
    [CpuBudget(22, 144, 22, 33, 22, 14, 22, 14, "NativeLongQuotient", true)]
    [CpuBudget(22, 144, 26, 72, 26, 15, 26, 15, "ScanRemainder", true)]
    [CpuBudget(22, 166, 26, 84, 26, 19, 26, 19, "ScanDivisor", false)]
    public void RemoveDivisionOnlyFromExactScanDistances(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool wide)
    {
        bool native = target != M68kCpuTarget.M68000 &&
            shape is ("NativeScanQuotient" or "NativeLongQuotient" or "ScanRemainder" or "ScanDivisor");
        bool fold = shape is "ScanQuotient" or "LongScanQuotient" or "NativeScanQuotient" or "NativeLongQuotient" ||
            !native && shape is ("ScanRemainder" or "ScanDivisor");
        var a = new M68kAssembler();
        string loop = shape == "IncomingScan" ? "external_entry" : "method:distance:BB1";
        EmitSequence(a, "42A8000822082241"); // zero at +8, D1 = A0, A1 = D1
        a.Mark(loop);
        a.EmitWord(wide ? (ushort)0x4A99 : (ushort)0x4A59);
        a.EmitBranch(M68kCondition.NotEqual, loop);
        int width = wide ? 4 : 2;
        a.EmitWord((ushort)(0x5189 | (shape == "OddScanDelta" ? 1 : width) << 9));
        a.EmitWord(shape == "DifferentScanOrigin" ? (ushort)0x93C2 : (ushort)0x93C1);
        a.EmitWord(0x2009);
        if (native)
        {
            a.EmitWord((ushort)(0x7200 | width));
            EmitSequence(a, "4C410802");
        }
        else
        {
            if (shape == "WrongScanScale") width = 4;
            a.EmitBranch(M68kCondition.Plus, "divide");
            a.EmitWord((ushort)(0x5080 | (width - 1) << 9));
            a.Mark("divide");
            a.EmitWord(width == 2 ? (ushort)0xE280 : (ushort)0xE480);
        }
        bool carry = shape == "ObserveScanCarry";
        int dead = !native ? 0 : shape == "ScanDivisor" ? 4 : shape == "ScanRemainder" ? 2 : 6;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            carry ? M68kConditionCodeSet.Carry : M68kConditionCodeSet.None, carry ? 1 : 0,
            deadData: dead, keepLiteral: !fold);
        Assert.Equal(fold, !a.GetInstructionStream().Any(i =>
            (i.Opcode & 0xFF00) == 0x6A00 || i.Opcode == 0x4C41));
    }

    [Theory]
    [CpuBudget(10, 36, 8, 9, 8, 4, 8, 4, "InvertSet")]
    [CpuBudget(10, 36, 8, 9, 8, 4, 8, 4, "RepeatSet")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "InvertDeadFlags")]
    [CpuBudget(18, 54, 14, 14, 14, 7, 14, 7, "KeepSetSource")]
    [CpuBudget(8, 28, 8, 8, 8, 4, 8, 4, "InvertZeroUpper")]
    public void CombineCanonicalComparisonsAcrossExtensions(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool source = shape == "KeepSetSource", scratch = shape == "InvertDeadFlags";
        bool invert = shape != "RepeatSet", clear = shape == "InvertZeroUpper";
        string extend = target == M68kCpuTarget.M68000 ? "488048C0" : "49C0";
        string first = source ? target == M68kCpuTarget.M68000 ? "57C1488148C14481" : "57C149C14481"
            : (clear ? "7000" : "") + "57C0" + extend + "4480";
        string input = first + (invert ? "57C0" : "56C0") + extend + "4480";
        string expected = source ? input : scratch ? "56C17001C001" :
            clear ? "700056C04400" : (invert ? "56C0" : "57C0") + extend + "4480";
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            scratch ? M68kConditionCodeSet.None : M68kConditionCodeSet.All, scratch ? 0 : 31);
    }

    [Theory]
    [CpuBudget(14, 38, 14, 9, 14, 4, 14, 4, "ReturnXor", 0xB580)]
    [CpuBudget(14, 38, 14, 9, 14, 4, 14, 4, "ReturnAdd", 0xD082)]
    [CpuBudget(14, 38, 14, 9, 14, 4, 14, 4, "ReturnSubtract", 0x9082)]
    [CpuBudget(14, 38, 14, 9, 14, 4, 14, 4, "ReturnAnd", 0xC082)]
    [CpuBudget(14, 38, 14, 9, 14, 4, 14, 4, "ReturnOr", 0x8082)]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "ReturnLive", 0xB580)]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "ReturnBoth", 0xD482)]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "ReturnIncoming", 0xB580)]
    public void ForwardDyingOperandIntoPrivateReturn(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int opcode)
    {
        const string alternate = "method:fast:BB1", common = "method:fast:BB2";
        int dead = shape == "ReturnLive" ? 0 : 4;
        bool fold = dead != 0 && shape is not ("ReturnBoth" or "ReturnIncoming");
        var a = new M68kAssembler();
        a.EmitWord(0x4A80);
        a.EmitBranch(M68kCondition.Plus, alternate);
        a.Mark(common);
        a.EmitWord((ushort)opcode);
        a.SetInstructionEffects(a.Offset, new((ushort)(255 & ~dead), 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alternate);
        a.EmitWord(0x2401);
        if (shape == "ReturnIncoming") a.Mark("external_jump");
        a.EmitBranch(M68kCondition.True, common);
        a.Mark("external_stop");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            sameSize: fold, keepLiteral: !fold, deadData: dead);
    }

    [Theory]
    [CpuBudget(10, 44, 10, 11, 10, 5, 10, 5, "DirectWordRead", "221874003401534232827400", "2418534232827400", true)]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "DirectWordSourceLive", "221874003401534232827400", "22183401534232827400", false)]
    [CpuBudget(12, 48, 12, 12, 12, 6, 12, 6, "DirectWordUpperLive", "22187400340153423282", "22187400340153423282", true)]
    [CpuBudget(14, 52, 14, 14, 14, 7, 14, 7, "DirectWordSignLive", "2218740034015BC3524232827400", "221834015BC3524232827400", true)]
    [CpuBudget(14, 52, 14, 14, 14, 7, 14, 7, "DirectWordZeroLive", "22187400340157C3524232827400", "2218340157C3524232827400", true)]
    [CpuBudget(10, 44, 10, 11, 10, 5, 10, 5, "DirectWordSignedExtension", "22187400340148C2D6827400", "241848C2D6827400", true)]
    public void ReadLongDirectlyForWordConsumers(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(8, 74, 8, 28, 8, 3, 8, 3, "UnsignedProgression", "2602C6C0", 64, 0, true)]
    [CpuBudget(12, 86, 12, 31, 12, 4, 12, 4, "SignedProgression", "2600C7C2", 11, -120, true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ProgressionPair", "2600C6C2", 2, 3, true)]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "NegativePair", "2602C7C0", 2, -1, true)]
    [CpuBudget(8, 98, 8, 29, 8, 4, 8, 4, "TriangularSeed", "2600C6C2", 16, 1, true)]
    [CpuBudget(14, 94, 14, 31, 14, 4, 14, 4, "UnsignedTriangle", "2602C6C0", 256, -17, true)]
    [CpuBudget(14, 82, 14, 31, 14, 4, 14, 4, "SignedTriangle", "2600C7C2", 256, 87, true)]
    [CpuBudget(8, 66, 12, 27, 12, 3, 12, 3, "LongTriangle", "2600C7C2", 256, 0, true)]
    [CpuBudget(6, 90, 8, 27, 8, 3, 8, 3, "ShortTriangle", "2602C6C0", 5, 0, true)]
    [CpuBudget(20, 27778, 20, 7972, 20, 1545, 20, 1545, "OverTriangle", "2602C6C0", 257, 0, false)]
    [CpuBudget(20, 1318, 20, 377, 20, 75, 20, 75, "LiveProduct", "2602C6C0", 12, 0, false)]
    [CpuBudget(20, 582, 20, 222, 20, 45, 20, 45, "ObserveProductFlags", "2600C7C2", 7, 1, false)]
    [CpuBudget(20, 686, 20, 253, 20, 51, 20, 51, "DependentProduct", "2602C6C1", 8, 5, false)]
    [CpuBudget(20, 654, 20, 253, 20, 51, 20, 51, "RepeatedProductIndex", "2602C6C2", 8, -1, false)]
    public void SumIndexProductsWithTheOriginalOperandWidth(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, int count, int seed, bool fold)
    {
        if (target != M68kCpuTarget.M68000)
        {
            if (shape == "LongTriangle") input = "26004C023800";
            if (shape == "ShortTriangle") input = "26024C003800";
        }
        const string loop = "method:products:BB1";
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x7200 | (byte)seed));
        a.EmitWord(0x7400);
        a.Mark(loop);
        EmitSequence(a, input); // D3 = index * sample
        EmitSequence(a, "D28352820C42"); // sum += D3, ++index, CMP.W
        a.EmitWord((ushort)count);
        a.EmitBranch(M68kCondition.CarrySet, loop);
        bool flags = shape == "ObserveProductFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: shape == "LiveProduct" ? 4 : 12, keepLiteral: !fold);
        Assert.Equal(fold, !a.GetInstructionStream().Any(op => op.Kind is
            M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc));
    }

    [Theory]
    [CpuBudget(6, 30, 8, 8, 6, 3, 6, 3, "LowBitSelfSet", "0800000056C0", "E20855C0", false, false)]
    [CpuBudget(6, 30, 8, 8, 6, 3, 6, 3, "LowBitSelfClear", "0800000057C0", "E20854C0", false, false)]
    [CpuBudget(6, 30, 8, 8, 6, 3, 6, 3, "LowBitDeadTemp", "0801000056C0", "E20955C0", true, false)]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "KeepLowBitOperand", "0801000056C0", "0801000056C0", false, false)]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "KeepLowBitFlags", "0800000056C0", "0800000056C0", false, true)]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "KeepOtherBit", "0800000156C0", "0800000156C0", false, false)]
    public void TestLowBitsInTheCarryFlag(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch, bool flags)
        => CheckSequence(target, model, bytes, cycles, shape, input,
            target == M68kCpuTarget.M68020 ? input : expected, scratch,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0);

    [Theory]
    [CpuBudget(20, 64, 22, 15, 20, 7, 20, 7, "HoistedSum", 0xD081, true)]
    [CpuBudget(20, 64, 22, 15, 20, 7, 20, 7, "HoistedAnd", 0xC081, true)]
    [CpuBudget(20, 64, 22, 15, 20, 7, 20, 7, "HoistedOr", 0x8081, true)]
    [CpuBudget(20, 64, 22, 15, 20, 7, 20, 7, "HoistedXor", 0xB380, true)]
    [CpuBudget(24, 66, 24, 15, 24, 7, 24, 7, "HoistWithRead", 0xD081, false)]
    [CpuBudget(26, 66, 26, 15, 26, 8, 26, 8, "HoistWithFlags", 0xD081, false)]
    [CpuBudget(24, 66, 24, 15, 24, 7, 24, 7, "HoistWithEntry", 0xD081, false)]
    [CpuBudget(22, 62, 22, 14, 22, 7, 22, 7, "HoistWithCompare", 0xD081, false)]
    [CpuBudget(24, 66, 24, 15, 24, 7, 24, 7, "HoistWithDifference", 0x9081, false)]
    [CpuBudget(24, 66, 24, 15, 24, 7, 24, 7, "HoistWithSavedInput", 0xD083, false)]
    public void HoistWithoutClobberingTheTestedValue(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int opcode, bool fold)
    {
        const string alternate = "method:hoist:BB1", common = "method:hoist:BB3";
        int dead = shape switch { "HoistWithRead" => 1, "HoistWithSavedInput" => 9, _ => 3 };
        var a = new M68kAssembler();
        EmitSequence(a, shape == "HoistWithCompare" ? "B081" : "08000000");
        a.EmitBranch(M68kCondition.NotEqual, alternate);
        a.Mark("method:hoist:BB2");
        a.EmitWord((ushort)opcode);
        if (shape == "HoistWithFlags") a.EmitWord(0x57C5);
        EmitSequence(a, "7407B182"); // D2 = 7 ^ D0
        a.Mark(common);
        if (shape == "HoistWithEntry") a.Mark("external_suffix");
        a.EmitWord(0xD480); // shared ADD.L D0,D2
        a.SetInstructionEffects(a.Offset, new((ushort)(255 & ~dead), 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alternate);
        a.EmitWord((ushort)opcode);
        a.EmitWord(0x2400);
        a.EmitBranch(M68kCondition.True, common);
        a.Mark("external_stop");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold, deadData: dead);
        if (fold)
            Assert.Contains(a.GetInstructionStream(), i =>
                i.Opcode == (target == M68kCpuTarget.M68020 ? 0x0800 : 0xE208));
    }

    [Theory]
    [CpuBudget(8, 78, 8, 30, 8, 3, 8, 3, "ReturnUnsignedProduct", "3218C2FC07E02001", "3018C0FC07E0", true)]
    [CpuBudget(8, 76, 8, 30, 8, 3, 8, 3, "ReturnSignedProduct", "3218C3FCFF432001", "3018C1FCFF43", true)]
    [CpuBudget(6, 66, 6, 30, 6, 3, 6, 3, "ReturnSignedOperand", "3218C3C32001", "3018C1C3", true)]
    [CpuBudget(10, 82, 10, 31, 10, 4, 10, 4, "ReturnWordMiddleLive", "1218C2FC07E02001", "1218C2FC07E02001", true)]
    [CpuBudget(10, 82, 10, 31, 10, 4, 10, 4, "ReturnWordProductLive", "3218C2FC07E02001", "3218C2FC07E02001", false)]
    public void ReturnProductsOnlyAfterBothInputsAreDefined(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch,
            M68kConditionCodeSet.None, 0);

    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "RegisterProduct", "723F702FC0C1", "203C00000B91", true)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "NegativeConstantProduct", "729D7029C1C1", "203CFFFFF025", true)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ImmediateWordProduct", "702FC0FC003F", "203C00000B91", false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "NegativeImmediateProduct", "7029C1FCFF9D", "203CFFFFF025", false)]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "UnsignedImmediateProduct", "70FFC0FCFFFF", "203CFFFE0001", false)]
    [CpuBudget(8, 74, 8, 29, 8, 4, 8, 4, "UseBothConstants", "723F702FC0C1", "723F702FC0C1", false)]
    [CpuBudget(10, 78, 10, 29, 10, 3, 10, 3, "UncertainUpperProduct", "103C002FC0FC003F", "103C002FC0FC003F", false)]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "WideConstantInputs", "203C1234FFFFC1FC0002", "70FE", false)]
    public void ReplaceWordProductsAtEqualSizeOnlyWithKnownInputs(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool scratch)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);

    [Theory]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "ForwardProductOffset", false, false)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "BackwardProductOffset", true, false)]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "KeepProductAddress", false, true)]
    public void ReadAtFoldedProductDisplacements(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool subtract, bool live)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "723F7004C0C1"); // 63 * 4
        a.EmitWord(subtract ? (ushort)0x93C0 : (ushort)0xD3C0);
        a.EmitWord(0x2011);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, deadBase: !live);
        Assert.Equal(live ? "43E900FC20114E75" : subtract ? "2029FF044E75" : "202900FC4E75",
            Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "InPlaceXor", "22007007B380", "0A000007", "7207B380", true, false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "InPlaceOr", "220070298081", "00000029", "72298081", true, false)]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "InPlaceAnd", "22007083C081", "02000083", "7283C081", true, false)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "InPlaceSign", "22007007B380", "7207B380", "7207B380", true, true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "InPlaceAdd", "22007002D081", "5480", "5480", true, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "InPlaceLongAdd", "2200700BD081", "720BD081", "720BD081", true, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "InPlaceWideAnd", "22007003C081", "7203C081", "7203C081", true, true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "KeepTemporary", "22007007B380", "22007007B380", "22007007B380", false, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "OtherInputFirst", "220074078481", "74078480", "74078480", true, true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "OtherConstantFirst", "74072200B382", "7407B182", "7407B182", true, true)]
    public void ReassignLiteralWithoutOverwritingItsOtherInput(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, string expected020, bool scratch, bool flags)
        => CheckSequence(target, model, bytes, cycles, shape, input,
            target == M68kCpuTarget.M68020 ? expected020 : expected, scratch,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow |
                M68kConditionCodeSet.Extend, flags ? 31 : 19);

    [Theory]
    [CpuBudget(12, 52, 12, 12, 12, 4, 12, 4, "PretestedSeries", true)]
    [CpuBudget(6, 90, 6, 28, 6, 3, 6, 3, "PretestedProduct", true)]
    [CpuBudget(12, 52, 12, 12, 12, 4, 12, 4, "PretestedShort", true)]
    [CpuBudget(22, 756, 22, 141, 22, 103, 22, 103, "PretestedIndex", false)]
    [CpuBudget(22, 756, 22, 141, 22, 103, 22, 103, "PretestedEntry", false)]
    [CpuBudget(22, 720, 22, 134, 22, 98, 22, 98, "PretestedStep", false)]
    [CpuBudget(22, 52, 22, 13, 22, 7, 22, 7, "PretestedZero", false)]
    public void FoldInitialJumpOnlyToTheFirstComparison(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool fold)
    {
        const string body = "method:pretest:BB1", test = "method:pretest:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "72007400"); // initial sum and index
        bool immediate = shape == "PretestedShort";
        if (!immediate) a.EmitWord(shape == "PretestedZero" ? (ushort)0x7800 : (ushort)0x7810);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(body);
        EmitSequence(a, shape == "PretestedProduct" ? "2602C6C0D283" : "2608D682D283");
        if (shape == "PretestedStep") a.Mark(test);
        a.EmitWord(0x5282);
        if (shape != "PretestedStep") a.Mark(test);
        if (shape == "PretestedEntry") a.Mark("external_test");
        if (immediate) EmitSequence(a, "0C420010");
        else a.EmitWord(0xB484);
        a.EmitBranch(M68kCondition.CarrySet, body);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            deadData: shape == "PretestedIndex" ? 24 : 28, keepLiteral: !fold);
        Assert.Equal(fold, !a.GetInstructionStream().Any(op =>
            op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc));
    }

    [Theory]
    [CpuBudget(8, 82, 8, 30, 8, 3, 8, 3, "NarrowWordMarker", false, false)]
    [CpuBudget(10, 86, 10, 31, 10, 4, 10, 4, "NarrowWordEntry", true, false)]
    [CpuBudget(10, 86, 10, 31, 10, 4, 10, 4, "NarrowWordLive", false, true)]
    public void ForwardLongReadThroughRetiredWordLoopMarkers(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool external, bool live)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2218);
        a.Mark("method:product:BB1");
        a.Mark("method:product:BB2");
        if (external) a.Mark("external_entry");
        EmitSequence(a, "3001C0FC07E0");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, !live,
            M68kConditionCodeSet.All, 31, keepLiteral: external || live);
        Assert.Equal(external || live ? "22183001C0FC07E04E75" : "2018C0FC07E04E75",
            Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "EntryXor", false, false)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ExternalXor", true, false)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "EntryXorLive", false, true)]
    public void ReassignArgumentAtPrivateBlockEntry(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool external, bool live)
    {
        var a = new M68kAssembler();
        a.Mark("method:argument");
        a.EmitWord(0x2200);
        a.Mark("method:argument:BB0000");
        if (external) a.Mark("shared_entry");
        EmitSequence(a, "7007B380");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, !live,
            M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Extend,
            19, keepLiteral: external || live);
        string expected = external || live ? "22007007B380" :
            target == M68kCpuTarget.M68020 ? "7207B380" : "0A000007";
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }
    [Theory]
    [CpuBudget(10, 36, 12, 13, 12, 4, 12, 4, "ExtractUpperSeventeen", "4840E39802800001FFFF", "D04042404840D180", 15)]
    [CpuBudget(12, 46, 12, 13, 12, 4, 12, 4, "ShiftKeepExtend", "4840E39802800001FFFF", "4840E39802800001FFFF", 31)]
    [CpuBudget(12, 46, 12, 13, 12, 4, 12, 4, "ShiftKeepMask", "4840E39802800003FFFF", "4840E39802800003FFFF", 15)]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "Shift31Sign", "E080E080E080EE80", "D0809180", 10)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "Shift31Right", "E088E088E088EE88", "D0807000D100", 14)]
    [CpuBudget(8, 38, 8, 12, 8, 4, 8, 4, "Shift31Left", "E188E188E188EF88", "E2087000E290", 14)]
    [CpuBudget(10, 70, 10, 20, 10, 5, 10, 5, "Shift31LeftLiveFlags", "E188E188E188EF88", "E188E188E188EF88", 31)]
    [CpuBudget(10, 66, 10, 13, 10, 5, 10, 5, "Shift31RightLiveFlags", "E088E088E088EE88", "42404840E088EE88", 31)]
    [CpuBudget(10, 66, 8, 13, 8, 4, 8, 4, "Shift31StickyZero", "E080E080E080EE80", "484048C0E080EE80", 14)]
    public void TransferOneBitThroughExtend(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, int flags)
    {
        if (input.StartsWith("4840", StringComparison.Ordinal) && target != M68kCpuTarget.M68000 ||
            (expected is "42404840E088EE88" or "484048C0E080EE80") &&
            target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060) expected = input;
        if (shape == "Shift31LeftLiveFlags" && target == M68kCpuTarget.M68000) expected = "48404240E188EF88";
        if (shape == "Shift31RightLiveFlags" && target == M68kCpuTarget.M68000) expected = "42404840E048EE48";
        if (shape == "Shift31StickyZero") expected = target == M68kCpuTarget.M68000
            ? "4840E040EE4048C0" : "E19849C0EE80";
        var live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow;
        if ((flags & 4) != 0) live |= M68kConditionCodeSet.Zero;
        if ((flags & 1) != 0) live |= M68kConditionCodeSet.Carry;
        if ((flags & 16) != 0) live |= M68kConditionCodeSet.Extend;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, false, live, flags);
    }
    [Theory]
    [CpuBudget(16, 134, 16, 40, 16, 12, 16, 12, "CursorLastLong")]
    [CpuBudget(16, 114, 16, 40, 16, 12, 16, 12, "CursorLastWord")]
    [CpuBudget(16, 114, 16, 40, 16, 12, 16, 12, "CursorLastByte")]
    [CpuBudget(16, 132, 16, 39, 16, 12, 16, 12, "CursorNextLong")]
    [CpuBudget(16, 134, 16, 44, 16, 12, 16, 12, "CursorLastRead")]
    [CpuBudget(18, 116, 18, 40, 18, 13, 18, 13, "CursorFirstWord")]
    [CpuBudget(16, 132, 16, 38, 16, 12, 16, 12, "CursorLiveBasis")]
    [CpuBudget(20, 140, 20, 40, 20, 13, 20, 13, "CursorLiveCursor")]
    [CpuBudget(22, 196, 22, 52, 22, 17, 22, 17, "CursorUseBasis")]
    [CpuBudget(22, 104, 22, 28, 22, 11, 22, 11, "CursorRecount")]
    [CpuBudget(22, 188, 22, 52, 22, 17, 22, 17, "CursorExtraRead")]
    [CpuBudget(20, 140, 20, 40, 20, 13, 20, 13, "CursorSecondEntry")]
    [CpuBudget(20, 136, 20, 40, 20, 13, 20, 13, "CursorOtherWidth")]
    [CpuBudget(24, 148, 24, 42, 24, 14, 24, 14, "CursorCounterUnknown")]
    public void ReadFromFixedCountStreamExit(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string loop = "method:cursor:BB0001";
        int width = shape switch { "CursorLastByte" => 1, "CursorLastWord" or "CursorFirstWord" => 2, _ => 4 };
        int size = width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        if (shape == "CursorCounterUnknown") EmitSequence(a, "220002410003");
        else a.EmitWord(0x7203);
        a.EmitWord(0x2248); // MOVEA.L A0,A1
        a.Mark(loop);
        if (shape == "CursorUseBasis") a.EmitWord(0xD090);
        if (shape == "CursorRecount") a.EmitWord(0x5341);
        if (shape == "CursorExtraRead") a.EmitWord(0x2419);
        if (shape == "CursorSecondEntry") a.Mark("external_cursor");
        a.EmitWord((ushort)(shape == "CursorLastRead" ? 0x2419 : size | 0x2C0));
        a.EmitDbra(1, loop);
        a.EmitWord((ushort)(shape == "CursorOtherWidth" ? 0x3028 : size | 0x28));
        a.EmitWord((ushort)(shape switch { "CursorNextLong" => 16, "CursorFirstWord" => 0, _ => 3 * width }));
        if (shape != "CursorLiveBasis") EmitSequence(a, "307C3000");
        bool fold = shape is "CursorLastLong" or "CursorLastWord" or "CursorLastByte" or
            "CursorNextLong" or "CursorLastRead";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: shape != "CursorLiveCursor", keepLiteral: !fold && shape != "CursorFirstWord");
        // The zero displacement can still disappear on its own.
        if (shape == "CursorFirstWord")
            Assert.Equal("7203224832C051C9FFFC3010307C30004E75", Convert.ToHexString(code));
        if (fold)
        {
            int read = size | (shape == "CursorNextLong" ? 0x10 : 0x20);
            int step = shape == "CursorLastRead" ? 0x2418 : size | 0xC0;
            Assert.Equal($"7203{step:X4}51C9FFFC{read:X4}307C30004E75", Convert.ToHexString(code));
        }
    }
    [Theory]
    [CpuBudget(30, 352, 26, 115, 26, 23, 26, 23, "SquaresPair")]
    [CpuBudget(30, 352, 32, 128, 32, 30, 32, 30, "SquaresKeepFlags")]
    [CpuBudget(30, 352, 32, 128, 32, 30, 32, 30, "SquaresKeepAddress")]
    [CpuBudget(30, 352, 32, 128, 32, 30, 32, 30, "SquaresShared")]
    [CpuBudget(30, 358, 32, 128, 32, 30, 32, 30, "SquaresAdd")]
    [CpuBudget(30, 352, 30, 131, 30, 30, 30, 30, "SquaresSmallProduct")]
    public void ReassignSignedDifferenceAndAccumulator(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool native = target != M68kCpuTarget.M68000 && shape != "SquaresSmallProduct";
        bool fold = native && shape == "SquaresPair";
        var a = new M68kAssembler();
        const string loop = "method:squares:BB0001", end = "method:squares:BB0002";
        EmitSequence(a, "740393C95342");
        a.EmitBranch(M68kCondition.CarrySet, end);
        a.Mark(loop);
        EmitSequence(a, "321848C1");
        if (shape == "SquaresShared") a.Mark("external_square");
        EmitSequence(a, "301848C0");
        a.EmitWord((ushort)(shape == "SquaresAdd" ? 0xD280 : 0x9280));
        EmitSequence(a, native ? "4C011800" : "C3C1");
        a.EmitWord(0xD3C1);
        a.EmitDbra(2, loop);
        a.Mark(end);
        a.EmitWord(0x2009);
        // A word multiply can otherwise discard extensions on its own.
        bool flags = !native || shape == "SquaresKeepFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadBase: shape != "SquaresKeepAddress", keepLiteral: !fold);
        if (fold) Assert.Contains("325892D822094C011800D08151CA", Convert.ToHexString(code));
    }
    [Theory]
    [CpuBudget(8, 32, 8, 10, 8, 4, 8, 4, "UnsignedSeventeen", "E088E088E288", "42404840E248", "42404840E288", "E088E088E288", 31)]
    [CpuBudget(8, 38, 8, 10, 8, 4, 8, 4, "UnsignedTwenty", "E088E088E888", "42404840E848", "42404840E888", "E088E088E888", 31)]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "UnsignedTwentyFour", "E088E088E088", "42404840E048", "42404840E088", "E088E088E088", 31)]
    [CpuBudget(10, 54, 10, 11, 10, 3, 10, 3, "UnsignedTwentyFive", "E088E088E088E288", "EF9802800000007F", "EF9802800000007F", "EF9802800000007F", 14)]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "UnsignedThirty", "E088E088E088EC88", "E598028000000003", "E598028000000003", "E598028000000003", 14)]
    [CpuBudget(10, 54, 10, 13, 10, 5, 10, 5, "UnsignedTwentyFiveCarry", "E088E088E088E288", "42404840E048E248", "42404840E088E288", "E088E088E088E288", 31)]
    [CpuBudget(10, 64, 10, 13, 10, 5, 10, 5, "UnsignedThirtyExtend", "E088E088E088EC88", "42404840E048EC48", "42404840E088EC88", "E088E088E088EC88", 30)]
    [CpuBudget(8, 32, 8, 11, 8, 4, 8, 4, "SignedSeventeen", "E080E080E280", "4840E24048C0", "484048C0E280", "E080E080E280", 30)]
    [CpuBudget(8, 38, 8, 11, 8, 4, 8, 4, "SignedTwenty", "E080E080E880", "4840E84048C0", "484048C0E880", "E080E080E880", 30)]
    [CpuBudget(8, 46, 6, 10, 6, 3, 6, 3, "SignedTwentyFour", "E080E080E080", "4840E04048C0", "E19849C0", "E19849C0", 14)]
    [CpuBudget(8, 48, 8, 11, 8, 4, 8, 4, "SignedTwentyFourCarry", "E080E080E080", "484048C0E080", "484048C0E080", "E080E080E080", 31)]
    [CpuBudget(8, 46, 8, 11, 8, 4, 8, 4, "SignedTwentyFourExtend", "E080E080E080", "4840E04048C0", "484048C0E080", "E080E080E080", 30)]
    [CpuBudget(10, 54, 8, 13, 8, 4, 8, 4, "SignedTwentyFive", "E080E080E080E280", "4840E040E24048C0", "E19849C0E280", "E19849C0E280", 30)]
    [CpuBudget(10, 66, 8, 13, 8, 4, 8, 4, "SignedTwentyNineCarry", "E080E080E080EA80", "484048C0E080EA80", "E19849C0EA80", "E19849C0EA80", 31)]
    [CpuBudget(8, 38, 8, 16, 8, 4, 8, 4, "LeftTwenty", "E188E188E988", "E94848404240", "E188E188E988", "E188E188E988", 18)]
    [CpuBudget(8, 40, 8, 16, 8, 4, 8, 4, "LeftTwentyZero", "E188E188E988", "48404240E988", "E188E188E988", "E188E188E988", 4)]
    [CpuBudget(8, 40, 8, 16, 8, 4, 8, 4, "LeftTwentyNegative", "E188E188E988", "48404240E988", "E188E188E988", "E188E188E988", 8)]
    [CpuBudget(8, 40, 8, 16, 8, 4, 8, 4, "LeftTwentyCarry", "E188E188E988", "48404240E988", "E188E188E988", "E188E188E988", 1)]
    [CpuBudget(10, 54, 10, 11, 10, 3, 10, 3, "LeftTwentyFive", "E188E188E188E388", "EE980280FE000000", "EE980280FE000000", "EE980280FE000000", 14)]
    [CpuBudget(10, 46, 10, 11, 10, 3, 10, 3, "LeftTwentyNine", "E188E188E188EB88", "E6980280E0000000", "E6980280E0000000", "E6980280E0000000", 14)]
    [CpuBudget(10, 62, 10, 20, 10, 5, 10, 5, "LeftTwentyNineExtend", "E188E188E188EB88", "E148EB4848404240", "E188E188E188EB88", "E188E188E188EB88", 18)]
    [CpuBudget(8, 48, 8, 11, 8, 4, 8, 4, "NoMixedHalf", "E080E080E089", "484048C0E089", "484048C0E089", "E080E080E089", 31)]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "UnsignedExchange", "42404840EA88", "42404840EA48", "42404840EA88", "42404840EA88", 31)]
    [CpuBudget(8, 40, 8, 11, 8, 4, 8, 4, "SignedExchange", "484048C0EA80", "4840EA4048C0", "484048C0EA80", "484048C0EA80", 30)]
    [CpuBudget(8, 40, 8, 11, 8, 4, 8, 4, "LeftExchange", "48404240EB88", "EB4848404240", "48404240EB88", "48404240EB88", 18)]
    public void ShiftLongInChunks(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string originalCpu, string secondCpu,
        string laterCpus, int flags)
    {
        string expected = target switch
        {
            M68kCpuTarget.M68000 => originalCpu,
            M68kCpuTarget.M68020 => secondCpu,
            _ => laterCpus
        };
        var live = M68kConditionCodeSet.None;
        if ((flags & 1) != 0) live |= M68kConditionCodeSet.Carry;
        if ((flags & 2) != 0) live |= M68kConditionCodeSet.Overflow;
        if ((flags & 4) != 0) live |= M68kConditionCodeSet.Zero;
        if ((flags & 8) != 0) live |= M68kConditionCodeSet.Negative;
        if ((flags & 16) != 0) live |= M68kConditionCodeSet.Extend;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, false, live, flags);
    }

    [Theory]
    [CpuBudget(10, 48, 10, 10, 10, 4, 10, 4, "SameObject", "43D022802341000445D0", "45D0248025410004")]
    [CpuBudget(14, 48, 14, 13, 14, 5, 14, 5, "UpdatedWordField", "43E800043611D6403343000445E80004", "45E800043612D64035430004")]
    [CpuBudget(16, 72, 16, 15, 16, 6, 16, 6, "UpdatedLongField", "43D72411202F0004D0832340000441D7", "41D72410202F0004D08321400004")]
    [CpuBudget(12, 52, 12, 12, 12, 4, 12, 4, "FrameArgument", "43EF000424112340000441EF0004", "41EF0004241021400004")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "RepeatedArgument", "43D02280241143D0", "43D022802411")]
    [CpuBudget(16, 60, 16, 13, 16, 5, 16, 5, "OtherField", "43E8000422802341000445E80008", "43E8000422802341000445E80008")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "LiveObject", "43D0228045D0", "43D0228045D0")]
    [CpuBudget(14, 60, 14, 12, 14, 6, 14, 6, "ObjectModified", "43D0228023410004548845D0", "43D0228023410004548845D0")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "PostIncrementObject", "43D022C045D0", "43D022C045D0")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "ArgumentObserved", "43D0228A2341000445D0", "43D0228A2341000445D0")]
    [CpuBudget(14, 56, 14, 12, 14, 6, 14, 6, "KeepArgument", "43D0240A22802341000445D0", "43D0240A22802341000445D0")]
    [CpuBudget(16, 64, 16, 13, 16, 7, 16, 7, "ArgumentDefined", "43D0548A240A22802341000445D0", "43D0548A240A22802341000445D0")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "UseAddressAsData", "43D02409228045D0", "43D02409228045D0")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "OtherObjectEntry", "43D022802341000445D0", "43D022802341000445D0")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "ObjectReentry", "43D022802341000445D0", "43D022802341000445D0")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "UnrelatedObject", "43D022802341000445D7", "43D022802341000445D7")]
    public void ShareObjectAddress(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        if (shape == "OtherObjectEntry") a.AddGeneratedBranchLabel("external_reader", 2);
        if (shape == "ObjectReentry") a.AddGeneratedBranchLabel("external_lea", a.Offset - 2);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: shape != "LiveObject", keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 48, 6, 8, 6, 3, 6, 3, "ScratchRight10", "E088E488", "720AE2A8", "720AE2A8", "E088E488", true)]
    [CpuBudget(6, 54, 6, 9, 6, 3, 6, 3, "ScratchLeft13", "E188EB88", "720DE3A8", "720DE3A8", "E188EB88", true)]
    [CpuBudget(6, 56, 6, 8, 6, 3, 6, 3, "ScratchSigned14", "E080EC80", "720EE2A0", "720EE2A0", "E080EC80", true)]
    [CpuBudget(6, 64, 6, 9, 6, 3, 6, 3, "ScratchLeft16", "E188E188", "E188E188", "7210E3A8", "E188E188", true)]
    [CpuBudget(8, 38, 6, 8, 6, 3, 6, 3, "ScratchRight20", "E088E088E888", "42404840E848", "7214E2A8", "7214E2A8", true)]
    [CpuBudget(8, 40, 6, 9, 6, 3, 6, 3, "ScratchLeft20", "E188E188E988", "48404240E988", "7214E3A8", "7214E3A8", true)]
    [CpuBudget(8, 40, 6, 8, 6, 3, 6, 3, "ScratchSigned20", "E080E080E880", "484048C0E880", "7214E2A0", "7214E2A0", true)]
    [CpuBudget(10, 60, 6, 8, 6, 3, 6, 3, "ScratchRight29", "E088E088E088EA88", "42404840720DE268", "721DE2A8", "721DE2A8", true)]
    [CpuBudget(10, 62, 6, 9, 6, 3, 6, 3, "ScratchLeft29", "E188E188E188EB88", "48404240720DE3A8", "721DE3A8", "721DE3A8", true)]
    [CpuBudget(10, 58, 6, 8, 6, 3, 6, 3, "ScratchSigned27", "E080E080E080E680", "484048C0720BE2A0", "721BE2A0", "721BE2A0", true)]
    [CpuBudget(8, 48, 6, 8, 6, 3, 6, 3, "ScratchSigned24", "E080E080E080", "484048C0E080", "7218E2A0", "7218E2A0", true)]
    [CpuBudget(10, 66, 6, 8, 6, 3, 6, 3, "ScratchSigned31", "E080E080E080EE80", "484048C0720FE2A0", "721FE2A0", "721FE2A0", true)]
    [CpuBudget(10, 64, 6, 8, 6, 3, 6, 3, "ScratchRight31", "E088E088E088EE88", "42404840720FE268", "721FE2A8", "721FE2A8", true)]
    [CpuBudget(10, 66, 6, 9, 6, 3, 6, 3, "ScratchLeft31", "E188E188E188EF88", "48404240720FE3A8", "721FE3A8", "721FE3A8", true)]
    [CpuBudget(10, 36, 6, 8, 6, 3, 6, 3, "LoadedRight17", "7211E088E088E288", "721142404840E248", "7211E2A8", "7211E2A8", false)]
    [CpuBudget(10, 42, 6, 8, 6, 3, 6, 3, "LoadedSigned19", "7213E080E080E680", "7213484048C0E680", "7213E2A0", "7213E2A0", false)]
    [CpuBudget(10, 50, 6, 9, 6, 3, 6, 3, "LoadedLeft23", "7217E188E188EF88", "721748404240EF88", "7217E3A8", "7217E3A8", false)]
    [CpuBudget(6, 48, 6, 12, 6, 3, 6, 3, "ScratchAslOverflow", "E180E380", "E180D080", "E180E380", "E180E380", true)]
    [CpuBudget(6, 46, 6, 8, 6, 3, 6, 3, "ScratchWordRight10", "E048E448", "720AE268", "E048E448", "E048E448", true)]
    [CpuBudget(6, 50, 6, 8, 6, 3, 6, 3, "ScratchWordSigned12", "E040E840", "720CE260", "720CE260", "E040E840", true)]
    [CpuBudget(6, 56, 6, 9, 6, 3, 6, 3, "ScratchWordLeft15", "E148EF48", "720FE368", "720FE368", "E148EF48", true)]
    [CpuBudget(6, 58, 6, 9, 6, 3, 6, 3, "ScratchWordLeft16", "E148E148", "7210E368", "7210E368", "E148E148", true)]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ScratchWordRight16", "E048E048", "7210E268", "E048E048", "E048E048", true)]
    [CpuBudget(6, 54, 6, 9, 6, 3, 6, 3, "ScratchRol13", "E198EB98", "720DE3B8", "720DE3B8", "E198EB98", true)]
    [CpuBudget(6, 60, 6, 9, 6, 3, 6, 3, "ScratchRor16", "E098E098", "7210E2B8", "7210E2B8", "E098E098", true)]
    [CpuBudget(6, 62, 6, 12, 6, 3, 6, 3, "ScratchAsl15", "E180EF80", "E180EF80", "E180EF80", "E180EF80", true)]
    [CpuBudget(12, 70, 6, 8, 6, 3, 6, 3, "LoadedRight31", "721FE088E088E088EE88", "721F42404840E048EE48", "721FE2A8", "721FE2A8", false)]
    [CpuBudget(12, 74, 6, 8, 6, 3, 6, 3, "LoadedSigned31", "721FE080E080E080EE80", "721F484048C0E080EE80", "721FE2A0", "721FE2A0", false)]
    [CpuBudget(6, 46, 6, 8, 6, 3, 6, 3, "LoadedWordRight10", "720AE048E448", "720AE268", "720AE268", "720AE268", false)]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "LoadedWordRight16", "7210E048E048", "7210E268", "7210E268", "7210E268", false)]
    public void ShiftWithAvailableCount(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string originalCpu, string secondCpu,
        string laterCpus, bool scratch)
    {
        string expected = target switch
        {
            M68kCpuTarget.M68000 => originalCpu,
            M68kCpuTarget.M68020 => secondCpu,
            _ => laterCpus
        };
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch);
    }

    [Theory]
    [CpuBudget(14, 196, 14, 53, 14, 21, 14, 21, "ShiftedByteStore", 0xE680, 0x10C0, "")]
    [CpuBudget(14, 188, 14, 53, 14, 21, 14, 21, "ShiftedWordStore", 0xE488, 0x30C0, "")]
    [CpuBudget(14, 204, 14, 53, 14, 21, 14, 21, "ShiftedLongStore", 0xE480, 0x20C0, "")]
    [CpuBudget(18, 212, 18, 55, 18, 23, 18, 23, "ShiftedLiveCount", 0xE480, 0x20C0, "scratch")]
    [CpuBudget(18, 212, 18, 55, 18, 23, 18, 23, "ShiftedLiveBase", 0xE480, 0x20C0, "base")]
    [CpuBudget(18, 212, 18, 55, 18, 23, 18, 23, "ShiftedLiveFlags", 0xE480, 0x20C0, "flags")]
    [CpuBudget(20, 244, 20, 59, 20, 27, 20, 27, "ShiftedLiveValue", 0xE480, 0x20C0, "value")]
    [CpuBudget(18, 212, 18, 55, 18, 23, 18, 23, "ShiftedStoreEntry", 0xE480, 0x20C0, "entry")]
    [CpuBudget(18, 212, 18, 55, 18, 23, 18, 23, "ShiftedVariable", 0xE4A0, 0x20C0, "variable")]
    public void ShiftACopyOfTheRunningSum(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int shift, int store, string guard)
    {
        const string loop = "method:mean:BB1";
        var a = new M68kAssembler();
        a.EmitWord(0x2240); // MOVEA.L D0,A1
        a.Mark(loop);
        a.EmitWord(0xD3C2); // ADDA.L D2,A1
        a.EmitWord(0x2009);
        a.EmitWord((ushort)shift);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord((ushort)store);
        if (guard == "value") a.EmitWord(0xDA80); // ADD.L D0,D5
        a.EmitDbra(3, loop);
        a.EmitWord(0x2009); // return the full sum
        bool flags = guard == "flags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, guard != "scratch",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            deadBase: guard != "base", keepLiteral: guard != "");
        if (guard == "")
            Assert.Equal($"D0822200{shift + 1:X4}{store + 1:X4}51CBFFF64E75", Convert.ToHexString(code));
        M68kBudgetChecks.AssertStackFree(a);
    }

    [Theory]
    [CpuBudget(16, 108, 16, 35, 16, 11, 16, 11, "ReusedBaseAddress", 0x2250)]
    [CpuBudget(16, 108, 16, 35, 16, 11, 16, 11, "ReusedBaseData", 0x2A10)]
    [CpuBudget(16, 104, 16, 35, 16, 11, 16, 11, "ReusedBaseWord", 0x3A10)]
    public void LoadCursorAcrossTemporaryBase(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int read)
    {
        const string loop = "method:base:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, "24383040307C3080"); // D2 = pointer, A0 = temporary base
        a.EmitWord((ushort)read);
        a.EmitWord(0x2042); // MOVEA.L D2,A0
        a.Mark(loop);
        if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(loop);
        a.EmitWord(0xD840);
        a.EmitDbra(3, loop);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadData: 4);
        Assert.StartsWith($"20783040{read + 0x28:X4}3080", Convert.ToHexString(code), StringComparison.Ordinal);
        Assert.Equal(8, a.Labels[loop]);
        M68kBudgetChecks.AssertStackFree(a);
    }

    [Theory]
    [InlineData("cursor", "207900003080", 37)]
    [InlineData("entry", "307C30802250", 38)]
    [InlineData("data", "343900003080", 36)]
    [InlineData("result", "227900003080", 37)]
    public void CannotReuseInterferingPointerBase(string guard, string read, int cycles)
    {
        const string loop = "method:protected:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, "24383040307C3080");
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(guard switch
        {
            "cursor" => (ushort)0x2050, // A0 overwritten by the read
            "data" => (ushort)0x3410,   // D2 receives the low word
            _ => (ushort)0x2250
        });
        a.EmitWord(0x2042);
        a.Mark(loop);
        a.RequestLongAlignment(loop);
        a.EmitWord(0xD840);
        a.EmitDbra(3, loop);
        // Keep the initial load into D2 and the final transfer into A0.
        // An external entry at the read blocks the absolute addressing mode.
        var code = CheckRegisterSequence(a, M68kCpuTarget.M68020, M68kCpuModel.M68020, 20, cycles, "base-" + guard, false,
            M68kConditionCodeSet.All, 31, sameSize: guard != "entry", keepLiteral: guard == "entry",
            deadData: guard == "result" ? 0 : 4);
        Assert.Equal($"24383040{read}2042D84051CBFFFC4E75", Convert.ToHexString(code));
        Assert.Equal(12, a.Labels[loop]);
        M68kBudgetChecks.AssertStackFree(a);
    }

    [Theory]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "ReturnPairAdd", "D280D682B7812001", "D081D682B780")]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "ReturnPairAnd", "C280D682B7812001", "C081D682B780")]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "ReturnPairOr", "8280D682B7812001", "8081D682B780")]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "ReturnPairXor", "B181D682D2832001", "B380D682D083")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "ReturnPairLive", "D280D680B7812001", "D280D680B7812001")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "ReturnPairSubtract", "9280D682B7812001", "9280D682B7812001")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "ReturnPairUpper", "D240D682B7812001", "D240D682B7812001")]
    public void StartReturnRegisterExchangeWithLiveInputs(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, true, M68kConditionCodeSet.Extend, 16);

    private static M68kAssembler CappedLoop(int cap, string guard)
    {
        const string test = "method:capped:BB1", step = "method:capped:BB2", done = "method:capped:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "02800000000F7600"); // length 0..15, index zero
        if (cap <= 127) a.EmitWord((ushort)(0x7200 | cap));
        else { a.EmitWord(0x223C); a.EmitLong((uint)cap); }
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(step);
        a.EmitWord(0x5283);
        a.Mark(test);
        a.EmitWord(0xB680);
        a.EmitBranch(M68kCondition.CarryClear, done);
        a.EmitWord(0xB681);
        a.EmitBranch(guard == "signed" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, step);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(guard switch
        {
            "index" => (ushort)0xD883,
            "read" => (ushort)0xD890,
            "carry" => (ushort)0xD982,
            "length" => (ushort)0xD880,
            _ => (ushort)0xD882
        });
        if (guard == "pair") a.EmitWord(0xB985);
        a.EmitBranch(M68kCondition.True, step);
        a.Mark(done);
        return a;
    }

    [Theory]
    [CpuBudget(18, 70, 18, 17, 20, 7, 20, 7, "CappedOne", 1, "")]
    [CpuBudget(18, 226, 18, 59, 20, 25, 20, 25, "CappedSeven", 7, "")]
    [CpuBudget(20, 282, 20, 66, 22, 32, 22, 32, "CappedPair", 7, "pair")]
    [CpuBudget(18, 432, 18, 112, 20, 49, 20, 49, "CappedFull", 65536, "")]
    [CpuBudget(20, 436, 20, 113, 22, 49, 22, 49, "CappedWide", 129, "")]
    public void StopUpdatingAtEitherLimit(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int cap, string guard)
    {
        var a = CappedLoop(cap, guard);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.None, 0, deadData: 9);
        Assert.Contains("538057C9", Convert.ToHexString(code), StringComparison.Ordinal);
        M68kBudgetChecks.AssertStackFree(a);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("large")]
    [InlineData("read")]
    [InlineData("index")]
    [InlineData("entry")]
    [InlineData("carry")]
    [InlineData("length")]
    [InlineData("signed")]
    [InlineData("live")]
    [InlineData("flags")]
    public void OnlyPrivateUnsignedReductionsMayStopEarly(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = CappedLoop(guard == "zero" ? 0 : guard == "large" ? 65537 : 7, guard);
            a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live" ? 255 : 244), 0, 255, 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), x => (x.Opcode & 0xFFF8) == 0x57C8);
        }
    }

    [Theory]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "RepeatedAddOne", 0xD480, 1, "")]
    [CpuBudget(10, 460, 10, 89, 10, 4, 10, 4, "RepeatedAddMany", 0xD480, 17, "")]
    [CpuBudget(10, 148, 10, 29, 10, 4, 10, 4, "RepeatedAddInput", 0xD480, 5, "input")]
    [CpuBudget(10, 226, 10, 44, 10, 4, 10, 4, "RepeatedSubtract", 0x9480, 8, "")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "RepeatedAnd", 0xC480, 5, "")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RepeatedOr", 0x8440, 3, "")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RepeatedByte", 0xC400, 4, "word")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RepeatedWord", 0x8440, 2, "word")]
    [CpuBudget(10, 148, 10, 29, 10, 17, 10, 17, "RepeatedCountLive", 0xD480, 5, "count")]
    [CpuBudget(10, 148, 10, 29, 10, 17, 10, 17, "RepeatedCarry", 0xD480, 5, "flags")]
    [CpuBudget(10, 148, 10, 29, 10, 17, 10, 17, "RepeatedEntry", 0xD480, 5, "entry")]
    [CpuBudget(10, 128, 10, 29, 10, 17, 10, 17, "RepeatedNarrow", 0xD440, 5, "")]
    public void ReplacePrivateRepeatedRegisterUpdate(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int update, int trips, string guard)
    {
        const string loop = "method:repeated:BB1";
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x7600 | (guard == "word" ? trips - 1 : trips)));
        a.Mark(loop);
        a.EmitWord((ushort)update);
        if (guard == "word") a.EmitDbra(3, loop);
        else
        {
            if (guard == "entry") a.Mark("external_entry");
            a.EmitWord(0x5383);
            a.EmitBranch(M68kCondition.NotEqual, loop);
        }
        bool flags = guard is "flags" or "word";
        bool product = target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 &&
            update is 0xD480 or 0x9480 && guard is "" or "input";
        bool logical = update >> 12 is 8 or 12;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            sameSize: product, keepLiteral: !product && !logical,
            deadData: guard == "count" ? 1 : guard == "input" ? 8 : 9);
        if (product)
            Assert.Contains(guard == "input" ? "4C003800" : "4C030800", Convert.ToHexString(code));
        if (logical)
            Assert.DoesNotContain(a.GetInstructionStream(), x => x.Kind is M68kInstructionKind.Dbcc
                or M68kInstructionKind.ConditionalBranch);
        M68kBudgetChecks.AssertStackFree(a);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "LiveInputAddress", "2200D3C1", "D3C0", false)]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "LiveInputStore", "220030C1D481", "30C0D480", true)]
    [CpuBudget(8, 40, 8, 7, 8, 4, 8, 4, "LiveInputMultiple", "2200D3C1D481B783", "D3C0D480B783", true)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "LiveInputWrite", "22005281D481", "22005281D481", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LiveInputFlags", "2200D3C1", "2200D3C1", true)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "ReturnThroughInput", "22002A09BB8152862001", "2A09BB805286", false)]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, "ReturnThroughFlags", "22002A09BB8152862001", "22002A09BB8152862001", true)]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "ReturnOverRead", "2200C282D680B7812001", "2200C082D681B780", false)]
    public void CoalesceReadOnlyUsesAndCopyBack(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected, bool flags)
        => CheckSequence(target, model, bytes, cycles, shape, input, expected, true,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16);

    private static M68kAssembler AdvancingArgument(uint count, bool signed, string guard)
    {
        const string test = "method:arg:BB1", exit = "method:arg:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x2A00); // MOVE.L D0,D5
        a.EmitWord(0x0A84);
        a.EmitLong(0xA5550004 ^ count); // full-width count in D4
        EmitSequence(a, "7C007400");
        a.Mark(test);
        a.EmitWord(0xB484);
        a.EmitBranch(signed ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        a.EmitWord(0x2005);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(0xD082);
        if (guard != "unknown")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                (ushort)(guard == "argument" ? 33 : 1), (ushort)(guard == "clobber" ? 35 : 3),
                0xFC, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr("method:sample");
        a.EmitWord((ushort)(guard == "use" ? 0xDC82 : 0xDC80));
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(exit);
        a.EmitBranch(M68kCondition.True, "method:arg:BB3");
        a.Mark("method:sample");
        EmitSequence(a, "56804E75");
        a.Mark("method:arg:BB3");
        return a;
    }

    [Theory]
    [CpuBudget(32, 370, 32, 75, 32, 38, 32, 38, "ArgumentLoop", 4, false)]
    [CpuBudget(32, 54, 32, 13, 32, 6, 32, 6, "ArgumentEmpty", 0, false)]
    [CpuBudget(32, 54, 32, 13, 32, 6, 32, 6, "ArgumentNegative", int.MinValue, true)]
    [CpuBudget(32, 610, 32, 123, 32, 62, 32, 62, "ArgumentSigned", 7, true)]
    public void AdvanceScalarCallArgument(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int count, bool signed)
    {
        var a = AdvancingArgument(unchecked((uint)count), signed, "");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None,
            0, deadData: 0x34);
        var ops = a.GetInstructionStream();
        Assert.Contains(ops, x => x.Opcode == 0x5285);
        Assert.Contains(ops, x => x.Opcode == 0x5384);
        Assert.Single(ops.Where(x => x.Kind == M68kInstructionKind.Call));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("argument")]
    [InlineData("entry")]
    [InlineData("clobber")]
    [InlineData("use")]
    [InlineData("visible")]
    [InlineData("flags")]
    public void CallLoopMustOwnTheAdvancingArgument(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = AdvancingArgument(5, false, guard);
            a.SetInstructionEffects(a.Offset, new((ushort)(guard == "visible" ? 0xFF : 0xCB), 0, 255, 128,
                guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.DoesNotContain(a.GetInstructionStream(), x => x.Opcode == 0x5285);
        }
    }


    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "InplaceByteMask", "000000FFC081", "0280000000FF")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "InplaceMask", "23458ABCC081", "028023458ABC")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ArgumentLongOr", "23458ABC8081", "008023458ABC")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ArgumentLongXor", "23458ABCB380", "0A8023458ABC")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ArgumentLongAdd", "23458ABCD081", "068023458ABC")]
    public void FuseLongArgumentLiteral(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string suffix, string expected)
    {
        if (target == M68kCpuTarget.M68000 && shape == "InplaceByteMask") expected = "720012002001";
        CheckSequence(target, model, bytes, cycles, shape, "2200203C" + suffix, expected, true);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "FirstBlockUpdate", "56812001", "5680", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "FirstBlockXor", "B5812001", "B580", true)]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "FirstBlockVisible", "56812001", "56802200", false)]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "FirstBlockLiteral", "203C23458ABCD081", "068023458ABC", true)]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "LiveLiteralInput", "203C23458ABCD081", "2200203C23458ABCD081", false)]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "IndependentEntry", "203C23458ABCD081", "2200203C23458ABCD081", true)]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "IndependentCopy", "56812001", "220056812001", true)]
    public void PreserveRegisterArgumentBoundaries(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string suffix, string expected, bool scratch)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2200);
        a.Mark(shape.StartsWith("Independent", StringComparison.Ordinal) ? "external_entry" : "method:entry:BB0");
        EmitSequence(a, suffix);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch,
            M68kConditionCodeSet.Extend, 16, keepLiteral: expected == "2200" + suffix);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(16, 44, 16, 11, 16, 7, 16, 7, "PairedSeeds", "220070017A02307C000378047C0026012405",
        "260070017402307C000378047C00")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "InputSeed", "220070012601", "26007001")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "PreheaderConstant", "720478032601", "76047803")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "UsedDestination", "2200D0832601", "2200D0832601")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "OtherSeedInput", "2200D0812601", "2200D0812601")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SeedReturned", "220070012601", "220070012601")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "CopiedFlags", "220070012601", "220070012601")]
    public void AssignPreheaderValuesDirectly(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input);
        bool flags = shape == "CopiedFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "SeedReturned",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            deadData: shape == "PairedSeeds" ? 32 : 0, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SeparatedSum", "7200B580D081", false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SeparatedDifference", "7200B5809081", false)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SeparatedAnd", "72FFB580C081", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SeparatedOr", "7200B5808081", true)]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "SeparatedXor", "7200B580B380", true)]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityCarry", "7200B580D081", true)]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "IdentityTouched", "7200B380D081", false)]
    public void RemovePreservedIdentity(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, bool extend)
        => CheckSequence(target, model, bytes, cycles, shape, input,
            shape switch
            {
                "IdentityTouched" => "",
                "IdentityCarry" => input,
                _ => "B580"
            }, true,
            extend ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, extend ? 16 : 0);

    [Theory]
    [CpuBudget(10, 66, 10, 14, 10, 5, 10, 5, "PreservedIdentity", "")]
    [CpuBudget(14, 78, 14, 16, 14, 7, 14, 7, "ArgumentIdentity", "input")]
    [CpuBudget(14, 78, 14, 16, 14, 7, 14, 7, "ClobberedIdentity", "output")]
    [CpuBudget(12, 70, 12, 15, 12, 6, 12, 6, "ExportedIdentity", "visible")]
    [CpuBudget(14, 78, 14, 16, 14, 7, 14, 7, "OpaqueIdentity", "unknown")]
    [CpuBudget(14, 78, 14, 16, 14, 7, 14, 7, "EnteredIdentity", "entry")]
    public void OnlyElideIdentityAcrossPreservingCall(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string guard)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "7600B580");
        if (guard != "unknown")
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                (ushort)(guard == "input" ? 9 : 1), (ushort)(guard == "output" ? 11 : 3),
                0xFC, 3, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr("method:sample");
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(0xD083);
        a.EmitBranch(M68kCondition.True, "method:entry:BB1");
        a.Mark("method:sample");
        // Make the helper honor its declared D3 use or clobber.
        if (guard == "input") a.EmitWord(0xD083);
        if (guard == "output") a.EmitWord(0x7605);
        EmitSequence(a, "56804E75");
        a.Mark("method:entry:BB1");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            deadData: guard == "visible" ? 0 : 8);
        var ops = a.GetInstructionStream();
        // Keeping D3 visible at the return requires the seed, but
        // the addition itself is still an identity on the caller path.
        Assert.Equal(guard is "input" or "output" or "unknown" or "entry", ops.Any(x => x.Opcode == 0xD083));
        if (guard == "visible") Assert.Contains(ops, x => x.Opcode == 0x7600);
        Assert.Single(ops.Where(x => x.Kind == M68kInstructionKind.Call));
    }

    [Theory]
    [CpuBudget(14, 62, 14, 15, 14, 5, 14, 5, "IndexedCount", "52B11000", true)]
    [CpuBudget(14, 54, 14, 14, 14, 5, 14, 5, "IndexedDecrement", "53711000", true)]
    [CpuBudget(16, 66, 16, 16, 16, 6, 16, 6, "LongIndex", "52B11800", false)]
    [CpuBudget(18, 70, 18, 17, 18, 7, 18, 7, "ExposedIndex", "52B110002601", false)]
    public void ReassignPointerBeforeIndexedUpdate(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string update, bool fold)
    {
        const string copy = "22082241", index = "12180241007E";
        CheckSequence(target, model, bytes, cycles, shape, copy + index + update,
            (fold ? "2248" : copy) + index + update, true);
    }

    [Theory]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "GuardedMask", "")]
    [CpuBudget(14, 56, 14, 12, 14, 6, 14, 6, "GuardedAddressLive", "address")]
    [CpuBudget(14, 56, 14, 12, 14, 6, 14, 6, "GuardedDataLive", "data")]
    [CpuBudget(14, 56, 14, 12, 14, 6, 14, 6, "GuardedMaskEntry", "entry")]
    [CpuBudget(16, 60, 16, 14, 16, 7, 16, 7, "GuardedMaskFlags", "flags")]
    public void MaskTransferCanBypassAnEmptyLoop(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string guard)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2278);
        a.EmitWord(0x3040); // MOVEA.L $3040.W,A1
        a.EmitWord(0x5340);
        a.EmitBranch(M68kCondition.CarrySet, "method:mask:BB2");
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(0x2209);
        if (guard == "flags") a.EmitWord(0x57C3);
        a.EmitWord(0xC481);
        a.Mark("method:mask:BB2");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, guard != "data",
            M68kConditionCodeSet.None, 0, deadBase: guard != "address", keepLiteral: guard != "");
        Assert.Equal(guard == "" ? "2238" : "2278", Convert.ToHexString(code.AsSpan(0, 2)));
    }

    private static M68kAssembler StoredPrefix(string variation)
    {
        const string body = "method:prefix:BB1", end = "method:prefix:BB2";
        var a = new M68kAssembler();
        bool bytes = variation is "byte" or "sub" or "scratch" or "flags" or "entry" or "base";
        EmitSequence(a, "2400028200000007"); // D2 = input & 7
        EmitSequence(a, variation == "zero" ? "93C9" : "227830C0");
        a.EmitWord(0x5342);
        a.EmitBranch(M68kCondition.CarrySet, end);
        a.EmitWord(0x7000);
        a.Mark(body);
        a.EmitWord((ushort)(bytes ? 0x1010 : 0x3010));
        a.EmitWord((ushort)(variation == "sub" ? 0x93C0 : 0xD3C0));
        if (variation == "entry") a.Mark("external_entry");
        EmitSequence(a, bytes ? "220910C1" : variation == "long" ? "20C9" : "30C9");
        a.EmitDbra(2, body);
        a.Mark(end);
        a.EmitWord(0x2009);
        return a;
    }

    [Theory]
    [CpuBudget(26, 302, 26, 91, 30, 35, 30, 35, "FusedBytePrefix", "byte")]
    [CpuBudget(26, 302, 26, 91, 30, 35, 30, 35, "FusedSubPrefix", "sub")]
    [CpuBudget(26, 302, 26, 91, 30, 35, 30, 35, "FusedWordPrefix", "word")]
    [CpuBudget(26, 330, 26, 91, 30, 35, 30, 35, "FusedLongPrefix", "long")]
    [CpuBudget(24, 290, 24, 89, 28, 35, 28, 35, "FusedZeroPrefix", "zero")]
    public void RetainFullPrefixAcrossNarrowStores(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string variation)
    {
        var a = StoredPrefix(variation);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.None, 0, deadBase: true);
        var ops = a.GetInstructionStream();
        Assert.DoesNotContain(ops, x => x.Opcode == 0x2009 || x.Opcode == 0x2209);
        Assert.Contains(ops, x => x.Opcode == (variation == "sub" ? 0x9081 : 0xD081));
    }

    [Theory]
    [InlineData("scratch")]
    [InlineData("flags")]
    [InlineData("entry")]
    [InlineData("base")]
    public void StoredPrefixKeepsVisibleRegistersAndFlags(string variation)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = StoredPrefix(variation);
            a.SetInstructionEffects(a.Offset, new((ushort)(variation == "scratch" ? 255 : 253), 0,
                (ushort)(variation == "base" ? 127 : 125), 128,
                variation == "flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Contains(a.GetInstructionStream(), x => x.Opcode == 0x2009);
        }
    }

    [Theory]
    [CpuBudget(10, 42, 10, 10, 12, 3, 12, 3, "SharedStoreByte", 0x1381, 0x1800)]
    [CpuBudget(10, 42, 10, 10, 12, 3, 12, 3, "SharedStoreWord", 0x3381, 0x1000)]
    [CpuBudget(10, 46, 10, 10, 12, 3, 12, 3, "SharedStoreLong", 0x2381, 0x1000)]
    public void StoreValueAndIndexUseTheSameOriginalInput(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int opcode, int extension)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "02800000003E2200");
        a.EmitWord((ushort)opcode);
        a.EmitWord((ushort)extension);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.All, 31);
        Assert.Contains(a.GetInstructionStream(), op => op.Opcode == (opcode & ~7) &&
            op.ExtensionWord == (extension & 0xFFF));
    }
    [Theory]
    [CpuBudget(22, 1084, 22, 331, 22, 125, 22, 125, "IndexedPositive")]
    [CpuBudget(18, 1076, 18, 329, 18, 124, 18, 124, "IndexedZero")]
    [CpuBudget(22, 1084, 22, 331, 22, 125, 22, 125, "IndexedNegative")]
    [CpuBudget(20, 118, 20, 34, 20, 14, 20, 14, "IndexedSmall")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedLiveBase")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedLiveStep")]
    [CpuBudget(28, 3328, 26, 731, 28, 325, 28, 325, "IndexedLiveScale")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedLiveX")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedOtherSource")]
    [CpuBudget(28, 1688, 22, 271, 24, 125, 24, 125, "IndexedOtherStep")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedOtherSum")]
    [CpuBudget(28, 3328, 22, 531, 24, 245, 24, 245, "IndexedInterior")]
    [CpuBudget(28, 3168, 26, 731, 28, 325, 28, 325, "IndexedBadScale")]
    [CpuBudget(24, 38, 20, 10, 20, 5, 20, 5, "IndexedEmpty")]
    [CpuBudget(26, 3164, 22, 531, 22, 286, 22, 286, "IndexedLiveLimit")]
    public void StreamFixedIndexStoresWithoutReorderingWrites(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:indexed:BB1", exit = "method:indexed:BB2";
        var a = new M68kAssembler();
        int count = shape switch { "IndexedSmall" => 3, "IndexedEmpty" => 0, _ => 40 };
        int offset = shape switch { "IndexedZero" => 0, "IndexedNegative" => -18, _ => 12 };
        bool scaled = target != M68kCpuTarget.M68000 && shape is not ("IndexedLiveScale" or "IndexedBadScale");
        bool literal = target == M68kCpuTarget.M68020 || shape == "IndexedLiveLimit";
        EmitSequence(a, "70007200");
        a.Mark(loop);
        if (literal)
        {
            a.EmitWord((ushort)(0x7600 | count));
            a.EmitWord(0xB283);
        }
        else
        {
            a.EmitWord(0x0C81);
            a.EmitLong((uint)count);
        }
        a.EmitBranch(M68kCondition.GreaterOrEqual, exit);
        if (!scaled)
        {
            a.EmitWord(0x2401);
            a.EmitWord(shape == "IndexedBadScale" ? (ushort)0xE38A : (ushort)0xE58A);
        }
        if (shape == "IndexedInterior") a.Mark("external_store");
        a.EmitWord(shape == "IndexedOtherSource" ? (ushort)0x2384 : (ushort)0x2381);
        a.EmitWord((ushort)((scaled ? 0x1C00 : 0x2800) | (offset & 255)));
        a.EmitWord(shape == "IndexedOtherSum" ? (ushort)0xD084 : (ushort)0xD081);
        a.EmitWord(shape == "IndexedOtherStep" ? (ushort)0x5481 : (ushort)0x5281);
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark(exit);
        bool fold = shape is "IndexedPositive" or "IndexedZero" or "IndexedNegative" or "IndexedSmall";
        bool doubled = target == M68kCpuTarget.M68000 && shape == "IndexedBadScale";
        bool x = shape == "IndexedLiveX";
        int dead = (shape == "IndexedLiveScale" ? 0 : 4) | (shape == "IndexedLiveLimit" ? 0 : 8);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "IndexedLiveStep",
            x ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, x ? 16 : 0,
            deadBase: shape != "IndexedLiveBase", deadData: dead,
            sameSize: doubled || target == M68kCpuTarget.M68020 && shape is "IndexedPositive" or "IndexedNegative",
            keepLiteral: !fold && !doubled && shape != "IndexedEmpty");
        if (doubled)
            Assert.Equal("700072000C81000000286C0E2401D4822381280CD081528160EA4E75", Convert.ToHexString(code));
        if (shape == "IndexedEmpty")
        {
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x4A81);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
        }
        if (fold)
        {
            string setup = offset == 0 ? "" : $"43E9{offset & 65535:X4}";
            string result = count == 3 ? "7003" : "303C030C";
            Assert.Equal($"70{count - 1:X2}7200{setup}22C1524151C8FFFA{result}4E75", Convert.ToHexString(code));
        }
    }

    private static M68kAssembler PaddedLoopGuard(int bodyWords, string barrier)
    {
        const string body = "method:padded:BB1", exit = "method:padded:BB2";
        var a = new M68kAssembler();
        a.Mark("method:padded");
        EmitSequence(a, "320070005341"); // input count in D1.W, result in D0
        a.Mark("guard");
        a.EmitBranch(M68kCondition.CarrySet, exit);
        a.MarkAnalysisAnchor("method:padded:BB0:end");
        if (barrier == "return") a.MarkReturnAddress("pinned");
        if (barrier == "anchor") a.MarkAnalysisAnchor("point");
        if (barrier == "ordinary") a.EmitWord(0x4E71);
        a.RequestLongAlignment(body);
        a.Mark(body);
        for (int j = 0; j < bodyWords; j++) a.EmitWord(0x5280);
        a.EmitDbra(1, body);
        a.Mark(exit);
        a.EmitWord(0x4E75);
        if (barrier == "addend") a.EmitAddress("guard", addend: 2);
        return a;
    }

    [Theory]
    [CpuBudget(16, 292, 16, 94, 16, 33, 16, 33, "PaddedExit")]
    [CpuBudget(136, 7012, 136, 934, 136, 873, 136, 873, "PaddedBoundary")]
    public void GuardAndPaddingShrinkTogether(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        int words = shape == "PaddedExit" ? 1 : 61;
        var a = PaddedLoopGuard(words, "");
        var symbols = new Dictionary<string, uint>();
        var before = PaddedLoopGuard(words, "return").Link(0x10000, symbols).Bytes;
        var linked = a.Link(0x10000, symbols);
        var code = linked.Bytes;
        Assert.Equal(8, linked.Labels["method:padded:BB1"]);
        Assert.Equal(8, linked.AnalysisAnchors["method:padded:BB0:end"]);
        Assert.Equal(code, a.Link(0x10000, symbols).Bytes);
        Assert.Equal(0x65, code[6]);
        Assert.Equal(2 * words + 4, code[7]);
        Assert.Equal(before.Length - 4, code.Length);
        long peak = 0, prior = 0;
        foreach (uint length in new uint[] { 0, 1, 2, 7, 0xA555000E })
        {
            var original = Execute(before, model, 128, 31, length);
            var result = Execute(code, model, 128, 31, length);
            Assert.Equal((uint)(words * (ushort)length), result.Registers[0]);
            Assert.Equal(original.Registers, result.Registers);
            Assert.Equal(original.Flags, result.Flags);
            Assert.Equal(original.Accesses, result.Accesses);
            Assert.Equal(original.Memory, result.Memory);
            Assert.True(result.Cycles <= original.Cycles);
            prior = Math.Max(prior, original.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {code.Length} {peak} {before.Length} {prior} {Convert.ToHexString(code)}");
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [InlineData(62, "range")]
    [InlineData(1, "return")]
    [InlineData(1, "anchor")]
    [InlineData(1, "ordinary")]
    [InlineData(1, "addend")]
    public void PaddingRequiresPrivateOwnedWordAndReachableExit(int words, string barrier)
    {
        var a = PaddedLoopGuard(words, barrier);
        var code = a.Link(0x10000, new Dictionary<string, uint>());
        Assert.Equal(12, code.Labels["method:padded:BB1"]);
        Assert.Equal(0x65, code.Bytes[6]);
        Assert.Equal(0, code.Bytes[7]);
        Assert.Equal(0x4E, code.Bytes[10]);
        Assert.Equal(0x71, code.Bytes[11]);
    }

    [Theory]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "StrideImmediate", "E58806800000000C", "5680E588")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "StrideAdd", "D08006800000000C", "5C80D080")]
    [CpuBudget(6, 38, 6, 9, 6, 3, 6, 3, "StrideSubtract", "E780048000000040", "5180E780")]
    [CpuBudget(6, 48, 6, 9, 6, 3, 6, 3, "StrideShiftEight", "E188068000000800", "5080E188")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "StrideReverse", "E5880680FFFFFFF4", "5780E588")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "StrideRegister", "E588720CD081", "5680E588")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "StrideRegisterSub", "E588720C9081", "5780E588")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideNonMultiple", "E58806800000000B", "")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideTooLarge", "E588068000000084", "")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "StrideLogicalRight", "E48806800000000C", "")]
    [CpuBudget(10, 42, 10, 11, 10, 3, 10, 3, "StrideWord", "E54806800000000C", "")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "StrideObserved", "E588720CD081", "")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideCarry", "E58806800000000C", "")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideOverflow", "E58806800000000C", "")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideExtend", "E58806800000000C", "")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "StrideBoundary", "E58806800000000C", "")]
    public void AddSmallDisplacementBeforeScaling(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string sequence, string replacement)
    {
        var a = new M68kAssembler();
        EmitSequence(a, sequence[..4]);
        if (shape == "StrideBoundary") a.Mark("external_displacement");
        EmitSequence(a, sequence[4..]);
        var (flags, mask) = shape switch
        {
            "StrideCarry" => (M68kConditionCodeSet.Carry, 1),
            "StrideOverflow" => (M68kConditionCodeSet.Overflow, 2),
            "StrideExtend" => (M68kConditionCodeSet.Extend, 16),
            _ => (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero, 12)
        };
        bool dead = shape is "StrideRegister" or "StrideRegisterSub";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, dead, flags, mask,
            keepLiteral: replacement.Length == 0);
        if (replacement.Length != 0) Assert.Equal(replacement + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 52, 12, 14, 12, 5, 12, 5, "FrameAdd", 0xD680, 0xD1AF)]
    [CpuBudget(12, 52, 12, 14, 12, 5, 12, 5, "FrameSub", 0x9680, 0x91AF)]
    [CpuBudget(12, 52, 12, 12, 12, 5, 12, 5, "FrameQuick", 0x5683, 0x56AF)]
    [CpuBudget(12, 52, 12, 12, 12, 5, 12, 5, "FrameMinus", 0x5383, 0x53AF)]
    [CpuBudget(12, 52, 12, 14, 12, 5, 12, 5, "FrameDirect", 0xD680, 0xD1AF)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "FrameLiveValue", 0xD680, 0)]
    [CpuBudget(20, 72, 20, 15, 20, 8, 20, 8, "FrameLiveBase", 0xD680, 0)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "FrameOverflow", 0xD680, 0)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "FrameCarry", 0xD680, 0)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "FrameAlias", 0xD683, 0)]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "FrameSlot", 0xD680, 0)]
    [CpuBudget(20, 72, 20, 15, 20, 8, 20, 8, "FrameEntry", 0xD680, 0)]
    public void StackUpdateKeepsReadAndWriteInTheSameSlot(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int operation, int folded)
    {
        var a = new M68kAssembler();
        // Keep the synthetic frame inside the trace bus's monitored range.
        EmitSequence(a, "220F2E49"); // save SP in D1, SP = A1
        if (shape != "FrameDirect") a.EmitWord(0x43D7);
        EmitSequence(a, "262F0004");
        if (shape == "FrameEntry") a.Mark("external_operation");
        a.EmitWord((ushort)operation);
        a.EmitWord(shape == "FrameDirect" ? (ushort)0x2F43 : (ushort)0x2343);
        a.EmitWord(shape == "FrameSlot" ? (ushort)8 : (ushort)4);
        a.EmitWord(0x2E41); // restore SP
        var live = M68kConditionCodeSet.Extend | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Negative;
        if (shape == "FrameCarry") live |= M68kConditionCodeSet.Carry;
        if (shape == "FrameOverflow") live |= M68kConditionCodeSet.Overflow;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, live,
            shape == "FrameCarry" ? 29 : shape == "FrameOverflow" ? 30 : 28,
            deadBase: shape != "FrameLiveBase", keepLiteral: shape is "FrameLiveBase" or "FrameEntry",
            deadData: shape == "FrameLiveValue" ? 0 : 8);
        if (folded != 0)
            Assert.Equal($"220F2E49{folded:X4}00042E414E75", Convert.ToHexString(code));
        else if (shape is not ("FrameLiveBase" or "FrameEntry"))
        {
            // The address copy is redundant even when the update is not.
            int displacement = shape == "FrameSlot" ? 8 : 4;
            Assert.Equal($"220F2E49262F0004{operation:X4}2F43{displacement:X4}2E414E75", Convert.ToHexString(code));
        }
    }

    [Theory]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "MinLoop")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "MinLoopZero")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "MinLoopOne")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopLiveInput")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopLiveIndex")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopFlags")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopEntry")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopStride")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopSign")]
    [CpuBudget(28, 958, 28, 195, 28, 128, 28, 128, "MinLoopNoStep")]
    [CpuBudget(30, 1138, 30, 225, 30, 143, 30, 143, "MinLoopStore")]
    public void CountUntilEitherUnsignedInputIsExhausted(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string test = "method:min:BB1", step = "method:min:BB2", done = "method:min:BB3";
        var a = new M68kAssembler();
        int n = shape switch { "MinLoopZero" => 0, "MinLoopOne" => 1, _ => 15 };
        a.EmitWord((ushort)(0x7600 | n));
        EmitSequence(a, "220070007400"); // remaining input, total, index
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(step);
        a.EmitWord(0x5282);
        a.Mark(test);
        a.EmitWord(0xB483);
        a.EmitBranch(shape == "MinLoopSign" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, done);
        a.EmitWord(0x4A81);
        a.EmitBranch(M68kCondition.Equal, step);
        if (shape == "MinLoopEntry") a.Mark("external_count");
        a.EmitWord(shape == "MinLoopStride" ? (ushort)0x5480 : (ushort)0x5280);
        if (shape == "MinLoopStore") a.EmitWord(0x2080);
        a.EmitWord(shape == "MinLoopNoStep" ? (ushort)0x5281 : (ushort)0x5381);
        a.EmitBranch(M68kCondition.True, step);
        a.Mark(done);
        bool fold = shape is "MinLoop" or "MinLoopZero" or "MinLoopOne";
        bool live = shape == "MinLoopFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "MinLoopLiveInput", live ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            live ? 31 : 0, deadData: shape == "MinLoopLiveIndex" ? 0 : 4, keepLiteral: !fold);
        if (fold) Assert.Equal($"76{n:X2}B083630220034E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 420, 14, 82, 14, 49, 14, 49, "OneBasedSum")]
    [CpuBudget(14, 420, 14, 82, 14, 49, 14, 49, "OneBasedDifference")]
    [CpuBudget(14, 420, 14, 82, 14, 49, 14, 49, "OneBasedXor")]
    [CpuBudget(14, 420, 14, 82, 14, 49, 14, 49, "OneBasedOr")]
    [CpuBudget(14, 420, 14, 82, 14, 49, 14, 49, "OneBasedAnd")]
    [CpuBudget(18, 432, 18, 85, 18, 51, 18, 51, "OneBasedGuard")]
    [CpuBudget(14, 34, 14, 9, 14, 4, 14, 4, "OneBasedNegative")]
    [CpuBudget(14, 34, 14, 9, 14, 4, 14, 4, "OneBasedZero")]
    [CpuBudget(24, 832, 24, 163, 24, 112, 24, 112, "OneBasedLiveTemp")]
    [CpuBudget(20, 652, 20, 133, 20, 82, 20, 82, "OneBasedLiveIndex")]
    [CpuBudget(24, 832, 24, 163, 24, 112, 24, 112, "OneBasedLiveFlags")]
    [CpuBudget(24, 468, 24, 93, 24, 63, 24, 63, "OneBasedOtherStep")]
    [CpuBudget(24, 832, 24, 163, 24, 112, 24, 112, "OneBasedEntry")]
    [CpuBudget(24, 832, 24, 163, 24, 112, 24, 112, "OneBasedTwo")]
    public void ReduceInclusiveIndicesWithAFallingCount(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string test = "method:inclusive:BB1", exit = "method:inclusive:BB2";
        var a = new M68kAssembler();
        int n = shape switch { "OneBasedZero" => 0, "OneBasedNegative" => 128, _ => 15 };
        a.EmitWord((ushort)(0x7600 | n));
        a.EmitWord(0x7200);
        if (shape is "OneBasedGuard" or "OneBasedLiveTemp" or "OneBasedLiveIndex" or "OneBasedLiveFlags" or
            "OneBasedEntry" or "OneBasedOtherStep" or "OneBasedTwo")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, exit);
        }
        a.Mark(test);
        a.EmitWord(0xB283);
        a.EmitBranch(shape == "OneBasedNegative" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        a.EmitWord(0x2401);
        a.EmitWord(shape == "OneBasedTwo" ? (ushort)0x5482 : (ushort)0x5282);
        if (shape == "OneBasedEntry") a.Mark("external_one");
        a.EmitWord(shape switch
        {
            "OneBasedDifference" => (ushort)0x9082,
            "OneBasedXor" => (ushort)0xB580,
            "OneBasedOr" => (ushort)0x8082,
            "OneBasedAnd" => (ushort)0xC082,
            _ => (ushort)0xD082
        });
        a.EmitWord(shape == "OneBasedOtherStep" ? (ushort)0x5481 : (ushort)0x5281);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(exit);
        bool fold = shape is "OneBasedSum" or "OneBasedDifference" or "OneBasedXor" or "OneBasedOr" or
            "OneBasedAnd" or "OneBasedGuard" or "OneBasedNegative" or "OneBasedZero";
        bool live = shape == "OneBasedLiveFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "OneBasedLiveIndex", live ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            live ? 31 : 0, deadData: shape == "OneBasedLiveTemp" ? 0 : 4,
            keepLiteral: !fold && shape != "OneBasedLiveIndex");
        if (fold)
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x5381);
        if (shape == "OneBasedLiveIndex")
        {
            // The forward index must escape unmodified. It can still
            // supply i + 1 directly after the shared increment.
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x5281);
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0xD081);
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode == 0x5381);
        }
    }

    [Theory]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "PruneAll")]
    [CpuBudget(14, 66, 14, 14, 14, 7, 14, 7, "PruneSome")]
    [CpuBudget(28, 150, 28, 35, 28, 12, 28, 12, "PruneLive")]
    [CpuBudget(16, 102, 16, 29, 16, 6, 16, 6, "PruneEntry")]
    [CpuBudget(10, 46, 10, 11, 10, 5, 10, 5, "PruneMemory")]
    [CpuBudget(30, 162, 30, 38, 30, 13, 30, 13, "PruneMemoryLive")]
    [CpuBudget(18, 114, 18, 32, 18, 7, 18, 7, "PruneStack")]
    [CpuBudget(18, 106, 18, 30, 18, 7, 18, 7, "PruneAddress")]
    public void KeepOnlyWrittenCalleeRegistersInPrivateLeaves(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string done = "method:saves:BB2";
        var a = new M68kAssembler();
        a.Mark("method:saves");
        EmitSequence(a, "48E73800"); // save D2-D4
        if (shape is "PruneSome" or "PruneLive") a.EmitWord(0x5282);
        if (shape == "PruneLive") EmitSequence(a, "52835284D082D083D084");
        if (shape is "PruneMemory" or "PruneMemoryLive") a.EmitWord(0x2010);
        if (shape == "PruneMemoryLive") EmitSequence(a, "528252835284D082D083D084");
        if (shape == "PruneStack") a.EmitWord(0x2017);
        if (shape == "PruneAddress") a.EmitWord(0x220F);
        a.EmitWord(0xB081);
        a.EmitBranch(M68kCondition.LowerOrSame, done);
        if (shape == "PruneEntry") a.Mark("external_leaf");
        a.EmitWord(0x2001);
        a.Mark(done);
        EmitSequence(a, "4CDF001C");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            shape == "PruneSome" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.All,
            shape == "PruneSome" ? 16 : 31, keepLiteral: shape is not ("PruneAll" or "PruneSome" or "PruneMemory"));
        if (shape == "PruneMemory") Assert.Equal("2010B081630220014E75", Convert.ToHexString(code));
        if (shape == "PruneAll") Assert.Equal("B081630220014E75", Convert.ToHexString(code));
        if (shape == "PruneSome")
            Assert.Equal("2F025282B08163022001241F4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "SwapAddressHold")]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "SwapDataHold")]
    [CpuBudget(6, 30, 6, 7, 6, 3, 6, 3, "SwapAddressStep")]
    [CpuBudget(6, 30, 6, 7, 6, 3, 6, 3, "SwapDataStep")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SwapLiveTemp")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SwapLiveFlags")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SwapEntry")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "SwapSourceStep")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "SwapOutputStep")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "SwapLiveAddress")]
    public void ExchangeTwoLongRegistersAcrossAnIndependentStep(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool data = shape is "SwapDataHold" or "SwapDataStep" or "SwapLiveTemp";
        bool step = shape.EndsWith("Step", StringComparison.Ordinal);
        bool fold = shape is "SwapAddressHold" or "SwapDataHold" or "SwapAddressStep" or "SwapDataStep";
        bool live = shape == "SwapLiveFlags";
        var a = new M68kAssembler();
        a.EmitWord(data ? (ushort)0x2200 : (ushort)0x2240);
        if (shape == "SwapEntry") a.Mark("external_swap");
        a.EmitWord(0x2003);
        if (step)
            a.EmitWord(shape switch
            {
                "SwapSourceStep" => (ushort)0x5283,
                "SwapOutputStep" => (ushort)0x5280,
                _ => (ushort)0x5282
            });
        a.EmitWord(data ? (ushort)0x2601 : (ushort)0x2609);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            data && shape != "SwapLiveTemp", live ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend,
            live ? 31 : 16, deadBase: !data && shape != "SwapLiveAddress", keepLiteral: !fold);
        if (fold) Assert.Equal(step ? "C14352824E75" : "C1434E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(24, 92, 24, 20, 24, 10, 24, 10, "ChangingStackIndex")]
    [CpuBudget(20, 72, 20, 15, 20, 8, 20, 8, "ChangingStackInput")]
    [CpuBudget(18, 68, 18, 14, 18, 7, 18, 7, "DirectStackEntry")]
    [CpuBudget(20, 72, 20, 15, 20, 8, 20, 8, "StackNegativeX")]
    public void FuseOnlyIdenticalStackAddressesAndArithmetic(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "240F2E49");
        if (shape == "ChangingStackIndex")
        {
            // The load itself changes D1.W. The store goes to SP + 6.
            EmitSequence(a, "72042E8172002237100054812F811000");
        }
        else
        {
            EmitSequence(a, "222F0004");
            if (shape == "DirectStackEntry") a.Mark("external_stack");
            if (shape == "ChangingStackInput") a.EmitWord(0x7203);
            if (shape == "StackNegativeX") a.EmitWord(0x70FE);
            EmitSequence(a, "D2802F410004");
        }
        a.EmitWord(0x2E42);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true,
            M68kConditionCodeSet.All, 31, deadData: 4, keepLiteral: true);
    }

    [Theory]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "WinningSentinel")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "WinningScratch")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "WinningExtend")]
    [CpuBudget(16, 64, 16, 16, 16, 8, 16, 8, "WinningClobber")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "WinningOtherStep")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "WinningEntry")]
    public void ReturnIndexFromGuardedSeed(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        const string exit = "method:winner:BB2";
        EmitSequence(a, "327CFFFF4A18");
        a.EmitBranch(M68kCondition.Equal, exit);
        if (shape == "WinningClobber") a.EmitWord(0x1018);
        if (shape == "WinningEntry") a.Mark("other_entry");
        a.EmitWord(0x9682);
        a.EmitWord(shape == "WinningOtherStep" ? (ushort)0x5583 : (ushort)0x5383);
        a.EmitWord(0x2243);
        a.Mark(exit);
        a.EmitWord(0x2009);
        bool x = shape == "WinningExtend";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            x ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, x ? 16 : 0,
            deadBase: true, deadData: shape == "WinningScratch" ? 0 : 8);
        Assert.Equal(shape == "WinningSentinel", Convert.ToHexString(code).EndsWith("D0834E75", StringComparison.Ordinal));
    }

    [Theory]
    [CpuBudget(18, 848, 18, 164, 18, 97, 18, 97, "TailAccumulate")]
    [CpuBudget(18, 848, 18, 164, 18, 97, 18, 97, "TailSubtract")]
    [CpuBudget(18, 848, 18, 164, 18, 97, 18, 97, "TailXor")]
    [CpuBudget(14, 50, 18, 14, 14, 6, 14, 6, "TailExchange")]
    [CpuBudget(14, 50, 18, 14, 14, 6, 14, 6, "TailExchangeData")]
    [CpuBudget(14, 50, 18, 14, 14, 6, 14, 6, "TailExchangeAddress")]
    [CpuBudget(16, 58, 18, 17, 18, 7, 18, 7, "TailExchangeInput")]
    [CpuBudget(22, 1472, 22, 321, 26, 223, 26, 223, "TailEntry")]
    [CpuBudget(22, 1472, 22, 321, 26, 223, 26, 223, "TailCountLive")]
    [CpuBudget(22, 1472, 22, 321, 26, 223, 26, 223, "TailCarry")]
    [CpuBudget(22, 1472, 22, 321, 24, 222, 24, 222, "TailArgumentLive")]
    [CpuBudget(22, 1348, 22, 321, 26, 223, 26, 223, "TailWrongStep")]
    [CpuBudget(22, 1472, 22, 321, 26, 223, 26, 223, "TailWrongGuard")]
    [CpuBudget(22, 1472, 22, 321, 26, 223, 26, 223, "TailExternal")]
    [CpuBudget(18, 1224, 18, 259, 22, 161, 22, 161, "TailWrongUpdate")]
    public void ReduceCopiedCountdown(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        const string head = "method:transfer:BB0", done = "method:transfer:BB2";
        bool swap = shape.StartsWith("TailExchange", StringComparison.Ordinal);
        bool success = shape is "TailAccumulate" or "TailSubtract" or "TailXor" or "TailExchange" or
            "TailExchangeData" or "TailExchangeAddress";
        EmitSequence(a, "02800000001F"); // bounded execution of the original
        if (success) a.EmitWord(0x2F03);
        a.EmitWord(0x2600);
        a.Mark(head);
        if (shape == "TailEntry") a.Mark("other_count");
        a.EmitWord(0x4A83);
        a.EmitBranch(shape == "TailWrongGuard" ? M68kCondition.LessOrEqual : M68kCondition.Equal, done);
        a.Mark("method:transfer:BB1");
        if (swap)
        {
            a.EmitWord(0x5383);
            a.EmitWord(shape switch
            {
                "TailExchangeData" => 0xC342,
                "TailExchangeAddress" => 0xC149,
                "TailExchangeInput" => 0xC188,
                _ => 0xC388
            });
        }
        else
        {
            if (shape == "TailExternal") a.Mark("other_update");
            a.EmitWord(0x2003);
            a.EmitWord(shape == "TailWrongStep" ? (ushort)0x5340 : (ushort)0x5380);
            a.EmitWord(shape switch
            {
                "TailSubtract" => 0x9283,
                "TailXor" => 0xB781,
                "TailWrongUpdate" => 0xD280,
                _ => 0xD283
            });
            a.EmitWord(0x2600);
        }
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(done);
        if (shape != "TailArgumentLive") a.EmitWord(0x2001);
        if (success) a.EmitWord(0x261F);
        // The original input can participate in EXG once its copy is the counter.
        bool folded = success || shape == "TailExchangeInput";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            shape == "TailCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            shape == "TailCarry" ? 16 : 0, deadData: success || shape == "TailCountLive" ? 0 : 8,
            keepLiteral: !folded && shape != "TailWrongUpdate" &&
                target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060);
        if (!folded) Assert.Contains("4A83", Convert.ToHexString(code));
        if (folded)
        {
            string hex = Convert.ToHexString(code);
            Assert.DoesNotContain("2F03", hex);
            Assert.DoesNotContain("261F", hex);
            Assert.DoesNotContain("4A83", hex);
            if (swap) Assert.DoesNotContain("5383", hex);
        }
    }

    [Theory]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "ZeroGuard")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "ZeroGuardTemp")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "ZeroGuardEntry")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "ZeroGuardCarry")]
    [CpuBudget(14, 50, 14, 12, 14, 7, 14, 7, "ZeroGuardLive")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "ZeroGuardNonzero")]
    public void ReuseArgumentOnZeroPath(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        const string done = "method:empty:BB2";
        bool fold = shape is "ZeroGuard" or "ZeroGuardCarry";
        a.EmitWord(0x2600);
        if (shape == "ZeroGuardEntry") a.Mark("other_check");
        EmitSequence(a, "70004A83");
        a.EmitBranch(shape == "ZeroGuardNonzero" ? M68kCondition.NotEqual : M68kCondition.Equal, done);
        if (shape == "ZeroGuardLive") a.EmitWord(0x56C1);
        a.EmitWord(0x5280);
        a.Mark(done);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            shape == "ZeroGuardCarry" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            shape == "ZeroGuardCarry" ? 31 : 0, deadData: shape == "ZeroGuardTemp" ? 0 : 8,
            keepLiteral: !fold);
        if (fold) Assert.StartsWith("4A8067", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(16, 1026, 16, 224, 16, 128, 16, 128, "RemainingSwap")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingIndexRead")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingLengthRead")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingLiveIndex")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingLiveLength")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingLiveFlags")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingEntry")]
    [CpuBudget(20, 784, 20, 171, 20, 102, 20, 102, "RemainingStride")]
    [CpuBudget(20, 1474, 20, 321, 20, 192, 20, 192, "RemainingSigned")]
    [CpuBudget(22, 1660, 22, 383, 22, 223, 22, 223, "RemainingBodyFlags")]
    public void CountWithDeadLength(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        const string head = "method:remaining:BB1", exit = "method:remaining:BB3";
        EmitSequence(a, "781FC8807600"); // D4 = input & 31, D3 = index
        a.Mark(head);
        a.EmitWord(0xB684);
        a.EmitBranch(shape == "RemainingSigned" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        if (shape == "RemainingEntry") a.Mark("other_iteration");
        if (shape == "RemainingBodyFlags") a.EmitWord(0x55C6);
        a.EmitWord(shape switch
        {
            "RemainingIndexRead" => 0xD483,
            "RemainingLengthRead" => 0xD484,
            _ => 0xD481
        });
        a.EmitWord(0xC541);
        a.EmitWord(shape == "RemainingStride" ? (ushort)0x5483 : (ushort)0x5283);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        int dead = shape == "RemainingLiveIndex" ? 16 : shape == "RemainingLiveLength" ? 8 : 24;
        bool flags = shape == "RemainingLiveFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: shape != "RemainingSwap");
        if (shape == "RemainingSwap") Assert.Contains("D481C541538466", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 840, 14, 162, 14, 97, 14, 97, "SavedArgument")]
    [CpuBudget(14, 840, 14, 162, 14, 97, 14, 97, "SavedInputDead")]
    [CpuBudget(20, 868, 20, 168, 20, 100, 20, 100, "SavedArgumentLive")]
    [CpuBudget(22, 992, 22, 199, 22, 131, 22, 131, "SavedInputReused")]
    [CpuBudget(20, 868, 20, 168, 20, 100, 20, 100, "SavedInputFlags")]
    [CpuBudget(22, 876, 22, 169, 22, 101, 22, 101, "SavedEarlyRead")]
    [CpuBudget(20, 868, 20, 168, 20, 100, 20, 100, "SavedEntry")]
    [CpuBudget(20, 868, 20, 168, 20, 100, 20, 100, "SavedOtherPush")]
    public void PreserveInputThroughGuardedCountdown(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string loop = "method:argument:BB1", exit = "method:argument:BB2";
        EmitSequence(a, "761FC083");
        a.EmitWord(shape == "SavedOtherPush" ? (ushort)0x2F05 : (ushort)0x2F04);
        if (shape == "SavedEarlyRead") a.EmitWord(0xD484);
        a.EmitWord(0x2800);
        a.EmitBranch(M68kCondition.Equal, exit);
        a.Mark(loop);
        if (shape == "SavedEntry") a.Mark("alternate_count");
        if (shape is "SavedInputReused" or "SavedInputDead") a.EmitWord(0x2001);
        EmitSequence(a, "D2845384");
        a.EmitBranch(M68kCondition.NotEqual, loop);
        a.Mark(exit);
        a.EmitWord(0x281F);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            shape == "SavedInputFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            shape == "SavedInputFlags" ? 31 : 0,
            deadData: shape is "SavedArgumentLive" or "SavedInputReused" ? 0 : 1,
            keepLiteral: shape is not ("SavedArgument" or "SavedInputDead"));
        if (shape is "SavedArgument" or "SavedInputDead") Assert.Contains("D280538066", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardedPlus")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardedMinus")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardedExtend")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardedEqual")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardedAbove")]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "GuardedQuickWord")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "GuardedQuickFlags")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "GuardedQuickLive")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "GuardedQuickTaken")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "GuardedQuickFall")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "GuardedQuickEntry")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "GuardedQuickCopy")]
    public void UpdateGuardedArgumentInPlace(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        const string skip = "method:adjust:BB2";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // MOVE.L D0,D4
        a.EmitBranch(shape switch
        {
            "GuardedAbove" => M68kCondition.Higher,
            "GuardedEqual" => M68kCondition.NotEqual,
            _ => M68kCondition.Equal
        }, skip);
        if (shape == "GuardedQuickEntry") a.Mark("other_start");
        a.EmitWord(shape switch
        {
            "GuardedQuickWord" => 0x5344,
            "GuardedMinus" => 0x5184,
            _ => 0x5284
        });
        if (shape == "GuardedQuickCopy") a.Mark("other_copy");
        a.EmitWord(0x2004);
        if (shape == "GuardedQuickFall") a.EmitWord(0xD484);
        if (shape == "GuardedQuickTaken") a.EmitWord(0x7800);
        a.Mark(skip);
        if (shape == "GuardedQuickTaken") a.EmitWord(0xD484);
        bool fold = !shape.StartsWith("GuardedQuick", StringComparison.Ordinal);
        var live = shape switch
        {
            "GuardedQuickFlags" => M68kConditionCodeSet.All,
            "GuardedExtend" => M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : live == M68kConditionCodeSet.None ? 0 : 28,
            deadData: shape == "GuardedQuickLive" ? 0 : 16, keepLiteral: !fold);
        if (fold) Assert.StartsWith("4A80", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(26, 1658, 26, 320, 26, 162, 26, 162, "IndexedLoop")]
    [CpuBudget(36, 2166, 36, 385, 36, 225, 36, 225, "IndexedMask")]
    [CpuBudget(24, 1348, 24, 227, 24, 162, 24, 162, "IndexedRegister")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedSigned")]
    [CpuBudget(28, 2102, 28, 416, 28, 225, 28, 225, "IndexedLengthUse")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedLengthLive")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedIndexLive")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedFlags")]
    [CpuBudget(28, 2040, 28, 447, 28, 225, 28, 225, "IndexedCarry")]
    [CpuBudget(26, 984, 26, 205, 26, 104, 26, 104, "IndexedStep")]
    [CpuBudget(26, 1790, 26, 385, 26, 194, 26, 194, "IndexedWidth")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedEntry")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedNonzeroSeed")]
    [CpuBudget(28, 1112, 28, 221, 28, 120, 28, 120, "IndexedLoopAlias")]
    [CpuBudget(36, 2362, 36, 450, 36, 257, 36, 257, "IndexedMaskLive")]
    [CpuBudget(26, 1854, 26, 385, 26, 194, 26, 194, "IndexedReadGuard")]
    public void CountWithLiveAscendingIndex(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        const string head = "method:indexed:BB1", exit = "method:indexed:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "7E1FC0872800"); // D4 = D0 & 31
        if (shape == "IndexedReadGuard") a.Mark("other_iteration");
        a.EmitWord(shape == "IndexedNonzeroSeed" ? (ushort)0x7001 : (ushort)0x7000);
        a.EmitWord(0x7600); // D3 = index
        bool mask = shape is "IndexedMask" or "IndexedMaskLive";
        if (mask) EmitSequence(a, "243C12345678");
        a.Mark(head);
        a.EmitWord(shape == "IndexedWidth" ? (ushort)0xB644 : (ushort)0xB684);
        a.EmitBranch(shape == "IndexedSigned" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        if (shape == "IndexedEntry") a.Mark("other_iteration");
        if (shape == "IndexedCarry") a.EmitWord(0x55C6);
        if (shape == "IndexedRegister") a.EmitWord(0xD081);
        else EmitSequence(a, "D0B82008"); // ADD.L $2008.W,D0
        if (mask) a.EmitWord(0xB580);
        if (shape == "IndexedLoopAlias") a.EmitWord(0x5283);
        if (shape == "IndexedLengthUse") a.EmitWord(0xD084);
        a.EmitWord(0xD083);
        if (mask) a.EmitWord(0xB580);
        a.EmitWord(shape == "IndexedStep" ? (ushort)0x5483 : (ushort)0x5283);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        int dead = shape switch
        {
            "IndexedLengthLive" => 8,
            "IndexedIndexLive" => 16,
            "IndexedMask" => 28,
            _ => 24
        };
        bool flags = shape == "IndexedFlags", fold = shape is "IndexedLoop" or "IndexedMask" or "IndexedRegister";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, sameSize: fold, keepLiteral: !fold);
        if (fold) Assert.Contains("5283538466", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "DelayCopy")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "DelaySource")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "DelayByte")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DelayXor")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DelayAdd")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "DelaySub")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "DelayLiveCarry")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "DelayWidth")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "DelayEntry")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "DelaySourceWrite")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "DelayInterference")]
    public void ReorderIndependentInitialization(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(shape switch
        {
            "DelayByte" => 0x1800,
            "DelayXor" => 0xB184,
            "DelayAdd" or "DelayLiveCarry" => 0xD880,
            "DelaySub" => 0x9880,
            _ => 0x2800
        });
        if (shape == "DelayEntry") a.Mark("other_iteration");
        a.EmitWord(shape switch
        {
            "DelaySourceWrite" => 0x7007,
            "DelayInterference" => 0xD684,
            _ => 0x7607
        });
        a.EmitWord(shape switch
        {
            "DelaySource" => 0x4A80,
            "DelayWidth" => 0x4A44,
            "DelayByte" => 0x4A04,
            _ => 0x4A84
        });
        bool fold = shape is "DelayCopy" or "DelaySource" or "DelayByte" or "DelayXor" or "DelayAdd" or "DelaySub";
        bool arithmetic = shape is "DelayAdd" or "DelaySub";
        var live = arithmetic ? M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend :
            M68kConditionCodeSet.All;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            live, arithmetic ? 28 : 31, keepLiteral: !fold);
        if (fold) Assert.StartsWith("7607", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SameFlagCopy")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "SameFlagEntry")]
    public void KeepSecondCopyAtBranchTarget(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "24009882"); // MOVE.L D0,D2 / SUB.L D2,D4
        if (shape == "SameFlagEntry") a.Mark("external_entry");
        a.EmitWord(0x2400);
        if (shape == "SameFlagEntry") a.EmitWord(0xD882);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
        Assert.StartsWith("98802400", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(18, 1116, 18, 230, 18, 130, 18, 130, "FrameSeed")]
    [CpuBudget(18, 1116, 18, 230, 18, 130, 18, 130, "FrameSeedMarker")]
    [CpuBudget(22, 1304, 22, 262, 22, 162, 22, 162, "FrameSeedExternal")]
    [CpuBudget(22, 1304, 22, 262, 22, 162, 22, 162, "FrameSeedReturn")]
    [CpuBudget(22, 1304, 22, 262, 22, 162, 22, 162, "FrameSeedLive")]
    [CpuBudget(22, 1304, 22, 262, 22, 162, 22, 162, "FrameSeedFlags")]
    public void KeepSeedLoadThroughIndexReversal(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        const string test = "method:seed:BB1", exit = "method:seed:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "741FC4807600"); // D2 = length, D3 = index
        a.EmitWord(0x222F); // MOVE.L 4(A7),D1
        if (shape == "FrameSeedExternal") a.Mark("other_entry");
        else if (shape == "FrameSeedReturn") a.MarkReturnAddress("method:seed:IL_1234");
        else if (shape != "FrameSeed") a.Mark("method:seed:IL_1234");
        a.EmitWord(4);
        a.Mark(test);
        a.EmitWord(0xB682);
        a.EmitBranch(M68kCondition.CarryClear, exit);
        EmitSequence(a, "D2835283");
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(exit);
        bool flags = shape == "FrameSeedFlags";
        bool fold = shape is "FrameSeed" or "FrameSeedMarker";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: shape == "FrameSeedLive" ? 0 : 12, keepLiteral: !fold);
        if (fold) Assert.Contains("222F00045382", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 50, 12, 14, 12, 6, 12, 6, "LeafVolatile")]
    [CpuBudget(12, 50, 12, 14, 12, 6, 12, 6, "LeafExtend")]
    [CpuBudget(16, 74, 16, 19, 16, 8, 16, 8, "LeafD1Result")]
    [CpuBudget(16, 74, 16, 19, 16, 8, 16, 8, "LeafFlags")]
    [CpuBudget(18, 82, 18, 20, 18, 9, 18, 9, "LeafSourceUse")]
    [CpuBudget(18, 78, 18, 20, 18, 9, 18, 9, "LeafEntry")]
    [CpuBudget(18, 82, 18, 20, 18, 9, 18, 9, "LeafEarlyUse")]
    [CpuBudget(20, 86, 20, 21, 20, 10, 20, 10, "LeafReassign")]
    [CpuBudget(14, 54, 14, 15, 14, 7, 14, 7, "LeafAddressMove")]
    public void ReassignPrivateProductTemporary(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2F02); // MOVE.L D2,-(A7)
        if (shape == "LeafEarlyUse") a.EmitWord(0xD882);
        a.EmitWord(0x2400);
        if (shape == "LeafEntry") a.Mark("other_use");
        if (shape == "LeafSourceUse") a.EmitWord(0xD881);
        if (shape == "LeafReassign") EmitSequence(a, "720FD881");
        if (shape == "LeafAddressMove") a.EmitWord(0x2240);
        EmitSequence(a, "E20A7400E29294802002241F"); // Transfer bit zero via X and subtract the original
        var live = shape switch
        {
            "LeafFlags" => M68kConditionCodeSet.All,
            "LeafExtend" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool free = shape is "LeafVolatile" or "LeafExtend" or "LeafAddressMove";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : live == M68kConditionCodeSet.Extend ? 16 : 0,
            deadData: shape == "LeafD1Result" ? 0 : 2, keepLiteral: shape == "LeafEntry");
        // Even when D2 must be saved, D0 can often take the final
        // subtraction directly. Check the actual save and restore.
        var hex = Convert.ToHexString(code);
        if (free) Assert.DoesNotContain("2F02", hex);
        else
        {
            Assert.StartsWith("2F02", hex);
            Assert.EndsWith("241F4E75", hex);
        }
    }

    [Theory]
    [CpuBudget(20, 1034, 20, 226, 20, 129, 20, 129, "LeafExchange")]
    [CpuBudget(18, 1034, 18, 225, 18, 129, 18, 129, "LeafAddressZero")]
    [CpuBudget(20, 1034, 20, 226, 20, 129, 20, 129, "LeafAddressNegative")]
    [CpuBudget(24, 1058, 24, 231, 24, 132, 24, 132, "LeafAddressLive")]
    [CpuBudget(26, 1062, 26, 232, 26, 133, 26, 133, "LeafAddressTouched")]
    [CpuBudget(24, 1058, 24, 231, 24, 132, 24, 132, "LeafAddressEntry")]
    [CpuBudget(26, 1066, 26, 233, 26, 133, 26, 133, "LeafAddressFlags")]
    [CpuBudget(24, 1058, 24, 231, 24, 132, 24, 132, "LeafAddressRestore")]
    [CpuBudget(24, 1120, 24, 200, 24, 132, 24, 132, "LeafAddressUse")]
    [CpuBudget(26, 1306, 26, 293, 26, 163, 26, 163, "LeafAddressBranch")]
    [CpuBudget(24, 1058, 24, 231, 24, 132, 24, 132, "LeafAddressPublic")]
    public void AccumulateInUnusedAddressRegister(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:accum:BB1", exit = "method:accum:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "721FC2802F03"); // D1 = D0 & 31, save D3
        if (shape == "LeafAddressEntry") a.Mark("other_iteration");
        else a.Mark("method:accum:BB0");
        a.EmitWord(shape switch
        {
            "LeafAddressZero" => 0x7600,
            "LeafAddressNegative" => 0x76FF,
            _ => 0x7601
        });
        if (shape == "LeafAddressFlags") a.EmitBranch(M68kCondition.Equal, exit);
        if (shape == "LeafAddressTouched") a.EmitWord(0x2A09);
        a.EmitWord(0x4A81);
        a.EmitBranch(M68kCondition.Equal, exit);
        a.Mark(loop);
        if (shape == "LeafAddressPublic") a.Mark("other_body");
        a.EmitWord(0xD680); // ADD.L D0,D3
        if (shape == "LeafAddressBranch") a.EmitBranch(M68kCondition.CarrySet, exit);
        a.EmitWord(shape == "LeafAddressUse" ? (ushort)0xB780 : (ushort)0xC740);
        a.EmitWord(0x5381);
        a.EmitBranch(M68kCondition.NotEqual, loop);
        a.Mark(exit);
        a.EmitWord(0x261F);
        var live = shape == "LeafAddressRestore" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        bool fold = shape is "LeafExchange" or "LeafAddressZero" or "LeafAddressNegative";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : 0, deadBase: shape != "LeafAddressLive", keepLiteral: !fold);
        if (fold) Assert.Contains("D3C0C189", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(22, 1300, 22, 231, 22, 163, 22, 163, "LeafIndex")]
    [CpuBudget(24, 1280, 24, 228, 24, 159, 24, 159, "LeafIndexOne")]
    [CpuBudget(26, 1328, 26, 236, 26, 165, 26, 165, "LeafIndexSource")]
    [CpuBudget(26, 1568, 26, 266, 26, 195, 26, 195, "LeafIndexUse")]
    [CpuBudget(24, 1320, 24, 235, 24, 164, 24, 164, "LeafIndexLive")]
    [CpuBudget(24, 1320, 24, 235, 24, 164, 24, 164, "LeafIndexAddress")]
    [CpuBudget(26, 1324, 26, 236, 26, 165, 26, 165, "LeafIndexOther")]
    [CpuBudget(24, 1320, 24, 235, 24, 164, 24, 164, "LeafIndexEntry")]
    [CpuBudget(24, 1320, 24, 235, 24, 164, 24, 164, "LeafIndexPop")]
    public void ReassignSavedIndexToBound(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string test = "method:index:BB2", next = "method:index:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, "721FC2802F03"); // D1 = D0 & 31, save D3
        a.Mark("method:index:BB0");
        a.EmitWord(shape == "LeafIndexOne" ? (ushort)0x7601 : (ushort)0x7600);
        if (shape == "LeafIndexOther") a.EmitWord(0x2449);
        if (shape == "LeafIndexSource") a.EmitWord(0xDA81);
        a.EmitBranch(M68kCondition.True, test);
        a.Mark(next);
        if (shape == "LeafIndexEntry") a.Mark("other_iteration");
        EmitSequence(a, "5680B780"); // ADDQ.L #3,D0 / EOR.L D3,D0
        if (shape == "LeafIndexUse") a.EmitWord(0xD081);
        a.EmitWord(0x5283);
        a.Mark(test);
        a.EmitWord(0xB681);
        a.EmitBranch(M68kCondition.CarrySet, next);
        a.EmitWord(0x261F);
        var live = shape == "LeafIndexPop" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        bool fold = shape == "LeafIndex";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : 0, deadBase: shape != "LeafIndexAddress",
            deadData: shape == "LeafIndexLive" ? 0 : 2, keepLiteral: !fold);
        if (fold) Assert.Contains("B28965", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "KeepDualCopy")]
    [CpuBudget(10, 46, 10, 11, 10, 5, 10, 5, "KeepDualFlags")]
    [CpuBudget(10, 46, 10, 11, 10, 5, 10, 5, "KeepDualUse")]
    [CpuBudget(10, 46, 10, 11, 10, 5, 10, 5, "KeepDualOther")]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "KeepDualX")]
    [CpuBudget(10, 50, 10, 12, 10, 5, 10, 5, "KeepDualBranch")]
    [CpuBudget(10, 46, 10, 11, 10, 5, 10, 5, "KeepDualReenter")]
    public void KeepInputsForReturnPermutation(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // Keep two copies of D0
        a.EmitWord(0xE69C); // ROR.L #3,D4
        if (shape == "KeepDualOther") a.Mark("other_iteration");
        if (shape == "KeepDualBranch") a.EmitBranch(M68kCondition.Equal, "method:result:BB1");
        a.EmitWord(0x9880); // SUB.L D0,D4
        if (shape == "KeepDualBranch") a.Mark("method:result:BB1");
        if (shape == "KeepDualReenter") a.Mark("other_result");
        a.EmitWord(0x2004);
        var live = shape switch
        {
            "KeepDualFlags" => M68kConditionCodeSet.All,
            "KeepDualX" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool shorter = shape is "KeepDualCopy" or "KeepDualX" or "KeepDualBranch";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            live == M68kConditionCodeSet.All ? 31 : live == M68kConditionCodeSet.Extend ? 16 : 0,
            deadData: shape == "KeepDualUse" ? 0 : 16, keepLiteral: !shorter);
        if (shorter) Assert.Contains("90844E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(40, 2298, 40, 417, 40, 258, 40, 258, "ParallelSeedSums")]
    [CpuBudget(44, 2306, 44, 419, 44, 258, 44, 258, "ParallelSeedLong")]
    [CpuBudget(48, 2558, 48, 451, 48, 290, 48, 290, "ParallelSeedMask")]
    [CpuBudget(40, 2298, 40, 417, 40, 258, 40, 258, "ParallelSeedSub")]
    [CpuBudget(40, 2494, 40, 482, 40, 290, 40, 290, "ParallelSeedAlias")]
    [CpuBudget(40, 2494, 40, 482, 40, 290, 40, 290, "ParallelSeedLive")]
    [CpuBudget(38, 2490, 38, 481, 38, 290, 38, 290, "ParallelSeedReadsSum")]
    [CpuBudget(38, 458, 40, 92, 40, 56, 40, 56, "ParallelSeedCounter")]
    [CpuBudget(40, 2494, 40, 482, 40, 290, 40, 290, "ParallelSeedEntry")]
    [CpuBudget(40, 2494, 40, 482, 40, 290, 40, 290, "ParallelSeedLoop")]
    [CpuBudget(42, 2502, 42, 483, 42, 291, 42, 291, "ParallelSeedChild")]
    [CpuBudget(42, 2742, 42, 513, 42, 321, 42, 321, "ParallelSeedCarry")]
    [CpuBudget(42, 2742, 42, 513, 42, 321, 42, 321, "ParallelSeedLongCount")]
    [CpuBudget(42, 2742, 42, 513, 42, 321, 42, 321, "ParallelSeedExternal")]
    public void CountWithIndependentAccumulators(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        const string head = "method:sums:BB1", exit = "method:sums:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "7E1FC08728007000"); // D4 = D0 & 31, D0 = 0
        if (shape == "ParallelSeedEntry") a.Mark("other_iteration");
        if (shape == "ParallelSeedReadsSum") a.EmitWord(0x2240);
        else EmitSequence(a, "327CFFFF"); // MOVEA.W #-1,A1
        if (shape == "ParallelSeedLong") EmitSequence(a, "243C7FFFFFFC");
        else a.EmitWord(0x7402);
        if (shape == "ParallelSeedCounter") a.EmitWord(0x7805);
        if (shape == "ParallelSeedAlias") a.EmitWord(0x7003);
        if (shape == "ParallelSeedChild") a.EmitWord(0xD281);
        a.EmitWord(0x7600);
        if (shape == "ParallelSeedMask") EmitSequence(a, "2C3C12345678");
        a.Mark(head);
        a.EmitWord(0xB684);
        a.EmitBranch(M68kCondition.CarryClear, exit);
        if (shape == "ParallelSeedLoop") a.Mark("other_iteration");
        if (shape == "ParallelSeedExternal") a.EmitWord(0xD088); // ADD.L A0,D0
        if (shape == "ParallelSeedLongCount") a.EmitWord(0xD284);
        if (shape == "ParallelSeedMask") a.EmitWord(0xBD80);
        if (shape == "ParallelSeedCarry") a.EmitWord(0xD181);
        EmitSequence(a, "D0B82008D083");
        a.EmitWord(shape == "ParallelSeedSub" ? (ushort)0x93C0 : (ushort)0xD3C0);
        EmitSequence(a, "2A09BB825283"); // MOVE.L A1,D5 / EOR.L D5,D2 / ADDQ.L #1,D3
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        a.EmitWord(0xD082);
        bool fold = shape is "ParallelSeedSums" or "ParallelSeedLong" or "ParallelSeedMask" or "ParallelSeedSub";
        int dead = shape == "ParallelSeedLive" ? 16 : shape == "ParallelSeedMask" ? 88 : 24;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.None, 0, deadData: dead, sameSize: fold,
            keepLiteral: !fold && shape is not ("ParallelSeedCounter" or "ParallelSeedAlias"));
        if (fold) Assert.Contains("5283538466", Convert.ToHexString(code));
        else Assert.DoesNotContain("5283538466", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedPlus")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedMinus")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedEight")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedXor")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedOr")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedAnd")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedXorX")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedTwo")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedStepCopy")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedCopyX")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "SharedBlock")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedTemp")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedNewStep")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SharedWord")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedFlagUse")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedAddX")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedIndex")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "SharedLabel")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SharedByte")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SharedXorByte")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SharedLowIndex")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SharedLowUpdate")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SharedWordStep")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SharedWordX")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "SharedByteCopy")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "SharedSmallIndex")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "SharedSmallUpdate")]
    public void ReduceWithUpdatedIndex(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2400); // MOVE.L D0,D2
        int step = shape switch
        {
            "SharedMinus" => 0x5380,
            "SharedEight" => 0x5080,
            "SharedTwo" => 0x5480,
            _ => 0x5280
        };
        int first = shape is "SharedWordStep" or "SharedWordX" or "SharedSmallUpdate" ? 0x5240 :
            shape is "SharedLowUpdate" or "SharedByteCopy" ? 0x5200 : step;
        a.EmitWord((ushort)(first | 2));
        if (shape == "SharedLabel") a.Mark("other_iteration");
        a.EmitWord((ushort)(shape switch
        {
            "SharedMinus" => 0x9882,
            "SharedXor" or "SharedXorX" => 0xB584,
            "SharedAnd" => 0xC882,
            "SharedOr" => 0x8882,
            "SharedWord" or "SharedWordStep" => 0xD842,
            "SharedWordX" => 0xB544,
            "SharedXorByte" => 0xB504,
            "SharedByte" or "SharedLowIndex" or "SharedLowUpdate" or "SharedByteCopy" => 0xD802,
            "SharedIndex" => 0xD082,
            _ => 0xD882
        }));
        if (shape == "SharedBlock") a.Mark("method:sample:BB2");
        if (shape is "SharedStepCopy" or "SharedCopyX" or "SharedByteCopy") a.EmitWord(0x2002);
        else if (shape is "SharedLowIndex" or "SharedSmallIndex") a.EmitWord(0x5200);
        else if (shape is "SharedWordStep" or "SharedWordX") a.EmitWord(0x5240);
        else a.EmitWord((ushort)(shape == "SharedNewStep" ? 0x5480 : step));

        var flags = shape switch
        {
            "SharedFlagUse" => M68kConditionCodeSet.All,
            "SharedAddX" or "SharedXorX" or "SharedCopyX" or "SharedWordX" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is "SharedTemp" or "SharedNewStep" or
            "SharedFlagUse" or "SharedAddX" or "SharedIndex" or "SharedLabel" or
            "SharedSmallIndex" or "SharedSmallUpdate";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            flags == M68kConditionCodeSet.All ? 31 : flags == M68kConditionCodeSet.Extend ? 16 : 0,
            deadData: shape == "SharedTemp" ? 0 : 4, keepLiteral: keep);
        if (!keep) Assert.Equal(6, code.Length);
    }

    [Theory]
    [CpuBudget(16, 856, 16, 167, 16, 99, 16, 99, "LatchSum")]
    [CpuBudget(16, 856, 16, 167, 16, 99, 16, 99, "LatchXor")]
    [CpuBudget(16, 856, 16, 167, 16, 99, 16, 99, "LatchAnd")]
    [CpuBudget(16, 856, 16, 167, 16, 99, 16, 99, "LatchOr")]
    [CpuBudget(16, 856, 16, 167, 16, 99, 16, 99, "LatchSub")]
    [CpuBudget(18, 734, 18, 143, 18, 85, 18, 85, "LatchSigned")]
    [CpuBudget(20, 866, 20, 170, 20, 100, 20, 100, "LatchSplit")]
    [CpuBudget(22, 744, 22, 146, 22, 86, 22, 86, "LatchSplitSigned")]
    [CpuBudget(18, 1016, 18, 193, 18, 127, 18, 127, "LatchSeed")]
    [CpuBudget(20, 1056, 20, 200, 20, 132, 20, 132, "LatchExtra")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchIndex")]
    [CpuBudget(18, 216, 18, 43, 18, 27, 18, 27, "LatchAlias")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchBody")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchComparison")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchBranch")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchEntry")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchFlags")]
    [CpuBudget(18, 568, 18, 109, 18, 71, 18, 71, "LatchIncrement")]
    [CpuBudget(18, 1048, 18, 199, 18, 131, 18, 131, "LatchLimit")]
    public void ReduceFromSeparateEntry(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape)
    {
        const string body = "method:reduction:BB1", test = "method:reduction:BB2",
            entry = "method:reduction:BB3", done = "method:reduction:BB4";
        var a = new M68kAssembler();
        bool signed = shape is "LatchSigned" or "LatchSplitSigned";
        bool split = shape is "LatchSplit" or "LatchSplitSigned";
        EmitSequence(a, "7E1FC087");
        if (signed) a.EmitWord(0x5B80); // Include negative, zero and positive counts
        if (split) a.EmitBranch(M68kCondition.True, entry);
        else Seed();
        a.Mark(body);
        if (shape == "LatchBody") a.Mark("other_iteration");
        a.EmitWord(shape == "LatchIncrement" ? (ushort)0x5483 : (ushort)0x5283);
        a.EmitWord((ushort)(shape switch
        {
            "LatchSub" => 0x9883,
            "LatchAnd" => 0xC883,
            "LatchOr" => 0x8883,
            "LatchXor" => 0xB784,
            "LatchAlias" => 0xD683,
            "LatchLimit" => 0xD881,
            _ => 0xD883
        }));
        a.Mark(test);
        if (shape == "LatchComparison") a.Mark("other_iteration");
        a.EmitWord(0xB680);
        if (shape == "LatchBranch") a.Mark("other_predicate");
        a.EmitBranch(signed ? M68kCondition.LessThan : M68kCondition.CarrySet, body);
        if (split)
        {
            a.EmitBranch(M68kCondition.True, done);
            a.Mark(entry);
            Seed();
            a.Mark(done);
        }
        bool fold = shape is "LatchSum" or "LatchXor" or "LatchAnd" or "LatchOr" or
            "LatchSub" or "LatchSigned" or "LatchSplit" or "LatchSplitSigned";
        bool flags = shape == "LatchFlags";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: shape == "LatchIndex" ? 0 : 8, keepLiteral: !fold);
        if (fold) Assert.Contains(signed ? "53836E" : "538366", Convert.ToHexString(code));

        void Seed()
        {
            a.EmitWord(shape == "LatchSeed" ? (ushort)0x7601 : (ushort)0x7600);
            if (shape == "LatchExtra") a.EmitWord(0x5282);
            if (shape == "LatchEntry") a.Mark("other_guard");
            a.EmitBranch(M68kCondition.True, test);
        }
    }

    [Theory]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "FixedInput")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "FixedLong")]
    [CpuBudget(10, 48, 10, 10, 10, 3, 10, 3, "FixedInterleave")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedUse")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedOutput")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedTemporary")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedEntry")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedMoveEntry")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "FixedX")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedCarry")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedZero")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "FixedByte")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "FixedWord")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "FixedOverwrite")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "FixedNarrow")]
    public void ReadIntoFinalRegister(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        if (shape == "FixedLong") EmitSequence(a, "283900003040");
        else if (shape == "FixedByte") EmitSequence(a, "18383040");
        else if (shape == "FixedWord") EmitSequence(a, "38383040");
        else EmitSequence(a, "28383040");
        if (shape == "FixedEntry") a.Mark("other_iteration");
        if (shape == "FixedUse") a.EmitWord(0xDA84);
        else if (shape == "FixedOutput") a.EmitWord(0xDA82);
        else if (shape == "FixedOverwrite") a.EmitWord(0xD880);
        else if (shape == "FixedInterleave") EmitSequence(a, "2A383044");
        else a.EmitWord(0xDA81);
        if (shape == "FixedMoveEntry") a.Mark("other_result");
        a.EmitWord(shape == "FixedNarrow" ? (ushort)0x3404 : (ushort)0x2404);
        var flags = shape switch
        {
            "FixedX" => M68kConditionCodeSet.Extend,
            "FixedZero" => M68kConditionCodeSet.Zero,
            "FixedCarry" => M68kConditionCodeSet.Carry,
            _ => M68kConditionCodeSet.None
        };
        bool fold = shape is "FixedInput" or "FixedLong" or "FixedInterleave" or "FixedX" or "FixedOverwrite";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            flags == M68kConditionCodeSet.Zero ? 4 : flags == M68kConditionCodeSet.Carry ? 1 :
                flags == M68kConditionCodeSet.Extend ? 16 : 0,
            deadData: shape == "FixedTemporary" ? 0 : 16, keepLiteral: !fold);
        if (fold) Assert.StartsWith("2438", Convert.ToHexString(code));
        if (shape == "FixedOverwrite") Assert.Equal("24383040D4804E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(32, 1686, 32, 325, 32, 163, 32, 163, "CountAbsolute")]
    [CpuBudget(40, 1946, 40, 359, 40, 195, 40, 195, "CountAbsoluteMask")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteExtend")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteOther")]
    [CpuBudget(32, 1686, 32, 325, 32, 163, 32, 163, "CountAbsoluteLong")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteFlags")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteLive")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteIndex")]
    [CpuBudget(34, 2130, 34, 421, 34, 226, 34, 226, "CountAbsoluteLength")]
    [CpuBudget(36, 1938, 36, 357, 36, 195, 36, 195, "CountAbsoluteIndependent")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteSign")]
    [CpuBudget(34, 1882, 34, 391, 34, 196, 34, 196, "CountAbsoluteWord")]
    [CpuBudget(34, 1140, 34, 226, 34, 121, 34, 121, "CountAbsoluteAlias")]
    [CpuBudget(32, 1882, 32, 390, 32, 195, 32, 195, "CountAbsoluteSum")]
    [CpuBudget(28, 1662, 28, 321, 28, 163, 28, 163, "CountAfterIndex")]
    [CpuBudget(36, 1922, 36, 355, 36, 195, 36, 195, "CountAfterIndexMask")]
    [CpuBudget(30, 1910, 30, 352, 30, 194, 30, 194, "CountAfterIndexSource")]
    [CpuBudget(28, 1858, 28, 386, 28, 195, 28, 195, "CountAfterIndexLive")]
    [CpuBudget(28, 1858, 28, 386, 28, 195, 28, 195, "CountAfterIndexEntry")]
    [CpuBudget(28, 1858, 28, 386, 28, 195, 28, 195, "CountAfterIndexFlags")]
    public void GuardLoadedLength(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string head = "method:length:BB1", exit = "method:length:BB3";
        bool after = shape.StartsWith("CountAfterIndex", StringComparison.Ordinal);
        bool literal = shape is "CountAbsoluteMask" or "CountAfterIndexMask";
        var a = new M68kAssembler();
        EmitSequence(a, "7E1FC087");
        if (after) a.EmitWord(0x2200);
        else
        {
            EmitSequence(a, "21C03040"); // MOVE.L D0,$3040.W
            if (shape == "CountAbsoluteLong") EmitSequence(a, "283900003040");
            else if (shape == "CountAbsoluteWord") EmitSequence(a, "780038383042");
            else EmitSequence(a, "28383040");
        }
        if (shape == "CountAbsoluteOther") a.Mark("other_iteration");
        a.EmitWord(shape == "CountAbsoluteSum" ? (ushort)0x7003 : (ushort)0x7000);
        if (shape == "CountAbsoluteIndependent") a.EmitWord(0x7407);
        a.EmitWord(0x7600);
        if (shape == "CountAfterIndexEntry") a.Mark("other_seed");
        if (after) a.EmitWord(0x2801);
        if (literal) EmitSequence(a, "243C7F385361");
        a.Mark(head);
        a.EmitWord(0xB684);
        a.EmitBranch(shape == "CountAbsoluteSign" ? M68kCondition.GreaterOrEqual : M68kCondition.CarryClear, exit);
        if (shape == "CountAbsoluteLength") a.EmitWord(0xD084);
        if (shape == "CountAbsoluteAlias") a.EmitWord(0x5283);
        if (shape == "CountAfterIndexSource") a.EmitWord(0xD081);
        EmitSequence(a, "D0B82008D083");
        if (literal || shape == "CountAbsoluteIndependent") a.EmitWord(0xB580);
        a.EmitWord(0x5283);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        var flags = shape switch
        {
            "CountAbsoluteFlags" or "CountAfterIndexFlags" => M68kConditionCodeSet.All,
            "CountAbsoluteExtend" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool fold = shape is "CountAbsolute" or "CountAbsoluteMask" or "CountAbsoluteLong" or
            "CountAbsoluteIndependent" or "CountAfterIndex" or "CountAfterIndexMask" or "CountAfterIndexSource";
        int dead = shape switch
        {
            "CountAbsoluteLive" or "CountAfterIndexLive" => 8,
            "CountAbsoluteIndex" => 16,
            _ => literal ? 28 : 24
        };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            flags == M68kConditionCodeSet.All ? 31 : flags == M68kConditionCodeSet.Extend ? 16 : 0,
            deadData: dead, keepLiteral: !fold, sameSize: fold && shape != "CountAbsoluteLong");
        if (fold) Assert.Contains("5283538466", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(26, 668, 26, 121, 26, 84, 26, 84, "PaddedEntry")]
    [CpuBudget(146, 4268, 146, 1921, 146, 984, 146, 984, "PaddedLimit")]
    [CpuBudget(154, 4448, 154, 2011, 154, 1029, 154, 1029, "PaddedTooFar")]
    [CpuBudget(30, 728, 30, 151, 30, 99, 30, 99, "PaddedEarlier")]
    [CpuBudget(30, 728, 30, 151, 30, 99, 30, 99, "PaddedProtected")]
    [CpuBudget(30, 728, 30, 151, 30, 99, 30, 99, "PaddedReturn")]
    [CpuBudget(30, 728, 30, 151, 30, 99, 30, 99, "PaddedNoOp")]
    [CpuBudget(34, 728, 34, 151, 34, 99, 34, 99, "PaddedAddend")]
    [CpuBudget(30, 668, 30, 121, 30, 84, 30, 84, "PaddedSecond")]
    [CpuBudget(30, 728, 30, 151, 30, 99, 30, 99, "PaddedPinned")]
    public void PairedEntryBranchAndPadding(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool shrink = shape is "PaddedEntry" or "PaddedLimit" or "PaddedSecond";
        byte[] before = Build(true), after = Build(false);
        if (!shrink) Assert.Equal(before, after);
        else
        {
            Assert.Equal(before.Length - 4, after.Length);
            Assert.Equal(0x60, after[8]);
            Assert.Equal(shape == "PaddedLimit" ? 126 : 6, after[9]);
        }
        long peak = 0, prior = 0;
        var bus = new TraceBus();
        foreach (uint value in new uint[] { 0, 1, 2, 15, uint.MaxValue })
        {
            var a = Execute(before, model, 128, 31, value, bus);
            var b = Execute(after, model, 128, 31, value, bus);
            Assert.Equal(a.Registers, b.Registers);
            Assert.Equal(a.Flags, b.Flags);
            Assert.Equal(a.Accesses, b.Accesses);
            Assert.Equal(a.Memory, b.Memory);
            Assert.True(b.Cycles <= a.Cycles);
            prior = Math.Max(prior, a.Cycles);
            peak = Math.Max(peak, b.Cycles);
        }
        if (shrink) Assert.True(peak < prior);
        output.WriteLine($"BENCH {target} {shape} {after.Length} {peak} {before.Length} {prior} {Convert.ToHexString(after)}");
        Assert.InRange(after.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);

        byte[] Build(bool pinned)
        {
            var a = new M68kAssembler();
            EmitSequence(a, "760FC08372007400");
            if (pinned || shape == "PaddedPinned")
                a.SetInstructionEffects(a.Offset, new(0, 0, 0, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, null, true, false));
            a.Mark("entry");
            a.EmitBranch(M68kCondition.True, "test");
            if (shape == "PaddedEarlier") a.RequestLongAlignment("body");
            a.Mark("body");
            EmitSequence(a, "D481B1825281");
            int words = shape switch { "PaddedLimit" => 60, "PaddedTooFar" => 62, _ => 0 };
            for (int k = 0; k < words; k++) a.EmitWord(0x4E71);
            if (shape == "PaddedReturn") a.MarkReturnAddress("kept");
            if (shape == "PaddedNoOp") a.EmitWord(0x4E71);
            a.RequestLongAlignment("test");
            a.Mark("test");
            a.EmitWord(0xB280);
            a.EmitBranch(M68kCondition.CarrySet, "body");
            EmitSequence(a, "20024E75");
            if (shape == "PaddedAddend") a.EmitAddress("entry", addend: 4);
            if (shape == "PaddedSecond")
            {
                a.RequestLongAlignment("next");
                a.Mark("next");
                a.EmitWord(0x4E75);
            }
            if (shape == "PaddedProtected")
            {
                a.ApplyRequestedAlignments();
                a.SetInstructionEffects(18, new(0, 0, 0, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, null, true, false));
            }
            var result = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.Equal(0, a.Labels["test"] & 3);
            if (shape == "PaddedSecond") Assert.Equal(0, a.Labels["next"] & 3);
            return result;
        }
    }

    [Theory]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearLoadByte", "327C300014290040", "14383040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearLoadWord", "327C300034290040", "34383040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearLoadLong", "327C300024290040", "24383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearBaseWord", "327C300034690040", "34783040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearBaseLong", "327C300024690040", "24783040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearTargetBase", "327C300022690040", "22783040", false)]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "FarLoadLong", "227C000330002411", "243900033000", true)]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "FarDisplaced", "227C00032FFC24290004", "243900033000", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearNegative", "327C30502429FFF0", "24383040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "WrapNegative", "327CFFF024293050", "24383040", true)]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "SignedBoundary", "327C7FFC24290004", "243900008000", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NarrowBoundary", "227C000080002429FFFE", "24387FFE", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "WideNegative", "227C000080002429B040", "24383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearAddByte", "327C3000D4290040", "D4383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearAddWord", "327C3000D4690040", "D4783040", true)]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "NearAddLong", "327C3000D4A90040", "D4B83040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearSubByte", "327C300094290040", "94383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearSubWord", "327C300094690040", "94783040", true)]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "NearSubLong", "327C300094A90040", "94B83040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearMaskByte", "327C3000C4290040", "C4383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearMaskWord", "327C3000C4690040", "C4783040", true)]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "NearMaskLong", "327C3000C4A90040", "C4B83040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearOrByte", "327C300084290040", "84383040", true)]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "NearOrWord", "327C300084690040", "84783040", true)]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "NearOrLong", "327C300084A90040", "84B83040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearCompareByte", "327C3000B4290040", "B4383040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearCompareWord", "327C3000B4690040", "B4783040", true)]
    [CpuBudget(6, 34, 6, 7, 6, 2, 6, 2, "NearCompareLong", "327C3000B4A90040", "B4B83040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearWriteByte", "327C300013400040", "11C03040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "NearWriteWord", "327C300033400040", "31C03040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearWriteLong", "327C300023400040", "21C03040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectStoreByte", "327C30401280", "11C03040", true)]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectStoreWord", "327C30403280", "31C03040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "DirectStoreLong", "327C30402280", "21C03040", true)]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectSubtract", "327C30409491", "94B83040", true)]
    [CpuBudget(8, 36, 8, 7, 8, 2, 8, 2, "FarStoreLong", "227C000330002280", "23C000033000", true)]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "NearBaseUsed", "327C300024290040", "327C300024290040", false)]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "NearBaseEntry", "327C300024290040", "327C300024290040", true)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "NearAlternateBase", "327C300024280040", "24280040", true)]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "NearWordIndex", "327C304024314000", "327C304024314000", true)]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "NearReadUpdated", "327C30402419", "327C30402419", true)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "NearWriteUpdated", "327C304022C0", "327C304022C0", true)]
    [CpuBudget(10, 48, 10, 13, 10, 3, 10, 3, "NearUpdate", "327C3000D1A90040", "327C3000D1A90040", true)]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "NearUseBase", "327C300023490040", "327C300023490040", true)]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "NearProtected", "327C300024290040", "327C300024290040", true)]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "NearHighBit", "327C3000242900402009", "327C3000242900402009", false)]
    public void ConstantBaseAndDisplacedAccess(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected, bool deadBase)
    {
        var a = new M68kAssembler();
        int at = input.StartsWith("227C", StringComparison.Ordinal) ? 12 : 8;
        EmitSequence(a, input[..at]);
        if (shape == "NearBaseEntry") a.Mark("other_entry");
        if (shape == "NearProtected")
            a.SetInstructionEffects(a.Offset, new(0, 4, 2, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.None, 0, true, false));
        EmitSequence(a, input[at..]);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, deadBase: deadBase, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "PairFixedSum", "2238304020383044D081", "20383040D0B83044")]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "PairFixedAnd", "2238304020383044C081", "20383040C0B83044")]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "PairFixedOr", "22383040203830448081", "2038304080B83044")]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "PairFixedSame", "2238304020383040D081", "20383040D0B83040")]
    [CpuBudget(12, 54, 12, 12, 12, 3, 12, 3, "PairFixedFar", "22390003300020383040D081", "203900033000D0B83040")]
    [CpuBudget(12, 54, 12, 11, 12, 3, 12, 3, "PairFixedFarRight", "22383040203900033000D081", "20383040D0B900033000")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "PairFixedSub", "22383040203830449081", "22383040203830449081")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "PairFixedEor", "2238304020383044B380", "2238304020383044B380")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "PairFixedShort", "2238304020383044D041", "2238304020383044D041")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "PairFixedLive", "2238304020383044D081", "2238304020383044D081")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "PairFixedNarrow", "2238304030383044D081", "2238304030383044D081")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "PairFixedEntry", "2238304020383044D081", "2238304020383044D081")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "PairFixedKeep", "2238304020383044D081", "2238304020383044D081")]
    public void TwoFixedInputsKeepTheirAccessOrder(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        int at = input.StartsWith("2239", StringComparison.Ordinal) ? 12 : 8;
        EmitSequence(a, input[..at]);
        if (shape == "PairFixedEntry") a.Mark("other_entry");
        EmitSequence(a, input[at..^4]);
        if (shape == "PairFixedKeep") a.Mark("other_use");
        EmitSequence(a, input[^4..]);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape != "PairFixedLive", M68kConditionCodeSet.All, 31, keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsByte", "103900003040", "10383040")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsWord", "303900003040", "30383040")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsEdge", "103900007FFF", "10387FFF")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsZero", "303900000000", "30380000")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralAbsFar", "303900033000", "303900033000")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralAbsUnsigned", "103900008000", "103900008000")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsStoreWord", "33C000003040", "31C03040")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "LiteralAbsStoreByte", "13C000003041", "11C03041")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralWordReloc", "303900003040", "303900003040")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralByteReloc", "13C000003041", "13C000003041")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralFixedProtected", "303900003040", "303900003040")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "LiteralFixedHighStore", "13C000033001", "13C000033001")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "LiteralFixedAdd", "103900003040D200", "10383040D200")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "LiteralFixedSub", "3039000030409240", "303830409240")]
    public void AbsoluteWordRequiresSignExtension(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        if (shape == "LiteralFixedProtected")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.None, 0, true, false));
        var symbols = new Dictionary<string, uint>();
        if (shape is "LiteralWordReloc" or "LiteralByteReloc")
        {
            EmitSequence(a, input[..4]);
            a.EmitAddress("input", external: true);
            symbols.Add("input", Convert.ToUInt32(input[4..], 16));
        }
        else EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            false, M68kConditionCodeSet.All, 31, keepLiteral: input == expected, symbols: symbols);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectByteAbsolute", "1238304074001401", "740014383040")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "DirectByteFar", "12390003300074001401", "7400143900033000")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "DirectByteDirect", "121074001401", "74001410")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "DirectByteAdvance", "121874001401", "74001418")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "DirectByteBack", "122174001401", "74001421")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectByteOffset", "1229000674001401", "740014290006")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectByteBefore", "1228FFFF74001401", "74001428FFFF")]
    [CpuBudget(10, 38, 10, 10, 10, 4, 10, 4, "DirectByteIndexed", "1230700074001401", "1230700074001401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteEntry", "1238304074001401", "1238304074001401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteKeep", "1238304074001401", "1238304074001401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteLive", "1238304074001401", "1238304074001401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteNonzero", "1238304074FF1401", "1238304074FF1401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteMixed", "1238304074003401", "1238304074003401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectByteKeepOther", "1238304074001403", "1238304074001403")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectWordAbsolute", "3238304074003401", "740034383040")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "DirectWordFar", "32390003300074003401", "7400343900033000")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "DirectWordDirect", "321074003401", "74003410")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "DirectWordAdvance", "321874003401", "74003418")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "DirectWordBack", "322174003401", "74003421")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectWordOffset", "3229000674003401", "740034290006")]
    [CpuBudget(10, 38, 10, 10, 10, 4, 10, 4, "DirectWordIndexed", "3230600074003401", "3230600074003401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordEntry", "3238304074003401", "3238304074003401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordKeep", "3238304074003401", "3238304074003401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordLive", "3238304074003401", "3238304074003401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordNonzero", "3238304074FF3401", "3238304074FF3401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordMixed", "3238304074001401", "3238304074001401")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "DirectWordKeepOther", "3238304074003403", "3238304074003403")]
    public void ReadIntoClearedRegister(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string input, string expected)
    {
        var a = new M68kAssembler();
        EmitSequence(a, input[..^8]);
        if (shape.EndsWith("Entry", StringComparison.Ordinal)) a.Mark("other_entry");
        EmitSequence(a, input[^8..^4]);
        if (shape.EndsWith("Keep", StringComparison.Ordinal)) a.Mark("other_use");
        EmitSequence(a, input[^4..]);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            !shape.EndsWith("Live", StringComparison.Ordinal) && !shape.EndsWith("Other", StringComparison.Ordinal),
            M68kConditionCodeSet.All, 31,
            keepLiteral: input == expected);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardEqual", 5, 5, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardIncrease", 5, 2, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardDecrease", 2, 6, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardLargest", 8, 1, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardSmallest", 1, 8, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardOther", 4, 6, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardHighStrict", 3, 2, true)]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardRegEqual", 5, 5, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardRegAdjust", 5, 2, true)]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "GuardRegUse", 5, 5, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardRegFirst", 8, 1, true)]
    [CpuBudget(12, 42, 12, 9, 12, 4, 12, 4, "GuardRegLast", 1, 8, true)]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "GuardFall", 5, 2, true)]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "GuardFallLow", 4, 5, true)]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "GuardFallReg", 5, 2, true)]
    [CpuBudget(10, 38, 10, 9, 8, 4, 8, 4, "GuardFallRegUse", 5, 5, true)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardColdRead", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardLiveExtend", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardLiveFlags", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardSigned", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardLarge", 9, 2, false)]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "GuardRegLive", 5, 2, false)]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "GuardRegNegative", 255, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardPublic", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardEntry", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardPinned", 5, 2, false)]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "GuardRegEntry", 5, 2, false)]
    [CpuBudget(16, 46, 16, 11, 16, 4, 16, 4, "GuardFallEntry", 5, 2, false)]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, "GuardWrong", 5, 2, false)]
    public void GuardAndStepUseOneSubtraction(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int threshold, int decrement, bool fold)
    {
        var a = new M68kAssembler();
        bool fall = shape.StartsWith("GuardFall", StringComparison.Ordinal);
        bool literal = shape.Contains("Reg", StringComparison.Ordinal);
        var live = shape switch
        {
            "GuardLiveExtend" => M68kConditionCodeSet.Extend,
            "GuardLiveFlags" => M68kConditionCodeSet.All,
            _ => M68kConditionCodeSet.None
        };
        bool dead = fold;
        const string other = "method:step:BB1";
        if (literal)
        {
            a.EmitWord((ushort)(0x7200 | threshold));
            if (shape == "GuardRegEntry") a.Mark("other_test");
            a.EmitWord(0xB081);
        }
        else
        {
            a.EmitWord(0x0C80);
            a.EmitWord(0);
            a.EmitWord((ushort)threshold);
        }
        if (shape == "GuardEntry") a.Mark("other_branch");
        a.EmitBranch(shape switch
        {
            "GuardSigned" => M68kCondition.GreaterOrEqual,
            "GuardHighStrict" => M68kCondition.Higher,
            "GuardFallLow" => M68kCondition.CarrySet,
            _ => fall ? M68kCondition.LowerOrSame : M68kCondition.CarryClear
        }, other);
        if (fall) Step(); else Reject();
        a.SetInstructionEffects(a.Offset, new((ushort)(dead ? 253 : 255), 0, 127, 128, live,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(other);
        if (fall) Reject(); else Step();
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, dead, live,
            live == M68kConditionCodeSet.All ? 31 : live == M68kConditionCodeSet.Extend ? 16 : 0,
            keepLiteral: !fold);
        if (fold)
            Assert.StartsWith($"{(0x5180 | (threshold & 7) << 9):X4}", Convert.ToHexString(result));

        void Reject() => a.EmitWord(shape == "GuardColdRead" ? (ushort)0xD082 : (ushort)0x7061);
        void Step()
        {
            if (shape is "GuardPublic" or "GuardFallEntry") a.Mark("other_action");
            if (shape == "GuardPinned") a.MarkReturnAddress("kept");
            if (shape is "GuardRegUse" or "GuardFallRegUse") a.EmitWord(0x9081);
            else a.EmitWord((ushort)(0x5180 | (decrement & 7) << 9 | (shape == "GuardWrong" ? 2 : 0)));
        }
    }

    [Theory]
    [CpuBudget(34, 1144, 34, 204, 34, 135, 34, 135, "ScaleSampleAddPair", 2, "D081", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleAddTriple", 3, "D081", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleSubtractTriple", 3, "9081", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleAndTriple", 3, "C081", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleOrTriple", 3, "8081", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleXorTriple", 3, "B380", true)]
    [CpuBudget(38, 1160, 38, 206, 38, 137, 38, 137, "ScaleSampleXorFour", 4, "B380", true)]
    [CpuBudget(40, 1168, 40, 207, 40, 138, 40, 138, "ScaleSampleXorFive", 5, "B380", true)]
    [CpuBudget(42, 1176, 42, 208, 42, 139, 42, 139, "ScaleSampleXorSix", 6, "B380", true)]
    [CpuBudget(44, 1184, 44, 209, 44, 140, 44, 140, "ScaleSampleXorSeven", 7, "B380", true)]
    [CpuBudget(46, 1192, 46, 210, 46, 141, 46, 141, "ScaleSampleXorEight", 8, "B380", true)]
    [CpuBudget(34, 1148, 34, 204, 34, 135, 34, 135, "ScaleSampleRegister", 3, "B380", true)]
    [CpuBudget(38, 1156, 38, 206, 38, 135, 38, 135, "ScaleSampleHigh", 3, "B380", true)]
    [CpuBudget(36, 1156, 36, 205, 36, 136, 36, 136, "ScaleSampleVaried", 4, "B380", true)]
    [CpuBudget(36, 1152, 36, 205, 36, 136, 36, 136, "ScaleSampleAbsolute", 3, "B380", true)]
    [CpuBudget(42, 1176, 42, 208, 42, 139, 42, 139, "ScaleSampleWrap", 7, "B380", true)]
    [CpuBudget(36, 1152, 36, 204, 36, 137, 36, 137, "ScaleSampleLate", 5, "B380", true)]
    [CpuBudget(34, 1148, 34, 204, 34, 135, 34, 135, "ScaleSampleDeadSource", 3, "B380", true)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleLiveTerm", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleLivePart", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleLiveIndex", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleLiveFlags", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleCarryInput", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleIndexStart", 3, "B380", false)]
    [CpuBudget(40, 2062, 40, 357, 40, 288, 40, 288, "ScaleSampleOther", 3, "B380", false)]
    [CpuBudget(52, 3550, 52, 543, 52, 474, 52, 474, "ScaleSampleScaleNine", 9, "B380", false)]
    [CpuBudget(40, 2320, 40, 422, 40, 320, 40, 320, "ScaleSampleInnerEntry", 3, "B380", false)]
    public void InductScaledIndex(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int factor, string combine, bool fold)
    {
        const string head = "method:times:BB1", exit = "method:times:BB3";
        bool late = shape == "ScaleSampleLate";
        var a = new M68kAssembler();
        a.EmitWord(0x2800); // Keep the original value as one possible base.
        EmitSequence(a, "7E1FC08721C03040");
        if (shape == "ScaleSampleHigh") EmitSequence(a, "283C80000000");
        if (shape == "ScaleSampleWrap") a.EmitWord(0x78FC);
        if (!late)
        {
            EmitSequence(a, shape == "ScaleSampleAbsolute" ? "2A3900003040" : "2A383040");
            a.EmitWord(0x7000);
        }
        a.EmitWord(0x7600);
        if (late) a.EmitWord(0x2A00);
        a.Mark(head);
        a.EmitWord(0xB685);
        a.EmitBranch(M68kCondition.CarryClear, exit);
        a.EmitWord(shape switch
        {
            "ScaleSampleRegister" or "ScaleSampleWrap" or "ScaleSampleHigh" or
                "ScaleSampleVaried" => (ushort)0x2404,
            "ScaleSampleIndexStart" => (ushort)0x2403,
            "ScaleSampleCarryInput" => (ushort)0x2400,
            "ScaleSampleDeadSource" => (ushort)0x2406,
            _ => (ushort)0x2409
        });
        if (shape == "ScaleSampleInnerEntry") a.Mark("other_iteration");
        EmitSequence(a, "D4832202");
        for (int k = 1; k < factor; k++)
            a.EmitWord(shape == "ScaleSampleOther" && k == 1 ? (ushort)0xD084 : (ushort)0xD282);
        EmitSequence(a, combine);
        a.EmitWord(0x5283);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        var live = shape == "ScaleSampleLiveFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        int dead = shape switch
        {
            "ScaleSampleLiveTerm" => 44,
            "ScaleSampleLivePart" => 42,
            "ScaleSampleLiveIndex" => 38,
            _ => 46
        };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            deadData: dead, keepLiteral: shape == "ScaleSampleInnerEntry",
            sameSize: !fold && shape != "ScaleSampleInnerEntry");
        if (fold) Assert.Contains(combine + $"{(0x5081 | (factor & 7) << 9):X4}538566", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmAdd", "D480", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmSub", "9480", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmOr", "8480", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmAnd", "C480", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmXor", "B182", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmOther", "D481", true)]
    [CpuBudget(26, 94, 26, 20, 26, 8, 26, 8, "LateArmBranch", "D480", true)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmLive", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmFlags", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmPin", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmArm", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmEnd", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmEntry", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmInner", "D480", false)]
    [CpuBudget(30, 106, 30, 22, 30, 10, 30, 10, "LateArmExtra", "D480", false)]
    [CpuBudget(28, 98, 28, 21, 28, 9, 28, 9, "LateArmPinJump", "D480", false)]
    public void RejoinFromBeyondReturn(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string op, bool fold)
    {
        const string arm = "method:late:BB2", join = "method:late:BB3";
        bool live = shape == "LateArmLive";
        var flags = shape == "LateArmFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        var a = new M68kAssembler();
        EmitSequence(a, "243830402038304408020018");
        a.EmitBranch(shape == "LateArmBranch" ? M68kCondition.NotEqual : M68kCondition.Equal, arm);
        if (shape == "LateArmInner") a.Mark("other_input");
        a.EmitWord(0xB182);
        a.Mark(join);
        a.EmitWord(0x5E82);
        if (shape == "LateArmEntry") a.Mark("other_return");
        a.EmitWord(0x2002);
        a.SetInstructionEffects(a.Offset, new((ushort)(live ? 255 : 251), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(arm);
        if (shape == "LateArmPin") a.MarkReturnAddress("kept");
        if (shape == "LateArmArm") a.Mark("other_arm");
        if (shape == "LateArmExtra") a.EmitWord(0x5282);
        EmitSequence(a, op);
        if (shape == "LateArmEnd") a.Mark("other_jump");
        if (shape == "LateArmPinJump") a.MarkReturnAddress("kept");
        a.EmitBranch(M68kCondition.True, join);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold, deadData: live ? 0 : 4);
        if (fold) Assert.StartsWith("203830402438304408000018", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallShort")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallLocal")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallRelaxed")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallChain")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallConditional")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallAlias")]
    [CpuBudget(8, 66, 8, 14, 8, 5, 8, 5, "AdjacentCallAgain")]
    public void AdjacentCallsRetainBothInvocations(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string callee = "method:adjacent";
        var a = new M68kAssembler();
        if (shape == "AdjacentCallLocal") a.EmitCall(callee);
        else a.EmitBsr(callee);
        a.MarkReturnAddress("return");
        if (shape == "AdjacentCallChain")
        {
            a.EmitBranch(M68kCondition.True, "next");
            a.Mark("next");
        }
        a.EmitBranch(shape == "AdjacentCallConditional" ? M68kCondition.Equal : M68kCondition.True,
            shape == "AdjacentCallAlias" ? "alias" : callee);
        a.Mark("alias");
        a.Mark(callee);
        EmitSequence(a, "52804E75");
        if (shape == "AdjacentCallRelaxed") a.RelaxBranches();
        var after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.Equal("6100000252804E75", Convert.ToHexString(after));
        Assert.Equal(4, a.Labels["return"]);
        Assert.Equal(4, a.Labels[callee]);
        if (shape == "AdjacentCallAgain") Assert.Equal(after, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        var before = Convert.FromHexString(shape switch
        {
            "AdjacentCallConditional" => "61046700000252804E75",
            "AdjacentCallChain" => "6108600000026000000252804E75",
            _ => "61046000000252804E75"
        });
        var bus = new TraceBus();
        long prior = 0, peak = 0;
        foreach (uint value in new uint[] { 0, 7, 0x7FFFFFFF, 0xFFFFFFFE, uint.MaxValue })
        {
            var original = Execute(before, model, 128, 31, value, bus);
            var result = Execute(after, model, 128, 31, value, bus);
            Assert.Equal(unchecked(value + 2), result.Registers[0]);
            Assert.Equal(original.Registers, result.Registers);
            Assert.Equal(original.Flags, result.Flags);
            Assert.True(result.Cycles <= original.Cycles);
            prior = Math.Max(prior, original.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {after.Length} {peak} {before.Length} {prior} {Convert.ToHexString(after)}");
        Assert.InRange(after.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }


    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ReturnPairSame")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ReturnPairAlias")]
    [CpuBudget(10, 44, 10, 10, 10, 5, 10, 5, "ReturnPairSecondEdge")]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "ReturnPairSmall")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ReturnPairOtherEffect")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ReturnPairEntry")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ReturnPairNamed")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ReturnPairCallSite")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ReturnPairAnchor")]
    [CpuBudget(16, 48, 16, 11, 16, 5, 16, 5, "ReturnPairAddress")]
    [CpuBudget(8, 30, 8, 8, 8, 3, 8, 3, "ReturnPairNear")]
    public void AdjacentReturnTargets(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string label = "method:returnPair:BB3";
        string destination = shape == "ReturnPairNamed" ? "entry" : label;
        var a = new M68kAssembler();
        if (shape == "ReturnPairAddress")
        {
            a.EmitWord(0x227C);
            a.EmitAddress(destination);
        }
        a.EmitWord(0x4A80);
        if (shape == "ReturnPairSecondEdge") a.EmitBranch(M68kCondition.Minus, destination);
        a.EmitBranch(M68kCondition.Equal, destination);
        if (shape != "ReturnPairNear") a.EmitWord(0x5280);
        if (shape == "ReturnPairSmall") a.EmitWord(0x5481);
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128,
            shape == "ReturnPairOtherEffect" ? M68kConditionCodeSet.None : M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(destination);
        if (shape == "ReturnPairAlias") a.Mark("method:returnPair:IL_0025");
        if (shape == "ReturnPairEntry") a.Mark("method:entry");
        if (shape == "ReturnPairCallSite") a.MarkReturnAddress("method:returnPair:IL_0030");
        if (shape == "ReturnPairAnchor") a.MarkAnalysisAnchor("anchor");
        bool fold = shape is "ReturnPairSame" or "ReturnPairAlias" or "ReturnPairSecondEdge" or "ReturnPairSmall";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare1")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare2")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare3")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare4")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare5")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare6")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare7")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompare8")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompareEqual")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompareSigned")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompareCarry")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "SetCompareExt")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SetCompareOutside")]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "SetCompareUseBoth")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SetCompareLiveX")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "SetCompareHigh")]
    [CpuBudget(12, 40, 12, 10, 12, 4, 12, 4, "SetCompareLeft")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SetCompareLiveTemp")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SetCompareLabel")]
    public void CompareToSmallConstantBeforeSet(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int quick = shape == "SetCompareOutside" ? 9 : char.IsDigit(shape[^1]) ? shape[^1] - '0' : 3;
        bool immediate = shape is "SetCompareExt" or "SetCompareLeft";
        if (immediate)
        {
            a.EmitWord(0x0C80);
            a.EmitWord(0);
            a.EmitWord((ushort)quick);
        }
        else
        {
            a.EmitWord((ushort)(0x7200 | quick));
            if (shape == "SetCompareLabel") a.Mark("method:entry");
            a.EmitWord(0xB081);
        }
        a.EmitWord(shape switch
        {
            "SetCompareEqual" => 0x57C1,
            "SetCompareSigned" => 0x5EC1,
            "SetCompareCarry" => 0x55C1,
            "SetCompareLeft" => 0x52C0,
            _ => 0x52C1
        });
        if (shape == "SetCompareLeft")
        {
            a.EmitWord(0xC200); // The high bytes of the compared operand stay live.
        }
        else
        {
            if (shape == "SetCompareUseBoth") a.EmitWord(0xD480);
            a.EmitWord(0x700B);
            a.EmitWord((ushort)(shape == "SetCompareHigh" ? 0xC081 : 0xC001));
        }
        bool x = shape == "SetCompareLiveX";
        bool keep = x || shape is "SetCompareLabel" or "SetCompareOutside" or "SetCompareUseBoth" or
            "SetCompareLeft" or "SetCompareLiveTemp" or "SetCompareHigh";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape is not ("SetCompareLiveTemp" or "SetCompareLeft"), x ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            x ? 31 : 0, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BaseMovePlain")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "BaseMoveLea")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "BaseMoveArgs")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "BaseMoveStack")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "BaseMoveNewSource")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "BaseMoveOldSource")]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "BaseMoveSourceInUse")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "BaseMoveDestInUse")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "BaseMoveSourceLive")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "BaseMoveBoundary")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "BaseMoveFlags")]
    public void SeparateAddressBaseCopies(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool lea = shape == "BaseMoveLea";
        a.EmitWord(lea ? (ushort)0x43E8 : shape == "BaseMoveStack" ? (ushort)0x224F : (ushort)0x2248);
        if (lea) a.EmitWord(16);
        switch (shape)
        {
            case "BaseMoveArgs":
                a.EmitWord(0x2038);
                a.EmitWord(0x3040);
                a.EmitWord(0x2638);
                a.EmitWord(0x3044);
                break;
            case "BaseMoveSourceInUse": a.EmitWord(0x2411); break;
            case "BaseMoveDestInUse": a.EmitWord(0x240A); break;
            case "BaseMoveNewSource": a.EmitWord(0x5888); break;
            case "BaseMoveOldSource": a.EmitWord(0x2408); break;
            case "BaseMoveFlags": a.EmitWord(0x5280); break;
            case "BaseMoveBoundary": a.Mark("method:also"); break;
        }
        a.EmitWord(0x2449);
        bool live = shape == "BaseMoveSourceLive";
        bool keep = live || shape is "BaseMoveBoundary" or "BaseMoveSourceInUse" or "BaseMoveDestInUse";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, deadBase: !live, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(6, 32, 6, 9, 6, 2, 6, 2, "FixedCopyByte")]
    [CpuBudget(6, 32, 6, 9, 6, 2, 6, 2, "FixedCopyWord")]
    [CpuBudget(6, 40, 6, 8, 6, 2, 6, 2, "FixedCopyLong")]
    [CpuBudget(8, 44, 8, 9, 8, 2, 8, 2, "FixedCopyLongAddress")]
    [CpuBudget(10, 48, 10, 9, 10, 2, 10, 2, "FixedCopyLongAddressOffset")]
    [CpuBudget(8, 36, 8, 9, 8, 2, 8, 2, "FixedCopyWordOffset")]
    [CpuBudget(8, 36, 8, 9, 8, 2, 8, 2, "FixedCopyByteOffset")]
    [CpuBudget(6, 40, 6, 8, 6, 2, 6, 2, "FixedCopySame")]
    [CpuBudget(8, 44, 8, 9, 8, 3, 8, 3, "FixedCopyLive")]
    [CpuBudget(8, 40, 8, 9, 8, 3, 8, 3, "FixedCopyNarrow")]
    [CpuBudget(8, 44, 8, 9, 8, 3, 8, 3, "FixedCopyLabel")]
    [CpuBudget(6, 40, 6, 8, 6, 2, 6, 2, "FixedCopyLabelDest")]
    [CpuBudget(8, 52, 8, 11, 8, 3, 8, 3, "FixedCopyReload")]
    [CpuBudget(8, 44, 8, 9, 8, 3, 8, 3, "FixedCopyAddressOnly")]
    public void FixedAddressCopies(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int size = shape switch
        {
            "FixedCopyByte" or "FixedCopyByteOffset" => 1,
            "FixedCopyWord" or "FixedCopyWordOffset" => 3,
            _ => 2
        };
        bool wide = shape.StartsWith("FixedCopyLongAddress", StringComparison.Ordinal);
        bool offset = shape.EndsWith("Offset", StringComparison.Ordinal);
        a.EmitWord((ushort)(size << 12 | (wide ? 0x0239 : 0x0238)));
        if (wide) a.EmitWord(3);
        a.EmitWord(wide ? (ushort)0x3000 : (ushort)0x3040);
        if (shape == "FixedCopyLabel") a.Mark("method:write");
        if (shape == "FixedCopyNarrow") size = 1;
        a.EmitWord((ushort)(size << 12 | (shape == "FixedCopySame" ? 0 : 0x200) |
            (offset ? 0x140 : 0x80) | 1));
        if (offset) a.EmitWord(6);
        if (shape == "FixedCopyLabelDest") a.Mark("method:after");
        if (shape == "FixedCopyReload") a.EmitWord(0x2011);
        if (shape == "FixedCopyAddressOnly") a.EmitWord(0x2409);
        bool live = shape == "FixedCopyLive";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, !live, M68kConditionCodeSet.All, 31,
            keepLiteral: live || shape is "FixedCopyNarrow" or "FixedCopyLabel");
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TestAfterSeedLong")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "TestAfterSeedLongAddress")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "TestAfterSeedLongByte")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "TestAfterSeedWord")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "TestAfterSeedStale")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "TestAfterSeedLive")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "TestAfterSeedEntry")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "TestAfterSeedTestEntry")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "TestAfterSeedLea")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TestAfterSeedNegative")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TestAfterSeedOther")]
    public void LiteralBeforeLoadWithFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool wide = shape == "TestAfterSeedLongAddress";
        a.EmitWord(shape switch
        {
            "TestAfterSeedWord" => 0x3238,
            "TestAfterSeedLea" => 0x43F8,
            "TestAfterSeedLongAddress" => 0x2239,
            _ => 0x2238
        });
        if (wide) a.EmitWord(3);
        a.EmitWord(wide ? (ushort)0x3000 : (ushort)0x3040);
        if (shape == "TestAfterSeedEntry") a.Mark("method:entry");
        a.EmitWord(shape switch
        {
            "TestAfterSeedNegative" => 0x76FF,
            "TestAfterSeedOther" => 0x7C08,
            "TestAfterSeedStale" => 0x7613,
            _ => 0x7600
        });
        if (shape == "TestAfterSeedTestEntry") a.Mark("method:entry");
        a.EmitWord(shape switch
        {
            "TestAfterSeedLongByte" => 0x4A01,
            "TestAfterSeedStale" => 0x4A80,
            _ => 0x4A81
        });
        if (shape == "TestAfterSeedLive") a.EmitWord(0x2443);
        bool fold = shape is "TestAfterSeedLong" or "TestAfterSeedLongAddress" or "TestAfterSeedLive"
            or "TestAfterSeedNegative" or "TestAfterSeedOther";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(18, 66, 18, 15, 18, 7, 18, 7, "GuardInputTrue")]
    [CpuBudget(18, 66, 18, 15, 18, 7, 18, 7, "GuardInputLong")]
    [CpuBudget(20, 70, 20, 16, 20, 7, 20, 7, "GuardInputLongAddress")]
    [CpuBudget(20, 70, 20, 16, 20, 8, 20, 8, "GuardInputOther")]
    [CpuBudget(20, 70, 20, 16, 20, 8, 20, 8, "GuardInputLive")]
    [CpuBudget(20, 70, 20, 16, 20, 8, 20, 8, "GuardInputOtherPath")]
    [CpuBudget(20, 66, 20, 16, 20, 8, 20, 8, "GuardInputFlags")]
    [CpuBudget(20, 70, 20, 16, 20, 8, 20, 8, "GuardInputEntry")]
    [CpuBudget(22, 74, 22, 17, 22, 9, 22, 9, "GuardInputLiveDest")]
    [CpuBudget(22, 74, 22, 17, 22, 9, 22, 9, "GuardInputTemporary")]
    [CpuBudget(20, 70, 20, 16, 20, 8, 20, 8, "GuardInputAlternate")]
    public void GuardedAddressInput(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool wide = shape == "GuardInputLongAddress";
        a.EmitWord(wide ? (ushort)0x2239 : (ushort)0x2238);
        if (wide) a.EmitWord(3);
        a.EmitWord(wide ? (ushort)0x3000 : (ushort)0x3040);
        if (shape == "GuardInputLiveDest") a.EmitWord(0x2404);
        if (shape == "GuardInputTemporary") a.EmitWord(0x2401);
        if (shape == "GuardInputOther") a.EmitWord(0x7401);
        a.EmitWord(0x4A80);
        a.EmitBranch(shape == "GuardInputTrue" ? M68kCondition.NotEqual : M68kCondition.Equal,
            "method:guardArg:BB2");
        if (shape == "GuardInputEntry") a.Mark("method:entry");
        a.EmitWord(0x2801);
        a.EmitWord(shape == "GuardInputFlags" ? (ushort)0x2444 : (ushort)0x5484);
        a.EmitBranch(M68kCondition.True, "method:guardArg:BB3");
        a.Mark("method:guardArg:BB2");
        a.EmitWord(shape switch
        {
            "GuardInputOtherPath" => 0x5284,
            "GuardInputAlternate" => 0x2801,
            _ => 0x7800
        });
        a.Mark("method:guardArg:BB3");
        a.EmitWord(0x2845); // Keep a shared non-return instruction at the join.
        bool fold = shape is "GuardInputTrue" or "GuardInputLong" or "GuardInputLongAddress" or "GuardInputOther";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "GuardInputLive",
            M68kConditionCodeSet.All, 31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "PackSlotSource")]
    [CpuBudget(10, 56, 10, 14, 10, 4, 10, 4, "PackSlotAbsolute")]
    [CpuBudget(12, 60, 12, 13, 12, 4, 12, 4, "PackSlotWide")]
    [CpuBudget(14, 68, 14, 14, 14, 6, 14, 6, "PackSlotLive")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotOther")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotFlags")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotEntry")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotOffset")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotStack")]
    [CpuBudget(20, 72, 20, 18, 20, 9, 20, 9, "PackSlotScratchLive")]
    [CpuBudget(22, 76, 22, 19, 22, 10, 22, 10, "PackSlotBefore")]
    [CpuBudget(22, 80, 22, 19, 22, 10, 22, 10, "PackSlotAllocation")]
    public void LocalFrameWordInitializers(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int slot = shape == "PackSlotAllocation" ? 8 : 4;
        a.EmitWord(slot == 8 ? (ushort)0x518F : (ushort)0x598F);
        if (shape is "PackSlotAbsolute" or "PackSlotWide" or "PackSlotLive")
        {
            bool wide = shape == "PackSlotWide";
            a.EmitWord(wide ? (ushort)0x2039 : (ushort)0x2038);
            if (wide) a.EmitWord(3);
            a.EmitWord(wide ? (ushort)0x3000 : (ushort)0x3040);
        }
        if (shape == "PackSlotBefore") a.EmitWord(0x2440);
        a.EmitWord(shape == "PackSlotStack" ? (ushort)0x41D1 : (ushort)0x41D7);
        a.EmitWord(0x2200);
        a.EmitWord(0x4841);
        a.EmitWord(0x3081);
        if (shape == "PackSlotEntry") a.Mark("method:entry");
        a.EmitWord(shape == "PackSlotOther" ? (ushort)0x3203 : (ushort)0x3200);
        a.EmitWord(0x3F41);
        a.EmitWord(shape == "PackSlotOffset" ? (ushort)0xFFFE : (ushort)2);
        a.EmitWord(0x285F); // Observe the entire slot without overwriting NZVC.
        if (slot == 8) a.EmitWord(0x588F);
        bool read = shape is "PackSlotAbsolute" or "PackSlotWide";
        bool fold = read || shape is "PackSlotSource" or "PackSlotLive";
        bool flags = shape == "PackSlotFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "PackSlotScratchLive",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend, flags ? 31 : 16,
            keepLiteral: !fold, deadData: read ? 1 : 0);
    }

    [Theory]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "GuardSeedConstant")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "GuardSeedOther")]
    [CpuBudget(12, 52, 12, 11, 12, 5, 12, 5, "GuardSeedMinus")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "GuardSeedZero")]
    [CpuBudget(10, 44, 10, 9, 10, 3, 10, 3, "GuardSeedZeroLong")]
    [CpuBudget(16, 52, 16, 12, 16, 5, 16, 5, "GuardSeedChange")]
    [CpuBudget(16, 52, 16, 11, 16, 5, 16, 5, "GuardSeedExposed")]
    [CpuBudget(16, 52, 16, 11, 16, 5, 16, 5, "GuardSeedLive")]
    [CpuBudget(16, 52, 16, 11, 16, 5, 16, 5, "GuardSeedTarget")]
    [CpuBudget(16, 46, 16, 11, 16, 4, 16, 4, "GuardSeedGuard")]
    [CpuBudget(16, 52, 16, 12, 16, 5, 16, 5, "GuardSeedColdCC")]
    [CpuBudget(16, 52, 16, 11, 16, 5, 16, 5, "GuardSeedResult")]
    public void EmptyGuardReturns(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string empty = "method:empty:BB2";
        var a = new M68kAssembler();
        bool wide = shape == "GuardSeedZeroLong";
        bool known = shape is "GuardSeedConstant" or "GuardSeedOther" or "GuardSeedMinus" or "GuardSeedChange" or
            "GuardSeedColdCC";
        int initial = shape == "GuardSeedMinus" ? 255 : shape == "GuardSeedOther" ? 8 : 3;
        bool flags = shape == "GuardSeedColdCC";
        if (known) a.EmitWord((ushort)(0x7000 | initial));
        a.EmitWord(wide ? (ushort)0x2239 : (ushort)0x2238);
        if (wide) a.EmitWord(3);
        a.EmitWord(wide ? (ushort)0x3000 : (ushort)0x3040);
        a.EmitBranch(shape == "GuardSeedGuard" ? M68kCondition.NotEqual :
            known ? M68kCondition.Minus : M68kCondition.Equal, empty);
        if (!known)
        {
            if (shape == "GuardSeedExposed") a.Mark("method:entry");
            a.EmitWord(shape == "GuardSeedResult" ? (ushort)0x2003 : (ushort)0x2001);
        }
        a.EmitWord(0xD081);
        a.SetInstructionEffects(a.Offset, new(253, 0, 127, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(empty);
        if (shape == "GuardSeedTarget") a.Mark("method:other");
        a.EmitWord((ushort)(known ? 0x7000 | (shape == "GuardSeedChange" ? 9 : initial) : 0x7000));
        bool fold = shape is "GuardSeedConstant" or "GuardSeedOther" or "GuardSeedMinus" or
            "GuardSeedZero" or "GuardSeedZeroLong";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "GuardSeedLive",
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            flags ? 31 : 0, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundMinimum")]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundMaximum")]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundAdjust")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "SavedBoundEqual")]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundEight")]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundOne")]
    [CpuBudget(18, 60, 18, 13, 18, 7, 18, 7, "SavedBoundOtherReg")]
    [CpuBudget(32, 90, 32, 20, 32, 10, 32, 10, "SavedBoundOtherReturn")]
    [CpuBudget(32, 90, 32, 20, 32, 10, 32, 10, "SavedBoundOtherEntry")]
    [CpuBudget(32, 88, 32, 19, 32, 10, 32, 10, "SavedBoundOtherInput")]
    [CpuBudget(32, 88, 32, 20, 32, 10, 32, 10, "SavedBoundOtherOp")]
    [CpuBudget(32, 90, 32, 20, 32, 10, 32, 10, "SavedBoundOver")]
    [CpuBudget(32, 90, 32, 20, 32, 10, 32, 10, "SavedBoundFlags")]
    public void GuardedMinimumRegisterSaves(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string valid = "method:minGuard:BB2", small = "method:minGuard:BB4";
        var a = new M68kAssembler();
        int saved = shape == "SavedBoundOtherReg" ? 5 : 2;
        int threshold = shape is "SavedBoundEight" or "SavedBoundOver" ? 8 : shape == "SavedBoundOne" ? 1 : 5;
        int pop = 0x201F | saved << 9;
        var flags = shape == "SavedBoundFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        a.EmitWord((ushort)(0x2F00 | saved));
        a.EmitWord((ushort)(0x2000 | saved << 9 | (shape == "SavedBoundOtherInput" ? 3 : 0)));
        a.EmitWord((ushort)(0x5180 | (threshold & 7) << 9 | (shape == "SavedBoundAdjust" ? saved : 0)));
        a.EmitBranch(M68kCondition.CarryClear, valid);
        a.EmitWord(0x7007);
        End();
        a.Mark(valid);
        if (shape == "SavedBoundOtherEntry") a.Mark("method:entry");
        a.EmitWord((ushort)(saved | (shape switch
        {
            "SavedBoundOver" or "SavedBoundAdjust" => 0x5680,
            "SavedBoundEqual" => 0x5B80,
            "SavedBoundOtherOp" => 0x4480,
            _ => 0x5580
        })));
        a.EmitWord((ushort)(0xB081 | saved << 9));
        a.EmitBranch(shape == "SavedBoundMaximum" ? M68kCondition.CarryClear : M68kCondition.CarrySet, small);
        a.EmitWord(0x2001);
        End();
        a.Mark(small);
        a.EmitWord((ushort)(0x2000 | (shape == "SavedBoundOtherReturn" ? 3 : saved)));
        a.EmitWord((ushort)pop);
        bool keep = shape.StartsWith("SavedBoundOther", StringComparison.Ordinal) && saved != 5 ||
            shape is "SavedBoundOver" or "SavedBoundFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags), keepLiteral: keep);

        void End()
        {
            a.EmitWord((ushort)pop);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, flags, M68kConditionCodeSet.None,
                M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }

    [Theory]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedPointerLong")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "FixedPointerWord")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedPointerLongBase")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedPointerDisp")]
    [CpuBudget(8, 36, 8, 7, 8, 2, 8, 2, "FixedPointerWide")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedPointerNegative")]
    [CpuBudget(8, 36, 8, 7, 8, 2, 8, 2, "FixedPointerHigh")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedPointerLiveBase")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedPointerSame")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedPointerEntry")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedPointerSourceLive")]
    public void FixedPointerStores(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool disp = shape is "FixedPointerDisp" or "FixedPointerNegative" or "FixedPointerHigh";
        bool high = shape is "FixedPointerHigh" or "FixedPointerWide";
        bool word = shape == "FixedPointerWord";
        a.EmitWord((ushort)(high || shape == "FixedPointerLongBase" ? 0x227C : 0x327C));
        if (high || shape == "FixedPointerLongBase") a.EmitWord(high ? (ushort)3 : (ushort)0);
        a.EmitWord(high ? (ushort)0x3000 : (ushort)0x30C0);
        if (shape == "FixedPointerEntry") a.Mark("method:entry");
        a.EmitWord((ushort)((word ? 0x3000 : 0x2000) | (disp ? 0x0348 : 0x0288) |
            (shape == "FixedPointerSame" ? 1 : 0)));
        if (disp) a.EmitWord(shape == "FixedPointerNegative" ? (ushort)0xFFFC :
            high ? (ushort)0 : (ushort)4);
        if (shape == "FixedPointerSourceLive") a.EmitWord(0x2408);
        bool keep = shape is "FixedPointerEntry" or "FixedPointerLiveBase" or "FixedPointerSame";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: shape != "FixedPointerLiveBase", keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "LeafMaskTiny")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "LeafMaskLarge")]
    [CpuBudget(10, 40, 10, 8, 10, 3, 10, 3, "LeafMaskNegative")]
    [CpuBudget(10, 40, 10, 8, 10, 3, 10, 3, "LeafMaskMin")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "LeafMaskOtherSaved")]
    [CpuBudget(14, 64, 14, 13, 14, 7, 14, 7, "LeafMaskLive")]
    [CpuBudget(14, 64, 14, 13, 14, 7, 14, 7, "LeafMaskFlags")]
    [CpuBudget(14, 64, 14, 13, 14, 7, 14, 7, "LeafMaskEntry")]
    [CpuBudget(14, 64, 14, 13, 14, 7, 14, 7, "LeafMaskOtherInput")]
    [CpuBudget(14, 64, 14, 13, 14, 7, 14, 7, "LeafMaskOtherOp")]
    public void MaskedArgumentLeaves(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int saved = shape == "LeafMaskOtherSaved" ? 6 : 2;
        int mask = shape switch
        {
            "LeafMaskLarge" => 127,
            "LeafMaskNegative" => -83,
            "LeafMaskMin" => -128,
            _ => 3
        };
        var live = shape == "LeafMaskFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        a.EmitWord((ushort)(0x2F00 | saved));
        a.EmitWord((ushort)(0x2000 | saved << 9));
        if (shape == "LeafMaskEntry") a.Mark("method:alternate");
        a.EmitWord((ushort)(0x7000 | (mask & 255)));
        a.EmitWord(shape == "LeafMaskOtherInput" ? (ushort)0xB780 : (ushort)0xB380);
        a.EmitWord((ushort)((shape == "LeafMaskOtherOp" ? 0x9080 : 0xD080) | saved));
        a.EmitWord((ushort)(0x201F | saved << 9));
        bool keep = shape is "LeafMaskLive" or "LeafMaskEntry" or "LeafMaskOtherOp" or
            "LeafMaskOtherInput" or "LeafMaskFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape is not ("LeafMaskLive" or "LeafMaskOtherInput"), live,
            CcrMask(live), keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(14, 44, 14, 11, 14, 5, 14, 5, "LeafExitPair")]
    [CpuBudget(22, 56, 22, 17, 22, 6, 22, 6, "LeafExitTriple")]
    [CpuBudget(14, 44, 14, 11, 14, 5, 14, 5, "LeafExitOtherSave")]
    [CpuBudget(16, 46, 16, 10, 16, 5, 16, 5, "LeafExitWithTest")]
    [CpuBudget(20, 68, 20, 16, 20, 7, 20, 7, "LeafExitFirstFlags")]
    [CpuBudget(20, 68, 20, 16, 20, 7, 20, 7, "LeafExitLastFlags")]
    [CpuBudget(22, 74, 22, 18, 22, 8, 22, 8, "LeafExitChanged")]
    [CpuBudget(24, 76, 24, 19, 24, 8, 24, 8, "LeafExitSavedUse")]
    [CpuBudget(20, 68, 20, 16, 20, 7, 20, 7, "LeafExitEntry")]
    [CpuBudget(20, 68, 20, 16, 20, 7, 20, 7, "LeafExitFirstEntry")]
    public void LeavesWithSeveralRestores(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string next = "method:pair:BB1", last = "method:pair:BB2";
        var a = new M68kAssembler();
        int saved = shape == "LeafExitOtherSave" ? 6 : 2;
        int pop = 0x201F | saved << 9;
        var flags = shape == "LeafExitLastFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        a.EmitWord((ushort)(0x2F00 | saved));
        if (shape == "LeafExitFirstEntry") a.Mark("method:entry");
        if (shape == "LeafExitWithTest")
        {
            a.EmitWord(0x0800);
            a.EmitWord(3);
            a.EmitBranch(M68kCondition.Equal, next);
        }
        else
        {
            a.EmitWord(0xE208);
            a.EmitBranch(M68kCondition.CarryClear, next);
        }
        a.EmitWord(0x7007);
        if (shape == "LeafExitChanged") a.EmitWord(0xC142);
        a.EmitWord(0x9081);
        End();
        a.Mark(next);
        if (shape == "LeafExitTriple")
        {
            a.EmitWord(0xE208);
            a.EmitBranch(M68kCondition.CarryClear, last);
            a.EmitWord(0x7029);
            End();
            a.Mark(last);
        }
        if (shape == "LeafExitEntry") a.Mark("method:entry");
        a.EmitWord(0x2001);
        if (shape == "LeafExitSavedUse")
        {
            a.EmitWord(0xC142);
            a.EmitWord(0x9082);
        }
        a.EmitWord((ushort)pop);
        bool keep = shape is "LeafExitFirstEntry" or "LeafExitEntry" or "LeafExitChanged" or
            "LeafExitSavedUse" or "LeafExitFirstFlags" or "LeafExitLastFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            shape == "LeafExitFirstFlags" ? 31 : CcrMask(flags), keepLiteral: keep);

        void End()
        {
            var live = shape == "LeafExitFirstFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
            a.EmitWord((ushort)pop);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, live, M68kConditionCodeSet.None,
                M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }

    [Theory]
    [CpuBudget(16, 220, 16, 43, 16, 24, 16, 24, "LatchExitLong")]
    [CpuBudget(18, 196, 18, 44, 18, 25, 18, 25, "LatchExitWord")]
    [CpuBudget(18, 196, 18, 44, 18, 25, 18, 25, "LatchExitByte")]
    [CpuBudget(16, 248, 16, 57, 16, 24, 16, 24, "LatchExitRead")]
    [CpuBudget(18, 226, 18, 44, 18, 25, 18, 25, "LatchExitAdvance")]
    [CpuBudget(20, 228, 20, 45, 20, 26, 20, 26, "LatchExitDouble")]
    [CpuBudget(18, 234, 18, 47, 18, 25, 18, 25, "LatchExitWideStep")]
    [CpuBudget(18, 284, 18, 67, 18, 39, 18, 39, "LatchExitWrongWidth")]
    [CpuBudget(20, 368, 20, 74, 20, 46, 20, 46, "LatchExitOtherReg")]
    [CpuBudget(18, 312, 18, 67, 18, 39, 18, 39, "LatchExitEntry")]
    [CpuBudget(18, 284, 18, 74, 18, 39, 18, 39, "LatchExitOtherFlag")]
    [CpuBudget(18, 312, 18, 67, 18, 39, 18, 39, "LatchExitReturnFlag")]
    public void CountDownBranchFlags(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string head = "method:latch:BB1", end = "method:latch:BB2";
        var a = new M68kAssembler();
        int width = shape switch { "LatchExitByte" => 0, "LatchExitWord" => 0x40, _ => 0x80 };
        var live = shape == "LatchExitReturnFlag" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        a.EmitWord(0x0280);
        a.EmitWord(0);
        a.EmitWord(7);
        if (shape == "LatchExitAdvance") a.EmitWord(0x4480);
        if (shape == "LatchExitDouble") a.EmitWord(0xD080);
        if (shape == "LatchExitWideStep") a.EmitWord(0xE788);
        a.Mark(head);
        a.EmitWord((ushort)(0x4A00 | width));
        a.EmitBranch(M68kCondition.Equal, end);
        if (shape == "LatchExitRead") a.EmitWord(0x2210);
        else if (shape == "LatchExitOtherFlag") a.EmitWord(0x55C1);
        else a.EmitWord(0xD280);
        a.EmitWord((ushort)(shape switch
        {
            "LatchExitAdvance" => 0x5280,
            "LatchExitDouble" => 0x5580,
            "LatchExitWideStep" => 0x5180,
            "LatchExitWrongWidth" => 0x5340,
            _ => 0x5300 | width
        }));
        if (shape == "LatchExitOtherReg") a.EmitWord(0x5283);
        if (shape == "LatchExitEntry") a.Mark("method:entry");
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(end);
        bool keep = shape is "LatchExitWrongWidth" or "LatchExitOtherReg" or "LatchExitEntry" or
            "LatchExitOtherFlag" or "LatchExitReturnFlag";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            sameSize: shape is "LatchExitByte" or "LatchExitWord" or "LatchExitDouble", keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "CmpDestinationData")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "CmpDestinationAddress")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "CmpDestinationSameAddress")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "CmpDestinationOther")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "CmpDestinationHigh")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "CmpDestinationLive")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "CmpDestinationWord")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "CmpDestinationSelf")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "CmpDestinationStack")]
    [CpuBudget(6, 26, 6, 6, 6, 3, 6, 3, "CmpDestinationEntry")]
    public void AddressCompareDestination(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int address = shape switch { "CmpDestinationOther" => 1, "CmpDestinationHigh" => 6,
            "CmpDestinationStack" => 7, _ => 0 };
        int temp = shape == "CmpDestinationHigh" ? 7 : 3;
        int source = shape switch { "CmpDestinationAddress" => 9, "CmpDestinationSameAddress" => 8,
            "CmpDestinationSelf" => temp, _ => 0 };
        a.EmitWord((ushort)(0x2008 | temp << 9 | address));
        if (shape == "CmpDestinationEntry") a.Mark("method:compare");
        a.EmitWord((ushort)((shape == "CmpDestinationWord" ? 0xB040 : 0xB080) | temp << 9 | source));
        bool keep = shape is "CmpDestinationLive" or "CmpDestinationWord" or "CmpDestinationSelf" or
            "CmpDestinationEntry" or "CmpDestinationStack";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: keep, deadData: shape == "CmpDestinationLive" ? 0 : 1 << temp);
    }

    [Theory]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepAdd")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepSub")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressStepWord")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "AddressStepSign")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepCopy")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepEight")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "AddressStepNarrow")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "AddressStepOther")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "AddressStepWidth")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "AddressStepEntry")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "AddressStepLive")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "AddressStepFlags")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepFinalFlags")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "AddressStepExtend")]
    public void SharedAddressAndDataSteps(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int step = shape switch
        {
            "AddressStepSub" => 0x5580,
            "AddressStepSign" => 0x5340,
            "AddressStepWord" or "AddressStepNarrow" => 0x5240,
            "AddressStepEight" => 0x5080,
            _ => 0x5280
        };
        bool word = shape is "AddressStepSign" or "AddressStepWord";
        bool subtract = shape is "AddressStepSub" or "AddressStepSign";
        int address = subtract ? 0 : 1;
        a.EmitWord(0x2200);
        a.EmitWord((ushort)(step | 1));
        if (shape == "AddressStepEntry") a.Mark("method:second");
        a.EmitWord((ushort)((subtract ? 0x90C1 : 0xD0C1) | (word ? 0 : 0x100) | address << 9));
        a.EmitWord((ushort)(shape switch
        {
            "AddressStepCopy" or "AddressStepFlags" => 0x2001,
            "AddressStepOther" => 0x5480,
            "AddressStepWidth" => 0x5240,
            _ => step
        }));
        var live = shape switch
        {
            "AddressStepExtend" => M68kConditionCodeSet.Extend,
            "AddressStepFlags" or "AddressStepFinalFlags" => M68kConditionCodeSet.All,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is "AddressStepNarrow" or "AddressStepOther" or "AddressStepWidth" or
            "AddressStepEntry" or "AddressStepLive" or "AddressStepFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "AddressStepLive", live,
            CcrMask(live), keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(16, 138, 16, 31, 16, 13, 16, 13, "CountReadAdd")]
    [CpuBudget(16, 138, 16, 31, 16, 13, 16, 13, "CountReadSubtract")]
    [CpuBudget(18, 150, 18, 31, 18, 13, 18, 13, "CountReadLong")]
    [CpuBudget(16, 34, 16, 9, 16, 4, 16, 4, "CountReadZero")]
    [CpuBudget(16, 138, 16, 31, 16, 13, 16, 13, "CountReadOtherSaved")]
    [CpuBudget(22, 148, 22, 37, 22, 16, 22, 16, "CountReadWord")]
    [CpuBudget(22, 166, 22, 37, 22, 16, 22, 16, "CountReadEntry")]
    [CpuBudget(22, 166, 22, 37, 22, 16, 22, 16, "CountReadExit")]
    [CpuBudget(24, 174, 24, 38, 24, 17, 24, 17, "CountReadLive")]
    [CpuBudget(22, 166, 22, 37, 22, 16, 22, 16, "CountReadFlags")]
    [CpuBudget(20, 154, 20, 34, 20, 16, 20, 16, "CountReadIndirect")]
    [CpuBudget(20, 154, 20, 34, 20, 16, 20, 16, "CountReadPost")]
    [CpuBudget(22, 166, 22, 37, 22, 16, 22, 16, "CountReadStack")]
    [CpuBudget(22, 184, 22, 37, 22, 16, 22, 16, "CountReadStore")]
    public void SavedCountersAcrossFixedReads(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string body = "method:accum:BB1", exit = "method:accum:BB2";
        var a = new M68kAssembler();
        int saved = shape == "CountReadOtherSaved" ? 6 : 2;
        var live = shape == "CountReadFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        a.EmitWord((ushort)(shape == "CountReadZero" ? 0x7000 : 0x7003));
        a.EmitWord((ushort)(0x2F00 | saved));
        a.EmitWord((ushort)(0x2000 | saved << 9));
        a.EmitBranch(M68kCondition.Equal, exit);
        a.Mark(body);
        if (shape == "CountReadEntry") a.Mark("method:entry");
        switch (shape)
        {
            case "CountReadLong": a.EmitWord(0xD2B9); a.EmitWord(3); a.EmitWord(0x3000); break;
            case "CountReadStack": a.EmitWord(0xD2AF); a.EmitWord(4); break;
            case "CountReadIndirect": a.EmitWord(0xD290); break;
            case "CountReadPost": a.EmitWord(0xD298); break;
            case "CountReadWord": a.EmitWord(0xD278); a.EmitWord(0x3040); break;
            case "CountReadStore": a.EmitWord(0xD3B8); a.EmitWord(0x3040); break;
            default:
                a.EmitWord((ushort)(shape == "CountReadSubtract" ? 0x92B8 : 0xD2B8));
                a.EmitWord(0x3040);
                break;
        }
        a.EmitWord((ushort)(0x5380 | saved));
        a.EmitBranch(M68kCondition.NotEqual, body);
        a.Mark(exit);
        if (shape == "CountReadExit") a.Mark("method:second");
        if (shape == "CountReadLive") a.EmitWord(0xD280);
        a.EmitWord(0x2001);
        a.EmitWord((ushort)(0x201F | saved << 9));
        bool keep = shape is not ("CountReadAdd" or "CountReadSubtract" or "CountReadLong" or
            "CountReadZero" or "CountReadOtherSaved");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live), keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "FixedLiteralByte")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "FixedLiteralWord")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralLong")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralInverted")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralNegative")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralZero")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralPositive")]
    [CpuBudget(10, 40, 10, 8, 10, 3, 10, 3, "FixedLiteralAbsLong")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "FixedLiteralNear")]
    [CpuBudget(14, 56, 14, 13, 14, 5, 14, 5, "FixedLiteralReload")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "FixedLiteralLive")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "FixedLiteralEntry")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "FixedLiteralAccess")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "FixedLiteralEffects")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "FixedLiteralOther")]
    public void AbsoluteStoresAcrossLiteralSetup(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int source = shape is "FixedLiteralInverted" or "FixedLiteralZero" ? 6 : 1;
        int value = shape switch
        {
            "FixedLiteralZero" => 0,
            "FixedLiteralInverted" => -1,
            "FixedLiteralNegative" => -120,
            "FixedLiteralPositive" => 127,
            _ => 42
        };
        bool wide = shape == "FixedLiteralAbsLong";
        if (wide) { a.EmitWord(0x227C); a.EmitLong(0x32FF8); }
        else { a.EmitWord(0x327C); a.EmitWord(0x3040); }
        if (shape == "FixedLiteralEntry") a.Mark("method:entry");
        if (shape == "FixedLiteralEffects")
            a.SetInstructionEffects(a.Offset, new(0, 2, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)(0x7000 | source << 9 | (value & 255)));
        if (shape == "FixedLiteralAccess") a.Mark("method:access");
        int opcode = shape switch
        {
            "FixedLiteralByte" => 0x1340,
            "FixedLiteralWord" => 0x3340,
            "FixedLiteralNear" => 0x2280,
            _ => 0x2340
        };
        a.EmitWord((ushort)(opcode | (shape == "FixedLiteralOther" ? 3 : source)));
        if (opcode != 0x2280) a.EmitWord(shape == "FixedLiteralNegative" ? (ushort)0xFFF8 : (ushort)8);
        if (shape == "FixedLiteralReload") a.EmitWord(0x2611);
        bool keep = shape is "FixedLiteralEntry" or "FixedLiteralAccess" or "FixedLiteralLive" or
            "FixedLiteralEffects" or "FixedLiteralReload" or "FixedLiteralOther";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, deadBase: shape != "FixedLiteralLive", keepLiteral: keep);
    }

    // The dataflow bit numbers differ from the CPU's XNZVC layout.
    private static int CcrMask(M68kConditionCodeSet live) =>
        ((live & M68kConditionCodeSet.Extend) != 0 ? 16 : 0) |
        ((live & M68kConditionCodeSet.Negative) != 0 ? 8 : 0) |
        ((live & M68kConditionCodeSet.Zero) != 0 ? 4 : 0) |
        ((live & M68kConditionCodeSet.Overflow) != 0 ? 2 : 0) |
        ((live & M68kConditionCodeSet.Carry) != 0 ? 1 : 0);

    [Theory]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetAdd")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetSubtract")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetImmediate")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetOffset")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetNegative")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "FixedOffsetLiveAddress")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetInPlace")]
    [CpuBudget(14, 44, 14, 10, 14, 4, 14, 4, "FixedOffsetFlags")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetDeadResult")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FixedOffsetExtend")]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "FixedOffsetBig")]
    [CpuBudget(16, 56, 16, 13, 16, 5, 16, 5, "FixedOffsetUnrelated")]
    [CpuBudget(18, 64, 18, 14, 18, 6, 18, 6, "FixedOffsetShift")]
    [CpuBudget(16, 52, 16, 13, 16, 5, 16, 5, "FixedOffsetNarrow")]
    [CpuBudget(16, 56, 16, 13, 16, 5, 16, 5, "FixedOffsetEntry")]
    [CpuBudget(16, 56, 16, 13, 16, 5, 16, 5, "FixedOffsetUse")]
    [CpuBudget(16, 56, 16, 13, 16, 5, 16, 5, "FixedOffsetEffect")]
    [CpuBudget(18, 60, 18, 14, 18, 5, 18, 5, "FixedOffsetFixup")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "FixedOffsetWordInput")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetSmallBase")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "FixedOffsetHighBase")]
    public void AbsoluteBaseAndDisplacement(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool subtract = shape == "FixedOffsetSubtract";
        bool absolute = shape == "FixedOffsetBig";
        uint basis = shape switch
        {
            "FixedOffsetOffset" => 0xFFFF8FF8,
            "FixedOffsetNegative" => 0x10000,
            "FixedOffsetBig" => 0x13000,
            "FixedOffsetSmallBase" => 0x3008,
            "FixedOffsetHighBase" => 0x20000,
            _ => 0xFFFF9000
        };
        uint displacement = unchecked((absolute ? 0x33000u : 0x3040u) - basis);
        if (subtract) displacement = unchecked(0u - displacement);
        if (shape == "FixedOffsetFixup")
        {
            a.EmitWord(0x227C);
            a.EmitAddress("base", external: true);
        }
        else if (basis == unchecked((uint)(short)basis))
        {
            a.EmitWord(0x327C);
            a.EmitWord((ushort)basis);
        }
        else { a.EmitWord(0x227C); a.EmitLong(basis); }
        if (shape == "FixedOffsetEntry") a.Mark("method:entry");
        if (shape == "FixedOffsetImmediate") { a.EmitWord(0xD3FC); a.EmitLong(displacement); }
        else if (shape == "FixedOffsetSmallBase") { a.EmitWord(0x43E9); a.EmitWord((ushort)displacement); }
        else
        {
            if (shape == "FixedOffsetEffect")
                a.SetInstructionEffects(a.Offset, new(0, 2, 0, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            a.EmitWord(0x223C);
            a.EmitLong(displacement);
            if (shape == "FixedOffsetUse") a.Mark("method:add");
            if (shape == "FixedOffsetShift") a.EmitWord(0xD481);
            a.EmitWord((ushort)(subtract ? 0x93C1 : 0xD3C1));
        }
        if (shape != "FixedOffsetFlags" && shape != "FixedOffsetExtend")
        {
            a.EmitWord((ushort)(shape switch
            {
                "FixedOffsetUnrelated" or "FixedOffsetDeadResult" => 0x2611,
                "FixedOffsetNarrow" => 0x3211,
                "FixedOffsetWordInput" => 0x1011,
                "FixedOffsetInPlace" => 0x2251,
                _ => 0x2211
            }));
        }
        var flags = shape == "FixedOffsetExtend" ? M68kConditionCodeSet.Extend :
            shape == "FixedOffsetInPlace" ? M68kConditionCodeSet.None : M68kConditionCodeSet.All;
        bool scratch = shape is "FixedOffsetDeadResult" or "FixedOffsetInPlace" or "FixedOffsetFlags" or
            "FixedOffsetExtend" or "FixedOffsetWordInput";
        bool keep = shape is "FixedOffsetFlags" or "FixedOffsetUnrelated" or "FixedOffsetNarrow" or
            "FixedOffsetShift" or "FixedOffsetEntry" or "FixedOffsetUse" or "FixedOffsetEffect" or "FixedOffsetFixup";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, flags,
            CcrMask(flags), deadBase: shape is not ("FixedOffsetLiveAddress" or "FixedOffsetInPlace" or
                "FixedOffsetExtend" or "FixedOffsetFlags"), keepLiteral: keep,
            symbols: new Dictionary<string, uint> { ["base"] = basis });
    }

    [Theory]
    [CpuBudget(12, 46, 16, 16, 12, 5, 12, 5, "DirectSwapData")]
    [CpuBudget(12, 46, 16, 16, 12, 5, 12, 5, "DirectSwapAddress")]
    [CpuBudget(12, 46, 16, 16, 12, 5, 12, 5, "DirectSwapMixed")]
    [CpuBudget(14, 50, 18, 17, 14, 6, 14, 6, "DirectSwapOtherCount")]
    [CpuBudget(18, 586, 18, 146, 18, 79, 18, 79, "DirectSwapKeepCount")]
    [CpuBudget(18, 586, 18, 146, 18, 79, 18, 79, "DirectSwapFlags")]
    [CpuBudget(18, 586, 18, 146, 18, 79, 18, 79, "DirectSwapExtend")]
    [CpuBudget(18, 586, 18, 146, 18, 79, 18, 79, "DirectSwapEntry")]
    [CpuBudget(18, 586, 18, 146, 18, 79, 18, 79, "DirectSwapMidEntry")]
    [CpuBudget(18, 526, 18, 146, 18, 79, 18, 79, "DirectSwapNarrow")]
    [CpuBudget(20, 592, 20, 147, 20, 80, 20, 80, "DirectSwapAdvance")]
    public void DirectCountdownExchange(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string head = "method:directSwap:BB1", end = "method:directSwap:BB3";
        var a = new M68kAssembler();
        int counter = shape == "DirectSwapOtherCount" ? 4 : 0;
        if (counter != 0) a.EmitWord(0x2800);
        a.EmitWord((ushort)(0x0280 | counter));
        a.EmitLong(15);
        if (shape == "DirectSwapAdvance") a.EmitWord(0x4480);
        a.Mark(head);
        a.EmitWord((ushort)(0x4A80 | counter));
        a.EmitBranch(M68kCondition.Equal, end);
        if (shape == "DirectSwapEntry") a.Mark("method:entry");
        a.EmitWord((ushort)(shape switch
        {
            "DirectSwapNarrow" => 0x5340,
            "DirectSwapAdvance" => 0x5280,
            _ => 0x5380 | counter
        }));
        if (shape == "DirectSwapMidEntry") a.Mark("method:mid");
        a.EmitWord(shape switch
        {
            "DirectSwapData" => 0xC342,
            "DirectSwapAddress" => 0xC149,
            _ => 0xC388
        });
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(end);
        var live = shape switch
        {
            "DirectSwapFlags" => M68kConditionCodeSet.All,
            "DirectSwapExtend" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is not ("DirectSwapMixed" or "DirectSwapData" or "DirectSwapAddress" or "DirectSwapOtherCount");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            keepLiteral: keep, deadData: shape == "DirectSwapKeepCount" ? 0 : 1 << counter);
    }

    [Theory]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityAdd")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentitySub")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityWord")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityByte")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityOr")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityXor")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityAnd")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "IdentityAndWord")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityWrongValue")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityRedefined")]
    [CpuBudget(10, 40, 10, 8, 10, 5, 10, 5, "IdentityPartial")]
    [CpuBudget(10, 44, 10, 8, 10, 5, 10, 5, "IdentityRamp")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityOperandCarry")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityExtend")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityMidEntry")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "IdentityEffect")]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "IdentityGuard")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "IdentityOtherInput")]
    public void IdentityAcrossInstructions(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string skip = "method:input:BB2";
        var a = new M68kAssembler();
        if (shape == "IdentityOtherInput")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, skip);
        }
        a.EmitWord((ushort)(shape switch
        {
            "IdentityAnd" or "IdentityAndWord" => 0x76FF,
            "IdentityWrongValue" => 0x7601,
            _ => 0x7600
        }));
        a.EmitWord(0x5480);
        if (shape == "IdentityGuard") a.EmitBranch(M68kCondition.Equal, skip);
        if (shape == "IdentityMidEntry") a.Mark("method:entry");
        if (shape == "IdentityRedefined") a.EmitWord(0x2601);
        if (shape == "IdentityPartial") a.EmitWord(0x1601);
        if (shape == "IdentityRamp") a.EmitWord(0x5283);
        if (shape == "IdentityOtherInput") a.Mark(skip);
        if (shape == "IdentityEffect")
            a.SetInstructionEffects(a.Offset, new(9, 1, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        a.EmitWord(shape switch
        {
            "IdentitySub" => 0x9083,
            "IdentityWord" => 0xD043,
            "IdentityByte" => 0xD003,
            "IdentityOr" => 0x8083,
            "IdentityXor" => 0xB780,
            "IdentityAnd" => 0xC083,
            "IdentityAndWord" => 0xC043,
            _ => 0xD083
        });
        if (shape == "IdentityGuard")
        {
            a.EmitWord(0x5484);
            a.Mark(skip);
        }
        var flags = shape switch
        {
            "IdentityOperandCarry" => M68kConditionCodeSet.Carry,
            "IdentityExtend" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is "IdentityWrongValue" or "IdentityPartial" or "IdentityRamp" or
            "IdentityOperandCarry" or "IdentityExtend" or "IdentityMidEntry" or "IdentityEffect" or "IdentityOtherInput";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(18, 276, 18, 57, 18, 26, 18, 26, "SinkFinalRead")]
    [CpuBudget(18, 248, 18, 57, 18, 26, 18, 26, "SinkFinalWord")]
    [CpuBudget(18, 248, 18, 57, 18, 26, 18, 26, "SinkFinalByte")]
    [CpuBudget(20, 304, 20, 64, 20, 26, 20, 26, "SinkFinalFar")]
    [CpuBudget(18, 276, 18, 57, 18, 26, 18, 26, "SinkFinalDifferent")]
    [CpuBudget(20, 356, 20, 70, 20, 39, 20, 39, "SinkFinalLiveIn")]
    [CpuBudget(22, 412, 22, 88, 22, 48, 22, 48, "SinkFinalCarry")]
    [CpuBudget(22, 412, 22, 88, 22, 48, 22, 48, "SinkFinalTestExit")]
    [CpuBudget(22, 412, 22, 88, 22, 48, 22, 48, "SinkFinalIndexLive")]
    [CpuBudget(22, 412, 22, 88, 22, 48, 22, 48, "SinkFinalExtraEntry")]
    public void FinalLiteralAfterRepeatedLoad(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string head = "method:sink:BB1", end = "method:sink:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "7807C0847400");
        a.Mark(head);
        a.EmitWord(0xB480);
        a.EmitBranch(M68kCondition.CarryClear, end);
        if (shape == "SinkFinalLiveIn") a.EmitWord(0xD681);
        bool far = shape == "SinkFinalFar";
        a.EmitWord(shape switch
        {
            "SinkFinalByte" => 0x1238,
            "SinkFinalWord" => 0x3238,
            "SinkFinalFar" => 0x2239,
            "SinkFinalDifferent" => 0x2A38,
            _ => 0x2238
        });
        if (far) a.EmitWord(3);
        a.EmitWord(0x3040);
        if (shape == "SinkFinalExtraEntry") a.Mark("method:entry");
        a.EmitWord(0x7205);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(end);
        var live = shape switch
        {
            "SinkFinalCarry" => M68kConditionCodeSet.Extend,
            "SinkFinalTestExit" => M68kConditionCodeSet.All,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is "SinkFinalCarry" or "SinkFinalTestExit" or "SinkFinalExtraEntry" or "SinkFinalIndexLive";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            deadData: shape == "SinkFinalIndexLive" ? 1 : 5, keepLiteral: keep);
        if (!keep && shape != "SinkFinalLiveIn") Assert.EndsWith("72054E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadAddByteNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadAddBytePost")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadAddWordNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadAddWordPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadAddLongNear")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "SavedReadAddLongPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadAddLongOffset")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadAndByteNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadAndBytePost")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadAndWordNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadAndWordPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadAndLongNear")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "SavedReadAndLongPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadAndLongOffset")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadOrByteNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadOrBytePost")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadOrWordNear")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "SavedReadOrWordPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadOrLongNear")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "SavedReadOrLongPost")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "SavedReadOrLongOffset")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "SavedReadFar")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "SavedReadIndirect")]
    [CpuBudget(4, 32, 4, 8, 4, 2, 4, 2, "SavedReadPre")]
    [CpuBudget(6, 36, 6, 8, 6, 2, 6, 2, "SavedReadIndexed")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "SavedReadKeepUpper")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "SavedReadReturnTemp")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "SavedReadXor")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "SavedReadDifference")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "SavedReadChangedSize")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "SavedReadPartialCopy")]
    [CpuBudget(14, 58, 14, 12, 14, 6, 14, 6, "SavedReadThroughTemp")]
    [CpuBudget(10, 48, 10, 10, 10, 4, 10, 4, "SavedReadBaseOld")]
    public void SavedOperandRead(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var (input, expected) = shape switch
        {
            "SavedReadAddByteNear" => ("120010383040D001", "D0383040"),
            "SavedReadAddBytePost" => ("12001018D001", "D018"),
            "SavedReadAddWordNear" => ("320030383040D041", "D0783040"),
            "SavedReadAddWordPost" => ("32003018D041", "D058"),
            "SavedReadAddLongNear" => ("220020383040D081", "D0B83040"),
            "SavedReadAddLongPost" => ("22002018D081", "D098"),
            "SavedReadAddLongOffset" => ("220020280004D081", "D0A80004"),
            "SavedReadAndByteNear" => ("120010383040C001", "C0383040"),
            "SavedReadAndBytePost" => ("12001018C001", "C018"),
            "SavedReadAndWordNear" => ("320030383040C041", "C0783040"),
            "SavedReadAndWordPost" => ("32003018C041", "C058"),
            "SavedReadAndLongNear" => ("220020383040C081", "C0B83040"),
            "SavedReadAndLongPost" => ("22002018C081", "C098"),
            "SavedReadAndLongOffset" => ("220020280004C081", "C0A80004"),
            "SavedReadOrByteNear" => ("1200103830408001", "80383040"),
            "SavedReadOrBytePost" => ("120010188001", "8018"),
            "SavedReadOrWordNear" => ("3200303830408041", "80783040"),
            "SavedReadOrWordPost" => ("320030188041", "8058"),
            "SavedReadOrLongNear" => ("2200203830408081", "80B83040"),
            "SavedReadOrLongPost" => ("220020188081", "8098"),
            "SavedReadOrLongOffset" => ("2200202800048081", "80A80004"),
            "SavedReadFar" => ("2200203900033040D081", "D0B900033040"),
            "SavedReadIndirect" => ("22002010D081", "D090"),
            "SavedReadPre" => ("22002020D081", "D0A0"),
            "SavedReadIndexed" => ("220020302000D081", "D0B02000"),
            "SavedReadKeepUpper" => ("220030383040C041", "C0783040"),
            "SavedReadReturnTemp" => ("220020383040D081", "220020383040D081"),
            "SavedReadXor" => ("220020383040B380", "220020383040B380"),
            "SavedReadDifference" => ("2200203830409081", "2200203830409081"),
            "SavedReadChangedSize" => ("220020383040D041", "220020383040D041"),
            "SavedReadPartialCopy" => ("120020383040D081", "120020383040D081"),
            "SavedReadThroughTemp" => ("7806C084220020301000D081", "7806C084220020301000D081"),
            "SavedReadBaseOld" => ("7806C084220020300000D081", "7806C084D0B00000"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch: shape != "SavedReadReturnTemp");
    }

    [Theory]
    [CpuBudget(18, 368, 18, 76, 18, 46, 18, 46, "LoopBorrowBasic")]
    [CpuBudget(18, 368, 18, 76, 18, 46, 18, 46, "LoopBorrowTwo")]
    [CpuBudget(18, 368, 18, 76, 18, 46, 18, 46, "LoopBorrowEight")]
    [CpuBudget(20, 432, 20, 84, 20, 54, 20, 54, "LoopBorrowMiddle")]
    [CpuBudget(20, 432, 20, 84, 20, 54, 20, 54, "LoopBorrowBefore")]
    [CpuBudget(24, 484, 24, 93, 24, 63, 24, 63, "LoopBorrowReadX")]
    [CpuBudget(24, 484, 24, 93, 24, 63, 24, 63, "LoopBorrowReadFloor")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowLiveX")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowLiveFloor")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowFlags")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowCarry")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowUnequal")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowSigned")]
    [CpuBudget(22, 420, 22, 85, 22, 55, 22, 55, "LoopBorrowInterior")]
    [CpuBudget(22, 388, 22, 85, 22, 55, 22, 55, "LoopBorrowNarrow")]
    public void LoopThresholdBorrow(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string body = "method:borrow:BB1", latch = "method:borrow:BB2", done = "method:borrow:BB3";
        int floor = shape == "LoopBorrowEight" ? 7 : 2;
        int step = shape switch
        {
            "LoopBorrowTwo" => 2,
            "LoopBorrowUnequal" => 4,
            _ => floor + 1
        };
        EmitSequence(a, "78007608");
        a.EmitWord((ushort)(0x7400 | floor));
        a.EmitBranch(M68kCondition.True, latch);
        a.Mark(body);
        a.EmitWord(0xB082);
        a.EmitBranch(shape switch
        {
            "LoopBorrowTwo" => M68kCondition.CarrySet,
            "LoopBorrowSigned" => M68kCondition.LessOrEqual,
            _ => M68kCondition.LowerOrSame
        }, done);
        if (shape == "LoopBorrowInterior") a.Mark("method:borrowAlternate");
        if (shape == "LoopBorrowReadX") a.EmitWord(0xD280);
        if (shape == "LoopBorrowReadFloor") a.EmitWord(0xD282);
        if (shape == "LoopBorrowBefore") a.EmitWord(0xD284);
        a.EmitWord((ushort)((shape == "LoopBorrowNarrow" ? 0x5140 : 0x5180) | (step & 7) << 9));
        if (shape == "LoopBorrowMiddle") a.EmitWord(0xD284);
        a.EmitWord(0x5284);
        a.Mark(latch);
        a.EmitWord(0xB883);
        a.EmitBranch(M68kCondition.CarrySet, body);
        a.Mark(done);
        var live = shape switch
        {
            "LoopBorrowFlags" => M68kConditionCodeSet.All,
            "LoopBorrowCarry" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is not ("LoopBorrowBasic" or "LoopBorrowTwo" or "LoopBorrowEight" or
            "LoopBorrowMiddle" or "LoopBorrowBefore");
        int dead = shape == "LoopBorrowLiveX" ? 4 : shape == "LoopBorrowLiveFloor" ? 1 : 5;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            deadData: dead, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(18, 146, 18, 31, 18, 14, 18, 14, "ShiftCountHalf")]
    [CpuBudget(18, 146, 18, 31, 18, 14, 18, 14, "ShiftCountSignedHalf")]
    [CpuBudget(18, 998, 18, 207, 18, 89, 18, 89, "ShiftCountTimesFour")]
    [CpuBudget(22, 200, 22, 44, 22, 22, 22, 22, "ShiftCountByte")]
    [CpuBudget(22, 200, 22, 43, 22, 22, 22, 22, "ShiftCountWord")]
    [CpuBudget(22, 202, 22, 44, 22, 22, 22, 22, "ShiftCountInputLive")]
    [CpuBudget(22, 202, 22, 44, 22, 22, 22, 22, "ShiftCountIndexLive")]
    [CpuBudget(22, 202, 22, 44, 22, 22, 22, 22, "ShiftCountKeepFlags")]
    [CpuBudget(22, 202, 22, 44, 22, 22, 22, 22, "ShiftCountKeepExtend")]
    [CpuBudget(22, 202, 22, 44, 22, 22, 22, 22, "ShiftCountSecondary")]
    [CpuBudget(24, 170, 24, 36, 24, 19, 24, 19, "ShiftCountChanging")]
    public void ShiftedTripGuard(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string head = "method:shiftCount:BB1", exit = "method:shiftCount:BB2";
        var a = new M68kAssembler();
        EmitSequence(a, "7407C0827400");
        a.EmitWord(shape switch
        {
            "ShiftCountSignedHalf" => 0xE280,
            "ShiftCountTimesFour" => 0xE588,
            "ShiftCountByte" => 0xE208,
            "ShiftCountWord" => 0xE248,
            _ => 0xE288
        });
        a.Mark(head);
        a.EmitWord(0xB480);
        a.EmitBranch(M68kCondition.CarryClear, exit);
        if (shape == "ShiftCountSecondary") a.Mark("method:readMore");
        EmitSequence(a, "22383040");
        if (shape == "ShiftCountChanging") a.EmitWord(0x5380);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        var live = shape switch
        {
            "ShiftCountKeepFlags" => M68kConditionCodeSet.All,
            "ShiftCountKeepExtend" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is not ("ShiftCountHalf" or "ShiftCountSignedHalf" or "ShiftCountTimesFour");
        int dead = shape == "ShiftCountInputLive" ? 4 : shape == "ShiftCountIndexLive" ? 1 : 5;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            deadData: dead, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(24, 448, 24, 87, 24, 55, 24, 55, "BorrowAddressBasic")]
    [CpuBudget(22, 444, 22, 87, 22, 55, 22, 55, "BorrowAddressTwo")]
    [CpuBudget(24, 84, 24, 20, 24, 9, 24, 9, "BorrowAddressZero")]
    [CpuBudget(24, 448, 24, 87, 24, 55, 24, 55, "BorrowAddressStaged")]
    [CpuBudget(30, 532, 30, 104, 30, 72, 30, 72, "BorrowAddressStagedKept")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressLiveAddress")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressFlags")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressCarry")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressLiveFloor")]
    [CpuBudget(30, 564, 30, 104, 30, 72, 30, 72, "BorrowAddressReadFloor")]
    [CpuBudget(28, 482, 28, 96, 28, 64, 28, 64, "BorrowAddressNotLatch")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressInside")]
    [CpuBudget(30, 564, 30, 104, 30, 72, 30, 72, "BorrowAddressReadAddress")]
    [CpuBudget(30, 564, 30, 104, 30, 72, 30, 72, "BorrowAddressReadAfter")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressDifferent")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressNarrow")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressNamed")]
    [CpuBudget(26, 456, 26, 88, 26, 56, 26, 56, "BorrowAddressBefore")]
    [CpuBudget(30, 508, 30, 97, 30, 65, 30, 65, "BorrowAddressOldValue")]
    [CpuBudget(30, 508, 30, 97, 30, 65, 30, 65, "BorrowAddressFreshUse")]
    [CpuBudget(28, 500, 28, 96, 28, 64, 28, 64, "BorrowAddressOffset")]
    [CpuBudget(24, 84, 24, 20, 24, 9, 24, 9, "BorrowAddressZeroStaged")]
    public void AddressCounterBorrow(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string body = "method:address:BB1", latch = "method:address:BB2", done = "method:address:BB3";
        var a = new M68kAssembler();
        bool staged = shape is "BorrowAddressStaged" or "BorrowAddressStagedKept" or "BorrowAddressZeroStaged";
        if (shape == "BorrowAddressBefore") a.EmitWord(0xD280);
        EmitSequence(a, shape switch
        {
            "BorrowAddressZero" or "BorrowAddressZeroStaged" => "22782FFC",
            "BorrowAddressTwo" => "2250",
            "BorrowAddressOffset" => "22680004",
            _ => "22783040"
        });
        if (shape == "BorrowAddressOldValue") a.EmitWord(0xD282);
        if (shape == "BorrowAddressFreshUse") a.EmitWord(0xD289);
        if (shape == "BorrowAddressNamed") a.Mark("method:extra");
        EmitSequence(a, "780076087406");
        a.EmitBranch(M68kCondition.True, latch);
        a.Mark(body);
        EmitSequence(a, staged ? "2A09BA82" : "B3C2");
        a.EmitBranch(shape == "BorrowAddressTwo" ? M68kCondition.CarrySet : M68kCondition.LowerOrSame, done);
        if (shape == "BorrowAddressInside") a.Mark("method:alternate");
        if (shape == "BorrowAddressReadAddress") a.EmitWord(0xD289);
        if (shape == "BorrowAddressReadFloor") a.EmitWord(0xD282);
        a.EmitWord(0x5886);
        a.EmitWord(shape switch
        {
            "BorrowAddressDifferent" => (ushort)0x5D89,
            "BorrowAddressNarrow" => (ushort)0x5F49,
            "BorrowAddressTwo" => (ushort)0x5D89,
            _ => (ushort)0x5F89
        });
        if (shape == "BorrowAddressReadAfter") a.EmitWord(0xD289);
        a.EmitWord(0x5284);
        a.Mark(latch);
        a.EmitWord(shape == "BorrowAddressNotLatch" ? (ushort)0xB843 : (ushort)0xB883);
        a.EmitBranch(M68kCondition.CarrySet, body);
        a.Mark(done);
        var live = shape switch
        {
            "BorrowAddressFlags" => M68kConditionCodeSet.All,
            "BorrowAddressCarry" => M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        bool keep = shape is not ("BorrowAddressBasic" or "BorrowAddressTwo" or "BorrowAddressZero" or
            "BorrowAddressStaged" or "BorrowAddressZeroStaged" or "BorrowAddressBefore");
        int dead = shape == "BorrowAddressLiveFloor" ? 0 : shape is "BorrowAddressStaged" or "BorrowAddressZeroStaged" ? 36 : 4;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, CcrMask(live),
            deadBase: shape != "BorrowAddressLiveAddress", deadData: dead, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordAddB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordAddW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectWordAddL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordSubB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordSubW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectWordSubL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordAndB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordAndW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectWordAndL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordOrB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectWordOrW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectWordOrL")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectWordCmpB")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectWordCmpW")]
    [CpuBudget(6, 34, 6, 7, 6, 2, 6, 2, "DirectWordCmpL")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongAddB")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongAddW")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "DirectLongAddL")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongSubB")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongSubW")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "DirectLongSubL")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongAndB")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongAndW")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "DirectLongAndL")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongOrB")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "DirectLongOrW")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "DirectLongOrL")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "DirectLongCmpB")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "DirectLongCmpW")]
    [CpuBudget(8, 38, 8, 7, 8, 2, 8, 2, "DirectLongCmpL")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexAddB")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexAddW")]
    [CpuBudget(6, 36, 6, 8, 6, 2, 6, 2, "DirectIndexAddL")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexSubB")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexSubW")]
    [CpuBudget(6, 36, 6, 8, 6, 2, 6, 2, "DirectIndexSubL")]
    [CpuBudget(6, 30, 6, 9, 6, 2, 6, 2, "DirectIndexAndB")]
    [CpuBudget(6, 30, 6, 9, 6, 2, 6, 2, "DirectIndexAndW")]
    [CpuBudget(6, 36, 6, 9, 6, 2, 6, 2, "DirectIndexAndL")]
    [CpuBudget(6, 30, 6, 9, 6, 2, 6, 2, "DirectIndexOrB")]
    [CpuBudget(6, 30, 6, 9, 6, 2, 6, 2, "DirectIndexOrW")]
    [CpuBudget(6, 36, 6, 9, 6, 2, 6, 2, "DirectIndexOrL")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexCmpB")]
    [CpuBudget(6, 30, 6, 8, 6, 2, 6, 2, "DirectIndexCmpW")]
    [CpuBudget(6, 36, 6, 8, 6, 2, 6, 2, "DirectIndexCmpL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortAddB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluAddB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortAddW")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluAddW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectShortAddL")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectAluAddL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortSubB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluSubB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortSubW")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluSubW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectShortSubL")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectAluSubL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortAndB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluAndB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortAndW")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluAndW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectShortAndL")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectAluAndL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortOrB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluOrB")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectShortOrW")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectAluOrW")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectShortOrL")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "DirectAluOrL")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectShortCmpB")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectAluCmpB")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectShortCmpW")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectAluCmpW")]
    [CpuBudget(6, 34, 6, 7, 6, 2, 6, 2, "DirectShortCmpL")]
    [CpuBudget(6, 34, 6, 7, 6, 2, 6, 2, "DirectAluCmpL")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "DirectReadL")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "DirectLoadBaseL")]
    [CpuBudget(6, 28, 8, 7, 6, 2, 6, 2, "DirectLoadBaseW")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "DirectStoreL")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "DirectStoreBaseL")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectStoreBaseW")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "DirectMismatch")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "DirectLive")]
    [CpuBudget(10, 48, 10, 9, 10, 4, 10, 4, "DirectReuse")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "DirectSelf")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "DirectLargeImmediate")]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "DirectLargeEA")]
    public void DirectMemoryOperand(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var (input, expected) = shape switch
        {
            "DirectWordAddB" => ("12383040D001", "D0383040"),
            "DirectWordAddW" => ("32383040D041", "D0783040"),
            "DirectWordAddL" => ("22383040D081", "D0B83040"),
            "DirectWordSubB" => ("123830409001", "90383040"),
            "DirectWordSubW" => ("323830409041", "90783040"),
            "DirectWordSubL" => ("223830409081", "90B83040"),
            "DirectWordAndB" => ("12383040C001", "C0383040"),
            "DirectWordAndW" => ("32383040C041", "C0783040"),
            "DirectWordAndL" => ("22383040C081", "C0B83040"),
            "DirectWordOrB" => ("123830408001", "80383040"),
            "DirectWordOrW" => ("323830408041", "80783040"),
            "DirectWordOrL" => ("223830408081", "80B83040"),
            "DirectWordCmpB" => ("12383040B001", "B0383040"),
            "DirectWordCmpW" => ("32383040B041", "B0783040"),
            "DirectWordCmpL" => ("22383040B081", "B0B83040"),
            "DirectLongAddB" => ("123900008000D001", "D03900008000"),
            "DirectLongAddW" => ("323900008000D041", "D07900008000"),
            "DirectLongAddL" => ("223900008000D081", "D0B900008000"),
            "DirectLongSubB" => ("1239000080009001", "903900008000"),
            "DirectLongSubW" => ("3239000080009041", "907900008000"),
            "DirectLongSubL" => ("2239000080009081", "90B900008000"),
            "DirectLongAndB" => ("123900008000C001", "C03900008000"),
            "DirectLongAndW" => ("323900008000C041", "C07900008000"),
            "DirectLongAndL" => ("223900008000C081", "C0B900008000"),
            "DirectLongOrB" => ("1239000080008001", "803900008000"),
            "DirectLongOrW" => ("3239000080008041", "807900008000"),
            "DirectLongOrL" => ("2239000080008081", "80B900008000"),
            "DirectLongCmpB" => ("123900008000B001", "B03900008000"),
            "DirectLongCmpW" => ("323900008000B041", "B07900008000"),
            "DirectLongCmpL" => ("223900008000B081", "B0B900008000"),
            "DirectIndexAddB" => ("12302000D001", "D0302000"),
            "DirectIndexAddW" => ("32302000D041", "D0702000"),
            "DirectIndexAddL" => ("22302000D081", "D0B02000"),
            "DirectIndexSubB" => ("123020009001", "90302000"),
            "DirectIndexSubW" => ("323020009041", "90702000"),
            "DirectIndexSubL" => ("223020009081", "90B02000"),
            "DirectIndexAndB" => ("12302000C001", "C0302000"),
            "DirectIndexAndW" => ("32302000C041", "C0702000"),
            "DirectIndexAndL" => ("22302000C081", "C0B02000"),
            "DirectIndexOrB" => ("123020008001", "80302000"),
            "DirectIndexOrW" => ("323020008041", "80702000"),
            "DirectIndexOrL" => ("223020008081", "80B02000"),
            "DirectIndexCmpB" => ("12302000B001", "B0302000"),
            "DirectIndexCmpW" => ("32302000B041", "B0702000"),
            "DirectIndexCmpL" => ("22302000B081", "B0B02000"),
            "DirectShortAddB" => ("123900003040D001", "D0383040"),
            "DirectAluAddB" => ("D03900003040", "D0383040"),
            "DirectShortAddW" => ("323900003040D041", "D0783040"),
            "DirectAluAddW" => ("D07900003040", "D0783040"),
            "DirectShortAddL" => ("223900003040D081", "D0B83040"),
            "DirectAluAddL" => ("D0B900003040", "D0B83040"),
            "DirectShortSubB" => ("1239000030409001", "90383040"),
            "DirectAluSubB" => ("903900003040", "90383040"),
            "DirectShortSubW" => ("3239000030409041", "90783040"),
            "DirectAluSubW" => ("907900003040", "90783040"),
            "DirectShortSubL" => ("2239000030409081", "90B83040"),
            "DirectAluSubL" => ("90B900003040", "90B83040"),
            "DirectShortAndB" => ("123900003040C001", "C0383040"),
            "DirectAluAndB" => ("C03900003040", "C0383040"),
            "DirectShortAndW" => ("323900003040C041", "C0783040"),
            "DirectAluAndW" => ("C07900003040", "C0783040"),
            "DirectShortAndL" => ("223900003040C081", "C0B83040"),
            "DirectAluAndL" => ("C0B900003040", "C0B83040"),
            "DirectShortOrB" => ("1239000030408001", "80383040"),
            "DirectAluOrB" => ("803900003040", "80383040"),
            "DirectShortOrW" => ("3239000030408041", "80783040"),
            "DirectAluOrW" => ("807900003040", "80783040"),
            "DirectShortOrL" => ("2239000030408081", "80B83040"),
            "DirectAluOrL" => ("80B900003040", "80B83040"),
            "DirectShortCmpB" => ("123900003040B001", "B0383040"),
            "DirectAluCmpB" => ("B03900003040", "B0383040"),
            "DirectShortCmpW" => ("323900003040B041", "B0783040"),
            "DirectAluCmpW" => ("B07900003040", "B0783040"),
            "DirectShortCmpL" => ("223900003040B081", "B0B83040"),
            "DirectAluCmpL" => ("B0B900003040", "B0B83040"),
            "DirectReadL" => ("203900003040", "20383040"),
            "DirectLoadBaseL" => ("207900003040", "20783040"),
            "DirectLoadBaseW" => ("307900003040", "30783040"),
            "DirectStoreL" => ("23C000003044", "21C03044"),
            "DirectStoreBaseL" => ("23C800003044", "21C83044"),
            "DirectStoreBaseW" => ("33C800003044", "31C83044"),
            "DirectMismatch" => ("22383040D041", "22383040D041"),
            "DirectLive" => ("22383040D081", "22383040D081"),
            "DirectReuse" => ("22383040D081B380", "22383040D081B380"),
            "DirectSelf" => ("22383040D281", "22383040D281"),
            "DirectLargeImmediate" => ("203C00003040", "203C00003040"),
            "DirectLargeEA" => ("203900008000", "203900008000"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        if (shape == "DirectLoadBaseW" && target == M68kCpuTarget.M68020) expected = input;
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch: shape != "DirectLive");
    }

    [Theory]
    [CpuBudget(14, 48, 14, 11, 14, 6, 14, 6, "NarrowWordSearch")]
    [CpuBudget(20, 72, 20, 15, 20, 8, 20, 8, "NarrowWordDelayed")]
    [CpuBudget(14, 48, 14, 11, 14, 6, 14, 6, "NarrowWordMasked")]
    [CpuBudget(16, 56, 16, 12, 16, 7, 16, 7, "NarrowWordAscending")]
    [CpuBudget(16, 52, 16, 12, 16, 7, 16, 7, "NarrowWordRetain")]
    [CpuBudget(16, 56, 16, 12, 16, 7, 16, 7, "NarrowWordOffsetLong")]
    [CpuBudget(18, 60, 18, 13, 18, 8, 18, 8, "NarrowWordRetainFirst")]
    [CpuBudget(18, 60, 18, 13, 18, 8, 18, 8, "NarrowWordGapReads")]
    [CpuBudget(18, 60, 18, 13, 18, 8, 18, 8, "NarrowWordGapRaw")]
    [CpuBudget(18, 60, 18, 13, 18, 8, 18, 8, "NarrowWordAssigned")]
    [CpuBudget(16, 56, 16, 12, 18, 6, 18, 6, "NarrowWordLengthMask")]
    [CpuBudget(18, 60, 18, 13, 18, 8, 18, 8, "NarrowWordObservedAgain")]
    [CpuBudget(14, 50, 14, 12, 14, 6, 14, 6, "NarrowWordIndexed")]
    [CpuBudget(12, 44, 12, 11, 12, 6, 12, 6, "NarrowWordPostinc")]
    [CpuBudget(12, 44, 12, 11, 12, 6, 12, 6, "NarrowWordIndirect")]
    [CpuBudget(14, 44, 14, 11, 14, 6, 14, 6, "NarrowWordNarrow")]
    public void NormalizedSearchCounter(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var (input, expected, dead) = shape switch
        {
            "NarrowWordSearch" => ("203830447600360020035340D043", "26383044700030035340D043", 8),
            "NarrowWordDelayed" => ("20383044760036002438304820035340D043D082", "2638304470003003243830485340D043D082", 8),
            "NarrowWordMasked" => ("2638304402830000FFFF20035340D043", "26383044700030035340D043", 8),
            "NarrowWordAscending" => ("203830447600360024035E825343D443", "26383044740034035E825343D443", 9),
            "NarrowWordRetain" => ("203830447600360020035340D043", "203830447600360020035340D043", 0),
            "NarrowWordOffsetLong" => ("203830447600360020035340D083", "203830447600360020035340D083", 8),
            "NarrowWordRetainFirst" => ("203830447600360024035E825343D443", "203830447600360024035E825343D443", 8),
            "NarrowWordGapReads" => ("2038304476003600D88320035340D043", "2038304476003600D88320035340D043", 8),
            "NarrowWordGapRaw" => ("2038304476003600D88020035340D043", "2038304476003600D88020035340D043", 8),
            "NarrowWordAssigned" => ("203830447600360024035E825343D443", "203830447600360024035E825343D443", 1),
            "NarrowWordLengthMask" => ("2638304402830000FFFF20035340D083",
                target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020
                    ? "203830447600360020035340D083" : "2638304402830000FFFF20035340D083", 8),
            "NarrowWordObservedAgain" => ("203830447600360020035340D043B780", "203830447600360020035340D043B780", 8),
            "NarrowWordIndexed" => ("203020007600360020035340D043", "26302000700030035340D043", 8),
            "NarrowWordPostinc" => ("20187600360020035340D043", "2618700030035340D043", 8),
            "NarrowWordIndirect" => ("20107600360020035340D043", "2610700030035340D043", 8),
            "NarrowWordNarrow" => ("303830447600360020035340D043", "76003638304420035340D043", 8),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var a = new M68kAssembler();
        EmitSequence(a, input);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: input == expected, deadData: dead);
        Assert.Equal(expected + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 54, 12, 11, 12, 4, 12, 4, "NegateShortAddress")]
    [CpuBudget(12, 54, 12, 12, 12, 4, 12, 4, "NegateShortEntry")]
    [CpuBudget(12, 54, 12, 12, 12, 4, 12, 4, "NegateNonzero")]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "NegateNarrow")]
    public void AbsoluteLongNegation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "21C03040"); // MOVE.L D0,$3040.W
        a.EmitWord(shape == "NegateNonzero" ? (ushort)0x7601 : (ushort)0x7600);
        if (shape == "NegateShortEntry") a.Mark("other_subtract");
        a.EmitWord(shape == "NegateNarrow" ? (ushort)0x9678 : (ushort)0x96B8);
        a.EmitWord(0x3040);
        bool fold = target == M68kCpuTarget.M68020 && shape == "NegateShortAddress";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold, sameSize: fold);
        if (fold) Assert.Equal("21C030402638304044834E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AdjustedQuick")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "AdjustedEight")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "AdjustedZero")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AdjustedWrap")]
    [CpuBudget(14, 48, 14, 10, 14, 5, 14, 5, "AdjustedWide")]
    [CpuBudget(14, 56, 14, 11, 14, 5, 14, 5, "AdjustedWideDown")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AdjustedHigh")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AdjustedLow")]
    [CpuBudget(16, 48, 16, 11, 16, 5, 16, 5, "AdjustedStride")]
    [CpuBudget(16, 56, 16, 12, 16, 5, 16, 5, "AdjustedOffsetMin")]
    [CpuBudget(16, 56, 16, 12, 16, 5, 16, 5, "AdjustedOffsetMax")]
    [CpuBudget(18, 60, 18, 13, 18, 5, 18, 5, "AdjustedTooWide")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "AdjustedSameSize")]
    [CpuBudget(12, 44, 12, 10, 12, 4, 12, 4, "AdjustedBackwards")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "AdjustedEntry")]
    [CpuBudget(12, 44, 12, 9, 12, 5, 12, 5, "AdjustedIntervening")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "AdjustedClobber")]
    [CpuBudget(14, 48, 14, 12, 14, 5, 14, 5, "AdjustedPostincrement")]
    [CpuBudget(14, 50, 14, 13, 14, 5, 14, 5, "AdjustedPredecrement")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "AdjustedOtherEntry")]
    public void ReuseObservedAddress(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var (first, use, last, replacement) = shape switch
        {
            "AdjustedQuick" => ("347C3020", "220A", "347C3026", "5C8A"),
            "AdjustedEight" => ("347C3020", "208A", "347C3018", "518A"),
            "AdjustedZero" => ("347C3020", "228A", "347C3020", ""),
            "AdjustedWrap" => ("347CFFFC", "220A", "347C0004", "508A"),
            "AdjustedWide" => ("247C0001FFFC", "5285220A", "247C00020000", "588A"),
            "AdjustedWideDown" => ("247C0001FFFC", "5285228A", "247C0001FFFB", "538A"),
            "AdjustedHigh" => ("347C7FFC", "220A", "247C00008000", "588A"),
            "AdjustedLow" => ("347C8000", "220A", "247CFFFF7FF8", "518A"),
            "AdjustedStride" => ("247C0001FFFC", "5285220A", "247C00020100", "45EA0104"),
            "AdjustedOffsetMin" => ("247C0001FFFC", "5285208A", "247C00017FFC", "45EA8000"),
            "AdjustedOffsetMax" => ("247C0001FFFC", "5285208A", "247C00027FFB", "45EA7FFF"),
            "AdjustedTooWide" => ("247C0001FFFC", "5285208A", "247C00027FFC", ""),
            "AdjustedSameSize" => ("347C3020", "208A", "347C302A", ""),
            "AdjustedBackwards" => ("347C3020", "208A", "347C3017", ""),
            "AdjustedEntry" => ("347C3020", "220A", "347C3026", ""),
            "AdjustedIntervening" => ("347C3020", "220A5283", "347C3026", "5C8A"),
            "AdjustedClobber" => ("347C3020", "D5C0220A", "347C3026", ""),
            "AdjustedPostincrement" => ("347C3020", "220A241A", "347C3026", ""),
            "AdjustedPredecrement" => ("347C3020", "220A2422", "347C3026", ""),
            "AdjustedOtherEntry" => ("347C3020", "220A", "347C3026", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var a = new M68kAssembler();
        EmitSequence(a, first);
        if (shape == "AdjustedOtherEntry") a.Mark("other_base");
        EmitSequence(a, use);
        if (shape == "AdjustedEntry") a.Mark("other_adjustment");
        EmitSequence(a, last);
        bool fold = replacement.Length != 0 || shape == "AdjustedZero";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold);
        if (fold) Assert.Equal(first + use + replacement + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(22, 76, 22, 16, 22, 6, 22, 6, "TwinSteps")]
    [CpuBudget(14, 44, 14, 10, 14, 4, 14, 4, "TwinArg")]
    [CpuBudget(16, 68, 16, 15, 14, 5, 14, 5, "TwinCarry")]
    [CpuBudget(24, 78, 24, 16, 24, 6, 24, 6, "TwinLong")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "TwinLive")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "TwinFlags")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "TwinEntry")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "TwinLabel")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "TwinSide")]
    [CpuBudget(26, 78, 26, 17, 26, 7, 26, 7, "TwinWord")]
    [CpuBudget(18, 74, 18, 15, 18, 6, 18, 6, "LoadedSet")]
    [CpuBudget(18, 76, 18, 15, 18, 6, 18, 6, "LoadedClear")]
    [CpuBudget(18, 74, 18, 15, 18, 6, 18, 6, "LoadedHigh")]
    [CpuBudget(24, 80, 24, 17, 24, 7, 24, 7, "LoadedWrongBit")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedKeepFlags")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedRetain")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedLand")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedAgain")]
    [CpuBudget(16, 70, 16, 15, 16, 6, 16, 6, "LoadedPost")]
    [CpuBudget(24, 80, 24, 17, 24, 7, 24, 7, "LoadedOtherClear")]
    [CpuBudget(20, 70, 20, 15, 20, 6, 20, 6, "LoadedOldHigh")]
    [CpuBudget(24, 80, 24, 17, 24, 7, 24, 7, "LoadedOtherZero")]
    [CpuBudget(24, 80, 24, 17, 24, 7, 24, 7, "LoadedOldHighWrong")]
    [CpuBudget(16, 48, 16, 11, 16, 5, 16, 5, "LoadedArgOther")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedOtherLive")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedOtherEntry")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "LoadedOtherFlags")]
    public void BranchResultRegisters(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool bits = shape.StartsWith("Loaded", StringComparison.Ordinal);
        bool clear = shape is "LoadedClear" or "LoadedOtherClear";
        bool carry = shape == "TwinCarry";
        bool keep = shape is "TwinLive" or "LoadedRetain" or "LoadedOtherLive";
        int bit = shape switch { "LoadedHigh" => 6, "LoadedOldHigh" => 31, "LoadedOldHighWrong" => 8, _ => 3 };
        var flags = shape is "TwinFlags" or "LoadedKeepFlags" or "LoadedOtherFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        var a = new M68kAssembler();
        if (shape is "TwinArg" or "LoadedArgOther") a.EmitWord(0x2200);
        else
        {
            EmitSequence(a, "21C03040");
            EmitSequence(a, shape == "LoadedPost" ? "2218" : shape == "TwinLong" ? "223900033000" : "22383040");
        }
        if (carry) a.EmitWord(0xD280); // ADD.L D0,D1
        else
        {
            a.EmitWord(0x0801);
            a.EmitWord((ushort)bit);
        }
        const string other = "method:returns:BB1";
        a.EmitBranch(carry ? M68kCondition.CarrySet :
            bits && !clear ? M68kCondition.Equal : M68kCondition.NotEqual, other);
        if (!carry) a.EmitWord(bits ? (ushort)0x5281 : (ushort)0x5381);
        a.EmitWord(0x2001);
        a.SetInstructionEffects(a.Offset, new((ushort)(keep ? 255 : 253), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(other);
        if (shape is "TwinEntry" or "LoadedLand" or "LoadedOtherEntry") a.Mark("other_entry");
        if (bits)
        {
            int mask = shape switch
            {
                "LoadedOldHigh" or "LoadedOldHighWrong" => 1,
                "LoadedOtherZero" => 3,
                "LoadedSet" or "LoadedPost" or "LoadedClear" or "LoadedHigh" or
                    "LoadedKeepFlags" or "LoadedRetain" or "LoadedLand" or "LoadedAgain" => 1 << bit,
                _ => 16
            };
            a.EmitWord((ushort)(0x7000 | (clear ? ~mask & 255 : mask)));
            if (shape == "LoadedAgain") a.Mark("other_mask");
            a.EmitWord(clear ? (ushort)0xC081 : (ushort)0x8081);
        }
        else
        {
            a.EmitWord(shape switch { "TwinSide" => (ushort)0x5282, "TwinWord" => (ushort)0x5241, _ => (ushort)0x5281 });
            if (shape == "TwinLabel") a.Mark("other_move");
            a.EmitWord(0x2001);
        }
        bool fold = shape is "TwinSteps" or "TwinArg" or "TwinCarry" or "TwinLong" or
            "LoadedSet" or "LoadedClear" or "LoadedHigh" or "LoadedPost" or "LoadedWrongBit" or
            "LoadedOtherClear" or "LoadedOldHigh" or "LoadedOldHighWrong" or "LoadedOtherZero" or "LoadedArgOther";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, !keep, flags,
            flags == M68kConditionCodeSet.None ? 0 : 31, keepLiteral: !fold);
        if (!fold) return;
        string hex = Convert.ToHexString(code);
        if (shape is "LoadedSet" or "LoadedClear" or "LoadedHigh" or "LoadedPost")
            Assert.Contains((clear ? "0880" : "08C0") + bit.ToString("X4"), hex);
        else if (bits)
        {
            if (bit == 31) Assert.Contains("203830406A04", hex); // load and branch on sign
            else Assert.Contains("0800" + bit.ToString("X4"), hex);
            Assert.DoesNotContain("20014E75", hex);
        }
        else Assert.DoesNotContain("20014E75", hex);
    }

    [Theory]
    [CpuBudget(10, 42, 10, 9, 10, 4, 10, 4, "FlipSaved")]
    [CpuBudget(10, 42, 10, 9, 10, 4, 10, 4, "FlipFirst")]
    [CpuBudget(10, 42, 10, 9, 10, 4, 10, 4, "FlipSix")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipMaskLive")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipCopyLive")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipFlags")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipWrong")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipTwo")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipEntry")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipEarlier")]
    [CpuBudget(14, 56, 14, 11, 14, 7, 14, 7, "FlipLater")]
    public void ToggleFromCopy(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool first = shape == "FlipFirst";
        int mask = shape switch { "FlipSix" => 64, "FlipTwo" => 3, _ => 8 };
        if (!first) a.EmitWord(0x2400);
        if (shape == "FlipEarlier") a.Mark("other_mask");
        a.EmitWord((ushort)(0x7200 | mask));
        if (first) a.EmitWord(0x2400);
        if (shape == "FlipEntry") a.Mark("other_toggle");
        a.EmitWord(0xB380);
        if (shape == "FlipLater") a.Mark("other_test");
        a.EmitWord(shape == "FlipWrong" ? (ushort)0xC483 : (ushort)0xC481);
        a.EmitBranch(M68kCondition.Equal, "done");
        a.EmitWord(0x5280);
        a.Mark("done");
        var flags = shape == "FlipFlags" ? M68kConditionCodeSet.All :
            M68kConditionCodeSet.Extend | M68kConditionCodeSet.Zero;
        int dead = shape switch { "FlipMaskLive" => 4, "FlipCopyLive" => 2, _ => 6 };
        bool fold = shape is "FlipSaved" or "FlipFirst" or "FlipSix";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            shape == "FlipFlags" ? 31 : 20, keepLiteral: !fold, deadData: dead);
        if (fold) Assert.StartsWith(shape == "FlipSix" ? "08400006" : "08400003", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQHi")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQLs")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQCc")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQCs")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQNe")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQEq")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQGe")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQLt")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQGt")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadQLe")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadIHi")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadILs")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadICc")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadICs")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadINe")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadIEq")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadIGe")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadILt")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadIGt")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "SwapLoadILe")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWHi")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWLs")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWCc")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWCs")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWNe")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWEq")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWGe")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWLt")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWGt")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "SwapLoadWLe")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostHi")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostLs")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostCc")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostCs")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostNe")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostEq")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostGe")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostLt")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostGt")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "SwapPostLe")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadAHi")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadALs")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadACc")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadACs")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadANe")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadAEq")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadAGe")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadALt")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadAGt")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "SwapLoadALe")]
    [CpuBudget(16, 64, 16, 14, 16, 4, 16, 4, "LiteralFlags")]
    [CpuBudget(16, 62, 16, 13, 16, 4, 16, 4, "LiteralFull")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralNegative")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralHighest")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralLowest")]
    [CpuBudget(16, 62, 16, 13, 16, 4, 16, 4, "LiteralWide")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "LiteralWord")]
    [CpuBudget(14, 54, 14, 13, 14, 4, 14, 4, "LiteralByte")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "LiteralPost")]
    [CpuBudget(12, 56, 12, 13, 12, 5, 12, 5, "LiteralOffset")]
    [CpuBudget(22, 84, 22, 16, 22, 6, 22, 6, "LiteralAddress")]
    [CpuBudget(12, 52, 12, 12, 12, 4, 12, 4, "LiteralTest")]
    [CpuBudget(20, 76, 20, 16, 20, 5, 20, 5, "LiteralTestLong")]
    [CpuBudget(16, 62, 16, 13, 16, 4, 16, 4, "LiteralUpper")]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, "LiteralKeep")]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, "LiteralEntry")]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, "LiteralNext")]
    [CpuBudget(12, 52, 12, 12, 12, 4, 12, 4, "LiteralZero")]
    [CpuBudget(24, 86, 24, 17, 24, 5, 24, 5, "LiteralLongInput")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralClear")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralMask")]
    [CpuBudget(16, 66, 16, 15, 16, 6, 16, 6, "LiteralIndex")]
    [CpuBudget(16, 64, 16, 14, 16, 4, 16, 4, "LiteralNotReversed")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralExtend")]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, "LiteralZeroFlag")]
    [CpuBudget(18, 68, 18, 16, 18, 5, 18, 5, "LiteralTwoUses")]
    public void ConstantMemoryComparison(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "21C03040"); // MOVE.L D0,$3040.W
        int cc = shape[^2..] switch
        {
            "Hi" => 2, "Ls" => 3, "Cc" => 4, "Cs" => 5, "Ne" => 6, "Eq" => 7,
            "Ge" => 12, "Lt" => 13, "Gt" => 14, "Le" => 15, _ => 5
        };
        bool swap = shape.StartsWith("Swap", StringComparison.Ordinal);
        bool literal = shape.StartsWith("SwapLoadI", StringComparison.Ordinal) ||
            shape.StartsWith("SwapLoadW", StringComparison.Ordinal) ||
            shape.StartsWith("SwapLoadA", StringComparison.Ordinal) ||
            !swap && shape is not ("LiteralKeep" or "LiteralEntry" or "LiteralNext" or
                "LiteralMask" or "LiteralIndex" or "LiteralNotReversed" or "LiteralTwoUses");
        bool word = shape.StartsWith("SwapLoadW", StringComparison.Ordinal) || shape == "LiteralWord";
        bool post = shape.StartsWith("SwapPost", StringComparison.Ordinal) || shape == "LiteralPost";
        bool far = shape.StartsWith("SwapLoadA", StringComparison.Ordinal) ||
            shape is "LiteralAddress" or "LiteralTestLong" or "LiteralLongInput";
        int size = word ? 1 : shape == "LiteralByte" ? 0 : 2;
        if (far) EmitSequence(a, "23C000033000");
        string input = shape switch
        {
            "LiteralOffset" => "26280000",
            "LiteralIndex" => "26301000",
            _ => far ? "263900033000" : post ? "2618" : word ? "36383042" :
                size == 0 ? "16383043" : "26383040"
        };
        if (shape == "LiteralIndex") a.EmitWord(0x7200);
        EmitSequence(a, input);
        if (shape == "LiteralEntry") a.Mark("other_literal");
        int value = shape switch
        {
            "LiteralNegative" => -1, "LiteralHighest" => 127, "LiteralLowest" => -128, "LiteralWide" => 128,
            "LiteralZero" => 0, "LiteralUpper" => 0x12345678, "LiteralLongInput" => -160,
            "LiteralFull" => int.MinValue, "LiteralClear" => -128, "LiteralZeroFlag" => 33, "LiteralExtend" => 9,
            _ => 3
        };
        if (shape is "LiteralTest" or "LiteralTestLong")
            a.EmitWord(0x4A83);
        else if (literal)
        {
            a.EmitWord((ushort)(0x0C03 | size << 6));
            if (size == 2) a.EmitLong(unchecked((uint)value));
            else a.EmitWord((ushort)value);
        }
        else
        {
            a.EmitWord(0x7203);
            if (shape == "LiteralNext") a.Mark("other_compare");
            a.EmitWord(0xB681);
        }
        a.EmitWord((ushort)(0x50C5 | cc << 8));
        if (shape == "LiteralTwoUses") a.EmitWord(0x52C6);
        bool all = shape is "LiteralFlags" or "LiteralFull" or "LiteralNotReversed";
        int dead = shape switch { "LiteralMask" => 8, "LiteralKeep" => 2, _ => 10 };
        var live = shape switch
        {
            "LiteralExtend" => M68kConditionCodeSet.Extend,
            "LiteralZeroFlag" => M68kConditionCodeSet.Zero,
            "LiteralClear" => M68kConditionCodeSet.None,
            _ => all ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend | M68kConditionCodeSet.Zero
        };
        bool direct = target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 &&
            shape is "LiteralNotReversed" or "LiteralTwoUses";
        bool keep = shape is "LiteralKeep" or "LiteralEntry" or "LiteralNext" ||
            !direct && shape is "LiteralNotReversed" or "LiteralTwoUses";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live,
            shape switch { "LiteralExtend" => 16, "LiteralZeroFlag" => 4, "LiteralClear" => 0, _ => all ? 31 : 20 },
            sameSize: direct, keepLiteral: keep, deadData: dead);
        if (shape.StartsWith("SwapLoadQ", StringComparison.Ordinal))
            Assert.Contains(target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 ?
                "7603B6B83040" : "7203B2B83040", Convert.ToHexString(code));
        if (direct) Assert.Contains("0CB8000000033040", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "KeepIndirectZero")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "KeepIndirectQuick")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "KeepIndirectCopied")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "KeepPostCompare")]
    [CpuBudget(6, 38, 6, 10, 6, 3, 6, 3, "KeepMinusCompare")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "KeepAddressZero")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "KeepAddressQuick")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "KeepAddressCopied")]
    public void CompareSourceMode(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool copy = shape.EndsWith("Copied", StringComparison.Ordinal);
        bool zero = shape.EndsWith("Zero", StringComparison.Ordinal);
        bool address = shape.StartsWith("KeepAddress", StringComparison.Ordinal);
        if (copy) a.EmitWord(0x2600); // MOVE.L D0,D3
        a.EmitWord(zero ? (ushort)0x7200 : (ushort)0x722A);
        int mode = address ? 1 : shape == "KeepPostCompare" ? 3 : shape == "KeepMinusCompare" ? 4 : 2;
        a.EmitWord((ushort)((copy ? 0xB680 : 0xB080) | mode << 3 | 1));
        a.EmitWord(0x55C5); // SCS D5
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadData: copy ? 11 : 2);
        // Only the dead register definitions may go. Keep the original
        // addressing mode and the register used by the effective address.
        Assert.Equal($"{(0xB081 | mode << 3):X4}55C54E75", Convert.ToHexString(result));
    }

    [Theory]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadAddNear")]
    [CpuBudget(16, 72, 16, 15, 16, 4, 16, 4, "LastReadAddFar")]
    [CpuBudget(12, 64, 12, 14, 12, 4, 12, 4, "LastReadAddPost")]
    [CpuBudget(12, 66, 12, 15, 12, 4, 12, 4, "LastReadAddPre")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadAddOffset")]
    [CpuBudget(14, 70, 14, 15, 14, 4, 14, 4, "LastReadAddIndexed")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadAndNear")]
    [CpuBudget(16, 72, 16, 15, 16, 4, 16, 4, "LastReadAndFar")]
    [CpuBudget(12, 64, 12, 14, 12, 4, 12, 4, "LastReadAndPost")]
    [CpuBudget(12, 66, 12, 15, 12, 4, 12, 4, "LastReadAndPre")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadAndOffset")]
    [CpuBudget(14, 70, 14, 16, 14, 4, 14, 4, "LastReadAndIndexed")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadOrNear")]
    [CpuBudget(16, 72, 16, 15, 16, 4, 16, 4, "LastReadOrFar")]
    [CpuBudget(12, 64, 12, 14, 12, 4, 12, 4, "LastReadOrPost")]
    [CpuBudget(12, 66, 12, 15, 12, 4, 12, 4, "LastReadOrPre")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadOrOffset")]
    [CpuBudget(14, 70, 14, 16, 14, 4, 14, 4, "LastReadOrIndexed")]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "LastReadReady")]
    [CpuBudget(14, 68, 14, 15, 14, 4, 14, 4, "LastReadSame")]
    [CpuBudget(8, 50, 8, 11, 8, 4, 8, 4, "LastReadTwice")]
    [CpuBudget(8, 56, 8, 13, 8, 4, 8, 4, "LastReadPrior")]
    [CpuBudget(14, 64, 14, 12, 14, 5, 14, 5, "LastReadArg")]
    [CpuBudget(16, 74, 16, 15, 16, 5, 16, 5, "LastReadLive")]
    [CpuBudget(16, 74, 16, 15, 16, 5, 16, 5, "LastReadDifference")]
    [CpuBudget(16, 70, 16, 15, 16, 5, 16, 5, "LastReadPartial")]
    [CpuBudget(10, 46, 10, 10, 10, 4, 10, 4, "LastReadTempIndex")]
    [CpuBudget(8, 38, 8, 9, 8, 3, 8, 3, "LastReadLiteral")]
    public void LastReadInChain(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var (input, expected) = shape switch
        {
            "LastReadAddNear" => ("22383040D2B8304420383040D081", "20383040D0B83044D0B83040"),
            "LastReadAddFar" => ("22383040D2B83044203900033040D081", "20383040D0B83044D0B900033040"),
            "LastReadAddPost" => ("22383040D2B830442018D081", "20383040D0B83044D098"),
            "LastReadAddPre" => ("22383040D2B830442020D081", "20383040D0B83044D0A0"),
            "LastReadAddOffset" => ("22383040D2B8304420280004D081", "20383040D0B83044D0A80004"),
            "LastReadAddIndexed" => ("22383040D2B8304420302000D081", "20383040D0B83044D0B02000"),
            "LastReadAndNear" => ("22383040D2B8304420383040C081", "20383040D0B83044C0B83040"),
            "LastReadAndFar" => ("22383040D2B83044203900033040C081", "20383040D0B83044C0B900033040"),
            "LastReadAndPost" => ("22383040D2B830442018C081", "20383040D0B83044C098"),
            "LastReadAndPre" => ("22383040D2B830442020C081", "20383040D0B83044C0A0"),
            "LastReadAndOffset" => ("22383040D2B8304420280004C081", "20383040D0B83044C0A80004"),
            "LastReadAndIndexed" => ("22383040D2B8304420302000C081", "20383040D0B83044C0B02000"),
            "LastReadOrNear" => ("22383040D2B83044203830408081", "20383040D0B8304480B83040"),
            "LastReadOrFar" => ("22383040D2B830442039000330408081", "20383040D0B8304480B900033040"),
            "LastReadOrPost" => ("22383040D2B8304420188081", "20383040D0B830448098"),
            "LastReadOrPre" => ("22383040D2B8304420208081", "20383040D0B8304480A0"),
            "LastReadOrOffset" => ("22383040D2B83044202800048081", "20383040D0B8304480A80004"),
            "LastReadOrIndexed" => ("22383040D2B83044203020008081", "20383040D0B8304480B02000"),
            "LastReadReady" => ("2238304020383044D081", "20383040D0B83044"),
            "LastReadSame" => ("22383040D2B8304020383040D081", "20383040D0B83040D0B83040"),
            "LastReadTwice" => ("2218D2812018D081", "2018D080D098"),
            "LastReadPrior" => ("2218D2902018D081", "2018D090D098"),
            "LastReadArg" => ("22383040D28020383044D081", "22383040D28020383044D081"),
            "LastReadLive" => ("22383040D2B8304420383040D081", "22383040D2B8304420383040D081"),
            "LastReadDifference" => ("22383040D2B83044203830409081", "22383040D2B83044203830409081"),
            "LastReadPartial" => ("22383040D2B8304430383040D081", "22383040D2B8304430383040D081"),
            "LastReadTempIndex" => ("720420301000D081", "720420301000D081"),
            "LastReadLiteral" => ("722AD28120383044D081", "7054D0B83044"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        CheckSequence(target, model, bytes, cycles, shape, input, expected, scratch: shape != "LastReadLive");
    }

    [Theory]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepHi")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepLs")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepCc")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepCs")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepNe")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "GuardStepEq")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepVc")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepVs")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepPl")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepMi")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepGe")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepLt")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepGt")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepLe")]
    [CpuBudget(14, 66, 14, 13, 14, 5, 14, 5, "GuardStepNear")]
    [CpuBudget(12, 56, 12, 13, 12, 4, 12, 4, "GuardStepPost")]
    [CpuBudget(12, 64, 12, 14, 12, 5, 12, 5, "GuardStepPre")]
    [CpuBudget(16, 64, 16, 13, 16, 4, 16, 4, "GuardStepFar")]
    [CpuBudget(14, 68, 14, 14, 14, 5, 14, 5, "GuardStepIndex")]
    [CpuBudget(14, 66, 14, 13, 14, 5, 14, 5, "GuardStepSeparate")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepZero")]
    [CpuBudget(8, 38, 8, 8, 8, 4, 8, 4, "GuardStepDown")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepLive")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepMask")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepCarry")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepEntry")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepReadEntry")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepOther")]
    [CpuBudget(18, 72, 18, 15, 18, 7, 18, 7, "GuardStepDiff")]
    [CpuBudget(12, 44, 12, 10, 12, 6, 12, 6, "GuardStepData")]
    public void GuardedBooleanStep(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        int condition = shape switch
        {
            "GuardStepHi" => 2,
            "GuardStepLs" => 3,
            "GuardStepCc" => 4,
            "GuardStepCs" => 5,
            "GuardStepNe" => 6,
            "GuardStepEq" => 7,
            "GuardStepVc" => 8,
            "GuardStepVs" => 9,
            "GuardStepPl" => 10,
            "GuardStepMi" => 11,
            "GuardStepGe" => 12,
            "GuardStepLt" => 13,
            "GuardStepGt" => 14,
            "GuardStepLe" => 15,
            _ => 5
        };
        bool direct = condition != 5 || shape is "GuardStepCs" or "GuardStepDown" or "GuardStepData";
        bool entry = shape is "GuardStepEntry" or "GuardStepReadEntry";
        bool observe = shape is "GuardStepCarry" or "GuardStepLive" or "GuardStepMask";
        var a = new M68kAssembler();
        if (direct) a.EmitWord(0xB083); // CMP.L D3,D0
        else
        {
            a.EmitWord(0x2238); a.EmitWord(0x3040);
            if (shape == "GuardStepReadEntry") a.Mark("public:right");
            EmitSequence(a, shape switch
            {
                "GuardStepPost" => "B298",
                "GuardStepPre" => "B2A0",
                "GuardStepIndex" => "B2B02000",
                "GuardStepFar" => "B2B900033040",
                "GuardStepSeparate" => "20383044B280",
                _ => "B2B83044"
            });
        }
        if (shape == "GuardStepEntry") a.Mark("public:flag");
        a.EmitWord((ushort)(0x50C2 | condition << 8));
        a.EmitWord((ushort)((direct ? 0x7200 : 0x7000) | (shape == "GuardStepZero" ? 0 : 1)));
        a.EmitWord((ushort)((direct ? 0xC200 : 0xC000) | (shape == "GuardStepOther" ? 3 : 2)));
        a.EmitWord((ushort)(shape is "GuardStepDown" or "GuardStepDiff" ? 0x9081 : 0xD081));
        var live = shape == "GuardStepCarry" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        int dead = shape is "GuardStepMask" or "GuardStepOther" ? 2 : shape is "GuardStepLive" or "GuardStepData" ? 4 : 6;
        bool guard = observe || entry || shape is "GuardStepZero" or "GuardStepOther" or "GuardStepDiff" or "GuardStepData";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, live == M68kConditionCodeSet.None ? 0 : 31,
            keepLiteral: guard, deadData: dead);
        if (!guard)
        {
            string tail = $"{(0x6002 | (condition ^ 1) << 8):X4}{(shape == "GuardStepDown" ? "5380" : "5280")}4E75";
            Assert.EndsWith(tail, Convert.ToHexString(code), StringComparison.Ordinal);
        }
    }

    [Theory]
    [CpuBudget(24, 82, 24, 17, 24, 6, 24, 6, "AddChoice")]
    [CpuBudget(24, 82, 24, 17, 24, 6, 24, 6, "AddChoiceReverse")]
    [CpuBudget(24, 82, 24, 17, 24, 6, 24, 6, "AddChoiceNegative")]
    [CpuBudget(24, 82, 24, 17, 24, 6, 24, 6, "AddChoicePositive")]
    [CpuBudget(20, 74, 20, 17, 20, 6, 20, 6, "AddChoicePost")]
    [CpuBudget(20, 76, 20, 18, 20, 6, 20, 6, "AddChoicePre")]
    [CpuBudget(26, 86, 26, 18, 26, 6, 26, 6, "AddChoiceWide")]
    [CpuBudget(24, 82, 24, 17, 24, 6, 24, 6, "AddChoiceLimits")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "AddChoiceLive")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "AddChoiceJoin")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "AddChoiceEntry")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "AddChoiceNine")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "AddChoiceMinus")]
    [CpuBudget(24, 104, 24, 21, 26, 7, 26, 7, "MaskChoice")]
    [CpuBudget(26, 112, 26, 22, 26, 7, 26, 7, "MaskChoiceLeft")]
    [CpuBudget(26, 100, 26, 21, 26, 7, 26, 7, "MaskChoiceRight")]
    [CpuBudget(26, 112, 26, 22, 26, 7, 26, 7, "MaskChoiceReverse")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceDifferent")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceFlags")]
    [CpuBudget(22, 104, 22, 22, 22, 7, 22, 7, "MaskChoicePost")]
    [CpuBudget(22, 108, 22, 24, 22, 7, 22, 7, "MaskChoicePre")]
    [CpuBudget(28, 116, 28, 23, 28, 7, 28, 7, "MaskChoiceWide")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceLive")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceJoin")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceEntry")]
    [CpuBudget(36, 116, 36, 23, 36, 8, 36, 8, "MaskChoiceOther")]
    public void ValueAndConditionLoads(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool masked = shape.StartsWith("Mask", StringComparison.Ordinal);
        bool keep = shape.EndsWith("Live", StringComparison.Ordinal);
        bool join = shape.EndsWith("Join", StringComparison.Ordinal);
        bool entry = shape.EndsWith("Entry", StringComparison.Ordinal);
        bool fold = !keep && !join && !entry &&
            shape is not ("AddChoiceNine" or "AddChoiceMinus" or "MaskChoiceDifferent" or "MaskChoiceFlags" or "MaskChoiceOther");
        var flags = masked && shape != "MaskChoiceFlags" ? M68kConditionCodeSet.None : M68kConditionCodeSet.All;
        var a = new M68kAssembler();
        const string other = "method:choice:BB2";
        const string combine = "method:choice:BB3";
        EmitSequence(a, "21C03044");
        EmitSequence(a, shape switch
        {
            "AddChoicePost" or "MaskChoicePost" => "22182018",
            "AddChoicePre" or "MaskChoicePre" => "22212021",
            "AddChoiceWide" or "MaskChoiceWide" => "22390003304020383044",
            _ => "2238304020383044"
        });
        int cc = shape switch
        {
            "AddChoiceNegative" => 11,
            "AddChoicePositive" => 10,
            "AddChoiceReverse" or "MaskChoiceReverse" => 6,
            _ => 7
        };
        a.EmitBranch((M68kCondition)cc, other);
        uint mask = shape == "MaskChoice" ? 255u : 0x33333333u;
        if (masked)
        {
            a.EmitWord(0x0281); a.EmitLong(mask);
            a.EmitWord(shape switch
            {
                "MaskChoiceRight" => (ushort)0xE489,
                "MaskChoiceOther" => (ushort)0xE18A,
                _ => (ushort)0xE189
            });
        }
        else a.EmitWord(shape == "AddChoiceLimits" ? (ushort)0x7008 : (ushort)0x7005);
        a.Mark(combine);
        if (join) a.Mark("public:combine");
        a.EmitWord(masked ? (ushort)0x2001 : (ushort)0xD081);
        a.SetInstructionEffects(a.Offset, new((ushort)(keep ? 255 : 253), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(other);
        if (entry) a.Mark("public:other");
        if (masked)
        {
            a.EmitWord(0x0281);
            a.EmitLong(shape == "MaskChoiceDifferent" ? mask + 1 : mask);
        }
        else a.EmitWord(shape switch
        {
            "AddChoiceLimits" => (ushort)0x7001,
            "AddChoiceNine" => (ushort)0x7009,
            "AddChoiceMinus" => (ushort)0x70FF,
            _ => (ushort)0x7004
        });
        a.EmitBranch(M68kCondition.True, combine);
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, !keep, flags,
            flags == M68kConditionCodeSet.None ? 0 : 31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(28, 1114, 28, 262, 28, 133, 28, 133, "AddressSeriesPair")]
    [CpuBudget(30, 1362, 30, 293, 30, 164, 30, 164, "AddressSeriesThree")]
    [CpuBudget(34, 1614, 34, 325, 34, 196, 34, 196, "AddressSeriesSeparated")]
    [CpuBudget(28, 1114, 28, 262, 28, 133, 28, 133, "AddressSeriesTop")]
    [CpuBudget(28, 1114, 28, 262, 28, 133, 28, 133, "AddressSeriesDirect")]
    [CpuBudget(30, 1362, 30, 293, 30, 164, 30, 164, "AddressSeriesReverse")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesChanged")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesCount")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesIndex")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesTemp")]
    [CpuBudget(34, 1936, 34, 327, 34, 259, 34, 259, "AddressSeriesAlias")]
    [CpuBudget(32, 1564, 32, 296, 32, 228, 32, 228, "AddressSeriesUpper")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesEntry")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesFlags")]
    [CpuBudget(38, 2304, 38, 419, 38, 321, 38, 321, "AddressSeriesNoReset")]
    [CpuBudget(32, 1688, 32, 296, 32, 228, 32, 228, "AddressSeriesSubtract")]
    [CpuBudget(30, 1440, 30, 265, 30, 197, 30, 197, "AddressSeriesOnce")]
    public void AddressRegisterSeries(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool direct = shape is "AddressSeriesDirect" or "AddressSeriesReverse" or "AddressSeriesNoReset";
        bool top = direct || shape == "AddressSeriesTop";
        bool descending = shape is "AddressSeriesReverse" or "AddressSeriesNoReset";
        bool independent = shape == "AddressSeriesSeparated";
        bool flags = shape == "AddressSeriesFlags";
        bool guard = shape is "AddressSeriesChanged" or "AddressSeriesCount" or "AddressSeriesIndex" or
            "AddressSeriesTemp" or "AddressSeriesAlias" or "AddressSeriesUpper" or "AddressSeriesEntry" or
            "AddressSeriesFlags" or "AddressSeriesNoReset" or "AddressSeriesSubtract" or "AddressSeriesOnce";
        var a = new M68kAssembler();
        const string header = "method:series:BB1", body = "method:series:BB2", done = "method:series:BB3";
        EmitSequence(a, "2240741FC48091C8760178037A00"); // A1=D0, D2=D0 & 31, D5=0
        if (!top) a.EmitBranch(M68kCondition.True, header);
        else
        {
            if (direct) a.EmitWord(0x2C02); // MOVE.L D2,D6
            a.Mark(header);
            if (direct) a.EmitWord(0xBA86); // CMP.L D6,D5
            else EmitSequence(a, "2005B082");
            a.EmitBranch(M68kCondition.CarryClear, done);
        }
        a.Mark(body);
        if (!top || direct) a.EmitWord(0x2005); // MOVE.L D5,D0
        if (shape == "AddressSeriesEntry") a.Mark("public:series");
        a.EmitWord(shape switch
        {
            "AddressSeriesUpper" => (ushort)0xD049,
            "AddressSeriesSubtract" => (ushort)0x9089,
            _ => (ushort)0xD089 // ADD.L A1,D0
        });
        a.EmitWord(shape == "AddressSeriesChanged" ? (ushort)0xD3C0 : (ushort)0xD1C0);
        if (descending) EmitSequence(a, shape == "AddressSeriesNoReset" ? "20099084" : "20099085");
        if (shape != "AddressSeriesOnce") a.EmitWord(0xB183); // EOR.L D0,D3
        if (shape == "AddressSeriesAlias") a.EmitWord(0xD3C3);
        if (independent) a.EmitWord(0xD885); // ADD.L D5,D4
        if (shape == "AddressSeriesThree") a.EmitWord(0xD883);
        a.EmitWord(0x5285);
        if (top) a.EmitBranch(M68kCondition.True, header);
        else
        {
            a.Mark(header);
            a.EmitWord(0xBA82);
            a.EmitBranch(M68kCondition.CarrySet, body);
        }
        a.Mark(done);
        int dead = shape switch
        {
            "AddressSeriesCount" => 33,
            "AddressSeriesIndex" => 5,
            "AddressSeriesTemp" => 36,
            _ => 37
        };
        if (direct) dead |= 64;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadBase: !guard, sameSize: independent, deadData: dead, keepLiteral: guard);
        Assert.Equal(!guard, a.GetInstructionStream().Any(op => op.Kind == M68kInstructionKind.Dbcc));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortByteIndirect")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortWordIndirect")]
    [CpuBudget(10, 40, 10, 9, 12, 3, 12, 3, "ShortWordLow")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortPost")]
    [CpuBudget(8, 38, 8, 10, 10, 3, 10, 3, "ShortPre")]
    [CpuBudget(10, 40, 10, 9, 12, 3, 12, 3, "ShortOffset")]
    [CpuBudget(10, 40, 10, 9, 12, 3, 12, 3, "ShortNear")]
    [CpuBudget(12, 44, 12, 10, 14, 3, 14, 3, "ShortFar")]
    [CpuBudget(10, 42, 10, 10, 12, 3, 12, 3, "ShortIndexed")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortFirst")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortSecond")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortSwap")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ShortBit")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ShortFlags")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ShortScratchLive")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ShortLabel")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ShortOther")]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "ShortUse")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "ShortEntry")]
    public void MaskedLongRead(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int dest = shape switch { "ShortFirst" or "ShortSecond" => 2, "ShortSwap" => 1, _ => 0 };
        int dead = shape switch { "ShortFirst" or "ShortSwap" => 1, "ShortScratchLive" => 0, _ => 2 };
        if (shape == "ShortEntry") a.Mark("public:read");
        string source = shape switch
        {
            "ShortPost" => "2018",
            "ShortPre" => "2020",
            "ShortOffset" => "20280004",
            "ShortNear" => "20383040",
            "ShortFar" => "203900033040",
            "ShortIndexed" => "20302000",
            "ShortFirst" or "ShortSecond" => "2410",
            "ShortSwap" => "2210",
            "ShortWordLow" => "2028000A",
            _ => "2010"
        };
        EmitSequence(a, source);
        if (shape == "ShortLabel") a.Mark("public:mask");
        if (shape == "ShortUse") a.EmitWord(0xD480); // ADD.L D0,D2
        bool word = shape.StartsWith("ShortWord", StringComparison.Ordinal) || shape == "ShortPost";
        a.EmitWord((ushort)(0x0280 | (shape == "ShortOther" ? 2 : dest)));
        a.EmitLong(word ? 65535u : shape == "ShortBit" ? 511u : 255u);
        var flags = shape == "ShortFlags" ? M68kConditionCodeSet.All :
            M68kConditionCodeSet.All & ~M68kConditionCodeSet.Negative;
        bool fold = target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 &&
            shape is not ("ShortBit" or "ShortFlags" or "ShortScratchLive" or "ShortLabel" or "ShortOther" or "ShortUse");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            shape == "ShortFlags" ? 31 : 23, deadData: dead, keepLiteral: !fold);
        if (!fold) return;
        int temp = dead == 2 ? 1 : 0;
        int copy = (word ? 0x3000 : 0x1000) | dest << 9 | temp;
        Assert.EndsWith($"{0x7000 | dest << 9:X4}{copy:X4}4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(28, 1114, 50, 2804, 50, 567, 50, 567, "LongProductSeries")]
    [CpuBudget(28, 1114, 50, 2804, 50, 567, 50, 567, "LongProductTop")]
    [CpuBudget(28, 1114, 50, 2804, 50, 567, 50, 567, "LongProductSum")]
    [CpuBudget(50, 7618, 50, 2773, 50, 567, 50, 567, "LongProductSwap")]
    [CpuBudget(50, 7894, 50, 2804, 50, 567, 50, 567, "LongProductHigh")]
    [CpuBudget(50, 8460, 50, 2804, 50, 567, 50, 567, "LongProductOther")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductSource")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductLive")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductIndex")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductCount")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductFlags")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductScratch")]
    [CpuBudget(50, 6888, 50, 2804, 50, 567, 50, 567, "LongProductAlias")]
    [CpuBudget(50, 7618, 50, 2804, 50, 567, 50, 567, "LongProductEntry")]
    [CpuBudget(48, 7370, 48, 2773, 48, 536, 48, 536, "LongProductOnce")]
    public void ExpandedProductSeries(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool direct = shape != "LongProductTop";
        bool flags = shape == "LongProductFlags";
        bool fold = target == M68kCpuTarget.M68000 &&
            shape is "LongProductSeries" or "LongProductTop" or "LongProductSum";
        var a = new M68kAssembler();
        const string header = "method:product:BB1", exit = "method:product:BB3";
        // D4 = arbitrary factor, D7 = trips (0..31), D5 = accumulator, D6 = index.
        EmitSequence(a, "28007E1FCE8091C87A017C00");
        a.Mark(header);
        if (direct) a.EmitWord(0xBC87);
        else EmitSequence(a, "2006B087");
        a.EmitBranch(M68kCondition.CarryClear, exit);
        EmitSequence(a, "20042400");
        a.EmitWord(shape == "LongProductSource" ? (ushort)0x2605 : (ushort)0x2606);
        if (shape == "LongProductEntry") a.Mark("public:middle");
        a.EmitWord(shape == "LongProductSwap" ? (ushort)0x4642 : (ushort)0x4842);
        a.EmitWord(0x4843);
        a.EmitWord(shape == "LongProductHigh" ? (ushort)0xC4C5 : (ushort)0xC4C6);
        EmitSequence(a, "C6C0D44348424242");
        a.EmitWord(shape == "LongProductOther" ? (ushort)0xC0C4 : (ushort)0xC0C6);
        EmitSequence(a, "D082D1C0"); // finish D0 and add to A0
        if (shape != "LongProductOnce")
            a.EmitWord(shape switch
            {
                "LongProductAlias" => (ushort)0xD880, // changes the factor
                "LongProductSum" => (ushort)0xDA80,
                _ => (ushort)0xB185
            });
        a.EmitWord(0x5286);
        a.EmitBranch(M68kCondition.True, header);
        a.Mark(exit);
        int dead = shape switch
        {
            "LongProductLive" => 204,
            "LongProductIndex" => 141,
            "LongProductCount" => 77,
            "LongProductScratch" => 201,
            _ => 205 // D0, D2, D3, D6 and D7
        };
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: !fold && direct);
        Assert.Equal(fold, a.GetInstructionStream().Any(op => op.Kind == M68kInstructionKind.Dbcc));
        if (!fold && !direct)
        {
            // The comparison may still bypass a dead register copy.
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0xBC87);
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0xC4C6);
        }
    }

    [Theory]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "LongMaskByte")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "LongMaskWord")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "LongMaskSwap")]
    [CpuBudget(8, 36, 8, 9, 10, 3, 10, 3, "LongMaskPost")]
    [CpuBudget(10, 42, 10, 10, 12, 3, 12, 3, "LongMaskIndexed")]
    [CpuBudget(10, 40, 10, 9, 12, 3, 12, 3, "LongMaskOffset")]
    [CpuBudget(10, 44, 10, 10, 12, 4, 12, 4, "LongMaskLabel")]
    [CpuBudget(10, 44, 10, 10, 12, 4, 12, 4, "LongMaskLive")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "LongMaskFlags")]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "LongMaskReverse")]
    [CpuBudget(10, 44, 10, 10, 12, 4, 12, 4, "LongMaskAlias")]
    public void MaskRegisterRead(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool swap = shape == "LongMaskSwap";
        bool word = shape == "LongMaskWord";
        bool flags = shape == "LongMaskFlags";
        var a = new M68kAssembler();
        EmitSequence(a, shape switch
        {
            "LongMaskSwap" => "2210203C",
            "LongMaskPost" => "2018223C",
            "LongMaskIndexed" => "20302000223C",
            "LongMaskOffset" => "20280004223C",
            _ => "2010223C"
        });
        a.EmitLong(word ? 65535u : 255u);
        a.Mark(shape == "LongMaskLabel" ? "public:combine" : "method:extract:IL_0004");
        a.EmitWord(shape switch
        {
            "LongMaskSwap" or "LongMaskReverse" => (ushort)0xC280,
            "LongMaskAlias" => (ushort)0xC080,
            _ => (ushort)0xC081
        });
        int dead = shape switch
        {
            "LongMaskReverse" => 1,
            "LongMaskLive" or "LongMaskAlias" => 0,
            "LongMaskSwap" => 1,
            _ => 2
        };
        bool keep = shape is "LongMaskLabel" or "LongMaskLive" or "LongMaskAlias";
        var mask = flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.All & ~M68kConditionCodeSet.Negative;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, mask, flags ? 31 : 23,
            keepLiteral: keep && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060, deadData: dead);
        if (keep && target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020)
        {
            // The literal can still be synthesized with MOVEQ + NOT.B,
            // but neither the register AND nor its input may disappear.
            string op = shape switch { "LongMaskAlias" => "C080", _ => "C081" };
            Assert.Equal("201072004601" + op + "4E75", Convert.ToHexString(code));
        }
        if (shape == "LongMaskReverse")
            Assert.Equal("2010720012004E75", Convert.ToHexString(code));
        else if (!keep && !flags && target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020)
            Assert.EndsWith(swap ? "720012004E75" : word ? "700030014E75" : "700010014E75",
                Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "CarryExtend")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowExtend")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "QuickCarryExtend")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "QuickBorrowExtend")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ExtendCopied")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "ExtendSaved")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ExtendArg")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ExtendSigned")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ExtendSignedSub")]
    [CpuBudget(8, 38, 8, 9, 8, 4, 8, 4, "ExtendMemory")]
    [CpuBudget(8, 38, 8, 9, 8, 4, 8, 4, "ExtendMemPost")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendFlags")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendMaskLive")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendEntry")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "ExtendCopyEntry")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendMiddle")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendWrongFlag")]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "ExtendFromCompare")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendWrongOne")]
    [CpuBudget(10, 38, 10, 9, 10, 5, 10, 5, "ExtendWrongAnd")]
    public void CarryResult(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool signed = target != M68kCpuTarget.M68000 && shape is "ExtendSigned" or "ExtendSignedSub";
        bool flags = shape == "ExtendFlags";
        bool fold = shape is not ("ExtendFlags" or "ExtendMaskLive" or "ExtendEntry" or "ExtendMiddle" or
            "ExtendWrongFlag" or "ExtendFromCompare" or "ExtendWrongOne" or "ExtendWrongAnd");
        var a = new M68kAssembler();
        int dead = shape switch
        {
            "ExtendCopied" or "ExtendArg" or "ExtendCopyEntry" => 6,
            "ExtendMaskLive" or "ExtendWrongAnd" => 0,
            _ => 2
        };
        bool copy = shape is "ExtendCopied" or "ExtendSaved" or "ExtendArg" or "ExtendCopyEntry";
        if (copy) a.EmitWord(0x2401); // MOVE.L D1,D2
        if (shape == "ExtendCopyEntry") a.Mark("public:subtract");
        if (shape == "ExtendMemory") a.EmitWord(0xD290); // ADD.L (A0),D1
        else if (shape == "ExtendMemPost") a.EmitWord(0x9298);
        else a.EmitWord(shape switch
        {
            "BorrowExtend" or "ExtendSignedSub" => (ushort)0x9280,
            "QuickCarryExtend" => (ushort)0x5280,
            "QuickBorrowExtend" => (ushort)0x5380,
            "ExtendFromCompare" => (ushort)0xB280,
            "ExtendArg" => (ushort)0xD480,
            _ => copy ? (ushort)0x9480 : (ushort)0xD280
        });
        if (shape == "ExtendEntry") a.Mark("public:carry");
        if (signed) EmitSequence(a, "55C049C04480"); // SCS, EXTB.L, NEG.L
        else
        {
            a.EmitWord(shape == "ExtendWrongFlag" ? (ushort)0x54C1 : (ushort)0x55C1);
            if (shape == "ExtendMiddle") a.Mark("public:one");
            a.EmitWord(shape == "ExtendWrongOne" ? (ushort)0x7003 : (ushort)0x7001);
            a.EmitWord(shape == "ExtendWrongAnd" ? (ushort)0xC002 : (ushort)0xC001);
        }
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: !fold);
        if (fold) Assert.EndsWith("7000D1004E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(20, 80, 20, 16, 20, 6, 20, 6, "OptionalAdd")]
    [CpuBudget(20, 80, 20, 16, 20, 6, 20, 6, "OptionalSub")]
    [CpuBudget(16, 76, 16, 18, 16, 6, 16, 6, "OptionalPre")]
    [CpuBudget(16, 72, 16, 16, 16, 6, 16, 6, "OptionalPost")]
    [CpuBudget(20, 80, 20, 16, 20, 6, 20, 6, "OptionalReverse")]
    [CpuBudget(20, 80, 20, 16, 20, 6, 20, 6, "OptionalSign")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalOther")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalByte")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalEntry")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalJoin")]
    [CpuBudget(26, 96, 26, 21, 26, 8, 26, 8, "OptionalExtra")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalKeep")]
    [CpuBudget(24, 88, 24, 20, 24, 7, 24, 7, "OptionalFlags")]
    [CpuBudget(24, 90, 24, 21, 24, 7, 24, 7, "OptionalIndex")]
    public void OptionalStep(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool keep = shape == "OptionalKeep";
        bool fold = shape is "OptionalAdd" or "OptionalSub" or "OptionalPre" or "OptionalPost" or
            "OptionalReverse" or "OptionalSign";
        var flags = shape == "OptionalFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        const string skip = "method:step:BB2", join = "method:step:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "21C03044");
        EmitSequence(a, shape switch
        {
            "OptionalPost" => "22182018",
            "OptionalPre" => "22212021",
            "OptionalIndex" => "2238310020301000",
            _ => "2238304020383044"
        });
        int cc = shape switch { "OptionalSign" => 11, "OptionalReverse" => 6, _ => 7 };
        a.EmitBranch((M68kCondition)cc, skip);
        a.EmitWord(shape switch
        {
            "OptionalSub" => (ushort)0x5181,
            "OptionalOther" => (ushort)0x5882,
            "OptionalByte" => (ushort)0x5801,
            _ => (ushort)0x5881
        });
        a.Mark(join);
        if (shape == "OptionalJoin") a.Mark("public:join");
        a.EmitWord(0x2001);
        a.SetInstructionEffects(a.Offset, new((ushort)(keep ? 255 : 253), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(skip);
        if (shape == "OptionalEntry") a.Mark("public:skip");
        if (shape == "OptionalExtra") a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, join);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, !keep, flags,
            flags == M68kConditionCodeSet.None ? 0 : 31, keepLiteral: !fold);
        if (fold) Assert.Contains(shape == "OptionalSub" ? "51804E75" : "58804E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(16, 854, 16, 232, 16, 98, 16, 98, "SpareStep")]
    [CpuBudget(16, 854, 18, 227, 16, 98, 16, 98, "SpareStepRotate")]
    [CpuBudget(16, 858, 16, 232, 16, 98, 16, 98, "SpareStepBound")]
    [CpuBudget(16, 1040, 16, 294, 16, 98, 16, 98, "SpareStepReads")]
    [CpuBudget(18, 1102, 18, 263, 18, 129, 18, 129, "SpareStepMixed")]
    [CpuBudget(16, 854, 16, 232, 16, 98, 16, 98, "SpareStepOdd")]
    [CpuBudget(16, 854, 18, 227, 16, 98, 16, 98, "SpareStepSigned")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepIndex")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepInput")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepOverwrite")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepExtend")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepFlags")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepEntry")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepLatch")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepExtra")]
    [CpuBudget(18, 286, 18, 71, 18, 33, 18, 33, "SpareStepSkip")]
    public void UnusedStrideIndex(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool fold = shape is "SpareStep" or "SpareStepRotate" or "SpareStepBound" or "SpareStepReads" or
            "SpareStepMixed" or "SpareStepOdd" or "SpareStepSigned";
        bool counted = shape is not ("SpareStepRotate" or "SpareStepSigned");
        bool flags = shape == "SpareStepFlags";
        const string body = "method:stride:BB1", latch = "method:stride:BB2";
        var a = new M68kAssembler();
        if (fold) EmitSequence(a, "761FC680"); // D3 = D0 & 31
        else a.EmitWord(0x7607);
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, latch);
        a.Mark(body);
        if (shape == "SpareStepEntry") a.Mark("public:body");
        a.EmitWord(shape switch
        {
            "SpareStepInput" => (ushort)0xD082,
            "SpareStepOverwrite" => (ushort)0xD484,
            "SpareStepReads" => (ushort)0xD098,
            "SpareStepExtend" => (ushort)0xD184,
            _ => (ushort)0xD084
        });
        if (shape == "SpareStepMixed") a.EmitWord(0xB181);
        a.EmitWord(shape == "SpareStepOdd" ? (ushort)0x5684 : (ushort)0x5884);
        if (shape == "SpareStepExtra") a.Mark("public:increment");
        a.EmitWord(shape == "SpareStepSkip" ? (ushort)0x5482 : (ushort)0x5282);
        a.Mark(latch);
        if (shape == "SpareStepLatch") a.Mark("public:latch");
        if (counted) a.EmitDbra(3, body);
        else
        {
            a.EmitWord(0xB483);
            a.EmitBranch(shape == "SpareStepSigned" ? M68kCondition.LessThan : M68kCondition.CarrySet, body);
        }
        int dead = shape switch { "SpareStepIndex" => 8, "SpareStepBound" => 4, _ => 12 };
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None, flags ? 31 : 0,
            deadData: dead, keepLiteral: !fold);
        if (fold)
        {
            Assert.DoesNotContain("5282", Convert.ToHexString(code));
            Assert.Contains(a.GetInstructionStream(), op => op.Opcode == 0x51CB);
        }
    }

    [Theory]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitByte")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitWord")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitIndex")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitInverse")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitMinus")]
    [CpuBudget(14, 48, 14, 11, 14, 5, 14, 5, "MaskedExitPlus")]
    [CpuBudget(14, 52, 14, 11, 14, 5, 14, 5, "MaskedExitLive")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitBefore")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitEntry")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitAlias")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitFlags")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitEffects")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitSource")]
    [CpuBudget(24, 68, 24, 15, 24, 8, 24, 8, "MaskedExitCount")]
    [CpuBudget(24, 78, 24, 18, 24, 10, 24, 10, "MaskedExitWide")]
    public void GuardedMaskReturn(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool word = shape == "MaskedExitWord";
        bool scratch = shape is not ("MaskedExitLive" or "MaskedExitCount");
        bool fold = shape is "MaskedExitByte" or "MaskedExitWord" or "MaskedExitIndex" or "MaskedExitInverse" or
            "MaskedExitMinus" or "MaskedExitPlus" or "MaskedExitLive";
        int cc = shape switch { "MaskedExitInverse" => 6, "MaskedExitPlus" => 10, "MaskedExitMinus" => 11, _ => 7 };
        var flags = shape == "MaskedExitFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        const string alt = "method:masked:BB3";
        int saved = shape == "MaskedExitIndex" ? 6 : 2;
        int pop = 0x201F | saved << 9;
        var a = new M68kAssembler();
        EmitSequence(a, "22005281"); // Compare D0 + 1 separately from the result.
        a.EmitWord((ushort)(0x2F00 | saved));
        if (shape == "MaskedExitBefore") a.Mark("public:save");
        a.EmitWord((ushort)(0x2000 | saved << 9));
        a.EmitWord(shape == "MaskedExitCount" ? (ushort)0x4A83 : (ushort)0x4A81);
        a.EmitBranch((M68kCondition)cc, alt);
        a.EmitWord((ushort)pop);
        int uses = scratch && shape != "MaskedExitEffects" ? 253 : 255;
        a.SetInstructionEffects(a.Offset, new((ushort)uses, 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alt);
        if (shape == "MaskedExitEntry") a.Mark("public:mask");
        a.EmitWord(shape == "MaskedExitWide" ? (ushort)0x70FF : (ushort)0x7000);
        if (shape == "MaskedExitAlias") a.Mark("public:partial");
        a.EmitWord((ushort)((word ? 0x3000 : 0x1000) | (shape == "MaskedExitSource" ? 3 : saved)));
        a.EmitWord((ushort)pop);
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, flags,
            CcrMask(flags), keepLiteral: !fold);
        if (fold)
        {
            Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode == pop);
            Assert.Single(a.GetInstructionStream(), op => op.Opcode == 0x4E75);
        }
    }

    [Theory]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "WidthChoice")]
    [CpuBudget(28, 82, 28, 18, 28, 7, 28, 7, "WidthChoiceSign")]
    [CpuBudget(26, 82, 26, 18, 26, 7, 26, 7, "WidthChoiceNe")]
    [CpuBudget(22, 72, 22, 17, 22, 7, 22, 7, "WidthChoicePost")]
    [CpuBudget(22, 76, 22, 19, 22, 7, 22, 7, "WidthChoicePre")]
    [CpuBudget(28, 82, 28, 18, 28, 6, 28, 6, "WidthChoiceLong")]
    [CpuBudget(26, 80, 26, 17, 26, 7, 26, 7, "WidthChoiceOffset")]
    [CpuBudget(28, 86, 28, 19, 28, 8, 28, 8, "WidthChoiceIndex")]
    [CpuBudget(28, 100, 28, 23, 30, 9, 30, 9, "WidthChoiceLive")]
    [CpuBudget(28, 100, 28, 23, 30, 9, 30, 9, "WidthChoiceFlags")]
    [CpuBudget(30, 108, 30, 24, 30, 9, 30, 9, "WidthChoiceAlt")]
    [CpuBudget(30, 108, 30, 24, 30, 9, 30, 9, "WidthChoiceOtherMask")]
    [CpuBudget(28, 102, 28, 24, 30, 9, 30, 9, "WidthChoiceOtherRead")]
    [CpuBudget(28, 100, 28, 23, 30, 9, 30, 9, "WidthChoiceJoin")]
    [CpuBudget(32, 116, 32, 25, 32, 10, 32, 10, "WidthChoiceExtra")]
    public void ConditionalWidth(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool keep = shape == "WidthChoiceLive";
        bool fold = shape is "WidthChoice" or "WidthChoiceSign" or "WidthChoiceNe" or "WidthChoicePost" or
            "WidthChoicePre" or "WidthChoiceLong" or "WidthChoiceOffset" or "WidthChoiceIndex";
        var flags = shape == "WidthChoiceFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        const string alt = "method:narrow:BB2", join = "method:narrow:BB3";
        var a = new M68kAssembler();
        EmitSequence(a, "21C03044");
        if (shape == "WidthChoiceIndex") a.EmitWord(0x7404);
        EmitSequence(a, shape switch
        {
            "WidthChoicePost" => "22182018",
            "WidthChoicePre" => "22212021",
            "WidthChoiceLong" => "22383040203900033000",
            "WidthChoiceIndex" => "2238304020302000",
            "WidthChoiceOtherRead" => "2238310020301000",
            "WidthChoiceOffset" => "2238304020280004",
            _ => "2238304020383044"
        });
        int cc = shape switch { "WidthChoiceSign" => 11, "WidthChoiceNe" => 6, _ => 7 };
        a.EmitBranch((M68kCondition)cc, alt);
        a.Mark(join);
        if (shape == "WidthChoiceJoin") a.Mark("public:join");
        EmitSequence(a, "70003001");
        a.SetInstructionEffects(a.Offset, new((ushort)(keep ? 255 : 253), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alt);
        if (shape == "WidthChoiceAlt") a.Mark("public:alt");
        if (shape == "WidthChoiceExtra") a.EmitWord(0x5282);
        a.EmitWord(0x0281);
        a.EmitLong(shape == "WidthChoiceOtherMask" ? 511u : 255u);
        a.EmitBranch(M68kCondition.True, join);
        bool reuseZero = target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 &&
            shape is "WidthChoiceJoin" or "WidthChoiceFlags" or "WidthChoiceLive" or "WidthChoiceOtherRead";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, !keep, flags,
            CcrMask(flags), keepLiteral: !fold && !reuseZero);
        if (reuseZero)
        {
            // The alternate arm may reuse zero, but must still return via the common word copy.
            Assert.EndsWith("6706700030014E751001220060F44E75", Convert.ToHexString(code));
        }
        if (fold)
        {
            string hex = Convert.ToHexString(code);
            Assert.Contains(cc == 7 ? "30014E7510014E75" : "30014E75700010014E75", hex);
            if (cc == 6) Assert.DoesNotContain("70003001", hex);
        }
    }

    [Theory]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "EdgeClear")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "EdgeClearZero")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "EdgeClearFall")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "EdgeClearMove")]
    [CpuBudget(18, 64, 18, 14, 18, 5, 18, 5, "EdgeClearLong")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "EdgeClearLive")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearSign")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearNarrow")]
    [CpuBudget(18, 46, 18, 10, 18, 4, 18, 4, "EdgeClearCompare")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearOther")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearAnother")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearAlias")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearBranch")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearOverride")]
    [CpuBudget(14, 38, 14, 10, 14, 5, 14, 5, "EdgeClearTarget")]
    [CpuBudget(14, 40, 14, 8, 14, 4, 14, 4, "EdgeClearCarry")]
    public void ProvenZeroRemoval(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool fall = shape == "EdgeClearFall";
        int data = shape is "EdgeClearMove" or "EdgeClearLong" ? 1 : 0;
        var a = new M68kAssembler();
        var flags = M68kConditionCodeSet.All;
        if (shape == "EdgeClearOverride")
            a.SetInstructionEffects(a.Offset, new(1, 0, 0, 0, M68kConditionCodeSet.None, flags,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "EdgeClearMove" => "2200",
            "EdgeClearLong" => "21C0304422383044",
            "EdgeClearNarrow" => "4A40",
            "EdgeClearCompare" => "0C8000010000",
            "EdgeClearCarry" => "D082",
            _ => "4A80"
        });
        if (shape == "EdgeClearBranch") a.Mark("public:test");
        int cc = shape switch { "EdgeClearSign" => 11, "EdgeClearOther" or "EdgeClearFall" => 6, _ => 7 };
        const string alt = "method:edge:BB2";
        a.EmitBranch((M68kCondition)cc, alt);
        void Clear()
        {
            if (shape == "EdgeClearTarget")
                a.SetInstructionEffects(a.Offset, new(0, 1, 0, 0, M68kConditionCodeSet.None, flags,
                    M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            a.EmitWord((ushort)(0x7000 | (shape == "EdgeClearAnother" ? 2 : data) << 9));
            if (shape != "EdgeClearLive") a.EmitWord((ushort)((shape == "EdgeClearZero" ? 0x3003 : 0x1003) | data << 9));
        }
        if (fall) Clear();
        else a.EmitWord(0x5284);
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, flags, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alt);
        if (shape == "EdgeClearAlias") a.Mark("method:entry");
        if (fall) a.EmitWord(0x5284);
        else Clear();
        bool keep = shape is not ("EdgeClear" or "EdgeClearZero" or "EdgeClearFall" or
            "EdgeClearMove" or "EdgeClearLong" or "EdgeClearLive");
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, 31, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepForward")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepBack")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepWord")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepEight")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepStack")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepMove")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "LeaStepSame")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepNew")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepOffset")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepNeg")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "LeaStepZero")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepAddWord")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepMax")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaStepMin")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "LeaStepOverflow")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "LeaStepUnderflow")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LeaStepDifferent")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LeaStepData")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LeaStepEntry")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "LeaStepOperand")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LeaStepFlags")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "LeaStepOverride")]
    public void FoldsAddressAdjustments(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        string first = shape switch
        {
            "LeaStepMove" => "2248",
            "LeaStepStack" => "43D7",
            "LeaStepSame" => "43D1",
            "LeaStepNew" => "43D3",
            "LeaStepOffset" => "43E8000C",
            "LeaStepZero" => "43E8FFFC",
            "LeaStepNeg" => "43E8FFF0",
            "LeaStepMax" => "43E87FFB",
            "LeaStepMin" => "43E88004",
            "LeaStepOverflow" => "43E87FFC",
            "LeaStepUnderflow" => "43E88003",
            "LeaStepOperand" => "43F00008",
            _ => "43D0"
        };
        EmitSequence(a, first);
        if (shape == "LeaStepEntry") a.Mark("public:adjust");
        if (shape == "LeaStepOverride")
            a.SetInstructionEffects(a.Offset, new(0, 0, 2, 2, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "LeaStepEight" => "5089",
            "LeaStepWord" => "5849",
            "LeaStepBack" or "LeaStepMin" or "LeaStepUnderflow" => "5989",
            "LeaStepAddWord" => "D2FCFEDC",
            "LeaStepDifferent" => "5888",
            "LeaStepData" => "5881",
            "LeaStepFlags" => "D281",
            _ => "5889"
        });
        bool keep = shape is "LeaStepOverflow" or "LeaStepUnderflow" or "LeaStepDifferent" or
            "LeaStepData" or "LeaStepEntry" or "LeaStepOperand" or "LeaStepFlags" or "LeaStepOverride";
        bool pair = first.Length == 4 && shape is not ("LeaStepAddWord" or "LeaStepSame");
        keep |= pair && target == M68kCpuTarget.M68020;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, sameSize: !keep && pair, keepLiteral: keep);
    }

    [Theory]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlot")]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlotFalse")]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlotSign")]
    [CpuBudget(22, 90, 22, 18, 22, 8, 22, 8, "GuardSlotBase")]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlotAlternate")]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlotFall")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotEntry")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotPublic")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotOffset")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotReg")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotOther")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotBranch")]
    [CpuBudget(22, 86, 22, 17, 22, 7, 22, 7, "GuardSlotFlags")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotEffects")]
    [CpuBudget(26, 116, 26, 21, 26, 10, 26, 10, "GuardSlotJoin")]
    [CpuBudget(24, 94, 24, 18, 24, 8, 24, 8, "GuardSlotNewReg")]
    [CpuBudget(22, 90, 22, 18, 22, 8, 22, 8, "GuardSlotNewBase")]
    [CpuBudget(22, 90, 22, 18, 22, 8, 22, 8, "GuardSlotNewZero")]
    [CpuBudget(26, 94, 26, 18, 26, 8, 26, 8, "GuardSlotNewFall")]
    [CpuBudget(28, 110, 28, 21, 28, 9, 28, 9, "GuardSlotNewLive")]
    public void GuardedFrameReload(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        bool direct = shape is "GuardSlotBase" or "GuardSlotNewBase";
        bool retarget = shape.StartsWith("GuardSlotNew", StringComparison.Ordinal);
        int dead = !retarget ? 0 : shape == "GuardSlotNewLive" ? 8 : 24;
        bool fall = shape is "GuardSlotFall" or "GuardSlotNewFall";
        bool join = shape == "GuardSlotJoin";
        int data = shape == "GuardSlotAlternate" ? 6 : 3;
        const string alt = "method:reload:BB2";
        var a = new M68kAssembler();
        bool zero = shape == "GuardSlotNewZero";
        EmitSequence(a, direct || zero ? "518F2E802F470004" : "518F2F4000042E87");
        var flags = M68kConditionCodeSet.All;
        void Load(bool next)
        {
            if (next && shape == "GuardSlotEffects")
                a.SetInstructionEffects(a.Offset, new(0, 8, 128, 0, M68kConditionCodeSet.None,
                    flags, M68kMemorySet.Stack, M68kMemorySet.None, 0, false, false));
            int d = next && (retarget || shape == "GuardSlotReg") ? 4 : data;
            a.EmitWord((ushort)(d << 9 | (direct ? 0x2017 : shape == "GuardSlotOther" ? 0x2028 : 0x202F)));
            if (!direct) a.EmitWord(zero ? (ushort)0 : next && shape == "GuardSlotOffset" ? (ushort)2 : (ushort)4);
        }
        Load(false);
        if (shape == "GuardSlotBranch") a.Mark("public:branch");
        int cc = shape switch { "GuardSlotFalse" => 7, "GuardSlotSign" => 11, _ => 6 };
        a.EmitBranch((M68kCondition)cc, alt);
        if (fall)
        {
            Load(true);
            if (retarget) a.EmitWord(0xD084); // ADD.L D4,D0
        }
        if (join) a.EmitWord(0x5282);
        else
        {
            a.EmitWord(0x508F);
            a.SetInstructionEffects(a.Offset, new((ushort)(255 & ~dead), 0, 127, 128, flags, M68kConditionCodeSet.None,
                M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
        a.Mark(alt);
        if (shape == "GuardSlotPublic") a.Mark("public:target");
        if (shape == "GuardSlotEntry") a.Mark("method:entry");
        if (!fall) Load(true);
        int operand = !retarget ? data : fall ? 2 : 4;
        if (shape != "GuardSlotFlags") a.EmitWord((ushort)(0xD080 | operand));
        a.EmitWord(0x508F);
        bool keep = shape is "GuardSlotEntry" or "GuardSlotPublic" or "GuardSlotOffset" or "GuardSlotReg" or
            "GuardSlotOther" or "GuardSlotBranch" or "GuardSlotEffects" or "GuardSlotJoin" or "GuardSlotNewLive";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, 31, keepLiteral: keep, deadData: dead);
    }

    [Theory]
    [CpuBudget(14, 72, 14, 13, 14, 7, 14, 7, "SlotStore")]
    [CpuBudget(16, 76, 16, 14, 16, 8, 16, 8, "SlotStoreCopy")]
    [CpuBudget(18, 104, 18, 18, 18, 9, 18, 9, "SlotStoreChange")]
    [CpuBudget(14, 72, 14, 13, 14, 7, 14, 7, "SlotStoreOther")]
    [CpuBudget(18, 84, 18, 16, 18, 8, 18, 8, "SlotStoreWord")]
    [CpuBudget(22, 96, 22, 18, 22, 8, 22, 8, "SlotStoreOverlap")]
    [CpuBudget(22, 108, 22, 20, 22, 10, 22, 10, "SlotStoreStride")]
    [CpuBudget(18, 88, 18, 16, 18, 8, 18, 8, "SlotStoreRewrite")]
    [CpuBudget(18, 88, 18, 16, 18, 8, 18, 8, "SlotStoreEntry")]
    [CpuBudget(18, 88, 18, 16, 18, 8, 18, 8, "SlotStoreJump")]
    [CpuBudget(22, 96, 22, 18, 22, 8, 22, 8, "SlotStoreBase")]
    [CpuBudget(22, 112, 22, 22, 22, 10, 22, 10, "SlotStoreClobber")]
    [CpuBudget(14, 72, 14, 13, 14, 7, 14, 7, "SlotStoreFlags")]
    [CpuBudget(22, 104, 22, 17, 22, 11, 22, 11, "SlotStoreLong")]
    [CpuBudget(18, 92, 18, 17, 18, 9, 18, 9, "SlotStoreRead")]
    public void ReusesIndirectStackStores(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "518F2E812F420004");
        int addr = shape == "SlotStoreOther" ? 4 : 0;
        int offset = shape == "SlotStoreOverlap" ? 2 : 4;
        a.EmitWord((ushort)((shape == "SlotStoreBase" ? 0x41E9 : 0x41EF) | addr << 9));
        a.EmitWord((ushort)offset);
        if (shape == "SlotStoreEntry") a.Mark("public:middle");
        if (shape == "SlotStoreRead") EmitSequence(a, "2210B380");
        if (shape == "SlotStoreChange") EmitSequence(a, "D083E188");
        if (shape == "SlotStoreStride") EmitSequence(a, "22105588");
        if (shape == "SlotStoreClobber") EmitSequence(a, "B7902049");
        if (shape == "SlotStoreLong") EmitSequence(a, "D0815282D083D085");
        if (shape == "SlotStoreRewrite") a.Mark("method:entry");
        int src = shape == "SlotStoreFlags" ? 5 : 0;
        a.EmitWord((ushort)((shape == "SlotStoreWord" ? 0x3080 : 0x2080) | addr << 9 | src));
        if (shape == "SlotStoreJump") a.Mark("public:reload");
        int dest = shape == "SlotStoreCopy" ? 6 : src;
        a.EmitWord((ushort)(0x202F | dest << 9));
        a.EmitWord(4);
        a.EmitWord(0x508F);
        bool keep = shape is "SlotStoreWord" or "SlotStoreOverlap" or "SlotStoreStride" or
            "SlotStoreRewrite" or "SlotStoreEntry" or "SlotStoreJump" or "SlotStoreBase" or "SlotStoreClobber";
        // Folding the two initial stores into the LEA is independent of
        // forwarding the guarded reload. Keep the entire suffix literal.
        bool setupOnly = keep && shape is not ("SlotStoreOverlap" or "SlotStoreBase");
        var tail = a.Link(0x10000, new Dictionary<string, uint>()).Bytes[12..];
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: keep && !setupOnly);
        if (setupOnly) Assert.Equal("518F41D720C12082" + Convert.ToHexString(tail) + "4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ExtendInPlaceByte")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ExtendInPlaceWord")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ExtendInPlaceSource")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ExtendInPlaceTemp")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceLive")]
    [CpuBudget(8, 28, 8, 7, 8, 2, 8, 2, "ExtendInPlaceCCR")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceCopy")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceEntry")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceHigh")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceEffects")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceLiteral")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ExtendInPlaceOverride")]
    public void MaskInsteadOfCopyBack(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        int data = shape == "ExtendInPlaceSource" ? 4 : 0;
        int temp = shape == "ExtendInPlaceTemp" ? 5 : 1;
        bool word = shape == "ExtendInPlaceWord";
        bool live = shape == "ExtendInPlaceLive";
        var a = new M68kAssembler();
        a.EmitWord((ushort)((shape == "ExtendInPlaceLiteral" ? 0x70FF : 0x7000) | temp << 9));
        if (shape == "ExtendInPlaceEntry") a.Mark("public:middle");
        if (shape == "ExtendInPlaceOverride")
            a.SetInstructionEffects(a.Offset, new(3, 2, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)((word ? 0x3000 : 0x1000) | temp << 9 | data));
        if (shape == "ExtendInPlaceCopy") a.Mark("method:entry");
        int result = shape == "ExtendInPlaceHigh" ? 3 : data;
        if (shape == "ExtendInPlaceEffects")
            a.SetInstructionEffects(a.Offset, new(2, 1, 0, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)(0x2000 | result << 9 | temp));
        bool fold = target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 &&
            shape is "ExtendInPlaceByte" or "ExtendInPlaceWord" or "ExtendInPlaceSource" or
                "ExtendInPlaceTemp" or "ExtendInPlaceCCR";
        var flags = shape == "ExtendInPlaceCCR" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            sameSize: fold, keepLiteral: !fold, deadData: live ? 0 : 1 << temp);
    }

    [Theory]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "MoveMaskByte")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "MoveMaskWord")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "MoveMaskAlt")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskLive")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskPartial")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskSign")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskEntry")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskEffect")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskLiteral")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "MoveMaskOther")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "MoveMaskCcr")]
    public void MaskedCopyWidth(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        int d = shape == "MoveMaskAlt" ? 6 : 1;
        var a = new M68kAssembler();
        a.EmitWord(0x0280);
        a.EmitLong(shape == "MoveMaskWord" ? 65535u : shape == "MoveMaskLiteral" ? 511u : 255u);
        if (shape == "MoveMaskEntry") a.Mark("public:copy");
        if (shape == "MoveMaskEffect")
            a.SetInstructionEffects(a.Offset, new(1, 2, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        int copy = shape switch { "MoveMaskPartial" => 0x3000, "MoveMaskOther" => 0x2003, _ => 0x2000 };
        a.EmitWord((ushort)(copy | d << 9));
        var flags = shape == "MoveMaskSign" ? M68kConditionCodeSet.All :
            M68kConditionCodeSet.All & ~M68kConditionCodeSet.Negative;
        bool fold = shape is "MoveMaskByte" or "MoveMaskWord" or "MoveMaskAlt" or "MoveMaskCcr";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold, deadData: shape is "MoveMaskLive" or "MoveMaskOther" or "MoveMaskPartial" or "MoveMaskEffect" ? 0 : 1);
    }

    [Theory]
    [CpuBudget(12, 38, 12, 10, 12, 4, 12, 4, "TestedZero")]
    [CpuBudget(12, 38, 12, 10, 12, 4, 12, 4, "TestedZeroWord")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroLive")]
    [CpuBudget(12, 38, 12, 10, 12, 4, 12, 4, "TestedZeroFlags")]
    [CpuBudget(14, 46, 14, 11, 14, 4, 14, 4, "TestedZeroEntry")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroSource")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroSize")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroOther")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroGuard")]
    [CpuBudget(12, 38, 12, 10, 14, 4, 14, 4, "TestedZeroArm")]
    [CpuBudget(12, 38, 12, 10, 14, 4, 14, 4, "TestedZeroOverride")]
    [CpuBudget(10, 38, 10, 9, 8, 4, 8, 4, "TestedZeroSkip")]
    [CpuBudget(14, 38, 14, 9, 16, 4, 16, 4, "TestedZeroFall")]
    [CpuBudget(14, 46, 14, 11, 12, 4, 12, 4, "TestedZeroSign")]
    [CpuBudget(18, 44, 18, 10, 20, 4, 20, 4, "TestedZeroTwo")]
    public void ZeroEdgeAndShortReturns(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool live = shape is "TestedZeroLive" or "TestedZeroSource";
        var flags = shape == "TestedZeroFlags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        const string alt = "method:guard:BB2";
        bool fall = shape == "TestedZeroFall";
        a.EmitWord(shape == "TestedZeroSize" ? (ushort)0x4A40 : (ushort)0x4A80);
        if (shape == "TestedZeroGuard") a.Mark("public:guard");
        int cc = shape switch { "TestedZeroOther" or "TestedZeroFall" => 6, "TestedZeroSign" => 11, _ => 7 };
        a.EmitBranch((M68kCondition)cc, alt);
        if (shape == "TestedZeroTwo") EmitSequence(a, "02810000FFFF");
        if (fall) EmitSequence(a, "0281000000FF");
        if (shape == "TestedZeroArm") a.Mark("public:exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(live || shape == "TestedZeroOverride" ? 255 : 254), 0,
            127, 128, flags, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alt);
        if (shape == "TestedZeroEntry") a.Mark("public:mask");
        if (shape == "TestedZeroSkip" || fall) a.EmitWord(0x5281);
        else
        {
            a.EmitWord(shape == "TestedZeroSource" ? (ushort)0x0280 : (ushort)0x0281);
            a.EmitLong(shape == "TestedZeroWord" ? 65535u : 255u);
        }
        bool fold = target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060
            ? shape is not ("TestedZeroFall" or "TestedZeroEntry" or "TestedZeroArm" or "TestedZeroOverride" or "TestedZeroTwo")
            : shape is "TestedZero" or "TestedZeroWord" or "TestedZeroFlags" or "TestedZeroArm" or
                "TestedZeroOverride" or "TestedZeroFall" or "TestedZeroTwo";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold, deadData: live ? 0 : 1);
    }

    [Theory]
    [CpuBudget(28, 102, 28, 20, 28, 9, 28, 9, "GuardAlias")]
    [CpuBudget(24, 94, 24, 19, 24, 9, 24, 9, "GuardAliasBase")]
    [CpuBudget(28, 102, 28, 20, 28, 9, 28, 9, "GuardAliasZero")]
    [CpuBudget(28, 94, 28, 18, 28, 8, 28, 8, "GuardAliasFall")]
    [CpuBudget(26, 94, 26, 19, 26, 8, 26, 8, "GuardAliasFlags")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasPublic")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasEntry")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasOffset")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasReg")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasOther")]
    [CpuBudget(30, 110, 30, 23, 30, 10, 30, 10, "GuardAliasSmall")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasEffect")]
    [CpuBudget(30, 114, 30, 23, 30, 10, 30, 10, "GuardAliasBefore")]
    [CpuBudget(28, 120, 28, 23, 28, 11, 28, 11, "GuardAliasJoin")]
    public void GuardedIndirectFrameReload(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool direct = shape == "GuardAliasBase";
        bool fall = shape == "GuardAliasFall";
        bool join = shape == "GuardAliasJoin";
        var flags = M68kConditionCodeSet.All;
        const string alt = "method:reload:BB2";
        EmitSequence(a, direct ? "518F2E802F4700042617" : "518F2F4000042E87262F0004");
        if (shape == "GuardAliasBefore") a.Mark("public:test");
        a.EmitBranch(shape == "GuardAliasZero" ? M68kCondition.Equal : (M68kCondition)6, alt);

        void Indirect()
        {
            EmitSequence(a, shape switch
            {
                "GuardAliasBase" => "43D7",
                "GuardAliasOffset" => "43EF0002",
                "GuardAliasOther" => "43E80004",
                _ => "43EF0004"
            });
            if (shape == "GuardAliasEntry") a.Mark("public:read");
            if (shape == "GuardAliasEffect")
                a.SetInstructionEffects(a.Offset, new(0, 8, 2, 0, M68kConditionCodeSet.None, flags,
                    M68kMemorySet.Stack, M68kMemorySet.None, 0, false, false));
            a.EmitWord(shape switch
            {
                "GuardAliasReg" => (ushort)0x2811,
                "GuardAliasSmall" => (ushort)0x3611,
                _ => (ushort)0x2611
            });
        }
        if (fall) Indirect();
        if (join) a.EmitWord(0x5282);
        else
        {
            a.EmitWord(0x508F);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, flags, M68kConditionCodeSet.None,
                M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
        a.Mark(alt);
        if (shape == "GuardAliasPublic") a.Mark("public:alias");
        if (!fall) Indirect();
        if (shape != "GuardAliasFlags") a.EmitWord(0xD083);
        a.EmitWord(0x508F);
        bool fold = shape is "GuardAlias" or "GuardAliasBase" or "GuardAliasZero" or "GuardAliasFall" or
            "GuardAliasFlags";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, 31, keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(20, 98, 20, 21, 20, 8, 20, 8, "StoreSlotAddress")]
    [CpuBudget(22, 106, 22, 22, 22, 9, 22, 9, "StoreSlotQuick")]
    [CpuBudget(26, 136, 26, 27, 26, 11, 26, 11, "StoreSlotChain")]
    [CpuBudget(22, 102, 22, 23, 22, 9, 22, 9, "StoreSlotSwap")]
    [CpuBudget(20, 102, 20, 21, 20, 10, 20, 10, "StoreSlotKeep")]
    [CpuBudget(20, 102, 20, 21, 20, 10, 20, 10, "StoreSlotEntry")]
    [CpuBudget(24, 110, 24, 23, 24, 10, 24, 10, "StoreSlotBase")]
    [CpuBudget(18, 94, 18, 20, 18, 8, 18, 8, "StoreSlotPointer")]
    [CpuBudget(22, 112, 22, 24, 22, 11, 22, 11, "StoreSlotRead")]
    [CpuBudget(20, 98, 20, 21, 20, 10, 20, 10, "StoreSlotWord")]
    [CpuBudget(20, 102, 20, 21, 20, 10, 20, 10, "StoreSlotOverride")]
    [CpuBudget(24, 110, 24, 23, 24, 10, 24, 10, "StoreSlotFirst")]
    [CpuBudget(20, 102, 20, 21, 20, 10, 20, 10, "StoreSlotGap")]
    [CpuBudget(26, 124, 26, 24, 26, 13, 26, 13, "StoreSlotLimit")]
    public void FoldFrameStoreAddress(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, "518F2E872F460004");
        if (shape == "StoreSlotFirst")
            a.SetInstructionEffects(a.Offset, new(0, 0, 128, 2, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape == "StoreSlotBase" ? "43E80004" : "43EF0004");
        if (shape == "StoreSlotGap") a.Mark("public:adjust");
        EmitSequence(a, shape switch
        {
            "StoreSlotQuick" => "5280",
            "StoreSlotChain" => "D083E188B580",
            "StoreSlotSwap" => "4840",
            "StoreSlotLimit" => "D0815282D083D085",
            "StoreSlotPointer" => "2248",
            "StoreSlotRead" => "2211B380",
            "StoreSlotAddress" => "",
            _ => "B380"
        });
        if (shape == "StoreSlotEntry") a.Mark("public:store");
        if (shape == "StoreSlotOverride")
            a.SetInstructionEffects(a.Offset, new(1, 0, 2, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.Stack, 0, false, false));
        a.EmitWord(shape == "StoreSlotWord" ? (ushort)0x3280 : (ushort)0x2280);
        // Observe the stored value independently of frame forwarding.
        EmitSequence(a, "57C32A1F2C1F");
        bool fold = shape is "StoreSlotAddress" or "StoreSlotQuick" or "StoreSlotChain" or "StoreSlotSwap";
        bool setupOnly = !fold && shape is not ("StoreSlotPointer" or "StoreSlotFirst" or "StoreSlotBase");
        var tail = a.Link(0x10000, new Dictionary<string, uint>()).Bytes[12..];
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            deadBase: shape != "StoreSlotKeep", keepLiteral: !setupOnly && !fold && shape != "StoreSlotPointer");
        if (setupOnly) Assert.Equal("518F43D722C72286" + Convert.ToHexString(tail) + "4E75", Convert.ToHexString(code));
        if (shape == "StoreSlotPointer") Assert.Contains("208057C3", Convert.ToHexString(code));
        if (fold) Assert.Contains("2F40000457C3", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrPair")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "FixedPtrLoad")]
    [CpuBudget(8, 32, 8, 9, 8, 3, 8, 3, "FixedPtrWord")]
    [CpuBudget(8, 32, 8, 9, 8, 3, 8, 3, "FixedPtrByte")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrBack")]
    [CpuBudget(8, 38, 8, 9, 8, 3, 8, 3, "FixedPtrAlu")]
    [CpuBudget(10, 40, 10, 10, 10, 3, 10, 3, "FixedPtrLong")]
    [CpuBudget(14, 40, 14, 10, 14, 3, 14, 3, "FixedPtrHigh")]
    [CpuBudget(12, 36, 12, 9, 12, 3, 12, 3, "FixedPtrEdge")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrWrap")]
    [CpuBudget(12, 36, 12, 9, 12, 3, 12, 3, "FixedPtrNegative")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FixedPtrOnly")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrCarry")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrSigned")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrFlags")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrKeepStep")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrKeepBase")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrLabel")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrMiddle")]
    [CpuBudget(16, 48, 16, 11, 16, 6, 16, 6, "FixedPtrEffects")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "FixedPtrDifferent")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "FixedPtrSame")]
    [CpuBudget(12, 40, 12, 9, 12, 5, 12, 5, "FixedPtrOther")]
    [CpuBudget(10, 32, 10, 8, 10, 3, 10, 3, "FixedPtrAlt")]
    public void ComputedLiteralAddresses(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool read = shape is "FixedPtrWord" or "FixedPtrByte" or "FixedPtrLoad" or "FixedPtrAlu" or "FixedPtrLong";
        bool liveFlags = shape == "FixedPtrFlags";
        bool carry = shape == "FixedPtrCarry";
        bool single = shape == "FixedPtrOnly";
        uint basis = shape switch
        {
            "FixedPtrLong" => 0x00033040u,
            "FixedPtrHigh" => 0x80903478u,
            "FixedPtrEdge" => 0x00007FFEu,
            "FixedPtrWrap" => 0xFFFFFFFBu,
            "FixedPtrNegative" => 0xFFFF7FFEu,
            _ => 0x00003040u
        };
        a.EmitWord(0x243C);
        a.EmitLong(basis);
        if (shape == "FixedPtrLabel") a.Mark("public:stride");
        EmitSequence(a, shape switch
        {
            "FixedPtrWord" => "7602",
            "FixedPtrByte" => "7601",
            "FixedPtrWrap" => "7608",
            "FixedPtrAlt" => "76F8",
            "FixedPtrSigned" => "263C4321FFFC",
            _ => "7604"
        });
        if (shape == "FixedPtrMiddle") a.Mark("public:base");
        a.EmitWord(shape == "FixedPtrOther" ? (ushort)0x2045 : (ushort)0x2042);
        if (shape == "FixedPtrEffects")
            a.SetInstructionEffects(a.Offset, new(8, 0, 1, 1, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "FixedPtrBack" => (ushort)0x91C3,
            "FixedPtrSigned" => (ushort)0xD0C3,
            "FixedPtrDifferent" => (ushort)0xD1C4,
            _ => (ushort)0xD1C3
        });
        if (!single) a.EmitWord(shape == "FixedPtrSame" ? (ushort)0x2042 : (ushort)0x2242);
        if (read) EmitSequence(a, shape switch
        {
            "FixedPtrWord" => "3011",
            "FixedPtrByte" => "1011",
            "FixedPtrAlu" => "D091",
            _ => "2011"
        });
        var flags = liveFlags || read ? M68kConditionCodeSet.All :
            carry ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        int dead = shape switch { "FixedPtrKeepStep" => 4, "FixedPtrKeepBase" => 8, _ => 12 };
        bool keep = liveFlags || dead != 12 || shape is "FixedPtrLabel" or "FixedPtrMiddle" or
            "FixedPtrEffects";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            CcrMask(flags), deadBase: read, keepLiteral: keep, deadData: dead);
        if (shape == "FixedPtrDifferent") Assert.Contains("D1C4", Convert.ToHexString(code));
        if (shape == "FixedPtrSame") Assert.Equal("307C30404E75", Convert.ToHexString(code));
        if (shape == "FixedPtrOther") Assert.Contains("2045D1C3", Convert.ToHexString(code));
        if (shape == "FixedPtrLoad") Assert.Equal("307C304020184E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 44, 8, 11, 8, 4, 8, 4, "AfterRead")]
    [CpuBudget(8, 36, 8, 11, 8, 4, 8, 4, "AfterReadByte")]
    [CpuBudget(8, 36, 8, 11, 8, 4, 8, 4, "AfterReadWord")]
    [CpuBudget(8, 46, 8, 12, 8, 4, 8, 4, "AfterReadBack")]
    [CpuBudget(8, 42, 8, 12, 8, 4, 8, 4, "AfterReadBackMixed")]
    [CpuBudget(8, 44, 8, 11, 8, 4, 8, 4, "AfterReadQuick")]
    [CpuBudget(8, 44, 8, 11, 8, 4, 8, 4, "AfterReadQuickWord")]
    [CpuBudget(8, 46, 8, 12, 8, 4, 8, 4, "AfterReadSub")]
    [CpuBudget(8, 36, 8, 11, 8, 4, 8, 4, "AfterReadMixed")]
    [CpuBudget(8, 48, 8, 11, 8, 4, 8, 4, "AfterReadAlu")]
    [CpuBudget(10, 48, 10, 12, 10, 4, 10, 4, "AfterReadBaseLive")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "AfterReadTempLive")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "AfterReadEntry")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "AfterReadSecond")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "AfterReadOffset")]
    [CpuBudget(8, 44, 8, 11, 8, 4, 8, 4, "AfterReadOther")]
    [CpuBudget(12, 52, 12, 13, 12, 5, 12, 5, "AfterReadOverride")]
    [CpuBudget(12, 52, 12, 12, 12, 5, 12, 5, "AfterReadStore")]
    [CpuBudget(8, 46, 8, 11, 8, 4, 8, 4, "AfterReadFlag")]
    [CpuBudget(8, 46, 8, 11, 8, 4, 8, 4, "AfterReadCcr")]
    public void StepBetweenReads(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, shape switch
        {
            "AfterReadByte" => "43E80001",
            "AfterReadWord" or "AfterReadMixed" => "43E80002",
            "AfterReadBack" => "43E8FFFC",
            "AfterReadBackMixed" => "43E8FFFE",
            "AfterReadQuick" => "22485889",
            "AfterReadQuickWord" => "43D05849",
            "AfterReadSub" => "22485989",
            "AfterReadOffset" => "43E80008",
            _ => "43E80004"
        });
        if (shape == "AfterReadEntry") a.Mark("public:use");
        if (shape == "AfterReadOverride")
            a.SetInstructionEffects(a.Offset, new(0, 4, 1, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "AfterReadByte" => "1410",
            "AfterReadWord" => "3410",
            "AfterReadMixed" => "D450",
            "AfterReadStore" => "2082",
            "AfterReadAlu" => "D490",
            "AfterReadFlag" => "B490",
            _ => "2410"
        });
        if (shape == "AfterReadSecond") a.Mark("public:next");
        EmitSequence(a, shape switch
        {
            "AfterReadByte" or "AfterReadMixed" => "1011",
            "AfterReadBackMixed" or "AfterReadWord" => "3011",
            "AfterReadAlu" => "9091",
            "AfterReadCcr" => "B091",
            "AfterReadOther" => "2010",
            _ => "2011"
        });
        if (shape != "AfterReadBaseLive") a.EmitWord(0x2044);
        bool keep = shape is "AfterReadBaseLive" or "AfterReadTempLive" or "AfterReadEntry" or
            "AfterReadSecond" or "AfterReadOffset" or "AfterReadOverride" or "AfterReadStore";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, deadBase: shape != "AfterReadTempLive", keepLiteral: keep);
        if (shape == "AfterReadOther") Assert.Equal("2410201020444E75", Convert.ToHexString(code));
        if (shape == "AfterRead") Assert.Equal("2418201020444E75", Convert.ToHexString(code));
        if (shape == "AfterReadBack") Assert.Equal("2410202020444E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, "MaskedField")]
    [CpuBudget(16, 64, 16, 15, 16, 6, 16, 6, "MaskedFieldShare")]
    [CpuBudget(16, 64, 16, 15, 16, 6, 16, 6, "MaskedFieldDisp")]
    [CpuBudget(20, 76, 20, 17, 20, 8, 20, 8, "MaskedFieldNeg")]
    [CpuBudget(18, 68, 18, 15, 18, 6, 18, 6, "MaskedFieldMixed")]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, "MaskedFieldLong")]
    [CpuBudget(16, 56, 16, 13, 16, 5, 16, 5, "MaskedFieldHigh")]
    [CpuBudget(14, 46, 14, 12, 14, 5, 14, 5, "MaskedFieldWord")]
    [CpuBudget(14, 46, 14, 12, 14, 5, 14, 5, "MaskedFieldByte")]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, "MaskedFieldOther")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldWrap")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldEntry")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldMaskEntry")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldIndex")]
    [CpuBudget(18, 62, 18, 14, 18, 7, 18, 7, "MaskedFieldEffect")]
    [CpuBudget(18, 56, 18, 14, 18, 7, 18, 7, "MaskedFieldFlags")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "MaskedFieldAlias")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldLive")]
    [CpuBudget(14, 50, 14, 12, 14, 5, 14, 5, "MaskedFieldSource")]
    [CpuBudget(18, 62, 18, 14, 18, 7, 18, 7, "MaskedFieldBase")]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, "MaskedFieldNarrow")]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, "MaskedFieldLiteral")]
    [CpuBudget(18, 58, 18, 14, 18, 7, 18, 7, "MaskedFieldSigned")]
    [CpuBudget(18, 62, 18, 14, 18, 7, 18, 7, "MaskedFieldRegAdd")]
    [CpuBudget(20, 82, 20, 19, 20, 8, 20, 8, "MaskedFieldLater")]
    [CpuBudget(22, 88, 22, 20, 22, 8, 22, 8, "MaskedFieldLaterPlus")]
    [CpuBudget(18, 72, 18, 16, 18, 7, 18, 7, "MaskedFieldLaterStep")]
    [CpuBudget(20, 76, 20, 17, 20, 7, 20, 7, "MaskedFieldLaterHigh")]
    [CpuBudget(24, 94, 24, 21, 24, 9, 24, 9, "MaskedFieldLaterMinus")]
    [CpuBudget(20, 84, 20, 19, 20, 8, 20, 8, "MaskedFieldLaterOther")]
    [CpuBudget(20, 82, 20, 19, 20, 8, 20, 8, "MaskedFieldLaterCopy")]
    public void MaskedFieldAddresses(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool narrow = shape is "MaskedFieldDisp" or "MaskedFieldNeg" or "MaskedFieldNarrow" or
            "MaskedFieldLater" or "MaskedFieldLaterPlus" or "MaskedFieldLaterMinus";
        bool shared = shape is "MaskedFieldShare" or "MaskedFieldDisp" or "MaskedFieldNeg" or "MaskedFieldMixed";
        bool later = shape.StartsWith("MaskedFieldLater", StringComparison.Ordinal);
        if (shared || later && shape is not ("MaskedFieldLaterStep" or "MaskedFieldLaterHigh"))
            EmitSequence(a, "20383040");
        if (narrow) EmitSequence(a, "363C3040");
        else
        {
            a.EmitWord(0x263C);
            a.EmitLong(shape switch
            {
                "MaskedFieldHigh" or "MaskedFieldLaterHigh" => 0x00033040u,
                "MaskedFieldWrap" => 0x0003FFFEu,
                "MaskedFieldMixed" => 0x00003060u,
                _ => 0x00003040u
            });
        }
        if (shape == "MaskedFieldMaskEntry") a.Mark("public:mask");
        a.EmitWord(shape switch
        {
            "MaskedFieldLiteral" => (ushort)0x747C,
            "MaskedFieldSigned" => (ushort)0x74FC,
            _ => (ushort)0x7404
        });
        if (shape == "MaskedFieldEffect")
            a.SetInstructionEffects(a.Offset, new(5, 4, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "MaskedFieldAlias" => "C483",
            "MaskedFieldFlags" or "MaskedFieldEntry" or "MaskedFieldMaskEntry" or "MaskedFieldIndex" or
                "MaskedFieldLive" or "MaskedFieldSigned" or "MaskedFieldWrap" or "MaskedFieldWord" => "C440",
            "MaskedFieldOther" => "C441",
            _ => "C480"
        });
        if (shape == "MaskedFieldIndex") a.Mark("public:sum");
        EmitSequence(a, narrow ? "D4432242" : shape == "MaskedFieldLong" ? "D6822243" : "D6422243");
        if (shape is "MaskedFieldDisp" or "MaskedFieldLaterPlus" or "MaskedFieldLaterHigh" or "MaskedFieldLaterStep") a.EmitWord(0x5089);
        if (shape is "MaskedFieldNeg" or "MaskedFieldLaterMinus") a.EmitWord(0x5989);
        if (shape == "MaskedFieldEntry") a.Mark("public:use");
        EmitSequence(a, shape switch
        {
            "MaskedFieldLater" or "MaskedFieldLaterCopy" => "2611",
            "MaskedFieldByte" => "D011",
            "MaskedFieldWord" => "D051",
            "MaskedFieldFlags" or "MaskedFieldSource" => "2011",
            "MaskedFieldRegAdd" => "D491",
            _ => "D091"
        });
        if (later) EmitSequence(a, "D0A90008");
        var flags = shape == "MaskedFieldSource" ? M68kConditionCodeSet.None : M68kConditionCodeSet.All;
        int dead = shape switch { "MaskedFieldLive" => 4, "MaskedFieldBase" => 8, _ => 12 };
        bool keep = shape is "MaskedFieldWrap" or "MaskedFieldEntry" or "MaskedFieldMaskEntry" or "MaskedFieldIndex"
            or "MaskedFieldEffect" or "MaskedFieldFlags" or "MaskedFieldLive" or
            "MaskedFieldBase" or "MaskedFieldSigned" or "MaskedFieldRegAdd";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            deadBase: !later, keepLiteral: keep, deadData: dead);
        if (shape == "MaskedFieldAlias") Assert.Equal("D0B830404E75", Convert.ToHexString(code));
        if (shape == "MaskedFieldDisp") Assert.Contains("D0B12008", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(24, 74, 24, 16, 24, 5, 24, 5, "ReadArm")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmNe")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmMinus")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmPlus")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmCarry")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmAll")]
    [CpuBudget(24, 76, 24, 17, 24, 5, 24, 5, "ReadArmAnd")]
    [CpuBudget(24, 74, 24, 16, 24, 5, 24, 5, "ReadArmOr")]
    [CpuBudget(22, 76, 22, 17, 22, 5, 22, 5, "ReadArmTest")]
    [CpuBudget(26, 78, 26, 17, 26, 5, 26, 5, "ReadArmLong")]
    [CpuBudget(20, 72, 20, 16, 20, 5, 20, 5, "ReadArmPost")]
    [CpuBudget(20, 74, 20, 17, 20, 5, 20, 5, "ReadArmPre")]
    [CpuBudget(26, 80, 26, 18, 26, 6, 26, 6, "ReadArmIndex")]
    [CpuBudget(28, 96, 28, 21, 28, 8, 28, 8, "ReadArmIndexLive")]
    [CpuBudget(24, 74, 24, 16, 24, 5, 24, 5, "ReadArmAlt")]
    [CpuBudget(24, 92, 24, 20, 24, 7, 24, 7, "ReadArmSource")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmDest")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmGuard")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmLeft")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmReturn")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmEntry")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmJump")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmJoin")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmRetKeep")]
    [CpuBudget(26, 88, 26, 20, 26, 7, 26, 7, "ReadArmWidth")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmDifferent")]
    [CpuBudget(26, 88, 26, 20, 26, 7, 26, 7, "ReadArmFlags")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmEffect")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmSubtract")]
    [CpuBudget(26, 92, 26, 20, 26, 7, 26, 7, "ReadArmSign")]
    public void ConditionalReadOperand(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string alt = "method:choice:BB2", join = "method:choice:BB3";
        bool live = shape == "ReadArmRetKeep";
        var flags = shape is "ReadArm" or "ReadArmNe" or "ReadArmAlt" ? M68kConditionCodeSet.None :
            shape == "ReadArmCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.All;
        var a = new M68kAssembler();
        int dest = shape == "ReadArmAlt" ? 4 : shape == "ReadArmIndexLive" ? 2 : 0;
        int data = shape == "ReadArmAlt" ? 5 : 1;
        EmitSequence(a, "21C03044");
        if (shape is "ReadArmIndex" or "ReadArmIndexLive") a.EmitWord(0x7404);
        a.EmitWord((ushort)(0x2038 | data << 9));
        a.EmitWord(0x3044);
        if (shape == "ReadArmGuard") a.Mark("public:test");
        int cc = shape switch
        {
            "ReadArmNe" or "ReadArmAnd" => 6,
            "ReadArmMinus" => 11,
            "ReadArmPlus" => 10,
            "ReadArmSign" => 14,
            _ => 7
        };
        a.EmitBranch((M68kCondition)cc, alt);
        if (shape == "ReadArmLeft") a.Mark("public:first");
        if (shape == "ReadArmEffect")
            a.SetInstructionEffects(a.Offset, new(0, 1, 1, 0, M68kConditionCodeSet.None, flags,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)((shape switch
        {
            "ReadArmPost" => 0x2018,
            "ReadArmPre" => 0x2020,
            "ReadArmIndex" or "ReadArmIndexLive" => 0x2030,
            "ReadArmLong" => 0x2039,
            "ReadArmTest" => 0x2010,
            "ReadArmSource" => 0x2001,
            _ => 0x2028
        }) | dest << 9));
        if (shape is "ReadArmIndex" or "ReadArmIndexLive") a.EmitWord(0x2000);
        else if (shape == "ReadArmLong") a.EmitLong(0x33000);
        else if (shape is not ("ReadArmPost" or "ReadArmPre" or "ReadArmTest" or "ReadArmSource"))
            a.EmitWord(12);
        a.Mark(join);
        if (shape == "ReadArmJoin") a.Mark("public:join");
        int combine = shape switch
        {
            "ReadArmAnd" => 0xC080,
            "ReadArmOr" => 0x8080,
            "ReadArmSubtract" => 0x9080,
            "ReadArmFlags" => 0xD040,
            _ => 0xD080
        };
        a.EmitWord((ushort)(combine | dest << 9 | (shape == "ReadArmDifferent" ? 3 : data)));
        if (shape == "ReadArmReturn") a.Mark("public:return");
        a.SetInstructionEffects(a.Offset, new((ushort)(live ? 255 : 255 & ~(1 << data)), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alt);
        if (shape == "ReadArmEntry") a.Mark("public:next");
        if (shape == "ReadArmPost") a.EmitWord(0x2019);
        else if (shape == "ReadArmPre") a.EmitWord(0x2021);
        else
        {
            a.EmitWord((ushort)((shape == "ReadArmWidth" ? 0x3028 : 0x2028) |
                (shape == "ReadArmDest" ? 2 : dest) << 9));
            a.EmitWord(8);
        }
        if (shape == "ReadArmJump") a.Mark("public:back");
        a.EmitBranch(M68kCondition.True, join);
        bool keep = shape is "ReadArmIndexLive" or "ReadArmSource" or "ReadArmDest" or "ReadArmGuard"
            or "ReadArmLeft" or "ReadArmReturn" or "ReadArmEntry" or "ReadArmJump" or "ReadArmJoin"
            or "ReadArmRetKeep" or "ReadArmWidth" or "ReadArmDifferent" or "ReadArmFlags" or "ReadArmEffect"
            or "ReadArmSubtract" or "ReadArmSign";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            CcrMask(flags), keepLiteral: keep, deadData: live ? 0 : 1 << data);
        if (shape == "ReadArm") Assert.Contains("D0A8000C4E75202800084E75", Convert.ToHexString(code));
        if (shape == "ReadArmCarry") Assert.Contains("D0A8000C4E75D0A800084E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(14, 172, 14, 31, 14, 6, 14, 6, "WordQuotient")]
    [CpuBudget(14, 172, 14, 31, 14, 6, 14, 6, "WordQuotientByte")]
    [CpuBudget(14, 172, 14, 31, 14, 6, 14, 6, "WordQuotientLow")]
    [CpuBudget(14, 172, 14, 31, 14, 6, 14, 6, "WordQuotientEdge")]
    [CpuBudget(14, 172, 14, 31, 14, 6, 14, 6, "WordQuotientCarry")]
    [CpuBudget(14, 176, 14, 31, 14, 4, 14, 4, "WordQuotientSeparate")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientUnit")]
    [CpuBudget(14, 176, 14, 31, 14, 4, 14, 4, "WordQuotientWide")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientSmall")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientOther")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientKeep")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientFlags")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientEffects")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientDiv")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientCopy")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientInput")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientPublic")]
    [CpuBudget(20, 202, 20, 40, 20, 7, 20, 7, "WordQuotientSigned")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientSource")]
    [CpuBudget(20, 188, 20, 34, 20, 7, 20, 7, "WordQuotientMask")]
    public void TransferBoundedQuotient(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool copy = shape != "WordQuotientSeparate";
        if (shape != "WordQuotientWide")
        {
            if (copy)
            {
                a.EmitWord(0x7600);
                if (shape == "WordQuotientPublic") a.Mark("public:narrow");
                a.EmitWord(shape == "WordQuotientLow" ? (ushort)0x1600 : (ushort)0x3600);
                if (shape == "WordQuotientInput") a.Mark("public:input");
                a.EmitWord(0x2003);
            }
            else EmitSequence(a, "02800000FFFF");
        }
        if (shape == "WordQuotientDiv") a.Mark("public:divide");
        a.EmitWord(shape == "WordQuotientSigned" ? (ushort)0x81FC : (ushort)0x80FC);
        a.EmitWord(shape switch
        {
            "WordQuotientUnit" => (ushort)1,
            "WordQuotientByte" => (ushort)256,
            "WordQuotientSmall" => (ushort)255,
            "WordQuotientEdge" => (ushort)2,
            _ => (ushort)13
        });
        if (shape == "WordQuotientMask") a.Mark("public:mask");
        if (shape == "WordQuotientEffects")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(0x0280);
        a.EmitLong(shape is "WordQuotientByte" or "WordQuotientSmall" ? 255u :
            shape == "WordQuotientOther" ? 511u : 65535u);
        if (shape == "WordQuotientCopy") a.Mark("public:copy");
        a.EmitWord(shape == "WordQuotientSource" ? (ushort)0x2244 : (ushort)0x2240);
        var flags = shape == "WordQuotientFlags" ? M68kConditionCodeSet.All :
            shape == "WordQuotientCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        bool fold = shape is "WordQuotient" or "WordQuotientByte" or "WordQuotientLow" or
            "WordQuotientEdge" or "WordQuotientCarry" or "WordQuotientSeparate";
        int dead = shape is "WordQuotientKeep" or "WordQuotientSource" ? 0 : 1;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags,
            CcrMask(flags), keepLiteral: !fold, deadData: dead);
        if (fold) Assert.EndsWith("32404E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitAdd")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitOr")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitXor")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitAnd")]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "SplitBare")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitRev")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitRevXor")]
    [CpuBudget(12, 40, 12, 10, 12, 6, 12, 6, "SplitRevAnd")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitLive")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitReg")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitOther")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitCarry")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitJump")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitClear")]
    [CpuBudget(10, 32, 10, 9, 10, 5, 10, 5, "SplitSmall")]
    [CpuBudget(10, 32, 10, 9, 10, 5, 10, 5, "SplitWordOr")]
    [CpuBudget(10, 32, 10, 9, 10, 5, 10, 5, "SplitWordRev")]
    [CpuBudget(10, 32, 10, 9, 10, 5, 10, 5, "SplitWordAnd")]
    [CpuBudget(10, 32, 10, 9, 10, 5, 10, 5, "SplitWordXor")]
    [CpuBudget(12, 36, 12, 11, 12, 6, 12, 6, "SplitByte")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitSub")]
    [CpuBudget(16, 50, 16, 14, 16, 8, 16, 8, "SplitFlags")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitBegin")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitMiddle")]
    [CpuBudget(14, 44, 14, 12, 14, 7, 14, 7, "SplitLast")]
    public void CombineUnorderedHalves(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        if (shape == "SplitBegin")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(0x4840);
        if (shape == "SplitJump") a.Mark("public:clear");
        if (shape is not ("SplitBare" or "SplitByte")) a.EmitWord(shape == "SplitOther" ? (ushort)0x7800 : (ushort)0x7600);
        a.EmitWord(shape == "SplitReg" ? (ushort)0x3601 : (ushort)0x3600);
        if (shape == "SplitMiddle") a.Mark("public:half");
        a.EmitWord(shape == "SplitClear" ? (ushort)0x4200 : (ushort)0x4240);
        if (shape == "SplitFlags") a.EmitWord(0x57C4);
        a.EmitWord(0x4840);
        if (shape == "SplitLast") a.Mark("public:combine");
        a.EmitWord(shape switch
        {
            "SplitOr" => (ushort)0x8083,
            "SplitXor" => (ushort)0xB780,
            "SplitAnd" => (ushort)0xC083,
            "SplitRev" => (ushort)0xD680,
            "SplitRevXor" => (ushort)0xB183,
            "SplitRevAnd" => (ushort)0xC680,
            "SplitCarry" => (ushort)0xD183,
            "SplitSmall" => (ushort)0xD043,
            "SplitWordOr" => (ushort)0x8043,
            "SplitWordRev" => (ushort)0xD640,
            "SplitWordAnd" => (ushort)0xC043,
            "SplitWordXor" => (ushort)0xB740,
            "SplitByte" => (ushort)0xD003,
            "SplitSub" => (ushort)0x9083,
            _ => (ushort)0xD083
        });
        int dead = shape == "SplitLive" ? 0 : shape == "SplitWordRev" || shape.StartsWith("SplitRev", StringComparison.Ordinal) ? 1 : 8;
        bool fold = shape is "SplitAdd" or "SplitOr" or "SplitXor" or "SplitAnd" or "SplitBare" or
            "SplitRev" or "SplitRevXor" or "SplitRevAnd" or "SplitSmall" or "SplitWordOr" or
            "SplitWordRev" or "SplitWordAnd" or "SplitWordXor";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold, deadData: dead);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroSkipAdd")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroSkipOr")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroSkipXor")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroSkipSub")]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, "ZeroSkipRead")]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "ZeroSkipExtra")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipOther")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipDest")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipWidth")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "ZeroSkipWrong")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipWrongX")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipSign")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipFlags")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipX")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroSkipOrX")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipJump")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipEdge")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "ZeroSkipEffect")]
    [CpuBudget(10, 40, 10, 10, 10, 5, 10, 5, "ZeroSkipTest")]
    [CpuBudget(12, 46, 12, 10, 12, 4, 12, 4, "ZeroSkipCompare")]
    [CpuBudget(8, 40, 8, 8, 8, 4, 8, 4, "ZeroSkipCarry")]
    public void SkipAnIdentityOperation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string skip = "method:identity:BB1";
        var a = new M68kAssembler();
        EmitSequence(a, shape switch
        {
            "ZeroSkipRead" => "21C0304420383044",
            "ZeroSkipWidth" => "4A40",
            "ZeroSkipCompare" => "0C8000010000",
            "ZeroSkipCarry" => "D082",
            _ => "4A80"
        });
        if (shape == "ZeroSkipJump") a.Mark("public:guard");
        int cc = shape switch { "ZeroSkipWrong" or "ZeroSkipWrongX" => 6, "ZeroSkipSign" => 11, _ => 7 };
        a.EmitBranch((M68kCondition)cc, skip);
        if (shape == "ZeroSkipEdge") a.Mark("public:step");
        if (shape == "ZeroSkipEffect")
            a.SetInstructionEffects(a.Offset, new(3, 2, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "ZeroSkipOr" or "ZeroSkipOrX" => (ushort)0x8280,
            "ZeroSkipXor" => (ushort)0xB181,
            "ZeroSkipSub" => (ushort)0x9280,
            "ZeroSkipOther" => (ushort)0xD282,
            "ZeroSkipDest" => (ushort)0xB380,
            _ => (ushort)0xD280
        });
        if (shape == "ZeroSkipExtra") a.EmitWord(0x5282);
        a.Mark(skip);
        if (shape == "ZeroSkipTest") a.EmitWord(0x57C4);
        var flags = shape == "ZeroSkipFlags" ? M68kConditionCodeSet.All :
            shape is "ZeroSkipX" or "ZeroSkipOrX" or "ZeroSkipWrongX" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        bool fold = shape is "ZeroSkipAdd" or "ZeroSkipOr" or "ZeroSkipXor" or "ZeroSkipSub" or
            "ZeroSkipRead" or "ZeroSkipOrX" or "ZeroSkipWrong";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold);
        // BNE skips every nonzero add. With dead X the entire sequence disappears.
        if (shape == "ZeroSkipWrong") Assert.Equal("4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroExitAdd")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroExitReverse")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroExitOr")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroExitXor")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ZeroExitFlags")]
    [CpuBudget(18, 84, 18, 15, 18, 7, 18, 7, "ZeroExitFrame")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitJump")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitLive")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitCopy")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitSubtract")]
    [CpuBudget(18, 84, 18, 15, 18, 7, 18, 7, "ZeroExitFrameDiff")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitMask")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitWidth")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitEffect")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitEntry")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitReturn")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitOther")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitCcr")]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "ZeroExitStore")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "ZeroExitDisp")]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "ZeroExitAbs")]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "ZeroExitPost")]
    [CpuBudget(6, 36, 6, 7, 6, 3, 6, 3, "ZeroExitPre")]
    [CpuBudget(12, 46, 12, 10, 12, 4, 12, 4, "ZeroExitBadStore")]
    [CpuBudget(12, 42, 12, 10, 12, 4, 12, 4, "ZeroExitByteStore")]
    [CpuBudget(12, 38, 12, 9, 12, 4, 12, 4, "ZeroExitMovea")]
    [CpuBudget(12, 46, 12, 10, 12, 4, 12, 4, "ZeroExitStoreEffect")]
    public void MergeIdentityReturns(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string next = "method:identity:BB2";
        var a = new M68kAssembler();
        bool reverse = shape == "ZeroExitReverse";
        bool stack = shape is "ZeroExitFrame" or "ZeroExitFrameDiff";
        var flags = shape switch
        {
            "ZeroExitOr" or "ZeroExitXor" or "ZeroExitLive" => M68kConditionCodeSet.All,
            "ZeroExitFlags" => M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend,
            _ => M68kConditionCodeSet.None
        };
        if (stack) EmitSequence(a, "518F2F4000042E87202F0004");
        else
        {
            if (shape == "ZeroExitStoreEffect")
                a.SetInstructionEffects(a.Offset, new(1, 0, 1, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.None, M68kMemorySet.Indirect, 0, false, false));
            EmitSequence(a, shape switch
            {
                "ZeroExitStore" or "ZeroExitStoreEffect" => "2080",
                "ZeroExitDisp" => "21400004",
                "ZeroExitAbs" => "21C03044",
                "ZeroExitPost" => "20C0",
                "ZeroExitPre" => "2300",
                "ZeroExitBadStore" => "2081",
                "ZeroExitByteStore" => "1080",
                "ZeroExitMovea" => "2240",
                "ZeroExitWidth" => "4A40",
                _ => "4A80"
            });
        }
        if (shape == "ZeroExitJump") a.Mark("public:condition");
        a.EmitBranch((M68kCondition)(reverse ? 7 : shape == "ZeroExitMask" ? 11 : 6), next);
        void Arm(bool copy)
        {
            if (shape == "ZeroExitEffect" && copy)
                a.SetInstructionEffects(a.Offset, new(2, 1, 0, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            if (copy) a.EmitWord(shape == "ZeroExitCopy" ? (ushort)0x2003 : (ushort)0x2001);
            else a.EmitWord(shape switch
            {
                "ZeroExitOr" => (ushort)0x8081,
                "ZeroExitXor" => (ushort)0xB380,
                "ZeroExitSubtract" => (ushort)0x9081,
                "ZeroExitOther" => (ushort)0xD480,
                _ => (ushort)0xD081
            });
            if (stack)
            {
                if (shape == "ZeroExitFrameDiff" && copy) EmitSequence(a, "4FEF0008");
                else a.EmitWord(0x508F);
            }
        }
        Arm(!reverse);
        if (shape == "ZeroExitReturn") a.Mark("public:early");
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128,
            shape == "ZeroExitCcr" ? M68kConditionCodeSet.Extend : flags, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(next);
        if (shape == "ZeroExitEntry") a.Mark("public:alt");
        Arm(reverse);
        bool fold = shape is "ZeroExitAdd" or "ZeroExitReverse" or "ZeroExitOr" or "ZeroExitXor" or
            "ZeroExitFlags" or "ZeroExitFrame" or "ZeroExitFrameDiff" or "ZeroExitStore" or "ZeroExitDisp" or
            "ZeroExitAbs" or "ZeroExitPost" or "ZeroExitPre";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold);
    }

    [Theory]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "LitReadLong")]
    [CpuBudget(10, 36, 10, 10, 10, 3, 10, 3, "LitReadByte")]
    [CpuBudget(10, 36, 10, 10, 10, 3, 10, 3, "LitReadWord")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "LitReadSmall")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "LitReadNegative")]
    [CpuBudget(8, 32, 8, 9, 8, 3, 8, 3, "LitReadWordImm")]
    [CpuBudget(8, 32, 8, 9, 8, 3, 8, 3, "LitReadByteImm")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "LitReadMask")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "LitReadMinus")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "LitReadCmp")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "LitReadAnd")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "LitReadOr")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "LitReadPost")]
    [CpuBudget(10, 44, 10, 11, 10, 3, 10, 3, "LitReadPre")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "LitReadAbs")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "LitReadWide")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "LitReadDisp")]
    [CpuBudget(8, 40, 8, 9, 8, 3, 8, 3, "LitReadIndex")]
    [CpuBudget(12, 48, 12, 11, 12, 3, 12, 3, "LitReadIndexSub")]
    [CpuBudget(8, 40, 8, 9, 8, 4, 8, 4, "LitReadVar")]
    [CpuBudget(18, 62, 18, 14, 18, 5, 18, 5, "LitReadConflict")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadLabel")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadUse")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadEffect")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadLoad")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadFixed")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadLive")]
    [CpuBudget(12, 44, 12, 11, 12, 4, 12, 4, "LitReadWidth")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadXor")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadOther")]
    [CpuBudget(14, 52, 14, 13, 14, 5, 14, 5, "LitReadStep")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadReverse")]
    [CpuBudget(12, 40, 12, 9, 12, 4, 12, 4, "LitReadAn")]
    [CpuBudget(12, 48, 12, 11, 12, 4, 12, 4, "LitReadStack")]
    public void ReadAfterLeftLiteral(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int width = shape switch
        {
            "LitReadByte" or "LitReadByteImm" => 1,
            "LitReadWord" or "LitReadWordImm" => 2,
            _ => 4
        };
        if (shape == "LitReadConflict") EmitSequence(a, "028000000004");
        if (shape == "LitReadLoad")
            a.SetInstructionEffects(a.Offset, new(0, 4, 1, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "LitReadAbs" or "LitReadMask" => "24383040",
            "LitReadWide" => "243900003040",
            "LitReadPost" => "2418",
            "LitReadPre" => "2421",
            "LitReadDisp" => "2428FFF0",
            "LitReadIndex" or "LitReadIndexSub" => "24304008",
            "LitReadConflict" => "24300008",
            "LitReadAn" => "2408",
            "LitReadStack" => "2417",
            _ => width == 1 ? "1410" : width == 2 ? "3410" : "2410"
        });
        if (shape == "LitReadStep")
        {
            a.Mark("method:literal:BB1");
            a.RequestLongAlignment("method:literal:BB1");
        }
        if (shape == "LitReadLabel") a.Mark("public:literal");
        if (shape == "LitReadFixed")
            a.SetInstructionEffects(a.Offset, new(0, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "LitReadSmall" or "LitReadIndex" or "LitReadCmp" => "7003",
            "LitReadNegative" or "LitReadPost" => "70F3",
            "LitReadWordImm" => "303C3F21",
            "LitReadByteImm" => "103C00C1",
            "LitReadMask" => "203C00FF00FF",
            "LitReadVar" => "2005",
            _ => "203C43215678"
        });
        if (shape == "LitReadUse") a.Mark("public:combine");
        if (shape == "LitReadEffect")
            a.SetInstructionEffects(a.Offset, new(5, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "LitReadMask" or "LitReadAnd" => (ushort)0xC082,
            "LitReadMinus" or "LitReadIndexSub" => (ushort)0x9082,
            "LitReadOr" => (ushort)0x8082,
            "LitReadCmp" => (ushort)0xB082,
            "LitReadXor" => (ushort)0xB580,
            "LitReadWidth" => (ushort)0xD042,
            "LitReadOther" => (ushort)0xD682,
            "LitReadReverse" => (ushort)0x9480,
            _ => (ushort)(width == 1 ? 0xD002 : width == 2 ? 0xD042 : 0xD082)
        });
        bool keep = shape is "LitReadStep" or "LitReadLabel" or "LitReadUse" or "LitReadEffect" or
            "LitReadLoad" or "LitReadFixed" or "LitReadLive" or "LitReadWidth" or "LitReadXor" or "LitReadOther" or
            "LitReadReverse" or "LitReadAn" or "LitReadStack" or "LitReadVar";
        int dead = shape is "LitReadLive" or "LitReadReverse" ? 0 : 4;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: keep, deadData: dead);
        if (shape == "LitReadConflict") Assert.EndsWith("24300008203C43215678D0824E75", Convert.ToHexString(code));
        if (shape == "LitReadMask") Assert.Equal("203C00FF00FFC0B830404E75", Convert.ToHexString(code));
        if (shape == "LitReadPre") Assert.Equal("203C43215678D0A14E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 48, 12, 12, 12, 5, 12, 5, "SelfMaskByte")]
    [CpuBudget(12, 48, 12, 12, 12, 5, 12, 5, "SelfMaskWord")]
    [CpuBudget(10, 48, 10, 11, 10, 4, 10, 4, "SelfMaskLong")]
    [CpuBudget(10, 48, 10, 11, 10, 4, 10, 4, "SelfMaskSubtract")]
    [CpuBudget(10, 46, 10, 11, 10, 4, 10, 4, "SelfMaskCompare")]
    [CpuBudget(12, 48, 12, 12, 12, 5, 12, 5, "SelfMaskXor")]
    [CpuBudget(10, 48, 10, 11, 10, 4, 10, 4, "SelfMaskXorLong")]
    [CpuBudget(14, 48, 14, 12, 14, 6, 14, 6, "SelfMaskFlag")]
    [CpuBudget(10, 44, 10, 9, 10, 4, 10, 4, "SelfMaskCarry")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskUpper")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskHalf")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskOther")]
    [CpuBudget(16, 56, 16, 14, 16, 7, 16, 7, "SelfMaskBefore")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskSum")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskAddX")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskXorOther")]
    [CpuBudget(12, 50, 12, 12, 12, 5, 12, 5, "SelfMaskCmpOther")]
    [CpuBudget(12, 52, 12, 12, 12, 5, 12, 5, "SelfMaskAddress")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskLive")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskEffect")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskEntry")]
    [CpuBudget(10, 44, 10, 12, 10, 5, 10, 5, "SelfMaskStep")]
    [CpuBudget(14, 126, 14, 15, 14, 6, 14, 6, "SelfMaskShift")]
    [CpuBudget(10, 46, 10, 13, 10, 5, 10, 5, "SelfMaskPre")]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "SelfMaskInto")]
    public void PointerTemporaryFeedsSelfOperation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        EmitSequence(a, shape == "SelfMaskPre" ? "2420" : shape == "SelfMaskStep" ? "2418" : "24383040");
        if (shape == "SelfMaskEntry") a.Mark("public:copy");
        a.EmitWord(0x2242);
        // Set X and Z independently of the pointer, except in the two
        // cases that explicitly observe the flags left by MOVE.L.
        if (shape is not ("SelfMaskFlag" or "SelfMaskCarry")) a.EmitWord(0xE208);
        if (shape == "SelfMaskBefore") a.EmitWord(0x1802);
        if (shape == "SelfMaskEffect")
            a.SetInstructionEffects(a.Offset, new(4, 4, 0, 0, M68kConditionCodeSet.All,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "SelfMaskWord" or "SelfMaskUpper" => (ushort)0x9542,
            "SelfMaskLong" or "SelfMaskCarry" => (ushort)0x9582,
            "SelfMaskSubtract" => (ushort)0x9482,
            "SelfMaskCompare" => (ushort)0xB482,
            "SelfMaskXor" => (ushort)0xB502,
            "SelfMaskXorLong" => (ushort)0xB582,
            "SelfMaskOther" => (ushort)0x9501,
            "SelfMaskInto" => (ushort)0x9302,
            "SelfMaskSum" => (ushort)0xD402,
            "SelfMaskAddX" => (ushort)0xD502,
            "SelfMaskXorOther" => (ushort)0xB302,
            "SelfMaskCmpOther" => (ushort)0xB481,
            "SelfMaskAddress" => (ushort)0x94C2,
            "SelfMaskShift" => (ushort)0xE42A,
            _ => (ushort)0x9502
        });
        if (shape == "SelfMaskFlag") a.EmitWord(0x57C3);
        if (shape is "SelfMaskHalf" or "SelfMaskWord") a.EmitWord(0x3002);
        else if (shape is not ("SelfMaskLong" or "SelfMaskXorLong" or "SelfMaskSubtract" or
            "SelfMaskCompare" or "SelfMaskCarry" or "SelfMaskCmpOther" or "SelfMaskAddress")) a.EmitWord(0x1002);
        bool fold = shape is "SelfMaskByte" or "SelfMaskWord" or "SelfMaskLong" or "SelfMaskSubtract" or
            "SelfMaskCompare" or "SelfMaskXor" or "SelfMaskXorLong" or "SelfMaskStep" or "SelfMaskPre";
        int dead = shape is "SelfMaskLive" or "SelfMaskUpper" or "SelfMaskLong" or "SelfMaskCarry" or
            "SelfMaskSubtract" or "SelfMaskXorLong" ? 0 : 4;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold, deadData: dead);
        if (shape == "SelfMaskByte") Assert.Equal("22783040E208950210024E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "DirectLitLong")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitWord")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitByte")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitShortWord")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitShortByte")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitNarrow")]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "DirectLitHigh")]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "DirectLitAfter")]
    [CpuBudget(8, 36, 8, 8, 8, 2, 8, 2, "DirectLitBefore")]
    [CpuBudget(10, 40, 10, 9, 10, 2, 10, 2, "DirectLitDisp")]
    [CpuBudget(10, 42, 10, 6, 10, 2, 10, 2, "DirectLitIndexed")]
    [CpuBudget(14, 50, 14, 8, 14, 3, 14, 3, "DirectLitAddressIndex")]
    [CpuBudget(10, 40, 10, 9, 10, 2, 10, 2, "DirectLitAbsolute")]
    [CpuBudget(12, 44, 12, 9, 12, 2, 12, 2, "DirectLitFull")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitFast")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "DirectLitFastWord")]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "DirectLitFastLong")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitUse")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitLoad")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitEffect")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitLabel")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitLocal")]
    [CpuBudget(12, 44, 12, 11, 12, 4, 12, 4, "DirectLitAlignment")]
    [CpuBudget(12, 46, 12, 11, 12, 3, 12, 3, "DirectLitIndexAlias")]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "DirectLitWidth")]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, "DirectLitTop")]
    [CpuBudget(10, 40, 10, 9, 10, 3, 10, 3, "DirectLitWrong")]
    [CpuBudget(10, 48, 10, 11, 10, 3, 10, 3, "DirectLitIndirect")]
    public void LiteralMemoryStore(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        if (shape == "DirectLitAddressIndex") EmitSequence(a, "347C0004");
        if (shape == "DirectLitLoad")
            a.SetInstructionEffects(a.Offset, new(0, 4, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "DirectLitShortWord" or "DirectLitNarrow" or "DirectLitWidth" => "343C83D1",
            "DirectLitShortByte" or "DirectLitTop" => "143C00EC",
            "DirectLitFast" or "DirectLitFastLong" or "DirectLitFastWord" => "74EF",
            "DirectLitIndexAlias" => "243C34560008",
            "DirectLitHigh" => "243CFEDD8765",
            _ => "243C12345678"
        });
        if (shape == "DirectLitEffect")
            a.SetInstructionEffects(a.Offset, new(4, 0, 1, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.Indirect, 0, false, false));
        if (shape == "DirectLitLabel") a.Mark("public:write");
        if (shape == "DirectLitLocal") a.Mark("method:literal:BB1");
        if (shape == "DirectLitAlignment")
        {
            a.Mark("method:literal:IL_1");
            a.RequestLongAlignment("method:literal:IL_1");
        }
        EmitSequence(a, shape switch
        {
            "DirectLitWord" or "DirectLitShortWord" or "DirectLitFastWord" or "DirectLitTop" => "3082",
            "DirectLitByte" or "DirectLitShortByte" or "DirectLitFast" or "DirectLitNarrow" => "1082",
            "DirectLitAfter" => "22C2",
            "DirectLitBefore" => "2102",
            "DirectLitDisp" => "2142FFFC",
            "DirectLitIndexed" => "21824008",
            "DirectLitAddressIndex" => "2182A000",
            "DirectLitIndexAlias" => "21822004",
            "DirectLitAbsolute" => "21C23042",
            "DirectLitFull" => "23C200003044",
            "DirectLitWrong" => "2081",
            "DirectLitIndirect" => "2091",
            _ => "2082"
        });
        bool quick = shape is "DirectLitFast" or "DirectLitFastWord";
        bool same = quick && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
        bool keep = quick && !same || shape is "DirectLitLoad" or "DirectLitEffect" or "DirectLitLabel" or
            "DirectLitLocal" or "DirectLitAlignment" or "DirectLitIndexAlias" or "DirectLitUse" or
            "DirectLitWidth" or "DirectLitTop" or "DirectLitWrong" or "DirectLitIndirect" or "DirectLitFastLong";
        int dead = shape is "DirectLitUse" or "DirectLitWrong" or "DirectLitIndirect" ? 0 : 4;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, sameSize: same, keepLiteral: keep, deadData: dead);
        if (shape == "DirectLitLong") Assert.Equal("20BC123456784E75", Convert.ToHexString(code));
        if (shape == "DirectLitDisp") Assert.Equal("217C12345678FFFC4E75", Convert.ToHexString(code));
        if (shape == "DirectLitByte") Assert.Equal("10BC00784E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(8, 36, 8, 7, 8, 2, 8, 2, "BlockTestCmp")]
    [CpuBudget(10, 40, 10, 8, 10, 2, 10, 2, "BlockTestAbs")]
    [CpuBudget(10, 40, 10, 8, 10, 2, 10, 2, "BlockTestLong")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "BlockTestByte")]
    [CpuBudget(6, 28, 6, 7, 6, 2, 6, 2, "BlockTestWord")]
    [CpuBudget(4, 28, 4, 7, 4, 2, 4, 2, "BlockTestZero")]
    [CpuBudget(8, 36, 8, 9, 8, 2, 8, 2, "BlockTestPost")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "BlockTestBefore")]
    [CpuBudget(10, 40, 10, 9, 10, 2, 10, 2, "BlockTestDisp")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestAlias")]
    [CpuBudget(12, 50, 12, 12, 12, 4, 12, 4, "BlockTestJump")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestEffect")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestLoad")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestPublic")]
    [CpuBudget(12, 46, 12, 12, 12, 4, 12, 4, "BlockTestAligned")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestLive")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "BlockTestWidth")]
    [CpuBudget(10, 42, 10, 10, 10, 3, 10, 3, "BlockTestOther")]
    public void FallthroughMemoryPredicate(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string join = "method:test:BB1";
        var a = new M68kAssembler();
        if (shape == "BlockTestJump") a.EmitBranch(M68kCondition.NotEqual, join);
        if (shape == "BlockTestLoad")
            a.SetInstructionEffects(a.Offset, new(0, 4, 1, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "BlockTestAbs" => "24383040",
            "BlockTestLong" => "243900003040",
            "BlockTestDisp" => "24280004",
            "BlockTestByte" => "1410",
            "BlockTestWord" => "3410",
            "BlockTestBefore" => "2421",
            "BlockTestPost" => "2418",
            _ => "2410"
        });
        a.Mark(join);
        if (shape == "BlockTestAligned") a.RequestLongAlignment(join);
        if (shape == "BlockTestPublic") a.Mark("public:test");
        if (shape == "BlockTestAlias") a.Mark("method:other");
        if (shape == "BlockTestEffect")
            a.SetInstructionEffects(a.Offset, new(4, 0, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, shape switch
        {
            "BlockTestByte" => "0C0200AF",
            "BlockTestWord" or "BlockTestWidth" => "0C428765",
            "BlockTestZero" => "4A82",
            "BlockTestOther" => "0C8300000100",
            _ => "0C8200000100"
        });
        bool keep = shape is "BlockTestAlias" or "BlockTestJump" or "BlockTestEffect" or "BlockTestLoad"
            or "BlockTestPublic" or "BlockTestAligned" or "BlockTestLive" or "BlockTestWidth" or "BlockTestOther";
        int dead = shape is "BlockTestLive" or "BlockTestOther" ? 0 : 4;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: keep, deadData: dead);
        if (shape == "BlockTestAbs") Assert.Equal("0CB80000010030404E75", Convert.ToHexString(code));
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    [InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060)]
    public void ConditionMaskMemoryStoreIsWriteOnly(M68kCpuTarget target, M68kCpuModel model)
    {
        var bus = new TraceBus();
        for (int condition = 2; condition < 16; condition++)
        {
            var a = new M68kAssembler();
            a.EmitWord((ushort)(0x50D8 | condition << 8));
            a.EmitWord(0x4E75);
            Assert.Contains("(a0)+", a.RenderAssembly(target));
            var first = M68kInstructionDataflow.Analyze(a).Instructions[0];
            Assert.True(first.IsDecoded);
            Assert.Equal(2, first.Length);
            var effects = M68kInstructionDataflow.GetEffects(first);
            Assert.Equal(M68kMemorySet.None, effects.ReadsMemory);
            Assert.NotEqual(M68kMemorySet.None, effects.WritesMemory);
            Assert.Equal(1, (int)effects.DefinesAddress);
            byte[] direct = [(byte)(0x50 | condition), 0xD8, 0x4E, 0x75];
            byte[] split = [(byte)(0x50 | condition), 0xC2, 0x10, 0xC2, 0x4E, 0x75];
            for (ushort flags = 0; flags < 32; flags++)
            {
                var old = Execute(split, model, 128, flags, 0xA5, bus);
                var actual = Execute(direct, model, 128, flags, 0xA5, bus);
                Assert.Equal((0x3040u, 1, true), Assert.Single(actual.Accesses));
                Assert.Equal(old.Memory, actual.Memory);
                Assert.Equal(0x3041u, actual.Registers[8]);
                Assert.Equal(flags, (ushort)(actual.Flags & 31));
                Assert.True(actual.Cycles <= old.Cycles,
                    $"Condition {condition} cost {actual.Cycles} cycles vs {old.Cycles}");
            }
        }
    }

    [Theory]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc2")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc3")]
    [CpuBudget(14, 48, 14, 14, 14, 6, 14, 6, "ExitMaskCc4")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc5")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc6")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc7")]
    [CpuBudget(14, 48, 14, 14, 14, 6, 14, 6, "ExitMaskCc8")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc9")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc10")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc11")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc12")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc13")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc14")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskCc15")]
    [CpuBudget(14, 52, 14, 16, 14, 6, 14, 6, "ExitMaskCmpByte")]
    [CpuBudget(14, 52, 14, 16, 14, 6, 14, 6, "ExitMaskCmpWord")]
    [CpuBudget(14, 60, 14, 16, 14, 6, 14, 6, "ExitMaskCmpLong")]
    [CpuBudget(14, 52, 14, 17, 14, 6, 14, 6, "ExitMaskZero")]
    [CpuBudget(14, 2338, 14, 1033, 14, 260, 14, 260, "ExitMaskFull")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskOpposite")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskAlready")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskShared")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskSeedAlias")]
    [CpuBudget(14, 178, 14, 73, 14, 20, 14, 20, "ExitMaskUpper")]
    [CpuBudget(16, 48, 16, 13, 16, 7, 16, 7, "ExitMaskNegative")]
    [CpuBudget(16, 48, 16, 13, 16, 7, 16, 7, "ExitMaskCountRead")]
    [CpuBudget(16, 150, 16, 58, 16, 21, 16, 21, "ExitMaskResultRead")]
    [CpuBudget(16, 242, 16, 81, 16, 28, 16, 28, "ExitMaskExtra")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskCondition")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskLabel")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskDone")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskSuffix")]
    [CpuBudget(18, 186, 18, 76, 18, 22, 18, 22, "ExitMaskAligned")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskFlags")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskCarry")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskLiveCount")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskLiveFlag")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskOtherOne")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskWrongAnd")]
    [CpuBudget(16, 180, 16, 74, 16, 21, 16, 21, "ExitMaskOtherFlag")]
    [CpuBudget(16, 182, 16, 74, 16, 21, 16, 21, "ExitMaskDeadBranch")]
    [CpuBudget(18, 246, 18, 82, 18, 29, 18, 29, "ExitMaskResultWrite")]
    [CpuBudget(20, 190, 20, 76, 20, 21, 20, 21, "ExitMaskLiveUpper")]
    [CpuBudget(18, 4704, 18, 2083, 18, 523, 18, 523, "ExitMaskWord")]
    public void ConditionalCounterMask(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string loop = "method:condition:BB1";
        var a = new M68kAssembler();
        int cc = shape.StartsWith("ExitMaskCc", StringComparison.Ordinal) ?
            int.Parse(shape.AsSpan("ExitMaskCc".Length)) : shape == "ExitMaskDeadBranch" ? 1 : 6;
        int counter = shape == "ExitMaskAlready" ? 0 : 2;
        int flag = shape == "ExitMaskShared" ? counter : 1;
        int seed = shape == "ExitMaskZero" ? 0 : shape == "ExitMaskFull" ? 127 :
            shape == "ExitMaskNegative" ? 255 : 7;
        if (shape == "ExitMaskSeedAlias")
            a.SetInstructionEffects(a.Offset, new(0, 4, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        // A dead high half can be narrowed to MOVEQ before this pass.
        if (shape is "ExitMaskUpper" or "ExitMaskLiveUpper") EmitSequence(a, "243C7FFF0007");
        else if (shape == "ExitMaskWord") EmitSequence(a, "343C0102");
        else a.EmitWord((ushort)(0x7000 | counter << 9 | seed));
        a.Mark(loop);
        if (shape == "ExitMaskLabel") a.Mark("public:loop");
        if (shape == "ExitMaskExtra") a.EmitWord(0x5285);
        if (shape == "ExitMaskResultWrite") a.EmitWord(0xD083);
        if (shape == "ExitMaskCondition")
            a.SetInstructionEffects(a.Offset, new(0, 0, 1, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "ExitMaskCmpByte" => (ushort)0xB308,
            "ExitMaskCmpWord" => (ushort)0xB348,
            "ExitMaskCmpLong" => (ushort)0xB388,
            "ExitMaskNegative" => (ushort)0x4A03,
            "ExitMaskResultRead" => (ushort)0x4A00,
            "ExitMaskCountRead" => (ushort)0x4A02,
            _ => (ushort)0x4A10
        });
        a.EmitDbcc((M68kCondition)cc, counter, loop);
        if (shape == "ExitMaskDone") a.Mark("public:finish");
        int condition = shape == "ExitMaskOtherFlag" ? 11 : shape == "ExitMaskOpposite" ? cc : cc ^ 1;
        a.EmitWord((ushort)(0x50C0 | condition << 8 | flag));
        if (shape == "ExitMaskAligned")
        {
            a.Mark("method:condition:IL_5");
            a.RequestLongAlignment("method:condition:IL_5");
        }
        if (shape == "ExitMaskSuffix") a.Mark("public:one");
        a.EmitWord(shape == "ExitMaskOtherOne" ? (ushort)0x7003 : (ushort)0x7001);
        a.EmitWord((ushort)((shape == "ExitMaskWrongAnd" ? 0x8000 : 0xC000) | flag));
        int dead = shape is "ExitMaskLiveCount" or "ExitMaskLiveUpper" ? 2 : shape == "ExitMaskLiveFlag" ? 4 :
            shape == "ExitMaskAlready" ? 2 : 6;
        var flags = shape == "ExitMaskFlags" ? M68kConditionCodeSet.All :
            shape == "ExitMaskCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        bool fold = shape.StartsWith("ExitMaskCc", StringComparison.Ordinal) || shape is
            "ExitMaskCmpByte" or "ExitMaskCmpWord" or "ExitMaskCmpLong" or "ExitMaskZero" or "ExitMaskFull" or "ExitMaskUpper"
            or "ExitMaskAlready" or "ExitMaskShared" or "ExitMaskOpposite" or "ExitMaskExtra";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold, deadData: dead);
        if (fold) Assert.Contains(shape == "ExitMaskOpposite" ? "52404E75" : "44404E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadSeed")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadInserted")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadWord")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadNegative")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadHigh")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadCarry")]
    [CpuBudget(12, 172, 12, 71, 12, 19, 12, 19, "PadNoAlign")]
    [CpuBudget(14, 180, 14, 74, 14, 20, 14, 20, "PadAligned")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadCounter")]
    [CpuBudget(12, 140, 14, 57, 12, 19, 12, 19, "PadUses")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadDefines")]
    [CpuBudget(12, 140, 14, 65, 12, 19, 12, 19, "PadIncoming")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadFlags")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadEntry")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadExit")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadOverride")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadTarget")]
    [CpuBudget(14, 180, 18, 76, 14, 20, 14, 20, "PadOtherEdge")]
    [CpuBudget(12, 172, 14, 73, 12, 19, 12, 19, "PadCopy")]
    public void FillCountdownAlignment(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string loop = "method:pad:BB1", end = "method:pad:BB2";
        var a = new M68kAssembler();
        if (shape == "PadAligned") a.EmitWord(0x1810);
        if (shape == "PadOtherEdge") a.EmitBranch(M68kCondition.Equal, end);
        a.EmitWord(shape == "PadCounter" ? (ushort)0x7007 : (ushort)0x7607);
        a.Mark(loop);
        if (shape == "PadEntry") a.Mark("public:header");
        if (shape != "PadNoAlign" && target == M68kCpuTarget.M68020) a.RequestLongAlignment(loop);
        if (shape == "PadOverride")
            a.SetInstructionEffects(a.Offset, new(0, 4, 1, 1, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape switch
        {
            "PadWord" => (ushort)0x3418,
            "PadUses" => (ushort)0xD400,
            "PadDefines" => (ushort)0x1018,
            "PadIncoming" => (ushort)0x57C2,
            _ => (ushort)0x1418
        });
        if (shape == "PadTarget") a.Mark("public:back");
        a.EmitDbra(shape == "PadCounter" ? 0 : 3, loop);
        a.Mark(end);
        if (shape == "PadExit") a.Mark("public:exit");
        a.EmitWord(shape switch
        {
            "PadCopy" => (ushort)0x2004,
            "PadNegative" => (ushort)0x70F1,
            "PadHigh" => (ushort)0x7C08,
            _ => (ushort)0x7008
        });
        if (shape == "PadInserted") a.ApplyRequestedAlignments();
        bool fold = target == M68kCpuTarget.M68020 && shape is
            "PadSeed" or "PadInserted" or "PadWord" or "PadNegative" or "PadHigh" or "PadCarry";
        var flags = shape == "PadFlags" ? M68kConditionCodeSet.All :
            shape == "PadCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold);
        if (fold && shape == "PadSeed") Assert.Equal("76077008141851CBFFFC4E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc2")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc3")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc4")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc5")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc6")]
    [CpuBudget(6, 34, 6, 9, 6, 3, 6, 3, "CrossTestCc7")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc12")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc13")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc14")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestCc15")]
    [CpuBudget(8, 40, 8, 9, 8, 3, 8, 3, "CrossTestNear")]
    [CpuBudget(8, 40, 8, 9, 8, 3, 8, 3, "CrossTestFar")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "CrossTestPost")]
    [CpuBudget(6, 38, 6, 10, 6, 3, 6, 3, "CrossTestPre")]
    [CpuBudget(6, 28, 6, 9, 6, 3, 6, 3, "CrossTestByte")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "CrossTestWord")]
    [CpuBudget(8, 42, 8, 10, 8, 3, 8, 3, "CrossTestIndex")]
    [CpuBudget(8, 42, 8, 10, 8, 3, 8, 3, "CrossTestResultIndex")]
    [CpuBudget(8, 40, 8, 9, 8, 3, 8, 3, "CrossTestPreserve")]
    [CpuBudget(8, 42, 8, 10, 8, 3, 8, 3, "CrossTestInput")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestLive")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestAlias")]
    [CpuBudget(12, 52, 12, 13, 12, 6, 12, 6, "CrossTestOtherEntry")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestFlags")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestOverflow")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestSign")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestCarry")]
    [CpuBudget(8, 38, 8, 10, 8, 4, 8, 4, "CrossTestWrongWidth")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestOverride")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestConsumer")]
    [CpuBudget(10, 44, 10, 12, 10, 5, 10, 5, "CrossTestAligned")]
    [CpuBudget(8, 40, 8, 10, 8, 4, 8, 4, "CrossTestUseAlias")]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "CrossTestBranch")]
    public void ReversePrivateReadComparison(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string test = "method:comparison:BB2";
        var a = new M68kAssembler();
        if (shape == "CrossTestOtherEntry")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, test);
        }
        bool indexed = shape is "CrossTestIndex" or "CrossTestResultIndex" or "CrossTestInput";
        int temp = shape == "CrossTestIndex" ? 2 : 1;
        int other = shape == "CrossTestInput" ? 2 : 0;
        int size = shape == "CrossTestByte" ? 0 : shape == "CrossTestWord" ? 1 : 2;
        int read = shape switch
        {
            "CrossTestPreserve" => 40,
            "CrossTestNear" => 56,
            "CrossTestFar" => 57,
            "CrossTestPost" => 24,
            "CrossTestPre" => 32,
            _ => indexed ? 48 : 16
        };
        a.EmitWord((ushort)((size == 0 ? 0x1000 : size == 1 ? 0x3000 : 0x2000) | temp << 9 | read));
        if (indexed) a.EmitWord(0x2004);
        if (read == 40) a.EmitWord(0x000C);
        if (read == 56) a.EmitWord(0x3060);
        if (read == 57) a.EmitLong(0x3060);
        a.Mark(test);
        if (shape == "CrossTestAlias") a.Mark("public:compare");
        if (shape == "CrossTestAligned") a.RequestLongAlignment(test);
        if (shape == "CrossTestOverride")
            a.SetInstructionEffects(a.Offset, new(3, 0, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)(0xB000 | temp << 9 | (shape == "CrossTestWrongWidth" ? 1 : size) << 6 | other));
        if (shape == "CrossTestUseAlias") a.Mark("public:set");
        int cc = shape.StartsWith("CrossTestCc", StringComparison.Ordinal)
            ? int.Parse(shape.AsSpan("CrossTestCc".Length)) : shape == "CrossTestConsumer" ? 11 : 5;
        if (shape == "CrossTestBranch")
        {
            a.EmitBranch((M68kCondition)cc, "end");
            a.EmitWord(0x4603);
            a.Mark("end");
        }
        else a.EmitWord((ushort)(0x50C0 | cc << 8 | (shape == "CrossTestResultIndex" ? 2 : 3)));
        var flags = shape switch
        {
            "CrossTestFlags" => M68kConditionCodeSet.All,
            "CrossTestOverflow" => M68kConditionCodeSet.Overflow,
            "CrossTestSign" => M68kConditionCodeSet.Negative,
            "CrossTestCarry" => M68kConditionCodeSet.Carry,
            _ => M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend
        };
        bool keep = shape is "CrossTestLive" or "CrossTestAlias" or "CrossTestOtherEntry" or "CrossTestFlags"
            or "CrossTestOverflow" or "CrossTestSign" or "CrossTestCarry" or "CrossTestWrongWidth" or "CrossTestOverride"
            or "CrossTestConsumer" or "CrossTestAligned" or "CrossTestUseAlias";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: keep, deadData: shape == "CrossTestLive" ? 0 : 1 << temp);
        if (!keep) Assert.Equal(0xB0 | other << 1, code[0]);
    }

    [Theory]
    [CpuBudget(10, 168, 12, 57, 10, 18, 10, 18, "PeelTransferByte")]
    [CpuBudget(10, 168, 12, 57, 10, 18, 10, 18, "PeelTransferWord")]
    [CpuBudget(10, 200, 12, 57, 10, 18, 10, 18, "PeelTransferLong")]
    [CpuBudget(10, 200, 12, 57, 10, 18, 10, 18, "PeelTransferPre")]
    [CpuBudget(10, 200, 12, 73, 10, 18, 10, 18, "PeelTransferCopy")]
    [CpuBudget(10, 264, 12, 73, 10, 18, 10, 18, "PeelTransferForward")]
    [CpuBudget(10, 280, 12, 81, 10, 18, 10, 18, "PeelTransferBackward")]
    [CpuBudget(10, 216, 12, 81, 10, 18, 10, 18, "PeelTransferBoth")]
    [CpuBudget(10, 60, 12, 15, 10, 6, 10, 6, "PeelTransferSinglePair")]
    [CpuBudget(10, 168, 12, 57, 10, 18, 10, 18, "PeelTransferRepeat")]
    [CpuBudget(10, 2328, 12, 897, 10, 258, 10, 258, "PeelTransferHigh")]
    [CpuBudget(10, 42, 12, 15, 10, 4, 10, 4, "PeelTransferSeedZero")]
    [CpuBudget(16, 184, 20, 69, 16, 21, 16, 21, "PeelTransferOtherEntry")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferHeaderAlias")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferLatchAlias")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferUsesCounter")]
    [CpuBudget(10, 168, 12, 72, 10, 18, 10, 18, "PeelTransferRead")]
    [CpuBudget(12, 248, 14, 88, 12, 18, 12, 18, "PeelTransferIndex")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferConditional")]
    [CpuBudget(12, 232, 14, 80, 12, 26, 12, 26, "PeelTransferMultiple")]
    [CpuBudget(12, 172, 12, 63, 12, 19, 12, 19, "PeelTransferAligned")]
    [CpuBudget(10, 168, 10, 62, 10, 18, 10, 18, "PeelTransferNoAlign")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferSeedOverride")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferMoveOverride")]
    [CpuBudget(10, 168, 12, 64, 10, 18, 10, 18, "PeelTransferCountOverride")]
    public void TransferInAlignmentPadding(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:transfer:BB1";
        var a = new M68kAssembler();
        if (shape == "PeelTransferAligned") a.EmitWord(0x4A80);
        if (shape == "PeelTransferOtherEntry")
        {
            a.EmitWord(0x7603);
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, loop);
        }
        if (shape == "PeelTransferSeedOverride")
            a.SetInstructionEffects(a.Offset, new(0, 8, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        int seed = shape == "PeelTransferSinglePair" ? 1 : shape == "PeelTransferHigh" ? 127 :
            shape == "PeelTransferSeedZero" ? 0 : 7;
        a.EmitWord((ushort)(0x7600 | seed));
        a.Mark(loop);
        if (shape == "PeelTransferHeaderAlias") a.Mark("public:stream");
        if (shape != "PeelTransferNoAlign" && target == M68kCpuTarget.M68020) a.RequestLongAlignment(loop);
        if (shape == "PeelTransferMoveOverride")
            a.SetInstructionEffects(a.Offset, new(1, 0, 2, 2, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.Indirect, 0, false, false));
        a.EmitWord(shape switch
        {
            "PeelTransferWord" => (ushort)0x32C0,
            "PeelTransferLong" => (ushort)0x22C0,
            "PeelTransferPre" => (ushort)0x2300,
            "PeelTransferCopy" => (ushort)0x12D8,
            "PeelTransferForward" => (ushort)0x22D8,
            "PeelTransferBackward" => (ushort)0x2320,
            "PeelTransferBoth" => (ushort)0x32E0,
            "PeelTransferRead" => (ushort)0x1818,
            "PeelTransferIndex" => (ushort)0x12F0,
            "PeelTransferUsesCounter" => (ushort)0x12C3,
            _ => (ushort)0x12C0
        });
        if (shape == "PeelTransferIndex") a.EmitWord(0x2000);
        if (shape == "PeelTransferMultiple") a.EmitWord(0x12C1);
        if (shape == "PeelTransferLatchAlias") a.Mark("public:again");
        if (shape == "PeelTransferCountOverride")
            a.SetInstructionEffects(a.Offset, new(8, 8, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.None,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitDbcc(shape == "PeelTransferConditional" ? M68kCondition.Equal : M68kCondition.False, 3, loop);
        bool peel = target == M68kCpuTarget.M68020 && shape is
            "PeelTransferByte" or "PeelTransferWord" or "PeelTransferLong" or "PeelTransferPre" or
            "PeelTransferCopy" or "PeelTransferForward" or "PeelTransferBackward" or "PeelTransferBoth" or
            "PeelTransferSinglePair" or "PeelTransferRepeat" or "PeelTransferHigh";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, sameSize: peel, keepLiteral: !peel);
        if (peel) Assert.Equal(seed - 1, result[1]);
        if (shape == "PeelTransferRepeat")
            Assert.Equal(result, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
    }

    [Theory]
    [CpuBudget(16, 572, 16, 263, 16, 35, 16, 35, "SumScratchSigned")]
    [CpuBudget(16, 572, 16, 263, 16, 35, 16, 35, "SumScratchUnsigned")]
    [CpuBudget(12, 220, 12, 71, 12, 19, 12, 19, "SumScratchLong")]
    [CpuBudget(20, 396, 20, 119, 20, 43, 20, 43, "SumScratchIndexed")]
    [CpuBudget(16, 332, 16, 103, 16, 27, 16, 27, "SumScratchIndexOnly")]
    [CpuBudget(18, 300, 16, 95, 16, 35, 16, 35, "SumScratchByte")]
    [CpuBudget(12, 220, 12, 71, 12, 19, 12, 19, "SumScratchSubtract")]
    [CpuBudget(14, 228, 14, 73, 14, 20, 14, 20, "SumScratchGuard")]
    [CpuBudget(12, 220, 12, 71, 12, 19, 12, 19, "SumScratchOne")]
    [CpuBudget(14, 228, 14, 72, 14, 20, 14, 20, "SumScratchExit")]
    [CpuBudget(16, 364, 16, 103, 16, 35, 16, 35, "SumScratchShift")]
    [CpuBudget(16, 380, 16, 103, 16, 35, 16, 35, "SumScratchPair")]
    [CpuBudget(14, 252, 14, 79, 14, 19, 14, 19, "SumScratchLiteral")]
    [CpuBudget(16, 244, 16, 80, 16, 28, 16, 28, "SumScratchUpperLive")]
    [CpuBudget(16, 244, 16, 80, 16, 28, 16, 28, "SumScratchPartialByte")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchEntry")]
    [CpuBudget(16, 276, 16, 80, 16, 28, 16, 28, "SumScratchTestAlias")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchExitAlias")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchSpareLive")]
    [CpuBudget(18, 340, 18, 88, 18, 36, 18, 36, "SumScratchSpareUsed")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchAccLive")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchFlags")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchCarry")]
    [CpuBudget(20, 612, 20, 272, 20, 44, 20, 44, "SumScratchCompareX")]
    [CpuBudget(20, 586, 20, 266, 20, 37, 20, 37, "SumScratchCarryIn")]
    [CpuBudget(16, 276, 16, 80, 16, 28, 16, 28, "SumScratchVolatile")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchSeedVolatile")]
    [CpuBudget(16, 572, 16, 263, 16, 35, 16, 35, "SumScratchOtherSeed")]
    [CpuBudget(16, 276, 16, 80, 16, 28, 16, 28, "SumScratchWordSum")]
    [CpuBudget(18, 580, 18, 264, 18, 36, 18, 36, "SumScratchCounterAlias")]
    [CpuBudget(16, 292, 16, 80, 16, 28, 16, 28, "SumScratchReadOnly")]
    public void ReassignLoopTemporaryForResult(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:accumulation:BB1", end = "method:accumulation:BB2";
        var a = new M68kAssembler();
        bool reverse = shape == "SumScratchOne";
        int temp = reverse ? 1 : 0;
        if (shape == "SumScratchSeedVolatile")
            a.SetInstructionEffects(a.Offset, new(0, 0, 2, 2, M68kConditionCodeSet.None, M68kConditionCodeSet.None,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape == "SumScratchOtherSeed" ? (ushort)0x2243 : (ushort)0x93C9); // SUBA.L A1,A1
        if (shape == "SumScratchCarryIn") a.EmitWord(0x55C6); // SCS D6 uses incoming C
        a.EmitWord(0x7407);
        if (shape == "SumScratchGuard") a.EmitBranch(M68kCondition.Equal, end);
        a.Mark(loop);
        if (shape == "SumScratchEntry") a.Mark("public:stream");
        if (shape == "SumScratchVolatile")
            a.SetInstructionEffects(a.Offset, new(0, 1, 1, 1, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        switch (shape)
        {
            case "SumScratchSigned": EmitSequence(a, "3018C1C3"); break;
            case "SumScratchUnsigned": EmitSequence(a, "3018C0C3"); break;
            case "SumScratchByte": EmitSequence(a, "1018488048C0"); break;
            case "SumScratchUpperLive": a.EmitWord(0x3018); break;
            case "SumScratchIndexed": EmitSequence(a, "70001010D040"); break;
            case "SumScratchIndexOnly": a.EmitWord(0x1A10); break;
            case "SumScratchReadOnly": a.EmitWord(0xD098); break;
            case "SumScratchSpareUsed": EmitSequence(a, "2018B380"); break;
            case "SumScratchPartialByte": a.EmitWord(0x1018); break;
            case "SumScratchShift": EmitSequence(a, "2018E488"); break;
            case "SumScratchPair": EmitSequence(a, "2018D098"); break;
            case "SumScratchLiteral": EmitSequence(a, "20383040"); break;
            case "SumScratchLong" or "SumScratchGuard" or "SumScratchExit" or "SumScratchSubtract"
                or "SumScratchOne" or "SumScratchVolatile" or "SumScratchTestAlias" or "SumScratchWordSum":
                a.EmitWord((ushort)(0x2018 | temp << 9));
                break;
            default: EmitSequence(a, "3018C1C3"); break;
        }
        if (shape == "SumScratchTestAlias") a.Mark("public:sum");
        if (shape is "SumScratchIndexed" or "SumScratchIndexOnly")
        {
            a.EmitWord(0xD3F0);
            a.EmitWord(shape == "SumScratchIndexed" ? (ushort)0 : (ushort)0x4000);
        }
        else
            a.EmitWord((ushort)((shape == "SumScratchWordSum" ? 0xD2C0 :
                shape == "SumScratchSubtract" ? 0x93C0 : 0xD3C0) | temp));
        if (shape == "SumScratchCompareX") a.EmitWord(0xD906); // ADDX.B D6,D4
        if (shape == "SumScratchCounterAlias") a.Mark("public:latch");
        a.EmitDbra(2, loop);
        a.Mark(end);
        if (shape == "SumScratchExitAlias") a.Mark("public:exit");
        a.EmitWord((ushort)(0x2009 | temp << 9));
        if (shape == "SumScratchExit") a.EmitWord(0xDA80);
        bool fold = shape is "SumScratchSigned" or "SumScratchUnsigned" or "SumScratchLong" or "SumScratchIndexed"
            or "SumScratchIndexOnly" or "SumScratchByte" or "SumScratchSubtract" or "SumScratchGuard"
            or "SumScratchOne" or "SumScratchExit" or "SumScratchShift" or "SumScratchPair" or "SumScratchLiteral"
            or "SumScratchOtherSeed";
        var flags = shape == "SumScratchFlags" ? M68kConditionCodeSet.All :
            shape == "SumScratchCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            deadBase: shape != "SumScratchAccLive", keepLiteral: !fold, deadData: shape == "SumScratchSpareLive" ? 0 : 1 << (temp ^ 1));
        if (fold) Assert.Equal(shape == "SumScratchOtherSeed" ? 0x20 : reverse ? 0x72 : 0x70, result[0]);
    }

    [Theory]
    [CpuBudget(22, 84, 18, 20, 22, 9, 22, 9, "PairGuardShort")]
    [CpuBudget(132, 524, 128, 130, 132, 64, 132, 64, "PairGuardExact")]
    [CpuBudget(134, 532, 130, 132, 134, 65, 134, 65, "PairGuardTooFar")]
    [CpuBudget(24, 92, 20, 21, 24, 10, 24, 10, "PairGuardOtherExit")]
    [CpuBudget(26, 100, 26, 24, 26, 11, 26, 11, "PairGuardSeparated")]
    [CpuBudget(22, 100, 18, 28, 22, 9, 22, 9, "PairGuardCopy")]
    [CpuBudget(22, 84, 22, 22, 22, 9, 22, 9, "PairGuardOverride")]
    [CpuBudget(22, 84, 22, 22, 22, 9, 22, 9, "PairGuardVolatile")]
    [CpuBudget(22, 50, 18, 13, 22, 5, 22, 5, "PairGuardFlags")]
    [CpuBudget(22, 84, 18, 20, 22, 9, 22, 9, "PairGuardRepeat")]
    [CpuBudget(30, 70, 26, 18, 30, 7, 30, 7, "PairGuardThree")]
    [CpuBudget(22, 84, 18, 20, 22, 9, 22, 9, "PairGuardBlockEnd")]
    [CpuBudget(22, 84, 22, 22, 22, 9, 22, 9, "PairGuardInterior")]
    [CpuBudget(22, 84, 22, 22, 22, 9, 22, 9, "PairGuardUnknown")]
    [CpuBudget(22, 84, 22, 22, 22, 9, 22, 9, "PairGuardDisplaced")]
    [CpuBudget(136, 540, 132, 134, 136, 66, 136, 66, "PairGuardSharedLimit")]
    [CpuBudget(138, 548, 138, 138, 138, 67, 138, 67, "PairGuardOutOfRange")]
    public void PairedGuardsAcrossAnAlignedHeader(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:pair:BB1", exit = "method:pair:BB2";
        var a = new M68kAssembler();
        a.Mark("method:pair");
        if (shape == "PairGuardVolatile") a.VolatileMethodLabels.Add("method:pair");
        a.EmitWord(0x1618); // MOVE.B (A0)+,D3
        if (shape == "PairGuardOverride")
            a.SetInstructionEffects(a.Offset, new(0, 0, 0, 0, M68kConditionCodeSet.Zero, M68kConditionCodeSet.None,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitBranch(M68kCondition.Equal, exit);
        if (shape == "PairGuardSeparated")
        {
            a.EmitWord(0xDA80);
            a.Mark("method:pair:BB3");
            a.RequestLongAlignment("method:pair:BB3");
            a.EmitWord(0xDA81);
        }
        a.EmitWord(0x1800);
        a.EmitBranch(shape == "PairGuardFlags" ? M68kCondition.NotEqual : M68kCondition.Minus,
            shape == "PairGuardOtherExit" ? "method:pair:BB4" : exit);
        string anchor = shape == "PairGuardUnknown" ? "point" :
            shape == "PairGuardInterior" ? "method:pair:BB0:start" : "method:pair:BB0:end";
        bool marked = shape is "PairGuardBlockEnd" or "PairGuardInterior" or "PairGuardUnknown" or "PairGuardDisplaced";
        if (marked)
        {
            // Loop lowering can leave a previous block boundary on
            // the displacement word of a newly emitted guard.
            var anchors = Assert.IsType<M68kOffsetMap>(a.AnalysisAnchors);
            anchors[anchor] = a.Offset - (shape == "PairGuardDisplaced" ? 1 : 2);
        }
        if (shape == "PairGuardThree")
        {
            a.EmitWord(0x1A18);
            a.EmitBranch(M68kCondition.NotEqual, exit);
            a.EmitWord(0xDC80);
        }
        a.Mark(loop);
        a.RequestLongAlignment(loop);
        int count = shape switch
        {
            "PairGuardExact" => 59,
            "PairGuardTooFar" => 60, // Too far before removing the extension words.
            "PairGuardSharedLimit" => 61,
            "PairGuardOutOfRange" => 62,
            _ => 4
        };
        for (int j = 0; j < count; j++) a.EmitWord(shape == "PairGuardCopy" ? (ushort)0x12D8 : (ushort)0x12C0);
        if (shape == "PairGuardOtherExit")
        {
            a.Mark("method:pair:BB4");
            a.EmitWord(0xDC81);
        }
        a.Mark(exit);
        bool fold = target == M68kCpuTarget.M68020 && shape is "PairGuardShort" or "PairGuardExact"
            or "PairGuardTooFar" or "PairGuardSharedLimit" or "PairGuardOtherExit"
            or "PairGuardCopy" or "PairGuardFlags" or "PairGuardThree" or "PairGuardRepeat" or "PairGuardBlockEnd";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, keepLiteral: !fold);
        if (fold)
        {
            Assert.NotEqual(0, result[3]);
            Assert.NotEqual(0, result[7]);
            if (shape == "PairGuardSharedLimit") Assert.Equal(126, result[3]);
        }
        if (marked)
            Assert.Equal(fold ? 8 : shape == "PairGuardDisplaced" ? 11 : 10, a.AnalysisAnchors[anchor]);
        if (shape == "PairGuardRepeat")
            Assert.Equal(result, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
    }

    [Theory]
    [CpuBudget(26, 458, 26, 97, 26, 53, 26, 53, "RotateFixedCall")]
    [CpuBudget(24, 356, 24, 75, 24, 39, 24, 39, "RotateFixedDirect")]
    [CpuBudget(14, 162, 14, 32, 14, 22, 14, 22, "RotateFixedIndex")]
    [CpuBudget(14, 162, 14, 32, 14, 22, 14, 22, "RotateFixedReverse")]
    [CpuBudget(14, 198, 14, 39, 14, 27, 14, 27, "RotateFixedSigned")]
    [CpuBudget(14, 198, 14, 39, 14, 27, 14, 27, "RotateFixedUnsigned")]
    [CpuBudget(16, 178, 16, 36, 18, 22, 18, 22, "RotateFixedImmediate")]
    [CpuBudget(14, 378, 14, 74, 14, 52, 14, 52, "RotateFixedMargin")]
    [CpuBudget(14, 54, 14, 11, 14, 7, 14, 7, "RotateFixedOne")]
    [CpuBudget(20, 252, 20, 55, 20, 38, 20, 38, "RotateFixedCopyOut")]
    [CpuBudget(22, 284, 22, 59, 22, 42, 22, 42, "RotateFixedLiveLimit")]
    [CpuBudget(22, 268, 22, 63, 22, 42, 22, 42, "RotateFixedFlags")]
    [CpuBudget(20, 252, 20, 55, 20, 38, 20, 38, "RotateFixedVolatile")]
    [CpuBudget(20, 252, 20, 55, 20, 38, 20, 38, "RotateFixedMarker")]
    [CpuBudget(26, 268, 26, 59, 26, 41, 26, 41, "RotateFixedOtherEntry")]
    [CpuBudget(20, 252, 20, 55, 20, 38, 20, 38, "RotateFixedCompareOverride")]
    [CpuBudget(28, 430, 28, 94, 28, 51, 28, 51, "RotateFixedExternal")]
    [CpuBudget(18, 38, 18, 10, 18, 5, 18, 5, "RotateFixedBoundZero")]
    [CpuBudget(22, 284, 22, 59, 22, 42, 22, 42, "RotateFixedLiveX")]
    [CpuBudget(28, 216, 28, 45, 28, 25, 28, 25, "RotateFixedCallClobber")]
    [CpuBudget(26, 372, 26, 79, 26, 43, 26, 43, "RotateFixedObserveIndex")]
    public void RotateKnownFirstTrip(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string loop = "method:rotate:BB1", exit = "method:rotate:BB2", call = "method:inner";
        bool invoke = shape is "RotateFixedCall" or "RotateFixedDirect" or "RotateFixedObserveIndex"
            or "RotateFixedExternal" or "RotateFixedCallClobber";
        bool copy = shape != "RotateFixedDirect";
        if (invoke)
        {
            a.EmitBranch(M68kCondition.True, "method:rotate");
            a.Mark(shape == "RotateFixedExternal" ? "helper" : call);
            a.EmitWord(0xDC82); // Callee observes the original index.
            if (shape == "RotateFixedCallClobber") a.EmitWord(0x5282);
            a.EmitWord(0x4E75);
        }
        a.Mark("method:rotate");
        if (shape == "RotateFixedOtherEntry")
        {
            a.EmitWord(0x7401);
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, loop);
        }
        a.EmitWord(0x7400);
        a.Mark(loop);
        if (shape == "RotateFixedMarker") a.Mark("public:header");
        if (copy) a.EmitWord(0x2202);
        int limit = shape == "RotateFixedBoundZero" ? 0 : shape == "RotateFixedOne" ? 1 :
            shape == "RotateFixedMargin" ? 9 : 4;
        if (shape != "RotateFixedImmediate") a.EmitWord((ushort)(0x7600 | limit));
        if (shape == "RotateFixedCompareOverride")
            a.SetInstructionEffects(a.Offset, new(10, 0, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        if (shape == "RotateFixedImmediate") EmitSequence(a, "0C8100000004");
        else a.EmitWord(copy ? (ushort)0xB283 : (ushort)0xB483);
        a.EmitBranch(shape switch
        {
            "RotateFixedSigned" or "RotateFixedCall" or "RotateFixedMargin" => M68kCondition.GreaterThan,
            "RotateFixedUnsigned" => M68kCondition.Higher,
            "RotateFixedReverse" => M68kCondition.CarryClear,
            _ => M68kCondition.GreaterOrEqual
        }, exit);
        if (shape == "RotateFixedVolatile")
            a.SetInstructionEffects(a.Offset, new(3, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        if (shape == "RotateFixedFlags") a.EmitWord(0x57C7);
        if (shape == "RotateFixedLiveX") a.EmitWord(0xD980);
        if (shape == "RotateFixedLiveLimit") a.EmitWord(0xD083);
        a.EmitWord(copy ? (ushort)0xD081 : (ushort)0xD082);
        a.EmitWord(0x2600); // D3 is overwritten before any call.
        if (invoke) a.EmitBsr(shape == "RotateFixedExternal" ? "helper" : call);
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark(exit);
        bool fold = shape is "RotateFixedCall" or "RotateFixedDirect" or "RotateFixedIndex" or "RotateFixedReverse"
            or "RotateFixedSigned" or "RotateFixedUnsigned" or "RotateFixedImmediate" or "RotateFixedMargin"
            or "RotateFixedOne" or "RotateFixedCallClobber" or "RotateFixedObserveIndex";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All,
            31, deadData: shape == "RotateFixedCopyOut" ? 0 : 2, keepLiteral: !fold && shape != "RotateFixedBoundZero");
        // The zero limit still needs the entry check, even when the
        // earlier MOVE supplies its flags and removes CMP.L.
        if (shape == "RotateFixedBoundZero") Assert.Contains((byte)0x6C, result);
    }

    [Theory]
    [CpuBudget(12, 112, 12, 42, 12, 14, 12, 14, "LoopClearByte")]
    [CpuBudget(12, 128, 12, 46, 12, 14, 12, 14, "LoopClearWord")]
    [CpuBudget(12, 112, 12, 42, 12, 14, 12, 14, "LoopClearWordAdd")]
    [CpuBudget(16, 160, 14, 50, 14, 18, 14, 18, "LoopClearSign")]
    [CpuBudget(18, 164, 18, 55, 18, 19, 18, 19, "LoopClearTestHigh")]
    [CpuBudget(14, 116, 14, 43, 14, 15, 14, 15, "LoopClearLive")]
    [CpuBudget(14, 116, 14, 43, 14, 15, 14, 15, "LoopClearAlias")]
    [CpuBudget(12, 46, 12, 15, 12, 5, 12, 5, "LoopClearBound")]
    [CpuBudget(14, 116, 14, 43, 14, 15, 14, 15, "LoopClearMoveOverride")]
    [CpuBudget(14, 116, 14, 43, 14, 15, 14, 15, "LoopClearSeedOverride")]
    [CpuBudget(16, 148, 16, 47, 16, 19, 16, 19, "LoopClearReadOld")]
    [CpuBudget(14, 132, 14, 43, 14, 15, 14, 15, "LoopClearFullAdd")]
    [CpuBudget(12, 128, 12, 46, 12, 14, 12, 14, "LoopClearTransfer")]
    [CpuBudget(12, 100, 12, 31, 12, 11, 12, 11, "LoopClearNoLoad")]
    [CpuBudget(16, 124, 16, 44, 16, 16, 16, 16, "LoopClearUseAfter")]
    public void RemoveClearBeforePartialLoopLoad(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:clear:BB1";
        var a = new M68kAssembler();
        a.EmitWord(0x7200);
        if (shape == "LoopClearSeedOverride")
            a.SetInstructionEffects(a.Offset, new(0, 4, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape == "LoopClearBound" ? (ushort)0x7400 : (ushort)0x7403);
        a.Mark(loop);
        if (shape == "LoopClearAlias") a.Mark("public:read");
        if (shape == "LoopClearMoveOverride")
            a.SetInstructionEffects(a.Offset, new(2, 2, 1, 1, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        if (shape == "LoopClearReadOld") a.EmitWord(0xD681);
        if (shape != "LoopClearNoLoad")
            a.EmitWord(shape is "LoopClearWord" or "LoopClearWordAdd" ? (ushort)0x3218 : (ushort)0x1218);
        switch (shape)
        {
            case "LoopClearWord": a.EmitWord(0x32C1); break;
            case "LoopClearWordAdd": a.EmitWord(0xD041); break;
            case "LoopClearSign": EmitSequence(a, "488148C1D081"); break;
            case "LoopClearFullAdd" or "LoopClearNoLoad": a.EmitWord(0xD081); break;
            case "LoopClearTestHigh": EmitSequence(a, "0801001F57C4"); break;
            case "LoopClearTransfer": a.EmitWord(0x12C1); break;
            default: a.EmitWord(0xD001); break;
        }
        a.EmitDbra(2, loop);
        if (shape == "LoopClearUseAfter") a.EmitWord(0xD681);
        bool fold = shape is "LoopClearByte" or "LoopClearWord" or "LoopClearWordAdd"
            or "LoopClearSign" or "LoopClearTransfer" or "LoopClearBound";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold, deadData: shape == "LoopClearLive" ? 0 : 2);
        if (fold) Assert.NotEqual(0x72, result[0]);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68020)]
    [InlineData(M68kCpuModel.M68040)]
    [InlineData(M68kCpuModel.M68060)]
    public void ZeroFillClearsHaveTheSameBusTraceAsStores(M68kCpuModel model)
    {
        var bus = new TraceBus();
        foreach (var (size, width) in new[] { (0x10, 1), (0x30, 2), (0x20, 4) })
        {
            int clear = width switch { 1 => 0x18, 2 => 0x58, _ => 0x98 };
            byte[] direct = [0x42, (byte)clear, 0x4E, 0x75];
            byte[] split = [0x70, 0, (byte)size, 0xC0, 0x4E, 0x75];
            for (ushort flags = 0; flags < 32; flags++)
            {
                var old = Execute(split, model, 128, flags, 0xA5, bus);
                var actual = Execute(direct, model, 128, flags, 0xA5, bus);
                Assert.Equal(old.Accesses, actual.Accesses);
                Assert.Equal((0x3040u, width, true), Assert.Single(actual.Accesses));
                Assert.Equal(old.Memory, actual.Memory);
                Assert.Equal(old.Registers[8], actual.Registers[8]);
                Assert.Equal(old.Flags, actual.Flags);
                Assert.True(actual.Cycles <= old.Cycles);
            }
        }
    }

    [Theory]
    [CpuBudget(20, 244, 20, 106, 20, 17, 20, 17, "SeedAccumLongValue")]
    [CpuBudget(22, 50, 22, 12, 22, 5, 22, 5, "SeedAccumAbsolute")]
    [CpuBudget(20, 244, 20, 106, 20, 17, 20, 17, "SeedAccumRegister")]
    [CpuBudget(22, 50, 22, 12, 22, 5, 22, 5, "SeedAccumLoad")]
    [CpuBudget(20, 38, 20, 10, 20, 5, 20, 5, "SeedAccumZero")]
    [CpuBudget(30, 296, 30, 111, 30, 22, 30, 22, "SeedAccumOuter")]
    [CpuBudget(20, 244, 20, 106, 20, 17, 20, 17, "SeedAccumDestination")]
    [CpuBudget(26, 280, 26, 109, 26, 20, 26, 20, "SeedAccumLimit")]
    [CpuBudget(20, 244, 20, 106, 20, 17, 20, 17, "SeedAccumLiteral")]
    [CpuBudget(22, 248, 22, 107, 22, 18, 22, 18, "SeedAccumBetween")]
    [CpuBudget(24, 260, 24, 108, 24, 19, 24, 19, "SeedAccumPeerRead")]
    [CpuBudget(24, 260, 24, 108, 24, 19, 24, 19, "SeedAccumCountRead")]
    [CpuBudget(24, 256, 24, 108, 24, 19, 24, 19, "SeedAccumCountWrite")]
    [CpuBudget(24, 276, 24, 110, 24, 21, 24, 21, "SeedAccumPreserve")]
    [CpuBudget(24, 256, 24, 108, 24, 19, 24, 19, "SeedAccumAlias")]
    [CpuBudget(22, 252, 22, 107, 22, 18, 22, 18, "SeedAccumInitialAlias")]
    [CpuBudget(28, 268, 28, 111, 28, 21, 28, 21, "SeedAccumSkip")]
    [CpuBudget(26, 260, 26, 109, 26, 18, 26, 18, "SeedAccumOverride")]
    [CpuBudget(22, 252, 22, 107, 22, 18, 22, 18, "SeedAccumPartial")]
    [CpuBudget(24, 268, 24, 110, 24, 21, 24, 21, "SeedAccumCarry")]
    [CpuBudget(22, 252, 22, 107, 22, 18, 22, 18, "SeedAccumLive")]
    [CpuBudget(22, 252, 22, 107, 22, 18, 22, 18, "SeedAccumSpareLive")]
    [CpuBudget(28, 268, 28, 111, 28, 21, 28, 21, "SeedAccumReenter")]
    [CpuBudget(20, 244, 20, 106, 20, 17, 20, 17, "SeedAccumMarker")]
    public void AddressAccumulationWithAnIncomingCounter(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string clear = "method:accum:BB0", head = "method:accum:BB1", end = "method:accum:BB2";
        var a = new M68kAssembler();
        bool reverse = shape == "SeedAccumDestination";
        int temp = reverse ? 1 : 0;
        if (shape == "SeedAccumSkip")
        {
            a.EmitWord(0x7002);
            a.EmitWord(0x4A84);
            a.EmitBranch(M68kCondition.Equal, clear);
        }
        if (shape == "SeedAccumReenter")
        {
            a.EmitWord(0x7001);
            a.EmitWord(0x4A84);
            a.EmitBranch(M68kCondition.Equal, head);
        }
        if (shape == "SeedAccumOverride")
            a.SetInstructionEffects(a.Offset, new(0, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        switch (shape)
        {
            case "SeedAccumRegister": a.EmitWord(0x2003); break;
            case "SeedAccumAbsolute": EmitSequence(a, "20382000"); break;
            case "SeedAccumLoad": EmitSequence(a, "203900002000"); break;
            case "SeedAccumLiteral": a.EmitWord(0x7003); break;
            case "SeedAccumPartial": a.EmitWord(0x3003); break;
            case "SeedAccumZero": a.EmitWord(0x7000); break;
            case "SeedAccumLongValue" or "SeedAccumOverride":
                a.EmitWord((ushort)(0x203C | temp << 9));
                a.EmitWord(0xA555);
                a.EmitWord(3);
                break;
            default: a.EmitWord((ushort)(0x7003 | temp << 9)); break;
        }
        if (shape == "SeedAccumAlias") a.Mark("public:mid");
        if (shape == "SeedAccumPeerRead") a.EmitWord(0xDA81);
        if (shape == "SeedAccumCountRead") a.EmitWord(0xDA80);
        if (shape == "SeedAccumCountWrite") a.EmitWord(0xC043);
        if (shape is "SeedAccumBetween" or "SeedAccumAlias") a.EmitWord(0x2A44);
        if (shape == "SeedAccumLimit") EmitSequence(a, "D684DA86D887");
        if (shape == "SeedAccumOuter") EmitSequence(a, "D684DA86D887DC83");
        if (shape == "SeedAccumMarker") a.Mark("method:accum:IL_0004");
        if (shape == "SeedAccumSkip") a.Mark(clear);
        if (shape == "SeedAccumInitialAlias") a.Mark("public:clear");
        a.EmitWord(0x93C9); // SUBA.L A1,A1
        a.EmitWord((ushort)(0x5340 | temp));
        a.EmitBranch(M68kCondition.CarrySet, end);
        a.Mark(head);
        a.EmitWord(0x3618);
        a.EmitWord(0xC7C4);
        if (shape == "SeedAccumPreserve") a.EmitWord(0xD681);
        a.EmitWord(0xD3C3);
        if (shape == "SeedAccumCarry") a.EmitWord(0xD906);
        a.EmitDbra(temp, head);
        a.Mark(end);
        a.EmitWord((ushort)(0x2009 | temp << 9));
        bool fold = shape is "SeedAccumLongValue" or "SeedAccumDestination" or "SeedAccumAbsolute" or
            "SeedAccumLoad" or "SeedAccumRegister" or "SeedAccumLiteral" or "SeedAccumBetween" or
            "SeedAccumZero" or "SeedAccumMarker" or "SeedAccumLimit";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.None, 0,
            deadBase: shape != "SeedAccumLive", keepLiteral: !fold, deadData: shape == "SeedAccumSpareLive" ? 0 : 1 << (temp ^ 1));
        if (fold) Assert.NotEqual(0x2009 | temp << 9, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(result.Length - 4)));
    }

    [Theory]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairCarry")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairClear")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairHigher")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairLowerSame")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairZero")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairNegative")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairMinimum")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairMaximum")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairIndex")]
    [CpuBudget(10, 42, 10, 10, 10, 4, 10, 4, "BorrowPairRead")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "BorrowPairQuick")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "BorrowPairReverseMask")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "BorrowPairMask")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairLive")]
    [CpuBudget(20, 44, 20, 11, 20, 4, 20, 4, "BorrowPairFlags")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairExternal")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairConditional")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairOdd")]
    [CpuBudget(14, 40, 14, 10, 16, 4, 16, 4, "BorrowPairNonAdjacent")]
    [CpuBudget(20, 44, 20, 11, 20, 4, 20, 4, "BorrowPairRange")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairSigned")]
    [CpuBudget(18, 52, 18, 12, 22, 4, 22, 4, "BorrowPairReadHigher")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairReturnFlags")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairCompareOverride")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairEntry")]
    [CpuBudget(16, 40, 16, 10, 20, 4, 20, 4, "BorrowPairOtherLive")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "BorrowPairMerge")]
    public void AdjacentConstantsFromUnsignedBorrow(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string alternate = "method:pair:BB1";
        var a = new M68kAssembler();
        int high = shape switch
        {
            "BorrowPairZero" => 1,
            "BorrowPairNegative" => -7,
            "BorrowPairMinimum" => -255,
            "BorrowPairMaximum" => 255,
            "BorrowPairCarry" or "BorrowPairClear" or "BorrowPairHigher" or "BorrowPairLowerSame"
                or "BorrowPairRead" or "BorrowPairQuick" or "BorrowPairIndex" or "BorrowPairMerge" => 9,
            "BorrowPairRange" => 257,
            "BorrowPairOdd" => 130,
            _ => 129
        };
        bool swap = shape is "BorrowPairHigher" or "BorrowPairLowerSame" or "BorrowPairReverseMask"
            or "BorrowPairOtherLive" or "BorrowPairReadHigher";
        bool reverse = shape is "BorrowPairClear" or "BorrowPairLowerSame";
        int low = high - (shape == "BorrowPairNonAdjacent" ? 3 : 1);
        bool mask = shape is "BorrowPairMask" or "BorrowPairReverseMask";
        if (mask) { low = 0; high = -1; }
        int dead = shape is "BorrowPairLive" or "BorrowPairOtherLive" or "BorrowPairMerge" ? 0 : 2;
        var flags = shape == "BorrowPairFlags" ? M68kConditionCodeSet.All :
            shape == "BorrowPairReturnFlags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        if (shape == "BorrowPairQuick") a.EmitWord(0x7203);
        if (shape == "BorrowPairCompareOverride")
            a.SetInstructionEffects(a.Offset, new(3, 0, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        if (shape is "BorrowPairRead" or "BorrowPairReadHigher") EmitSequence(a, "B0B83040");
        else a.EmitWord(shape is "BorrowPairIndex" or "BorrowPairLive" ? (ushort)0xB280 : (ushort)0xB081);
        if (shape == "BorrowPairEntry") a.Mark("public:branch");
        a.EmitBranch(shape switch
        {
            "BorrowPairSigned" => M68kCondition.LessThan,
            "BorrowPairConditional" => M68kCondition.Equal,
            _ when swap => reverse ? M68kCondition.LowerOrSame : M68kCondition.Higher,
            _ => reverse ? M68kCondition.CarryClear : M68kCondition.CarrySet
        }, alternate);
        EmitConstant(reverse ? high : low);
        a.SetInstructionEffects(a.Offset, new((ushort)(255 & ~dead), 0, 127, 128, flags,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.Mark(alternate);
        if (shape == "BorrowPairExternal") a.Mark("public:alternate");
        EmitConstant(reverse ? low : high);
        bool fold = mask || shape is "BorrowPairCarry" or "BorrowPairClear" or "BorrowPairHigher" or
            "BorrowPairLowerSame" or "BorrowPairZero" or "BorrowPairNegative" or "BorrowPairMinimum" or
            "BorrowPairMaximum" or "BorrowPairIndex" or "BorrowPairRead" or "BorrowPairQuick" or "BorrowPairMerge";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            keepLiteral: !fold && (target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 ||
                shape is "BorrowPairFlags" or "BorrowPairRange"), deadData: dead);
        if (fold)
            Assert.Equal(mask ? 0x9180 : 0xD140, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(result.Length - 4)));
        else
        {
            // Constant synthesis may still shrink either return arm.
            // Keep the conditional branch if no borrow is available.
            int jump = shape == "BorrowPairReadHigher" ? 4 : 2;
            Assert.Equal(0x60, result[jump] & 0xF0);
        }

        void EmitConstant(int value)
        {
            if (value is >= -128 and <= 127) a.EmitWord((ushort)(0x7000 | (value & 255)));
            else
            {
                a.EmitWord(0x203C);
                a.EmitWord((ushort)(value >> 16));
                a.EmitWord((ushort)value);
            }
        }
    }

    [Theory]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackWord")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "ConsumeStackLong")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "ConsumeStackAddress")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackSigned")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackAddByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackAddWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackAddLong")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackSubByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackSubWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackSubLong")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackCmpByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackCmpWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackCmpLong")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackOrLong")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackAndLong")]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "ConsumeStackReleaseEntry")]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "ConsumeStackReadOverride")]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "ConsumeStackStepOverride")]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "ConsumeStackWrongSize")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "ConsumeStackOtherSize")]
    [CpuBudget(10, 56, 10, 11, 10, 5, 10, 5, "ConsumeStackDestination")]
    [CpuBudget(12, 60, 12, 12, 12, 6, 12, 6, "ConsumeStackEarly")]
    [CpuBudget(12, 58, 12, 12, 12, 5, 12, 5, "ConsumeStackIndexed")]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "ConsumeStackReturn")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "ConsumeStackWithAnchor")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackOrByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackOrWord")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackAndByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackAndWord")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackTestByte")]
    [CpuBudget(6, 32, 6, 9, 6, 3, 6, 3, "ConsumeStackTestWord")]
    [CpuBudget(8, 44, 8, 10, 8, 4, 8, 4, "ConsumeStackTestLong")]
    [CpuBudget(6, 34, 6, 9, 6, 3, 6, 3, "ConsumeStackCmpAddrWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackCmpAddrLong")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "ConsumeStackAddAddrWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackAddAddrLong")]
    [CpuBudget(6, 36, 6, 9, 6, 3, 6, 3, "ConsumeStackSubAddrWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ConsumeStackSubAddrLong")]
    [CpuBudget(10, 54, 10, 11, 10, 5, 10, 5, "ConsumeStackCmpStackLong")]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "ConsumeStackCmpStackWord")]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "ConsumeStackOtherTest")]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "ConsumeStackOtherLogic")]
    [CpuBudget(10, 52, 10, 11, 10, 5, 10, 5, "ConsumeStackOtherAddr")]
    public void PostincrementPopsTheRightStackWidth(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        int read = shape switch
        {
            "ConsumeStackByte" => 0x1617, "ConsumeStackWord" or "ConsumeStackWrongSize" => 0x3617,
            "ConsumeStackAddress" => 0x2257, "ConsumeStackSigned" => 0x3257,
            "ConsumeStackAddByte" => 0xD617, "ConsumeStackAddWord" => 0xD657, "ConsumeStackAddLong" => 0xD697,
            "ConsumeStackSubByte" => 0x9617, "ConsumeStackSubWord" => 0x9657, "ConsumeStackSubLong" => 0x9697,
            "ConsumeStackCmpByte" => 0xB617, "ConsumeStackCmpWord" => 0xB657, "ConsumeStackCmpLong" => 0xB697,
            "ConsumeStackOrLong" => 0x8697, "ConsumeStackAndLong" => 0xC697,
            "ConsumeStackOrByte" => 0x8617,
            "ConsumeStackOrWord" => 0x8657,
            "ConsumeStackAndByte" => 0xC617,
            "ConsumeStackAndWord" => 0xC657,
            "ConsumeStackTestByte" => 0x4A17,
            "ConsumeStackTestWord" => 0x4A57,
            "ConsumeStackTestLong" => 0x4A97,
            "ConsumeStackCmpAddrWord" => 0xB2D7,
            "ConsumeStackCmpAddrLong" => 0xB3D7,
            "ConsumeStackAddAddrWord" => 0xD2D7,
            "ConsumeStackAddAddrLong" => 0xD3D7,
            "ConsumeStackSubAddrWord" => 0x92D7,
            "ConsumeStackSubAddrLong" => 0x93D7,
            "ConsumeStackCmpStackLong" => 0xBFD7,
            "ConsumeStackCmpStackWord" => 0xBED7,
            "ConsumeStackOtherTest" => 0x4A17,
            "ConsumeStackOtherLogic" => 0xC057,
            "ConsumeStackOtherAddr" => 0xD2D7,
            "ConsumeStackDestination" => 0x2E57, "ConsumeStackIndexed" => 0x2637,
            _ => 0x2617
        };
        bool small = shape.EndsWith("Byte", StringComparison.Ordinal) || shape.EndsWith("Word", StringComparison.Ordinal)
            || shape is "ConsumeStackSigned" or "ConsumeStackOtherSize";
        int step = small ? 2 : 4;
        var a = new M68kAssembler();
        a.EmitWord((ushort)(0x518F | step << 9));
        if (shape == "ConsumeStackDestination") a.EmitWord(0x2E8F); // Save the current SP itself.
        else a.EmitWord(0x3E80); // Set the high word from each sample.
        if (shape == "ConsumeStackReadOverride")
            a.SetInstructionEffects(a.Offset, new(0, 8, 128, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Stack, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)read);
        if (shape == "ConsumeStackIndexed") a.EmitWord(0x40FC); // -4(A7,D4.W)
        if (shape == "ConsumeStackEarly") a.EmitWord(0xDA80);
        if (shape == "ConsumeStackReleaseEntry") a.Mark("public:release");
        if (shape == "ConsumeStackWithAnchor") a.MarkAnalysisAnchor("method:stack:BB2:end");
        if (shape == "ConsumeStackReturn") a.MarkReturnAddress("method:stack:return");
        if (shape == "ConsumeStackStepOverride")
            a.SetInstructionEffects(a.Offset, new(0, 0, 128, 128, M68kConditionCodeSet.None, M68kConditionCodeSet.None,
                M68kMemorySet.None, M68kMemorySet.None, step, false, false));
        a.EmitWord((ushort)(0x508F | step << 9));
        bool fold = shape is not ("ConsumeStackReleaseEntry" or "ConsumeStackReadOverride" or "ConsumeStackStepOverride"
            or "ConsumeStackWrongSize" or "ConsumeStackOtherSize" or "ConsumeStackDestination"
            or "ConsumeStackEarly" or "ConsumeStackIndexed" or "ConsumeStackReturn" or "ConsumeStackCmpStackLong"
            or "ConsumeStackCmpStackWord" or "ConsumeStackOtherTest" or "ConsumeStackOtherLogic" or "ConsumeStackOtherAddr");
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold && !small);
        if (!fold && !small) return;
        int offset = small ? 2 : 4;
        if (small) Assert.Equal(0x3F00, BinaryPrimitives.ReadUInt16BigEndian(result)); // MOVE.W D0,-(A7)
        Assert.Equal(fold ? read | 8 : read, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(offset)));
        if (!fold)
        {
            Assert.Equal(0x548F, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(offset + 2)));
            return;
        }
        var pop = M68kInstructionDataflow.Analyze(a).Instructions.Single(op => op.Offset == offset);
        Assert.Equal(step, M68kInstructionDataflow.GetEffects(pop).StackDelta);
        if (shape == "ConsumeStackWithAnchor") Assert.Equal(6, a.AnalysisAnchors["method:stack:BB2:end"]);
    }

    [Theory]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumAdd")]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumSub")]
    [CpuBudget(20, 260, 20, 74, 20, 34, 20, 34, "DeltaAccumSum")]
    [CpuBudget(20, 260, 20, 74, 20, 34, 20, 34, "DeltaAccumLiveHigh")]
    [CpuBudget(20, 236, 20, 74, 18, 33, 18, 33, "DeltaAccumLiveLow")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumShared")]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumAddress")]
    [CpuBudget(18, 220, 18, 70, 16, 27, 16, 27, "DeltaAccumSeed")]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumOther")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumAlias")]
    [CpuBudget(20, 260, 20, 80, 20, 34, 20, 34, "DeltaAccumIncoming")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumFlags")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumExtend")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumOverride")]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumWordInput")]
    [CpuBudget(18, 216, 18, 68, 16, 27, 16, 27, "DeltaAccumZero")]
    [CpuBudget(20, 220, 20, 70, 20, 29, 20, 29, "DeltaAccumSkipped")]
    [CpuBudget(20, 236, 20, 74, 20, 34, 20, 34, "DeltaAccumCarryUsed")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumSpare")]
    [CpuBudget(20, 260, 20, 74, 18, 33, 18, 33, "DeltaAccumStride")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumBodyAlias")]
    [CpuBudget(18, 212, 18, 68, 18, 28, 18, 28, "DeltaAccumExitAlias")]
    [CpuBudget(18, 212, 18, 68, 16, 27, 16, 27, "DeltaAccumStack")]
    [CpuBudget(20, 236, 20, 74, 18, 33, 18, 33, "DeltaAccumNarrow")]
    public void AccumulateSignedBytesInTheReturnRegister(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:delta:BB1", end = "method:delta:BB2";
        var a = new M68kAssembler();
        int dst = shape == "DeltaAccumOther" ? 1 : 0;
        if (shape == "DeltaAccumStack") a.EmitWord(0x2F03);
        a.EmitWord(shape switch
        {
            "DeltaAccumSeed" => (ushort)0x2250,
            "DeltaAccumAddress" => (ushort)0x2248,
            "DeltaAccumStack" => (ushort)0x225F,
            "DeltaAccumZero" => (ushort)0x93C9,
            "DeltaAccumShared" => (ushort)0x2240,
            _ => (ushort)0x2243
        });
        if (shape == "DeltaAccumSkipped") a.EmitBranch(M68kCondition.Equal, end);
        a.EmitWord(0x7405);
        a.Mark(loop);
        if (shape == "DeltaAccumBodyAlias") a.Mark("public:bytes");
        a.EmitWord((ushort)((shape == "DeltaAccumWordInput" ? 0x3018 : 0x1018) | dst << 9));
        if (shape == "DeltaAccumIncoming") a.EmitBranch(M68kCondition.Equal, "method:delta:BB3");
        if (shape == "DeltaAccumOverride")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        a.EmitWord((ushort)(0x4880 | dst));
        if (shape == "DeltaAccumIncoming") a.Mark("method:delta:BB3");
        if (shape == "DeltaAccumAlias") a.Mark("public:delta");
        a.EmitWord((ushort)((shape == "DeltaAccumSub" ? 0x92C0 : 0xD2C0) | dst));
        if (shape == "DeltaAccumLiveHigh") a.EmitWord(0xDA80);
        if (shape == "DeltaAccumLiveLow") a.EmitWord(0xDA40);
        if (shape == "DeltaAccumNarrow") a.EmitWord(0xDA00);
        if (shape == "DeltaAccumSum") a.EmitWord(0xDA89);
        if (shape == "DeltaAccumStride") a.EmitWord(0x5288);
        if (shape == "DeltaAccumCarryUsed") a.EmitWord(0xDB06);
        a.EmitDbra(2, loop);
        a.Mark(end);
        if (shape == "DeltaAccumExitAlias") a.Mark("public:out");
        a.EmitWord((ushort)(0x2009 | dst << 9));
        var flags = shape == "DeltaAccumFlags" ? M68kConditionCodeSet.All :
            shape == "DeltaAccumExtend" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        bool fold = target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060 && shape is
            "DeltaAccumAdd" or "DeltaAccumSub" or "DeltaAccumSeed" or "DeltaAccumAddress" or "DeltaAccumZero"
            or "DeltaAccumStack" or "DeltaAccumOther" or "DeltaAccumLiveLow" or "DeltaAccumNarrow" or
            "DeltaAccumWordInput" or "DeltaAccumStride";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            deadBase: true, deadData: shape == "DeltaAccumSpare" ? 0 : 1 << (dst ^ 1),
            keepLiteral: !fold && shape != "DeltaAccumStack");
        // A separate push/pop fold also shortens the stack seed.
        Assert.Equal(fold, result.Contains((byte)0x49));
    }

    [Theory]
    [CpuBudget(18, 222, 18, 65, 18, 24, 18, 24, "ScanBaseLength")]
    [CpuBudget(18, 222, 18, 65, 18, 24, 18, 24, "ScanBaseSigned")]
    [CpuBudget(18, 222, 18, 65, 18, 24, 18, 24, "ScanBasePointer")]
    [CpuBudget(20, 160, 20, 44, 20, 17, 20, 17, "ScanBaseWord")]
    [CpuBudget(20, 138, 20, 32, 20, 13, 20, 13, "ScanBaseLong")]
    [CpuBudget(18, 90, 18, 19, 18, 9, 18, 9, "ScanBaseLongEmpty")]
    [CpuBudget(18, 84, 18, 19, 18, 9, 18, 9, "ScanBaseWordEmpty")]
    [CpuBudget(22, 166, 22, 45, 22, 18, 22, 18, "ScanBaseWordLogical")]
    [CpuBudget(22, 144, 22, 33, 22, 14, 22, 14, "ScanBaseLongLogical")]
    [CpuBudget(18, 222, 20, 66, 18, 24, 18, 24, "ScanBasePadded")]
    [CpuBudget(18, 222, 20, 66, 18, 24, 18, 24, "ScanBaseAlreadyPadded")]
    [CpuBudget(20, 160, 22, 45, 20, 17, 20, 17, "ScanBasePaddedWord")]
    [CpuBudget(22, 166, 24, 46, 22, 18, 22, 18, "ScanBasePaddedLogical")]
    [CpuBudget(20, 138, 22, 33, 20, 13, 20, 13, "ScanBasePaddedLong")]
    [CpuBudget(22, 164, 22, 45, 22, 18, 22, 18, "ScanBaseUnalignedWord")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseBasisLive")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseCursorLive")]
    [CpuBudget(22, 236, 22, 67, 22, 26, 22, 26, "ScanBaseIndexLive")]
    [CpuBudget(18, 222, 18, 65, 18, 24, 18, 24, "ScanBaseSame")]
    [CpuBudget(26, 256, 26, 72, 26, 26, 26, 26, "ScanBaseSeedIndex")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseAlias")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseTestEntry")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseFlags")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseCarry")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseOverride")]
    [CpuBudget(22, 70, 22, 14, 22, 6, 22, 6, "ScanBaseSkip")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseWrongStep")]
    [CpuBudget(22, 168, 22, 45, 22, 18, 22, 18, "ScanBaseWrongShift")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseWrongBase")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseWrongTest")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseWrongPointer")]
    [CpuBudget(20, 226, 20, 66, 20, 25, 20, 25, "ScanBaseAddressLive")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseReturn")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseTestAddress")]
    [CpuBudget(20, 228, 20, 66, 20, 25, 20, 25, "ScanBaseBackReturn")]
    [CpuBudget(26, 258, 26, 72, 26, 26, 26, 26, "ScanBaseOverwritten")]
    public void ScannedDistanceUsesOnlyDeadBases(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string loop = "method:scan:BB1", exit = "method:scan:BB2";
        var a = new M68kAssembler();
        int width = shape switch
        {
            "ScanBaseWord" or "ScanBaseWordEmpty" or "ScanBasePaddedWord" or "ScanBasePaddedLogical"
                or "ScanBaseWordLogical" or "ScanBaseWrongShift" or "ScanBaseUnalignedWord" => 2,
            "ScanBaseLong" or "ScanBaseLongEmpty" or "ScanBasePaddedLong" or "ScanBaseLongLogical" => 4,
            _ => 1
        };
        bool pointer = shape is "ScanBaseSame" or "ScanBasePointer" or "ScanBaseWord" or "ScanBaseLong" or "ScanBaseWordEmpty"
            or "ScanBaseLongEmpty" or "ScanBasePaddedWord" or "ScanBaseUnalignedWord" or "ScanBasePaddedLong"
            or "ScanBaseCursorLive" or "ScanBaseWrongStep" or "ScanBaseWrongShift" or "ScanBaseWrongPointer";
        bool aligned = shape.Contains("Padded", StringComparison.Ordinal) && target == M68kCpuTarget.M68020;
        // Put a full zero element at a known distance for each width.
        EmitSequence(a, shape is "ScanBaseLongEmpty" or "ScanBaseWordEmpty" ? "42A80000" : "42A80008");
        if (aligned || shape == "ScanBaseUnalignedWord") a.EmitWord(0x7C01);
        int basis = shape is "ScanBaseOverwritten" or "ScanBaseSame" ? 0 : 1;
        int result = shape == "ScanBaseSigned" ? 3 : 0;
        if (shape == "ScanBaseSkip") a.EmitBranch(M68kCondition.Equal, exit);
        if (shape is "ScanBaseSeedIndex" or "ScanBaseOverwritten")
        {
            EmitSequence(a, "7C0021480010");
            a.EmitWord((ushort)(0x2030 | basis << 9));
            a.EmitWord(0x6010);
        }
        else a.EmitWord((ushort)(0x2008 | basis << 9));
        if (shape == "ScanBaseAlias") a.Mark("public:base");
        a.EmitWord((ushort)(0x2240 | basis));
        if (aligned) a.RequestLongAlignment(loop);
        if (shape == "ScanBaseTestEntry") a.Mark("public:again");
        a.Mark(loop);
        if (shape == "ScanBaseOverride")
            a.SetInstructionEffects(a.Offset, new(0, 0, 2, 2, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        a.EmitWord(shape == "ScanBaseWrongTest" ? (ushort)0x4A18 :
            width == 1 ? (ushort)0x4A19 : width == 2 ? (ushort)0x4A59 : (ushort)0x4A99);
        if (shape == "ScanBaseBackReturn") a.MarkReturnAddress("method:scan:back");
        a.EmitBranch(M68kCondition.NotEqual, loop);
        a.Mark(exit);
        if (shape == "ScanBaseReturn") a.MarkReturnAddress("method:scan:return");
        if (shape == "ScanBaseTestAddress") a.Mark("public:finish");
        if (pointer)
        {
            a.EmitWord((ushort)(0x5189 | (shape == "ScanBaseWrongStep" ? 2 : width) << 9));
            a.EmitWord((ushort)(0x93C0 | basis));
            a.EmitWord(shape == "ScanBaseWrongPointer" ? (ushort)0x2008 : (ushort)0x2009);
            if (width > 1) a.EmitWord(width == 2 && shape != "ScanBaseWrongShift" ? (ushort)0xE280 : (ushort)0xE480);
        }
        else
        {
            a.EmitWord((ushort)(0x2009 | result << 9));
            a.EmitWord((ushort)(0x9080 | result << 9 | (shape == "ScanBaseWrongBase" ? 3 : basis)));
            if (width > 1) a.EmitWord(width == 2 ? (ushort)0xE288 : (ushort)0xE488);
            a.EmitWord((ushort)(0x5380 | result));
        }
        if (shape == "ScanBaseAlreadyPadded" || shape == "ScanBasePaddedLogical") a.ApplyRequestedAlignments();
        if (shape == "ScanBaseAddressLive") a.EmitWord(0x2A09);
        if (shape == "ScanBaseIndexLive") a.EmitWord(0xDA81);
        bool fold = shape is "ScanBaseLength" or "ScanBaseSigned" or "ScanBasePointer" or "ScanBaseWord"
            or "ScanBaseLong" or "ScanBaseLongEmpty" or "ScanBaseWordEmpty" or "ScanBaseSame" or "ScanBaseSeedIndex"
            or "ScanBasePadded" or "ScanBaseAlreadyPadded" or "ScanBasePaddedWord" or "ScanBasePaddedLong"
            or "ScanBaseUnalignedWord" or "ScanBaseAddressLive" || aligned && shape == "ScanBasePaddedLogical";
        var flags = shape == "ScanBaseFlags" ? M68kConditionCodeSet.All :
            shape == "ScanBaseCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            deadBase: pointer && shape != "ScanBaseCursorLive", keepLiteral: !fold && shape != "ScanBaseOverwritten",
            deadData: shape is "ScanBaseBasisLive" or "ScanBaseWrongBase" || basis == result ? 0 : 1 << basis);
        if (fold) Assert.Contains((byte)(0xD0 | result << 1), code);
        // A direct MOVEA can remove the base copy in this case, but
        // the subtraction must still use the overwritten destination.
        if (shape == "ScanBaseOverwritten") Assert.Equal(0x9080, BinaryPrimitives.ReadUInt16BigEndian(code.AsSpan(code.Length - 6)));
    }

    [Theory]
    [CpuBudget(28, 326, 28, 67, 28, 14, 28, 14, "WordDivResultThree")]
    [CpuBudget(28, 328, 28, 67, 28, 14, 28, 14, "WordDivResultSeven")]
    [CpuBudget(30, 182, 30, 42, 32, 10, 32, 10, "WordDivResultWord")]
    [CpuBudget(28, 178, 28, 41, 28, 10, 28, 10, "WordDivResultHigh")]
    [CpuBudget(28, 326, 28, 67, 28, 14, 28, 14, "WordDivResultWeak")]
    [CpuBudget(28, 326, 28, 67, 28, 14, 28, 14, "WordDivResultLabel")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultPublic")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultAnother")]
    [CpuBudget(34, 342, 34, 71, 34, 17, 34, 17, "WordDivResultOuter")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultCopied")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultGuard")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultExit")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultFlag")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultReturn")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultAlias")]
    [CpuBudget(30, 334, 30, 68, 30, 15, 30, 15, "WordDivResultSourceUse")]
    [CpuBudget(30, 330, 30, 68, 30, 15, 30, 15, "WordDivResultOverride")]
    [CpuBudget(30, 334, 30, 68, 30, 15, 30, 15, "WordDivResultExtra")]
    [CpuBudget(28, 308, 28, 65, 28, 14, 28, 14, "WordDivResultShared")]
    [CpuBudget(28, 326, 28, 67, 28, 14, 28, 14, "WordDivResultCarry")]
    public void ReassignQuotientAcrossTheHighWordShortcut(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string join = "generated:div_ready:17";
        var a = new M68kAssembler();
        string label = shape switch
        {
            "WordDivResultPublic" => "export:division",
            "WordDivResultAnother" => "generated:div_ready_other:17",
            "WordDivResultLabel" => "method:div:BB4",
            _ => join
        };
        bool outer = shape == "WordDivResultOuter";
        if (outer) EmitSequence(a, "720376004A80");
        if (shape == "WordDivResultWeak") a.EmitWord(0x7203);
        if (outer) a.EmitBranch(M68kCondition.Equal, label);
        if (shape == "WordDivResultCopied") a.EmitWord(0x2818);
        if (shape == "WordDivResultSourceUse") a.EmitWord(0xDA80);
        if (shape != "WordDivResultShared")
            a.EmitWord(shape == "WordDivResultCopied" ? (ushort)0x2004 : (ushort)0x2018);
        if (shape == "WordDivResultWord") EmitSequence(a, "223C0000FFFD");
        else if (shape != "WordDivResultWeak")
            a.EmitWord(shape == "WordDivResultSeven" ? (ushort)0x7207 :
                shape == "WordDivResultHigh" ? (ushort)0x72FF : (ushort)0x7203);
        EmitSequence(a, "48407600B041");
        if (shape == "WordDivResultGuard") a.Mark("public:guard");
        a.EmitBranch(M68kCondition.CarrySet, label);
        if (shape == "WordDivResultAlias") a.Mark("public:split");
        EmitSequence(a, "360086C148433003");
        a.Mark(label);
        if (shape == "WordDivResultReturn") a.MarkReturnAddress("method:division:return");
        if (shape == "WordDivResultOverride")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        EmitSequence(a, "484080C13600");
        if (shape == "WordDivResultExit") a.Mark("public:quotient");
        a.EmitWord(0x2003);
        if (shape == "WordDivResultExtra") a.EmitWord(0x5280);
        var flags = shape == "WordDivResultFlag" ? M68kConditionCodeSet.All :
            shape == "WordDivResultCarry" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None;
        bool fold = shape is "WordDivResultThree" or "WordDivResultSeven" or "WordDivResultWeak" or
            "WordDivResultWord" or "WordDivResultHigh" or "WordDivResultSourceUse" or "WordDivResultLabel"
            or "WordDivResultCopied" or "WordDivResultExtra" or "WordDivResultCarry";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, CcrMask(flags),
            deadData: 8, keepLiteral: !fold && !outer);
        // A repeated MOVEQ can disappear on the outer path. The
        // quotient copy still has to serve both incoming values.
        if (outer) Assert.Equal(0x2003, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(result.Length - 4)));
        if (fold) Assert.NotEqual(0x2003, BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(result.Length - 4)));
    }

    [Theory]
    [CpuBudget(8, 30, 8, 8, 8, 3, 8, 3, "ShortTailGuard")]
    public void ShortTailGuard(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string skip = "method:guard:BB0002", callee = "method:tail";
        var bus = new TraceBus();
        long prior = 0, peak = 0;
        int length = 0;
        for (int cc = 2; cc < 16; cc++)
        {
            var a = new M68kAssembler();
            a.EmitBranch((M68kCondition)cc, skip);
            a.Mark("method:guard:BB0001");
            a.Mark("method:guard:IL_0010");
            a.EmitJmp(callee, external: false);
            a.Mark(skip);
            a.EmitWord(0x4E75);
            a.Mark(callee);
            EmitSequence(a, "702A4E75");
            var symbols = new Dictionary<string, uint>();
            var code = a.Link(0x10000, symbols).Bytes;
            Assert.Equal(a.Link(0x10000, symbols).Bytes, code);
            Assert.Equal($"{0x60 + (cc ^ 1):X2}024E75702A4E75", Convert.ToHexString(code));
            var before = Convert.FromHexString($"{0x60 + cc:X2}0260024E75702A4E75");
            length = Math.Max(length, code.Length);
            for (ushort flags = 0; flags < 32; flags++)
            {
                var original = Execute(before, model, 128, flags, 7, bus);
                var result = Execute(code, model, 128, flags, 7, bus);
                Assert.Equal(original.Registers, result.Registers);
                Assert.Equal(original.Flags, result.Flags);
                Assert.True(result.Cycles <= original.Cycles);
                prior = Math.Max(prior, original.Cycles);
                peak = Math.Max(peak, result.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} {shape} {length} {peak} 10 {prior}");
        Assert.InRange(length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "AnchoredRtsIL")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "AnchoredRtsTwo")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "AnchoredRtsWord")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "AnchoredRtsJoin")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "AnchoredRtsOther")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "AnchoredRtsBlocks")]
    [CpuBudget(12, 44, 12, 10, 12, 5, 12, 5, "AnchoredRtsBlockBranch")]
    [CpuBudget(8, 30, 8, 8, 8, 3, 8, 3, "AnchoredRtsEarly")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsReturn")]
    [CpuBudget(12, 44, 12, 10, 12, 5, 12, 5, "AnchoredRtsBranch")]
    [CpuBudget(16, 48, 16, 11, 16, 5, 16, 5, "AnchoredRtsAddress")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsOverride")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsTaken")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsPublic")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsBadAnchor")]
    [CpuBudget(16, 48, 16, 11, 16, 5, 16, 5, "AnchoredRtsDisplaced")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "AnchoredRtsIndexed")]
    public void AdjacentReturnsWithIlMarkers(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string label = "method:returnPair:BB3", site = "method:returnPair:IL_0018";
        var a = new M68kAssembler();
        if (shape is "AnchoredRtsAddress" or "AnchoredRtsDisplaced")
        {
            a.EmitWord(0x227C);
            a.EmitAddress(shape == "AnchoredRtsAddress" ? site : label, addend: shape == "AnchoredRtsAddress" ? 0 : -2);
        }
        a.EmitWord(0x4A80);
        if (shape == "AnchoredRtsBranch") a.EmitBranch(M68kCondition.Minus, site);
        if (shape == "AnchoredRtsBlockBranch") a.EmitBranch(M68kCondition.Minus, "method:returnPair:BB2");
        a.EmitBranch(M68kCondition.Equal, label);
        if (shape != "AnchoredRtsEarly") a.EmitWord(shape == "AnchoredRtsWord" ? (ushort)0x5240 : (ushort)0x5280);
        a.Mark(site);
        if (shape == "AnchoredRtsPublic") a.Mark("entry:external");
        if (shape == "AnchoredRtsTwo") a.Mark("method:returnPair:IL_001A");
        if (shape is "AnchoredRtsOther" or "AnchoredRtsBlocks" or "AnchoredRtsBlockBranch") a.Mark("method:returnPair:BB2");
        if (shape == "AnchoredRtsBlocks") a.MarkAnalysisAnchor("method:returnPair:BB1:end");
        if (shape == "AnchoredRtsReturn") a.MarkReturnAddress("method:returnPair:return");
        if (shape == "AnchoredRtsIndexed") a.MarkAnalysisAnchor("other:BB2:end");
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128,
            shape == "AnchoredRtsOverride" ? M68kConditionCodeSet.None : M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.MarkAnalysisAnchor(shape == "AnchoredRtsBadAnchor" ? "unrelated" : "method:returnPair:BB2:end");
        a.Mark(label);
        if (shape == "AnchoredRtsTaken") a.Mark("public:exit");
        if (shape == "AnchoredRtsJoin") a.Mark("method:returnPair:IL_0025");
        bool fold = shape is "AnchoredRtsIL" or "AnchoredRtsTwo" or "AnchoredRtsWord" or "AnchoredRtsJoin" or
            "AnchoredRtsOther" or "AnchoredRtsBlocks";
        var result = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: !fold);
        if (fold)
        {
            Assert.Equal(result.Length - 2, a.Labels[site]);
            Assert.Equal(a.Labels[site], a.Labels[label]);
            Assert.Equal(a.Labels[site], a.AnalysisAnchors["method:returnPair:BB2:end"]);
            if (shape == "AnchoredRtsBlocks")
            {
                Assert.Equal(a.Labels[site], a.Labels["method:returnPair:BB2"]);
                Assert.Equal(a.Labels[site], a.AnalysisAnchors["method:returnPair:BB1:end"]);
            }
        }
    }

    [Theory]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegQ15")]
    [CpuBudget(10, 36, 6, 6, 8, 4, 8, 4, "ExtractRegQ15Byte")]
    [CpuBudget(8, 36, 6, 6, 8, 4, 8, 4, "ExtractRegLeft")]
    [CpuBudget(8, 48, 6, 6, 8, 4, 8, 4, "ExtractRegArithLeft")]
    [CpuBudget(6, 46, 6, 6, 6, 3, 6, 3, "ExtractRegShift9")]
    [CpuBudget(6, 58, 6, 6, 6, 3, 6, 3, "ExtractRegShift15")]
    [CpuBudget(6, 76, 6, 6, 6, 3, 6, 3, "ExtractRegShift24")]
    [CpuBudget(6, 32, 6, 6, 6, 3, 6, 3, "ExtractRegShift31")]
    [CpuBudget(6, 58, 6, 6, 6, 3, 6, 3, "ExtractRegUnsigned")]
    [CpuBudget(6, 90, 6, 6, 6, 3, 6, 3, "ExtractRegLogical31")]
    [CpuBudget(10, 52, 6, 6, 10, 3, 10, 3, "ExtractRegWordMask")]
    [CpuBudget(10, 54, 6, 6, 10, 3, 10, 3, "ExtractRegByteMask")]
    [CpuBudget(10, 56, 6, 6, 10, 3, 10, 3, "ExtractRegASRMask")]
    [CpuBudget(10, 42, 6, 6, 10, 3, 10, 3, "ExtractRegLowBit")]
    [CpuBudget(10, 44, 10, 10, 10, 3, 10, 3, "ExtractRegUpperMask")]
    [CpuBudget(8, 42, 8, 9, 8, 3, 8, 3, "ExtractRegWhole")]
    [CpuBudget(8, 34, 8, 12, 8, 4, 8, 4, "ExtractRegRotate")]
    [CpuBudget(8, 28, 8, 9, 8, 4, 8, 4, "ExtractRegWrongDest")]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegNegative")]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegOverflow")]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegZero")]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegCarry")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ExtractRegX")]
    [CpuBudget(6, 76, 6, 6, 6, 3, 6, 3, "ExtractRegSignedNegative")]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ExtractRegLogicalCarry")]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ExtractRegLogicalNegative")]
    [CpuBudget(6, 58, 6, 6, 6, 3, 6, 3, "ExtractRegLogicalZero")]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ExtractRegLogicalX")]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ExtractRegCountLive")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ExtractRegAlias")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "ExtractRegPastEnd")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ExtractRegPublic")]
    [CpuBudget(8, 32, 6, 6, 8, 4, 8, 4, "ExtractRegSite")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ExtractRegReturn")]
    [CpuBudget(10, 36, 10, 11, 10, 5, 10, 5, "ExtractRegAligned")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "ExtractRegOverride")]
    [CpuBudget(10, 40, 10, 11, 10, 5, 10, 5, "ExtractRegConditional")]
    [CpuBudget(6, 58, 6, 8, 6, 3, 6, 3, "ExtractRegShared")]
    [CpuBudget(10, 54, 10, 10, 10, 3, 10, 3, "ExtractRegMaskSign")]
    [CpuBudget(10, 54, 6, 6, 10, 3, 10, 3, "ExtractRegMaskCarry")]
    [CpuBudget(10, 56, 10, 10, 10, 3, 10, 3, "ExtractRegMaskExtend")]
    public void ExtractImmediateRegisterFields(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        string body = shape switch
        {
            "ExtractRegQ15Byte" => target == M68kCpuTarget.M68000 ? "D0804840488048C0" : "D080484049C0",
            "ExtractRegLeft" => "E588484048C0", // LSL.L #2
            "ExtractRegArithLeft" => "E180484048C0", // ASL.L #8
            "ExtractRegShift9" => "7209E2A0",
            "ExtractRegShift15" => "720FE2A0",
            "ExtractRegShift24" or "ExtractRegSignedNegative" => "7218E2A0",
            "ExtractRegShift31" => "721FE2A0",
            "ExtractRegUnsigned" or "ExtractRegLogicalZero" or "ExtractRegLogicalNegative" or
                "ExtractRegLogicalCarry" or "ExtractRegLogicalX" or "ExtractRegCountLive" => "720FE2A8",
            "ExtractRegLogical31" => "721FE2A8",
            "ExtractRegShared" => "700FE0A8",
            "ExtractRegPastEnd" => "7220E2A8",
            "ExtractRegByteMask" or "ExtractRegMaskSign" or "ExtractRegMaskCarry" or "ExtractRegMaskExtend" => "E0880280000000FF",
            "ExtractRegWordMask" => "EC8802800000FFFF",
            "ExtractRegASRMask" => "E080028000000FFF",
            "ExtractRegLowBit" => "E488028000000001",
            "ExtractRegUpperMask" => "E48802800000F000",
            "ExtractRegWhole" => "E48802807FFFFFFF",
            "ExtractRegRotate" => "E398484048C0",
            "ExtractRegWrongDest" => "D080484148C0",
            "ExtractRegAlias" => "D081484048C0",
            _ => "D080484048C0"
        };
        const string middle = "method:extract:BB3";
        if (shape == "ExtractRegConditional") a.EmitBranch(M68kCondition.Equal, middle);
        EmitSequence(a, body[..4]);
        if (shape == "ExtractRegPublic") a.Mark("public:middle");
        if (shape == "ExtractRegSite") a.Mark("method:extract:IL_1234");
        if (shape == "ExtractRegReturn") a.MarkReturnAddress("method:extract:return");
        if (shape is "ExtractRegConditional" or "ExtractRegAligned") a.Mark(middle);
        if (shape == "ExtractRegAligned") a.RequestLongAlignment(middle);
        if (shape == "ExtractRegOverride")
            a.SetInstructionEffects(a.Offset, new(1, 1, 0, 0, M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.None, M68kMemorySet.None, 0, true, false));
        EmitSequence(a, body[4..]);
        var flags = shape switch
        {
            "ExtractRegX" or "ExtractRegMaskExtend" or "ExtractRegLogicalX" => M68kConditionCodeSet.Extend,
            "ExtractRegNegative" or "ExtractRegSignedNegative" or "ExtractRegMaskSign" or "ExtractRegLogicalNegative" =>
                M68kConditionCodeSet.Negative,
            "ExtractRegCarry" or "ExtractRegMaskCarry" or "ExtractRegLogicalCarry" => M68kConditionCodeSet.Carry,
            "ExtractRegZero" or "ExtractRegLogicalZero" => M68kConditionCodeSet.Zero,
            "ExtractRegOverflow" => M68kConditionCodeSet.Overflow,
            _ => M68kConditionCodeSet.None
        };
        bool count = body.StartsWith("72", StringComparison.Ordinal) && shape != "ExtractRegCountLive";
        bool fold = target == M68kCpuTarget.M68020 && shape is
            "ExtractRegQ15" or "ExtractRegQ15Byte" or "ExtractRegLeft" or "ExtractRegArithLeft" or "ExtractRegShift9"
            or "ExtractRegShift15" or "ExtractRegShift24" or "ExtractRegShift31" or "ExtractRegUnsigned"
            or "ExtractRegLogical31" or "ExtractRegWordMask" or "ExtractRegByteMask" or "ExtractRegASRMask"
            or "ExtractRegLowBit" or "ExtractRegNegative" or "ExtractRegOverflow" or "ExtractRegZero"
            or "ExtractRegCarry" or "ExtractRegSignedNegative" or "ExtractRegLogicalZero" or "ExtractRegSite" or "ExtractRegMaskCarry";
        // A 68000 can still narrow a shift, and clearing just bit 31
        // selects BCLR independently of register field extraction.
        bool narrow = target == M68kCpuTarget.M68000 && shape is "ExtractRegWrongDest" or "ExtractRegByteMask"
            or "ExtractRegMaskSign" or "ExtractRegMaskCarry" or "ExtractRegLowBit" or "ExtractRegShift31";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, count, flags, CcrMask(flags),
            sameSize: fold && count || narrow, keepLiteral: !fold && !narrow && shape is not ("ExtractRegWhole" or "ExtractRegPastEnd"));
        if (shape == "ExtractRegPastEnd") Assert.Equal("70004E75", Convert.ToHexString(code));
        if (narrow && shape == "ExtractRegShift31") Assert.Equal("D08091804E75", Convert.ToHexString(code));
        if (!fold)
        {
            Assert.DoesNotContain(M68kInstructionDataflow.Analyze(a).Instructions, op => (op.Opcode & 0xFDF8) == 0xE9C0);
            return;
        }
        bool signed = !body.Contains("0280", StringComparison.Ordinal) && !body.EndsWith("E2A8", StringComparison.Ordinal);
        Assert.Equal(signed ? 0xEBC0 : 0xE9C0, BinaryPrimitives.ReadUInt16BigEndian(code));
        Assert.Equal(6, code.Length);
        if (shape == "ExtractRegQ15") Assert.Contains("bfexts\td0{1:16},d0", a.RenderAssembly(target));
        if (shape == "ExtractRegUnsigned") Assert.Contains("bfextu\td0{0:17},d0", a.RenderAssembly(target));
    }

    [Theory]
    [InlineData(0xE9C0, 0x3008, 0, 3, "bfextu\td0{0:8},d3")]
    [InlineData(0xEBC5, 0x7750, 5, 7, "bfexts\td5{29:16},d7")]
    [InlineData(0xEBC7, 0x0000, 7, 0, "bfexts\td7{0:32},d0")]
    public void DecodeStaticField(int opcode, int extension, int src, int dst, string assembly)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)opcode);
        a.EmitWord((ushort)extension);
        a.EmitWord(0x4E75);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(2, code.Count);
        Assert.True(code[0].IsDecoded);
        Assert.Equal(4, code[0].Length);
        var effects = M68kInstructionDataflow.GetEffects(code[0]);
        Assert.Equal(1 << src, effects.UsesData);
        Assert.Equal(1 << dst, effects.DefinesData);
        Assert.Equal(M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend, effects.WritesConditions);
        Assert.Equal(M68kConditionCodeSet.None, effects.ReadsConditions);
        Assert.Equal(M68kMemorySet.None, effects.ReadsMemory | effects.WritesMemory);
        Assert.Contains(assembly, a.RenderAssembly(M68kCpuTarget.M68020));
    }

    [Theory]
    [InlineData(0xEBC0, -1)]
    [InlineData(0xEBC1, 0x8000)]
    [InlineData(0xEBC1, 0x0800)]
    [InlineData(0xE9C3, 0x0028)] // Reserved bit in register width
    [InlineData(0xECC0, 0x1001)] // BFCLR cannot encode a second destination
    [InlineData(0xEBD0, 0x1008)]
    public void LeaveInvalidOrTruncatedFieldUndecoded(int opcode, int extension)
    {
        var a = new M68kAssembler();
        a.EmitWord((ushort)opcode);
        if (extension >= 0) a.EmitWord((ushort)extension);
        Assert.False(M68kInstructionDataflow.Analyze(a).Instructions[0].IsDecoded);
    }
}
