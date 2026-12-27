/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? TryExchangePackedTransfer(HunkFunctionTableLayout layout, bool moveTarget,
		int sizeLimit, bool includeShortRelocations, int span,
		IReadOnlyDictionary<string, string>? originals = null)
	{
		const int tolerance = 128;
		var slots = GetPackedCodeBoundaries(layout);
		Array.Sort(slots);
		int RangeIndex(int offset)
		{
			var index = Array.BinarySearch(slots, offset);
			return index < 0 ? ~index : index + 1;
		}

		// Adjacent closed boundaries keep fallthrough methods together.
		var groups = GetPackedHunkTransfers(layout, longOnly: !includeShortRelocations)
			.SelectMany(call =>
			{
				var last = RangeIndex(moveTarget ? _labels[call.Target] : call.Offset);
				return Enumerable.Range(last - span + 1, span).Select(first => (first, call));
			})
			.GroupBy(pair => pair.first, pair => pair.call)
			.Where(group => group.Key > 0 && group.Key + span <= slots.Length)
			.OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key);
		// Check crossing branches close to their limit before projecting the
		// entire image. The rewriter validates exact widths after shortening.
		var crossing = _branches.Select(branch => (Source: branch.OpcodeOffset, Target: _labels[branch.Target]))
			.Where(edge => RangeIndex(edge.Source) != RangeIndex(edge.Target))
			.OrderByDescending(edge => Math.Abs(edge.Target - edge.Source)).ToArray();
		// A move can take a word call out of reach of its leaf copy while
		// bringing the original into reach. Keep byte branches unchanged.
		var alternatives = new Dictionary<int, string>();
		if (originals is not null)
			foreach (var branch in _branches)
				if (_buffer.ReadWord(branch.OpcodeOffset) is 0x6100 or 0x6000 &&
					originals.TryGetValue(branch.Target, out var original))
					alternatives[branch.OpcodeOffset] = original;
		var byteBranches = crossing.Where(edge =>
		{
			var opcode = _buffer.ReadWord(edge.Source);
			return (opcode & 0xFE00) == 0x6000 && IsShortBranchOpcode(opcode);
		}).ToArray();
		foreach (var calls in groups)
		{
			var start = slots[calls.Key - 1];
			var end = slots[calls.Key + span - 1];
			var bytes = end - start;
			var reach = 32768 + 2 * calls.Count();
			bool Inside(int offset) => offset >= start && offset < end;
			var incident = crossing.Where(edge => Inside(edge.Source) || Inside(edge.Target)).ToArray();

			if (originals is not null && !incident.Any(edge => alternatives.ContainsKey(edge.Source))) continue;

			// A straight move shifts every intervening word branch. Exchanging
			// similar-sized ranges limits the shift to their size difference.
			foreach (var slot in slots)
			{
				if (slot >= start && slot <= end) continue;
				// For forward calls the target can move earlier. For backward
				// calls it can move later, even when the caller must stay put.
				if (!calls.Any(call =>
				{
					var target = _labels[call.Target];
					var distance = moveTarget ? call.Offset - target : target - call.Offset;
					return Math.Abs(distance - (slot - start)) <= 32768 + tolerance;
				})) continue;
				var first = Array.BinarySearch(slots, slot + Math.Max(2, bytes - tolerance));
				if (first < 0) first = ~first;
				for (var i = first; i < slots.Length && slots[i] <= slot + bytes + tolerance; i++)
				{
					if (slot < start && slots[i] >= start) break;
					// Rotate the later range to the front, then move the displaced
					// earlier range past the intervening code.
					var (early, earlyEnd, late, lateEnd) = slot < start
						? (slot, slots[i], start, end) : (start, end, slot, slots[i]);
					var move = new HunkMethodMove(late, lateEnd, early);
					var shift = lateEnd - late;
					var exchange = new HunkMethodMove(early + shift, earlyEnd + shift, lateEnd);
					int Place(int offset) => layout.Place(exchange.Place(move.Place(offset)));
					Dictionary<int, string>? redirects = null;
					bool Unreachable((int Source, int Target) edge)
					{
						var origin = Place(edge.Source) + 2;
						if (Math.Abs(Place(edge.Target) - origin) <= reach) return false;
						if (!Inside(edge.Source) || !alternatives.TryGetValue(edge.Source, out var label) ||
							Math.Abs(Place(_labels[label]) - origin) > reach) return true;
						redirects ??= [];
						redirects[edge.Source] = label;
						return false;
					}
					if (incident.Any(Unreachable)) continue;
					var shortened = calls.Where(call => Place(_labels[call.Target]) - Place(call.Offset)
						is >= short.MinValue and <= short.MaxValue).ToArray();
					if (shortened.Length == 0 || crossing.Any(Unreachable)) continue;
					// Only BRA and BSR have identical byte and word timings.
					var widths = byteBranches.Where(branch =>
						!FitsByte(Place(branch.Target) - Place(branch.Source) - 2))
						.ToDictionary(branch => branch.Source, _ => false);
					if (TryRewritePackedHunkLayout(layout, widths, exchange, null, sizeLimit, shortened,
						callerMove: move, allowShortRelocationSavings: includeShortRelocations,
						retargetedBranches: redirects) is { } placed)
						return placed;
				}
			}
		}
		return null;
	}

	private HunkFunctionTableLayout? TryMovePackedCallerEarlier(HunkFunctionTableLayout layout, int sizeLimit,
		bool singleCallOnly = false, bool includeCopyEnds = false)
	{
		var slots = includeCopyEnds ? GetPackedCodeBoundaries(layout).OrderDescending().ToArray() :
			SafeHunkCodeEnds(_buffer.DataStartOffset!.Value)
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
