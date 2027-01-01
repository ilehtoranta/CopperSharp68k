/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal enum M68kInstructionKind : byte
{
	Normal,
	ConditionalBranch,
	UnconditionalBranch,
	Dbcc,
	Call,
	Return
}

internal readonly record struct M68kEmittedInstruction(
	int Offset,
	int Length,
	ushort Opcode,
	ushort ExtensionWord,
	uint ExtensionLong,
	bool IsDecoded,
	M68kInstructionKind Kind,
	int? TargetOffset,
	bool ExternalTarget,
	bool IsNonReturning)
{
	internal ushort LastExtensionWord { get; init; }
}

[Flags]
internal enum M68kConditionCodeSet : byte
{
	None = 0,
	Extend = 1,
	Negative = 2,
	Zero = 4,
	Overflow = 8,
	Carry = 16,
	All = Extend | Negative | Zero | Overflow | Carry
}

[Flags]
internal enum M68kMemorySet : byte
{
	None = 0,
	Stack = 1,
	Known = 2,
	Indirect = 4,
	Unknown = 8,
	All = Stack | Known | Indirect | Unknown
}

internal readonly record struct M68kInstructionEffects(
	ushort UsesData,
	ushort DefinesData,
	ushort UsesAddress,
	ushort DefinesAddress,
	M68kConditionCodeSet ReadsConditions,
	M68kConditionCodeSet WritesConditions,
	M68kMemorySet ReadsMemory,
	M68kMemorySet WritesMemory,
	int? StackDelta,
	bool IsBarrier,
	bool CanRemoveWhenOutputsDead)
{
	internal IReadOnlyList<string>? IndirectBranchTargets { get; init; }
	internal bool IsRegisterTailCall { get; init; }
	internal bool LocalRomCallEffects { get; init; }
}

internal readonly record struct M68kInstructionDataflowFacts(
	M68kInstructionEffects Effects,
	ushort LiveDataBefore,
	ushort LiveDataAfter,
	ushort LiveAddressBefore,
	ushort LiveAddressAfter,
	M68kConditionCodeSet LiveConditionsBefore,
	M68kConditionCodeSet LiveConditionsAfter,
	M68kMemorySet LiveMemoryBefore,
	M68kMemorySet LiveMemoryAfter,
	int? StackDeltaBefore,
	int? StackDeltaAfter)
{
	public bool ConditionsAreDeadAfter => LiveConditionsAfter == M68kConditionCodeSet.None;
}

internal sealed class M68kInstructionDataflow
{
	private const ushort AllRegisters = 0x00FF;

	private readonly IReadOnlyList<M68kEmittedInstruction> _instructions;
	private readonly IReadOnlyDictionary<int, M68kInstructionDataflowFacts> _facts;
	private readonly IReadOnlyList<int>[] _successors;
	private readonly IReadOnlyList<int>[] _predecessors;
	private readonly M68kInstructionEffects[] _effects;
	private readonly IReadOnlySet<int> _addressFixupOffsets;
	private M68kValueRangeAnalysis? _values;
	private M68kConditionProvenanceAnalysis? _conditions;
	private bool _factsRequested;
	private bool _valuesRequested;
	private bool _conditionsRequested;

	private M68kInstructionDataflow(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		IReadOnlyDictionary<int, M68kInstructionDataflowFacts> facts,
		IReadOnlyList<int>[] successors,
		IReadOnlyList<int>[] predecessors,
		M68kInstructionEffects[] effects,
		IReadOnlySet<int> addressFixupOffsets)
	{
		_instructions = instructions;
		_facts = facts;
		_successors = successors;
		_predecessors = predecessors;
		_effects = effects;
		_addressFixupOffsets = addressFixupOffsets;
		if (instructions.Count == 0)
		{
			_values = M68kValueRangeAnalysis.Empty;
			_conditions = M68kConditionProvenanceAnalysis.Empty;
		}
	}

	internal IReadOnlyList<M68kEmittedInstruction> Instructions => _instructions;
	internal IReadOnlyList<int> SuccessorsOf(int instructionIndex) => _successors[instructionIndex];
	internal IReadOnlyList<int> PredecessorsOf(int instructionIndex) => _predecessors[instructionIndex];

	internal bool TryGetFacts(int offset, out M68kInstructionDataflowFacts facts)
	{
		RecordRequest(ref _factsRequested, "dataflow.requested-facts");
		return _facts.TryGetValue(offset, out facts);
	}

	private static void RecordRequest(ref bool requested, string name)
	{
		if (requested) return;
		requested = true;
		M68kOptimizationProfiler.Count(name);
	}

	internal static M68kInstructionEffects GetEffects(
		M68kEmittedInstruction instruction) =>
		Classify(instruction);

	internal M68kValueRange GetDataValueBefore(int offset, int register)
	{
		RecordRequest(ref _valuesRequested, "dataflow.requested-values");
		return Values.GetDataValueBefore(offset, register);
	}

	internal M68kAddressAlias GetAddressAliasBefore(int offset, int register)
	{
		RecordRequest(ref _valuesRequested, "dataflow.requested-values");
		return Values.GetAddressAliasBefore(offset, register);
	}

	internal bool IsConditionInstructionRedundant(
		M68kEmittedInstruction instruction,
		M68kConditionCodeSet required)
	{
		RecordRequest(ref _conditionsRequested, "dataflow.requested-conditions");
		return Conditions.IsRedundant(instruction, required);
	}

	internal bool TryGetKnownZeroTest(
		M68kEmittedInstruction instruction,
		out bool nonZero)
	{
		RecordRequest(ref _conditionsRequested, "dataflow.requested-conditions");
		return Conditions.TryGetKnownZeroTest(instruction, out nonZero);
	}

	// Each analysis owns its instruction, effect, graph and relocation snapshots.
	// Deferred propagation must never consult an assembler that a rewrite may
	// already have changed. Reuse is confined to this result, not later rounds.
	private M68kValueRangeAnalysis Values => _values ??=
		M68kValueRangeAnalysis.Analyze(_instructions, _successors,
			_predecessors, _effects, _addressFixupOffsets);

	private M68kConditionProvenanceAnalysis Conditions => _conditions ??=
		M68kConditionProvenanceAnalysis.Analyze(_instructions, _successors,
			_predecessors, _effects, _addressFixupOffsets);

	internal static M68kInstructionDataflow Analyze(M68kAssembler assembler,
		string caller = "dataflow.caller.direct") =>
		Analyze(assembler, null, caller);

	internal static M68kInstructionDataflow Analyze(
		M68kAssembler assembler, IReadOnlySet<int>? addressFixupOffsets,
		string caller = "dataflow.caller.direct")
	{
		using var callerProfile = M68kOptimizationProfiler.Measure(caller);
		using var profile = M68kOptimizationProfiler.Measure("dataflow.total");
		var instructions = assembler.GetInstructionStream();
		M68kOptimizationProfiler.Count("dataflow.instructions", instructions.Count);
		if (instructions.Count == 0)
		{
			return new M68kInstructionDataflow(
				instructions,
				new Dictionary<int, M68kInstructionDataflowFacts>(),
				[], [], [], new HashSet<int>());
		}

		var indexByOffset = instructions
			.Select((instruction, index) => (instruction.Offset, index))
			.ToDictionary(static item => item.Offset, static item => item.index);
		var effects = instructions
			.Select(instruction =>
				assembler.TryGetInstructionEffects(instruction.Offset, out var annotated)
					? annotated
					: Classify(instruction))
			.ToArray();
		for (var index = 0; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind is not (
					M68kInstructionKind.ConditionalBranch or
					M68kInstructionKind.UnconditionalBranch or
					M68kInstructionKind.Dbcc) ||
				!instruction.ExternalTarget &&
				(instruction.TargetOffset is not { } targetOffset ||
				 indexByOffset.ContainsKey(targetOffset)))
			{
				continue;
			}

			// An internal register-only tail call already carries its ABI
			// arguments, reserved registers and restored caller state.
			if (instruction.Kind == M68kInstructionKind.UnconditionalBranch && !instruction.ExternalTarget &&
				effects[index].IsRegisterTailCall) continue;

			// Fixed-point optimization analyzes one emitted method at a time. A
			// tail transfer to another method therefore has no in-scope successor
			// from which liveness can flow back. Treat that edge as an opaque ABI
			// boundary so argument setup, restored callee-saved registers, and
			// guest-memory publication cannot be deleted as locally dead.
			effects[index] = effects[index] with
			{
				UsesData = AllRegisters,
				UsesAddress = AllRegisters,
				ReadsMemory = M68kMemorySet.All,
				IsBarrier = true,
				CanRemoveWhenOutputsDead = false
			};
		}
		var successors = BuildSuccessors(instructions, indexByOffset, effects, assembler.Labels);
		var predecessors = BuildPredecessors(successors);
		var liveDataBefore = new ushort[instructions.Count];
		var liveDataAfter = new ushort[instructions.Count];
		var liveAddressBefore = new ushort[instructions.Count];
		var liveAddressAfter = new ushort[instructions.Count];
		var liveConditionsBefore = new M68kConditionCodeSet[instructions.Count];
		var liveConditionsAfter = new M68kConditionCodeSet[instructions.Count];
		var liveMemoryBefore = new M68kMemorySet[instructions.Count];
		var liveMemoryAfter = new M68kMemorySet[instructions.Count];

		using (M68kOptimizationProfiler.Measure("dataflow.liveness"))
		{
			bool changed;
			var livenessRounds = 0;
			do
			{
				livenessRounds++;
				changed = false;
				for (var index = instructions.Count - 1; index >= 0; index--)
				{
					var afterData = (ushort)0;
					var afterAddress = (ushort)0;
					var afterConditions = M68kConditionCodeSet.None;
					var afterMemory = M68kMemorySet.None;
					var next = successors[index];
					// Combine every resource in one pass without boxing a List
					// enumerator through the IReadOnlyList interface. Publish the
					// before/after facts only after all successor masks are read.
					for (var edge = 0; edge < next.Count; edge++)
					{
						var successor = next[edge];
						afterData |= liveDataBefore[successor];
						afterAddress |= liveAddressBefore[successor];
						afterConditions |= liveConditionsBefore[successor];
						afterMemory |= liveMemoryBefore[successor];
					}
					var beforeData = (ushort)(effects[index].UsesData |
						(afterData & (ushort)~effects[index].DefinesData));
					var beforeAddress = (ushort)(effects[index].UsesAddress |
						(afterAddress & (ushort)~effects[index].DefinesAddress));
					var beforeConditions = effects[index].ReadsConditions |
						(afterConditions & ~effects[index].WritesConditions);
					var beforeMemory = TransferMemory(
						afterMemory,
						effects[index].ReadsMemory,
						effects[index].WritesMemory);

					changed |= Set(ref liveDataAfter[index], afterData);
					changed |= Set(ref liveAddressAfter[index], afterAddress);
					changed |= Set(ref liveConditionsAfter[index], afterConditions);
					changed |= Set(ref liveMemoryAfter[index], afterMemory);
					changed |= Set(ref liveDataBefore[index], beforeData);
					changed |= Set(ref liveAddressBefore[index], beforeAddress);
					changed |= Set(ref liveConditionsBefore[index], beforeConditions);
					changed |= Set(ref liveMemoryBefore[index], beforeMemory);
				}
			}
			while (changed);
			M68kOptimizationProfiler.Count("dataflow.liveness-rounds", livenessRounds);
		}

		var stackBefore = new int?[instructions.Count];
		var stackAfter = new int?[instructions.Count];
		var stackSeen = new bool[instructions.Count];
		foreach (var index in Enumerable.Range(0, instructions.Count)
			.Where(index => predecessors[index].Count == 0))
		{
			stackSeen[index] = true;
			stackBefore[index] = 0;
		}

		using (M68kOptimizationProfiler.Measure("dataflow.stack-depth"))
		{
			bool stackChanged;
			var stackRounds = 0;
			do
			{
				stackRounds++;
				stackChanged = false;
				for (var index = 0; index < instructions.Count; index++)
				{
					if (!stackSeen[index])
					{
						continue;
					}

					var before = stackBefore[index];
					var after = before.HasValue && effects[index].StackDelta.HasValue
						? (int?)(before.Value + effects[index].StackDelta.GetValueOrDefault())
						: null;
					stackChanged |= Set(ref stackAfter[index], after);
					foreach (var successor in successors[index])
					{
						stackChanged |= JoinStack(
							ref stackSeen[successor],
							ref stackBefore[successor],
							after);
					}
				}
			}
			while (stackChanged);
			M68kOptimizationProfiler.Count("dataflow.stack-rounds", stackRounds);
		}

		var result = new Dictionary<int, M68kInstructionDataflowFacts>();
		for (var index = 0; index < instructions.Count; index++)
		{
			result[instructions[index].Offset] = new M68kInstructionDataflowFacts(
				effects[index],
				liveDataBefore[index],
				liveDataAfter[index],
				liveAddressBefore[index],
				liveAddressAfter[index],
				liveConditionsBefore[index],
				liveConditionsAfter[index],
				liveMemoryBefore[index],
				liveMemoryAfter[index],
				stackBefore[index],
				stackAfter[index]);
		}

		// Deferred work must not observe later assembler or caller-set edits.
		// Effects and graph arrays are privately owned; freeze instructions and
		// only the operand-offset membership that either analysis can inspect.
		addressFixupOffsets ??= assembler.AddressFixupOffsets;
		var frozenInstructions = instructions.ToArray();
		var symbolicOffsets = new HashSet<int>();
		foreach (var instruction in frozenInstructions)
		{
			// Value analysis checks opcode+2 even for truncated immediates.
			if (addressFixupOffsets.Contains(instruction.Offset + 2))
			{
				symbolicOffsets.Add(instruction.Offset + 2);
			}
			for (var offset = instruction.Offset + 4;
				offset < instruction.Offset + instruction.Length; offset += 2)
			{
				if (addressFixupOffsets.Contains(offset)) symbolicOffsets.Add(offset);
			}
		}
		return new M68kInstructionDataflow(
			frozenInstructions,
			result,
			successors, predecessors, effects, symbolicOffsets);
	}

	private static IReadOnlyList<int>[] BuildSuccessors(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		IReadOnlyDictionary<int, int> indexByOffset,
		M68kInstructionEffects[] effects,
		IReadOnlyDictionary<string, int> labels)
	{
		var result = new IReadOnlyList<int>[instructions.Count];
		for (var index = 0; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			var successors = new List<int>();
			var next = index + 1 < instructions.Count ? index + 1 : -1;
			switch (instruction.Kind)
			{
				case M68kInstructionKind.ConditionalBranch:
				case M68kInstructionKind.Dbcc:
					AddTarget(successors, instruction.TargetOffset, indexByOffset);
					AddNext(successors, next);
					break;
				case M68kInstructionKind.UnconditionalBranch:
					if (effects[index].IndirectBranchTargets is { } targets)
					{
						var allInScope = true;
						foreach (var label in targets)
						{
							if (labels.TryGetValue(label, out var offset) && indexByOffset.TryGetValue(offset, out var target))
								successors.Add(target);
							else
								allInScope = false;
						}
						if (!allInScope)
						{
							// A method-local analysis can see only some targets after layout.
							effects[index] = effects[index] with
							{
								UsesData = AllRegisters,
								UsesAddress = AllRegisters,
								ReadsConditions = M68kConditionCodeSet.All,
								ReadsMemory = M68kMemorySet.All,
								IsBarrier = true,
								CanRemoveWhenOutputsDead = false
							};
						}
					}
					else
					{
						AddTarget(successors, instruction.TargetOffset, indexByOffset);
					}
					break;
				case M68kInstructionKind.Return:
					break;
				default:
					if (!instruction.IsNonReturning)
					{
						AddNext(successors, next);
					}
					break;
			}
			result[index] = successors;
		}

		return result;
	}

	private static List<int>[] BuildPredecessors(IReadOnlyList<int>[] successors)
	{
		var result = Enumerable.Range(0, successors.Length)
			.Select(static _ => new List<int>())
			.ToArray();
		for (var index = 0; index < successors.Length; index++)
		{
			foreach (var successor in successors[index])
			{
				result[successor].Add(index);
			}
		}

		return result;
	}

	private static void AddTarget(
		List<int> successors,
		int? targetOffset,
		IReadOnlyDictionary<int, int> indexByOffset)
	{
		if (targetOffset.HasValue && indexByOffset.TryGetValue(targetOffset.Value, out var target))
		{
			successors.Add(target);
		}
	}

	private static void AddNext(List<int> successors, int next)
	{
		if (next >= 0)
		{
			successors.Add(next);
		}
	}

	private static M68kInstructionEffects Classify(M68kEmittedInstruction instruction)
	{
		if (!instruction.IsDecoded)
		{
			return BarrierEffects;
		}

		if (instruction.Kind == M68kInstructionKind.Call)
		{
			return new M68kInstructionEffects(
				AllRegisters,
				0,
				AllRegisters,
				0,
				M68kConditionCodeSet.None,
				M68kConditionCodeSet.All,
				M68kMemorySet.All,
				M68kMemorySet.All,
				0,
				true,
				false);
		}

		if (instruction.Kind == M68kInstructionKind.ConditionalBranch)
		{
			return new M68kInstructionEffects(
				0,
				0,
				0,
				0,
				ConditionCodes((instruction.Opcode >> 8) & 0x0F),
				M68kConditionCodeSet.None,
				M68kMemorySet.None,
				M68kMemorySet.None,
				null,
				false,
				false);
		}

		if (instruction.Kind == M68kInstructionKind.UnconditionalBranch)
		{
			if ((instruction.Opcode & 0xFFF8) is 0x4ED0 or 0x4EE8 or 0x4EF0 || instruction.Opcode == 0x4EFB)
			{
				// Indirect JMPs have no local successor to propagate liveness,
				// including the use of An by JMP (An). Preserve the target and
				// the state consumed by the handler or callee. Switch tables
				// supply their own effects. Direct fixups resolve during layout.
				return new M68kInstructionEffects(
					AllRegisters,
					0,
					AllRegisters,
					0,
					M68kConditionCodeSet.All,
					M68kConditionCodeSet.None,
					M68kMemorySet.All,
					M68kMemorySet.None,
					0,
					true,
					false);
			}

			return EmptyEffects;
		}

		if (instruction.Kind == M68kInstructionKind.Dbcc)
		{
			var register = (ushort)(1 << (instruction.Opcode & 7));
			return new M68kInstructionEffects(
				register,
				register,
				0,
				0,
				ConditionCodes((instruction.Opcode >> 8) & 0x0F),
				M68kConditionCodeSet.None,
				M68kMemorySet.None,
				M68kMemorySet.None,
				null,
				false,
				false);
		}

		if (instruction.Kind == M68kInstructionKind.Return)
		{
			return new M68kInstructionEffects(
				0x00FF, // D0-D1 return values and preserved D2-D7
				0,
				0x00FD, // A0 reference return, preserved A2-A6, and A7
				0x0080,
				M68kConditionCodeSet.None,
				M68kConditionCodeSet.None,
				M68kMemorySet.Stack,
				M68kMemorySet.None,
				4,
				true,
				false);
		}

		// Alignment padding has no operands. Keep the NOP in the layout
		// without making every register and condition live across it.
		if (instruction.Opcode == 0x4E71) return EmptyEffects;
		var builder = new EffectBuilder();
		builder.ClassifyNormal(instruction.Opcode, instruction.ExtensionWord, instruction.LastExtensionWord);
		return builder.Build();
	}

	private static readonly M68kInstructionEffects EmptyEffects = new(
		0,
		0,
		0,
		0,
		M68kConditionCodeSet.None,
		M68kConditionCodeSet.None,
		M68kMemorySet.None,
		M68kMemorySet.None,
		0,
		false,
		false);

	private static readonly M68kInstructionEffects BarrierEffects = new(
		AllRegisters,
		0,
		AllRegisters,
		0,
		M68kConditionCodeSet.All,
		M68kConditionCodeSet.All,
		M68kMemorySet.All,
		M68kMemorySet.All,
		null,
		true,
		false);

	private static M68kConditionCodeSet ConditionCodes(int condition) => condition switch
	{
		2 or 3 => M68kConditionCodeSet.Zero | M68kConditionCodeSet.Carry,
		4 or 5 => M68kConditionCodeSet.Carry,
		6 or 7 => M68kConditionCodeSet.Zero,
		8 or 9 => M68kConditionCodeSet.Overflow,
		10 or 11 => M68kConditionCodeSet.Negative,
		12 or 13 => M68kConditionCodeSet.Negative | M68kConditionCodeSet.Overflow,
		14 or 15 => M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow,
		_ => M68kConditionCodeSet.None
	};

	private static M68kMemorySet TransferMemory(
		M68kMemorySet after,
		M68kMemorySet reads,
		M68kMemorySet writes)
	{
		if ((reads & M68kMemorySet.Unknown) != 0)
		{
			return M68kMemorySet.All;
		}

		var live = (writes & M68kMemorySet.Unknown) != 0
			? M68kMemorySet.None
			: (M68kMemorySet)(after & ~writes);
		return (M68kMemorySet)(live | reads);
	}

	private static bool Set(ref ushort target, ushort value)
	{
		if (target == value)
		{
			return false;
		}
		target = value;
		return true;
	}

	private static bool Set(ref M68kConditionCodeSet target, M68kConditionCodeSet value)
	{
		if (target == value)
		{
			return false;
		}
		target = value;
		return true;
	}

	private static bool Set(ref M68kMemorySet target, M68kMemorySet value)
	{
		if (target == value)
		{
			return false;
		}
		target = value;
		return true;
	}

	private static bool Set(ref int? target, int? value)
	{
		if (target == value)
		{
			return false;
		}
		target = value;
		return true;
	}

	private static bool JoinStack(ref bool seen, ref int? target, int? value)
	{
		if (!seen)
		{
			seen = true;
			target = value;
			return true;
		}

		if (target is null && value is null)
		{
			return false;
		}

		if (target == value)
		{
			return false;
		}

		if (target is null)
		{
			return false;
		}

		target = null;
		return true;
	}

	private sealed class EffectBuilder
	{
		private ushort _usesData;
		private ushort _definesData;
		private ushort _usesAddress;
		private ushort _definesAddress;
		private M68kConditionCodeSet _readsConditions;
		private M68kConditionCodeSet _writesConditions;
		private M68kMemorySet _readsMemory;
		private M68kMemorySet _writesMemory;
		private int? _stackDelta = 0;
		private bool _barrier;
		private bool _canRemoveWhenOutputsDead;
		private ushort _extensionWord;

		internal void ClassifyNormal(ushort opcode, ushort extensionWord, ushort lastExtensionWord)
		{
			// A brief indexed EA follows any immediate or MOVEM mask. MOVE
			// can have two EAs, with its source extensions preceding the destination.
			_extensionWord = lastExtensionWord;
			if ((opcode & 0xF100) == 0x7000)
			{
				DefineData((opcode >> 9) & 7);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFFF8) == 0x4840)
			{
				UseData(opcode & 7);
				DefineData(opcode & 7);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF1FF) == 0x41EF || opcode == 0x4FEF ||
				(opcode & 0xF1C0) == 0x41C0 && ((opcode >> 3) & 7) >= 2)
			{
				// EXTB.L Dn shares LEA's broad opcode mask but has a data-register
				// effective address. It writes Dn and CCR, never A4.
				AddEffectiveAddress(opcode, EffectiveAddressAccess.AddressOnly);
				var destination = (opcode >> 9) & 7;
				DefineAddress(destination);
				if (destination == 7)
				{
					var sourceMode = (opcode >> 3) & 7;
					var sourceRegister = opcode & 7;
					if (sourceRegister == 7 && sourceMode is 2 or 5)
					{
						AdjustStack(sourceMode == 5 ? unchecked((short)extensionWord) : 0);
					}
					else
					{
						_stackDelta = null;
					}
				}
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFFC0) is 0x48C0 or 0x4CC0 &&
				((opcode >> 3) & 7) >= 2)
			{
				ClassifyMovem(opcode, extensionWord);
				return;
			}

			// PEA evaluates a control address before pushing its value. Full
			// indexed extensions can dereference memory and remain barriers.
			if ((opcode & 0xFFF8) is 0x4850 or 0x4868 || opcode is 0x4878 or 0x4879 or 0x487A ||
				((opcode & 0xFFF8) == 0x4870 || opcode == 0x487B) && (extensionWord & 0x0100) == 0)
			{
				UseAddress(7);
				DefineAddress(7);
				AddEffectiveAddress(opcode, EffectiveAddressAccess.AddressOnly, extensionWord);
				AdjustStack(-4, writesMemory: M68kMemorySet.Stack);
				return;
			}

			if ((opcode & 0xF000) is 0x1000 or 0x2000 or 0x3000)
			{
				ClassifyMove(opcode, extensionWord);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF1F8) == 0xC140)
			{
				UseData((opcode >> 9) & 7);
				DefineData((opcode >> 9) & 7);
				UseData(opcode & 7);
				DefineData(opcode & 7);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF1F8) == 0xC148)
			{
				UseAddress((opcode >> 9) & 7);
				DefineAddress((opcode >> 9) & 7);
				UseAddress(opcode & 7);
				DefineAddress(opcode & 7);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF1F8) == 0xC188)
			{
				UseData((opcode >> 9) & 7);
				DefineData((opcode >> 9) & 7);
				UseAddress(opcode & 7);
				DefineAddress(opcode & 7);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFFF8) == 0x4A88)
			{
				UseAddress(opcode & 7);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFFC0) is 0x4A80 or 0x4A40 or 0x4A00 &&
				((opcode & 63) < 8 || (opcode & 63) is >= 16 and <= 57))
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = ((opcode >> 3) & 7) is 0 or 2 or 5;
				return;
			}

			if ((opcode & 0xFFC0) is 0x4280 or 0x4240 or 0x4200)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
				WriteMoveConditions(); // CLR leaves X unchanged.
				_canRemoveWhenOutputsDead = true;
				return;
			}

			var unaryOpcode = opcode & 0xFFC0;
			if (unaryOpcode is 0x4480 or 0x4440 or 0x4400 or
				0x4680 or 0x4640 or 0x4600)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
				if ((opcode & 0xFF00) == 0x4600) WriteMoveConditions(); // NOT preserves X
				else WriteArithmeticConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFFF8) is 0x4880 or 0x48C0 or 0x49C0)
			{
				UseData(opcode & 7);
				DefineData(opcode & 7);
				// EXT and EXTB set NZVC and preserve X.
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF000) == 0x5000)
			{
				ClassifyQuickOrSet(opcode);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if (((opcode & 0xF100) == 0x0100 ||
				 (opcode & 0xFF00) == 0x0800) &&
				((opcode >> 3) & 7) != 1)
			{
				ClassifyBitOperation(opcode);
				return;
			}

			if (opcode is 0x007C or 0x027C or 0x0A7C)
			{
				// Immediate operations on SR also change interrupt masking,
				// privilege and potentially the active stack bank. They are not
				// removable logical operations on a dead CCR result.
				_barrier = true;
				UseAddress(7); DefineAddress(7);
				_readsConditions = _writesConditions = M68kConditionCodeSet.All;
				_readsMemory = _writesMemory = M68kMemorySet.All;
				_stackDelta = null;
				return;
			}

			var logicalImmediate = opcode & 0x0F00;
			if ((opcode & 0xF000) == 0 &&
				logicalImmediate is 0x0000 or 0x0200 or 0x0A00)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xF000) == 0 &&
				(opcode & 0x0F00) is 0x0400 or 0x0600)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
				WriteArithmeticConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}

			if ((opcode & 0xFF00) == 0x0C00)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
				WriteMoveConditions(); // CMPI writes N/Z/V/C and preserves X.
				_canRemoveWhenOutputsDead = true;
				return;
			}

			// Only the operands decoded by TryRenderLongMultiplyOrDivide.
			// The low register is both input and output. A distinct high
			// register receives the upper half without reading its old value.
			if (((opcode & 0xFFF8) == 0x4C00 || opcode == 0x4C3C) && M68kAssembler.IsLongMultiplyExtension(extensionWord))
			{
				if (opcode != 0x4C3C) UseData(opcode & 7);
				UseData(extensionWord >> 12);
				DefineData(extensionWord >> 12);
				if ((extensionWord & 0x0400) != 0) DefineData(extensionWord & 7);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}
			if (((opcode & 0xFFF8) == 0x4C40 || opcode == 0x4C7C) && (extensionWord & 0x87F8) == 0)
			{
				int dq = extensionWord >> 12;
				UseData(dq);
				if (opcode != 0x4C7C) UseData(opcode & 7);
				DefineData(dq);
				WriteMoveConditions();
				// Keep division observable. The divisor may be zero and
				// overflow can leave the old remainder and N/Z in place.
				int dr = extensionWord & 7;
				if (dr != dq)
				{
					UseData(dr);
					DefineData(dr);
				}
				_readsConditions |= M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
				_barrier = true;
				return;
			}

			if ((opcode & 0xF1C0) is 0x80C0 or 0x81C0 or 0xC0C0 or 0xC1C0)
			{
				// MUL.W reads a word and writes the full long product; DIV.W reads
				// the long dividend and writes the packed word quotient/remainder.
				// Both preserve X. Division remains observable even with dead outputs
				// because the divisor can be zero; memory-source MUL can also fault.
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
				UseData((opcode >> 9) & 7);
				DefineData((opcode >> 9) & 7);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = (opcode & 0xF000) == 0xC000 &&
					((opcode & 0x38) == 0 || (opcode & 0x3F) == 0x3C);
				return;
			}

			if ((opcode & 0xF1F8) is 0xB108 or 0xB148 or 0xB188)
			{
				// CMPM reads both streams in order and advances both pointers.
				int post = (opcode & 0xFFC0) | 0x18;
				AddEffectiveAddress((ushort)(post | (opcode & 7)), EffectiveAddressAccess.Read);
				AddEffectiveAddress((ushort)(post | (opcode >> 9 & 7)), EffectiveAddressAccess.Read);
				WriteMoveConditions();
				return;
			}

			if ((opcode & 0xF000) is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000)
			{
				ClassifyArithmetic(opcode);
				var operation = opcode & 0xF000;
				var operationMode = (opcode >> 6) & 7;
				_canRemoveWhenOutputsDead =
					_stackDelta.HasValue && (operation is 0x9000 or 0xB000 or 0xD000 ||
					operationMode is not 3 and not 7);
				return;
			}

			if (M68kAssembler.IsRegisterField(opcode, extensionWord))
			{
				UseData(opcode & 7);
				if ((extensionWord & 0x20) != 0) UseData(extensionWord & 7);
				DefineData((opcode & 0xFFF8) == 0xECC0 ? opcode & 7 : extensionWord >> 12);
				WriteMoveConditions();
				_canRemoveWhenOutputsDead = true;
				return;
			}
			if ((opcode & 0xF000) == 0xE000)
			{
				ClassifyShift(opcode);
				_canRemoveWhenOutputsDead = true;
				return;
			}

			_barrier = true;
			_usesData = AllRegisters;
			_definesData = 0;
			_usesAddress = AllRegisters;
			_definesAddress = 0;
			_readsConditions = M68kConditionCodeSet.All;
			_writesConditions = M68kConditionCodeSet.All;
			_readsMemory = M68kMemorySet.All;
			_writesMemory = M68kMemorySet.All;
			_stackDelta = null;
		}

		internal M68kInstructionEffects Build() => new(
			_usesData,
			_definesData,
			_usesAddress,
			_definesAddress,
			_readsConditions,
			_writesConditions,
			_readsMemory,
			_writesMemory,
			_stackDelta,
			_barrier,
			_canRemoveWhenOutputsDead);

		private void ClassifyMove(ushort opcode, ushort sourceExtension)
		{
			var destinationMode = (opcode >> 6) & 7;
			var destination = (opcode >> 9) & 7;
			AddEffectiveAddress(opcode, EffectiveAddressAccess.Read, sourceExtension);
			if (destinationMode == 1)
			{
				DefineAddress(destination);
				if (destination == 7)
				{
					_stackDelta = null;
				}
				return;
			}

			if (destinationMode == 0)
			{
				if ((opcode & 0xF000) != 0x2000)
				{
					UseData(destination);
				}
				DefineData(destination);
			}
			else
			{
				AddEffectiveAddress((ushort)((opcode & 0xF000) | destination | (destinationMode << 3)), EffectiveAddressAccess.Write);
			}
			WriteMoveConditions();
		}

		private void ClassifyMovem(ushort opcode, ushort mask)
		{
			var isStore = (opcode & 0xFFC0) == 0x48C0;
			var mode = (opcode >> 3) & 7;
			var addressRegister = opcode & 7;
			var predecrement = isStore && mode == 4;
			var postincrement = !isStore && mode == 3;
			if (predecrement)
			{
				UseAddress(addressRegister);
				DefineAddress(addressRegister);
				for (var physicalRegister = 0; physicalRegister < 16; physicalRegister++)
				{
					// The 68k predecrement MOVEM encoding reverses the register
					// mask: bit 15 denotes D0 and bit 0 denotes A7.
					if ((mask & (1 << (15 - physicalRegister))) == 0)
					{
						continue;
					}
					if (physicalRegister < 8)
					{
						UseData(physicalRegister);
					}
					else
					{
						UseAddress(physicalRegister - 8);
					}
				}
				AdjustStack(-4 * BitCount(mask), writesMemory: M68kMemorySet.Stack);
				return;
			}

			if (postincrement)
			{
				UseAddress(addressRegister);
				DefineAddress(addressRegister);
				for (var register = 0; register < 8; register++)
				{
					if ((mask & (1 << register)) != 0)
					{
						DefineData(register);
					}
					if ((mask & (1 << (register + 8))) != 0)
					{
						DefineAddress(register);
					}
				}
				AdjustStack(4 * BitCount(mask), readsMemory: M68kMemorySet.Stack);
				return;
			}

			AddEffectiveAddress(
				opcode,
				isStore ? EffectiveAddressAccess.Write : EffectiveAddressAccess.Read);
			for (var registerIndex = 0; registerIndex < 8; registerIndex++)
			{
				if ((mask & (1 << registerIndex)) != 0)
				{
					if (isStore)
					{
						UseData(registerIndex);
					}
					else
					{
						DefineData(registerIndex);
					}
				}
				if ((mask & (1 << (registerIndex + 8))) != 0)
				{
					if (isStore)
					{
						UseAddress(registerIndex);
					}
					else
					{
						DefineAddress(registerIndex);
					}
				}
			}
		}

		private void ClassifyQuickOrSet(ushort opcode)
		{
			if ((opcode & 0xF0C0) == 0x50C0)
			{
				_readsConditions = ConditionCodes((opcode >> 8) & 0x0F);
				if (((opcode >> 3) & 7) == 0)
				{
					UseData(opcode & 7);
				}
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Write);
				return;
			}

			var destination = opcode & 7;
			var destinationMode = (opcode >> 3) & 7;
			if (destinationMode == 1)
			{
				UseAddress(destination);
				DefineAddress(destination);
				if (destination == 7)
				{
					var amount = QuickCount(opcode);
					AdjustStack((opcode & 0x0100) == 0 ? amount : -amount);
				}
				return;
			}

			AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
			WriteArithmeticConditions();
		}

		private void ClassifyArithmetic(ushort opcode)
		{
			var operationMode = (opcode >> 6) & 7;
			if (operationMode is >= 4 and <= 6 &&
				(opcode & 0xF130) is 0xD100 or 0x9100)
			{
				_readsConditions |= M68kConditionCodeSet.Extend |
					M68kConditionCodeSet.Zero;
				// ADDX/SUBX encode the destination in bits 11..9, even
				// though the corresponding ADD/SUB opmode writes the low EA.
				var source = opcode & 7;
				var destination = (opcode >> 9) & 7;
				if ((opcode & 8) == 0)
				{
					UseData(source);
					UseData(destination);
					DefineData(destination);
				}
				else
				{
					// Both operands use address predecrement.
					var predecrement = (opcode & 0xFFC0) | 0x20;
					AddEffectiveAddress((ushort)(predecrement | source), EffectiveAddressAccess.Read);
					AddEffectiveAddress((ushort)(predecrement | destination), EffectiveAddressAccess.ReadWrite);
				}
				WriteArithmeticConditions();
				return;
			}

			if ((opcode & 0xF000) == 0xB000)
			{
				if (operationMode is 3 or 7)
				{
					AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
					UseAddress((opcode >> 9) & 7);
				}
				else if (operationMode <= 2)
				{
					AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
					UseData((opcode >> 9) & 7);
				}
				else
				{
					UseData((opcode >> 9) & 7);
					// EOR's destination is the low six-bit effective address,
					// not the source register and operation-mode fields.
					AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
				}
				// CMP, CMPA and EOR preserve the extend bit.
				WriteMoveConditions();
				return;
			}

			if (operationMode is 3 or 7)
			{
				var destination = (opcode >> 9) & 7;
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
				UseAddress(destination);
				DefineAddress(destination);
				if (destination == 7)
				{
					_stackDelta = null;
				}
				return;
			}

			if (operationMode <= 2)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.Read);
				UseData((opcode >> 9) & 7);
				DefineData((opcode >> 9) & 7);
			}
			else
			{
				UseData((opcode >> 9) & 7);
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
			}
			if ((opcode & 0xF000) is 0x8000 or 0xC000)
				WriteMoveConditions(); // OR/AND preserve X, including memory destinations.
			else
				WriteArithmeticConditions();
		}

		private void ClassifyBitOperation(ushort opcode)
		{
			if ((opcode & 0xF100) == 0x0100)
			{
				UseData((opcode >> 9) & 7);
			}
			var operation = (opcode >> 6) & 3;
			AddEffectiveAddress(
				opcode,
				operation == 0
					? EffectiveAddressAccess.Read
					: EffectiveAddressAccess.ReadWrite);
			_writesConditions = M68kConditionCodeSet.Zero;
			_canRemoveWhenOutputsDead = operation == 0 && ((opcode >> 3) & 7) != 3;
		}

		private void ClassifyShift(ushort opcode)
		{
			if ((opcode & 0x20) != 0)
			{
				UseData((opcode >> 9) & 7);
			}

			if ((opcode & 0xC0) == 0xC0)
			{
				AddEffectiveAddress(opcode, EffectiveAddressAccess.ReadWrite);
			}
			else
			{
				UseData(opcode & 7);
				DefineData(opcode & 7);
				if ((opcode & 0x18) == 0x10) // ROXR/ROXL consume the previous X bit.
					_readsConditions |= M68kConditionCodeSet.Extend;
			}
			var registerRotateWithoutExtend =
				(opcode & 0xC0) != 0xC0 && (opcode & 0x18) == 0x18;
			var memoryRotateWithoutExtend =
				(opcode & 0xC0) == 0xC0 && ((opcode >> 9) & 3) == 3;
			if (registerRotateWithoutExtend || memoryRotateWithoutExtend)
			{
				// ROR/ROL preserve X.
				WriteMoveConditions();
			}
			else
			{
				// With a zero register count X is preserved. Keep the
				// incoming value live for a potential later consumer.
				if ((opcode & 0xC0) != 0xC0 && (opcode & 0x20) != 0)
					_readsConditions |= M68kConditionCodeSet.Extend;
				WriteArithmeticConditions();
			}
		}

		private void AddEffectiveAddress(ushort opcode, EffectiveAddressAccess access, ushort? indexExtension = null)
		{
			var mode = (opcode >> 3) & 7;
			var register = opcode & 7;
			switch (mode)
			{
				case 0:
					if (access != EffectiveAddressAccess.Write)
					{
						UseData(register);
					}
					if (access != EffectiveAddressAccess.Read)
					{
						DefineData(register);
					}
					break;
				case 1:
					UseAddress(register);
					if (access != EffectiveAddressAccess.Read)
					{
						DefineAddress(register);
					}
					break;
				case 2:
				case 3:
				case 4:
					UseAddress(register);
					if (mode is 3 or 4)
					{
						DefineAddress(register);
					}
					if (access != EffectiveAddressAccess.AddressOnly)
					{
						AddMemory(register == 7 ? M68kMemorySet.Stack : M68kMemorySet.Indirect, access);
						if (register == 7 && mode is 3 or 4)
						{
							var size = EffectiveAddressSize(opcode);
							AdjustStack(mode == 3 ? size : -size);
						}
					}
					break;
				case 5:
					UseAddress(register);
					if (access != EffectiveAddressAccess.AddressOnly)
					{
						AddMemory(register == 7 ? M68kMemorySet.Stack : M68kMemorySet.Indirect, access);
					}
					break;
				case 6:
					UseAddress(register);
					UseIndex(indexExtension ?? _extensionWord);
					if (access != EffectiveAddressAccess.AddressOnly)
					{
						AddMemory(register == 7 ? M68kMemorySet.Stack : M68kMemorySet.Indirect, access);
					}
					break;
				case 7:
					if (register is 0 or 1)
					{
						AddMemory(M68kMemorySet.Known, access);
					}
					else if (register is 2 or 3)
					{
						if (register == 3) UseIndex(indexExtension ?? _extensionWord);
						AddMemory(M68kMemorySet.Indirect, access);
					}
					break;
			}
		}

		private void UseIndex(ushort extension)
		{
			var register = (extension >> 12) & 7;
			if ((extension & 0x8000) == 0) UseData(register);
			else UseAddress(register);
		}

		private void AddMemory(M68kMemorySet memory, EffectiveAddressAccess access)
		{
			if (access is EffectiveAddressAccess.Read or EffectiveAddressAccess.ReadWrite)
			{
				_readsMemory |= memory;
			}
			if (access is EffectiveAddressAccess.Write or EffectiveAddressAccess.ReadWrite)
			{
				_writesMemory |= memory;
			}
		}

		private void AdjustStack(int delta, M68kMemorySet readsMemory = M68kMemorySet.None, M68kMemorySet writesMemory = M68kMemorySet.None)
		{
			_stackDelta = _stackDelta.HasValue ? _stackDelta + delta : null;
			_readsMemory |= readsMemory;
			_writesMemory |= writesMemory;
		}

		private void UseData(int register) => _usesData |= (ushort)(1 << register);
		private void DefineData(int register) => _definesData |= (ushort)(1 << register);
		private void UseAddress(int register) => _usesAddress |= (ushort)(1 << register);
		private void DefineAddress(int register) => _definesAddress |= (ushort)(1 << register);

		private void WriteMoveConditions() =>
			_writesConditions |= M68kConditionCodeSet.Negative |
				M68kConditionCodeSet.Zero |
				M68kConditionCodeSet.Overflow |
				M68kConditionCodeSet.Carry;

		private void WriteArithmeticConditions() =>
			_writesConditions |= M68kConditionCodeSet.Negative |
				M68kConditionCodeSet.Zero |
				M68kConditionCodeSet.Overflow |
				M68kConditionCodeSet.Carry |
				M68kConditionCodeSet.Extend;

		private static int BitCount(ushort value)
		{
			var count = 0;
			while (value != 0)
			{
				value &= (ushort)(value - 1);
				count++;
			}
			return count;
		}

		private static int QuickCount(ushort opcode)
		{
			var count = (opcode >> 9) & 7;
			return count == 0 ? 8 : count;
		}

		private static int EffectiveAddressSize(ushort opcode) => (opcode & 0xF000) switch
		{
			// This size is consumed for A7 postincrement/predecrement. Byte
			// accesses advance the stack by two bytes on every supported CPU.
			0x0000 when (opcode & 0xF100) == 0x0100 || (opcode & 0xFF00) == 0x0800 => 2,
			0x0000 => (opcode & 0xC0) == 0x80 ? 4 : 2,
			0x5000 when (opcode & 0xC0) != 0xC0 => (opcode & 0xC0) == 0x80 ? 4 : 2,
			0x9000 or 0xB000 or 0xD000 when (opcode & 0xC0) == 0xC0 => (opcode & 0x100) == 0 ? 2 : 4,
			0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000 => (opcode & 0xC0) == 0x80 ? 4 : 2,
			0x2000 => 4,
			0x1000 or 0x3000 => 2,
			0x4000 => ((opcode >> 6) & 3) == 2 ? 4 : 2,
			_ => 4
		};
	}

	private enum EffectiveAddressAccess : byte
	{
		AddressOnly,
		Read,
		Write,
		ReadWrite
	}
}
