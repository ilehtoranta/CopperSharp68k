/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;

namespace CopperSharp.Compiler.Backend;

// D0:D1 holds the product. D2:D3 is available in place of the old
// multiplier. Every pair step is two instructions and four bytes.
internal static class M68kWideScale
{
	internal static bool Fits(long factor)
	{
		if (factor is 0 or 1 or < -64 or > 64) return false;
		int n = Math.Abs((int)factor);
		int bytes = (factor < 0 ? 4 : 0) + (BitOperations.IsPow2(n) ? 0 : 4);
		while (n > 1)
		{
			// The final copies of the loop result can disappear. Count
			// only the 24 bytes of the loop and its initialization.
			bytes += 4;
			if (bytes > 24) return false;
			n = Previous(n);
		}
		return true;
	}

	// For odd factors, use the even neighbour divisible by four,
	// except that three is cheaper as two plus one.
	private static int Previous(int n) =>
		(n & 1) == 0 ? n >> 1 : (n & 3) == 3 && n != 3 ? n + 1 : n - 1;

	internal static void Emit(M68kAssembler assembler, int factor)
	{
		int magnitude = Math.Abs(factor);
		if (!BitOperations.IsPow2(magnitude))
		{
			assembler.EmitWord(0x2400); // MOVE.L D0,D2
			assembler.EmitWord(0x2601); // MOVE.L D1,D3
		}
		Product(magnitude);
		if (factor < 0)
		{
			assembler.EmitWord(0x4481); // NEG.L D1
			assembler.EmitWord(0x4080); // NEGX.L D0
		}

		void Product(int n)
		{
			if (n == 1) return;
			int prior = Previous(n);
			Product(prior);
			if ((n & 1) == 0)
			{
				assembler.EmitWord(0xD281); // ADD.L D1,D1
				assembler.EmitWord(0xD180); // ADDX.L D0,D0
			}
			else
			{
				assembler.EmitWord(n > prior ? (ushort)0xD283 : (ushort)0x9283); // ADD/SUB.L D3,D1
				assembler.EmitWord(n > prior ? (ushort)0xD182 : (ushort)0x9182); // ADDX/SUBX.L D2,D0
			}
		}
	}
}
