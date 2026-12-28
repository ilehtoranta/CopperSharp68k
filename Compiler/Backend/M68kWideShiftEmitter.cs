/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;

namespace CopperSharp.Compiler.Backend;

// D0:D1 contains the high and low halves. D2 holds the count or a scratch value.
// A variable full-width shift can also use D3. Model these clobbers in the IR.
internal static class M68kWideShiftEmitter
{
	// The extracted low half is either assembled in D1 or formed
	// in D0 by combining the shifted halves. Keep the allocator and
	// emitter in agreement when changing the target-specific choice.
	internal static M68kRegister WindowResult(M68kCpuTarget cpu, int? count, bool highIsZero)
	{
		bool low = highIsZero ? cpu != M68kCpuTarget.M68020 || count is < 9 or 16 :
			count is null or 8 or 15 or 16 ||
			count == 7 && cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 ||
			count is 9 or 17 && cpu != M68kCpuTarget.M68020;
		return low ? M68kRegister.D1 : M68kRegister.D0;
	}

	// Extract the 32-bit slice starting just below, on, or just
	// above a byte or word boundary. ADD captures the last bit below
	// the boundary in X. MOVE, SWAP and ROR preserve X until ADDX.
	internal static void EmitLowWindow(M68kAssembler assembler, int count)
	{
		bool word = count >= 15;
		int delta = count - (word ? 16 : 8);
		if (delta == -1)
			assembler.EmitWord(word ? (ushort)0xD241 : (ushort)0xD201); // ADD.W/B D1,D1
		else if (delta == 1)
		{
			assembler.EmitWord(0xE288); // LSR.L #1,D0
			assembler.EmitWord(0xE291); // ROXR.L #1,D1
		}
		else if (delta != 0) throw new ArgumentOutOfRangeException(nameof(count));

		assembler.EmitWord(word ? (ushort)0x3200 : (ushort)0x1200); // MOVE.W/B D0,D1
		assembler.EmitWord(word ? (ushort)0x4841 : (ushort)0xE099); // SWAP D1 / ROR.L #8,D1
		if (delta == -1) assembler.EmitWord(0xD381); // ADDX.L D1,D1
	}

	internal static void Emit(M68kAssembler assembler, OpCode operation, int? immediate,
		Func<string, string> uniqueLabel, bool lowOnly, M68kCpuTarget cpu)
	{
		if (operation != OpCodes.Shl && operation != OpCodes.Shr && operation != OpCodes.Shr_Un)
			throw new ArgumentOutOfRangeException(nameof(operation));
		var left = operation == OpCodes.Shl;
		var arithmetic = operation == OpCodes.Shr;
		if (immediate is { } value)
		{
			var count = value & 63;
			if (count <= 3)
			{
				for (var bit = 0; bit < count; bit++) PairBit();
			}
			else if (count == 15 || count == 7 && (!left || cpu == M68kCpuTarget.M68000))
			{
				// Move the byte/word across the boundary, retaining
				// the adjacent bit in X across the transfer.
				if (left)
				{
					if (count == 7) ShiftByte(true);
					else ShiftWord(true);
					assembler.EmitWord(0xE290); // ROXR.L #1,D0
					assembler.EmitWord(0xE291); // ROXR.L #1,D1
				}
				else
				{
					EmitLowWindow(assembler, count);
					HalfImmediate(operation, 0, count);
				}
			}
			else if (count is 8 or 9 or 10 or 16 || count is 17 or 18 && (!left || cpu == M68kCpuTarget.M68000))
			{
				if (count >= 16) ShiftWord();
				else ShiftByte();
				for (int bit = 0; bit < (count & 7); bit++) PairBit();
			}
			else if (count == 31 && (!left || cpu != M68kCpuTarget.M68020)) ShiftThirtyOne();
			else if (count >= 32)
			{
				if (!left && cpu == M68kCpuTarget.M68020 && count is > 40 and not 48)
				{
					assembler.EmitWord(arithmetic ? (ushort)0xEBC0 : (ushort)0xE9C0);
					assembler.EmitWord((ushort)(0x1000 | (64 - count))); // BFEXTS/U D0{0:width},D1
				}
				else
				{
					assembler.EmitWord(left ? (ushort)0x2001 : (ushort)0x2200); // MOVE.L D1,D0 / D0,D1
					// Leave exact word shifts and long 68000 shifts for
					// late SWAP and rotate selection.
					bool scratch = count != 48 && (cpu != M68kCpuTarget.M68000 || count < 58);
					HalfImmediate(operation, left ? 0 : 1, count - 32, scratch);
				}
				if (left) assembler.EmitWord(0x4281); // CLR.L D1
				else FillHigh();
			}
			else if (left)
			{
				assembler.EmitWord(0x2401); // MOVE.L D1,D2
				HalfImmediate(OpCodes.Shl, 0, count);
				HalfImmediate(OpCodes.Shr_Un, 2, 32 - count);
				assembler.EmitWord(0x8082); // OR.L D2,D0
				HalfImmediate(OpCodes.Shl, 1, count);
			}
			else
			{
				assembler.EmitWord(0x2400); // MOVE.L D0,D2
				HalfImmediate(OpCodes.Shl, 2, 32 - count);
				HalfImmediate(OpCodes.Shr_Un, 1, count);
				assembler.EmitWord(0x8282); // OR.L D2,D1
				HalfImmediate(operation, 0, count);
			}
			return;
		}

		var done = uniqueLabel("wide_shift_done");
		var general = uniqueLabel("wide_shift_general");
		var wide = uniqueLabel("wide_shift_high_half");
		var smallLoop = uniqueLabel("wide_shift_small");
		// D2 is scratch. The tests and count arithmetic need only six
		// low bits, including the complementary shift of the other half.
		assembler.EmitWord(0x0242); assembler.EmitWord(63); // ANDI.W #63,D2
		assembler.EmitBranch(M68kCondition.Equal, done);
		// With variable counts the best cutoff for a one-bit loop
		// depends on both the processor and the live result halves.
		bool later = cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060;
		bool shiftFirst = later && !left && (lowOnly || arithmetic);
		ushort limit = cpu == M68kCpuTarget.M68000 ? (ushort)4 :
			later && !shiftFirst ? (ushort)3 : (ushort)2;
		assembler.EmitWord(0x0C42); assembler.EmitWord(limit); // CMPI.W #limit,D2
		assembler.EmitBranch(M68kCondition.CarryClear, general);
		assembler.Mark(smallLoop);
		PairBit();
		if (limit > 2)
		{
			assembler.EmitWord(0x5342); // SUBQ.W #1,D2
			assembler.EmitBranch(M68kCondition.NotEqual, smallLoop);
		}
		assembler.EmitBranch(M68kCondition.True, done);
		assembler.Mark(general);
		if (shiftFirst)
		{
			// A count of 32 or more leaves the correct sign in D0.
			// Retain the original upper half only for the cross term.
			int high = lowOnly ? 0 : 3;
			if (!lowOnly)
			{
				assembler.EmitWord(0x2600); // MOVE.L D0,D3
				HalfRegister(operation, 0);
			}
			HalfRegister(OpCodes.Shr_Un, 1);
			assembler.EmitWord(0x0442); assembler.EmitWord(32); // SUBI.W #32,D2
			assembler.EmitBranch(M68kCondition.CarryClear, wide);
			assembler.EmitWord(0x4442); // NEG.W D2
			HalfRegister(OpCodes.Shl, high);
			assembler.EmitWord((ushort)(0x8280 | high)); // OR.L D0/D3,D1
			assembler.EmitBranch(M68kCondition.True, done);
			assembler.Mark(wide);
			assembler.EmitWord((ushort)(0x2200 | high)); // MOVE.L D0/D3,D1
			HalfRegister(operation, 1);
			assembler.Mark(done);
			return;
		}

		if (cpu == M68kCpuTarget.M68000)
		{
			assembler.EmitWord(0x0C42); assembler.EmitWord(32); // CMPI.W #32,D2
			assembler.EmitBranch(M68kCondition.CarryClear, wide);
		}
		else
		{
			// BCLR tests the old bit and leaves the count modulo 32.
			assembler.EmitWord(0x0882); assembler.EmitWord(5); // BCLR #5,D2
			assembler.EmitBranch(M68kCondition.NotEqual, wide);
		}
		if (lowOnly && !left)
		{
			HalfRegister(OpCodes.Shr_Un, 1);
			Complement();
			HalfRegister(OpCodes.Shl, 0);
			assembler.EmitWord(0x8280); // OR.L D0,D1
		}
		else
		{
			assembler.EmitWord(left ? (ushort)0x2601 : (ushort)0x2600); // MOVE.L D1/D0,D3
			HalfRegister(operation, 0);
			HalfRegister(left ? operation : OpCodes.Shr_Un, 1);
			Complement();
			HalfRegister(left ? OpCodes.Shr_Un : OpCodes.Shl, 3);
			assembler.EmitWord(left ? (ushort)0x8083 : (ushort)0x8283); // OR.L D3,D0/D1
		}
		assembler.EmitBranch(M68kCondition.True, done);
		assembler.Mark(wide);
		if (cpu == M68kCpuTarget.M68000)
		{
			assembler.EmitWord(0x0442); assembler.EmitWord(32); // SUBI.W #32,D2
		}
		assembler.EmitWord(left ? (ushort)0x2001 : (ushort)0x2200);
		HalfRegister(left ? OpCodes.Shl : operation, left ? 0 : 1);
		if (left) assembler.EmitWord(0x4281);
		else if (!lowOnly) FillHigh();
		assembler.Mark(done);

		void ShiftByte(bool capture = false)
		{
			if (left)
			{
				assembler.EmitWord(0xE198); // ROL.L #8,D0
				assembler.EmitWord(0xE199); // ROL.L #8,D1
				if (capture) assembler.EmitWord(0xE208); // LSR.B #1,D0
				assembler.EmitWord(0x1001); // MOVE.B D1,D0
				assembler.EmitWord(0x4201); // CLR.B D1
			}
			else
			{
				EmitLowWindow(assembler, 8);
				HalfImmediate(operation, 0, 8);
			}
		}

		void ShiftWord(bool capture = false)
		{
			if (left)
			{
				assembler.EmitWord(0x4840); // SWAP D0
				assembler.EmitWord(0x4841); // SWAP D1
				if (capture) assembler.EmitWord(0xE248); // LSR.W #1,D0
				assembler.EmitWord(0x3001); // MOVE.W D1,D0
				assembler.EmitWord(0x4241); // CLR.W D1
			}
			else
			{
				EmitLowWindow(assembler, 16);
				HalfImmediate(operation, 0, 16);
			}
		}

		void ShiftThirtyOne()
		{
			if (left)
			{
				assembler.EmitWord(0xE288); // LSR.L #1,D0
				assembler.EmitWord(0xE291); // ROXR.L #1,D1
				assembler.EmitWord(0x2001); // MOVE.L D1,D0
				assembler.EmitWord(0x7200); // MOVEQ #0,D1
				assembler.EmitWord(0xE291); // ROXR.L #1,D1
			}
			else
			{
				assembler.EmitWord(0xD281); // ADD.L D1,D1
				assembler.EmitWord(0xD180); // ADDX.L D0,D0
				assembler.EmitWord(0x2200); // MOVE.L D0,D1
				if (arithmetic) assembler.EmitWord(0x9180); // SUBX.L D0,D0
				else
				{
					assembler.EmitWord(0x7000); // MOVEQ #0,D0
					assembler.EmitWord(0xD180); // ADDX.L D0,D0
				}
			}
		}

		void Complement()
		{
			assembler.EmitWord(0x4442); // NEG.W D2
			assembler.EmitWord(0x0642); assembler.EmitWord(32); // ADDI.W #32,D2
		}
		void FillHigh()
		{
			if (!arithmetic) assembler.EmitWord(0x4280); // CLR.L D0
			else if (cpu != M68kCpuTarget.M68000)
			{
				assembler.EmitWord(0x741F); // MOVEQ #31,D2
				HalfRegister(OpCodes.Shr, 0);
			}
			else
			{
				assembler.EmitWord(0xD080); // ADD.L D0,D0
				assembler.EmitWord(0x9180); // SUBX.L D0,D0
			}
		}
		void PairBit()
		{
			assembler.EmitWord(left ? (ushort)0xD281 : arithmetic ? (ushort)0xE280 : (ushort)0xE288);
			assembler.EmitWord(left ? (ushort)0xD180 : (ushort)0xE291);
		}
		void HalfRegister(OpCode op, int register) =>
			assembler.EmitWord((ushort)((Base(op) & ~(7 << 9)) | (2 << 9) | 0x20 | register));
		void HalfImmediate(OpCode op, int register, int count, bool scratch = false)
		{
			if (count >= 16 && cpu == M68kCpuTarget.M68000)
			{
				if (op == OpCodes.Shr_Un) assembler.EmitWord((ushort)(0x4240 | register)); // CLR.W Dn
				assembler.EmitWord((ushort)(0x4840 | register)); // SWAP Dn
				if (op == OpCodes.Shl) assembler.EmitWord((ushort)(0x4240 | register)); // CLR.W Dn
				if (op == OpCodes.Shr) assembler.EmitWord((ushort)(0x48C0 | register)); // EXT.L Dn
				count -= 16;
			}
			if (scratch && count > 8)
			{
				assembler.EmitWord((ushort)(0x7400 | count)); // MOVEQ #count,D2
				HalfRegister(op, register);
				return;
			}
			while (count != 0)
			{
				var chunk = Math.Min(count, 8);
				assembler.EmitWord((ushort)((Base(op) & ~(7 << 9)) | ((chunk & 7) << 9) | register));
				count -= chunk;
			}
		}
		static int Base(OpCode op) => op == OpCodes.Shl ? 0xE388 : op == OpCodes.Shr ? 0xE280 : 0xE288;
	}
}
