/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

namespace CopperSharp.Compiler.Backend;

// A 68000 BSR.W or BRA.W can reach a nearby JMP abs.l in four bytes.
// A shared JMP preserves the caller's return address, registers and CCR
// for both ordinary calls and tail calls.
internal sealed partial class M68kRomBranchIslands
{
	private sealed class Pool(string start, string end)
	{
		public string StartLabel { get; } = start;
		public string EndLabel { get; } = end;
		public int Next;
		public int End;
	}

	private readonly List<Pool> _pools = [];
	private int _lastPoolEnd;

	internal void ReserveAfterMethod(M68kAssembler assembler, bool outline = false)
	{
		if (assembler.Offset - _lastPoolEnd < 24 * 1024) return;

		// Reserve between complete methods before any range decisions. Final
		// placement only shrinks the image, even if no sites can share a jump.
		var start = "__rom_branch_pool_" + _pools.Count;
		var pool = new Pool(start, start + "_end");
		assembler.Mark(pool.StartLabel);
		for (int i = 0; i < (outline ? 1536 : 192); i++) assembler.EmitWord(0x4e75);
		assembler.Mark(pool.EndLabel);
		_lastPoolEnd = assembler.Offset;
		_pools.Add(pool);
	}

	internal void Apply(M68kAssembler assembler, M68kAssemblyBuffer buffer, bool accountForRelocations)
	{
		if (_pools.Count == 0) return;
		foreach (var pool in _pools)
		{
			pool.Next = buffer.Labels[pool.StartLabel];
			pool.End = buffer.Labels[pool.EndLabel];
		}

		if (assembler.GeneratedCodeSizeOptions?.ShareFarTransfers != false)
			ShareTransfers(assembler, buffer, accountForRelocations);
		var removals = new List<(int Offset, int Count)>();
		if (!accountForRelocations && assembler.GeneratedCodeSizeOptions?.OutlineRomSequences == true)
			Outline(assembler, buffer, removals);
		removals.AddRange(_pools.Where(p => p.Next < p.End)
			.Select(p => (p.Next, p.End - p.Next)));
		buffer.RemoveByteRanges(removals);
		_pools.Clear();
	}

	private void ShareTransfers(M68kAssembler assembler, M68kAssemblyBuffer buffer, bool accountForRelocations)
	{
		var calls = assembler.GetExecutableInstructionStream()
			.Where(i => i.IsDecoded && i.Length == 6 && i.Opcode is 0x4eb9 or 0x4ef9)
			.Select(i => i.Offset + 2).ToHashSet();
		var targets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
		for (int i = 0; i < buffer.Addresses.Count; i++)
		{
			var site = buffer.Addresses[i];
			if (site.External || site.Addend != 0 || site.NativeTailRestore ||
				!site.CanRelaxToPcRelative || site.StoreAddressScratchRegister.HasValue ||
				!calls.Contains(site.Offset) || !buffer.Labels.TryGetValue(site.Target, out int target) ||
				Math.Abs(target - site.Offset) <= 36 * 1024) continue;
			if (!targets.TryGetValue(site.Target, out var sites))
				targets.Add(site.Target, sites = []);
			sites.Add(i);
		}

		// Three sites make the six-byte jump neutral in code size and replace
		// three relocation entries with one in a Hunk. A ROM needs four sites
		// to save code bytes.
		var minimumSites = accountForRelocations ? 3 : 4;
		foreach (var (target, sites) in targets.OrderByDescending(t => t.Value.Count).ThenBy(t => t.Key, StringComparer.Ordinal))
		{
			while (sites.Count >= minimumSites)
			{
				Pool? best = null;
				int most = minimumSites - 1;
				foreach (var pool in _pools)
				{
					if (pool.Next + 6 > pool.End) continue;
					int count = sites.Count(i => InRange(buffer.Addresses[i], pool.Next));
					if (count > most) { most = count; best = pool; }
				}
				if (best is null) break;

				int stub = best.Next;
				string label = "__rom_far_jump_" + stub.ToString("X8");
				buffer.Labels.Add(label, stub);
				buffer.WriteWord(stub, 0x4ef9);
				buffer.WriteWord(stub + 2, 0);
				buffer.WriteWord(stub + 4, 0);
				buffer.Addresses.Add(new AddressFixup(stub + 2, target, External: false));
				for (int j = sites.Count - 1; j >= 0; j--)
				{
					int i = sites[j];
					var site = buffer.Addresses[i];
					if (!InRange(site, stub)) continue;
					buffer.Addresses[i] = site with { Target = label };
					sites.RemoveAt(j);
				}
				best.Next += 6;
				assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.ShareFarTransfers), 2 * most - 6);
			}
		}
	}

	// Leave room for final alignment adjustments. The normal linker performs
	// the exact signed displacement check before shortening each transfer.
	private static bool InRange(AddressFixup site, int stub) => Math.Abs(site.Offset - stub) < 30 * 1024;
}
