/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// An access to the first slot needs no displacement. Move a frequently
	// referenced home (including private spill storage) to the front, rotating
	// whole slots only. All other slots keep their order and alignment.
	private M68kAllocatedFunction PrioritizeFrameSlot(M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		var frame = allocated.Frame;
		if (!SupportsGeneratedCodeSizeProfile ||
			_request.CodeSizeOptimizations is not { OptimizeRomRegisterTransfers: true, SizeFirstCosts: true } ||
			f.HasExceptionHandlers || f.HasDynamicStackAllocation || _emittingVolatileMethod ||
			frame.GcHomeOffsets.Count != 0 || frame.RootOffsets.Count != 0 ||
			frame.ActiveExceptionOffset != null ||
			frame.FrameBytes < 8 || frame.FrameBytes > short.MaxValue ||
			frame.LocalOffsets.Count + frame.SpillOffsets.Count + frame.ArgumentHomeOffsets.Count < 2)
			return allocated;
		var sizes = new Dictionary<int, int>();
		foreach (var pair in frame.LocalOffsets)
			if (!sizes.TryAdd(pair.Value, f.LocalHomes[pair.Key].Size)) return allocated;
		foreach (var pair in frame.ArgumentHomeOffsets)
			if (!sizes.TryAdd(pair.Value, f.ArgumentHomes[pair.Key].Size)) return allocated;
		foreach (var spill in allocated.Spills.Slots.Values)
		{
			int slot = frame.SpillOffsets[spill.Index];
			if (!sizes.TryAdd(slot, spill.Size) && sizes[slot] != spill.Size) return allocated;
		}
		int end = 0;
		foreach (var pair in sizes.OrderBy(pair => pair.Key))
		{
			if (end > pair.Key || pair.Value <= 0) return allocated;
			end = pair.Key + pair.Value;
		}
		// The parallel-copy temporary follows all ordinary homes and stays fixed.
		int limit = frame.ParallelCopyTemporaryOffset ?? frame.FrameBytes;
		if (end > limit) return allocated;

		var cost = new Dictionary<int, (int Uses, int Hot)>();
		foreach (var block in f.Blocks)
		foreach (var op in block.Instructions)
		{
			int offset;
			if (op.Operation is M68kMachineOperation.SpillLoad or M68kMachineOperation.SpillStore or
				M68kMachineOperation.SpillClear)
				offset = frame.SpillOffsets[op.SpillSlotIndex!.Value];
			else if (op.ArgumentIndex is int index && op.Operation is M68kMachineOperation.LocalLoad or
				M68kMachineOperation.LocalAddress or M68kMachineOperation.LocalStore)
				offset = frame.LocalOffsets[index];
			else if (op.ArgumentIndex is int argument && op.Operation is M68kMachineOperation.ArgumentLoad or
				M68kMachineOperation.ArgumentAddress or M68kMachineOperation.ArgumentStore &&
				frame.ArgumentHomeOffsets.TryGetValue(argument, out var saved))
				offset = saved;
			else continue;
			var (uses, hot) = cost.GetValueOrDefault(offset);
			cost[offset] = (uses + 1, hot + (1 << Math.Min(block.LoopDepth, 8)));
		}
		var current = cost.GetValueOrDefault(0);
		int best = 0;
		foreach (var (offset, score) in cost)
			if (((offset | sizes[offset]) & 3) == 0 && score.Uses > current.Uses && score.Hot >= current.Hot)
			{
				best = offset;
				current = score;
			}
		if (best == 0) return allocated;
		int shift = sizes[best];
		int Move(int offset) => offset == best ? 0 : offset < best ? offset + shift : offset;
		return allocated with { Frame = frame with {
			LocalOffsets = frame.LocalOffsets.ToDictionary(p => p.Key, p => Move(p.Value)),
			ArgumentHomeOffsets = frame.ArgumentHomeOffsets.ToDictionary(p => p.Key, p => Move(p.Value)),
			SpillOffsets = frame.SpillOffsets.ToDictionary(p => p.Key, p => Move(p.Value))
		} };
	}

	// Repack only a frame made entirely of private locals. Allocation is
	// complete, but no stack offsets or unwind records have been emitted.
	private M68kAllocatedFunction SharePrivateFrameSlots(CilMethod method, M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		var frame = allocated.Frame;
		if (f.LocalHomes.Count < 2 || f.Blocks is not [var block] ||
			block.Phis.Count != 0 || block.ControlFlowSuccessors.Any() ||
			f.HasExceptionHandlers || f.HasDynamicStackAllocation ||
			frame.FrameBytes >= 32 || frame.FrameBytes != f.LocalHomes.Values.Sum(h => h.Size) ||
			f.LocalHomes.Values.Any(h => h.HasGcReferences || h.Size <= 0 || (h.Size & 3) != 0) ||
			M68kCompiler.IsManagedRuntime(_request)) return allocated;

		// Entry initialization happens before either lifetime. Sharing is
		// unsafe if the later occupant could still need even one zero byte.
		var overwritten = M68kFrameInitializationAnalysis.FindEntryOverwrites(f,
			op => AllocatedEntryLocalWriteSize(method, allocated, op),
			op => AllocatedEntryFieldStore(method, allocated, op));
		if (overwritten.Count * 4 != frame.FrameBytes) return allocated;

		var addresses = new Dictionary<int, int>();
		var lifetimes = new Dictionary<int, (int Start, int End)>();
		for (int i = 0; i < block.Instructions.Count; i++)
		{
			var op = block.Instructions[i];
			if (op.IsSafepoint || op.BulkCopy != null || op.PushedFrameAddress != null ||
				(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 ||
				op.Operation is M68kMachineOperation.Call or M68kMachineOperation.TypeInitialize or
					M68kMachineOperation.AggregateFieldLoad or M68kMachineOperation.AggregateArrayLoad or
					M68kMachineOperation.AggregateIndirectLoad or M68kMachineOperation.AggregateIndirectCopy or
					M68kMachineOperation.AggregateIndirectInitialize) return allocated;

			if (op.Operation is M68kMachineOperation.LocalAddress or
				M68kMachineOperation.LocalStore or M68kMachineOperation.LocalLoad)
			{
				if (op.ArgumentIndex is not int home || !f.LocalHomes.ContainsKey(home)) return allocated;
				Touch(home, i);
				if (op.Operation == M68kMachineOperation.LocalAddress &&
					(op.Definitions is not [var pointer] || !addresses.TryAdd(pointer, home))) return allocated;
			}
			for (int u = 0; u < op.Uses.Length; u++)
			{
				if (!addresses.TryGetValue(op.Uses[u], out int home)) continue;
				// Follow only copies, native pointer casts and direct accesses.
				// Storing, returning or forming a derived address escapes.
				if (u != 0) return allocated;
				var cil = op.SourceInstruction?.OpCode;
				if ((op.Operation == M68kMachineOperation.Copy ||
					op.Operation == M68kMachineOperation.Convert && (cil == OpCodes.Conv_U || cil == OpCodes.Conv_I)) &&
					op.Uses.Length == 1 && op.Definitions is [var copy] &&
					f.Values[copy].Width == M68kMachineValueWidth.Long)
				{
					if (!addresses.TryAdd(copy, home)) return allocated;
				}
				else if (!(op.Operation == M68kMachineOperation.Load &&
					(cil == OpCodes.Ldfld || cil == OpCodes.Ldind_U1 || cil == OpCodes.Ldind_I1 ||
					 cil == OpCodes.Ldind_U2 || cil == OpCodes.Ldind_I2 || cil == OpCodes.Ldind_I4 || cil == OpCodes.Ldind_U4) ||
					op.Operation == M68kMachineOperation.Store && cil == OpCodes.Stfld))
					return allocated;
				Touch(home, i);
			}
		}
		if (lifetimes.Count != f.LocalHomes.Count) return allocated;
		var offsets = new Dictionary<int, int>();
		int bytes = 0;
		foreach (var home in f.LocalHomes.Values.OrderBy(h => h.Index))
		{
			var span = lifetimes[home.Index];
			int offset = bytes;
			foreach (var prior in offsets)
			{
				if (f.LocalHomes[prior.Key].Size != home.Size ||
					offsets.Any(p => p.Value == prior.Value &&
						lifetimes[p.Key].Start <= span.End && span.Start <= lifetimes[p.Key].End)) continue;
				offset = prior.Value;
				break;
			}
			offsets.Add(home.Index, offset);
			if (offset == bytes) bytes += home.Size;
		}
		return bytes == frame.FrameBytes ? allocated :
			allocated with { Frame = frame with { LocalOffsets = offsets, FrameBytes = bytes } };

		void Touch(int home, int index) =>
			lifetimes[home] = (lifetimes.TryGetValue(home, out var span) ? span.Start : index, index);
	}

	private bool IsIndependentEntryCall(CilMethod caller, M68kMachineInstruction instruction)
	{
		var source = instruction.Origin?.SourceInstruction ?? instruction.SourceInstruction;
		if (source is not { Operand: int } || source.OpCode != OpCodes.Call ||
			instruction.StackVarargsRegister != null || instruction.HasExplicitPlatformBase ||
			instruction.PlatformBaseConvention != null) return false;
		return ResolveAllocatedMachineMethod(caller, instruction).Definition is
			{ IsImport: false, Signature.Header.IsInstance: false, Signature.ParameterTypes.Length: 0 };
	}

	private M68kAllocatedFunction RefineAllocatedPreservation(M68kAllocatedFunction allocated)
	{
		if (allocated.Frame.CalleeSavedRegisters.Count == 0) return allocated;
		var instructions = allocated.Function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		var nonEmittedConstants = instructions.Where(instruction =>
				_allocatedSuppressedInstructions.Contains(instruction.Id) &&
				instruction.Operation is M68kMachineOperation.Constant or M68kMachineOperation.Copy &&
				instruction.Definitions is [var value] &&
				IsAllocatedScalarIntegerConstant(allocated.Function, value))
			.Select(static instruction => instruction.Definitions[0]).ToHashSet();
		nonEmittedConstants.UnionWith(_allocatedBitBranchDeadValues);
		nonEmittedConstants.UnionWith(_allocatedDiscardedReadValues);
		var selectedClobbers = instructions.Where(instruction =>
				_allocatedConstantMultiplies.ContainsKey(instruction.Id) || _checkedProducts.ContainsKey(instruction.Id))
			.ToDictionary(static instruction => instruction.Id, instruction =>
			{
				var clobbers = instruction.Clobbers;
				if (_checkedProducts.ContainsKey(instruction.Id))
					return clobbers.Remove(M68kRegister.D2).Remove(M68kRegister.D3);
				var plan = _allocatedConstantMultiplies[instruction.Id];
				if (plan.Partial is { } layout)
				{
					if (!layout.Writes(3)) clobbers = clobbers.Remove(M68kRegister.D3);
					if (!layout.Writes(2)) clobbers = clobbers.Remove(M68kRegister.D2);
					return clobbers;
				}

				// Shift/add products use D2 and D0 (only D0 for 0/1/-1).
				clobbers = clobbers.Remove(M68kRegister.D3);
				return plan.Factor is -1 or 0 or 1 ? clobbers.Remove(M68kRegister.D2) : clobbers;
			});
		var registers = M68kAllocatedPreservationAnalysis.RequiredRegisters(
			allocated.Function, allocated.Allocation, allocated.Frame.CalleeSavedRegisters,
			nonEmittedConstants, selectedClobbers,
			_allocatedFunctionAddressSwitches.Values.SelectMany(static plan =>
				new[] { plan.Selector, plan.ValueRegister })
				.Concat(allocated.ParallelCopies.ReferencedRegisters));
		if (allocated.Function.SourceMethod is { PreserveScratchRegisters: true } preservedMethod)
			registers = registers.Concat(preservedMethod.PreservedScratchRegisters).Distinct().Order().ToArray();
		return registers.Count == allocated.Frame.CalleeSavedRegisters.Count ? allocated : allocated with
		{
			Frame = allocated.Frame with { CalleeSavedRegisters = registers },
			Statistics = allocated.Statistics with { CalleeSavedRegisters = registers.Count }
		};
	}

	private static bool IsAllocatedScalarIntegerConstant(M68kMachineFunction function, int value)
	{
		var visited = new HashSet<int>();
		while (visited.Add(value))
		{
			var machineValue = function.Values[value];
			if (machineValue.Kind is < CilStackValueKind.BooleanByte or > CilStackValueKind.Int32 ||
				machineValue.Width is not (M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word or M68kMachineValueWidth.Long))
			{
				return false;
			}
			var definition = function.Blocks.SelectMany(static block => block.Instructions)
				.SingleOrDefault(instruction => instruction.Definitions.Contains(value));
			if (definition is { Operation: M68kMachineOperation.Constant })
			{
				// Inspect the actual constant kind as well as the transport width:
				// a copied lane or bitcast must not reinterpret ldc.i8/ldc.r4 here.
				var constant = definition.ConstantValue;
				if (constant is null && definition.SourceInstruction is { } source &&
					M68kMachineConstant.TryFromCil(source, boolean: false, out var decoded))
				{
					constant = decoded;
				}
				return constant?.Kind is M68kMachineConstantKind.Int32 or M68kMachineConstantKind.Boolean;
			}
			if (definition is not { Operation: M68kMachineOperation.Copy, Uses: [var copied] }) return false;
			value = copied;
		}
		return false;
	}

	private (int Offset, int Size)? AllocatedEntryFieldStore(
		CilMethod method, M68kAllocatedFunction allocated, M68kMachineInstruction instruction)
	{
		if (instruction.SourceInstruction?.OpCode != OpCodes.Stfld ||
			allocated.Function.Values[instruction.Uses[1]] is not
				{ Kind: var kind, IsGcReference: false } ||
			kind != CilStackValueKind.Int32 && !CilStackValueLayout.IsSmall(kind)) return null;
		var field = ResolveAllocatedField(method, instruction);
		if (field.IsStatic || field.ExternalOffset is not null ||
			instruction.MemorySize == 0 && _module.TryGetReferenceFreeStructLayout(
				field.Type, field.ModuleName, out var layout) && layout.UsesAggregateTransport)
			return null;
		var offset = _module.IsTransparentScalarField(field) ? 0 : FieldDisplacement(field);
		return (checked(offset + instruction.MemoryOffset),
			(int)InstanceFieldAccessWidth(field, instruction.MemorySize));
	}

	// An explicit initobj can clear the same stack buffer as the entry
	// initializer. Only remove complete transfers overwritten before the
	// first possible read. Byte coverage keeps padding and partial fields.
	private uint PrivateInitializerWrites(CilMethod method, M68kAllocatedFunction allocated,
		M68kMachineBlock block, M68kMachineInstruction init, CilTypeLayout layout)
	{
		var function = allocated.Function;
		if (layout.Size is < 4 or >= 32 || (layout.Size & 3) != 0 || layout.FieldAlignment < 2 ||
			function.HasExceptionHandlers || function.HasDynamicStackAllocation || _emittingVolatileMethod ||
			init.Uses is not [var address]) return 0;

		bool AddressWidth(int id)
		{
			var value = function.Values[id];
			return value.Width == M68kMachineValueWidth.Long && !CilStackValueLayout.IsSmall(value.Kind) &&
				value.Kind is not (CilStackValueKind.Float32 or CilStackValueKind.Float64) && !value.IsGcReference;
		}

		var ops = block.Instructions;
		int start = ops.IndexOf(init);
		int source = start - 1;
		while (source >= 0 && ops[source] is { Operation: M68kMachineOperation.Copy,
			Definitions: [var copy], Uses: [var from] } && copy == address &&
			AddressWidth(copy) && AddressWidth(from))
		{
			address = from;
			source--;
		}
		if (source < 0 || ops[source] is not { Operation: M68kMachineOperation.LocalAddress,
				ArgumentIndex: int home, Definitions: [var local] } || local != address ||
			!function.LocalHomes.TryGetValue(home, out var slot) || slot.HasGcReferences ||
			slot.Size < layout.Size) return 0;

		var aliases = new HashSet<int> { address, init.Uses[0] };
		var register = allocated.Allocation.Registers[init.Uses[0]].Register;
		bool resident = true;
		var candidates = new List<M68kMachineInstruction>();
		Dictionary<int, int>? uses = null;
		uint written = 0;
		for (int n = start + 1; n < ops.Count; n++)
		{
			var op = ops[n];
			if ((op.IsSafepoint && op.Operation != M68kMachineOperation.Call) ||
				op.TransportsManagedByrefOwner || op.Definitions.Length > 1 ||
				(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0) break;
			if (op.Clobbers.Contains(register)) resident = false;
			bool setsBase = op.Definitions is [var def] && allocated.Allocation.Registers.TryGetValue(def, out var where) &&
				where.Register == register;
			if (op.Operation == M68kMachineOperation.LocalAddress && op.ArgumentIndex == home &&
				op.Definitions is [var next] && AddressWidth(next))
			{
				// Neither clearing nor a fixed-displacement store updates An.
				if (resident && setsBase) _allocatedSuppressedInstructions.Add(op.Id);
				aliases.Add(next);
				continue;
			}
			if (op.Uses is [var original] && op.Definitions is [var result] &&
				(op.Operation == M68kMachineOperation.Copy || IsAllocatedIdentityIntrinsic(method, op) ||
				 op.Operation == M68kMachineOperation.Convert && op.SourceInstruction is { OpCode: var conversion } &&
				 (conversion == OpCodes.Conv_U || conversion == OpCodes.Conv_U4 ||
				  conversion == OpCodes.Conv_I || conversion == OpCodes.Conv_I4)))
			{
				if (aliases.Contains(original) && AddressWidth(original) && AddressWidth(result))
				{
					if (resident && !op.ProducesConditionCodes && !op.ConsumesConditionCodes && !op.MayThrow &&
						!_allocatedSuppressedInstructions.Contains(op.Id) &&
						// A promoted stloc is a register copy. The builder retains
						// its IL write marker even though it has no stack home.
						(op.MemoryEffect == M68kMachineMemoryEffect.None ||
						 op is { Operation: M68kMachineOperation.Copy, MemoryEffect: M68kMachineMemoryEffect.Write,
							 SourceInstruction: { } write } && TryGetStoreLocalIndex(write, out int index) &&
						 !function.LocalHomes.ContainsKey(index)))
					{
						if (setsBase && op.Operation == M68kMachineOperation.Copy)
						{
							_allocatedSuppressedInstructions.Add(op.Id);
							(uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function))[original]--;
						}
						else if (op.Operation is M68kMachineOperation.Copy or M68kMachineOperation.Convert)
							candidates.Add(op);
					}
					aliases.Add(result);
				}
				else if (setsBase) resident = false;
				continue;
			}
			if (op.Operation is M68kMachineOperation.Constant or M68kMachineOperation.Argument)
			{
				if (setsBase) resident = false;
				continue;
			}
			if (op.Definitions.Length != 0 || _allocatedSuppressedInstructions.Contains(op.Id)) break;
			(int Offset, int Size)? store = null;
			if (op.Operation == M68kMachineOperation.Store && op.Uses is [var obj, _] && aliases.Contains(obj))
				store = op.SourceInstruction is { OpCode: var opcode } && IsIndirectStore(opcode) &&
					opcode != OpCodes.Stobj && !function.Values[op.Uses[1]].IsRegisterPair
					? (op.MemoryOffset, (int)AllocatedIndirectWidth(opcode))
					: AllocatedEntryFieldStore(method, allocated, op);
			else if (op.Operation == M68kMachineOperation.LocalStore && op.ArgumentIndex == home &&
				op.Uses is [var value] && function.Values[value].Kind == CilStackValueKind.Int32)
				store = (op.MemoryOffset, AllocatedEntryLocalWriteSize(method, allocated, op));
			else if (op.Operation == M68kMachineOperation.Call && op.Uses is [var pointer, _] &&
				aliases.Contains(pointer) && op.Immediate is int offset)
			{
				// The builder conservatively marks calls as safepoints.
				// These intrinsics emit a single immediate-displacement store.
				int width = ResolveAllocatedMachineMethod(method, op).ImportName switch
				{
					"intrinsic:aptr-write-uint32" => 4,
					"intrinsic:aptr-write-uint16" => 2,
					"intrinsic:aptr-write-uint8" => 1,
					_ => 0
				};
				store = (offset, width);
			}
			if (store is not { Size: 1 or 2 or 4 } field || field.Offset < 0 ||
				field.Offset > layout.Size - field.Size || field.Size > 1 && (field.Offset & 1) != 0) break;
			written |= ((1u << field.Size) - 1) << field.Offset;
		}
		// Removing a MOVEA can make a chain of pointer casts unused.
		// Check real consumers, including phi inputs and other blocks.
		if (uses != null)
		{
			for (int n = candidates.Count - 1; n >= 0; n--)
			{
				var candidate = candidates[n];
				if (uses.GetValueOrDefault(candidate.Definitions[0]) != 0) continue;
				_allocatedSuppressedInstructions.Add(candidate.Id);
				uses[candidate.Uses[0]]--;
			}
		}
		return written;
	}

	// An entry-prefix scan stops at the first call or branch. A later
	// initobj can still cover a private buffer on every path that reads
	// it. Keep any padding beyond the proven write and avoid breaking
	// up a compact counted clear into several separate runs.
	private int[] TrimPrivateAggregateClears(CilMethod method, M68kAllocatedFunction allocated,
		int[] displacements)
	{
		var function = allocated.Function;
		if (displacements.Length < 8 || function.HasExceptionHandlers ||
			function.HasDynamicStackAllocation || _usesExceptionRuntime ||
			_managedPoolRuntime != null || function.LocalHomes.Count > 32 ||
			// Bound the per-block byte sets used by the must-write analysis.
			(long)allocated.Frame.FrameBytes * function.Blocks.Count > 1_048_576)
			return displacements;

		bool initializes = false;
		foreach (var block in function.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op.Operation == M68kMachineOperation.Copy && op.Definitions is [var value] &&
				function.Values[value].Width != M68kMachineValueWidth.Long) return displacements;
			if (op.Operation == M68kMachineOperation.LocalAddress && op.MemoryOffset != 0 ||
				op.BulkCopy != null || op.TransportsManagedByrefOwner ||
				op.Operation is M68kMachineOperation.Other or M68kMachineOperation.SpillLoad or
					M68kMachineOperation.SpillStore or M68kMachineOperation.BulkCopy) return displacements;
			if (op.Operation == M68kMachineOperation.AggregateIndirectInitialize &&
				!_allocatedSuppressedInstructions.Contains(op.Id)) initializes = true;
		}
		if (!initializes) return displacements;

		var written = M68kPrivateInitializationAnalysis.FindOverwrites(function, op =>
			op.Operation == M68kMachineOperation.AggregateIndirectInitialize &&
				!_allocatedSuppressedInstructions.Contains(op.Id)
				? AllocatedEntryLocalWriteSize(method, allocated, op) : 0);
		if (written.Count == 0) return displacements;
		var skip = new HashSet<int>();
		foreach (var (home, offset) in written)
			if (allocated.Frame.LocalOffsets.TryGetValue(home, out int location))
				skip.Add(AllocatedFrameOffset(allocated, checked(location + offset)));
		var remaining = displacements.Where(d => !skip.Contains(d)).ToArray();
		return remaining.Length <= 1 ? remaining : displacements;
	}

	private int AllocatedEntryLocalWriteSize(
		CilMethod method,
		M68kAllocatedFunction allocated,
		M68kMachineInstruction instruction)
	{
		if (instruction.Operation == M68kMachineOperation.LocalStore &&
			instruction.ArgumentIndex is { } local && instruction.Uses is [var value])
		{
			var stored = allocated.Function.Values[value];
			if (local < method.Locals.Length)
			{
				if (stored.Kind == CilStackValueKind.AggregateAddress &&
					_module.TryGetReferenceFreeStructLayout(
						method.Locals[local], method.ModuleName, out var layout) &&
					layout.UsesAggregateTransport)
				{
					return instruction.MemoryOffset == 0 ? layout.Size : 0;
				}
				return (int)AllocatedFrameStorageWidth(method.Locals[local], stored.Width);
			}
			return (int)stored.Width;
		}
		if (instruction.Operation == M68kMachineOperation.AggregateFieldLoad)
		{
			var field = ResolveAllocatedField(method, instruction);
			return instruction.MemoryOffset == 0 && _module.TryGetReferenceFreeStructLayout(
				field.Type, field.ModuleName, out var layout) ? layout.Size : 0;
		}
		if (instruction.Operation is M68kMachineOperation.AggregateIndirectInitialize or
			M68kMachineOperation.AggregateIndirectLoad or M68kMachineOperation.AggregateIndirectCopy or
			M68kMachineOperation.AggregateIndirectStore or M68kMachineOperation.AggregateArrayLoad &&
			instruction.MemoryOffset == 0 && instruction.SourceInstruction is { } source)
		{
			var type = TryGetLoadLocalIndex(source, out var snapshotLocal) ? method.Locals[snapshotLocal] :
				TryGetArgumentIndex(source, out var snapshotArgument) ? TypeForArgument(method, snapshotArgument) :
				source.Operand is int token ? _module.ResolveTypeToken(token, method, instruction.IlOffset) : null;
			if (type is null) return 0;
			var found = instruction.Operation == M68kMachineOperation.AggregateIndirectInitialize
				? _module.TryGetIndirectInitializeLayout(type, method.ModuleName, out var layout)
				: _module.TryGetReferenceFreeStructLayout(type, method.ModuleName, out layout);
			return found ? layout.Size : 0;
		}
		return 0;
	}
}
