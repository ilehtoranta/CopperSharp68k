/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineLoopOptimizer
{
	// After memory promotion, look for a remaining scalar read of compiler-owned
	// storage. An arbitrary pointer, array or object may fault on a zero-trip loop.
	internal static void HoistLoopLoads(M68kMachineFunction function, CompilationModule module)
	{
		if (function.SourceMethod is not { } method || function.HasExceptionHandlers ||
			function.HasDynamicStackAllocation || !function.Blocks.Any(b => b.LoopDepth > 0 &&
				b.Instructions.Any(i => i.Operation is Op.Load or Op.LocalLoad or Op.ArgumentLoad))) return;

		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var dominators = M68kControlFlowAnalysis.ComputeDominators(function);
		var producers = function.Blocks.SelectMany(b => b.Instructions)
			.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
		var uses = M68kConditionFlowOptimizer.BuildUseCounts(function);
		var writes = new List<M68kMemoryObject>();
		foreach (var latch in function.Blocks)
		foreach (int header in latch.Successors.Where(dominators[latch.Id].Contains))
		{
			var loop = DiscoverLoop(blocks, latch.Id, header);
			if (blocks[header].Predecessors.Where(p => !loop.Contains(p)).ToArray() is not [var outside] ||
				blocks[outside].Successors.Count != 1 || !dominators[header].Contains(outside) ||
				loop.Any(id => !dominators[id].Contains(header))) continue;
			writes.Clear();
			if (!loop.SelectMany(id => blocks[id].Instructions).All(CollectWrites)) continue;
			var preheader = blocks[outside].Instructions;
			int at = preheader.Count;
			if (at > 0 && preheader[^1].Operation == Op.Branch) at--;
			else if (at > 0 && preheader[^1].Operation is Op.ConditionalBranch or Op.Switch) continue;
			// Keep the initial counter next to its comparison for loop rotation.
			while (at > 0 && preheader[at - 1] is { Operation: Op.Constant or Op.Copy,
				MayThrow: false, IsSafepoint: false, ProducesConditionCodes: false, ConsumesConditionCodes: false } setup &&
				setup.Clobbers.IsEmpty && setup.ExactMemoryAccesses.IsDefaultOrEmpty &&
				setup.SourceInstruction?.IsVolatile != true && !setup.TransportsManagedByrefOwner &&
				setup.MemoryEffect is M68kMachineMemoryEffect.None or M68kMachineMemoryEffect.Write &&
				setup.Definitions.All(v => function.Values[v].PrecoloredRegister == null)) at--;

			foreach (int id in loop.Order())
			{
				var code = blocks[id].Instructions;
				foreach (var read in code.Where(i => i.Operation is Op.Load or Op.LocalLoad or Op.ArgumentLoad).ToArray())
				{
					if (read.Definitions is not [var result] || function.Values[result] is not
						{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
						  PrecoloredRegister: null, IsGcReference: false, IsSpillTemporary: false } ||
						read.MemoryEffect != M68kMachineMemoryEffect.Read || read.ProducesConditionCodes ||
						read.ConsumesConditionCodes || !read.Clobbers.IsEmpty || read.RequiresLiveCallerFrame ||
						read.TransportsManagedByrefOwner || function.ManagedByrefTypes.ContainsKey(result)) continue;
					var chain = new List<M68kMachineInstruction>();
					if (!TryLocation(read, chain, out var location) || writes.Any(location.Overlaps) ||
						chain.Any(i => !code.Contains(i) || uses[i.Definitions[0]] != 1 ||
							!i.Clobbers.IsEmpty || i.ProducesConditionCodes || i.ConsumesConditionCodes ||
							i.TransportsManagedByrefOwner || i.MayThrow || i.MemoryEffect != M68kMachineMemoryEffect.None ||
							function.Values[i.Definitions[0]].PrecoloredRegister != null)) continue;
					chain.Reverse();
					chain.Add(read);
					foreach (var op in chain)
					{
						code.Remove(op);
						preheader.Insert(at++, op);
					}
					// Accumulate (invariant + index) directly into a private
					// running sum. Otherwise both inputs must survive the ADD
					// and the extra temporary can force another callee save.
					for (int n = 0; n + 1 < code.Count; n++)
					{
						var inner = code[n];
						var outer = code[n + 1];
						if (inner.Operation != Op.Add || outer.Operation != Op.Add ||
							!M68kMachineOptimizer.IsPlainInteger(function, inner) ||
							!M68kMachineOptimizer.IsPlainInteger(function, outer) ||
							inner.Uses[0] != result || outer.Uses[1] != inner.Definitions[0] ||
							uses[inner.Definitions[0]] != 1 || uses[outer.Uses[0]] != 1) continue;
						code[n] = inner with { Uses = [outer.Uses[0], result] };
						code[n + 1] = outer with { Uses = [inner.Definitions[0], inner.Uses[1]] };
					}
				}
			}
		}

		bool CollectWrites(M68kMachineInstruction op)
		{
			if (op.Operation is Op.Call or Op.TypeInitialize || op.IsSafepoint || op.LogicalCall != null ||
				op.SourceInstruction?.IsVolatile == true || op.MemoryEffect.HasFlag(M68kMachineMemoryEffect.Volatile) ||
				op.BulkCopy != null) return false;
			// A promoted stloc is an SSA copy, with no remaining frame write.
			if (op.Operation == Op.Copy && op.ExactMemoryAccesses.IsDefaultOrEmpty &&
				op.SourceInstruction?.OpCode.Name?.StartsWith("stloc", StringComparison.Ordinal) == true) return true;
			if (!op.ExactMemoryAccesses.IsDefaultOrEmpty && op.ExactMemoryAccesses.Length > 1) return false;
			if ((op.MemoryEffect & M68kMachineMemoryEffect.Write) == 0)
				return op.ExactMemoryAccesses.IsDefaultOrEmpty || !op.ExactMemoryAccesses.Any(a => a.Writes);
			if (!TryLocation(op, null, out var target)) return false;
			writes.Add(target);
			return true;
		}

		bool TryLocation(M68kMachineInstruction op, List<M68kMachineInstruction>? chain,
			out M68kMemoryObject location)
		{
			location = default;
			if (op.MemorySize is not (0 or 4) || op.MemoryOffset < 0) return false;
			if (op.Operation is Op.LocalLoad or Op.LocalStore or Op.ArgumentLoad or Op.ArgumentStore &&
				op.ArgumentIndex is { } slot)
			{
				if (op.MayThrow || chain != null && op.Uses.Length != 0) return false;
				bool local = op.Operation is Op.LocalLoad or Op.LocalStore;
				var homes = local ? function.LocalHomes : function.ArgumentHomes;
				if (!homes.TryGetValue(slot, out var home) || home.IsGcReference || home.Size - op.MemoryOffset < 4)
					return false;
				location = M68kMemoryModel.FrameObject(local ? M68kMemoryObjectKind.FrameSlot :
					M68kMemoryObjectKind.ArgumentHome, slot, home, op.MemoryOffset, op.MemorySize == 0 ? home.Size : 4);
				return true;
			}
			if (op.Operation is not (Op.Load or Op.Store) || op.SourceInstruction is not { } source) return false;
			if (source.OpCode == OpCodes.Ldsfld || source.OpCode == OpCodes.Stsfld)
			{
				var caller = op.Origin?.SourceMethod ?? method;
				if (source.Operand is not int token || module.GetTriggeredTypeInitializer(caller, source) != null ||
					chain != null && (op.Uses.Length != 0 || source.OpCode != OpCodes.Ldsfld)) return false;
				var field = module.ResolveFieldToken(token, caller, source.Offset);
				if (!field.IsStatic || field.ExternalOffset != null || field.HasRvaInitializer ||
					field.Type.Size != 4 || field.Type.Kind is not (CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger))
					return false;
				location = M68kMemoryModel.StaticFieldObject(field);
				return true;
			}

			// A local struct field can also be updated through ldflda/stind.i4.
			// Trace only identity copies back to the same concrete frame home.
			if (op.Uses.Length == 0 || op.MemoryOffset != 0) return false;
			int value = op.Uses[0];
			var access = op;
			if (source.OpCode == OpCodes.Stind_I4 && chain == null)
			{
				if (Base(value) is not { Operation: Op.Load, Uses: [var owner] } address ||
					address.SourceInstruction?.OpCode != OpCodes.Ldflda || address.MemoryOffset != 0) return false;
				value = owner;
				access = address;
			}
			else if (source.OpCode != (chain == null ? OpCodes.Stfld : OpCodes.Ldfld)) return false;
			if (Base(value) is not { Operation: Op.LocalAddress, ArgumentIndex: { } index, Uses.Length: 0 } basis ||
				basis.MemoryOffset != 0 || !function.LocalHomes.TryGetValue(index, out var frame) ||
				frame.IsGcReference || access.SourceInstruction?.Operand is not int fieldToken) return false;
			var member = module.ResolveFieldToken(fieldToken, access.Origin?.SourceMethod ?? method, access.IlOffset);
			if (member.IsStatic || member.ExternalOffset != null || member.Type.Size != 4 ||
				member.Type.Kind is not (CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger) ||
				module.IsTransparentScalarField(member)) return false;
			int offset = module.GetTypeLayout(member).FieldOffsets[member.Handle];
			if (offset < 0 || offset > frame.Size - 4 || (offset & 1) != 0) return false;
			chain?.Add(basis);
			location = M68kMemoryModel.FrameObject(M68kMemoryObjectKind.FrameSlot, index, frame, offset, 4);
			return true;

			M68kMachineInstruction? Base(int id)
			{
				while (producers.TryGetValue(id, out var producer))
				{
					if (producer.Operation != Op.Copy || producer.Uses is not [var input]) return producer;
					chain?.Add(producer);
					id = input;
				}
				return null;
			}
		}
	}
}
