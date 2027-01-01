/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly HashSet<CilMethodIdentity> _tailLoopMethods = new();

	// Sharing a complete exit before allocation needs no edge copies. The
	// constant case has no live inputs. For an inlined error path, require
	// identical live inputs and match every local definition in order.
	private void ShareSimpleReturns(M68kMachineFunction function)
	{
		if (function.HasExceptionHandlers || function.HasDynamicStackAllocation || function.Blocks.Count < 3)
			return;
		// An ordinary stfld is marked MayThrow even through a byref. Do
		// not redirect its exception site in a managed or exception-aware build.
		var native = _request.ExceptionMode == M68kExceptionMode.Yolo &&
			_memoryManagement == M68kMemoryManagement.None && !_usesExceptionRuntime &&
			function.ExceptionRegions.Count == 0;
		var representatives = new List<M68kMachineBlock>();
		var seen = new Dictionary<(M68kMachineConstant, CilStackValueKind, M68kMachineValueWidth),
			M68kMachineBlock>();
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var removed = new HashSet<int>();
		foreach (var block in function.Blocks)
		{
			if (block.Id == function.EntryBlockId || block.IsExceptionEntry || block.Phis.Count != 0 ||
				block.Successors.Count != 0) continue;
			var body = block.Instructions;
			M68kMachineBlock? first;
			if (body is [{ Operation: M68kMachineOperation.Constant, ConstantValue: { } literal, Definitions: [var result], Uses: [] },
				{ Operation: M68kMachineOperation.Return, Uses: [var value] }] &&
				value == result && literal.TryGetIntegral(out _) &&
				!body.Any(i => i.MemoryEffect != M68kMachineMemoryEffect.None || i.IsSafepoint ||
					i.MayThrow || i.RequiresLiveCallerFrame || i.ConsumesConditionCodes || i.ProducesConditionCodes))
			{
				var data = function.Values[result];
				var key = (literal, data.Kind, data.Width);
				if (!seen.TryGetValue(key, out first))
				{
					seen.Add(key, block);
					continue;
				}
			}
			else
			{
				if (!native || body.Count < 3 || body[^1].Operation != M68kMachineOperation.Return ||
					body.Any(i => i.Operation is not (M68kMachineOperation.Constant or M68kMachineOperation.Copy or
						M68kMachineOperation.Return or M68kMachineOperation.Store) ||
						i.Operation == M68kMachineOperation.Store && i.SourceInstruction?.OpCode != OpCodes.Stfld ||
						i.IsSafepoint || (i.MayThrow && i.Operation != M68kMachineOperation.Store) ||
						i.RequiresLiveCallerFrame || i.ConsumesConditionCodes || i.ProducesConditionCodes ||
						i.TransportsManagedByrefOwner || i.LogicalCall != null ||
						i.ManagedByrefProjection != M68kManagedByrefProjection.None)) continue;
				first = representatives.FirstOrDefault(b => SameExit(b, block));
				if (first == null)
				{
					representatives.Add(block);
					continue;
				}
			}
			// Leave switch tables and conditional edges which would collapse
			// onto each other to the ordinary control-flow cleanup pass.
			var predecessors = block.Predecessors.Select(id => blocks[id]).ToArray();
			if (predecessors.Any(b => b.Successors.Contains(first.Id) ||
				b.Instructions.LastOrDefault()?.Operation is not
					(M68kMachineOperation.Branch or M68kMachineOperation.ConditionalBranch))) continue;
			foreach (var b in predecessors)
			{
				var index = b.Successors.IndexOf(block.Id);
				b.Successors[index] = first.Id;
				if (index == 0 && b.Instructions[^1].SourceInstruction is { Operand: int } branch)
					b.Instructions[^1] = b.Instructions[^1] with {
						SourceInstruction = branch with { Operand = first.StartIlOffset }
					};
			}
			foreach (var id in body.SelectMany(i => i.Definitions))
			{
				function.Values.Remove(id);
				function.ManagedByrefTypes.Remove(id);
			}
			removed.Add(block.Id);
		}
		if (removed.Count == 0) return;
		function.RemoveBlocks(removed);
		M68kMachineIrVerifier.Verify(function);

		bool SameExit(M68kMachineBlock a, M68kMachineBlock b)
		{
			if (a.Instructions.Count != b.Instructions.Count) return false;
			var ids = new Dictionary<int, int>();
			for (int n = 0; n < a.Instructions.Count; n++)
			{
				var x = a.Instructions[n]; var y = b.Instructions[n];
				if (x.Operation != y.Operation || x.Uses.Length != y.Uses.Length || x.Definitions.Length != y.Definitions.Length ||
					x.Origin?.SourceMethodIdentity != y.Origin?.SourceMethodIdentity ||
					!x.ExactMemoryAccesses.AsSpan().SequenceEqual(y.ExactMemoryAccesses.AsSpan()) ||
					x.SourceInstruction?.OpCode != y.SourceInstruction?.OpCode ||
					!Equals(x.SourceInstruction?.Operand, y.SourceInstruction?.Operand) ||
					x with { Id = y.Id, IlOffset = y.IlOffset, Uses = y.Uses, Definitions = y.Definitions,
						SourceInstruction = y.SourceInstruction, Origin = y.Origin, ExactMemoryAccesses = y.ExactMemoryAccesses } != y)
					return false;
				for (int i = 0; i < x.Uses.Length; i++)
					if (ids.GetValueOrDefault(x.Uses[i], x.Uses[i]) != y.Uses[i]) return false;
				for (int i = 0; i < x.Definitions.Length; i++)
				{
					int src = x.Definitions[i], dst = y.Definitions[i];
					if (function.Values[src] with { Id = dst } != function.Values[dst] ||
						function.ManagedByrefTypes.GetValueOrDefault(src) != function.ManagedByrefTypes.GetValueOrDefault(dst)) return false;
					ids.Add(src, dst);
				}
			}
			return true;
		}
	}

	// Keep the incoming ABI copies in a one-shot preheader. The original
	// argument values become loop phis, so simultaneous updates (including
	// register swaps) use the ordinary parallel-copy planner.
	private bool EliminateSelfTailCall(CilMethod method, M68kMachineFunction f)
	{
		int count = method.Signature.ParameterTypes.Length;
		if (count is < 1 or > 4 || method.Signature.Header.IsInstance || method.InternalRegisterAbi != null ||
			method.PreserveScratchRegisters || HasNativeReturnConditionCodes(method) ||
			!GetInternalCallAbi(method).IsRegisterOnly || !Integer(method.Signature.ReturnType) ||
			!method.Signature.ParameterTypes.All(Integer) || !EligibleUnusedArgumentFunction(f) ||
			f.LocalHomes.Count != 0 || f.ArgumentHomes.Count != 0 || f.ManagedByrefTypes.Count != 0 ||
			f.Blocks.Count < 3 || f.Blocks.Any(b => b.LoopDepth != 0 || b.Phis.Count != 0 ||
				b.Instructions.Any(i => i.Operation is M68kMachineOperation.Switch or M68kMachineOperation.Throw or
					M68kMachineOperation.TypeInitialize or M68kMachineOperation.ArgumentAddress)) ||
			f.Values.Values.Any(v => v.Kind != CilStackValueKind.Int32 || v.Width != M68kMachineValueWidth.Long))
			return false;
		static bool Integer(CilType type) => type.Size == 4 &&
			type.Kind is CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger;

		var entry = f.Blocks[0];
		if (entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 ||
			entry.StartIlOffset != 0 || entry.Instructions.Count <= 2 * count) return false;
		var uses = M68kConditionFlowOptimizer.BuildUseCounts(f);
		var seen = new HashSet<int>();
		for (int n = 0; n < count * 2; n += 2)
		{
			if (entry.Instructions[n] is not { Operation: M68kMachineOperation.Argument,
					ArgumentIndex: int index, Definitions: [var fixedInput] } ||
				index < 0 || index >= count || !seen.Add(index) || uses.GetValueOrDefault(fixedInput) != 1 ||
				entry.Instructions[n + 1] is not { Operation: M68kMachineOperation.Copy,
					Uses: [var source], Definitions: [var value] } || source != fixedInput ||
				f.Values[value].PrecoloredRegister != null) return false;
		}
		var calls = f.Blocks.SelectMany(b => b.Instructions.Where(i => i.Operation == M68kMachineOperation.Call)
			.Select(i => (Block: b, Call: i))).ToArray();
		// At most one fixed guest read may follow a pure descent.
		// The recurrence matcher must retain it once per level.
		M68kMachineInstruction? fixedRead = null;
		if (count == 2 && calls is [(var descend, _), (var load, var read)] &&
			descend == load && M68kMachineModuleOptimizer.IsFixedAddressRead(read, _module))
		{
			fixedRead = read;
			calls = calls[..1];
		}
		if (calls is not [(var tail, var call)] || tail == entry || tail.Successors.Count != 0 ||
			call.RequiresLiveCallerFrame || call.HasExplicitPlatformBase || call.StackVarargsRegister != null ||
			call.SourceInstruction?.OpCode != OpCodes.Call || call.Uses.Length != count ||
			call.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct, RequiresNullCheck: false,
				ResolvedTargets: [var target], ArgumentValueIds: var next } ||
			target != method.Identity || next.Length != count) return false;
		int site = tail.Instructions.IndexOf(call);
		if (count == 2 && M68kMachineOptimizer.FoldRecursiveOffset(f, call, fixedRead, out bool returnSecond,
			out var recurrence))
		{
			if (recurrence != null)
				return MakeTailLoop(recurrence, tail.Instructions.Count);
			if (returnSecond) _secondArgumentResults.Add(method.Identity);
			f.OptimizationStatistics = M68kMachineOptimizer.Run(f, _request.Cpu);
			return true;
		}
		if (fixedRead != null) return false;
		var trailing = tail.Instructions.Skip(site + 1).ToArray();
		if (site < count || trailing.LastOrDefault()?.Operation != M68kMachineOperation.Return ||
			trailing[..^1].Any(i => i.Operation != M68kMachineOperation.Copy) ||
			!AllocatedTailReturnUsesCallResult(call, trailing, false)) return false;
		for (int n = 0; n < count; n++)
		{
			if (tail.Instructions[site - count + n] is not { Operation: M68kMachineOperation.Copy,
				Uses: [var input], Definitions: [var output], MemoryEffect: M68kMachineMemoryEffect.None,
				MayThrow: false, IsSafepoint: false } || input != next[n] ||
				output != call.Uses[n] || uses.GetValueOrDefault(output) != 1) return false;
		}

		return MakeTailLoop(next, site - count);

		bool MakeTailLoop(IReadOnlyList<int> updates, int replaceAt)
		{
			var preheader = new M68kMachineBlock(entry.Id, -1);
			var header = new M68kMachineBlock(f.Blocks.Max(b => b.Id) + 1, 0);
			for (int n = 0; n < count * 2; n += 2)
			{
				var arg = entry.Instructions[n];
				var copy = entry.Instructions[n + 1];
				int value = copy.Definitions[0];
				int initial = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
					f.Values[value].AllowedRegisters).Id;
				preheader.Instructions.Add(arg);
				preheader.Instructions.Add(copy with { Definitions = [initial] });
				header.Phis.Add(new M68kMachinePhi(value, new Dictionary<int, int>
					{ [preheader.Id] = initial, [tail.Id] = updates[arg.ArgumentIndex!.Value] }));
			}
			header.Instructions.AddRange(entry.Instructions.Skip(2 * count));
			header.Successors.AddRange(entry.Successors);
			foreach (var b in f.Blocks)
				for (int i = 0; i < b.Predecessors.Count; i++)
					if (b.Predecessors[i] == entry.Id) b.Predecessors[i] = header.Id;
			f.Blocks[0] = preheader;
			f.Blocks.Insert(1, header);
			tail.Instructions.RemoveRange(replaceAt, tail.Instructions.Count - replaceAt);
			tail.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Branch, call.IlOffset,
				sourceInstruction: new CilInstruction(call.IlOffset, OpCodes.Br, 0, call.IlOffset + 1)));
			f.AddEdge(preheader, header);
			f.AddEdge(tail, header);
			f.SynchronizeNormalEdges();
			_tailLoopMethods.Add(method.Identity);
			M68kControlFlowAnalysis.ComputeLoopDepths(f);
			f.OptimizationStatistics = M68kMachineOptimizer.Run(f, _request.Cpu);
			return true;
		}
	}

	// A scalar leaf with a single input and only unary operations needs
	// no scratch register. Reserve D1 in the leaf and publish the same
	// contract to allocation and late instruction dataflow.
	private readonly HashSet<CilMethodIdentity> _d1PreservingLeaves = new();

	private void AnalyzeRegisterPreservation(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_memoryManagement != M68kMemoryManagement.None ||
			_request.RuntimeProfile != M68kRuntimeProfile.Freestanding) return;
		foreach (var method in methods)
		{
			if (roots.Contains(method.Identity) || method.IsImport || method.ExternalCall != null ||
				method.InternalRegisterAbi != null || method.Signature.Header.IsInstance ||
				method.Signature.ReturnType is not { Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger } ||
				!functions.TryGetValue(method.Identity, out var leaf) || !EligibleUnusedArgumentFunction(leaf) ||
				leaf.Blocks is not [var block] || block.Phis.Count != 0 ||
				!GetInternalCallAbi(method).IsRegisterOnly ||
				GetInternalCallAbi(method).Arguments.Any(a => a.Register != M68kRegister.D0 || a.LowRegister != null) ||
				leaf.Values.Values.Any(v => v.Kind != CilStackValueKind.Int32 ||
					v.Width != M68kMachineValueWidth.Long || v.PrecoloredRegister is not (null or M68kRegister.D0)) ||
				block.Instructions.Any(i => i.Operation is not (M68kMachineOperation.Argument or
					M68kMachineOperation.Copy or M68kMachineOperation.Constant or M68kMachineOperation.Not or
					M68kMachineOperation.Negate or M68kMachineOperation.Return) ||
					i.MayThrow || i.IsSafepoint || !i.Clobbers.IsEmpty || i.LogicalCall != null ||
					i.MemoryEffect != M68kMachineMemoryEffect.None)) continue;
			leaf.ReservedRegisters = leaf.ReservedRegisters.Add(M68kRegister.D1);
			_d1PreservingLeaves.Add(method.Identity);
		}
		if (_d1PreservingLeaves.Count == 0) return;
		foreach (var caller in functions.Values)
		foreach (var block in caller.Blocks)
		for (int n = 0; n < block.Instructions.Count; n++)
		{
			var op = block.Instructions[n];
			if (op.Operation == M68kMachineOperation.Call && op.SourceInstruction?.OpCode == OpCodes.Call &&
				op.LogicalCall is { DispatchKind: M68kMachineCallDispatchKind.Direct, RequiresNullCheck: false,
					ResolvedTargets: [var target] } && _d1PreservingLeaves.Contains(target) &&
				!op.HasExplicitPlatformBase && op.StackVarargsRegister == null)
				block.Instructions[n] = op with { Clobbers = op.Clobbers.Remove(M68kRegister.D1) };
		}
	}
}
