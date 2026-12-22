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
}
