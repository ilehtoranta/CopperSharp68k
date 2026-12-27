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

	// Reading memory is enough to disqualify a call, even when it cannot
	// write. In particular two reads of a device register must both execute.
	internal static bool PureScalar(M68kMachineFunction f) =>
		!f.HasExceptionHandlers && !f.HasDynamicStackAllocation &&
		f.Blocks is [var block] && block.Successors.Count == 0 && block.Phis.Count == 0 &&
		block.Instructions.LastOrDefault() is { Operation: Op.Return, Uses.Length: 1 } &&
		f.Values.Values.All(v => v.Kind == CilStackValueKind.Int32 && !v.IsGcReference) &&
		block.Instructions.All(i => !i.MayThrow && !i.IsSafepoint && i.LogicalCall == null &&
			i.MemoryEffect == M68kMachineMemoryEffect.None && i.ExactMemoryAccesses.IsDefaultOrEmpty &&
			!i.ConsumesConditionCodes && i.SourceInstruction?.IsVolatile != true &&
			i.Operation is Op.Argument or Op.Copy or Op.Constant or Op.Add or Op.Subtract or
				Op.And or Op.Or or Op.Xor or Op.Return);

	internal static bool ReusePureCalls(M68kMachineFunction f, IReadOnlySet<CilMethodIdentity> pure)
	{
		if (pure.Count == 0 || f.HasExceptionHandlers || f.HasDynamicStackAllocation ||
			f.Values.Values.Any(v => v.IsGcReference)) return false;
		bool changed = false;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (code.Count(i => i.Operation == Op.Call) < 2) continue;
			var copies = new Dictionary<int, int>();
			(CilMethodIdentity Target, int[] Args, int Result)? previous = null;
			for (int n = 0; n < code.Count; n++)
			{
				var op = code[n];
				if (op is { Operation: Op.Copy, Uses: [var input], Definitions: [var output] } &&
					f.Values[input].Kind == CilStackValueKind.Int32 && f.Values[output].Kind == CilStackValueKind.Int32 &&
					f.Values[input].Width == f.Values[output].Width)
					copies[output] = copies.GetValueOrDefault(input, input);
				if (op.Operation != Op.Call)
				{
					if (op.IsSafepoint || op.LogicalCall != null || op.Operation == Op.OutgoingArgumentPush)
						previous = null;
					continue;
				}
				if (DirectTarget(op) is not { } target || !pure.Contains(target) ||
					op.LogicalCall is not { ArgumentValueIds: { Length: 1 or 2 } args, ResultValueIds: [var result] } ||
					op.Uses.Length != args.Length || op.Definitions is not [var physical] ||
					!op.Uses.All(v => copies.ContainsKey(v) &&
						f.Values[v].PrecoloredRegister is M68kRegister.D0 or M68kRegister.D1) ||
					!args.Select(v => copies.GetValueOrDefault(v, v)).SequenceEqual(op.Uses.Select(v => copies[v])) ||
					n + 1 >= code.Count || code[n + 1] is not { Operation: Op.Copy, Uses: [var src], Definitions: [var dst] } ||
					src != physical || dst != result || f.Values[result].PrecoloredRegister != null)
				{
					previous = null;
					continue;
				}

				var operands = op.Uses.Select(v => copies.GetValueOrDefault(v, v)).ToArray();
				// Reuse only results already live through the later call.
				if (previous is { } old && old.Target == target && old.Args.SequenceEqual(operands) &&
					code.Skip(n + 2).Any(i => i.Uses.Contains(old.Result)))
				{
					code[n] = f.CreateInstruction(Op.Copy, op.IlOffset, uses: [old.Result],
						definitions: [physical], origin: op.Origin);
					changed = true;
				}
				else previous = (target, operands, result);
			}
		}
		return changed;
	}

	internal readonly record struct FieldWrite(int Argument, int Offset, int Size);

	internal static Dictionary<CilMethodIdentity, List<FieldWrite>> FieldWriters(
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions, CompilationModule module)
	{
		var result = new Dictionary<CilMethodIdentity, List<FieldWrite>>();
		foreach (var (id, f) in functions)
		{
			if (f.HasExceptionHandlers || f.Blocks is not [var block] ||
				!block.Instructions.Any(i => i.Operation == Op.Store)) continue;
			var defs = block.Instructions.Where(i => i.Definitions.Length == 1)
				.ToDictionary(i => i.Definitions[0]);
			var memory = new M68kArithmeticFrameMemory(f, module, defs);
			var writes = new List<FieldWrite>();
			if (block.Instructions.All(Collect) && writes.Count != 0) result[id] = writes;

			M68kMachineInstruction? Source(int value)
			{
				while (defs.TryGetValue(value, out var op))
				{
					if (op is not { Operation: Op.Copy, Uses: [var input] }) return op;
					value = input;
				}
				return null;
			}

			bool Collect(M68kMachineInstruction op)
			{
				if (op.IsSafepoint || op.LogicalCall != null || op.SourceInstruction?.IsVolatile == true ||
					(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0) return false;
				if (op.Operation != Op.Store)
					return op.Operation is Op.Argument or Op.Copy or Op.Load or Op.Constant or
						Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or or Op.Return &&
						(op.MemoryEffect & M68kMachineMemoryEffect.Write) == 0;
				if (op.Uses is not [var owner, _] || op.MemoryOffset != 0 || op.MemorySize != 0) return false;
				var field = op;
				// Compound assignments use ldflda followed by stind.i4.
				if (op.SourceInstruction?.OpCode == OpCodes.Stind_I4)
				{
					if (Source(owner) is not { Operation: Op.Load, Uses: [var address] } load ||
						load.SourceInstruction?.OpCode != OpCodes.Ldflda) return false;
					field = load;
					owner = address;
				}
				else if (op.SourceInstruction?.OpCode != OpCodes.Stfld) return false;
				if (Source(owner) is not { Operation: Op.Argument, ArgumentIndex: int arg } ||
					!memory.TryField(field, out int offset, out int size) || size != 4) return false;
				writes.Add(new(arg, offset, size));
				return true;
			}
		}
		return result;
	}

	// A straight-line callee that writes every byte before any read
	// can initialize a private frame home. Keep both initializations if
	// the address escapes earlier, the callee reads, or padding remains.
	internal static bool RemoveRedundantLocalClear(M68kMachineFunction f, CompilationModule module,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlyDictionary<CilMethodIdentity, List<FieldWrite>> writers)
	{
		if (f.LocalHomes.Count != 1 || f.HasDynamicStackAllocation || f.HasExceptionHandlers ||
			f.ExceptionRegions.Count != 0 || f.SourceMethod is not { } method ||
			f.ArgumentHomes.Count != 0 || f.Values.Values.Any(v => v.IsGcReference)) return false;
		var home = f.LocalHomes.Values.Single();
		if (home.Size is not (4 or 8 or 12 or 16) || home.HasGcReferences ||
			!f.LocalHomes.ContainsKey(home.Index) || (uint)home.Index >= method.Locals.Length) return false;
		var entry = f.Blocks[0];
		if (entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 || entry.Phis.Count != 0)
			return false;
		var addresses = new HashSet<int>();
		var constants = new HashSet<int>();
		int covered = 0;
		M68kArithmeticFrameMemory? memory = null;
		M68kMachineInstruction? clear = null;
		foreach (var op in entry.Instructions)
		{
			if (op.SourceInstruction?.IsVolatile == true || op.TransportsManagedByrefOwner ||
				op.RequiresLiveCallerFrame || (op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				return false;
			if (op is { Operation: Op.LocalAddress, Definitions: [var pointer] } &&
				op.ArgumentIndex == home.Index && op.MemoryOffset == 0)
			{
				addresses.Add(pointer);
				continue;
			}
			if (op.Operation == Op.Copy && op.MemoryEffect == M68kMachineMemoryEffect.Write &&
				op.Uses is [var input] && !addresses.Contains(input) && IsPlainInteger(f, CountValue(op))) continue;
			if (op.MemoryEffect == M68kMachineMemoryEffect.None && !op.IsSafepoint && !op.MayThrow &&
				op.LogicalCall == null && op.ExactMemoryAccesses.IsDefaultOrEmpty)
			{
				if (op.Operation == Op.Argument) continue;
				if (op.Operation == Op.Constant && op.Definitions is [var literal])
				{
					constants.Add(literal);
					continue;
				}
				if (op.Operation is Op.Shift or Op.Convert && op.Uses.All(v => !addresses.Contains(v)) &&
					op.SourceInstruction?.OpCode is { } code &&
					(code == OpCodes.Shr_Un || code == OpCodes.Conv_U2)) continue;
				if (op is { Operation: Op.Copy, Uses: [var src], Definitions: [var dst], Immediate: null })
				{
					if (addresses.Contains(src)) addresses.Add(dst);
					if (constants.Contains(src)) constants.Add(dst);
					continue;
				}
			}
			if (op.Operation == Op.AggregateIndirectInitialize && clear == null && covered == 0 && op.MemoryOffset == 0 &&
				op.Uses is [var dest] && addresses.Contains(dest) &&
				op.SourceInstruction is { OpCode: var init, Operand: int token } && init == OpCodes.Initobj &&
				(op.Origin == null || op.Origin.SourceMethodIdentity == method.Identity) &&
				module.TryGetIndirectInitializeLayout(module.ResolveTypeToken(token, method, op.IlOffset),
					method.ModuleName, out var layout) && layout.Size == home.Size)
			{
				clear = op;
				continue;
			}
			if (op is { Operation: Op.Store, Uses: [var owner, var value],
				MemoryEffect: M68kMachineMemoryEffect.Write, MemorySize: 0, MemoryOffset: 0 } &&
				addresses.Contains(owner) && !addresses.Contains(value) &&
				op.SourceInstruction?.OpCode == OpCodes.Stfld && IsBitInteger(f.Values[value].Kind))
			{
				memory ??= new(f, module, entry.Instructions.Where(i => i.Definitions.Length == 1)
					.ToDictionary(i => i.Definitions[0]));
				if (!memory.TryField(op, out int offset, out int size) || size is not (1 or 2 or 4) ||
					offset < 0 || offset > home.Size - size) return false;
				covered |= ((1 << size) - 1) << offset;
				if (covered == (1 << home.Size) - 1) return Discard();
				continue;
			}
			// A fixed guest or native read has no pointer to this
			// unexposed home. Keep the read and its original ordering.
			if (op.Uses is [var addr] && constants.Contains(addr) &&
				(M68kMachineModuleOptimizer.IsNativeLongRead(op) ||
				 op.Operation == Op.Call && M68kMachineModuleOptimizer.IsFixedAddressRead(op, module))) continue;
			if (op.Operation != Op.Call) return false;
			if (DirectTarget(op) is not { } target ||
				!writers.TryGetValue(target, out var writes) || !functions.TryGetValue(target, out var callee) ||
				callee.Blocks is not [var body] || body.Instructions.Any(i => i.Operation == Op.Load ||
					(i.MemoryEffect & M68kMachineMemoryEffect.Read) != 0)) return false;
			var args = op.LogicalCall!.ArgumentValueIds;
			foreach (var write in writes)
			{
				if ((uint)write.Argument >= args.Length || !addresses.Contains(args[write.Argument]) ||
					(uint)write.Offset > home.Size - 4 || write.Size != 4) return false;
				covered |= 15 << write.Offset;
			}
			return covered == (1 << home.Size) - 1 && Discard();
		}
		return false;

		bool Discard()
		{
			if (clear == null && !home.Initialize) return false;
			if (clear != null) entry.Instructions.Remove(clear);
			f.LocalHomes[home.Index] = home with { Initialize = false };
			return true;
		}
	}

	internal static bool ForwardAcrossCalls(M68kMachineFunction f, CompilationModule module,
		IReadOnlySet<CilMethodIdentity> readOnly, IReadOnlyDictionary<CilMethodIdentity, List<FieldWrite>> writers)
	{
		if ((readOnly.Count == 0 && writers.Count == 0) || f.HasExceptionHandlers || f.LocalHomes.Count == 0 ||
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
				if (op.Operation == Op.Call && DirectTarget(op) is { } target)
				{
					if (readOnly.Contains(target))
					{
						calls++;
						continue;
					}
					if (writers.TryGetValue(target, out var writes))
					{
						var args = op.LogicalCall!.ArgumentValueIds;
						foreach (var write in writes)
						{
							if ((uint)write.Argument >= args.Length ||
								memory.FieldAt(args[write.Argument], write.Offset, write.Size) is not { } slice)
							{
								loads.Clear();
								break;
							}
							foreach (var key in loads.Keys.Where(slice.Overlaps).ToArray()) loads.Remove(key);
						}
						calls++;
						continue;
					}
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
