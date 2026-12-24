/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed record M68kSpillSlot(
	int Index,
	int Offset,
	int Size,
	bool IsGcRoot);

internal sealed record M68kSpillLayout(
	IReadOnlyDictionary<int, M68kSpillSlot> Slots,
	IReadOnlySet<int> RematerializedValues,
	int FrameBytes);

internal static class M68kSpillSlotAllocator
{
	public static M68kSpillLayout Allocate(
		M68kMachineFunction function,
		M68kInterferenceGraph interference,
		IReadOnlySet<int> spilledValues,
		int baseOffset = 0,
		int baseSlotIndex = 0,
		M68kInstructionLiveness? liveness = null)
	{
		var assigned = new Dictionary<int, M68kSpillSlot>();
		var rematerialized = FindDerivedValues(function, spilledValues, liveness);
		var slots = new List<(M68kSpillSlot Slot, List<int> Values)>();
		var nextOffset = baseOffset;
		var phiPartners = FindSpilledPhiPartners(function, spilledValues);
		var webs = FindPhiWebs(spilledValues, phiPartners);
		foreach (var value in OrderByPhiWebs(function, spilledValues, webs))
		{
			if (value.IsRematerializable || rematerialized.Contains(value.Id))
			{
				rematerialized.Add(value.Id);
				continue;
			}

			var size = (int)value.Width;
			bool Fits((M68kSpillSlot Slot, List<int> Values) candidate) =>
				candidate.Slot.Size == size &&
				candidate.Slot.IsGcRoot == value.IsGcReference &&
				candidate.Values.All(other =>
					!interference.Neighbors(value.Id).Contains(other));
			// Prefer a slot that already holds a phi partner (a phi definition
			// and its inputs are versions of one IL local), then one holding any
			// member of the same phi web. Sharing a slot lets the rewriter drop
			// the slot-to-slot copy the phi would otherwise need on every edge.
			var reusable = default((M68kSpillSlot Slot, List<int> Values));
			if (phiPartners.TryGetValue(value.Id, out var partners))
			{
				reusable = partners
					.Where(assigned.ContainsKey)
					.Select(partner => slots.First(candidate =>
						candidate.Slot.Index == assigned[partner].Index))
					.FirstOrDefault(Fits);
			}
			if (reusable.Slot is null && webs.TryGetValue(value.Id, out var web))
			{
				reusable = slots.FirstOrDefault(candidate =>
					candidate.Values.Any(other =>
						webs.TryGetValue(other, out var otherWeb) && otherWeb == web) &&
					Fits(candidate));
			}
			if (reusable.Slot is null)
				reusable = slots.FirstOrDefault(Fits);
			if (reusable.Slot is not null && reusable.Values is not null)
			{
				reusable.Values.Add(value.Id);
				assigned.Add(value.Id, reusable.Slot);
				continue;
			}

			nextOffset = Align(nextOffset, Math.Min(size, 4));
			var slot = new M68kSpillSlot(
				checked(baseSlotIndex + slots.Count),
				nextOffset,
				size,
				value.IsGcReference);
			nextOffset = checked(nextOffset + size);
			slots.Add((slot, [value.Id]));
			assigned.Add(value.Id, slot);
		}
		return new M68kSpillLayout(
			assigned,
			rematerialized,
			Align(nextOffset, 4));
	}

	// Only rebuild short expressions whose inputs already occupy registers
	// at every use. Moving work into a loop or lengthening an input's live
	// range could cost more than the spill we are trying to avoid.
	private static HashSet<int> FindDerivedValues(M68kMachineFunction function,
		IReadOnlySet<int> spilled, M68kInstructionLiveness? liveness)
	{
		var selected = new HashSet<int>();
		if (liveness == null || function.HasExceptionHandlers) return selected;
		var uses = new Dictionary<int, List<(int Block, int Instruction)>>();
		var phiInputs = new HashSet<int>();
		foreach (var block in function.Blocks)
		{
			foreach (var phi in block.Phis) phiInputs.UnionWith(phi.Inputs.Values);
			foreach (var op in block.Instructions)
			foreach (int input in op.Uses)
			{
				if (!spilled.Contains(input)) continue;
				if (!uses.TryGetValue(input, out var sites)) uses[input] = sites = [];
				sites.Add((block.Id, op.Id));
			}
		}

		bool Scalar(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			  IsGcReference: false, IsSpillTemporary: false, PrecoloredRegister: null };
		foreach (var block in function.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op.Definitions is not [var id] || !uses.TryGetValue(id, out var sites) ||
				sites.Count > 2 || sites.Count == 2 && (sites[0] == sites[1] ||
					op.Operation == M68kMachineOperation.Shift) || phiInputs.Contains(id) || !Scalar(id) ||
				!IsCheapExpression(op) || op.Uses.Any(input => spilled.Contains(input) || !Scalar(input))) continue;
			if (sites.All(site => site.Block == block.Id &&
				liveness.LiveBefore.TryGetValue(site.Instruction, out var live) && op.Uses.All(live.Contains)))
				selected.Add(id);
		}
		return selected;
	}

	internal static bool IsCheapExpression(M68kMachineInstruction op) =>
		!op.MayThrow && !op.IsSafepoint && op.LogicalCall == null && op.Clobbers.IsEmpty &&
		op.MemoryEffect == M68kMachineMemoryEffect.None && op.ExactMemoryAccesses.IsDefaultOrEmpty &&
		!op.ProducesConditionCodes && !op.ConsumesConditionCodes && !op.RequiresLiveCallerFrame &&
		!op.TransportsManagedByrefOwner && op.Operation switch
		{
			M68kMachineOperation.Shift => op.Uses.Length == 1 && op.Immediate is >= 1 and <= 8 &&
				op.SourceInstruction is { OpCode: var shift } &&
				(shift == OpCodes.Shl || shift == OpCodes.Shr || shift == OpCodes.Shr_Un),
			M68kMachineOperation.Negate or M68kMachineOperation.Not =>
				op.Uses.Length == 1 && op.Immediate == null,
			M68kMachineOperation.Add or M68kMachineOperation.Subtract or M68kMachineOperation.And or
				M68kMachineOperation.Or or M68kMachineOperation.Xor =>
				op.Uses.Length == 2 && op.Immediate == null &&
				(op.SourceInstruction is not { OpCode: var code } ||
					code != OpCodes.Add_Ovf && code != OpCodes.Add_Ovf_Un &&
					code != OpCodes.Sub_Ovf && code != OpCodes.Sub_Ovf_Un),
			_ => false
		};

	/// <summary>Maps each spilled value joined to others through phis to its web's root.</summary>
	private static Dictionary<int, int> FindPhiWebs(
		IReadOnlySet<int> spilledValues,
		IReadOnlyDictionary<int, List<int>> phiPartners)
	{
		var parent = spilledValues.ToDictionary(static value => value, static value => value);
		int Find(int value)
		{
			while (parent[value] != value)
				value = parent[value] = parent[parent[value]];
			return value;
		}
		foreach (var (value, partners) in phiPartners)
		{
			foreach (var partner in partners)
			{
				var left = Find(value);
				var right = Find(partner);
				if (left != right) parent[Math.Max(left, right)] = Math.Min(left, right);
			}
		}
		return phiPartners.Keys.ToDictionary(static value => value, Find);
	}

	private static IEnumerable<M68kMachineValue> OrderByPhiWebs(
		M68kMachineFunction function,
		IReadOnlySet<int> spilledValues,
		IReadOnlyDictionary<int, int> webs)
	{
		var ordered = spilledValues
			.Select(value => function.Values[value])
			.OrderByDescending(static value => value.IsGcReference)
			.ThenByDescending(static value => (int)value.Width)
			.ThenByDescending(static value => value.SpillWeight)
			.ThenBy(static value => value.Id)
			.ToList();
		// Keep each phi web together, in the order of its first member, so its
		// values are placed back to back and can find each other's slots.
		int Group(int value) => webs.TryGetValue(value, out var web) ? web : value;
		var rank = new Dictionary<int, int>();
		for (var index = 0; index < ordered.Count; index++)
			rank.TryAdd(Group(ordered[index].Id), index);
		return ordered
			.Select((value, index) => (value, index))
			.OrderBy(item => rank[Group(item.value.Id)])
			.ThenBy(static item => item.index)
			.Select(static item => item.value);
	}

	private static Dictionary<int, List<int>> FindSpilledPhiPartners(
		M68kMachineFunction function,
		IReadOnlySet<int> spilledValues)
	{
		var partners = new Dictionary<int, List<int>>();
		void Add(int left, int right)
		{
			if (!partners.TryGetValue(left, out var list))
				partners.Add(left, list = []);
			if (!list.Contains(right)) list.Add(right);
		}
		foreach (var phi in function.Blocks.SelectMany(static block => block.Phis))
		{
			if (!spilledValues.Contains(phi.Definition) ||
				function.Values[phi.Definition].IsRematerializable)
				continue;
			foreach (var input in phi.Inputs.Values)
			{
				if (input == phi.Definition || !spilledValues.Contains(input) ||
					function.Values[input].IsRematerializable)
					continue;
				Add(phi.Definition, input);
				Add(input, phi.Definition);
			}
		}
		return partners;
	}

	public static void Verify(
		M68kMachineFunction function,
		M68kInterferenceGraph interference,
		IReadOnlySet<int> spilledValues,
		M68kSpillLayout layout)
	{
		foreach (var valueId in spilledValues)
		{
			if (!layout.Slots.ContainsKey(valueId) &&
				!layout.RematerializedValues.Contains(valueId))
			{
				throw new InvalidOperationException(
					$"Spilled value v{valueId} has no slot or rematerialization.");
			}
		}
		foreach (var (valueId, slot) in layout.Slots)
		{
			var value = function.Values[valueId];
			if (slot.Size != (int)value.Width ||
				slot.IsGcRoot != value.IsGcReference ||
				slot.Offset < 0 ||
				slot.Offset + slot.Size > layout.FrameBytes)
			{
				throw new InvalidOperationException(
					$"Spill slot {slot.Index} is invalid for v{valueId}.");
			}
			foreach (var neighbor in interference.Neighbors(valueId))
			{
				if (layout.Slots.TryGetValue(neighbor, out var other) &&
					other.Index == slot.Index)
				{
					throw new InvalidOperationException(
						$"Interfering values v{valueId} and v{neighbor} share spill slot {slot.Index}.");
				}
			}
		}
	}

	private static int Align(int value, int alignment) =>
		checked((value + alignment - 1) & -alignment);
}

internal static class M68kSpillRewriter
{
	public static void Rewrite(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		M68kInstructionLiveness? liveness = null)
	{
		var spilled = layout.Slots.Keys
			.Concat(layout.RematerializedValues)
			.ToHashSet();
		if (spilled.Count == 0)
		{
			return;
		}

		var definitions = FindInstructionDefinitions(function);
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var edgeInserter = new EdgeInserter(function);
		var phiInputClears = RewritePhiInputs(
			function,
			layout,
			spilled,
			definitions,
			blockLiveness,
			edgeInserter);
		var phiStores = RewritePhiDefinitions(function, layout, spilled, edgeInserter);
		InsertPhiInputClears(function, layout, phiInputClears, phiStores);
		RewriteInstructions(function, layout, spilled, definitions, liveness);
		foreach (var slot in layout.Slots.Values.Where(static slot => slot.IsGcRoot))
		{
			function.GcSpillSlots.Add(slot.Index);
		}

		var lingering = function.Blocks
			.SelectMany(static block =>
				block.Phis.SelectMany(static phi =>
					phi.Inputs.Values.Append(phi.Definition))
				.Concat(block.Instructions.SelectMany(static instruction =>
					instruction.Uses.Concat(instruction.Definitions))))
			.FirstOrDefault(spilled.Contains, -1);
		if (lingering >= 0)
		{
			throw new InvalidOperationException(
				$"Spill rewrite left v{lingering} in '{function.DisplayName}'.");
		}
		foreach (var value in spilled)
		{
			function.Values.Remove(value);
		}
		M68kMachineIrVerifier.Verify(function);
	}

	private static Dictionary<int, M68kMachineInstruction>
		FindInstructionDefinitions(M68kMachineFunction function)
	{
		var result = new Dictionary<int, M68kMachineInstruction>();
		foreach (var instruction in function.Blocks
			.SelectMany(static block => block.Instructions))
		{
			foreach (var definition in instruction.Definitions)
			{
				result.Add(definition, instruction);
			}
		}
		return result;
	}

	private static HashSet<(int BlockId, int Value)> RewritePhiInputs(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IReadOnlySet<int> spilled,
		IReadOnlyDictionary<int, M68kMachineInstruction> definitions,
		M68kLivenessInfo blockLiveness,
		EdgeInserter edgeInserter)
	{
		var clears = new HashSet<(int BlockId, int Value)>();
		foreach (var block in function.Blocks.ToArray())
		{
			for (var phiIndex = 0; phiIndex < block.Phis.Count; phiIndex++)
			{
				var phi = block.Phis[phiIndex];
				foreach (var input in phi.Inputs.ToArray())
				{
					if (!spilled.Contains(input.Value))
					{
						continue;
					}
					if (SharesSlot(layout, phi.Definition, input.Value))
					{
						// Same slot as the phi: the value is already in place on this
						// edge. RewritePhiDefinitions drops the matching store.
						continue;
					}
					var edgeBlock = edgeInserter.GetInsertionBlock(
						input.Key,
						block.Id);
					var replacement = CreateReloadOrRematerialization(
						function,
						layout,
						definitions,
						input.Value,
						block.StartIlOffset,
						edgeBlock,
						InsertBeforeTerminator(edgeBlock));
					phi = block.Phis[phiIndex];
					var inputs = phi.Inputs.ToDictionary(
						static item => item.Key,
						static item => item.Value);
					var currentPredecessor = block.Predecessors.Contains(input.Key)
						? input.Key
						: edgeBlock.Id;
					inputs[currentPredecessor] = replacement;
					phi = phi with { Inputs = inputs };
					block.Phis[phiIndex] = phi;
					if (function.Values[input.Value].IsGcReference &&
						layout.Slots.ContainsKey(input.Value) &&
						!blockLiveness.LiveIn[block.Id].Contains(input.Value))
					{
						clears.Add((edgeBlock.Id, input.Value));
					}
				}
			}
		}
		return clears;
	}

	private static HashSet<(int BlockId, int Slot)> RewritePhiDefinitions(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IReadOnlySet<int> spilled,
		EdgeInserter edgeInserter)
	{
		var stores = new HashSet<(int BlockId, int Slot)>();
		foreach (var block in function.Blocks.ToArray())
		{
			for (var phiIndex = block.Phis.Count - 1; phiIndex >= 0; phiIndex--)
			{
				var phi = block.Phis[phiIndex];
				if (!spilled.Contains(phi.Definition))
				{
					continue;
				}
				if (!layout.Slots.TryGetValue(phi.Definition, out var slot))
				{
					throw new InvalidOperationException(
						$"Phi v{phi.Definition} cannot be rematerialized.");
				}
				foreach (var input in phi.Inputs)
				{
					if (SharesSlot(layout, phi.Definition, input.Value))
					{
						continue;
					}
					var edgeBlock = edgeInserter.GetInsertionBlock(
						input.Key,
						block.Id);
					var storedValue = NormalizePhiInput(function, phi.Definition, input.Value,
						block.StartIlOffset, edgeBlock);
					stores.Add((edgeBlock.Id, slot.Index));
					edgeBlock.Instructions.Insert(
						InsertBeforeTerminator(edgeBlock),
						CreateStore(
							function,
							block.StartIlOffset,
							storedValue,
							slot.Index));
				}
				block.Phis.RemoveAt(phiIndex);
			}
		}
		return stores;
	}

	private static int NormalizePhiInput(
		M68kMachineFunction function, int definition, int input, int ilOffset, M68kMachineBlock edgeBlock)
	{
		var destination = function.Values[definition];
		var source = function.Values[input];
		if (source.Width == destination.Width) return input;
		if (source.Width == M68kMachineValueWidth.LongPair ||
			destination.Width == M68kMachineValueWidth.LongPair ||
			source.IsGcReference || destination.IsGcReference)
			throw new InvalidOperationException(
				$"Phi v{definition} cannot join {source.Width} into {destination.Width} spill storage.");
		// A spill slot is read using the phi's width. On a big-endian target a
		// byte store into a longword slot changes its most significant byte,
		// leaving the low byte from a previous incoming edge. Extend or truncate
		// before the store so every edge writes the complete destination width.
		var widening = source.Width < destination.Width;
		var kind = widening ? source.Kind : destination.Kind;
		var op = kind switch
		{
			CilStackValueKind.SignedByte => OpCodes.Conv_I1,
			CilStackValueKind.SignedWord => OpCodes.Conv_I2,
			CilStackValueKind.UnsignedWord => OpCodes.Conv_U2,
			CilStackValueKind.BooleanByte or CilStackValueKind.UnsignedByte => OpCodes.Conv_U1,
			_ => throw new InvalidOperationException(
					$"Phi v{definition} cannot convert {source.Kind} to {destination.Kind} spill storage.")
		};
		var normalized = function.CreateValue(
			destination.Kind, destination.Width, M68kRegisterSet.Data,
			isSpillTemporary: true);
		edgeBlock.Instructions.Insert(
			InsertBeforeTerminator(edgeBlock),
			function.CreateInstruction(M68kMachineOperation.Convert, ilOffset,
				uses: [input], definitions: [normalized.Id],
				sourceInstruction: new CilInstruction(ilOffset, op, null, ilOffset)));
		return normalized.Id;
	}

	private static void RewriteInstructions(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IReadOnlySet<int> spilled,
		IReadOnlyDictionary<int, M68kMachineInstruction> definitions,
		M68kInstructionLiveness? liveness)
	{
		foreach (var block in function.Blocks.ToArray())
		{
			var rewritten = new List<M68kMachineInstruction>();
			// Give a spilled scalar separate register live ranges on either
			// side of a pressure peak. Keep at most one segment open, and
			// leave space for two-address results and fixed-register staging.
			int resident = -1, registerValue = -1, remaining = 0;
			foreach (var original in block.Instructions)
			{
				bool arithmetic = original.Operation is (M68kMachineOperation.Add or
					M68kMachineOperation.Subtract or M68kMachineOperation.And or
					M68kMachineOperation.Or or M68kMachineOperation.Xor) &&
					original.MemoryEffect == M68kMachineMemoryEffect.None &&
					original.ExactMemoryAccesses.IsDefaultOrEmpty &&
					original.Clobbers.IsEmpty && !original.IsSafepoint && !original.MayThrow &&
					original.LogicalCall == null && !original.RequiresLiveCallerFrame;
				bool lowPressure = arithmetic && liveness != null &&
					liveness.LiveBefore.TryGetValue(original.Id, out var live) &&
					live.Count <= 5 && live.All(id => function.Values[id].Width != M68kMachineValueWidth.LongPair);
				// The defining temporary is still available immediately after
				// its store. Reuse it even at peak pressure for the next use.
				bool adjacent = remaining == 0 && arithmetic && original.Uses.Contains(resident);
				if (!adjacent && (!lowPressure || remaining <= 0)) resident = -1;
				remaining--;
				if (IsCopyWithinOneSpillSlot(function, layout, original))
				{
					// The source already occupies the destination's slot.  Keeping
					// this SSA copy would reload it and store the same bytes back,
					// sometimes even emitting MOVE.L (A7),(A7) on an edge.
					// A GC root remains in that slot for the destination's lifetime.
					continue;
				}
				if (original is
					{
						Operation: M68kMachineOperation.Copy,
						Uses: [var source],
						Definitions: [var target],
						MemoryEffect: M68kMachineMemoryEffect.None,
						MayThrow: false,
						IsSafepoint: false,
						ProducesConditionCodes: false,
						ConsumesConditionCodes: false
					} &&
					original.Clobbers.IsEmpty &&
					layout.Slots.TryGetValue(source, out var addressSlot) &&
					function.Values[source] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false } &&
					function.Values[target] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, PrecoloredRegister: >= M68kRegister.A0 and <= M68kRegister.A6, IsGcReference: false } &&
					!spilled.Contains(target))
				{
					// MOVEA.L can load the fixed address argument straight from its
					// spill slot. No data-register temporary is needed for the copy.
					rewritten.Add(function.CreateInstruction(M68kMachineOperation.SpillLoad,
						original.IlOffset, definitions: [target], memoryEffect: M68kMachineMemoryEffect.Read,
						spillSlotIndex: addressSlot.Index));
					continue;
				}
				var instruction = original;
				var uses = instruction.Uses.ToArray();
				var deadGcSpills = uses
					.Where(value =>
						spilled.Contains(value) &&
						function.Values[value].IsGcReference &&
						layout.Slots.ContainsKey(value) &&
						(liveness is null ||
						 !liveness.LiveAfter[original.Id].Contains(value)))
					.Distinct()
					.ToArray();
				for (var index = 0; index < uses.Length; index++)
				{
					if (!spilled.Contains(uses[index]))
					{
						continue;
					}
					int value = uses[index];
					if (value == resident)
					{
						uses[index] = registerValue;
						continue;
					}
					uses[index] = CreateReloadOrRematerialization(
						function, layout, definitions, value, instruction.IlOffset, rewritten);
					if (lowPressure && layout.Slots.ContainsKey(value) &&
						function.Values[value] is { Kind: CilStackValueKind.Int32,
							Width: M68kMachineValueWidth.Long, IsGcReference: false,
							PrecoloredRegister: null, AllowedRegisters: var allowed } &&
						allowed == M68kRegisterSet.Data)
					{
						resident = value;
						registerValue = uses[index];
						remaining = 6;
					}
				}

				var stores = new List<M68kMachineInstruction>();
				var keptDefinitions = new List<int>();
				var removable = instruction.Definitions.Length != 0;
				foreach (var definition in instruction.Definitions)
				{
					if (!spilled.Contains(definition))
					{
						keptDefinitions.Add(definition);
						removable = false;
						continue;
					}
					if (layout.RematerializedValues.Contains(definition))
					{
						continue;
					}
					var temporary = CloneValue(function, definition);
					if (instruction.Operation == M68kMachineOperation.Argument &&
						function.Values[temporary].Width == M68kMachineValueWidth.Long)
					{
						// This rewritten value is consumed only by the adjacent longword
						// SpillStore. MOVE.L supports An sources, so do not exhaust D0-D7
						// while the prologue materializes many spilled scalar arguments.
						function.Values[temporary] = function.Values[temporary] with
						{
							AllowedRegisters = M68kRegisterSet.DataOrAddress
						};
					}
					keptDefinitions.Add(temporary);
					stores.Add(CreateStore(
						function,
						instruction.IlOffset,
						temporary,
						layout.Slots[definition].Index));
					removable = false;
				}

				if (removable && (instruction.Operation is M68kMachineOperation.Constant or
					M68kMachineOperation.Address || M68kSpillSlotAllocator.IsCheapExpression(instruction)))
				{
					continue;
				}
				instruction = instruction with
				{
					Uses = uses.ToImmutableArray(),
					Definitions = keptDefinitions.ToImmutableArray()
				};
				rewritten.Add(instruction);
				rewritten.AddRange(stores);
				if (stores is [var store] && original.Definitions is [var result] &&
					(arithmetic || original.Operation == M68kMachineOperation.Copy) &&
					function.Values[result] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
						IsGcReference: false, PrecoloredRegister: null, AllowedRegisters: var registers } &&
					registers == M68kRegisterSet.Data)
				{
					resident = result;
					registerValue = store.Uses[0];
					remaining = 0;
				}
				foreach (var value in deadGcSpills)
				{
					var slot = layout.Slots[value].Index;
					if (liveness is not null && liveness.LiveAfter[original.Id].Any(live =>
						layout.Slots.TryGetValue(live, out var liveSlot) && liveSlot.Index == slot))
						continue;
					// A copy may transfer a dying source into a new value sharing
					// its spill slot. The store already replaced the old root.
					if (stores.Any(store => store.SpillSlotIndex == slot) ||
						instruction.Operation == M68kMachineOperation.SpillStore && instruction.SpillSlotIndex == slot)
						continue;
					rewritten.Add(CreateClear(
						function,
						instruction.IlOffset,
						layout.Slots[value].Index,
						M68kMachineOperation.SpillClear));
				}
			}
			block.Instructions.Clear();
			block.Instructions.AddRange(rewritten);
		}
	}

	private static bool IsCopyWithinOneSpillSlot(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		M68kMachineInstruction instruction)
	{
		if (!function.OptimizeRegisterCopies || instruction is not
			{
				Operation: M68kMachineOperation.Copy,
				Uses: [var source],
				Definitions: [var destination],
				MemoryEffect: M68kMachineMemoryEffect.None,
				MayThrow: false,
				IsSafepoint: false,
				ProducesConditionCodes: false,
				ConsumesConditionCodes: false
			} ||
			!instruction.Clobbers.IsEmpty ||
			instruction.TransportsManagedByrefOwner ||
			instruction.RequiresLiveCallerFrame ||
			instruction.ManagedByrefProjection != M68kManagedByrefProjection.None ||
			instruction.BorrowsSpanOwnerFromCaller ||
			!instruction.ExactMemoryAccesses.IsDefaultOrEmpty ||
			instruction.LogicalCall is not null ||
			!layout.Slots.TryGetValue(source, out var sourceSlot) ||
			!layout.Slots.TryGetValue(destination, out var destinationSlot) ||
			sourceSlot.Index != destinationSlot.Index)
		{
			return false;
		}
		var sourceValue = function.Values[source];
		var destinationValue = function.Values[destination];
		return sourceValue.Kind == CilStackValueKind.Int32 &&
			destinationValue.Kind == CilStackValueKind.Int32 &&
			!sourceValue.IsGcReference &&
			!destinationValue.IsGcReference &&
			!function.ManagedByrefTypes.ContainsKey(source) &&
			!function.ManagedByrefTypes.ContainsKey(destination) &&
			sourceValue.Width == destinationValue.Width &&
			sourceValue.Width == M68kMachineValueWidth.Long;
	}

	private static void InsertPhiInputClears(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IEnumerable<(int BlockId, int Value)> clears,
		IReadOnlySet<(int BlockId, int Slot)> phiStores)
	{
		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		foreach (var group in clears.GroupBy(static item => item.BlockId))
		{
			var block = blocks[group.Key];
			var insertionIndex = InsertBeforeTerminator(block);
			foreach (var item in group)
			{
				// Parallel phi stores can reuse the source's slot for a live
				// destination. Clearing it here would erase that destination.
				if (phiStores.Contains((block.Id, layout.Slots[item.Value].Index)))
					continue;
				block.Instructions.Insert(
					insertionIndex++,
					CreateClear(
						function,
						block.StartIlOffset,
						layout.Slots[item.Value].Index,
						M68kMachineOperation.SpillClear));
			}
		}
	}

	private static int CreateReloadOrRematerialization(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IReadOnlyDictionary<int, M68kMachineInstruction> definitions,
		int value,
		int ilOffset,
		M68kMachineBlock block,
		int insertionIndex)
	{
		var instructions = new List<M68kMachineInstruction>();
		var replacement = CreateReloadOrRematerialization(
			function,
			layout,
			definitions,
			value,
			ilOffset,
			instructions);
		block.Instructions.InsertRange(insertionIndex, instructions);
		return replacement;
	}

	private static int CreateReloadOrRematerialization(
		M68kMachineFunction function,
		M68kSpillLayout layout,
		IReadOnlyDictionary<int, M68kMachineInstruction> definitions,
		int value,
		int ilOffset,
		List<M68kMachineInstruction> instructions)
	{
		var temporary = CloneValue(function, value);
		if (layout.Slots.TryGetValue(value, out var slot))
		{
			instructions.Add(function.CreateInstruction(
				M68kMachineOperation.SpillLoad,
				ilOffset,
				definitions: [temporary],
				memoryEffect: M68kMachineMemoryEffect.Read,
				spillSlotIndex: slot.Index));
			return temporary;
		}

		if (!definitions.TryGetValue(value, out var definition) ||
			!M68kSpillSlotAllocator.IsCheapExpression(definition) &&
			(definition.Operation is not (M68kMachineOperation.Constant or M68kMachineOperation.Address) ||
			 definition.Uses.Length != 0))
		{
			throw new InvalidOperationException(
				$"Cannot rematerialize v{value} in '{function.DisplayName}'.");
		}
		var fresh = function.CreateInstruction(definition.Operation, ilOffset, definitions: [temporary]);
		instructions.Add(definition with { Id = fresh.Id, IlOffset = ilOffset, Definitions = fresh.Definitions });
		return temporary;
	}

	private static int CloneValue(
		M68kMachineFunction function,
		int valueId)
	{
		var value = function.Values[valueId];
		return function.CreateValue(
			value.Kind,
			value.Width,
			value.AllowedRegisters,
			isGcReference: value.IsGcReference,
			spillWeight: value.SpillWeight,
			isSpillTemporary: true).Id;
	}

	private static M68kMachineInstruction CreateStore(
		M68kMachineFunction function,
		int ilOffset,
		int value,
		int slot) =>
		function.CreateInstruction(
			M68kMachineOperation.SpillStore,
			ilOffset,
			uses: [value],
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: slot);

	private static M68kMachineInstruction CreateClear(
		M68kMachineFunction function,
		int ilOffset,
		int slot,
		M68kMachineOperation operation) =>
		function.CreateInstruction(
			operation,
			ilOffset,
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: slot);

	private static bool SharesSlot(M68kSpillLayout layout, int definition, int input) =>
		input != definition &&
		layout.Slots.TryGetValue(definition, out var definitionSlot) &&
		layout.Slots.TryGetValue(input, out var inputSlot) &&
		definitionSlot.Index == inputSlot.Index;

	private static int InsertBeforeTerminator(M68kMachineBlock block) =>
		block.Instructions.Count != 0 &&
		block.Instructions[^1].Operation is
			M68kMachineOperation.Branch or
			M68kMachineOperation.ConditionalBranch or
			M68kMachineOperation.Switch or
			M68kMachineOperation.Return or
			M68kMachineOperation.Throw
				? block.Instructions.Count - 1
				: block.Instructions.Count;

	private sealed class EdgeInserter
	{
		private readonly M68kMachineFunction _function;
		private readonly Dictionary<(int From, int To), M68kMachineBlock> _edges =
			new();
		private int _nextBlockId;

		public EdgeInserter(M68kMachineFunction function)
		{
			_function = function;
			_nextBlockId = function.Blocks.Max(static block => block.Id) + 1;
		}

		public M68kMachineBlock GetInsertionBlock(int fromId, int toId)
		{
			if (_edges.TryGetValue((fromId, toId), out var prior))
			{
				return prior;
			}
			var blocks = _function.Blocks.ToDictionary(static block => block.Id);
			var from = blocks[fromId];
			var to = blocks[toId];
			if (from.Successors.Count == 1)
			{
				_edges.Add((fromId, toId), from);
				return from;
			}

			var split = new M68kMachineBlock(_nextBlockId++, to.StartIlOffset);
			split.Predecessors.Add(fromId);
			split.Successors.Add(toId);
			split.Instructions.Add(_function.CreateInstruction(
				M68kMachineOperation.Branch,
				to.StartIlOffset));
			from.Successors[from.Successors.IndexOf(toId)] = split.Id;
			to.Predecessors[to.Predecessors.IndexOf(fromId)] = split.Id;
			for (var index = 0; index < to.Phis.Count; index++)
			{
				var phi = to.Phis[index];
				var inputs = phi.Inputs.ToDictionary(
					static item => item.Key,
					static item => item.Value);
				var input = inputs[fromId];
				inputs.Remove(fromId);
				inputs.Add(split.Id, input);
				to.Phis[index] = phi with { Inputs = inputs };
			}
			_function.Blocks.Add(split);
			_edges.Add((fromId, toId), split);
			_edges.Add((split.Id, toId), split);
			return split;
		}
	}
}

internal static class M68kCriticalEdgeSplitter
{
	public static void SplitPhiEdges(M68kMachineFunction function)
	{
		var nextBlockId = function.Blocks.Max(static block => block.Id) + 1;
		foreach (var target in function.Blocks
			.Where(static block => block.Phis.Count != 0)
			.ToArray())
		{
			foreach (var predecessorId in target.Predecessors.ToArray())
			{
				var predecessor = function.Blocks.Single(
					block => block.Id == predecessorId);
				if (predecessor.Successors.Count <= 1)
				{
					continue;
				}
				var split = new M68kMachineBlock(
					nextBlockId++,
					target.StartIlOffset);
				split.Predecessors.Add(predecessor.Id);
				split.Successors.Add(target.Id);
				split.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.Branch,
					target.StartIlOffset));
				predecessor.Successors[
					predecessor.Successors.IndexOf(target.Id)] = split.Id;
				target.Predecessors[
					target.Predecessors.IndexOf(predecessor.Id)] = split.Id;
				for (var index = 0; index < target.Phis.Count; index++)
				{
					var phi = target.Phis[index];
					var inputs = phi.Inputs.ToDictionary(
						static item => item.Key,
						static item => item.Value);
					var value = inputs[predecessor.Id];
					inputs.Remove(predecessor.Id);
					inputs.Add(split.Id, value);
					target.Phis[index] = phi with { Inputs = inputs };
				}
				function.Blocks.Add(split);
			}
		}
		M68kMachineIrVerifier.Verify(function);
	}
}

internal enum M68kStorageKind
{
	Register,
	SpillSlot,
	Temporary
}

internal readonly record struct M68kStorageLocation(
	M68kStorageKind Kind,
	int Index)
{
	public static M68kStorageLocation Register(M68kRegister register) =>
		new(M68kStorageKind.Register, (int)register);

	public static M68kStorageLocation Spill(int slot) =>
		new(M68kStorageKind.SpillSlot, slot);

	public static M68kStorageLocation Temporary(int index = 0) =>
		new(M68kStorageKind.Temporary, index);
}

internal readonly record struct M68kParallelCopy(
	M68kStorageLocation Destination,
	M68kStorageLocation Source,
	bool Exchange = false)
{
	internal ushort ExchangeOpcode()
	{
		int x = Destination.Index, y = Source.Index;
		if (!Exchange || Destination.Kind != M68kStorageKind.Register || Source.Kind != M68kStorageKind.Register ||
			(uint)x > (int)M68kRegister.A6 || (uint)y > (int)M68kRegister.A6)
			throw new InvalidOperationException("EXG requires two general registers.");
		if (x >= 8 && y < 8) (x, y) = (y, x);
		int opcode = x >= 8 ? 0xC148 : y >= 8 ? 0xC188 : 0xC140;
		return (ushort)(opcode | (x & 7) << 9 | (y & 7));
	}
}

internal static class M68kParallelCopyResolver
{
	public static IReadOnlyList<M68kParallelCopy> Resolve(
		IEnumerable<M68kParallelCopy> copies,
		M68kStorageLocation temporary,
		M68kCpuTarget cpu = M68kCpuTarget.M68000)
	{
		var original = copies
			.Where(static copy => copy.Destination != copy.Source)
			.ToArray();
		if (original.Select(static copy => copy.Destination).Distinct().Count() !=
			original.Length)
		{
			var duplicates = original.GroupBy(static copy => copy.Destination)
				.Where(static group => group.Count() > 1)
				.Select(group => $"{group.Key}<-[{string.Join(",", group.Select(static copy => copy.Source))}]");
			throw new InvalidOperationException(
				$"Parallel copy has more than one source for a destination: {string.Join("; ", duplicates)}.");
		}

		var remaining = original.ToList();
		var result = new List<M68kParallelCopy>();
		while (remaining.Count != 0)
		{
			var readyIndex = remaining.FindIndex(copy =>
				!remaining.Any(other => other.Source == copy.Destination));
			if (readyIndex >= 0)
			{
				result.Add(remaining[readyIndex]);
				remaining.RemoveAt(readyIndex);
				continue;
			}

			// All acyclic uses (including fan-out) have drained. Each
			// remaining destination is now also a source exactly once.
			// A <- B, B <- C, C <- A becomes EXG A,B then EXG B,C.
			var cycle = remaining[0];
			var chain = new List<M68kParallelCopy> { cycle };
			while (chain[^1].Source != cycle.Destination)
				chain.Add(remaining.First(c => c.Destination == chain[^1].Source));
			// Three EXGs cost more on the 020 than five register moves.
			// Keep the exchange plan if the alternative needs stack staging.
			bool useScratch = cpu == M68kCpuTarget.M68020 && chain.Count == 4 &&
				temporary.Kind == M68kStorageKind.Register;
			if (!useScratch && chain.Count <= 4 && chain.All(static c =>
				c.Destination.Kind == M68kStorageKind.Register &&
				(uint)c.Destination.Index <= (int)M68kRegister.A6))
			{
				foreach (var transfer in chain) remaining.Remove(transfer);
				for (int n = 0; n + 1 < chain.Count; n++)
					result.Add(chain[n] with { Exchange = true });
				continue;
			}
			if (cycle.Source == temporary ||
				cycle.Destination == temporary)
			{
				throw new InvalidOperationException(
					"Parallel-copy temporary overlaps a cycle location.");
			}
			result.Add(new M68kParallelCopy(temporary, cycle.Source));
			for (var index = 0; index < remaining.Count; index++)
			{
				if (remaining[index].Source == cycle.Source)
				{
					remaining[index] = remaining[index] with
					{
						Source = temporary
					};
				}
			}
		}
		Verify(original, result, temporary);
		return result;
	}

	private static void Verify(
		IReadOnlyList<M68kParallelCopy> original,
		IReadOnlyList<M68kParallelCopy> resolved,
		M68kStorageLocation temporary)
	{
		var locations = original
			.SelectMany(static copy => new[] { copy.Source, copy.Destination })
			.Append(temporary)
			.Distinct();
		var contents = locations.ToDictionary(
			static location => location,
			static location => location);
		foreach (var copy in resolved)
		{
			if (!contents.TryGetValue(copy.Source, out var value))
			{
				throw new InvalidOperationException(
					"Resolved parallel copy reads an unknown source location.");
			}
			if (copy.Exchange) contents[copy.Source] = contents[copy.Destination];
			contents[copy.Destination] = value;
		}
		foreach (var copy in original)
		{
			if (contents[copy.Destination] != copy.Source)
			{
				throw new InvalidOperationException(
					"Resolved parallel copy overwrites a source before its last use.");
			}
		}
	}
}

internal sealed record M68kParallelCopyPlan(
	IReadOnlyDictionary<(int From, int To), IReadOnlyList<M68kParallelCopy>>
		EdgeCopies,
	bool NeedsTemporarySlot)
{
	public IEnumerable<M68kRegister> ReferencedRegisters =>
		EdgeCopies.Values
			.SelectMany(static copies => copies)
			.SelectMany(static copy => new[] { copy.Source, copy.Destination })
			.Where(static location => location.Kind == M68kStorageKind.Register)
			.Select(static location => (M68kRegister)location.Index)
			.Distinct();
}

internal static class M68kParallelCopyPlanner
{
	public static M68kParallelCopyPlan Create(
		M68kMachineFunction function,
		M68kLivenessInfo liveness,
		M68kAllocationResult allocation,
		M68kCpuTarget cpu = M68kCpuTarget.M68000)
	{
		var result = new Dictionary<
			(int From, int To),
			IReadOnlyList<M68kParallelCopy>>();
		var needsTemporary = false;
		foreach (var target in function.Blocks
			.Where(static block => block.Phis.Count != 0))
		{
			foreach (var predecessorId in target.Predecessors)
			{
				var copies = new List<M68kParallelCopy>();
				var narrow = false;
				foreach (var phi in target.Phis)
				{
					var destination = allocation.Registers[phi.Definition];
					var source = allocation.Registers[phi.Inputs[predecessorId]];
					AddLocationCopies(copies, destination, source);
					narrow |= function.Values[phi.Definition].Width is
						M68kMachineValueWidth.Byte or
						M68kMachineValueWidth.Word;
				}
				copies = copies
					.Where(static copy => copy.Destination != copy.Source)
					.Distinct()
					.ToList();
				if (copies.Count == 0)
				{
					continue;
				}

				var temporary = FindFreeTemporary(
					function,
					liveness,
					allocation,
					predecessorId,
					target,
					copies,
					narrow);
				var plan = M68kParallelCopyResolver.Resolve(copies, temporary ?? M68kStorageLocation.Temporary(), cpu);
				needsTemporary |= plan.Any(static copy => copy.Destination.Kind == M68kStorageKind.Temporary);
				result.Add((predecessorId, target.Id), plan);
			}
		}
		return new M68kParallelCopyPlan(result, needsTemporary);
	}

	private static void AddLocationCopies(
		ICollection<M68kParallelCopy> copies,
		M68kAllocatedLocation destination,
		M68kAllocatedLocation source)
	{
		copies.Add(new M68kParallelCopy(
			M68kStorageLocation.Register(destination.Register),
			M68kStorageLocation.Register(source.Register)));
		if (destination.IsPair)
		{
			if (!source.IsPair)
			{
				throw new InvalidOperationException(
					"Cannot copy a scalar physical location into a register pair.");
			}
			copies.Add(new M68kParallelCopy(
				M68kStorageLocation.Register(destination.Register + 1),
				M68kStorageLocation.Register(source.Register + 1)));
		}
		else if (source.IsPair)
		{
			throw new InvalidOperationException(
				"Cannot copy a register pair into a scalar physical location.");
		}
	}

	private static M68kStorageLocation? FindFreeTemporary(
		M68kMachineFunction function,
		M68kLivenessInfo liveness,
		M68kAllocationResult allocation,
		int predecessorId,
		M68kMachineBlock target,
		IReadOnlyList<M68kParallelCopy> copies,
		bool dataOnly)
	{
		var occupied = new HashSet<M68kRegister>();
		var edgeLive = new HashSet<int>(liveness.LiveIn[target.Id]);
		edgeLive.ExceptWith(target.Phis.Select(static phi => phi.Definition));
		foreach (var phi in target.Phis)
		{
			edgeLive.Add(phi.Inputs[predecessorId]);
		}
		foreach (var value in edgeLive)
		{
			occupied.UnionWith(
				allocation.Registers[value].OccupiedRegisters.Enumerate());
		}
		foreach (var copy in copies)
		{
			if (copy.Source.Kind == M68kStorageKind.Register)
			{
				occupied.Add((M68kRegister)copy.Source.Index);
			}
			if (copy.Destination.Kind == M68kStorageKind.Register)
			{
				occupied.Add((M68kRegister)copy.Destination.Index);
			}
		}
		var candidates = dataOnly
			? M68kRegisterSet.Data.Enumerate()
			: M68kRegisterSet.DataOrAddress.Enumerate();
		foreach (var register in candidates)
		{
			if (!occupied.Contains(register) &&
				!function.ReservedRegisters.Contains(register))
			{
				return M68kStorageLocation.Register(register);
			}
		}
		return null;
	}
}
