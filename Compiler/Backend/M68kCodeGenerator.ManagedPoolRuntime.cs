/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private void EmitGcConfigData()
	{
		_assembler.AlignWord();
		_assembler.Mark(GcConfigLabel);
		_assembler.EmitLong((uint)_memoryManagement);
		_assembler.EmitLong((uint)M68kCompiler.GetEffectiveGcSweepStrategy(_request));
		_assembler.Mark(GcConfigHeapStartLabel);
		_assembler.EmitLong(UsesAmigaManagedPoolArena ? 0 : _request.Heap.StartAddress);
		_assembler.Mark(GcConfigHeapSizeLabel);
		_assembler.EmitLong(_request.Heap.Size);
		_assembler.EmitLong(_request.GcTelemetry.StaleBytesThreshold);
		_assembler.EmitLong(_request.GcTelemetry.StaleBlocksThreshold);
		_assembler.EmitLong(_request.GcTelemetry.IntervalTicks);
	}

	private void EmitManagedPoolRuntimeData()
	{
		_assembler.AlignWord();
		if (UsesAmigaManagedPoolArena)
		{
			_assembler.Mark(GcArenaBaseLabel);
			_assembler.EmitLong(0);
		}

		_assembler.Mark(GcStaticRootsLabel);
		var staticRoots = _staticFields.Values
			.Where(static field => field.IsStatic && field.Type.IsReference)
			.OrderBy(static field =>
				System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(field.Handle))
			.ThenBy(
				static field => field.ConstructedDeclaringType?.DisplayName,
				StringComparer.Ordinal)
			.ToArray();
		_assembler.EmitLong((uint)staticRoots.Length);
		foreach (var field in staticRoots)
		{
			_assembler.EmitAddress(StaticFieldLabel(field));
		}
	}

	private string EmitEntryAdapter(
		CilMethod entry,
		bool usesManagedRuntime,
		bool usesAmigaStartupArguments,
		bool usesExceptionRuntime,
		bool entryFollowsAdapter)
	{
		const string label = "entry:managed";
		var usesManagedLifecycle = _managedLifecycles.Count != 0;
		var wrapsEntry = usesManagedRuntime || usesManagedLifecycle || UsesResidentInvocationContext;
		_assembler.AlignWord();
		_assembler.Mark(label);
		if (UsesAmigaUnhandledExceptionRequester)
		{
			_assembler.EmitWord(0x23CF); // MOVE.L A7,initial-stack
			_assembler.EmitAddress(RuntimeInitialStackLabel);
		}
		var returnType = entry.Signature.ReturnType;
		// Releasing a stack-backed context changes only A7. Results need
		// temporaries only when cleanup calls can clobber the private ABI.
		var cleanupClobbersResult = usesManagedRuntime || usesManagedLifecycle ||
			UsesResidentHeapInvocationContext || _usesFinalizers;
		var preservesScalarResult =
			cleanupClobbersResult &&
			!returnType.IsVoid &&
			!Is64BitScalar(returnType) &&
			!IsInternalAddressReturn(returnType);
		var preservesAddressResult = cleanupClobbersResult && IsInternalAddressReturn(returnType);
		var preservesWideResult = cleanupClobbersResult && Is64BitScalar(returnType);
		var preservesStartupArguments = usesAmigaStartupArguments &&
			(usesManagedRuntime || usesManagedLifecycle || UsesResidentHeapInvocationContext ||
				_usedPlatformBases.Values.Any(platformBase =>
					IsMaterializedPlatformBase(platformBase) &&
					RequiresPlatformBaseInitialization(platformBase) &&
					(platformBase.Binding.BaseSource == M68kExternalBaseSource.CachedPointer
						? platformBase.Binding.CacheRegister
						: platformBase.Binding.BaseRegister) is M68kRegister.D0 or M68kRegister.A0));
		var needsD2 = preservesStartupArguments ||
			preservesScalarResult ||
			preservesWideResult;
		var needsD3 = preservesWideResult;
		var needsA2 = preservesStartupArguments || preservesAddressResult;
		var residentAllocationFailed = UsesResidentHeapInvocationContext
			? UniqueLabel("resident_context_allocation_failed")
			: null;
		if (wrapsEntry)
		{
			// D0/D1/A0/A1 are volatile in the private ABI. Only the result
			// registers that the entry method actually uses need a callee-saved
			// temporary while target and runtime shutdown hooks run.
			if (needsD2)
			{
				EmitPushRegister(M68kRegister.D2);
			}
			if (needsD3)
			{
				EmitPushRegister(M68kRegister.D3);
			}
			if (needsA2)
			{
				EmitPushRegister(M68kRegister.A2);
			}
			if (preservesStartupArguments)
			{
				// AllocMem returns its block in D0, so preserve the process
				// startup pair before an oversized resident context can take the
				// Exec allocation path.
				EmitMoveRegister(M68kRegister.D0, M68kRegister.D2);
				EmitMoveRegister(M68kRegister.A0, M68kRegister.A2);
			}
			if (UsesResidentInvocationContext)
			{
				EmitCreateResidentInvocationContext(residentAllocationFailed!);
			}
		}
		EmitInitializePlatformBases();
		if (usesManagedRuntime)
		{
			EmitAllocateAmigaManagedPoolArena();
			if (UsesBuiltInManagedPool)
			{
				EmitAddressImmediateToRegister(M68kRegister.D0, GcConfigLabel);
				_assembler.EmitJsr(RuntimeInitLabel, external: false);
			}
			else
			{
				_assembler.EmitWord(0x2F3C); // MOVE.L #gc-config,-(A7)
				_assembler.EmitAddress(GcConfigLabel);
				EmitRuntimeJsr(RuntimeInitLabel, M68kRuntimeImports.GcInit);
				EmitDiscardStackArguments(1);
			}
			_loadedPlatformBase = null;
			EmitRequireNonNull();
			if (_usesFinalizers && _managedPoolRuntime is { } finalizerRuntime)
			{
				_assembler.EmitCall(MethodLabel(finalizerRuntime.InitializeFinalizers));
				_loadedPlatformBase = null;
			}
		}
		EmitManagedLifecycleInitialize();
		if (wrapsEntry)
		{
			if (preservesStartupArguments)
			{
				EmitMoveRegister(M68kRegister.D2, M68kRegister.D0);
				EmitMoveRegister(M68kRegister.A2, M68kRegister.A0);
			}
			_assembler.EmitCall(MethodLabel(entry));
			_loadedPlatformBase = null;
			if (preservesScalarResult)
			{
				EmitMoveRegister(M68kRegister.D0, M68kRegister.D2);
			}
			else if (preservesAddressResult)
			{
				EmitMoveRegister(M68kRegister.A0, M68kRegister.A2);
			}
			else if (preservesWideResult)
			{
				EmitMoveRegister(M68kRegister.D0, M68kRegister.D2);
				EmitMoveRegister(M68kRegister.D1, M68kRegister.D3);
			}
			if (UsesResidentInvocationContext)
			{
				EmitDestroyResidentInvocationContext();
			}
			if (_usesFinalizers && _managedPoolRuntime is { } finalizerRuntime)
			{
				_assembler.EmitCall(MethodLabel(finalizerRuntime.PrepareShutdownFinalizers));
				_assembler.EmitCall(MethodLabel(finalizerRuntime.DrainFinalizers));
				_loadedPlatformBase = null;
			}
			EmitManagedLifecycleShutdown();
			if (usesManagedRuntime)
			{
				EmitRuntimeJsr(RuntimeShutdownTarget, M68kRuntimeImports.GcShutdown);
				_loadedPlatformBase = null;
			}
			if (preservesScalarResult)
			{
				EmitMoveRegister(M68kRegister.D2, M68kRegister.D0);
			}
			else if (preservesAddressResult)
			{
				EmitMoveRegister(M68kRegister.A2, M68kRegister.A0);
			}
			else if (preservesWideResult)
			{
				EmitMoveRegister(M68kRegister.D2, M68kRegister.D0);
				EmitMoveRegister(M68kRegister.D3, M68kRegister.D1);
			}
			if (UsesResidentInvocationContext)
			{
				EmitPopRegister(M68kRegister.A5);
			}
			if (needsA2)
			{
				EmitPopRegister(M68kRegister.A2);
			}
			if (needsD3)
			{
				EmitPopRegister(M68kRegister.D3);
			}
			if (needsD2)
			{
				EmitPopRegister(M68kRegister.D2);
			}
			_assembler.EmitWord(0x4E75); // RTS
			if (residentAllocationFailed is not null)
			{
				_assembler.Mark(residentAllocationFailed);
				EmitPopRegister(M68kRegister.A5);
				EmitResidentInvocationAllocationFailureResult(
					preservesAddressResult,
					preservesWideResult);
				if (needsA2)
				{
					EmitPopRegister(M68kRegister.A2);
				}
				if (needsD3)
				{
					EmitPopRegister(M68kRegister.D3);
				}
				if (needsD2)
				{
					EmitPopRegister(M68kRegister.D2);
				}
				_assembler.EmitWord(0x4E75); // RTS
			}
			return label;
		}

		if (usesExceptionRuntime)
		{
			_assembler.EmitCall(MethodLabel(entry));
			_loadedPlatformBase = null;
			_assembler.EmitWord(0x4E75); // RTS
			return label;
		}

		// Call-graph layout can place another method immediately after this
		// platform-base prefix. A process entry must still enter its own root.
		if (!entryFollowsAdapter)
		{
			_assembler.EmitJmp(MethodLabel(entry), external: false);
			if (PackFunctionAddressTables)
				_assembler.Mark(M68kAssembler.HunkTableInsertionLabel);
		}
		return label;
	}

	private void EmitCreateResidentInvocationContext(
		string allocationFailure,
		bool preserveCallerA5 = true)
	{
		if (preserveCallerA5)
		{
			EmitPushRegister(M68kRegister.A5);
		}
		if (UsesResidentStackInvocationContext)
		{
			EmitAllocateFrame(ResidentInvocationContextBytes);
			EmitMoveStackPointerToRegister(M68kRegister.A5);
			return;
		}

		EmitImmediateToRegister(M68kRegister.D0, ResidentInvocationContextBytes);
		EmitImmediateToRegister(M68kRegister.D1, 0); // no memory attributes
		EmitLoadAddressRegisterFromMemory(M68kRegister.A6, 4);
		EmitBaseRelativeJsr(M68kRegister.A6, -198); // Exec.AllocMem
		_loadedPlatformBase = null;
		_assembler.EmitWord(0x4A80); // TST.L D0
		_assembler.EmitBranch(M68kCondition.Equal, allocationFailure);
		EmitMoveRegister(M68kRegister.D0, M68kRegister.A5);
	}

	private void EmitDestroyResidentInvocationContext()
	{
		if (UsesResidentStackInvocationContext)
		{
			EmitReleaseStackBytes(ResidentInvocationContextBytes);
			return;
		}

		EmitMoveRegister(M68kRegister.A5, M68kRegister.A1);
		EmitImmediateToRegister(M68kRegister.D0, ResidentInvocationContextBytes);
		EmitLoadAddressRegisterFromMemory(M68kRegister.A6, 4);
		EmitBaseRelativeJsr(M68kRegister.A6, -210); // Exec.FreeMem
		_loadedPlatformBase = null;
	}

	private void EmitResidentInvocationAllocationFailureResult(
		bool isAddressResult,
		bool isWideResult)
	{
		EmitImmediateToRegister(M68kRegister.D0, 0);
		if (isWideResult)
		{
			EmitImmediateToRegister(M68kRegister.D1, 0);
		}
		if (isAddressResult)
		{
			EmitMoveRegister(M68kRegister.D0, M68kRegister.A0);
		}
	}

	private void EmitManagedLifecycleInitialize()
	{
		foreach (var lifecycle in _managedLifecycles)
		{
			_assembler.EmitCall(MethodLabel(lifecycle.Initialize));
			_loadedPlatformBase = null;
		}
	}

	private void EmitManagedLifecycleShutdown()
	{
		for (var index = _managedLifecycles.Count - 1; index >= 0; index--)
		{
			_assembler.EmitCall(MethodLabel(_managedLifecycles[index].Shutdown));
			_loadedPlatformBase = null;
		}
	}

	private void EmitRuntimeJsr(string internalLabel, string externalLabel)
	{
		if (UsesBuiltInManagedPool)
		{
			// Runtime helpers can be separated from the entry stub by large
			// managed bodies. Final layout shortens this call only when in range.
			_assembler.EmitJsr(internalLabel, external: false);
		}
		else
		{
			_assembler.EmitJsr(externalLabel, external: true);
		}
	}

	private void EmitAllocateAmigaManagedPoolArena()
	{
		if (!UsesAmigaManagedPoolArena)
		{
			return;
		}

		if (_loadedPlatformBase?.Label != ExecBaseSlotSymbol)
		{
			EmitLoadAddressRegisterLocal(M68kRegister.A6, ExecBaseSlotSymbol);
		}
		_assembler.EmitWord(0x203C); // MOVE.L #heap-size,D0
		_assembler.EmitLong(_request.Heap.Size);
		_assembler.EmitWord(0x7200); // MOVEQ #0,D1, no MEMF_CLEAR
		_assembler.EmitWord(0x4EAE); // JSR -198(A6)
		_assembler.EmitWord(unchecked((ushort)-198));
		EmitStoreD0DirectToLabel(GcArenaBaseLabel);
		EmitStoreD0DirectToLabel(GcConfigHeapStartLabel);
		_loadedPlatformBase = null;
	}

	private void EmitManagedPoolRuntime()
	{
		if (!UsesBuiltInManagedPool)
		{
			if (_request.Imports.ContainsKey(M68kRuntimeImports.GcCollect))
			{
				EmitExternalCollectWithRootsAdapter();
			}
			return;
		}

		if (_managedPoolRuntime is not { } runtime)
		{
			throw new InvalidOperationException(
				"ManagedPoolMarkSweepGc requires CopperSharp.Runtime.Managed.");
		}

		EmitManagedPoolAllocationAdapters(runtime);
		if (UsesAmigaManagedPoolArena)
		{
			EmitManagedPoolShutdown(runtime);
		}
	}

	private void EmitManagedPoolAllocationAdapters(ManagedPoolRuntimeModule runtime)
	{
		if (NeedsAdapter(RuntimeAllocLabel))
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeAllocLabel);
			_assembler.EmitCall(MethodLabel(runtime.Allocate));
			_assembler.EmitWord(0x4E75); // RTS
		}

		if (NeedsAdapter(RuntimeDisposeLabel))
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeDisposeLabel);
			_assembler.EmitWord(0x2008); // MOVE.L A0,D0
			_assembler.EmitCall(MethodLabel(runtime.Dispose));
			_assembler.EmitWord(0x4E75); // RTS
		}

		if (_usesFinalizers)
		{
			if (NeedsAdapter(RuntimeRegisterFinalizerLabel))
			{
				_assembler.AlignWord();
				_assembler.Mark(RuntimeRegisterFinalizerLabel);
				_assembler.EmitCall(MethodLabel(runtime.RegisterFinalizer));
				_assembler.EmitWord(0x4E75); // RTS
			}

			if (NeedsAdapter(RuntimeSuppressFinalizerLabel))
			{
				_assembler.AlignWord();
				_assembler.Mark(RuntimeSuppressFinalizerLabel);
				_assembler.EmitCall(MethodLabel(runtime.SuppressFinalizer));
				_assembler.EmitWord(0x4E75); // RTS
			}

			if (NeedsAdapter(RuntimeReRegisterFinalizerLabel))
			{
				_assembler.AlignWord();
				_assembler.Mark(RuntimeReRegisterFinalizerLabel);
				_assembler.EmitCall(MethodLabel(runtime.ReRegisterFinalizer));
				_assembler.EmitWord(0x4E75); // RTS
			}
		}

		if (NeedsAdapter(RuntimeMarkLabel))
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeMarkLabel);
			_assembler.EmitWord(0x202F); // MOVE.L 4(A7),D0
			_assembler.EmitWord(0x0004);
			_assembler.EmitCall(MethodLabel(runtime.Mark));
			_assembler.EmitWord(0x4E75); // RTS
		}

		if (NeedsAdapter(RuntimeMarkRootsLabel))
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeMarkRootsLabel);
			// Cursor/PC use D0/D1 and both table addresses use A0/A1. Only the
			// extended frame anchor is a stack argument in the managed ABI.
			EmitRootWalkArguments();
			if (UsesExtendedUnwindMetadata)
			{
				EmitPushRegister(M68kRegister.A5);
			}
			_assembler.EmitCall(MethodLabel(
				UsesExtendedUnwindMetadata ? runtime.MarkRootsExtended : runtime.MarkRoots));
			EmitDiscardStackArguments(UsesExtendedUnwindMetadata ? 1 : 0);
			_assembler.EmitWord(0x4E75); // RTS
		}

		if (NeedsAdapter(RuntimeCollectWithRootsLabel))
		{
			_assembler.AlignWord();
			_assembler.Mark(RuntimeCollectWithRootsLabel);
			EmitRootWalkArguments();
			if (UsesExtendedUnwindMetadata)
			{
				EmitPushRegister(M68kRegister.A5);
			}
			_assembler.EmitCall(MethodLabel(
				UsesExtendedUnwindMetadata
					? _usesFinalizers
						? runtime.CollectFinalizableWithRootsExtended
						: runtime.CollectWithRootsExtended
					: _usesFinalizers
						? runtime.CollectFinalizableWithRoots
						: runtime.CollectWithRoots));
			EmitDiscardStackArguments(UsesExtendedUnwindMetadata ? 1 : 0);
			if (_usesFinalizers)
			{
				_assembler.EmitCall(MethodLabel(runtime.DrainFinalizers));
			}
			_assembler.EmitWord(0x4E75); // RTS
		}

		bool NeedsAdapter(string label) =>
			!ShouldPruneApplicationRuntimeHelpers || _assembler.ReferencesTarget(label);
	}

	private void EmitExternalCollectWithRootsAdapter()
	{
		_assembler.AlignWord();
		_assembler.Mark(RuntimeCollectWithRootsLabel);
		EmitRootWalkArguments();
		if (UsesExtendedUnwindMetadata)
		{
			// A2 is an external collector argument but remains callee-saved in
			// the managed ABI. Preserve the caller's value after capturing the
			// original stack cursor and resume PC for the root walker.
			EmitPushRegister(M68kRegister.A2);
			_assembler.EmitWord(0x244D); // MOVEA.L A5,A2 current frame anchor
		}
		_assembler.EmitJsr(M68kRuntimeImports.GcCollect, external: true);
		if (UsesExtendedUnwindMetadata) EmitPopRegister(M68kRegister.A2);
		_assembler.EmitWord(0x4E75); // RTS
	}

	private void EmitRootWalkArguments()
	{
		_assembler.EmitWord(0x200F); // MOVE.L A7,D0 cursor (return-address slot)
		_assembler.EmitWord(0x2217); // MOVE.L (A7),D1 resume PC
		EmitAddressImmediateToRegister(M68kRegister.A0, MethodTableLabel);
		EmitAddressImmediateToRegister(M68kRegister.A1, GcStaticRootsLabel);
	}

	private void EmitManagedPoolShutdown(ManagedPoolRuntimeModule runtime)
	{
		var done = UniqueLabel("gc_shutdown_done");
		_assembler.AlignWord();
		_assembler.Mark(RuntimeShutdownLabel);
		_assembler.EmitCall(MethodLabel(runtime.Shutdown));
		if (UsesAmigaManagedPoolArena)
		{
			EmitLoadA0FromLabel(GcArenaBaseLabel);
			_assembler.EmitWord(0x2008); // MOVE.L A0,D0
			_assembler.EmitBranch(M68kCondition.Equal, done);
			_assembler.EmitWord(0x2248); // MOVEA.L A0,A1
			_assembler.EmitWord(0x2039); // MOVE.L heap-size,D0
			_assembler.EmitAddress(GcConfigHeapSizeLabel);
			EmitLoadAddressRegisterLocal(M68kRegister.A6, ExecBaseSlotSymbol);
			_assembler.EmitWord(0x4EAE); // JSR -210(A6)
			_assembler.EmitWord(unchecked((ushort)-210));
			_assembler.EmitWord(0x7000); // MOVEQ #0,D0
			EmitStoreD0DirectToLabel(GcArenaBaseLabel);
			EmitStoreD0DirectToLabel(GcConfigHeapStartLabel);
			_assembler.Mark(done);
		}
		_assembler.EmitWord(0x4E75); // RTS
	}

	private void EnsureManagedPoolExecBase()
	{
		if (!UsesAmigaManagedPoolArena)
		{
			return;
		}

		GetOrAddPlatformBase(
			new M68kExternalCallConvention(
				"exec.library",
				M68kExternalBaseSource.WritableSlot,
				M68kRegister.A6,
				0,
				SourceAddress: 4,
				SlotSymbol: ExecBaseSlotSymbol),
			_managedPoolRuntime?.Initialize ??
				throw new InvalidOperationException(
					"ManagedPoolMarkSweepGc requires CopperSharp.Runtime.Managed."));
	}

	private const string GcConfigLabel = "runtime:gc-config";
	private const string ExecBaseSlotSymbol = "_ExecBase";
	private const string GcConfigHeapStartLabel = "runtime:gc-config-heap-start";
	private const string GcConfigHeapSizeLabel = "runtime:gc-config-heap-size";
	private const string GcArenaBaseLabel = "runtime:gc-arena-base";
	private string GcStaleBytesLabel => ManagedPoolStateLabel(
		_managedPoolRuntime?.StaleBytes,
		"runtime:gc-stale-bytes");
	private string GcStaleBlocksLabel => ManagedPoolStateLabel(
		_managedPoolRuntime?.StaleBlocks,
		"runtime:gc-stale-blocks");
	private string GcStaleBytesThresholdLabel => ManagedPoolStateLabel(
		_managedPoolRuntime?.StaleBytesThreshold,
		"runtime:gc-stale-bytes-threshold");
	private string GcStaleBlocksThresholdLabel => ManagedPoolStateLabel(
		_managedPoolRuntime?.StaleBlocksThreshold,
		"runtime:gc-stale-blocks-threshold");
	private const string GcStaticRootsLabel = "runtime:gc-static-roots";
	private const string RuntimeInitLabel = "__c68k_gc_init";
	private const string RuntimeAllocLabel = "__c68k_alloc";
	private const string RuntimeDisposeLabel = "__c68k_dispose";
	private const string RuntimeRegisterFinalizerLabel = "__c68k_gc_register_finalizer";
	private const string RuntimeSuppressFinalizerLabel = "__c68k_gc_suppress_finalizer";
	private const string RuntimeReRegisterFinalizerLabel = "__c68k_gc_reregister_finalizer";
	private const string RuntimeMarkLabel = "__c68k_gc_mark";
	private const string RuntimeMarkRootsLabel = "__c68k_gc_mark_roots";
	private const string RuntimeCollectWithRootsLabel = "__c68k_gc_collect_with_roots";
	private const string RuntimeCollectLabel = "__c68k_gc_collect";
	private const string RuntimeCoalesceLabel = "__c68k_gc_coalesce";
	private const string RuntimeGetStaleBytesLabel = "__c68k_gc_get_stale_bytes";
	private const string RuntimeGetStaleBlocksLabel = "__c68k_gc_get_stale_blocks";
	private const string RuntimeShutdownLabel = "__c68k_gc_shutdown";

	private string RuntimeShutdownTarget => RuntimeShutdownLabel;

	private string RuntimeGetStaleBytesTarget => RuntimeGetStaleBytesLabel;

	private string RuntimeGetStaleBlocksTarget => RuntimeGetStaleBlocksLabel;

	private string? ManagedRuntimeAlias(CilMethod method)
	{
		if (_managedPoolRuntime is not { } runtime)
		{
			return null;
		}
		if (method.Identity == runtime.Initialize.Identity)
		{
			return RuntimeInitLabel;
		}
		if (method.Identity == runtime.GetStaleBytes.Identity)
		{
			return RuntimeGetStaleBytesLabel;
		}
		if (method.Identity == runtime.GetStaleBlocks.Identity)
		{
			return RuntimeGetStaleBlocksLabel;
		}
		if (method.Identity == runtime.Shutdown.Identity && !UsesAmigaManagedPoolArena)
		{
			return RuntimeShutdownLabel;
		}
		if (method.Identity == runtime.Collect.Identity)
		{
			return RuntimeCollectLabel;
		}
		if (method.Identity == runtime.Coalesce.Identity)
		{
			return RuntimeCoalesceLabel;
		}
		return null;
	}

	private string ManagedPoolStateLabel(CilField? field, string fallback) =>
		field is null ? fallback : StaticFieldLabel(field);
}
