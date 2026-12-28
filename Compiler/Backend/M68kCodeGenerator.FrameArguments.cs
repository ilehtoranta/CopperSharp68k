/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Match a private, fully initialized buffer built from the incoming
	// arguments and passed straight to a final call. Keep the original call,
	// return and unwind machinery. Only the argument preparation changes.
	private int PrepareFrameArguments(CilMethod method, InternalCallAbi abi, ref M68kAllocatedFunction allocated)
	{
		var function = allocated.Function;
		var frame = allocated.Frame;
		if (function.Blocks is not [var block] || block.Phis.Count != 0 ||
			function.HasExceptionHandlers || function.HasDynamicStackAllocation ||
			function.LocalHomes.Count != 1 || function.ArgumentHomes.Count != 0 ||
			frame.GcHomeOffsets.Count != 0 ||
			frame.FrameBytes is < 12 or > 28 || (frame.FrameBytes & 3) != 0 ||
			frame.SpillOffsets.Count != 0 || frame.RootOffsets.Count != 0 ||
			frame.ActiveExceptionOffset != null || frame.ParallelCopyTemporaryOffset != null ||
			!function.ReservedRegisters.IsEmpty || _emittingVolatileMethod ||
			_conditionalSave != null || method.PreserveScratchRegisters ||
			abi.ReturnBufferStackOffset != null || abi.Arguments.Length is < 5 or > 9 ||
			frame.CalleeSavedRegisters.Count < 2 || _allocatedSuppressedInstructions.Count != 0)
			return 0;
		var slot = function.LocalHomes.Values.Single();
		if (slot.HasGcReferences || slot.Size != frame.FrameBytes ||
			!frame.LocalOffsets.TryGetValue(slot.Index, out int start) || start != 0)
			return 0;
		var ops = block.Instructions;
		if (ops is not [.., { Operation: M68kMachineOperation.Call, Definitions.Length: 0,
			Uses: [var pointer, var length, var flag] } call,
			{ Operation: M68kMachineOperation.Return, Uses.Length: 0 }] ||
			call.ConsumesConditionCodes || call.TransportsManagedByrefOwner ||
			allocated.Allocation.Registers[pointer].Register != M68kRegister.D0 ||
			allocated.Allocation.Registers[length].Register != M68kRegister.D1 ||
			allocated.Allocation.Registers[flag].Register != M68kRegister.A0 ||
			!IsInt(pointer) || !IsInt(length) || !IsInt(flag)) return 0;

		int fields = abi.Arguments.Length - 2;
		if (fields * 4 > slot.Size) return 0;
		ReadOnlySpan<M68kRegister> inputs = [M68kRegister.D0, M68kRegister.D1, M68kRegister.A0, M68kRegister.A1];
		for (int n = 0; n < abi.Arguments.Length; n++)
		{
			var input = abi.Arguments[n];
			if (input.IsGcReference || input.SlotLongs != 1 || input.LowRegister != null ||
				(n < inputs.Length ? input.Register != inputs[n] :
					!input.IsStack || input.StackOffset != (n - inputs.Length) * 4)) return 0;
		}

		// Track the actual value reaching each store, including the copies
		// used for fixed-register operands. An unknown operation, truncation,
		// other address or read of the buffer invalidates the entire plan.
		var sources = new Dictionary<int, int>();
		var addresses = new HashSet<int>();
		bool initialized = false;
		int stored = 0;
		for (int n = 0; n < ops.Count - 2; n++)
		{
			var op = ops[n];
			if (op.TransportsManagedByrefOwner || op.ConsumesConditionCodes ||
				(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 ||
				op.SourceInstruction?.IsVolatile == true) return 0;
			if (op is { Operation: M68kMachineOperation.Argument, ArgumentIndex: int index, Definitions: [var arg] })
			{
				if ((uint)index >= abi.Arguments.Length || (index == fields + 1
					? function.Values[arg].Kind != CilStackValueKind.BooleanByte : !IsInt(arg))) return 0;
				sources[arg] = index;
			}
			else if (op is { Operation: M68kMachineOperation.LocalAddress, Definitions: [var local] } &&
				op.ArgumentIndex == slot.Index && op.MemoryOffset == 0) addresses.Add(local);
			else if (op is { Operation: M68kMachineOperation.Copy, Uses: [var from], Definitions: [var to] } &&
				sources.TryGetValue(from, out int source))
			{
				if (!IsInt(to) && !(source == fields + 1 && function.Values[to].Kind == CilStackValueKind.BooleanByte))
					return 0;
				sources[to] = source;
			}
			else if (op.Uses is [var origin] && op.Definitions is [var alias] && addresses.Contains(origin) &&
				function.Values[alias].Width == M68kMachineValueWidth.Long &&
				(op.Operation == M68kMachineOperation.Copy || IsAllocatedIdentityIntrinsic(method, op)))
				addresses.Add(alias);
			else if (!initialized && op is { Operation: M68kMachineOperation.AggregateIndirectInitialize,
				Uses: [var target] } && addresses.Contains(target) &&
				AllocatedEntryLocalWriteSize(method, allocated, op) == slot.Size)
				initialized = true;
			else if (initialized && op is { Operation: M68kMachineOperation.Call, Definitions.Length: 0,
				Uses: [var receiver, var value] } && addresses.Contains(receiver) &&
				op.Immediate == stored * 4 && sources.GetValueOrDefault(value, -1) == stored &&
				ResolveAllocatedMachineMethod(method, op).ImportName == "intrinsic:aptr-write-uint32")
				stored++;
			else return 0;
		}
		if (stored != fields || !addresses.Contains(pointer) || sources.GetValueOrDefault(length, -1) != fields ||
			sources.GetValueOrDefault(flag, -1) != fields + 1) return 0;

		var skipped = ops.Take(ops.Count - 2).SelectMany(op => op.Definitions).Except(call.Uses).ToHashSet();
		var saves = M68kAllocatedPreservationAnalysis.RequiredRegisters(function, allocated.Allocation,
			frame.CalleeSavedRegisters, skipped, new Dictionary<int, M68kRegisterSet>(),
			allocated.ParallelCopies.ReferencedRegisters);
		if (saves.Count >= frame.CalleeSavedRegisters.Count) return 0;
		allocated = allocated with
		{
			Frame = frame with { CalleeSavedRegisters = saves },
			Statistics = allocated.Statistics with { CalleeSavedRegisters = saves.Count }
		};
		for (int n = 0; n < ops.Count - 2; n++) _allocatedSuppressedInstructions.Add(ops[n].Id);
		return fields;

		bool IsInt(int value) => function.Values[value] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false };
	}

	// A pointer to byte zero of a fixed frame is available in SP even
	// across a call. Some loop phis park it in a callee-saved register
	// solely to copy it out again. Substitute SP only at longword copy
	// sources and remove every write to the old location.
	private M68kAllocatedFunction ReuseFrameBase(CilMethod method, M68kAllocatedFunction allocated)
	{
		var function = allocated.Function;
		var frame = allocated.Frame;
		var plan = allocated.ParallelCopies;
		if (function.HasDynamicStackAllocation || function.HasExceptionHandlers ||
			_emittingVolatileMethod || method.PreserveScratchRegisters || _conditionalSave != null ||
			frame.CalleeSavedRegisters.Count < 4 || frame.SpillOffsets.Count != 0 ||
			!frame.LocalOffsets.Values.Contains(0) || plan.EdgeCopies.Count == 0 ||
			!plan.EdgeCopies.Values.Any(c => c is [{ Exchange: false, Destination.Kind: M68kStorageKind.Register }]) ||
			plan.NeedsTemporarySlot || !function.ReservedRegisters.IsEmpty) return allocated;

		var ops = function.Blocks.SelectMany(b => b.Instructions).ToArray();
		if (ops.Any(op => op.Operation is M68kMachineOperation.OutgoingArgumentReserve or
			M68kMachineOperation.OutgoingArgumentPush or M68kMachineOperation.IncomingArgumentPush ||
			op.ConsumesConditionCodes)) return allocated;
		var phis = function.Blocks.SelectMany(b => b.Phis).ToDictionary(p => p.Definition);
		var definitions = new Dictionary<int, M68kMachineInstruction>();
		foreach (var op in ops)
			if (op.Definitions is [var id] && !definitions.TryAdd(id, op)) return allocated;
		var registers = allocated.Allocation.Registers;
		foreach (var saved in frame.CalleeSavedRegisters)
		{
			var storage = M68kStorageLocation.Register(saved);
			if (!plan.EdgeCopies.Values.Any(c => c.Any(m => m.Destination == storage)) ||
				ops.Any(op => op.Clobbers.Contains(saved))) continue;
			var values = registers.Where(p => p.Value.OccupiedRegisters.Contains(saved))
				.Select(p => p.Key).ToHashSet();
			if (values.Count == 0 || values.Any(v => function.Values[v] is not
				{ Width: M68kMachineValueWidth.Long, IsGcReference: false, PrecoloredRegister: null } ||
				!phis.ContainsKey(v) && (!definitions.TryGetValue(v, out var def) ||
					def.Operation != M68kMachineOperation.Copy || def.Uses is not [var source] ||
					!values.Contains(source)))) continue;
			if (ops.Any(op => op.Uses.Any(values.Contains) &&
				(op.Operation != M68kMachineOperation.Copy || op.Uses.Length != 1 ||
				op.Definitions is not [var to] || !FullWidth(to) || op.TransportsManagedByrefOwner ||
				_allocatedSuppressedInstructions.Contains(op.Id)))) continue;
			if (!FromFrameBase(values)) continue;

			var edges = plan.EdgeCopies.ToDictionary();
			bool valid = true, removed = false;
			foreach (var (edge, copies) in plan.EdgeCopies)
			{
				if (!copies.Any(c => c.Source == storage || c.Destination == storage)) continue;
				if (copies is not [{ Exchange: false } copy] ||
					!function.Blocks.Single(b => b.Id == edge.To).Phis.Any(p =>
						copy.Destination == M68kStorageLocation.Register(registers[p.Definition].Register) &&
						copy.Source == M68kStorageLocation.Register(registers[p.Inputs[edge.From]].Register)))
				{
					valid = false;
					break;
				}
				if (copy.Destination == storage)
				{
					edges.Remove(edge);
					removed = true;
				}
				else edges[edge] = [copy with { Source = M68kStorageLocation.Register(AllocatedStackPointer) }];
			}
			if (!valid || !removed) continue;
			var mapped = registers.ToDictionary();
			foreach (int value in values) mapped[value] = new(AllocatedStackPointer, false);
			var result = RefineAllocatedPreservation(allocated with
			{
				Allocation = allocated.Allocation with { Registers = mapped },
				ParallelCopies = plan with { EdgeCopies = edges }
			});
			if (result.Frame.CalleeSavedRegisters.Count == frame.CalleeSavedRegisters.Count - 1 &&
				!result.Frame.CalleeSavedRegisters.Contains(saved))
			{
				// The only definitions left in this location are identity
				// copies within it. Never emit a write to SP.
				foreach (int value in values)
					if (definitions.TryGetValue(value, out var copy)) _allocatedSuppressedInstructions.Add(copy.Id);
				return result;
			}
		}
		return allocated;

		bool FullWidth(int value) => function.Values[value] is
			{ Width: M68kMachineValueWidth.Long, Kind: CilStackValueKind.Int32 or
				CilStackValueKind.ManagedPointer or CilStackValueKind.AggregateAddress };

		bool FromFrameBase(HashSet<int> roots)
		{
			// Follow loop backedges to a fixed point. Every input must be
			// transparent and every component must have a real local source.
			var pending = new Stack<int>(roots);
			var seen = new HashSet<int>();
			var reachable = new HashSet<int>();
			var users = new Dictionary<int, List<int>>();
			while (pending.TryPop(out int value))
			{
				if (!seen.Add(value)) continue;
				if (seen.Count > 128 || !FullWidth(value)) return false;
				if (phis.TryGetValue(value, out var phi))
				{
					foreach (int input in phi.Inputs.Values) Edge(input);
				}
				else if (!definitions.TryGetValue(value, out var op)) return false;
				else if (op is { Operation: M68kMachineOperation.LocalAddress, ArgumentIndex: int home, MemoryOffset: 0 } &&
					frame.LocalOffsets.TryGetValue(home, out int offset) && offset == 0 &&
					!function.LocalHomes[home].HasGcReferences)
					reachable.Add(value);
				else if (op.Uses is [var input] && !op.TransportsManagedByrefOwner &&
					(op.Operation == M68kMachineOperation.Copy || IsAllocatedIdentityIntrinsic(method, op))) Edge(input);
				else return false;

				void Edge(int source)
				{
					if (!users.TryGetValue(source, out var list)) users[source] = list = [];
					list.Add(value);
					pending.Push(source);
				}
			}
			foreach (int root in reachable) pending.Push(root);
			while (pending.TryPop(out int v))
				if (users.TryGetValue(v, out var list))
					foreach (int dest in list)
						if (reachable.Add(dest)) pending.Push(dest);
			return reachable.Count == seen.Count;
		}
	}

	private void EmitFrameArguments(InternalCallAbi abi, int fields, int savedBytes, int frameBytes)
	{
		// MOVEM writes registers in ascending register order. Incoming
		// stack slots follow the return PC, frame and final set of saves.
		ReadOnlySpan<M68kRegister> registers = [M68kRegister.D0, M68kRegister.D1, M68kRegister.A0, M68kRegister.A1];
		EmitStoreRegistersToFrame(registers[..Math.Min(fields, registers.Length)], 0);
		for (int n = registers.Length; n < fields; n++)
			EmitAllocatedIncomingStackToFrame(savedBytes + 4 + abi.Arguments[n].StackOffset, n * 4);
		var length = abi.Arguments[fields];
		if (length.Register is { } source)
			EmitAllocatedMove(source, M68kRegister.D1, M68kMachineValueWidth.Long);
		else EmitAllocatedFrameLoad(M68kRegister.D1, M68kMachineValueWidth.Long, savedBytes + 4 + length.StackOffset);
		EmitAllocatedImmediate(0, M68kRegister.D0);
		// The 020 model favors two direct writes for the trailing pair.
		if (_request.Cpu != M68kCpuTarget.M68020 && frameBytes - fields * 4 == 8)
		{
			EmitAllocatedMove(M68kRegister.D0, M68kRegister.A0, M68kMachineValueWidth.Long);
			EmitStoreRegistersToFrame([M68kRegister.D0, M68kRegister.A0], (short)(fields * 4));
		}
		else
			for (int offset = fields * 4; offset < frameBytes; offset += 4)
				EmitAllocatedFrameStore(M68kRegister.D0, M68kMachineValueWidth.Long, offset);
		// Boolean arguments occupy the low byte of a big-endian ABI slot.
		EmitAllocatedFrameLoad(M68kRegister.D0, M68kMachineValueWidth.Byte, savedBytes + 7 + abi.Arguments[^1].StackOffset);
		EmitAllocatedMove(M68kRegister.D0, M68kRegister.A0, M68kMachineValueWidth.Long);
		EmitAllocatedFrameAddress(M68kRegister.D0, 0, trackNonNull: false);
	}
}
