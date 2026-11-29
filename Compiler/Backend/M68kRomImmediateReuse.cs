/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

namespace CopperSharp.Compiler.Backend;

internal static class M68kRomImmediateReuse
{
	internal static int Run(M68kAssembler assembler, M68kAssemblyBuffer buffer)
	{
		var fixups = buffer.Branches.Select(f => f.OpcodeOffset).Concat(buffer.Addresses.Select(f => f.Offset))
			.Concat(buffer.PcRelative.Select(f => f.DisplacementOffset)).ToHashSet();
		var occupied = fixups
			.Concat(buffer.InstructionEffectOverrides.Keys).Concat(buffer.AnalysisAnchors.Values).ToHashSet();
		foreach (var address in buffer.Addresses)
		{
			if (!address.External && address.Addend != 0 && buffer.Labels.TryGetValue(address.Target, out int target))
				occupied.Add(target + address.Addend);
		}
		var instructions = assembler.GetExecutableInstructionStream();
		// A hand-encoded branch or PC-relative operand cannot follow a resize.
		var fixedLayout = instructions.Where(i =>
			((i.Opcode & 0xf000) == 0x6000 || (i.Opcode & 0xf0f8) == 0x50c8) &&
				!fixups.Contains(i.Offset) && !fixups.Contains(i.Offset + 2) ||
			(i.Opcode & 63) is 0x3a or 0x3b && !fixups.Contains(i.Offset + 2))
			.Select(i => i.Offset).ToArray();
		var ranges = assembler.GeneratedCodeSizeRanges.Select(r => (Start: buffer.Labels[r.StartLabel], End: buffer.Labels[r.EndLabel]))
			.Where(r => r.End > r.Start && !assembler.HasReturnAddressInRange(r.Start, r.End) &&
				!assembler.HasRequestedAlignmentInRange(r.Start, r.End)).Distinct().OrderBy(r => r.Start)
			.Where(r => {
				int index = Array.BinarySearch(fixedLayout, r.Start);
				return index < 0 && (~index == fixedLayout.Length || fixedLayout[~index] >= r.End);
			}).ToArray();
		var holders = new Dictionary<uint, int>();
		var removals = new List<(int Offset, int Count)>();
		int rangeIndex = 0;
		foreach (var ins in instructions)
		{
			while (rangeIndex < ranges.Length && ranges[rangeIndex].End <= ins.Offset) rangeIndex++;
			if (rangeIndex == ranges.Length) break;
			if (ins.Offset < ranges[rangeIndex].Start || ins.Offset + ins.Length > ranges[rangeIndex].End ||
				!ins.IsDecoded || ins.Kind != M68kInstructionKind.Normal || ins.Length != 6 ||
				!TryMemoryForm(ins.Opcode, out var opcode)) continue;
			var operand = ins.Offset + 2;
			if (occupied.Contains(ins.Offset) || Enumerable.Range(ins.Offset + 1, 5)
				.Any(at => occupied.Contains(at) || buffer.HasLabelAt(at))) continue;
			var literal = buffer.ReadLong(operand);
			// Keep one complete instruction as the literal holder in each region.
			// The bound leaves room for final alignment and branch expansion.
			if (!holders.TryGetValue(literal, out int holder) || operand - holder > 16_000)
			{
				holders[literal] = operand;
				continue;
			}
			var label = "__m68k_rom_immediate_" + holder.ToString("X8");
			buffer.Labels.TryAdd(label, holder);
			buffer.WriteWord(ins.Offset, opcode);
			buffer.WriteWord(operand, 0);
			buffer.PcRelative.Add(new PcRelativeFixup(operand, label));
			removals.Add((operand + 2, 2));
			assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.ReuseRomImmediates), 2);
		}
		if (removals.Count > 0) buffer.RemoveByteRanges(removals);
		return removals.Count;
	}

	private static bool TryMemoryForm(ushort immediate, out int opcode)
	{
		// MOVE.L / MOVEA.L retain their destination EA and flag behavior.
		if ((immediate & 0xf03f) == 0x203c)
		{
			opcode = (immediate & ~63) | 0x3a;
			return true;
		}
		// The register-destination forms use the same width and set the
		// same condition codes as the corresponding immediate instruction.
		var operation = (immediate & 0xfff8) switch {
			0x0c80 => 0xb0ba, // CMP.L d16(PC),Dn
			0x0680 => 0xd0ba, // ADD.L
			0x0280 => 0xc0ba, // AND.L
			0x0080 => 0x80ba, // OR.L
			_ => 0
		};
		opcode = operation | ((immediate & 7) << 9);
		return operation != 0;
	}
}
