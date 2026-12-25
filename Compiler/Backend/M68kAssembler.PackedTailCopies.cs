/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private int[] GetPackedCodeBoundaries(HunkFunctionTableLayout packed)
	{
		var codeEnd = _buffer.DataStartOffset!.Value;
		// An existing copy has no method-end label. A method entry after its
		// RTS is still a safe insertion point, with no fallthrough.
		var methodStarts = _labels.MethodEndLabelNames.Select(label => label[..^4])
			.Where(_labels.ContainsKey).Select(label => _labels[label]).ToHashSet();
		return SafeHunkCodeEnds(codeEnd).Concat(GetExecutableInstructionStream()
			.Where(instruction => instruction.IsDecoded && instruction.Opcode == 0x4E75)
			.Select(instruction => instruction.Offset + instruction.Length).Where(methodStarts.Contains))
			.Where(slot => slot > packed.Slot && slot < packed.Method).Distinct().ToArray();
	}

	private HunkFunctionTableLayout? TryPlacePackedTailCopy(HunkFunctionTableLayout packed, int budget)
	{
		const int maximumCopyBytes = 128;
		var codeEnd = _buffer.DataStartOffset!.Value;
		var slots = GetPackedCodeBoundaries(packed);
		var groups = GetPackedHunkTransfers(packed)
			.Where(transfer => _buffer.ReadWord(transfer.Offset - 2) == 0x4EB9)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Where(group => group.Count() > 1)
			.OrderByDescending(group => group.Count());

		foreach (var group in groups)
		{
			var transfers = group.ToArray();
			if (_labels.ContainsKey(LeafCloneLabel(group.Key)) ||
				!TryReadClone(group.Key, codeEnd, budget + 2 * transfers.Length - 2, maximumCopyBytes,
					out var clone, includeRelativeCalls: true, extendedClones: true, allowIndirectClear: true) ||
				!TryUseAbsoluteTail(clone, out var copy, out var tail))
				continue;

			// Each absolute JSR becomes an 18-cycle BSR.W. Its two-cycle
			// saving covers widening the single terminal BRA.W to JMP.
			var lowest = transfers.Min(transfer => packed.Place(transfer.Offset));
			var highest = transfers.Max(transfer => packed.Place(transfer.Offset));
			var midpoint = lowest + (highest - lowest) / 2;
			foreach (var slot in slots.Where(slot => packed.Place(slot) >= highest + short.MinValue &&
				packed.Place(slot) <= lowest + short.MaxValue + copy.Bytes.Length)
				.OrderBy(slot => Math.Abs(packed.Place(slot) - midpoint)))
			{
				if (TryPlaceTailCopyAt(packed, slot, group.Key, copy, tail, transfers) is { } placed)
					return placed;
			}
		}
		return null;
	}

	private static bool TryUseAbsoluteTail(FarCallLeaf clone, out FarCallLeaf copy, out string tail)
	{
		copy = default;
		tail = "";
		var last = clone.Bytes.Length - 4;
		if (last < 0 || clone.Bytes[last] != 0x60 || clone.Bytes[last + 1] != 0)
			return false;
		var exit = clone.Exits.SingleOrDefault(exit => exit.OpcodeOffset == clone.Start + last);
		if (exit.Target is not { } target) return false;

		var bytes = new byte[clone.Bytes.Length + 2];
		clone.Bytes.AsSpan(0, last).CopyTo(bytes);
		bytes[last] = 0x4E;
		bytes[last + 1] = 0xF9;
		copy = clone with { Bytes = bytes, Exits = clone.Exits.Where(branch => branch != exit).ToArray() };
		tail = target;
		return true;
	}

	private HunkFunctionTableLayout? TryPlaceTailCopyAt(HunkFunctionTableLayout packed, int slot,
		string target, FarCallLeaf clone, string tail, AddressFixup[] transfers)
	{
		var bytes = clone.Bytes.Length;
		var removalEnds = transfers.Select(transfer => transfer.Offset + 4).ToArray();
		int Translate(int offset) => offset + (offset >= slot ? bytes : 0) -
			2 * removalEnds.Count(end => end <= offset);
		var adjusted = packed with
		{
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
				adjusted.Place(position - (offset == slot ? bytes : 0) - 1) + 1 : adjusted.Place(position);
		}
		var entry = adjusted.Place(Translate(slot) - bytes);
		if (transfers.Any(transfer => !Word(entry - Place(transfer.Offset))) ||
			clone.Exits.Any(exit => !Word(PlaceLabel(exit.Target) - (entry + exit.OpcodeOffset - clone.Start + 2))))
			return null;
		var replaced = transfers.Select(transfer => transfer.Offset).ToHashSet();
		var oldLongs = _addresses.Count(fixup => !fixup.External && packed.Place(fixup.Offset) > ushort.MaxValue);
		var newLongs = _addresses.Count(fixup => !fixup.External && !replaced.Contains(fixup.Offset) &&
			Place(fixup.Offset) > ushort.MaxValue) + (entry + bytes - 4 > ushort.MaxValue ? 1 : 0);
		if (newLongs >= oldLongs || adjusted.Place(adjusted.TableEnd - 4) > ushort.MaxValue ||
			!RetainsFixupsAndAlignment(Place, PlaceLabel, replaced))
			return null;

		PlaceLeafClone(slot, target, clone, transfers, clone.Exits, absoluteTail: tail);
		return adjusted;

		static bool Word(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
