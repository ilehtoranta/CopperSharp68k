/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	private void FoldMaskedBooleanReturns()
	{
		var dataflow = M68kInstructionDataflow.Analyze(this);
		var instructions = dataflow.Instructions;
		var destinations = _branches.Select(branch => _labels[branch.Target])
			.Concat(_pcRelative.Select(fixup => _labels[fixup.Target]))
			.Concat(_addresses.Where(fixup => !fixup.External)
				.Select(fixup => (int)((long)_labels[fixup.Target] + fixup.Addend)))
			.Concat(_relativeDataLongs.SelectMany(fixup => new[] { _labels[fixup.Target], _labels[fixup.Base] }))
			.ToHashSet();
		var removals = new List<(int Offset, int Count)>();

		for (var i = 3; i + 4 < instructions.Count; i++)
		{
			var condition = instructions[i];
			var negation = instructions[i + 3];
			int result = condition.Opcode & 7;
			if ((condition.Opcode & 0xFFF8) is not (0x56C0 or 0x57C0) ||
				instructions[i + 1].Opcode != (0x4880 | result) ||
				instructions[i + 2].Opcode != (0x48C0 | result) ||
				negation.Opcode != (0x4480 | result) ||
				!EndsInReturn(i + 4, result) ||
				!dataflow.TryGetFacts(negation.Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
				continue;

			var test = instructions[i - 1];
			int tested = test.Opcode & 7;
			var mask = instructions[i - 2];
			var one = instructions[i - 3];
			if (condition.Opcode == (0x57C0 | result) && result != tested &&
				test.Opcode == (0x4A80 | tested) && one.Opcode == (0x7001 | result << 9) &&
				(mask.Opcode == (0xC080 | tested << 9 | result) ||
					mask.Opcode == (0xC180 | result << 9 | tested)) && IsOneSequence(i - 3, i + 3))
			{
				// The AND already produced a bit in Dtested. Keep it there
				// and compute the canonical inverse in Dresult.
				_buffer.WriteWord(test.Offset, 0xB180 | tested << 9 | result);
				Remove(condition.Offset, 8);
				continue;
			}

			if (tested == result && test.Opcode == (0x4A00 | result) &&
				mask.Opcode == (0x0280 | result) && mask.Length == 6 &&
				_buffer.ReadLong(mask.Offset + 2) <= byte.MaxValue && IsOneSequence(i - 2, i + 3))
			{
				if ((one.Opcode & 0xF1C0) == 0x1000 && ((one.Opcode >> 9) & 7) == result &&
					IsOneSequence(i - 3, i + 3))
				{
					// The byte load already sets Z. ANDI #1 canonicalizes
					// the result without extending or negating the byte.
					_buffer.WriteWord(mask.Offset, condition.Opcode);
					_buffer.WriteWord(mask.Offset + 2, 0x0280 | result);
					_buffer.WriteWord(mask.Offset + 4, 0);
					_buffer.WriteWord(mask.Offset + 6, 1);
					Remove(condition.Offset, 8);
				}
				else
				{
					// The mask sets the same Z as TST.B and clears the
					// upper bytes, so NEG.B is enough.
					_buffer.WriteWord(test.Offset, condition.Opcode);
					_buffer.WriteWord(condition.Offset, 0x4400 | result);
					Remove(instructions[i + 1].Offset, 6);
				}
			}
		}
		_buffer.RemoveByteRanges(removals);

		bool EndsInReturn(int position, int result)
		{
			var next = instructions[position];
			return next.Opcode == 0x4E75 ||
				((next.Opcode & 0xF1FF) == 0x201F && ((next.Opcode >> 9) & 7) != result &&
					position + 1 < instructions.Count && instructions[position + 1].Opcode == 0x4E75 &&
					next.Offset + next.Length == instructions[position + 1].Offset);
		}

		bool IsOneSequence(int first, int last)
		{
			for (var index = first; index <= last; index++)
			{
				var current = instructions[index];
				if (!current.IsDecoded || TryGetInstructionEffects(current.Offset, out _) ||
					(index > first && (destinations.Contains(current.Offset) ||
						instructions[index - 1].Offset + instructions[index - 1].Length != current.Offset)))
					return false;
			}
			return instructions[last].Offset + instructions[last].Length == instructions[last + 1].Offset;
		}

		void Remove(int offset, int count)
		{
			removals.Add((offset, count));
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldMaskedBooleanReturns), count);
		}
	}
}
