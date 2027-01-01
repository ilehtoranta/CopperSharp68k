/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kRomBranchIslands
{
	internal HashSet<string> KeepInline { get; } = new(StringComparer.Ordinal);

	private readonly record struct RunKey(int Prefix, ulong Bits, int Length, string? Target);
	private sealed class Run(int bytes, string? target)
	{
		internal readonly int Bytes = bytes;
		internal readonly string? Target = target;
		// A direct JSR can already shrink to BSR.W at final relaxation.
		internal int OriginalCost => Target == null ? Bytes : Bytes - 2;
		internal readonly List<int> Sites = [];
		internal int Saving => Sites.Count * (OriginalCost - 4) - Bytes - 2;
	}

	// Extract straight-line sequences before final branch relaxation. BSR and
	// RTS preserve CCR. A final direct call becomes a tail jump, so its callee sees
	// precisely the original stack, including any arguments passed in memory.
	private void Outline(M68kAssembler assembler, M68kAssemblyBuffer buffer,
		List<(int Offset, int Count)> removals)
	{
		var fixups = buffer.Branches.Select(b => b.OpcodeOffset)
			.Concat(buffer.PcRelative.Select(p => p.DisplacementOffset))
			.Concat(buffer.Addresses.Select(a => a.Offset)).ToHashSet();
		var forbidden = buffer.AnalysisAnchors.Values.Concat(buffer.InstructionEffectOverrides.Keys)
			.Concat(fixups).ToHashSet();
		var entries = buffer.Branches.Select(b => b.Target).Concat(buffer.Addresses.Select(a => a.Target))
			.Concat(buffer.PcRelative.Select(p => p.Target)).Where(buffer.Labels.ContainsKey)
			.Select(label => buffer.Labels[label]).ToHashSet();
		foreach (var effect in buffer.InstructionEffectOverrides.Values)
			foreach (var target in effect.IndirectBranchTargets ?? [])
				if (buffer.Labels.TryGetValue(target, out int offset)) entries.Add(offset);
		// Literal addends retain their distance from the base label. No
		// shortening may take place between the base and the effective target.
		var fixedSpans = buffer.Addresses
			.Where(a => !a.External && a.Addend != 0 && buffer.Labels.ContainsKey(a.Target))
			.Select(a => {
				int start = buffer.Labels[a.Target];
				long end = (long)start + a.Addend;
				return (Start: Math.Min(start, end), End: Math.Max(start, end));
			}).ToArray();
		var calls = buffer.Addresses.Where(a => !a.External && a.Addend == 0 &&
			a.CanRelaxToPcRelative && !a.NativeTailRestore && a.StoreAddressScratchRegister == null &&
			buffer.Labels.ContainsKey(a.Target)).ToDictionary(a => a.Offset, a => a.Target);
		var replaced = new HashSet<int>();
		var labels = buffer.Labels.ToLookup(k => k.Value, k => k.Key);
		var ranges = assembler.GeneratedCodeSizeRanges.Select(r => (Start: buffer.Labels[r.StartLabel], End: buffer.Labels[r.EndLabel]))
			.Where(r => r.End > r.Start).Distinct().OrderBy(r => r.Start).ToArray();
		var inlineStarts = assembler.VolatileMethodLabels.Concat(KeepInline)
			.Select(label => buffer.Labels[label]).ToHashSet();
		var instructions = assembler.GetExecutableInstructionStream().ToDictionary(i => i.Offset);
		var keys = new Dictionary<RunKey, int>();
		var groups = new Dictionary<int, Run>();
		foreach (var range in ranges)
		{
			if (inlineStarts.Contains(range.Start) || fixedSpans.Any(s => s.Start < range.End && s.End >= range.Start) ||
				assembler.HasRequestedAlignmentInRange(range.Start, range.End) ||
				assembler.HasReturnAddressInRange(range.Start, range.End)) continue;
			var body = new List<M68kEmittedInstruction>();
			int cursor = range.Start;
			while (cursor < range.End && instructions.TryGetValue(cursor, out var i) && i.IsDecoded && i.Length > 0)
			{
				if (((i.Opcode & 0xf000) == 0x6000 || (i.Opcode & 0xf0f8) == 0x50c8) &&
					!fixups.Contains(cursor) && !fixups.Contains(cursor + 2) ||
					i.Length > 2 && (i.Opcode & 63) is 0x3a or 0x3b && !fixups.Contains(cursor + 2)) break;
				body.Add(i);
				cursor += i.Length;
			}
			if (cursor != range.End) continue;
			// A branch to a shared exit often points backwards but cannot
			// repeat. Keep real loops and any uncertain paths inline.
			var loops = body.Where(i => i.Kind is M68kInstructionKind.Dbcc or
					M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch &&
					i.TargetOffset is int at && at >= range.Start && at < i.Offset &&
					CanRepeat(at, i.Offset))
				.Select(i => (Start: i.TargetOffset!.Value, End: i.Offset)).ToArray();

			bool CanRepeat(int start, int end)
			{
				var work = new Stack<int>();
				var seen = new HashSet<int>();
				work.Push(start);
				while (work.TryPop(out int pos))
				{
					if (!seen.Add(pos)) continue;
					if (pos == end || pos < range.Start || pos >= range.End ||
						!instructions.TryGetValue(pos, out var op)) return true;
					if (op.Kind == M68kInstructionKind.Return) continue;
					if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc or
						M68kInstructionKind.UnconditionalBranch)
					{
						if (op.TargetOffset is not int dest) return true;
						work.Push(dest);
						if (op.Kind == M68kInstructionKind.UnconditionalBranch) continue;
					}
					work.Push(pos + op.Length);
				}
				return false;
			}
			int first = 0;
			int unrolledEnd = 0;
			for (int index = 0; index < body.Count; index++)
			{
				var ins = body[index];
				// Compact unrolled transfers have no loop back edge. Factoring
				// four identical two-byte operations adds a call and a return
				// per group, which can cost more than the saved address work.
				if (index >= unrolledEnd && ins.Length == 2 && ins.Kind == M68kInstructionKind.Normal)
				{
					int end = index + 1;
					while (end < body.Count && body[end].Opcode == ins.Opcode && body[end].Length == 2) end++;
					if (end - index >= 4) unrolledEnd = end;
				}
				if (index < unrolledEnd || loops.Any(loop => ins.Offset >= loop.Start && ins.Offset <= loop.End))
				{
					first = index + 1;
					continue;
				}
				string? target = ins.Opcode == 0x4eb9 && ins.Length == 6 ? calls.GetValueOrDefault(ins.Offset + 2) : null;
				if (target == null && !Translate(ins, buffer, null) || Enumerable.Range(ins.Offset, ins.Length)
					.Any(at => forbidden.Contains(at) && !(target != null && at == ins.Offset + 2) ||
						at != ins.Offset && entries.Contains(at)))
				{
					first = index + 1;
					continue;
				}
				if (entries.Contains(ins.Offset)) first = index;
				int suffix = 0;
				for (int j = index; j >= first; j--)
				{
					var part = body[j];
					int bytes = ins.Offset + ins.Length - part.Offset;
					if (bytes > 64) break;
					ulong bits = 0;
					for (int k = 0; k < part.Length; k += 2)
						bits = (bits << 16) | buffer.ReadWord(part.Offset + k);
					var key = new RunKey(suffix, bits, part.Length, j == index ? target : null);
					if (!keys.TryGetValue(key, out suffix)) keys.Add(key, suffix = keys.Count + 1);
					if (bytes < 6) continue;
					if (!groups.TryGetValue(suffix, out var run)) groups[suffix] = run = new Run(bytes, target);
					if (run.Sites.Count == 0 || run.Sites[^1] + bytes <= part.Offset)
						run.Sites.Add(part.Offset);
				}
				if (target != null) first = index + 1;
			}
		}

		var used = new bool[buffer.Bytes.Count];
		foreach (var run in groups.Values.Where(g => g.Saving > 0).OrderByDescending(g => g.Saving))
		{
			int size = run.Bytes;
			var sites = run.Sites.Where(s => !used.AsSpan(s, size).Contains(true)).ToList();
			while (sites.Count * (run.OriginalCost - 4) > size + 2)
			{
				var pool = _pools.Where(p => p.Next + size + 2 <= p.End)
					.MaxBy(p => sites.Count(s => Math.Abs(s - p.Next) < 30000));
				if (pool == null) break;
				int dest = pool.Next;
				var body = new List<ushort>();
				for (int pos = sites[0]; pos < sites[0] + size - (run.Target == null ? 0 : 6); pos += instructions[pos].Length)
					Translate(instructions[pos], buffer, body);
				int length = 2 * body.Count + (run.Target == null ? 2 : 6);
				if (dest + length > pool.End) break;
				int Cost(int s) => Math.Abs(s - dest) < 30000 ? 4 : 6;
				var profitable = sites.Where(s => Cost(s) < run.OriginalCost).ToArray();
				int saving = profitable.Sum(s => run.OriginalCost - Cost(s)) - length;
				if (saving <= 0) break;
				var name = "__rom_sequence_" + dest.ToString("X8");
				buffer.Labels.Add(name, dest);
				foreach (var word in body) { buffer.WriteWord(pool.Next, word); pool.Next += 2; }
				if (run.Target == null)
				{
					buffer.WriteWord(pool.Next, 0x4e75);
					pool.Next += 2;
				}
				else
				{
					buffer.WriteWord(pool.Next, 0x4ef9);
					buffer.WriteWord(pool.Next + 2, 0);
					buffer.WriteWord(pool.Next + 4, 0);
					buffer.Addresses.Add(new AddressFixup(pool.Next + 2, run.Target, External: false));
					pool.Next += 6;
				}
				foreach (int start in profitable)
				{
					if (run.Target != null) replaced.Add(start + size - 4);
					used.AsSpan(start, size).Fill(true);
					for (int at = start + 1; at < start + size; at++)
						foreach (string label in labels[at]) buffer.Labels[label] = start;
					int call = Cost(start);
					buffer.WriteWord(start, call == 4 ? 0x6100 : 0x4eb9);
					buffer.WriteWord(start + 2, 0);
					if (call == 4) buffer.Branches.Add(new BranchFixup(start, name));
					else
					{
						buffer.WriteWord(start + 4, 0);
						buffer.Addresses.Add(new AddressFixup(start + 2, name, External: false));
					}
					removals.Add((start + call, size - call));
				}
				assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.OutlineRomSequences),
					saving);
				sites.RemoveAll(site => used[site]);
			}
		}
		buffer.Addresses.RemoveAll(a => replaced.Contains(a.Offset));
	}

	// Rebase nonnegative stack slots past the return PC pushed by BSR.
	// An (SP) operand becomes 4(SP), which costs one extra extension word.
	private static bool Translate(M68kEmittedInstruction i, M68kAssemblyBuffer buffer, List<ushort>? output)
	{
		int op = i.Opcode;
		if (i.Kind != M68kInstructionKind.Normal || i.Length > 8 || i.Length > 2 && (op & 63) is 0x3a or 0x3b) return false;
		var effects = M68kInstructionDataflow.GetEffects(i);
		if (effects.IsBarrier || effects.StackDelta != 0 || (effects.DefinesAddress & 128) != 0) return false;
		int at = i.Offset + 2, end = i.Offset + i.Length;
		bool source = false, dest = false;
		int from = op & 63, to = ((op >> 3) & 56) | ((op >> 9) & 7);
		if ((effects.UsesAddress & 128) != 0)
		{
			if ((op & 0xf1ff) == 0x204f) // MOVEA.L SP,An -> LEA 4(SP),An
			{
				output?.Add((ushort)(0x41ef | (op & 0xe00)));
				output?.Add(4);
				return true;
			}
			if ((op & 0xf1ff) == 0x200f) // PEA 4(SP), then MOVE.L (SP)+,Dn retains CCR.
			{
				output?.Add(0x486f);
				output?.Add(4);
				output?.Add((ushort)(0x201f | (op & 0xe00)));
				return true;
			}
			bool move = (op >> 12) is 1 or 2 or 3;
			if (!move && (op & 0xf1c0) != 0x41c0 && (op & 0xff00) is not (0x4200 or 0x4a00)) return false;
			source = from is 23 or 47;
			dest = move && to is 23 or 47;
			if (!source && !dest || from is 15 or 31 or 39 || (from >> 3) == 6 ||
				move && (to is 15 or 31 or 39 || (to >> 3) == 6)) return false;
			if (source && from == 47 && buffer.ReadWord(at) > short.MaxValue - 4 ||
				dest && to == 47 && buffer.ReadWord(end - 2) > short.MaxValue - 4) return false;
			if (source && from == 23) op += 3 << 3;
			if (dest && to == 23) op += 3 << 6;
		}
		if (output == null) return true;
		output.Add((ushort)op);
		if (source && from == 23) output.Add(4);
		for (; at < end; at += 2)
		{
			int word = buffer.ReadWord(at);
			if (source && from == 47 && at == i.Offset + 2 || dest && to == 47 && at == end - 2) word += 4;
			output.Add((ushort)word);
		}
		if (dest && to == 23) output.Add(4);
		return true;
	}
}
