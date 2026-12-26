/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// A temporary 64-bit extension followed by unchecked truncation
	// exposes only the original 32-bit value. Keep the final SSA
	// definition and its register constraints. Requiring an adjacent,
	// single-use chain avoids extending an input across unrelated work.
	private static bool TryDiscardWideTemporary(M68kMachineFunction function, M68kMachineBlock block,
		int index, ref Dictionary<int, int>? uses, out int source)
	{
		source = -1;
		var narrow = block.Instructions[index];
		if (narrow.Operation != Op.Convert || narrow.SourceInstruction?.OpCode is not { } op ||
			(op != OpCodes.Conv_I4 && op != OpCodes.Conv_U4 && op != OpCodes.Conv_I && op != OpCodes.Conv_U) ||
			narrow.Uses is not [var pair] || narrow.Definitions is not [var result] ||
			!Scalar(result) || !Plain(narrow)) return false;

		for (int n = index - 1; n >= 0; n--)
		{
			var producer = block.Instructions[n];
			if (producer.Definitions is not [var id] || id != pair || producer.Uses is not [var input] ||
				producer.Operation is not (Op.Copy or Op.Convert) || !Plain(producer) ||
				function.Values[id] is not { Kind: CilStackValueKind.Int64, Width: M68kMachineValueWidth.LongPair,
					IsGcReference: false } || function.ManagedByrefTypes.ContainsKey(id) ||
				(uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function)).GetValueOrDefault(id) != 1)
				return false;
			if (producer.Operation == Op.Copy)
			{
				pair = input;
				continue;
			}
			var widen = producer.SourceInstruction?.OpCode;
			if ((widen != OpCodes.Conv_I8 && widen != OpCodes.Conv_U8) || !Scalar(input)) return false;
			source = input;
			return true;
		}
		return false;

		bool Scalar(int id) => function.Values[id] is { Kind: CilStackValueKind.Int32,
			Width: M68kMachineValueWidth.Long, IsGcReference: false } && !function.ManagedByrefTypes.ContainsKey(id);
		static bool Plain(M68kMachineInstruction op) => IsDeadRemovable(op) && op.Clobbers.IsEmpty &&
			op.LogicalCall is null && op.SpillSlotIndex is null;
	}

	// Propagate observed bits backwards. A second consumer can only add
	// requirements, including when a value flows around a loop through phis.
	private static bool SimplifyDemandedBits(M68kMachineFunction function, MutableStatistics statistics)
	{
		if (!function.Blocks.Any(b => b.Instructions.Any(i => i.Operation is Op.And or Op.Or or Op.Xor)))
			return false;
		var producers = new Dictionary<int, M68kMachineInstruction>();
		var inputs = new Dictionary<int, IEnumerable<int>>();
		var demand = new Dictionary<int, uint>();
		var pending = new Queue<int>();
		foreach (var block in function.Blocks)
		{
			foreach (var phi in block.Phis) inputs.Add(phi.Definition, phi.Inputs.Values);
			foreach (var op in block.Instructions)
			{
				if (IsPlainInteger(function, op, allowNarrow: true))
				{
					producers.Add(op.Definitions[0], op);
					continue;
				}
				uint mask = uint.MaxValue;
				if (op.Operation == Op.Convert && op.Uses.Length == 1 && !op.MayThrow &&
					!op.ConsumesConditionCodes && !op.ProducesConditionCodes &&
					IsBitInteger(function.Values[op.Uses[0]].Kind))
				{
					var code = op.SourceInstruction?.OpCode;
					if (code == OpCodes.Conv_U1 || code == OpCodes.Conv_I1) mask = 0xff;
					if (code == OpCodes.Conv_U2 || code == OpCodes.Conv_I2) mask = 0xffff;
				}
				foreach (int input in op.Uses) Require(input, mask);
			}
		}

		while (pending.TryDequeue(out int id))
		{
			uint mask = demand[id];
			if (inputs.TryGetValue(id, out var incoming))
				foreach (int value in incoming) Require(value, mask);
			if (!producers.TryGetValue(id, out var op)) continue;
			// Carries and borrows can reach any observed higher bit.
			if (op.Operation is Op.Add or Op.Subtract)
				mask = uint.MaxValue >> System.Numerics.BitOperations.LeadingZeroCount(mask);
			for (int k = 0; k < op.Uses.Length; k++)
			{
				uint needed = mask;
				if (op.Operation is Op.And or Op.Or && Literal(op.Uses[1 - k], out uint bits))
					needed &= op.Operation == Op.And ? bits : ~bits;
				Require(op.Uses[k], needed);
			}
		}

		bool changed = false;
		foreach (var block in function.Blocks)
		for (int index = 0; index < block.Instructions.Count; index++)
		{
			var op = block.Instructions[index];
			if (op.Operation is not (Op.And or Op.Or or Op.Xor) || !IsPlainInteger(function, op, allowNarrow: true) ||
				!demand.TryGetValue(op.Definitions[0], out uint mask)) continue;
			for (int k = 0; k < 2; k++)
			{
				if (!Literal(op.Uses[k], out uint bits) ||
					(mask & (op.Operation == Op.And ? ~bits : bits)) != 0) continue;
				int input = op.Uses[1 - k];
				if (function.Values[input].Width != function.Values[op.Definitions[0]].Width) continue;
				block.Instructions[index] = AsCopy(op, input);
				statistics.ConstantsFolded++;
				changed = true;
				break;
			}
		}
		return changed;

		void Require(int id, uint mask)
		{
			uint previous = demand.GetValueOrDefault(id);
			if ((mask & ~previous) == 0) return;
			demand[id] = previous | mask;
			pending.Enqueue(id);
		}

		bool Literal(int id, out uint bits)
		{
			bits = 0;
			if (!producers.TryGetValue(id, out var op) || op.ConstantValue is not { } constant ||
				op.Operation != Op.Constant) return false;
			bits = (uint)constant.Bits;
			return true;
		}
	}

	private static bool IsBitInteger(CilStackValueKind kind) =>
		kind is CilStackValueKind.Int32 or CilStackValueKind.UnsignedByte or CilStackValueKind.SignedByte
			or CilStackValueKind.UnsignedWord or CilStackValueKind.SignedWord;
}
