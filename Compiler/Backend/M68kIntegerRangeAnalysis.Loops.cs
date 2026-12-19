/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;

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

	public void ProveArrayAccesses()
	{
		if (_function.HasExceptionHandlers) return;
		foreach (var block in _function.Blocks)
		{
			HashSet<(int Array, int Index)>? checkedPairs = null;
			for (int n = 0; n < block.Instructions.Count; n++)
			{
				var op = block.Instructions[n];
				if (op.Operation is not (M68kMachineOperation.ArrayLoad or M68kMachineOperation.ArrayStore or
					M68kMachineOperation.ArrayAddress) || op.Uses.Length < 2) continue;
				int array = Origin(op.Uses[0]), index = Origin(op.Uses[1]);
				checkedPairs ??= [];
				if (!checkedPairs.Add((array, index)) || InBounds(array, index, block.Id))
					block.Instructions[n] = op with { ArrayBoundsProven = true };
			}
		}

		bool InBounds(int array, int index, int blockId)
		{
			bool guarded = _unitStrideGuards.TryGetValue(blockId, out var loop) && loop.Index == index;
			// A successful ldlen in the guard proves non-null too. The strict
			// comparison leaves room for the increment even at Int32.MaxValue.
			if (guarded && _definitions.TryGetValue(loop.Limit, out var length) &&
				length.Operation == M68kMachineOperation.ArrayLoad && length.SourceInstruction?.OpCode == OpCodes.Ldlen &&
				length.Uses is [var owner] && Origin(owner) == array) return true;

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
