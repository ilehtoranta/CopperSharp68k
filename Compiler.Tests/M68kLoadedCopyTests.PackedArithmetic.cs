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
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, "ByteJoinReg", "E149484142418081")]
    [CpuBudget(8, 56, 8, 12, 8, 4, 8, 4, "ByteJoinLoad", "2211E149484142418081")]
    [CpuBudget(8, 56, 8, 12, 8, 4, 8, 4, "ByteJoinTriple", "2211E189E189E1898081")]
    [CpuBudget(10, 60, 10, 13, 10, 5, 10, 5, "ByteJoinSource", "2211E189E189E1898280")]
    [CpuBudget(10, 68, 10, 14, 10, 5, 10, 5, "ByteJoinStore", "2211E189E189E18982802081")]
    [CpuBudget(10, 68, 10, 14, 10, 5, 10, 5, "ByteJoinAlias", "2210E1494841424182802081")]
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, "ByteJoinCount", "7618E7A98081")]
    [CpuBudget(8, 56, 8, 11, 8, 4, 8, 4, "ByteJoinCountStore", "7618E7A982802081")]
    [CpuBudget(8, 56, 8, 12, 8, 4, 8, 4, "ByteJoinExclusive", "2211E14948414241B380")]
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, "ByteJoinAdd", "E14948414241D081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinCarry", "E149484142418081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinExtend", "E149484142418081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinLive", "E149484142418081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinIndependent", "E149484142418081")]
    [CpuBudget(12, 60, 12, 15, 12, 6, 12, 6, "ByteJoinShift", "E349484142418081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinInput", "E148484042408081")]
    [CpuBudget(12, 78, 12, 15, 12, 6, 12, 6, "ByteJoinArithmetic", "E149484142419081")]
    [CpuBudget(10, 108, 10, 13, 10, 5, 10, 5, "ByteJoinCountLive", "7618E7A98081")]
    [CpuBudget(10, 60, 10, 13, 10, 5, 10, 5, "ByteJoinCopyCarry", "2211E149484142418280")]
    [CpuBudget(6, 44, 6, 9, 6, 3, 6, 3, "ByteJoinStage", "2202E149484142418081")]
    [CpuBudget(8, 48, 8, 10, 8, 4, 8, 4, "ByteJoinStageSource", "2202E189E189E1898280")]
    [CpuBudget(14, 82, 14, 16, 14, 7, 14, 7, "ByteJoinStageAlias", "2200E149484142418081")]
    [CpuBudget(8, 48, 8, 10, 8, 3, 8, 3, "ByteJoinLiteral", "00802D000000")]
    [CpuBudget(8, 48, 8, 10, 8, 3, 8, 3, "ByteJoinLiteralAdd", "068080000000")]
    [CpuBudget(8, 48, 8, 10, 8, 3, 8, 3, "ByteJoinLiteralXor", "0A80FE000000")]
    [CpuBudget(10, 56, 10, 10, 10, 3, 10, 3, "ByteJoinLiteralExtend", "00802D000000")]
    [CpuBudget(10, 56, 10, 10, 10, 3, 10, 3, "ByteJoinLiteralCarry", "00802D000000")]
    [CpuBudget(10, 56, 10, 10, 10, 3, 10, 3, "ByteJoinLiteralOverlap", "00802D000100")]
    [CpuBudget(10, 56, 10, 10, 10, 3, 10, 3, "ByteJoinLiteralEntry", "00802D000000")]
    public void RotateAfterInsertingTheIncomingByte(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, string operand)
    {
        var a = new M68kAssembler();
        a.EmitWord(0xE088); // LSR.L #8,D0
        if (shape is "ByteJoinIndependent" or "ByteJoinLiteralEntry") a.Mark("entry:transfer");
        EmitSequence(a, operand);
        bool copied = shape is "ByteJoinSource" or "ByteJoinStageSource" or "ByteJoinCopyCarry";
        bool stored = shape is "ByteJoinStore" or "ByteJoinAlias" or "ByteJoinCountStore";
        bool literal = shape is "ByteJoinCarry" or "ByteJoinExtend" or "ByteJoinLive" or
            "ByteJoinIndependent" or "ByteJoinShift" or "ByteJoinInput" or "ByteJoinArithmetic" or "ByteJoinCountLive" or
            "ByteJoinStageAlias" or "ByteJoinLiteralExtend" or "ByteJoinLiteralCarry" or
            "ByteJoinLiteralOverlap" or "ByteJoinLiteralEntry";
        var flags = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Overflow;
        if (shape is "ByteJoinCarry" or "ByteJoinCopyCarry" or "ByteJoinLiteralCarry" || stored) flags |= M68kConditionCodeSet.Carry;
        if (shape is "ByteJoinExtend" or "ByteJoinLiteralExtend") flags |= M68kConditionCodeSet.Extend;
        int dead = stored ? 3 : copied ? 1 : shape == "ByteJoinLive" ? 0 : 2;
        if (shape is "ByteJoinCount" or "ByteJoinCountStore") dead |= 8;
        int mask = 14 | ((flags & M68kConditionCodeSet.Carry) != 0 ? 1 : 0) |
            ((flags & M68kConditionCodeSet.Extend) != 0 ? 16 : 0);
        bool doubled = shape == "ByteJoinShift" && target == M68kCpuTarget.M68000;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, flags, mask,
            keepLiteral: literal && !doubled, sameSize: doubled, deadData: dead);
        if (!literal) Assert.Contains("E098", Convert.ToHexString(code));
        if (shape == "ByteJoinLiteral") Assert.Equal("103C002DE0984E75", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(64, 262, 20, 55, 20, 9, 20, 9, "DecimalPair")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalDivisor")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalScratch")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalExtend")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalEntry")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalCorrectionEntry")]
    [CpuBudget(64, 264, 64, 73, 64, 31, 64, 31, "DecimalShift")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalThreshold")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalMultiplier")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalSignedTest")]
    [CpuBudget(64, 262, 64, 73, 64, 31, 64, 31, "DecimalAdjust")]
    [CpuBudget(62, 238, 62, 69, 62, 28, 62, 28, "DecimalDifferentExit")]
    public void DecimalPairRequiresAnExactUnsignedCorrection(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string start = "method:digits:BB2", join = "method:digits:BB1", end = "method:digits:BB3";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, start);
        a.Mark(join);
        a.EmitWord(0x2A04); // observe the quotient on this edge
        a.EmitBranch(M68kCondition.True, end);
        a.Mark(start);
        EmitSequence(a, "2800E28C2400E48AD8822404");
        if (shape == "DecimalEntry") a.Mark("entry:estimate");
        a.EmitWord(shape == "DecimalShift" ? (ushort)0xEA8A : (ushort)0xE88A);
        EmitSequence(a, "D8822404E08AD882240442424842D882E68C2404");
        if (target == M68kCpuTarget.M68000)
            EmitSequence(a, "E58AD484D482"); // 2 * (4 * q + q)
        else
            EmitSequence(a, shape == "DecimalMultiplier" ? "720B4C012800" : "720A4C012800");
        EmitSequence(a, shape == "DecimalThreshold" ? "90827409B082" : "9082740AB082");
        a.EmitBranch(shape == "DecimalSignedTest" ? M68kCondition.LessThan : M68kCondition.CarrySet, join);
        if (shape == "DecimalCorrectionEntry") a.Mark("entry:correct");
        EmitSequence(a, shape == "DecimalAdjust" ? "54849082" : "52849082");
        a.EmitBranch(M68kCondition.True, shape == "DecimalDifferentExit" ? end : join);
        a.Mark(end);
        a.EmitWord(0x2C00); // observe the remainder
        int dead = shape == "DecimalDivisor" ? 4 : shape == "DecimalScratch" ? 2 : 6;
        bool extend = shape == "DecimalExtend";
        uint[] values = [.. Enumerable.Range(4, 28).Select(n => (uint)n),
            99, 100, 101, 999, 1000, 1001, 65535, 65536, 65537, 999999999, 1000000000,
            0x7FFFFFFE, 0x80000001, 4294967289, 4294967290, 4294967291, 4294967294];
        bool word = target == M68kCpuTarget.M68000;
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            extend ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, extend ? 16 : 0,
            sameSize: word, keepLiteral: !word && shape != "DecimalPair", deadData: dead, extra: values);
        bool paired = shape == "DecimalPair";
        string hex = Convert.ToHexString(code);
        if (word) Assert.Contains("2800E28C2404E28A", hex);
        Assert.Equal(paired && !word, hex.Contains("4C414000"));
        if (!paired) return;
        var bus = new TraceBus();
        foreach (uint value in values.Append(0u).Append(uint.MaxValue))
        {
            var result = Execute(code, model, 128, 0, value, bus);
            Assert.Equal(value / 10, result.Registers[4]);
            Assert.Equal(value % 10, result.Registers[0]);
        }
    }

    [Theory]
    [CpuBudget(36, 984, 18, 445, 18, 53, 18, 53, "QuotientSeedInitial")]
    [CpuBudget(38, 992, 22, 456, 22, 64, 22, 64, "QuotientSeedUseDividend")]
    [CpuBudget(38, 992, 22, 456, 22, 64, 22, 64, "QuotientSeedUseRemainder")]
    [CpuBudget(36, 424, 20, 95, 20, 15, 20, 15, "QuotientSeedOverwritten")]
    [CpuBudget(36, 984, 20, 455, 20, 63, 20, 63, "QuotientSeedName")]
    [CpuBudget(36, 984, 20, 455, 20, 63, 20, 63, "QuotientSeedNameBack")]
    [CpuBudget(36, 422, 20, 95, 20, 15, 20, 15, "QuotientSeedOtherSource")]
    [CpuBudget(36, 984, 20, 485, 20, 63, 20, 63, "QuotientSeedSigned")]
    [CpuBudget(36, 426, 20, 95, 20, 15, 20, 15, "QuotientSeedNegativeLiteral")]
    [CpuBudget(36, 966, 18, 93, 18, 13, 18, 13, "QuotientSeedFromArgument")]
    [CpuBudget(38, 1024, 22, 465, 22, 73, 22, 73, "QuotientSeedReadFirst")]
    [CpuBudget(36, 984, 20, 455, 20, 63, 20, 63, "QuotientSeedEntry")]
    public void StartRepeatedDivisionInTheQuotientRegister(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        const string header = "method:split:BB1";
        var a = new M68kAssembler();
        bool word = target == M68kCpuTarget.M68000;
        if (word) EmitSequence(a, "02800000FFFF");
        if (word && shape == "QuotientSeedFromArgument") a.EmitWord(0x720B);
        a.EmitWord(0x2C00); // MOVE.L D0,D6
        if (shape == "QuotientSeedUseDividend") a.EmitWord(0xDA84);
        if (shape == "QuotientSeedUseRemainder") a.EmitWord(0xDA86);
        if (shape == "QuotientSeedOverwritten") a.EmitWord(0x7C17);
        if (shape == "QuotientSeedEntry") a.Mark("entry:before");
        a.EmitWord(0x7600);
        a.Mark(header);
        if (shape == "QuotientSeedName") a.Mark("entry:head");
        a.EmitWord(0x2806); // MOVE.L D6,D4
        if (shape == "QuotientSeedReadFirst") a.EmitWord(0xDA86);
        if (shape != "QuotientSeedFromArgument")
            a.EmitWord(shape == "QuotientSeedNegativeLiteral" ? (ushort)0x72F6 : (ushort)0x720A);
        // DIVU.W packs the remainder above the quotient. Use a word-sized
        // input on the 68000, and split both results explicitly.
        if (word)
            EmitSequence(a, "88C12C04484602860000FFFF02840000FFFF");
        else
            EmitSequence(a, shape == "QuotientSeedSigned" ? "4C414806" : "4C414006");
        a.EmitWord(0xD686); // ADD.L D6,D3
        a.EmitWord(shape == "QuotientSeedOtherSource" ? (ushort)0x2A04 : (ushort)0x2C04);
        if (shape == "QuotientSeedNameBack") a.Mark("entry:back");
        a.EmitBranch(M68kCondition.NotEqual, header);
        bool literal = !word && shape is not ("QuotientSeedInitial" or "QuotientSeedOverwritten");
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: literal);
        string hex = Convert.ToHexString(code);
        if (word) Assert.Contains("88C12C044246484602840000FFFF", hex);
        else if (shape == "QuotientSeedOverwritten") Assert.StartsWith("7C1776002806", hex);
        else if (!literal) Assert.StartsWith("28007600720A4C414006", hex);
    }
}
