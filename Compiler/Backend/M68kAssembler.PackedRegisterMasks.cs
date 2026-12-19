/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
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
		return TryRemoveMasks(masks);

		bool HasFixup(int source) => operands.Contains(source + 2) || operands.Contains(source + 4);
		HunkFunctionTableLayout? TryRemoveMasks(IReadOnlyList<(int Offset, int Count)> removals)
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
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldRepeatedRegisterMasks),
				instructionBytes * removals.Count);
			return adjusted;
		}
	}
}
