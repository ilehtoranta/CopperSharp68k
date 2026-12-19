/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	internal const string HunkTableInsertionLabel = "entry:hunk-function-table-slot";

	private readonly List<(string Method, string End, string Table, int Count)> _hunkFunctionTables = [];

	internal void TrackHunkFunctionAddressTable(string method, string end, string table, int count) =>
		_hunkFunctionTables.Add((method, end, table, count));

	private HunkFunctionTableLayout? SelectHunkFunctionTableLayout()
	{
		if (_hunkFunctionTables.Count == 0 ||
			!_labels.TryGetValue(HunkTableInsertionLabel, out var slot) ||
			_buffer.DataStartOffset is not { } dataStart || !EndsWithJump(slot))
			return null;

		HunkFunctionTableLayout? best = null;
		var bestGain = 0;
		var oldShortCount = _addresses.Count(static address =>
			!address.External && address.Offset <= ushort.MaxValue);
		foreach (var candidate in _hunkFunctionTables)
		{
			var method = _labels[candidate.Method];
			var end = _labels[candidate.End];
			var table = _labels[candidate.Table];
			var tableEnd = checked(table + candidate.Count * 4);
			// A moved method must end before its trailing pointer table and
			// neither the entry nor the moved method can fall into the table.
			if (method < slot || end <= method || end > dataStart ||
				table <= dataStart || table <= ushort.MaxValue ||
				tableEnd > (_buffer.WritableDataStartOffset ?? _bytes.Count) ||
				((end - method) & 3) != 0 || _buffer.ReadWord(end - 2) != 0x4E75)
				continue;

			var layout = new HunkFunctionTableLayout(slot, method, end, table, tableEnd);
			if (layout.Place(tableEnd - 4) > ushort.MaxValue)
				continue;
			var gain = _addresses.Count(address =>
				!address.External && layout.Place(address.Offset) <= ushort.MaxValue) - oldShortCount;
			if (gain <= bestGain || !RetainsFixupsAndAlignment(layout)) continue;
			best = layout;
			bestGain = gain;
		}
		return best;
	}

	private void MakeUnpackedHunkFunctionTablesRelative()
	{
		var packed = SelectHunkFunctionTableLayout();
		foreach (var candidate in _hunkFunctionTables)
		{
			var begin = _labels[candidate.Method];
			var end = _labels[candidate.End];
			var table = _labels[candidate.Table];
			if (packed?.Table == table || table <= ushort.MaxValue) continue;

			var relative = _pcRelative.FindIndex(fixup =>
				fixup.Target == candidate.Table && fixup.DisplacementOffset >= begin + 2 && fixup.DisplacementOffset < end);
			var absolute = relative >= 0 ? -1 : _addresses.FindIndex(fixup =>
				!fixup.External && fixup.Addend == 0 && fixup.Target == candidate.Table &&
				fixup.Offset >= begin + 2 && fixup.Offset < end);
			if (relative < 0 && absolute < 0) continue;
			var operand = relative >= 0 ? _pcRelative[relative].DisplacementOffset : _addresses[absolute].Offset;
			var lea = operand - 2;
			var lookup = operand + (relative >= 0 ? 2 : 4);
			var jump = lookup + 4;
			if (jump + 4 >= end) continue;
			var leaOpcode = _buffer.ReadWord(lea);
			var load = _buffer.ReadWord(lookup);
			var valueRegister = (load >> 9) & 7;
			var index = _buffer.ReadWord(lookup + 2);
			if ((leaOpcode & 0xF1FF) != (relative >= 0 ? 0x41FA : 0x41F9) ||
				load != (0x2030 | valueRegister << 9 | ((leaOpcode >> 9) & 7)) ||
				(index & 0x8FFF) != 0 || (_buffer.ReadWord(jump) & 0xFF00) != 0x6000)
				continue;

			var skip = _branches.FindIndex(fixup => fixup.OpcodeOffset == jump);
			if (skip < 0) continue;
			var fallback = jump + (IsShortBranchOpcode(_buffer.ReadWord(jump)) ? 2 : 4);
			var join = _labels[_branches[skip].Target];
			if (join != fallback + 6 || join + 4 != end ||
				_buffer.ReadWord(fallback) != (0x203C | valueRegister << 9) ||
				_buffer.ReadWord(join) != (0x2040 | valueRegister) ||
				_buffer.ReadWord(join + 2) != 0x4E75 ||
				!_addresses.Any(fixup => !fixup.External && fixup.Offset == fallback + 2))
				continue;

			var tableEnd = table + candidate.Count * 4;
			var entries = _addresses.Where(fixup => fixup.Offset >= table && fixup.Offset < tableEnd)
				.OrderBy(fixup => fixup.Offset).ToArray();
			if (entries.Length != candidate.Count ||
				entries.Where((fixup, i) => fixup.External || fixup.Offset != table + i * 4).Any())
				continue;

			if (packed is null && GeneratedCodeSizeOptions?.CompactRelativeFunctionAddressTables == true &&
				TryCompactHunkFunctionAddressTable(candidate.Table, begin, lea, lookup, fallback, join, entries))
				continue;

			// LEA table,A0 and ADDA.L (A0,Dn.W),A0 decode an offset in the
			// same space as the old load. The default arm already has a
			// relocated immediate address, so it can return it in A0 directly.
			_buffer.WriteWord(lea, leaOpcode & 0xF1FF);
			_buffer.WriteWord(lookup, 0xD1F0);
			_buffer.WriteWord(fallback, 0x207C);
			// Keep every other linked address fixed as well as both return paths.
			_buffer.WriteWord(join, 0x4E75);
			_addresses.RemoveAll(fixup => fixup.Offset >= table && fixup.Offset < tableEnd);
			foreach (var entry in entries)
			{
				var label = $"relative-data:{_relativeDataLongs.Count}";
				_labels.Add(label, entry.Offset);
				_relativeDataLongs.Add(new(label, entry.Target, candidate.Table, false, entry.Addend));
			}
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.RelativeFunctionAddressTables), 0);
		}
	}

	private void TryMakeSwitchTableRelative(
		(string Label, IReadOnlyList<string> Targets) table, int load, int scratch, int codeEnd)
	{
		if (GeneratedCodeSizeOptions?.RelativeHunkSwitchTables != true) return;
		var start = _labels[table.Label];
		var end = start + table.Targets.Count * 4;
		var entries = _addresses.Where(reference => reference.Offset >= start && reference.Offset < end)
			.OrderBy(reference => reference.Offset).ToArray();
		if (entries.Length != table.Targets.Count ||
			entries.Where((entry, i) => entry.External || entry.Addend != 0 ||
				entry.Offset != start + i * 4 || entry.Target != table.Targets[i] ||
				_labels[entry.Target] >= codeEnd ||
				_labels[entry.Target] - start is < short.MinValue or > short.MaxValue).Any())
			return;

		// MOVEA.L indexed and ADDA.W indexed take the same 68000 cycles.
		// Keep the index, flags, and four-byte stride used by the arms.
		_buffer.WriteWord(load, 0xD0F0 | scratch << 9 | scratch);
		_addresses.RemoveAll(reference => reference.Offset >= start && reference.Offset < end);
		foreach (var entry in entries)
		{
			var position = $"relative-data:{_relativeDataLongs.Count}";
			_labels.Add(position, entry.Offset);
			_relativeDataLongs.Add(new(position, entry.Target, table.Label, true, 0));
		}
		RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.RelativeHunkSwitchTables), 0);
	}

	private bool PreservesHunkTablePacking(int opcodeOffset, string target, int targetOffset)
	{
		if (_hunkFunctionTables.Count == 0 ||
			!_labels.TryGetValue(HunkTableInsertionLabel, out var slot) ||
			opcodeOffset + 6 != slot || SelectHunkFunctionTableLayout() is not { } layout)
			return true;

		// Moving the function table behind this initial jump extends the
		// forward edge. Keep its long form if shortening it would prevent
		// the table's many relocations from using short offsets.
		var destination = PlaceHunkLabel(layout, target, targetOffset);
		var source = layout.Place(opcodeOffset);
		if (destination >= source + 6) destination -= 2;
		return destination - (source + 2) is >= short.MinValue and <= short.MaxValue;
	}

	private bool EndsWithJump(int offset) =>
		(offset >= 6 && _buffer.ReadWord(offset - 6) == 0x4EF9 &&
			_addresses.Any(address => address.Offset == offset - 4)) ||
		_branches.Any(branch =>
		{
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			return (opcode & 0xFF00) == 0x6000 &&
				branch.OpcodeOffset + (IsShortBranchOpcode(opcode) ? 2 : 4) == offset;
		});

	private bool RetainsFixupsAndAlignment(HunkFunctionTableLayout layout) =>
		RetainsFixupsAndAlignment(layout.Place, label => PlaceHunkLabel(layout, label, _labels[label]));

	private bool RetainsFixupsAndAlignment(Func<int, int> place, Func<string, int> placeLabel,
		IReadOnlySet<int>? replacedAddresses = null, IReadOnlyDictionary<int, string>? retargetedBranches = null,
		IReadOnlyDictionary<int, bool>? branchWidths = null)
	{
		// Use the emitted branch widths unless a layout rewrite explicitly
		// supplies the proposed widths for the affected instructions.
		bool FitsBranch(BranchFixup branch)
		{
			var target = retargetedBranches?.GetValueOrDefault(branch.OpcodeOffset) ?? branch.Target;
			var displacement = placeLabel(target) -
				(place(branch.OpcodeOffset) + 2);
			var shortBranch = branchWidths?.TryGetValue(branch.OpcodeOffset, out var proposedWidth) == true
				? proposedWidth : IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset));
			return shortBranch
				? displacement is >= sbyte.MinValue and <= sbyte.MaxValue and not 0
				: displacement is >= short.MinValue and <= short.MaxValue;
		}

		bool RetainsAddress(AddressFixup address)
		{
			if (place(address.Offset + 3) != place(address.Offset) + 3)
				return false;
			if (address.External || address.Addend == 0) return true;
			var label = _labels[address.Target];
			var target = (long)label + address.Addend;
			return target is >= 0 and <= int.MaxValue &&
				placeLabel(address.Target) + (long)address.Addend == place((int)target);
		}

		return _branches.All(FitsBranch) &&
			_pcRelative.All(fixup =>
				placeLabel(fixup.Target) -
					place(fixup.DisplacementOffset) is >= short.MinValue and <= short.MaxValue) &&
			_relativeDataLongs.All(fixup => !fixup.Narrow ||
				fixup.FitsWord((long)placeLabel(fixup.Target) - placeLabel(fixup.Base) + fixup.Addend)) &&
			_addresses.All(address => replacedAddresses?.Contains(address.Offset) == true || RetainsAddress(address)) &&
			_longAlignmentLabels.All(label =>
				!_labels.ContainsKey(label) || (placeLabel(label) & 3) == 0);
	}

	private int PlaceHunkLabel(HunkFunctionTableLayout? layout, string label, int offset)
	{
		if (layout is null) return offset;
		// A method's exclusive end follows its last byte even when the next
		// method originally shared that boundary.
		if (label.EndsWith(":end", StringComparison.Ordinal) &&
			_labels.TryGetValue(label[..^4], out var start) && start < offset)
			return layout.Place(offset - 1) + 1;
		return layout.Place(offset);
	}

	private sealed record HunkFunctionTableLayout(
		int Slot, int Method, int MethodEnd, int Table, int TableEnd)
	{
		private int MethodBytes => MethodEnd - Method;
		private int TableBytes => TableEnd - Table;

		public int Place(int offset)
		{
			if (offset < Slot || offset >= TableEnd) return offset;
			if (offset < Method) return offset + MethodBytes + TableBytes;
			if (offset < MethodEnd) return Slot + offset - Method;
			if (offset < Table) return offset + TableBytes;
			return Slot + MethodBytes + offset - Table;
		}

		public byte[] PlaceCode(byte[] input)
		{
			var code = new byte[input.Length];
			Copy(0, Slot);
			Copy(Slot, Method);
			Copy(Method, MethodEnd);
			Copy(MethodEnd, Table);
			Copy(Table, TableEnd);
			Copy(TableEnd, input.Length);
			return code;

			void Copy(int start, int end) =>
				input.AsSpan(start, end - start).CopyTo(code.AsSpan(Place(start)));
		}
	}
}
