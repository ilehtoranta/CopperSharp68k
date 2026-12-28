/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Input is D0:D1. Byte and word windows and the variable case
	// finish in D1. Other constant windows finish in D0.
	private void EmitShiftWindow(OpCode direction, int? immediate)
	{
		if (immediate is int count)
		{
			switch (count)
			{
				case 8:
					_assembler.EmitWord(0x1200); // MOVE.B D0,D1
					_assembler.EmitWord(0xE099); // ROR.L #8,D1
					break;
				case 16:
					_assembler.EmitWord(0x3200); // MOVE.W D0,D1
					_assembler.EmitWord(0x4841); // SWAP D1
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

		M68kWideShiftEmitter.Emit(_assembler, direction, null, UniqueLabel, lowOnly: true);
	}

	private void EmitWordPairProduct(int signs)
	{
		if (signs == 0)
		{
			_assembler.EmitWord(0xC2C0); // MULU.W D0,D1
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			return;
		}
		if (signs == 3)
			_assembler.EmitWord(0xC3C0); // MULS.W D0,D1
		else
		{
			// A signed word times an unsigned word fits a signed long.
			// Bias the unsigned input by -32768 and restore the missing
			// term with the sign-extended signed word shifted left 15.
			if (signs == 2) _assembler.EmitWord(0xC141); // EXG D0,D1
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

	// D0 and D1 are the two long operands. Sign bits 0 and 1
	// describe their independent extensions to 64 bits. Bit 2 marks a
	// known negative second input in the software multiply.
	private void EmitLongPairProduct(int signs)
	{
		bool native = _request.Cpu is M68kCpuTarget.M68020 or M68kCpuTarget.M68040;
		if (native && signs is 0 or 3)
		{
			_assembler.EmitWord(0x4C00); // MULS/U.L D0,D0:D1
			_assembler.EmitWord(signs == 3 ? (ushort)0x1C00 : (ushort)0x1400);
			return;
		}

		// A negative signed input differs from its unsigned value
		// by -2^32. Adjust only the upper half of the product.
		if ((signs & 3) != 0)
		{
			_assembler.EmitWord(0x7800); // MOVEQ #0,D4
			if ((signs & 1) != 0) Adjust(0);
			if ((signs & 2) != 0) Adjust(1);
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
		if ((signs & 3) != 0) _assembler.EmitWord(0xD084); // ADD.L D4,D0
		if ((signs & 4) != 0) _assembler.EmitWord(0x9082); // SUB.L D2,D0 for a negative constant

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
