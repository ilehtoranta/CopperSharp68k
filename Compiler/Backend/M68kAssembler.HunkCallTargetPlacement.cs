/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private HunkFunctionTableLayout? PlaceHunkCallTargets()
	{
		if (!CompactSameHunkAddresses || _buffer.DataStartOffset is not { } codeEnd ||
			_longAlignmentLabels.Count != 0)
			return null;

		var packed = SelectHunkFunctionTableLayout();
		if (packed is null && _hunkFunctionTables.Count != 0) return null;

		var instructions = GetExecutableInstructionStream();
		var closedBoundaries = instructions.Where(instruction => instruction.IsDecoded &&
			instruction.Kind is (M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch))
			.Select(instruction => instruction.Offset + instruction.Length).ToHashSet();
		if (!closedBoundaries.Contains(codeEnd)) return null;

		int Original(int offset) => packed?.Place(offset) ?? offset;
		var oldLongCount = _addresses.Count(fixup => !fixup.External && Original(fixup.Offset) > ushort.MaxValue);
		var transferOperands = instructions.Where(instruction => instruction.IsDecoded &&
			instruction.Length == 6 && instruction.Opcode is 0x4EB9 or 0x4EF9)
			.Select(instruction => instruction.Offset + 2).ToHashSet();
		var destinations = GetInstructionRewriteDestinations();
		var groups = _addresses.Where(fixup => !fixup.External && fixup.CanRelaxToPcRelative &&
				fixup.Addend == 0 && Original(fixup.Offset) > ushort.MaxValue &&
				transferOperands.Contains(fixup.Offset) && !_labels.HasOffset(fixup.Offset + 2) &&
				!destinations.Contains(fixup.Offset + 2))
			.GroupBy(fixup => fixup.Target, StringComparer.Ordinal)
			.Where(group => group.Count() > 1)
			.OrderByDescending(group => group.Count()).ThenBy(group => _labels[group.Key]);
		var incoming = _branches.CountBy(branch => branch.Target, StringComparer.Ordinal)
			.ToDictionary(StringComparer.Ordinal);
		var addressTaken = _addresses.Where(fixup => !fixup.External)
			.Select(fixup => fixup.Target).ToHashSet(StringComparer.Ordinal);

		foreach (var group in groups)
		{
			var retargeted = new Dictionary<int, string>();
			var methods = new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal);
			if (!Collect(group.Key)) continue;

			var ranges = methods.Values.OrderBy(range => range.Start).ToArray();
			if (ranges.Skip(1).Where((range, index) => range.Start < ranges[index].End).Any()) continue;
			var operands = group.Select(fixup => fixup.Offset).ToArray();
			var replaced = operands.ToHashSet();
			var movedBytes = ranges.Sum(range => range.End - range.Start);

			// Append complete routines past the existing calls and leaf copies.
			// Preserve the relative order of both the moved and retained code.
			int Rotate(int offset)
			{
				if (offset >= codeEnd) return offset;
				var removed = 0;
				foreach (var range in ranges)
				{
					if (offset < range.Start) break;
					if (offset < range.End) return codeEnd - movedBytes + removed + offset - range.Start;
					removed += range.End - range.Start;
				}
				return offset - removed;
			}

			int LabelAfter(string label, int offset, Func<int, int> place) => IsMethodEnd(label, offset) ?
				place(offset - 1) + 1 : place(offset);

			var removalEnds = operands.Select(operand => Rotate(operand) + 4).Order().ToArray();
			int Shrink(int offset)
			{
				var index = Array.BinarySearch(removalEnds, offset);
				return offset - 2 * (index >= 0 ? index + 1 : ~index);
			}
			int Place(int offset) => Shrink(Rotate(offset));
			int Label(string label) => Shrink(LabelAfter(label, _labels[label], Rotate));
			if (!operands.All(operand => FitsWord(Label(group.Key) - Place(operand))) ||
				!RetainsFixupsAndAlignment(Place, Label, replaced, retargeted))
				continue;

			var adjusted = packed is null ? null : packed with
			{
				Method = Place(packed.Method),
				MethodEnd = Shrink(Rotate(packed.MethodEnd - 1) + 1),
				Table = Place(packed.Table),
				TableEnd = Place(packed.TableEnd),
			};
			int PlacePacked(int offset) => adjusted?.Place(Place(offset)) ?? Place(offset);
			int LabelPacked(string label) => adjusted is null ? Label(label) :
				IsMethodEnd(label, _labels[label]) ? adjusted.Place(Label(label) - 1) + 1 : adjusted.Place(Label(label));

			var remaining = _addresses.Where(fixup => !fixup.External && !replaced.Contains(fixup.Offset)).ToArray();
			var newLongCount = remaining.Count(fixup => PlacePacked(fixup.Offset) > ushort.MaxValue);
			if (newLongCount >= oldLongCount ||
				(adjusted is not null && (adjusted.Place(adjusted.TableEnd - 4) > ushort.MaxValue ||
					newLongCount >= remaining.Count(fixup => Place(fixup.Offset) > ushort.MaxValue))) ||
				!operands.All(operand => FitsWord(LabelPacked(group.Key) - PlacePacked(operand))) ||
				!RetainsFixupsAndAlignment(PlacePacked, LabelPacked, replaced, retargeted))
				continue;

			for (var i = 0; i < _branches.Count; i++)
				if (retargeted.TryGetValue(_branches[i].OpcodeOffset, out var clone))
					_branches[i] = _branches[i] with { Target = clone };

			var moved = 0;
			foreach (var range in ranges)
			{
				var start = range.Start - moved;
				var end = range.End - moved;
				int Append(int offset) => offset < start || offset >= codeEnd ? offset :
					offset < end ? offset + codeEnd - end : offset - (end - start);
				_buffer.RotateCodeRanges(start, end, codeEnd, Append,
					(label, offset) => LabelAfter(label, offset, Append));
				moved += range.End - range.Start;
			}
			ReplaceFarTransfersWithWordBranches(operands.Select(Rotate).ToArray(), group.Key);
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.PlaceHunkCallTargets), operands.Length * 2);
			return adjusted;

			bool Collect(string label)
			{
				if (methods.ContainsKey(label)) return true;
				var start = _labels[label];
				if (start == 0 || !closedBoundaries.Contains(start) ||
					!_labels.TryGetValue(label + ":end", out var end) ||
					end <= start || !closedBoundaries.Contains(end) ||
					(packed is not null && (start <= packed.Slot ||
						(start < packed.MethodEnd && packed.Method < end))))
					return false;

				methods.Add(label, (start, end));
				foreach (var branch in _branches.Where(branch => branch.OpcodeOffset >= start && branch.OpcodeOffset < end))
				{
					var target = _labels[branch.Target];
					if (target >= start && target < end) continue;
					var opcode = _buffer.ReadWord(branch.OpcodeOffset);
					if ((opcode & 0xFE00) != 0x6000) continue;

					// Prefer a previously emitted equivalent leaf copy. A routine
					// used by this one transfer can instead move with the caller.
					var clone = LeafCloneLabel(branch.Target);
					if (_labels.ContainsKey(clone))
						retargeted.Add(branch.OpcodeOffset, clone);
					else if (incoming.GetValueOrDefault(branch.Target) == 1 && !addressTaken.Contains(branch.Target))
						Collect(branch.Target);
				}
				return true;
			}
		}

		return null;

		bool IsMethodEnd(string label, int offset) => label.EndsWith(":end", StringComparison.Ordinal) &&
			_labels.TryGetValue(label[..^4], out var methodStart) && methodStart < offset;

		static bool FitsWord(int displacement) => displacement is >= short.MinValue and <= short.MaxValue;
	}
}
