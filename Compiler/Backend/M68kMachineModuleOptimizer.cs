/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed record M68kMachineModuleOptimizationStatistics(
	IReadOnlyDictionary<CilMethodIdentity, M68kMachineOptimizationStatistics>
		MethodStatistics,
	int StronglyConnectedComponents,
	int DevirtualizedCalls,
	int InlinedCalls,
	int RetainedMethods,
	IReadOnlySet<CilMethodIdentity> RetainedMethodIdentities,
	long EstimatedPreOptimizationCost,
	long EstimatedPostOptimizationCost)
{
	public M68kAggregateReturnForwardingStatistics AggregateReturnForwarding { get; init; } =
		M68kAggregateReturnForwardingStatistics.Empty;
	public M68kBulkCopyStatistics BulkCopies { get; init; } = M68kBulkCopyStatistics.Empty;
	public int SingleUseInlinedCalls { get; init; }

	public static M68kMachineModuleOptimizationStatistics Empty { get; } = new(
		new Dictionary<CilMethodIdentity, M68kMachineOptimizationStatistics>(),
		0,
		0,
		0,
		0,
		new HashSet<CilMethodIdentity>(),
		0,
		0);
}

internal static class M68kMachineInliningPolicy
{
	private const int MaximumGuestMemoryWrapperCallerArguments = 8;

	public static bool AllowsGuestMemoryWrapper(CilMethod caller)
	{
		var parameterCount = caller.Signature.ParameterTypes.IsDefault
			? 0
			: caller.Signature.ParameterTypes.Length;
		return parameterCount + (caller.Signature.Header.IsInstance ? 1 : 0) <=
			MaximumGuestMemoryWrapperCallerArguments;
	}

	public static bool IsGuestMemoryIntrinsic(string? importName) =>
		importName is
			"intrinsic:aptr-read-uint8" or
			"intrinsic:aptr-read-uint16" or
			"intrinsic:aptr-read-uint32" or
			"intrinsic:aptr-write-uint8" or
			"intrinsic:aptr-write-uint16" or
			"intrinsic:aptr-write-uint32";
}

/// <summary>
/// Closed-world coordination for raw machine functions. This stage deliberately
/// owns call-graph facts even when a call is not transformed: later ABI lowering,
/// inlining, reachability, and effect summaries consume one deterministic graph.
/// </summary>
internal static partial class M68kMachineModuleOptimizer
{
	public static M68kMachineModuleOptimizationStatistics Run(
		IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		CompilationModule module,
		M68kCpuTarget cpu,
		IReadOnlySet<CilMethodIdentity>? roots = null,
		IReadOnlySet<CilMethodIdentity>? noInlineMethods = null,
		Action? beforeRetention = null,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod>? foldedMethodAliases = null,
		bool inlineSingleUseMethods = false,
		bool inlineMemoryHelpers = false,
		bool sizeFirstCosts = false,
		bool inlineRomAccessors = false)
	{
		ArgumentNullException.ThrowIfNull(methods);
		ArgumentNullException.ThrowIfNull(functions);
		ArgumentNullException.ThrowIfNull(module);
		_ = cpu;
		var methodsByIdentity = methods.ToDictionary(static method => method.Identity);
		var estimatedBefore = functions.Values.Sum(function =>
			M68kTargetCostModel.Score(EstimateCost(function, cpu), cpu));
		var devirtualized = 0;
		RunEarlyFramePromotion(
			methodsByIdentity,
			functions,
			module,
			cpu);

		foreach (var (identity, function) in functions.OrderBy(static item =>
			item.Key.ModuleName, StringComparer.Ordinal).ThenBy(static item =>
			item.Value.DisplayName, StringComparer.Ordinal))
		{
			foreach (var block in function.Blocks.OrderBy(static block => block.Id))
			{
				for (var index = 0; index < block.Instructions.Count; index++)
				{
					var instruction = block.Instructions[index];
					if (instruction.LogicalCall is not { } logicalCall ||
						logicalCall.DispatchKind is not (
							M68kMachineCallDispatchKind.Virtual or
							M68kMachineCallDispatchKind.Interface))
					{
						continue;
					}
					var targets = ResolveClosedWorldTargets(
						instruction,
						logicalCall,
						module,
						functions);
					if (targets.Length == 0)
					{
						continue;
					}
					var dispatch = targets.Length == 1
						? M68kMachineCallDispatchKind.Direct
						: logicalCall.DispatchKind;
					if (dispatch == M68kMachineCallDispatchKind.Direct)
					{
						devirtualized++;
					}
					block.Instructions[index] = instruction with
					{
						LogicalCall = logicalCall with
						{
							DispatchKind = dispatch,
							ResolvedTargets = targets
						}
					};
				}
			}
			M68kMachineIrVerifier.Verify(function);
		}

		// Normalize existing guest-memory calls as well as calls exposed by
		// inlining. Otherwise dead displacement/ABI copies consume the small
		// helper budget before a constant-selected path can be admitted.
		foreach (var function in functions.Values)
			if (FoldInlinedGuestMemoryDisplacements(function, module))
				function.OptimizationStatistics = M68kMachineOptimizer.Run(function, cpu);

		foreach (var f in functions.Values)
			if (M68kMachineOptimizer.RemoveProvenOverflowChecks(f, methodsByIdentity))
				f.OptimizationStatistics = M68kMachineOptimizer.Run(f, cpu);
		var graph = BuildCallGraph(functions, module, foldedMethodAliases);
		var components = FindStronglyConnectedComponents(graph);
		// Closed-world roots and address-taken methods still need a body.
		// A single private fixed-address read can replace its call without
		// duplicating the load. Consider repeating a short absolute
		// operand only when the whole shared body goes away.
		var fixedReads = new HashSet<CilMethodIdentity>();
		var shortReads = new HashSet<CilMethodIdentity>();
		if (roots != null)
			foreach (var (id, body) in functions)
				if (IsFixedRead(body, module, out bool near))
				{
					fixedReads.Add(id);
					if (near) shortReads.Add(id);
				}
		var uniqueCalls = inlineSingleUseMethods || inlineMemoryHelpers || fixedReads.Count != 0
			? FindSingleUseInlineCandidates(functions, module, roots ?? functions.Keys.ToHashSet(),
				foldedMethodAliases, shortReads)
			: [];
		fixedReads.IntersectWith(uniqueCalls);
		fixedReads.UnionWith(shortReads);
		var singleUseCandidates = inlineSingleUseMethods || inlineMemoryHelpers ? uniqueCalls : [];
		// Keep the ordering stable and explicitly bottom-up for the summary and
		// inlining stages that follow this closed-world discovery pass.
		var componentByMethod = components
			.SelectMany((component, index) => component.Select(method => (method, index)))
			.ToDictionary(static item => item.method, static item => item.index);
		var inlined = 0;
		var singleUseInlined = 0;
		foreach (var component in components)
		{
			foreach (var methodIdentity in component.OrderBy(id =>
				methodsByIdentity.TryGetValue(id, out var candidate)
					? candidate.DisplayName
					: id.ModuleName,
				StringComparer.Ordinal))
			{
				if (!functions.TryGetValue(methodIdentity, out var caller) ||
					!methodsByIdentity.TryGetValue(methodIdentity, out var callerMethod))
				{
					continue;
				}
				inlined += InlineScalarCalls(
					callerMethod,
					caller,
					methodsByIdentity,
					functions,
					componentByMethod,
					module,
					cpu,
					noInlineMethods,
					foldedMethodAliases,
					singleUseCandidates, fixedReads,
					inlineMemoryHelpers, sizeFirstCosts, inlineRomAccessors,
					ref singleUseInlined);
			}
		}

		foreach (var function in functions.Values)
			if (FoldInlinedGuestMemoryDisplacements(function, module))
				function.OptimizationStatistics = M68kMachineOptimizer.Run(function, cpu);

		RunMemoryPromotionFixedPoint(
			methods,
			methodsByIdentity,
			functions,
			module,
			cpu);
		// Devirtualized platform wrappers can expose a tiny memory helper only
		// after argument-home promotion. Revisit that bounded class once; the
		// original graph is conservative because cloning adds only intrinsics.
		var lateInlined = 0;
		foreach (var component in components)
		foreach (var identity in component)
		{
			if (!functions.TryGetValue(identity, out var caller) ||
				!methodsByIdentity.TryGetValue(identity, out var method)) continue;
			lateInlined += InlineScalarCalls(method, caller, methodsByIdentity,
				functions, componentByMethod, module, cpu, noInlineMethods,
				foldedMethodAliases, singleUseCandidates, fixedReads, inlineMemoryHelpers,
				sizeFirstCosts, inlineRomAccessors, ref singleUseInlined, tinyMemoryOnly: true);
		}
		if (lateInlined != 0)
		{
			inlined += lateInlined;
			foreach (var function in functions.Values)
				if (FoldInlinedGuestMemoryDisplacements(function, module))
					function.OptimizationStatistics = M68kMachineOptimizer.Run(function, cpu);
			RunMemoryPromotionFixedPoint(methods, methodsByIdentity, functions, module, cpu);
		}
		if (roots != null && functions.Values.Any(f => f.Blocks.Count == 3))
		{
			var unique = FindSingleUseInlineCandidates(functions, module, roots, foldedMethodAliases);
			foreach (var (id, caller) in functions)
			{
				if (!methodsByIdentity.TryGetValue(id, out var method) || caller.Blocks is not [var block])
					continue;
				foreach (var call in block.Instructions.Where(i => i.Operation == M68kMachineOperation.Call).ToArray())
				{
					if (call.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct,
							RequiresNullCheck: false, ResolvedTargets: [var callee] } ||
						!unique.Contains(callee) || noInlineMethods?.Contains(callee) == true ||
						!methodsByIdentity.TryGetValue(callee, out var helper) ||
						(helper.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
						(helper.Attributes & MethodAttributes.Static) == 0 ||
						(helper.ImplAttributes & MethodImplAttributes.NoInlining) != 0 ||
						!functions.TryGetValue(callee, out var target) || target.Blocks.Count != 3 ||
						componentByMethod[id] == componentByMethod[callee] ||
						!InlineConditional(method, caller, block, call, target, cpu)) continue;
					inlined++;
					singleUseInlined++;
					break;
				}
			}
		}
		if (roots != null && inlineSingleUseMethods && inlineRomAccessors && sizeFirstCosts)
		{
			var once = FindSingleUseInlineCandidates(functions, module, roots, foldedMethodAliases);
			foreach (var group in components)
			foreach (var id in group)
			{
				if (!functions.TryGetValue(id, out var caller) || !methodsByIdentity.TryGetValue(id, out var method) ||
					!caller.OptimizeCopyChains || caller.HasExceptionHandlers || caller.HasDynamicStackAllocation ||
					method.AddressResultRegister != null ||
					caller.Values.Values.Any(v => v.IsGcReference)) continue;
				var changed = false;
				foreach (var call in caller.Blocks.SelectMany(b => b.Instructions)
					.Where(i => i.Operation == M68kMachineOperation.Call).ToArray())
				{
					if (call.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct,
						RequiresNullCheck: false, ResolvedTargets: [var callee] } || !once.Contains(callee) ||
						noInlineMethods?.Contains(callee) == true ||
						!methodsByIdentity.TryGetValue(callee, out var helper) ||
						(helper.ImplAttributes & MethodImplAttributes.NoInlining) != 0 ||
						(helper.Attributes & MethodAttributes.Static) == 0 &&
						(helper.Name == ".ctor" || !module.IsValueTypeMethod(helper)) ||
						helper.InternalRegisterAbi != null || helper.PreserveScratchRegisters ||
						!functions.TryGetValue(callee, out var target) || componentByMethod[id] == componentByMethod[callee] ||
						!InlinePrivateFlow(method, caller, call, target)) continue;
					inlined++;
					singleUseInlined++;
					changed = true;
				}
				if (changed)
				{
					M68kMachineIrVerifier.Verify(caller);
					caller.OptimizationStatistics = M68kMachineOptimizer.Run(caller, cpu);
				}
			}
		}
		if (inlineRomAccessors)
			foreach (var caller in functions.Values)
				if (caller.OptimizeCopyChains && !caller.HasExceptionHandlers)
					M68kConditionFlowOptimizer.FuseReturnedConditions(caller);
		beforeRetention?.Invoke();
		foreach (var function in functions.Values)
			CilMachineIrBuilder.EliminateUnusedLocalHomes(function);
		var perMethod = functions
			.Where(static item => item.Value.OptimizationStatistics is not null)
			.ToDictionary(
				static item => item.Key,
				static item => item.Value.OptimizationStatistics!);
		var retainedMethods = ComputeRetainedMethods(
			functions,
			BuildCallGraph(functions, module, foldedMethodAliases),
			module,
			roots ?? functions.Keys.ToHashSet());
		return new M68kMachineModuleOptimizationStatistics(
			perMethod,
			components.Count,
			devirtualized,
			inlined,
			retainedMethods.Count,
			retainedMethods,
			estimatedBefore,
			functions.Values.Sum(function =>
				M68kTargetCostModel.Score(EstimateCost(function, cpu), cpu)))
		{
			SingleUseInlinedCalls = singleUseInlined
		};
	}

	private static void RunEarlyFramePromotion(
		IReadOnlyDictionary<CilMethodIdentity, CilMethod> methodsByIdentity,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		CompilationModule module,
		M68kCpuTarget cpu)
	{
		var emptySummaries = new Dictionary<
			CilMethodIdentity,
			M68kMethodMemorySummary>();
		var emptyGlobals = new HashSet<M68kMemoryObject>();
		var emptyOwners = new Dictionary<int, M68kHeapOwnerFacts>();
		foreach (var (identity, function) in functions)
		{
			if (!methodsByIdentity.TryGetValue(identity, out var method))
			{
				continue;
			}
			M68kExactMemoryAnnotator.AnnotateFrameAndArgumentAccesses(function);
			var promotion = M68kMemoryPromotionPass.Run(
				function,
				new M68kMemoryPromotionContext(
					method,
					module,
					emptySummaries,
					emptyGlobals,
					emptyOwners,
					function,
					FrameAndArgumentOnly: true));
			if (promotion.Changed)
			{
				function.OptimizationStatistics =
					M68kMachineOptimizer.Run(function, cpu);
			}
		}
	}

	private static bool FoldInlinedGuestMemoryDisplacements(M68kMachineFunction function, CompilationModule module)
	{
		var definitions = function.Blocks.SelectMany(b => b.Instructions)
			.SelectMany(i => i.Definitions.Select(v => (Value: v, Instruction: i)))
			.ToDictionary(p => p.Value, p => p.Instruction);
		var changed = false;
		foreach (var block in function.Blocks)
		for (var index = 0; index < block.Instructions.Count; index++)
		{
			var instruction = block.Instructions[index];
			if (instruction.Immediate is not null || instruction.Uses.Length < 2 ||
				!IsGuestMemoryIntrinsic(instruction, module)) continue;
			var value = instruction.Uses[1];
			var visited = new HashSet<int>();
			while (visited.Add(value) && definitions.TryGetValue(value, out var definition))
			{
				if (definition.Operation == M68kMachineOperation.Copy && definition.Uses is [var source])
				{
					value = source;
					continue;
				}
				if (definition.ConstantValue is { } constant && constant.TryGetIntegral(out var displacement) &&
					displacement is >= short.MinValue and <= short.MaxValue)
				{
					block.Instructions[index] = instruction with
					{
						Uses = instruction.Uses.RemoveAt(1),
						Immediate = (int)displacement
					};
					if (definitions.TryGetValue(instruction.Uses[0], out var addressCopy) &&
						addressCopy.Operation == M68kMachineOperation.Copy)
					{
						var copyIndex = block.Instructions.FindIndex(i => i.Id == addressCopy.Id);
						if (copyIndex >= 0) block.Instructions[copyIndex] = addressCopy with { AllowCopyCoalescing = true };
					}
					// The indexed-store ABI reserved D1 for its value. With a
					// displacement embedded in the instruction any data register works.
					if (instruction.Uses.Length == 3 && definitions.TryGetValue(instruction.Uses[2], out var valueCopy) &&
						valueCopy.Operation == M68kMachineOperation.Copy && valueCopy.Definitions is [var stored])
					{
						var origin = instruction.Origin!;
						var longStore = module.ResolveMethodToken((int)origin.SourceInstruction.Operand!,
							origin.SourceMethod, origin.SourceInstruction.Offset).ImportName == "intrinsic:aptr-write-uint32";
						function.Values[stored] = function.Values[stored] with
						{
							// MOVE.L can store An directly; narrowing to Dn here
							// needlessly recreates pressure removed by the CIL builder.
							AllowedRegisters = longStore && function.Values[stored].Width == M68kMachineValueWidth.Long
								? M68kRegisterSet.DataOrAddress : M68kRegisterSet.Data,
							PrecoloredRegister = null
						};
					}
					changed = true;
				}
				break;
			}
		}
		return changed;
	}

	private static void RunMemoryPromotionFixedPoint(
		IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod> methodsByIdentity,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		CompilationModule module,
		M68kCpuTarget cpu)
	{
		const int maximumIterations = 8;
		for (var iteration = 0; iteration < maximumIterations; iteration++)
		{
			var changed = false;
			foreach (var function in functions.Values)
			{
				var merged = iteration == 0 && M68kMachineOptimizer.SinkFieldStores(function, module);
				var promoted = M68kMachineOptimizer.PromoteLoopStore(function, module);
				if (M68kLocalViewScalarizer.Run(function, module) || merged || promoted)
				{
					function.OptimizationStatistics = M68kMachineOptimizer.Run(function, cpu);
					changed = true;
				}
			}
			var summaries = M68kMethodMemorySummaryAnalyzer.Compute(
				methods,
				functions,
				module);
			var annotations = new Dictionary<
				CilMethodIdentity,
				M68kExactMemoryAnnotation>();
			foreach (var (identity, function) in functions)
			{
				if (!methodsByIdentity.TryGetValue(identity, out var method))
				{
					continue;
				}
				annotations[identity] = M68kExactMemoryAnnotator.Annotate(
					function,
					method,
					module,
					summaries);
			}
			summaries = M68kMethodMemorySummaryAnalyzer.Compute(
				methods,
				functions,
				module);
			var localGlobals = FindLocallyOwnedGlobals(functions);
			var readOnly = M68kMachineOptimizer.ReadOnlyTargets(functions, summaries);
			var writers = M68kMachineOptimizer.FieldWriters(functions, module);
			var pure = functions.Where(p => readOnly.Contains(p.Key) && M68kMachineOptimizer.PureScalar(p.Value))
				.Select(p => p.Key).ToHashSet();
			foreach (var (identity, function) in functions)
			{
				if (!methodsByIdentity.TryGetValue(identity, out var method) ||
					!annotations.TryGetValue(identity, out var annotation))
				{
					continue;
				}
				if (string.Equals(
						method.ModuleName,
						"CopperSharp.Runtime.Managed",
						StringComparison.Ordinal))
				{
					// The collector manipulates allocator metadata through raw native
					// addresses that deliberately sit outside managed owner identity.
					// Treat it as the memory-model boundary: promoting its implementation
					// fields can hide state from a collection performed by another method.
					continue;
				}
				var promotion = M68kMemoryPromotionPass.Run(
					function,
					new M68kMemoryPromotionContext(
						method,
						module,
						summaries,
						localGlobals,
						annotation.HeapOwners,
						function,
						CanonicalOwners: annotation.CanonicalOwners));
				var forwarded = M68kMachineOptimizer.ForwardAcrossCalls(function, module, readOnly, writers);
				forwarded |= M68kMachineOptimizer.RemoveRedundantLocalClear(function, module, functions, writers);
				var reused = M68kMachineOptimizer.ReusePureCalls(function, pure);
				if (!M68kMachineOptimizer.HoistPureCalls(function, pure) && !reused && !forwarded && !promotion.Changed)
				{
					continue;
				}
				changed = true;
				function.OptimizationStatistics =
					M68kMachineOptimizer.Run(function, cpu);
			}
			if (!changed)
			{
				break;
			}
		}
	}

	private static IReadOnlySet<M68kMemoryObject> FindLocallyOwnedGlobals(
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions)
	{
		var accesses = functions.SelectMany(item =>
			item.Value.Blocks
				.SelectMany(static block => block.Instructions)
				.SelectMany(instruction => instruction.ExactMemoryAccesses.Select(
					access => (Method: item.Key, Access: access))))
			.Where(static item => item.Access.Object.IsGlobalObject)
			.GroupBy(static item => item.Access.Object);
		var result = new HashSet<M68kMemoryObject>();
		foreach (var group in accesses)
		{
			var materialized = group.ToArray();
			var owningMethods = materialized
				.Select(static item => item.Method)
				.Distinct()
				.ToArray();
			if (group.Key.IsManagedRoot ||
				owningMethods.Length != 1 ||
				!materialized.Any(static item => item.Access.Kind ==
					M68kExactMemoryAccessKind.Read) ||
				!materialized.Any(static item => item.Access.Kind ==
					M68kExactMemoryAccessKind.Write) ||
				materialized.Any(static item => item.Access.Kind is
					M68kExactMemoryAccessKind.Address or
					M68kExactMemoryAccessKind.Escape))
			{
				continue;
			}
			if (!HasDominatingWriteForEveryRead(
					functions[owningMethods[0]],
					group.Key))
			{
				continue;
			}
			result.Add(group.Key);
		}
		return result;
	}

	private static bool HasDominatingWriteForEveryRead(
		M68kMachineFunction function,
		M68kMemoryObject memoryObject)
	{
		function.SynchronizeNormalEdges();
		var incoming = function.Blocks.ToDictionary(
			static block => block.Id,
			block => block.Id != function.EntryBlockId);
		var outgoing = function.Blocks.ToDictionary(
			static block => block.Id,
			block => block.Id != function.EntryBlockId);
		bool changed;
		do
		{
			changed = false;
			foreach (var block in function.Blocks.OrderBy(static block => block.Id))
			{
				var nextIn = block.Id != function.EntryBlockId &&
					block.Predecessors.Count != 0 &&
					block.Predecessors.All(predecessor => outgoing[predecessor]);
				var nextOut = nextIn || block.Instructions.Any(instruction =>
					instruction.ExactMemoryAccesses.Any(access =>
						access.Object == memoryObject &&
						access.Kind == M68kExactMemoryAccessKind.Write));
				if (incoming[block.Id] == nextIn && outgoing[block.Id] == nextOut)
				{
					continue;
				}
				incoming[block.Id] = nextIn;
				outgoing[block.Id] = nextOut;
				changed = true;
			}
		}
		while (changed);

		foreach (var block in function.Blocks)
		{
			var available = incoming[block.Id];
			foreach (var instruction in block.Instructions)
			{
				foreach (var access in instruction.ExactMemoryAccesses.Where(
					access => access.Object == memoryObject))
				{
					if (access.Kind == M68kExactMemoryAccessKind.Read && !available)
					{
						return false;
					}
					if (access.Kind == M68kExactMemoryAccessKind.Write)
					{
						available = true;
					}
				}
			}
		}
		return true;
	}

	private static IReadOnlySet<CilMethodIdentity> ComputeRetainedMethods(
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlyDictionary<CilMethodIdentity, HashSet<CilMethodIdentity>> graph,
		CompilationModule module,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		var retained = new HashSet<CilMethodIdentity>();
		var pending = new Stack<CilMethodIdentity>(roots.Where(functions.ContainsKey));
		while (pending.TryPop(out var identity))
		{
			if (!retained.Add(identity))
			{
				continue;
			}
			foreach (var target in graph[identity])
			{
				pending.Push(target);
			}
			if (functions[identity].Blocks
				.SelectMany(static block => block.Instructions)
				.Any(static instruction => instruction.LogicalCall is
					{
						DispatchKind: M68kMachineCallDispatchKind.Virtual or
							M68kMachineCallDispatchKind.Interface,
						ResolvedTargets.Length: <= 1
					}))
			{
				// No complete target set means the compiler's existing dispatch-table
				// construction remains authoritative. Keep its discovered functions.
				foreach (var possibleTarget in functions.Keys)
				{
					pending.Push(possibleTarget);
				}
			}
			foreach (var instruction in functions[identity].Blocks
				.SelectMany(static block => block.Instructions)
				.Where(static instruction =>
					instruction.Operation == M68kMachineOperation.FunctionAddress &&
					instruction.Origin?.SourceInstruction.Operand is int))
			{
				var origin = instruction.Origin!;
				var target = module.ResolveMethodToken(
					(int)origin.SourceInstruction.Operand!,
					origin.SourceMethod,
					origin.SourceInstruction.Offset).Definition;
				if (target is not null && functions.ContainsKey(target.Identity))
				{
					pending.Push(target.Identity);
				}
			}
		}
		return retained;
	}

	private static int InlineScalarCalls(
		CilMethod callerMethod,
		M68kMachineFunction caller,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlyDictionary<CilMethodIdentity, int> componentByMethod,
		CompilationModule module,
		M68kCpuTarget cpu,
		IReadOnlySet<CilMethodIdentity>? noInlineMethods,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod>? foldedMethodAliases,
		IReadOnlySet<CilMethodIdentity> singleUseCandidates, IReadOnlySet<CilMethodIdentity> fixedReads,
		bool inlineMemoryHelpers, bool sizeFirstCosts, bool inlineRomAccessors,
		ref int singleUseInlined, bool tinyMemoryOnly = false)
	{
		var count = 0;
		foreach (var block in caller.Blocks.OrderBy(static block => block.Id))
		{
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var call = block.Instructions[index];
				if (call.Operation != M68kMachineOperation.Call ||
					call.LogicalCall is not
					{
						DispatchKind: M68kMachineCallDispatchKind.Direct or
							M68kMachineCallDispatchKind.Constrained,
						ResolvedTargets: [var targetIdentity]
					} logicalCall ||
					!methods.TryGetValue(targetIdentity, out var targetMethod))
				{
					continue;
				}
				// Folding has already removed alias bodies from the raw functions.
				// Its body/signature/ABI proof permits using the canonical body here;
				// the requested callee still supplies the call's NoInlining policy.
				var bodyIdentity = PhysicalMethodIdentity(targetIdentity, foldedMethodAliases);
				if (!functions.TryGetValue(bodyIdentity, out var target))
				{
					continue;
				}
				var constrainedValueTypeCall =
					logicalCall.DispatchKind == M68kMachineCallDispatchKind.Constrained &&
					module.GetMethodDeclaringType(targetMethod).Kind ==
						CilTypeKind.ValueType;
				if (noInlineMethods?.Contains(targetIdentity) == true ||
					logicalCall.RequiresNullCheck && !constrainedValueTypeCall ||
					componentByMethod[callerMethod.Identity] == componentByMethod[bodyIdentity] ||
					(targetMethod.ImplAttributes & MethodImplAttributes.NoInlining) != 0)
				{
					continue;
				}
				if (!tinyMemoryOnly && bodyIdentity == targetIdentity &&
					TryScalarizeArgument(callerMethod, caller, block, index, targetMethod, target, module, cpu))
				{
					count++;
					continue;
				}
				if (TryRewriteExactGuestMemoryWrapperCall(
						callerMethod,
						caller,
						block,
						index,
						targetMethod,
						target,
						call,
						logicalCall,
						module))
				{
					count++;
					continue;
				}
				var aggressive = (targetMethod.ImplAttributes &
					MethodImplAttributes.AggressiveInlining) != 0;
				var valueTypeAccessor = aggressive && targetMethod.Signature.Header.IsInstance &&
					(targetMethod.Attributes & MethodAttributes.SpecialName) != 0 &&
					(targetMethod.Name.StartsWith("get_", StringComparison.Ordinal) ||
					 targetMethod.Name.StartsWith("set_", StringComparison.Ordinal)) &&
					module.GetMethodDeclaringType(targetMethod).Kind == CilTypeKind.ValueType;
				var trivialValueTypeConstructor =
					IsTrivialValueTypeConstructor(
						targetMethod,
						logicalCall,
						module);
				// A tiny private read/write helper can cost less than its ABI setup,
				// even with multiple callers. Clone the existing ordered accesses;
				// do not fuse them into a different memory operation.
				// Include SDK accessors and short scalar predicates in ROM builds.
				// The inline verifier still rejects effects or unapproved calls.
				bool romAccessor = inlineRomAccessors && target.Blocks is [var firstBlock] &&
					targetMethod.ParameterCount <= 4 && firstBlock.Instructions.Count <= 18 &&
					(IsTinyScalarBlock(firstBlock, constrainedValueTypeCall) || firstBlock.Instructions.Any(i =>
						i.Operation is M68kMachineOperation.Load or M68kMachineOperation.Store ||
						IsGuestMemoryIntrinsic(i, module))) &&
					!caller.HasExceptionHandlers && !caller.HasDynamicStackAllocation &&
					!target.Values.Values.Any(v => v.IsGcReference) &&
					!caller.Values.Values.Any(v => v.IsGcReference);
				var tinyMemoryHelper = romAccessor || !sizeFirstCosts &&
					(targetMethod.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
					target.Blocks.Count == 1 && target.Blocks[0].Instructions.Count <= 16 &&
					target.Blocks[0].Instructions.Count(i => IsGuestMemoryIntrinsic(i, module)) == 2;
				// Literal-address adapters emit a constant address, not two native
				// subroutine calls. Preserve the intrinsic origins when cloning so
				// emission resolves the literal in its defining assembly.
				var tinyLiteralHelper = (inlineRomAccessors || !sizeFirstCosts) && target.Blocks.Count == 1 &&
					target.Blocks[0].Instructions.Count <= 12 &&
					target.Blocks[0].Instructions.Count(i => IsLiteralAddressIntrinsic(i, module)) == 2;
				if (tinyMemoryOnly && !tinyMemoryHelper && !tinyLiteralHelper) continue;
				var additionalMemoryHelper = romAccessor || (tinyMemoryHelper ||
					inlineMemoryHelpers && singleUseCandidates.Contains(bodyIdentity)) &&
					(targetMethod.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
					!caller.HasExceptionHandlers && !caller.HasDynamicStackAllocation &&
					!caller.Values.Values.Any(v => v.IsGcReference);
				bool fixedRead = !tinyMemoryOnly && bodyIdentity == targetIdentity && fixedReads.Contains(bodyIdentity) &&
					caller.ArgumentHomes.Count == 0 &&
					CanEmbedFixedRead(caller, block, module, fixedReads) &&
					!caller.HasExceptionHandlers && !caller.HasDynamicStackAllocation &&
					!caller.Values.Values.Any(v => v.IsGcReference);
				if (!TryGetScalarInlineBody(
						target,
						caller,
						logicalCall,
						module,
						aggressive || fixedRead,
						fixedRead,
						trivialValueTypeConstructor,
						valueTypeAccessor,
						additionalMemoryHelper,
						tinyLiteralHelper,
						out var body,
						out var arguments,
						out var returnValues,
						out var guestMemoryIntrinsicWrapper))
				{
					continue;
				}
				// Resolved value-type accessors use the ordered scalar/field body
				// admitted above; they need no guest-wrapper caller-arity limit.
				if (logicalCall.DispatchKind == M68kMachineCallDispatchKind.Constrained &&
					// Cloning a pure scalar predicate preserves the byref receiver.
					// Every home access must already be reduced to a scalar argument.
					!(romAccessor && constrainedValueTypeCall && returnValues.Length == 1 &&
						body.All(i => i.Operation is M68kMachineOperation.Copy or M68kMachineOperation.Convert or
							M68kMachineOperation.Constant or M68kMachineOperation.Compare or M68kMachineOperation.Add or
							M68kMachineOperation.Subtract or M68kMachineOperation.Negate or M68kMachineOperation.Not or
							M68kMachineOperation.And or M68kMachineOperation.Or)) &&
					!trivialValueTypeConstructor &&
					!valueTypeAccessor &&
					(!guestMemoryIntrinsicWrapper ||
					 !M68kMachineInliningPolicy.AllowsGuestMemoryWrapper(callerMethod)))
				{
					continue;
				}

				var candidateLimit = aggressive ? 300 : 120;
				if (body.Count > candidateLimit)
				{
					continue;
				}
				var first = index;
				while (first > 0 && IsCallAbiPrefix(
					block.Instructions[first - 1],
					call,
					logicalCall.ArgumentValueIds))
				{
					first--;
				}
				var last = index;
				while (last + 1 < block.Instructions.Count &&
					IsCallAbiSuffix(
						block.Instructions[last + 1],
						logicalCall.ResultValueIds))
				{
					last++;
				}
				var removedCount = last - first + 1;
				var insertedCount = body.Count +
					(logicalCall.ResultValueIds.Length == 0 ? 0 : 1);
				var delta = insertedCount - removedCount;
				var beforeCost = M68kTargetCostModel.Estimate(
					block.Instructions.Skip(first).Take(removedCount),
					cpu,
					block.LoopDepth, sizeFirstCosts);
				var afterCost = M68kTargetCostModel.Estimate(
					body,
					cpu,
					block.LoopDepth, sizeFirstCosts) +
					(logicalCall.ResultValueIds.Length == 0
						? new M68kTargetCost()
						: M68kTargetCostModel.Estimate(
							[call with
								{
									Operation = M68kMachineOperation.Copy,
									Uses = [],
									Definitions = []
								}],
							cpu,
							block.LoopDepth));
				// The raw constructor body still carries incoming-ABI copies. Once
				// cloned, the local optimizer coalesces those copies around the one
				// field store. Counting them as lasting growth would retain a BSR/RTS
				// pair for a strictly smaller, faster local store.
				var forceInline = !additionalMemoryHelper && (guestMemoryIntrinsicWrapper || fixedRead) ||
					trivialValueTypeConstructor || valueTypeAccessor || romAccessor &&
					body.Count(i => i.Operation is not (M68kMachineOperation.Copy or
						M68kMachineOperation.Constant or M68kMachineOperation.Convert)) <= 2;
				var acceptedNormally = delta <= 0 &&
					M68kTargetCostModel.Accept(beforeCost, afterCost, cpu, sizeFirstCosts);
				var pressurePenalty = checked(4L * Math.Max(
					0,
					afterCost.AddedLiveValuePressure -
						beforeCost.AddedLiveValuePressure));
				var acceptedAsSingleUse = !acceptedNormally &&
					singleUseCandidates.Contains(bodyIdentity) &&
					afterCost.Bytes + pressurePenalty <
						beforeCost.Bytes + EstimateCost(target, cpu).Bytes;
				var acceptedAsTinyMemory = tinyMemoryHelper && body.Count <= 12 &&
					M68kTargetCostModel.Accept(beforeCost + EstimateCost(target, cpu),
						afterCost, cpu);
				var acceptedAsTinyLiteral = tinyLiteralHelper && body.Count <= 8 &&
					M68kTargetCostModel.Accept(beforeCost + EstimateCost(target, cpu), afterCost, cpu);
				if (!forceInline && !acceptedNormally && !acceptedAsSingleUse && !acceptedAsTinyMemory && !acceptedAsTinyLiteral)
				{
					continue;
				}

				var replacements = CloneScalarInlineBody(
					callerMethod,
					caller,
					call,
					logicalCall,
					body,
					arguments,
					returnValues,
					target);
				var removedInstructions = block.Instructions
					.Skip(first)
					.Take(removedCount)
					.ToArray();
				block.Instructions.RemoveRange(first, removedCount);
				block.Instructions.InsertRange(first, replacements);
				try
				{
					M68kMachineIrVerifier.Verify(caller);
				}
				catch (InvalidOperationException)
				{
					// Inlining is optional. Restore the exact ABI sequence if this
					// candidate exposes an unmodelled shared staging/result value.
					block.Instructions.RemoveRange(first, replacements.Count);
					block.Instructions.InsertRange(first, removedInstructions);
					continue;
				}
				index = first + replacements.Count - 1;
				count++;
				if (acceptedAsSingleUse) singleUseInlined++;
			}
		}
		if (count != 0)
		{
			caller.OptimizationStatistics = M68kMachineOptimizer.Run(caller, cpu);
		}
		return count;
	}

	private static bool TryRewriteExactGuestMemoryWrapperCall(
		CilMethod callerMethod,
		M68kMachineFunction caller,
		M68kMachineBlock block,
		int callIndex,
		CilMethod targetMethod,
		M68kMachineFunction target,
		M68kMachineInstruction call,
		M68kMachineLogicalCall wrapperCall,
		CompilationModule module)
	{
		if (target.ExceptionRegions.Count != 0 || target.HasDynamicStackAllocation ||
			!TryGetStraightLineInstructions(target, out var instructions))
		{
			return false;
		}

		if (instructions.LastOrDefault() is not
			{
				Operation: M68kMachineOperation.Return
			} returnInstruction ||
			instructions.Count(static instruction =>
				instruction.Operation == M68kMachineOperation.Return) != 1)
		{
			return false;
		}

		var intrinsicCandidates = instructions.Where(instruction =>
			IsGuestMemoryIntrinsic(instruction, module)).ToArray();
		if (intrinsicCandidates is not [var intrinsic] ||
			intrinsic.LogicalCall is not
			{
				DispatchKind: M68kMachineCallDispatchKind.Import,
				ResolvedTargets.Length: 0,
				RequiresNullCheck: false
			} intrinsicCall ||
			intrinsic.Immediate is not null ||
			intrinsic.Uses.Length != intrinsicCall.ArgumentValueIds.Length ||
			intrinsic.Definitions.Length != intrinsicCall.ResultValueIds.Length ||
			!intrinsic.Definitions.SequenceEqual(intrinsicCall.ResultValueIds) ||
			!returnInstruction.Uses.SequenceEqual(intrinsicCall.ResultValueIds))
		{
			return false;
		}
		var instanceArgumentCount = targetMethod.Signature.Header.IsInstance ? 1 : 0;
		var parameterCount = targetMethod.Signature.ParameterTypes.IsDefault
			? 0
			: targetMethod.Signature.ParameterTypes.Length;
		if (intrinsicCall.ArgumentValueIds.Length != parameterCount ||
			wrapperCall.ArgumentValueIds.Length != parameterCount + instanceArgumentCount ||
			call.Uses.Length != wrapperCall.ArgumentValueIds.Length ||
			wrapperCall.ResultValueIds.Length != intrinsicCall.ResultValueIds.Length ||
			call.Definitions.Length != intrinsic.Definitions.Length)
		{
			return false;
		}

		var argumentValues = new Dictionary<int, int>();
		foreach (var argument in instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Argument))
		{
			if (argument.ArgumentIndex is not { } argumentIndex ||
				argument.Uses.Length != 0 ||
				argument.Definitions is not [var definition] ||
				!argumentValues.TryAdd(argumentIndex, definition))
			{
				return false;
			}
		}

		// APTR is a verified transparent word. Its caller can carry those raw
		// bits as ManagedPointer while the wrapper's argument is Int32. Admit
		// that equivalence only for the intrinsic's address operand; offsets,
		// stored values, results and GC references retain exact kind checks.
		var nativeAddressValues = new HashSet<int>();
		if (parameterCount > 0 &&
			targetMethod.Signature.ParameterTypes[0] is
				{ Kind: CilTypeKind.ValueType, DisplayName: "Amiga.APTR" } addressType &&
			module.IsTransparentScalarType(addressType) &&
			argumentValues.TryGetValue(instanceArgumentCount, out var addressArgument))
		{
			nativeAddressValues.Add(addressArgument);
			nativeAddressValues.Add(intrinsic.Uses[0]);
		}
		var admittedInstructions = new HashSet<int> { intrinsic.Id };
		var operandPlans = new List<(
			int WrapperArgumentIndex,
			IReadOnlyList<M68kMachineInstruction> ArgumentCopies,
			int PhysicalUse,
			M68kMachineInstruction? StagingCopy)>();
		for (var parameterIndex = 0; parameterIndex < parameterCount; parameterIndex++)
		{
			var wrapperArgumentIndex = instanceArgumentCount + parameterIndex;
			var argumentValue = intrinsicCall.ArgumentValueIds[parameterIndex];
			if (!TryTraceExactArgument(
					argumentValue,
					wrapperArgumentIndex,
					argumentValues,
					instructions,
					admittedInstructions,
					out var argumentDefinition,
					out var argumentCopies))
			{
				return false;
			}

			var physicalUse = intrinsic.Uses[parameterIndex];
			M68kMachineInstruction? stagingCopy = null;
			if (physicalUse != argumentValue)
			{
				var stagingCopies = instructions.Where(instruction =>
					instruction.Definitions.Contains(physicalUse)).ToArray();
				if (stagingCopies is not [var candidateStagingCopy] ||
					!IsExactCopy(candidateStagingCopy) ||
					candidateStagingCopy.Uses is not [var source] ||
					source != argumentValue ||
					candidateStagingCopy.Definitions is not [var definition] ||
					definition != physicalUse)
				{
					return false;
				}
				stagingCopy = candidateStagingCopy;
				if (!admittedInstructions.Add(stagingCopy.Id))
				{
					return false;
				}
			}

			if (!HaveCompatibleRepresentation(
					caller.Values[wrapperCall.ArgumentValueIds[wrapperArgumentIndex]],
					target.Values[argumentDefinition]))
			{
				return false;
			}
			operandPlans.Add((
				wrapperArgumentIndex,
				argumentCopies,
				physicalUse,
				stagingCopy));
		}
		for (var resultIndex = 0; resultIndex < intrinsic.Definitions.Length;
			resultIndex++)
		{
			if (!CanSubstituteMachineValue(
					caller.Values[call.Definitions[resultIndex]],
					target.Values[intrinsic.Definitions[resultIndex]]))
			{
				return false;
			}
		}

		if (instructions.Any(instruction =>
			instruction.Operation is not M68kMachineOperation.Argument and not
				M68kMachineOperation.Return &&
			!admittedInstructions.Contains(instruction.Id)))
		{
			return false;
		}
		var intrinsicOrigin = (intrinsic.Origin ??
			target.OriginAt(intrinsic.IlOffset, intrinsic.SourceInstruction))?
			.AtInlineSite(callerMethod, call.Origin!.SourceInstruction);
		if (intrinsicOrigin is null)
		{
			return false;
		}
		if (operandPlans.Any(operand =>
			operand.StagingCopy is null && operand.ArgumentCopies.Count == 0 &&
			!CanSubstituteMachineValue(
				caller.Values[wrapperCall.ArgumentValueIds[
					operand.WrapperArgumentIndex]],
				target.Values[operand.PhysicalUse]) &&
			!CanSubstituteMachineValue(
				caller.Values[call.Uses[operand.WrapperArgumentIndex]],
				target.Values[operand.PhysicalUse])))
		{
			return false;
		}
		var mappedPhysicalUses = ImmutableArray.CreateBuilder<int>(parameterCount);
		var mappedArguments = ImmutableArray.CreateBuilder<int>(parameterCount);
		var insertedCopies = new List<M68kMachineInstruction>();
		var insertedValues = new List<int>();
		var copyOrigins = new Dictionary<int, M68kMachineInstructionOrigin>();
		foreach (var sourceCopy in operandPlans
			.SelectMany(static operand => operand.ArgumentCopies.Concat(
				operand.StagingCopy is null ? [] : [operand.StagingCopy]))
			.DistinctBy(static sourceCopy => sourceCopy.Id))
		{
			var copyOrigin = (sourceCopy.Origin ?? target.OriginAt(
				sourceCopy.IlOffset,
					sourceCopy.SourceInstruction))?.AtInlineSite(
					callerMethod,
					call.Origin!.SourceInstruction);
			if (copyOrigin is null)
			{
				return false;
			}
			copyOrigins.Add(sourceCopy.Id, copyOrigin);
		}
		foreach (var operand in operandPlans)
		{
			var mappedArgument = wrapperCall.ArgumentValueIds[
				operand.WrapperArgumentIndex];
			foreach (var argumentCopy in operand.ArgumentCopies)
			{
				mappedArgument = CloneCopy(argumentCopy, mappedArgument);
			}
			mappedArguments.Add(mappedArgument);

			var existingPhysicalUse = call.Uses[operand.WrapperArgumentIndex];
			var targetPhysicalValue = target.Values[operand.PhysicalUse];
			if (operand.StagingCopy is not { } sourceStaging)
			{
				if (CanSubstituteMachineValue(
					caller.Values[mappedArgument],
					targetPhysicalValue))
				{
					mappedPhysicalUses.Add(mappedArgument);
					continue;
				}
				if (operand.ArgumentCopies.Count == 0 &&
					CanSubstituteMachineValue(
						caller.Values[existingPhysicalUse],
						targetPhysicalValue))
				{
					mappedPhysicalUses.Add(existingPhysicalUse);
					continue;
				}
				// A non-empty exact copy chain ends in ArgumentValue, which is
				// also PhysicalUse when the intrinsic has no separate staging
				// copy. The cloned value therefore has the target constraint.
				mappedPhysicalUses.Add(mappedArgument);
				continue;
			}
			mappedPhysicalUses.Add(CloneCopy(sourceStaging, mappedArgument));
		}
		var mappedCall = intrinsicCall with
		{
			ArgumentValueIds = mappedArguments.MoveToImmutable(),
			ResultValueIds = wrapperCall.ResultValueIds,
			Origin = intrinsicOrigin
		};
		var replacement = call with
		{
			Operation = intrinsic.Operation,
			Uses = mappedPhysicalUses.MoveToImmutable(),
			Clobbers = intrinsic.Clobbers,
			MemoryEffect = intrinsic.MemoryEffect,
			IsSafepoint = intrinsic.IsSafepoint,
			MayThrow = intrinsic.MayThrow,
			ProducesConditionCodes = intrinsic.ProducesConditionCodes,
			ConsumesConditionCodes = intrinsic.ConsumesConditionCodes,
			SourceInstruction = intrinsic.SourceInstruction,
			SpillSlotIndex = intrinsic.SpillSlotIndex,
			ArgumentIndex = intrinsic.ArgumentIndex,
			StackVarargsRegister = intrinsic.StackVarargsRegister,
			Immediate = intrinsic.Immediate,
			AllowCopyCoalescing = intrinsic.AllowCopyCoalescing,
			TransportsManagedByrefOwner = intrinsic.TransportsManagedByrefOwner,
			BranchCondition = intrinsic.BranchCondition,
			RequiresLiveCallerFrame = intrinsic.RequiresLiveCallerFrame,
			ConstantValue = intrinsic.ConstantValue,
			Origin = intrinsicOrigin,
			LogicalCall = mappedCall
		};
		block.Instructions.InsertRange(callIndex, insertedCopies);
		block.Instructions[callIndex + insertedCopies.Count] = replacement;
		try
		{
			M68kMachineIrVerifier.Verify(caller);
		}
		catch (InvalidOperationException)
		{
			block.Instructions.RemoveRange(callIndex, insertedCopies.Count);
			block.Instructions[callIndex] = call;
			foreach (var value in insertedValues)
			{
				caller.ManagedByrefTypes.Remove(value);
				caller.Values.Remove(value);
			}
			return false;
		}
		// The wrapper's return used a fixed ABI register. The intrinsic has
		// no such ABI: retaining D0 here would force live loads out of D0 even
		// when the new operation can write directly to another register.
		for (var index = 0; index < call.Definitions.Length; index++)
		{
			var result = caller.Values[call.Definitions[index]];
			var nativeResult = target.Values[intrinsic.Definitions[index]];
			caller.Values[result.Id] = result with
			{
				AllowedRegisters = nativeResult.AllowedRegisters,
				PrecoloredRegister = nativeResult.PrecoloredRegister
			};
		}
		return true;

		int CloneCopy(M68kMachineInstruction sourceCopy, int sourceValue)
		{
			var targetValue = target.Values[sourceCopy.Definitions[0]];
			var clonedValue = caller.CreateValue(
				targetValue.Kind,
				targetValue.Width,
				targetValue.AllowedRegisters,
				targetValue.PrecoloredRegister,
				targetValue.IsGcReference,
				targetValue.IsRematerializable,
				targetValue.SpillWeight,
				targetValue.IsSpillTemporary);
			insertedValues.Add(clonedValue.Id);
			if (target.ManagedByrefTypes.TryGetValue(
				targetValue.Id,
				out var managedByrefType))
			{
				caller.ManagedByrefTypes.Add(clonedValue.Id, managedByrefType);
			}
			insertedCopies.Add(caller.CreateInstruction(
				sourceCopy.Operation,
				call.IlOffset,
				uses: [sourceValue],
				definitions: [clonedValue.Id],
				clobbers: sourceCopy.Clobbers,
				memoryEffect: sourceCopy.MemoryEffect,
				isSafepoint: sourceCopy.IsSafepoint,
				mayThrow: sourceCopy.MayThrow,
				producesConditionCodes: sourceCopy.ProducesConditionCodes,
				consumesConditionCodes: sourceCopy.ConsumesConditionCodes,
				sourceInstruction: sourceCopy.SourceInstruction,
				spillSlotIndex: sourceCopy.SpillSlotIndex,
				argumentIndex: sourceCopy.ArgumentIndex,
				stackVarargsRegister: sourceCopy.StackVarargsRegister,
				immediate: sourceCopy.Immediate,
				allowCopyCoalescing: sourceCopy.AllowCopyCoalescing,
				transportsManagedByrefOwner:
					sourceCopy.TransportsManagedByrefOwner,
				branchCondition: sourceCopy.BranchCondition,
				requiresLiveCallerFrame: sourceCopy.RequiresLiveCallerFrame,
				constantValue: sourceCopy.ConstantValue,
				origin: copyOrigins[sourceCopy.Id]));
			return clonedValue.Id;
		}

		bool CanSubstituteMachineValue(
			M68kMachineValue replacement,
			M68kMachineValue original) =>
			HaveCompatibleRepresentation(replacement, original) &&
			replacement.AllowedRegisters.Except(original.AllowedRegisters).IsEmpty;

		bool HaveCompatibleRepresentation(
			M68kMachineValue replacement,
			M68kMachineValue original) =>
			(replacement.Kind == original.Kind ||
			 nativeAddressValues.Contains(original.Id) &&
			 replacement.Width == M68kMachineValueWidth.Long &&
			 !replacement.IsGcReference && !original.IsGcReference &&
			 replacement.Kind is CilStackValueKind.Int32 or CilStackValueKind.ManagedPointer &&
			 original.Kind is CilStackValueKind.Int32 or CilStackValueKind.ManagedPointer) &&
			replacement.Width == original.Width &&
			replacement.IsGcReference == original.IsGcReference;

		static bool TryTraceExactArgument(
			int value,
			int expectedArgumentIndex,
			IReadOnlyDictionary<int, int> argumentValues,
			IReadOnlyList<M68kMachineInstruction> instructions,
			ISet<int> admittedInstructions,
			out int argumentDefinition,
			out IReadOnlyList<M68kMachineInstruction> argumentCopies)
		{
			argumentDefinition = -1;
			argumentCopies = [];
			var copies = new List<M68kMachineInstruction>();
			var visited = new HashSet<int>();
			while (visited.Add(value))
			{
				if (argumentValues.TryGetValue(expectedArgumentIndex, out var argument) &&
					argument == value)
				{
					argumentDefinition = argument;
					copies.Reverse();
					argumentCopies = copies;
					return true;
				}
				var definitions = instructions.Where(instruction =>
					instruction.Definitions.Contains(value)).ToArray();
				if (definitions is not [var copy] ||
					!IsExactCopy(copy) ||
					copy.Uses is not [var source])
				{
					return false;
				}
				admittedInstructions.Add(copy.Id);
				copies.Add(copy);
				value = source;
			}
			return false;
		}

		static bool IsExactCopy(M68kMachineInstruction instruction) =>
			instruction.Operation == M68kMachineOperation.Copy &&
			instruction.Uses.Length == 1 &&
			instruction.Definitions.Length == 1 &&
			instruction.MemoryEffect == M68kMachineMemoryEffect.None &&
			!instruction.IsSafepoint && !instruction.MayThrow &&
			!instruction.ProducesConditionCodes &&
			!instruction.ConsumesConditionCodes &&
			!instruction.RequiresLiveCallerFrame &&
			instruction.LogicalCall is null;

		static bool TryGetStraightLineInstructions(
			M68kMachineFunction function,
			out IReadOnlyList<M68kMachineInstruction> instructions)
		{
			instructions = [];
			if (function.Blocks.Count == 0 ||
				function.Blocks.Any(static candidate =>
					candidate.Phis.Count != 0 || candidate.IsExceptionEntry ||
					candidate.PredecessorEdges.Any(static edge =>
						edge.Kind != M68kMachineEdgeKind.Normal) ||
					candidate.SuccessorEdges.Any(static edge =>
						edge.Kind != M68kMachineEdgeKind.Normal) ||
					candidate.Successors.Count > 1))
			{
				return false;
			}

			var blocks = function.Blocks.ToDictionary(static candidate => candidate.Id);
			if (!blocks.TryGetValue(function.EntryBlockId, out var current))
			{
				return false;
			}
			var visited = new HashSet<int>();
			var ordered = new List<M68kMachineInstruction>();
			int? predecessor = null;
			while (visited.Add(current.Id))
			{
				if (predecessor is null
					? current.Predecessors.Count != 0
					: current.Predecessors is not [var source] ||
					  source != predecessor.Value)
				{
					return false;
				}
				ordered.AddRange(current.Instructions);
				if (current.Successors.Count == 0)
				{
					instructions = ordered;
					return visited.Count == function.Blocks.Count;
				}
				predecessor = current.Id;
				if (!blocks.TryGetValue(current.Successors[0], out current))
				{
					return false;
				}
			}
			return false;
		}
	}

	private static bool IsTrivialValueTypeConstructor(
		CilMethod constructor,
		M68kMachineLogicalCall logicalCall,
		CompilationModule module)
	{
		if (constructor.Name != ".ctor" ||
			!constructor.Signature.Header.IsInstance ||
			!constructor.Signature.ReturnType.IsVoid ||
			constructor.Signature.ParameterTypes.Length is < 1 or > 3 ||
			constructor.Locals.Length != 0 ||
			constructor.ExceptionRegions.Count != 0 ||
			module.GetMethodDeclaringType(constructor).Kind != CilTypeKind.ValueType ||
			logicalCall.ArgumentValueIds.Length != constructor.Signature.ParameterTypes.Length + 1 ||
			logicalCall.ResultValueIds.Length != 0)
		{
			return false;
		}

		var body = constructor.Instructions
			.Where(static instruction => instruction.OpCode != OpCodes.Nop)
			.ToArray();
		var count = constructor.Signature.ParameterTypes.Length;
		if (body.Length != count * 3 + 1 || body[^1].OpCode != OpCodes.Ret)
		{
			return false;
		}
		for (var index = 0; index < count; index++)
		{
			var store = body[index * 3 + 2];
			if (!TryGetArgumentIndex(body[index * 3], out var thisIndex) || thisIndex != 0 ||
				!TryGetArgumentIndex(body[index * 3 + 1], out var valueIndex) ||
				valueIndex < 1 || valueIndex > count || store.OpCode != OpCodes.Stfld)
				return false;
			var parameter = constructor.Signature.ParameterTypes[valueIndex - 1];
			var field = module.ResolveFieldToken((int)store.Operand!, constructor, store.Offset);
			if (field.IsStatic || field.DeclaringType != constructor.DeclaringType ||
				field.ModuleName != constructor.ModuleName || field.Type != parameter ||
				parameter.Kind == CilTypeKind.ManagedReference ||
				!(parameter.IsSupportedScalar && parameter.Size <= 4 || module.IsTransparentScalarType(parameter)))
				return false;
		}
		return true;

		static bool TryGetArgumentIndex(
			CilInstruction instruction,
			out int index)
		{
			var op = instruction.OpCode;
			if (op == OpCodes.Ldarg_0)
			{
				index = 0;
				return true;
			}
			if (op == OpCodes.Ldarg_1)
			{
				index = 1;
				return true;
			}
			if (op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3)
			{
				index = op == OpCodes.Ldarg_2 ? 2 : 3;
				return true;
			}
			if (op == OpCodes.Ldarg || op == OpCodes.Ldarg_S)
			{
				index = Convert.ToInt32(instruction.Operand);
				return true;
			}
			index = default;
			return false;
		}
	}

	private static bool IsTinyScalarBlock(M68kMachineBlock block, bool constrained)
	{
		int operations = 0;
		foreach (var i in block.Instructions)
		{
			if (i.Operation is M68kMachineOperation.Argument or M68kMachineOperation.Copy or
				M68kMachineOperation.Convert or M68kMachineOperation.Constant or M68kMachineOperation.Return)
				continue;
			if (constrained && i.Operation == M68kMachineOperation.ArgumentLoad) continue;
			if (i.Operation is not (M68kMachineOperation.Compare or M68kMachineOperation.Add or
				M68kMachineOperation.Subtract or M68kMachineOperation.Negate or M68kMachineOperation.Not or
				M68kMachineOperation.And or M68kMachineOperation.Or) || ++operations > (constrained ? 3 : 2))
				return false;
		}
		return true;
	}

	private static bool TryGetScalarInlineBody(
		M68kMachineFunction target,
		M68kMachineFunction caller,
		M68kMachineLogicalCall logicalCall,
		CompilationModule module,
		bool allowGuestMemoryIntrinsic,
		bool fixedRead,
		bool allowTrivialValueTypeConstructor,
		bool allowValueTypeAccessor,
		bool allowAdditionalMemory,
		bool allowLiteralAddress,
		out IReadOnlyList<M68kMachineInstruction> body,
		out IReadOnlyDictionary<int, int> arguments,
		out ImmutableArray<int> returnValues,
		out bool guestMemoryIntrinsicWrapper)
	{
		body = [];
		arguments = new Dictionary<int, int>();
		returnValues = [];
		guestMemoryIntrinsicWrapper = false;
		if (target.ExceptionRegions.Count != 0 || target.HasDynamicStackAllocation ||
			!TryGetScalarInlineInstructions(target, caller, logicalCall,
				allowGuestMemoryIntrinsic, out var instructions))
		{
			return false;
		}
		if (instructions.LastOrDefault() is not
			{
				Operation: M68kMachineOperation.Return
			} returnInstruction ||
			// A discarded result can omit the ABI copy, never the read.
			returnInstruction.Uses.Length != logicalCall.ResultValueIds.Length &&
			!(fixedRead && logicalCall.ResultValueIds.Length == 0 && returnInstruction.Uses.Length == 1))
		{
			return false;
		}
		var argumentMap = new Dictionary<int, int>();
		foreach (var argument in instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Argument))
		{
			if (argument.ArgumentIndex is not { } argumentIndex ||
				argument.Definitions is not [var definition] ||
				argumentIndex < 0 || argumentIndex >= logicalCall.ArgumentValueIds.Length ||
				!argumentMap.TryAdd(definition, logicalCall.ArgumentValueIds[argumentIndex]))
			{
				return false;
			}
		}
		{
			foreach (var load in instructions.Where(i => i.Operation == M68kMachineOperation.ArgumentLoad))
			{
				if (load.ArgumentIndex is not { } index || index < 0 || index >= logicalCall.ArgumentValueIds.Length ||
					load.Definitions is not [var value] || load.MemoryOffset != 0 || load.MemorySize != 4 ||
					!target.ArgumentHomes.TryGetValue(index, out var home) || home.Size != 4 || home.HasGcReferences ||
					instructions.Any(i => i.ArgumentIndex == index && i.Operation is
						M68kMachineOperation.ArgumentAddress or M68kMachineOperation.ArgumentStore)) continue;
				// Transparent pointer values are passed as their four-byte carrier.
				// A read-only home created for Raw does not require a memory load or
				// prevent an ordinary static pointer-arithmetic helper from inlining.
				if (!allowValueTypeAccessor)
				{
					if (target.SourceMethod is not { } method) continue;
					var parameter = index - (method.Signature.Header.IsInstance ? 1 : 0);
					if (parameter < 0 || parameter >= method.Signature.ParameterTypes.Length ||
						!module.IsTransparentScalarType(method.Signature.ParameterTypes[parameter])) continue;
				}
				// An address-only scalar parameter may have no explicit Argument
				// value; its prologue home is initialized by the ABI. Once Raw has
				// become a read-only ArgumentLoad, the caller's argument is its seed.
				argumentMap[value] = logicalCall.ArgumentValueIds[index];
			}
		}
		var inlineBody = instructions
			.Where(static instruction => instruction.Operation is not
				M68kMachineOperation.Argument and not M68kMachineOperation.Return)
			.Where(instruction => instruction.Operation != M68kMachineOperation.ArgumentLoad ||
				instruction.Definitions is not [var value] || !argumentMap.ContainsKey(value))
			.ToArray();
		var guestMemoryIntrinsicCount = inlineBody.Count(instruction =>
			IsGuestMemoryIntrinsic(instruction, module));
		var trivialConstructorStoreCount = inlineBody.Count(
			IsTrivialValueTypeConstructorStore);
		var ordinaryMemoryCount = inlineBody.Count(IsOrdinaryMemory);
		var isTrivialValueTypeConstructorBody =
			allowTrivialValueTypeConstructor &&
			trivialConstructorStoreCount is >= 1 and <= 3 &&
			inlineBody.All(instruction =>
				IsPureScalarInstruction(instruction) ||
				IsTrivialValueTypeConstructorStore(instruction));
		if (inlineBody.Any(instruction =>
			!IsPureScalarInstruction(instruction) &&
			!(allowLiteralAddress && IsLiteralAddressIntrinsic(instruction, module)) &&
			!(isTrivialValueTypeConstructorBody &&
			  IsTrivialValueTypeConstructorStore(instruction)) &&
			!(allowValueTypeAccessor && IsOrdinaryMemory(instruction) &&
			  (instruction.Operation == M68kMachineOperation.Load &&
			   instruction.SourceInstruction?.OpCode == OpCodes.Ldfld ||
			   instruction.Operation == M68kMachineOperation.Store &&
			   instruction.SourceInstruction?.OpCode == OpCodes.Stfld)) &&
			!((allowAdditionalMemory || fixedRead) && IsOrdinaryMemory(instruction)) &&
			!((allowGuestMemoryIntrinsic || allowAdditionalMemory) &&
			  IsGuestMemoryIntrinsic(instruction, module))) ||
			guestMemoryIntrinsicCount + ordinaryMemoryCount > (allowAdditionalMemory || allowValueTypeAccessor || isTrivialValueTypeConstructorBody ? 3 : 1) ||
			guestMemoryIntrinsicCount + ordinaryMemoryCount != 0 && inlineBody.Length > (allowAdditionalMemory || allowValueTypeAccessor || isTrivialValueTypeConstructorBody ? 24 : 8))
		{
			return false;
		}
		guestMemoryIntrinsicWrapper = guestMemoryIntrinsicCount == 1;
		body = inlineBody;
		arguments = argumentMap;
		returnValues = returnInstruction.Uses;
		return true;

		static bool IsPureScalarInstruction(M68kMachineInstruction instruction) =>
			instruction.Operation is (
				M68kMachineOperation.Copy or
				M68kMachineOperation.Constant or
				M68kMachineOperation.Add or
				M68kMachineOperation.Subtract or
				M68kMachineOperation.Multiply or
				M68kMachineOperation.And or
				M68kMachineOperation.Or or
				M68kMachineOperation.Xor or
				M68kMachineOperation.Negate or
				M68kMachineOperation.Not or
				M68kMachineOperation.Shift or
				M68kMachineOperation.Compare or
				M68kMachineOperation.Convert) &&
			instruction.MemoryEffect == M68kMachineMemoryEffect.None &&
			!instruction.MayThrow && !instruction.IsSafepoint &&
			!instruction.RequiresLiveCallerFrame &&
				instruction.LogicalCall is null;
		static bool IsOrdinaryMemory(M68kMachineInstruction instruction) =>
			instruction.Operation is M68kMachineOperation.Load or M68kMachineOperation.Store &&
			instruction.MemoryEffect is M68kMachineMemoryEffect.Read or M68kMachineMemoryEffect.Write &&
			!instruction.IsSafepoint && !instruction.RequiresLiveCallerFrame && instruction.LogicalCall is null &&
			instruction.MemorySize is >= 0 and <= 4;

		static bool IsTrivialValueTypeConstructorStore(
			M68kMachineInstruction instruction) =>
			instruction.Operation == M68kMachineOperation.Store &&
			instruction.SourceInstruction?.OpCode == OpCodes.Stfld &&
			instruction.Uses.Length == 2 &&
			instruction.Definitions.Length == 0 &&
			instruction.MemoryEffect == M68kMachineMemoryEffect.Write &&
			!instruction.IsSafepoint &&
			instruction.MayThrow &&
			!instruction.RequiresLiveCallerFrame &&
			instruction.LogicalCall is null;

	}

	// Constant arguments can select a straight-line path through a small helper.
	// Keep the shared callee intact: a dynamic caller or address-taken root still
	// needs every branch. The ordinary scalar/memory admission and cost checks
	// below remain authoritative for the selected instructions.
	private static bool TryGetScalarInlineInstructions(
		M68kMachineFunction target,
		M68kMachineFunction caller,
		M68kMachineLogicalCall call,
		bool allowConstantPath,
		out IReadOnlyList<M68kMachineInstruction> instructions)
	{
		instructions = [];
		if (target.Blocks.Count == 1 && target.Blocks[0].Phis.Count == 0)
		{
			instructions = target.Blocks[0].Instructions;
			return true;
		}
		if (!allowConstantPath || target.Blocks.Any(static block => block.IsExceptionEntry ||
			block.PredecessorEdges.Any(static edge => edge.Kind != M68kMachineEdgeKind.Normal) ||
			block.SuccessorEdges.Any(static edge => edge.Kind != M68kMachineEdgeKind.Normal)))
			return false;

		var callerConstants = caller.Blocks.SelectMany(static block => block.Instructions)
			.Where(static instruction => instruction.Operation == M68kMachineOperation.Constant &&
				instruction.Definitions.Length == 1 && instruction.ConstantValue is not null)
			.ToDictionary(static instruction => instruction.Definitions[0],
				static instruction => instruction.ConstantValue!.Value);
		var constants = new Dictionary<int, M68kMachineConstant>();
		var blocks = target.Blocks.ToDictionary(static block => block.Id);
		if (!blocks.TryGetValue(target.EntryBlockId, out var current)) return false;
		var visited = new HashSet<int>();
		var ordered = new List<M68kMachineInstruction>();
		int? predecessor = null;
		while (visited.Add(current.Id))
		{
			foreach (var phi in current.Phis)
			{
				if (predecessor is not { } incoming || !phi.Inputs.TryGetValue(incoming, out var value))
					return false;
				ordered.Add(M68kMachineInstruction.Create(-1, M68kMachineOperation.Copy,
					current.StartIlOffset, uses: [value], definitions: [phi.Definition]));
				if (constants.TryGetValue(value, out var known)) constants[phi.Definition] = known;
			}
			foreach (var instruction in current.Instructions)
			{
				if (instruction.Operation is M68kMachineOperation.Branch or M68kMachineOperation.ConditionalBranch)
					continue;
				ordered.Add(instruction);
				if (instruction.Definitions is not [var definition]) continue;
				if (instruction.Operation == M68kMachineOperation.Argument && instruction.ArgumentIndex is { } index &&
					index >= 0 && index < call.ArgumentValueIds.Length &&
					callerConstants.TryGetValue(call.ArgumentValueIds[index], out var argument))
					constants[definition] = argument;
				else if (instruction.Operation == M68kMachineOperation.Constant && instruction.ConstantValue is { } literal)
					constants[definition] = literal;
				else if (instruction.Operation == M68kMachineOperation.Copy && instruction.Uses is [var source] &&
					constants.TryGetValue(source, out var copy))
					constants[definition] = copy;
				else if (M68kMachineOptimizer.TryEvaluate(target, instruction, constants, out var folded))
					constants[definition] = folded;
			}
			if (current.Instructions.LastOrDefault() is not { } terminator) return false;
			if (terminator.Operation == M68kMachineOperation.Return && current.Successors.Count == 0)
			{
				instructions = ordered;
				return true;
			}
			int successor;
			if (terminator.Operation == M68kMachineOperation.ConditionalBranch && current.Successors.Count == 2 &&
				M68kMachineOptimizer.TryEvaluateBranch(terminator, constants, out var takeTarget))
				successor = current.Successors[takeTarget ? 0 : 1];
			else if (current.Successors is [var only] &&
				terminator.Operation is not M68kMachineOperation.ConditionalBranch and not M68kMachineOperation.Switch)
				successor = only;
			else return false;
			predecessor = current.Id;
			if (!blocks.TryGetValue(successor, out current)) return false;
		}
		return false; // A loop cannot become a finite scalar inline body.
	}

	private static bool IsLiteralAddressIntrinsic(M68kMachineInstruction instruction, CompilationModule module)
	{
		if (instruction.Operation != M68kMachineOperation.Call || instruction.RequiresLiveCallerFrame ||
			instruction.Origin is not { SourceInstruction.Operand: int token } origin ||
			origin.SourceInstruction.OpCode != OpCodes.Call) return false;
		var reference = module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset);
		return reference.ImportName is "intrinsic:cstring-from-literal" or "intrinsic:cstring-to-uint32";
	}

	private static bool IsGuestMemoryIntrinsic(
		M68kMachineInstruction instruction,
		CompilationModule module,
		bool fixedRead = false)
	{
		if (instruction.Operation != M68kMachineOperation.Call ||
			instruction.LogicalCall is null ||
			instruction.RequiresLiveCallerFrame ||
			instruction.Origin is not { SourceInstruction.Operand: int token } origin ||
			origin.SourceInstruction.OpCode != OpCodes.Call &&
			origin.SourceInstruction.OpCode != OpCodes.Callvirt)
		{
			return false;
		}
		var reference = module.ResolveMethodToken(
			token, origin.SourceMethod, origin.SourceInstruction.Offset);
		return fixedRead ? reference.ImportName == "intrinsic:aptr-read-uint32"
			: M68kMachineInliningPolicy.IsGuestMemoryIntrinsic(reference.ImportName);
	}

	private static List<M68kMachineInstruction> CloneScalarInlineBody(
		CilMethod callerMethod,
		M68kMachineFunction caller,
		M68kMachineInstruction call,
		M68kMachineLogicalCall logicalCall,
		IReadOnlyList<M68kMachineInstruction> body,
		IReadOnlyDictionary<int, int> arguments,
		ImmutableArray<int> returnValues,
		M68kMachineFunction target)
	{
		var values = new Dictionary<int, int>(arguments);
		var result = new List<M68kMachineInstruction>();
		foreach (var instruction in body)
		{
			foreach (var definition in instruction.Definitions)
			{
				var source = target.Values[definition];
				var clone = caller.CreateValue(
					source.Kind,
					source.Width,
					source.AllowedRegisters,
					isGcReference: source.IsGcReference,
					isRematerializable: source.IsRematerializable,
					spillWeight: source.SpillWeight);
				values.Add(definition, clone.Id);
				if (target.ManagedByrefTypes.TryGetValue(definition, out var byrefType))
					caller.ManagedByrefTypes[clone.Id] = byrefType;
			}
		}
		// Logical call operands outlive their physical materialization. For
		// example, a guest-memory displacement is embedded in Immediate and its
		// constant instruction can die, while the logical argument still has an
		// identity in Values until ABI finalization. Clone those metadata-only
		// identities too; they need no emitted definition or register move.
		foreach (var value in body.SelectMany(static instruction =>
			(instruction.LogicalCall?.ArgumentValueIds ?? [])
				.Concat(instruction.LogicalCall?.ResultValueIds ?? [])).Distinct())
		{
			if (values.ContainsKey(value))
				continue;
			var source = target.Values[value];
			var clone = caller.CreateValue(
				source.Kind,
				source.Width,
				source.AllowedRegisters,
				isGcReference: source.IsGcReference,
				isRematerializable: source.IsRematerializable,
				spillWeight: source.SpillWeight);
			values.Add(value, clone.Id);
		}
		foreach (var instruction in body)
		{
			var origin = (instruction.Origin ??
				target.OriginAt(instruction.IlOffset, instruction.SourceInstruction))?
				.AtInlineSite(callerMethod, call.Origin!.SourceInstruction);
			var nestedLogicalCall = instruction.LogicalCall is { } nested
				? nested with
				{
					ArgumentValueIds = nested.ArgumentValueIds
						.Select(value => values[value]).ToImmutableArray(),
					ResultValueIds = nested.ResultValueIds
						.Select(value => values[value]).ToImmutableArray(),
					Origin = origin!
				}
				: null;
			result.Add(caller.CreateInstruction(
				instruction.Operation,
				call.IlOffset,
				instruction.Uses.Select(use => values[use]),
				instruction.Definitions.Select(definition => values[definition]),
				instruction.Clobbers,
				instruction.MemoryEffect,
				instruction.IsSafepoint,
				instruction.MayThrow,
				instruction.ProducesConditionCodes,
				instruction.ConsumesConditionCodes,
				instruction.SourceInstruction,
				instruction.SpillSlotIndex,
				instruction.ArgumentIndex,
				instruction.StackVarargsRegister,
				instruction.Immediate,
				instruction.AllowCopyCoalescing,
				instruction.TransportsManagedByrefOwner,
				instruction.BranchCondition,
				instruction.RequiresLiveCallerFrame,
				instruction.ConstantValue,
				origin,
					nestedLogicalCall) with { MemoryOffset = instruction.MemoryOffset, MemorySize = instruction.MemorySize });
		}
		for (var index = 0; index < logicalCall.ResultValueIds.Length; index++)
		{
			var mappedReturn = values.GetValueOrDefault(
				returnValues[index],
				arguments.GetValueOrDefault(returnValues[index]));
			var returned = caller.Values[mappedReturn];
			var resultValue = caller.Values[logicalCall.ResultValueIds[index]];
			if (!returned.IsGcReference && returned.Width == M68kMachineValueWidth.Long &&
				returned.AllowedRegisters == M68kRegisterSet.DataOrAddress &&
				resultValue.PrecoloredRegister is null && resultValue.Kind == returned.Kind &&
				resultValue.AllowedRegisters == M68kRegisterSet.Data)
				caller.Values[resultValue.Id] = resultValue with { AllowedRegisters = M68kRegisterSet.DataOrAddress };
			result.Add(caller.CreateInstruction(
				M68kMachineOperation.Copy,
				call.IlOffset,
				uses: [mappedReturn],
				definitions: [logicalCall.ResultValueIds[index]],
				origin: call.Origin));
		}
		return result;
	}

	private static bool IsCallAbiPrefix(
		M68kMachineInstruction instruction,
		M68kMachineInstruction call,
		ImmutableArray<int> logicalArguments) =>
		instruction.IlOffset == call.IlOffset &&
		(instruction.Operation == M68kMachineOperation.OutgoingArgumentPush ||
		 instruction.Operation == M68kMachineOperation.Copy &&
		 instruction.SourceInstruction?.Offset == call.SourceInstruction?.Offset &&
		 instruction.Definitions.Any(call.Uses.Contains) &&
		 instruction.Definitions.All(definition =>
			!logicalArguments.Contains(definition)));

	private static bool IsCallAbiSuffix(
		M68kMachineInstruction instruction,
		ImmutableArray<int> logicalResults) =>
		instruction.Operation == M68kMachineOperation.OutgoingArgumentCleanup ||
		instruction.Operation == M68kMachineOperation.Copy &&
			instruction.Definitions.Any(logicalResults.Contains);

	private static int InstructionCount(M68kMachineFunction function) =>
		function.Blocks.Sum(static block => block.Instructions.Count);

	private static ImmutableArray<CilMethodIdentity> ResolveClosedWorldTargets(
		M68kMachineInstruction instruction,
		M68kMachineLogicalCall logicalCall,
		CompilationModule module,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions)
	{
		if (instruction.Origin is not { } origin ||
			origin.SourceInstruction is not { Operand: int token } source ||
			source.OpCode != OpCodes.Callvirt)
		{
			return logicalCall.ResolvedTargets;
		}
		var declaration = module.ResolveMethodToken(
			token,
			origin.SourceMethod,
			source.Offset).Definition;
		if (declaration is null)
		{
			return logicalCall.ResolvedTargets;
		}
		IEnumerable<CilMethod> candidates;
		try
		{
			candidates = declaration.DeclaringTypeIsInterface
				? module.GetInterfaceImplementations(declaration)
				: module.GetVirtualImplementations(declaration);
		}
		catch (M68kCompilationException)
		{
			// Some framework-private helper methods are emitted with virtual-shaped
			// metadata but deliberately have no runtime dispatch slot. Preserve the
			// existing call and reachability behavior for that admitted boundary.
			return logicalCall.ResolvedTargets;
		}
		if (!declaration.IsAbstract)
		{
			candidates = candidates.Prepend(declaration);
		}
		return candidates
			.Select(candidate => module.ApplyTargetRuntimeOverride(candidate).Identity)
			.Where(functions.ContainsKey)
			.Distinct()
			.OrderBy(static identity => identity.ModuleName, StringComparer.Ordinal)
			.ThenBy(static identity => identity.Handle.GetHashCode())
			.ThenBy(static identity => identity.Construction, StringComparer.Ordinal)
			.ToImmutableArray();
	}

	private static HashSet<CilMethodIdentity> FindSingleUseInlineCandidates(
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		CompilationModule module,
		IReadOnlySet<CilMethodIdentity> roots,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod>? foldedMethodAliases,
		HashSet<CilMethodIdentity>? shortReads = null)
	{
		var references = functions.Keys.ToDictionary(
			static identity => identity,
			static _ => 0);
		foreach (var function in functions.Values)
		{
			foreach (var instruction in function.Blocks.SelectMany(
				static block => block.Instructions))
			{
				if (instruction.BulkCopy?.Target.ManagedMethod is { } provider)
				{
					AddReference(provider.Identity);
				}
				foreach (var target in (instruction.LogicalCall?.ResolvedTargets ?? [])
					.Select(target => PhysicalMethodIdentity(
						target,
						foldedMethodAliases))
					.Distinct())
				{
					AddReference(target);
				}
				if (instruction.Operation == M68kMachineOperation.TypeInitialize &&
					instruction.Origin?.SourceInstruction is { Operand: int } source)
				{
					var initializer = module.GetTriggeredTypeInitializer(
						instruction.Origin.SourceMethod,
						source);
					if (initializer is not null) AddReference(initializer.Identity);
				}
				if (instruction.Operation == M68kMachineOperation.FunctionAddress &&
					instruction.Origin is { } origin &&
					origin.SourceInstruction.Operand is int token)
				{
					var target = module.ResolveMethodToken(
						token,
						origin.SourceMethod,
						origin.SourceInstruction.Offset).Definition;
					if (target is not null) AddReference(target.Identity);
				}
			}
		}

		var physicalRoots = roots.Select(root =>
			PhysicalMethodIdentity(root, foldedMethodAliases)).ToHashSet();
		if (shortReads is { Count: > 0 })
		{
			shortReads.RemoveWhere(id => references[id] is < 2 or > 3 || physicalRoots.Contains(id));
			if (shortReads.Count != 0) KeepLocalReadGroups(functions.Values, references, shortReads);
		}
		return references
			.Where(item => item.Value == 1 && !physicalRoots.Contains(item.Key))
			.Select(static item => item.Key)
			.ToHashSet();

		void AddReference(CilMethodIdentity identity)
		{
			var physical = PhysicalMethodIdentity(identity, foldedMethodAliases);
			if (references.ContainsKey(physical))
			{
				references[physical] = checked(references[physical] + 1);
			}
		}
	}

	private static Dictionary<CilMethodIdentity, HashSet<CilMethodIdentity>>
		BuildCallGraph(
			IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
			CompilationModule module,
			IReadOnlyDictionary<CilMethodIdentity, CilMethod>? foldedMethodAliases)
	{
		var graph = functions.Keys.ToDictionary(
			static identity => identity,
			static _ => new HashSet<CilMethodIdentity>());
		foreach (var (caller, function) in functions)
		{
			foreach (var copyTarget in function.Blocks.SelectMany(static block => block.Instructions)
				.Select(static instruction => instruction.BulkCopy?.Target.ManagedMethod)
				.Where(static target => target is not null))
			{
				if (functions.ContainsKey(copyTarget!.Identity))
				{
					graph[caller].Add(copyTarget.Identity);
				}
			}
			foreach (var target in function.Blocks
				.SelectMany(static block => block.Instructions)
				.SelectMany(static instruction =>
					instruction.LogicalCall?.ResolvedTargets ?? []))
			{
				var physicalTarget = PhysicalMethodIdentity(target, foldedMethodAliases);
				if (functions.ContainsKey(physicalTarget))
				{
					graph[caller].Add(physicalTarget);
				}
			}
			foreach (var instruction in function.Blocks
				.SelectMany(static block => block.Instructions)
				.Where(static instruction =>
					instruction.Operation == M68kMachineOperation.TypeInitialize &&
					instruction.Origin?.SourceInstruction.Operand is int))
			{
				var origin = instruction.Origin!;
				var initializer = module.GetTriggeredTypeInitializer(
					origin.SourceMethod,
					origin.SourceInstruction);
				if (initializer is not null && functions.ContainsKey(initializer.Identity))
				{
					graph[caller].Add(initializer.Identity);
				}
			}
		}
		return graph;
	}

	private static CilMethodIdentity PhysicalMethodIdentity(
		CilMethodIdentity identity,
		IReadOnlyDictionary<CilMethodIdentity, CilMethod>? foldedMethodAliases) =>
		foldedMethodAliases is not null &&
		foldedMethodAliases.TryGetValue(identity, out var canonical)
			? canonical.Identity
			: identity;

	private static List<List<CilMethodIdentity>> FindStronglyConnectedComponents(
		IReadOnlyDictionary<CilMethodIdentity, HashSet<CilMethodIdentity>> graph)
	{
		var nextIndex = 0;
		var indices = new Dictionary<CilMethodIdentity, int>();
		var lowLinks = new Dictionary<CilMethodIdentity, int>();
		var stack = new Stack<CilMethodIdentity>();
		var onStack = new HashSet<CilMethodIdentity>();
		var result = new List<List<CilMethodIdentity>>();
		foreach (var vertex in graph.Keys.OrderBy(static identity =>
			identity.ModuleName, StringComparer.Ordinal).ThenBy(static identity =>
			identity.Handle.GetHashCode()))
		{
			if (!indices.ContainsKey(vertex))
			{
				Visit(vertex);
			}
		}
		return result;

		void Visit(CilMethodIdentity vertex)
		{
			indices[vertex] = nextIndex;
			lowLinks[vertex] = nextIndex++;
			stack.Push(vertex);
			onStack.Add(vertex);
			foreach (var target in graph[vertex].OrderBy(static identity =>
				identity.ModuleName, StringComparer.Ordinal).ThenBy(static identity =>
				identity.Handle.GetHashCode()))
			{
				if (!indices.ContainsKey(target))
				{
					Visit(target);
					lowLinks[vertex] = Math.Min(lowLinks[vertex], lowLinks[target]);
				}
				else if (onStack.Contains(target))
				{
					lowLinks[vertex] = Math.Min(lowLinks[vertex], indices[target]);
				}
			}
			if (lowLinks[vertex] != indices[vertex])
			{
				return;
			}
			var component = new List<CilMethodIdentity>();
			CilMethodIdentity member;
			do
			{
				member = stack.Pop();
				onStack.Remove(member);
				component.Add(member);
			}
			while (member != vertex);
			result.Add(component);
		}
	}

	private static M68kTargetCost EstimateCost(
		M68kMachineFunction function,
		M68kCpuTarget cpu) =>
		function.Blocks.Aggregate(
			new M68kTargetCost(),
			(cost, block) => cost + M68kTargetCostModel.Estimate(
				block.Instructions,
				cpu,
				block.LoopDepth));
}
