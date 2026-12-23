/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kGraphColoringAllocator
{
	// Keep the accumulator selected by the final reduction in D0 through
	// initialization, the backedge and the exit. Exchange whole live ranges
	// including interfering temporaries, never just one side of a phi.
	private static void PlaceAccumulatorResult(M68kMachineFunction f,
		IReadOnlyDictionary<int, AllocationGroup> groups, IReadOnlyDictionary<int, int> groupForValue,
		IReadOnlyDictionary<int, HashSet<int>> neighbors, M68kInterferenceGraph graph,
		Dictionary<int, M68kAllocatedLocation> allocated)
	{
		if (f.HasExceptionHandlers || groups.Values.Any(g => g.IsPair || g.IsSpillTemporary) ||
			f.Blocks.SelectMany(b => b.Instructions).FirstOrDefault(i => i.Operation == Op.Return)
				is not { Uses: [var result] } ||
			f.Values[result].Kind != CilStackValueKind.Int32) return;
		var start = groupForValue[result];
		var from = allocated[start];
		if (from.Register is < M68kRegister.D1 or > M68kRegister.D7) return;
		var code = f.Blocks.SelectMany(b => b.Instructions).ToArray();
		if (code.Count(i => i.Operation == Op.Return) != 1) return;
		var definitions = code.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
		var aliases = new Dictionary<int, int>();
		foreach (var p in f.Blocks.SelectMany(b => b.Phis))
			if (p.Inputs.Count == 1) aliases[p.Definition] = p.Inputs.Values.Single();
		foreach (var i in code)
			if (i is { Operation: Op.Copy, Uses: [var input], Definitions: [var output] })
				aliases[output] = input;
		int Root(int v)
		{
			for (int n = 0; n < 16 && aliases.TryGetValue(v, out int source); n++) v = source;
			return v;
		}
		bool Accumulates(int v) => definitions.TryGetValue(Root(v), out var update) &&
			update.Operation is Op.Add or Op.Subtract or Op.And or Op.Or or Op.Xor;
		if (!definitions.TryGetValue(Root(result), out var reduction) ||
			reduction.Uses is not [var a, var b] || !Accumulates(result) ||
			!f.Blocks.Any(h => h.LoopDepth > 0 && h.Phis.Count(p =>
				(p.Definition == Root(a) || p.Definition == Root(b)) &&
				p.Inputs.Values.Any(Accumulates)) == 2)) return;

		var to = new M68kAllocatedLocation(M68kRegister.D0, false);
		var links = new Dictionary<int, List<int>>();
		foreach (var (left, right) in graph.CopyPreferences)
		{
			int x = groupForValue[left], y = groupForValue[right];
			if (x == y || allocated[x] != allocated[y]) continue;
			if (!links.TryGetValue(x, out var l)) links[x] = l = [];
			if (!links.TryGetValue(y, out var r)) links[y] = r = [];
			l.Add(y);
			r.Add(x);
		}
		var component = new HashSet<int> { start };
		var pending = new Queue<int>();
		pending.Enqueue(start);
		while (pending.TryDequeue(out int id))
		{
			var group = groups[id];
			var next = Swap(id);
			if (group.PrecoloredRegister != null || !CandidateIsAvailable(group, next.Register, group.ForbiddenRegisters))
				return;
			foreach (int neighbor in neighbors[id])
				if (allocated[neighbor] == next && component.Add(neighbor)) pending.Enqueue(neighbor);
			if (links.TryGetValue(id, out var same))
				foreach (int neighbor in same)
					if (component.Add(neighbor)) pending.Enqueue(neighbor);
		}
		// Swapping a dying right operand away from its result would
		// introduce a move even without a left-input copy preference.
		foreach (var i in code)
		foreach (int d in i.Definitions)
		foreach (int u in i.Uses)
		{
			int x = groupForValue[d], y = groupForValue[u];
			if (allocated[x] == allocated[y] && component.Contains(x) != component.Contains(y)) return;
		}
		foreach (var phi in f.Blocks.SelectMany(b => b.Phis))
		foreach (int input in phi.Inputs.Values)
		{
			int x = groupForValue[phi.Definition], y = groupForValue[input];
			if (allocated[x] == allocated[y] && component.Contains(x) != component.Contains(y)) return;
		}
		foreach (int id in component) allocated[id] = Swap(id);
		M68kAllocatedLocation Swap(int id) => allocated[id] == from ? to : from;
	}
}
