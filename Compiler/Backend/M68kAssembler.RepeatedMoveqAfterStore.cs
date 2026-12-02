/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private void FoldRepeatedMoveqAfterStore()
	{
		var instructions = GetExecutableInstructionStream();
		var destinations = GetInstructionRewriteDestinations();
		var removals = new List<(int Offset, int Count)>();

		for (var i = 0; i + 2 < instructions.Count; i++)
		{
			var first = instructions[i];
			var store = instructions[i + 1];
			var repeated = instructions[i + 2];
			var register = (first.Opcode >> 9) & 7;
			if (!first.IsDecoded || !store.IsDecoded || !repeated.IsDecoded ||
				first.Offset + 2 != store.Offset || store.Offset + store.Length != repeated.Offset ||
				(first.Opcode & 0xF100) != 0x7000 || repeated.Opcode != first.Opcode ||
				(store.Opcode & 0xF03F) != (0x2000 | register) ||
				((store.Opcode >> 6) & 7) is < 2 or > 6 ||
				destinations.Contains(store.Offset) || destinations.Contains(repeated.Offset) ||
				TryGetInstructionEffects(first.Offset, out _) ||
				TryGetInstructionEffects(store.Offset, out _) ||
				TryGetInstructionEffects(repeated.Offset, out _))
				continue;

			// MOVE.L Dn to memory sets the same N, Z, V and C as the
			// original MOVEQ and leaves both Dn and X intact.
			removals.Add((repeated.Offset, 2));
			i += 2;
		}
		TryRemoveRepeatedInstructions(removals, nameof(M68kCodeSizeOptions.FoldRepeatedMoveqAfterStore));
	}
}
