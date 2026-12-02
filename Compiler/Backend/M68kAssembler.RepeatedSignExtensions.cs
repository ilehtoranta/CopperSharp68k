/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private bool FoldRepeatedSignExtensions()
	{
		var destinations = GetInstructionRewriteDestinations();
		var instructions = GetExecutableInstructionStream();
		var removals = new List<(int Offset, int Count)>();
		for (var i = 1; i < instructions.Count; i++)
		{
			var first = instructions[i - 1];
			var repeated = instructions[i];
			if (!first.IsDecoded || !repeated.IsDecoded ||
				first.Offset + 2 != repeated.Offset ||
				(first.Opcode & 0xFFF8) is not (0x4880 or 0x48C0) ||
				repeated.Opcode != first.Opcode ||
				destinations.Contains(repeated.Offset) ||
				TryGetInstructionEffects(first.Offset, out _) ||
				TryGetInstructionEffects(repeated.Offset, out _))
				continue;

			// EXT.W and EXT.L leave the source sign bit intact, so repeating
			// either instruction produces the same register and condition codes.
			removals.Add((repeated.Offset, 2));
		}

		return TryRemoveRepeatedInstructions(removals, nameof(M68kCodeSizeOptions.FoldRepeatedSignExtensions));
	}

	private HashSet<int> GetInstructionRewriteDestinations() =>
		_branches.Select(branch => _labels[branch.Target])
			.Concat(_pcRelative.Select(fixup => _labels[fixup.Target]))
			.Concat(_addresses.Where(fixup => !fixup.External)
				.Select(fixup => (int)((long)_labels[fixup.Target] + fixup.Addend)))
			.Concat(_relativeDataLongs.SelectMany(fixup => new[] { _labels[fixup.Target], _labels[fixup.Base] }))
			.ToHashSet();

	private bool TryRemoveRepeatedInstructions(List<(int Offset, int Count)> removals, string pass)
	{
		int Place(int offset) => offset - 2 * removals.Count(range => range.Offset + 2 <= offset);
		if (removals.Count == 0 || !RetainsFixupsAndAlignment(Place, label => Place(_labels[label])))
			return false;

		_buffer.RemoveByteRanges(removals);
		RecordCodeSizeRewrite(pass, removals.Count * 2);
		return true;
	}
}
