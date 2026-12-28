/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	// A root can be republished on the fallthrough path after a guard.
	// Keep the first write visible throughout. Only the duplicate can go,
	// and only while the stack, stored register and memory are unchanged.
	private bool TryDropRepeatedFrameStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var store = code[i];
		int source = store.Opcode & 15;
		if (source == 15 || !(store.Length == 2 && (store.Opcode & 0xFFF0) == 0x2E80 ||
				store.Length == 4 && (store.Opcode & 0xFFF0) == 0x2F40 && (store.ExtensionWord & 0x8001) == 0) ||
			!PlainOperand(store) || flow.GetAddressAliasBefore(store.Offset, 7).Kind != M68kAddressAliasKind.Stack)
			return false;
		for (int j = i + 1; j < code.Count && j <= i + 6; j++)
		{
			var op = code[j];
			var previous = code[j - 1];
			if (!op.IsDecoded || op.Offset != previous.Offset + previous.Length ||
				flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
				!HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j)) ||
				_assembler.TryGetInstructionEffects(op.Offset, out _) || HasInternalLabel(op)) return false;
			if (op.Kind == M68kInstructionKind.ConditionalBranch && (op.Opcode & 0xF000) == 0x6000 &&
				TryGetBranch(op.Offset, out _) && op.TargetOffset is int) continue;
			if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts)) return false;
			var effects = facts.Effects;
			if (op.Opcode == store.Opcode && op.Length == store.Length &&
				(op.Length == 2 || op.ExtensionWord == store.ExtensionWord))
			{
				int end = op.Offset + op.Length;
				if ((effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
					!CanDiscardFlags(code, j + 1, end, flow, effects.WritesConditions) ||
					previous.Length == 2 && previous.TargetOffset == end ||
					_assembler.HasRequestedAlignmentInRange(op.Offset, end) || RisksLoopPadding(end, op.Length))
					return false;
				MoveLabelsToOffset(op.Offset, end, end);
				_buffer.RemoveBytes(op.Offset, op.Length);
				return true;
			}
			if (effects.IsBarrier || effects.StackDelta != 0 || effects.WritesMemory != M68kMemorySet.None ||
				((effects.DefinesData | effects.DefinesAddress << 8) & (1 << source)) != 0 ||
				(effects.DefinesAddress & 0x80) != 0) return false;
		}
		return false;
	}

	private bool TryReuseFrameLoad(M68kInstructionDataflow dataflow)
	{
		var code = ExecutableCandidates(dataflow);
		for (int i = 0; i + 1 < code.Count; i++)
		{
			var load = code[i];
			if (TryDropRepeatedFrameStore(code, i, dataflow) ||
				TryForwardFrameAddressStore(code, i, dataflow) ||
				TryFoldFrameStoreAddress(code, i, dataflow) ||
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

	private bool TryFoldInitialStackStore(M68kInstructionDataflow flow)
	{
		var code = ExecutableCandidates(flow);
		for (int i = 0; i + 1 < code.Count; i++)
			if (TryFoldInitialStackStore(code, i, flow)) return true;
		return false;
	}

	// Reserve a stack slot at its first store. Register setup
	// can stay in place since SUBQ on A7 leaves all flags alone.
	// An initial clear is also dead if the same slot is overwritten
	// before any read, call, branch or other observable instruction.
	private bool TryFoldInitialStackStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var first = code[i];
		bool clearSlot = first.Opcode == 0x4297;
		if (first.Length != 2 || !clearSlot && first.Opcode is not (0x598F or 0x558F)) return false;
		bool full = first.Opcode != 0x558F;
		for (int j = i + 1; j < code.Count && j <= i + 4; j++)
		{
			var op = code[j];
			if (op.Length != 2) return false;
			int bits = op.Opcode;
			bool move = (bits & 15) != 15 && (full ? (bits & 0xFFF0) == 0x2E80 :
				(bits & 0xFFF0) == 0x3E80 || (bits & 0xFFF8) == 0x1E80);
			bool clear = full ? bits == 0x4297 : bits is 0x4257 or 0x4217;
			if (move || clear)
			{
				bool adjacent = !clearSlot && full && j == i + 1 && !_buffer.HasLabelAt(op.Offset);
				if ((adjacent ? !CanFoldOperands(first, op) :
						RisksLoopPadding(op.Offset + 2, 2) || !CanRewriteRegisterWindow(code, i, j, flow)) ||
					clearSlot && flow.GetAddressAliasBefore(first.Offset, 7).Kind != M68kAddressAliasKind.Stack)
					return false;
				if (!clearSlot) _buffer.WriteWord(op.Offset, bits + (clear ? 0x10 : 0x80));
				_buffer.RemoveBytes(first.Offset, 2);
				return true;
			}
			// MOVEQ and register MOVE.L / MOVEA.L. Neither the source
			// nor the destination may read or overwrite the old SP.
			if ((bits & 0xF100) != 0x7000 &&
				((bits & 0xF1F0) is not (0x2000 or 0x2040) || (bits & 15) == 15 || (bits & 0xFFC0) == 0x2E40))
				return false;
		}
		return false;
	}

	// Postincrement consumes a stack slot without changing any of
	// the flags of the load, arithmetic operation or clear. A byte on A7 occupies two bytes.
	private bool TryConsumeStackSlot(M68kEmittedInstruction read, M68kEmittedInstruction release)
	{
		if (release.Opcode is not (0x548F or 0x588F) || release.Length != 2 ||
			(read.Opcode & 63) != 0x17 || read.Length != 2) return false;
		int form = (read.Opcode & 0xFF00) is 0x4200 or 0x4A00 ? read.Opcode : read.Opcode & 0xF1FF;
		int step = form switch
		{
			0x1017 or 0x3017 or 0x3057 or 0x4217 or 0x4257 or 0x4A17 or 0x4A57 or
				0x8017 or 0x8057 or 0x9017 or 0x9057 or 0x90D7 or 0xB017 or 0xB057 or 0xB0D7 or
				0xC017 or 0xC057 or 0xD017 or 0xD057 or 0xD0D7 => 2,
			0x2017 or 0x2057 or 0x4297 or 0x4A97 or 0x8097 or 0x9097 or 0x91D7 or 0xB097 or 0xB1D7 or
				0xC097 or 0xD097 or 0xD1D7 => 4,
			_ => 0
		};
		// MOVEA, ADDA, SUBA and CMPA must not use A7 as the second operand.
		bool address = form is 0x2057 or 0x3057 || (form & 0xC0) == 0xC0;
		int end = release.Offset + 2;
		if (step != (release.Opcode >> 9 & 7) || address && (read.Opcode & 0x0E00) == 0x0E00 ||
			!CanFoldOperands(read, release) || RisksLoopPadding(end, 2) ||
			_assembler.HasRequestedAlignmentInRange(read.Offset + 1, end)) return false;
		_buffer.WriteWord(read.Offset, read.Opcode | 8);
		MoveLabelsToOffset(release.Offset, end, end);
		_buffer.RemoveBytes(release.Offset, 2);
		return true;
	}

	// Use a direct frame store when a private field address dies at
	// the write. Keep intervening register operations in program order.
	private bool TryFoldFrameStoreAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var store = code[i];
		int address = store.Opcode >> 9 & 7, end = store.Offset + 2;
		if ((store.Opcode & 0xF1F8) != 0x2080 || address == 7 || store.Length != 2 ||
			!PlainOperand(store) || !flow.TryGetFacts(store.Offset, out var output) ||
			(output.LiveAddressAfter & (1 << address)) != 0) return false;

		for (int j = i - 1; j >= 0 && j >= i - 4; j--)
		{
			var op = code[j];
			if (!CanFoldOperands(op, code[j + 1])) break;
			bool direct = op.Opcode == (0x41D7 | address << 9) && op.Length == 2;
			if (direct || op.Opcode == (0x41EF | address << 9) && op.Length == 4)
			{
				if (!direct && (op.ExtensionWord & 0x8001) != 0 || RisksLoopPadding(end, 2) ||
					_assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
					flow.GetAddressAliasBefore(op.Offset, 7).Kind != M68kAddressAliasKind.Stack) break;
				int start = op.Offset;
				for (int k = j + 1; k < i; k++)
					_buffer.WriteWord(code[k].Offset - op.Length, code[k].Opcode);
				if (direct) _buffer.WriteWord(end - 4, 0x2E80 | (store.Opcode & 7));
				else
				{
					_buffer.WriteWord(end - 6, 0x2F40 | (store.Opcode & 7));
					_buffer.WriteWord(end - 4, op.ExtensionWord);
				}
				MoveLabelsToOffset(start + 1, end, start);
				_buffer.RemoveBytes(end - 2, 2);
				return true;
			}
			if (op.Length != 2 || !flow.TryGetFacts(op.Offset, out var mid) ||
				mid.Effects is not { IsBarrier: false, StackDelta: 0, UsesAddress: 0, DefinesAddress: 0,
					ReadsMemory: M68kMemorySet.None, WritesMemory: M68kMemorySet.None }) break;
		}
		return false;
	}

	// Form a frame argument while initializing a run of longword slots.
	// The chosen An reaches its original LEA value on the last write.
	// Keep every access in order, including CLR reads and all CCR effects.
	private bool TryInitializeFrameArguments(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		if (i + 2 >= code.Count || !FrameLongStore(code[i], out int start)) return false;
		int limit = i + 1;
		while (limit < code.Count && limit < i + 16 &&
			FrameLongStore(code[limit], out int next) && next == start + 4 * (limit - i)) limit++;
		if (limit == i + 1) return false;

		int touched = 0, setup = -1, slots = 1;
		for (int j = limit; j < code.Count && j < limit + 9; j++)
		{
			var op = code[j];
			if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
				facts.Effects.IsBarrier || facts.Effects.StackDelta != 0 ||
				(facts.Effects.DefinesAddress & 128) != 0) break;
			int reg = op.Opcode >> 9 & 7;
			if ((op.Opcode & 0xF1FF) == 0x41EF && op.Length == 4 && reg != 7 &&
				(touched & (1 << reg)) == 0 && op.ExtensionWord >= start + slots * 4 &&
				op.ExtensionWord < start + (limit - i) * 4 && ((op.ExtensionWord - start) & 3) == 0)
			{
				setup = j;
				slots = (op.ExtensionWord - start) / 4 + 1;
			}
			touched |= facts.Effects.UsesAddress | facts.Effects.DefinesAddress;
		}
		int address;
		if (setup >= 0)
			address = code[setup].Opcode >> 9 & 7;
		else
		{
			// A new LEA only pays on processors which charge for
			// displacement words. Stay within volatile dead registers.
			slots = limit - i;
			if (_cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020) || slots < 3 ||
				!flow.TryGetFacts(code[limit - 1].Offset, out var after) ||
				(after.LiveAddressAfter & 3) == 3) return false;
			address = (after.LiveAddressAfter & 2) == 0 ? 1 : 0;
		}
		int last = setup >= 0 ? setup : limit - 1;
		if (!CanRewriteRegisterWindow(code, i, last, flow)) return false;
		int end = code[last].Offset + code[last].Length;
		int at = code[i].Offset;
		if (_assembler.HasReturnAddressInRange(at + 1, end) || RisksLoopPadding(end, slots * 2)) return false;
		_buffer.WriteWord(at, (start == 0 ? 0x41D7 : 0x41EF) | address << 9);
		if (start != 0) _buffer.WriteWord(at + 2, start);
		int write = at + code[i].Length;
		for (int n = 0; n < slots; n++)
		{
			int op = code[i + n].Opcode;
			bool step = n + 1 < slots;
			_buffer.WriteWord(write, op is 0x4297 or 0x42AF
				? (step ? 0x4298 : 0x4290) | address
				: (step ? 0x20C0 : 0x2080) | address << 9 | (op & 7));
			write += 2;
		}
		MoveLabelsToOffset(at + 2, code[i + slots - 1].Offset + 4, at);
		if (setup >= 0)
		{
			MoveLabelsToOffset(code[setup].Offset, end, end);
			_buffer.RemoveBytes(code[setup].Offset, 4);
		}
		if (slots > 2) _buffer.RemoveBytes(write, (slots - 2) * 2);
		return true;
	}

	private static bool FrameLongStore(M68kEmittedInstruction op, out int offset)
	{
		offset = 0;
		if (op.Length == 2) return op.Opcode == 0x4297 || (op.Opcode & 0xFFF8) == 0x2E80;
		offset = op.ExtensionWord;
		return op.Length == 4 && offset is > 0 and <= short.MaxValue && (offset & 1) == 0 &&
			(op.Opcode == 0x42AF || (op.Opcode & 0xFFF8) == 0x2F40);
	}

	// A long store to the stack sets the same flags as a reload into
	// its source. A register TST between them has no surviving effect.
	private bool TryRetainStackStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var store = code[i];
		if ((store.Opcode & 0xFFF8) is not (0x2E80 or 0x2F40)) return false;
		int j = i + 2;
		if (j >= code.Count || (code[i + 1].Opcode & 0xFFF8) != 0x4A80) return false;
		var load = code[j];
		int end = load.Offset + load.Length;
		if (load.Opcode != ((store.Length == 2 ? 0x2017 : 0x202F) | (store.Opcode & 7) << 9) ||
			load.Length != store.Length || store.Length == 4 && load.ExtensionWord != store.ExtensionWord ||
			RisksLoopPadding(end, end - code[i + 1].Offset) ||
			flow.GetAddressAliasBefore(store.Offset, 7).Kind != M68kAddressAliasKind.Stack ||
			!CanRewriteRegisterWindow(code, i, j, flow) ||
			_assembler.HasReturnAddressInRange(store.Offset + 1, end)) return false;
		MoveLabelsToOffset(code[i + 1].Offset, end, end);
		_buffer.RemoveBytes(code[i + 1].Offset, end - code[i + 1].Offset);
		return true;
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

	// A stored call result can be live in its new register while the
	// original register is dead. Use the original for the guard, leaving
	// both the stored value and its live copy intact.
	private bool TryCompareStoredCopy(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var copy = code[i];
		if (i + 2 >= code.Count || copy.Length != 2 || (copy.Opcode & 0xF1F8) != 0x2000) return false;
		int source = copy.Opcode & 7, saved = copy.Opcode >> 9 & 7;
		var store = code[i + 1];
		if (source == saved || store.Opcode != (0x2F40 | saved) || store.Length != 4 ||
			(store.ExtensionWord & 0x8001) != 0 || !PlainOperand(copy)) return false;
		var first = code[i + 2];
		int constant, last;
		if (first.Opcode == (0x0C80 | saved) && first.Length == 6)
		{
			constant = unchecked((int)first.ExtensionLong);
			last = i + 2;
		}
		else if (i + 3 < code.Count && first.Length == 2 &&
			(first.Opcode & 0xFF00) == (0x7000 | source << 9) &&
			code[i + 3].Opcode == (0xB080 | saved << 9 | source) && code[i + 3].Length == 2)
		{
			constant = unchecked((sbyte)first.Opcode);
			last = i + 3;
		}
		else return false;

		if (constant is < -8 or > 8 or 0 || !flow.TryGetFacts(code[last].Offset, out var facts) ||
			(facts.LiveDataAfter & (1 << source)) != 0 ||
			(facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
			constant < 0 && (facts.LiveConditionsAfter & M68kConditionCodeSet.Carry) != 0) return false;
		for (int j = i + 1; j <= last; j++)
		{
			var op = code[j];
			if (op.Offset != code[j - 1].Offset + code[j - 1].Length ||
				!PlainOperand(op) || flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
				!HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j))) return false;
		}
		int end = code[last].Offset + code[last].Length;
		if (RisksLoopPadding(end, end - first.Offset - 2) ||
			_assembler.HasRequestedAlignmentInRange(first.Offset + 1, end)) return false;
		_buffer.WriteWord(first.Offset, EncodeQuickDataRegisterAdjustment(source, -constant, wordSized: false));
		MoveLabelsToOffset(first.Offset + 2, end, end);
		_buffer.RemoveBytes(first.Offset + 2, end - first.Offset - 2);
		return true;
	}

	// Keep the stored data register available across a test or a
	// comparison. Only forward on an edge with a single predecessor,
	// after proving that neither the slot nor its register changed.
	private bool TryForwardGuardedFrameStore(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var store = code[i];
		if (store.Length != 4 || (store.Opcode & 0xFFF0) != 0x2F40 ||
			(store.ExtensionWord & 0x8001) != 0 || !PlainFrameAccess(store) ||
			flow.GetAddressAliasBefore(store.Offset, 7).Kind != M68kAddressAliasKind.Stack) return false;
		int source = store.Opcode & 15;
		// An address result left in a root slot is often reloaded into
		// a data register for a null test. Retain the GC-visible store.
		if (i + 1 < code.Count && code[i + 1].Offset == store.Offset + 4 &&
			Reuse(i, i + 1)) return true;
		for (int j = i + 1; j < code.Count && j <= i + 3; j++)
		{
			var op = code[j];
			if (op.Offset != code[j - 1].Offset + code[j - 1].Length || !op.IsDecoded ||
				flow.PredecessorsOf(j) is not [var prior] || prior != j - 1 ||
				!HasOnlyLocalEntries(op, code, flow.PredecessorsOf(j)) ||
				_assembler.TryGetInstructionEffects(op.Offset, out _) || HasInternalLabel(op)) return false;
			if (op.Kind == M68kInstructionKind.ConditionalBranch &&
				TryGetBranch(op.Offset, out _) && op.TargetOffset is int target)
				return j + 1 < code.Count && code[j + 1].Offset == op.Offset + op.Length && Reuse(j, j + 1) ||
					target > op.Offset && TryGetInstructionIndex(code, target, out int index) && Reuse(j, index);
			if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
				facts.Effects is not { IsBarrier: false, StackDelta: 0,
					ReadsMemory: M68kMemorySet.None, WritesMemory: M68kMemorySet.None } effects ||
				((effects.DefinesData | effects.DefinesAddress << 8) & (1 << source)) != 0 ||
				(effects.DefinesAddress & 0x80) != 0) return false;
		}
		return false;

		bool Reuse(int branch, int index)
		{
			var read = code[index];
			int end = read.Offset + read.Length;
			if (read.Length != 4 || (read.Opcode & 0xF1FF) != 0x202F ||
				read.ExtensionWord != store.ExtensionWord || !PlainFrameAccess(read) || HasInternalLabel(read) ||
				flow.PredecessorsOf(index) is not [var from] || from != branch ||
				!HasOnlyLocalEntries(read, code, flow.PredecessorsOf(index)) ||
				_assembler.HasRequestedAlignmentInRange(read.Offset, end)) return false;

			// With no intervening computation the MOVE to the slot has
			// already set the reload's NZVC, and Bcc preserves them.
			int destination = read.Opcode >> 9 & 7;
			if (source == destination && branch <= i + 1)
			{
				if (RisksLoopPadding(end, 4) || index == branch + 1 &&
					code[branch].Length == 2 && code[branch].TargetOffset == end) return false;
				MoveLabelsToOffset(read.Offset, end, end);
				_buffer.RemoveBytes(read.Offset, 4);
				return true;
			}
			if (RisksLoopPadding(end, 2)) return false;
			_buffer.WriteWord(read.Offset, source == destination ? 0x4A80 | source :
				0x2000 | destination << 9 | source);
			_buffer.RemoveBytes(read.Offset + 2, 2);
			return true;
		}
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
			var incoming = flow.PredecessorsOf(index);
			if (incoming is not [var from] || from != i + 1 || !HasOnlyLocalEntries(next, code, incoming) ||
				!PlainFrameAccess(next)) return false;

			// A field address may be needed for a later store. LEA
			// changes neither the value nor its flags. Keep the address
			// available while removing just the indirect reload.
			if ((next.Opcode & 0xF1FF) is 0x41EF or 0x41D7)
			{
				int address = next.Opcode >> 9 & 7;
				if (address == 7 || index + 1 >= code.Count || next.Length != load.Length ||
					next.Length == 4 && next.ExtensionWord != load.ExtensionWord) return false;
				var read = code[index + 1];
				if (read.Opcode != ((load.Opcode & 0xFE00) | 0x10 | address) || read.Length != 2 ||
					!CanFoldOperands(next, read) || flow.PredecessorsOf(index + 1) is not [var setup] ||
					setup != index) return false;
				next = read;
			}
			else if ((next.Opcode & 0xF1FF) != (load.Opcode & 0xF1FF) || next.Length != load.Length ||
				next.Length == 4 && next.ExtensionWord != load.ExtensionWord) return false;

			int end = next.Offset + next.Length;
			if (next.Offset == branch.Offset + branch.Length && end == target && branch.Length == 2 ||
				_assembler.HasRequestedAlignmentInRange(next.Offset, end) || RisksLoopPadding(end, next.Length))
				return false;
			// A zero comparison may leave the guarded value in a
			// different register. Load directly into the reload's
			// destination only if both old values die on both edges.
			int source = load.Opcode >> 9 & 7, destination = next.Opcode >> 9 & 7;
			bool compact = source != destination && load.Length == 4 && load.ExtensionWord == 0;
			int storeAt = -1;
			if (source != destination)
			{
				if (compact && (HasInternalLabel(load) ||
						_assembler.HasRequestedAlignmentInRange(load.Offset, branch.Offset) ||
						RisksLoopPadding(branch.Offset, 2)) ||
					!flow.TryGetFacts(load.Offset, out var facts) ||
					(facts.LiveDataAfter & (1 << source | 1 << destination)) != 0) return false;
				if (compact) storeAt = FindStackStore();
				_buffer.WriteWord(load.Offset, (compact ? 0x2017 : load.Opcode & 0xF1FF) | destination << 9);
			}
			MoveLabelsToOffset(next.Offset, end, end);
			_buffer.RemoveBytes(next.Offset, next.Length);
			// Encode the new load in its shortest form in the same rewrite.
			if (compact) _buffer.RemoveBytes(load.Offset + 2, 2);
			if (storeAt >= 0)
			{
				_buffer.WriteWord(storeAt, 0x2E80 | (_buffer.ReadWord(storeAt) & 7));
				_buffer.RemoveBytes(storeAt + 2, 2);
			}
			return true;
		}

		// Compact the matching store as well so the branch that
		// skips the reload also benefits in bounded mode.
		int FindStackStore()
		{
			for (int j = i - 1; j >= 0 && j >= i - 8; j--)
			{
				var store = code[j];
				if (store.Kind != M68kInstructionKind.Normal ||
					store.Offset + store.Length != code[j + 1].Offset ||
					!flow.TryGetFacts(store.Offset, out var before) ||
					(before.Effects.DefinesAddress & 0x80) != 0) break;
				if (store.Length == 4 && (store.Opcode & 0xFFF8) == 0x2F40 && store.ExtensionWord == 0)
					return PlainFrameAccess(store) && !HasInternalLabel(store) &&
						!_assembler.HasRequestedAlignmentInRange(store.Offset, load.Offset) ? store.Offset : -1;
			}
			return -1;
		}

		static bool FrameRead(M68kEmittedInstruction op) =>
			(op.Opcode & 0xF1FF) == 0x2017 && op.Length == 2 ||
			(op.Opcode & 0xF1FF) == 0x202F && op.Length == 4 && (op.ExtensionWord & 0x8001) == 0;
	}

	// An address copy and a constant adjustment can be one LEA.
	// ADDQ/SUBQ on An update the full address without changing CCR.
	private bool TryFoldAddressStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var address = code[i];
		var step = code[i + 1];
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
		// Canonical frame operands also expose matching field accesses.
		if (source == dest && address.Length == 2 && step.Length == 2 &&
			CanFoldOperands(address, step) && !_assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) &&
			!RisksLoopPadding(end, 2))
		{
			_buffer.RemoveBytes(address.Offset, 2);
			return true;
		}
		if (cut == 0 && _cpu == M68kCpuTarget.M68020 && (source != 7 || !FeedsFrameAccess()) ||
			displacement is < short.MinValue or > short.MaxValue ||
			!CanFoldOperands(address, step) || _assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) ||
			cut > 0 && RisksLoopPadding(end, cut)) return false;
		MoveLabelsToOffset(address.Offset + 1, end, address.Offset);
		_buffer.WriteWord(address.Offset, (size == 4 ? 0x41E8 : 0x2048) | dest << 9 | source);
		if (size == 4) _buffer.WriteWord(address.Offset + 2, unchecked((ushort)displacement));
		if (cut > 0) _buffer.RemoveBytes(address.Offset + size, cut);
		return true;

		bool FeedsFrameAccess()
		{
			for (int n = i + 2; n <= i + 5 && n < code.Count; n++)
			{
				var op = code[n];
				if (!CanFoldOperands(code[n - 1], op)) return false;
				if ((op.Opcode & 0xF1FF) == (0x2010 | dest) ||
					(op.Opcode & 0xFFF8) == (0x2080 | dest << 9)) return true;
				if (op.Length != 2 || !flow.TryGetFacts(op.Offset, out var f) ||
					f.Effects is not { IsBarrier: false, StackDelta: 0, UsesAddress: 0, DefinesAddress: 0,
						ReadsMemory: M68kMemorySet.None, WritesMemory: M68kMemorySet.None }) return false;
			}
			return false;
		}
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
