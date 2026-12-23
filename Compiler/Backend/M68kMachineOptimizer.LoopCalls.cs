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
	// Move the entire D0 argument/call/result sequence. A guarded do-loop
	// needs a separate entry edge so the zero-trip path never calls the helper.
	internal static bool HoistPureCalls(M68kMachineFunction f, IReadOnlySet<CilMethodIdentity> pure)
	{
		if (pure.Count == 0 || f.HasExceptionHandlers || f.HasDynamicStackAllocation ||
			f.Blocks.Count < 3 || f.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair)) return false;
		foreach (var body in f.Blocks)
		{
			if (body.LoopDepth != 1 || body.Instructions.Count(i => i.Operation == Op.Call) != 1) continue;
			var code = body.Instructions;
			int n = code.FindIndex(i => i.Operation == Op.Call);
			var call = code[n];
			if (n < 1 || n + 1 >= code.Count || DirectTarget(call) is not { } target || !pure.Contains(target) ||
				call.LogicalCall is not { ArgumentValueIds: [var arg], ResultValueIds: [var result] } logical ||
				call.Uses is not [var staged] || call.Definitions is not [var raw] ||
				f.Values[staged].PrecoloredRegister != M68kRegister.D0 || f.Values[raw].PrecoloredRegister != M68kRegister.D0 ||
				code[n - 1] is not { Operation: Op.Copy, Uses: [var source], Definitions: [var input] } setup ||
				source != arg || input != staged ||
				code[n + 1] is not { Operation: Op.Copy, Uses: [var output], Definitions: [var dest] } finish ||
				output != raw || dest != result || f.Values[result].PrecoloredRegister != null ||
				code.Take(n - 1).Any(i => i.Operation is not (Op.Copy or Op.Constant) || i.MayThrow ||
					i.IsSafepoint || i.MemoryEffect != M68kMachineMemoryEffect.None)) continue;

			bool guarded = body.Successors.Contains(body.Id);
			var head = guarded ? body : body.Predecessors is [var h] ? f.Blocks.Single(b => b.Id == h) : null;
			if (head == null || head.Id == f.EntryBlockId || head.Predecessors.Count != 2 ||
				!head.Predecessors.Contains(body.Id) || head.Successors.Count != 2 ||
				!head.Successors.Contains(body.Id) || !guarded && body.Successors.Count != 1) continue;
			var pre = f.Blocks.Single(b => b.Id == head.Predecessors.First(p => p != body.Id));
			if (pre.LoopDepth != 0 || pre.Instructions.Count == 0) continue;
			var aliases = new Dictionary<int, int>();
			foreach (var b in new[] { pre, head, body }.Distinct())
			{
				foreach (var phi in b.Phis)
					if (phi.Inputs.Count == 1) aliases[phi.Definition] = phi.Inputs.Values.Single();
				foreach (var i in b.Instructions)
					if (i is { Operation: Op.Copy, Definitions: [var d], Uses: [var u] } &&
						f.Values[u].Kind == CilStackValueKind.Int32 && f.Values[d].Kind == CilStackValueKind.Int32 &&
						f.Values[u].Width == f.Values[d].Width) aliases[d] = u;
			}
			int Root(int id) => Resolve(aliases, id);
			var invariant = head.Phis.Find(p => p.Definition == Root(arg));
			if (invariant == null || Root(invariant.Inputs[body.Id]) != invariant.Definition ||
				!invariant.Inputs.TryGetValue(pre.Id, out int incoming) ||
				f.Values[incoming] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
					PrecoloredRegister: null }) continue;

			if (guarded)
			{
				if (pre.Successors.Count != 2 || pre.Instructions[^1].Operation != Op.ConditionalBranch) continue;
			}
			else
			{
				// For a top-tested loop require a proven positive first trip.
				if (pre.Successors.Count != 1 || pre.Instructions[^1].Operation != Op.Branch ||
					head.Successors[0] != body.Id || head.Instructions[^1] is not
						{ Operation: Op.ConditionalBranch, Uses: [var index, var limit], BranchCondition: null,
							SourceInstruction.OpCode: var test } ||
					test != OpCodes.Blt_Un && test != OpCodes.Blt_Un_S ||
					head.Instructions.SkipLast(1).Any(i => i.Operation is not (Op.Copy or Op.Constant) ||
						i.IsSafepoint || i.MayThrow || i.MemoryEffect != M68kMachineMemoryEffect.None)) continue;
				var counter = head.Phis.Find(p => p.Definition == Root(index));
				if (counter == null || !pre.Instructions.Any(i => i.Operation == Op.Constant &&
					i.Definitions.Contains(Root(counter.Inputs[pre.Id])) && i.ConstantValue?.Bits == 0) ||
					!head.Instructions.Any(i => i.Operation == Op.Constant && i.Definitions.Contains(Root(limit)) &&
						i.ConstantValue is { Kind: M68kMachineConstantKind.Int32, Bits: > 0 })) continue;
			}

			// A single arithmetic consumer can read the helper result
			// directly from D0 throughout a loop with no competing D0 use.
			if (!code.Any(i => i.Operation is Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or &&
					i.Uses.Contains(result)) ||
				M68kConditionFlowOptimizer.BuildUseCounts(f).GetValueOrDefault(result) != 1 ||
				new[] { body, head }.Distinct().SelectMany(b => b.Instructions).Any(i =>
					i != setup && i != call && i != finish &&
					(!i.Clobbers.IsEmpty || i.IsSafepoint || i.LogicalCall != null ||
						i.Uses.Concat(i.Definitions).Any(v => f.Values[v].PrecoloredRegister != null)))) continue;
			f.Values[result] = f.Values[result] with
			{
				AllowedRegisters = M68kRegisterSet.From(M68kRegister.D0), PrecoloredRegister = M68kRegister.D0
			};
			var insert = guarded ? SplitEntry(f, pre, head) : pre;
			code.RemoveRange(n - 1, 3);
			int position = insert.Instructions.Count - 1;
			// Leave counter initialization adjacent to the test for DBRA
			// selection. Cross only independent integer constant assignments.
			while (!guarded && position >= 2 &&
				insert.Instructions[position - 1] is { Operation: Op.Copy, Uses: [var literal],
					Definitions: [var variable], IsSafepoint: false, MayThrow: false } &&
				insert.Instructions[position - 2] is { Operation: Op.Constant, Definitions: [var constant] } &&
				constant == literal && variable != incoming && constant != incoming &&
				f.Values[variable].PrecoloredRegister == null && f.Values[constant].PrecoloredRegister == null)
				position -= 2;
			insert.Instructions.InsertRange(position, [
				setup with { Uses = [incoming] },
				call with { LogicalCall = logical with { ArgumentValueIds = [incoming] } },
				finish]);
			return true;
		}
		return false;
	}

	private static M68kMachineBlock SplitEntry(M68kMachineFunction f, M68kMachineBlock pre, M68kMachineBlock head)
	{
		var edge = new M68kMachineBlock(f.Blocks.Max(b => b.Id) + 1, head.StartIlOffset);
		edge.Instructions.Add(f.CreateInstruction(Op.Branch, head.StartIlOffset));
		f.Blocks.Insert(f.Blocks.IndexOf(head), edge);
		pre.Successors[pre.Successors.IndexOf(head.Id)] = edge.Id;
		head.Predecessors[head.Predecessors.IndexOf(pre.Id)] = edge.Id;
		edge.Predecessors.Add(pre.Id);
		edge.Successors.Add(head.Id);
		for (int i = 0; i < head.Phis.Count; i++)
		{
			var phi = head.Phis[i];
			var inputs = new Dictionary<int, int>(phi.Inputs);
			inputs[edge.Id] = inputs[pre.Id];
			inputs.Remove(pre.Id);
			head.Phis[i] = phi with { Inputs = inputs };
		}
		f.SynchronizeNormalEdges();
		return edge;
	}
}
