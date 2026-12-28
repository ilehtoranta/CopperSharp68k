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
	// Alignment and independence both need a closed set of callers. A
	// byref type alone promises neither ordinary RAM nor distinct storage.
	private readonly HashSet<CilMethodIdentity> _separateFrameArguments = [];

	private Dictionary<CilMethodIdentity, Dictionary<int, int>> AnalyzeFrameArguments(
		IReadOnlyList<CilMethod> methods, IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		var aligned = new Dictionary<CilMethodIdentity, Dictionary<int, int>>();
		bool align = _request.RuntimeProfile == M68kRuntimeProfile.Freestanding &&
			!_usesExceptionRuntime && _request.ExceptionMode == M68kExceptionMode.Yolo &&
			_memoryManagement == M68kMemoryManagement.None;
		bool separate = _request.RuntimeProfile is M68kRuntimeProfile.Application or M68kRuntimeProfile.Freestanding &&
			_request.PeepholeOptimization != M68kPeepholeOptimizationMode.Disabled;
		if (!align && !separate) return aligned;
		var eligible = methods.Where(m =>
			!roots.Contains(m.Identity) && !m.IsImport && !m.IsVirtual && !m.Signature.Header.IsInstance &&
			m.InternalRegisterAbi == null && m.ExternalCall == null &&
			(align && IsPrivate(m) && m.Signature.ParameterTypes.Any(t => t.Kind == CilTypeKind.ManagedPointer) ||
			 separate && m.Signature.ParameterTypes.Count(t => t.Kind == CilTypeKind.ManagedPointer) >= 2))
			.ToDictionary(m => m.Identity);
		if (eligible.Count == 0) return aligned;
		var callers = new Dictionary<CilMethodIdentity, HashSet<CilMethodIdentity>>();
		var mayAlias = new HashSet<CilMethodIdentity>();
		foreach (var (source, caller) in functions)
		{
			Dictionary<int, M68kMachineInstruction?>? definitions = null;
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
					foreach (var other in call.ResolvedTargets) eligible.Remove(other);
					continue;
				}
				if (!eligible.TryGetValue(id, out var method)) continue;
				var parameters = method.Signature.ParameterTypes;
				if (call.ArgumentValueIds.Length != parameters.Length)
				{
					eligible.Remove(id);
					continue;
				}
				definitions ??= FrameDefinitions(caller);
				var known = new Dictionary<int, int>();
				var locals = new HashSet<int>();
				var forwarded = new HashSet<int>();
				if (!callers.TryGetValue(id, out var required)) callers[id] = required = [];
				for (int k = 0; k < parameters.Length; k++)
				{
					if (parameters[k].Kind != CilTypeKind.ManagedPointer) continue;
					int value = call.ArgumentValueIds[k];
					var address = FrameSource(definitions, value);
					if (address is { Operation: Op.LocalAddress, ArgumentIndex: int local } &&
						caller.LocalHomes.TryGetValue(local, out var home) && !home.HasGcReferences && home.Size >= 4)
					{
						known[k] = home.Size;
						if (!locals.Add(local)) mayAlias.Add(id);
						continue;
					}
					// A local belongs to this activation. A forwarded argument
					// must refer to an older activation and be unique there.
					int arg = address is { Operation: Op.Argument, ArgumentIndex: int index } ? index :
						!definitions.ContainsKey(value) ? caller.ForwardedByrefArguments?.GetValueOrDefault(value, -1) ?? -1 : -1;
					if (arg >= 0 && eligible.TryGetValue(source, out var outer) &&
						arg < outer.Signature.ParameterTypes.Length &&
						outer.Signature.ParameterTypes[arg].Kind == CilTypeKind.ManagedPointer && forwarded.Add(arg))
						required.Add(source);
					else mayAlias.Add(id);
				}

				// An aligned field merge only needs the minimum proven extent
				// of its own argument. Other arguments are allowed to alias.
				if (!align || !IsPrivate(method)) continue;
				if (aligned.TryGetValue(id, out var prior))
				{
					foreach (int key in prior.Keys.ToArray())
						if (known.TryGetValue(key, out int size)) prior[key] = Math.Min(size, prior[key]);
						else prior.Remove(key);
				}
				else aligned.Add(id, known);
			}
		}

		foreach (var id in aligned.Keys.ToArray())
			if (!eligible.ContainsKey(id) || aligned[id].Count == 0) aligned.Remove(id);
		if (separate)
		{
			// Start at calls that pass only distinct locals. Cycles without
			// a proof, unknown entry points and address-taken methods stay out.
			bool changed;
			do
			{
				changed = false;
				foreach (var (id, required) in callers)
					if (eligible.ContainsKey(id) && !mayAlias.Contains(id) && required.All(_separateFrameArguments.Contains))
						changed |= _separateFrameArguments.Add(id);
			} while (changed);
		}
		return aligned;

		static bool IsPrivate(CilMethod method) =>
			(method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private;
	}

	private static Dictionary<int, M68kMachineInstruction?> FrameDefinitions(M68kMachineFunction function)
	{
		var defs = new Dictionary<int, M68kMachineInstruction?>();
		foreach (var op in function.Blocks.SelectMany(b => b.Instructions))
			foreach (int value in op.Definitions)
				if (!defs.TryAdd(value, op.Definitions.Length == 1 ? op : null)) defs[value] = null;
		return defs;
	}

	private static M68kMachineInstruction? FrameSource(Dictionary<int, M68kMachineInstruction?> defs, int value)
	{
		for (int left = defs.Count; left > 0 && defs.TryGetValue(value, out var op) &&
			op is { MemoryOffset: 0, ManagedByrefProjection: M68kManagedByrefProjection.None }; left--)
		{
			if (op.Operation != Op.Copy || op.Uses is not [var input]) return op;
			value = input;
		}
		return null;
	}

	private Dictionary<int, int>? SeparateFrameWords(CilMethod method, M68kMachineFunction function)
	{
		if (!_separateFrameArguments.Contains(method.Identity)) return null;
		// Only a packed update with multiple shifts can consume these facts.
		if (!function.Blocks.Any(b => b.Instructions.Count(i =>
			i.SourceInstruction?.OpCode == OpCodes.Shr_Un || i.SourceInstruction?.OpCode == OpCodes.Shl) >= 2)) return null;
		var definitions = FrameDefinitions(function);
		var words = new Dictionary<int, int>();
		foreach (var op in function.Blocks.SelectMany(b => b.Instructions))
		{
			if (op.MemoryOffset != 0 || op.MemorySize is not (0 or 4) ||
				op.SourceInstruction is not { IsVolatile: false, OpCode: var cil } ||
				!(op is { Operation: Op.Load, Uses.Length: 1, MemoryEffect: M68kMachineMemoryEffect.Read } &&
					(cil == OpCodes.Ldind_U4 || cil == OpCodes.Ldind_I4) ||
				  op is { Operation: Op.Store, Uses.Length: 2, MemoryEffect: M68kMachineMemoryEffect.Write } &&
					cil == OpCodes.Stind_I4)) continue;
			if (FrameSource(definitions, op.Uses[0]) is { Operation: Op.Argument, ArgumentIndex: int k } &&
				(uint)k < (uint)method.Signature.ParameterTypes.Length &&
				method.Signature.ParameterTypes[k].Kind == CilTypeKind.ManagedPointer)
				words.Add(op.Id, k);
		}
		return words;
	}
}
