/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/
namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private bool TryCleanupApplicationArithmetic(M68kInstructionDataflow dataflow)
	{
		if (!_assembler.GeneratedTransportRegistersOnly && _assembler.GeneratedCodeSizeOptions?.OptimizeRomRegisterTransfers != true) return false;
		var options = _assembler.GeneratedCodeSizeOptions;
		if (options is null || !(options.RemoveApplicationDeadArithmetic ||
			options.TrackApplicationNarrowValues || options.FoldApplicationMemoryOperands)) return false;
		// Scoped analysis has no successors for exits outside the decoded CFG.
		// Do not interpret those missing edges (including computed jumps) as dead.
		var offsets = dataflow.Instructions.Select(instruction => instruction.Offset).ToHashSet();
		var closedFlow = !dataflow.Instructions.Any(instruction =>
			instruction.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc &&
			(instruction.ExternalTarget || instruction.TargetOffset is not { } target || !offsets.Contains(target)));
		return closedFlow && options.RemoveApplicationDeadArithmetic && TryRemoveApplicationDeadArithmetic(dataflow) ||
			options?.TrackApplicationNarrowValues == true && TryTrackApplicationNarrowValues(dataflow) ||
			options?.FoldApplicationMemoryOperands == true && TryFoldApplicationMemoryOperands(dataflow);
	}

	private bool ApplicationArithmeticCandidate(M68kEmittedInstruction instruction) =>
		instruction.IsDecoded && instruction.Kind == M68kInstructionKind.Normal &&
		GeneratedSizeEligible(instruction.Offset, instruction.Offset + instruction.Length) &&
		!HasAddressFixup(instruction) &&
		!HasInternalLabel(instruction) && !IsReferencedLabelAt(instruction.Offset) &&
		!_assembler.HasReturnAddressInRange(instruction.Offset, instruction.Offset + instruction.Length) &&
		!_assembler.TryGetInstructionEffects(instruction.Offset, out _) &&
		CanFoldAcrossUnreferencedIlLabels(instruction.Offset, instruction.Offset + instruction.Length,
			allowUnreferencedMarkers: true);

	private bool TryRemoveApplicationDeadArithmetic(M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			// MOVE remains controlled by the independent transport policy. Only
			// decoded, non-trapping computations with no memory/stack effects qualify.
			var family = instruction.Opcode & 0xF000;
			if (family is 0x1000 or 0x2000 or 0x3000 or 0x7000 ||
				!ApplicationArithmeticCandidate(instruction) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts)) continue;
			var effects = facts.Effects;
			if (!effects.CanRemoveWhenOutputsDead || effects.IsBarrier ||
				(effects.DefinesData | effects.DefinesAddress) == 0 ||
				(effects.DefinesData & facts.LiveDataAfter) != 0 ||
				(effects.DefinesAddress & facts.LiveAddressAfter) != 0 ||
				(effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
				effects.ReadsMemory != M68kMemorySet.None || effects.WritesMemory != M68kMemorySet.None ||
				effects.StackDelta != 0 || (effects.DefinesAddress & 0x80) != 0) continue;
			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.RemoveApplicationDeadArithmetic), instruction.Length);
			return true;
		}
		return false;
	}

	private bool TryTrackApplicationNarrowValues(M68kInstructionDataflow dataflow)
	{
		if (TryNarrowApplicationComparisons(dataflow)) return true;
		var instructions = dataflow.Instructions;
		for (var index = 0; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			var opcode = instruction.Opcode;
			uint changedBits = 0;
			var register = opcode & 7;
			if (instruction.Length == 6 && (opcode & 0xFFF8) == 0x0280 &&
				instruction.ExtensionLong is 0xFF or 0xFFFF) changedBits = ~instruction.ExtensionLong;
			else if (instruction.Length == 4 && (opcode & 0xFFF8) == 0x0240 &&
				instruction.ExtensionWord == 0xFF) changedBits = 0xFF00;
			else if (instruction.Length == 2 && (opcode & 0xFFF8) == 0x4880) changedBits = 0xFF00;
			else if (instruction.Length == 2 && (opcode & 0xFFF8) == 0x48C0) changedBits = 0xFFFF0000;
			else if (instruction.Length == 2 && (opcode & 0xF1FF) == 0x7000)
			{
				changedBits = uint.MaxValue; register = opcode >> 9 & 7;
			}
			if (changedBits == 0 || !ApplicationArithmeticCandidate(instruction) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				(facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
				!BitsAreUnobserved(dataflow, instructions, index + 1, register, changedBits, generatedOnly: true)) continue;
			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.TrackApplicationNarrowValues), instruction.Length);
			return true;
		}
		return false;
	}

	private bool TryNarrowApplicationComparisons(M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			var opcode = instruction.Opcode;
			var compare = (opcode & 0xF1F8) == 0xB080;
			var immediateCompare = instruction.Length == 6 && (opcode & 0xFFF8) == 0x0C80 &&
				!HasAddressFixup(instruction);
			if ((!immediateCompare && (instruction.Length != 2 || (!compare && (opcode & 0xFFF8) != 0x4A80))) ||
				!ApplicationArithmeticCandidate(instruction) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				(facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative |
					(compare || immediateCompare ? M68kConditionCodeSet.Overflow : M68kConditionCodeSet.None))) != 0) continue;
			var zeroBits = dataflow.GetDataValueBefore(instruction.Offset, opcode & 7).KnownZeroMask;
			if (compare) zeroBits &= dataflow.GetDataValueBefore(instruction.Offset, opcode >> 9 & 7).KnownZeroMask;
			if (immediateCompare) zeroBits &= ~instruction.ExtensionLong;
			var size = (zeroBits & 0xFFFFFF00) == 0xFFFFFF00 ? 0 :
				(zeroBits & 0xFFFF0000) == 0xFFFF0000 ? 0x40 : -1;
			if (size < 0) continue;
			// Equal-width zero-extended operands have the same Z and unsigned
			// borrow. Signed N/V may differ. A narrow test still clears C/V.
			_buffer.WriteWord(instruction.Offset, (ushort)((opcode & ~0xC0) | size));
			if (immediateCompare)
			{
				_buffer.WriteWord(instruction.Offset + 2, (ushort)instruction.ExtensionLong);
				_buffer.RemoveBytes(instruction.Offset + 4, 2);
			}
			_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.TrackApplicationNarrowValues), immediateCompare ? 2 : 0);
			return true;
		}
		return false;
	}

	private bool BitsAreUnobserved(M68kInstructionDataflow dataflow, IReadOnlyList<M68kEmittedInstruction> instructions,
		int next, int register, uint changedBits, bool generatedOnly, bool loopWordRead = false)
	{
		var pending = new Stack<(int Index, uint Bits)>();
		var visited = new HashSet<(int Index, uint Bits)>();
		pending.Push((next, changedBits));
		while (pending.TryPop(out var state))
		{
			if (!visited.Add(state)) continue;
			if (visited.Count > (generatedOnly ? 512 : 24) || state.Index >= instructions.Count) return false;
			// A loop must not use the very definition being deleted to kill its
			// dirty bits. Conservatively keep normalizations on such backedges.
			// A retained ADDA.W/SUBA.W source is a read of the low word,
			// so a second visit cannot kill any of the changed bits.
			if (state.Index == next - 1 && (!loopWordRead ||
				(instructions[state.Index].Opcode & 0xB1FF) != (0x90C0 | register))) return false;
			var instruction = instructions[state.Index];
			int end = instruction.Offset + instruction.Length;
			if (!instruction.IsDecoded || !dataflow.TryGetFacts(instruction.Offset, out var facts)) return false;
			if (!generatedOnly && instruction.Kind == M68kInstructionKind.Return)
			{
				if ((facts.LiveDataBefore & (1 << register)) != 0) return false;
				continue;
			}
			if (!generatedOnly && instruction.Kind == M68kInstructionKind.Call &&
				LeafIgnoresInputBits(instruction, facts, register, state.Bits)) continue;
			if (generatedOnly ? !GeneratedSizeEligible(instruction.Offset, end) :
				HasInternalLabel(instruction) || HasAddressFixup(instruction) ||
				_assembler.TryGetInstructionEffects(instruction.Offset, out _)) return false;
			// All other calls, including native calls and collector transitions,
			// remain boundaries for the caller's dataflow.
			if (instruction.Kind == M68kInstructionKind.Call || instruction.IsNonReturning) return false;
			bool branch = instruction.Kind is M68kInstructionKind.ConditionalBranch or
				M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc;
			int targetIndex = -1;
			if (branch && (instruction.ExternalTarget || instruction.TargetOffset is not { } target ||
				!TryGetInstructionIndex(instructions, target, out targetIndex) ||
				!generatedOnly && (!loopWordRead && targetIndex < next || !TryGetBranch(instruction.Offset, out _)))) return false;
			var reads = (facts.Effects.UsesData & (1 << register)) != 0 ? uint.MaxValue : 0;
			uint writes = 0;
			if (!_assembler.TryGetInstructionEffects(instruction.Offset, out _) && !HasAddressFixup(instruction))
				ApplicationRegisterBitEffects(instruction, register, ref reads, ref writes);
			var dirtyBits = state.Bits;
			if ((reads & dirtyBits) != 0)
			{
				// Addition/subtraction and bitwise operations cannot propagate high
				// operand bits downwards. Carry/overflow/sign may differ, so all their
				// produced flags must be dead. Keep the dirty bits in the same register.
				if (_assembler.TryGetInstructionEffects(instruction.Offset, out _) ||
					(facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
					!ApplicationPreservesLowBits(instruction, register) ||
					(dirtyBits != 0xFF00 && dirtyBits != 0xFFFFFF00 && dirtyBits != 0xFFFF0000)) return false;
				// Carry can propagate upwards from an EXT.W's dirty middle byte.
				if (dirtyBits == 0xFF00) dirtyBits = 0xFFFFFF00;
				writes = 0;
			}
			var remaining = dirtyBits & ~writes;
			if (remaining == 0 || (facts.LiveDataAfter & (1 << register)) == 0) continue;
			if (instruction.Kind == M68kInstructionKind.Return) return false;
			if (branch)
			{
				pending.Push((targetIndex, remaining));
				if (instruction.Kind == M68kInstructionKind.UnconditionalBranch) continue;
			}
			else if (facts.Effects.IsBarrier) return false;
			if (!generatedOnly && (state.Index + 1 >= instructions.Count || instructions[state.Index + 1].Offset != end))
				return false;
			pending.Push((state.Index + 1, remaining));
		}
		return true;
	}

	// Inspect the exact private entry. An ABI declaration alone cannot
	// prove a narrow use. Stop at control flow, a barrier or a full-width
	// read, and require every changed bit to be overwritten or dead.
	private bool LeafIgnoresInputBits(M68kEmittedInstruction call, M68kInstructionDataflowFacts facts,
		int register, uint bits)
	{
		int bit = 1 << register;
		if (register > 1 || (bits & 255) != 0 || !TryGetInductionEffects(call, facts, out var abi) ||
			(abi.UsesData & bit) == 0 || call.TargetOffset is not int target || !IsPrivateHelperCall(call))
			return false;
		return IgnoresInputBits(target, register, bits, (facts.LiveDataAfter & bit) == 0);
	}

	private bool IgnoresInputBits(int target, int register, uint bits, bool deadAtReturn, int depth = 0)
	{
		int bit = 1 << register;
		var ops = GetCallTargetInstructions(target, out int end);
		if (ops == null || !TryGetInstructionIndex(ops, target, out int first)) return false;
		for (int n = first; n < ops.Count && n - first < 16; n++)
		{
			var op = ops[n];
			if (!op.IsDecoded || op.Offset != target || target + op.Length > end) break;
			if (op.Opcode == 0x4E75) return deadAtReturn;
			// A nested helper must actually overwrite the changed bits.
			if (op.Kind == M68kInstructionKind.Call && depth == 0 && op.TargetOffset is int child &&
				TryGetRegisterCallEffects(op, out var abi) && (abi.UsesData & bit) != 0 && IsPrivateHelperCall(op))
				return IgnoresInputBits(child, register, bits, false, depth + 1);
			if (!PlainOperand(op)) break;
			var effects = M68kInstructionDataflow.GetEffects(op);
			if (effects.IsBarrier) break;
			uint reads = (effects.UsesData & bit) != 0 ? uint.MaxValue : 0, writes = 0;
			ApplicationRegisterBitEffects(op, register, ref reads, ref writes);
			if ((reads & bits) != 0) break;
			bits &= ~writes;
			if (bits == 0) return true;
			target += op.Length;
		}
		return false;
	}

	private static bool ApplicationPreservesLowBits(M68kEmittedInstruction instruction, int register)
	{
		var opcode = instruction.Opcode;
		// Register source -> same long destination; no DIV/MUL/ADDX/SUBX/BCD.
		if (instruction.Length == 2 && (opcode & 0x01F8) == 0x0080 &&
			(opcode >> 9 & 7) == register && (opcode & 0xF000) is 0x8000 or 0x9000 or 0xC000 or 0xD000) return true;
		// Long immediate, quick, negate or complement on this register.
		return (opcode & 0x3F) == register && (opcode >> 6 & 3) == 2 &&
			((opcode & 0xFF00) is 0x0000 or 0x0200 or 0x0400 or 0x0600 or 0x0A00 or 0x4400 or 0x4600 ||
			 (opcode & 0xF000) == 0x5000);
	}

	private static void ApplicationRegisterBitEffects(M68kEmittedInstruction instruction, int register, ref uint reads, ref uint writes)
	{
		var opcode = instruction.Opcode;
		var family = opcode & 0xF000;
		var source = opcode & 7;
		var mode = opcode >> 3 & 7;
		var destination = opcode >> 9 & 7;
		if (family is 0x1000 or 0x2000 or 0x3000)
		{
			var width = family == 0x1000 ? 0xFFu : family == 0x3000 ? 0xFFFFu : uint.MaxValue;
			var destinationMode = opcode >> 6 & 7;
			bool indexed = mode == 6 || (opcode & 0x3F) == 0x3B || destinationMode == 6;
			if (!indexed)
				reads = mode == 0 && source == register ? width : 0;
			else if (instruction.Length == 4 && (instruction.ExtensionWord & 0x100) == 0)
			{
				// With one brief extension the data operand and the index
				// have independent widths. Count both if they share Dn.
				reads = mode == 0 && source == register ? width : 0;
				if (instruction.ExtensionWord >> 12 == register)
					reads |= (instruction.ExtensionWord & 0x800) == 0 ? 0xFFFFu : uint.MaxValue;
			}
			if (destinationMode == 0 && destination == register) writes = width;
			return;
		}
		if ((opcode & 0xF100) == 0x7000 && destination == register)
		{
			reads = 0; writes = uint.MaxValue; return;
		}
		if (instruction.Kind == M68kInstructionKind.Dbcc && source == register)
		{
			reads = writes = 0xFFFF; return; // DBcc preserves the high word.
		}
		if ((opcode & 0xF0F8) == 0x50C0 && source == register)
		{
			reads = 0; writes = 0xFF; return; // Scc writes only the low byte.
		}
		if ((opcode & 0xFFF8) is 0x4880 or 0x48C0 or 0x49C0 && source == register)
		{
			reads = (opcode & 0xFFF8) == 0x48C0 ? 0xFFFFu : 0xFFu;
			writes = (opcode & 0xFFF8) == 0x4880 ? 0xFFFFu : uint.MaxValue;
			return;
		}
		if ((opcode & 0xF1F8) is 0x90C0 or 0xB0C0 or 0xD0C0) // SUBA/CMPA/ADDA.W Dn,An
		{
			reads = source == register ? 0xFFFFu : 0;
			return;
		}
		// Word multiply overwrites the full product. With a non-indexed
		// memory source the low register field names an address, not Dn.
		if ((opcode & 0xF0C0) == 0xC0C0 && (mode is 0 or >= 2 and <= 5 ||
			(opcode & 63) is 56 or 57 or 58 or 60))
		{
			reads = mode == 0 && source == register || destination == register ? 0xFFFFu : 0;
			if (destination == register) writes = uint.MaxValue;
			return;
		}
		var size = opcode >> 6 & 3;
		if (size == 3) return;
		var operandBits = size == 0 ? 0xFFu : size == 1 ? 0xFFFFu : uint.MaxValue;
		// In ADDQ/SUBQ the top register field is an immediate. A
		// single brief Dn.W index observes only the low word, even
		// for a long memory update or a scaled index on the 020+.
		if (family == 0x5000 && mode == 6 && instruction.Length == 4 &&
			(instruction.ExtensionWord & 0xF900) == register << 12)
		{
			reads = 0xFFFF;
			return;
		}
		if ((opcode & 0xFF38) is 0x0200 or 0x0000 && source == register &&
			instruction.Length == (size == 2 ? 6 : 4))
		{
			// AND forces zeros and OR forces ones independently of the
			// incoming bits. A narrow operation leaves higher bits alone.
			uint literal = size == 2 ? instruction.ExtensionLong : instruction.ExtensionWord;
			reads = ((opcode & 0x0200) != 0 ? literal : ~literal) & operandBits;
			writes = operandBits;
			return;
		}
		if (family == 0xE000)
		{
			// A register count consumes only bits 0..5, even for long shifts.
			reads = (opcode & 32) != 0 && destination == register ? 63u : 0;
			if (source == register) { reads |= operandBits; writes = operandBits; }
			return;
		}
		if (mode is >= 2 and <= 5 && family is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000)
		{
			// A non-indexed EA never reads Dn for its address. A byte
			// or word ALU operation observes only that part of Dn.
			reads = destination == register ? operandBits : 0;
			if ((opcode & 0x0100) == 0 && family != 0xB000 && destination == register) writes = operandBits;
			return;
		}
		if (mode != 0) return;
		// SUB, SUBX, CMP and EOR with equal register operands cannot
		// observe the operand value. SUBX still depends on X and Z.
		// Byte and word results leave all higher bits untouched.
		if (source == register && destination == register && family is 0x9000 or 0xB000)
		{
			reads = 0;
			if (family != 0xB000 || (opcode & 0x0100) != 0) writes = operandBits;
			return;
		}
		// Register-only arithmetic/logical operations observe their operand width.
		// Exclude ADDX/SUBX, BCD, EXG, multiply/divide and all memory destinations.
		if (family is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000 && (opcode & 0x0100) == 0)
		{
			reads = source == register || destination == register ? operandBits : 0;
			if (family != 0xB000 && destination == register) writes = operandBits;
		}
		else if (family == 0xB000 && (opcode & 0x0100) != 0) // EOR writes the low register field.
		{
			reads = source == register || destination == register ? operandBits : 0;
			if (source == register) writes = operandBits;
		}
		else if (family == 0 && (opcode & 0xFF00) is 0x0000 or 0x0200 or 0x0400 or 0x0600 or 0x0A00 or 0x0C00 ||
			(opcode & 0xFF00) is 0x4200 or 0x4400 or 0x4600 or 0x4A00 || family == 0x5000)
		{
			reads = source == register ? operandBits : 0;
			if (source == register && (opcode & 0xFF00) is not (0x0C00 or 0x4A00)) writes = operandBits;
			if ((opcode & 0xFF00) == 0x4200) reads = 0;
		}
	}

	private bool TryFoldApplicationMemoryOperands(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var family = load.Opcode & 0xF000;
			var mode = load.Opcode >> 3 & 7;
			var ea = load.Opcode & 0x3F;
			if (family is not (0x1000 or 0x2000 or 0x3000) || (load.Opcode >> 6 & 7) != 0 ||
				mode is not (2 or 5 or 6 or 7) || mode == 7 && (ea & 7) > 1 ||
				!ApplicationArithmeticCandidate(load) || !dataflow.TryGetFacts(load.Offset, out var loadFacts)) continue;
			var temporary = load.Opcode >> 9 & 7;
			var size = family == 0x1000 ? 0 : family == 0x3000 ? 1 : 2;
			var gaps = new List<M68kInstructionDataflowFacts>();
			for (var next = index + 1; next < instructions.Count && next <= index + 8; next++)
			{
				var use = instructions[next];
				if (!ApplicationArithmeticCandidate(use) ||
					!CanFoldAcrossUnreferencedIlLabels(load.Offset, use.Offset + use.Length, allowUnreferencedMarkers: true) ||
					!dataflow.TryGetFacts(use.Offset, out var facts) || facts.Effects.IsBarrier) break;
				var operation = use.Opcode & 0xF000;
				var destination = use.Opcode >> 9 & 7;
				if (use.Length == 2 && (use.Opcode & 0x013F) == temporary &&
					(use.Opcode >> 6 & 3) == size && destination != temporary &&
					operation is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000 &&
					(facts.LiveDataAfter & (1 << temporary)) == 0)
				{
					// Keep the read at its original position. Only independent,
					// non-trapping register computations may separate it from its use.
					// Earlier arithmetic must not change any observed intermediate CCR.
					if (gaps.Any(gap => ((gap.Effects.UsesData | gap.Effects.DefinesData) & (1 << destination)) != 0 ||
						(gap.Effects.ReadsConditions & (facts.Effects.WritesConditions | loadFacts.Effects.WritesConditions)) != 0 ||
						(gap.Effects.WritesConditions & facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0)) break;
					_buffer.WriteWord(load.Offset, (ushort)((use.Opcode & 0xFFC0) | ea));
					_buffer.RemoveBytes(use.Offset, use.Length);
					_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldApplicationMemoryOperands), 2);
					return true;
				}
				var effects = facts.Effects;
				if (!effects.CanRemoveWhenOutputsDead || effects.ReadsMemory != M68kMemorySet.None ||
					effects.WritesMemory != M68kMemorySet.None || effects.StackDelta != 0 ||
					(effects.DefinesAddress & 0x80) != 0 ||
					((effects.UsesData | effects.DefinesData) & (1 << temporary)) != 0) break;
				gaps.Add(facts);
			}
		}
		return false;
	}
}
