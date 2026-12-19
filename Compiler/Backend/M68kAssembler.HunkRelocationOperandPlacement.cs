/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryPackHunkRelocationOperands(HunkFunctionTableLayout layout)
	{
		const int firstLongOffset = ushort.MaxValue + 1;
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var operands = _addresses.Where(fixup => !fixup.External &&
			fixup.Offset > layout.Slot && fixup.Offset < layout.Method)
			.Select(fixup => layout.Place(fixup.Offset)).Distinct().Order().ToArray();
		var candidates = new List<(HunkMethodMove Move, int Gain)>();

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
				if (LowerBound(packedEnd) == LowerBound(packedStart)) continue;
				foreach (var landing in closed)
				{
					var packedLanding = layout.Place(landing);
					if (packedLanding >= firstLongOffset) break;
					if (packedStart - packedLanding > short.MaxValue) continue;
					var broughtBelow = Count(packedStart,
						Math.Min(packedEnd, packedStart + firstLongOffset - packedLanding));
					var pushedAbove = Count(Math.Max(packedLanding, firstLongOffset - (end - start)),
						firstLongOffset);
					if (broughtBelow > pushedAbove)
						candidates.Add((new(start, end, landing), broughtBelow - pushedAbove));
				}
			}
		}

		// A pure rotation preserves opcodes and branch widths. The common
		// rewriter checks every relative reference before committing the move.
		var widths = new Dictionary<int, bool>();
		foreach (var (move, _) in candidates.OrderByDescending(candidate => candidate.Gain)
			.ThenBy(candidate => candidate.Move.Start - candidate.Move.Slot))
			if (TryRewritePackedHunkLayout(layout, widths, move, null, Offset) is { } placed)
				return placed;
		return null;

		int LowerBound(int offset)
		{
			var index = Array.BinarySearch(operands, offset);
			return index < 0 ? ~index : index;
		}
		int Count(int start, int end) => LowerBound(end) - LowerBound(start);
	}
}
