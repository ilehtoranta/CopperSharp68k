/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// A ref parameter alone promises neither alignment nor ordinary RAM.
	// Meet the extent of even-aligned, reference-free stack storage at every
	// direct call. Unknown origins drop that argument from the meet.
	private Dictionary<CilMethodIdentity, Dictionary<int, int>> AlignedFrameArguments(
		IReadOnlyList<CilMethod> methods, IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		var facts = new Dictionary<CilMethodIdentity, Dictionary<int, int>>();
		if (_request.RuntimeProfile != M68kRuntimeProfile.Freestanding) return facts;
		var eligible = methods.Where(m =>
			(m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
			!roots.Contains(m.Identity) && !m.IsImport && !m.IsVirtual && !m.Signature.Header.IsInstance &&
			m.InternalRegisterAbi == null && m.ExternalCall == null &&
			m.Signature.ParameterTypes.Any(t => t.Kind == CilTypeKind.ManagedPointer))
			.Select(m => m.Identity).ToHashSet();
		eligible.ExceptWith(_foldedMethodAliases.Keys);
		eligible.ExceptWith(_foldedMethodAliases.Values.Select(m => m.Identity));
		if (eligible.Count == 0) return facts;
		foreach (var caller in functions.Values)
		{
			Dictionary<int, M68kMachineInstruction>? definitions = null;
			foreach (var op in caller.Blocks.SelectMany(b => b.Instructions))
			{
				if (op.Operation == Op.FunctionAddress)
				{
					if (op.Origin is not { SourceInstruction.Operand: int token } origin) return [];
					var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
					if (target == null) return [];
					eligible.Remove(target.Identity);
				}
				if (op.LogicalCall is not { } call) continue;
				if (op.Operation != Op.Call || op.SourceInstruction?.OpCode != OpCodes.Call ||
					call.DispatchKind != M68kMachineCallDispatchKind.Direct || call.RequiresNullCheck ||
					call.ResolvedTargets is not [var id] || op.HasExplicitPlatformBase ||
					op.StackVarargsRegister != null || caller.HasDynamicStackAllocation)
				{
					eligible.ExceptWith(call.ResolvedTargets);
					continue;
				}
				if (!eligible.Contains(id)) continue;
				definitions ??= caller.Blocks.SelectMany(b => b.Instructions)
					.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
				var known = new Dictionary<int, int>();
				for (int k = 0; k < call.ArgumentValueIds.Length; k++)
				{
					int value = call.ArgumentValueIds[k];
					while (definitions.TryGetValue(value, out var copy) &&
						copy is { Operation: Op.Copy, Uses: [var input], MemoryOffset: 0,
							ManagedByrefProjection: M68kManagedByrefProjection.None }) value = input;
					if (definitions.TryGetValue(value, out var addr) &&
						addr is { Operation: Op.LocalAddress, ArgumentIndex: int local, MemoryOffset: 0 } &&
						caller.LocalHomes.TryGetValue(local, out var home) && !home.HasGcReferences && home.Size >= 4)
						known[k] = home.Size;
				}
				if (facts.TryGetValue(id, out var prior))
				{
					foreach (int key in prior.Keys.ToArray())
						if (known.TryGetValue(key, out int size)) prior[key] = Math.Min(size, prior[key]);
						else prior.Remove(key);
				}
				else facts.Add(id, known);
			}
		}
		foreach (var id in facts.Keys.ToArray())
			if (!eligible.Contains(id) || facts[id].Count == 0) facts.Remove(id);
		return facts;
	}
}
