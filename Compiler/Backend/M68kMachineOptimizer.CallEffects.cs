/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Certify callees bottom up. Even an apparently empty summary is not
	// sufficient for unresolved calls, recursive cycles or native callbacks.
	internal static HashSet<CilMethodIdentity> ReadOnlyTargets(
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlyDictionary<CilMethodIdentity, M68kMethodMemorySummary> summaries)
	{
		var safe = new HashSet<CilMethodIdentity>();
		var pending = new Dictionary<CilMethodIdentity, List<CilMethodIdentity>>();
		foreach (var (id, summary) in summaries)
		{
			if (summary.MayCallback || summary.MayReenter || summary.WritesUnknownHeap ||
				summary.WritesUnknownGlobals || summary.ExactGlobalWrites.Count != 0 ||
				summary.ParameterEffects.Values.Any(effect => (effect &
					(M68kParameterMemoryEffect.Write | M68kParameterMemoryEffect.Capture)) != 0) ||
				!functions.TryGetValue(id, out var f) || f.HasExceptionHandlers) continue;
			var calls = new List<CilMethodIdentity>();
			bool valid = true;
			foreach (var op in f.Blocks.SelectMany(b => b.Instructions))
			{
				if (op.Operation == Op.Call && DirectTarget(op) is { } target) calls.Add(target);
				else if (op.IsSafepoint || op.LogicalCall != null || op.Operation is Op.Call or Op.TypeInitialize ||
					(op.MemoryEffect & (M68kMachineMemoryEffect.Write | M68kMachineMemoryEffect.Volatile)) != 0 ||
					op.SourceInstruction?.IsVolatile == true)
				{
					valid = false;
					break;
				}
			}
			if (!valid) continue;
			if (calls.Count == 0) safe.Add(id);
			else pending[id] = calls;
		}
		for (int depth = 0; depth < 8 && pending.Count != 0; depth++)
		{
			int before = safe.Count;
			foreach (var (id, calls) in pending)
				if (calls.All(safe.Contains)) safe.Add(id);
			if (before == safe.Count) break;
		}
		return safe;
	}

	private static CilMethodIdentity? DirectTarget(M68kMachineInstruction op) =>
		op.SourceInstruction?.OpCode == OpCodes.Call && !op.SourceInstruction.IsVolatile &&
		(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) == 0 &&
		!op.HasExplicitPlatformBase && op.StackVarargsRegister == null &&
		op.LogicalCall is { DispatchKind: M68kMachineCallDispatchKind.Direct, RequiresNullCheck: false,
			ResolvedTargets: [var target] } ? target : null;

	internal static bool ForwardAcrossCalls(M68kMachineFunction f, CompilationModule module,
		IReadOnlySet<CilMethodIdentity> readOnly)
	{
		if (readOnly.Count == 0 || f.HasExceptionHandlers || f.LocalHomes.Count == 0 ||
			f.HasDynamicStackAllocation || f.Values.Values.Any(v => v.IsGcReference)) return false;
		M68kArithmeticFrameMemory? memory = null;
		bool changed = false;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (!code.Any(i => i.Operation == Op.Call) || code.Count(i => i.Operation == Op.Load) < 2) continue;
			memory ??= new(f, module, f.Blocks.SelectMany(b => b.Instructions)
				.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]));
			var loads = new Dictionary<M68kMemoryObject, (int Value, int Call)>();
			int calls = 0;
			for (int index = 0; index < code.Count; index++)
			{
				var op = code[index];
				if (op.Operation == Op.Call && DirectTarget(op) is { } target && readOnly.Contains(target))
				{
					calls++;
					continue;
				}
				if (op.IsSafepoint || op.LogicalCall != null || op.Operation == Op.Call ||
					(op.MemoryEffect & (M68kMachineMemoryEffect.Write | M68kMachineMemoryEffect.Volatile)) != 0 ||
					op.SourceInstruction?.IsVolatile == true || !op.ExactMemoryAccesses.IsDefaultOrEmpty && op.ExactMemoryAccesses.Any(a => a.Writes))
				{
					loads.Clear();
					continue;
				}
				if (op is not { Operation: Op.Load, Definitions: [var result], SourceInstruction.OpCode: var field,
					MemoryEffect: M68kMachineMemoryEffect.Read, MemorySize: 0 } || field != OpCodes.Ldfld ||
					f.Values[result] is not { Kind: CilStackValueKind.Int32, PrecoloredRegister: null } ||
					memory.AccessesFor(op) is not [{ Kind: M68kExactMemoryAccessKind.Read,
						Object: { Kind: M68kMemoryObjectKind.FrameSlot, Size: 4, IsManagedRoot: false } location }]) continue;

				// Do not lengthen a live range across a call just to save a
				// load. The old value must already survive to the reuse site.
				if (loads.TryGetValue(location, out var old) && old.Call < calls && CanSubstitute(f, result, old.Value) &&
					code.Skip(index + 1).Any(i => i.Uses.Contains(old.Value)))
				{
					code[index] = AsCopy(op, old.Value) with { ExactMemoryAccesses = [] };
					changed = true;
				}
				else loads[location] = (result, calls);
			}
		}
		return changed;
	}
}
