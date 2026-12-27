/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private bool TryReuseFrameLoad(M68kInstructionDataflow dataflow)
	{
		var code = ExecutableCandidates(dataflow);
		for (int i = 0; i + 1 < code.Count; i++)
		{
			var load = code[i];
			if (TryForwardFrameAddressStore(code, i, dataflow) ||
				TryReuseGuardedFrameLoad(code, i, dataflow)) return true;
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

	// Field lowering can leave an IL position on the displacement
	// word. Accept only markers that can move with the instruction.
	private bool PlainFrameAccess(M68kEmittedInstruction op) =>
		op.IsDecoded && op.Kind == M68kInstructionKind.Normal && !HasAddressFixup(op) &&
		!_assembler.TryGetInstructionEffects(op.Offset, out _) &&
		!_assembler.HasReturnAddressInRange(op.Offset + 1, op.Offset + op.Length) &&
		CanFoldAcrossUnreferencedIlLabels(op.Offset, op.Offset + op.Length);

	// A store through LEA d(A7),An can be followed by a direct reload
	// of d(A7). Trace the address back to its definition in the same
	// block. Neither the pointer nor the frame base may have changed.
	private bool TryForwardFrameAddressStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var store = code[i];
		var reload = code[i + 1];
		int address = store.Opcode >> 9 & 7;
		if (address == 7 || (store.Opcode & 0xF1F8) != 0x2080 || store.Length != 2 ||
			(reload.Opcode & 0xF1FF) != 0x202F || reload.Length != 4 ||
			(reload.ExtensionWord & 0x8001) != 0 || !PlainOperand(store) || !PlainFrameAccess(reload) ||
			store.Offset + store.Length != reload.Offset) return false;
		int end = reload.Offset + reload.Length;
		bool same = (reload.Opcode >> 9 & 7) == (store.Opcode & 7);
		if (RisksLoopPadding(end, same ? 4 : 2) ||
			_assembler.HasRequestedAlignmentInRange(reload.Offset, end)) return false;
		for (int j = i - 1; j >= 0 && j >= i - 5; j--)
		{
			var op = code[j];
			if (!PlainOperand(op) || op.Offset + op.Length != code[j + 1].Offset) break;
			if (op.Opcode == (0x41EF | address << 9) && op.ExtensionWord == reload.ExtensionWord)
			{
				if (!CanFoldAcrossUnreferencedIlLabels(op.Offset, end) ||
					_assembler.HasReturnAddressInRange(op.Offset + 1, end)) break;
				// MOVE.L to memory and the register copy set identical NZVC.
				if (!same)
					_buffer.WriteWord(reload.Offset, (reload.Opcode & 0xFFC0) | (store.Opcode & 7));
				MoveLabelsToOffset(reload.Offset + 1, end, reload.Offset);
				_buffer.RemoveBytes(reload.Offset + (same ? 0 : 2), same ? 4 : 2);
				return true;
			}
			if (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
				facts.Effects.StackDelta != 0 || (facts.Effects.DefinesAddress & (128 | 1 << address)) != 0)
				break;
		}
		return false;
	}

	// Bcc consumes the flags from a frame load and changes neither
	// the register nor the flags. A private successor can reuse both.
	private bool TryReuseGuardedFrameLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var load = code[i];
		var branch = code[i + 1];
		if (branch.Kind != M68kInstructionKind.ConditionalBranch ||
			branch.TargetOffset is not int target || !branch.IsDecoded ||
			!FrameRead(load) || !PlainFrameAccess(load) ||
			load.Offset + load.Length != branch.Offset || !TryGetBranch(branch.Offset, out _) ||
			_assembler.TryGetInstructionEffects(branch.Offset, out _) ||
			HasInternalLabel(branch) || !HasOnlyLocalEntries(branch, code, flow.PredecessorsOf(i + 1)) ||
			flow.PredecessorsOf(i + 1) is not [var prior] || prior != i ||
			flow.GetAddressAliasBefore(load.Offset, 7).Kind != M68kAddressAliasKind.Stack) return false;

		return i + 2 < code.Count && code[i + 2].Offset == branch.Offset + branch.Length && Reuse(i + 2) ||
			target > branch.Offset && TryGetInstructionIndex(code, target, out int index) && Reuse(index);

		bool Reuse(int index)
		{
			var next = code[index];
			int end = next.Offset + next.Length;
			var incoming = flow.PredecessorsOf(index);
			if (next.Opcode != load.Opcode || next.Length != load.Length ||
				next.Length == 4 && next.ExtensionWord != load.ExtensionWord || !PlainFrameAccess(next) ||
				incoming is not [var from] || from != i + 1 || !HasOnlyLocalEntries(next, code, incoming) ||
				index == i + 2 && end == target && branch.Length == 2 ||
				_assembler.HasRequestedAlignmentInRange(next.Offset, end) || RisksLoopPadding(end, next.Length))
				return false;
			MoveLabelsToOffset(next.Offset, end, end);
			_buffer.RemoveBytes(next.Offset, next.Length);
			return true;
		}

		static bool FrameRead(M68kEmittedInstruction op) =>
			(op.Opcode & 0xF1FF) == 0x2017 && op.Length == 2 ||
			(op.Opcode & 0xF1FF) == 0x202F && op.Length == 4 && (op.ExtensionWord & 0x8001) == 0;
	}

	// An address copy and a constant adjustment can be one LEA.
	// ADDQ/SUBQ on An update the full address without changing CCR.
	private bool TryFoldAddressStep(M68kEmittedInstruction address, M68kEmittedInstruction step)
	{
		int kind = address.Opcode & 0xF1F8;
		if (kind is not (0x41D0 or 0x41E8 or 0x2048)) return false;
		int dest = address.Opcode >> 9 & 7, source = address.Opcode & 7;
		if (dest == 7 || address.Length != (kind == 0x41E8 ? 4 : 2)) return false;
		int delta;
		if ((step.Opcode & 0xF0F8) is 0x5048 or 0x5088 && (step.Opcode & 7) == dest && step.Length == 2)
		{
			int count = step.Opcode >> 9 & 7;
			delta = (count == 0 ? 8 : count) * ((step.Opcode & 256) == 0 ? 1 : -1);
		}
		else if (step.Opcode == (0xD0FC | dest << 9) && step.Length == 4)
			delta = (short)step.ExtensionWord;
		else return false;
		int displacement = delta + (kind == 0x41E8 ? (short)address.ExtensionWord : 0);
		int end = step.Offset + step.Length;
		int size = displacement == 0 ? 2 : 4;
		int cut = end - address.Offset - size;
		// A two-word pair ties LEA d16 on the 68020. When both
		// registers coincide, the leading copy can disappear instead.
		if (source == dest && address.Length == 2 && step.Length == 2 &&
			CanFoldOperands(address, step) && !_assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) &&
			!RisksLoopPadding(end, 2))
		{
			_buffer.RemoveBytes(address.Offset, 2);
			return true;
		}
		if (cut == 0 && _cpu == M68kCpuTarget.M68020 ||
			displacement is < short.MinValue or > short.MaxValue ||
			!CanFoldOperands(address, step) || _assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) ||
			cut > 0 && RisksLoopPadding(end, cut)) return false;
		MoveLabelsToOffset(address.Offset + 1, end, address.Offset);
		_buffer.WriteWord(address.Offset, (size == 4 ? 0x41E8 : 0x2048) | dest << 9 | source);
		if (size == 4) _buffer.WriteWord(address.Offset + 2, unchecked((ushort)displacement));
		if (cut > 0) _buffer.RemoveBytes(address.Offset + size, cut);
		return true;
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
