/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private bool TryReuseFrameLoad(M68kInstructionDataflow dataflow)
	{
		if (_cpu != M68kCpuTarget.M68000) return false;
		var code = ExecutableCandidates(dataflow);
		for (int i = 0; i + 1 < code.Count; i++)
		{
			var load = code[i];
			if (!IsFrameLoad(load) || _assembler.TryGetInstructionEffects(load.Offset, out _)) continue;
			int source = load.Opcode >> 9 & 7;
			bool address = (load.Opcode & 0x40) != 0;
			for (int j = i + 1; j < code.Count && j <= i + 8; j++)
			{
				var next = code[j];
				if (!next.IsDecoded || next.Kind != M68kInstructionKind.Normal ||
					next.Offset != code[j - 1].Offset + code[j - 1].Length ||
					_assembler.TryGetInstructionEffects(next.Offset, out _) ||
					!dataflow.TryGetFacts(next.Offset, out var facts) || facts.Effects.IsBarrier) break;
				if (IsFrameLoad(next) && next.ExtensionWord == load.ExtensionWord)
				{
					int end = next.Offset + next.Length;
					if (HasInternalLabel(load) || HasInternalLabel(next) || HasAddressFixupBetween(load.Offset, end) ||
						!CanFoldAcrossUnreferencedIlLabels(load.Offset, end) ||
						_assembler.HasReturnAddressInRange(load.Offset + 1, end) ||
						dataflow.GetAddressAliasBefore(load.Offset, 7).Kind != M68kAddressAliasKind.Stack) break;
					if (next.Opcode != load.Opcode)
					{
						// Keep the destination and thus MOVE versus MOVEA flag behavior.
						_buffer.WriteWord(next.Offset, (next.Opcode & 0xFFC0) | (address ? 8 : 0) | source);
						_buffer.RemoveBytes(next.Offset + 2, 2);
					}
					else if ((facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0)
					{
						// TST.L reproduces MOVE.L's NZVC while preserving X.
						_buffer.WriteWord(next.Offset, 0x4A80 | source);
						_buffer.RemoveBytes(next.Offset + 2, 2);
					}
					else _buffer.RemoveBytes(next.Offset, next.Length);
					return true;
				}

				// Look only across register computations. An aliasing store, a
				// changed stack pointer or even a partial write ends the proof.
				var effects = facts.Effects;
				if (effects.ReadsMemory != M68kMemorySet.None || effects.WritesMemory != M68kMemorySet.None ||
					effects.StackDelta != 0 || (effects.DefinesAddress & 0x80) != 0 ||
					((address ? effects.DefinesAddress : effects.DefinesData) & (1 << source)) != 0) break;
			}
		}
		return false;

		static bool IsFrameLoad(M68kEmittedInstruction op) =>
			op.IsDecoded && op.Length == 4 && (op.Opcode & 0xF1BF) == 0x202F &&
			op.Opcode != 0x2E6F && (op.ExtensionWord & 0x8001) == 0;
	}

	private bool TryCleanupFrameMemoryTransfers(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetExecutableInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var store = instructions[index];
			var next = instructions[index + 1];
			if (!store.IsDecoded || !next.IsDecoded ||
				(store.Opcode & 0xF000) != 0x2000 ||
				((store.Opcode >> 3) & 7) > 1 ||
				!TryGetMoveDestination(store, out var mode, out var baseRegister) ||
				mode is not (2 or 5) || store.Length != (mode == 5 ? 4 : 2) ||
				store.Offset + store.Length != next.Offset)
			{
				continue;
			}
			// Reject impossible transfers before requesting the global address-entry
			// snapshot. A duplicate store through A7 remains eligible; only MOVEA
			// destinations must exclude the stack pointer.
			var sameStore = next.Opcode == store.Opcode && next.Length == store.Length &&
				(mode != 5 || next.ExtensionWord == store.ExtensionWord);
			var reloadsFrame = false;
			var destination = (next.Opcode >> 9) & 7;
			if (!sameStore)
			{
				if ((next.Opcode & 0xF1C0) != 0x2040)
				{
					continue;
				}
				reloadsFrame = ((next.Opcode >> 3) & 7) == mode &&
					(next.Opcode & 7) == baseRegister && next.Length == store.Length &&
					(mode != 5 || next.ExtensionWord == store.ExtensionWord);
				var copiesStoredRegister = next.Length == 2 &&
					(next.Opcode & 0x3F) == (store.Opcode & 0x3F);
				if ((!reloadsFrame && !copiesStoredRegister) || destination == 7)
				{
					continue;
				}
			}
			if (HasInternalLabel(store) ||
				!CanFoldAcrossUnreferencedIlLabels(store.Offset, store.Offset + store.Length) ||
				HasFrameTransferBoundary(next) ||
				_assembler.TryGetInstructionEffects(store.Offset, out _) ||
				_assembler.TryGetInstructionEffects(next.Offset, out _) ||
				dataflow.GetAddressAliasBefore(store.Offset, baseRegister).Kind !=
					M68kAddressAliasKind.Stack)
			{
				continue;
			}
			if (sameStore)
			{
				// Same value/address/width and identical MOVE flags, including X.
				_buffer.RemoveBytes(next.Offset, next.Length);
				return true;
			}
			var redundantStores = new List<M68kEmittedInstruction>();
			if (destination != baseRegister)
			{
				var expectedStore = (store.Opcode & ~0x3F) | 8 | destination;
				var expectedOffset = next.Offset + next.Length;
				for (var repeatedIndex = index + 2; repeatedIndex < instructions.Count; repeatedIndex++)
				{
					var repeated = instructions[repeatedIndex];
					if (!repeated.IsDecoded || repeated.Opcode != expectedStore ||
						repeated.Length != store.Length || repeated.Offset != expectedOffset ||
						mode == 5 && repeated.ExtensionWord != store.ExtensionWord ||
						HasFrameTransferBoundary(repeated) ||
						_assembler.TryGetInstructionEffects(repeated.Offset, out _))
					{
						break;
					}
					redundantStores.Add(repeated);
					expectedOffset += repeated.Length;
				}
			}
			// The first store established the value and NZVC. MOVEA preserves
			// them, and each later store reproduces exactly those flags (not X).
			foreach (var redundant in redundantStores.AsEnumerable().Reverse())
			{
				_buffer.RemoveBytes(redundant.Offset, redundant.Length);
			}
			if (!reloadsFrame)
			{
				if (redundantStores.Count != 0) return true;
				continue;
			}
			_buffer.WriteWord(next.Offset,
				(ushort)(0x2040 | (destination << 9) | (store.Opcode & 0x3F)));
			if (next.Length > 2)
			{
				_buffer.RemoveBytes(next.Offset + 2, next.Length - 2);
			}
			return true;
		}
		return false;
	}

	private bool HasFrameTransferBoundary(M68kEmittedInstruction instruction) =>
		HasInternalLabel(instruction) || IsReferencedLabelAt(instruction.Offset) ||
		// Include the first byte: unlike the first store, these instructions
		// cannot have an independent entry that bypasses the established value.
		!CanFoldAcrossUnreferencedIlLabels(instruction.Offset - 1,
			instruction.Offset + instruction.Length);
}
