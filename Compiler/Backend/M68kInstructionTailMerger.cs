/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

namespace CopperSharp.Compiler.Backend;

internal static class M68kInstructionTailMerger
{
	private readonly record struct Tail(int Start, int End);
	private readonly record struct Signature(int Suffix, ushort Opcode, int Length, uint Extension, string? Target);

	internal static int Run(M68kAssembler assembler, M68kAssemblyBuffer buffer)
	{
		bool compact = assembler.GeneratedCodeSizeOptions?.OutlineRomSequences == true;
		var branches = buffer.Branches.ToDictionary(b => b.OpcodeOffset);
		var addresses = buffer.Addresses.ToLookup(a => a.Offset);
		var relocations = buffer.PcRelative.Select(p => p.DisplacementOffset)
			.Concat(buffer.Addresses.Select(a => a.Offset))
			.Concat(buffer.Branches.Select(b => b.OpcodeOffset)).ToHashSet();
		var entries = buffer.Branches.Select(b => b.Target).Concat(buffer.Addresses.Select(a => a.Target))
			.Concat(buffer.PcRelative.Select(p => p.Target)).Where(buffer.Labels.ContainsKey)
			.Select(label => buffer.Labels[label]).ToHashSet();
		var labels = buffer.Labels.ToLookup(pair => pair.Value, pair => pair.Key);
		var protectedOffsets = buffer.AnalysisAnchors.Values.Concat(buffer.InstructionEffectOverrides.Keys).ToHashSet();
		var instructions = assembler.GetExecutableInstructionStream().ToDictionary(i => i.Offset);
		var signatures = new Dictionary<Signature, int>();
		var groups = new Dictionary<int, List<Tail>>();
		var ranges = assembler.GeneratedCodeSizeRanges.Select(r => (Start: buffer.Labels[r.StartLabel], End: buffer.Labels[r.EndLabel]))
			.Distinct().OrderBy(r => r.Start).ToArray();
		foreach (var range in ranges)
		{
			entries.Add(range.Start);
			entries.Add(range.End);
		}
		foreach (var address in buffer.Addresses)
		{
			if (address.Addend != 0 && !address.External && buffer.Labels.TryGetValue(address.Target, out int start))
				entries.Add(start + address.Addend);
		}
		foreach (var range in ranges)
		{
			var body = new List<M68kEmittedInstruction>();
			var offset = range.Start;
			while (offset < range.End && instructions.TryGetValue(offset, out var instruction) &&
				instruction.IsDecoded && instruction.Length > 0)
			{
				body.Add(instruction);
				offset += instruction.Length;
			}
			if (offset != range.End || assembler.HasRequestedAlignmentInRange(range.Start, range.End) ||
				assembler.HasReturnAddressInRange(range.Start, range.End)) continue;
			// Even a branch outside the tail could jump into it or cross removed bytes.
			// Preserve methods with hand-encoded position-dependent operands.
			if (body.Any(i => ((i.Opcode & 0xf000) == 0x6000 || (i.Opcode & 0xf0f8) == 0x50c8)
				&& !branches.ContainsKey(i.Offset) ||
				(!compact || i.Length > 2) && (i.Opcode & 63) is 0x3a or 0x3b && !relocations.Contains(i.Offset + 2))) continue;

			int suffix = 0, end = 0;
			for (int index = body.Count - 1; index >= 0; index--)
			{
				var i = body[index];
				string? target = null;
				bool terminal = i.Opcode == 0x4e75;
				if (i.Kind == M68kInstructionKind.UnconditionalBranch)
				{
					if ((i.Opcode & 0xff00) == 0x6000 && branches.TryGetValue(i.Offset, out var branch))
						target = branch.Target;
					else if (i.Opcode == 0x4ef9 && addresses[i.Offset + 2].SingleOrDefault() is
						{ External: false, Addend: 0, NativeTailRestore: false, StoreAddressScratchRegister: null, Target: not null } absolute)
						target = absolute.Target;
					terminal = target is not null;
				}
				if (i.Kind == M68kInstructionKind.Call && i.Opcode == 0x4eb9 &&
					addresses[i.Offset + 2].SingleOrDefault() is { External: false, Addend: 0,
						NativeTailRestore: false, StoreAddressScratchRegister: null, Target: not null } call)
					target = call.Target;
				if (terminal) { suffix = 0; end = i.Offset + i.Length; }
				else if (suffix == 0 || entries.Contains(i.Offset + i.Length) || target is null &&
					(!IsIndependentInstruction(i, compact) || Enumerable.Range(0, i.Length / 2).Any(w => relocations.Contains(i.Offset + 2*w))))
				{
					suffix = 0;
					continue;
				}
				if (end - i.Offset > 96 || Enumerable.Range(i.Offset, i.Length)
					.Any(at => protectedOffsets.Contains(at) || at != i.Offset && entries.Contains(at)))
				{
					suffix = 0;
					continue;
				}
				uint extension = target is not null ? 0 : i.Length switch {
					2 => 0, 4 => buffer.ReadWord(i.Offset + 2), 6 => buffer.ReadLong(i.Offset + 2),
					_ => throw new InvalidOperationException("Unexpected instruction in a shared tail.")
				};
				var key = new Signature(suffix, i.Opcode, i.Length, extension, target);
				if (!signatures.TryGetValue(key, out suffix))
					signatures.Add(key, suffix = signatures.Count + 1);
				if (end - i.Offset < 6) continue;
				if (!groups.TryGetValue(suffix, out var group)) groups.Add(suffix, group = []);
				group.Add(new(i.Offset, end));
			}
		}

		var claimed = new HashSet<int>();
		var copies = new List<(Tail Copy, Tail Kept, string Label, int JumpBytes)>();
		foreach (var group in groups.Values.Where(g => g.Count > 1)
			.OrderByDescending(g => (long)(g.Count - 1) * (g[0].End - g[0].Start - 6)).ThenBy(g => g[0].Start))
		{
			// Each candidate ends in a terminal instruction, so two suffixes can
			// overlap only if they share an end.
			var available = group.Where(t => !claimed.Contains(t.End)).ToArray();
			if (available.Length < 2) continue;
			string label = "";
			Tail kept = default;
			foreach (var copy in available)
			{
				bool near = Math.Abs(copy.Start - kept.Start) < (compact ? 30000 : 16000);
				if (label.Length == 0 || copy.End - copy.Start == 6 && !near)
				{
					kept = copy;
					label = "__m68k_shared_tail_" + kept.Start.ToString("X8");
					continue;
				}
				if (copy.End == kept.End || !claimed.Add(copy.End)) continue;
				claimed.Add(kept.End);
				buffer.Labels.TryAdd(label, kept.Start);
				copies.Add((copy, kept, label, near ? 4 : 6));
			}
		}
		if (copies.Count == 0) return 0;
		var removed = new List<(int Offset, int Count)>();
		var overwritten = new HashSet<int>();
		foreach (var (copy, kept, _, jumpBytes) in copies)
		{
			for (int at = copy.Start; at < copy.End; at += 2)
			{
				overwritten.Add(at);
				if (at != copy.Start)
					foreach (var label in labels[at]) buffer.Labels[label] = kept.Start + (at - copy.Start);
			}
			removed.Add((copy.Start + jumpBytes, copy.End - copy.Start - jumpBytes));
		}
		buffer.Branches.RemoveAll(b => overwritten.Contains(b.OpcodeOffset));
		buffer.Addresses.RemoveAll(a => overwritten.Contains(a.Offset));
		foreach (var (copy, _, label, jumpBytes) in copies)
		{
			buffer.WriteWord(copy.Start, jumpBytes == 4 ? 0x6000 : 0x4ef9);
			buffer.WriteWord(copy.Start + 2, 0);
			if (jumpBytes == 4) buffer.Branches.Add(new BranchFixup(copy.Start, label));
			else
			{
				buffer.WriteWord(copy.Start + 4, 0);
				buffer.Addresses.Add(new AddressFixup(copy.Start + 2, label, External: false));
			}
			assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.ShareInstructionTails), copy.End - copy.Start - jumpBytes);
		}
		buffer.RemoveByteRanges(removed.OrderBy(r => r.Offset).ToArray());
		return copies.Count;
	}

	private static bool IsIndependentInstruction(M68kEmittedInstruction i, bool compact)
	{
		if (i.Kind != M68kInstructionKind.Normal || i.Length is not (2 or 4 or 6)) return false;
		// MOVE/MOVEA, MOVEQ, LEA, MOVEM stack restores, CLR, ADDQ and SUBQ.
		// Exclude PC-relative source operands and the DBcc/Scc encoding.
		var op = i.Opcode;
		return (op & 63) is not (0x3a or 0x3b) &&
			(compact && !M68kInstructionDataflow.GetEffects(i).IsBarrier || (op >> 12) is 1 or 2 or 3 or 7 || (op & 0xf1c0) == 0x41c0 ||
				op is 0x4cdf or 0x4cd7 or 0x4cef or 0x4878 || (op & 0xff00) is 0x4200 or 0x4a00 ||
				(op & 0xfff8) is 0x0280 or 0x0080 or 0x0c80 ||
			(op >> 12) == 5 && (op & 0xc0) != 0xc0);
	}
}
