/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? FoldPackedDeadTests(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var code = GetExecutableInstructionStream();
		var cuts = new List<(int Offset, int Count)>();
		for (var i = 0; i + 1 < code.Count; i++)
		{
			var test = code[i];
			if (!test.IsDecoded || test.Length != 2 || test.Offset <= packed.Slot ||
				(test.Opcode & 0xFFF8) is not (0x4A00 or 0x4A40 or 0x4A80) ||
				entries.Contains(test.Offset) || TryGetInstructionEffects(test.Offset, out _))
				continue;

			// TST Dn affects only NZVC. Follow contiguous MOVEA instructions
			// until an instruction replaces all four flags without reading them.
			var next = test.Offset + 2;
			for (var j = i + 1; j < code.Count; j++)
			{
				var write = code[j];
				if (!write.IsDecoded || write.Offset != next || next >= packed.Method ||
					TryGetInstructionEffects(next, out _)) break;
				var op = write.Opcode;
				if ((op & 0xF1C0) is 0x2040 or 0x3040)
				{
					next += write.Length;
					continue;
				}

				// MOVE, MOVEQ, EXT, register TST, and ordinary ALU operations
				// with a data-register destination. Exclude ADDA, SUBA, MUL/DIV
				// and the opposite direction encodings shared with ADDX/SUBX.
				if ((op >> 12) is 1 or 2 or 3 || (op & 0xF100) == 0x7000 ||
					(op & 0xFFF8) is 0x4880 or 0x48C0 or 0x4A00 or 0x4A40 or 0x4A80 ||
					((op & 0xC0) != 0xC0 && (op & 0xF100) is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000))
					cuts.Add((test.Offset, 2));
				break;
			}
		}
		return cuts.Count == 0 ? null : RemovePackedInstructions(packed, cuts, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets));
	}

	private HunkFunctionTableLayout? FoldPackedBooleanMasks(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var code = GetExecutableInstructionStream();
		var cuts = new List<(int Offset, int Count)>();
		for (var i = 2; i < code.Count; i++)
		{
			var set = code[i - 2];
			var neg = code[i - 1];
			var mask = code[i];
			var reg = set.Opcode & 7;
			if (!set.IsDecoded || !neg.IsDecoded || !mask.IsDecoded ||
				set.Offset <= packed.Slot || mask.Offset + 6 > packed.Method ||
				set.Length != 2 || neg.Length != 2 || mask.Length != 6 ||
				set.Offset + 2 != neg.Offset || neg.Offset + 2 != mask.Offset ||
				(set.Opcode & 0xF0F8) != 0x50C0 || neg.Opcode != (0x4400 | reg) ||
				mask.Opcode != (0x0280 | reg) || _buffer.ReadLong(mask.Offset + 2) != 255 ||
				TryGetInstructionEffects(set.Offset, out _) || TryGetInstructionEffects(neg.Offset, out _) ||
				TryGetInstructionEffects(mask.Offset, out _))
				continue;

			var safe = true;
			for (var offset = neg.Offset; offset < mask.Offset + 6; offset += 2)
				if (entries.Contains(offset) || operands.Contains(offset)) safe = false;
			if (safe) cuts.Add((mask.Offset + 4, 2));
		}
		if (cuts.Count == 0 || RemovePackedInstructions(packed, cuts, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets)) is not { } adjusted) return null;

		// Scc followed by NEG.B leaves exactly 0 or 1. Sign extension
		// therefore zero-extends too, with identical NZVC and unchanged X.
		for (var i = 0; i < cuts.Count; i++)
		{
			var offset = cuts[i].Offset - 4 - 2 * i;
			var reg = _buffer.ReadWord(offset) & 7;
			_buffer.WriteWord(offset, 0x4880 | reg);
			_buffer.WriteWord(offset + 2, 0x48C0 | reg);
		}
		return adjusted;
	}

	private HunkFunctionTableLayout? FoldPackedUnsignedLoads(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var code = GetExecutableInstructionStream();
		var cuts = new List<(int Offset, int Count)>();
		var loads = new List<(int Start, int Opcode, int Displacement)>();
		for (var i = 1; i < code.Count; i++)
		{
			var load = code[i - 1];
			var mask = code[i];
			var start = load.Offset;
			var op = load.Opcode;
			var reg = (op >> 9) & 7;
			var mode = (op >> 3) & 7;
			// Clearing Dn first is safe only when the source cannot read it.
			if (!load.IsDecoded || !mask.IsDecoded || (op & 0xF1C0) is not (0x1000 or 0x3000) ||
				mode is not (0 or 2 or 5) || (mode == 0 && (op & 7) == reg) ||
				load.Length != (mode == 5 ? 4 : 2) || mask.Offset != start + load.Length ||
				mask.Opcode != (0x0280 | reg) || mask.Length != 6 ||
				start <= packed.Slot || mask.Offset + 6 > packed.Method ||
				TryGetInstructionEffects(start, out _) || TryGetInstructionEffects(mask.Offset, out _) ||
				_buffer.ReadLong(mask.Offset + 2) != ((op >> 12) == 1 ? 255 : 65535))
				continue;

			var safe = true;
			for (var offset = start + 2; offset < mask.Offset + 6; offset += 2)
				if (entries.Contains(offset) || operands.Contains(offset)) safe = false;
			if (!safe) continue;
			loads.Add((start, op, mode == 5 ? _buffer.ReadWord(start + 2) : 0));
			cuts.Add((mask.Offset + 4, 2));
		}
		if (cuts.Count == 0 || RemovePackedInstructions(packed, cuts, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets)) is not { } adjusted) return null;

		// MOVEQ clears the high bits. Keep the original read, then restore
		// ANDI.L flags from the full result (including N for $80/$8000).
		for (var i = 0; i < loads.Count; i++)
		{
			var (start, op, displacement) = loads[i];
			var offset = start - 2 * i;
			_buffer.WriteWord(offset, 0x7000 | (op & 0x0E00));
			_buffer.WriteWord(offset + 2, op);
			if (((op >> 3) & 7) == 5) _buffer.WriteWord(offset + 4, displacement);
			_buffer.WriteWord(cuts[i].Offset - 2 * i - 2, 0x4A80 | ((op >> 9) & 7));
		}
		return adjusted;
	}

	private HunkFunctionTableLayout? FoldPackedStoreMasks(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var code = GetExecutableInstructionStream();
		var cuts = new List<(int Offset, int Count)>();
		for (var i = 0; i + 2 < code.Count; i++)
		{
			var mask = code[i];
			var start = mask.Offset;
			if (!mask.IsDecoded || mask.Length != 6 || (mask.Opcode & 0xFFF8) != 0x0280 ||
				start <= packed.Slot || entries.Contains(start) || entries.Contains(start + 2) ||
				entries.Contains(start + 4) || operands.Contains(start + 2) || operands.Contains(start + 4) ||
				TryGetInstructionEffects(start, out _))
				continue;

			// A byte/word store through An observes only the retained bits
			// and replaces NZVC. Both ANDI and MOVE leave X unchanged.
			var reg = mask.Opcode & 7;
			var store = code[i + 1];
			var width = _buffer.ReadLong(start + 2) switch { 255 => 0x1000, 65535 => 0x3000, _ => 0 };
			if (width == 0 || !store.IsDecoded || store.Offset != start + 6 ||
				(store.Opcode & 0xF03F) != (width | reg) || ((store.Opcode >> 6) & 7) is not (2 or 5) ||
				TryGetInstructionEffects(store.Offset, out _))
				continue;

			// Follow only address-register copies until a complete write to
			// Dn. Indexed addressing could read Dn, so exclude it throughout.
			var next = store.Offset + store.Length;
			for (var j = i + 2; j < code.Count; j++)
			{
				var write = code[j];
				if (!write.IsDecoded || write.Offset != next || next >= packed.Method ||
					TryGetInstructionEffects(next, out _)) break;
				var op = write.Opcode;
				if ((op & 0xF1F8) == 0x2048)
				{
					next += write.Length;
					continue;
				}
				if (((op >> 9) & 7) == reg && ((op & 0xF100) == 0x7000 ||
					((op & 0xF1C0) == 0x2000 && (op & 63) != reg && ((op >> 3) & 7) <= 5)))
					cuts.Add((start, 6));
				break;
			}
		}
		return cuts.Count == 0 ? null : RemovePackedInstructions(packed, cuts, 6,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets));
	}

	private HunkFunctionTableLayout? FoldPackedRegisterMasks(HunkFunctionTableLayout packed)
	{
		const int instructionBytes = 6;
		var instructions = GetExecutableInstructionStream();
		var destinations = GetInstructionRewriteDestinations();
		destinations.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var masks = new List<(int Offset, int Count)>();
		for (var i = 1; i < instructions.Count; i++)
		{
			var first = instructions[i - 1];
			var repeated = instructions[i];
			var source = repeated.Offset;
			if (!first.IsDecoded || !repeated.IsDecoded || first.Length != instructionBytes ||
				repeated.Length != instructionBytes || first.Offset + instructionBytes != source ||
				(first.Opcode & 0xFFF8) != 0x0280 || first.Opcode != repeated.Opcode ||
				packed.Place(first.Offset) + instructionBytes != packed.Place(source) ||
				(source >= packed.Method && source < packed.MethodEnd) ||
				HasFixup(first.Offset) || HasFixup(source) ||
				TryGetInstructionEffects(first.Offset, out _) || TryGetInstructionEffects(source, out _) ||
				_buffer.ReadLong(first.Offset + 2) != _buffer.ReadLong(source + 2))
				continue;

			// ANDI.L to a data register sets the same result and flags on
			// both executions. An entry into the second mask still needs it.
			if (!destinations.Contains(source) && !destinations.Contains(source + 2) &&
				!destinations.Contains(source + 4))
				masks.Add((source, instructionBytes));
		}
		if (masks.Count == 0) return null;
		return RemovePackedInstructions(packed, masks, instructionBytes, nameof(M68kCodeSizeOptions.FoldRepeatedRegisterMasks));

		bool HasFixup(int source) => operands.Contains(source + 2) || operands.Contains(source + 4);
	}

	private HunkFunctionTableLayout? FoldPackedMaskedNegations(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var code = GetExecutableInstructionStream();
		var cuts = new List<(int Offset, int Count)>();
		for (var i = 0; i + 3 < code.Count; i++)
		{
			var start = code[i].Offset;
			var reg = code[i].Opcode & 7;
			if (start <= packed.Slot || start + 12 > packed.Method ||
				code[i].Opcode != (0x4880 | reg) || code[i + 1].Opcode != (0x48C0 | reg) ||
				code[i + 2].Opcode != (0x4480 | reg) || code[i + 3].Opcode != (0x0280 | reg) ||
				code[i + 3].Length != 6 || code[i + 3].Offset != start + 6 ||
				_buffer.ReadLong(start + 8) != 255)
				continue;

			var valid = true;
			for (var j = 0; j < 4; j++)
			{
				var op = code[i + j];
				if (!op.IsDecoded || op.Offset != start + 2 * j || TryGetInstructionEffects(op.Offset, out _))
					valid = false;
			}
			for (var offset = start; offset < start + 12; offset += 2)
				if (entries.Contains(offset) || operands.Contains(offset)) valid = false;
			if (valid) cuts.Add((start, 4));
		}

		if (cuts.Count == 0 || RemovePackedInstructions(packed, cuts, 4,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets)) is not { } adjusted) return null;

		// NEG.B has the same low byte and X as NEG.L of the sign-extended
		// byte. ANDI.L #255 clears the upper bits and replaces N/Z/V/C.
		for (var i = 0; i < cuts.Count; i++)
		{
			var offset = cuts[i].Offset - 4 * i;
			_buffer.WriteWord(offset, 0x4400 | (_buffer.ReadWord(offset) & 7));
		}
		return adjusted;
	}

	private HunkFunctionTableLayout? FoldPackedAddressImmediates(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var cuts = new List<(int Offset, int Count)>();
		foreach (var instruction in GetExecutableInstructionStream())
		{
			var start = instruction.Offset;
			if (!instruction.IsDecoded || instruction.Length != 6 ||
				(instruction.Opcode & 0xF1FF) is not (0xB1FC or 0x207C) ||
				start <= packed.Slot || start + 6 > packed.Method ||
				entries.Contains(start + 2) || entries.Contains(start + 4) ||
				operands.Contains(start + 2) || operands.Contains(start + 4) ||
				TryGetInstructionEffects(start, out _))
				continue;

			// CMPA.W and MOVEA.W sign-extend the immediate before the
			// full 32-bit operation. Discard only a redundant high word.
			var value = unchecked((int)_buffer.ReadLong(start + 2));
			if (value is >= short.MinValue and <= short.MaxValue)
				cuts.Add((start + 2, 2));
		}
		if (cuts.Count == 0 || RemovePackedInstructions(packed, cuts, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets)) is not { } adjusted) return null;
		for (var i = 0; i < cuts.Count; i++)
		{
			var offset = cuts[i].Offset - 2 - 2 * i;
			var op = _buffer.ReadWord(offset);
			_buffer.WriteWord(offset, (op & 0x0E00) | ((op & 0xF000) == 0xB000 ? 0xB0FC : 0x307C));
		}
		return adjusted;
	}

	private HunkFunctionTableLayout? FoldPackedAddressUpdates(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var cuts = new List<(int Offset, int Count)>();
		var replacements = new List<int>();
		foreach (var instruction in GetExecutableInstructionStream())
		{
			var start = instruction.Offset;
			if (!instruction.IsDecoded || instruction.Length != 4 ||
				start <= packed.Slot || start + 4 > packed.Method ||
				entries.Contains(start + 2) || operands.Contains(start + 2) ||
				TryGetInstructionEffects(start, out _))
				continue;

			// SUBA and quick arithmetic on An leave the condition codes
			// untouched, just like MOVEA and LEA.
			var op = instruction.Opcode;
			var reg = (op >> 9) & 7;
			var displacement = unchecked((short)_buffer.ReadWord(start + 2));
			if ((op & 0xF1FF) == 0x307C && displacement == 0)
				replacements.Add(0x91C8 | reg << 9 | reg); // SUBA.L An,An
			else if ((op & 0xF1FF) == (0x41E8 | reg) && displacement is >= -8 and <= 8 and not 0)
				replacements.Add((displacement > 0 ? 0x5088 : 0x5188) |
					(Math.Abs(displacement) & 7) << 9 | reg);
			else continue;
			cuts.Add((start + 2, 2));
		}

		if (cuts.Count == 0 || RemovePackedInstructions(packed, cuts, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets)) is not { } adjusted) return null;
		for (var i = 0; i < cuts.Count; i++)
			_buffer.WriteWord(cuts[i].Offset - 2 - 2 * i, replacements[i]);
		return adjusted;
	}

	private HunkFunctionTableLayout? FoldPackedBooleanInputs(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var operands = _addresses.Select(address => address.Offset)
			.Concat(_pcRelative.Select(fixup => fixup.DisplacementOffset)).ToHashSet();
		var removals = new List<(int Offset, int Count)>();
		var code = GetExecutableInstructionStream();
		for (var i = 2; i + 3 < code.Count; i++)
		{
			var set = code[i];
			var reg = set.Opcode & 7;
			if ((set.Opcode & 0xF0F8) != 0x50C0 || set.Offset + 8 > packed.Method ||
				code[i + 1].Opcode != (0x4880 | reg) || code[i + 2].Opcode != (0x48C0 | reg) ||
				code[i + 3].Opcode != (0x4480 | reg))
				continue;

			// Scc overwrites the byte, EXT.W/L replace all upper bits and
			// NEG.L defines every flag including X. Only the predicate survives.
			var start = i - 2;
			var cut = code[start].Offset;
			if (code[i - 1].Opcode == (0x4A00 | reg) && code[start].Opcode == (0x0280 | reg) &&
				code[start].Length == 6 && _buffer.ReadLong(cut + 2) == 0xFF)
			{
				// ANDI.L #255 leaves the byte tested by TST.B unchanged.
			}
			else if (i >= 4 && (set.Opcode & 0xFEF8) == 0x56C0 &&
				code[i - 4].Opcode == (0x4880 | reg) && code[i - 3].Opcode == (0x48C0 | reg) &&
				code[i - 2].Opcode == (0x4480 | reg) && code[i - 1].Opcode == (0x4A80 | reg))
			{
				// EXT.W already sets Z for SEQ/SNE. Extending again and
				// negating cannot change whether the signed byte was zero.
				start = i - 4;
				cut = code[start + 1].Offset;
			}
			else continue;

			if (code[start].Offset <= packed.Slot || set.Offset != code[start].Offset + 8) continue;
			var valid = true;
			for (var j = start; j <= i + 3; j++)
			{
				var op = code[j];
				if (!op.IsDecoded || TryGetInstructionEffects(op.Offset, out _) ||
					(j > start && code[j - 1].Offset + code[j - 1].Length != op.Offset) ||
					(j >= i && op.Length != 2))
					valid = false;
			}
			for (var offset = code[start].Offset; offset < set.Offset + 8; offset += 2)
				if (entries.Contains(offset) || operands.Contains(offset)) valid = false;
			if (!valid) continue;
			removals.Add((cut, 6));
			i += 3;
		}
		return removals.Count == 0 ? null : RemovePackedInstructions(packed, removals, 6,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets));
	}

	private HunkFunctionTableLayout? FoldPackedRegisterTests(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var removals = new List<(int Offset, int Count)>();
		var instructions = GetExecutableInstructionStream();
		for (var i = 1; i < instructions.Count; i++)
		{
			var first = instructions[i - 1];
			var test = instructions[i];
			var offset = test.Offset;
			if (!first.IsDecoded || !test.IsDecoded || test.Length != 2 ||
				(test.Opcode & 0xFF38) != 0x4A00 || entries.Contains(offset) ||
				first.Offset <= packed.Slot || offset >= packed.Method ||
				first.Offset + first.Length != offset ||
				TryGetInstructionEffects(first.Offset, out _) || TryGetInstructionEffects(offset, out _))
				continue;

			// MOVE and logical operations already set N/Z from the result,
			// clear V/C and preserve X, exactly like a same-width TST Dn.
			var size = (test.Opcode >> 6) & 3;
			if (size == 3) continue; // TAS
			var op = first.Opcode;
			var reg = test.Opcode & 7;
			var sameDestination = ((op >> 9) & 7) == reg;
			if (sameDestination && ((op & 0xF100) is 0x8000 or 0xC000 && ((op >> 6) & 3) == size ||
				(op & 0xF100) == 0x7000 && size == 2 ||
				(op & 0xF1C0) == (size switch { 0 => 0x1000, 1 => 0x3000, _ => 0x2000 })))
				removals.Add((offset, 2));
		}
		return removals.Count == 0 ? null : RemovePackedInstructions(packed, removals, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets));
	}

	private HunkFunctionTableLayout? FoldPackedAddressCopies(HunkFunctionTableLayout packed)
	{
		var entries = GetInstructionRewriteDestinations();
		entries.UnionWith(_labels.Where(label => !IsIlLabel(label.Key)).Select(label => label.Value));
		var removals = new List<(int Offset, int Count)>();
		// Track register identity along straight-line execution. A partial
		// write invalidates the entire destination, as does auto-indexing.
		var values = new int[16];
		var next = 0;
		void Reset()
		{
			for (var i = 0; i < values.Length; i++) values[i] = next++;
		}
		var end = -1;
		foreach (var instruction in GetExecutableInstructionStream())
		{
			var offset = instruction.Offset;
			var op = instruction.Opcode;
			if (!instruction.IsDecoded || offset <= packed.Slot || offset >= packed.Method ||
				TryGetInstructionEffects(offset, out _))
			{
				end = -1;
				continue;
			}
			if (offset != end || entries.Contains(offset)) Reset();
			end = offset + instruction.Length;
			// Follow only the fallthrough edge of Bcc. Branch targets and
			// other entry points reset the proof above. BRA and BSR do not
			// have a register-preserving fallthrough.
			if (op is >= 0x6200 and <= 0x6FFF) continue;
			if ((op & 0xF100) == 0x7000) // MOVEQ
			{
				values[(op >> 9) & 7] = next++;
				continue;
			}
			if ((op >> 12) is not (1 or 2 or 3))
			{
				// Only accept non-updating operands. CMPM, EOR and TAS
				// share opcode space with the comparisons and tests.
				var ea = (op >> 3) & 7;
				var size = (op >> 6) & 3;
				if (ea is not (3 or 4) && size != 3)
				{
					if ((op & 0xFF00) is 0x0C00 or 0x4A00 || (op & 0xF100) == 0xB000)
						continue;
					// These forms write only Dn. Invalidate even partial writes.
					if ((op & 0xF100) is 0x8000 or 0x9000 or 0xC000 or 0xD000)
					{
						values[(op >> 9) & 7] = next++;
						continue;
					}
				}
				end = -1;
				continue;
			}
			var source = op & 15;
			var mode = (op >> 6) & 7;
			var register = (op >> 9) & 7;
			var destination = mode * 8 + register;
			if ((op & 0xF1F0) == 0x2040 && instruction.Length == 2 &&
				values[source] == values[destination])
			{
				// MOVEA leaves the condition codes unchanged.
				removals.Add((offset, 2));
				continue;
			}
			if (((op >> 3) & 7) is 3 or 4) values[8 + (op & 7)] = next++;
			if (mode is 3 or 4) values[8 + register] = next++;
			if (mode <= 1)
				values[destination] = (op & 0xF030) == 0x2000 ? values[source] : next++;
		}
		return removals.Count == 0 ? null : RemovePackedInstructions(packed, removals, 2,
			nameof(M68kCodeSizeOptions.PlaceHunkCallTargets));
	}

	private HunkFunctionTableLayout? RemovePackedInstructions(HunkFunctionTableLayout packed,
		IReadOnlyList<(int Offset, int Count)> removals, int instructionBytes, string option)
	{
		int Translate(int offset) => offset - instructionBytes *
			removals.Count(mask => mask.Offset + instructionBytes <= offset);
		var adjusted = packed with
		{
			Slot = Translate(packed.Slot),
			Method = Translate(packed.Method),
			MethodEnd = Translate(packed.MethodEnd),
			Table = Translate(packed.Table),
			TableEnd = Translate(packed.TableEnd),
		};
		int Place(int offset) => adjusted.Place(Translate(offset));
		int PlaceLabel(string label)
		{
			var offset = _labels[label];
			var position = Translate(offset);
			return label.EndsWith(":end", StringComparison.Ordinal) &&
				_labels.TryGetValue(label[..^4], out var start) && start < offset ?
				adjusted.Place(position - 1) + 1 : adjusted.Place(position);
		}
		if (!RetainsFixupsAndAlignment(Place, PlaceLabel)) return null;
		// Unreferenced IL labels identify source positions only. Keep them
		// at the cut boundary when their instruction disappears.
		foreach (var (offset, count) in removals)
			_labels.MoveOffsets(offset, offset + count, offset + count);
		_buffer.RemoveByteRanges(removals);
		RecordCodeSizeRewrite(option,
			instructionBytes * removals.Count);
		return adjusted;
	}
}
