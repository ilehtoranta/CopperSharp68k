/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Bounds = CopperSharp.Compiler.Backend.M68kIntegerRangeAnalysis.Bounds;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private void PropagatePrivateRanges(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_request.RuntimeProfile != M68kRuntimeProfile.Freestanding ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return;

		var eligible = methods.Where(m =>
			(m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
			!roots.Contains(m.Identity) && !m.Signature.Header.IsInstance && !m.IsImport &&
			!m.IsVirtual && m.ExternalCall == null && m.InternalRegisterAbi == null &&
			m.Signature.ParameterTypes.All(t => t.Size == 4 &&
				t.Kind is CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger) &&
			functions.TryGetValue(m.Identity, out var body) && EligibleUnusedArgumentFunction(body) &&
			body.ArgumentHomes.Count == 0 && body.ManagedByrefTypes.Count == 0 &&
			GetInternalCallAbi(m).IsRegisterOnly).ToDictionary(m => m.Identity);
		foreach (var alias in _foldedMethodAliases.Values) eligible.Remove(alias.Identity);
		if (eligible.Count == 0) return;

		var sites = new Dictionary<CilMethodIdentity, List<(M68kMachineFunction Caller, M68kMachineInstruction Op)>>();
		foreach (var caller in functions.Values)
		foreach (var op in caller.Blocks.SelectMany(b => b.Instructions))
		{
			if (op.Operation == Op.FunctionAddress)
			{
				if (op.Origin is not { SourceInstruction.Operand: int token } origin) return;
				var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
				if (target == null) return;
				eligible.Remove(target.Identity);
			}
			if (op.LogicalCall is not { } call) continue;
			if (call.ResolvedTargets is not [var id] || call.RequiresNullCheck ||
				call.DispatchKind != M68kMachineCallDispatchKind.Direct || op.Operation != Op.Call ||
				op.SourceInstruction?.OpCode != OpCodes.Call || op.HasExplicitPlatformBase || op.StackVarargsRegister != null)
			{
				foreach (var target in call.ResolvedTargets) eligible.Remove(target);
				continue;
			}
			if (!eligible.TryGetValue(id, out var method)) continue;
			if (call.ArgumentValueIds.Length != method.ParameterCount) { eligible.Remove(id); continue; }
			if (!sites.TryGetValue(id, out var list)) sites[id] = list = [];
			list.Add((caller, op));
		}

		// Freeze all call-site evidence before changing any CFG. Meet each
		// argument independently, then feed the bounds to return analysis.
		var local = new Dictionary<M68kMachineFunction, M68kIntegerRangeAnalysis>();
		var seeds = new Dictionary<M68kMachineFunction, Dictionary<int, Bounds>>();
		foreach (var (id, calls) in sites)
		{
			if (!eligible.TryGetValue(id, out var method)) continue;
			var body = functions[id];
			foreach (var arg in body.Blocks.SelectMany(b => b.Instructions))
			{
				if (arg is not { Operation: Op.Argument, ArgumentIndex: int index, Definitions: [var input] } ||
					index < 0 || index >= method.ParameterCount) continue;
				if (Union(calls.Select(s => Range(s.Caller, s.Op.LogicalCall!.ArgumentValueIds[index]))) is { } range)
					Seed(body, input, range);
			}
		}
		foreach (var (id, calls) in sites)
		{
			if (!eligible.TryGetValue(id, out var method) || method.Signature.ReturnType is not
				{ Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger }) continue;
			var body = functions[id];
			var ranges = new M68kIntegerRangeAnalysis(body, seeds.GetValueOrDefault(body));
			var returns = body.Blocks.SelectMany(b => b.Instructions).Where(i => i.Operation == Op.Return);
			if (Union(returns.Select(i => i.Uses is [var value] ? ranges.Get(value) : null)) is not { } result) continue;
			foreach (var (caller, op) in calls)
				if (op.Definitions is [var output]) Seed(caller, output, result);
		}
		foreach (var (body, facts) in seeds)
			if (!body.HasExceptionHandlers && body.Blocks.Count > 1)
				M68kMachineOptimizer.FoldRangeBranches(body, new M68kIntegerRangeAnalysis(body, facts), _request.Cpu);

		Bounds? Range(M68kMachineFunction caller, int value)
		{
			if (!caller.Values.ContainsKey(value)) return null;
			if (!local.TryGetValue(caller, out var analysis)) local[caller] = analysis = new(caller);
			return analysis.Get(value);
		}

		void Seed(M68kMachineFunction body, int value, Bounds range)
		{
			if (body.Values[value].Kind != CilStackValueKind.Int32) return;
			if (!seeds.TryGetValue(body, out var facts)) seeds[body] = facts = [];
			facts[value] = range;
		}

		static Bounds? Union(IEnumerable<Bounds?> inputs)
		{
			Bounds? result = null;
			foreach (var input in inputs)
			{
				if (input is not { } range) return null;
				result = result is { } prior ? new Bounds(Math.Min(prior.Minimum, range.Minimum),
					Math.Max(prior.Maximum, range.Maximum)) : range;
			}
			return result;
		}
	}
}
