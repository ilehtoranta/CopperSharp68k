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
	// A helper may initialize a caller's entire local through a ref parameter.
	// Only plain stores through that parameter count. No reads, escapes, other
	// pointer arguments or nested calls are admitted in the helper.
	private void EliminateOverwrittenInitialization(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_request.RuntimeProfile != M68kRuntimeProfile.Freestanding ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return;
		var writes = new Dictionary<CilMethodIdentity, ulong>();
		foreach (var method in methods)
		{
			if ((method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
				method.Signature.Header.IsInstance || method.IsVirtual || method.IsImport || roots.Contains(method.Identity) ||
				method.InternalRegisterAbi != null || method.ExternalCall != null ||
				method.Signature.ParameterTypes is not [{ Kind: CilTypeKind.ManagedPointer }, ..] ||
				method.Signature.ParameterTypes.Skip(1).Any(t => t.Size != 4 ||
					t.Kind is not (CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger)) ||
				method.Signature.ReturnType.Kind != CilTypeKind.Void ||
				!functions.TryGetValue(method.Identity, out var body) || !EligibleUnusedArgumentFunction(body)) continue;
			ulong mask = DefiniteFieldWrites(method, body);
			if (mask != 0) writes[method.Identity] = mask;
		}
		if (writes.Count == 0) return;
		foreach (var caller in functions.Values)
		{
			if (caller.LocalHomes.Count == 0 || !EligibleUnusedArgumentFunction(caller)) continue;
			var entry = caller.Blocks.Single(b => b.Id == caller.EntryBlockId);
			if (entry.Predecessors.Count != 0) continue;
			var addresses = new Dictionary<int, int>();
			var clears = new Dictionary<int, int>();
			foreach (var op in entry.Instructions)
			{
				if (op is { Operation: Op.Call, SourceInstruction.OpCode: var callCode,
					LogicalCall: { DispatchKind: M68kMachineCallDispatchKind.Direct, RequiresNullCheck: false,
						ResolvedTargets: [var callee], ArgumentValueIds: [var pointer, ..] } } &&
					callCode == OpCodes.Call && !op.HasExplicitPlatformBase && op.StackVarargsRegister == null &&
					writes.TryGetValue(callee, out ulong written) && addresses.TryGetValue(pointer, out int index) &&
					caller.LocalHomes.TryGetValue(index, out var home) && !home.HasGcReferences &&
					home.Size is > 0 and <= 64 && written == (ulong.MaxValue >> (64 - home.Size)))
				{
					caller.LocalHomes[index] = home with { Initialize = false };
					if (clears.TryGetValue(index, out int clear))
					{
						entry.Instructions.RemoveAll(i => i.Id == clear);
						M68kMachineOptimizer.CleanAfterModuleRewrite(caller);
					}
					break;
				}
				if (op.IsSafepoint || op.LogicalCall != null || op.SourceInstruction?.IsVolatile == true ||
					(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0) break;
				if (op is { Operation: Op.LocalAddress, ArgumentIndex: int slot, MemoryOffset: 0, Definitions: [var address] })
					addresses[address] = slot;
				else if (op is { Operation: Op.Copy, Uses: [var source], Definitions: [var dest], MemoryOffset: 0,
					ManagedByrefProjection: M68kManagedByrefProjection.None, MemoryEffect: M68kMachineMemoryEffect.None })
				{
					if (addresses.TryGetValue(source, out int copied)) addresses[dest] = copied;
				}
				else if (op is { Operation: Op.AggregateIndirectInitialize, Uses: [var target],
					SourceInstruction.OpCode: var code, MemoryOffset: 0 } && code == OpCodes.Initobj &&
					addresses.TryGetValue(target, out int initialized)) clears[initialized] = op.Id;
				else if (op.Operation is not (Op.Argument or Op.Constant)) break;
			}
		}
	}

	private ulong DefiniteFieldWrites(CilMethod method, M68kMachineFunction body)
	{
		var pointers = new HashSet<int>();
		var outgoing = new Dictionary<int, ulong>();
		ulong guaranteed = ulong.MaxValue;
		bool returned = false;
		foreach (var block in body.Blocks)
		{
			// A predecessor not seen yet includes backedges. Do not assume a
			// loop executes even once when proving complete initialization.
			ulong mask = 0;
			if (block.Id != body.EntryBlockId)
			{
				if (block.Predecessors.Count == 0) return 0;
				mask = ulong.MaxValue;
				foreach (int parent in block.Predecessors)
				{
					if (!outgoing.TryGetValue(parent, out ulong prior)) return 0;
					mask &= prior;
				}
			}
			foreach (var op in block.Instructions)
			{
				if (op.IsSafepoint || op.LogicalCall != null || op.SourceInstruction?.IsVolatile == true) return 0;
				if (op is { Operation: Op.Argument, ArgumentIndex: 0, Definitions: [var arg] }) pointers.Add(arg);
				else if (op is { Operation: Op.Copy, Uses: [var input], Definitions: [var copy], MemoryOffset: 0,
					ManagedByrefProjection: M68kManagedByrefProjection.None } && pointers.Contains(input)) pointers.Add(copy);
				else if (op is { Operation: Op.Store, Uses: [var owner, var value],
					MemoryEffect: M68kMachineMemoryEffect.Write, SourceInstruction.OpCode: var code } &&
					code == OpCodes.Stfld && pointers.Contains(owner) && !pointers.Contains(value))
				{
					var field = ResolveAllocatedField(method, op);
					if (field.IsStatic || field.ExternalOffset != null ||
						field.Type.Kind is not (CilTypeKind.UnsignedInteger or CilTypeKind.SignedInteger) ||
						field.Type.Size is not (1 or 2 or 4) ||
						!_module.GetTypeLayout(field).FieldOffsets.TryGetValue(field.Handle, out int offset)) return 0;
					long start = (long)offset + op.MemoryOffset;
					int size = (int)InstanceFieldAccessWidth(field, op.MemorySize);
					if (start < 0 || start + size > 64) return 0;
					mask |= ((1UL << size) - 1) << (int)start;
				}
				else if (op.Operation == Op.Return)
				{
					guaranteed &= mask;
					returned = true;
				}
				else if (op.Operation is not (Op.Argument or Op.Constant or Op.Copy or Op.Branch or Op.ConditionalBranch or
					Op.Add or Op.Subtract or Op.And or Op.Or or Op.Xor or Op.Convert) ||
					op.MemoryEffect != M68kMachineMemoryEffect.None || op.MayThrow) return 0;
			}
			outgoing.Add(block.Id, mask);
		}
		return returned ? guaranteed : 0;
	}
}
