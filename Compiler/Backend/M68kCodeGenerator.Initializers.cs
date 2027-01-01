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
	private readonly HashSet<CilMethodIdentity> _privateAggregateReturns = new();

	// A C# object initializer often builds a value in a temporary and then
	// copies the whole struct into another local. Construct it there directly
	// if the two names have no overlapping lifetimes or observable aliases.
	private void ForwardLocalInitializers(M68kMachineFunction f, bool directReturn)
	{
		if (!f.OptimizeCopyChains || f.SourceMethod is not { } method || f.LocalHomes.Count == 0 ||
			f.HasExceptionHandlers || f.HasDynamicStackAllocation) return;
		foreach (var block in f.Blocks)
		for (int n = block.Instructions.Count - 1; n > 0; --n)
		{
			var ops = block.Instructions;
			var copy = ops[n];
			bool returns = directReturn && copy.Operation == Op.Return && !copy.ReturnBufferWritten;
			int dest = returns ? -1 : copy.ArgumentIndex ?? -1;
			if (!returns && (copy.Operation != Op.LocalStore || copy.MemoryEffect != M68kMachineMemoryEffect.Write) ||
				copy.Uses is not [var value] || copy.MemoryOffset != 0 || copy.SourceInstruction?.IsVolatile == true ||
				f.Values[value].Kind != CilStackValueKind.AggregateAddress ||
				ops[n - 1] is not { Operation: Op.LocalAddress, ArgumentIndex: int src, MemoryOffset: 0,
					Definitions: [var address] } || address != value || src == dest ||
				!f.LocalHomes.TryGetValue(src, out var from) || from.HasGcReferences ||
				(uint)src >= (uint)method.Locals.Length ||
				(returns ? method.Locals[src] != method.Signature.ReturnType :
					(uint)dest >= (uint)method.Locals.Length || method.Locals[src] != method.Locals[dest] ||
					!f.LocalHomes.TryGetValue(dest, out var to) || to.HasGcReferences || from.Size != to.Size) ||
				f.ReusableAggregateReturnHomes.ContainsValue(dest) || f.ReusableAggregateReturnHomes.ContainsValue(src) ||
				!_module.TryGetReferenceFreeStructLayout(method.Locals[src], method.ModuleName, out var layout) ||
				!layout.UsesAggregateTransport || from.Size != layout.Size || layout.ReferenceBitmap != 0 ||
				!PrivateInitializer(f, block, n, src, dest)) continue;

			string identity = src.ToString(System.Globalization.CultureInfo.InvariantCulture);
			string target = dest.ToString(System.Globalization.CultureInfo.InvariantCulture);
			for (int i = 0; i < n; ++i)
			{
				var op = ops[i];
				if (op.Operation == Op.LocalAddress && op.ArgumentIndex == src)
					op = returns ? op with { Operation = Op.ReturnBufferAddress, ArgumentIndex = null,
						MemoryEffect = M68kMachineMemoryEffect.Read, PrivateReturnBuffer = true } : op with { ArgumentIndex = dest };
				if (op.ExactMemoryAccesses.Any(a => a.Object.Kind == M68kMemoryObjectKind.FrameSlot && a.Object.Identity == identity))
					op = op with { ExactMemoryAccesses = returns ? [] : [.. op.ExactMemoryAccesses.Select(a =>
						a.Object.Kind == M68kMemoryObjectKind.FrameSlot && a.Object.Identity == identity
							? a with { Object = a.Object with { Identity = target } } : a)] };
				ops[i] = op;
			}
			if (!returns && from.Initialize)
				f.LocalHomes[dest] = f.LocalHomes[dest] with { Initialize = true };
			f.LocalHomes.Remove(src);
			if (returns) ops[n] = copy with { Uses = [], ReturnBufferWritten = true, ExactMemoryAccesses = [] };
			else ops.RemoveAt(n);
			M68kMachineOptimizer.CleanAfterModuleRewrite(f);
			n = ops.Count;
		}
	}

	private static bool PrivateInitializer(M68kMachineFunction f, M68kMachineBlock owner,
		int end, int source, int destination)
	{
		var aliases = new HashSet<int>();
		bool initialized = false;
		for (int i = 0; i < end; ++i)
		{
			var op = owner.Instructions[i];
			if (op.Operation == Op.LocalAddress && op.ArgumentIndex == source &&
				op.Definitions is [var pointer] && op.MemoryOffset == 0) aliases.Add(pointer);
			if (op.Operation == Op.Copy && op.Uses is [var input] && aliases.Contains(input) &&
				op.Definitions is [var output]) aliases.Add(output);
		}
		// Prohibit a previous invocation of the initializer on a loop edge.
		// The destination must be completely unobserved before the copy.
		var predecessors = new HashSet<int>();
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var work = new Stack<int>(owner.Predecessors);
		while (work.TryPop(out int id))
		{
			if (id == owner.Id) return false;
			if (predecessors.Add(id)) foreach (int pred in blocks[id].Predecessors) work.Push(pred);
		}
		foreach (var block in f.Blocks)
		{
			if (block.Phis.Any(phi => phi.Inputs.Values.Any(aliases.Contains))) return false;
			for (int i = 0; i < block.Instructions.Count; ++i)
			{
				if (block == owner && i == end) continue;
				var op = block.Instructions[i];
				bool before = block == owner && i < end;
				if (op.PushedFrameAddress == (false, source) || op.PushedFrameAddress == (false, destination) ||
					op.LogicalCall?.ArgumentValueIds.Any(aliases.Contains) == true ||
					op.LogicalCall?.ResultValueIds.Any(aliases.Contains) == true) return false;
				if (op.Operation is Op.LocalLoad or Op.LocalStore or Op.LocalAddress or
					Op.AggregateFieldLoad or Op.AggregateArrayLoad or Op.AggregateIndirectLoad)
				{
					if (op.ArgumentIndex == destination && (before || predecessors.Contains(block.Id))) return false;
					if (op.ArgumentIndex == source && (!before || op.Operation != Op.LocalAddress ||
						op.MemoryOffset != 0 || op.Definitions.Length != 1)) return false;
				}
				if (!op.Uses.Any(aliases.Contains)) continue;
				if (!before || op.SourceInstruction?.IsVolatile == true || op.TransportsManagedByrefOwner ||
					op.IsSafepoint || (op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0) return false;
				if (op.Operation == Op.Copy && op.Definitions is [var copy] && aliases.Contains(copy)) continue;
				if (op is { Operation: Op.AggregateIndirectInitialize, Uses: [_] }) { initialized = true; continue; }
				if (!initialized || op.Operation != Op.Store || op.SourceInstruction?.OpCode != OpCodes.Stfld ||
					op.Uses is not [var addr, var field] || !aliases.Contains(addr) || aliases.Contains(field)) return false;
			}
		}
		return initialized;
	}
}
