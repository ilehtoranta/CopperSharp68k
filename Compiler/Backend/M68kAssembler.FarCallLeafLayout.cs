/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private bool TryDuplicateFarCallLeaf(int extraBytes = 0)
	{
		if (FarLeafCallTargets is not { Count: > 0 } targets ||
			_buffer.DataStartOffset is not { } slot || _longAlignmentLabels.Count != 0)
			return false;

		// Code cannot fall through into the trailing data. Keep that boundary
		// a terminator when inserting a second entry immediately before it.
		var instructions = GetExecutableInstructionStream();
		if (instructions.Count == 0) return false;
		var terminal = instructions[^1];
		if (!terminal.IsDecoded || terminal.Offset + terminal.Length != slot ||
			terminal.Kind is not (M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch))
			return false;

		var groups = GetFarLeafCalls(targets, slot).Where(fixup => slot - fixup.Offset <= short.MaxValue);

		foreach (var group in groups.GroupBy(fixup => fixup.Target)
			.OrderByDescending(group => group.Count()))
		{
			var transfers = group.ToArray();
			if (_labels.ContainsKey(LeafCloneLabel(group.Key)) ||
				!TryReadClone(group.Key, slot, transfers.Length * 2 + extraBytes, extraBytes == 0 ? 64 : 128, out var clone) ||
				!CanInsertLeaf(slot, clone.Bytes.Length))
				continue;

			PlaceLeafClone(slot, group.Key, clone, transfers);
			return true;
		}
		return false;
	}

	private IEnumerable<AddressFixup> GetFarLeafCalls(IReadOnlySet<string> targets, int codeEnd) =>
		_addresses.Where(fixup =>
			!fixup.External && fixup.CanRelaxToPcRelative && fixup.Addend == 0 &&
			fixup.Offset >= 2 && fixup.Offset + 4 <= codeEnd &&
			targets.Contains(fixup.Target) &&
			!_labels.HasOffset(fixup.Offset + 2) &&
			_buffer.ReadWord(fixup.Offset - 2) is 0x4EB9 or 0x4EF9);

	private void RelaxCallsThroughTailThunks()
	{
		if (FarLeafCallTargets is not { Count: > 0 } targets ||
			_buffer.DataStartOffset is not { } codeEnd || _longAlignmentLabels.Count != 0)
			return;

		var packed = SelectHunkFunctionTableLayout();
		var branchesByOffset = _branches.ToDictionary(branch => branch.OpcodeOffset);
		var redirects = new Dictionary<int, string>();
		var transfers = GetFarLeafCalls(targets, codeEnd).ToArray();
		foreach (var transfer in transfers)
		{
			if (!_labels.TryGetValue(transfer.Target, out var start) ||
				!_labels.TryGetValue(transfer.Target + ":end", out var end) ||
				!branchesByOffset.TryGetValue(start, out var tail) ||
				!targets.Contains(tail.Target) ||
				TryGetInstructionEffects(start, out _))
				continue;

			var opcode = _buffer.ReadWord(start);
			// A bare BRA changes no argument, result or return address.
			if ((opcode & 0xFF00) != 0x6000 ||
				start + (IsShortBranchOpcode(opcode) ? 2 : 4) != end)
				continue;

			var copy = LeafCloneLabel(tail.Target);
			if (Fits(copy, transfer.Offset)) redirects.Add(transfer.Offset, copy);
			else if (Fits(tail.Target, transfer.Offset)) redirects.Add(transfer.Offset, tail.Target);
		}

		if (redirects.Count == 0 ||
			!LeafTransfersPreserveAddends(transfers.Where(call => redirects.ContainsKey(call.Offset)).ToArray()))
			return;

		for (var i = 0; i < _addresses.Count; i++)
		{
			var address = _addresses[i];
			if (redirects.TryGetValue(address.Offset, out var target))
				_addresses[i] = address with { Target = target };
		}

		var worklist = new AbsoluteTransferWorklist(this);
		while (TryRelaxLocalAbsoluteControlTransfer(absoluteTransfers: worklist)) { }

		bool Fits(string target, int operand)
		{
			if (!_labels.TryGetValue(target, out var destination) ||
				destination - operand is < short.MinValue or > short.MaxValue)
				return false;
			return packed is null ||
				PlaceHunkLabel(packed, target, destination) - packed.Place(operand)
					is >= short.MinValue and <= short.MaxValue;
		}
	}

	private void PlaceBudgetedFarCallCopies(int? residentLimit = null, bool extendedClones = false)
	{
		if (GeneratedCodeSizeOptions?.HunkCodeSizeLimitForCallCopies is not > 0) return;
		// The HUNK writer pads the code and initialized data to a longword.
		var limit = GeneratedCodeSizeOptions.HunkCodeSizeLimitForCallCopies & ~3;
		if (residentLimit is { } currentLimit) limit = Math.Min(limit, currentLimit);
		while (limit - (_buffer.BssStartOffset ?? Offset) is >= 0 and var budget &&
			PlaceAdditionalFarCallLeaf(budget, includeRelativeCalls: true, extendedClones: extendedClones)) { }
	}

	private bool PlaceAdditionalFarCallLeaf(int budget, bool includeRelativeCalls = false, bool extendedClones = false)
	{
		if (FarLeafCallTargets is not { Count: > 0 } targets ||
			_buffer.DataStartOffset is not { } codeEnd || _longAlignmentLabels.Count != 0)
			return false;

		var packed = SelectHunkFunctionTableLayout();
		var safeEnds = _labels.MethodEndLabelNames.Select(label => _labels[label]).ToHashSet();
		var slots = GetExecutableInstructionStream()
			.Where(i => i.IsDecoded && i.Kind is M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch)
			.Select(i => i.Offset + i.Length)
			.Where(slot => safeEnds.Contains(slot) && (packed is null || slot < packed.Method || slot > packed.MethodEnd))
			.Distinct().ToArray();
		var preferLong = includeRelativeCalls && GeneratedCodeSizeOptions?.CompactRelativeFunctionAddressTables == true;
		bool IsLong(AddressFixup transfer) => (packed?.Place(transfer.Offset) ?? transfer.Offset) > ushort.MaxValue;
		var groups = GetFarLeafCalls(targets, codeEnd).GroupBy(fixup => fixup.Target)
			.Where(group => !preferLong || group.Any(IsLong))
			.OrderByDescending(group => preferLong ? group.Count(IsLong) : group.Count());
		foreach (var group in groups)
		{
			var calls = group.ToArray();
			if (_labels.ContainsKey(LeafCloneLabel(group.Key)) ||
				!TryReadClone(group.Key, codeEnd, calls.Length * 2 + budget, includeRelativeCalls ? 128 : 64,
					out var clone, includeRelativeCalls, extendedClones))
				continue;

			// A copy near the middle of its callers also serves other copies
			// from neighboring call sites. Preserve the old late-first order
			// for profiles that did not opt into the additional HUNK budget.
			var centerCopies = preferLong;
			var midpoint = calls.Min(call => call.Offset) + (calls.Max(call => call.Offset) - calls.Min(call => call.Offset)) / 2;
			var candidates = slots
				.Select(slot => (Slot: slot, Transfers: calls.Where(call => CanReach(slot, call)).ToArray()))
				.Where(candidate => candidate.Transfers.Length != 0 && (!preferLong || candidate.Transfers.Any(IsLong)) &&
					(!includeRelativeCalls || candidate.Transfers.Length == calls.Length || candidate.Transfers.Length >= 3) &&
					clone.Bytes.Length - candidate.Transfers.Length * 2 <= budget)
				.OrderByDescending(candidate => preferLong ? candidate.Transfers.Count(IsLong) : candidate.Transfers.Length)
				.ThenBy(candidate => centerCopies ? Math.Abs(candidate.Slot - midpoint) : 0)
				.ThenByDescending(candidate => candidate.Slot);
			foreach (var (slot, transfers) in candidates)
			{
				if (!CanInsertLeaf(slot, clone.Bytes.Length) ||
					(packed is not null && !CanInsertLeaf(slot, clone.Bytes.Length, packed)) ||
					(!TryResolveCloneExits(slot, clone, packed, out var exits)) ||
					!LeafTransfersPreserveAddends(transfers)) continue;

				PlaceLeafClone(slot, group.Key, clone, transfers, exits);
				return true;
			}

			bool CanReach(int slot, AddressFixup call)
			{
				if (!Fits(slot, call.Offset)) return false;
				return packed is null || (call.Offset < packed.Method || call.Offset >= packed.MethodEnd) &&
					Fits(packed.Place(slot), packed.Place(call.Offset));
			}

			bool Fits(int slot, int address)
			{
				if (address >= slot) address += clone.Bytes.Length;
				return slot - address is >= short.MinValue and <= short.MaxValue;
			}
		}

		return false;
	}

	private bool LeafTransfersPreserveAddends(IReadOnlyList<AddressFixup> transfers)
	{
		// Deleting the trailing word of a former absolute transfer must
		// preserve any offsets derived from a label plus a literal addend.
		foreach (var address in _addresses)
		{
			if (address.External || address.Addend == 0) continue;
			var label = _labels[address.Target];
			var target = (long)label + address.Addend;
			if (transfers.Any(call => (label < call.Offset + 4) != (target < call.Offset + 4)))
				return false;
		}
		int Place(int offset) => offset - 2 * transfers.Count(transfer => transfer.Offset + 4 <= offset);
		return _relativeDataLongs.All(fixup => !fixup.Narrow ||
			fixup.FitsWord((long)Place(_labels[fixup.Target]) - Place(_labels[fixup.Base]) + fixup.Addend));
	}

	private bool TryReadClone(string target, int slot, int budget, int maximumBodyBytes, out FarCallLeaf clone,
		bool includeRelativeCalls = false, bool extendedClones = false, bool allowIndirectClear = false)
	{
		clone = default;
		if (!_labels.TryGetValue(target, out var start) ||
			!_labels.TryGetValue(target + ":end", out var end) ||
			end > slot || end - start < 4 || end - start > maximumBodyBytes ||
			(!extendedClones && (end - start > budget ||
				_addresses.Any(fixup => fixup.Offset >= start && fixup.Offset < end))) ||
			_pcRelative.Any(fixup => fixup.DisplacementOffset >= start && fixup.DisplacementOffset < end))
			return false;

		var localBranches = new Dictionary<int, int>();
		var exits = new List<BranchFixup>();
		var absoluteExits = extendedClones
			? _addresses.Where(fixup => fixup.Offset >= start && fixup.Offset < end)
				.OrderBy(fixup => fixup.Offset).ToArray()
			: Array.Empty<AddressFixup>();
		if (end - start - 2 * absoluteExits.Length > budget)
			return false;
		foreach (var fixup in absoluteExits)
		{
			if (fixup.External || !fixup.CanRelaxToPcRelative || fixup.Addend != 0 ||
				fixup.Offset < start + 2 || fixup.Offset + 4 > end ||
				_labels.HasOffset(fixup.Offset) || _labels.HasOffset(fixup.Offset + 2) ||
				!_labels.TryGetValue(fixup.Target, out var destination) ||
				destination >= start && destination < end ||
				_buffer.ReadWord(fixup.Offset - 2) is not (0x4EB9 or 0x4EF9))
				return false;

			exits.Add(new(fixup.Offset - 2, fixup.Target, CanRelaxToShort: false));
		}

		foreach (var branch in _branches.Where(branch => branch.OpcodeOffset >= start && branch.OpcodeOffset < end))
		{
			var destination = _labels[branch.Target];
			if (destination >= start && destination < end)
			{
				localBranches.Add(branch.OpcodeOffset, destination);
				continue;
			}

			// A clone may retain a word call or a word tail jump whose target
			// can still be reached. Absolute and conditional exits stay out.
			if (!includeRelativeCalls || _buffer.ReadWord(branch.OpcodeOffset) is not (0x6000 or 0x6100))
				return false;
			exits.Add(branch);
		}

		var instructions = GetExecutableInstructionRange(start, end);
		// An immediate preceding an address operand can look like JSR/JMP.
		// Only shorten operands that belong to a decoded six-byte transfer.
		if (absoluteExits.Any(fixup => !instructions.Any(instruction =>
			instruction.Offset == fixup.Offset - 2 && instruction.IsDecoded && instruction.Length == 6)))
			return false;

		if (instructions.Count < 2 ||
			instructions[^1].Offset + instructions[^1].Length != end ||
			(instructions[^1].Opcode != 0x4E75 &&
				(!includeRelativeCalls ||
					(instructions[^1].Opcode != 0x6000 && !(extendedClones && instructions[^1].Opcode == 0x4EF9)) ||
				 !exits.Any(exit => exit.OpcodeOffset == instructions[^1].Offset))) ||
			instructions.Any(instruction => !IsClonableLeafInstruction(instruction, localBranches,
				includeRelativeCalls, extendedClones, allowIndirectClear) &&
				!exits.Any(exit => exit.OpcodeOffset == instruction.Offset && instruction.IsDecoded)))
			return false;

		var body = _bytes.GetRange(start, end - start);
		if (absoluteExits.Length != 0)
		{
			int Place(int offset) => offset - 2 * absoluteExits.Count(fixup => fixup.Offset + 4 <= offset);
			// Short branches have no encoding for displacement zero.
			if (localBranches.Any(branch => IsShortBranchOpcode(_buffer.ReadWord(branch.Key)) &&
				Place(branch.Value) - (Place(branch.Key) + 2) == 0))
				return false;

			foreach (var fixup in absoluteExits.Reverse())
			{
				var opcode = fixup.Offset - 2 - start;
				body[opcode] = body[opcode + 1] == 0xB9 ? (byte)0x61 : (byte)0x60;
				body[opcode + 1] = 0;
				body.RemoveRange(opcode + 4, 2);
			}

			localBranches = localBranches.ToDictionary(branch => Place(branch.Key), branch => Place(branch.Value));
			exits = exits.Select(exit => exit with { OpcodeOffset = Place(exit.OpcodeOffset) }).ToList();
		}

		clone = new(start, body.ToArray(), localBranches, exits);
		return true;
	}

	private bool TryResolveCloneExits(int slot, FarCallLeaf clone, HunkFunctionTableLayout? packed,
		out IReadOnlyList<BranchFixup> exits)
	{
		if (clone.Exits.Count == 0)
		{
			exits = clone.Exits;
			return true;
		}

		var resolved = new List<BranchFixup>(clone.Exits.Count);
		exits = resolved;
		foreach (var branch in clone.Exits)
		{
			var relativeOffset = branch.OpcodeOffset - clone.Start;
			var nearTarget = LeafCloneLabel(branch.Target);
			if (!Fits(nearTarget, relativeOffset)) nearTarget = branch.Target;
			if (!Fits(nearTarget, relativeOffset)) return false;
			resolved.Add(branch with { Target = nearTarget });
		}
		return true;

		bool Fits(string label, int relativeOffset)
		{
			if (!_labels.TryGetValue(label, out var target) || !InRange(slot, target, relativeOffset)) return false;
			return packed is null ||
				InRange(packed.Place(slot), PlaceHunkLabel(packed, label, target), relativeOffset);
		}

		bool InRange(int entry, int target, int offset)
		{
			if (target >= entry) target += clone.Bytes.Length;
			return target - (entry + offset + 2) is >= short.MinValue and <= short.MaxValue;
		}
	}

	private bool IsClonableLeafInstruction(
		M68kEmittedInstruction instruction,
		IReadOnlyDictionary<int, int> branches, bool includeRelativeCalls, bool extendedClones, bool allowIndirectClear)
	{
		if (!instruction.IsDecoded) return false;
		if (instruction.Kind == M68kInstructionKind.Return) return instruction.Opcode == 0x4E75;
		if (instruction.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
			return branches.ContainsKey(instruction.Offset);
		if (IsFarLeafInstruction(instruction, retainsCallFrame: true)) return true;
		if (instruction.Kind != M68kInstructionKind.Normal ||
			TryGetInstructionEffects(instruction.Offset, out _))
			return false;

		var opcode = instruction.Opcode;
		var mode = (opcode >> 3) & 7;
		if (extendedClones && (opcode & 0xFFF8) == 0x0800) return true; // BTST #n,Dn
		// A CLR through an address register still touches the same memory
		// when the copy runs with the original call frame.
		if (allowIndirectClear && mode is 2 or 5 && (opcode & 0xFF00) == 0x4200 &&
			(opcode & 0x00C0) != 0x00C0) return true;
		// These MOVEM encodings save and restore the original call frame.
		if (opcode is 0x48E7 or 0x4CDF) return true;
		// Comparisons and tests using (An) or d16(An) read the same address
		// from either copy. No indexed or PC-relative forms are admitted.
		if (mode is 2 or 5 && ((opcode & 0xFF00) == 0x0C00 ||
			((opcode & 0xFF00) == 0x4A00 && (opcode & 0x00C0) != 0x00C0) ||
			(opcode & 0xF1C0) is 0xB000 or 0xB040 or 0xB080 or 0xB0C0 or 0xB1C0))
			return true;

		// Register arithmetic and boolean materialization do not depend on
		// the address of the executing body. Exclude memory addressing here.
		var registerMode = (opcode & 0x0038) == 0;
		return registerMode && ((opcode >> 12) is 9 or 0xB or 0xD ||
			(opcode & 0xFF00) is 0x4400 or 0x4A00 ||
			(opcode & 0xFFF8) is 0x4880 or 0x48C0 ||
			(opcode & 0xF0F8) == 0x50C0 ||
			(includeRelativeCalls && ((opcode & 0xFFF8) == 0x0280 || (opcode & 0xF1F8) is 0xC080 or 0xC180 or 0xB180)));
	}

	private bool CanInsertLeaf(int slot, int bytes, HunkFunctionTableLayout? layout = null)
	{
		var placedSlot = layout?.Place(slot) ?? slot;
		int Shift(int placedOffset) => placedOffset < placedSlot ? placedOffset : placedOffset + bytes;
		int Place(int offset) => Shift(layout?.Place(offset) ?? offset);
		int PlaceLabel(string label)
		{
			var offset = _labels[label];
			var placed = PlaceHunkLabel(layout, label, offset);
			return offset == slot && label.EndsWith(":end", StringComparison.Ordinal) ? placed : Shift(placed);
		}
		bool FitsBranch(BranchFixup branch)
		{
			var displacement = PlaceLabel(branch.Target) - (Place(branch.OpcodeOffset) + 2);
			return IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset))
				? displacement is >= sbyte.MinValue and <= sbyte.MaxValue and not 0
				: displacement is >= short.MinValue and <= short.MaxValue;
		}

		bool RetainsAddressAddend(AddressFixup address)
		{
			if (address.External || address.Addend == 0) return true;
			var target = (long)_labels[address.Target] + address.Addend;
			if (target is < 0 or > int.MaxValue) return false;
			return Place((int)target) - (long)PlaceLabel(address.Target) == address.Addend;
		}

		return _branches.All(FitsBranch) &&
			_pcRelative.All(fixup => PlaceLabel(fixup.Target) - Place(fixup.DisplacementOffset)
				is >= short.MinValue and <= short.MaxValue) &&
			_relativeDataLongs.All(fixup => !fixup.Narrow ||
				fixup.FitsWord((long)PlaceLabel(fixup.Target) - PlaceLabel(fixup.Base) + fixup.Addend)) &&
			_addresses.All(RetainsAddressAddend);
	}

	private void PlaceLeafClone(int slot, string target, FarCallLeaf clone, IReadOnlyList<AddressFixup> transfers,
		IReadOnlyList<BranchFixup>? exits = null, string? absoluteTail = null)
	{
		var methodEnds = _labels.MethodEndLabelNames.Where(label => _labels[label] == slot).ToArray();
		_buffer.InsertBytes(slot, clone.Bytes.Length, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
		foreach (var label in methodEnds) _labels[label] = slot;
		for (var i = 0; i < clone.Bytes.Length; i++) _bytes[slot + i] = clone.Bytes[i];
		var entry = LeafCloneLabel(target);
		_labels.Add(entry, slot);
		foreach (var (source, destination) in clone.Branches)
		{
			var local = entry + ":" + destination;
			_labels.TryAdd(local, slot + destination - clone.Start);
			_branches.Add(new(slot + source - clone.Start, local, CanRelaxToShort: false));
		}

		if (exits is not null)
			foreach (var exit in exits)
				_branches.Add(new(slot + exit.OpcodeOffset - clone.Start, exit.Target, CanRelaxToShort: false));
		if (absoluteTail is not null)
			_addresses.Add(new(slot + clone.Bytes.Length - 4, absoluteTail,
				External: false, CanRelaxToPcRelative: false));

		var offsets = transfers.Select(fixup => fixup.Offset < slot ? fixup.Offset : fixup.Offset + clone.Bytes.Length).ToArray();
		ReplaceFarTransfersWithWordBranches(offsets, entry);
		RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.DuplicateFarCallLeaf),
			transfers.Count * 2 - clone.Bytes.Length);
	}

	private void ReplaceFarTransfersWithWordBranches(int[] offsets, string target)
	{
		var removals = new List<(int Offset, int Count)>(offsets.Length);
		RewriteFarTransfersAsWordBranches(offsets.Select(operand => (operand, target)).ToArray(), removals);
		_buffer.RemoveByteRanges(removals);
	}

	private void RewriteFarTransfersAsWordBranches(IReadOnlyList<(int Operand, string Target)> transfers,
		List<(int Offset, int Count)> removals)
	{
		var transferred = transfers.Select(transfer => transfer.Operand).ToHashSet();
		_addresses.RemoveAll(fixup => transferred.Contains(fixup.Offset));
		foreach (var (offset, target) in transfers)
		{
			var call = offset - 2;
			_buffer.WriteWord(call, _buffer.ReadWord(call) == 0x4EB9 ? 0x6100 : 0x6000);
			_buffer.WriteWord(call + 2, 0);
			_branches.Add(new(call, target, CanRelaxToShort: false));
			removals.Add((call + 4, 2));
		}
	}

	private static string LeafCloneLabel(string target) => "generated:hunk-far-call-leaf:" + target;

	private readonly record struct FarCallLeaf(
		int Start, byte[] Bytes, IReadOnlyDictionary<int, int> Branches, IReadOnlyList<BranchFixup> Exits);
}
