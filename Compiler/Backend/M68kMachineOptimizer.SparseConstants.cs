/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	private sealed class ConstantFlow
	{
		public readonly HashSet<int> Reachable = [];
		public readonly HashSet<(int From, int To)> Edges = [];
		public readonly Dictionary<int, M68kMachineConstant> Constants = [];
	}

	private static bool PropagateSparseConstants(M68kMachineFunction f, MutableStatistics statistics)
	{
		if (f.HasExceptionHandlers || f.Blocks.Count < 3 ||
			!f.Blocks.Any(b => b.Phis.Any(p => p.Inputs.Count > 1 && Scalar(p.Definition)))) return false;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var users = new Dictionary<int, HashSet<int>>();
		var copies = new Dictionary<int, int>();
		var phis = new HashSet<int>();
		foreach (var b in f.Blocks)
		{
			foreach (var p in b.Phis)
			{
				phis.Add(p.Definition);
				foreach (int input in p.Inputs.Values) Use(input, b.Id);
			}
			foreach (var op in b.Instructions)
			{
				foreach (int input in op.Uses) Use(input, b.Id);
				if (op.Operation == Op.Copy && IsPlainInteger(f, op)) copies[op.Definitions[0]] = op.Uses[0];
			}
		}

		// At most two analyses, regardless of nesting. Keep the two outcomes
		// of a repeated entry test separate until the point of observation.
		int? flag = null;
		if (blocks[f.EntryBlockId].Predecessors.Count == 0 && Test(blocks[f.EntryBlockId]) is { } first &&
			f.Blocks.Any(b => b.Id != f.EntryBlockId && Test(b)?.Value == first.Value)) flag = first.Value;
		var flows = flag.HasValue ? new[] { Solve(false), Solve(true) } : new[] { Solve(null) };
		if (flows.Any(flow => flow.Reachable.Any(id => blocks[id].Successors.Count != 0 &&
			!blocks[id].Successors.Any(s => flow.Edges.Contains((id, s)))))) return false;

		bool changed = false;
		foreach (var b in f.Blocks)
		{
			var live = flows.Where(flow => flow.Reachable.Contains(b.Id)).ToArray();
			if (live.Length == 0) continue;
			for (int n = 0; n < b.Instructions.Count; n++)
			{
				var op = b.Instructions[n];
				if (op.Operation is Op.Constant or Op.Copy || !IsPlainInteger(f, op)) continue;
				if (Known(op.Definitions[0], out var folded))
				{
					b.Instructions[n] = AsConstant(op, folded);
					statistics.ConstantsFolded++;
					changed = true;
				}
			}
			if (Test(b) != null && b.Successors is [var yes, var no] && yes != no)
			{
				bool take = live.Any(flow => flow.Edges.Contains((b.Id, yes)));
				bool skip = live.Any(flow => flow.Edges.Contains((b.Id, no)));
				if (take == skip) continue;
				int target = take ? yes : no;
				RemovePredecessor(blocks[take ? no : yes], b.Id);
				b.Successors.Clear();
				b.Successors.Add(target);
				b.Instructions[^1] = AsBranch(b.Instructions[^1], blocks[target].StartIlOffset);
				statistics.BranchesFolded++;
				changed = true;
			}

			bool Known(int id, out M68kMachineConstant value)
			{
				if (!live[0].Constants.TryGetValue(id, out value)) return false;
				return live.Length == 1 || live[1].Constants.TryGetValue(id, out var other) && other == value;
			}
		}
		if (changed) f.SynchronizeNormalEdges();

		// After folding, a phi may have just one remaining use, in a block
		// reached by only one partition. Replace it with one MOVEQ-sized
		// literal there, allowing both predecessor materializations to die.
		if (flag != null && changed)
		{
			var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
			foreach (var b in f.Blocks)
			{
				var live = flows.Where(flow => flow.Reachable.Contains(b.Id)).ToArray();
				if (live.Length != 1 || b.LoopDepth != 0) continue;
				for (int n = 0; n < b.Instructions.Count; n++)
				{
					var op = b.Instructions[n];
					if (op.Uses.Length != 2 || !IsPlainInteger(f, op)) continue;
					for (int k = 0; k < 2; k++)
					{
						int id = op.Uses[k];
						if (!phis.Contains(id) || counts.GetValueOrDefault(id) != 1 ||
							!live[0].Constants.TryGetValue(id, out var c) || !c.TryGetIntegral(out var bits) ||
							bits is < -128 or > 127) continue;
						var tmp = f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data);
						b.Instructions.Insert(n++, f.CreateInstruction(Op.Constant, op.IlOffset, definitions: [tmp.Id],
							sourceInstruction: ConstantInstruction(c, op.IlOffset), constantValue: c, origin: op.Origin));
						b.Instructions[n] = op with { Uses = op.Uses.SetItem(k, tmp.Id) };
						break;
					}
				}
			}
		}
		if (changed && flag.HasValue)
		{
			RemoveDeadInstructions(f, statistics);
			var entry = blocks[f.EntryBlockId];
			// Materializing a path-specific constant can leave a diamond
			// whose arms no longer produce anything, even for the join.
			if (Test(entry) != null && entry.Successors is [var a, var b] && a != b &&
				EmptyArm(blocks[a]) && EmptyArm(blocks[b]) &&
				blocks[a].Successors[0] == blocks[b].Successors[0] &&
				blocks[blocks[a].Successors[0]].Phis.Count == 0)
			{
				entry.Instructions[^1] = AsBranch(entry.Instructions[^1], blocks[b].StartIlOffset);
				entry.Successors.Remove(a);
				RemovePredecessor(blocks[a], entry.Id);
				f.SynchronizeNormalEdges();
				statistics.BranchesFolded++;
			}
			static bool EmptyArm(M68kMachineBlock arm) => arm.Phis.Count == 0 && arm.Successors.Count == 1 &&
				arm.Instructions is [] or [{ Operation: Op.Branch, MemoryEffect: M68kMachineMemoryEffect.None }];
		}
		return changed;

		bool Scalar(int id) => f.Values[id] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			IsGcReference: false, PrecoloredRegister: null } && !f.ManagedByrefTypes.ContainsKey(id);
		void Use(int id, int block)
		{
			if (!users.TryGetValue(id, out var set)) users[id] = set = [];
			set.Add(block);
		}

		(int Value, bool Nonzero)? Test(M68kMachineBlock b)
		{
			if (b.Successors.Count != 2 || b.Instructions.LastOrDefault() is not
				{ Operation: Op.ConditionalBranch, BranchCondition: null, Uses: [var input], MayThrow: false,
					IsSafepoint: false, MemoryEffect: M68kMachineMemoryEffect.None, LogicalCall: null,
					SourceInstruction.OpCode: var op } branch || !Scalar(input) || !branch.Clobbers.IsEmpty ||
				branch.ConsumesConditionCodes || !branch.ExactMemoryAccesses.IsDefaultOrEmpty) return null;
			if (op == OpCodes.Brtrue || op == OpCodes.Brtrue_S) return (Resolve(copies, input), true);
			if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S) return (Resolve(copies, input), false);
			return null;
		}

		ConstantFlow Solve(bool? nonzero)
		{
			var flow = new ConstantFlow();
			var varying = new HashSet<int>();
			var queued = new HashSet<int>();
			var pending = new Queue<int>();
			Reach(f.EntryBlockId);
			while (pending.TryDequeue(out int id))
			{
				queued.Remove(id);
				var block = blocks[id];
				foreach (var p in block.Phis)
				{
					if (!Scalar(p.Definition)) { Meet(p.Definition, null); continue; }
					foreach (var (from, value) in p.Inputs)
						if (flow.Edges.Contains((from, id))) Transfer(p.Definition, value);
				}
				foreach (var op in block.Instructions)
				{
					if (op.Definitions is not [var dest] || !IsPlainInteger(f, op))
					{
						foreach (int output in op.Definitions) Meet(output, null);
						continue;
					}
					if (op.Operation == Op.Constant) Meet(dest, op.ConstantValue);
					else if (op.Operation == Op.Copy) Transfer(dest, op.Uses[0]);
					else if (op.Uses.Any(varying.Contains)) Meet(dest, null);
					else if (op.Uses.All(flow.Constants.ContainsKey))
						Meet(dest, TryEvaluate(f, op, flow.Constants, out var result) ? result : null);
				}
				if (Test(block) is { } test)
				{
					if (flag == test.Value && nonzero.HasValue)
					{
						Edge(block.Successors[nonzero.Value == test.Nonzero ? 0 : 1]);
						continue;
					}
					if (!varying.Contains(test.Value))
					{
						if (flow.Constants.TryGetValue(test.Value, out var c))
							Edge(block.Successors[(c.Bits != 0) == test.Nonzero ? 0 : 1]);
						continue;
					}
				}
				foreach (int successor in block.Successors) Edge(successor);

				void Edge(int to)
				{
					if (flow.Edges.Add((id, to))) Reach(to);
				}
			}
			return flow;

			void Reach(int id)
			{
				flow.Reachable.Add(id);
				if (queued.Add(id)) pending.Enqueue(id);
			}
			void Transfer(int dest, int source)
			{
				if (varying.Contains(source)) Meet(dest, null);
				else if (flow.Constants.TryGetValue(source, out var c)) Meet(dest, c);
			}
			// Absent is unknown. A conflicting constant permanently raises
			// the value to varying and requeues only its executable users.
			void Meet(int dest, M68kMachineConstant? value)
			{
				if (varying.Contains(dest)) return;
				if (flow.Constants.TryGetValue(dest, out var old))
				{
					if (old == value) return;
					flow.Constants.Remove(dest);
					varying.Add(dest);
				}
				else if (value.HasValue) flow.Constants[dest] = value.Value;
				else varying.Add(dest);
				if (users.TryGetValue(dest, out var consumers))
					foreach (int user in consumers) if (flow.Reachable.Contains(user)) Reach(user);
			}
		}
	}
}
