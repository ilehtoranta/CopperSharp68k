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
	// Without a frame home these stores only define a new SSA name.
	private static M68kMachineInstruction CountValue(M68kMachineInstruction op) =>
		op.Operation == Op.Copy && op.MemoryEffect == M68kMachineMemoryEffect.Write &&
			op.SourceInstruction?.OpCode is { } store &&
			(store.Name?.StartsWith("stloc", StringComparison.Ordinal) == true ||
			 store == OpCodes.Starg || store == OpCodes.Starg_S)
			? op with { MemoryEffect = M68kMachineMemoryEffect.None } : op;

	// When each successful test decreases x without wraparound, all
	// successful iterations precede the first failure. Their count is
	// min(trips, ceil((x - floor) / step)) for x >= floor, zero below.
	// Retain the original input evaluation and any outer guard.
	private static bool FoldGuardedCount(M68kMachineFunction f, MutableStatistics stats)
	{
		if (f.Blocks.Count is not (6 or 8) || f.HasExceptionHandlers || f.ExceptionRegions.Count != 0 ||
			f.HasDynamicStackAllocation || f.LocalHomes.Count != 0 || f.ArgumentHomes.Count != 0 ||
			f.ManagedByrefTypes.Count != 0 || f.SourceMethod?.PreserveScratchRegisters == true ||
			f.Blocks.Any(b => b.IsExceptionEntry || b.ActiveExceptionRegionIds.Count != 0 ||
				b.SuccessorEdges.Any(e => e.Kind != M68kMachineEdgeKind.Normal))) return false;
		var entry = f.Blocks[0];
		var pre = f.Blocks[^6];
		var check = f.Blocks[^5];
		var update = f.Blocks[^4];
		var latch = f.Blocks[^3];
		var head = f.Blocks[^2];
		var exit = f.Blocks[^1];
		bool guarded = pre != entry, strict = false;
		int checkedValue = -1, threshold = -1;
		if (guarded)
		{
			if (!entry.Successors.SequenceEqual([pre.Id, f.Blocks[1].Id]) || f.Blocks[1].Successors.Count != 0 ||
				entry.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
					Uses: [var inputValue, var lower], BranchCondition: null,
					SourceInstruction.OpCode: var guard } ||
				guard != OpCodes.Bge_Un && guard != OpCodes.Bge_Un_S &&
				guard != OpCodes.Bgt_Un && guard != OpCodes.Bgt_Un_S) return false;
			strict = guard == OpCodes.Bgt_Un || guard == OpCodes.Bgt_Un_S;
			checkedValue = inputValue;
			threshold = lower;
		}
		if (entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 ||
			!pre.Successors.SequenceEqual([head.Id]) || !head.Successors.SequenceEqual([check.Id, exit.Id]) ||
			!check.Successors.SequenceEqual([latch.Id, update.Id]) || !update.Successors.SequenceEqual([latch.Id]) ||
			!latch.Successors.SequenceEqual([head.Id]) || exit.Successors.Count != 0 ||
			pre.Instructions.LastOrDefault() is not { Operation: Op.Branch } jump ||
			head.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
				Uses: [var index, var bound], SourceInstruction.OpCode: var comparison,
				BranchCondition: null } condition ||
			comparison != OpCodes.Blt_Un && comparison != OpCodes.Blt_Un_S ||
			check.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
				BranchCondition: null, SourceInstruction.OpCode: var skip } limit ||
			exit.Instructions.LastOrDefault() is not { Operation: Op.Return, Uses: [var result] } ret)
			return false;

		bool zeroTest = skip == OpCodes.Brfalse || skip == OpCodes.Brfalse_S;
		bool inclusive = skip == OpCodes.Blt_Un || skip == OpCodes.Blt_Un_S;
		if (zeroTest ? limit.Uses.Length != 1 :
			limit.Uses.Length != 2 || !inclusive && skip != OpCodes.Ble_Un && skip != OpCodes.Ble_Un_S) return false;
		int remaining = limit.Uses[0];
		int floor = zeroTest ? -1 : limit.Uses[1];
		var aliases = new Dictionary<int, int>();
		var defs = new Dictionary<int, M68kMachineInstruction>();
		foreach (var block in f.Blocks)
		{
			bool keep = block == entry || block == pre || guarded && block == f.Blocks[1];
			foreach (var phi in block.Phis)
				if (phi.Inputs.Count == 1) aliases[phi.Definition] = phi.Inputs.Values.Single();
			foreach (var op in block.Instructions)
			{
				var plain = CountValue(op);
				if (!keep || op == jump)
				{
					if (op.MayThrow || op.IsSafepoint || op.SourceInstruction?.IsVolatile == true ||
						op.ProducesConditionCodes || op.ConsumesConditionCodes || !op.Clobbers.IsEmpty ||
						!op.ExactMemoryAccesses.IsDefaultOrEmpty || op.RequiresLiveCallerFrame ||
						op.TransportsManagedByrefOwner || op.LogicalCall != null ||
						plain.MemoryEffect != M68kMachineMemoryEffect.None) return false;
					if (op == jump || op == ret || op == limit || op == condition ||
						op == block.Instructions[^1] && op.Operation == Op.Branch) continue;
					if (op.Operation is not (Op.Copy or Op.Add or Op.Subtract or Op.Constant) ||
						!IsPlainInteger(f, plain)) return false;
				}
				if (op.Definitions is not [var dest]) continue;
				if (op.Operation == Op.Copy && IsPlainInteger(f, plain) && op.Uses is [var input])
					aliases[dest] = input;
				else defs.Add(dest, op);
			}
		}

		// Follow the back edge through the join on both paths. No
		// assumption about a loop-invariant bound follows from its type.
		int x = Root(remaining), total = Root(result), i = Root(index), n = Root(bound);
		if (Input(n, out int trips, out int carry))
		{
			if (!Unchanged(carry, n)) return false;
		}
		else
		{
			if (!defs.TryGetValue(n, out var boundDefinition) ||
				!entry.Instructions.Contains(boundDefinition) && !pre.Instructions.Contains(boundDefinition)) return false;
			trips = n;
		}
		uint minimum = 0, bottom = 0;
		if (!zeroTest)
		{
			if (!Literal(floor, out bottom) || bottom > 65535 ||
				!defs.TryGetValue(Root(floor), out var constant) ||
				!pre.Instructions.Contains(constant) && !entry.Instructions.Contains(constant)) return false;
			if (inclusive)
			{
				if (bottom == 0) return false;
				bottom--;
			}
		}
		if (!Input(i, out int seed, out int increment) || !Literal(seed, out uint zero) || zero != 0 ||
			!Input(x, out int start, out int fall) ||
			guarded && (Root(start) != Root(checkedValue) || !Literal(threshold, out minimum)) ||
			!Input(total, out int init, out int rise) || !Literal(init, out uint initial) || initial != 0 ||
			!Step(increment, latch, Op.Add, i, throughJoin: true, out uint stride) || stride != 1 ||
			!OnUpdate(fall, Op.Subtract, x, out uint step) || step > bottom + 1 ||
			!OnUpdate(rise, Op.Add, total, out uint scale) ||
			!Integer(start) || !Integer(trips) || !Integer(result) ||
			M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1).Overlaps(f.ReservedRegisters)) return false;

		if (strict && minimum != uint.MaxValue) minimum++;

		int phis = head.Phis.Count + check.Phis.Count + latch.Phis.Count + update.Phis.Count + exit.Phis.Count;
		int before = f.Blocks.Sum(b => b.Instructions.Count);
		int offset = jump.IlOffset;
		bool needsTest = minimum < bottom;
		var select = needsTest ? head : pre;
		pre.Instructions.RemoveAt(pre.Instructions.Count - 1);
		if (needsTest)
		{
			// Retain one unsigned test to prevent underflow. Keep
			// the original condition and the original taken target.
			pre.Instructions.Add(limit with { Uses = [start, Root(floor)] });
			latch.Instructions.Clear();
			latch.Phis.Clear();
			latch.LoopDepth = 0;
			// Materialize the empty result here, so neither the
			// comparison nor the success path keeps a zero live.
			int empty = NewData();
			latch.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, ret.IlOffset, definitions: [empty]),
				M68kMachineConstant.Int32(0)));
			latch.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [empty],
				sourceInstruction: ret.SourceInstruction));
			head.Phis.Clear();
			head.Instructions.Clear();
			head.LoopDepth = 0;
		}
		// Subtract a reduced bias before a logical shift. This avoids
		// overflowing at UInt32.MaxValue and can omit the subtract.
		uint bias = bottom + 1 - step;
		int difference = start;
		if (bias != 0)
		{
			int subtract = Root(floor);
			if (inclusive || bias != bottom)
			{
				subtract = NewData();
				select.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [subtract]),
					M68kMachineConstant.Int32((int)bias)));
			}
			difference = NewData();
			select.Instructions.Add(f.CreateInstruction(Op.Subtract, offset, [start, subtract],
				[difference], sourceInstruction: new CilInstruction(offset, OpCodes.Sub, null, offset)));
		}
		difference = Shift(select, difference, step, OpCodes.Shr_Un);
		select.Instructions.Add(condition with { Uses = [difference, trips] });
		check.Phis.Clear();
		check.Instructions.Clear();
		check.LoopDepth = 0;
		exit.Phis.Clear();
		exit.Instructions.Clear();
		int small = Shift(check, difference, scale, OpCodes.Shl);
		int large = Shift(exit, trips, scale, OpCodes.Shl);
		check.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [small],
			sourceInstruction: ret.SourceInstruction));
		exit.Instructions.Add(ret with { Uses = [large] });
		var remove = new HashSet<int> { update.Id };
		if (!needsTest) remove.UnionWith([head.Id, latch.Id]);
		f.RemoveBlocks(remove);
		foreach (var b in f.Blocks)
		{
			b.Predecessors.Clear();
			b.Successors.Clear();
		}
		if (guarded)
		{
			f.AddEdge(entry, pre);
			f.AddEdge(entry, f.Blocks[1]);
		}
		if (needsTest)
		{
			f.AddEdge(pre, latch);
			f.AddEdge(pre, head);
		}
		f.AddEdge(select, check);
		f.AddEdge(select, exit);
		f.SynchronizeNormalEdges();
		stats.BlocksRemoved += remove.Count;
		if (!needsTest) stats.BranchesFolded++;
		stats.PhisRemoved += phis;
		stats.InstructionsRemoved += before - f.Blocks.Sum(b => b.Instructions.Count);
		return true;

		int NewData() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;

		int Shift(M68kMachineBlock block, int input, uint amount, OpCode shift)
		{
			if (amount == 1) return input;
			int scaled = NewData();
			block.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [input], [scaled],
				sourceInstruction: new CilInstruction(offset, shift, null, offset),
				immediate: System.Numerics.BitOperations.Log2(amount)));
			return scaled;
		}

		int Root(int id)
		{
			for (int k = 0; k < aliases.Count && aliases.TryGetValue(id, out int copy); k++) id = copy;
			return id;
		}

		bool Integer(int id) => f.Values[id] is { Kind: CilStackValueKind.Int32,
			Width: M68kMachineValueWidth.Long, IsGcReference: false, IsSpillTemporary: false };

		bool Literal(int id, out uint value)
		{
			value = 0;
			if (!defs.TryGetValue(Root(id), out var op) || op.Operation != Op.Constant ||
				op.ConstantValue is not { Kind: M68kMachineConstantKind.Int32 } k) return false;
			value = unchecked((uint)k.Bits);
			return true;
		}

		bool Input(int id, out int first, out int back)
		{
			first = back = -1;
			return Integer(id) && head.Phis.Find(p => p.Definition == id) is { } phi &&
				phi.Inputs.TryGetValue(pre.Id, out first) && phi.Inputs.TryGetValue(latch.Id, out back);
		}

		bool Unchanged(int id, int value)
		{
			int root = Root(id);
			return root == value || latch.Phis.Find(p => p.Definition == root) is { } unchanged &&
				unchanged.Inputs.Values.All(v => Root(v) == value);
		}

		bool OnUpdate(int id, Op kind, int value, out uint delta)
		{
			delta = 0;
			int root = Root(id);
			return latch.Phis.Find(p => p.Definition == root) is { } phi &&
				Root(phi.Inputs[check.Id]) == value && Step(phi.Inputs[update.Id], update, kind, value, false, out delta);
		}

		bool Step(int id, M68kMachineBlock block, Op kind, int value, bool throughJoin, out uint delta)
		{
			delta = 0;
			return defs.TryGetValue(Root(id), out var op) && block.Instructions.Contains(op) &&
				op.Operation == kind && op.Uses is [var input, var amount] &&
				(throughJoin ? Unchanged(input, value) : Root(input) == value) &&
				Literal(amount, out delta) && delta is 1 or 2 or 4 or 8;
		}
	}
}
