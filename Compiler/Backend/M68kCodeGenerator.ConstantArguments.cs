/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Meet literal arguments across every surviving call before changing a
	// callee. Missing operands, differing literals and dynamic values are top.
	private HashSet<CilMethodIdentity> PropagatePrivateArguments(
		IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		var changed = new HashSet<CilMethodIdentity>();
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return changed;

		SpecializeRomSelectors(methods, functions, roots);
		var candidates = methods.Where(m =>
			(m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
			!m.Signature.Header.IsInstance && !m.IsVirtual && !m.IsImport && m.ExternalCall == null &&
			m.InternalRegisterAbi == null && !roots.Contains(m.Identity) &&
			m.Signature.ParameterTypes.Length > 0 &&
			m.Signature.ParameterTypes.All(p => p.Size == 4 &&
				p.Kind is CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger) &&
			functions.TryGetValue(m.Identity, out var f) && EligibleUnusedArgumentFunction(f) &&
			f.ArgumentHomes.Count == 0 && f.ManagedByrefTypes.Count == 0 && f.Blocks.Count > 1 &&
			GetInternalCallAbi(m).RegisterOnlyLocations != null).Select(m => m.Identity).ToHashSet();
		if (candidates.Count == 0) return changed;

		var facts = new Dictionary<CilMethodIdentity, Dictionary<int, M68kMachineConstant>>();
		foreach (var method in methods)
		{
			if (!functions.TryGetValue(method.Identity, out var caller)) continue;
			Dictionary<int, M68kMachineInstruction>? definitions = null;
			foreach (var op in caller.Blocks.SelectMany(b => b.Instructions))
			{
				if (op.Operation == M68kMachineOperation.FunctionAddress)
				{
					if (op.Origin is not { SourceInstruction.Operand: int token } origin) return changed;
					var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
					if (target == null) return changed;
					candidates.Remove(target.Identity);
				}
				if (op.LogicalCall is not { } call) continue;
				if (call.ResolvedTargets is not [var id] || call.RequiresNullCheck ||
					call.DispatchKind != M68kMachineCallDispatchKind.Direct ||
					op.Operation != M68kMachineOperation.Call || op.SourceInstruction?.OpCode != OpCodes.Call ||
					op.HasExplicitPlatformBase || op.StackVarargsRegister != null)
				{
					foreach (var target in call.ResolvedTargets) candidates.Remove(target);
					continue;
				}
				if (!candidates.Contains(id)) continue;
				definitions ??= caller.Blocks.SelectMany(b => b.Instructions)
					.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
				var literals = new Dictionary<int, M68kMachineConstant>();
				for (int index = 0; index < call.ArgumentValueIds.Length; index++)
				{
					int value = call.ArgumentValueIds[index];
					for (int depth = 0; depth < 8 && definitions.TryGetValue(value, out var producer); depth++)
					{
						if (producer.Operation == M68kMachineOperation.Constant &&
							producer.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } c)
							literals[index] = c;
						if (producer.Operation != M68kMachineOperation.Copy || producer.Uses is not [var input]) break;
						value = input;
					}
				}
				if (facts.TryGetValue(id, out var prior))
				{
					foreach (int key in prior.Keys.ToArray())
						if (!literals.TryGetValue(key, out var c) || prior[key] != c) prior.Remove(key);
				}
				else facts.Add(id, literals);
			}
		}

		foreach (var (id, arguments) in facts)
		{
			if (!candidates.Contains(id) || arguments.Count == 0) continue;
			var callee = functions[id];
			callee.OptimizationStatistics = M68kMachineOptimizer.Run(callee, _request.Cpu, arguments);
			if (callee.OptimizationStatistics.BranchesFolded > 0) changed.Add(id);
		}
		return changed;
	}

	// A nonescaping static routine may have pointer and byref inputs
	// alongside ordinary scalar selectors. Prove each scalar separately
	// from the actual ABI inputs on every direct call.
	private void SpecializeRomSelectors(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_privateSelectorCandidates.Count == 0 ||
			_request.CodeSizeOptimizations?.ElideUnusedRegisterArguments != true) return;
		var eligible = methods.Where(m =>
			_privateSelectorCandidates.Contains(m.Identity) && !roots.Contains(m.Identity) &&
			!IsAlwaysInlinedMethod(m) && !IsNativeShadowMathLeaf(m) &&
			m.Signature.ParameterTypes.Any(Selector) &&
			functions.TryGetValue(m.Identity, out var f) && EligibleUnusedArgumentFunction(f) &&
			f.ArgumentHomes.Count == 0 && GetInternalCallAbi(m).RegisterOnlyLocations != null)
			.ToDictionary(m => m.Identity);
		var sites = new Dictionary<CilMethodIdentity, Dictionary<int, M68kMachineConstant>>();
		foreach (var method in methods)
		{
			if (!functions.TryGetValue(method.Identity, out var caller)) continue;
			Dictionary<int, M68kMachineInstruction>? definitions = null;
			foreach (var op in caller.Blocks.SelectMany(b => b.Instructions))
			{
				if (op.Operation == M68kMachineOperation.Call &&
					op.SourceInstruction is { OpCode: var code, Operand: int calleeToken } source &&
					code == OpCodes.Call && op.LogicalCall?.ResolvedTargets.Length is not 1 &&
					_module.ResolveMethodToken(calleeToken, op.Origin?.SourceMethod ?? method, source.Offset).Definition is { } unbound)
					eligible.Remove(unbound.Identity);
				if (op.LogicalCall is not { } call) continue;
				if (call.ResolvedTargets is not [var id] || call.RequiresNullCheck ||
					call.DispatchKind != M68kMachineCallDispatchKind.Direct ||
					op.Operation != M68kMachineOperation.Call || op.SourceInstruction?.OpCode != OpCodes.Call ||
					op.HasExplicitPlatformBase || op.StackVarargsRegister != null)
				{
					foreach (var skip in call.ResolvedTargets) eligible.Remove(skip);
					continue;
				}
				if (!eligible.TryGetValue(id, out var targetMethod)) continue;
				var abi = GetInternalCallAbi(targetMethod);
				if (call.ArgumentValueIds.Length != targetMethod.ParameterCount ||
					op.Uses.Length != targetMethod.ParameterCount) { eligible.Remove(id); continue; }
				definitions ??= caller.Blocks.SelectMany(b => b.Instructions)
					.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
				var known = new Dictionary<int, M68kMachineConstant>();
				foreach (var arg in abi.Arguments)
				{
					int index = arg.Index;
					var type = targetMethod.Signature.ParameterTypes[index];
					if (!Selector(type) || arg.Register is not { } reg) continue;
					foreach (int input in op.Uses)
					{
						if (caller.Values[input].PrecoloredRegister != reg) continue;
						int value = input;
						for (int depth = 0; depth < 8 && definitions.TryGetValue(value, out var p); depth++)
						{
							if (p.Operation == M68kMachineOperation.Constant && p.ConstantValue is
								{ Kind: M68kMachineConstantKind.Int32 or M68kMachineConstantKind.Boolean } c &&
								(type.Size == 4 || c.Bits <= 1))
								known[index] = M68kMachineConstant.Int32(unchecked((int)c.Bits));
							if (p.Operation != M68kMachineOperation.Copy || p.Uses is not [var from] ||
								caller.Values[value].Width != caller.Values[from].Width ||
								!p.AllowCopyCoalescing || p.TransportsManagedByrefOwner) break;
							value = from;
						}
					}
				}
				if (!sites.TryGetValue(id, out var prior)) sites.Add(id, known);
				else foreach (var key in prior.Keys.ToArray())
					if (!known.TryGetValue(key, out var c) || c != prior[key]) prior.Remove(key);
			}
		}

		foreach (var (id, args) in sites)
		{
			if (args.Count == 0 || !eligible.ContainsKey(id)) continue;
			var f = functions[id];
			var entry = f.Blocks.Single(b => b.Id == f.EntryBlockId).Instructions;
			// Incoming values are installed together before any user code.
			// Materialize literals only after all surviving entry copies so
			// allocation cannot reuse an incoming home before its first use.
			int end = 0;
			while (end + 1 < entry.Count &&
				entry[end] is { Operation: M68kMachineOperation.Argument, Definitions: [var raw] } &&
				entry[end + 1] is { Operation: M68kMachineOperation.Copy, Uses: [var from] } &&
				raw == from) end += 2;
			if (end == 0 || entry.Skip(end).Any(i => i.Operation == M68kMachineOperation.Argument)) continue;
			var uses = M68kConditionFlowOptimizer.BuildUseCounts(f);
			var constants = new List<M68kMachineInstruction>();
			for (int i = end - 2; i >= 0; i -= 2)
			{
				int input = entry[i].Definitions[0];
				if (entry[i].ArgumentIndex is not int index || !args.TryGetValue(index, out var literal) ||
					uses.GetValueOrDefault(input) != 1 ||
					entry[i + 1] is not { AllowCopyCoalescing: true, Definitions: [var home],
						MayThrow: false, IsSafepoint: false, MemoryEffect: M68kMachineMemoryEffect.None } copy ||
					f.Values[home] is not { Kind: CilStackValueKind.Int32 or CilStackValueKind.BooleanByte,
						PrecoloredRegister: null, IsGcReference: false }) continue;
				constants.Add(M68kMachineOptimizer.AsConstant(copy, literal));
				f.Values[home] = f.Values[home] with { IsRematerializable = true };
				entry.RemoveRange(i, 2);
				end -= 2;
			}
			if (constants.Count == 0) continue;
			entry.InsertRange(end, constants);
			f.OptimizationStatistics = M68kMachineOptimizer.Run(f, _request.Cpu);
		}

		static bool Selector(CilType type) =>
			type is { Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger } or
				{ Kind: CilTypeKind.Boolean };
	}
}
