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
