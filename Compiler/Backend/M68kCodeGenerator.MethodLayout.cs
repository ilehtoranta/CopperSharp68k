/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private IReadOnlyList<CilMethod> OrderMethodsForRomSize(
		IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions)
	{
		if (_request.EffectiveCodeSizeOptions?.ClusterInternalCalls != true ||
			_request.Cpu != M68kCpuTarget.M68000 ||
			!SupportsCodeSizeProfile ||
			_request.ExceptionMode != M68kExceptionMode.Yolo ||
			_memoryManagement != M68kMemoryManagement.None ||
			_managedPoolRuntime is not null || _managedLifecycles.Count != 0 ||
			_usesExceptionRuntime)
			return methods;

		var physicalMethods = methods
			.Where(method => !_foldedMethodAliases.ContainsKey(method.Identity))
			.ToArray();
		if (physicalMethods.Length < 2) return methods;
		var indexByIdentity = physicalMethods
			.Select((method, index) => (method.Identity, Index: index))
			.ToDictionary(static item => item.Identity, static item => item.Index);
		var edges = new List<M68kCallGraphLayoutEdge>();
		foreach (var (callerIdentity, function) in functions)
		{
			var physicalCaller = PhysicalMethodIdentity(callerIdentity);
			if (!indexByIdentity.TryGetValue(physicalCaller, out var caller)) continue;
			foreach (var instruction in function.Blocks.SelectMany(
				static block => block.Instructions))
			{
				if (instruction.BulkCopy?.Target.ManagedMethod is { } provider)
					AddEdge(provider.Identity);
				if (instruction.Operation == M68kMachineOperation.Call &&
					instruction.LogicalCall is { ResolvedTargets.Length: 1 } logicalCall)
					AddEdge(logicalCall.ResolvedTargets[0]);
				if (instruction.Operation == M68kMachineOperation.TypeInitialize &&
					instruction.Origin?.SourceInstruction is { Operand: int } source)
				{
					var initializer = _module.GetTriggeredTypeInitializer(
						instruction.Origin.SourceMethod,
						source);
					if (initializer is not null) AddEdge(initializer.Identity);
				}

				void AddEdge(CilMethodIdentity targetIdentity)
				{
					var physicalTarget = PhysicalMethodIdentity(targetIdentity);
					if (indexByIdentity.TryGetValue(physicalTarget, out var target) &&
						target != caller)
						edges.Add(new(caller, target));
				}
			}
		}

		var estimatedSizes = physicalMethods.Select(method =>
		{
			if (!functions.TryGetValue(method.Identity, out var function)) return 2;
			var instructions = function.Blocks
				.SelectMany(static block => block.Instructions)
				.ToArray();
			var estimated = M68kTargetCostModel.Estimate(
				instructions,
				_request.Cpu).Bytes;
			return checked((int)Math.Clamp(estimated, 2, int.MaxValue));
		}).ToArray();
		var order = M68kCallGraphLayout.Plan(
			estimatedSizes,
			edges,
			clusterCapacity: 30_000);
		if (_request.CodeSizeOptimizations is { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true })
		{
			// A coalesced copy or an incoming argument frequently generates
			// no code. Include the frame setup and memory displacements
			// when estimating the final distances inside each cluster.
			var compact = physicalMethods.Select((method, index) =>
			{
				if (!functions.TryGetValue(method.Identity, out var function)) return estimatedSizes[index];
				long bytes = estimatedSizes[index] + 8L;
				int copies = 0;
				foreach (var instruction in function.Blocks.SelectMany(b => b.Instructions))
				{
					if (instruction.Operation == M68kMachineOperation.Copy) copies++;
					if (instruction.Operation == M68kMachineOperation.Argument) bytes -= 2;
					if (instruction.Operation is M68kMachineOperation.Load or M68kMachineOperation.Store or
						M68kMachineOperation.LocalAddress or M68kMachineOperation.LocalLoad or M68kMachineOperation.LocalStore)
						bytes += 2;
				}
				return (int)Math.Clamp(bytes - copies * 3L / 2, 4, int.MaxValue);
			}).ToArray();
			order = M68kCallGraphLayout.PackShortCalls(order, compact, edges);
		}
		return order
			.Select(index => physicalMethods[index])
			.Concat(methods.Where(method =>
				_foldedMethodAliases.ContainsKey(method.Identity)))
			.ToArray();

		CilMethodIdentity PhysicalMethodIdentity(CilMethodIdentity identity) =>
			_foldedMethodAliases.TryGetValue(identity, out var canonical)
				? canonical.Identity
				: identity;
	}
}
