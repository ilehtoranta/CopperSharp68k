/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryMovePackedCallerEarlier(HunkFunctionTableLayout layout, int sizeLimit,
		bool singleCallOnly = false)
	{
		var slots = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
			.Where(slot => slot > layout.Slot && slot < layout.Method).OrderDescending().ToArray();
		var boundaries = slots.ToHashSet();
		var transfers = GetPackedHunkTransfers(layout).OrderBy(fixup => fixup.Offset).ToArray();
		var callers = _labels.MethodEndLabelNames
			.Where(label => label.StartsWith("method:", StringComparison.Ordinal) &&
				_labels.TryGetValue(label[..^4], out var start) && boundaries.Contains(start) &&
				boundaries.Contains(_labels[label]) && start < _labels[label])
			.Select(label => (Start: _labels[label[..^4]], End: _labels[label]))
			.Distinct()
			.Select(method => (method.Start, method.End, Calls: transfers.Where(transfer =>
				transfer.Offset >= method.Start && transfer.Offset < method.End).ToArray()))
			.Where(method => singleCallOnly ? method.Calls.Length == 1 : method.Calls.Length > 1)
			.OrderByDescending(method => method.Calls.Length).ThenByDescending(method => method.Start);

		foreach (var (start, end, calls) in callers)
		{
			bool InCaller(int offset) => offset >= start && offset < end;
			var incident = _branches.Where(branch => InCaller(branch.OpcodeOffset) !=
				InCaller(_labels[branch.Target])).ToArray();
			var byteCalls = incident.Where(branch => branch.CanRelaxToShort &&
				(_buffer.ReadWord(branch.OpcodeOffset) & 0xFF00) == 0x6100 &&
				IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset))).ToArray();
			var fixedBranches = incident.Except(byteCalls).Select(branch =>
				(Source: branch.OpcodeOffset, Target: _labels[branch.Target],
					Short: IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset)))).ToArray();
			var slack = 2 * (byteCalls.Length + calls.Length);

			// Late wrappers often call several earlier methods. Moving a closed
			// caller can shorten those calls even when the targets cannot move.
			var candidates = slots.Where(slot => slot < start).Select(slot =>
			{
				var move = new HunkMethodMove(start, end, slot);
				return (Move: move, Transfers: calls.Where(transfer =>
					Word(Place(move, _labels[transfer.Target]) - Place(move, transfer.Offset))).ToArray());
			}).Where(candidate => candidate.Transfers.Length != 0)
				.OrderByDescending(candidate => candidate.Transfers.Length);

			foreach (var (move, shortened) in candidates)
			{
				if (fixedBranches.Any(branch =>
				{
					var displacement = Place(move, branch.Target) - (Place(move, branch.Source) + 2);
					return branch.Short ?
						displacement < sbyte.MinValue - slack || displacement > sbyte.MaxValue + slack :
						displacement < short.MinValue - slack || displacement > short.MaxValue + slack;
				})) continue;

				var widths = byteCalls.Where(branch =>
					!FitsByte(Place(move, _labels[branch.Target]) - (Place(move, branch.OpcodeOffset) + 2)))
					.ToDictionary(branch => branch.OpcodeOffset, _ => false);
				if (TryRewritePackedHunkLayout(layout, widths, move, null, sizeLimit, shortened) is { } placed)
					return placed;
			}
		}
		return null;

		int Place(HunkMethodMove move, int offset) => layout.Place(move.Place(offset));
		static bool Word(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
