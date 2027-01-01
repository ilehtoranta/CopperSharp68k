/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kIntegerRangeAnalysis
{
	private readonly Dictionary<int, (int Index, int Limit)> _unitStrideGuards = new();
	private readonly Dictionary<int, int> _invariantInputs = new();

	// Follow only bit-preserving transfers. In particular a constrained index
	// copy is still the original index until the emitter scales it in place.
	private int Origin(int id)
	{
		for (int depth = 0; depth < 32; depth++)
		{
			int input;
			if (_phis.TryGetValue(id, out var phi) && phi.Inputs.Count == 1)
				input = phi.Inputs.Values.Single();
			else if (_definitions.TryGetValue(id, out var op) && op.Uses is [var source] &&
				(op.Operation == M68kMachineOperation.Copy ||
				 op.Operation == M68kMachineOperation.Convert &&
				 (op.SourceInstruction?.OpCode == OpCodes.Conv_I4 || op.SourceInstruction?.OpCode == OpCodes.Conv_U4)))
				input = source;
			else break;
			if (_function.Values[id].Kind != _function.Values[input].Kind ||
				_function.Values[id].Width != _function.Values[input].Width) break;
			id = input;
		}
		return id;
	}

	private bool Literal(int id, out int value)
	{
		value = 0;
		if (_function.Values[id].Kind != CilStackValueKind.Int32 ||
			!_definitions.TryGetValue(Origin(id), out var op) || op.Operation != M68kMachineOperation.Constant ||
			op.ConstantValue is not { Kind: M68kMachineConstantKind.Int32 } c) return false;
		value = unchecked((int)c.Bits);
		return true;
	}

	private void AnalyzeCountedLoops()
	{
		if (_function.HasExceptionHandlers || _phis.Count == 0) return;
		var blocks = _function.Blocks.ToDictionary(b => b.Id);
		foreach (var header in _function.Blocks)
		{
			if (header.Id == _function.EntryBlockId || header.Predecessors.Count != 2 ||
				header.Successors is not [var taken, var other] ||
				taken == other || header.Instructions.LastOrDefault() is not
				{ Operation: M68kMachineOperation.ConditionalBranch, Uses: [var left, var right] } branch ||
				branch.BranchCondition == null && branch.ConsumesConditionCodes)
				continue;
			var op = branch.SourceInstruction?.OpCode;
			var condition = branch.BranchCondition switch
			{
				{ SourceKind: M68kMachineConditionSourceKind.Compare } compare => compare.Condition,
				null when op == OpCodes.Blt || op == OpCodes.Blt_S => M68kCondition.LessThan,
				null when op == OpCodes.Blt_Un || op == OpCodes.Blt_Un_S => M68kCondition.CarrySet,
				null when op == OpCodes.Bgt || op == OpCodes.Bgt_S => M68kCondition.GreaterThan,
				null when op == OpCodes.Bgt_Un || op == OpCodes.Bgt_Un_S => M68kCondition.Higher,
				_ => M68kCondition.False
			};
			bool ascending = condition is M68kCondition.LessThan or M68kCondition.CarrySet;
			if (!ascending && condition is not (M68kCondition.GreaterThan or M68kCondition.Higher)) continue;
			var body = blocks[taken];
			if (body.Id == _function.EntryBlockId || body.Predecessors is not [var from] || from != header.Id ||
				body.Successors is not [var next] || next != header.Id) continue;
			int index = Origin(left);
			var phi = header.Phis.Find(p => p.Definition == index);
			if (phi == null || phi.Inputs.Count != 2 || !phi.Inputs.TryGetValue(body.Id, out int update) ||
				!Int32(index) || !Int32(right) || !Int32(update) ||
				!Literal(phi.Inputs.Single(p => p.Key != body.Id).Value, out int start) || start < 0 ||
				!_definitions.TryGetValue(Origin(update), out var add) ||
				add.Operation != (ascending ? M68kMachineOperation.Add : M68kMachineOperation.Subtract) ||
				add.Uses is not [var x, var y] ||
				Origin(x) != index || !Literal(y, out int step) || step <= 0) continue;
			if (ascending && step == 1) _unitStrideGuards.Add(body.Id, (index, Origin(right)));

			// The header also runs on exit. Only a value defined on the
			// guarded edge may use the tighter bound that excludes the limit.
			if (Literal(right, out int limit) && limit >= 0)
			{
				long low = ascending ? start : limit + 1L;
				long high = ascending ? limit - 1L : start;
				long exitLow = ascending ? low : low - step;
				long exitHigh = ascending ? high + step : high;
				if (low <= high && exitLow >= 0 && exitHigh <= int.MaxValue)
				{
					_cache[index] = new Bounds(exitLow, exitHigh);
					foreach (var local in body.Phis)
						if (Origin(local.Definition) == index) _cache[local.Definition] = new Bounds(low, high);
				}
			}

			// The builder can represent an invariant as two mutually
			// recursive phis. Follow its single external seed only when
			// every trip returns exactly the same bits.
			foreach (var carried in header.Phis)
				if (carried.Inputs.Count == 2 && carried.Inputs.TryGetValue(body.Id, out int back) &&
					Origin(back) == carried.Definition)
					_invariantInputs[carried.Definition] = carried.Inputs.Single(p => p.Key != body.Id).Value;
		}

		bool Int32(int id) => _function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long };
	}

	private bool IsStringRead(CompilationModule? module, M68kMachineInstruction op, string intrinsic)
	{
		if (module == null || op.Operation != M68kMachineOperation.Call ||
			op.SourceInstruction is not { IsVolatile: false, ConstrainedTypeToken: null } source ||
			(source.OpCode != OpCodes.Callvirt && source.OpCode != OpCodes.Call) ||
			(op.Origin?.SourceMethod ?? _function.SourceMethod) is not { } caller)
			return false;
		source = op.Origin?.SourceInstruction ?? source;
		// Roslyn uses call on ldstr receivers known to be non-null.
		return (source.OpCode == OpCodes.Callvirt || source.OpCode == OpCodes.Call) &&
			source.Operand is int token &&
			module.ResolveMethodToken(token, caller, source.Offset) is { Definition: null } method &&
			method.ImportName == intrinsic;
	}

	public void ProveArrayAccesses(CompilationModule? module = null)
	{
		if (_function.HasExceptionHandlers) return;
		Dictionary<int, M68kMachineBlock>? blocks = null;
		IReadOnlyDictionary<int, HashSet<int>>? dominators = null;
		foreach (var block in _function.Blocks)
		{
			HashSet<(int Array, int Index, bool Text)>? checkedPairs = null;
			for (int n = 0; n < block.Instructions.Count; n++)
			{
				var op = block.Instructions[n];
				if (op.Uses.Length < 2) continue;
				bool text = op.Operation == M68kMachineOperation.Call;
				if (text ? op.Uses.Length != 2 || !IsStringRead(module, op, "intrinsic:string-char")
					: op.Operation is not (M68kMachineOperation.ArrayLoad or M68kMachineOperation.ArrayStore or
						M68kMachineOperation.ArrayAddress)) continue;
				int array = Origin(op.Uses[0]), index = Origin(op.Uses[1]);
				checkedPairs ??= [];
				if (!checkedPairs.Add((array, index, text)) ||
					text && InLiteral(array, index) || InBounds(array, index, block.Id, text) ||
					GuardedAccess(block, index, array, text))
					block.Instructions[n] = text
						? op with { ArrayBoundsProven = true, IsSafepoint = false, MayThrow = false }
						: op with { ArrayBoundsProven = true };
			}
		}

		// A user string is non-null and its UTF-16 length is immutable.
		// Resolve against the source module, including inlined ldstr sites.
		bool InLiteral(int array, int index)
		{
			if (module == null || !_definitions.TryGetValue(array, out var address) ||
				address.Operation != M68kMachineOperation.Address ||
				address.SourceInstruction is not { Operand: int token } load || load.OpCode != OpCodes.Ldstr ||
				(address.Origin?.SourceMethod ?? _function.SourceMethod) is not { } caller ||
				_function.Values[index] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } ||
				Get(index) is not { Minimum: >= 0 } range) return false;
			return range.Maximum < module.GetUserString(token, caller, load.Offset).Length;
		}

		bool IsLength(int value, int array, bool text) =>
			_definitions.TryGetValue(value, out var length) &&
			length.Uses is [var owner] && Origin(owner) == array &&
			(text ? IsStringRead(module, length, "intrinsic:string-length") :
				length.Operation == M68kMachineOperation.ArrayLoad && length.SourceInstruction?.OpCode == OpCodes.Ldlen);

		// In the first block after a strict test every backedge must have
		// passed that test. Follow the actual phi inputs, even when a branch
		// in the loop body splits the update and the latch.
		bool GuardedAccess(M68kMachineBlock body, int index, int array, bool text)
		{
			if (!_phis.ContainsKey(index) || !Int32(index) || body.Id == _function.EntryBlockId ||
				body.Predecessors is not [var prior]) return false;
			blocks ??= _function.Blocks.ToDictionary(b => b.Id);
			var header = blocks[prior];
			if (header.Id == _function.EntryBlockId || header.Predecessors is not [var a, var b] ||
				header.Successors is not [var enter, var exit] || enter != body.Id || exit == enter ||
				!LessThan(header, out int trip, out int bound) ||
				!header.Phis.Any(p => p.Definition == trip) || !header.Phis.Any(p => p.Definition == index))
				return false;
			dominators ??= M68kControlFlowAnalysis.ComputeDominators(_function);
			if (dominators[a].Contains(body.Id)) (a, b) = (b, a);
			if (dominators[a].Contains(header.Id) || !dominators[b].Contains(body.Id) ||
				!Advances(index, a, b, out int start)) return false;
			if (index == trip)
				return Literal(start, out int first) && first >= 0 && IsLength(bound, array, text);

			// index == start + trip. A positive trip count cannot exceed
			// length - start. No signed subtraction or increment can wrap:
			// the initial index is nonnegative, and an outer loop can only
			// feed the index left by this very loop back into its entry.
			if (!Advances(trip, a, b, out int zero) || !Literal(zero, out int initial) || initial != 0 ||
				!StartsNonnegative(start, index)) return false;
			if (header.Phis.Find(p => p.Definition == bound) is { } limit)
			{
				if (Join(limit.Inputs[b]) != bound) return false;
				bound = Origin(limit.Inputs[a]);
			}
			int remaining = Uncap(bound);
			return _definitions.TryGetValue(remaining, out var difference) &&
				difference.Operation == M68kMachineOperation.Subtract && difference.Uses is [var length, var offset] &&
				Int32(remaining) && Int32(length) && Int32(offset) && Join(offset) == start &&
				IsLength(Origin(length), array, text);
		}

		bool Int32(int id) => _function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long };

		bool LessThan(M68kMachineBlock block, out int left, out int right)
		{
			left = right = -1;
			if (block.Instructions.LastOrDefault() is not
				{ Operation: M68kMachineOperation.ConditionalBranch, Uses: [var x, var y] } branch ||
				!Int32(x) || !Int32(y)) return false;
			left = Origin(x);
			right = Origin(y);
			return branch.BranchCondition switch
			{
				{ SourceKind: M68kMachineConditionSourceKind.Compare, Condition: M68kCondition.LessThan } => true,
				null when !branch.ConsumesConditionCodes => branch.SourceInstruction?.OpCode == OpCodes.Blt ||
					branch.SourceInstruction?.OpCode == OpCodes.Blt_S,
				_ => false
			};
		}

		int Join(int value)
		{
			int id = Origin(value);
			if (Int32(id) && _phis.TryGetValue(id, out var phi) && phi.Inputs.Count == 2)
			{
				int first = Origin(phi.Inputs.Values.First());
				if (phi.Inputs.Values.All(v => Int32(v) && Origin(v) == first)) return first;
			}
			return id;
		}

		bool Advances(int value, int entry, int latch, out int start)
		{
			var phi = _phis[value];
			start = Join(phi.Inputs[entry]);
			int update = Join(phi.Inputs[latch]);
			return Int32(start) && Int32(update) && _definitions.TryGetValue(update, out var op) &&
				op.Operation == M68kMachineOperation.Add && op.Uses is [var x, var y] && Join(x) == value &&
				Literal(y, out int step) && step == 1;
		}

		bool StartsNonnegative(int start, int index)
		{
			if (Literal(start, out int n)) return n >= 0;
			return start != index && _phis.TryGetValue(start, out var phi) && phi.Inputs.Count == 2 &&
				phi.Inputs.Values.All(v => Int32(v) && (Origin(v) == index || Literal(v, out int c) && c >= 0));
		}

		// Recognize the signed minimum selected by a private diamond.
		// Both arms must agree with the operands of the comparison.
		int Uncap(int value)
		{
			if (!_phis.TryGetValue(value, out var cap) || cap.Inputs.Count != 2) return value;
			var arms = cap.Inputs.Keys.ToArray();
			var first = blocks![arms[0]];
			var second = blocks[arms[1]];
			if (first.Id == _function.EntryBlockId || second.Id == _function.EntryBlockId ||
				first.Predecessors is not [var p] || second.Predecessors is not [var q] || p != q ||
				blocks[p].Successors is not [var low, var high] || low == high ||
				!cap.Inputs.TryGetValue(low, out int smaller) || !cap.Inputs.TryGetValue(high, out int larger) ||
				!LessThan(blocks[p], out int left, out int right) || Origin(smaller) != left ||
				!Literal(right, out int limit) || !Literal(larger, out int other) || other != limit)
				return value;
			return left;
		}

		bool InBounds(int array, int index, int blockId, bool text)
		{
			bool guarded = _unitStrideGuards.TryGetValue(blockId, out var loop) && loop.Index == index;
			// A successful ldlen in the guard proves non-null too. The strict
			// comparison leaves room for the increment even at Int32.MaxValue.
			if (guarded && IsLength(loop.Limit, array, text)) return true;
			if (text) return false;

			// Constant propagation can replace ldlen. Recover the exact array
			// allocation through a loop phi only when the backedge returns it unchanged.
			if (_invariantInputs.TryGetValue(array, out int seed)) array = Origin(seed);
			if (!_definitions.TryGetValue(array, out var allocation) ||
				allocation.Operation != M68kMachineOperation.ArrayAllocate || allocation.Uses is not [var size] ||
				!Literal(size, out int count) || count < 0) return false;
			return guarded
				? Literal(loop.Limit, out int limit) && limit >= 0 && limit <= count
				: Literal(index, out int offset) && offset >= 0 && offset < count;
		}
	}
}
