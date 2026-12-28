/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;
using Xunit.Abstractions;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kWideArithmeticTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAnIntegerConversionProvesTheUpperHalfIsZero(bool floatingPoint)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var function = new M68kMachineFunction("wide-conversion", 0);
            var block = new M68kMachineBlock(0, 0);
            function.Blocks.Add(block);
            int Pair(M68kRegister? register = null) =>
                function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
                    register is { } fixedReg ? M68kRegisterSet.From(fixedReg) : M68kRegisterSet.DataPairStarts, register).Id;
            int input = function.CreateValue(floatingPoint ? CilStackValueKind.Float32 : CilStackValueKind.Int32,
                M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
            int value = Pair(), fixedInput = Pair(M68kRegister.D0), shifted = Pair(M68kRegister.D0);
            int upper = Pair(), reduced = Pair();
            int result = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
                M68kRegisterSet.Data).Id;
            var code = block.Instructions;
            code.Add(function.CreateInstruction(Op.Argument, 0, definitions: [input], argumentIndex: 0));
            code.Add(function.CreateInstruction(Op.Convert, 1, [input], [value],
                sourceInstruction: new CilInstruction(1, OpCodes.Conv_U8, null, 2)));
            code.Add(function.CreateInstruction(Op.Copy, 2, [value], [fixedInput]));
            code.Add(function.CreateInstruction(Op.Shift, 3, [fixedInput], [shifted], immediate: 32,
                sourceInstruction: new CilInstruction(3, OpCodes.Shr_Un, null, 4)));
            code.Add(function.CreateInstruction(Op.Copy, 4, [shifted], [upper]));
            code.Add(function.CreateInstruction(Op.Xor, 5, [value, upper], [reduced],
                sourceInstruction: new CilInstruction(5, OpCodes.Xor, null, 6)));
            code.Add(function.CreateInstruction(Op.Convert, 6, [reduced], [result],
                sourceInstruction: new CilInstruction(6, OpCodes.Conv_I4, null, 7)));
            code.Add(function.CreateInstruction(Op.Return, 7, [result]));

            // The input can occupy just four bytes and still represent 2^32.
            Assert.NotNull(M68kMachineOptimizer.SelectWideArithmetic(function, target));
            Assert.Equal(floatingPoint, code.Any(i => i.Operation == Op.ReducePair));
        }
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("checked-unsigned")]
    [InlineData("may-throw")]
    [InlineData("memory")]
    [InlineData("flags")]
    [InlineData("byref-owner")]
    public void PreserveObservableWideOperations(string reason)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var function = new M68kMachineFunction("wide-product", 0);
            var block = new M68kMachineBlock(0, 0);
            function.Blocks.Add(block);
            int Pair(M68kRegister? register = null) =>
                function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
                    register is { } fixedReg ? M68kRegisterSet.From(fixedReg) : M68kRegisterSet.DataPairStarts, register).Id;
            int a = Pair(), b = Pair(), x = Pair(M68kRegister.D0), y = Pair(M68kRegister.D2);
            int product = Pair(M68kRegister.D0);
            int low = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
                M68kRegisterSet.Data).Id;
            var opcode = reason switch
            {
                "checked" => OpCodes.Mul_Ovf,
                "checked-unsigned" => OpCodes.Mul_Ovf_Un,
                _ => OpCodes.Mul
            };
            var code = block.Instructions;
            code.Add(function.CreateInstruction(Op.Argument, 0, definitions: [a], argumentIndex: 0));
            code.Add(function.CreateInstruction(Op.Argument, 1, definitions: [b], argumentIndex: 1));
            code.Add(function.CreateInstruction(Op.Copy, 2, [a], [x]));
            code.Add(function.CreateInstruction(Op.Copy, 3, [b], [y]));
            code.Add(function.CreateInstruction(Op.Multiply, 4, [x, y], [product],
                memoryEffect: reason == "memory" ? M68kMachineMemoryEffect.Read : M68kMachineMemoryEffect.None,
                mayThrow: reason == "may-throw", producesConditionCodes: reason == "flags",
                transportsManagedByrefOwner: reason == "byref-owner",
                sourceInstruction: new CilInstruction(4, opcode, null, 5)));
            code.Add(function.CreateInstruction(Op.Convert, 5, [product], [low],
                sourceInstruction: new CilInstruction(5, OpCodes.Conv_I4, null, 6)));
            code.Add(function.CreateInstruction(Op.Return, 6, [low]));

            Assert.Null(M68kMachineOptimizer.SelectWideArithmetic(function, target));
            Assert.Equal(Op.Multiply, code[4].Operation);
            Assert.Equal(M68kMachineValueWidth.LongPair, function.Values[product].Width);
            Assert.Equal(Op.Convert, code[5].Operation);
        }
    }

    [Theory]
    [CpuBudget(20, 84, 18, 15, 18, 6, 18, 6, "TruncateUintIndex", 0, 0, 0, 0)]
    [CpuBudget(22, 76, 22, 17, 22, 9, 22, 9, "TruncateWordIndex", 0, 0, 0, 0)]
    [CpuBudget(24, 96, 22, 17, 22, 8, 22, 8, "TruncateSubscript", 0, 0, 0, 0)]
    [CpuBudget(8, 44, 8, 11, 8, 3, 8, 3, "TruncateU4", 0, 0, 0, 0)]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "TruncateI2", 0, 0, 0, 0)]
    [CpuBudget(8, 46, 8, 11, 8, 3, 8, 3, "TruncateScale8", 0, 0, 0, 0)]
    [CpuBudget(8, 44, 8, 11, 8, 3, 8, 3, "TruncateLarge", 0, 0, 0, 0)]
    [CpuBudget(8, 48, 8, 11, 8, 3, 8, 3, "TruncateScale16", 0, 0, 0, 0)]
    [CpuBudget(12, 56, 14, 14, 14, 4, 14, 4, "TruncateSign", 0, 0, 0, 0)]
    [CpuBudget(10, 40, 10, 12, 10, 4, 10, 4, "TruncateScale65536", 0, 0, 0, 0)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "TruncateIdentity", 0, 0, 0, 0)]
    [CpuBudget(8, 36, 12, 30, 12, 4, 12, 4, "TruncateZero", 0, 0, 0, 0)]
    [CpuBudget(10, 50, 10, 12, 10, 4, 10, 4, "TruncateMinus", 0, 0, 0, 0)]
    [CpuBudget(12, 52, 12, 13, 12, 4, 12, 4, "TruncateTriples", 0, 0, 0, 0)]
    [CpuBudget(14, 64, 12, 30, 12, 4, 12, 4, "TruncateTwelve", 0, 0, 0, 0)]
    [CpuBudget(18, 84, 12, 30, 12, 4, 12, 4, "TruncateReverse", 0, 0, 0, 0)]
    [CpuBudget(8, 38, 8, 8, 8, 3, 8, 3, "TruncateNegOne", 0, 0, 0, 0)]
    [CpuBudget(32, 166, 14, 29, 14, 3, 14, 3, "TruncateHuge", 0, 0, 0, 0)]
    [CpuBudget(32, 274, 14, 32, 14, 4, 14, 4, "TruncateTrueProduct", 0, 0, 0, 0)]
    [CpuBudget(32, 274, 14, 32, 14, 4, 14, 4, "TruncateUnsignedProduct", 0, 0, 0, 0)]
    [CpuBudget(32, 274, 14, 32, 14, 4, 14, 4, "TruncateMixedProduct", 0, 0, 0, 0)]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "TruncateSum", 0, 0, 0, 0)]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "TruncateDiff", 0, 0, 0, 0)]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, "TruncateAnd", 0, 0, 0, 0)]
    [CpuBudget(14, 68, 14, 15, 14, 5, 14, 5, "TruncateMix", 0, 0, 0, 0)]
    [CpuBudget(24, 108, 24, 23, 24, 8, 24, 8, "TruncateDot", 0, 0, 0, 0)]
    [CpuBudget(8, 46, 8, 11, 8, 3, 8, 3, "TruncateShift", 0, 0, 0, 0)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TruncateTooFar", 0, 0, 0, 0)]
    [CpuBudget(12, 182, 12, 14, 12, 4, 12, 4, "TruncateVariable", 0, 0, 0, 0)]
    [CpuBudget(10, 40, 10, 11, 10, 4, 10, 4, "TruncateHigh", 0, 0, 0, 0)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "TruncateWideOut", 0, 0, 0, 0)]
    [CpuBudget(22, 88, 22, 16, 22, 10, 22, 10, "TruncateReused", 0, 0, 0, 0)]
    [CpuBudget(14, 58, 14, 14, 14, 4, 14, 4, "TruncateNarrowWord", 0, 0, 0, 0)]
    [CpuBudget(14, 58, 14, 14, 14, 4, 14, 4, "TruncateNarrowByte", 0, 0, 0, 0)]
    [CpuBudget(16, 72, 16, 16, 16, 6, 16, 6, "TruncateHighPair", 0, 0, 0, 0)]
    [CpuBudget(12, 64, 12, 15, 12, 4, 12, 4, "TruncateTwoInputs", 0, 0, 0, 0)]
    [CpuBudget(18, 84, 18, 20, 18, 7, 18, 7, "TruncateDelta", 0, 0, 0, 0)]
    [CpuBudget(12, 56, 12, 12, 12, 4, 12, 4, "TruncateNegSum", 0, 0, 0, 0)]
    [CpuBudget(12, 56, 12, 12, 12, 4, 12, 4, "TruncateNotMask", 0, 0, 0, 0)]
    [CpuBudget(20, 82, 20, 15, 20, 8, 20, 8, "TruncateXorAdd", 0, 0, 0, 0)]
    [CpuBudget(18, 80, 18, 23, 18, 7, 18, 7, "TruncateShiftedSum", 0, 0, 0, 0)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TruncateSh62", 0, 0, 0, 0)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TruncateSh32", 0, 0, 0, 0)]
    [CpuBudget(12, 62, 10, 12, 10, 4, 10, 4, "TruncateSh24", 0, 0, 0, 0)]
    [CpuBudget(12, 54, 10, 12, 10, 4, 10, 4, "TruncateSh31", 0, 0, 0, 0)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "TruncateCheap", 0, 0, 0, 0)]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "TruncatePlusOne", 0, 0, 0, 0)]
    [CpuBudget(8, 40, 8, 8, 8, 3, 8, 3, "TruncateMinusOne", 0, 0, 0, 0)]
    [CpuBudget(8, 36, 8, 8, 8, 3, 8, 3, "TruncateHighMask", 0, 0, 0, 0)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "TruncateNegativeMask", 0, 0, 0, 0)]
    [CpuBudget(14, 52, 14, 11, 14, 4, 14, 4, "TruncateSmallMask", 0, 0, 0, 0)]
    [CpuBudget(16, 82, 16, 19, 16, 6, 16, 6, "TruncateDotUnsigned", 0, 0, 0, 0)]
    [CpuBudget(56, 484, 20, 55, 20, 6, 20, 6, "TruncateDoubleMul", 0, 0, 0, 0)]
    [CpuBudget(58, 492, 22, 56, 22, 7, 22, 7, "TruncateTwoMuls", 0, 0, 0, 0)]
    [CpuBudget(44, 306, 26, 38, 26, 10, 26, 10, "TruncateMulPlusOne", 0, 0, 0, 0)]
    [CpuBudget(34, 280, 16, 33, 16, 5, 16, 5, "TruncateMulNeg", 0, 0, 0, 0)]
    [CpuBudget(30, 282, 12, 30, 12, 4, 12, 4, "TruncateSquare", 0, 0, 0, 0)]
    [CpuBudget(82, 700, 22, 75, 22, 7, 22, 7, "TruncatePow4", 0, 0, 0, 0)]
    [CpuBudget(24, 84, 24, 38, 24, 7, 24, 7, "TruncateScaleAndOr", 0, 0, 0, 0)]
    [CpuBudget(36, 278, 16, 34, 16, 5, 16, 5, "TruncateSignByte", 0, 0, 0, 0)]
    [CpuBudget(12, 54, 12, 13, 12, 4, 12, 4, "TruncateSignWord", 0, 0, 0, 0)]
    [CpuBudget(14, 70, 14, 14, 14, 4, 14, 4, "TruncateByteMask", 0, 0, 0, 0)]
    [CpuBudget(14, 52, 14, 12, 14, 4, 14, 4, "TruncateWordMask", 0, 0, 0, 0)]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "TruncateDivideWide", 0, 0, 0, 0)]
    [CpuBudget(72, 238, 64, 40, 60, 19, 60, 19, "TruncateVarRight", 0, 0, 0, 0)]
    [CpuBudget(54, 184, 54, 34, 54, 25, 54, 25, "TruncateBothHalves", 0, 0, 0, 0)]
    [CpuBudget(18, 82, 18, 19, 18, 6, 18, 6, "TruncateWideSource", 0, 0, 0, 0)]
    [CpuBudget(22, 88, 22, 21, 22, 7, 22, 7, "TruncateWideSourceHigh", 0, 0, 0, 0)]
    [CpuBudget(16, 86, 16, 18, 16, 5, 16, 5, "TruncateLoadTwice", 0, 0, 0, 0)]
    [CpuBudget(86, 634, 50, 73, 50, 20, 50, 20, "TruncatePressure", 0, 0, 0, 0)]
    [CpuBudget(48, 328, 26, 41, 26, 9, 26, 9, "TruncateSumScale", 0, 0, 0, 0)]
    [CpuBudget(24, 86, 20, 33, 20, 4, 20, 4, "TruncateMaxStride", 0, 0, 0, 0)]
    [CpuBudget(150, 458, 150, 84, 80, 28, 150, 65, "TruncateSat", 0, 0, 0, 0)]
    [CpuBudget(48, 340, 28, 57, 28, 6, 28, 6, "TruncateRoundTrip", 0, 0, 0, 0)]
    [CpuBudget(62, 370, 38, 46, 38, 13, 38, 13, "TruncateIndexPressure", 0, 0, 0, 0)]
    [CpuBudget(46, 1592, 14, 32, 14, 4, 46, 174, "TruncateHighSigned", 0, 0, 0, 0)]
    [CpuBudget(28, 1542, 14, 32, 14, 4, 28, 166, "TruncateHighUnsigned", 0, 0, 0, 0)]
    [CpuBudget(40, 1572, 24, 38, 24, 9, 40, 171, "TruncateHighMixed", 0, 0, 0, 0)]
    [CpuBudget(38, 1574, 22, 37, 22, 8, 38, 171, "TruncateHighSwapped", 0, 0, 0, 0)]
    [CpuBudget(18, 126, 16, 37, 16, 6, 16, 6, "TruncateHighSignedWord", 0, 0, 0, 0)]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "TruncateHighUnsignedWord", 0, 0, 0, 0)]
    [CpuBudget(32, 164, 30, 48, 30, 12, 30, 12, "TruncateHighMixedWord", 0, 0, 0, 0)]
    [CpuBudget(102, 1734, 60, 58, 56, 16, 90, 185, "TruncateSignedWindow", 0, 0, 0, 0)]
    [CpuBudget(84, 1690, 60, 58, 56, 16, 72, 178, "TruncateUnsignedWindow", 0, 0, 0, 0)]
    [CpuBudget(78, 1684, 46, 49, 34, 13, 78, 190, "TruncateProductPlus", 0, 0, 0, 0)]
    [CpuBudget(42, 1582, 12, 30, 12, 4, 42, 174, "TruncatePairSquare", 0, 0, 0, 0)]
    [CpuBudget(82, 6116, 42, 107, 42, 15, 82, 695, "TruncateCube", 0, 0, 0, 0)]
    [CpuBudget(62, 4318, 52, 91, 52, 21, 62, 490, "TruncateBothPairs", 0, 0, 0, 0)]
    [CpuBudget(54, 4604, 44, 91, 44, 15, 54, 526, "TruncateTrueWideLeft", 0, 0, 0, 0)]
    [CpuBudget(36, 140, 36, 25, 36, 15, 36, 15, "TruncateMultiplySeven", 0, 0, 0, 0)]
    [CpuBudget(36, 136, 36, 25, 36, 15, 36, 15, "TruncateNegativeFive", 0, 0, 0, 0)]
    [CpuBudget(20, 80, 20, 17, 20, 7, 20, 7, "TruncateMinusOneHigh", 0, 0, 0, 0)]
    [CpuBudget(26, 1530, 12, 30, 12, 4, 26, 166, "TruncateUpperUnsigned", 0, 0, 0, 0)]
    [CpuBudget(40, 1558, 12, 30, 12, 4, 40, 171, "TruncateUpperSigned", 0, 0, 0, 0)]
    [CpuBudget(46, 4572, 36, 84, 36, 13, 46, 524, "TruncateCrossBoundary", 0, 0, 0, 0)]
    [CpuBudget(8, 56, 8, 11, 8, 3, 8, 3, "TruncateScaleWindow", 0, 0, 0, 0)]
    [CpuBudget(12, 56, 10, 9, 10, 4, 10, 4, "TruncateUnextended", 0, 0, 0, 0)]
    [CpuBudget(14, 78, 10, 9, 10, 4, 10, 4, "TruncateSignPropagate", 0, 0, 0, 0)]
    [CpuBudget(14, 68, 10, 9, 10, 4, 10, 4, "TruncateMixedShift", 0, 0, 0, 0)]
    [CpuBudget(16, 126, 16, 16, 16, 6, 16, 6, "TruncateMaskShift", 0, 0, 0, 0)]
    [CpuBudget(56, 1620, 24, 37, 24, 7, 56, 177, "TruncateRoundedUpper", 0, 0, 0, 0)]
    [CpuBudget(50, 1608, 18, 34, 18, 6, 50, 176, "TruncateUpperProduct", 0, 0, 0, 0)]
    [CpuBudget(52, 1608, 20, 35, 18, 6, 50, 176, "TruncateUpperLogical", 0, 0, 0, 0)]
    [CpuBudget(48, 1602, 16, 35, 16, 5, 48, 175, "TruncateBitThirtyThree", 0, 0, 0, 0)]
    [CpuBudget(32, 1550, 18, 35, 18, 6, 32, 168, "TruncateUpperWord", 0, 0, 0, 0)]
    [CpuBudget(52, 1622, 18, 34, 18, 6, 50, 176, "TruncateUpperByte", 0, 0, 0, 0)]
    [CpuBudget(16, 68, 16, 15, 16, 5, 16, 5, "TruncateUpperLong", 0, 0, 0, 0)]
    [CpuBudget(18, 90, 18, 18, 18, 6, 18, 6, "TruncateUpperBeyond", 0, 0, 0, 0)]
    [CpuBudget(52, 1596, 20, 36, 20, 7, 52, 177, "TruncateProductWindow", 0, 0, 0, 0)]
    [CpuBudget(34, 1594, 20, 41, 20, 7, 34, 169, "TruncateProductBits", 0, 0, 0, 0)]
    [CpuBudget(14, 72, 14, 14, 14, 6, 14, 6, "TruncateUpperSign", 0, 0, 0, 0)]
    [CpuBudget(18, 80, 16, 15, 16, 7, 16, 7, "TruncateSignBelow", 0, 0, 0, 0)]
    [CpuBudget(22, 124, 16, 14, 16, 7, 16, 7, "TruncateUpperScale", 0, 0, 0, 0)]
    [CpuBudget(64, 1636, 32, 42, 32, 11, 64, 181, "TruncateRoundedSigned", 0, 0, 0, 0)]
    [CpuBudget(94, 336, 84, 79, 80, 28, 80, 28, "TruncateUnsignedBySignedWord", 0, 0, 0, 0)]
    [CpuBudget(36, 196, 34, 60, 34, 14, 34, 14, "TruncateMixedByte", 0, 0, 0, 0)]
    [CpuBudget(20, 118, 26, 41, 24, 9, 24, 9, "TruncateMaskedWord", 0, 0, 0, 0)]
    [CpuBudget(22, 122, 20, 41, 20, 8, 20, 8, "TruncateSignedWideByte", 0, 0, 0, 0)]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "TruncateUnsignedWideByte", 0, 0, 0, 0)]
    [CpuBudget(32, 1550, 16, 34, 16, 5, 32, 168, "TruncateSmallExtended", 0, 0, 0, 0)]
    [CpuBudget(36, 1464, 18, 33, 22, 5, 40, 154, "TruncateSaturatedIndex", 0, 0, 0, 0)]
    [CpuBudget(44, 1486, 16, 33, 18, 5, 46, 158, "TruncateSignedFactor", 0, 0, 0, 0)]
    [CpuBudget(38, 1372, 20, 34, 22, 5, 40, 138, "TruncateNegativeLimit", 0, 0, 0, 0)]
    [CpuBudget(48, 1598, 22, 36, 22, 6, 48, 174, "TruncateNonNegative", 0, 0, 0, 0)]
    [CpuBudget(34, 228, 14, 31, 16, 4, 34, 16, "TruncateSignChoice", 0, 0, 0, 0)]
    [CpuBudget(54, 1660, 14, 32, 14, 4, 54, 176, "TruncateHelperSigned", 12, 0, 0, 12)]
    [CpuBudget(38, 1594, 14, 32, 14, 4, 38, 169, "TruncateHelperUnsigned", 8, 0, 0, 8)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateHelperShared", 12, 0, 0, 12)]
    [CpuBudget(32, 164, 30, 48, 30, 12, 30, 12, "TruncateHelperWord", 0, 0, 0, 0)]
    [CpuBudget(50, 1536, 24, 37, 26, 6, 52, 157, "TruncateHelperNegative", 8, 0, 0, 8)]
    [CpuBudget(40, 160, 40, 32, 16, 5, 40, 16, "TruncateHelperSmall", 8, 8, 0, 8)]
    [CpuBudget(10, 48, 10, 10, 10, 3, 10, 3, "TruncateHelperPower", 0, 0, 0, 0)]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, "TruncateHelperMask", 4, 4, 4, 4)]
    [CpuBudget(12, 182, 12, 14, 12, 4, 12, 4, "TruncateHelperVariable", 4, 4, 4, 4)]
    [CpuBudget(72, 442, 46, 56, 46, 18, 46, 18, "TruncateHelperPressure", 12, 8, 8, 8)]
    [CpuBudget(14, 68, 14, 15, 14, 5, 14, 5, "TruncateHelperIndex", 0, 0, 0, 0)]
    [CpuBudget(56, 1570, 20, 36, 22, 6, 58, 161, "TruncateHelperLeftConstant", 12, 0, 0, 12)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateSignedHalfSum", 12, 0, 0, 12)]
    [CpuBudget(58, 1674, 18, 34, 18, 6, 58, 178, "TruncateSignedHalfDifference", 12, 0, 0, 12)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateSignedHalfReverse", 12, 0, 0, 12)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateSignedHalfXor", 12, 0, 0, 12)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateSignedHalfAnd", 12, 0, 0, 12)]
    [CpuBudget(56, 1668, 16, 33, 16, 5, 56, 177, "TruncateSignedHalfOr", 12, 0, 0, 12)]
    [CpuBudget(40, 1602, 16, 33, 16, 5, 40, 170, "TruncateUnsignedHalfSum", 8, 0, 0, 8)]
    [CpuBudget(42, 1608, 18, 34, 18, 6, 42, 171, "TruncateUnsignedHalfDifference", 8, 0, 0, 8)]
    [CpuBudget(40, 1602, 16, 33, 16, 5, 40, 170, "TruncateUnsignedHalfReverse", 8, 0, 0, 8)]
    [CpuBudget(40, 1602, 16, 33, 16, 5, 40, 170, "TruncateUnsignedHalfXor", 8, 0, 0, 8)]
    [CpuBudget(40, 1602, 16, 33, 16, 5, 40, 170, "TruncateUnsignedHalfAnd", 8, 0, 0, 8)]
    [CpuBudget(40, 1602, 16, 33, 16, 5, 40, 170, "TruncateUnsignedHalfOr", 8, 0, 0, 8)]
    [CpuBudget(28, 162, 28, 39, 28, 10, 28, 10, "TruncateJoinHalfSum", 16, 16, 16, 16)]
    [CpuBudget(28, 162, 28, 39, 28, 10, 28, 10, "TruncateJoinHalfDifference", 16, 16, 16, 16)]
    [CpuBudget(34, 178, 34, 42, 34, 13, 34, 13, "TruncateJoinHalfReverse", 16, 16, 16, 16)]
    [CpuBudget(28, 162, 28, 39, 28, 10, 28, 10, "TruncateJoinHalfXor", 16, 16, 16, 16)]
    [CpuBudget(28, 162, 28, 39, 28, 10, 28, 10, "TruncateJoinHalfAnd", 16, 16, 16, 16)]
    [CpuBudget(34, 178, 34, 42, 34, 13, 34, 13, "TruncateJoinHalfOr", 16, 16, 16, 16)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateWordFirstHalfSum", 4, 0, 0, 4)]
    [CpuBudget(50, 292, 24, 37, 24, 7, 50, 21, "TruncateWordFirstHalfDifference", 4, 0, 0, 4)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateWordFirstHalfReverse", 4, 0, 0, 4)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateWordFirstHalfXor", 4, 0, 0, 4)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateWordFirstHalfAnd", 4, 0, 0, 4)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateWordFirstHalfOr", 4, 0, 0, 4)]
    [CpuBudget(36, 236, 30, 57, 22, 6, 36, 16, "TruncateWordSecondHalfSum", 4, 12, 0, 4)]
    [CpuBudget(38, 242, 32, 58, 24, 7, 38, 17, "TruncateWordSecondHalfDifference", 4, 12, 0, 4)]
    [CpuBudget(36, 236, 30, 57, 22, 6, 36, 16, "TruncateWordSecondHalfReverse", 4, 12, 0, 4)]
    [CpuBudget(36, 236, 30, 57, 22, 6, 36, 16, "TruncateWordSecondHalfXor", 4, 12, 0, 4)]
    [CpuBudget(36, 236, 30, 57, 22, 6, 36, 16, "TruncateWordSecondHalfAnd", 4, 12, 0, 4)]
    [CpuBudget(36, 236, 30, 57, 22, 6, 36, 16, "TruncateWordSecondHalfOr", 4, 12, 0, 4)]
    [CpuBudget(20, 134, 18, 38, 18, 7, 18, 7, "TruncateShortHalfSum", 0, 0, 0, 0)]
    [CpuBudget(22, 140, 20, 39, 20, 8, 20, 8, "TruncateShortHalfDifference", 0, 0, 0, 0)]
    [CpuBudget(20, 134, 18, 38, 18, 7, 18, 7, "TruncateShortHalfReverse", 0, 0, 0, 0)]
    [CpuBudget(20, 134, 18, 38, 18, 7, 18, 7, "TruncateShortHalfXor", 0, 0, 0, 0)]
    [CpuBudget(20, 134, 18, 38, 18, 7, 18, 7, "TruncateShortHalfAnd", 0, 0, 0, 0)]
    [CpuBudget(20, 134, 18, 38, 18, 7, 18, 7, "TruncateShortHalfOr", 0, 0, 0, 0)]
    [CpuBudget(64, 1696, 24, 40, 26, 8, 66, 180, "TruncateQ7", 12, 0, 0, 12)]
    [CpuBudget(64, 1712, 26, 51, 24, 9, 64, 181, "TruncateQ9", 12, 0, 0, 12)]
    [CpuBudget(64, 1676, 24, 38, 24, 9, 64, 181, "TruncateQ15", 12, 0, 0, 12)]
    [CpuBudget(64, 1692, 26, 47, 24, 9, 64, 181, "TruncateQ17", 12, 0, 0, 12)]
    [CpuBudget(66, 1728, 26, 47, 24, 9, 64, 181, "TruncateQ23", 12, 0, 0, 12)]
    [CpuBudget(62, 1722, 26, 44, 22, 8, 62, 180, "TruncateQ25", 12, 0, 0, 12)]
    [CpuBudget(48, 1638, 24, 40, 26, 8, 50, 173, "TruncateUnsignedQ7", 8, 0, 0, 8)]
    [CpuBudget(48, 1646, 26, 51, 24, 9, 48, 174, "TruncateUnsignedQ9", 8, 0, 0, 8)]
    [CpuBudget(48, 1618, 24, 38, 24, 9, 48, 174, "TruncateUnsignedQ15", 8, 0, 0, 8)]
    [CpuBudget(48, 1626, 26, 47, 24, 9, 48, 174, "TruncateUnsignedQ17", 8, 0, 0, 8)]
    [CpuBudget(50, 1662, 26, 47, 24, 9, 48, 174, "TruncateUnsignedQ23", 8, 0, 0, 8)]
    [CpuBudget(46, 1656, 26, 44, 22, 8, 46, 173, "TruncateUnsignedQ25", 8, 0, 0, 8)]
    [CpuBudget(16, 144, 16, 37, 16, 6, 16, 6, "TruncateWordQ7", 0, 0, 0, 0)]
    [CpuBudget(16, 146, 16, 37, 16, 6, 16, 6, "TruncateWordQ8", 0, 0, 0, 0)]
    [CpuBudget(18, 152, 16, 35, 18, 7, 18, 7, "TruncateWordQ9", 0, 0, 0, 0)]
    [CpuBudget(18, 164, 16, 35, 18, 7, 18, 7, "TruncateWordQ15", 0, 0, 0, 0)]
    [CpuBudget(20, 138, 16, 35, 18, 7, 18, 7, "TruncateWordQ17", 0, 0, 0, 0)]
    [CpuBudget(20, 152, 16, 35, 18, 7, 18, 7, "TruncateWordQ24", 0, 0, 0, 0)]
    [CpuBudget(18, 134, 16, 35, 18, 7, 18, 7, "TruncateWordQ31", 0, 0, 0, 0)]
    [CpuBudget(48, 284, 30, 43, 32, 9, 52, 22, "TruncateMixedQ7", 4, 0, 0, 4)]
    [CpuBudget(50, 296, 32, 54, 30, 10, 50, 23, "TruncateMixedQ9", 4, 0, 0, 4)]
    [CpuBudget(48, 264, 30, 41, 30, 10, 48, 22, "TruncateMixedQ15", 4, 0, 0, 4)]
    [CpuBudget(50, 276, 32, 50, 30, 10, 50, 23, "TruncateMixedQ17", 4, 0, 0, 4)]
    [CpuBudget(52, 310, 32, 50, 30, 10, 50, 23, "TruncateMixedQ23", 4, 0, 0, 4)]
    [CpuBudget(48, 306, 32, 47, 28, 9, 48, 22, "TruncateMixedQ25", 4, 0, 0, 4)]
    [CpuBudget(40, 244, 20, 35, 20, 5, 40, 18, "TruncateMixedQ32", 4, 0, 0, 4)]
    [CpuBudget(44, 256, 26, 41, 26, 8, 44, 19, "TruncateByteQ8", 4, 0, 0, 4)]
    [CpuBudget(44, 236, 26, 39, 26, 8, 44, 19, "TruncateByteQ16", 4, 0, 0, 4)]
    [CpuBudget(44, 276, 26, 44, 26, 8, 44, 19, "TruncateByteQ24", 4, 0, 0, 4)]
    [CpuBudget(38, 224, 20, 35, 20, 5, 38, 16, "TruncateByteQ32", 4, 0, 0, 4)]
    [CpuBudget(70, 1748, 40, 54, 42, 14, 72, 183, "TruncateKeepQ7", 20, 8, 8, 20)]
    [CpuBudget(70, 1764, 42, 65, 40, 15, 70, 184, "TruncateKeepQ9", 20, 8, 8, 20)]
    [CpuBudget(70, 1728, 40, 52, 40, 15, 70, 184, "TruncateKeepQ15", 20, 8, 8, 20)]
    [CpuBudget(70, 1744, 42, 61, 40, 15, 70, 184, "TruncateKeepQ17", 20, 8, 8, 20)]
    [CpuBudget(72, 1780, 42, 61, 40, 15, 70, 184, "TruncateKeepQ23", 20, 8, 8, 20)]
    [CpuBudget(68, 1774, 42, 58, 38, 14, 68, 183, "TruncateKeepQ25", 20, 8, 8, 20)]
    [CpuBudget(44, 248, 42, 71, 42, 16, 42, 16, "TruncateHalfUsedTwice", 12, 12, 12, 12)]
    [CpuBudget(40, 248, 34, 59, 34, 10, 40, 18, "TruncateHalfWithScale", 12, 12, 12, 12)]
    [CpuBudget(110, 442, 80, 72, 76, 22, 98, 34, "TruncateMixedQVariable", 8, 8, 8, 8)]
    [CpuBudget(70, 1692, 52, 70, 54, 18, 72, 181, "TruncateMixedNegative", 12, 12, 12, 12)]
    [CpuBudget(48, 286, 22, 36, 22, 6, 48, 20, "TruncateSharedWord", 4, 0, 0, 4)]
    [CpuBudget(42, 234, 42, 52, 42, 17, 42, 17, "TruncateReusedHalf", 16, 16, 16, 16)]
    [CpuBudget(60, 1688, 20, 37, 20, 7, 60, 179, "TruncateHighLive", 12, 8, 8, 12)]
    [CpuBudget(48, 286, 16, 34, 16, 5, 48, 22, "TruncateShortFirstUpper", 4, 0, 0, 4)]
    [CpuBudget(50, 294, 18, 35, 18, 6, 50, 23, "TruncateShortFirstFold", 4, 0, 0, 4)]
    [CpuBudget(60, 330, 30, 45, 30, 12, 60, 26, "TruncateShortFirstRecover", 8, 4, 4, 8)]
    [CpuBudget(40, 248, 30, 45, 30, 12, 40, 18, "TruncateShortSecondUpper", 4, 4, 4, 4)]
    [CpuBudget(42, 256, 50, 69, 32, 13, 42, 19, "TruncateShortSecondFold", 4, 12, 4, 4)]
    [CpuBudget(52, 292, 44, 56, 44, 17, 52, 22, "TruncateShortSecondRecover", 8, 8, 8, 8)]
    [CpuBudget(44, 276, 30, 45, 30, 12, 42, 19, "TruncateSByteFirstUpper", 4, 4, 4, 4)]
    [CpuBudget(46, 284, 32, 46, 32, 13, 44, 20, "TruncateSByteFirstFold", 4, 4, 4, 4)]
    [CpuBudget(56, 320, 44, 56, 44, 17, 54, 23, "TruncateSByteFirstRecover", 8, 8, 8, 8)]
    [CpuBudget(52, 278, 26, 42, 26, 10, 52, 24, "TruncateSByteSecondUpper", 4, 4, 4, 4)]
    [CpuBudget(54, 286, 32, 52, 28, 11, 54, 25, "TruncateSByteSecondFold", 4, 12, 4, 4)]
    [CpuBudget(64, 322, 40, 53, 40, 15, 64, 28, "TruncateSByteSecondRecover", 8, 8, 8, 8)]
    [CpuBudget(30, 178, 30, 55, 30, 11, 30, 11, "TruncateSharedByteProduct", 20, 20, 20, 20)]
    [CpuBudget(32, 182, 32, 56, 32, 12, 32, 12, "TruncateSeparateByteProduct", 20, 20, 20, 20)]
    [CpuBudget(90, 564, 42, 84, 42, 15, 90, 41, "TruncateSignedThenUnsigned", 16, 16, 16, 16)]
    [CpuBudget(50, 294, 18, 35, 18, 6, 50, 23, "TruncateSharedShort", 4, 0, 0, 4)]
    [CpuBudget(48, 296, 32, 45, 32, 13, 48, 20, "TruncateLiveWord", 8, 4, 4, 8)]
    [CpuBudget(52, 296, 34, 48, 34, 14, 52, 22, "TruncateLiveByte", 8, 4, 4, 8)]
    [CpuBudget(38, 194, 40, 65, 40, 16, 40, 16, "TruncateLiveMasked", 8, 12, 12, 12)]
    [CpuBudget(58, 302, 36, 53, 36, 13, 58, 25, "TruncateComputedWord", 8, 12, 8, 8)]
    [CpuBudget(46, 1608, 30, 47, 30, 10, 46, 172, "TruncateShiftedWord", 8, 8, 8, 8)]
    [CpuBudget(70, 374, 70, 115, 70, 29, 70, 29, "TruncatePreviousSigned", 16, 16, 16, 16)]
    [CpuBudget(72, 1712, 22, 38, 22, 8, 72, 185, "TruncateRetainFull", 12, 12, 12, 12)]
    [CpuBudget(58, 296, 58, 101, 58, 25, 58, 25, "TruncateRetainBoth", 16, 16, 16, 16)]
    [CpuBudget(78, 282, 70, 57, 66, 20, 66, 20, "TruncateSmallCount", 12, 12, 12, 12)]
    public void WideExpressionsMatchTheClrWithinEachTargetBudget(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int saved00, int saved20, int saved40, int saved60)
    {
        string entry = shape["Truncate".Length..];
        using var program = new M68kIntegerTestProgram(typeof(WideArithmeticFixture), entry,
            target, M68kPeepholeOptimizationMode.FixedPoint, freestanding: true);
        // The helper cases include a separately allocated callee. Check
        // its spills, reloads and saved bytes as well as the entry point.
        long peak = 0;
        uint seed = 0x12345678;
        int[] edges = [0, 1, 2, 3, 31, 32, 63, 64, 65535, 65536, 65537, int.MaxValue, int.MinValue, -1, -2];
        for (int i = 0; i < 72; i++)
        {
            int a = i < edges.Length ? edges[i] : (int)seed;
            seed = unchecked(seed * 1664525 + 1013904223);
            int b = i < edges.Length ? edges[edges.Length - 1 - i] : (int)(seed ^ (seed >> 11));
            long p = (long)a * 4L;
            int expected = unchecked(entry switch
            {
                "UintIndex" => (a & 1) == 0 ? a : b,
                "WordIndex" => (int)((uint)((a & 2) == 0 ? a : b) >> ((1 - (a & 1)) * 16)) & 65535,
                "Subscript" => (a & 1) == 0 ? b : a,
                "U4" => (int)((ulong)(uint)a * 4UL),
                "I2" => (int)((long)a * 2L),
                "Scale8" => (int)(8L * a),
                "Large" => (int)((long)a * 0x100000004L),
                "Scale16" => (int)((uint)a * 16L),
                "Sign" => (int)((long)a * int.MinValue),
                "Scale65536" => (int)((long)a * 65536L),
                "Identity" => (int)((long)a * 0x100000001L),
                "Zero" => (int)((long)a * 0x100000000L),
                "Minus" => (int)((long)a * -4L),
                "Triples" => (int)((long)a * 3L),
                "Twelve" => (int)((long)a * 12L),
                "Reverse" => (int)(-37L * a),
                "NegOne" => (int)((long)a * -1L),
                "Huge" => (int)((long)a * 0x100015EEDL),
                "TrueProduct" => (int)((long)a * b),
                "UnsignedProduct" => (int)((ulong)(uint)a * (uint)b),
                "MixedProduct" => (int)((long)a * (uint)b),
                "Sum" => (int)((long)a + b),
                "Diff" => (int)((long)a - (uint)b),
                "And" => (int)((ulong)(uint)a & (uint)b),
                "Mix" => (int)(((long)a * 4) + (uint)b),
                "Dot" => (int)(((long)a * 7) - (long)b * 9),
                "Shift" => (int)((long)a << 3),
                "TooFar" => (int)((long)a << 35),
                "Variable" => (int)((long)a << b),
                "High" => (int)(((long)a * 65536) >> 32),
                "WideOut" => (int)(((long)a * 65536) >> 16),
                "Reused" => (int)(p ^ (p >> 32)),
                "NarrowWord" => (ushort)((long)a * 4),
                "NarrowByte" => (byte)((long)a * 4),
                "HighPair" => (int)((((long)b << 32) | (uint)a) * 4),
                "TwoInputs" => (int)(((long)a + b) * 8),
                "Delta" => (int)(((long)(a - b) * 4) + (b << 1)),
                "NegSum" => (int)(-((long)a + (uint)b)),
                "NotMask" => (int)(~((long)a & (long)(uint)b)),
                "XorAdd" => (int)((((long)a + (uint)b) ^ 0x1FFFFFFFFL) - (b & 1)),
                "ShiftedSum" => (int)(((long)a << 21) + (uint)b),
                "Sh62" => (int)((long)a << 62),
                "Sh32" => (int)((long)a << 32),
                "Sh24" => (int)((long)a << 24),
                "Sh31" => (int)((long)a << 31),
                "Cheap" => (int)((long)a + 0x100000000L),
                "PlusOne" => (int)((long)a + 0x100000001L),
                "MinusOne" => (int)((long)a - 0x100000001L),
                "HighMask" => (int)((long)a & 0x100000000L),
                "NegativeMask" => (int)((long)a | -4294967296L),
                "SmallMask" => (int)((long)a ^ 0x1F0F0F0F0L),
                "DotUnsigned" => (int)((ulong)(uint)a * 4 + (ulong)(uint)b * 8),
                "DoubleMul" => (int)(((long)a * b) * ((long)b + 2)),
                "TwoMuls" => (int)(((long)a * b) + ((long)b * a)),
                "MulPlusOne" => (int)((((long)a + 1) * ((long)b + 1)) + (a - b)),
                "MulNeg" => (int)(-((long)a * b)),
                "Square" => (int)((long)a * a),
                "Pow4" => (int)(((long)a * a) * ((long)a * a)),
                "ScaleAndOr" => (int)(((ulong)(uint)a * 0x00010001UL) | ((ulong)(uint)b << 16)),
                "SignByte" => (sbyte)((long)a * b),
                "SignWord" => (short)((long)a - b),
                "ByteMask" => (byte)((long)a * 256),
                "WordMask" => (ushort)((long)a * 0x10000),
                "DivideWide" => (int)(((long)a * 8) >> 3),
                "VarRight" => (int)(((ulong)(uint)a * 4UL) >> b),
                "BothHalves" => (int)(p + (p >> 32) + b),
                "WideSource" => b << 3,
                "WideSourceHigh" => a * 3,
                "LoadTwice" => (a + b) << 6,
                "Pressure" => (int)(((long)(a + b) * (a ^ b)) - ((long)(b - a) * (a | b))) + (a * 7) + b,
                "SumScale" => (int)((long)(a * b) + ((long)a + b) * 7),
                "MaxStride" => (int)(((uint)a & 0x3FFu) * 0x0000000180000001UL),
                "Sat" => (int)((long)a * 11 < int.MinValue ? int.MinValue : (long)a * 11 > int.MaxValue ? int.MaxValue : (long)a * 11),
                "RoundTrip" => (int)((long)(ushort)((long)a * 769) * (long)b),
                "IndexPressure" => ((a & 1) == 0 ? a : b) + (a + b) * ((a | b) ^ 1234),
                "HighSigned" => (int)(((long)a * b) >> 32),
                "HighUnsigned" => (int)(((ulong)(uint)a * (uint)b) >> 32),
                "HighMixed" => (int)(((long)a * (uint)b) >> 32),
                "HighSwapped" => (int)(((long)(uint)a * b) >> 32),
                "HighSignedWord" => (int)(((long)(short)a * (short)b) >> 32),
                "HighUnsignedWord" => (int)(((ulong)(ushort)a * (ushort)b) >> 32),
                "HighMixedWord" => (int)(((long)(short)a * (ushort)b) >> 32),
                "SignedWindow" => (int)(((long)a * b) >> b),
                "UnsignedWindow" => (int)(((ulong)(uint)a * (uint)b) >> a),
                "ProductPlus" => (int)((((long)a * b) + (long)b * 3) >> 32),
                "PairSquare" => (int)(((long)a * a) >> 32),
                "Cube" => (int)((((long)a * b) * b) >> 32),
                "BothPairs" => (int)(((((long)a << 32) | (uint)b) * (((long)b << 32) | (uint)a)) >> 32),
                "TrueWideLeft" => (int)(((((long)a << 32) | (uint)b) * b) >> 32),
                "MultiplySeven" => (int)(((((long)a << 32) | (uint)b) * 7) >> 32),
                "NegativeFive" => (int)((-5L * (((long)a << 32) | (uint)b)) >> 32),
                "MinusOneHigh" => (int)((-1L * (((long)a << 32) | (uint)b)) >> 32),
                "UpperUnsigned" => (int)(((ulong)(uint)a * 0xFFFFFFFFUL) >> 32),
                "UpperSigned" => (int)((-37L * a) >> 32),
                "CrossBoundary" => (int)((0x100000001L * b) >> 32),
                "ScaleWindow" => (int)(((long)a * 0x10000000000L) >> 32),
                "Unextended" => (int)(((ulong)(uint)a * 4UL) >> 32),
                "SignPropagate" => (int)(((long)a * 4L) >> 32),
                "MixedShift" => (int)((ulong)((long)a << 7) >> 32),
                "MaskShift" => (int)((ulong)(uint)a << (b & 31)),
                "RoundedUpper" => (int)((((long)a * b) + 0x80000000L) >> 32),
                "UpperProduct" => (int)(((long)a * b) >> 63),
                "UpperLogical" => (int)((ulong)((long)a * b) >> 63),
                "BitThirtyThree" => (int)(((long)a * b) >> 33),
                "UpperWord" => (int)(((ulong)(uint)a * (uint)b) >> 48),
                "UpperByte" => (int)(((long)a * b) >> 56),
                "UpperLong" => a,
                "UpperBeyond" => (int)((uint)a >> 7),
                "ProductWindow" => (int)(((long)a * b) >> 16),
                "ProductBits" => (int)(((ulong)(uint)a * (uint)b) >> 24),
                "UpperSign" => (int)((ulong)(long)a >> 40),
                "SignBelow" => (int)(((long)a << 33) >> 56),
                "UpperScale" => (int)(((ulong)(uint)a << 19) >> 39),
                "RoundedSigned" => (int)((((long)a * b) + 32768L) >> 16),
                "UnsignedBySignedWord" => (int)(((long)(ushort)a * (short)b) >> b),
                "MixedByte" => (int)(((long)(sbyte)a * (byte)b) >> 13),
                "SignedHalfSum" => WideArithmeticFixture.RunSignedHalfSum(a, b),
                "SignedHalfDifference" => WideArithmeticFixture.RunSignedHalfDifference(a, b),
                "SignedHalfReverse" => WideArithmeticFixture.RunSignedHalfReverse(a, b),
                "SignedHalfXor" => WideArithmeticFixture.RunSignedHalfXor(a, b),
                "SignedHalfAnd" => WideArithmeticFixture.RunSignedHalfAnd(a, b),
                "SignedHalfOr" => WideArithmeticFixture.RunSignedHalfOr(a, b),
                "UnsignedHalfSum" => WideArithmeticFixture.RunUnsignedHalfSum(a, b),
                "UnsignedHalfDifference" => WideArithmeticFixture.RunUnsignedHalfDifference(a, b),
                "UnsignedHalfReverse" => WideArithmeticFixture.RunUnsignedHalfReverse(a, b),
                "UnsignedHalfXor" => WideArithmeticFixture.RunUnsignedHalfXor(a, b),
                "UnsignedHalfAnd" => WideArithmeticFixture.RunUnsignedHalfAnd(a, b),
                "UnsignedHalfOr" => WideArithmeticFixture.RunUnsignedHalfOr(a, b),
                "JoinHalfSum" => WideArithmeticFixture.RunJoinHalfSum(a, b),
                "JoinHalfDifference" => WideArithmeticFixture.RunJoinHalfDifference(a, b),
                "JoinHalfReverse" => WideArithmeticFixture.RunJoinHalfReverse(a, b),
                "JoinHalfXor" => WideArithmeticFixture.RunJoinHalfXor(a, b),
                "JoinHalfAnd" => WideArithmeticFixture.RunJoinHalfAnd(a, b),
                "JoinHalfOr" => WideArithmeticFixture.RunJoinHalfOr(a, b),
                "WordFirstHalfSum" => WideArithmeticFixture.RunWordFirstHalfSum(a, b),
                "WordFirstHalfDifference" => WideArithmeticFixture.RunWordFirstHalfDifference(a, b),
                "WordFirstHalfReverse" => WideArithmeticFixture.RunWordFirstHalfReverse(a, b),
                "WordFirstHalfXor" => WideArithmeticFixture.RunWordFirstHalfXor(a, b),
                "WordFirstHalfAnd" => WideArithmeticFixture.RunWordFirstHalfAnd(a, b),
                "WordFirstHalfOr" => WideArithmeticFixture.RunWordFirstHalfOr(a, b),
                "WordSecondHalfSum" => WideArithmeticFixture.RunWordSecondHalfSum(a, b),
                "WordSecondHalfDifference" => WideArithmeticFixture.RunWordSecondHalfDifference(a, b),
                "WordSecondHalfReverse" => WideArithmeticFixture.RunWordSecondHalfReverse(a, b),
                "WordSecondHalfXor" => WideArithmeticFixture.RunWordSecondHalfXor(a, b),
                "WordSecondHalfAnd" => WideArithmeticFixture.RunWordSecondHalfAnd(a, b),
                "WordSecondHalfOr" => WideArithmeticFixture.RunWordSecondHalfOr(a, b),
                "ShortHalfSum" => WideArithmeticFixture.RunShortHalfSum(a, b),
                "ShortHalfDifference" => WideArithmeticFixture.RunShortHalfDifference(a, b),
                "ShortHalfReverse" => WideArithmeticFixture.RunShortHalfReverse(a, b),
                "ShortHalfXor" => WideArithmeticFixture.RunShortHalfXor(a, b),
                "ShortHalfAnd" => WideArithmeticFixture.RunShortHalfAnd(a, b),
                "ShortHalfOr" => WideArithmeticFixture.RunShortHalfOr(a, b),
                "Q7" => WideArithmeticFixture.RunQ7(a, b),
                "Q9" => WideArithmeticFixture.RunQ9(a, b),
                "Q15" => WideArithmeticFixture.RunQ15(a, b),
                "Q17" => WideArithmeticFixture.RunQ17(a, b),
                "Q23" => WideArithmeticFixture.RunQ23(a, b),
                "Q25" => WideArithmeticFixture.RunQ25(a, b),
                "UnsignedQ7" => WideArithmeticFixture.RunUnsignedQ7(a, b),
                "UnsignedQ9" => WideArithmeticFixture.RunUnsignedQ9(a, b),
                "UnsignedQ15" => WideArithmeticFixture.RunUnsignedQ15(a, b),
                "UnsignedQ17" => WideArithmeticFixture.RunUnsignedQ17(a, b),
                "UnsignedQ23" => WideArithmeticFixture.RunUnsignedQ23(a, b),
                "UnsignedQ25" => WideArithmeticFixture.RunUnsignedQ25(a, b),
                "WordQ7" => WideArithmeticFixture.RunWordQ7(a, b),
                "WordQ8" => WideArithmeticFixture.RunWordQ8(a, b),
                "WordQ9" => WideArithmeticFixture.RunWordQ9(a, b),
                "WordQ15" => WideArithmeticFixture.RunWordQ15(a, b),
                "WordQ17" => WideArithmeticFixture.RunWordQ17(a, b),
                "WordQ24" => WideArithmeticFixture.RunWordQ24(a, b),
                "WordQ31" => WideArithmeticFixture.RunWordQ31(a, b),
                "MixedQ7" => WideArithmeticFixture.RunMixedQ7(a, b),
                "MixedQ9" => WideArithmeticFixture.RunMixedQ9(a, b),
                "MixedQ15" => WideArithmeticFixture.RunMixedQ15(a, b),
                "MixedQ17" => WideArithmeticFixture.RunMixedQ17(a, b),
                "MixedQ23" => WideArithmeticFixture.RunMixedQ23(a, b),
                "MixedQ25" => WideArithmeticFixture.RunMixedQ25(a, b),
                "MixedQ32" => WideArithmeticFixture.RunMixedQ32(a, b),
                "ByteQ8" => WideArithmeticFixture.RunByteQ8(a, b),
                "ByteQ16" => WideArithmeticFixture.RunByteQ16(a, b),
                "ByteQ24" => WideArithmeticFixture.RunByteQ24(a, b),
                "ByteQ32" => WideArithmeticFixture.RunByteQ32(a, b),
                "KeepQ7" => WideArithmeticFixture.RunKeepQ7(a, b),
                "KeepQ9" => WideArithmeticFixture.RunKeepQ9(a, b),
                "KeepQ15" => WideArithmeticFixture.RunKeepQ15(a, b),
                "KeepQ17" => WideArithmeticFixture.RunKeepQ17(a, b),
                "KeepQ23" => WideArithmeticFixture.RunKeepQ23(a, b),
                "KeepQ25" => WideArithmeticFixture.RunKeepQ25(a, b),
                "HalfUsedTwice" => WideArithmeticFixture.RunHalfUsedTwice(a, b),
                "HalfWithScale" => WideArithmeticFixture.RunHalfWithScale(a, b),
                "MixedQVariable" => WideArithmeticFixture.RunMixedQVariable(a, b),
                "MixedNegative" => WideArithmeticFixture.RunMixedNegative(a, b),
                "SharedWord" => WideArithmeticFixture.RunSharedWord(a, b),
                "ReusedHalf" => WideArithmeticFixture.RunReusedHalf(a, b),
                "HighLive" => WideArithmeticFixture.RunHighLive(a, b),
                "ShortFirstUpper" => WideArithmeticFixture.RunShortFirstUpper(a, b),
                "ShortFirstFold" => WideArithmeticFixture.RunShortFirstFold(a, b),
                "ShortFirstRecover" => WideArithmeticFixture.RunShortFirstRecover(a, b),
                "ShortSecondUpper" => WideArithmeticFixture.RunShortSecondUpper(a, b),
                "ShortSecondFold" => WideArithmeticFixture.RunShortSecondFold(a, b),
                "ShortSecondRecover" => WideArithmeticFixture.RunShortSecondRecover(a, b),
                "SByteFirstUpper" => WideArithmeticFixture.RunSByteFirstUpper(a, b),
                "SByteFirstFold" => WideArithmeticFixture.RunSByteFirstFold(a, b),
                "SByteFirstRecover" => WideArithmeticFixture.RunSByteFirstRecover(a, b),
                "SByteSecondUpper" => WideArithmeticFixture.RunSByteSecondUpper(a, b),
                "SByteSecondFold" => WideArithmeticFixture.RunSByteSecondFold(a, b),
                "SByteSecondRecover" => WideArithmeticFixture.RunSByteSecondRecover(a, b),
                "SharedByteProduct" => WideArithmeticFixture.RunSharedByteProduct(a, b),
                "SeparateByteProduct" => WideArithmeticFixture.RunSeparateByteProduct(a, b),
                "SignedThenUnsigned" => WideArithmeticFixture.RunSignedThenUnsigned(a, b),
                "SharedShort" => WideArithmeticFixture.RunSharedShort(a, b),
                "LiveWord" => WideArithmeticFixture.RunLiveWord(a, b),
                "LiveByte" => WideArithmeticFixture.RunLiveByte(a, b),
                "LiveMasked" => WideArithmeticFixture.RunLiveMasked(a, b),
                "ComputedWord" => WideArithmeticFixture.RunComputedWord(a, b),
                "ShiftedWord" => WideArithmeticFixture.RunShiftedWord(a, b),
                "PreviousSigned" => WideArithmeticFixture.RunPreviousSigned(a, b),
                "RetainFull" => WideArithmeticFixture.RunRetainFull(a, b),
                "RetainBoth" => WideArithmeticFixture.RunRetainBoth(a, b),
                "SmallCount" => WideArithmeticFixture.RunSmallCount(a, b),
                "MaskedWord" => (int)(((long)(a & 255) * (b & 65535)) >> 16),
                "SignedWideByte" => (int)(((long)(sbyte)a * (sbyte)b) >> 32),
                "UnsignedWideByte" => (int)(((ulong)(byte)a * (byte)b) >> 32),
                "SmallExtended" => (int)(((ulong)(uint)(short)a * (uint)b) >> 32),
                "SaturatedIndex" => (int)(((long)(ushort)a * -65535) >> 32),
                "SignedFactor" => (int)((-65536L * (short)a) >> 32),
                "NegativeLimit" => (int)(((long)(ushort)a * int.MinValue) >> 32),
                "NonNegative" => (int)(((long)(a & int.MaxValue) * b) >> 32),
                "SignChoice" => (int)(((long)a * 65535) >> 32),
                "HelperSigned" => (int)((long)a * b >> 32),
                "HelperUnsigned" => (int)(((ulong)(uint)a * (uint)b) >> 32),
                "HelperShared" => (int)(((long)a * b) ^ (((long)a * b) >> 32)),
                "HelperWord" => (int)(((long)(short)a * (ushort)b) >> 32),
                "HelperNegative" => (int)(((long)(ushort)a * -65535) >> 32),
                "HelperSmall" => (int)(((long)a * 3) >> 32),
                "HelperPower" => (int)(((long)a * 65536) >> 16),
                "HelperMask" => (int)(((long)(a & 255) * (b & 65535)) >> 32),
                "HelperVariable" => (int)((long)a << b),
                "HelperPressure" => (int)((long)a * b) + (a & 0xFF) + ((a ^ b) >> 4) + (a - b),
                "HelperIndex" => (int)((long)(a | b) * 4L),
                "HelperLeftConstant" => (int)((-65536L * (short)a) >> 32),
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            });
            peak = Math.Max(peak, program.Execute(a, b, expected));
        }
        var stats = program.Image.AllocationStatistics;
        output.WriteLine($"BENCH {target} {shape} {program.Image.Code.Length} {peak} " +
            $"{stats.Sum(m => m.SavedBytes)} {stats.Sum(m => m.SpilledValues)} " +
            $"{stats.Sum(m => m.Reloads)} {stats.Sum(m => m.SpillFrameBytes)}");
        M68kBudgetChecks.AssertAllocation(program.Image, model switch
        {
            M68kCpuModel.M68000 => saved00,
            M68kCpuModel.M68020 => saved20,
            M68kCpuModel.M68040 => saved40,
            M68kCpuModel.M68060 => saved60,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        });
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class WideArithmeticFixture
{
    public static int UintIndex()
    {
        int a = *(int*)0x4000;
        return unchecked(((int*)0x4000)[(uint)a & 1]);
    }

    public static int WordIndex()
    {
        int a = *(int*)0x4000;
        return unchecked(((ushort*)0x4000)[(uint)a & 3]);
    }

    public static int Subscript()
    {
        int a = *(int*)0x4000;
        return unchecked(((int*)0x4004)[0u - ((uint)a & 1)]);
    }

    public static int U4()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((ulong)(uint)a * 4UL));
    }

    public static int I2()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 2L));
    }

    public static int Scale8()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(8L * a));
    }

    public static int Large()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 0x100000004L));
    }

    public static int Scale16()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((uint)a * 16L));
    }

    public static int Sign()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * int.MinValue));
    }

    public static int Scale65536()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 65536L));
    }

    public static int Identity()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 0x100000001L));
    }

    public static int Zero()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 0x100000000L));
    }

    public static int Minus()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * -4L));
    }

    public static int Triples()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 3L));
    }

    public static int Twelve()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 12L));
    }

    public static int Reverse()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(-37L * a));
    }

    public static int NegOne()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * -1L));
    }

    public static int Huge()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 0x100015EEDL));
    }

    public static int TrueProduct()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)a * b));
    }

    public static int UnsignedProduct()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((ulong)(uint)a * (uint)b));
    }

    public static int MixedProduct()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)a * (uint)b));
    }

    public static int Sum()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)a + b));
    }

    public static int Diff()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)a - (uint)b));
    }

    public static int And()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((ulong)(uint)a & (uint)b));
    }

    public static int Mix()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * 4) + (uint)b));
    }

    public static int Dot()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * 7) - (long)b * 9));
    }

    public static int Shift()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 3));
    }

    public static int TooFar()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 35));
    }

    public static int Variable()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)a << b));
    }

    public static int High()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 65536) >> 32));
    }

    public static int WideOut()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 65536) >> 16));
    }

    public static int Reused()
    {
        int a = *(int*)0x4000;
        long p = (long)a * 4L;
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int NarrowWord()
    {
        int a = *(int*)0x4000;
        return unchecked((ushort)((long)a * 4));
    }

    public static int NarrowByte()
    {
        int a = *(int*)0x4000;
        return unchecked((byte)((long)a * 4));
    }

    public static int HighPair()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)b << 32) | (uint)a) * 4));
    }

    public static int TwoInputs()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a + b) * 8));
    }

    public static int Delta()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(a - b) * 4) + (b << 1)));
    }

    public static int NegSum()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(-((long)a + (uint)b)));
    }

    public static int NotMask()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(~((long)a & (long)(uint)b)));
    }

    public static int XorAdd()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a + (uint)b) ^ 0x1FFFFFFFFL) - (b & 1)));
    }

    public static int ShiftedSum()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a << 21) + (uint)b));
    }

    public static int Sh62()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 62));
    }

    public static int Sh32()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 32));
    }

    public static int Sh24()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 24));
    }

    public static int Sh31()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a << 31));
    }

    public static int Cheap()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a + 0x100000000L));
    }

    public static int PlusOne()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a + 0x100000001L));
    }

    public static int MinusOne()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a - 0x100000001L));
    }

    public static int HighMask()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a & 0x100000000L));
    }

    public static int NegativeMask()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a | -4294967296L));
    }

    public static int SmallMask()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a ^ 0x1F0F0F0F0L));
    }

    public static int DotUnsigned()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((ulong)(uint)a * 4 + (ulong)(uint)b * 8));
    }

    public static int DoubleMul()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) * ((long)b + 2)));
    }

    public static int TwoMuls()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) + ((long)b * a)));
    }

    public static int MulPlusOne()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a + 1) * ((long)b + 1)) + (a - b)));
    }

    public static int MulNeg()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(-((long)a * b)));
    }

    public static int Square()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * a));
    }

    public static int Pow4()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * a) * ((long)a * a)));
    }

    public static int ScaleAndOr()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * 0x00010001UL) | ((ulong)(uint)b << 16)));
    }

    public static int SignByte()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((sbyte)((long)a * b));
    }

    public static int SignWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((short)((long)a - b));
    }

    public static int ByteMask()
    {
        int a = *(int*)0x4000;
        return unchecked((byte)((long)a * 256));
    }

    public static int WordMask()
    {
        int a = *(int*)0x4000;
        return unchecked((ushort)((long)a * 0x10000));
    }

    public static int DivideWide()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 8) >> 3));
    }

    public static int VarRight()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * 4UL) >> b));
    }

    public static int BothHalves()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        long p = (long)a * 4L;
        return unchecked((int)(p + (p >> 32) + b));
    }

    public static int WideSource()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(*(long*)0x4000 * 8));
    }

    public static int WideSourceHigh()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((*(ulong*)0x4000 >> 32) * 3UL));
    }

    public static int LoadTwice()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)*(int*)0x4000 + *(int*)0x4004) << 6));
    }

    public static int Pressure()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(a + b) * (a ^ b)) - ((long)(b - a) * (a | b))) + (a * 7) + b);
    }

    public static int SumScale()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)(a * b) + ((long)a + b) * 7));
    }

    public static int MaxStride()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((uint)a & 0x3FFu) * 0x0000000180000001UL));
    }

    public static int Sat()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((long)a * 11 < int.MinValue ? int.MinValue : (long)a * 11 > int.MaxValue ? int.MaxValue : (long)a * 11));
    }

    public static int RoundTrip()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((long)(ushort)((long)a * 769) * (long)b));
    }

    public static int IndexPressure()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked(((int*)0x4000)[(uint)a & 1] + (a + b) * ((a | b) ^ 1234));
    }

    public static int HighSigned()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> 32));
    }

    public static int HighUnsigned()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * (uint)b) >> 32));
    }

    public static int HighMixed()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * (uint)b) >> 32));
    }

    public static int HighSwapped()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(uint)a * b) >> 32));
    }

    public static int HighSignedWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(short)a * (short)b) >> 32));
    }

    public static int HighUnsignedWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(ushort)a * (ushort)b) >> 32));
    }

    public static int HighMixedWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(short)a * (ushort)b) >> 32));
    }

    public static int SignedWindow()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> b));
    }

    public static int UnsignedWindow()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * (uint)b) >> a));
    }

    public static int ProductPlus()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a * b) + (long)b * 3) >> 32));
    }

    public static int PairSquare()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * a) >> 32));
    }

    public static int Cube()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a * b) * b) >> 32));
    }

    public static int BothPairs()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((((long)a << 32) | (uint)b) * (((long)b << 32) | (uint)a)) >> 32));
    }

    public static int TrueWideLeft()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((*(long*)0x4000 * b) >> 32));
    }

    public static int MultiplySeven()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((*(long*)0x4000 * 7) >> 32));
    }

    public static int NegativeFive()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((-5L * *(long*)0x4000) >> 32));
    }

    public static int MinusOneHigh()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((-1L * *(long*)0x4000) >> 32));
    }

    public static int UpperUnsigned()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((ulong)(uint)a * 0xFFFFFFFFUL) >> 32));
    }

    public static int UpperSigned()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((-37L * a) >> 32));
    }

    public static int CrossBoundary()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((0x100000001L * b) >> 32));
    }

    public static int ScaleWindow()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 0x10000000000L) >> 32));
    }

    public static int Unextended()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((ulong)(uint)a * 4UL) >> 32));
    }

    public static int SignPropagate()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 4L) >> 32));
    }

    public static int MixedShift()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((ulong)((long)a << 7) >> 32));
    }

    public static int MaskShift()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((ulong)(uint)a << (b & 31)));
    }

    public static int RoundedUpper()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a * b) + 0x80000000L) >> 32));
    }

    public static int UpperProduct()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> 63));
    }

    public static int UpperLogical()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((ulong)((long)a * b) >> 63));
    }

    public static int BitThirtyThree()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> 33));
    }

    public static int UpperWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * (uint)b) >> 48));
    }

    public static int UpperByte()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> 56));
    }

    public static int UpperLong()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(*(long*)0x4000 >> 32));
    }

    public static int UpperBeyond()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(*(ulong*)0x4000 >> 39));
    }

    public static int ProductWindow()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)a * b) >> 16));
    }

    public static int ProductBits()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)a * (uint)b) >> 24));
    }

    public static int UpperSign()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((ulong)(long)a >> 40));
    }

    public static int SignBelow()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a << 33) >> 56));
    }

    public static int UpperScale()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((ulong)(uint)a << 19) >> 39));
    }

    public static int RoundedSigned()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)((((long)a * b) + 32768L) >> 16));
    }

    public static int UnsignedBySignedWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(ushort)a * (short)b) >> b));
    }

    public static int MixedByte()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(sbyte)a * (byte)b) >> 13));
    }

    public static int MaskedWord()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(a & 255) * (b & 65535)) >> 16));
    }

    public static int SignedWideByte()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(sbyte)a * (sbyte)b) >> 32));
    }

    public static int UnsignedWideByte()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(byte)a * (byte)b) >> 32));
    }

    public static int SmallExtended()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((ulong)(uint)(short)a * (uint)b) >> 32));
    }

    public static int SaturatedIndex()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)(ushort)a * -65535) >> 32));
    }

    public static int SignedFactor()
    {
        int a = *(int*)0x4000;
        return unchecked((int)((-65536L * (short)a) >> 32));
    }

    public static int NegativeLimit()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)(ushort)a * int.MinValue) >> 32));
    }

    public static int NonNegative()
    {
        int a = *(int*)0x4000, b = *(int*)0x4004;
        return unchecked((int)(((long)(a & int.MaxValue) * b) >> 32));
    }

    public static int SignChoice()
    {
        int a = *(int*)0x4000;
        return unchecked((int)(((long)a * 65535) >> 32));
    }

    public static int HelperSigned() => RunHelperSigned(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperSigned(int a, int b) => unchecked((int)((long)a * b >> 32));

    public static int HelperUnsigned() => RunHelperUnsigned(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperUnsigned(int a, int b) => unchecked((int)(((ulong)(uint)a * (uint)b) >> 32));

    public static int HelperShared() => RunHelperShared(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperShared(int a, int b) => unchecked((int)(((long)a * b) ^ (((long)a * b) >> 32)));

    public static int HelperWord() => RunHelperWord(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperWord(int a, int b) => unchecked((int)(((long)(short)a * (ushort)b) >> 32));

    public static int HelperNegative() => RunHelperNegative(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperNegative(int a, int b) => unchecked((int)(((long)(ushort)a * -65535) >> 32));

    public static int HelperSmall() => RunHelperSmall(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperSmall(int a, int b) => unchecked((int)(((long)a * 3) >> 32));

    public static int HelperPower() => RunHelperPower(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperPower(int a, int b) => unchecked((int)(((long)a * 65536) >> 16));

    public static int HelperMask() => RunHelperMask(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperMask(int a, int b) => unchecked((int)(((long)(a & 255) * (b & 65535)) >> 32));

    public static int HelperVariable() => RunHelperVariable(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperVariable(int a, int b) => unchecked((int)((long)a << b));

    public static int HelperPressure() => RunHelperPressure(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperPressure(int a, int b) => unchecked((int)((long)a * b) + (a & 0xFF) + ((a ^ b) >> 4) + (a - b));

    public static int HelperIndex() => RunHelperIndex(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperIndex(int a, int b) => unchecked((int)((long)(a | b) * 4L));

    public static int HelperLeftConstant() => RunHelperLeftConstant(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunHelperLeftConstant(int a, int b) => unchecked((int)((-65536L * (short)a) >> 32));

    public static int SignedHalfSum() => RunSignedHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfSum(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int SignedHalfDifference() => RunSignedHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfDifference(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int SignedHalfReverse() => RunSignedHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfReverse(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)((p >> 32) - p));
    }

    public static int SignedHalfXor() => RunSignedHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfXor(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int SignedHalfAnd() => RunSignedHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfAnd(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int SignedHalfOr() => RunSignedHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedHalfOr(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)((p >> 32) | p));
    }

    public static int UnsignedHalfSum() => RunUnsignedHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfSum(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int UnsignedHalfDifference() => RunUnsignedHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfDifference(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int UnsignedHalfReverse() => RunUnsignedHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfReverse(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)((p >> 32) - p));
    }

    public static int UnsignedHalfXor() => RunUnsignedHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfXor(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int UnsignedHalfAnd() => RunUnsignedHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfAnd(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int UnsignedHalfOr() => RunUnsignedHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedHalfOr(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)((p >> 32) | p));
    }

    public static int JoinHalfSum() => RunJoinHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfSum(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int JoinHalfDifference() => RunJoinHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfDifference(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int JoinHalfReverse() => RunJoinHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfReverse(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)((p >> 32) - p));
    }

    public static int JoinHalfXor() => RunJoinHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfXor(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int JoinHalfAnd() => RunJoinHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfAnd(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int JoinHalfOr() => RunJoinHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunJoinHalfOr(int a, int b)
    {
        var p = unchecked(((long)b << 32) | (uint)a);
        return unchecked((int)((p >> 32) | p));
    }

    public static int WordFirstHalfSum() => RunWordFirstHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfSum(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int WordFirstHalfDifference() => RunWordFirstHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfDifference(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int WordFirstHalfReverse() => RunWordFirstHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfReverse(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)((p >> 32) - p));
    }

    public static int WordFirstHalfXor() => RunWordFirstHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfXor(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int WordFirstHalfAnd() => RunWordFirstHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfAnd(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int WordFirstHalfOr() => RunWordFirstHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordFirstHalfOr(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)((p >> 32) | p));
    }

    public static int WordSecondHalfSum() => RunWordSecondHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfSum(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int WordSecondHalfDifference() => RunWordSecondHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfDifference(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int WordSecondHalfReverse() => RunWordSecondHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfReverse(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)((p >> 32) - p));
    }

    public static int WordSecondHalfXor() => RunWordSecondHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfXor(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int WordSecondHalfAnd() => RunWordSecondHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfAnd(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int WordSecondHalfOr() => RunWordSecondHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordSecondHalfOr(int a, int b)
    {
        var p = unchecked((long)(uint)a * (ushort)b);
        return unchecked((int)((p >> 32) | p));
    }

    public static int ShortHalfSum() => RunShortHalfSum(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfSum(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)(p + (p >> 32)));
    }

    public static int ShortHalfDifference() => RunShortHalfDifference(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfDifference(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)(p - (p >> 32)));
    }

    public static int ShortHalfReverse() => RunShortHalfReverse(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfReverse(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)((p >> 32) - p));
    }

    public static int ShortHalfXor() => RunShortHalfXor(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfXor(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int ShortHalfAnd() => RunShortHalfAnd(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfAnd(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)(p & (p >> 32)));
    }

    public static int ShortHalfOr() => RunShortHalfOr(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortHalfOr(int a, int b)
    {
        var p = unchecked((long)(short)a * (short)b);
        return unchecked((int)((p >> 32) | p));
    }

    public static int Q7() => RunQ7(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ7(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 7));
    }

    public static int Q9() => RunQ9(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ9(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 9));
    }

    public static int Q15() => RunQ15(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ15(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 15));
    }

    public static int Q17() => RunQ17(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ17(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 17));
    }

    public static int Q23() => RunQ23(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ23(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 23));
    }

    public static int Q25() => RunQ25(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunQ25(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 25));
    }

    public static int UnsignedQ7() => RunUnsignedQ7(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ7(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 7));
    }

    public static int UnsignedQ9() => RunUnsignedQ9(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ9(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 9));
    }

    public static int UnsignedQ15() => RunUnsignedQ15(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ15(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 15));
    }

    public static int UnsignedQ17() => RunUnsignedQ17(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ17(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 17));
    }

    public static int UnsignedQ23() => RunUnsignedQ23(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ23(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 23));
    }

    public static int UnsignedQ25() => RunUnsignedQ25(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUnsignedQ25(int a, int b)
    {
        var p = unchecked((ulong)(uint)a * (uint)b);
        return unchecked((int)(p >> 25));
    }

    public static int WordQ7() => RunWordQ7(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ7(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 7));
    }

    public static int WordQ8() => RunWordQ8(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ8(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 8));
    }

    public static int WordQ9() => RunWordQ9(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ9(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 9));
    }

    public static int WordQ15() => RunWordQ15(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ15(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 15));
    }

    public static int WordQ17() => RunWordQ17(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ17(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 17));
    }

    public static int WordQ24() => RunWordQ24(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ24(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 24));
    }

    public static int WordQ31() => RunWordQ31(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunWordQ31(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (ushort)b);
        return unchecked((int)(p >> 31));
    }

    public static int MixedQ7() => RunMixedQ7(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ7(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 7));
    }

    public static int MixedQ9() => RunMixedQ9(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ9(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 9));
    }

    public static int MixedQ15() => RunMixedQ15(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ15(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 15));
    }

    public static int MixedQ17() => RunMixedQ17(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ17(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 17));
    }

    public static int MixedQ23() => RunMixedQ23(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ23(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 23));
    }

    public static int MixedQ25() => RunMixedQ25(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ25(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 25));
    }

    public static int MixedQ32() => RunMixedQ32(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQ32(int a, int b)
    {
        var p = unchecked((long)a * (ushort)b);
        return unchecked((int)(p >> 32));
    }

    public static int ByteQ8() => RunByteQ8(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunByteQ8(int a, int b)
    {
        var p = unchecked((long)(byte)a * (uint)b);
        return unchecked((int)(p >> 8));
    }

    public static int ByteQ16() => RunByteQ16(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunByteQ16(int a, int b)
    {
        var p = unchecked((long)(byte)a * (uint)b);
        return unchecked((int)(p >> 16));
    }

    public static int ByteQ24() => RunByteQ24(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunByteQ24(int a, int b)
    {
        var p = unchecked((long)(byte)a * (uint)b);
        return unchecked((int)(p >> 24));
    }

    public static int ByteQ32() => RunByteQ32(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunByteQ32(int a, int b)
    {
        var p = unchecked((long)(byte)a * (uint)b);
        return unchecked((int)(p >> 32));
    }

    public static int KeepQ7() => RunKeepQ7(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ7(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 7) ^ a ^ b);
    }

    public static int KeepQ9() => RunKeepQ9(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ9(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 9) ^ a ^ b);
    }

    public static int KeepQ15() => RunKeepQ15(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ15(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 15) ^ a ^ b);
    }

    public static int KeepQ17() => RunKeepQ17(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ17(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 17) ^ a ^ b);
    }

    public static int KeepQ23() => RunKeepQ23(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ23(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 23) ^ a ^ b);
    }

    public static int KeepQ25() => RunKeepQ25(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunKeepQ25(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p >> 25) ^ a ^ b);
    }

    public static int HalfUsedTwice() => RunHalfUsedTwice(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunHalfUsedTwice(int a, int b)
    {
        var p = unchecked((long)(short)a * (ushort)b);
        return unchecked((int)(p + (p >> 32)) ^ (int)p);
    }

    public static int HalfWithScale() => RunHalfWithScale(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunHalfWithScale(int a, int b)
    {
        var p = unchecked((long)(uint)a * (b & 65535));
        return unchecked((int)((p ^ (p >> 32)) + 11));
    }

    public static int MixedQVariable() => RunMixedQVariable(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedQVariable(int a, int b)
    {
        var p = unchecked((long)(ushort)b * a);
        return unchecked((int)(p >> (b & 63)));
    }

    public static int MixedNegative() => RunMixedNegative(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunMixedNegative(int a, int b)
    {
        var p = unchecked((long)(ushort)a * -65537L);
        return unchecked((int)((p + b) >> 32));
    }

    public static int SharedWord() => RunSharedWord(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSharedWord(int a, int b)
    {
        var p = unchecked((long)(ushort)a * b);
        return unchecked((int)(p ^ (((long)(ushort)a * b) >> 32)));
    }

    public static int ReusedHalf() => RunReusedHalf(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunReusedHalf(int a, int b)
    {
        var p = unchecked(((long)a << 32) | (uint)b);
        return unchecked((int)(p + (p >> 32)) ^ (int)(p >> 24));
    }

    public static int HighLive() => RunHighLive(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunHighLive(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p - (p >> 32)) + (int)(p >> 34));
    }

    public static int ShortFirstUpper() => RunShortFirstUpper(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortFirstUpper(int a, int b)
    {
        var p = unchecked((long)(short)a * b);
        return unchecked((int)(p >> 32));
    }

    public static int ShortFirstFold() => RunShortFirstFold(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortFirstFold(int a, int b)
    {
        var p = unchecked((long)(short)a * b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int ShortFirstRecover() => RunShortFirstRecover(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortFirstRecover(int a, int b)
    {
        var p = unchecked((long)(short)a * b);
        return unchecked((int)((p >> 16) ^ a));
    }

    public static int ShortSecondUpper() => RunShortSecondUpper(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortSecondUpper(int a, int b)
    {
        var p = unchecked((long)(uint)a * (short)b);
        return unchecked((int)(p >> 32));
    }

    public static int ShortSecondFold() => RunShortSecondFold(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortSecondFold(int a, int b)
    {
        var p = unchecked((long)(uint)a * (short)b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int ShortSecondRecover() => RunShortSecondRecover(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShortSecondRecover(int a, int b)
    {
        var p = unchecked((long)(uint)a * (short)b);
        return unchecked((int)((p >> 16) ^ a));
    }

    public static int SByteFirstUpper() => RunSByteFirstUpper(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteFirstUpper(int a, int b)
    {
        var p = unchecked((long)(sbyte)a * (uint)b);
        return unchecked((int)(p >> 32));
    }

    public static int SByteFirstFold() => RunSByteFirstFold(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteFirstFold(int a, int b)
    {
        var p = unchecked((long)(sbyte)a * (uint)b);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int SByteFirstRecover() => RunSByteFirstRecover(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteFirstRecover(int a, int b)
    {
        var p = unchecked((long)(sbyte)a * (uint)b);
        return unchecked((int)((p >> 16) ^ a));
    }

    public static int SByteSecondUpper() => RunSByteSecondUpper(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteSecondUpper(int a, int b)
    {
        var p = unchecked((long)b * (sbyte)a);
        return unchecked((int)(p >> 32));
    }

    public static int SByteSecondFold() => RunSByteSecondFold(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteSecondFold(int a, int b)
    {
        var p = unchecked((long)b * (sbyte)a);
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int SByteSecondRecover() => RunSByteSecondRecover(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSByteSecondRecover(int a, int b)
    {
        var p = unchecked((long)b * (sbyte)a);
        return unchecked((int)((p >> 16) ^ a));
    }

    public static int SharedByteProduct() => RunSharedByteProduct(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSharedByteProduct(int a, int b)
    {
        var p = unchecked((long)(byte)a * (ushort)b);
        return unchecked((int)((p >> 32) - (long)(byte)a * (ushort)b));
    }

    public static int SeparateByteProduct() => RunSeparateByteProduct(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSeparateByteProduct(int a, int b)
    {
        var p = unchecked((long)(byte)a * (ushort)b);
        return unchecked((int)((p >> 32) - (long)(byte)b * (ushort)a));
    }

    public static int SignedThenUnsigned() => RunSignedThenUnsigned(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSignedThenUnsigned(int a, int b)
    {
        var p = unchecked((long)(short)a * b);
        return unchecked((int)(p ^ (((long)(ushort)a * b) >> 32)));
    }

    public static int SharedShort() => RunSharedShort(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSharedShort(int a, int b)
    {
        var p = unchecked((long)(short)a * b);
        return unchecked((int)(p ^ (((long)(short)a * b) >> 32)));
    }

    public static int LiveWord() => RunLiveWord(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunLiveWord(int a, int b)
    {
        var p = unchecked((long)(ushort)a * (uint)b);
        return unchecked((int)((p >> 16) ^ a));
    }

    public static int LiveByte() => RunLiveByte(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunLiveByte(int a, int b)
    {
        var p = unchecked((long)(byte)a * (uint)(a + b));
        return unchecked((int)((p >> 8) ^ a));
    }

    public static int LiveMasked() => RunLiveMasked(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunLiveMasked(int a, int b)
    {
        var p = unchecked((long)(a & 255) * (b & 65535));
        return unchecked((int)(p >> 16) + a + b);
    }

    public static int ComputedWord() => RunComputedWord(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunComputedWord(int a, int b)
    {
        var p = unchecked((long)(b | 1) * (ushort)(a + 1));
        return unchecked((int)(p ^ (p >> 32)));
    }

    public static int ShiftedWord() => RunShiftedWord(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunShiftedWord(int a, int b)
    {
        var p = unchecked((long)((a >> 16) & 65535) * (uint)(a + b));
        return unchecked((int)(p >> 32));
    }

    public static int PreviousSigned() => RunPreviousSigned(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunPreviousSigned(int a, int b)
    {
        var p = unchecked((long)(short)a * (ushort)b);
        return unchecked((int)(p + (((long)(short)b * (ushort)a) >> 16)));
    }

    public static int RetainFull() => RunRetainFull(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunRetainFull(int a, int b)
    {
        var p = unchecked((long)a * b);
        return unchecked((int)(p - (p >> 48)));
    }

    public static int RetainBoth() => RunRetainBoth(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunRetainBoth(int a, int b)
    {
        var p = unchecked((long)(sbyte)a * (byte)b);
        return unchecked((int)(p + (((long)(sbyte)b * (byte)a) >> 16)));
    }

    public static int SmallCount() => RunSmallCount(*(int*)0x4000, *(int*)0x4004);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunSmallCount(int a, int b)
    {
        var p = unchecked((long)(uint)a);
        return unchecked((int)(p >> (byte)b));
    }
}
