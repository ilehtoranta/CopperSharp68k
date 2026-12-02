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

		var groups = _addresses.Where(fixup =>
			!fixup.External && fixup.CanRelaxToPcRelative && fixup.Addend == 0 &&
			fixup.Offset >= 2 && fixup.Offset + 4 <= slot &&
			slot - fixup.Offset <= short.MaxValue &&
			targets.Contains(fixup.Target) &&
			!_labels.HasOffset(fixup.Offset + 2) &&
			_buffer.ReadWord(fixup.Offset - 2) is 0x4EB9 or 0x4EF9);

		foreach (var group in groups.GroupBy(fixup => fixup.Target)
			.OrderByDescending(group => group.Count()))
		{
			var transfers = group.ToArray();
			if (_labels.ContainsKey(LeafCloneLabel(group.Key)) ||
				!TryReadClone(group.Key, slot, transfers.Length * 2 + extraBytes, extraBytes == 0 ? 64 : 128, out var clone) ||
				!CanAppendLeaf(slot, clone.Bytes.Length))
				continue;

			PlaceLeafClone(slot, group.Key, clone, transfers);
			return true;
		}
		return false;
	}

	private bool TryReadClone(string target, int slot, int budget, int maximumBodyBytes, out FarCallLeaf clone)
	{
		clone = default;
		if (!_labels.TryGetValue(target, out var start) ||
			!_labels.TryGetValue(target + ":end", out var end) ||
			end > slot || end - start < 4 || end - start > Math.Min(budget, maximumBodyBytes) ||
			_addresses.Any(fixup => fixup.Offset >= start && fixup.Offset < end) ||
			_pcRelative.Any(fixup => fixup.DisplacementOffset >= start && fixup.DisplacementOffset < end))
			return false;

		var branches = _branches.Where(branch => branch.OpcodeOffset >= start && branch.OpcodeOffset < end)
			.ToDictionary(branch => branch.OpcodeOffset, branch => _labels[branch.Target]);
		if (branches.Values.Any(destination => destination < start || destination >= end)) return false;
		var instructions = GetExecutableInstructionRange(start, end);
		if (instructions.Count < 2 || instructions[^1].Opcode != 0x4E75 ||
			instructions[^1].Offset != end - 2 ||
			instructions.Any(instruction => !IsClonableLeafInstruction(instruction, branches)))
			return false;

		clone = new(start, _bytes.GetRange(start, end - start).ToArray(), branches);
		return true;
	}

	private bool IsClonableLeafInstruction(
		M68kEmittedInstruction instruction,
		IReadOnlyDictionary<int, int> branches)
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
			(opcode & 0xF0F8) == 0x50C0);
	}

	private bool CanAppendLeaf(int slot, int bytes)
	{
		int Place(int offset) => offset < slot ? offset : offset + bytes;
		int PlaceLabel(string label)
		{
			var offset = _labels[label];
			return offset == slot && label.EndsWith(":end", StringComparison.Ordinal)
				? offset : Place(offset);
		}
		bool FitsBranch(BranchFixup branch)
		{
			var displacement = PlaceLabel(branch.Target) - (Place(branch.OpcodeOffset) + 2);
			return IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset))
				? displacement is >= sbyte.MinValue and <= sbyte.MaxValue and not 0
				: displacement is >= short.MinValue and <= short.MaxValue;
		}

		return _branches.All(FitsBranch) &&
			_pcRelative.All(fixup => PlaceLabel(fixup.Target) - Place(fixup.DisplacementOffset)
				is >= short.MinValue and <= short.MaxValue) &&
			_relativeDataLongs.All(fixup => !fixup.Narrow ||
				PlaceLabel(fixup.Target) - PlaceLabel(fixup.Base) is >= short.MinValue and <= short.MaxValue) &&
			_addresses.All(fixup => fixup.External || fixup.Addend == 0 ||
				(_labels[fixup.Target] < slot) == (_labels[fixup.Target] + (long)fixup.Addend < slot));
	}

	private void PlaceLeafClone(int slot, string target, FarCallLeaf clone, IReadOnlyList<AddressFixup> transfers)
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

		var transferred = transfers.Select(fixup => fixup.Offset).ToHashSet();
		_addresses.RemoveAll(fixup => transferred.Contains(fixup.Offset));
		var removals = new List<(int Offset, int Count)>(transfers.Count);
		foreach (var fixup in transfers)
		{
			var call = fixup.Offset - 2;
			_buffer.WriteWord(call, _buffer.ReadWord(call) == 0x4EB9 ? 0x6100 : 0x6000);
			_buffer.WriteWord(call + 2, 0);
			_branches.Add(new(call, entry, CanRelaxToShort: false));
			removals.Add((call + 4, 2));
		}
		_buffer.RemoveByteRanges(removals);
		RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.DuplicateFarCallLeaf),
			transfers.Count * 2 - clone.Bytes.Length);
	}

	private static string LeafCloneLabel(string target) => "generated:hunk-far-call-leaf:" + target;

	private readonly record struct FarCallLeaf(
		int Start, byte[] Bytes, IReadOnlyDictionary<int, int> Branches);
}
