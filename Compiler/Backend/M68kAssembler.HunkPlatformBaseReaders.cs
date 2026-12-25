/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? PlacePackedHunkPlatformBaseReaders(HunkFunctionTableLayout packed)
	{
		if (!CompactSameHunkAddresses || _longAlignmentLabels.Count != 0 ||
			_buffer.DataStartOffset is not { } codeEnd || !GetEarlyBaseReads(packed, codeEnd).Any())
			return null;

		// Earlier HUNK layout changes can bring more word branches into byte
		// range. Budget their savings for moving methods without growing code.
		var sizeLimit = Offset;
		var destinations = GetInstructionRewriteDestinations();
		var shortBranches = _branches.Where(branch =>
		{
			var source = branch.OpcodeOffset;
			if (!branch.CanRelaxToShort || !IsWordBranchOpcode(_buffer.ReadWord(source)) ||
				source < packed.Slot || (source >= packed.Method && source < packed.MethodEnd) ||
				source + 4 > codeEnd || _labels.HasOffset(source + 2) || destinations.Contains(source + 2))
				return false;

			var target = PlaceHunkLabel(packed, branch.Target, _labels[branch.Target]);
			var operand = packed.Place(source) + 2;
			return FitsByte(target - operand - (target >= operand + 2 ? 2 : 0));
		}).ToDictionary(branch => branch.OpcodeOffset, _ => true);
		HunkFunctionTableLayout? rewritten = null;
		if (shortBranches.Count != 0 &&
			TryRewritePackedHunkLayout(packed, shortBranches, null, null, sizeLimit) is { } compact)
			rewritten = compact;

		while (TryMoveReader(rewritten ?? packed, sizeLimit) is { } moved) rewritten = moved;
		return rewritten;
	}

	private IEnumerable<PlatformBaseAccess> GetEarlyBaseReads(HunkFunctionTableLayout packed, int codeEnd)
	{
		foreach (var label in _hunkPlatformBaseSlots)
		{
			var slot = _labels[label];
			if (slot >= codeEnd || slot <= packed.Slot) continue;
			foreach (var access in ReadPlatformBaseAccesses(label, codeEnd))
			{
				var operand = access.Fixup.Offset;
				if ((access.Opcode & 0xF1FF) == 0x207A && packed.Place(operand) > ushort.MaxValue &&
					packed.Place(slot) - packed.Place(operand) > short.MaxValue)
					yield return access;
			}
		}
	}

	private readonly record struct HunkMethodMove(int Start, int End, int Slot)
	{
		public bool Contains(int offset) => offset >= Start && offset < End;

		public int Place(int offset) => Slot < Start ? PlaceEarlier(offset) : PlaceLater(offset);

		private int PlaceLater(int offset) => offset < Start || offset >= Slot ? offset :
			offset < End ? offset + Slot - End : offset - (End - Start);

		private int PlaceEarlier(int offset) => offset < Slot || offset >= End ? offset :
			offset < Start ? offset + End - Start : offset - (Start - Slot);
	}

	private HunkFunctionTableLayout? TryMoveReader(HunkFunctionTableLayout packed, int sizeLimit)
	{
		var codeEnd = _buffer.DataStartOffset!.Value;
		var slots = SafeHunkCodeEnds(codeEnd).Order().ToArray();
		var closed = slots.ToHashSet();
		var readOperands = GetExecutableInstructionStream().Where(instruction =>
			instruction.IsDecoded && instruction.Length == 6 && (instruction.Opcode & 0xF1FF) == 0x2079)
			.Select(instruction => instruction.Offset + 2).ToHashSet();
		var destinations = GetInstructionRewriteDestinations();
		foreach (var access in GetEarlyBaseReads(packed, codeEnd).OrderBy(access => access.Fixup.Offset))
		{
			var operand = access.Fixup.Offset;
			if (!readOperands.Contains(operand) || destinations.Contains(operand + 2)) continue;
			var baseSlot = _labels[access.Fixup.Target];
			foreach (var endLabel in _labels.MethodEndLabelNames)
			{
				if (!_labels.TryGetValue(endLabel[..^4], out var start) ||
					start <= packed.Slot || start > operand - 2 || !closed.Contains(start))
					continue;
				var end = _labels[endLabel];
				if (end < operand + 4 || end >= baseSlot || !closed.Contains(end)) continue;

				foreach (var slot in slots)
				{
					if (slot <= end || slot >= baseSlot || slot >= packed.Method) continue;
					var move = new HunkMethodMove(start, end, slot);
					if (baseSlot - move.Place(operand) > short.MaxValue) continue;

					// Both BSR widths take 18 MC68000 cycles. Keep conditional
					// branches and their fallthroughs at their original widths.
					var widen = FindWidenedCalls(move);
					if (TryRewritePackedHunkLayout(packed, widen, move, access, sizeLimit) is { } placed)
						return placed;
				}
				break;
			}
		}
		return null;
	}

	private Dictionary<int, bool> FindWidenedCalls(HunkMethodMove move, IEnumerable<BranchFixup>? branches = null) =>
		FindWidenedCalls(move.Place, move.Contains, branches);

	private Dictionary<int, bool> FindWidenedCalls(Func<int, int> place, Func<int, bool> moves,
		IEnumerable<BranchFixup>? branches) =>
		(branches ?? _branches).Where(branch =>
		{
			var source = branch.OpcodeOffset;
			var target = _labels[branch.Target];
			var opcode = _buffer.ReadWord(source);
			return branch.CanRelaxToShort && (opcode & 0xFF00) == 0x6100 && (opcode & 255) != 0 &&
				moves(target) && !FitsByte(place(target) - (place(source) + 2));
		}).ToDictionary(branch => branch.OpcodeOffset, _ => false);

	private HunkFunctionTableLayout? TryRewritePackedHunkLayout(HunkFunctionTableLayout packed,
		IReadOnlyDictionary<int, bool> widths, HunkMethodMove? move, PlatformBaseAccess? load,
		int sizeLimit, IReadOnlyList<AddressFixup>? transfers = null, HunkMethodMove? callerMove = null,
		bool allowShortRelocationSavings = false, HunkMethodMove? dependencyMove = null,
		bool requireLongRelocationSavings = false, IReadOnlyDictionary<int, string>? retargetedBranches = null)
	{
		transfers ??= [];
		int Rotate(int offset)
		{
			var dependencyPosition = dependencyMove?.Place(offset) ?? offset;
			var placed = callerMove?.Place(dependencyPosition) ?? dependencyPosition;
			return move?.Place(placed) ?? placed;
		}
		var widened = widths.Where(pair => !pair.Value).Select(pair => Rotate(pair.Key)).OrderDescending().ToArray();
		var shortened = widths.Where(pair => pair.Value).Select(pair => Rotate(pair.Key)).ToArray();
		if (Offset + 2 * (widened.Length - shortened.Length - transfers.Count - (load.HasValue ? 1 : 0)) > sizeLimit)
			return null;

		var removals = shortened.Select(source => source + 4).ToList();
		removals.AddRange(transfers.Select(transfer => Rotate(transfer.Offset) + 4));
		if (load is { } reader) removals.Add(Rotate(reader.Fixup.Offset) + 4);
		var insertions = widened.Reverse().Select(source => source + 2).ToArray();
		var removalEnds = removals.ToArray();
		Array.Sort(removalEnds);
		int AfterWidening(int offset) => offset + 2 * EditsBefore(insertions, offset);
		int Translate(int offset) => AfterWidening(offset) - 2 * EditsBefore(removalEnds, offset);
		int Place(int offset) => Translate(Rotate(offset));
		bool IsMethodEnd(string label, int offset) => label.EndsWith(":end", StringComparison.Ordinal) &&
			_labels.TryGetValue(label[..^4], out var start) && start < offset;
		int RotateLabel(string label, int offset) => IsMethodEnd(label, offset) ?
			Rotate(offset - 1) + 1 : Rotate(offset);

		var adjusted = packed with
		{
			Method = Place(packed.Method),
			MethodEnd = Place(packed.MethodEnd),
			Table = Place(packed.Table),
			TableEnd = Place(packed.TableEnd),
		};
		int PlacePacked(int offset) => adjusted.Place(Place(offset));
		int LabelPacked(string label)
		{
			var old = _labels[label];
			var position = Translate(RotateLabel(label, old));
			return IsMethodEnd(label, old) ? adjusted.Place(position - 1) + 1 : adjusted.Place(position);
		}
		var replaced = transfers.Select(transfer => transfer.Offset).ToHashSet();
		if (load is { } access) replaced.Add(access.Fixup.Offset);
		if (Place(packed.Slot) != packed.Slot ||
			adjusted.MethodEnd - adjusted.Method != packed.MethodEnd - packed.Method ||
			adjusted.Place(adjusted.TableEnd - 4) > ushort.MaxValue ||
			(load is { } change && LabelPacked(change.Fixup.Target) - PlacePacked(change.Fixup.Offset)
				is < short.MinValue or > short.MaxValue) ||
			transfers.Any(transfer => LabelPacked(transfer.Target) - PlacePacked(transfer.Offset)
				is < short.MinValue or > short.MaxValue))
			return null;

		var oldLongs = _addresses.Count(fixup => !fixup.External && packed.Place(fixup.Offset) > ushort.MaxValue);
		var newLongs = _addresses.Count(fixup => !fixup.External && !replaced.Contains(fixup.Offset) &&
			PlacePacked(fixup.Offset) > ushort.MaxValue);
		if (newLongs > oldLongs || (newLongs == oldLongs &&
			(requireLongRelocationSavings || (!allowShortRelocationSavings && replaced.Count != 0))) ||
			!RetainsFixupsAndAlignment(PlacePacked, LabelPacked, replaced, retargetedBranches, widths))
			return null;

		if (retargetedBranches is not null)
			for (var i = 0; i < _branches.Count; i++)
				if (retargetedBranches.TryGetValue(_branches[i].OpcodeOffset, out var target))
					_branches[i] = _branches[i] with { Target = target };
		if (dependencyMove is { } dependencyRange) ApplyMove(dependencyRange);
		if (callerMove is { } callerRange) ApplyMove(callerRange);
		if (move is { } range) ApplyMove(range);
		foreach (var source in widened)
		{
			_buffer.InsertBytes(source + 2, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			_buffer.WriteWord(source, _buffer.ReadWord(source) & 0xFF00);
		}

		var removed = new List<(int Offset, int Count)>(shortened.Length);
		foreach (var old in shortened)
		{
			var source = AfterWidening(old);
			_buffer.WriteWord(source, _buffer.ReadWord(source) | 1);
			removed.Add((source + 2, 2));
		}
		if (transfers.Count != 0)
		{
			var rewritten = transfers.Select(transfer => (
				Operand: AfterWidening(Rotate(transfer.Offset)), transfer.Target)).ToArray();
			RewriteFarTransfersAsWordBranches(rewritten, removed);
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.PlaceHunkCallTargets), 2 * transfers.Count);
		}
		_buffer.RemoveByteRanges(removed);
		if (load is { } selected)
		{
			var rebased = selected with { Fixup = selected.Fixup with { Offset = Place(selected.Fixup.Offset) } };
			var slot = _labels[rebased.Fixup.Target];
			MoveHunkPlatformBaseSlot(rebased.Fixup.Target, slot, slot, [rebased]);
		}
		if (shortened.Length != widened.Length)
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.PlaceHunkPlatformBaseSlots),
				2 * (shortened.Length - widened.Length));
		return adjusted;

		void ApplyMove(HunkMethodMove range)
		{
			var (start, middle, end) = range.Slot < range.Start ?
				(range.Slot, range.Start, range.End) : (range.Start, range.End, range.Slot);
			_buffer.RotateCodeRanges(start, middle, end, range.Place,
				(label, offset) => IsMethodEnd(label, offset) ?
					range.Place(offset - 1) + 1 : range.Place(offset));
		}

		static int EditsBefore(int[] offsets, int offset)
		{
			var index = Array.BinarySearch(offsets, offset);
			return index >= 0 ? index + 1 : ~index;
		}
	}

	private static bool FitsByte(int displacement) =>
		displacement is >= sbyte.MinValue and <= sbyte.MaxValue and not 0;
}
