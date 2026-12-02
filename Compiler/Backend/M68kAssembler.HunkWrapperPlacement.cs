/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private void PlaceFarIndirectCallWrappers()
	{
		if (_buffer.DataStartOffset is not { } codeEnd || _longAlignmentLabels.Count != 0) return;

		var addressTaken = _addresses.Where(fixup =>
			!fixup.External && fixup.Offset >= codeEnd && fixup.Addend == 0)
			.Select(fixup => fixup.Target).ToHashSet(StringComparer.Ordinal);
		var possibleTransfers = _addresses.Where(fixup =>
			!fixup.External && fixup.CanRelaxToPcRelative && fixup.Addend == 0 &&
			fixup.Offset >= 2 && fixup.Offset + 4 <= codeEnd &&
			_buffer.ReadWord(fixup.Offset - 2) is 0x4EB9 or 0x4EF9 &&
			!_labels.HasOffset(fixup.Offset + 2)).ToArray();
		var closedBoundaries = GetExecutableInstructionStream()
			.Where(instruction => instruction.IsDecoded && instruction.Kind is
				(M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch))
			.Select(instruction => instruction.Offset + instruction.Length).ToHashSet();

		var wrappers = new List<(int Start, int End, AddressFixup Transfer)>();
		var slots = new HashSet<int>();
		foreach (var endLabel in _labels.MethodEndLabelNames)
		{
			var end = _labels[endLabel];
			if (!closedBoundaries.Contains(end) || end > codeEnd) continue;
			slots.Add(end);
			var label = endLabel[..^4];
			if (!addressTaken.Contains(label) || !_labels.TryGetValue(label, out var start) ||
				end - start is < 6 or > 64 || !closedBoundaries.Contains(start))
				continue;
			var transfers = possibleTransfers.Where(fixup => fixup.Offset - 2 >= start && fixup.Offset + 4 <= end)
				.Take(2).ToArray();
			if (transfers.Length == 1) wrappers.Add((start, end, transfers[0]));
		}

		var groups = new List<List<(int Start, int End, AddressFixup Transfer)>>();
		foreach (var wrapper in wrappers.DistinctBy(wrapper => wrapper.Start).OrderBy(wrapper => wrapper.Start))
		{
			if (groups.Count > 0 && groups[^1][^1].End == wrapper.Start &&
				groups[^1][^1].Transfer.Target == wrapper.Transfer.Target)
				groups[^1].Add(wrapper);
			else groups.Add([wrapper]);
		}

		var families = groups.Where(group => group.Count > 1).OrderByDescending(group => group.Count).ToArray();
		var packed = SelectHunkFunctionTableLayout();
		foreach (var (group, first, count) in Candidates())
		{
			var run = (Start: group[first].Start, End: group[first + count - 1].End,
				Target: group[first].Transfer.Target,
				Operands: group.Skip(first).Take(count).Select(wrapper => wrapper.Transfer.Offset).ToArray());
			var target = _labels[run.Target];
			if (target >= run.Start) continue;
			foreach (var slot in slots.Where(slot => slot < run.Start && Math.Abs(target - slot) < short.MaxValue)
				.OrderBy(slot => Math.Abs(target - slot)).ThenBy(slot => slot))
			{
				// Rotating whole methods keeps the call path and existing instruction
				// widths. Check both raw and packed addresses before changing offsets.
				int Place(int offset) => offset < slot || offset >= run.End ? offset :
					offset < run.Start ? offset + run.End - run.Start : offset - run.Start + slot;
				int Label(string label, int offset) =>
					label.EndsWith(":end", StringComparison.Ordinal) && _labels.TryGetValue(label[..^4], out var first) && first < offset
						? Place(offset - 1) + 1 : Place(offset);

				if (!run.Operands.All(operand => FitsWord(Label(run.Target, target) - Place(operand)))) continue;
				if (!RetainsFixupsAndAlignment(Place, label => Label(label, _labels[label]))) continue;
				if (packed is not null)
				{
					// Keep the table move and its selection guard intact.
					var packedMethod = Place(packed.Method);
					var packedEnd = Place(packed.MethodEnd - 1) + 1;
					if (packedEnd - packedMethod != packed.MethodEnd - packed.Method ||
						Place(packed.Slot - 1) + 1 != Place(packed.Slot))
						continue;
					var adjusted = packed with { Slot = Place(packed.Slot), Method = packedMethod, MethodEnd = packedEnd };
					int PlacePacked(int offset) => adjusted.Place(Place(offset));
					int LabelPacked(string label)
					{
						var position = _labels[label];
						var placed = Label(label, position);
						return label.EndsWith(":end", StringComparison.Ordinal) && _labels.TryGetValue(label[..^4], out var start) && start < position
							? adjusted.Place(placed - 1) + 1 : adjusted.Place(placed);
					}

					if (!run.Operands.All(operand => FitsWord(LabelPacked(run.Target) - PlacePacked(operand))) ||
						!RetainsFixupsAndAlignment(PlacePacked, LabelPacked))
						continue;
				}

				_buffer.RotateCodeRanges(slot, run.Start, run.End, Place, Label);
				ReplaceFarTransfersWithWordBranches(run.Operands.Select(Place).ToArray(), run.Target);
				RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.ClusterIndirectCallWrappers), run.Operands.Length * 2);
				return;
			}
		}

		IEnumerable<(List<(int Start, int End, AddressFixup Transfer)> Group, int First, int Count)> Candidates()
		{
			foreach (var family in families) yield return (family, 0, family.Count);

			// A full family may cross an existing branch at the limit of its
			// encoding. Smaller contiguous groups can still be placed safely.
			foreach (var family in families)
				for (var count = family.Count / 2; count >= 1; count /= 2)
				{
					yield return (family, 0, count);
					yield return (family, family.Count - count, count);
				}
		}

		static bool FitsWord(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
