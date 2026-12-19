/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryPlacePackedTargetWithEarlyDependencies(HunkFunctionTableLayout layout)
	{
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).Order().ToArray();
		var boundaries = closed.ToHashSet();
		var absolute = GetPackedHunkTransfers(layout, longOnly: false).ToArray();
		var sizeLimit = Offset;
		var groups = absolute.Where(transfer => Long(transfer) && transfer.CanRelaxToPcRelative)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Where(group => group.Count() > 1).OrderByDescending(group => group.Count());
		var byteCalls = _branches.Where(branch =>
		{
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			return (opcode & 0xFF00) == 0x6100 && IsShortBranchOpcode(opcode);
		}).ToArray();

		foreach (var group in groups)
		{
			var start = _labels[group.Key];
			if (!boundaries.Contains(start) || !_labels.TryGetValue(group.Key + ":end", out var end) ||
				end <= start || !boundaries.Contains(end))
				continue;

			bool InTarget(int position) => position >= start && position < end;
			var targetTransfers = absolute.Where(transfer => transfer.Target == group.Key ||
				(transfer.RelaxAfterLayout && InTarget(_labels[transfer.Target]))).ToArray();
			var earlyEdges = _branches.Select(branch => (Source: branch.OpcodeOffset, Target: _labels[branch.Target]))
				.Where(edge => InTarget(edge.Source) && edge.Target < start ||
					edge.Source < start && InTarget(edge.Target))
				.Where(edge => IsWordBranchOpcode(_buffer.ReadWord(edge.Source))).ToArray();
			foreach (var destination in closed.Where(slot => slot > end))
			{
				var move = new HunkMethodMove(start, end, destination);
				if (targetTransfers.Count(transfer => Long(transfer) && Reaches(move.Place, transfer)) < 2)
					continue;
				var blocked = earlyEdges.Where(edge =>
					!Word(layout.Place(move.Place(edge.Target)) - layout.Place(move.Place(edge.Source)) - 2)).ToArray();
				if (!blocked.Any(edge => edge.Source < start) || !blocked.Any(edge => edge.Target < start))
					continue;
				var first = blocked.Min(edge => Math.Min(edge.Source, edge.Target));
				var last = blocked.Max(edge => Math.Min(edge.Source, edge.Target));
				var blockStart = closed.LastOrDefault(slot => slot <= first);
				var blockEnd = closed.FirstOrDefault(slot => slot > last);
				if (blockStart == 0 || blockEnd == 0 || blockEnd > start)
					continue;

				// Keep adjacent byte calls with their callees when their caller
				// is just beyond the end of the required dependency range.
				var nearbyEnd = byteCalls.Where(branch => branch.OpcodeOffset >= blockEnd &&
					branch.OpcodeOffset - blockEnd <= -sbyte.MinValue && _labels[branch.Target] >= blockStart &&
					_labels[branch.Target] < blockEnd).Select(branch => branch.OpcodeOffset).DefaultIfEmpty(last).Max();
				var extendedEnd = closed.FirstOrDefault(slot => slot > nearbyEnd);
				foreach (var boundary in new[] { blockEnd, extendedEnd }.Distinct()
					.Where(boundary => boundary >= blockEnd && boundary <= start))
				{
					foreach (var landing in closed.Where(slot => slot > boundary && slot <= start))
					{
						var dependencies = new HunkMethodMove(blockStart, boundary, landing);
						int Place(int offset) => move.Place(dependencies.Place(offset));
						if (earlyEdges.Any(edge => !Word(layout.Place(Place(edge.Target)) -
							layout.Place(Place(edge.Source)) - 2)))
							continue;
						var transfers = targetTransfers.Where(transfer => Reaches(Place, transfer)).ToArray();
						if (transfers.Count(Long) < 2) continue;

						var widths = byteCalls.Where(branch =>
							!FitsByte(layout.Place(Place(_labels[branch.Target])) - layout.Place(Place(branch.OpcodeOffset)) - 2))
							.ToDictionary(branch => branch.OpcodeOffset, _ => false);
						if (TryRewritePackedHunkLayout(layout, widths, move, null, sizeLimit, transfers, dependencies) is { } placed)
							return placed;
					}
				}
			}
		}
		return null;

		bool Long(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
		bool Reaches(Func<int, int> place, AddressFixup transfer) =>
			Word(layout.Place(place(_labels[transfer.Target])) - layout.Place(place(transfer.Offset)));
		static bool Word(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
