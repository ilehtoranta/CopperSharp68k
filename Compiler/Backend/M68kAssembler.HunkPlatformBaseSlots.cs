/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private readonly List<string> _hunkPlatformBaseSlots = [];

	internal void TrackHunkPlatformBaseSlot(string label) => _hunkPlatformBaseSlots.Add(label);

	private readonly record struct PlatformBaseAccess(AddressFixup Fixup, ushort Opcode, int StoreScratch);

	private void PlaceHunkPlatformBaseSlots()
	{
		// Moving a slot is confined to the one writable CODE hunk. Never
		// move a BSS slot or move data through an existing table permutation.
		if (!CompactSameHunkAddresses || _longAlignmentLabels.Count != 0 ||
			_buffer.DataStartOffset is null ||
			_buffer.WritableDataStartOffset is null ||
			SelectHunkFunctionTableLayout() is not null)
			return;

		foreach (var label in _hunkPlatformBaseSlots)
		{
			var old = _labels[label];
			if (old < _buffer.WritableDataStartOffset!.Value || old + 4 > (_buffer.BssStartOffset ?? Offset) ||
				_labels.Any(item => item.Key != label && item.Value >= old && item.Value < old + 4) ||
				_addresses.Any(fixup => fixup.Offset >= old && fixup.Offset < old + 4))
				continue;

			var codeEnd = _buffer.DataStartOffset!.Value;
			var slots = SafeHunkCodeEnds(codeEnd);
			var accesses = ReadPlatformBaseAccesses(label, codeEnd).ToArray();
			const int wordSize = 4;
			if (accesses.Length == 0) continue;
			var midpoint = accesses.Min(access => access.Fixup.Offset) +
				(accesses.Max(access => access.Fixup.Offset) - accesses.Min(access => access.Fixup.Offset)) / 2;

			foreach (var candidate in slots.Select(slot => (
					Slot: slot,
					Accesses: accesses.Where(access => InRange(slot, access.Fixup.Offset)).ToArray()))
				.Where(candidate => candidate.Accesses.Length != 0)
				.OrderByDescending(candidate => candidate.Accesses.Count(access => access.Fixup.Offset > ushort.MaxValue))
				.ThenByDescending(candidate => candidate.Accesses.Length)
				.ThenBy(candidate => Math.Abs(candidate.Slot - midpoint))
				.ThenBy(candidate => candidate.Slot))
			{
				var (slot, changes) = candidate;
				var replaced = changes.Select(access => access.Fixup.Offset).ToHashSet();
				var loads = changes.Where(access => access.StoreScratch < 0).Select(access => access.Fixup.Offset).ToArray();

				int Place(int offset) =>
					offset + (offset >= slot ? wordSize : 0) - (offset >= old + wordSize ? wordSize : 0)
						- 2 * loads.Count(load => offset >= load + 4);
				int slotAddress = Place(slot) - wordSize;
				int Label(string name) => name == label ? slotAddress :
					_labels[name] == slot && name.EndsWith(":end", StringComparison.Ordinal) ? slotAddress : Place(_labels[name]);

				if (!changes.All(access => slotAddress - Place(access.Fixup.Offset) is >= short.MinValue and <= short.MaxValue) ||
					!RetainsFixupsAndAlignment(Place, Label, replaced))
					continue;

				MoveHunkPlatformBaseSlot(label, old, slot, changes);
				break;
			}

			static bool InRange(int slot, int operand) =>
				slot - (operand + (operand >= slot ? wordSize : 0)) is >= short.MinValue and <= short.MaxValue;
		}
	}

	private HunkFunctionTableLayout? PlacePackedHunkPlatformBaseSlots(HunkFunctionTableLayout packed)
	{
		if (!CompactSameHunkAddresses || _longAlignmentLabels.Count != 0 ||
			_buffer.DataStartOffset is not { } codeEnd ||
			_buffer.WritableDataStartOffset is not { } writableStart)
			return null;

		var decodedAccesses = GetExecutableInstructionStream()
			.Where(instruction => instruction.IsDecoded && instruction.Length == 6 &&
				((instruction.Opcode & 0xF1FF) == 0x2079 || (instruction.Opcode & 0xFFF0) == 0x23C0))
			.Select(instruction => instruction.Offset + 2).ToHashSet();
		var destinations = GetInstructionRewriteDestinations();
		var slots = SafeHunkCodeEnds(codeEnd)
			.Where(slot => slot > packed.Slot && (slot < packed.Method || slot > packed.MethodEnd)).ToArray();
		var oldLongCount = _addresses.Count(fixup => !fixup.External && packed.Place(fixup.Offset) > ushort.MaxValue);
		foreach (var label in _hunkPlatformBaseSlots)
		{
			var old = _labels[label];
			if (old < writableStart || old < packed.TableEnd || old + 4 > (_buffer.BssStartOffset ?? Offset) ||
				_labels.Any(item => item.Key != label && item.Value >= old && item.Value < old + 4) ||
				_addresses.Any(fixup => fixup.Offset >= old && fixup.Offset < old + 4))
				continue;

			// Only initializers with a declared scratch register can rewrite
			// their store. LEA d16(PC) and MOVE.L (An) use the same six bytes
			// and 20 MC68000 cycles as a register store to abs.l.
			var accesses = ReadPlatformBaseAccesses(label, codeEnd).Where(access =>
				decodedAccesses.Contains(access.Fixup.Offset) &&
				!destinations.Contains(access.Fixup.Offset + 2) &&
				(access.Fixup.Offset < packed.Method || access.Fixup.Offset >= packed.MethodEnd)).ToArray();
			foreach (var (slot, changes) in slots.Append(old).Select(slot => (
					Slot: slot, Changes: accesses.Where(access => FitsWord(
						packed.Place(slot) - packed.Place(access.Fixup.Offset))).ToArray()))
				.Where(candidate => candidate.Changes.Any(access => packed.Place(access.Fixup.Offset) > ushort.MaxValue))
				.OrderByDescending(candidate => candidate.Changes.Count(access => packed.Place(access.Fixup.Offset) > ushort.MaxValue))
				.ThenByDescending(candidate => candidate.Changes.Length)
				.ThenBy(candidate => candidate.Slot != old)
				.ThenBy(candidate => candidate.Slot))
			{
				var move = slot != old;
				var replaced = changes.Select(access => access.Fixup.Offset).ToHashSet();
				var loads = changes.Where(access => access.StoreScratch < 0)
					.Select(access => access.Fixup.Offset).ToArray();
				int Place(int offset) => offset + (move && offset >= slot ? 4 : 0) -
					(move && offset >= old + 4 ? 4 : 0) - 2 * loads.Count(load => offset >= load + 4);
				var slotAddress = Place(slot) - (move ? 4 : 0);
				var adjusted = packed with
				{
					Method = Place(packed.Method),
					MethodEnd = Place(packed.MethodEnd),
					Table = Place(packed.Table),
					TableEnd = Place(packed.TableEnd),
				};
				int PlacePacked(int offset) => adjusted.Place(Place(offset));
				int LabelPacked(string name)
				{
					if (name == label) return adjusted.Place(slotAddress);
					var offset = _labels[name];
					var position = Place(offset);
					if (!name.EndsWith(":end", StringComparison.Ordinal)) return adjusted.Place(position);
					if (move && offset == slot) position -= 4;
					return _labels.TryGetValue(name[..^4], out var start) && start < offset
						? adjusted.Place(position - 1) + 1 : adjusted.Place(position);
				}

				var remainingLongs = _addresses.Count(fixup =>
					!fixup.External && !replaced.Contains(fixup.Offset) && PlacePacked(fixup.Offset) > ushort.MaxValue);
				if (remainingLongs >= oldLongCount ||
					adjusted.Place(adjusted.TableEnd - 4) > ushort.MaxValue ||
					!changes.All(access => FitsWord(LabelPacked(label) - PlacePacked(access.Fixup.Offset))) ||
					!RetainsFixupsAndAlignment(PlacePacked, LabelPacked, replaced))
					continue;

				MoveHunkPlatformBaseSlot(label, old, slot, changes);
				return adjusted;
			}
		}

		return null;

		static bool FitsWord(int value) => value is >= short.MinValue and <= short.MaxValue;
	}

	private int[] SafeHunkCodeEnds(int codeEnd)
	{
		var methodEnds = _labels.MethodEndLabelNames.Select(label => _labels[label]).ToHashSet();
		return GetExecutableInstructionStream()
			.Where(instruction => instruction.IsDecoded &&
				instruction.Kind is (M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch))
			.Select(instruction => instruction.Offset + instruction.Length)
			.Where(offset => offset < codeEnd && (offset & 1) == 0 && methodEnds.Contains(offset))
			.Distinct().ToArray();
	}

	private IEnumerable<PlatformBaseAccess> ReadPlatformBaseAccesses(string label, int codeEnd)
	{
		foreach (var fixup in _addresses)
		{
			if (fixup.Target != label || fixup.External || !fixup.CanRelaxToPcRelative || fixup.Addend != 0 ||
				fixup.Offset < 2 || fixup.Offset + 4 > codeEnd ||
				_labels.HasOffset(fixup.Offset) || _labels.HasOffset(fixup.Offset + 2))
				continue;
			var opcode = _buffer.ReadWord(fixup.Offset - 2);
			if (fixup.StoreAddressScratchRegister is { } register &&
				(opcode & 0xFFF0) == 0x23C0 && !_buffer.InstructionEffectOverrides.ContainsKey(fixup.Offset - 2))
			{
				yield return new(fixup, opcode, (int)register - (int)M68kRegister.A0);
			}
			else if (TryGetPcRelativeAddressingOpcode(opcode, out var relative))
				yield return new(fixup, relative, -1);
		}
	}

	private void MoveHunkPlatformBaseSlot(string label, int old, int slot, PlatformBaseAccess[] changes)
	{
		const int wordSize = 4;
		var removals = new List<(int Offset, int Count)>();
		if (slot != old)
		{
			var value = _buffer.ReadLong(old);
			var methodEnds = _labels.MethodEndLabelNames.Where(end => _labels[end] == slot).ToArray();
			_buffer.InsertBytes(slot, wordSize, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			foreach (var end in methodEnds) _labels[end] = slot;
			_labels[label] = slot;
			_buffer.WriteWord(slot, (int)(value >> 16));
			_buffer.WriteWord(slot + 2, (int)value);
			removals.Add((old + wordSize, wordSize));
		}

		var movedOperands = changes.Select(access => Shift(access.Fixup.Offset)).ToHashSet();
		_addresses.RemoveAll(fixup => movedOperands.Contains(fixup.Offset));
		var savedBytes = 0;
		foreach (var access in changes)
		{
			var operand = Shift(access.Fixup.Offset);
			if (access.StoreScratch >= 0)
			{
				_buffer.WriteWord(operand - 2, 0x41FA | access.StoreScratch << 9); // LEA d16(PC),An
				_buffer.WriteWord(operand + 2, 0x2080 | access.StoreScratch << 9 | (access.Opcode & 15));
			}
			else
			{
				_buffer.WriteWord(operand - 2, access.Opcode);
				removals.Add((operand + 2, 2));
				savedBytes += 2;
			}
			_buffer.WriteWord(operand, 0);
			_pcRelative.Add(new(operand, label));
		}
		_buffer.RemoveByteRanges(removals);
		RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.PlaceHunkPlatformBaseSlots), savedBytes);
		int Shift(int offset) => slot == old || offset < slot ? offset : offset + wordSize;
	}
}
