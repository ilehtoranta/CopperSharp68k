/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private int FoldWordMemoryComparisons(M68kInstructionDataflow dataflow)
	{
		if (_assembler.GeneratedCodeSizeOptions?.FoldWordMemoryComparisons != true) return 0;

		var instructions = dataflow.Instructions;
		var removals = new List<(int Offset, int Count)>();
		for (var i = 0; i + 4 < instructions.Count; i++)
		{
			var left = instructions[i];
			var extendLeft = instructions[i + 1];
			var right = instructions[i + 2];
			var extendRight = instructions[i + 3];
			var compare = instructions[i + 4];
			int leftRegister = (left.Opcode >> 9) & 7, rightRegister = (right.Opcode >> 9) & 7;
			int end = compare.Offset + compare.Length;
			if (!IsWordLoad(left) || !IsWordLoad(right) || leftRegister == rightRegister ||
				extendLeft.Opcode != (0x48C0 | leftRegister) || extendRight.Opcode != (0x48C0 | rightRegister) ||
				compare.Opcode != (0xB040 | leftRegister << 9 | rightRegister) ||
				extendLeft.Offset != left.Offset + left.Length ||
				right.Offset != extendLeft.Offset + 2 ||
				extendRight.Offset != right.Offset + right.Length ||
				compare.Offset != extendRight.Offset + 2 ||
				!GeneratedSizeEligible(left.Offset, end) ||
				!CanFoldAcrossUnreferencedIlLabels(left.Offset, end, allowUnreferencedMarkers: true) ||
				!CanRewrite(left) || !CanRewrite(extendLeft) || !CanRewrite(right) ||
				!CanRewrite(extendRight) || !CanRewrite(compare) ||
				!dataflow.TryGetFacts(compare.Offset, out var facts) ||
				!CanDropTemporary(leftRegister, i + 5, facts.LiveDataAfter) ||
				!CanDropTemporary(rightRegister, i + 5, facts.LiveDataAfter)) continue;

			// Compare the same two words in the same order. CMP.W overwrites
			// NZVC and leaves X untouched, just like both discarded EXT.Ls.
			_buffer.WriteWord(extendLeft.Offset, (ushort)((compare.Opcode & ~63) | (right.Opcode & 63)));
			if (right.Length == 4) _buffer.WriteWord(extendLeft.Offset + 2, right.ExtensionWord);
			int retainedEnd = extendLeft.Offset + right.Length;
			MoveLabelsToOffset(extendLeft.Offset, end, extendLeft.Offset);
			removals.Add((retainedEnd, end - retainedEnd));
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldWordMemoryComparisons), end - retainedEnd);
			i += 4;
		}

		_buffer.RemoveByteRanges(removals);
		return removals.Count;

		bool CanDropTemporary(int register, int index, ushort liveDataAfter)
		{
			var mask = 1 << register;
			return (liveDataAfter & mask) == 0 || OverwrittenOnEveryPath(index, 6);

			bool OverwrittenOnEveryPath(int start, int remaining)
			{
				for (int index = start; index < instructions.Count && remaining > 0; index++, remaining--)
				{
					var current = instructions[index];
					if (!current.IsDecoded || !dataflow.TryGetFacts(current.Offset, out var state)) return false;
					if ((state.LiveDataBefore & mask) == 0) return true;
					if (_assembler.TryGetInstructionEffects(current.Offset, out _)) return false;
					if (current.Kind == M68kInstructionKind.ConditionalBranch &&
						current.TargetOffset is { } target && target > current.Offset)
					{
						int destination = InstructionIndexAtOrAfter(instructions, target);
						return destination < instructions.Count && instructions[destination].Offset == target &&
							OverwrittenOnEveryPath(destination, remaining - 1) &&
							OverwrittenOnEveryPath(index + 1, remaining - 1);
					}

					// A partial MOVE.W or Scc conservatively reads the high
					// bits in register liveness. An immediate extension of
					// the newly loaded part discards those old bits.
					if (IsWordLoad(current) && ((current.Opcode >> 9) & 7) == register &&
						index + 1 < instructions.Count && IsNext(current, instructions[index + 1], 0x48C0 | register))
						return true;
					if ((current.Opcode & 0xF0FF) == (0x50C0 | register) &&
						index + 2 < instructions.Count &&
						IsNext(current, instructions[index + 1], 0x4880 | register) &&
						IsNext(instructions[index + 1], instructions[index + 2], 0x48C0 | register))
						return true;

					if (current.Kind != M68kInstructionKind.Normal ||
						state.Effects.IsBarrier || (state.Effects.UsesData & mask) != 0) return false;
					if ((state.Effects.DefinesData & mask) != 0) return true;
				}

				return false;
			}
		}

		bool IsNext(M68kEmittedInstruction first, M68kEmittedInstruction second, int opcode) =>
			first.IsDecoded && second.IsDecoded && second.Offset == first.Offset + first.Length &&
			second.Opcode == opcode && !_assembler.TryGetInstructionEffects(second.Offset, out _);

		static bool IsWordLoad(M68kEmittedInstruction instruction) =>
			(instruction.Opcode & 0xF1C0) == 0x3000 && ((instruction.Opcode >> 3) & 7) is 2 or 5;

		bool CanRewrite(M68kEmittedInstruction instruction) =>
			instruction.IsDecoded && !HasAddressFixup(instruction) && !HasInternalLabel(instruction) &&
			!_assembler.TryGetInstructionEffects(instruction.Offset, out _);
	}
}
