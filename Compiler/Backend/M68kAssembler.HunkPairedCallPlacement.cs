/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryMovePackedCallerAndTarget(HunkFunctionTableLayout layout, int sizeLimit)
	{
		var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value).Where(slot => slot < layout.Method)
			.Order().ToArray();
		var boundaries = closed.ToHashSet();
		var methods = _labels.MethodEndLabelNames
			.Where(label => label.StartsWith("method:", StringComparison.Ordinal) &&
				_labels.TryGetValue(label[..^4], out var start) && start > layout.Slot &&
				boundaries.Contains(start) && boundaries.Contains(_labels[label]) && start < _labels[label])
			.ToDictionary(label => label[..^4], label => (Start: _labels[label[..^4]], End: _labels[label]));
		var absolute = GetPackedHunkTransfers(layout, longOnly: false).ToArray();
		var byteCalls = _branches.Where(branch =>
		{
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			return branch.CanRelaxToShort && (opcode & 0xFF00) == 0x6100 && (opcode & 255) != 0;
		}).ToArray();
		bool IsLong(AddressFixup transfer) => layout.Place(transfer.Offset) > ushort.MaxValue;
		var groups = absolute.Where(transfer => IsLong(transfer) && transfer.CanRelaxToPcRelative)
			.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
			.Where(group => group.Count() > 1 && methods.ContainsKey(group.Key))
			.OrderByDescending(group => group.Count()).ThenBy(group => _labels[group.Key]);

		foreach (var group in groups)
		{
			var (start, end) = methods[group.Key];
			bool InTarget(int position) => position >= start && position < end;
			var targetTransfers = absolute.Where(transfer => transfer.Target == group.Key ||
				transfer.RelaxAfterLayout && InTarget(_labels[transfer.Target])).ToArray();
			var incomingWords = _branches.Where(branch => InTarget(_labels[branch.Target]) &&
				branch.OpcodeOffset < start && IsWordBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset))).ToArray();
			var widenableByCaller = new Dictionary<(int Start, int End), BranchFixup[]>();

			// A single early caller can keep a body beyond the reach of several
			// later callers. Move the two closed methods together so that the
			// early call still takes the original relative path.
			foreach (var slot in closed.Where(slot => slot > end))
			{
				var move = new HunkMethodMove(start, end, slot);
				if (targetTransfers.Count(transfer => IsLong(transfer) && Reaches(move.Place, transfer)) < 2)
					continue;
				var blocked = incomingWords.Where(branch => !ReachesBranch(move.Place, branch)).Take(2).ToArray();
				if (blocked.Length != 1) continue;

				var caller = methods.Values.Where(method =>
					method.Start <= blocked[0].OpcodeOffset && blocked[0].OpcodeOffset < method.End &&
					method.End <= start).OrderBy(method => method.End - method.Start).FirstOrDefault();
				if (caller.End == 0) continue;
				if (!widenableByCaller.TryGetValue(caller, out var widenable))
				{
					widenable = byteCalls.Where(branch =>
					{
						var target = _labels[branch.Target];
						return InTarget(target) || (target >= caller.Start && target < caller.End);
					}).ToArray();
					widenableByCaller.Add(caller, widenable);
				}
				// Stop the first rotation before the target, so the second
				// rotation can use the original target boundaries.
				foreach (var landing in closed.Where(position => position > caller.End && position <= start))
				{
					var callerMove = new HunkMethodMove(caller.Start, caller.End, landing);
					int Place(int offset) => move.Place(callerMove.Place(offset));
					if (!ReachesBranch(Place, blocked[0])) continue;
					var transfers = targetTransfers.Where(transfer => Reaches(Place, transfer)).ToArray();
					if (transfers.Count(IsLong) < 2) continue;
					var widened = FindWidenedCalls(Place,
						offset => move.Contains(offset) || callerMove.Contains(offset), widenable);
					if (TryRewritePackedHunkLayout(layout, widened, move, null, sizeLimit,
						transfers, callerMove) is { } placed)
						return placed;
				}
			}
		}
		return null;

		bool Reaches(Func<int, int> place, AddressFixup transfer) =>
			Word(layout.Place(place(_labels[transfer.Target])) - layout.Place(place(transfer.Offset)));
		bool ReachesBranch(Func<int, int> place, BranchFixup branch) =>
			Word(layout.Place(place(_labels[branch.Target])) - (layout.Place(place(branch.OpcodeOffset)) + 2));
		static bool Word(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
