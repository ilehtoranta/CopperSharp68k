/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using CopperSharp.Compiler.Framework;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private const short RuntimeFrameActiveExceptionOffset = 0;
	private const short RuntimeFramePendingActionOffset = 4;
	private const int RuntimeFrameHeaderLongs = 0;
	private const short RuntimeFramePreviousOffset = 0;
	private const short RuntimeFrameDescriptorOffset = 0;
	private const short RuntimeFrameBaseOffset = 0;
	private const short RuntimeFrameStateOffset = 0;
	private bool UsesExtendedUnwindSites =>
		_unwindMethodLayouts.Values.Any(static layout => layout.HasDynamicStackAllocation);

	private bool UsesExtendedUnwindMetadata => UsesExtendedUnwindSites || HasUnwindCleanup;

	private bool HasUnwindCleanup =>
		_unwindSites.Any(static site => site.ExceptionCleanupLabel is not null);

	private int UnwindSiteEntryBytes =>
		UnwindCleanupOffset + (UsesExtendedUnwindMetadata ? UnwindSiteFieldBytes : 0);

	private sealed record UnwindMethodLayout(
		CilMethod Method,
		int FrameBytes,
		ImmutableArray<M68kRegister> CalleeSavedRegisters,
		ImmutableArray<int> RootOffsets,
		bool HasDynamicStackAllocation,
		int? SavedFrameAnchorOffset);

	private sealed record UnwindSite(
		CilMethod Method,
		string ResumeLabel,
		int StackAdjustment,
		string? ExceptionStateLabel,
		ImmutableArray<int> RootOffsets,
		string? ExceptionCleanupLabel);

	private readonly Dictionary<CilMethodIdentity, UnwindMethodLayout> _unwindMethodLayouts = new();
	private readonly List<UnwindSite> _unwindSites = new();
	private CilMethod? _emittingUnwindMethod;
	private M68kAllocatedFunction? _emittingAllocatedFunction;
	private M68kMachineInstruction? _emittingMachineInstruction;
	private readonly Dictionary<CilMethodIdentity, ImmutableArray<ExceptionRegionGroup>> _exceptionGroups = new();
	private readonly Dictionary<string, ExceptionState> _exceptionStates = new(StringComparer.Ordinal);
	private readonly Dictionary<string, NormalLeaveChain> _normalLeaveChains = new(StringComparer.Ordinal);
	private readonly HashSet<string> _runtimeTypeDescriptors = new(StringComparer.Ordinal);

	private bool UsesAmigaUnhandledExceptionRequester =>
		_usesExceptionRuntime &&
		_request.Imports.ContainsKey(M68kRuntimeImports.AmigaUnhandledExceptionRequester);

	private sealed record ExceptionRegionEntry(int Index, CilExceptionRegion Region);

	private sealed record ExceptionRegionGroup(
		int Id,
		int TryOffset,
		int TryEnd,
		ImmutableArray<ExceptionRegionEntry> Regions)
	{
		public int TryLength => TryEnd - TryOffset;
	}

	private sealed record ExceptionState(
		string Label,
		CilMethod Method,
		ImmutableArray<ExceptionRegionGroup> Groups);

	private sealed record NormalLeaveChain(
		string Key,
		CilMethod Method,
		int TargetOffset,
		ImmutableArray<CilExceptionRegion> FinallyRegions);

	private sealed record ExceptionResumeAction(
		CilMethod Method,
		string? StateLabel,
		string Label);

	private static readonly (int Reason, string TypeName)[] ExceptionReasonMappings =
	[
		(0, "System.NullReferenceException"),
		(1, "System.NullReferenceException"),
		(2, "System.IndexOutOfRangeException"),
		(3, "System.DivideByZeroException"),
		(4, "System.OverflowException"),
		(5, "System.Exception"),
		(6, "System.OutOfMemoryException"),
		(7, "System.InvalidCastException"),
		(8, "System.ArrayTypeMismatchException"),
		(9, "System.ArgumentException"),
		(10, "System.ArgumentOutOfRangeException"),
		(11, "System.ArgumentNullException"),
		(12, "System.FormatException"),
		(13, "System.InvalidOperationException"),
		(14, "System.Collections.Generic.KeyNotFoundException"),
		(15, "System.IO.IOException"),
		(16, "System.IO.DirectoryNotFoundException"),
		(17, "System.UnauthorizedAccessException"),
		(18, "System.IO.FileNotFoundException"),
		(19, "System.ArithmeticException")
	];

	private readonly Dictionary<
		(CilMethodIdentity Method, string? StateLabel),
		ExceptionResumeAction> _exceptionResumeActions = new();

	private bool RequiresRuntimeFrame(CilMethod method) => false;

	private bool MethodMayRaiseException(CilMethod method) =>
		MethodMayRaiseException(method, new HashSet<CilMethodIdentity>());

	private bool MethodMayRaiseException(
		CilMethod method,
		HashSet<CilMethodIdentity> visiting)
	{
		if (!visiting.Add(method.Identity))
		{
			return false;
		}

		if (method.ExceptionRegions.Count != 0)
		{
			return true;
		}

		foreach (var instruction in method.Instructions)
		{
			var op = instruction.OpCode;
			if (op == OpCodes.Throw ||
				op == OpCodes.Rethrow ||
				op == OpCodes.Div ||
				op == OpCodes.Div_Un ||
				op == OpCodes.Rem ||
				op == OpCodes.Rem_Un ||
				op == OpCodes.Newobj ||
				op == OpCodes.Newarr ||
				op == OpCodes.Ldlen ||
				op == OpCodes.Ldfld ||
				op == OpCodes.Ldflda ||
				op == OpCodes.Stfld ||
				IsArrayAccess(op) ||
				IsIndirectLoad(op) ||
				IsIndirectStore(op))
			{
				return true;
			}

			if (op != OpCodes.Call && op != OpCodes.Callvirt)
			{
				continue;
			}

			var target = _module.ResolveMethodToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset);
			if (target.Definition?.ExternalCall is { } externalCall)
			{
				if (externalCall.Convention.ExceptionPolicy != M68kExternalExceptionPolicy.None)
				{
					return true;
				}
				continue;
			}

			if (op == OpCodes.Callvirt)
			{
				// The receiver check and any closed-world override can raise. Keep a
				// runtime frame so unwinding restores this method's callee-saved state.
				return true;
			}

			if (target.Definition is { IsImport: false } callee &&
				MethodMayRaiseException(callee, visiting))
			{
				return true;
			}
		}

		return false;
	}

	private void RecordRuntimeFrameLayout(CilMethod method)
	{
		// Runtime layout is recorded after register allocation by RecordUnwindLayout.
	}

	private void RecordUnwindLayout(
		CilMethod method,
		InternalCallAbi abi,
		M68kAllocatedFunction allocated)
	{
		var roots = allocated.Frame.GcHomeOffsets
			.Concat(Enumerable.Range(0, method.ParameterCount)
				.Where(index => abi.Arguments[index].IsGcReference && abi.Arguments[index].IsStack)
				.Select(index => checked(
					allocated.Frame.FrameBytes +
					(allocated.Frame.CalleeSavedRegisters.Count * 4) +
					4 +
					abi.Arguments[index].StackOffset)))
			.Distinct()
			.Order()
			.ToImmutableArray();
		var savedFrameAnchorOffset = SavedRegisterOffset(
			allocated.Frame,
			M68kRegister.A5);
		_unwindMethodLayouts[method.Identity] = new UnwindMethodLayout(
			method,
			allocated.Frame.FrameBytes,
			allocated.Frame.CalleeSavedRegisters.ToImmutableArray(),
			roots,
			allocated.Function.HasDynamicStackAllocation,
			savedFrameAnchorOffset);
	}

	private int? SavedRegisterOffset(
		M68kAllocatedFramePlan frame,
		M68kRegister register)
	{
		var index = -1;
		for (var candidate = 0;
			candidate < frame.CalleeSavedRegisters.Count;
			candidate++)
		{
			if (frame.CalleeSavedRegisters[candidate] == register)
			{
				index = candidate;
				break;
			}
		}
		if (index < 0)
		{
			return null;
		}
		var savedIndex = frame.CalleeSavedRegisters.Count < 3 && !UseMovemForPair(_request.Cpu)
			? frame.CalleeSavedRegisters.Count - 1 - index
			: index;
		return checked(frame.FrameBytes + (savedIndex * 4));
	}

	private void RegisterCurrentUnwindSite(
		bool exception,
		bool gc,
		int additionalStackBytes = 0,
		string? exceptionCleanupLabel = null)
	{
		exception &= _usesExceptionRuntime;
		gc &= M68kCompiler.IsManagedRuntime(_request);
		if (_emittingUnwindMethod is not { } method ||
			_emittingAllocatedFunction is not { } allocated ||
			_emittingMachineInstruction is not { } instruction ||
			(!exception && !gc))
		{
			return;
		}

		var label = UniqueLabel("unwind_site");
		_assembler.MarkReturnAddress(label);
		var state = exception
			? RegisterExceptionState(
				method,
				GetActiveExceptionGroups(method, instruction.IlOffset))
			: null;
		var roots = gc
			? GetSafepointRootOffsets(method, allocated, instruction)
			: ImmutableArray<int>.Empty;
		_unwindSites.Add(new UnwindSite(
			method,
			label,
			checked(4 + _allocatedOutgoingStackBytes + additionalStackBytes),
			state,
			roots,
			exceptionCleanupLabel));
	}

	private ImmutableArray<int> GetSafepointRootOffsets(
		CilMethod method,
		M68kAllocatedFunction allocated,
		M68kMachineInstruction instruction)
	{
		var roots = new HashSet<int>(_unwindMethodLayouts[method.Identity].RootOffsets);
		var safepoint = allocated.Safepoints.Safepoints.FirstOrDefault(
			item => item.InstructionId == instruction.Id);
		if (safepoint is not null)
		{
			foreach (var value in safepoint.LiveReferences)
			{
				if (allocated.Safepoints.RootSlotByValue.TryGetValue(value, out var slot) &&
					allocated.Frame.RootOffsets.TryGetValue(slot, out var offset))
				{
					roots.Add(offset);
				}
			}
			foreach (var slot in safepoint.LiveSpillRootSlots)
			{
				if (allocated.Frame.SpillOffsets.TryGetValue(slot, out var offset))
				{
					roots.Add(offset);
				}
			}
		}
		if (allocated.Frame.ActiveExceptionOffset is { } exceptionOffset &&
			method.ExceptionRegions.Any(region =>
				region.HandlerOffset <= instruction.IlOffset &&
				instruction.IlOffset < region.HandlerEnd))
		{
			roots.Add(exceptionOffset);
		}
		return roots.Order().ToImmutableArray();
	}

	private void EmitLinkRuntimeFrame(CilMethod method)
	{
		if (!CurrentFrameLayout.HasRuntimeFrame)
		{
			return;
		}

		EmitStoreRegisterToFrame(M68kRegister.A5, RuntimeFramePreviousOffset);
		EmitAddressImmediateToFrame(
			RuntimeMethodDescriptorLabel(method),
			RuntimeFrameDescriptorOffset);
		_assembler.EmitWord(0x2F4F); // MOVE.L A7,d16(A7)
		_assembler.EmitWord(unchecked((ushort)RuntimeFrameBaseOffset));
		EmitImmediateToFrame(0, RuntimeFrameStateOffset);
		EmitImmediateToFrame(0, RuntimeFrameActiveExceptionOffset);
		EmitImmediateToFrame(0, RuntimeFramePendingActionOffset);
		_assembler.EmitWord(0x2A4F); // MOVEA.L A7,A5
	}

	private void EmitUnlinkRuntimeFrame()
	{
		if (!CurrentFrameLayout.HasRuntimeFrame)
		{
			return;
		}

		EmitLoadRuntimeFrameRegister(
			M68kRegister.A5,
			RuntimeFramePreviousOffset);
	}

	private void EmitProtectedInstructionState(
		CilMethod method,
		CilInstruction instruction,
		bool forceExceptionState,
		ref string? emittedExceptionStateLabel)
	{
		if (method.ExceptionRegions.Count != 0)
		{
			var stateLabel = RegisterExceptionState(
				method,
				GetActiveExceptionGroups(method, instruction.Offset));
			if (forceExceptionState ||
				!StringComparer.Ordinal.Equals(stateLabel, emittedExceptionStateLabel))
			{
				if (stateLabel is null)
				{
					EmitImmediateToFrame(0, RuntimeFrameStateOffset);
				}
				else
				{
					EmitAddressImmediateToFrame(stateLabel, RuntimeFrameStateOffset);
				}

				emittedExceptionStateLabel = stateLabel;
			}
		}

		if (M68kCompiler.IsManagedRuntime(_request) &&
			InstructionMayReachGcSafepoint(method, instruction))
		{
			EmitSyncRuntimeFrameRoots();
		}
	}

	private void EmitProtectedInstructionState(
		CilMethod method,
		M68kMachineInstruction instruction,
		ref string? emittedExceptionStateLabel)
	{
		if (method.ExceptionRegions.Count != 0)
		{
			var stateLabel = RegisterExceptionState(
				method,
				GetActiveExceptionGroups(method, instruction.IlOffset));
			if (!StringComparer.Ordinal.Equals(stateLabel, emittedExceptionStateLabel))
			{
				if (stateLabel is null)
				{
					EmitImmediateToFrame(0, RuntimeFrameStateOffset);
				}
				else
				{
					EmitAddressImmediateToFrame(stateLabel, RuntimeFrameStateOffset);
				}

				emittedExceptionStateLabel = stateLabel;
			}
		}

		if (M68kCompiler.IsManagedRuntime(_request) && instruction.IsSafepoint)
		{
			EmitSyncRuntimeFrameRoots();
		}
	}

	private bool InstructionMayReachGcSafepoint(
		CilMethod method,
		CilInstruction instruction)
	{
		var op = instruction.OpCode;
		if (op == OpCodes.Newobj || op == OpCodes.Newarr)
		{
			return true;
		}

		if (op != OpCodes.Call && op != OpCodes.Callvirt)
		{
			return false;
		}

		var target = _module.ResolveMethodToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		if (target.ImportName is M68kRuntimeImports.Allocate or
			M68kRuntimeImports.GcCollect or
			"intrinsic:runtime-gc-collect")
		{
			return true;
		}

		if (target.Definition is not { IsImport: false } definition)
		{
			// Platform calls and compiler intrinsics cannot re-enter the managed
			// allocator unless they are one of the runtime operations above.
			return false;
		}

		if (definition.DeclaringTypeIsInterface)
		{
			return _module.GetInterfaceImplementations(definition)
				.Any(callee => MethodMayReachGcSafepoint(
					callee,
					new HashSet<CilMethodIdentity>()));
		}

		if (RequiresVirtualDispatch(instruction, definition))
		{
			return _module.GetVirtualImplementations(definition)
				.Any(callee => MethodMayReachGcSafepoint(
					callee,
					new HashSet<CilMethodIdentity>()));
		}

		return MethodMayReachGcSafepoint(
			definition,
			new HashSet<CilMethodIdentity>());
	}

	private bool MethodMayReachGcSafepoint(
		CilMethod method,
		HashSet<CilMethodIdentity> visiting)
	{
		if (!visiting.Add(method.Identity))
		{
			return false;
		}

		foreach (var instruction in method.Instructions)
		{
			var op = instruction.OpCode;
			if (op == OpCodes.Newobj || op == OpCodes.Newarr)
			{
				return true;
			}

			if (op != OpCodes.Call && op != OpCodes.Callvirt)
			{
				continue;
			}

			var target = _module.ResolveMethodToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset);
			if (target.ImportName is M68kRuntimeImports.Allocate or
				M68kRuntimeImports.GcCollect or
				"intrinsic:runtime-gc-collect")
			{
				return true;
			}

			if (target.Definition is not { IsImport: false } definition)
			{
				continue;
			}

			if (definition.DeclaringTypeIsInterface)
			{
				if (_module.GetInterfaceImplementations(definition)
					.Any(callee => MethodMayReachGcSafepoint(callee, visiting)))
				{
					return true;
				}
				continue;
			}

			if (RequiresVirtualDispatch(instruction, definition))
			{
				if (_module.GetVirtualImplementations(definition)
					.Any(callee => MethodMayReachGcSafepoint(callee, visiting)))
				{
					return true;
				}
				continue;
			}

			if (MethodMayReachGcSafepoint(definition, visiting))
			{
				return true;
			}
		}

		visiting.Remove(method.Identity);
		return false;
	}

	private void EmitSyncRuntimeFrameRoots()
	{
		if (!CurrentFrameLayout.HasRuntimeFrame ||
			CurrentFrameLayout.GcScratchOffsets.Length == 0)
		{
			return;
		}

		var scratchIndex = 0;
		for (var stackIndex = 0; stackIndex < _currentStackTypes.Length; stackIndex++)
		{
			if (_currentStackTypes[stackIndex] != CilStackValueKind.Reference)
			{
				continue;
			}

			var offsetFromTop = 0;
			for (var index = stackIndex + 1; index < _currentStackTypes.Length; index++)
			{
				offsetFromTop += CilStackValueLayout.SlotBytes(_currentStackTypes[index]);
			}

			EmitLoadRegisterFromStack(M68kRegister.D0, offsetFromTop);
			EmitStoreRegisterToFrame(
				M68kRegister.D0,
				FrameDisplacement(
					CurrentFrameLayout.GcScratchOffsets[scratchIndex++],
					_currentStackDepth));
		}

		while (scratchIndex < CurrentFrameLayout.GcScratchOffsets.Length)
		{
			EmitStoreZeroToFrame(FrameDisplacement(
				CurrentFrameLayout.GcScratchOffsets[scratchIndex++],
				_currentStackDepth));
		}
	}

	private ImmutableArray<ExceptionRegionGroup> GetExceptionGroups(CilMethod method)
	{
		if (_exceptionGroups.TryGetValue(method.Identity, out var cached))
		{
			return cached;
		}

		var groups = method.ExceptionRegions
			.Select((region, index) => new ExceptionRegionEntry(index, region))
			.GroupBy(static entry => (entry.Region.TryOffset, entry.Region.TryEnd))
			.Select(group => new ExceptionRegionGroup(
				group.Min(static entry => entry.Index),
				group.Key.TryOffset,
				group.Key.TryEnd,
				group.OrderBy(static entry => entry.Index).ToImmutableArray()))
			.OrderBy(static group => group.Id)
			.ToImmutableArray();
		_exceptionGroups.Add(method.Identity, groups);
		return groups;
	}

	private ImmutableArray<ExceptionRegionGroup> GetActiveExceptionGroups(
		CilMethod method,
		int ilOffset) =>
		GetExceptionGroups(method)
			.Where(group => group.TryOffset <= ilOffset && ilOffset < group.TryEnd)
			.OrderBy(static group => group.TryLength)
			.ThenByDescending(static group => group.TryOffset)
			.ThenBy(static group => group.Id)
			.ToImmutableArray();

	private string? RegisterExceptionState(
		CilMethod method,
		ImmutableArray<ExceptionRegionGroup> groups)
	{
		if (groups.IsDefaultOrEmpty)
		{
			return null;
		}

		// A protected control-flow entry references the state action table even
		// when the method body has not yet emitted a direct raise helper call.
		// Retain the exception runtime so that table is materialized.
		_usesExceptionRuntime = true;
		var token = MetadataTokens.GetToken(method.Handle);
		var key = $"{ModuleLabelPrefix(method.ModuleName)}{token:X8}{ConstructionLabelSuffix(method.Construction)}:{string.Join(",", groups.Select(static group => group.Id))}";
		if (!_exceptionStates.TryGetValue(key, out var state))
		{
			state = new ExceptionState(
				$"generated:eh-state:{key}",
				method,
				groups);
			_exceptionStates.Add(key, state);
			RegisterExceptionState(method, groups.RemoveAt(0));
			// The state emitter registers the catch descriptors it actually reads.
		}

		return state.Label;
	}

	// A straight-line scalar method with a non-throwing try can execute
	// its finally body in sequence. Do this before building the CFG so
	// ordinary propagation sees the same locals across both boundaries.
	// Keep the original offsets for diagnostics and source mapping.
	private static CilMethod TryFlattenLocalFinally(CilMethod method)
	{
		static bool Integer(CilType type) => type.Size == 4 &&
			type.Kind is CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger;

		if (method.ExceptionRegions.Count != 1 || !method.ExceptionRegions[0].IsFinally ||
			method.Signature.Header.IsInstance || !Integer(method.Signature.ReturnType) ||
			method.Locals.Length > 1 || method.ParameterCount > 1 ||
			!method.Locals.All(Integer) || !method.Signature.ParameterTypes.All(Integer)) return method;
		var region = method.ExceptionRegions[0];
		if (region.TryEnd != region.HandlerOffset) return method;
		int leave = -1, end = -1, depth = 0;
		var code = method.Instructions;
		for (int i = 0; i < code.Count; i++)
		{
			var instruction = code[i];
			var op = instruction.OpCode;
			if (instruction.IsVolatile || instruction.ConstrainedTypeToken is not null ||
				instruction.Offset == region.TryOffset && depth != 0) return method;
			if (op == OpCodes.Leave || op == OpCodes.Leave_S)
			{
				if (leave >= 0 || depth != 0 || instruction.Offset < region.TryOffset ||
					instruction.NextOffset != region.HandlerOffset ||
					instruction.Operand is not int target || target != region.HandlerEnd) return method;
				leave = i;
			}
			else if (op == OpCodes.Endfinally)
			{
				if (end >= 0 || leave < 0 || depth != 0 ||
					instruction.NextOffset != region.HandlerEnd) return method;
				end = i;
			}
			else if (op == OpCodes.Ret)
			{
				if (i != code.Count - 1 || depth != 1 || end < 0) return method;
			}
			else if (TryGetConstant(instruction, out _) || TryGetLoadLocalIndex(instruction, out _) ||
				TryGetArgumentIndex(instruction, out _))
			{
				// Bound live operands to avoid new pressure across a former edge.
				if (++depth > 2) return method;
			}
			else if (TryGetStoreLocalIndex(instruction, out _))
			{
				if (--depth < 0) return method;
			}
			else if (op == OpCodes.Add || op == OpCodes.Sub || op == OpCodes.And ||
				op == OpCodes.Or || op == OpCodes.Xor)
			{
				if (depth != 2) return method;
				depth--;
			}
			else if (op != OpCodes.Nop) return method;
		}
		if (end < 0 || code[^1].OpCode != OpCodes.Ret) return method;
		var flat = code.ToArray();
		flat[leave] = flat[leave] with { OpCode = OpCodes.Nop, Operand = null };
		flat[end] = flat[end] with { OpCode = OpCodes.Nop };
		return method with { Instructions = flat, ExceptionRegions = [] };
	}

	private bool _hasDirectNormalLeave;

	// A single finally can branch to a known continuation when the
	// protected body can only manipulate local values and leave normally.
	// Keep the runtime action for checked arithmetic, calls, memory
	// accesses, nested handlers and different continuation targets.
	private static bool TryDirectFinallyTarget(CilMethod method, out int target)
	{
		target = -1;
		if (method.ExceptionRegions.Count != 1) return false;
		var region = method.ExceptionRegions[0];
		if (!region.IsFinally) return false;
		foreach (var instruction in method.Instructions)
		{
			if (instruction.Offset < region.TryOffset || instruction.Offset >= region.TryEnd) continue;
			var op = instruction.OpCode;
			if (op == OpCodes.Leave || op == OpCodes.Leave_S)
			{
				if (instruction.Operand is not int destination || destination < region.HandlerEnd ||
					target >= 0 && target != destination) return false;
				target = destination;
				continue;
			}
			if (op == OpCodes.Nop || op == OpCodes.Pop || op == OpCodes.Dup ||
				op == OpCodes.Add || op == OpCodes.Sub || op == OpCodes.And ||
				op == OpCodes.Or || op == OpCodes.Xor || op == OpCodes.Neg || op == OpCodes.Not ||
				TryGetConstant(instruction, out _) || TryGetArgumentIndex(instruction, out _) ||
				TryGetLoadLocalIndex(instruction, out _) || TryGetStoreLocalIndex(instruction, out _)) continue;
			return false;
		}
		return target >= 0;
	}

	private void EmitEndFinally(CilMethod method)
	{
		if (TryDirectFinallyTarget(method, out var target))
		{
			_hasDirectNormalLeave = true;
			_assembler.EmitJmp(ControlFlowTargetLabel(method, target), external: false);
			return;
		}
		_assembler.EmitJmp(RuntimeExceptionEndFinallyLabel, external: false);
	}

	private bool TryEmitNormalLeave(CilMethod method, int leaveOffset, int targetOffset)
	{
		var finallyRegions = GetActiveExceptionGroups(method, leaveOffset)
			.Where(group =>
				!(group.TryOffset <= targetOffset && targetOffset < group.TryEnd))
			.SelectMany(static group => group.Regions)
			.Where(static entry => entry.Region.IsFinally)
			.Select(static entry => entry.Region)
			.ToImmutableArray();
		if (finallyRegions.IsDefaultOrEmpty)
		{
			return false;
		}

		if (TryDirectFinallyTarget(method, out var target) && target == targetOffset)
		{
			_assembler.EmitJmp(ControlFlowTargetLabel(method, finallyRegions[0].HandlerOffset), external: false);
			return true;
		}

		var token = MetadataTokens.GetToken(method.Handle);
		var key = $"{ModuleLabelPrefix(method.ModuleName)}{token:X8}{ConstructionLabelSuffix(method.Construction)}:{leaveOffset:X4}:{targetOffset:X4}";
		if (!_normalLeaveChains.TryGetValue(key, out var chain))
		{
			chain = new NormalLeaveChain(key, method, targetOffset, finallyRegions);
			_normalLeaveChains.Add(key, chain);
		}

		// A leave originating in a try body cannot carry an active exception:
		// the runtime frame was initialized with zero and an exception enters a
		// handler instead of reaching this normal control-flow edge. Preserve
		// the clear for leaves emitted from a handler, which may be nested in a
		// catch/finally that is still carrying its active exception.
		if (method.ExceptionRegions.Any(region =>
			region.HandlerOffset <= leaveOffset && leaveOffset < region.HandlerEnd))
		{
			EmitImmediateToFrame(0, RuntimeFrameActiveExceptionOffset);
		}
		EmitAddressImmediateToFrame(
			NormalLeaveNextActionLabel(chain, 1),
			RuntimeFramePendingActionOffset);
		_assembler.EmitJmp(
			ControlFlowTargetLabel(method, finallyRegions[0].HandlerOffset),
			external: false);
		return true;
	}

	private string NormalLeaveNextActionLabel(NormalLeaveChain chain, int index) =>
		index < chain.FinallyRegions.Length
			? $"generated:eh-leave:{chain.Key}:{index}"
			: ControlFlowTargetLabel(chain.Method, chain.TargetOffset);

	// A built-in fault needs no cursor when its innermost matching
	// handler discards the object and the evaluation stack is already
	// at the fixed frame base. Leave calls, finally and rethrow to the
	// dispatcher, which also handles nonlocal transfers.
	private bool TryBranchToLocalCatch(int reason, string? alternate)
	{
		if (_exceptionFrameKind != M68kExceptionFrameKind.Discard ||
			_allocatedOutgoingStackBytes != 0 || _conditionalSave != null ||
			_emittingUnwindMethod is not { ExceptionRegions.Count: > 0 } method ||
			_emittingAllocatedFunction is not { Function.HasDynamicStackAllocation: false } ||
			_emittingMachineInstruction is not { MayThrow: true } instruction ||
			instruction.Operation is not (M68kMachineOperation.Add or M68kMachineOperation.Subtract or
				M68kMachineOperation.Multiply or M68kMachineOperation.Divide or M68kMachineOperation.Remainder or
				M68kMachineOperation.Load or M68kMachineOperation.Store or M68kMachineOperation.ArrayAddress or
				M68kMachineOperation.ArrayLoad or M68kMachineOperation.ArrayStore)) return false;

		var fault = ExceptionReasonMappings.FirstOrDefault(pair => pair.Reason == reason).TypeName;
		if (fault == null) return false;
		foreach (var group in GetActiveExceptionGroups(method, instruction.IlOffset))
		foreach (var entry in group.Regions)
		{
			var handler = entry.Region;
			if (!handler.IsCatch) return false;
			if (!handler.CatchType.IsNil)
			{
				if (handler.CatchType.Kind != HandleKind.TypeReference) return false;
				string name = _module.GetTypeDisplayName(handler.CatchType, method);
				string? type = fault;
				while (type != null && name != type) type = RuntimeBaseTypeName(type);
				if (type == null) continue;
			}
			_assembler.EmitLocalFault(ControlFlowTargetLabel(method, handler.HandlerOffset), alternate);
			return true;
		}
		return false;
	}

	private void EmitExceptionRuntime()
	{
		if (!_usesExceptionRuntime)
		{
			return;
		}

		// Keep normal continuations and frame metadata even when the fault
		// handler is unreachable.
		bool endFinally = RequiresExceptionEndFinallyRuntime();
		bool onlyNormalLeave = (endFinally || _hasDirectNormalLeave) && _unwindSites.Count == 0 && _exceptionStates.Count == 0 &&
			!M68kCompiler.IsManagedRuntime(_request) && !UsesAmigaUnhandledExceptionRequester &&
			_applicationExceptionFaultReasons.Count == 0 && !_assembler.ReferencesTarget(RuntimeExceptionRaiseLabel);
		// A uniform static frame with no saves can advance directly. Keep
		// every descriptor in the format expected by the collector.
		int? fixedFrame = null;
		if (_unwindMethodLayouts.Count > 0 && !UsesExtendedUnwindMetadata)
		{
			int bytes = _unwindMethodLayouts.Values.First().FrameBytes;
			if (bytes is >= 0 and <= short.MaxValue && _unwindMethodLayouts.Values.All(layout =>
				layout.CalleeSavedRegisters.IsEmpty && layout.FrameBytes == bytes))
				fixedFrame = bytes;
		}
		if (!onlyNormalLeave) EmitExceptionRaiseRuntime(fixedFrame);
		if (endFinally)
		{
			EmitExceptionEndFinallyRuntime();
		}
		EmitExceptionStateActions(fixedFrame is null);
		if (_assembler.ReferencesTarget(RuntimeExceptionTypeMatchLabel))
		{
			EmitExceptionTypeMatchRuntime();
		}
		EmitNormalLeaveActions();
		EmitAmigaUnhandledExceptionRequester();
	}

	private bool RequiresExceptionEndFinallyRuntime() =>
		_assembler.ReferencesTarget(RuntimeExceptionEndFinallyLabel);

	private void EmitExceptionRaiseRuntime(int? fixedFrame)
	{
		var reasonMappings = ExceptionReasonMappings
			.Where(mapping =>
				mapping.Reason != 5 && _genericExceptionRaiseReasons.Contains(mapping.Reason))
			.ToArray();
		var faultLabels = reasonMappings
			.Select(static mapping => mapping.TypeName)
			.Distinct(StringComparer.Ordinal)
			.ToDictionary(
				static typeName => typeName,
				_ => UniqueLabel("eh_fault"),
				StringComparer.Ordinal);
		var haveException = UniqueLabel("eh_have_exception");
		var systemFault = UniqueLabel("eh_system_fault");
		var hasStateActions = !UsesApplicationSizeOptimizations ||
			!_request.CodeSizeOptimizations!.CompactApplicationExceptionRuntime ||
			_exceptionStates.Count != 0 || _unwindSites.Any(site => site.ExceptionStateLabel is not null) ||
			_assembler.ReferencesTarget(RuntimeExceptionResumeLabel);

		// These are private fault entries, not managed frames. Never add another
		// return address or discard the caller's site before cursor creation.
		foreach (var reason in _applicationExceptionFaultReasons.Order())
		{
			_assembler.AlignWord();
			_assembler.Mark(ApplicationExceptionFaultLabel(reason));
			var typeName = ExceptionReasonMappings.FirstOrDefault(mapping =>
				mapping.Reason == reason && mapping.Reason != 5).TypeName ?? "System.Exception";
			EmitRuntimeObjectAddress(M68kRegister.A0, typeName);
			_assembler.EmitBranch(M68kCondition.True, haveException);
		}

		if (_assembler.ReferencesTarget(RuntimeExceptionRaiseLabel) ||
			!UsesApplicationSizeOptimizations || !_request.CodeSizeOptimizations!.CompactApplicationExceptionRuntime)
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeExceptionRaiseLabel);
			EmitMoveRegister(M68kRegister.A0, M68kRegister.D1);
			_assembler.EmitBranch(M68kCondition.NotEqual, haveException);
			// Only the matching object survives dispatch, so D0 can track the
			// difference from the preceding reason without another live register.
			int subtracted = 0;
			for (int index = 0; index < reasonMappings.Length; index++)
			{
				var mapping = reasonMappings[index];
				int delta = mapping.Reason - subtracted;
				if (delta == 0)
					_assembler.EmitWord(0x4A80); // TST.L D0
				else if (delta is >= 1 and <= 8)
				{
					_assembler.EmitWord((ushort)(0x5180 | ((delta & 7) << 9))); // SUBQ.L #delta,D0
					subtracted = mapping.Reason;
				}
				else
					EmitCompareImmediateLong(M68kRegister.D0, delta);
				if (index == reasonMappings.Length - 1)
					_assembler.EmitBranch(M68kCondition.NotEqual, systemFault);
				else
					_assembler.EmitBranch(M68kCondition.Equal, faultLabels[mapping.TypeName]);
			}
			var fallThrough = reasonMappings.LastOrDefault().TypeName;
			foreach (var (typeName, label) in faultLabels.OrderByDescending(p => p.Key == fallThrough))
			{
				_assembler.Mark(label);
				EmitRuntimeObjectAddress(M68kRegister.A0, typeName);
				_assembler.EmitBranch(M68kCondition.True, haveException);
			}
			_assembler.Mark(systemFault);
			EmitRuntimeObjectAddress(M68kRegister.A0, "System.Exception");

		}

		_assembler.Mark(haveException);
		EmitCreateExceptionCursor();

		// Only exceptional finally actions can resume a cursor. Registering suffixes
		// below can expose a parent group, so check the entire chain.
		if (hasStateActions &&
			(_assembler.ReferencesTarget(RuntimeExceptionResumeLabel) ||
			 _exceptionStates.Values.Any(static state => state.Groups.Any(static group =>
				 group.Regions.Any(static entry => entry.Region.IsFinally)))))
		{
			_assembler.EmitBranch(M68kCondition.True, RuntimeExceptionDispatchLabel);
			_assembler.AlignWord();
			_assembler.Mark(RuntimeExceptionResumeLabel);
			EmitCreateExceptionCursor();
			EmitStoreExceptionContextRegister(M68kRegister.A1, ExceptionContextFrameBaseOffset);
			if (fixedFrame is null)
				EmitStoreExceptionContextRegister(M68kRegister.D0, ExceptionContextDescriptorOffset);
			_assembler.EmitWord(0x4A81); // TST.L D1 resume state
			_assembler.EmitBranch(M68kCondition.Equal, RuntimeExceptionUnwindFrameLabel);
			EmitMoveRegister(M68kRegister.D1, M68kRegister.A1);
			_assembler.EmitBranch(M68kCondition.True, RuntimeExceptionJumpStateLabel);

		}

		_assembler.Mark(RuntimeExceptionDispatchLabel);
		// The row search consumes D0, D1 and A1. Compute the frame base before
		// any type-initializer cleanup so the cursor can stay in a register.
		bool dynamicFrames = UsesExtendedUnwindSites;
		bool cleanup = HasUnwindCleanup;
		bool popPc = !dynamicFrames && _unwindSites.Count != 0 &&
			_unwindSites.All(static site => site.StackAdjustment == 4);
		if (popPc)
		{
			_assembler.EmitWord(0x2219); // MOVE.L (A1)+,D1 resume PC
			EmitStoreExceptionContextRegister(M68kRegister.A1, ExceptionContextFrameBaseOffset);
		}
		else
		{
			_assembler.EmitWord(0x2049); // MOVEA.L A1,A0
			_assembler.EmitWord(0x2211); // MOVE.L (A1),D1 resume PC
		}
		// In an absolute row the PC, descriptor and state are consecutive
		// longwords. Keep A1 at the row base for relative links and callbacks.
		bool sequential = fixedFrame is null && !_compactApplicationExceptionSites && !cleanup;
		EmitFindUnwindSite(sequential);
		if (dynamicFrames)
		{
			_assembler.EmitWord(0x2008); // MOVE.L A0,D0 cursor, freeing A0 for the descriptor
		}
		else if (!popPc)
		{
			// ADDA.W sign extends a narrow stack adjustment.
			_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0xD0E9 : (ushort)0xD1E9);
			_assembler.EmitWord(checked((ushort)(UnwindStackAdjustmentOffset - (sequential ? 4 : 0))));
			EmitStoreExceptionContextRegister(M68kRegister.A0, ExceptionContextFrameBaseOffset);
		}
		if (fixedFrame is null && !_compactApplicationExceptionSites && !dynamicFrames)
		{
			// An absolute descriptor can go straight from the matching row to
			// the exception context. Its consumers reload it after any callback.
			// MOVE.L (A1)+,16(A6) or MOVE.L 4(A1),16(A6)
			_assembler.EmitWord(sequential ? (ushort)0x2D59 : (ushort)0x2D69);
			if (!sequential) _assembler.EmitWord(checked((ushort)UnwindSiteFieldBytes));
			_assembler.EmitWord(checked((ushort)ExceptionContextDescriptorOffset));
		}
		else if (fixedFrame is null)
		{
			if (sequential)
			{
				_assembler.EmitWord(0x2059); // MOVEA.L (A1)+,A0 descriptor
			}
			else
			{
				_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0x3069 : (ushort)0x2069); // MOVEA.W/L descriptor,A0
				_assembler.EmitWord(checked((ushort)UnwindSiteFieldBytes));
				if (_compactApplicationExceptionSites) _assembler.EmitWord(0xD1C9); // ADDA.L A1,A0
			}
			EmitStoreExceptionContextRegister(M68kRegister.A0, ExceptionContextDescriptorOffset);
		}
		if (dynamicFrames)
		{
			var staticFrameBase = UniqueLabel("exception-static-frame-base");
			var haveFrameBase = UniqueLabel("exception-have-frame-base");
			// Both descriptor writers emit exactly 0 or 1 at offset 12.
			_assembler.EmitWord(0x4A68); // TST.W 14(A0) low word of dynamic-frame flag
			_assembler.EmitWord(0x000E);
			_assembler.EmitBranch(M68kCondition.Equal, staticFrameBase);
			if (UseFullExceptionSnapshot)
				EmitLoadExceptionContextRegister(M68kRegister.D0, ExceptionContextBytes + 36);
			else
				_assembler.EmitWord(0x200D); // MOVE.L A5,D0 frame anchor
			_assembler.EmitBranch(M68kCondition.True, haveFrameBase);
			_assembler.Mark(staticFrameBase);
			EmitAddUnwindStackAdjustment(UnwindStackAdjustmentOffset - (sequential ? 8 : 0));
			_assembler.Mark(haveFrameBase);
			EmitStoreExceptionContextRegister(M68kRegister.D0, ExceptionContextFrameBaseOffset);
		}
		if (cleanup)
		{
			// The failure thunk only replaces the active exception. A zero
			// pointer needs neither sign extension nor an address register.
			var noCleanup = UniqueLabel("exception-no-cleanup");
			_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0x3029 : (ushort)0x2029); // MOVE.W/L cleanup,D0
			_assembler.EmitWord(checked((ushort)UnwindCleanupOffset));
			_assembler.EmitBranch(M68kCondition.Equal, noCleanup);
			_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0x3040 : (ushort)0x2040); // MOVEA.W/L D0,A0
			if (_compactApplicationExceptionSites) _assembler.EmitWord(0xD1C9); // ADDA.L A1,A0
			_assembler.EmitWord(0x4E90); // JSR (A0)
			_assembler.Mark(noCleanup);
		}
		// A single possible action needs no indirect jump. When some
		// sites only unwind, test the stored pointer or displacement
		// for zero without loading or extending it into a register.
		bool indirect = false;
		var action = _unwindSites.Select(static site => site.ExceptionStateLabel).FirstOrDefault(static state => state is not null);
		if (action is not null && _unwindSites.All(site => site.ExceptionStateLabel == action))
		{
			_assembler.EmitJmp(action, external: false);
		}
		else if (hasStateActions && !_omitApplicationUnwindState && action is not null &&
			_unwindSites.All(site => site.ExceptionStateLabel is null || site.ExceptionStateLabel == action))
		{
			if (sequential)
			{
				_assembler.EmitWord(0x4A91); // TST.L (A1)
			}
			else
			{
				_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0x4A69 : (ushort)0x4AA9);
				_assembler.EmitWord(checked((ushort)(2 * UnwindSiteFieldBytes))); // TST.W/L state(A1)
			}
			_assembler.EmitBranch(M68kCondition.NotEqual, action);
		}
		else if (hasStateActions && !_omitApplicationUnwindState && action is not null)
		{
			indirect = true;
			// Test the row before touching A1. ADDA.W sign-extends a
			// relative word directly, and an empty row skips the transfer.
			if (sequential)
			{
				_assembler.EmitWord(0x2011); // MOVE.L (A1),D0 state
			}
			else
			{
				_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0x3029 : (ushort)0x2029);
				_assembler.EmitWord(checked((ushort)(2 * UnwindSiteFieldBytes))); // MOVE.W/L state(A1),D0
			}
			_assembler.EmitBranch(M68kCondition.Equal, RuntimeExceptionUnwindFrameLabel);
			if (_compactApplicationExceptionSites)
				_assembler.EmitWord(_narrowApplicationExceptionSites ? (ushort)0xD2C0 : (ushort)0xD3C0); // ADDA.W/L D0,A1
			else
				_assembler.EmitWord(0x2240); // MOVEA.L D0,A1
			_assembler.Mark(RuntimeExceptionJumpStateLabel);
			_assembler.EmitWord(0x4ED1); // JMP (A1)
		}

		_assembler.Mark(RuntimeExceptionUnwindFrameLabel);
		// Every possible descriptor belongs to this program. With no saved
		// registers, even a direct restore would just return to this point.
		bool restore = _unwindMethodLayouts.Values.Any(static layout => !layout.CalleeSavedRegisters.IsEmpty);
		if (restore)
		{
			EmitLoadExceptionContextRegister(M68kRegister.A0, ExceptionContextDescriptorOffset);
			EmitLoadExceptionContextRegister(M68kRegister.A1, ExceptionContextFrameBaseOffset);
			// A private routine leaves the context register alone unless
			// that register was itself saved in the frame.
			bool restoresA6 = _useSharedApplicationUnwindHelper ||
				_unwindMethodLayouts.Values.Any(static layout => layout.CalleeSavedRegisters.Contains(M68kRegister.A6));
			if (restoresA6) _assembler.EmitWord(0x220E); // MOVE.L A6,D1
			if (_useSharedApplicationUnwindHelper)
			{
				_assembler.EmitBsr(RuntimeSharedApplicationUnwindHelperLabel);
			}
			else
			{
				_assembler.EmitWord(UsesRelativeApplicationUnwindRestores ? (ushort)0xD1E8 : (ushort)0x2068);
				// ADDA.L 8(A0),A0 for relative descriptors, MOVEA.L for absolute.
				_assembler.EmitWord(0x0008);
				_assembler.EmitWord(0x4E90); // JSR (A0)
			}
			if (restoresA6) _assembler.EmitWord(0x2C41); // MOVEA.L D1,A6
		}
		EmitLoadExceptionContextRegister(M68kRegister.A1, ExceptionContextFrameBaseOffset);
		if (fixedFrame is int bytes)
		{
			if (bytes is > 0 and <= 8)
				_assembler.EmitWord((ushort)(0x5089 | ((bytes & 7) << 9))); // ADDQ.L #bytes,A1
			else if (bytes != 0)
			{
				_assembler.EmitWord(0x43E9); // LEA frame(A1),A1
				_assembler.EmitWord(checked((ushort)bytes));
			}
		}
		else
		{
			bool frame = _unwindMethodLayouts.Values.Any(static layout => layout.FrameBytes != 0);
			if (restore || frame)
				EmitLoadExceptionContextRegister(M68kRegister.A0, ExceptionContextDescriptorOffset);
			if (frame) _assembler.EmitWord(0xD3D0); // ADDA.L (A0),A1 frame bytes
			if (restore)
			{
				_assembler.EmitWord(0xD3E8); // ADDA.L 4(A0),A1 saved bytes
				_assembler.EmitWord(0x0004);
			}
		}
		_assembler.EmitBranch(M68kCondition.True, RuntimeExceptionDispatchLabel);

		if (!indirect && _assembler.ReferencesTarget(RuntimeExceptionJumpStateLabel))
		{
			_assembler.Mark(RuntimeExceptionJumpStateLabel);
			_assembler.EmitWord(0x4ED1); // JMP (A1) from a resumed finally
		}

		if (_useSharedApplicationUnwindHelper) EmitSharedApplicationUnwindHelper();

		_assembler.Mark(RuntimeExceptionUnhandledLabel);
		EmitLoadExceptionContextRegister(M68kRegister.A0, ExceptionContextExceptionOffset);
		EmitRestoreExceptionCursorRegisters();
		if (_managedLifecycles.Count > 0)
		{
			_assembler.EmitWord(0x2F08); // MOVE.L A0,-(A7), preserve exception across lifecycle calls
			EmitManagedLifecycleShutdown();
			_assembler.EmitWord(0x205F); // MOVEA.L (A7)+,A0
		}
		EmitDetermineExceptionReason();
		if (_request.Imports.ContainsKey(M68kRuntimeImports.UnhandledException))
		{
			_assembler.EmitJsr(M68kRuntimeImports.UnhandledException, external: true);
		}
		if (UsesAmigaUnhandledExceptionRequester)
		{
			_assembler.EmitJmp(RuntimeAmigaRequesterLabel, external: false);
			return;
		}
		_assembler.EmitWord(0x4AFC); // ILLEGAL
	}

	private void EmitSharedApplicationUnwindHelper()
	{
		// A0 is the private descriptor, A1 is the frame base and A6 holds
		// the exception context. All callee-saved registers have already been
		// captured at context+24. Change only the slots saved by this frame, then
		// restore the complete physical set from the updated snapshot. This keeps
		// every register correct before a finally/cleanup callback can run.
		var start = _assembler.Offset;
		var forward = UniqueLabel("shared_unwind_forward");
		var loop = UniqueLabel("shared_unwind_loop");
		var skip = UniqueLabel("shared_unwind_skip");
		_assembler.AlignWord();
		_assembler.Mark(RuntimeSharedApplicationUnwindHelperLabel);
		// Eleven mask bits and at most 44 saved bytes. Frame sizes stay full width.
		_assembler.EmitWord(0x3028); // MOVE.W 10(A0),D0 register mask
		_assembler.EmitWord(0x000A);
		_assembler.EmitWord(0xD3D0); // ADDA.L (A0),A1 saved-register base
		_assembler.EmitWord(0x3628); // MOVE.W 6(A0),D3 saved bytes
		_assembler.EmitWord(0x0006);
		_assembler.EmitWord(0x7404); // MOVEQ #4,D2 forward source stride
		_assembler.EmitWord(0x0C43); // CMPI.W #12,D3
		_assembler.EmitWord(0x000C);
		_assembler.EmitBranch(M68kCondition.GreaterOrEqual, forward);
		// One/two scalar saves use reversed frame slots. Start at the final slot
		// and traverse backwards while scanning mask bits in register order.
		_assembler.EmitWord(0xD2C3); // ADDA.W D3,A1
		_assembler.EmitWord(0x5989); // SUBQ.L #4,A1
		_assembler.EmitWord(0x74FC); // MOVEQ #-4,D2 reverse source stride
		_assembler.Mark(forward);
		_assembler.EmitWord(0x41EE); // LEA 24(A6),A0 first snapshot slot
		_assembler.EmitWord(checked((ushort)ExceptionContextBytes));
		_assembler.EmitWord(0x760A); // MOVEQ #10,D3, eleven registers
		_assembler.Mark(loop);
		_assembler.EmitWord(0xE258); // ROR.W #1,D0 puts the next mask bit in C and preserves X
		_assembler.EmitBranch(M68kCondition.CarryClear, skip);
		_assembler.EmitWord(0x2091); // MOVE.L (A1),(A0)
		_assembler.EmitWord(0xD3C2); // ADDA.L D2,A1
		_assembler.Mark(skip);
		_assembler.EmitWord(0x5888); // ADDQ.L #4,A0, next snapshot slot
		_assembler.EmitDbra(3, loop);
		_assembler.EmitWord(0x4CE8); // MOVEM.L -44(A0),D2-D7/A2-A6
		_assembler.EmitWord(0x7CFC);
		_assembler.EmitWord(unchecked((ushort)-44));
		_assembler.EmitWord(0x4E75); // RTS
		_sharedApplicationUnwindHelperBytes = _assembler.Offset - start;
	}

	private readonly HashSet<int> _applicationExceptionFaultReasons = new();
	private readonly HashSet<int> _genericExceptionRaiseReasons = new();
	private static string ApplicationExceptionFaultLabel(int reason) => $"__c68k_exception_fault_{reason}";

	// Private restores reload the physical registers from the frame.
	// Dispatch touches only D0/D1/A0/A1 and the context pointer A6.
	// The shared mask interpreter and external collectors keep the
	// full snapshot and its existing offsets.
	private bool UseFullExceptionSnapshot => _useSharedApplicationUnwindHelper || CollectorRequiresSnapshot;

	private bool CollectorRequiresSnapshot =>
		_request.Imports.ContainsKey(M68kRuntimeImports.GcCollect) ||
		M68kCompiler.IsManagedRuntime(_request);

	private void EmitCreateExceptionCursor()
	{
		ReadOnlySpan<M68kRegister> preserved = stackalloc[]
		{
			M68kRegister.D2,
			M68kRegister.D3,
			M68kRegister.D4,
			M68kRegister.D5,
			M68kRegister.D6,
			M68kRegister.D7,
			M68kRegister.A2,
			M68kRegister.A3,
			M68kRegister.A4,
			M68kRegister.A5,
			M68kRegister.A6
		};
		if (!UseFullExceptionSnapshot) preserved = preserved[^1..]; // Only A6
		EmitPushRegisters(preserved);
		EmitAllocateFrame(ExceptionContextBytes);
		_assembler.EmitWord(0x2C4F); // MOVEA.L A7,A6 context
		EmitStoreExceptionContextRegister(M68kRegister.A0, ExceptionContextExceptionOffset);
		_assembler.EmitWord(0x43EE); // LEA saved-context-end(A6),A1
		_assembler.EmitWord(checked((ushort)(ExceptionContextBytes + (preserved.Length * 4))));
	}

	private void EmitFindUnwindSite(bool sequential)
	{
		// A miss can go straight to the unhandled path.
		_assembler.Mark(RuntimeFindUnwindSiteLabel);
		// All managed methods and their unwind sites precede runtime emission.
		if (_unwindSites.Count != 0) EmitAddressImmediateToRegister(M68kRegister.A1, MethodTableLabel);
		EmitUnwindSiteSearch(_assembler, _request.Cpu, _unwindSites.Count, UnwindSiteEntryBytes,
			_compactApplicationExceptionSites, _narrowApplicationExceptionSites, RuntimeExceptionUnhandledLabel, sequential);
	}

	// A1 addresses the count followed by fixed-size rows. D1 holds the absolute
	// resume PC. A1 points to the first matching row on a hit. For sequential
	// absolute reads it points to the descriptor immediately after the PC.
	internal static void EmitUnwindSiteSearch(M68kAssembler assembler, M68kCpuTarget cpu, int count,
		int entryBytes, bool relative, bool narrow, string missing, bool sequential)
	{
		if (sequential && (narrow || relative))
		{
			throw new ArgumentException("Sequential reads require absolute longword entries.", nameof(sequential));
		}
		if (count == 0)
		{
			assembler.EmitBranch(M68kCondition.True, missing);
			return;
		}
		if (relative)
		{
			assembler.EmitWord(0x9289); // SUB.L A1,D1 resume PC relative to table
		}
		if (narrow)
		{
			// Do not let an unrelated PC with identical low bits match a narrow key.
			assembler.EmitWord(0x3001); // MOVE.W D1,D0
			assembler.EmitWord(0x48C0); // EXT.L D0
			assembler.EmitWord(0xB280); // CMP.L D0,D1
			assembler.EmitBranch(M68kCondition.NotEqual, missing);
		}

		// SUBQ/BNE is faster per row on the 68020. A byte decrement lets
		// MOVEQ encode 128 without sign extension affecting termination.
		bool useDbra = cpu != M68kCpuTarget.M68020 && count <= 65536;
		bool byteCounter = !useDbra && count <= 128;
		// DBRA only sees the low word. On the 68000, MOVEQ for a negative
		// last index saves the table read at the top end of its range too.
		bool quick = count <= 128 || (cpu == M68kCpuTarget.M68000 && count is >= 65409 and <= 65536);
		// CMP.W/L (A1),D1 or CMP.L (A1)+,D1. Include the bytes consumed by
		// the compare when advancing to the next row after a miss.
		ushort compare = narrow ? (ushort)0xB251 : sequential ? (ushort)0xB299 : (ushort)0xB291;
		if (quick)
		{
			assembler.EmitWord(0x5889); // ADDQ.L #4,A1 past the count
			if (count == 1)
			{
				assembler.EmitWord(compare); // CMP.W/L (A1),D1
				assembler.EmitBranch(M68kCondition.NotEqual, missing);
				return;
			}
			int initial = useDbra ? count - 1 : count;
			assembler.EmitWord((ushort)(0x7000 | (initial & 255))); // MOVEQ #initial,D0
		}
		else
		{
			assembler.EmitWord(0x2019); // MOVE.L (A1)+,D0 count
			if (useDbra) assembler.EmitWord(0x5340); // SUBQ.W #1,D0
		}
		var loop = $"generated:unwind_find_loop:{assembler.Offset}";
		var found = $"generated:unwind_find_found:{assembler.Offset}";
		assembler.Mark(loop);
		assembler.EmitWord(compare); // CMP.W/L (A1),D1
		assembler.EmitBranch(M68kCondition.Equal, found);
		assembler.EmitWord(0x43E9); // LEA next-entry(A1),A1
		assembler.EmitWord(checked((ushort)(entryBytes - (sequential ? 4 : 0))));
		if (useDbra)
		{
			assembler.EmitDbra(0, loop);
		}
		else
		{
			assembler.EmitWord(byteCounter ? (ushort)0x5300 : (ushort)0x5380); // SUBQ.B/L #1,D0
			assembler.EmitBranch(M68kCondition.NotEqual, loop);
		}
		assembler.EmitBranch(M68kCondition.True, missing);
		assembler.Mark(found);
	}

	private void EmitAddUnwindStackAdjustment(int offset)
	{
		// A uniform return PC plus at most one stack argument fits ADDQ.
		if (_unwindSites.Count > 0 && _unwindSites[0].StackAdjustment is >= 1 and <= 8 and var adjustment &&
			_unwindSites.All(site => site.StackAdjustment == adjustment))
		{
			_assembler.EmitWord((ushort)(0x5080 | ((adjustment & 7) << 9))); // ADDQ.L #adjustment,D0
			return;
		}
		if (_narrowApplicationExceptionSites)
		{
			_assembler.EmitWord(0x3069); // MOVEA.W adjustment(A1),A0, sign extended
			_assembler.EmitWord(checked((ushort)offset));
			_assembler.EmitWord(0xD088); // ADD.L A0,D0
		}
		else
		{
			_assembler.EmitWord(0xD0A9); // ADD.L adjustment(A1),D0
			_assembler.EmitWord(checked((ushort)offset));
		}
	}

	private void EmitStoreExceptionContextRegister(M68kRegister register, short displacement)
	{
		if (displacement == 0 && register == M68kRegister.A0)
		{
			_assembler.EmitWord(0x2C88); // MOVE.L A0,(A6)
			return;
		}
		if (register <= M68kRegister.D7)
		{
			_assembler.EmitWord((ushort)(0x2D40 | (int)register));
		}
		else
		{
			_assembler.EmitWord((ushort)(
				0x2D48 | ((int)register - (int)M68kRegister.A0)));
		}
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitLoadExceptionContextRegister(M68kRegister register, short displacement)
	{
		if (displacement == 0 && register == M68kRegister.A0)
		{
			_assembler.EmitWord(0x2056); // MOVEA.L (A6),A0
			return;
		}
		if (register <= M68kRegister.D7)
		{
			_assembler.EmitWord((ushort)(0x202E | ((int)register << 9)));
		}
		else
		{
			_assembler.EmitWord((ushort)(
				0x206E | (((int)register - (int)M68kRegister.A0) << 9)));
		}
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitRestoreExceptionCursorRegisters()
	{
		if (!UseFullExceptionSnapshot)
		{
			_assembler.EmitWord(0x2C6E); // MOVEA.L d16(A6),A6
			_assembler.EmitWord(ExceptionContextBytes);
			return;
		}
		// Displacement addressing leaves the base unchanged during the reads.
		// A6 is the last register restored from the snapshot.
		_assembler.EmitWord(0x4CEE); // MOVEM.L d16(A6),D2-D7/A2-A6
		_assembler.EmitWord(0x7CFC);
		_assembler.EmitWord(ExceptionContextBytes);
	}

	// Keep one layout for all handlers when a finally can be entered.
	// Splitting an otherwise uniform set of unwind descriptors makes
	// dispatch larger and more expensive than the unused frame word.
	private M68kExceptionFrameKind _exceptionFrameKind;

	private void PlanCatchFrames(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions)
	{
		if (!_usesExceptionRuntime || _memoryManagement != M68kMemoryManagement.None ||
			_request.Imports.ContainsKey(M68kRuntimeImports.GcCollect) ||
			M68kCompiler.IsManagedRuntime(_request)) return;
		var kind = M68kExceptionFrameKind.Discard;
		foreach (var method in methods)
		{
			if (method.ExceptionRegions.Count == 0) continue;
			if (method.ExceptionRegions.Any(static region => !region.IsCatch)) return;
			if (method.Instructions.Any(static i => i.OpCode == OpCodes.Rethrow) ||
				method.ExceptionRegions.Any(region => !method.Instructions.Any(i =>
					i.Offset == region.HandlerOffset && i.OpCode == OpCodes.Pop)))
				kind = M68kExceptionFrameKind.Catch;
		}
		_exceptionFrameKind = kind;
		foreach (var function in functions.Values)
			if (function.HasExceptionHandlers) function.ExceptionFrameKind = kind;
	}

	private void EmitHandlerFrame()
	{
		if (_exceptionFrameKind == M68kExceptionFrameKind.Discard) return;
		EmitLoadExceptionContextRegister(M68kRegister.A0, ExceptionContextExceptionOffset);
		EmitLoadExceptionContextRegister(M68kRegister.A1, ExceptionContextFrameBaseOffset);
		_assembler.EmitWord(0x2288); // MOVE.L A0,(A1) active exception at the frame base
	}

	private void EmitStorePendingActionFromD0()
	{
		_assembler.EmitWord(0x2340); // MOVE.L D0,4(A1)
		_assembler.EmitWord(checked((ushort)RuntimeFramePendingActionOffset));
	}

	private void EmitAmigaUnhandledExceptionRequester()
	{
		if (!UsesAmigaUnhandledExceptionRequester)
		{
			return;
		}

		var crash = UniqueLabel("amiga_unhandled_crash");

		_assembler.AlignWord();
		_assembler.Mark(RuntimeAmigaRequesterLabel);
		_assembler.EmitWord(0x2C78); // MOVEA.L 4.W,A6
		_assembler.EmitWord(0x0004);
		_assembler.EmitWord(0x43FA); // LEA intuition.library(PC),A1
		_assembler.EmitPcRelativeWord(RuntimeIntuitionNameLabel);
		_assembler.EmitWord(0x7000); // MOVEQ #0,D0
		_assembler.EmitWord(0x4EAE); // JSR -552(A6)
		_assembler.EmitWord(unchecked((ushort)-552));
		_assembler.EmitWord(0x4A80); // TST.L D0
		_assembler.EmitBranch(M68kCondition.Equal, crash);
		_assembler.EmitWord(0x2C40); // MOVEA.L D0,A6

		_assembler.EmitWord(0x91C8); // SUBA.L A0,A0
		_assembler.EmitWord(0x43FA); // LEA body(PC),A1
		_assembler.EmitPcRelativeWord(RuntimeRequesterBodyLabel);
		_assembler.EmitWord(0x45FA); // LEA exit(PC),A2
		_assembler.EmitPcRelativeWord(RuntimeRequesterExitLabel);
		_assembler.EmitWord(0x47FA); // LEA freeze(PC),A3
		_assembler.EmitPcRelativeWord(RuntimeRequesterFreezeLabel);
		_assembler.EmitWord(0x7000); // MOVEQ #0,D0
		_assembler.EmitWord(0x7200); // MOVEQ #0,D1
		_assembler.EmitWord(0x243C); // MOVE.L #320,D2
		_assembler.EmitLong(320);
		_assembler.EmitWord(0x7648); // MOVEQ #72,D3
		_assembler.EmitWord(0x4EAE); // JSR -348(A6)
		_assembler.EmitWord(unchecked((ushort)-348));

		_assembler.EmitWord(0x2F00); // MOVE.L D0,-(A7)
		_assembler.EmitWord(0x224E); // MOVEA.L A6,A1
		_assembler.EmitWord(0x2C78); // MOVEA.L 4.W,A6
		_assembler.EmitWord(0x0004);
		_assembler.EmitWord(0x4EAE); // JSR -414(A6)
		_assembler.EmitWord(unchecked((ushort)-414));
		_assembler.EmitWord(0x201F); // MOVE.L (A7)+,D0
		_assembler.EmitBranch(M68kCondition.Equal, crash);

		if (M68kCompiler.IsManagedRuntime(_request))
		{
			EmitRuntimeJsr(RuntimeShutdownTarget, M68kRuntimeImports.GcShutdown);
		}
		_assembler.EmitWord(0x2E79); // MOVEA.L initial-stack,A7
		_assembler.EmitAddress(RuntimeInitialStackLabel);
		_assembler.EmitWord(0x7014); // MOVEQ #20,D0
		_assembler.EmitWord(0x4E75); // RTS

		_assembler.Mark(crash);
		_assembler.EmitWord(0x4AFC); // ILLEGAL
	}

	private void EmitAmigaUnhandledExceptionRequesterData()
	{
		if (!UsesAmigaUnhandledExceptionRequester)
		{
			return;
		}

		_assembler.AlignWord();
		_assembler.Mark(RuntimeInitialStackLabel);
		_assembler.EmitLong(0);
		EmitIntuiText(
			RuntimeRequesterBodyLabel,
			RuntimeRequesterBodyTextLabel,
			left: 6,
			top: 4);
		EmitIntuiText(
			RuntimeRequesterExitLabel,
			RuntimeRequesterExitTextLabel,
			left: 0,
			top: 0);
		EmitIntuiText(
			RuntimeRequesterFreezeLabel,
			RuntimeRequesterFreezeTextLabel,
			left: 0,
			top: 0);
		EmitRuntimeCString(
			RuntimeIntuitionNameLabel,
			"intuition.library");
		EmitRuntimeCString(
			RuntimeRequesterBodyTextLabel,
			"Unhandled managed exception.");
		EmitRuntimeCString(RuntimeRequesterExitTextLabel, "Exit");
		EmitRuntimeCString(RuntimeRequesterFreezeTextLabel, "Freeze");
	}

	private void EmitIntuiText(string label, string textLabel, short left, short top)
	{
		_assembler.AlignWord();
		_assembler.Mark(label);
		_assembler.EmitWord(0x0100); // FrontPen=1, BackPen=0
		_assembler.EmitWord(0); // DrawMode=JAM1, alignment padding
		_assembler.EmitWord(unchecked((ushort)left));
		_assembler.EmitWord(unchecked((ushort)top));
		_assembler.EmitLong(0); // Default font.
		_assembler.EmitAddress(textLabel);
		_assembler.EmitLong(0); // No next IntuiText.
	}

	private void EmitRuntimeCString(string label, string value)
	{
		_assembler.AlignWord();
		_assembler.Mark(label);
		foreach (var character in value)
		{
			_assembler.EmitByte(checked((byte)character));
		}
		_assembler.EmitByte(0);
	}

	private void EmitExceptionTypeMatchRuntime(string? nextCatch = null)
	{
		var loop = UniqueLabel("eh_type_match_loop");
		var match = UniqueLabel("eh_type_match_yes");
		var noMatch = nextCatch ?? UniqueLabel("eh_type_match_no");

		_assembler.AlignWord();
		_assembler.Mark(RuntimeExceptionTypeMatchLabel);
		_assembler.EmitWord(0x2050); // MOVEA.L (A0),A0
		_assembler.Mark(loop);
		_assembler.EmitWord(0xB1C9); // CMPA.L A1,A0
		_assembler.EmitBranch(M68kCondition.Equal, match);
		EmitMoveRegister(M68kRegister.A0, M68kRegister.D0);
		_assembler.EmitBranch(M68kCondition.Equal, noMatch);
		_assembler.EmitWord(0x2068); // MOVEA.L 8(A0),A0
		_assembler.EmitWord(0x0008);
		_assembler.EmitBranch(M68kCondition.True, loop);
		_assembler.Mark(match);
		if (nextCatch is not null) return;

		// The private helper returns Z alongside D0. The null-parent MOVE.L
		// already returned zero, and RTS preserves both results.
		_assembler.EmitWord(0x7001); // MOVEQ #1,D0
		_assembler.Mark(noMatch);
		_assembler.EmitWord(0x4E75); // RTS
	}

	private void EmitExceptionEndFinallyRuntime()
	{
		var valid = UniqueLabel("eh_endfinally_valid");

		_assembler.AlignWord();
		_assembler.Mark(RuntimeExceptionEndFinallyLabel);
		EmitLoadRegisterFromStack(
			M68kRegister.A1,
			RuntimeFramePendingActionOffset);
		EmitMoveRegister(M68kRegister.A1, M68kRegister.D0);
		_assembler.EmitBranch(M68kCondition.NotEqual, valid);
		_assembler.EmitWord(0x4AFC); // ILLEGAL
		_assembler.Mark(valid);
		EmitLoadRegisterFromStack(
			M68kRegister.A0,
			RuntimeFrameActiveExceptionOffset);
		_assembler.EmitWord(0x4ED1); // JMP (A1)
	}

	private void EmitExceptionStateActions(bool needsDescriptor)
	{
		var restoreAndJump = UniqueLabel("eh_restore_and_jump");
		bool hasCatch = false, hasFinally = false;
		// Include any suffixes the state walk below might discover.
		bool singleTypeTest = _exceptionStates.Values.SelectMany(static state => state.Groups)
			.Sum(static group => group.Regions.Count(static entry =>
				entry.Region.IsCatch && !entry.Region.CatchType.IsNil)) == 1;
		var shareActions = UsesApplicationSizeOptimizations &&
			_request.CodeSizeOptimizations!.CompactApplicationExceptionRuntime;
		var sharedFinally = shareActions && _exceptionStates.Values.Count(state =>
			state.Groups[0].Regions.Any(entry => entry.Region.IsFinally)) >= 2
			? UniqueLabel("eh_enter_finally") : null;
		var sharedCatch = shareActions && _exceptionFrameKind != M68kExceptionFrameKind.Discard && _exceptionStates.Values.Sum(state =>
			state.Groups[0].Regions.Count(entry => entry.Region.IsCatch)) >= 2
			? UniqueLabel("eh_enter_catch") : null;
		// Registering a state's suffix can introduce a parent state which also
		// needs a concrete action table.  Drain the growing set rather than
		// iterating a one-time snapshot, otherwise generated frame-state labels
		// can be referenced without ever being emitted.
		var emittedStates = new HashSet<string>(StringComparer.Ordinal);
		while (true)
		{
			var state = _exceptionStates.Values.FirstOrDefault(
				candidate => emittedStates.Add(candidate.Label));
			if (state is null)
			{
				break;
			}

			var group = state.Groups[0];
			var suffix = RegisterExceptionState(
				state.Method,
				state.Groups.RemoveAt(0));

			_assembler.AlignWord();
			_assembler.Mark(state.Label);
			foreach (var entry in group.Regions.Where(static item => item.Region.IsCatch))
			{
				var nextCatch = UniqueLabel("eh_next_catch");
				if (!entry.Region.CatchType.IsNil)
				{
					EmitLoadExceptionContextRegister(
						M68kRegister.A0,
						ExceptionContextExceptionOffset);
					EmitRuntimeTypeAddress(
						M68kRegister.A1,
						entry.Region.CatchType,
						state.Method);
					if (singleTypeTest)
					{
						EmitExceptionTypeMatchRuntime(nextCatch);
					}
					else
					{
						_assembler.EmitBsr(RuntimeExceptionTypeMatchLabel);
						_assembler.EmitBranch(M68kCondition.Equal, nextCatch);
					}
				}

				hasCatch = true;
				EmitAddressImmediateToRegister(M68kRegister.D1,
					ControlFlowTargetLabel(state.Method, entry.Region.HandlerOffset));
				if (sharedCatch is null) EmitHandlerFrame();
				_assembler.EmitJmp(sharedCatch ?? restoreAndJump, external: false);
				if (!entry.Region.CatchType.IsNil) _assembler.Mark(nextCatch);
			}

			var finallyRegion = group.Regions
				.Select(static entry => entry.Region)
				.FirstOrDefault(static region => region.IsFinally);
			if (finallyRegion is not null)
			{
				hasFinally = true;
				var resume = RegisterExceptionResumeAction(state.Method, suffix);
				EmitAddressImmediateToRegister(M68kRegister.D1,
					ControlFlowTargetLabel(state.Method, finallyRegion.HandlerOffset));
				if (sharedFinally is null)
				{
					EmitHandlerFrame();
					_assembler.EmitWord(0x237C); // MOVE.L #resume,4(A1)
					_assembler.EmitAddress(resume);
					_assembler.EmitWord(checked((ushort)RuntimeFramePendingActionOffset));
				}
				else
				{
					EmitAddressImmediateToRegister(M68kRegister.D0, resume);
				}
				_assembler.EmitJmp(sharedFinally ?? restoreAndJump, external: false);
				continue;
			}

			_assembler.EmitJmp(suffix ?? RuntimeExceptionUnwindFrameLabel, external: false);
		}

		if (sharedFinally is not null)
		{
			_assembler.AlignWord();
			_assembler.Mark(sharedFinally);
			EmitHandlerFrame();
			EmitStorePendingActionFromD0();
			if (sharedCatch is not null) _assembler.EmitJmp(restoreAndJump, external: false);
		}
		if (sharedCatch is not null)
		{
			_assembler.AlignWord();
			_assembler.Mark(sharedCatch);
			EmitHandlerFrame();
		}
		if (hasCatch || hasFinally)
		{
			_assembler.AlignWord();
			_assembler.Mark(restoreAndJump);
			// Both handlers enter at the frame base. The catch value already
			// lives in the active-exception slot. Only a finally needs a
			// pending action, which is set on every path into that handler.
			if (_exceptionFrameKind == M68kExceptionFrameKind.Discard)
			{
				_assembler.EmitWord(0x2E6E); // MOVEA.L frameBase(A6),A7
				_assembler.EmitWord(checked((ushort)ExceptionContextFrameBaseOffset));
			}
			else
				_assembler.EmitWord(0x2E49); // MOVEA.L A1,A7
			EmitRestoreExceptionCursorRegisters();
			_assembler.EmitWord(0x2241); // MOVEA.L D1,A1
			_assembler.EmitWord(0x4ED1); // JMP (A1)
		}

		foreach (var action in _exceptionResumeActions.Values)
		{
			_assembler.AlignWord();
			_assembler.Mark(action.Label);
			if (needsDescriptor)
				EmitAddressImmediateToRegister(M68kRegister.D0, RuntimeMethodDescriptorLabel(action.Method));
			if (action.StateLabel is null)
			{
				EmitImmediateToRegister(M68kRegister.D1, 0);
			}
			else
			{
				EmitAddressImmediateToRegister(M68kRegister.D1, action.StateLabel);
			}
			_assembler.EmitJmp(RuntimeExceptionResumeLabel, external: false);
		}
	}

	private string RegisterExceptionResumeAction(CilMethod method, string? stateLabel)
	{
		var key = (method.Identity, stateLabel);
		if (!_exceptionResumeActions.TryGetValue(key, out var action))
		{
			action = new ExceptionResumeAction(
				method,
				stateLabel,
				UniqueLabel("eh_resume_action"));
			_exceptionResumeActions.Add(key, action);
		}
		return action.Label;
	}

	private void EmitNormalLeaveActions()
	{
		foreach (var chain in _normalLeaveChains.Values)
		{
			for (var index = 1; index < chain.FinallyRegions.Length; index++)
			{
				_assembler.AlignWord();
				_assembler.Mark(NormalLeaveNextActionLabel(chain, index));
				EmitAddressImmediateToFrame(
					NormalLeaveNextActionLabel(chain, index + 1),
					RuntimeFramePendingActionOffset);
				_assembler.EmitJmp(
					ControlFlowTargetLabel(
						chain.Method,
						chain.FinallyRegions[index].HandlerOffset),
					external: false);
			}
		}
	}

	private void EmitRuntimeFrameStateAddress(string? label)
	{
		if (label is null)
		{
			EmitImmediateToFrame(0, RuntimeFrameStateOffset);
		}
		else
		{
			EmitAddressImmediateToFrame(label, RuntimeFrameStateOffset);
		}
	}

	private void EmitRestoreRuntimeFrameStack()
	{
		_assembler.EmitWord(0x2E6D); // MOVEA.L d16(A5),A7
		_assembler.EmitWord(unchecked((ushort)RuntimeFrameBaseOffset));
	}

	private void EmitRuntimeFrameImmediate(int value, short displacement)
	{
		if (value == 0)
		{
			_assembler.EmitWord(0x42AD); // CLR.L d16(A5)
			_assembler.EmitWord(unchecked((ushort)displacement));
			return;
		}

		_assembler.EmitWord(0x2B7C); // MOVE.L #value,d16(A5)
		_assembler.EmitLong(unchecked((uint)value));
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitRuntimeFrameAddress(string label, short displacement)
	{
		_assembler.EmitWord(0x2B7C); // MOVE.L #label,d16(A5)
		_assembler.EmitAddress(label);
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitStoreRuntimeFrameRegister(
		M68kRegister register,
		short displacement)
	{
		if (register <= M68kRegister.D7)
		{
			_assembler.EmitWord((ushort)(0x2B40 | (int)register));
		}
		else
		{
			var index = (int)register - (int)M68kRegister.A0;
			_assembler.EmitWord((ushort)(0x2B48 | index));
		}
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitLoadRuntimeFrameRegister(
		M68kRegister register,
		short displacement)
	{
		if (register <= M68kRegister.D7)
		{
			_assembler.EmitWord((ushort)(0x202D | ((int)register << 9)));
		}
		else
		{
			var index = (int)register - (int)M68kRegister.A0;
			_assembler.EmitWord((ushort)(0x206D | (index << 9)));
		}
		_assembler.EmitWord(unchecked((ushort)displacement));
	}

	private void EmitRuntimeTypeAddress(M68kRegister register, string typeName)
	{
		RegisterRuntimeTypeDescriptor(typeName);
		var index = (int)register - (int)M68kRegister.A0;
		_assembler.EmitWord((ushort)(0x207C | (index << 9)));
		_assembler.EmitAddress(RuntimeTypeDescriptorLabel(typeName));
	}

	private void EmitRuntimeTypeAddress(
		M68kRegister register,
		EntityHandle handle,
		CilMethod owner)
	{
		RegisterRuntimeTypeDescriptor(handle, owner);
		var index = (int)register - (int)M68kRegister.A0;
		_assembler.EmitWord((ushort)(0x207C | (index << 9)));
		_assembler.EmitAddress(TypeDescriptorLabel(handle, owner));
	}

	private void EmitRuntimeObjectAddress(M68kRegister register, string typeName)
	{
		RegisterRuntimeTypeDescriptor(typeName);
		_runtimeExceptionObjectTypes.Add(typeName);
		var index = (int)register - (int)M68kRegister.A0;
		_assembler.EmitWord((ushort)(0x207C | (index << 9)));
		_assembler.EmitAddress(RuntimeExceptionObjectLabel(typeName));
	}

	private void EmitCompareImmediateLong(M68kRegister register, int value)
	{
		if (register > M68kRegister.D7)
		{
			throw new ArgumentOutOfRangeException(nameof(register));
		}

		_assembler.EmitWord((ushort)(0x0C80 | (int)register)); // CMPI.L #value,Dn
		_assembler.EmitLong(unchecked((uint)value));
	}

	private void EmitDetermineExceptionReason()
	{
		var done = UniqueLabel("eh_reason_done");
		foreach (var mapping in ExceptionReasonMappings
			.Where(mapping =>
				_exceptionRaiseReasons.Contains(mapping.Reason) ||
				_runtimeExceptionObjectTypes.Contains(mapping.TypeName))
			.DistinctBy(static mapping => mapping.TypeName))
		{
			var reason = mapping.TypeName == "System.NullReferenceException"
				? 1
				: mapping.Reason;
			var next = UniqueLabel("eh_reason_next");
			_assembler.EmitWord(0xB1FC); // CMPA.L #object,A0
			_assembler.EmitAddress(RuntimeExceptionObjectLabel(mapping.TypeName));
			_assembler.EmitBranch(M68kCondition.NotEqual, next);
			EmitImmediateToRegister(M68kRegister.D0, reason);
			_assembler.EmitBranch(M68kCondition.True, done);
			_assembler.Mark(next);
		}
		EmitImmediateToRegister(M68kRegister.D0, 0);
		_assembler.Mark(done);
	}

	private void RegisterRuntimeTypeDescriptor(EntityHandle handle, CilMethod owner)
	{
		if (handle.IsNil)
		{
			return;
		}

		if (handle.Kind == HandleKind.TypeDefinition)
		{
			var layout = _module.GetTypeLayout(owner, (TypeDefinitionHandle)handle);
			_usedTypeLayouts.TryAdd(layout.Identity, layout);
			return;
		}

		RegisterRuntimeTypeDescriptor(_module.GetTypeDisplayName(handle, owner));
	}

	private void RegisterRuntimeTypeDescriptor(string typeName)
	{
		_runtimeTypeDescriptors.Add(typeName);
		var baseType = RuntimeDescriptorBase(typeName);
		if (baseType is not null)
		{
			RegisterRuntimeTypeDescriptor(baseType);
		}
	}

	private void PrepareRuntimeTypeDescriptors(IReadOnlyList<CilMethod> methods)
	{
		if (_stringLiterals.Count != 0 || _usesDynamicStrings || _arrayTypes.Count != 0)
		{
			RegisterRuntimeTypeDescriptor("System.Object");
		}

		if (_usesExceptionRuntime)
		{
			RegisterRuntimeTypeDescriptor("System.Exception");
			foreach (var typeName in ExceptionReasonMappings
				.Where(mapping => _exceptionRaiseReasons.Contains(mapping.Reason))
				.Select(static mapping => mapping.TypeName)
				.Distinct(StringComparer.Ordinal))
			{
				RegisterRuntimeTypeDescriptor(typeName);
			}
		}

		var pending = new Queue<CilTypeLayout>(
			_usedTypeLayouts.Values
				.Concat(_constructedTypeDescriptors.Values.Select(static item => item.Layout))
				.DistinctBy(static layout => layout.Identity));
		while (pending.TryDequeue(out var layout))
		{
			if (_module.GetExperimentalListBase(layout) is { } listBase)
			{
				_constructedTypeDescriptors.TryAdd(listBase.ConstructedType!.DisplayName, (listBase.ConstructedType, listBase));
				if (_usedTypeLayouts.TryAdd(listBase.Identity, listBase)) pending.Enqueue(listBase);
			}
			if (_module.GetExperimentalCharacterMemoryManagerBase(layout) is { } memoryBase)
			{
				_constructedTypeDescriptors.TryAdd(memoryBase.ConstructedType!.DisplayName, (memoryBase.ConstructedType, memoryBase));
				if (_usedTypeLayouts.TryAdd(memoryBase.Identity, memoryBase)) pending.Enqueue(memoryBase);
			}
			var baseType = _module.GetBaseType(layout);
			if (baseType.IsNil)
			{
				continue;
			}
			if (baseType.Kind == HandleKind.TypeDefinition)
			{
				var baseHandle = (TypeDefinitionHandle)baseType;
				var baseLayout = _module.GetTypeLayout(layout, baseHandle);
				if (_usedTypeLayouts.TryAdd(baseLayout.Identity, baseLayout))
				{
					pending.Enqueue(baseLayout);
				}
			}
			else if (baseType.Kind == HandleKind.TypeReference)
			{
				RegisterRuntimeTypeDescriptor(_module.GetTypeDisplayName(baseType, layout));
				if (_module.GetExperimentalCultureBase(layout) is { } cultureBase &&
					_usedTypeLayouts.TryAdd(cultureBase.Identity, cultureBase))
				{
					pending.Enqueue(cultureBase);
				}
			}
		}
	}

	private void EmitTypeDescriptorBase(CilTypeLayout layout)
	{
		if (_module.GetExperimentalListBase(layout) is { } listBase)
		{
			_assembler.EmitAddress(ConstructedTypeDescriptorLabel(listBase, listBase.ConstructedType!));
			return;
		}
		if (_module.GetExperimentalCharacterMemoryManagerBase(layout) is { } memoryBase)
		{
			_assembler.EmitAddress(ConstructedTypeDescriptorLabel(memoryBase, memoryBase.ConstructedType!));
			return;
		}
		var baseType = _module.GetBaseType(layout);
		if (baseType.IsNil)
		{
			_assembler.EmitLong(0);
		}
		else if (baseType.Kind == HandleKind.TypeDefinition)
		{
			_assembler.EmitAddress(TypeDescriptorLabel(
				_module.GetTypeLayout(layout, (TypeDefinitionHandle)baseType)));
		}
		else if (baseType.Kind == HandleKind.TypeReference)
		{
			_assembler.EmitAddress(RuntimeTypeDescriptorLabel(
				_module.GetTypeDisplayName(baseType, layout)));
		}
		else
		{
			_assembler.EmitLong(0);
		}
	}

	private void EmitRuntimeTypeDescriptorData()
	{
		foreach (var typeName in _runtimeTypeDescriptors.Order(StringComparer.Ordinal))
		{
			if (_usedTypeLayouts.Values.Any(layout =>
				layout.DisplayName == typeName && IsCoreLibRuntimeDescriptorAlias(layout)))
				continue;
			_assembler.AlignWord();
			_assembler.Mark(RuntimeTypeDescriptorLabel(typeName));
			_assembler.EmitLong(8);
			_assembler.EmitLong(0);
			var baseType = RuntimeDescriptorBase(typeName);
			if (baseType is null)
			{
				_assembler.EmitLong(0);
			}
			else
			{
				_assembler.EmitAddress(RuntimeTypeDescriptorLabel(baseType));
			}
			_assembler.EmitLong(0); // No compiler-managed vtable.
			_assembler.EmitLong(0); // No compiler-managed interface map.
			EmitEmptyClassFinalizerDescriptorEntry();
		}

		if (!_usesExceptionRuntime)
		{
			return;
		}

		var exceptionTypes = ExceptionReasonMappings
			.Where(mapping => _exceptionRaiseReasons.Contains(mapping.Reason))
			.Select(static mapping => mapping.TypeName)
			.Concat(_runtimeExceptionObjectTypes)
			.Append("System.Exception")
			.Distinct(StringComparer.Ordinal);
		foreach (var typeName in exceptionTypes)
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeExceptionObjectLabel(typeName));
			_assembler.EmitAddress(RuntimeTypeDescriptorLabel(typeName));
			_assembler.EmitLong(8);
		}
	}

	// Catch clauses and allocated CoreLib exceptions share one descriptor.
	// Object array checks also need the same root identity for CoreLib classes
	// whose base is a local Object TypeDef and classes whose base is a TypeRef.
	// StringBuilder casts must use its allocated descriptor as well.
	private bool IsCoreLibRuntimeDescriptorAlias(CilTypeLayout layout) =>
		(_module.FrameworkImplementationPack?.EnableUnlistedManagedBodies == true ||
		 _module.FrameworkImplementationPack?.IsPinnedStringBuilderInput == true &&
		 (layout.DisplayName is "System.Object" or "System.Text.StringBuilder" ||
		  StringBuilderExceptionSurface.Members.Any(member => member.DeclaringType.FullMetadataName == layout.DisplayName))) &&
		layout.ModuleName == "System.Private.CoreLib" &&
		_runtimeTypeDescriptors.Contains(layout.DisplayName);

	// Unobserved intermediate descriptors need no space in the image.
	// Registration and emission use the same test. A later reference to
	// the intermediate type restores its link before serialization.
	private string? RuntimeDescriptorBase(string name)
	{
		var parent = RuntimeBaseTypeName(name);
		if (name is "System.OverflowException" or "System.ArgumentException" &&
			parent != null && !_runtimeTypeDescriptors.Contains(parent))
			return RuntimeBaseTypeName(parent);
		return parent;
	}

	private static string? RuntimeBaseTypeName(string typeName) =>
		typeName switch
		{
			"System.Object" => null,
			"System.RuntimeType" => "System.Reflection.TypeInfo",
			"System.Reflection.TypeInfo" => "System.Type",
			"System.Type" => "System.Reflection.MemberInfo",
			"System.Reflection.MemberInfo" => "System.Object",
			"System.Delegate" => "System.Object",
			"System.MulticastDelegate" => "System.Delegate",
			"System.ValueType" => "System.Object",
			"System.Enum" => "System.ValueType",
			"System.Exception" => "System.Object",
			"System.SystemException" => "System.Exception",
			"System.ArithmeticException" => "System.SystemException",
			"System.DivideByZeroException" or
			"System.OverflowException" => "System.ArithmeticException",
			"System.NullReferenceException" or
			"System.IndexOutOfRangeException" => "System.SystemException",
			"System.OutOfMemoryException" or
			"System.InvalidOperationException" or
			"System.IO.IOException" or
			"System.UnauthorizedAccessException" or
			"System.Collections.Generic.KeyNotFoundException" or
			"System.InvalidCastException" or
			"System.ArrayTypeMismatchException" => "System.SystemException",
			"System.ArgumentException" => "System.SystemException",
			"System.ArgumentOutOfRangeException" => "System.ArgumentException",
			"System.ArgumentNullException" => "System.ArgumentException",
			"System.IO.DirectoryNotFoundException" or
			"System.IO.FileNotFoundException" => "System.IO.IOException",
			"System.FormatException" => "System.SystemException",
			"System.TypeInitializationException" => "System.SystemException",
			_ => "System.Exception"
		};

	private string RuntimeMethodDescriptorLabel(CilMethod method) =>
		$"runtime:method-descriptor:{ModuleLabelPrefix(method.ModuleName)}{MetadataTokens.GetToken(method.Handle):X8}" +
		ConstructionLabelSuffix(method.Construction);

	private string RuntimeMethodUnwindRestoreLabel(CilMethod method) =>
		$"runtime:method-unwind-restore:{ModuleLabelPrefix(method.ModuleName)}{MetadataTokens.GetToken(method.Handle):X8}" +
		ConstructionLabelSuffix(method.Construction);

	private static string RuntimeRootMapLabel(int index) =>
		$"runtime:root-map:{index}";

	private static string RuntimeTypeDescriptorLabel(string typeName) =>
		$"runtime:type-descriptor:{typeName}";

	private string TypeDescriptorLabel(EntityHandle handle, CilMethod owner) =>
		handle.Kind == HandleKind.TypeDefinition
			? TypeDescriptorLabel(_module.GetTypeLayout(owner, (TypeDefinitionHandle)handle))
			: RuntimeTypeDescriptorLabel(_module.GetTypeDisplayName(handle, owner));

	private static string RuntimeExceptionObjectLabel(string typeName) =>
		$"runtime:exception-object:{typeName}";

	private const string RuntimeExceptionRaiseLabel = "__c68k_exception_raise";
	private const string RuntimeExceptionResumeLabel = "__c68k_exception_resume";
	private const string RuntimeExceptionDispatchLabel = "__c68k_exception_dispatch";
	private const string RuntimeExceptionJumpStateLabel = "__c68k_exception_jump_state";
	private const string RuntimeExceptionUnwindFrameLabel = "__c68k_exception_unwind_frame";
	private const string RuntimeExceptionUnhandledLabel = "__c68k_exception_unhandled";
	private const string RuntimeExceptionTypeMatchLabel = "__c68k_exception_type_match";
	private const string RuntimeExceptionEndFinallyLabel = "__c68k_exception_endfinally";
	private const string RuntimeFindUnwindSiteLabel = "__c68k_find_unwind_site";
	private const string RuntimeAmigaRequesterLabel = "__c68k_amiga_unhandled_requester";

	private const short ExceptionContextExceptionOffset = 0;
	private const short ExceptionContextFrameBaseOffset = 12;
	private const short ExceptionContextDescriptorOffset = 16;
	private const int ExceptionContextBytes = 24;
	private const string RuntimeInitialStackLabel = "runtime:amiga-initial-stack";
	private const string RuntimeIntuitionNameLabel = "runtime:amiga-intuition-name";
	private const string RuntimeRequesterBodyLabel = "runtime:amiga-requester-body";
	private const string RuntimeRequesterExitLabel = "runtime:amiga-requester-exit";
	private const string RuntimeRequesterFreezeLabel = "runtime:amiga-requester-freeze";
	private const string RuntimeRequesterBodyTextLabel = "runtime:amiga-requester-body-text";
	private const string RuntimeRequesterExitTextLabel = "runtime:amiga-requester-exit-text";
	private const string RuntimeRequesterFreezeTextLabel = "runtime:amiga-requester-freeze-text";
}
