/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private int FoldUnsignedAdditionChecks(M68kInstructionDataflow dataflow)
	{
		if (_assembler.GeneratedCodeSizeOptions?.FoldUnsignedAdditionChecks != true) return 0;

		var instructions = dataflow.Instructions;
		var removals = new List<(int Offset, int Count)>();
		var rewrites = 0;
		for (var i = 0; i + 1 < instructions.Count; i++)
		{
			var first = instructions[i];
			var next = instructions[i + 1];
			int destination = (first.Opcode >> 9) & 7, source = first.Opcode & 7;
			if ((first.Opcode & 0xF1F8) == 0xD080 && source != destination &&
				next.Opcode == (0xB080 | destination << 9 | source) &&
				next.Offset == first.Offset + 2 && CanRewrite(i, 2) &&
				dataflow.TryGetFacts(next.Offset, out var compared) &&
				(compared.LiveConditionsAfter & ~(M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend)) == 0)
			{
				// For unsigned operands, (sum < unchangedOperand) is the
				// addition carry. The compare leaves the addition's X alone.
				MoveLabelsToOffset(next.Offset, next.Offset + 2, first.Offset);
				Remove(next.Offset, 2);
				rewrites++;
				i++;
				continue;
			}

			if ((first.Opcode & 0xF1FF) != 0x70FF || i + 4 >= instructions.Count)
				continue;
			var compare = instructions[i + 2];
			var branch = instructions[i + 3];
			var addition = instructions[i + 4];
			int addend = next.Opcode & 7, basis = (compare.Opcode >> 9) & 7;
			if (destination == addend || destination == basis || addend == basis ||
				next.Opcode != (0x9080 | destination << 9 | addend) ||
				compare.Opcode != (0xB080 | basis << 9 | destination) ||
				(branch.Opcode & 0xFF00) != 0x6200 ||
				branch.Kind != M68kInstructionKind.ConditionalBranch ||
				addition.Opcode != (0xD080 | basis << 9 | addend) ||
				next.Offset != first.Offset + 2 || compare.Offset != next.Offset + 2 ||
				branch.Offset != compare.Offset + 2 || addition.Offset != branch.Offset + branch.Length ||
				branch.TargetOffset is not { } target ||
				!dataflow.TryGetFacts(target, out var failure) ||
				!dataflow.TryGetFacts(addition.Offset, out var success) ||
				(failure.LiveDataBefore & ((1 << destination) | (1 << basis))) != 0 ||
				(success.LiveDataAfter & (1 << destination)) != 0 ||
				failure.LiveConditionsBefore != M68kConditionCodeSet.None ||
				!CanRewrite(i, 5)) continue;

			// base > (uint.MaxValue - addend) is unsigned carry out.
			// The early addition is only observable on success, where it
			// computes the original result and the original ADD condition codes.
			_buffer.WriteWord(first.Offset, addition.Opcode);
			_buffer.WriteWord(branch.Offset, (ushort)(0x6500 | (branch.Opcode & 255)));
			MoveLabelsToOffset(next.Offset, branch.Offset, first.Offset);
			MoveLabelsToOffset(addition.Offset, addition.Offset + 2, branch.Offset);
			Remove(next.Offset, 4);
			Remove(addition.Offset, 2);
			rewrites++;
			i += 4;
		}

		_buffer.RemoveByteRanges(removals);
		return rewrites;

		bool CanRewrite(int start, int count)
		{
			var first = instructions[start];
			var last = instructions[start + count - 1];
			var end = last.Offset + last.Length;
			if (!GeneratedSizeEligible(first.Offset, end) ||
				!CanFoldAcrossUnreferencedIlLabels(first.Offset, end, allowUnreferencedMarkers: true))
				return false;
			for (var i = start; i < start + count; i++)
			{
				var current = instructions[i];
				if (!current.IsDecoded || HasInternalLabel(current) || HasAddressFixup(current) ||
					_assembler.TryGetInstructionEffects(current.Offset, out _)) return false;
			}
			return true;
		}

		void Remove(int offset, int count)
		{
			removals.Add((offset, count));
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldUnsignedAdditionChecks), count);
		}
	}
}
