/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private bool TryCompactHunkFunctionAddressTable(string table, int begin,
		int lea, int lookup, int fallback, int join, AddressFixup[] entries)
	{
		const int bias = 0x10000;
		const int decoderBytes = 20;
		var index = _buffer.ReadWord(lookup + 2);
		var register = (index >> 12) & 7;
		var doubleIndex = 0xD080 | register << 9 | register;
		if (lea - 4 < begin || _buffer.ReadWord(lea - 4) != doubleIndex ||
			_buffer.ReadWord(lea - 2) != doubleIndex ||
			_buffer.DataStartOffset is not { } slot ||
			slot - (lookup + 2) is < short.MinValue or > short.MaxValue ||
			_longAlignmentLabels.Count != 0 ||
			!CanInsertLeaf(slot, decoderBytes))
			return false;

		var compactCount = entries.Length & ~1;
		if (compactCount * 2 <= decoderBytes) return false;
		var tableStart = _labels[table];
		var relativeEntries = new RelativeDataFixup[entries.Length];
		for (var i = 0; i < entries.Length; i++)
		{
			var entry = entries[i];
			var target = _labels[entry.Target];
			var fixup = new RelativeDataFixup($"relative-data:{_relativeDataLongs.Count + i}",
				entry.Target, table, true, checked(entry.Addend + bias), Shift: 1);
			if (target >= slot || !fixup.FitsWord((long)target - (tableStart + decoderBytes) + fixup.Addend))
				return false;
			relativeEntries[i] = fixup;
		}

		var last = GetExecutableInstructionStream()[^1];
		if (!last.IsDecoded || last.Offset + last.Length != slot ||
			last.Kind is not (M68kInstructionKind.Return or M68kInstructionKind.UnconditionalBranch))
			return false;

		var endLabels = _labels.MethodEndLabelNames.Where(label => _labels[label] == slot).ToArray();
		_buffer.InsertBytes(slot, decoderBytes, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
		foreach (var label in endLabels) _labels[label] = slot;
		var decoder = table + ":word-decoder";
		_labels.Add(decoder, slot);
		_buffer.WriteWord(slot, 0xE288 | register); // LSR.L #1,Dn
		_buffer.WriteWord(slot + 2, 0x3030 | register << 9); // MOVE.W (A0,Dn.W),Dn
		_buffer.WriteWord(slot + 4, index);
		_buffer.WriteWord(slot + 6, 0x48C0 | register); // EXT.L Dn
		_buffer.WriteWord(slot + 8, doubleIndex);
		_buffer.WriteWord(slot + 10, 0xD1C0 | register); // ADDA.L Dn,A0
		_buffer.WriteWord(slot + 12, 0x91FC); // SUBA.L #bias,A0
		_buffer.WriteWord(slot + 14, bias >> 16);
		_buffer.WriteWord(slot + 16, bias & 0xFFFF);
		_buffer.WriteWord(slot + 18, 0x4E75);

		_buffer.WriteWord(lea, _buffer.ReadWord(lea) & 0xF1FF);
		_buffer.WriteWord(lookup, 0x6100);
		_buffer.WriteWord(lookup + 2, 0);
		_branches.Add(new(lookup, decoder, CanRelaxToShort: false));
		_buffer.WriteWord(fallback, 0x207C);
		_buffer.WriteWord(join, 0x4E75);

		tableStart = _labels[table];
		_addresses.RemoveAll(fixup => fixup.Offset >= tableStart && fixup.Offset < tableStart + entries.Length * 4);
		var removals = new List<(int Offset, int Count)>(compactCount);
		for (var i = 0; i < entries.Length; i++)
		{
			var position = tableStart + i * 4;
			_labels.Add(relativeEntries[i].Position, position);
			if (i < compactCount) removals.Add((position + 2, 2));
		}
		_relativeDataLongs.AddRange(relativeEntries);
		_buffer.RemoveByteRanges(removals);
		RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.CompactRelativeFunctionAddressTables),
			compactCount * 2 - decoderBytes);
		return true;
	}
}
