/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal readonly record struct M68kCallGraphLayoutEdge(
	int Source,
	int Target,
	int Weight = 1);

internal static class M68kCallGraphLayout
{
	public static IReadOnlyList<int> Plan(
		IReadOnlyList<int> estimatedSizes,
		IEnumerable<M68kCallGraphLayoutEdge> edges,
		int clusterCapacity)
	{
		ArgumentNullException.ThrowIfNull(estimatedSizes);
		ArgumentNullException.ThrowIfNull(edges);
		if (clusterCapacity <= 0)
			throw new ArgumentOutOfRangeException(nameof(clusterCapacity));
		if (estimatedSizes.Any(static size => size <= 0))
			throw new ArgumentOutOfRangeException(nameof(estimatedSizes));

		var graph = Enumerable.Range(0, estimatedSizes.Count)
			.Select(static _ => new Dictionary<int, int>())
			.ToArray();
		foreach (var edge in edges)
		{
			if (edge.Source < 0 || edge.Source >= graph.Length ||
				edge.Target < 0 || edge.Target >= graph.Length)
				throw new ArgumentOutOfRangeException(nameof(edges));
			if (edge.Weight <= 0)
				throw new ArgumentOutOfRangeException(nameof(edges));
			if (edge.Source == edge.Target) continue;
			AddWeight(graph[edge.Source], edge.Target, edge.Weight);
			AddWeight(graph[edge.Target], edge.Source, edge.Weight);
		}
		if (graph.Length < 2) return Enumerable.Range(0, graph.Length).ToArray();

		var degrees = graph.Select(static adjacent => adjacent.Values.Sum()).ToArray();
		var unassigned = Enumerable.Range(0, graph.Length).ToHashSet();
		var clusters = new List<List<int>>();
		while (unassigned.Count != 0)
		{
			var seed = unassigned
				.OrderByDescending(node => degrees[node])
				.ThenBy(static node => node)
				.First();
			var cluster = new List<int> { seed };
			clusters.Add(cluster);
			unassigned.Remove(seed);
			var used = estimatedSizes[seed];
			var affinity = new Dictionary<int, int>();
			AccumulateAffinity(seed);

			while (true)
			{
				var candidate = unassigned
					.Where(node =>
						used + estimatedSizes[node] <= clusterCapacity &&
						affinity.GetValueOrDefault(node) > 0)
					.OrderByDescending(node => affinity.GetValueOrDefault(node))
					.ThenByDescending(node => degrees[node])
					.ThenBy(node => estimatedSizes[node])
					.ThenBy(static node => node)
					.Cast<int?>()
					.FirstOrDefault();
				if (candidate is null) break;
				var node = candidate.Value;
				cluster.Add(node);
				unassigned.Remove(node);
				used = checked(used + estimatedSizes[node]);
				AccumulateAffinity(node);
			}

			void AccumulateAffinity(int node)
			{
				foreach (var (neighbor, weight) in graph[node])
				{
					if (unassigned.Contains(neighbor))
						affinity[neighbor] = checked(
							affinity.GetValueOrDefault(neighbor) + weight);
				}
			}
		}

		var clusterOf = new int[graph.Length];
		for (var index = 0; index < clusters.Count; index++)
		{
			foreach (var node in clusters[index]) clusterOf[node] = index;
		}
		var clusterEdges = new Dictionary<(int Left, int Right), int>();
		for (var source = 0; source < graph.Length; source++)
		{
			foreach (var (target, weight) in graph[source])
			{
				var left = clusterOf[source];
				var right = clusterOf[target];
				if (left >= right) continue;
				clusterEdges[(left, right)] = checked(
					clusterEdges.GetValueOrDefault((left, right)) + weight);
			}
		}
		var clusterOrder = ChainOrder(
			Enumerable.Range(0, clusters.Count),
			clusterEdges.Select(static item =>
				new M68kCallGraphLayoutEdge(item.Key.Left, item.Key.Right, item.Value)));
		var result = new List<int>(graph.Length);
		foreach (var clusterIndex in clusterOrder)
		{
			var members = clusters[clusterIndex];
			var memberSet = members.ToHashSet();
			var memberEdges = new List<M68kCallGraphLayoutEdge>();
			foreach (var source in members)
			{
				foreach (var (target, weight) in graph[source])
				{
					if (source < target && memberSet.Contains(target))
						memberEdges.Add(new(source, target, weight));
				}
			}
			result.AddRange(ChainOrder(members, memberEdges));
		}
		if (result.Count != graph.Length || result.Distinct().Count() != graph.Length)
			throw new InvalidOperationException(
				"Call-graph layout did not preserve every method exactly once.");
		return result;
	}

	private static IReadOnlyList<int> ChainOrder(
		IEnumerable<int> nodes,
		IEnumerable<M68kCallGraphLayoutEdge> edges)
	{
		var nodeArray = nodes.Distinct().Order().ToArray();
		var chains = nodeArray.ToDictionary(
			static node => node,
			static node => new List<int> { node });
		var owner = nodeArray.ToDictionary(static node => node, static node => node);
		foreach (var edge in edges
			.OrderByDescending(static edge => edge.Weight)
			.ThenBy(static edge => Math.Min(edge.Source, edge.Target))
			.ThenBy(static edge => Math.Max(edge.Source, edge.Target)))
		{
			if (!owner.TryGetValue(edge.Source, out var leftOwner) ||
				!owner.TryGetValue(edge.Target, out var rightOwner) ||
				leftOwner == rightOwner)
				continue;
			var left = chains[leftOwner];
			var right = chains[rightOwner];
			if (edge.Source != left[0] && edge.Source != left[^1] ||
				edge.Target != right[0] && edge.Target != right[^1])
				continue;
			if (left[^1] != edge.Source) left.Reverse();
			if (right[0] != edge.Target) right.Reverse();
			left.AddRange(right);
			chains.Remove(rightOwner);
			foreach (var node in right) owner[node] = leftOwner;
		}
		return chains.Values
			.OrderByDescending(static chain => chain.Count)
			.ThenBy(static chain => chain.Min())
			.SelectMany(static chain => chain)
			.ToArray();
	}

	private static void AddWeight(
		IDictionary<int, int> graph,
		int target,
		int weight) =>
		graph[target] = checked((graph.TryGetValue(target, out var current) ? current : 0) + weight);

	// A cluster can still contain many calls that miss the short displacement
	// by a few methods. Try placing small callers and callees on either side
	// of each direct neighbour. All addresses below are estimates. The linker
	// still chooses the legal encoding after peephole optimization.
	internal static IReadOnlyList<int> PackShortCalls(IReadOnlyList<int> order, int[] sizes,
		IReadOnlyList<M68kCallGraphLayoutEdge> calls)
	{
		var placement = order.ToList();
		var incident = sizes.Select(_ => new List<M68kCallGraphLayoutEdge>()).ToArray();
		foreach (var call in calls)
		{
			incident[call.Source].Add(call);
			incident[call.Target].Add(call);
		}
		var offsets = new long[sizes.Length];
		var indices = new int[sizes.Length];
		void Layout(int first, int last, long cursor)
		{
			for (int i = first; i <= last; i++)
			{
				int vertex = placement[i];
				offsets[vertex] = cursor;
				indices[vertex] = i;
				cursor += sizes[vertex];
			}
		}

		Layout(0, placement.Count - 1, 0);
		// Very high fan-in helpers have no single neighbourhood. Bound
		// the pairwise search and allow their callers to move instead.
		var candidates = order.Where(v => incident[v].Count is > 0 and < 100)
			.OrderByDescending(v => incident[v].Count).ThenBy(v => sizes[v]).ToArray();
		for (int pass = 0; pass < 3; pass++)
		foreach (int vertex in candidates)
		{
			int current = indices[vertex];
			int best = current;
			long bestScore = Score(current);
			foreach (var call in incident[vertex])
			{
				int neighbour = call.Source == vertex ? call.Target : call.Source;
				int before = indices[neighbour];
				if (before > current) before--;
				Consider(before);
				Consider(before + 1);
			}
			if (best == current) continue;
			int start = Math.Min(current, best);
			long initialOffset = offsets[placement[start]];
			placement.RemoveAt(current);
			placement.Insert(best, vertex);
			Layout(start, Math.Max(current, best), initialOffset);

			void Consider(int index)
			{
				long score = Score(index);
				if (score <= bestScore + 25) return;
				best = index;
				bestScore = score;
			}

			long Score(int index)
			{
				long position = offsets[placement[index]];
				if (index > current) position += sizes[placement[index]] - sizes[vertex];
				long score = 0;
				foreach (var call in incident[vertex])
				{
					int other = call.Source == vertex ? call.Target : call.Source;
					long offset = offsets[other];
					if (indices[other] >= index && indices[other] < current) offset += sizes[vertex];
					if (indices[other] > current && indices[other] <= index) offset -= sizes[vertex];
					long displacement = call.Source == vertex ? offset - position : position - offset;
					long distance = Math.Abs(displacement - sizes[call.Source] / 2);
					// Prefer a margin around both limits since the exact call
					// site and final body sizes are not yet available.
					long shortScore = Math.Clamp((168 - distance) * 2, 0, 100);
					long wordScore = Math.Clamp((43000 - distance) / 210, 0, 100);
					score += (shortScore + wordScore) * call.Weight;
				}
				return score;
			}
		}
		return placement;
	}
}
