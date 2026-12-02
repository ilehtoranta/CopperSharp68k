/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private int FoldMemoryChecks(M68kInstructionDataflow dataflow)
	{
		if (_assembler.GeneratedCodeSizeOptions?.FoldMemoryChecks != true) return 0;

		var instructions = dataflow.Instructions;
		var removals = new List<(int Offset, int Count)>();
		for (var i = 0; i + 2 < instructions.Count; i++)
		{
			var load = instructions[i];
			var setup = instructions[i + 1];
			var check = instructions[i + 2];
			var ea = load.Opcode & 63;
			var loaded = (load.Opcode >> 9) & 7;
			var temporary = (setup.Opcode >> 9) & 7;
			var end = check.Offset + check.Length;
			if ((ea >> 3) is not (2 or 5) ||
				!load.IsDecoded || !setup.IsDecoded || !check.IsDecoded ||
				setup.Offset != load.Offset + load.Length || check.Offset != setup.Offset + setup.Length ||
				HasAddressFixup(load) || HasAddressFixup(setup) || HasAddressFixup(check) ||
				HasInternalLabel(load) || HasInternalLabel(setup) || HasInternalLabel(check) ||
				!GeneratedSizeEligible(load.Offset, end) ||
				!CanFoldAcrossUnreferencedIlLabels(load.Offset, end, allowUnreferencedMarkers: true) ||
				_assembler.TryGetInstructionEffects(load.Offset, out _) ||
				_assembler.TryGetInstructionEffects(setup.Offset, out _) ||
				_assembler.TryGetInstructionEffects(check.Offset, out _) ||
				!dataflow.TryGetFacts(check.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << loaded)) != 0) continue;

			var displacement = load.ExtensionWord;
			var newBytes = load.Length;
			if ((load.Opcode & 0xF1C0) == 0x1000 && check.Opcode == (0x4A00 | loaded) &&
				((setup.Opcode == (0x0280 | loaded) && setup.ExtensionLong == 0xFF) ||
				 (setup.Opcode == (0x0240 | loaded) && setup.ExtensionWord == 0xFF)))
			{
				// TST.B produces the same flags and reads exactly the byte that
				// MOVE.B read. The mask contributes only to the dead register.
				_buffer.WriteWord(load.Offset, (ushort)(0x4A00 | ea));
			}
			else if ((load.Opcode & 0xF1C0) == 0x2000 && temporary != loaded &&
				check.Opcode == (0xB080 | loaded << 9 | temporary) &&
				(facts.LiveDataAfter & (1 << temporary)) == 0)
			{
				if ((setup.Opcode & 0xF1FF) == 0x203C && setup.Length == 6)
				{
					// CMPI.L subtracts the same literal from the full longword.
					_buffer.WriteWord(load.Offset, (ushort)(0x0C80 | ea));
					_buffer.WriteWord(load.Offset + 2, (ushort)(setup.ExtensionLong >> 16));
					_buffer.WriteWord(load.Offset + 4, (ushort)setup.ExtensionLong);
					if (load.Length == 4) _buffer.WriteWord(load.Offset + 6, displacement);
					newBytes += 4;
				}
				else if ((setup.Opcode & 0xF100) == 0x7000 &&
					(facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative |
						M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) == 0)
				{
					// MOVEQ plus CMP.L keeps the constant compact. Swapping the
					// compare operands preserves Z and leaves X untouched.
					_buffer.WriteWord(load.Offset, setup.Opcode);
					_buffer.WriteWord(load.Offset + 2, (ushort)(0xB080 | temporary << 9 | ea));
					if (load.Length == 4) _buffer.WriteWord(load.Offset + 4, displacement);
					newBytes += 2;
				}
				else continue;
			}
			else continue;

			var removed = end - load.Offset - newBytes;
			MoveLabelsToOffset(load.Offset + 2, end, load.Offset);
			removals.Add((load.Offset + newBytes, removed));
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldMemoryChecks), removed);
			i += 2;
		}
		_buffer.RemoveByteRanges(removals);
		return removals.Count;
	}
}
