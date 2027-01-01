namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly HashSet<int> _allocatedIncomingArgumentHomes = new();

	private bool CannotReuseIncomingStorage(M68kMachineFunction function) =>
		_request.EffectiveCodeSizeOptions?.ReuseIncomingArgumentHomes != true ||
		_request.Cpu != M68kCpuTarget.M68000 ||
		!SupportsCodeSizeProfile ||
		_request.ExceptionMode != M68kExceptionMode.Yolo ||
		_memoryManagement != M68kMemoryManagement.None ||
		_managedPoolRuntime is not null || _managedLifecycles.Count != 0 || _usesExceptionRuntime ||
		function.HasExceptionHandlers || function.ExceptionRegions.Count != 0 ||
		function.HasDynamicStackAllocation || function.Values.Values.Any(value => value.IsGcReference) ||
		function.LocalHomes.Values.Any(home => home.HasGcReferences) ||
		function.ArgumentHomes.Values.Any(home => home.HasGcReferences);

	// A by-value stack scalar with a single initial spill and matching
	// read-only reloads already has a stable home in the caller's frame.
	// Assign its final displacement after choosing all callee saves.
	private M68kAllocatedFunction ReuseIncomingScalarSpills(InternalCallAbi abi, M68kAllocatedFunction allocated)
	{
		var f = allocated.Function;
		var frame = allocated.Frame;
		if (frame.SpillOffsets.Count == 0 || !abi.Arguments.Any(a => a.IsStack) ||
			_conditionalSave != null || _emittingVolatileMethod || CannotReuseIncomingStorage(f) ||
			frame.GcHomeOffsets.Count != 0 || frame.RootOffsets.Count != 0) return allocated;

		var spills = M68kIncomingArgumentSpills.FindScalarSpills(f);
		if (spills.Count == 0) return allocated;
		// A spill load can occur between outgoing argument pushes. Bound
		// its d16 displacement by including even mutually exclusive pushes.
		var instructions = f.Blocks.SelectMany(b => b.Instructions);
		var outgoing = instructions.Sum(i => i.Operation switch
		{
			M68kMachineOperation.OutgoingArgumentReserve or M68kMachineOperation.OutgoingArgumentPush =>
				(long)i.ArgumentIndex!.Value,
			M68kMachineOperation.IncomingArgumentPush => 4L,
			_ => 0L
		});
		var uses = instructions.Where(i => i.Operation is
			M68kMachineOperation.SpillLoad or M68kMachineOperation.SpillStore or M68kMachineOperation.SpillClear)
			.ToLookup(i => i.SpillSlotIndex);
		var offsets = frame.SpillOffsets.ToDictionary();
		int saved = checked(frame.FrameBytes + frame.CalleeSavedRegisters.Count * 4);
		foreach (var arg in f.Blocks.Single(b => b.Id == f.EntryBlockId).Instructions)
		{
			if (!spills.TryGetValue(arg.Id, out var spill) || arg.ArgumentIndex is not int index ||
				f.ArgumentHomes.ContainsKey(index) || spill.Store.SpillSlotIndex is not int slot) continue;
			var source = abi.Arguments[index];
			if (!source.IsStack || source.IsGcReference || source.SlotLongs != 1 ||
				source.LowRegister != null || uses[slot].Any(i => i.Id != spill.Store.Id &&
					(i.Operation != M68kMachineOperation.SpillLoad || i.Definitions is not [var load] ||
					 f.Values[load].Width != spill.Width))) continue;
			int offset = checked(saved + 4 + source.StackOffset + 4 - (int)spill.Width);
			if (offset >= 0 && offset + outgoing <= short.MaxValue) offsets[slot] = offset;
		}
		return allocated with { Frame = frame with { SpillOffsets = offsets } };
	}

	// The caller has already made an independent by-value copy in the incoming
	// ABI slot. Reuse that callee-owned storage without resizing an emitted frame.
	private M68kAllocatedFunction ReuseIncomingArgumentHomes(
		InternalCallAbi abi, M68kAllocatedFunction allocated)
	{
		_allocatedIncomingArgumentHomes.Clear();
		var function = allocated.Function;
		if (CannotReuseIncomingStorage(function))
		{
			return allocated;
		}

		var offsets = allocated.Frame.ArgumentHomeOffsets.ToDictionary();
		var savedBytes = checked(allocated.Frame.FrameBytes + allocated.Frame.CalleeSavedRegisters.Count * 4);
		foreach (var home in function.ArgumentHomes.Values.OrderBy(home => home.Index))
		{
			if (home.Size <= 4 || home.Index < 0 || home.Index >= abi.Arguments.Length) continue;
			var incoming = abi.Arguments[home.Index];
			if (!incoming.IsStack || incoming.LowRegister is not null ||
				incoming.SlotLongs * 4 != home.Size || incoming.IsGcReference) continue;
			var offset = checked(savedBytes + 4 + incoming.StackOffset);
			if (offset < 0 || (long)offset + home.Size > short.MaxValue) continue;
			offsets[home.Index] = offset;
			_allocatedIncomingArgumentHomes.Add(home.Index);
		}
		return _allocatedIncomingArgumentHomes.Count == 0 ? allocated : allocated with
		{
			Frame = allocated.Frame with { ArgumentHomeOffsets = offsets }
		};
	}
}
