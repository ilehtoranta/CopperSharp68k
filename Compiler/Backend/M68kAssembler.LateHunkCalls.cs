/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private void CompactLateHunkCalls()
	{
		var residentLimit = ((_buffer.BssStartOffset ?? Offset) + 3) & ~3;
		var destinations = GetInstructionRewriteDestinations();
		var instructions = GetExecutableInstructionStream();
		var removals = new List<(int Offset, int Count)>();
		for (var i = 1; i < instructions.Count; i++)
		{
			var move = instructions[i - 1];
			var test = instructions[i];
			if (!move.IsDecoded || !test.IsDecoded || move.Offset + move.Length != test.Offset ||
				(move.Opcode & 0x01C0) != 0 || (move.Opcode >> 12) is not (1 or 2 or 3) ||
				destinations.Contains(test.Offset) ||
				TryGetInstructionEffects(move.Offset, out _) ||
				TryGetInstructionEffects(test.Offset, out _))
				continue;

			var size = (move.Opcode >> 12) switch { 1 => 0x00, 2 => 0x80, _ => 0x40 };
			var register = (move.Opcode >> 9) & 7;
			// MOVE to Dn and a same-width TST of Dn set identical flags.
			if (test.Opcode == (0x4A00 | size | register))
				removals.Add((test.Offset, 2));
		}

		TryRemoveRepeatedInstructions(removals, nameof(M68kCodeSizeOptions.CompactLateHunkCalls));
		if (GeneratedCodeSizeOptions?.DuplicateFarCallLeaf == true)
			PlaceBudgetedFarCallCopies(residentLimit, extendedClones: true);
	}
}
