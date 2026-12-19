/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryPackHunkRelocationOperands(HunkFunctionTableLayout layout,
		bool allowRangeExchange = false)
	{
		const int firstLongOffset = ushort.MaxValue + 1;
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var operands = _addresses.Where(fixup => !fixup.External &&
			fixup.Offset > layout.Slot && fixup.Offset < layout.Method)
			.Select(fixup => layout.Place(fixup.Offset)).Distinct().Order().ToArray();
		var candidates = new List<(HunkMethodMove Move, HunkMethodMove? First, int Gain)>();

		for (var index = 0; index + 1 < closed.Length; index++)
		{
			var start = closed[index];
			var packedStart = layout.Place(start);
			if (packedStart < firstLongOffset) continue;
			if (packedStart >= firstLongOffset + short.MaxValue) break;
			// Try a body with its neighboring bodies so their branch ranges survive
			// the rotation, even when it contains no relocatable operands.
			for (var next = index + 1; next <= index + 3 && next < closed.Length; next++)
			{
				var end = closed[next];
				var packedEnd = layout.Place(end);
				var bodyBytes = end - start;
				if (Count(packedStart, packedEnd) == 0) continue;
				foreach (var landing in closed)
				{
					var packedLanding = layout.Place(landing);
					if (packedLanding >= firstLongOffset) break;
					if (packedStart - packedLanding > short.MaxValue) continue;
					var broughtBelow = Count(packedStart,
						Math.Min(packedEnd, packedStart + firstLongOffset - packedLanding));
					var pushedAbove = Count(Math.Max(packedLanding, firstLongOffset - bodyBytes),
						firstLongOffset);
					if (broughtBelow > pushedAbove)
						candidates.Add((new(start, end, landing), null, broughtBelow - pushedAbove));
					if (!allowRangeExchange || broughtBelow == 0) continue;
					// Swap a nearby-sized early range back above the cutoff.
					// This leaves the intervening code nearly in place.
					const int sizeTolerance = 128;
					var firstEnd = LowerBound(closed, landing + Math.Max(2, bodyBytes - sizeTolerance));
					var lastEnd = landing + bodyBytes + sizeTolerance;
					for (var candidate = firstEnd; candidate < closed.Length &&
						closed[candidate] < start && closed[candidate] <= lastEnd; candidate++)
					{
						var earlyEnd = closed[candidate];
						var packedEarlyEnd = layout.Place(earlyEnd);
						if (packedEarlyEnd > firstLongOffset) break;
						var movedUp = Count(Math.Max(packedLanding,
							firstLongOffset - (end - earlyEnd)), packedEarlyEnd);
						var shift = bodyBytes - (earlyEnd - landing);
						var newCut = Math.Clamp(firstLongOffset - shift, packedEarlyEnd, packedStart);
						var gain = broughtBelow - movedUp + Count(firstLongOffset, newCut);
						if (gain <= 0) continue;
						var first = new HunkMethodMove(start, end, landing);
						var exchange = new HunkMethodMove(landing + bodyBytes,
							earlyEnd + bodyBytes, end);
						candidates.Add((exchange, first, gain));
					}
				}
			}
		}

		// A pure rotation preserves opcodes and branch widths. The common
		// rewriter checks every relative reference before committing the move.
		var widths = new Dictionary<int, bool>();
		foreach (var (move, first, _) in candidates.OrderByDescending(candidate => candidate.Gain)
			.ThenBy(candidate => Math.Abs((candidate.First ?? candidate.Move).Start -
				(candidate.First ?? candidate.Move).Slot)))
			if (TryRewritePackedHunkLayout(layout, widths, move, null, Offset, callerMove: first,
				requireLongRelocationSavings: true) is { } placed)
				return placed;
		return null;

		static int LowerBound(int[] offsets, int offset)
		{
			var index = Array.BinarySearch(offsets, offset);
			return index < 0 ? ~index : index;
		}
		int Count(int start, int end) => LowerBound(operands, end) - LowerBound(operands, start);
	}
}
