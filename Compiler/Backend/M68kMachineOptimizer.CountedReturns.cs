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
	// Use a single live count and a single accumulator for both a
	// constant-step loop and the return path of a recursive count.
	private static int EmitCountOffset(M68kMachineFunction f, M68kMachineBlock block, int offset,
		int n, int start, bool subtract, int shift, int adjust, int tail,
		bool zeroSeed = false, int? destination = null)
	{
		// Form seed +/- (n << tail) before shifting n again. This
		// keeps only two data values live for (2^k +/- 1) * 2^j.
		Scale(tail);
		if (zeroSeed && !subtract && adjust < 0)
		{
			// A zero seed permits a single shifted subtraction.
			int baseTerm = n;
			Scale(shift);
			start = n;
			n = baseTerm;
			Accumulate(true, final: true);
			return start;
		}
		if (adjust != 0) Accumulate(subtract != (adjust < 0));
		Scale(shift);
		Accumulate(subtract, final: true);
		return start;

		void Scale(int count)
		{
			if (count == 0) return;
			int scaled = NewData();
			if (count == 1)
				block.Instructions.Add(f.CreateInstruction(Op.Add, offset, [n, n], [scaled],
					sourceInstruction: new CilInstruction(offset, OpCodes.Add, null, offset)));
			else
				block.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [n], [scaled],
					sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset), immediate: count));
			n = scaled;
		}

		void Accumulate(bool minus, bool final = false)
		{
			if (zeroSeed && !minus)
			{
				start = n;
				zeroSeed = false;
				return;
			}
			zeroSeed = false;
			int sum = final && destination.HasValue ? destination.Value : NewData();
			block.Instructions.Add(f.CreateInstruction(minus ? Op.Subtract : Op.Add, offset, [start, n], [sum],
				sourceInstruction: new CilInstruction(offset, minus ? OpCodes.Sub : OpCodes.Add, null, offset)));
			start = sum;
		}

		int NewData() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
	}

	private static bool CanFoldCount(M68kMachineFunction f) =>
		!(f.HasExceptionHandlers || f.ExceptionRegions.Count != 0 ||
			f.HasDynamicStackAllocation || f.LocalHomes.Count != 0 || f.ArgumentHomes.Count != 0 ||
			f.ManagedByrefTypes.Count != 0 || f.SourceMethod?.PreserveScratchRegisters == true ||
			f.Blocks.Any(b => b.IsExceptionEntry || b.ActiveExceptionRegionIds.Count != 0 ||
				b.SuccessorEdges.Any(e => e.Kind != M68kMachineEdgeKind.Normal)));

	private static void ExposeUnusedCounterCopies(M68kMachineFunction function)
	{
		// A folded counter leaves its local initialization behind.
		// No local or argument in these functions has a home. Let
		// dead-code removal discard the now-unused SSA definitions
		// before they can interfere with the two live input registers.
		foreach (var block in function.Blocks)
		for (int i = 0; i < block.Instructions.Count; i++)
		{
			var op = block.Instructions[i];
			var plain = CountValue(op);
			if (op != plain && IsPlainInteger(function, plain)) block.Instructions[i] = plain;
		}
	}

	// Once loop-invariant loads or calls have reached the preheader,
	// a fixed sum may have no observable work left in its loop.
	internal static void FoldFixedSum(M68kMachineFunction function, M68kCpuTarget cpu)
	{
		if (function.Blocks.Count is not (4 or 5)) return;
		var changes = new MutableStatistics();
		if (!FoldCountedReturn(function, changes, fixedSum: true, fixedCpu: cpu)) return;
		ExposeUnusedCounterCopies(function);
		M68kControlFlowAnalysis.ComputeLoopDepths(function);
		CleanAfterModuleRewrite(function);
		if (function.OptimizationStatistics is { } stats)
			function.OptimizationStatistics = stats with
			{
				PhisRemoved = stats.PhisRemoved + changes.PhisRemoved,
				BlocksRemoved = stats.BlocksRemoved + changes.BlocksRemoved,
				BranchesFolded = stats.BranchesFolded + changes.BranchesFolded,
				InstructionsRemoved = stats.InstructionsRemoved + changes.InstructionsRemoved
			};
	}

	// A straight-line loop that overwrites its only live result needs
	// at most the last iteration. For i in [0,n) the final index is
	// n-1. Retain the seed on the empty path, including any result test.
	private static bool FoldCountedReturn(M68kMachineFunction f, MutableStatistics stats,
		bool fixedSum = false, bool fastMultiply = false, M68kCpuTarget? fixedCpu = null)
	{
		// A folded guard can leave the unit increment in a separate
		// latch, even after the conditional edge has disappeared.
		bool split = fixedSum && f.Blocks.Count == 5;
		if (!split && f.Blocks.Count is not (4 or 6) || !CanFoldCount(f) ||
			M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1).Overlaps(f.ReservedRegisters)) return false;
		var entry = f.Blocks[0];
		var body = f.Blocks[1];
		var latch = split ? f.Blocks[2] : body;
		var head = f.Blocks[split ? 3 : 2];
		var exit = f.Blocks[split ? 4 : 3];
		if (entry.Id != f.EntryBlockId || entry.Predecessors.Count != 0 ||
			!entry.Successors.SequenceEqual([head.Id]) || !latch.Successors.SequenceEqual([head.Id]) ||
			split && !body.Successors.SequenceEqual([latch.Id]) ||
			!head.Successors.SequenceEqual([body.Id, exit.Id]) ||
			entry.Instructions.LastOrDefault() is not { Operation: Op.Branch } jump ||
			head.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
				Uses: [var test, var bound], SourceInstruction.OpCode: var branch, BranchCondition: null } condition ||
			branch != OpCodes.Blt_Un && branch != OpCodes.Blt_Un_S &&
			branch != OpCodes.Blt && branch != OpCodes.Blt_S && branch != OpCodes.Bne_Un && branch != OpCodes.Bne_Un_S ||
			exit.Instructions.LastOrDefault() is not { Uses: [var returned], BranchCondition: null } final)
			return false;
		bool select = f.Blocks.Count == 6;
		if (select ? final.Operation != Op.ConditionalBranch ||
			!exit.Successors.SequenceEqual([f.Blocks[5].Id, f.Blocks[4].Id]) :
			final.Operation != Op.Return || exit.Successors.Count != 0) return false;

		var aliases = new Dictionary<int, int>();
		var defs = new Dictionary<int, M68kMachineInstruction>();
		if (!CollectDefinitions()) return false;

		int index = Root(test), n = Root(bound);
		bool signed = branch == OpCodes.Blt || branch == OpCodes.Blt_S;
		bool unequal = branch == OpCodes.Bne_Un || branch == OpCodes.Bne_Un_S;
		if (!Input(index, out int zero, out int next) || Literal(zero) is not int first ||
			first is < 0 or > 8 || unequal && first != 0 || Offset(next) != 1 ||
			!Input(Root(returned), out int seed, out int last) || !Available(seed)) return false;
		int count = 0, trips = -1, factor = -1;
		if (fixedSum)
		{
			if (select || Literal(n) is not int limit || limit <= first || limit - first > 256)
				return false;
			count = limit - first;
		}
		else if (!Invariant(n, out trips))
		{
			// A shrinking unsigned bound is safe for an overwrite.
			// On each taken edge 0 <= i < n, so neither the index
			// increment nor the bound decrement can wrap.
			if (signed || unequal || first != 0 || !Input(n, out trips, out int end) ||
				!Available(trips) || !defs.TryGetValue(Root(end), out var dec) ||
				dec.Operation != Op.Subtract || dec.Uses is not [var a, var one] ||
				Root(a) != n || Literal(one) != 1 || !body.Instructions.Contains(dec) ||
				Literal(last) == null && !Invariant(last, out _)) return false;
		}
		int? constant = Literal(last), increment = Offset(last);
		bool forward = Invariant(last, out int source);
		if (fixedSum && (forward || constant != null || increment != null)) return false;
		int step = 0, shift = 0, adjust = 0, tail = 0, prefix = -1;
		int seriesOffset = 0;
		List<(M68kMachineInstruction Op, int? Left, int? Right)>? terms = null;
		bool subtractPrefix = false;
		bool toggle = false, parity = false, sign = false;
		Op? logical = null;
		int mask = 0;
		if (!forward && constant == null && increment == null && !TryMatchRecurrence()) return false;
		// Avoid expanding a three-term scale plus a long bias past
		// the size of the original loop. For short offsets on later
		// targets, keep the single ADDI selected by the late pass.
		bool nativeSeries = false;
		if (seriesOffset != 0)
		{
			if (fixedCpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060)
			{
				if (prefix < 0 && step > 0 && first == 0 && seriesOffset is >= 9 and <= 127)
					return false;
				if (prefix >= 0)
				{
					nativeSeries = true;
					prefix = -1;
				}
			}
			else if (prefix >= 0 && seriesOffset is < -128 or > 127) return false;
		}
		var ret = final;
		int? empty = Literal(seed);
		if (select)
		{
			// A final Boolean test may select two different literals.
			if (empty == null || constant == null || final.SourceInstruction?.OpCode is not { } op ||
				op != OpCodes.Brfalse_S && op != OpCodes.Brfalse &&
				op != OpCodes.Brtrue_S && op != OpCodes.Brtrue ||
				!Result(f.Blocks[4], out int fall) || !Result(f.Blocks[5], out int taken)) return false;
			if (op == OpCodes.Brtrue_S || op == OpCodes.Brtrue) (fall, taken) = (taken, fall);
			empty = empty == 0 ? taken : fall;
			constant = constant == 0 ? taken : fall;
			ret = f.Blocks[4].Instructions[^1];
		}

		int before = f.Blocks.Sum(b => b.Instructions.Count);
		stats.PhisRemoved += f.Blocks.Sum(b => b.Phis.Count);
		int offset = jump.IlOffset;
		entry.Instructions.RemoveAt(entry.Instructions.Count - 1);
		var dead = new HashSet<int> { head.Id };
		if (split) dead.Add(latch.Id);
		if (select) dead.UnionWith([f.Blocks[4].Id, f.Blocks[5].Id]);
		// Drop the empty guard if the result already equals the seed
		// for n == 0 and the unguarded path is short enough.
		bool unconditional = fixedSum || !signed && first == 0 &&
			(step != 0 && prefix < 0 || increment != null && empty == unchecked(increment.Value - 1)) ||
			!parity && constant != null && constant == empty;
		PrepareInput();
		if (unconditional) dead.UnionWith([body.Id, exit.Id]);
		f.RemoveBlocks(dead);
		if (!unconditional)
		{
			bool compare = signed || first != 0;
			var skip = !compare ? OpCodes.Brfalse : signed ? OpCodes.Ble : OpCodes.Ble_Un;
			entry.Instructions.Add(jump with
			{
				Operation = Op.ConditionalBranch, Uses = compare ? [trips, zero] : [trips],
				SourceInstruction = new CilInstruction(offset, skip, exit.StartIlOffset,
					jump.SourceInstruction?.NextOffset ?? offset + 1)
			});
			body.LoopDepth = 0;
			body.Phis.Clear();
			body.Instructions.Clear();
			exit.Phis.Clear();
			exit.Instructions.Clear();
			int fallback = empty.HasValue ? Number(exit, empty.Value) : seed;
			exit.Instructions.Add(f.CreateInstruction(Op.Return, ret.IlOffset,
				[fallback], sourceInstruction: ret.SourceInstruction));
			f.AddEdge(entry, exit);
			f.AddEdge(entry, body);
		}
		var active = unconditional ? entry : body;
		int output = EmitResult();
		active.Instructions.Add(ret with { Uses = [output] });
		stats.BlocksRemoved += dead.Count;
		stats.InstructionsRemoved += before - f.Blocks.Sum(b => b.Instructions.Count);
		stats.BranchesFolded += (select ? 1 : 0) + (unconditional ? 1 : 0);
		return true;

		// Once this succeeds, all removed instructions are pure, apart
		// from local stores whose values are already represented in SSA.
		bool CollectDefinitions()
		{
			foreach (var b in f.Blocks)
			{
				foreach (var phi in b.Phis)
					if (phi.Inputs.Count == 1) aliases[phi.Definition] = phi.Inputs.Values.Single();
				foreach (var op in b.Instructions)
				{
					var plain = CountValue(op);
					if (b != entry || op == jump)
					{
						if (op.MayThrow || op.IsSafepoint || op.SourceInstruction?.IsVolatile == true ||
							op.ProducesConditionCodes || op.ConsumesConditionCodes || !op.Clobbers.IsEmpty ||
							!op.ExactMemoryAccesses.IsDefaultOrEmpty || op.RequiresLiveCallerFrame ||
							op.TransportsManagedByrefOwner || op.LogicalCall != null ||
							plain.MemoryEffect != M68kMachineMemoryEffect.None) return false;
						if (op == jump || op == condition || op == final || op.Operation == Op.Return ||
							(b == body || b == latch) && op.Operation == Op.Branch && op == b.Instructions[^1]) continue;
						if (!IsPlainInteger(f, plain, allowD0Input: fixedSum && b == body &&
							op.Operation is Op.Add or Op.Subtract)) return false;
					}
					if (op.Definitions is not [var dest]) continue;
					if (op.Operation == Op.Copy && IsPlainInteger(f, plain)) aliases[dest] = op.Uses[0];
					else defs.Add(dest, op);
				}
			}
			return true;
		}

		bool TryMatchRecurrence()
		{
			// A repeated addition depends only on the count. Repeated
			// XOR depends only on its low bit. AND and OR with an
			// invariant mask are idempotent after one iteration.
			if (select || !fixedSum && first != 0 || !defs.TryGetValue(Root(last), out var update) ||
				!body.Instructions.Contains(update) || update.Uses is not [var a, var b] ||
				update.Operation is not (Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or)) return false;
			if (update.Operation != Op.Subtract && Root(b) == Root(returned)) (a, b) = (b, a);
			if (Root(a) != Root(returned)) return false;
			if (fixedSum)
			{
				if (update.Operation is not (Op.Add or Op.Subtract)) return false;
				if (!MatchSeries(b) && !MatchTerm(b)) return false;
				step = update.Operation == Op.Subtract ? -count : count;
				if (step < 0) seriesOffset = -seriesOffset;
			}
			else
			{
				if (Literal(b) is int amount)
				{
					if (amount == 0) return false;
					step = update.Operation == Op.Subtract ? unchecked(-amount) : amount;
				}
				else
				{
					if (!fastMultiply || signed || update.Operation != Op.Add ||
						Literal(seed) != 0 || !Invariant(b, out factor) ||
						f.Values[trips].AllowedRegisters.Overlaps(M68kRegisterSet.Address) ||
						f.Values[factor].AllowedRegisters.Overlaps(M68kRegisterSet.Address)) return false;
					step = 1;
				}
			}
			toggle = update.Operation == Op.Xor;
			if (toggle)
			{
				if (signed) return false;
				if (step == int.MinValue) sign = true;
				else if (Literal(seed) is int initial && initial is >= -128 and <= 127 &&
					(initial ^ step) is >= -128 and <= 127 && step != 1)
				{
					// Select between two MOVEQ literals using the parity of n.
					parity = true;
					toggle = false;
					constant = initial ^ step;
					step = 0;
				}
				else if (step != 1) return false;
			}
			else if (update.Operation is Op.And or Op.Or)
			{
				logical = update.Operation;
				mask = step;
				step = 0;
			}
			else if (step is < -256 or > 256 || Math.Abs(step) != 1 &&
				!M68kTargetCostModel.TryPlanProgressionScale(Math.Abs(step), out shift, out adjust, out tail))
			{
				// Use an additional low term only when the rest of the
				// coefficient has a two-term plan. For runtime bounds
				// retain the empty guard to keep the zero case cheap.
				if (signed && !fixedSum || step is <= 0 or > 256 || Literal(seed) != 0) return false;
				count = step;
				prefix = System.Numerics.BitOperations.TrailingZeroCount((uint)count);
				if (!M68kTargetCostModel.TryPlanProgressionScale((count >> prefix) - 1,
					out shift, out adjust, out tail))
				{
					if (!fixedSum || prefix != 0 || !M68kTargetCostModel.TryPlanProgressionScale(count + 1,
						out shift, out adjust, out tail)) return false;
					subtractPrefix = true;
				}
			}
			return true;
		}

		// Sum the induction term separately. With at most 256 trips
		// and a small nonnegative origin, the triangular number fits
		// in an int. The remaining product wraps at its native width.
		bool MatchSeries(int value)
		{
			if (Literal(seed) != 0 || !defs.TryGetValue(Root(value), out var part) ||
				!body.Instructions.Contains(part) || part.Operation is not (Op.Add or Op.Subtract) ||
				part.Uses is not [var x, var y]) return false;
			if (part.Operation == Op.Add && Root(x) == index) (x, y) = (y, x);
			if (Root(y) != index || !Invariant(x, out int invariant)) return false;
			trips = invariant;
			seriesOffset = count * first + count * (count - 1) / 2;
			if (part.Operation == Op.Subtract) seriesOffset = -seriesOffset;
			return true;
		}

		bool MatchTerm(int b)
		{
			// Move at most two wrapping operations with literal
			// operands. Never copy the input producer (it could
			// be a load) or introduce another live variable.
			while (!Invariant(b, out trips))
			{
				if (Literal(seed) != 0 || terms?.Count == 2 ||
					!defs.TryGetValue(Root(b), out var term) || !body.Instructions.Contains(term) ||
					term.Uses is not [var x, var y] ||
					term.Operation is not (Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or))
					return false;
				int? left = Literal(x), right = Literal(y);
				if (left.HasValue && right.HasValue || left == null && right == null && Root(x) != Root(y))
					return false;
				(terms ??= []).Add((term, left, right));
				b = left.HasValue ? y : x;
			}
			return true;
		}

		void PrepareInput()
		{
			for (int i = (terms?.Count ?? 0) - 1; i >= 0; i--)
			{
				var term = terms![i];
				int x = term.Left is int a ? Number(entry, a) : trips;
				int y = term.Right is int b ? Number(entry, b) : trips;
				trips = NewData();
				entry.Instructions.Add(term.Op with { Uses = [x, y], Definitions = [trips] });
			}
			if (prefix > 0)
			{
				int scaled = NewData();
				entry.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [trips], [scaled],
					sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset), immediate: prefix));
				trips = scaled;
			}
			if (sign)
			{
				// The shift already discards every bit above bit zero.
				int high = NewData();
				entry.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [trips], [high],
					sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset), immediate: 31));
				trips = high;
			}
			else if (parity || toggle)
			{
				int low = NewData();
				entry.Instructions.Add(f.CreateInstruction(Op.And, offset, [trips, Number(entry, 1)], [low],
					sourceInstruction: new CilInstruction(offset, OpCodes.And, null, offset)));
				trips = low;
			}
		}

		int EmitResult()
		{
			int result = source;
			if (toggle)
			{
				result = trips;
				if (empty != 0)
				{
					result = NewData();
					active.Instructions.Add(f.CreateInstruction(Op.Xor, offset, [seed, trips], [result],
						sourceInstruction: new CilInstruction(offset, OpCodes.Xor, null, offset)));
				}
			}
			else if (logical is { } opKind)
			{
				result = NewData();
				var code = opKind == Op.And ? OpCodes.And : OpCodes.Or;
				active.Instructions.Add(f.CreateInstruction(opKind, offset, [seed, Number(active, mask)], [result],
					sourceInstruction: new CilInstruction(offset, code, null, offset)));
			}
			else if (factor >= 0)
			{
				result = NewData();
				active.Instructions.Add(f.CreateInstruction(Op.Multiply, offset, [trips, factor], [result],
					sourceInstruction: new CilInstruction(offset, OpCodes.Mul, null, offset)));
			}
			else if (step != 0)
			{
				if (prefix >= 0)
				{
					if (subtractPrefix)
					{
						int negated = NewData();
						active.Instructions.Add(f.CreateInstruction(Op.Subtract, offset, [seed, trips], [negated],
							sourceInstruction: new CilInstruction(offset, OpCodes.Sub, null, offset)));
						seed = negated;
					}
					else seed = trips;
				}
				if (nativeSeries)
				{
					result = NewData();
					active.Instructions.Add(f.CreateInstruction(Op.Multiply, offset, [trips, Number(active, step)],
						[result], sourceInstruction: new CilInstruction(offset, OpCodes.Mul, null, offset)));
				}
				else result = EmitCountOffset(f, active, offset, trips, seed,
					step < 0, shift, adjust, tail, prefix < 0 && empty == 0);
				if (seriesOffset != 0)
				{
					int adjusted = NewData();
					active.Instructions.Add(f.CreateInstruction(Op.Add, offset, [result, Number(active, seriesOffset)],
						[adjusted], sourceInstruction: new CilInstruction(offset, OpCodes.Add, null, offset)));
					result = adjusted;
				}
			}
			else if (constant is int value) result = Number(active, value);
			else if (increment is int add)
			{
				int delta = unchecked(add - 1);
				result = trips;
				if (delta != 0)
				{
					result = NewData();
					int bias = Number(active, delta);
					active.Instructions.Add(f.CreateInstruction(Op.Add, offset, [trips, bias], [result],
						sourceInstruction: new CilInstruction(offset, OpCodes.Add, null, offset)));
				}
			}
			return result;
		}

		int NewData() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
		int Number(M68kMachineBlock b, int bits)
		{
			int id = NewData();
			b.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [id]),
				M68kMachineConstant.Int32(bits)));
			return id;
		}

		int Root(int id)
		{
			for (int k = 0; k < aliases.Count && aliases.TryGetValue(id, out int copy); k++) id = copy;
			return id;
		}
		int? Literal(int id) => defs.TryGetValue(Root(id), out var op) && op.Operation == Op.Constant &&
			op.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } k ? unchecked((int)k.Bits) : null;

		int? Offset(int id)
		{
			if (Root(id) == index) return 0;
			if (!defs.TryGetValue(Root(id), out var add) || !body.Instructions.Contains(add) && !latch.Instructions.Contains(add) ||
				add.Operation != Op.Add || add.Uses is not [var left, var right]) return null;
			return Root(left) == index ? Literal(right) : Root(right) == index ? Literal(left) : null;
		}

		bool Input(int id, out int first, out int back)
		{
			first = back = -1;
			return head.Phis.Find(p => p.Definition == id) is { } phi &&
				phi.Inputs.TryGetValue(entry.Id, out first) && phi.Inputs.TryGetValue(latch.Id, out back);
		}

		bool Available(int id) => f.Values[id] is { Kind: CilStackValueKind.Int32,
			Width: M68kMachineValueWidth.Long, IsGcReference: false, IsSpillTemporary: false, PrecoloredRegister: var reg } &&
			(reg == null || fixedSum && reg == M68kRegister.D0 && IsCallResult(id)) &&
			entry.Instructions.Exists(op => op.Definitions.Contains(id));

		// The copy immediately following a hoisted call may still
		// require the ABI return register. Consume it in place.
		bool IsCallResult(int id)
		{
			int k = entry.Instructions.FindLastIndex(op => op.Operation == Op.Call);
			return k >= 0 && k + 1 < entry.Instructions.Count &&
				entry.Instructions[k].Definitions is [var physical] &&
				entry.Instructions[k + 1] is { Operation: Op.Copy, Definitions: [var copied], Uses: [var input] } &&
				copied == id && input == physical;
		}

		bool Invariant(int id, out int input)
		{
			int root = Root(id);
			if (!Input(root, out input, out int back)) input = root;
			else if (Root(back) != root) return false;
			return Available(input);
		}

		bool Result(M68kMachineBlock b, out int value)
		{
			value = 0;
			if (b.Successors.Count != 0 ||
				b.Instructions.LastOrDefault() is not { Operation: Op.Return, Uses: [var output] } ||
				Literal(output) is not int k) return false;
			value = k;
			return true;
		}
	}
}
