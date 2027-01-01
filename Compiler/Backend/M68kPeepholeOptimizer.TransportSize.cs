/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private bool TryRemoveGeneratedTransport(M68kInstructionDataflow dataflow)
	{
		if (!_assembler.GeneratedTransportRegistersOnly && TryCompactPrivateStackCopies(dataflow)) return true;
		if (_assembler.GeneratedCodeSizeOptions?.RemoveRedundantTransport != true) return false;
		if (TryFoldCopiedArgumentBitTest(dataflow)) return true;
		if (TryFoldMaterializedConditionBranch(dataflow)) return true;
		if (TryFoldLongConstantCompare(dataflow)) return true;
		if (TryFoldMaskedWordCompare(dataflow)) return true;
		if (TryFoldByteLoadBitTest(dataflow)) return true;
		if (TryFoldAbsolutePollingFence(dataflow)) return true;
		if (TryBypassPollingAddressReload(dataflow)) return true;
		if (TryRemoveRepeatedConstantAddress(dataflow)) return true;
		if ((_assembler.GeneratedTransportRegistersOnly ||
			_assembler.GeneratedCodeSizeOptions is { OptimizeRomRegisterTransfers: true, SizeFirstCosts: true })
			&& TryRemoveApplicationDeadRegisterMoves(dataflow)) return true;
		if (TryKeepBitChangeInSourceRegister(dataflow) || TryForwardGeneratedRegisterCopies(dataflow) ||
			TryRemoveGeneratedZeroOperandTransport(dataflow)) return true;
		var instructions = dataflow.Instructions;
		for (var i = 0; i < instructions.Count; i++)
		{
			var move = instructions[i];
			if (!move.IsDecoded || !GeneratedSizeEligible(move.Offset, move.Offset + move.Length) ||
				HasInternalLabel(move) || _assembler.TryGetInstructionEffects(move.Offset, out _)) continue;
			var family = move.Opcode & 0xF000;
			// A self-move at an entry remains equivalent after retargeting that entry
			// to the next instruction. RemoveBytes preserves labels at the start.
			var selfStack = move.Length == 6 && family is 0x1000 or 0x2000 or 0x3000 &&
				(move.Opcode & 0x1FF) == 0x16F && (move.Opcode >> 9 & 7) == 7 &&
				_buffer.ReadWord(move.Offset + 2) == _buffer.ReadWord(move.Offset + 4);
			if (!_assembler.GeneratedTransportRegistersOnly && selfStack && dataflow.TryGetFacts(move.Offset, out var selfFacts))
			{
				if ((selfFacts.Effects.WritesConditions & selfFacts.LiveConditionsAfter) == 0)
				{
					_buffer.RemoveBytes(move.Offset, move.Length);
					RecordGeneratedTransportRewrite(move.Length);
				}
				else
				{
					// A private self-store changes no bytes. TST keeps its exact
					// NZVC result and preserves X, using only one displacement.
					var size = family == 0x1000 ? 0 : family == 0x3000 ? 0x40 : 0x80;
					_buffer.WriteWord(move.Offset, (ushort)(0x4A2F | size));
					_buffer.RemoveBytes(move.Offset + 4, 2);
					RecordGeneratedTransportRewrite(2);
				}
				return true;
			}
			if (i + 1 == instructions.Count) continue;
			var next = instructions[i + 1];
			if (!next.IsDecoded || next.Offset != move.Offset + move.Length ||
				!GeneratedSizeEligible(move.Offset, next.Offset + next.Length) || HasFrameTransferBoundary(next) ||
				_assembler.TryGetInstructionEffects(next.Offset, out _)) continue;
			// Only full MOVE.L register definitions qualify. Partial writes use the
			// old upper bits. MOVE and MOVEQ preserve X and replace NZVC completely.
			var fullRegisterMove = move.Length == 2 && (move.Opcode & 0xF1C0) == 0x2000 &&
				(move.Opcode >> 3 & 7) <= 1;
			if (fullRegisterMove && dataflow.TryGetFacts(next.Offset, out var nextFacts))
			{
				var destination = move.Opcode >> 9 & 7;
				var fullNext = next.Length == 2 && ((next.Opcode & 0xF1C0) == 0x2000 && (next.Opcode >> 3 & 7) <= 1 || (next.Opcode & 0xF100) == 0x7000) &&
					(next.Opcode >> 9 & 7) == destination;
				if (fullNext && (nextFacts.Effects.UsesData & (1 << destination)) == 0 &&
					nextFacts.Effects.ReadsConditions == 0)
				{
					_buffer.RemoveBytes(move.Offset, move.Length);
					RecordGeneratedTransportRewrite(move.Length);
					return true;
				}
			}
			if (_assembler.GeneratedTransportRegistersOnly) continue;
			// MOVE.[L/W/B] private-SP-slot,Rn; MOVE same Rn,same slot.
			// The first MOVE already established identical NZVC; MOVEA does not,
			// so require dead flags for its writeback. No alternative store entry.
			if (family is not (0x1000 or 0x2000 or 0x3000) ||
				(move.Opcode >> 6 & 7) > 1 || family == 0x1000 && (move.Opcode >> 6 & 7) == 1 ||
				(move.Opcode & 7) != 7 || (move.Opcode >> 3 & 7) is not (2 or 5)) continue;
			var mode = move.Opcode >> 3 & 7;
			if (move.Length != (mode == 5 ? 4 : 2) || next.Length != move.Length ||
				(next.Opcode & 0xF000) != family || (next.Opcode >> 9 & 7) != 7 ||
				(next.Opcode >> 6 & 7) != mode || (next.Opcode & 7) != (move.Opcode >> 9 & 7) ||
				(next.Opcode >> 3 & 7) != (move.Opcode >> 6 & 7) ||
				mode == 5 && next.ExtensionWord != move.ExtensionWord ||
				!dataflow.TryGetFacts(next.Offset, out var storeFacts) ||
				(move.Opcode >> 6 & 7) == 1 && (storeFacts.Effects.WritesConditions & storeFacts.LiveConditionsAfter) != 0)
				continue;
			_buffer.RemoveBytes(next.Offset, next.Length);
			RecordGeneratedTransportRewrite(next.Length);
			return true;
		}
		return false;
	}

	private bool TryRemoveApplicationDeadRegisterMoves(M68kInstructionDataflow dataflow)
	{
		// The general dead-instruction pass rejects any method with a branch or
		// call. Here the generated method gate excludes EH/GC-sensitive frames,
		// and we only delete decoded, register-only MOVE/MOVEA/MOVEQ instructions.
		// All normal CFG successors, ABI registers and condition codes stay live.
		var code = dataflow.Instructions;
		for (int i = 0; i < code.Count; i++)
		{
			var move = code[i];
			var family = move.Opcode & 0xF000;
			var registerMove = family is 0x1000 or 0x2000 or 0x3000 &&
				(move.Opcode >> 3 & 7) <= 1 && (move.Opcode >> 6 & 7) <= 1;
			var moveQuick = (move.Opcode & 0xF100) == 0x7000;
			if (!move.IsDecoded || move.Length != 2 || (!registerMove && !moveQuick) ||
				move.Kind != M68kInstructionKind.Normal ||
				!GeneratedSizeEligible(move.Offset, move.Offset + move.Length) ||
				HasInternalLabel(move) || IsReferencedLabelAt(move.Offset) ||
				_assembler.HasReturnAddressInRange(move.Offset, move.Offset + move.Length) ||
				!CanFoldAcrossUnreferencedIlLabels(move.Offset, move.Offset + move.Length, allowUnreferencedMarkers: true) ||
				_assembler.TryGetInstructionEffects(move.Offset, out _) ||
				!dataflow.TryGetFacts(move.Offset, out var facts)) continue;
			var effects = facts.Effects;
			if (!effects.CanRemoveWhenOutputsDead || effects.IsBarrier ||
				(effects.DefinesData & facts.LiveDataAfter) != 0 ||
				(effects.DefinesAddress & facts.LiveAddressAfter) != 0 ||
				(effects.WritesConditions & facts.LiveConditionsAfter) != 0 && !RepeatsFlags(i) ||
				effects.ReadsMemory != M68kMemorySet.None || effects.WritesMemory != M68kMemorySet.None ||
				effects.StackDelta != 0 || (effects.DefinesAddress & 0x80) != 0) continue;
			_buffer.RemoveBytes(move.Offset, move.Length);
			RecordGeneratedTransportRewrite(move.Length);
			return true;
		}
		return false;

		// A branch can use the flags from the preceding full-width
		// producer. The second MOVE may be dead except for those flags.
		bool RepeatsFlags(int i)
		{
			if (i == 0 || (code[i].Opcode & 0xF1F8) != 0x2000 ||
				dataflow.PredecessorsOf(i) is not [var prior] || prior != i - 1 ||
				!HasOnlyLocalEntries(code[i], code, dataflow.PredecessorsOf(i))) return false;
			var set = code[i - 1];
			return set.Offset + set.Length == code[i].Offset && PlainOperand(set) &&
				GeneratedSizeEligible(set.Offset, code[i].Offset + 2) &&
				SuppliesTestFlags(set.Opcode, code[i].Opcode & 7, 2);
		}
	}

	private void RecordGeneratedTransportRewrite(int bytes) => _assembler.RecordCodeSizeRewrite(
		_assembler.GeneratedTransportRegistersOnly ? nameof(M68kCodeSizeOptions.RemoveApplicationRegisterMoves) :
		nameof(M68kCodeSizeOptions.RemoveRedundantTransport), bytes);

	private bool TryBypassPollingAddressReload(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (int i = 0; i + 2 < instructions.Count; i++)
		{
			var address = instructions[i]; var test = instructions[i + 1]; var branch = instructions[i + 2];
			int register = address.Opcode >> 9 & 7;
			if (!address.IsDecoded || !test.IsDecoded || !branch.IsDecoded ||
				(address.Opcode & 0xF1FF) != 0x207C || address.Length != 6 || register == 7 ||
				test.Opcode != (0x0810 | register) || test.Length != 4 || test.ExtensionWord >= 8 ||
				(branch.Opcode & 0xFF00) != 0x6600 || branch.TargetOffset != address.Offset ||
				test.Offset != address.Offset + 6 || branch.Offset != test.Offset + 4 ||
				!GeneratedSizeEligible(address.Offset, branch.Offset + branch.Length) ||
				HasAddressFixup(address) || HasAddressFixup(test) ||
				HasInternalLabel(address) || HasInternalLabel(branch) ||
				!CanFoldAcrossUnreferencedIlLabels(test.Offset, test.Offset + test.Length, allowUnreferencedMarkers: true) ||
				_assembler.TryGetInstructionEffects(address.Offset, out _) ||
				_assembler.TryGetInstructionEffects(test.Offset, out _) ||
				_assembler.TryGetInstructionEffects(branch.Offset, out _) ||
				!TryGetBranch(branch.Offset, out var fixup)) continue;
			// BTST does not change An. Only this backedge skips the constant load;
			// every existing external/forward entry still executes it. Keep each
			// byte read, including MMIO, and every condition-code effect intact.
			string target = $"generated:poll-address:{branch.Offset:X}";
			int suffix = 0;
			while (_buffer.Labels.ContainsKey(target)) target = $"generated:poll-address:{branch.Offset:X}:{++suffix}";
			_buffer.Labels.Add(target, test.Offset);
			int index = _buffer.Branches.IndexOf(fixup);
			_buffer.Branches[index] = fixup with { Target = target };
			_referencedLabelNames.Add(target);
			_unrelocatableLabelNames.Add(target);
			RecordGeneratedTransportRewrite(0);
			return true;
		}
		return false;
	}

	private bool TryRemoveRepeatedConstantAddress(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (int i = 0; i < instructions.Count; i++)
		{
			var first = instructions[i];
			if (!first.IsDecoded || (first.Opcode & 0xF1FF) != 0x207C || first.Length != 6 ||
				(first.Opcode >> 9 & 7) == 7 || HasAddressFixup(first) || HasInternalLabel(first) ||
				_assembler.TryGetInstructionEffects(first.Offset, out _)) continue;
			int mask = 1 << (first.Opcode >> 9 & 7);
			for (int j = i + 1; j < instructions.Count; j++)
			{
				var next = instructions[j];
				bool conditionalExit = next.Kind == M68kInstructionKind.ConditionalBranch &&
					(next.Opcode & 0xF000) == 0x6000 && (next.Opcode >> 8 & 15) >= 2;
				if (!next.IsDecoded || (next.Kind != M68kInstructionKind.Normal && !conditionalExit) ||
					IsReferencedLabelAt(next.Offset) || HasInternalLabel(next) ||
					!CanFoldAcrossUnreferencedIlLabels(next.Offset - 1, next.Offset + next.Length, allowUnreferencedMarkers: true) ||
					!LoopRangeEligible(first.Offset, next.Offset + next.Length) ||
					_assembler.TryGetInstructionEffects(next.Offset, out _) ||
					!dataflow.TryGetFacts(next.Offset, out var facts) || (facts.Effects.IsBarrier && !conditionalExit)) break;
				// An outgoing Bcc preserves the register on its fall-through edge.
				// Any incoming target before a later reload still stops the scan.
				if (next.Opcode == first.Opcode && next.Length == 6 &&
					next.ExtensionLong == first.ExtensionLong && !HasAddressFixup(next) &&
					!RisksLoopPadding(next.Offset + next.Length, next.Length))
				{
					// If both bases can disappear, keep the direct operands
					// when they save the same space or more. The 040 and 060
					// can issue the two accesses without a separate MOVEA.
					if (TrySelectFixedAccess(instructions, i, dataflow, out var left) &&
						TrySelectFixedAccess(instructions, j, dataflow, out var right) &&
						(left.Saved + right.Saved >= next.Length ||
							_cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060)) break;
					// MOVEA does not change CCR. Keep all accesses in order,
					// including repeated writes to the same device register.
					_buffer.RemoveBytes(next.Offset, next.Length);
					RecordGeneratedTransportRewrite(next.Length);
					return true;
				}
				if ((facts.Effects.DefinesAddress & mask) != 0) break;
			}
		}
		return false;
	}

	private bool TryFoldByteLoadBitTest(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (int i = 0; i + 1 < instructions.Count; i++)
		{
			var read = instructions[i]; var test = instructions[i + 1];
			int mode = read.Opcode >> 3 & 7, ea = read.Opcode & 63, register = read.Opcode >> 9 & 7;
			// The register form of BTST #7 can fold with a following Scc into
			// DBcc. Keeping that form is smaller than materializing a memory BTST.
			bool followsWithSet = i + 2 < instructions.Count &&
				(instructions[i + 2].Opcode & 0xF0F8) == 0x50C0;
			if (!read.IsDecoded || !test.IsDecoded || (read.Opcode & 0xF1C0) != 0x1000 ||
				!(mode is 2 or 5 || mode == 7 && (ea & 7) <= 1) ||
				test.Opcode != (0x0800 | register) || test.Length != 4 || test.ExtensionWord >= 8 ||
				test.ExtensionWord == 7 && followsWithSet ||
				test.Offset != read.Offset + read.Length || HasAddressFixup(read) || HasAddressFixup(test) ||
				HasInternalLabel(read) || HasInternalLabel(test) || IsReferencedLabelAt(test.Offset) ||
				!CanFoldAcrossUnreferencedIlLabels(test.Offset - 1, test.Offset + test.Length, allowUnreferencedMarkers: true) ||
				!GeneratedSizeEligible(read.Offset, test.Offset + test.Length) ||
				_assembler.TryGetInstructionEffects(read.Offset, out _) || _assembler.TryGetInstructionEffects(test.Offset, out _) ||
				!dataflow.TryGetFacts(test.Offset, out var facts) || (facts.LiveDataAfter & (1 << register)) != 0 ||
				(facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) != 0)
				continue;
			// BTST memory performs the same single byte read, including MMIO.
			// Z comes from the tested bit; the removed MOVE's NVC must be dead.
			var zero = i == 0 ? default : instructions[i - 1];
			bool removeZero = i != 0 && zero.IsDecoded && zero.Opcode == (0x7000 | register << 9) && zero.Length == 2 &&
				zero.Offset + 2 == read.Offset && !HasInternalLabel(zero) &&
				!_assembler.TryGetInstructionEffects(zero.Offset, out _) &&
				GeneratedSizeEligible(zero.Offset, test.Offset + test.Length);
			var extensions = new ushort[(read.Length - 2) / 2];
			for (int n = 0; n < extensions.Length; n++) extensions[n] = (ushort)_buffer.ReadWord(read.Offset + 2 + n * 2);
			_buffer.WriteWord(read.Offset, (ushort)(0x0800 | ea));
			_buffer.WriteWord(read.Offset + 2, test.ExtensionWord);
			for (int n = 0; n < extensions.Length; n++) _buffer.WriteWord(read.Offset + 4 + n * 2, extensions[n]);
			_buffer.RemoveBytes(read.Offset + read.Length + 2, 2);
			// The byte load overwrote its flags and the tested temporary is dead.
			if (removeZero) _buffer.RemoveBytes(zero.Offset, 2);
			RecordGeneratedTransportRewrite(removeZero ? 4 : 2);
			return true;
		}
		return false;
	}

	private bool TryCompactPrivateStackCopies(M68kInstructionDataflow dataflow)
	{
		if (_assembler.GeneratedCodeSizeOptions?.CompactPrivateStackCopies != true) return false;
		var instructions = dataflow.Instructions;
		for (var i = 0; i + 1 < instructions.Count; i++)
		{
			var load = instructions[i];
			var store = instructions[i + 1];
			var family = load.Opcode & 0xF000;
			var bank = load.Opcode >> 6 & 7;
			var register = load.Opcode >> 9 & 7;
			if (!load.IsDecoded || !store.IsDecoded || family is not (0x1000 or 0x2000 or 0x3000) ||
				load.Length != 4 || store.Length != 4 || store.Offset != load.Offset + 4 ||
				(load.Opcode & 0x3F) != 0x2F || bank > 1 || family == 0x1000 && bank == 1 ||
				bank == 1 && (family != 0x2000 || register == 7) ||
				(store.Opcode & 0xF000) != family || (store.Opcode >> 6 & 7) != 5 ||
				(store.Opcode >> 9 & 7) != 7 || (store.Opcode & 0x3F) != (bank << 3 | register) ||
				unchecked((short)load.ExtensionWord) < 0 || unchecked((short)store.ExtensionWord) < 0 ||
				HasInternalLabel(load) || HasFrameTransferBoundary(store) ||
				!GeneratedSizeEligible(load.Offset, store.Offset + store.Length) ||
				_assembler.TryGetInstructionEffects(load.Offset, out _) ||
				_assembler.TryGetInstructionEffects(store.Offset, out _) ||
				!dataflow.TryGetFacts(store.Offset, out var facts) ||
				((bank == 1 ? facts.LiveAddressAfter : facts.LiveDataAfter) & (1 << register)) != 0) continue;
			// MOVE memory-to-memory reads before writing and establishes identical
			// NZVC while preserving X. Address-register word sign extension is excluded.
			_buffer.WriteWord(load.Offset, (ushort)(family | 7 << 9 | 5 << 6 | 0x2F));
			_buffer.WriteWord(load.Offset + 4, store.ExtensionWord);
			_buffer.RemoveBytes(load.Offset + 6, 2);
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.CompactPrivateStackCopies), 2);
			return true;
		}
		return false;
	}
}
