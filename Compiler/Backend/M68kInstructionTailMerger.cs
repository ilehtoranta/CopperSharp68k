/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

namespace CopperSharp.Compiler.Backend;

internal static class M68kInstructionTailMerger
{
	private readonly record struct Tail(int Start, int End, bool Fixed);
	private readonly record struct Signature(int Suffix, ushort Opcode, int Length, ulong Extension, string? Target);

	internal static int Run(M68kAssembler assembler, M68kAssemblyBuffer buffer, bool second = false)
	{
		// Sharing an existing exit requires no extra return address. A size-first
		// ROM may use the wider search even when call-based outlining is off.
		bool compact = assembler.GeneratedCodeSizeOptions is { OutlineRomSequences: true }
			or { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true };
		bool extendTails = assembler.GeneratedCodeSizeOptions is
			{ SizeFirstCosts: true, OptimizeRomRegisterTransfers: true };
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
			bool interior = false;
			for (int index = body.Count - 1; index >= 0; index--)
			{
				var i = body[index];
				string? target = null;
				bool terminal = i.Opcode == 0x4e75;
				if (extendTails && i.Kind == M68kInstructionKind.ConditionalBranch &&
					branches.TryGetValue(i.Offset, out var guard) && suffix != 0 &&
					buffer.Labels.TryGetValue(guard.Target, out var destination) && destination >= end)
					target = guard.Target;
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
				if (terminal) { interior = false; suffix = 0; end = i.Offset + i.Length; }
				else if (suffix == 0 || !extendTails && entries.Contains(i.Offset + i.Length) || target is null &&
					(!IsIndependentInstruction(i, compact, extendTails) || Enumerable.Range(0, i.Length / 2).Any(w => relocations.Contains(i.Offset + 2*w))))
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
				ulong extension = target is not null ? 0UL : i.Length switch {
					2 => 0, 4 => buffer.ReadWord(i.Offset + 2), 6 => buffer.ReadLong(i.Offset + 2),
					8 => ((ulong)buffer.ReadLong(i.Offset + 2) << 16) | buffer.ReadWord(i.Offset + 6),
					_ => throw new InvalidOperationException("Unexpected instruction in a shared tail.")
				};
				if (!terminal && entries.Contains(i.Offset + i.Length)) interior = true;
				if (extendTails && target != null && buffer.Labels.TryGetValue(target, out int address))
					target = "#" + address.ToString("X8");
				var key = new Signature(suffix, i.Opcode, i.Length, extension, target);
				if (!signatures.TryGetValue(key, out suffix))
					signatures.Add(key, suffix = signatures.Count + 1);
				if (end - i.Offset < 6) continue;
				if (!groups.TryGetValue(suffix, out var group)) groups.Add(suffix, group = []);
				group.Add(new(i.Offset, end, interior));
			}
		}

		var claimed = new HashSet<int>();
		// Different suffixes can share a destination, but replacing the
		// destination itself would invalidate an earlier shared prefix.
		var anchored = new HashSet<int>();
		var copies = new List<(Tail Copy, Tail Kept, string Label, int JumpBytes)>();
		foreach (var group in groups.Values.Where(g => g.Count > 1)
			.OrderByDescending(g => (long)(g.Count - 1) * (g[0].End - g[0].Start - 6)).ThenBy(g => g[0].Start))
		{
			// Each candidate ends in a terminal instruction, so two suffixes can
			// overlap only if they share an end.
			var available = group.Where(t => !claimed.Contains(t.End)).ToArray();
			if (available.Length < 2) continue;
			if (extendTails)
			{
				// For a shared suffix, keep the copy that makes the most
				// referring branches local. A suffix with an interior entry
				// can serve as a destination but must remain in place.
				var remaining = available.OrderBy(t => t.Start).ToList();
				var keep = remaining.Where(t => t.Fixed || anchored.Contains(t.End)).ToList();
				remaining.RemoveAll(t => t.Fixed || anchored.Contains(t.End));
				int length = available[0].End - available[0].Start;
				int Far(Tail t) => keep.Count == 0 ? int.MaxValue : keep.Min(k => Math.Abs(k.Start - t.Start));
				while (remaining.Count > 1)
				{
					var remote = remaining.Where(t => Far(t) >= 30000).ToArray();
					if (remote.Length == 0) break;
					// A kept tail costs its length instead of a six-byte
					// jump, but saves two for each nearby reference.
					var best = remote.Select(t => (Tail: t, Count: remote.Count(c => Math.Abs(t.Start - c.Start) < 30000)))
						.MaxBy(p => p.Count);
					if (keep.Count != 0 && (best.Count - 1) * 2 <= length - 6) break;
					keep.Add(best.Tail);
					remaining.Remove(best.Tail);
				}
				if (keep.Count == 0) continue;
				foreach (var copy in remaining)
				{
					var nearest = keep.MinBy(t => Math.Abs(t.Start - copy.Start));
					bool local = Math.Abs(copy.Start - nearest.Start) < 30000;
					if (!local && length <= 6 || copy.End == nearest.End || !claimed.Add(copy.End)) continue;
					anchored.Add(nearest.End);
					var name = (second ? "__m68k_shared_tail_second_" : "__m68k_shared_tail_") + nearest.Start.ToString("X8");
					buffer.Labels.TryAdd(name, nearest.Start);
					copies.Add((copy, nearest, name, local ? 4 : 6));
				}
				continue;
			}
			string label = "";
			Tail kept = default;
			foreach (var copy in available)
			{
				bool near = Math.Abs(copy.Start - kept.Start) < (compact ? 30000 : 16000);
				if (label.Length == 0 || anchored.Contains(copy.End) || copy.End - copy.Start == 6 && !near)
				{
					kept = copy;
					label = (second ? "__m68k_shared_tail_second_" : "__m68k_shared_tail_") + kept.Start.ToString("X8");
					continue;
				}
				if (copy.End == kept.End || !claimed.Add(copy.End)) continue;
				if (extendTails) anchored.Add(kept.End);
				else claimed.Add(kept.End);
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

	// Once exits have been shared, a jump can still duplicate work at
	// the join. If both incoming paths execute the same instructions
	// immediately before the join, let the existing branch target the
	// start of that suffix. The other path keeps its fallthrough.
	internal static int ExtendJoins(M68kAssembler assembler, M68kAssemblyBuffer buffer)
	{
		if (assembler.GeneratedCodeSizeOptions is not { PreservePollingPhase: false } ||
			assembler.HasRelativeDataOrFunctionTables) return 0;
		var entries = buffer.Branches.Select(b => b.Target).Concat(buffer.Addresses.Select(a => a.Target))
			.Concat(buffer.PcRelative.Select(p => p.Target)).Where(buffer.Labels.ContainsKey)
			.Select(label => buffer.Labels[label]).ToHashSet();
		foreach (var effect in buffer.InstructionEffectOverrides.Values)
			foreach (var label in effect.IndirectBranchTargets ?? [])
				if (buffer.Labels.TryGetValue(label, out int at)) entries.Add(at);
		var fixedSpans = buffer.Addresses
			.Where(a => !a.External && a.Addend != 0 && buffer.Labels.ContainsKey(a.Target))
			.Select(a => {
				int start = buffer.Labels[a.Target];
				long end = (long)start + a.Addend;
				return (Start: Math.Min(start, end), End: Math.Max(start, end));
			}).ToArray();
		var fixedOffsets = buffer.AnalysisAnchors.Values.Concat(buffer.InstructionEffectOverrides.Keys)
			.Concat(buffer.Addresses.Select(a => a.Offset))
			.Concat(buffer.PcRelative.Select(p => p.DisplacementOffset)).ToHashSet();
		var branches = buffer.Branches.Select(b => b.OpcodeOffset).ToHashSet();
		var ranges = assembler.GeneratedCodeSizeRanges
			.Select(r => (Start: buffer.Labels[r.StartLabel], End: buffer.Labels[r.EndLabel])).Distinct().ToArray();
		var volatileStarts = assembler.VolatileMethodLabels.Select(l => buffer.Labels[l]).ToHashSet();
		var stream = assembler.GetExecutableInstructionStream().ToDictionary(i => i.Offset);
		var preceding = new Dictionary<int, M68kEmittedInstruction>();
		var boundaries = new HashSet<int>();
		foreach (var (start, end) in ranges)
		{
			boundaries.Add(start);
			boundaries.Add(end);
			if (start >= end || volatileStarts.Contains(start) ||
				fixedSpans.Any(s => s.Start < end && s.End >= start) ||
				assembler.HasRequestedAlignmentInRange(start, end) ||
				assembler.HasReturnAddressInRange(start, end)) continue;
			int at = start;
			while (at < end && stream.TryGetValue(at, out var i) && i.IsDecoded && i.Length > 0)
			{
				if (((i.Opcode & 0xf000) == 0x6000 || (i.Opcode & 0xf0f8) == 0x50c8) &&
					!branches.Contains(at) ||
					i.Length > 2 && (i.Opcode & 63) is 0x3a or 0x3b && !fixedOffsets.Contains(at + 2)) break;
				at += i.Length;
			}
			if (at != end) continue;
			for (at = start; at < end; at += stream[at].Length)
			{
				var op = stream[at];
				if (!IsIndependentInstruction(op, compact: true, extendTails: true) ||
					Enumerable.Range(at, op.Length).Any(p => fixedOffsets.Contains(p) ||
						branches.Contains(p) || p != at && entries.Contains(p))) continue;
				preceding[at + op.Length] = op;
			}
		}

		var bytes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffer.Bytes);
		var labels = buffer.Labels.ToLookup(k => k.Value, k => k.Key);
		var removals = new List<(int Offset, int Count)>();
		var retained = new HashSet<int>();
		var removed = new HashSet<int>();
		for (int index = 0; index < buffer.Branches.Count; index++)
		{
			var branch = buffer.Branches[index];
			int at = branch.OpcodeOffset;
			if (!stream.TryGetValue(at, out var jump) || jump.Length != 4 ||
				jump.Kind != M68kInstructionKind.UnconditionalBranch || (jump.Opcode & 0xff00) != 0x6000 ||
				fixedOffsets.Contains(at) || !buffer.Labels.TryGetValue(branch.Target, out int target) ||
				Math.Abs(target - at) >= 30000) continue;

			int from = at, to = target;
			while (!entries.Contains(from) && !boundaries.Contains(from) && !boundaries.Contains(to) &&
				preceding.TryGetValue(from, out var a) && preceding.TryGetValue(to, out var b) &&
				a.Length == b.Length && a.Opcode == b.Opcode &&
				!retained.Contains(a.Offset) && !removed.Contains(b.Offset) &&
				at - a.Offset < Math.Abs(at - target) &&
				bytes.Slice(a.Offset, a.Length).SequenceEqual(bytes.Slice(b.Offset, b.Length)))
			{
				removed.Add(a.Offset);
				retained.Add(b.Offset);
				from = a.Offset;
				to = b.Offset;
			}
			if (from == at) continue;
			var name = "__m68k_shared_join_" + to.ToString("X8");
			buffer.Labels.TryAdd(name, to);
			buffer.Branches[index] = branch with { Target = name };
			// Interior labels are unreferenced. Keep their source positions
			// on the surviving copies for diagnostics.
			for (int pos = from + 1; pos < at; pos++)
				foreach (string label in labels[pos]) buffer.Labels[label] = to + (pos - from);
			removals.Add((from, at - from));
			assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.ShareInstructionTails), at - from);
		}
		buffer.RemoveByteRanges(removals);
		return removals.Count;
	}

	private static bool IsIndependentInstruction(M68kEmittedInstruction i, bool compact, bool extendTails)
	{
		if (i.Kind != M68kInstructionKind.Normal || i.Length is not (2 or 4 or 6) &&
			!(extendTails && i.Length == 8)) return false;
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
