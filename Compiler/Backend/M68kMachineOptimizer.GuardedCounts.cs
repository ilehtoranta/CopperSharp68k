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
	private static bool FoldGuardedCount(M68kMachineFunction f, MutableStatistics stats, bool fastMultiply)
	{
		if (f.Blocks.Count is not (6 or 8) || !CanFoldCount(f)) return false;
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
		bool equality = skip == OpCodes.Beq || skip == OpCodes.Beq_S;
		bool signedLess = skip == OpCodes.Blt || skip == OpCodes.Blt_S;
		bool signed = signedLess || skip == OpCodes.Ble || skip == OpCodes.Ble_S;
		bool inclusive = signedLess || skip == OpCodes.Blt_Un || skip == OpCodes.Blt_Un_S;
		bool ordinary = zeroTest ? limit.Uses.Length == 1 :
			limit.Uses.Length == 2 && (inclusive || equality || signed ||
				skip == OpCodes.Ble_Un || skip == OpCodes.Ble_Un_S);
		if (!ordinary && (guarded || limit.Uses.Length is not (1 or 2))) return false;
		bool keepUpdates = update.Instructions.Any(op =>
			op.Operation is not (Op.Copy or Op.Add or Op.Subtract or Op.Constant or Op.Branch));
		int remaining = limit.Uses[0];
		int floor = limit.Uses.Length == 1 ? -1 : limit.Uses[1];
		var aliases = new Dictionary<int, int>();
		var defs = new Dictionary<int, M68kMachineInstruction>();
		foreach (var block in f.Blocks)
		{
			bool keep = block == entry || block == pre || guarded && block == f.Blocks[1] ||
				keepUpdates && block == update;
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
					if (op.Operation is not (Op.Copy or Op.Add or Op.Subtract or Op.Constant) &&
						!(block == exit && op.Operation == Op.Xor || block == check && op.Operation == Op.And) ||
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
		bool returnBoth = false, returnIndex = false;
		if (defs.TryGetValue(total, out var combine) && combine.Operation == Op.Xor &&
			exit.Instructions.Contains(combine) && combine.Uses is [var firstTerm, var secondTerm])
		{
			if (Root(secondTerm) == x) total = Root(firstTerm);
			else if (Root(firstTerm) == x) total = Root(secondTerm);
			else if (Root(secondTerm) == i) { total = Root(firstTerm); returnIndex = true; }
			else if (Root(firstTerm) == i) { total = Root(secondTerm); returnIndex = true; }
			else return false;
			returnBoth = !returnIndex;
		}
		bool shrinking = false;
		if (Input(n, out int trips, out int carry))
		{
			if (!Unchanged(carry, n))
			{
				if (!OnUpdate(carry, Op.Subtract, n, out uint shrink) || shrink != 1) return false;
				shrinking = true;
			}
		}
		else
		{
			if (!defs.TryGetValue(n, out var boundDefinition) ||
				!entry.Instructions.Contains(boundDefinition) && !pre.Instructions.Contains(boundDefinition)) return false;
			trips = n;
		}
		int offset = jump.IlOffset;
		if (!Input(i, out int seed, out int increment) || !Literal(seed, out uint zero) || zero != 0 ||
			!Input(total, out int init, out int rise) || !UnchangedOnSkip(rise, total) ||
			!Step(increment, latch, Op.Add, i, throughJoin: true, out uint stride) || stride != 1 ||
			!Integer(trips) || !Integer(result) ||
			M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1).Overlaps(f.ReservedRegisters)) return false;
		// In an unsigned unit-stride loop with a fixed bound the
		// first failed index test is always i == n, even at UINT_MAX.
		if (returnIndex && (guarded || shrinking)) return false;
		if (!guarded && !shrinking && !returnBoth && !returnIndex && FoldIndexPredicate()) return true;
		if (!ordinary) return false;
		uint minimum = 0, bottom = 0;
		if (!zeroTest)
		{
			if (!Literal(floor, out bottom) || bottom > 65535 ||
				!defs.TryGetValue(Root(floor), out var constant) ||
				!pre.Instructions.Contains(constant) && !entry.Instructions.Contains(constant) &&
				!(keepUpdates && check.Instructions.Contains(constant))) return false;
			if (inclusive)
			{
				if (bottom == 0) return false;
				bottom--;
			}
		}
		if (!Input(x, out int start, out int fall) || !Integer(start) ||
			guarded && (Root(start) != Root(checkedValue) || !Literal(threshold, out minimum)) ||
			!Literal(init, out uint initial) || initial != 0 || !UnchangedOnSkip(fall, x)) return false;

		if (keepUpdates || !OnUpdate(fall, Op.Subtract, x, out uint step) || equality && step != 1)
			return !returnIndex && ExitInactiveSuffix();
		bool weighted = !OnUpdate(rise, Op.Add, total, out uint scale);
		if (returnIndex && (weighted || scale != 1 || step != 1)) return false;
		if (weighted)
		{
			if (!fastMultiply || returnBoth ||
				latch.Phis.Find(p => p.Definition == Root(rise)) is not { } joined ||
				Root(joined.Inputs[check.Id]) != total ||
				!defs.TryGetValue(Root(joined.Inputs[update.Id]), out var add) ||
				!update.Instructions.Contains(add) || add.Operation != Op.Add ||
				add.Uses is not [var a0, var a1] || Root(a0) != total || Root(a1) != i) return ExitInactiveSuffix();
			scale = 1;
		}

		if (strict && minimum != uint.MaxValue) minimum++;

		int phis = head.Phis.Count + check.Phis.Count + latch.Phis.Count + update.Phis.Count + exit.Phis.Count;
		int before = f.Blocks.Sum(b => b.Instructions.Count);
		// With a unit stride, x != floor succeeds for exactly
		// (x - floor) mod 2^32 iterations, including wraparound.
		// For signed comparisons, retain the original signed guard.
		// Subtraction preserves the low bits for power-of-two strides.
		// If no member of the residue class is <= bottom, every
		// iteration succeeds, including those after wraparound.
		bool wraps = step > bottom + 1;
		if (wraps && (signed || shrinking || returnBoth || weighted)) return false;
		// If x is between the reduced bias and the floor, the shift
		// already yields zero. Only subtraction below the bias wraps.
		bool needsTest = signed || !equality && !wraps && minimum < bottom + 1 - step;
		if (returnBoth && (needsTest || step != 1 || scale != 1)) return false;
		var select = needsTest || wraps ? head : pre;
		pre.Instructions.RemoveAt(pre.Instructions.Count - 1);
		if (wraps)
		{
			int mask = NewData();
			pre.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [mask]),
				M68kMachineConstant.Int32((int)step - 1)));
			int residue = Binary(pre, Op.And, OpCodes.And, start, mask);
			pre.Instructions.Add(limit with { Uses = zeroTest ? [residue] : [residue, Root(floor)] });
		}
		if (needsTest)
		{
			// Retain one test to prevent underflow. Keep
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
			latch.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [returnIndex ? trips : empty],
				sourceInstruction: ret.SourceInstruction));
		}
		if (needsTest || wraps)
		{
			head.Phis.Clear();
			head.Instructions.Clear();
			head.LoopDepth = 0;
		}
		// Subtract a reduced bias before a logical shift. This avoids
		// overflowing at UInt32.MaxValue and can omit the subtract.
		uint bias = wraps ? 0 : bottom + 1 - step;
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
		// When each update also decrements the bound, the successful
		// prefix cannot exceed ceil(n/2). No taken iteration can
		// underflow the bound, since the nonnegative index is smaller.
		if (shrinking)
		{
			int half = Shift(select, trips, 2, OpCodes.Shr_Un);
			trips = Binary(select, Op.Subtract, OpCodes.Sub, trips, half);
		}
		select.Instructions.Add(condition with { Uses = [difference, trips] });
		check.Phis.Clear();
		check.Instructions.Clear();
		check.LoopDepth = 0;
		exit.Phis.Clear();
		exit.Instructions.Clear();
		int small = Shift(check, difference, scale, OpCodes.Shl);
		int large = Shift(exit, trips, scale, OpCodes.Shl);
		if (returnIndex)
		{
			// All successes leave count == n, so count XOR i is zero.
			small = Binary(check, Op.Xor, OpCodes.Xor, difference, trips);
			large = NewData();
			exit.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [large]),
				M68kMachineConstant.Int32(0)));
		}
		if (returnBoth)
		{
			// When the input is exhausted the remaining value is
			// exactly the floor. Otherwise it is floor + (x-floor-n).
			int floorValue = Root(floor);
			if (zeroTest || inclusive)
			{
				floorValue = NewData();
				select.Instructions.Insert(select.Instructions.Count - 1, AsConstant(
					f.CreateInstruction(Op.Constant, offset, definitions: [floorValue]),
					M68kMachineConstant.Int32((int)bottom)));
			}
			int rest = Binary(exit, Op.Subtract, OpCodes.Sub, difference, trips);
			if (bottom != 0)
			{
				rest = Binary(exit, Op.Add, OpCodes.Add, rest, floorValue);
				small = Binary(check, Op.Xor, OpCodes.Xor, difference, floorValue);
			}
			large = Binary(exit, Op.Xor, OpCodes.Xor, rest, trips);
		}
		if (weighted)
		{
			// Sum 0..k-1 as floor(k/2) * ((k-1) | 1). Halve
			// before multiplication to preserve result bit 31.
			check.Instructions.Add(f.CreateInstruction(Op.Branch, offset,
				sourceInstruction: new CilInstruction(offset, OpCodes.Br, exit.StartIlOffset, offset + 1)));
			int k = NewData(), one = NewData();
			exit.Phis.Add(new M68kMachinePhi(k, new Dictionary<int, int>
				{ [select.Id] = trips, [check.Id] = difference }));
			exit.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [one]),
				M68kMachineConstant.Int32(1)));
			int half = Shift(exit, k, 2, OpCodes.Shr_Un);
			int previous = Binary(exit, Op.Subtract, OpCodes.Sub, k, one);
			int odd = Binary(exit, Op.Or, OpCodes.Or, previous, one);
			large = Binary(exit, Op.Multiply, OpCodes.Mul, half, odd);
		}
		else check.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [small],
			sourceInstruction: ret.SourceInstruction));
		exit.Instructions.Add(ret with { Uses = [large] });
		var remove = new HashSet<int> { update.Id };
		if (!needsTest) remove.Add(latch.Id);
		if (select == pre) remove.Add(head.Id);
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
		if (wraps)
		{
			f.AddEdge(pre, head);
			f.AddEdge(pre, exit);
		}
		f.AddEdge(select, check);
		f.AddEdge(select, exit);
		if (weighted) f.AddEdge(check, exit);
		f.SynchronizeNormalEdges();
		stats.BlocksRemoved += remove.Count;
		if (select == pre) stats.BranchesFolded++;
		stats.PhisRemoved += phis - (weighted ? 1 : 0);
		stats.InstructionsRemoved += before - f.Blocks.Sum(b => b.Instructions.Count);
		return true;

		int NewData() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;

		int Binary(M68kMachineBlock block, Op operation, OpCode code, int left, int right)
		{
			int id = NewData();
			block.Instructions.Add(f.CreateInstruction(operation, offset, [left, right], [id],
				sourceInstruction: new CilInstruction(offset, code, null, offset)));
			return id;
		}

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

		bool UnchangedOnSkip(int id, int value) =>
			latch.Phis.Find(p => p.Definition == Root(id)) is { } phi &&
			Root(phi.Inputs[check.Id]) == value;

		// In the unsigned interval [0,n), a constant overwrite needs
		// only the first matching index. For a count, partition the
		// interval into a prefix, a suffix, or residues modulo 2^k.
		bool FoldIndexPredicate()
		{
			if (latch.Phis.Find(p => p.Definition == Root(rise)) is not { } joined ||
				!joined.Inputs.TryGetValue(update.Id, out int hit)) return false;
			bool count = OnUpdate(rise, Op.Add, total, out uint multiplier);
			if (count && (!Literal(init, out uint original) || original != 0)) return false;
			bool immediate = Literal(hit, out uint written);
			bool lastIndex = Root(hit) == i;
			if (!keepUpdates && !count && !lastIndex && !immediate && !Invariant(hit, out hit)) return false;
			if (!Literal(init, out uint empty) && !Available(init)) return false;
			bool equal = skip == OpCodes.Bne_Un || skip == OpCodes.Bne_Un_S ||
				skip == OpCodes.Brtrue || skip == OpCodes.Brtrue_S;
			bool different = zeroTest || equality;
			bool lower = skip == OpCodes.Bge_Un || skip == OpCodes.Bge_Un_S;
			bool atMost = skip == OpCodes.Bgt_Un || skip == OpCodes.Bgt_Un_S;
			if (signed || !ordinary && !equal && !lower && !atMost) return false;
			uint mask = uint.MaxValue;
			int dynamicMask = -1;
			if (x != i)
			{
				if (!equal && !different || !defs.TryGetValue(x, out var andOp) ||
					andOp.Operation != Op.And || andOp.Uses is not [var bits, var m]) return false;
				if (Root(m) == i) (bits, m) = (m, bits);
				if (Root(bits) != i) return false;
				if (!Literal(m, out mask))
				{
					if (!zeroTest || count || keepUpdates || lastIndex || !Invariant(m, out dynamicMask)) return false;
					mask = uint.MaxValue;
				}
				else if (mask == 0) return false;
			}
			int variable = -1;
			uint k = 0;
			if (limit.Uses.Length == 2 && !Literal(floor, out k) &&
				(mask != uint.MaxValue || !equal || !Invariant(floor, out variable))) return false;
			if ((k & ~mask) != 0) return false;
			if (keepUpdates)
				return mask == 1 && (equal || different) && VisitAlternatingMatches(equal == (k == 0));
			bool prefix = lower || atMost;
			bool suffix = !equal && !different && !prefix;
			if (atMost || suffix && !inclusive)
			{
				if (k == uint.MaxValue) return false;
				k++;
			}
			if (prefix && k == 0) return false;
			// The last index of a complete residue class is the
			// greatest k + m * period below n. Non-contiguous masks
			// need a different rounding operation.
			bool lastResidue = lastIndex && mask != uint.MaxValue && (equal || different && mask == 1);
			if (lastResidue && (mask & (mask + 1)) != 0) return false;
			// A full-width literal for the exceptional result would
			// make the two return paths larger than a short loop.
			if (lastIndex && mask == uint.MaxValue && (prefix || different && k != 0) &&
				unchecked((int)(k - 1)) is < -128 or > 127) return false;
			bool refine = lastIndex && (prefix || different && !lastResidue &&
				(mask != uint.MaxValue || k != 0) && (mask != 0x80000000u || k != 0));
			// A count over [0,1) is a single conditional overwrite.
			if (count && prefix && k == 1)
			{
				written = multiplier;
				immediate = true;
				count = false;
			}
			uint first = prefix ? 0 : different ? k == 0 ? mask & unchecked(0u - mask) : 0 : k;
			bool residues = mask != uint.MaxValue;
			bool even = false;
			uint period = 1;
			if (count && residues)
			{
				if ((mask & (mask + 1)) != 0) return false;
				period = mask + 1;
				if (mask == 1) even = first == 0;
				else if (!equal) return false;
			}
			bool direct = count && (mask == 1 || residues && k == mask);
			if (!direct && count && multiplier != 1) return false;
			bool except = count && different && !residues;
			uint compare = count && (prefix || except) ? k : first;

			int oldCount = f.Blocks.Sum(b => b.Instructions.Count);
			stats.PhisRemoved += f.Blocks.Sum(b => b.Phis.Count);
			entry.Instructions.RemoveAt(entry.Instructions.Count - 1);
			// The capped prefix was already cheap on empty input.
			// Branch on n before materializing the cap, and return n
			// unchanged both at zero and throughout the short range.
			bool quickEmpty = count && prefix || dynamicMask >= 0;
			var remove = new HashSet<int> { head.Id, latch.Id };
			if (refine) remove.Remove(latch.Id);
			else if (!quickEmpty) remove.Add(update.Id);
			if (direct) remove.UnionWith([check.Id, exit.Id]);
			f.RemoveBlocks(remove);
			var active = direct ? entry : quickEmpty ? update : check;
			int boundary = variable;
			if (!direct)
			{
				var testBlock = entry;
				active.LoopDepth = 0;
				active.Instructions.Clear();
				active.Phis.Clear();
				if (quickEmpty)
				{
					int guardValue = dynamicMask >= 0 ? dynamicMask : trips;
					entry.Instructions.Add(f.CreateInstruction(Op.ConditionalBranch, offset, [guardValue],
						sourceInstruction: new CilInstruction(offset, OpCodes.Brfalse, exit.StartIlOffset, offset + 1)));
					f.AddEdge(entry, exit);
					f.AddEdge(entry, check);
					check.LoopDepth = 0;
					check.Instructions.Clear();
					check.Phis.Clear();
					check.Successors.Clear();
					update.Predecessors.Clear();
					testBlock = check;
				}
				if (dynamicMask >= 0)
				{
					// The first index intersecting a nonzero mask is
					// its low set bit. A zero mask took the guard above.
					int negative = Binary(testBlock, Op.Subtract, OpCodes.Sub, Number(testBlock, 0), dynamicMask);
					boundary = Binary(testBlock, Op.And, OpCodes.And, dynamicMask, negative);
				}
				bool zeroLimit = compare == 0 && boundary < 0;
				if (!zeroLimit && boundary < 0) boundary = Number(testBlock, compare);
				testBlock.Instructions.Add(jump with
				{
					Operation = Op.ConditionalBranch, Uses = zeroLimit ? [trips] : [trips, boundary],
					SourceInstruction = new CilInstruction(offset, zeroLimit ? OpCodes.Brfalse : OpCodes.Ble_Un,
						exit.StartIlOffset, jump.SourceInstruction?.NextOffset ?? offset + 1)
				});
				exit.Instructions.Clear();
				exit.Phis.Clear();
				int fallback = count && (prefix || except) ? trips :
					Literal(init, out _) ? Number(exit, empty) : init;
				exit.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [fallback],
					sourceInstruction: ret.SourceInstruction));
				f.AddEdge(testBlock, exit);
				f.AddEdge(testBlock, active);
				f.SynchronizeNormalEdges();
			}
			int value;
			if (lastIndex) value = LastIndex();
			else if (!count) value = immediate ? Number(active, written) : hit;
			else if (direct)
			{
				value = Shift(active, trips, period, OpCodes.Shr_Un);
				if (even) value = Binary(active, Op.Subtract, OpCodes.Sub, trips, value);
				value = Shift(active, value, multiplier, OpCodes.Shl);
			}
			else if (prefix) value = boundary;
			else if (suffix || except)
			{
				int delta = except ? Number(active, 1) : boundary;
				value = delta < 0 ? trips : Binary(active, Op.Subtract, OpCodes.Sub, trips, delta);
			}
			else if (!residues) value = Number(active, 1);
			else
			{
				// Subtract only on n > k, before the shift. Adding
				// the usual rounding bias to n can overflow.
				int rest = Binary(active, Op.Subtract, OpCodes.Sub, trips, Number(active, k + 1));
				int groups = Shift(active, rest, period, OpCodes.Shr_Un);
				value = Binary(active, Op.Add, OpCodes.Add, groups, Number(active, 1));
			}
			active.Instructions.Add(ret with { Uses = [value] });
			stats.BlocksRemoved += remove.Count;
			stats.BranchesFolded += direct ? 2 : quickEmpty || refine ? 0 : 1;
			stats.InstructionsRemoved += oldCount - f.Blocks.Sum(b => b.Instructions.Count);
			return true;

			int LastIndex()
			{
				if (lastResidue)
				{
					if (first == mask)
					{
						int rounded = Binary(active, Op.And, OpCodes.And, trips, Number(active, ~mask));
						return Binary(active, Op.Subtract, OpCodes.Sub, rounded, Number(active, 1));
					}
					int delta = Binary(active, Op.Subtract, OpCodes.Sub, trips, Number(active, first + 1));
					int baseIndex = Binary(active, Op.And, OpCodes.And, delta, Number(active, ~mask));
					return first == 0 ? baseIndex : Binary(active, Op.Add, OpCodes.Add, baseIndex, Number(active, first));
				}
				if (equal) return boundary >= 0 ? boundary : Number(active, 0);
				int last = Binary(active, Op.Subtract, OpCodes.Sub, trips, Number(active, 1));
				if (!refine) return last;

				// For a prefix, cap the last index. For a failed != test,
				// step back across exactly the trailing run with the
				// same masked bits. The initial test proved a match.
				int test = mask == uint.MaxValue ? last :
					Binary(active, Op.And, OpCodes.And, last, Number(active, mask));
				active.Instructions.Add(f.CreateInstruction(Op.ConditionalBranch, offset,
					k == 0 ? [test] : [test, Number(active, k)],
					sourceInstruction: new CilInstruction(offset, prefix ? OpCodes.Blt_Un :
						k == 0 ? OpCodes.Brtrue : OpCodes.Bne_Un, latch.StartIlOffset, offset + 1)));
				foreach (var arm in new[] { update, latch })
				{
					arm.LoopDepth = 0;
					arm.Instructions.Clear();
					arm.Phis.Clear();
				}
				update.Successors.Remove(latch.Id);
				latch.Predecessors.Remove(update.Id);
				latch.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset, [last],
					sourceInstruction: ret.SourceInstruction));
				active = update;
				f.SynchronizeNormalEdges();
				if (prefix || mask == uint.MaxValue) return Number(active, k - 1);
				uint lowBit = mask & unchecked(0u - mask);
				int start = lowBit == 1 ? last : Binary(active, Op.And, OpCodes.And, last,
					Number(active, unchecked(0u - lowBit)));
				return Binary(active, Op.Subtract, OpCodes.Sub, start, Number(active, 1));
			}

			int Number(M68kMachineBlock block, uint bits)
			{
				int id = NewData();
				block.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [id]),
					M68kMachineConstant.Int32(unchecked((int)bits))));
				return id;
			}

			// A repeated sample can change on each call. If its whole
			// argument sequence is local, keep the original calls in
			// order and run the loop once per hit instead of once per
			// candidate. The skipped path only advances the private index.
			bool VisitAlternatingMatches(bool evenIndex)
			{
				if (count || !defs.TryGetValue(Root(hit), out var sample) || sample.Operation != Op.Call ||
					!update.Instructions.Contains(sample) || sample.Definitions.Length != 1 ||
					latch.Phis.Any(p => !p.Inputs.ContainsKey(update.Id)) ||
					head.Phis.Any(p => p.Definition != i && p.Definition != total &&
						!Unchanged(p.Inputs[latch.Id], p.Definition))) return false;
				var local = new HashSet<int>();
				foreach (var op in update.Instructions)
				{
					if (op != sample && op.Operation is not (Op.Copy or Op.Constant or Op.Branch) ||
						op.Uses.Any(u => !local.Contains(u)) ||
						// The logical call can still name the original constant
						// offset of a lowered fixed read. Only a value with a
						// surviving definition could refer back to the loop.
						op.LogicalCall?.ArgumentValueIds.Any(u => !local.Contains(u) &&
							f.Blocks.Any(b => b.Phis.Exists(p => p.Definition == u) ||
								b.Instructions.Exists(t => t.Definitions.Contains(u)))) == true) return false;
					local.UnionWith(op.Definitions);
				}

				entry.Instructions.RemoveAt(entry.Instructions.Count - 1);
				int hits = Shift(entry, trips, 2, OpCodes.Shr_Un);
				if (evenIndex) hits = Binary(entry, Op.Subtract, OpCodes.Sub, trips, hits);
				entry.Instructions.Add(jump);
				head.Instructions[^1] = condition with { Uses = [index, hits] };
				check.Instructions.RemoveAt(check.Instructions.Count - 1);
				check.Successors.Remove(latch.Id);
				latch.Predecessors.Remove(check.Id);
				for (int j = 0; j < latch.Phis.Count; j++)
				{
					var phi = latch.Phis[j];
					latch.Phis[j] = phi with
					{
						Inputs = new Dictionary<int, int> { [update.Id] = phi.Inputs[update.Id] }
					};
				}
				// Expose one unconditional body to fixed-read inlining
				// and to the remaining-length countdown matcher.
				FallThrough(check, update);
				FallThrough(update, latch);
				f.SynchronizeNormalEdges();
				SimplifyCopiesAndPhis(f, stats, simplifyCopies: false);
				while (MergeLinearBlock(f, stats)) f.SynchronizeNormalEdges();
				stats.BranchesFolded++;
				return true;

				void FallThrough(M68kMachineBlock from, M68kMachineBlock to)
				{
					if (from.Instructions.LastOrDefault()?.Operation != Op.Branch)
						from.Instructions.Add(f.CreateInstruction(Op.Branch, offset, sourceInstruction:
							new CilInstruction(offset, OpCodes.Br, to.StartIlOffset, offset + 1)));
				}
			}

			bool Available(int id) => Integer(id) && f.Values[id].PrecoloredRegister == null &&
				entry.Instructions.Exists(op => op.Definitions.Contains(id));

			bool Invariant(int id, out int source)
			{
				int root = Root(id);
				if (!Input(root, out source, out int back)) source = root;
				else if (!Unchanged(back, root)) return false;
				return Available(source);
			}
		}

		// The skipped edge preserves the predicate, the bound and
		// every returned value. Only i advances. Once skipped, the
		// rest of the unsigned i < n loop cannot reach the update.
		// Keep any calls, read order and arithmetic on the taken path.
		bool ExitInactiveSuffix()
		{
			if (exit.Phis.Any(p => !p.Inputs.ContainsKey(head.Id)) ||
				latch.Phis.Any(p => !p.Inputs.ContainsKey(update.Id))) return false;
			// Only successful iterations now advance i. A unit success
			// counter starting at zero is exactly the same value.
			if (!returnBoth && OnUpdate(rise, Op.Add, total, out uint by) && by == 1)
				exit.Instructions[^1] = ret with { Uses = [i] };
			check.Successors[0] = exit.Id;
			latch.Predecessors.Remove(check.Id);
			for (int j = 0; j < latch.Phis.Count; j++)
			{
				var phi = latch.Phis[j];
				latch.Phis[j] = phi with
				{
					Inputs = new Dictionary<int, int> { [update.Id] = phi.Inputs[update.Id] }
				};
			}
			for (int j = 0; j < exit.Phis.Count; j++)
			{
				var phi = exit.Phis[j];
				exit.Phis[j] = phi with
				{
					Inputs = new Dictionary<int, int>(phi.Inputs) { [check.Id] = phi.Inputs[head.Id] }
				};
			}
			check.Instructions[^1] = limit with
			{
				SourceInstruction = new CilInstruction(limit.IlOffset, skip, exit.StartIlOffset,
					limit.SourceInstruction!.NextOffset)
			};
			f.SynchronizeNormalEdges();
			SimplifyCopiesAndPhis(f, stats, simplifyCopies: false);
			return true;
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
