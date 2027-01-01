/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly HashSet<CilMethodIdentity> _privateOutCandidates = new();
	private readonly HashSet<CilMethodIdentity> _privateOutResults = new();

	private sealed record OutCallSite(M68kMachineFunction Function, M68kMachineBlock Block, int Call);
	private sealed record OutSlot(OutCallSite Site, int Index, int Argument, int RegisterValue);

	// Change both ends only after all direct calls have been lowered. An out
	// pointer to a private, unaliased four-byte local can be replaced by a
	// second result. Nothing may observe the stores before the call returns.
	private void SelectPrivateOutResults(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_privateOutCandidates.Count == 0) return;
		var callers = new Dictionary<CilMethodIdentity, List<OutCallSite>>();
		var rejected = new HashSet<CilMethodIdentity>();
		foreach (var method in methods)
		{
			if (!functions.TryGetValue(method.Identity, out var f)) continue;
			foreach (var b in f.Blocks)
			foreach (var op in b.Instructions)
			{
				// Check direct calls without a logical target too. Such a site
				// cannot participate in changing the private convention.
				if (op.Operation == Op.Call && op.SourceInstruction is { OpCode: var code, Operand: int token } source &&
					code == OpCodes.Call && op.LogicalCall?.ResolvedTargets.Length is not 1 &&
					_module.ResolveMethodToken(token, op.Origin?.SourceMethod ?? method, source.Offset).Definition is { } target)
					rejected.Add(target.Identity);
				if (op.LogicalCall is not { } call) continue;
				foreach (var id in call.ResolvedTargets)
				{
					if (!_privateOutCandidates.Contains(id)) continue;
					if (op.Operation != Op.Call || call.ResolvedTargets.Length != 1 ||
						call.DispatchKind != M68kMachineCallDispatchKind.Direct ||
						op.SourceInstruction?.OpCode != OpCodes.Call || call.RequiresNullCheck ||
						op.StackVarargsRegister != null || op.HasExplicitPlatformBase ||
						f.HasExceptionHandlers || f.HasDynamicStackAllocation || f.ReservedRegisters.Contains(M68kRegister.D1) ||
						method.Identity == id || op.TransportsManagedByrefOwner ||
						op.RequiresLiveCallerFrame || !op.Clobbers.Contains(M68kRegister.D1))
					{
						rejected.Add(id);
						continue;
					}
					if (!callers.TryGetValue(id, out var list)) callers.Add(id, list = []);
					list.Add(new OutCallSite(f, b, op.Id));
				}
			}
		}

		foreach (var method in methods)
		{
			var id = method.Identity;
			if (roots.Contains(id) || rejected.Contains(id) || !callers.TryGetValue(id, out var sites) ||
				!functions.TryGetValue(id, out var f) || f.HasDynamicStackAllocation || f.HasExceptionHandlers ||
				f.ReservedRegisters.Contains(M68kRegister.D1) || IsAlwaysInlinedMethod(method) ||
				IsNativeShadowMathLeaf(method)) continue;
			var abi = GetInternalCallAbi(method);
			if (!abi.IsRegisterOnly || abi.ReturnBufferStackOffset != null ||
				abi.Arguments.Any(a => a.LowRegister != null || a.SlotLongs != 1) ||
				abi.RegisterOnlyLocations is { } registers && TryGetInlineCandidate(method, registers, out _)) continue;
			foreach (var argument in abi.Arguments)
			{
				int index = argument.Index;
				if (argument.Register is not { } reg || f.ArgumentHomes.ContainsKey(index) ||
					method.Signature.ParameterTypes[index] is not { Kind: CilTypeKind.ManagedPointer, ElementType: { } element } ||
					!(element is { Size: 4, Kind: CilTypeKind.UnsignedInteger or CilTypeKind.SignedInteger } ||
						_module.IsTransparentScalarType(element)) ||
					!FindPrivateOutStores(f, index, out var stores)) continue;
				var slots = new List<OutSlot>();
				foreach (var site in sites)
				{
					if (FindOutSlot(site, index, reg) is not { } slot) break;
					slots.Add(slot);
				}
				if (slots.Count != sites.Count || !ReplaceOutStores(f, stores)) continue;
				foreach (var slot in slots) ReadOutResult(slot);
				_privateOutResults.Add(id);
				M68kMachineOptimizer.CleanAfterModuleRewrite(f);
				foreach (var caller in sites.Select(s => s.Function).Distinct())
					M68kMachineOptimizer.CleanAfterModuleRewrite(caller);
				break;
			}
		}
	}

	private static bool PlainOutOperation(M68kMachineInstruction op) =>
		!op.IsSafepoint && op.LogicalCall == null && !op.TransportsManagedByrefOwner &&
		op.ManagedByrefProjection == M68kManagedByrefProjection.None && !op.RequiresLiveCallerFrame &&
		!op.ProducesConditionCodes && !op.ConsumesConditionCodes && op.MemoryOffset == 0 && op.MemorySize == 0 &&
		op.SourceInstruction?.IsVolatile != true && op.Clobbers.IsEmpty;

	// Only the address used by the indirect store may depend on the
	// byref. Reject loads, pointer arithmetic, forwarding, and phi inputs.
	private static bool FindPrivateOutStores(M68kMachineFunction f, int index, out HashSet<int> stores)
	{
		stores = [];
		var code = f.Blocks.SelectMany(b => b.Instructions).ToArray();
		var args = code.Where(i => i.Operation == Op.Argument && i.ArgumentIndex == index).ToArray();
		if (args is not [{ Definitions: [var pointer] }] ||
			code.Any(i => i.ArgumentIndex == index && i.Operation is Op.ArgumentLoad or Op.ArgumentStore or Op.ArgumentAddress))
			return false;
		var copies = new HashSet<int> { pointer };
		bool changed;
		do
		{
			changed = false;
			foreach (var i in code)
				if (i is { Operation: Op.Copy, Uses: [var from], Definitions: [var to],
					MemoryEffect: M68kMachineMemoryEffect.None, MayThrow: false } && copies.Contains(from) &&
					PlainOutOperation(i)) changed |= copies.Add(to);
		} while (changed);
		if (f.Blocks.Any(b => b.Phis.Any(p => p.Inputs.Values.Any(copies.Contains)))) return false;
		foreach (var i in code)
		{
			if (i.LogicalCall?.ArgumentValueIds.Any(copies.Contains) == true) return false;
			if (!i.Uses.Any(copies.Contains) ||
				i is { Operation: Op.Copy, Definitions: [var copy] } && copies.Contains(copy)) continue;
			if (i is not { Operation: Op.Store, Uses: [var dst, var value],
				MemoryEffect: M68kMachineMemoryEffect.Write, SourceInstruction: { OpCode: var op } } ||
				op != OpCodes.Stind_I4 && op != OpCodes.Stobj || !PlainOutOperation(i) ||
				!copies.Contains(dst) || copies.Contains(value) ||
				f.Values[value] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long }) return false;
			stores.Add(i.Id);
		}
		return stores.Count != 0;
	}

	private static OutSlot? FindOutSlot(OutCallSite site, int index, M68kRegister reg)
	{
		var f = site.Function;
		var call = site.Block.Instructions.Single(i => i.Id == site.Call);
		var logical = call.LogicalCall!;
		if (index >= logical.ArgumentValueIds.Length || call.Definitions is not [var primary] ||
			f.Values[primary].PrecoloredRegister is not (M68kRegister.D0 or M68kRegister.A0)) return null;
		int input = logical.ArgumentValueIds[index];
		var code = f.Blocks.SelectMany(b => b.Instructions).ToArray();
		var address = code.FirstOrDefault(i => i.Definitions.Contains(input));
		if (address is not { Operation: Op.LocalAddress, ArgumentIndex: int slot, Definitions: [_],
			MemoryEffect: M68kMachineMemoryEffect.None, MayThrow: false } || !PlainOutOperation(address) ||
			!f.LocalHomes.TryGetValue(slot, out var home) || home.Size != 4 || home.HasGcReferences ||
			f.ReusableAggregateReturnHomes.ContainsValue(slot)) return null;
		var copy = code.SingleOrDefault(i => i.Operation == Op.Copy && i.Definitions.Length == 1 &&
			call.Uses.Contains(i.Definitions[0]) && f.Values[i.Definitions[0]].PrecoloredRegister == reg);
		if (copy is not { Uses: [var src], Definitions: [var arg], MemoryEffect: M68kMachineMemoryEffect.None,
			MayThrow: false } || src != input || !PlainOutOperation(copy)) return null;

		// All loads must be dominated by this one call. A second address,
		// a store through a reused slot, or a duplicate argument can alias it.
		bool UsesAddress(int value) => value == input || value == arg;
		if (logical.ArgumentValueIds.Count(UsesAddress) != 1 || call.Uses.Count(UsesAddress) != 1 ||
			f.Blocks.Any(b => b.Phis.Any(p => p.Inputs.Values.Any(UsesAddress)))) return null;
		var loads = new HashSet<int>();
		foreach (var i in code)
		{
			if (i != call && i != copy &&
				(i.Uses.Any(UsesAddress) || i.LogicalCall?.ArgumentValueIds.Any(UsesAddress) == true)) return null;
			if (i.PushedFrameAddress == (false, slot)) return null;
			if (i == address || i.ArgumentIndex != slot || i.Operation is not
				(Op.LocalLoad or Op.LocalStore or Op.LocalAddress or Op.AggregateIndirectLoad or
				 Op.AggregateArrayLoad or Op.AggregateFieldLoad)) continue;
			if (i is not { Operation: Op.LocalLoad, Uses: [], Definitions: [var value], MayThrow: false } ||
				!PlainOutOperation(i) || f.Values[value] is not
					{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long }) return null;
			loads.Add(i.Id);
		}
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var seen = new HashSet<int>();
		var work = new Stack<int>();
		work.Push(f.EntryBlockId);
		while (work.TryPop(out int block))
		{
			if (!seen.Add(block)) continue;
			var b = blocks[block];
			foreach (var instruction in b.Instructions)
			{
				if (instruction.Id == site.Call) break;
				if (loads.Contains(instruction.Id)) return null;
			}
			if (b != site.Block) foreach (int child in b.Successors) work.Push(child);
		}
		return new OutSlot(site, slot, index, arg);
	}

	// Walk backwards only as far as the last store in each path. Build a
	// phi at each join, but leave uninitialized outputs in memory.
	private static bool ReplaceOutStores(M68kMachineFunction f, IReadOnlySet<int> stores)
	{
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var exits = f.Blocks.Where(b => b.Instructions.LastOrDefault()?.Operation == Op.Return).ToArray();
		if (exits.Length == 0 || exits.Any(b => b.Instructions[^1].Uses.Length != 1)) return false;
		// Track the reaching stores, including loop back edges. An entry
		// path that can return without a store keeps the original byref.
		var values = new Dictionary<int, int>();
		var inputs = new Dictionary<int, HashSet<int>>();
		foreach (var exit in exits)
		{
			var work = new Stack<int>();
			var seen = new HashSet<int>();
			work.Push(exit.Id);
			while (work.TryPop(out int id))
			{
				if (!seen.Add(id)) continue;
				var b = blocks[id];
				if (b.Instructions.LastOrDefault(i => stores.Contains(i.Id)) is { } last)
				{
					values[id] = last.Uses[1];
					continue;
				}
				if (id == f.EntryBlockId || b.Predecessors.Count == 0) return false;
				inputs[id] = [];
				foreach (int parent in b.Predecessors) work.Push(parent);
			}
		}

		// Most loops carry just the initial failure value. Propagate a
		// unique reaching definition instead of introducing live loop phis.
		bool changed;
		do
		{
			changed = false;
			foreach (var (id, defs) in inputs)
			{
				if (defs.Count > 1) continue;
				foreach (int pred in blocks[id].Predecessors)
				{
					int before = defs.Count;
					if (values.TryGetValue(pred, out int value)) defs.Add(value);
					else defs.UnionWith(inputs[pred]);
					changed |= before != defs.Count;
					if (defs.Count > 1) break;
				}
			}
		} while (changed);
		if (inputs.Values.Any(defs => defs.Count == 0)) return false;
		var joins = new List<int>();
		foreach (var (id, defs) in inputs)
		{
			if (defs.Count == 1) values[id] = defs.First();
			else if (blocks[id].Predecessors.Count > 1)
			{
				joins.Add(id);
				values[id] = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
			}
		}
		int Reaching(int id)
		{
			while (!values.ContainsKey(id)) id = blocks[id].Predecessors[0];
			return values[id];
		}
		foreach (int id in joins)
		{
			var b = blocks[id];
			b.Phis.Add(new M68kMachinePhi(values[id], b.Predecessors.ToDictionary(p => p, Reaching)));
		}

		foreach (var b in f.Blocks) b.Instructions.RemoveAll(i => stores.Contains(i.Id));
		foreach (var b in exits)
		{
			var ret = b.Instructions[^1];
			int result = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
				M68kRegisterSet.Data, M68kRegister.D1).Id;
			b.Instructions.Insert(b.Instructions.Count - 1, f.CreateInstruction(Op.Copy, ret.IlOffset,
				[Reaching(b.Id)], [result], origin: ret.Origin));
			b.Instructions[^1] = ret with { Uses = ret.Uses.Add(result) };
		}
		return true;
	}

	private static void ReadOutResult(OutSlot slot)
	{
		var f = slot.Site.Function;
		var body = slot.Site.Block.Instructions;
		int position = body.FindIndex(i => i.Id == slot.Site.Call);
		var call = body[position];
		var logical = call.LogicalCall!;
		int fixedValue = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
			M68kRegisterSet.Data, M68kRegister.D1).Id;
		int value = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
			M68kRegisterSet.Data).Id;
		body[position] = call with
		{
			Uses = call.Uses.Remove(slot.RegisterValue),
			Definitions = call.Definitions.Add(fixedValue),
			LogicalCall = logical with
			{
				ArgumentValueIds = logical.ArgumentValueIds.RemoveAt(slot.Argument),
				ResultValueIds = logical.ResultValueIds.Add(value)
			}
		};
		body.Insert(position + 1, f.CreateInstruction(Op.Copy, call.IlOffset, [fixedValue], [value], origin: call.Origin));
		foreach (var b in f.Blocks)
		for (int n = 0; n < b.Instructions.Count; n++)
		{
			var op = b.Instructions[n];
			if (op.Operation == Op.LocalLoad && op.ArgumentIndex == slot.Index)
				b.Instructions[n] = f.CreateInstruction(Op.Copy, op.IlOffset, [value], op.Definitions, origin: op.Origin);
		}
		f.LocalHomes.Remove(slot.Index);
	}
}
