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

	private bool RetainsFixupsAndAlignment(HunkFunctionTableLayout layout)
	{
		// Check the already relaxed widths. No call may gain an absolute
		// transfer, an extra jump, or a wider instruction to enable packing.
		bool FitsBranch(BranchFixup branch)
		{
			var displacement = PlaceHunkLabel(layout, branch.Target, _labels[branch.Target]) -
				(layout.Place(branch.OpcodeOffset) + 2);
			return IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset))
				? displacement is >= sbyte.MinValue and <= sbyte.MaxValue and not 0
				: displacement is >= short.MinValue and <= short.MaxValue;
		}

		bool RetainsAddress(AddressFixup address)
		{
			if (layout.Place(address.Offset + 3) != layout.Place(address.Offset) + 3)
				return false;
			if (address.External || address.Addend == 0) return true;
			var label = _labels[address.Target];
			var target = (long)label + address.Addend;
			return target is >= 0 and <= int.MaxValue &&
				PlaceHunkLabel(layout, address.Target, label) + (long)address.Addend == layout.Place((int)target);
		}

		return _branches.All(FitsBranch) &&
			_pcRelative.All(fixup =>
				PlaceHunkLabel(layout, fixup.Target, _labels[fixup.Target]) -
					layout.Place(fixup.DisplacementOffset) is >= short.MinValue and <= short.MaxValue) &&
			_relativeDataLongs.All(fixup => !fixup.Narrow ||
				PlaceHunkLabel(layout, fixup.Target, _labels[fixup.Target]) -
					PlaceHunkLabel(layout, fixup.Base, _labels[fixup.Base]) is >= short.MinValue and <= short.MaxValue) &&
			_addresses.All(RetainsAddress) &&
			_longAlignmentLabels.All(label =>
				!_labels.TryGetValue(label, out var offset) || (layout.Place(offset) & 3) == 0);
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
