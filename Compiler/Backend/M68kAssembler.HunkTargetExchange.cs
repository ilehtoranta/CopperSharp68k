/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryExchangePackedCallTarget(HunkFunctionTableLayout layout,
		bool allowNearbySizes = false)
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
			var incident = _branches.Where(branch => branch.OpcodeOffset >= start && branch.OpcodeOffset < end ||
				_labels[branch.Target] >= start && _labels[branch.Target] < end).ToArray();
			// Start with exact exchanges to preserve intervening displacements.
			// Once long calls settle, allow a small shift to remove short records too.
			var tolerance = allowNearbySizes ? 64 : 0;
			foreach (var slot in closed.Where(slot => slot > end))
			{
				if (!allowNearbySizes && !boundaries.Contains(slot + bytes)) continue;
				var first = Array.BinarySearch(closed, slot + Math.Max(2, bytes - tolerance));
				if (first < 0) first = ~first;
				for (var i = first; i < closed.Length && closed[i] <= slot + bytes + tolerance; i++)
				{
					var slotEnd = closed[i];
					var otherBytes = slotEnd - slot;
					var exchange = new HunkMethodMove(slot, slotEnd, start);
					var destination = new HunkMethodMove(start + otherBytes, end + otherBytes, slotEnd);
					int Place(int offset) => layout.Place(destination.Place(exchange.Place(offset)));
					var entry = layout.Place(slotEnd - bytes);
					var shortened = transfers.Where(transfer => entry - Place(transfer.Offset)
						is >= short.MinValue and <= short.MaxValue).ToArray();
					if (shortened.Length == 0 || (!allowNearbySizes && !shortened.Any(IsLong))) continue;
					var slack = 2 * shortened.Length;
					if (incident.Any(branch => Math.Abs(Place(_labels[branch.Target]) -
						Place(branch.OpcodeOffset) - 2) > 32768 + slack)) continue;
					if (TryRewritePackedHunkLayout(layout, widths, destination, null, Offset, shortened,
						exchange, allowShortRelocationSavings: allowNearbySizes) is { } placed)
						return placed;
				}
			}
		}
		return null;

		bool IsLong(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
	}
}
