/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryExchangePackedCallTargetWithCallee(HunkFunctionTableLayout layout)
	{
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var boundaries = closed.ToHashSet();
		var edges = _branches.Select(branch =>
		{
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			var isByte = IsShortBranchOpcode(opcode);
			return (Source: branch.OpcodeOffset, Target: _labels[branch.Target], Label: branch.Target,
				IsByte: isByte, CanWiden: isByte && (opcode & 0xFE00) == 0x6000);
		}).ToArray();
		var groups = GetPackedHunkTransfers(layout, longOnly: false)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Select(group => (Target: group.Key, Transfers: group.ToArray(), Longs: group.Count(IsLong)))
			.Where(group => group.Longs > 1).OrderByDescending(group => group.Longs);

		foreach (var (target, calls, _) in groups)
		{
			var start = _labels[target];
			if (!TryReadClosedMethod(target, start, out var end)) continue;
			var earlierCalls = edges.Where(edge => edge.Source >= start && edge.Source < end &&
				edge.Target < start && !edge.IsByte).ToArray();
			if (earlierCalls.Length == 0) continue;

			var bodyBytes = end - start;
			foreach (var slot in closed.Where(slot => slot > end)
				.OrderByDescending(slot => calls.Count(call => IsLong(call) &&
					FitsWord(layout.Place(slot) - layout.Place(call.Offset)))))
			{
				// A nearby-sized exchange can preserve crossing branches that
				// a single rotation would move out of their current range.
				foreach (var slotEnd in closed.Where(boundary => boundary > slot &&
					Math.Abs(boundary - slot - bodyBytes) <= 64))
				{
					var otherBytes = slotEnd - slot;
					var exchange = new HunkMethodMove(slot, slotEnd, start);
					var destination = new HunkMethodMove(start + otherBytes, end + otherBytes, slotEnd);
					int Swap(int offset) => layout.Place(destination.Place(exchange.Place(offset)));
					var entry = Swap(start);
					if (calls.Count(call => IsLong(call) && FitsWord(entry - Swap(call.Offset))) < 2) continue;
					var blocked = earlierCalls.Where(edge => !FitsWord(Swap(edge.Target) - Swap(edge.Source) - 2))
						.Select(edge => (edge.Target, edge.Label)).Distinct().Take(2).ToArray();
					if (blocked.Length != 1) continue;
					var (callee, calleeLabel) = blocked[0];
					if (!TryReadClosedMethod(calleeLabel, callee, out var calleeEnd) || calleeEnd > start) continue;

					foreach (var landing in closed.Where(boundary => boundary > calleeEnd && boundary <= start))
					{
						var dependency = new HunkMethodMove(callee, calleeEnd, landing);
						int Place(int offset) => Swap(dependency.Place(offset));
						if (earlierCalls.Any(edge => !FitsWord(Place(edge.Target) - Place(edge.Source) - 2))) continue;
						var shortened = calls.Where(call => FitsWord(entry - Place(call.Offset))).ToArray();
						var widths = edges.Where(edge => edge.CanWiden &&
							!FitsByte(Place(edge.Target) - Place(edge.Source) - 2))
							.ToDictionary(edge => edge.Source, _ => false);
						if (widths.Count > shortened.Length) continue;
						if (TryRewritePackedHunkLayout(layout, widths, destination, null, Offset,
							shortened, exchange, dependencyMove: dependency) is { } placed)
							return placed;
					}
				}
			}
		}
		return null;

		bool IsLong(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
		bool TryReadClosedMethod(string label, int start, out int end) =>
			_labels.TryGetValue(label + ":end", out end) && end > start &&
			boundaries.Contains(start) && boundaries.Contains(end);
		static bool FitsWord(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
