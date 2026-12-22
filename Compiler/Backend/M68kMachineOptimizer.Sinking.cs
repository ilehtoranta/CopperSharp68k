/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// phi(op(a,k),op(b,k)) -> op(phi(a,b),k). Only move terminal,
	// single-use computations, with no critical edges or loop crossings.
	private static bool SinkCommonInstructions(M68kMachineFunction function, MutableStatistics statistics)
	{
		if (function.HasExceptionHandlers || !function.Blocks.Any(b => b.Phis.Count != 0 &&
			b.Predecessors.Count == 2 && b.LoopDepth == 0)) return false;
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var uses = M68kConditionFlowOptimizer.BuildUseCounts(function);
		bool changed = false;
		foreach (var join in function.Blocks)
		{
			if (join.Phis.Count == 0 || join.LoopDepth != 0 || join.IsExceptionEntry ||
				join.Predecessors is not [var a, var b] || a == b || a == join.Id || b == join.Id) continue;
			var left = blocks[a];
			var right = blocks[b];
			if (!Tail(left, out var x) || !Tail(right, out var y) ||
				x.Operation != y.Operation || x.Immediate != y.Immediate ||
				x.SourceInstruction?.OpCode != y.SourceInstruction?.OpCode ||
				x.Uses.Length != y.Uses.Length || x.Uses[0] == y.Uses[0]) continue;
			int index = join.Phis.FindIndex(p => p.Inputs.GetValueOrDefault(a, -1) == x.Definitions[0] &&
				p.Inputs.GetValueOrDefault(b, -1) == y.Definitions[0]);
			if (index < 0 || !Scalar(join.Phis[index].Definition)) continue;

			M68kMachineInstruction? literal = null;
			if (x.Uses.Length == 2 && x.Uses[1] != y.Uses[1])
			{
				literal = Literal(left, x.Uses[1]);
				var other = Literal(right, y.Uses[1]);
				if (literal == null || other == null || literal.ConstantValue != other.ConstantValue) continue;
				left.Instructions.Remove(literal);
				right.Instructions.Remove(other);
			}
			int merged = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
				M68kRegisterSet.Data).Id;
			int result = join.Phis[index].Definition;
			join.Phis[index] = new M68kMachinePhi(merged, new Dictionary<int, int>
				{ [a] = x.Uses[0], [b] = y.Uses[0] });
			left.Instructions.Remove(x);
			right.Instructions.Remove(y);
			join.Instructions.Insert(0, x with { IlOffset = join.StartIlOffset,
				Uses = x.Uses.SetItem(0, merged), Definitions = [result] });
			if (literal != null) join.Instructions.Insert(0, literal with { IlOffset = join.StartIlOffset });
			statistics.InstructionsRemoved += literal == null ? 1 : 2;
			changed = true;
		}
		return changed;

		bool Scalar(int id) => function.Values[id] is
			{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			  IsGcReference: false, PrecoloredRegister: null, IsSpillTemporary: false,
			  AllowedRegisters: var allowed } && allowed == M68kRegisterSet.Data;

		bool Tail(M68kMachineBlock block, out M68kMachineInstruction op)
		{
			int n = block.Instructions.Count - 1;
			if (n >= 0 && block.Instructions[n].Operation == M68kMachineOperation.Branch) n--;
			op = n >= 0 ? block.Instructions[n] : null!;
			return n >= 0 && block.LoopDepth == 0 && block.Successors.Count == 1 &&
				M68kSpillSlotAllocator.IsCheapExpression(op) && op.Definitions is [var id] &&
				Scalar(id) && uses.GetValueOrDefault(id) == 1 && op.Uses.All(Scalar);
		}

		M68kMachineInstruction? Literal(M68kMachineBlock block, int id) =>
			uses.GetValueOrDefault(id) == 1 ? block.Instructions.FirstOrDefault(i =>
				i.Operation == M68kMachineOperation.Constant && i.Definitions is [var value] && value == id &&
				i.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } && IsDeadRemovable(i) &&
				i.Clobbers.IsEmpty && i.ExactMemoryAccesses.IsDefaultOrEmpty) : null;
	}
}
