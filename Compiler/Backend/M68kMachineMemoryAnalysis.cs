/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;

namespace CopperSharp.Compiler.Backend;

/// <summary>
/// Exact frame-memory analysis shared by forwarding and dead-store passes.
/// Heap and externally visible memory remain conservative unknown aliases.
/// </summary>
internal static class M68kMachineMemoryAnalysis
{
	public static bool Optimize(
		M68kMachineFunction function,
		M68kMachineOptimizer.MutableStatistics statistics,
		IReadOnlyDictionary<int, HashSet<int>> dominators)
	{
		var changed = false;
		bool loops = function.Blocks.Any(b => b.LoopDepth != 0);
		if (loops && function.HasExceptionHandlers) return false;
		var exposed = new HashSet<M68kMemoryObject>();
		bool acrossBlocks = function.Blocks.Count > 1 && !function.HasExceptionHandlers &&
			(function.LocalHomes.Count != 0 || function.ArgumentHomes.Count != 0);
		int stores = 0;
		if (loops || acrossBlocks)
		{
			foreach (var op in function.Blocks.SelectMany(b => b.Instructions))
			{
				if (TryGetEscapedFrameObject(op, out var home)) exposed.Add(home);
				if (op.Operation is M68kMachineOperation.LocalStore or M68kMachineOperation.ArgumentStore) stores++;
				if (!op.ExactMemoryAccesses.IsDefaultOrEmpty)
					foreach (var access in op.ExactMemoryAccesses)
						if (access.Escapes) exposed.Add(access.Object);
			}
		}

		// In loops carry stores only along straight-line, dominating edges.
		// Headers start empty, even when the latch appears first in layout.
		var exits = new Dictionary<int, Dictionary<M68kMemoryObject, int>>();
		foreach (var block in function.Blocks)
		{
			if (loops && block.LoopDepth == 0) continue;
			var available = new Dictionary<M68kMemoryObject, int>();
			if (loops && block.Predecessors is [var parent] && parent != block.Id &&
				dominators[block.Id].Contains(parent) && exits.Remove(parent, out var incoming))
				available = incoming;
			var escaped = loops ? new HashSet<M68kMemoryObject>(exposed) : new HashSet<M68kMemoryObject>();
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var instruction = block.Instructions[index];
				if ((instruction.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 ||
					loops && IsLoopBarrier(instruction))
				{
					available.Clear();
					continue;
				}
				if (TryGetExactFrameRead(instruction, out var read))
				{
					if (!escaped.Any(read.Overlaps) &&
						available.TryGetValue(read, out var value) &&
						(!loops || instruction.Uses.IsEmpty && instruction.Definitions is [var target] &&
							Integer(value) && Integer(target) && instruction.MemoryEffect == M68kMachineMemoryEffect.Read) &&
						CanForward(function, instruction, value))
					{
						block.Instructions[index] = instruction with
						{
							Operation = M68kMachineOperation.Copy,
							Uses = ImmutableArray.Create(value),
							MemoryEffect = M68kMachineMemoryEffect.None,
							MayThrow = false,
							SourceInstruction = null,
							ArgumentIndex = null,
							ConstantValue = null,
							MemoryOffset = 0,
							MemorySize = 0,
							ExactMemoryAccesses = []
						};
						statistics.LoadsForwarded++;
						changed = true;
					}
					else if (!loops && instruction.Definitions is [var definition])
					{
						available[read] = definition;
					}
					continue;
				}
				if (TryGetExactFrameWrite(instruction, out var write) &&
					instruction.Uses is [var stored])
				{
					foreach (var alias in available.Keys.Where(write.Overlaps).ToArray())
						available.Remove(alias);
					if (!loops || instruction.MemoryEffect == M68kMachineMemoryEffect.Write &&
						FullWidthHome(instruction, write))
						available[write] = stored;
					continue;
				}
				if (TryGetEscapedFrameObject(instruction, out var escapedObject))
				{
					escaped.Add(escapedObject);
					foreach (var alias in available.Keys.Where(escapedObject.Overlaps).ToArray())
						available.Remove(alias);
					continue;
				}
				if (IsBarrier(instruction))
				{
					available.Clear();
				}
			}

			if (loops)
			{
				if (block.Successors.Count == 1 && available.Count != 0)
					exits[block.Id] = available;
				continue;
			}

			var overwritten = new HashSet<M68kMemoryObject>();
			escaped.Clear();
			for (var index = block.Instructions.Count - 1; index >= 0; index--)
			{
				var instruction = block.Instructions[index];
				if ((instruction.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				{
					overwritten.Clear();
					continue;
				}
				if (TryGetExactFrameWrite(instruction, out var write))
				{
					if (!escaped.Any(write.Overlaps) && overwritten.Contains(write))
					{
						block.Instructions.RemoveAt(index);
						statistics.StoresRemoved++;
						changed = true;
						continue;
					}
					overwritten.Add(write);
					continue;
				}
				if (TryGetExactFrameRead(instruction, out var read))
				{
					overwritten.RemoveWhere(read.Overlaps);
					continue;
				}
				if (TryGetEscapedFrameObject(instruction, out var escapedObject))
				{
					escaped.Add(escapedObject);
					overwritten.RemoveWhere(escapedObject.Overlaps);
					continue;
				}
				if (IsBarrier(instruction))
				{
					overwritten.Clear();
				}
			}
		}
		if (acrossBlocks && stores >= 2) changed |= RemoveOverwrittenStores();
		return changed;

		bool RemoveOverwrittenStores()
		{
			// A fact means every continuation overwrites these exact bytes
			// before observing them. Start empty, including at exits. Facts
			// only grow, so a cycle cannot serve as its own proof.
			var blocks = function.Blocks.ToDictionary(b => b.Id);
			var entries = new Dictionary<int, HashSet<M68kMemoryObject>>();
			var dead = new HashSet<int>();
			var pending = new Queue<int>(function.Blocks.AsEnumerable().Reverse().Select(b => b.Id));
			var queued = pending.ToHashSet();
			while (pending.TryDequeue(out int id))
			{
				queued.Remove(id);
				var block = blocks[id];
				if (block.IsExceptionEntry || block.ActiveExceptionRegionIds.Count != 0 ||
					block.SuccessorEdges.Any(e => e.Kind != M68kMachineEdgeKind.Normal)) continue;
				var overwritten = new HashSet<M68kMemoryObject>();
				if (block.Successors.Count > 0 && entries.TryGetValue(block.Successors[0], out var first))
				{
					overwritten.UnionWith(first);
					for (int n = 1; n < block.Successors.Count && overwritten.Count != 0; n++)
					{
						if (entries.TryGetValue(block.Successors[n], out var other)) overwritten.IntersectWith(other);
						else overwritten.Clear();
					}
				}

				for (int n = block.Instructions.Count - 1; n >= 0; n--)
				{
					var op = block.Instructions[n];
					if (IsLoopBarrier(op) || !op.ExactMemoryAccesses.IsDefaultOrEmpty && op.ExactMemoryAccesses.Length > 1)
					{
						overwritten.Clear();
						continue;
					}
					if (TryGetExactFrameRead(op, out var read))
					{
						overwritten.RemoveWhere(read.Overlaps);
						continue;
					}
					if (TryGetExactFrameWrite(op, out var write) && op.Uses is [var input] &&
						op.MemoryEffect == M68kMachineMemoryEffect.Write && op.Definitions.IsEmpty &&
						Integer(input) && FullWidthHome(op, write) && !exposed.Any(write.Overlaps) &&
						(op.ExactMemoryAccesses.IsDefaultOrEmpty ||
						 op.ExactMemoryAccesses is [{ Kind: M68kExactMemoryAccessKind.Write, Object: var exact }] &&
						 exact == (write with { Size = 4 })))
					{
						if (!overwritten.Add(write)) dead.Add(op.Id);
						continue;
					}
					if (op.MemoryEffect != M68kMachineMemoryEffect.None ||
						op.Operation is M68kMachineOperation.Throw or M68kMachineOperation.Return)
						overwritten.Clear();
				}
				if (overwritten.Count == 0 || entries.TryGetValue(id, out var old) && old.SetEquals(overwritten))
					continue;
				entries[id] = overwritten;
				foreach (int parent in block.Predecessors)
					if (queued.Add(parent)) pending.Enqueue(parent);
			}
			if (dead.Count == 0) return false;
			foreach (var block in function.Blocks)
				statistics.StoresRemoved += block.Instructions.RemoveAll(op => dead.Contains(op.Id));
			return true;
		}

		bool FullWidthHome(M68kMachineInstruction op, M68kMemoryObject location)
		{
			var homes = location.Kind == M68kMemoryObjectKind.FrameSlot ? function.LocalHomes : function.ArgumentHomes;
			return op.ArgumentIndex is int index && homes.TryGetValue(index, out var home) &&
				!home.HasGcReferences && location.Offset >= 0 && location.Offset <= home.Size - 4 &&
				(location.Size == 4 || location.Size == 0 && home.Size == 4);
		}

		bool Integer(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			  IsGcReference: false, PrecoloredRegister: null };
	}

	private static bool IsLoopBarrier(M68kMachineInstruction op) =>
		IsBarrier(op) || op.LogicalCall != null || op.RequiresLiveCallerFrame ||
		op.TransportsManagedByrefOwner || !op.Clobbers.IsEmpty ||
		op.ProducesConditionCodes || op.ConsumesConditionCodes ||
		op.Operation is M68kMachineOperation.LocalStore or M68kMachineOperation.ArgumentStore &&
			op.Uses.Length != 1 ||
		!op.ExactMemoryAccesses.IsDefaultOrEmpty &&
			!TryGetExactFrameRead(op, out _) && !TryGetExactFrameWrite(op, out _);

	private static bool TryGetExactFrameRead(
		M68kMachineInstruction instruction,
		out M68kMemoryObject location)
	{
		if (instruction.ArgumentIndex is { } index &&
			instruction.Operation is M68kMachineOperation.LocalLoad or
				M68kMachineOperation.ArgumentLoad)
		{
			location = new M68kMemoryObject(
				instruction.Operation == M68kMachineOperation.LocalLoad
					? M68kMemoryObjectKind.FrameSlot
					: M68kMemoryObjectKind.ArgumentHome,
				index.ToString(System.Globalization.CultureInfo.InvariantCulture),
				Offset: instruction.MemoryOffset, Size: instruction.MemorySize);
			return true;
		}
		location = default;
		return false;
	}

	private static bool TryGetExactFrameWrite(
		M68kMachineInstruction instruction,
		out M68kMemoryObject location)
	{
		if (instruction.ArgumentIndex is { } index &&
			instruction.Operation is M68kMachineOperation.LocalStore or
				M68kMachineOperation.ArgumentStore)
		{
			location = new M68kMemoryObject(
				instruction.Operation == M68kMachineOperation.LocalStore
					? M68kMemoryObjectKind.FrameSlot
					: M68kMemoryObjectKind.ArgumentHome,
				index.ToString(System.Globalization.CultureInfo.InvariantCulture),
				Offset: instruction.MemoryOffset, Size: instruction.MemorySize);
			return true;
		}
		location = default;
		return false;
	}

	private static bool TryGetEscapedFrameObject(
		M68kMachineInstruction instruction,
		out M68kMemoryObject location)
	{
		if (instruction.ArgumentIndex is { } index &&
			instruction.Operation is M68kMachineOperation.LocalAddress or
				M68kMachineOperation.ArgumentAddress)
		{
			location = new M68kMemoryObject(
				instruction.Operation == M68kMachineOperation.LocalAddress
					? M68kMemoryObjectKind.FrameSlot
					: M68kMemoryObjectKind.ArgumentHome,
				index.ToString(System.Globalization.CultureInfo.InvariantCulture));
			return true;
		}
		location = default;
		return false;
	}

	private static bool CanForward(
		M68kMachineFunction function,
		M68kMachineInstruction load,
		int storedValue)
	{
		if (load.Definitions is not [var loadedValue] ||
			!function.Values.TryGetValue(storedValue, out var source) ||
			!function.Values.TryGetValue(loadedValue, out var destination))
		{
			return false;
		}
		return source.Kind == destination.Kind &&
			source.Width == destination.Width &&
			(load.MemorySize == 0 || load.MemorySize == (int)destination.Width) &&
			source.IsGcReference == destination.IsGcReference;
	}

	private static bool IsBarrier(M68kMachineInstruction instruction) =>
		instruction.IsSafepoint || instruction.MayThrow ||
		(instruction.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 ||
		instruction.Operation == M68kMachineOperation.Call ||
		(instruction.MemoryEffect & M68kMachineMemoryEffect.Write) != 0 &&
			!TryGetExactFrameWrite(instruction, out _);
}
