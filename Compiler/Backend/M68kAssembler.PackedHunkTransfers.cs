/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private enum PackedTargetPass { Shared, Single, Forward }

	private HunkFunctionTableLayout? RelaxPackedHunkTransfers(HunkFunctionTableLayout packed)
	{
		if (!CompactSameHunkAddresses || _longAlignmentLabels.Count != 0 ||
			_buffer.DataStartOffset is not { } codeEnd)
			return null;

		var sizeLimit = Offset;
		var movedTargets = new HashSet<string>(StringComparer.Ordinal);
		HunkFunctionTableLayout? rewritten = null;
		while (TryRelaxInRange(rewritten ?? packed) is { } relaxed) rewritten = relaxed;
		while (TryMoveCallTarget(rewritten ?? packed, PackedTargetPass.Shared) is { } moved)
		{
			rewritten = moved;
			while (TryRelaxInRange(rewritten) is { } relaxed) rewritten = relaxed;
		}
		if (TryMovePackedCallerAndTarget(rewritten ?? packed, sizeLimit) is { } paired)
		{
			rewritten = paired;
			while (TryRelaxInRange(rewritten) is { } relaxed) rewritten = relaxed;
		}
		while (TryMovePackedCallerEarlier(rewritten ?? packed, sizeLimit) is { } caller)
		{
			rewritten = caller;
			while (TryRelaxInRange(rewritten) is { } relaxed) rewritten = relaxed;
		}
		// Moving callers can expose new word-displacement transfers below
		// the short-relocation ceiling. Remove those after settling layout.
		while (TryRelaxInRange(rewritten ?? packed, includeShortRelocations: true) is { } compact)
			rewritten = compact;
		var beforeMasks = Offset;
		if (GeneratedCodeSizeOptions?.FoldRepeatedRegisterMasks == true &&
			FoldPackedRegisterMasks(rewritten ?? packed) is { } masked)
		{
			var maskSavings = beforeMasks - Offset;
			rewritten = masked;
			while (TryCompactPackedUnconditionalBranches(rewritten) is { } branches)
				rewritten = branches;
			if (GeneratedCodeSizeOptions.DuplicateFarCallLeaf &&
				TryPlacePackedTailCopy(rewritten, maskSavings) is { } copied)
				rewritten = copied;
		}
		if (TryPlacePackedTargetWithEarlyDependencies(rewritten ?? packed) is { } movedWithDependencies)
		{
			rewritten = movedWithDependencies;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		if (TryPackHunkRelocationOperands(rewritten ?? packed) is { } relocated)
			rewritten = relocated;
		if (TryPlacePackedBranchCluster(rewritten ?? packed) is { } cluster)
		{
			rewritten = cluster;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		while (TryExchangePackedCallTarget(rewritten ?? packed) is { } exchanged)
		{
			rewritten = exchanged;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		if (TryExchangePackedCallTargetWithCallee(rewritten ?? packed) is { } exchangedWithCallee)
		{
			rewritten = exchangedWithCallee;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		while (TryPackHunkRelocationOperands(rewritten ?? packed, allowRangeExchange: true) is { } repacked)
		{
			rewritten = repacked;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		// Once larger groups have settled, a lone long call can justify a
		// move without changing the layout chosen for those groups first.
		while (TryMoveCallTarget(rewritten ?? packed, PackedTargetPass.Single) is { } singleTarget)
		{
			rewritten = singleTarget;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		// Once larger groups have settled, reconsider closed callers with a
		// single remaining long transfer against the final displacement ranges.
		while (TryMovePackedCallerEarlier(rewritten ?? packed, Offset, singleCallOnly: true) is { } singleCaller)
		{
			rewritten = singleCaller;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		// Forward calls can reach a late target by moving it toward its callers.
		while (TryMoveCallTarget(rewritten ?? packed, PackedTargetPass.Forward) is { } earlierTarget)
		{
			rewritten = earlierTarget;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		while (TryExchangePackedCallTarget(rewritten ?? packed, allowNearbySizes: true) is { } nearby)
		{
			rewritten = nearby;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
		}
		ExchangeTransfers(includeShortRelocations: false);

		// Eliminate compact records after settling long transfers. Their
		// code savings can cover widening additional BRA/BSR instructions
		// on a final pass that must reduce the long relocation count.
		var exchangeLimit = Offset;
		ExchangeTransfers(includeShortRelocations: true);
		if (Offset < exchangeLimit)
			ExchangeTransfers(includeShortRelocations: false, exchangeLimit);
		// Moving neighboring closed ranges together keeps their internal
		// branches in reach. Only spend savings from this additional pass.
		var clusterLimit = Offset;
		while (TryCompactPackedUnconditionalBranches(rewritten ?? packed) is { } smaller)
			rewritten = smaller;
		ExchangeTransfers(includeShortRelocations: true, span: 2);
		ExchangeTransfers(includeShortRelocations: false, clusterLimit, span: 2);
		ExchangeTransfers(includeShortRelocations: false, clusterLimit, span: 3);
		// A three-range exchange can unlock compact calls and leave
		// new single-range moves within the resulting size budget.
		var finalLimit = Offset;
		ExchangeTransfers(includeShortRelocations: true, span: 3);
		ExchangeTransfers(includeShortRelocations: false, finalLimit);
		ExchangeTransfers(includeShortRelocations: false, finalLimit, span: 4);
		if (FoldPackedAddressCopies(rewritten ?? packed) is { } folded)
		{
			rewritten = folded;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			ExchangeTransfers(includeShortRelocations: false);
		}
		var testLimit = Offset;
		if (FoldPackedRegisterTests(rewritten ?? packed) is { } tested)
		{
			rewritten = tested;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			// Keep at least one longword of the savings when widening branches.
			for (var span = 1; span <= 3; span++)
				ExchangeTransfers(includeShortRelocations: false, testLimit - 4, span);
		}
		var booleanLimit = Offset;
		if (FoldPackedBooleanInputs(rewritten ?? packed) is { } simplified)
		{
			rewritten = simplified;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			for (var span = 1; span <= 4; span++)
				ExchangeTransfers(includeShortRelocations: false, booleanLimit - 4, span);
		}
		var maskLimit = Offset;
		if (FoldPackedMaskedNegations(rewritten ?? packed) is { } narrowed)
		{
			rewritten = narrowed;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			ExchangeTransfers(includeShortRelocations: true, span: 4);
			for (var span = 1; span <= 4; span++)
				ExchangeTransfers(includeShortRelocations: false, maskLimit - 4, span);
		}
		var immediateLimit = Offset;
		if (FoldPackedAddressImmediates(rewritten ?? packed) is { } shortenedImmediates)
		{
			rewritten = shortenedImmediates;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			ExchangeTransfers(includeShortRelocations: true, span: 2);
			for (var span = 1; span <= 4; span++)
				ExchangeTransfers(includeShortRelocations: false, immediateLimit - 4, span);
		}
		var updateLimit = Offset;
		if (FoldPackedAddressUpdates(rewritten ?? packed) is { } updates)
		{
			rewritten = updates;
			while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
				rewritten = compact;
			ExchangeTransfers(includeShortRelocations: true, span: 3);
			for (var span = 1; span <= 5; span++)
				ExchangeTransfers(includeShortRelocations: false, updateLimit - 4, span);
		}
		// After compaction, retry exchanges that need to switch a copied
		// dependency back to its original. Validate both moves together.
		while (TryCompactPackedUnconditionalBranches(rewritten ?? packed) is { } shorter)
			rewritten = shorter;
		var leafEntries = GetPackedLeafOriginals();
		if (leafEntries.Count != 0)
		{
			// A caller can also depend on a nearby copy. Moving it toward
			// its absolute callee may bring the original leaf back in range.
			for (var span = 1; span <= 3; span++)
				while ((TryExchangePackedTransfer(rewritten ?? packed, true, Offset, false, span, leafEntries) ??
					TryExchangePackedTransfer(rewritten ?? packed, false, Offset, false, span, leafEntries))
					is { } exchangedLeaf)
				{
					rewritten = exchangedLeaf;
					while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } relaxedLeaf)
						rewritten = relaxedLeaf;
				}
			while (TryCompactPackedUnconditionalBranches(rewritten ?? packed) is { } compactLeaf)
				rewritten = compactLeaf;
		}
		if (FoldPackedStoreMasks(rewritten ?? packed) is { } stores)
		{
			rewritten = stores;
			while (TryCompactPackedUnconditionalBranches(rewritten) is { } compactStore)
				rewritten = compactStore;
		}
		var loadLimit = Offset;
		if (FoldPackedUnsignedLoads(rewritten ?? packed) is { } unsignedLoads)
		{
			rewritten = unsignedLoads;
			while (TryCompactPackedUnconditionalBranches(rewritten) is { } compactLoad)
				rewritten = compactLoad;
			for (var span = 1; span <= 3; span++)
				ExchangeTransfers(includeShortRelocations: false, loadLimit - 4, span);
		}
		// Final shortening can open a narrow landing interval. A method
		// following a generated copy ending in RTS is also a closed caller.
		while (TryMovePackedCallerEarlier(rewritten ?? packed, Offset, singleCallOnly: true,
			includeCopyEnds: true) is { } lateCaller)
			rewritten = lateCaller;
		if (FoldPackedBooleanMasks(rewritten ?? packed) is { } booleans)
		{
			rewritten = booleans;
			while (TryCompactPackedUnconditionalBranches(rewritten) is { } compactBoolean)
				rewritten = compactBoolean;
		}
		if (FoldPackedDeadTests(rewritten ?? packed) is { } testedFlags)
		{
			rewritten = testedFlags;
			while (TryCompactPackedUnconditionalBranches(rewritten) is { } compactFlags)
				rewritten = compactFlags;
			while (TryMovePackedCallerEarlier(rewritten, Offset, singleCallOnly: true,
				includeCopyEnds: true) is { } closerCaller)
				rewritten = closerCaller;
			// A straight move may still overflow a crossing word branch.
			// Exchange nearby-sized ranges using the newly shortened spans.
			ExchangeTransfers(includeShortRelocations: false);
		}
		return rewritten;

		void ExchangeTransfers(bool includeShortRelocations, int? limit = null, int span = 1)
		{
			while ((TryExchangePackedTransfer(rewritten ?? packed, false, limit ?? Offset, includeShortRelocations, span) ??
				TryExchangePackedTransfer(rewritten ?? packed, true, limit ?? Offset, includeShortRelocations, span))
				is { } exchanged)
			{
				rewritten = exchanged;
				while (TryRelaxInRange(rewritten, includeShortRelocations: true) is { } compact)
					rewritten = compact;
			}
		}

		HunkFunctionTableLayout? TryRelaxInRange(HunkFunctionTableLayout layout, bool includeShortRelocations = false)
		{
			var transfers = GetPackedHunkTransfers(layout, longOnly: !includeShortRelocations).Where(fixup =>
				Word(PlaceHunkLabel(layout, fixup.Target, _labels[fixup.Target]) - layout.Place(fixup.Offset)))
				.ToArray();
			if (transfers.Length == 0) return null;

			// Some packed layouts can only accept a subset at the signed
			// displacement boundary. Preserve all existing fixups in either case.
			var widths = new Dictionary<int, bool>();
			var result = TryRewritePackedHunkLayout(layout, widths, null, null, sizeLimit, transfers,
				allowShortRelocationSavings: includeShortRelocations);
			if (result is not null) return result;
			foreach (var transfer in transfers)
				if (TryRewritePackedHunkLayout(layout, widths, null, null, sizeLimit, [transfer],
					allowShortRelocationSavings: includeShortRelocations) is { } single)
					return single;
			return null;
		}

		HunkFunctionTableLayout? TryMoveCallTarget(HunkFunctionTableLayout layout, PackedTargetPass pass)
		{
			var earlier = pass == PackedTargetPass.Forward;
			var originals = earlier ? GetPackedLeafOriginals() : null;
			var closed = SafeHunkCodeEnds(_buffer.DataStartOffset!.Value).ToHashSet();
			var groups = GetPackedHunkTransfers(layout).Where(transfer => transfer.CanRelaxToPcRelative)
				.GroupBy(transfer => transfer.Target, StringComparer.Ordinal)
				.Where(group => !movedTargets.Contains(group.Key))
				.Where(group => pass switch
				{
					PackedTargetPass.Shared => group.Count() > 1,
					PackedTargetPass.Single => group.Count() == 1,
					_ => group.Any(call => call.Offset < _labels[group.Key])
				})
				.OrderByDescending(group => group.Count()).ThenBy(group => _labels[group.Key]);
			foreach (var group in groups)
			{
				var start = _labels[group.Key];
				if (start <= layout.Slot || start >= layout.Method || !closed.Contains(start) ||
					!_labels.TryGetValue(group.Key + ":end", out var end) ||
					end <= start || end >= layout.Method || !closed.Contains(end))
					continue;

				var incident = _branches.Where(branch => InMethod(branch.OpcodeOffset) ||
					InMethod(_labels[branch.Target])).ToArray();
				var slots = closed.Where(slot => earlier ? slot > layout.Slot && slot < start :
					slot > end && slot < layout.Method);
				foreach (var (move, transfers) in slots
					.Select(slot =>
					{
						var move = new HunkMethodMove(start, end, slot);
						var target = layout.Place(move.Place(start));
						return (Move: move, Transfers: group.Where(transfer =>
							Word(target - layout.Place(move.Place(transfer.Offset)))).ToArray());
					})
					.Where(candidate => candidate.Transfers.Length != 0)
					.OrderByDescending(candidate => candidate.Transfers.Length)
					.ThenBy(candidate => earlier ? -candidate.Move.Slot : candidate.Move.Slot))
				{
					// Reject unreachable incoming and outgoing edges before
					// projecting the whole image. The final check uses exact widths.
					var slack = 2 * (incident.Length + transfers.Length);
					Dictionary<int, string>? retargeted = null;
					if (incident.Any(branch =>
					{
						var source = layout.Place(move.Place(branch.OpcodeOffset)) + 2;
						var displacement = layout.Place(move.Place(_labels[branch.Target])) - source;
						// A forward move may put a copied leaf out of reach but
						// bring its original within the same word branch's range.
						if (!Word(displacement) && originals is not null && InMethod(branch.OpcodeOffset) &&
							_buffer.ReadWord(branch.OpcodeOffset) is 0x6000 or 0x6100 &&
							originals.TryGetValue(branch.Target, out var original))
						{
							displacement = layout.Place(move.Place(_labels[original])) - source;
							retargeted ??= [];
							retargeted[branch.OpcodeOffset] = original;
						}
						return displacement < short.MinValue - slack || displacement > short.MaxValue + slack;
					}))
						continue;

					if (TryRewritePackedHunkLayout(layout, FindWidenedCalls(move, incident), move, null,
						pass == PackedTargetPass.Shared ? sizeLimit : Offset,
						transfers, retargetedBranches: retargeted) is { } placed)
					{
						movedTargets.Add(group.Key);
						return placed;
					}
				}

				bool InMethod(int offset) => offset >= start && offset < end;
			}
			return null;
		}

		static bool Word(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}

	private Dictionary<string, string> GetPackedLeafOriginals()
	{
		var originals = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var endLabel in _labels.MethodEndLabelNames)
		{
			var method = endLabel[..^4];
			var copy = LeafCloneLabel(method);
			if (!_labels.ContainsKey(copy) || !_labels.TryGetValue(method, out var start)) continue;
			var end = _labels[endLabel];
			// Extended clones may have shortened outgoing transfers. Only
			// substitute a leaf whose branches are entirely local.
			bool Inside(int offset) => offset >= start && offset < end;
			if (_addresses.Any(address => Inside(address.Offset)) ||
				_branches.Any(branch => Inside(branch.OpcodeOffset) && !Inside(_labels[branch.Target])))
				continue;
			originals.Add(copy, method);
		}
		return originals;
	}

	private HunkFunctionTableLayout? TryCompactPackedUnconditionalBranches(HunkFunctionTableLayout layout)
	{
		var destinations = GetInstructionRewriteDestinations();
		var widths = _branches.Where(branch =>
		{
			var source = branch.OpcodeOffset;
			if (source < layout.Slot || (source >= layout.Method && source < layout.MethodEnd) ||
				_buffer.ReadWord(source) is not (0x6000 or 0x6100) ||
				_labels.HasOffset(source + 2) || destinations.Contains(source + 2)) return false;
			var operand = layout.Place(source) + 2;
			var target = PlaceHunkLabel(layout, branch.Target, _labels[branch.Target]);
			return FitsByte(target - operand - (target >= operand + 2 ? 2 : 0));
		}).ToDictionary(branch => branch.OpcodeOffset, _ => true);
		if (widths.Count == 0) return null;

		// BRA and BSR have the same MC68000 timings at either width.
		var compact = TryRewritePackedHunkLayout(layout, widths, null, null, Offset);
		if (compact is not null) return compact;
		foreach (var source in widths.Keys)
			if (TryRewritePackedHunkLayout(layout, new Dictionary<int, bool> { [source] = true },
				null, null, Offset) is { } single)
				return single;
		return null;
	}

	private IEnumerable<AddressFixup> GetPackedHunkTransfers(HunkFunctionTableLayout layout, bool longOnly = true)
	{
		var operands = GetExecutableInstructionStream()
			.Where(instruction => instruction.IsDecoded && instruction.Length == 6 &&
				instruction.Opcode is 0x4EB9 or 0x4EF9)
			.Select(instruction => instruction.Offset + 2).ToHashSet();
		var destinations = GetInstructionRewriteDestinations();
		return _addresses.Where(fixup => !fixup.External && fixup.Addend == 0 &&
			(fixup.CanRelaxToPcRelative || fixup.RelaxAfterLayout) && operands.Contains(fixup.Offset) &&
			(!longOnly || layout.Place(fixup.Offset) > ushort.MaxValue) &&
			(fixup.Offset < layout.Method || fixup.Offset >= layout.MethodEnd) &&
			!_labels.HasOffset(fixup.Offset) && !_labels.HasOffset(fixup.Offset + 2) &&
			!destinations.Contains(fixup.Offset + 2));
	}
}
