/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryPlacePackedBranchCluster(HunkFunctionTableLayout layout)
	{
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var boundaries = closed.ToHashSet();
		var sizeLimit = Offset;
		var absolute = GetPackedHunkTransfers(layout, longOnly: false).ToArray();
		var groups = absolute.Where(transfer => Long(transfer) && transfer.CanRelaxToPcRelative)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Where(group => group.Count() > 1).OrderByDescending(group => group.Count());
		var byteBranches = _branches.Where(branch =>
		{
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			return (opcode & 0xFE00) == 0x6000 && IsShortBranchOpcode(opcode);
		}).ToArray();

		foreach (var group in groups)
		{
			var start = _labels[group.Key];
			if (start <= layout.Slot || !_labels.TryGetValue(group.Key + ":end", out var end) ||
				end <= start || !boundaries.Contains(end))
				continue;

			bool InTarget(int offset) => offset >= start && offset < end;
			var neighbors = byteBranches.Select(branch => (Source: branch.OpcodeOffset, Target: _labels[branch.Target]))
				.Where(edge => InTarget(edge.Source) != InTarget(edge.Target))
				.Select(edge => InTarget(edge.Source) ? edge.Target : edge.Source).ToArray();
			if (neighbors.Length == 0) continue;

			// Keeping short calls and tail branches with their neighboring
			// bodies can avoid spending the relocation savings on widening.
			var clusterStart = closed.LastOrDefault(slot => slot <= Math.Min(start, neighbors.Min()));
			var clusterEnd = closed.FirstOrDefault(slot => slot >= end && slot > neighbors.Max());
			var ranges = new[] { (Start: clusterStart, End: clusterEnd), (Start: start, End: end) };
			foreach (var (first, last) in ranges.Distinct())
			{
				if (!boundaries.Contains(first) || !boundaries.Contains(last)) continue;
				if (TryPlaceRange(first, last) is { } placed) return placed;
			}

			HunkFunctionTableLayout? TryPlaceRange(int first, int last)
			{
				var transfers = absolute.Where(transfer =>
					_labels[transfer.Target] >= first && _labels[transfer.Target] < last).ToArray();
				foreach (var landing in closed.Where(slot => slot > last))
				{
					var move = new HunkMethodMove(first, last, landing);
					int Place(int offset) => layout.Place(move.Place(offset));
					bool Reaches(AddressFixup transfer) =>
						Place(_labels[transfer.Target]) - Place(transfer.Offset) is >= short.MinValue and <= short.MaxValue;
					if (group.Count(Reaches) < 2) continue;

					var shortened = transfers.Where(Reaches).ToArray();
					var widths = byteBranches.Where(branch =>
						!FitsByte(Place(_labels[branch.Target]) - Place(branch.OpcodeOffset) - 2))
						.ToDictionary(branch => branch.OpcodeOffset, _ => false);
					// BRA and BSR have the same MC68000 timings at either width.
					if (TryRewritePackedHunkLayout(layout, widths, move, null, sizeLimit, shortened) is { } placed)
						return placed;
				}
				return null;
			}
		}
		return null;

		bool Long(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
	}
}
