/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryExchangePackedCallTarget(HunkFunctionTableLayout layout)
	{
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var boundaries = closed.ToHashSet();
		var groups = GetPackedHunkTransfers(layout, longOnly: false)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Select(group => (Target: group.Key, Transfers: group.ToArray(), Longs: group.Count(IsLong)))
			.Where(group => group.Longs > 1).OrderByDescending(group => group.Longs);
		var widths = new Dictionary<int, bool>();
		foreach (var (target, transfers, _) in groups)
		{
			var start = _labels[target];
			if (!boundaries.Contains(start) || !_labels.TryGetValue(target + ":end", out var end) ||
				end <= start || !boundaries.Contains(end))
				continue;

			var bytes = end - start;
			// Exchange equal-sized closed ranges so near-limit displacements
			// in the intervening code are unaffected by the move itself.
			foreach (var slot in closed.Where(slot => slot > end && boundaries.Contains(slot + bytes)))
			{
				var exchange = new HunkMethodMove(slot, slot + bytes, start);
				var destination = new HunkMethodMove(start + bytes, end + bytes, slot + bytes);
				var entry = layout.Place(slot);
				var shortened = transfers.Where(transfer => entry -
					layout.Place(destination.Place(exchange.Place(transfer.Offset)))
					is >= short.MinValue and <= short.MaxValue).ToArray();
				if (!shortened.Any(IsLong)) continue;
				if (TryRewritePackedHunkLayout(layout, widths, destination, null, Offset, shortened,
					exchange) is { } placed)
					return placed;
			}
		}
		return null;

		bool IsLong(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
	}
}
