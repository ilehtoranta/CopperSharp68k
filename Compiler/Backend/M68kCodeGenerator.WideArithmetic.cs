/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Product = CopperSharp.Compiler.Backend.M68kProductFlags;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Input is D0:D1. Byte and word windows and the variable case
	// finish in D1. Other constant windows finish in D0.
	private void EmitShiftWindow(OpCode direction, int? immediate)
	{
		if (immediate is int count)
		{
			if (M68kWideShiftEmitter.WindowResult(_request.Cpu, count, highIsZero: false) == M68kRegister.D1)
			{
				M68kWideShiftEmitter.EmitLowWindow(_assembler, count);
				return;
			}
			switch (count)
			{
				case 23 when _request.Cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060:
					_assembler.EmitWord(0xE199); // ROL.L #8,D1
					_assembler.EmitWord(0xE188); // LSL.L #8,D0
					_assembler.EmitWord(0x1001); // MOVE.B D1,D0
					_assembler.EmitWord(0xD281); // ADD.L D1,D1
					_assembler.EmitWord(0xD180); // ADDX.L D0,D0
					break;
				case 25 when _request.Cpu != M68kCpuTarget.M68020:
					_assembler.EmitWord(0xE199); // ROL.L #8,D1
					_assembler.EmitWord(0xE188); // LSL.L #8,D0
					_assembler.EmitWord(0x1001); // MOVE.B D1,D0
					_assembler.EmitWord(0xE290); // ROXR.L #1,D0
					break;
				case 24:
					_assembler.EmitWord(0xE199); // ROL.L #8,D1
					_assembler.EmitWord(0xE188); // LSL.L #8,D0
					_assembler.EmitWord(0x1001); // MOVE.B D1,D0
					break;
				case 30:
				case 31:
					for (int i = count; i < 32; i++)
					{
						_assembler.EmitWord(0xD281); // ADD.L D1,D1
						_assembler.EmitWord(0xD180); // ADDX.L D0,D0
					}
					break;
				default:
					EmitImmediateShift(OpCodes.Shl, 4, 32 - count);
					EmitImmediateShift(OpCodes.Shr_Un, 4, count, M68kRegister.D1);
					_assembler.EmitWord(0x8081); // OR.L D1,D0
					break;
			}
			return;
		}

		M68kWideShiftEmitter.Emit(_assembler, direction, null, UniqueLabel, lowOnly: true, cpu: _request.Cpu);
	}

	private void EmitPairReduction(M68kRegister high, M68kRegister dest, OpCode operation, bool highFirst)
	{
		var low = (M68kRegister)((int)high + 1);
		var left = highFirst ? high : low;
		var right = highFirst ? low : high;
		// If the destination overlaps the subtrahend, negate the
		// reversed difference. Commutative operations need no fixup.
		bool reverse = dest == right;
		if (reverse) (left, right) = (right, left);
		EmitAllocatedMove(left, dest, M68kMachineValueWidth.Long);
		if (operation == OpCodes.Xor)
			_assembler.EmitWord((ushort)(0xB180 | (int)right << 9 | (int)dest));
		else
		{
			int opcode = operation == OpCodes.Add ? 0xD080 : operation == OpCodes.Sub ? 0x9080 :
				operation == OpCodes.And ? 0xC080 : operation == OpCodes.Or ? 0x8080 :
				throw new InvalidOperationException("Unexpected operation on the halves of a pair.");
			_assembler.EmitWord((ushort)(opcode | (int)dest << 9 | (int)right));
			if (reverse && operation == OpCodes.Sub) _assembler.EmitWord((ushort)(0x4480 | (int)dest));
		}
	}

	private void EmitWordPairProduct(Product signs)
	{
		if (signs == Product.Unsigned)
		{
			_assembler.EmitWord(0xC2C0); // MULU.W D0,D1
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			return;
		}
		if (signs == Product.Signed)
			_assembler.EmitWord(0xC3C0); // MULS.W D0,D1
		else
		{
			// A signed word times an unsigned word fits a signed long.
			// Bias the unsigned input by -32768 and restore the missing
			// term with the sign-extended signed word shifted left 15.
			if (signs == Product.SignedRight) _assembler.EmitWord(0xC141); // EXG D0,D1
			_assembler.EmitWord(0x0A41); _assembler.EmitWord(0x8000); // EORI.W #$8000,D1
			_assembler.EmitWord(0xC3C0); // MULS.W D0,D1
			_assembler.EmitWord(0x4840); // SWAP D0
			_assembler.EmitWord(0x4240); // CLR.W D0
			_assembler.EmitWord(0xE280); // ASR.L #1,D0
			_assembler.EmitWord(0xD280); // ADD.L D0,D1
		}
		_assembler.EmitWord(0x5BC0); // SMI D0
		EmitAllocatedSignExtendByte(M68kRegister.D0);
	}

	// Compute modulo 2^48. A negative word subtracts the long
	// operand from the upper partial product. A negative long
	// subtracts the word from bits 32..47. After adding the low
	// partial product, the top word including the carry has the
	// correct sign for either mixed or signed multiplication.
	private void EmitWordByLong(bool first, Product signs)
	{
		bool signed = (signs & Product.Signed) != 0;
		if (first)
		{
			_assembler.EmitWord(0x2401); // MOVE.L D1,D2
			_assembler.EmitWord(0x4842); // SWAP D2
			_assembler.EmitWord(0xC4C0); // MULU.W D0,D2
			if ((signs & Product.SignedLeft) != 0) Correct(0x4A40, 0x9481); // TST.W D0 / SUB.L D1,D2
			_assembler.EmitWord(0x4842); // SWAP D2
			if ((signs & Product.SignedRight) != 0) Correct(0x4A81, 0x9440); // TST.L D1 / SUB.W D0,D2
			_assembler.EmitWord(0xC2C0); // MULU.W D0,D1
			if (!signed) _assembler.EmitWord(0x7000); // MOVEQ #0,D0
			_assembler.EmitWord(0x3002); // MOVE.W D2,D0
			_assembler.EmitWord(0x4242); // CLR.W D2
			_assembler.EmitWord(0xD282); // ADD.L D2,D1
		}
		else
		{
			_assembler.EmitWord(0x2400); // MOVE.L D0,D2
			_assembler.EmitWord(0x4840); // SWAP D0
			_assembler.EmitWord(0xC0C1); // MULU.W D1,D0
			if ((signs & Product.SignedRight) != 0) Correct(0x4A41, 0x9082); // TST.W D1 / SUB.L D2,D0
			_assembler.EmitWord(0x4840); // SWAP D0
			if ((signs & Product.SignedLeft) != 0) Correct(0x4A82, 0x9041); // TST.L D2 / SUB.W D1,D0
			_assembler.EmitWord(0xC2C2); // MULU.W D2,D1
			_assembler.EmitWord(0x3400); // MOVE.W D0,D2
			_assembler.EmitWord(0x4240); // CLR.W D0
			_assembler.EmitWord(0xD280); // ADD.L D0,D1
			if (!signed) _assembler.EmitWord(0x7000); // MOVEQ #0,D0
		}
		_assembler.EmitWord(0xD142); // ADDX.W D2,D0
		if (signed) _assembler.EmitWord(0x48C0); // EXT.L D0

		void Correct(ushort test, ushort subtract)
		{
			var done = UniqueLabel("word_product_positive");
			_assembler.EmitWord(test);
			_assembler.EmitBranch(M68kCondition.Plus, done);
			_assembler.EmitWord(subtract);
			_assembler.Mark(done);
		}
	}

	private void EmitLongPairProduct(Product signs)
	{
		bool native = _request.Cpu is M68kCpuTarget.M68020 or M68kCpuTarget.M68040;
		if ((signs & Product.WordMask) != 0)
		{
			EmitWordByLong((signs & Product.WordLeft) != 0, signs);
			return;
		}
		if (native && signs is Product.Unsigned or Product.Signed)
		{
			_assembler.EmitWord(0x4C00); // MULS/U.L D0,D0:D1
			_assembler.EmitWord(signs == Product.Signed ? (ushort)0x1C00 : (ushort)0x1400);
			return;
		}

		// A negative signed input differs from its unsigned value
		// by -2^32. Adjust only the upper half of the product.
		if ((signs & Product.Signed) != 0)
		{
			_assembler.EmitWord(0x7800); // MOVEQ #0,D4
			if ((signs & Product.SignedLeft) != 0) Adjust(0);
			if ((signs & Product.SignedRight) != 0) Adjust(1);
		}
		if (native)
		{
			_assembler.EmitWord(0x4C00); _assembler.EmitWord(0x1400); // MULU.L D0,D0:D1
		}
		else
		{
			// Shift the remaining multiplier out of D1 as bits of
			// the result enter it. On a skipped add X is already
			// clear. Otherwise rotate the carry into the high bit.
			var bit = UniqueLabel("long_product_bit");
			var skip = UniqueLabel("long_product_skip");
			_assembler.EmitWord(0x2400); // MOVE.L D0,D2
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			_assembler.EmitWord(0x761F); // MOVEQ #31,D3
			_assembler.EmitWord(0xE289); // LSR.L #1,D1
			_assembler.Mark(bit);
			_assembler.EmitBranch(M68kCondition.CarryClear, skip);
			_assembler.EmitWord(0xD082); // ADD.L D2,D0
			_assembler.Mark(skip);
			_assembler.EmitWord(0xE290); // ROXR.L #1,D0
			_assembler.EmitWord(0xE291); // ROXR.L #1,D1
			_assembler.EmitDbra(3, bit);
		}
		if ((signs & Product.Signed) != 0) _assembler.EmitWord(0xD084); // ADD.L D4,D0
		if ((signs & Product.NegativeConstant) != 0) _assembler.EmitWord(0x9082); // SUB.L D2,D0 for a negative constant

		void Adjust(int reg)
		{
			var done = UniqueLabel("long_product_positive");
			_assembler.EmitWord((ushort)(0x4A80 | reg)); // TST.L Dn
			_assembler.EmitBranch(M68kCondition.Plus, done);
			_assembler.EmitWord((ushort)(0x9880 | (reg ^ 1))); // SUB.L Dm,D4
			_assembler.Mark(done);
		}
	}

	private void EmitFullPairProduct()
	{
		// For (ah:al) * (bh:bl) modulo 2^64 the cross products
		// only need 32 bits. The low product supplies both halves.
		_assembler.EmitWord(0x4C03); _assembler.EmitWord(0x0000); // MULU.L D3,D0
		_assembler.EmitWord(0x4C01); _assembler.EmitWord(0x2000); // MULU.L D1,D2
		_assembler.EmitWord(0xD480); // ADD.L D0,D2
		_assembler.EmitWord(0x4C03); _assembler.EmitWord(0x1400); // MULU.L D3,D0:D1
		_assembler.EmitWord(0xD082); // ADD.L D2,D0
	}
}
