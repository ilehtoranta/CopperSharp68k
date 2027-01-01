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
	// Reading a scalar out of a nested value type can make CIL take a
	// snapshot of the entire containing record. When only the immediately
	// following field read can see that snapshot, address the scalar at
	// its combined displacement. Never expose a byref to the original.
	private void ProjectScalarFields(M68kMachineFunction function)
	{
		if (!SupportsGeneratedCodeSizeProfile ||
			_request.CodeSizeOptimizations is not { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true } ||
			function.SourceMethod is not { } method || function.HasExceptionHandlers ||
			function.HasDynamicStackAllocation || function.LocalHomes.Count == 0) return;

		var inputs = new HashSet<int>();
		var shared = new HashSet<int>();
		var homes = new HashSet<int>();
		var aliased = new HashSet<int>();
		foreach (var block in function.Blocks)
		{
			foreach (var phi in block.Phis)
				foreach (int input in phi.Inputs.Values)
					if (!inputs.Add(input)) shared.Add(input);
			foreach (var op in block.Instructions)
			{
				foreach (int input in op.Uses) if (!inputs.Add(input)) shared.Add(input);
				if (op.LogicalCall is { } call)
					foreach (int input in call.ArgumentValueIds) shared.Add(input);
				if (op.PushedFrameAddress is { IsArgument: false } pushed) aliased.Add(pushed.Index);
				if (op.ArgumentIndex is int index && op.Operation is Op.LocalAddress or
					Op.LocalLoad or Op.LocalStore or Op.AggregateFieldLoad or Op.AggregateArrayLoad or
					Op.AggregateIndirectLoad && !homes.Add(index)) aliased.Add(index);
			}
		}

		bool changed = false;
		foreach (var block in function.Blocks)
		{
			var code = block.Instructions;
			for (int pos = 0; pos + 1 < code.Count; pos++)
			{
				if (code[pos] is not { Operation: Op.AggregateFieldLoad, ArgumentIndex: int slot,
					Uses: [var owner], Definitions: [var temp], MemoryOffset: 0, MemorySize: 0,
					SourceInstruction: { IsVolatile: false, OpCode: var outerOp } } outer ||
					outerOp != OpCodes.Ldfld || slot < method.Locals.Length || aliased.Contains(slot) || shared.Contains(temp) ||
					!function.LocalHomes.TryGetValue(slot, out var home) || home.Initialize || home.HasGcReferences ||
					function.Values[owner].AllowedRegisters != M68kRegisterSet.Address ||
					function.Values[owner].IsGcReference || !Simple(outer)) continue;
				int next = pos + 1;
				while (next < code.Count && code[next] is { Operation: Op.Copy, Uses: [var from],
					Definitions: [var to], MemoryEffect: M68kMachineMemoryEffect.None,
					AllowCopyCoalescing: true, MayThrow: false } copy && Simple(copy) && from == temp &&
					!shared.Contains(to) && function.Values[to].Kind == CilStackValueKind.AggregateAddress)
				{
					temp = to;
					next++;
				}

				if (next >= code.Count || code[next] is not { Operation: Op.Load, Uses: [var inputId],
					Definitions: [_], MemoryOffset: 0, MemoryEffect: M68kMachineMemoryEffect.Read,
					SourceInstruction: { IsVolatile: false, OpCode: var innerOp } } inner ||
					innerOp != OpCodes.Ldfld || inputId != temp || !Simple(inner)) continue;
				var field = ResolveAllocatedField(method, outer);
				var part = ResolveAllocatedField(method, inner);
				if (field.IsStatic || part.IsStatic || field.ExternalOffset != null || part.ExternalOffset != null ||
					_module.IsTransparentScalarField(part) ||
					!(part.Type is { Kind: CilTypeKind.UnsignedInteger or CilTypeKind.SignedInteger or
						CilTypeKind.Boolean or CilTypeKind.Character, Size: 1 or 2 or 4 } ||
						_module.IsTransparentScalarType(part.Type) &&
						InstanceFieldAccessWidth(part, inner.MemorySize) == M68kMachineValueWidth.Long) ||
					!_module.GetTypeLayout(field).FieldOffsets.TryGetValue(field.Handle, out int offset) ||
					!_module.GetTypeLayout(part).FieldOffsets.TryGetValue(part.Handle, out int displacement) ||
					offset < 0 || displacement < 0 || (long)offset + displacement > short.MaxValue ||
					(long)displacement + (int)InstanceFieldAccessWidth(part, inner.MemorySize) > home.Size) continue;

				code[pos] = inner with { Uses = [owner], MemoryOffset = offset, ExactMemoryAccesses = [] };
				code.RemoveRange(pos + 1, next - pos);
				function.LocalHomes.Remove(slot);
				changed = true;
			}
		}
		if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(function);

		static bool Simple(M68kMachineInstruction op) =>
			!op.IsSafepoint && op.LogicalCall == null && !op.TransportsManagedByrefOwner &&
			!op.RequiresLiveCallerFrame && !op.ProducesConditionCodes && !op.ConsumesConditionCodes &&
			op.ManagedByrefProjection == M68kManagedByrefProjection.None;
	}

	// After removing unused byref inputs an entire private local may be
	// write-only. Discard its stores only if every use is a write and no
	// address escapes. Producers (including guest reads) keep their effects.
	private void EliminateUnusedLocalClears(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions)
	{
		if (!SupportsGeneratedCodeSizeProfile || _request.OutputFormat != M68kOutputFormat.KickstartRom ||
			_request.CodeSizeOptimizations is not { EliminateRedundantInitialization: true, SizeFirstCosts: true })
			return;
		foreach (var method in methods)
		{
			if (!functions.TryGetValue(method.Identity, out var f) || f.LocalHomes.Count == 0 ||
				!EligibleUnusedArgumentFunction(f) || method.Instructions.Any(i => i.IsVolatile)) continue;
			if (!f.Blocks.Any(b => b.Instructions.Any(i => i.Operation is Op.LocalStore or Op.Store ||
				i.SourceInstruction?.OpCode == OpCodes.Initobj))) continue;
			var uses = M68kConditionFlowOptimizer.BuildUseCounts(f);
			var removable = new Dictionary<int, List<int>>();
			var retained = f.ReusableAggregateReturnHomes.Values.ToHashSet();
			foreach (var block in f.Blocks)
			for (int pos = 0; pos < block.Instructions.Count; pos++)
			{
				var op = block.Instructions[pos];
				if (op.PushedFrameAddress is { IsArgument: false } pushed) retained.Add(pushed.Index);
				if (op.ArgumentIndex is not int index || !f.LocalHomes.TryGetValue(index, out var slot) ||
					slot.HasGcReferences || (uint)index >= (uint)method.Locals.Length ||
					op.Operation is Op.Argument or Op.ArgumentAddress or Op.ArgumentLoad or Op.ArgumentStore)
					continue;
				int store = op.Id;
				if (op is not { Operation: Op.LocalStore, MemoryEffect: M68kMachineMemoryEffect.Write,
					Definitions.Length: 0, Uses.Length: 1, MayThrow: false, LogicalCall: null,
					TransportsManagedByrefOwner: false, IsSafepoint: false, RequiresLiveCallerFrame: false,
					ManagedByrefProjection: M68kManagedByrefProjection.None, ProducesConditionCodes: false,
					ConsumesConditionCodes: false } &&
					(op is not { Operation: Op.LocalAddress, MemoryOffset: 0, Definitions: [var pointer] } ||
					 !IsPrivateWrite(block, pos, pointer, method.Locals[index], slot.Size, out store)))
				{
					retained.Add(index);
					continue;
				}
				if (!removable.TryGetValue(index, out var list)) removable.Add(index, list = []);
				list.Add(store);
			}
			// Limit cleanup to these slots. Unrelated addresses may already have
			// been folded into outgoing argument pushes by the module optimizer.
			var slots = removable.Keys.Except(retained).ToHashSet();
			if (slots.Count == 0) continue;
			var dead = slots.SelectMany(slot => removable[slot]).ToHashSet();
			foreach (var block in f.Blocks) block.Instructions.RemoveAll(i => dead.Contains(i.Id));
			M68kMachineOptimizer.CleanAfterModuleRewrite(f);
			foreach (var op in f.Blocks.SelectMany(b => b.Instructions))
				if (op.Operation == Op.LocalAddress && op.ArgumentIndex is int index)
					slots.Remove(index);
			foreach (int index in slots) f.LocalHomes.Remove(index);

			bool IsPrivateWrite(M68kMachineBlock block, int pos, int pointer, CilType type, int size, out int id)
			{
				id = 0;
				while (++pos < block.Instructions.Count && uses.GetValueOrDefault(pointer) == 1)
				{
					var op = block.Instructions[pos];
					if (!op.Uses.Contains(pointer)) continue;
					if (op.MemoryOffset != 0 || op.RequiresLiveCallerFrame || op.TransportsManagedByrefOwner ||
						op.IsSafepoint || op.ProducesConditionCodes || op.ConsumesConditionCodes ||
						op.ManagedByrefProjection != M68kManagedByrefProjection.None ||
						(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0) break;
					if (op is { Operation: Op.Store, Uses: [var dst, _], Definitions.Length: 0,
						SourceInstruction: { IsVolatile: false, OpCode: var store }, LogicalCall: null,
						MemoryEffect: M68kMachineMemoryEffect.Write } && dst == pointer && store == OpCodes.Stfld)
					{
						var field = ResolveAllocatedField(method, op);
						if (field.IsStatic || field.ExternalOffset != null ||
							field.Type is not { Kind: CilTypeKind.UnsignedInteger or CilTypeKind.SignedInteger,
								Size: 1 or 2 or 4 } ||
							!_module.GetTypeLayout(field).FieldOffsets.TryGetValue(field.Handle, out int offset) ||
							offset < 0 || (long)offset + (int)InstanceFieldAccessWidth(field, op.MemorySize) > size)
							break;
						id = op.Id;
						return true;
					}
					if (op.Uses.Length != 1) break;
					if (op is { Operation: Op.Copy, Definitions: [var next], MemoryEffect: M68kMachineMemoryEffect.None,
						MayThrow: false, LogicalCall: null })
					{
						pointer = next;
						continue;
					}
					if (op.Operation is not (Op.Other or Op.AggregateIndirectInitialize) ||
						op.SourceInstruction is not { OpCode: var code, Operand: int token, IsVolatile: false } ||
						code != OpCodes.Initobj || op.Definitions.Length != 0 || op.LogicalCall != null ||
						(op.Origin is { } origin && origin.SourceMethodIdentity != method.Identity) ||
						_module.ResolveTypeToken(token, method, op.IlOffset) != type) break;
					id = op.Id;
					return true;
				}
				return false;
			}
		}
	}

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

	// Resolve a private home at its single use. This leaves the actual load
	// or store at its original program point, including any outgoing arguments
	// that have already changed the stack depth.
	private readonly Dictionary<int, int> _directFrameOperands = new();

	private void PrepareDirectFrameOperands(M68kAllocatedFunction allocated)
	{
		_directFrameOperands.Clear();
		var function = allocated.Function;
		var frame = allocated.Frame;
		if (!SupportsGeneratedCodeSizeProfile ||
			_request.CodeSizeOptimizations is not { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true } ||
			function.HasExceptionHandlers || function.HasDynamicStackAllocation || _emittingVolatileMethod ||
			frame.LocalOffsets.Count == 0 && frame.ArgumentHomeOffsets.Count == 0) return;

		// Count phi inputs and occurrences (including a value that appears
		// twice in one instruction). Bound all possible outgoing pushes, even
		// if the pushes are on different control-flow paths.
		var used = new HashSet<int>();
		var shared = new HashSet<int>();
		void Count(int value) { if (!used.Add(value)) shared.Add(value); }
		long bound = frame.FrameBytes;
		// An argument home may have been forwarded into its caller's stack.
		foreach (var pair in function.ArgumentHomes)
			if (frame.ArgumentHomeOffsets.TryGetValue(pair.Key, out var slotOffset))
				bound = Math.Max(bound, (long)slotOffset + pair.Value.Size);
		foreach (var block in function.Blocks)
		{
			foreach (var phi in block.Phis)
				foreach (int input in phi.Inputs.Values) Count(input);
			foreach (var op in block.Instructions)
			{
				foreach (int input in op.Uses) Count(input);
				bound += op.Operation switch
				{
					Op.OutgoingArgumentReserve or
					Op.OutgoingArgumentPush => Math.Max(4, op.ArgumentIndex ?? 4),
					Op.IncomingArgumentPush => 4,
					_ => 0
				};
			}
		}
		if (bound > short.MaxValue) return;

		foreach (var block in function.Blocks)
		{
			var addresses = new Dictionary<int, (int Offset, M68kMachineInstruction Op)>();
			foreach (var op in block.Instructions)
			{
				if (_allocatedSuppressedInstructions.Contains(op.Id) || op.ProducesConditionCodes ||
					op.ConsumesConditionCodes || op.TransportsManagedByrefOwner) continue;
				if (op.Operation is Op.ArgumentAddress or Op.LocalAddress &&
					op.Definitions is [var home] && !shared.Contains(home) && op.ArgumentIndex is int slot)
				{
					var offsets = op.Operation == Op.LocalAddress
						? frame.LocalOffsets : frame.ArgumentHomeOffsets;
					if (offsets.TryGetValue(slot, out var offset)) addresses[home] = (offset, op);
					continue;
				}
				if (op.Uses.Length == 0 || !addresses.TryGetValue(op.Uses[0], out var address)) continue;
				if (op.Operation == Op.Copy && op.Uses.Length == 1 &&
					op.Definitions is [var copy] && !shared.Contains(copy) &&
					function.Values[copy].Width == M68kMachineValueWidth.Long)
				{
					addresses[copy] = (address.Offset, op);
					continue;
				}
				if (op.SourceInstruction?.OpCode is not { } code || op.MemoryOffset != 0 ||
					!(op.Operation == Op.Load &&
						(code == OpCodes.Ldfld || code == OpCodes.Ldflda || IsIndirectLoad(code)) ||
					  op.Operation == Op.Store && (code == OpCodes.Stfld || IsIndirectStore(code)) ||
					  op.Operation == Op.AggregateFieldLoad && code == OpCodes.Ldfld)) continue;
				_directFrameOperands.Add(op.Id, address.Offset);
				for (var def = address.Op; ; def = addresses[def.Uses[0]].Op)
				{
					_allocatedSuppressedInstructions.Add(def.Id);
					if (def.Operation != Op.Copy) break;
				}
			}
		}
	}

	private bool TryDirectFrameOperand(M68kAllocatedFunction allocated,
		M68kMachineInstruction op, ref M68kRegister address, ref short displacement)
	{
		if (!_directFrameOperands.TryGetValue(op.Id, out int slot)) return false;
		address = AllocatedStackPointer;
		displacement = checked((short)(AllocatedFrameOffset(allocated, slot) + displacement));
		return true;
	}
}
