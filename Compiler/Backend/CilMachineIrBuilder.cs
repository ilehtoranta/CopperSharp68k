/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static class CilMachineIrBuilder
{
	private sealed class StackVarargsArrayCandidate
	{
		public StackVarargsArrayCandidate(int length)
		{
			Elements = new int?[length];
		}

		public int?[] Elements { get; }

		public HashSet<int> GeneratedInstructionIds { get; } = [];

		public bool IsInvalidated { get; set; }
	}

	private sealed record BlockBuildState(
		M68kMachineBlock Block,
		IReadOnlyList<CilInstruction> Instructions,
		ImmutableArray<CilStackValueKind> EntryKinds,
		List<int> EntryValues,
		List<int> ExitValues,
		int?[] EntryLocals,
		int?[] ExitLocals,
		Dictionary<int, M68kMachinePhi> LocalPhis,
		int?[] EntryArguments,
		int?[] ExitArguments,
		Dictionary<int, M68kMachinePhi> ArgumentPhis);

	public static M68kMachineFunction Build(
		CilMethod method,
		CompilationModule module,
		M68kCpuTarget cpu = M68kCpuTarget.M68000,
		bool hasRuntimeFrame = false,
		CilOptimizationPlan? optimizations = null,
		IReadOnlyList<M68kRegister?>? argumentRegisters = null,
		bool simplifyLoopPhis = false,
		bool compactIndirectAggregateCopies = false)
	{
		ValidateVolatileAccesses(method, module);
		optimizations ??= CilOptimizer.Optimize(method, module);
		var stackStates = CilStackAnalyzer.AnalyzeTypes(method, module, optimizations);
		var reachableOffsets = stackStates.Keys.ToHashSet();
		var instructions = method.Instructions
			.Where(instruction =>
				reachableOffsets.Contains(instruction.Offset) &&
				!(optimizations.TryGet(instruction.Offset, out var optimization) &&
					optimization.Kind == CilOptimizationKind.EphemeralSpanScaffolding))
			.ToArray();
		if (instructions.Length == 0)
		{
			throw new InvalidOperationException(
				$"Cannot build machine IR for empty method '{method.DisplayName}'.");
		}
		var leaders = FindLeaders(
			method,
			module,
			instructions,
			reachableOffsets,
			optimizations);
		var blockInstructions = PartitionBlocks(instructions, leaders);
		var blocksByOffset = new Dictionary<int, M68kMachineBlock>();
		var promotableAssignedArguments = GetPromotableAssignedArguments(method, module);
		var needsArgumentEntry = instructions.Any(instruction =>
				instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch &&
				(instruction.Operand is int target && target == instructions[0].Offset ||
				 instruction.Operand is int[] targets && targets.Contains(instructions[0].Offset)));
		var function = new M68kMachineFunction(method.DisplayName,
			needsArgumentEntry ? blockInstructions.Count : 0, method)
		{
			ReservedRegisters = M68kRegisterSet.None,
			SimplifyLoopPhis = simplifyLoopPhis,
			CompactIndirectAggregateCopies = compactIndirectAggregateCopies,
			HasExceptionHandlers = method.ExceptionRegions.Count != 0
		};
		for (var index = 0; index < blockInstructions.Count; index++)
		{
			var block = new M68kMachineBlock(
				index,
				blockInstructions[index][0].Offset)
			{
				IsExceptionEntry = method.ExceptionRegions.Any(region =>
					region.HandlerOffset == blockInstructions[index][0].Offset ||
					region.FilterOffset == blockInstructions[index][0].Offset)
			};
			function.Blocks.Add(block);
			blocksByOffset.Add(block.StartIlOffset, block);
		}

		ConnectBlocks(function, blockInstructions, function.Blocks, blocksByOffset);
		if (needsArgumentEntry)
		{
			// Argument definitions and local initialization happen once, even when
			// a backedge targets the first CIL instruction. Keep them out of the
			// loop so liveness cannot treat a call-clobbered argument as redefined
			// on every iteration. Promoted byref arguments also merge here.
			var argumentEntry = new M68kMachineBlock(function.EntryBlockId, -1);
			AddEdge(function, argumentEntry, function.Blocks[0]);
			function.Blocks.Insert(0, argumentEntry);
		}
		CreateExceptionRegions(function, method, blocksByOffset);
		ComputeLoopDepths(function);
		var elidedLocals = optimizations.ElidedLocalIndices;
		var promotableLocals = GetPromotableLocals(method, module, leaders, elidedLocals);
		for (var index = 0; index < method.Locals.Length; index++)
		{
			if (elidedLocals.Contains(index))
			{
				continue;
			}
			if (!promotableLocals[index])
			{
				var type = method.Locals[index];
				function.LocalHomes.Add(
					index,
					new M68kFrameHome(
						index,
							FrameHomeSize(module, type, includeAlignmentPadding: true),
							type.Kind == CilTypeKind.ManagedReference,
							GcReferenceOffsets:
								GcReferenceOffsets(module, type, method.ModuleName)));
			}
		}
		var argumentHomeIndices = method.Instructions
			.Select(instruction =>
				TryGetLoadArgumentAddressIndex(instruction, out var index) ||
				TryGetStoreArgumentIndex(instruction, out index) && !promotableAssignedArguments[index]
					? (int?)index
					: null)
			.OfType<int>()
			.ToHashSet();
		for (var argumentIndex = 0;
			argumentIndex < method.ParameterCount;
			argumentIndex++)
		{
			var type = ArgumentType(method, argumentIndex, module);
			if (module.TryGetReferenceFreeStructLayout(
					type,
					method.ModuleName,
					out var layout) &&
				layout.UsesAggregateTransport)
			{
				argumentHomeIndices.Add(argumentIndex);
			}
		}
		foreach (var argumentIndex in argumentHomeIndices.Order())
		{
			var type = ArgumentType(method, argumentIndex, module);
			function.ArgumentHomes.Add(
				argumentIndex,
				new M68kFrameHome(
					argumentIndex,
						FrameHomeSize(module, type, includeAlignmentPadding: false),
						type.Kind == CilTypeKind.ManagedReference,
						GcReferenceOffsets:
							GcReferenceOffsets(module, type, method.ModuleName)));
		}
		var aggregateTemporaryHomes = CreateAggregateTemporaryHomes(
			function,
			method,
			module,
			instructions);
		var entryLocalValues = new int?[method.Locals.Length];
		for (var index = 0; index < method.Locals.Length; index++)
		{
			if (promotableLocals[index] && !elidedLocals.Contains(index))
			{
				entryLocalValues[index] = CreateValueForType(
					function,
					method.Locals[index],
					module).Id;
			}
		}

		var states = new List<BlockBuildState>();
		var argumentValues = new int?[method.ParameterCount];
		var entryBlock = function.Blocks.Single(
			block => block.Id == function.EntryBlockId);
		for (var index = 0; index < method.ParameterCount; index++)
		{
			if (promotableAssignedArguments[index])
				_ = GetOrCreateArgumentValue(function, entryBlock, index,
					[CilStackAnalyzer.StackKindForType(ArgumentType(method, index, module))], argumentValues, argumentRegisters);
		}
		foreach (var block in function.Blocks)
		{
			var isArgumentEntry = needsArgumentEntry && block.Id == function.EntryBlockId;
			var entryKinds = isArgumentEntry ? ImmutableArray<CilStackValueKind>.Empty : stackStates[block.StartIlOffset];
			var entryValues = CreateStackValues(function, entryKinds);
			var localValues = block.Id == function.EntryBlockId
				? (int?[])entryLocalValues.Clone()
				: CreateBlockLocalValues(
					function,
					method,
					module,
					promotableLocals);
			if (block.Id == function.EntryBlockId || block.IsExceptionEntry)
			{
				foreach (var value in entryValues.Distinct())
				{
					block.Instructions.Add(function.CreateInstruction(
						M68kMachineOperation.Other,
						block.StartIlOffset,
						definitions: [value]));
				}
			}
			if (block.Id == function.EntryBlockId)
			{
				foreach (var value in localValues.OfType<int>())
				{
					block.Instructions.Add(function.CreateInstruction(
						method.InitializeLocals
							? M68kMachineOperation.Constant
							: M68kMachineOperation.Other,
						isArgumentEntry ? method.Instructions[0].Offset : block.StartIlOffset,
						definitions: [value],
						constantValue: method.InitializeLocals
							? M68kMachineConstant.Int32(0)
							: null));
				}
			}

			var blockArguments = new int?[method.ParameterCount];
			for (var index = 0; index < method.ParameterCount; index++)
			{
				if (promotableAssignedArguments[index])
					blockArguments[index] = block.Id == function.EntryBlockId ? argumentValues[index]
						: CreateValueForType(function, ArgumentType(method, index, module), module).Id;
			}
			states.Add(new BlockBuildState(
				block,
				isArgumentEntry ? [] : blockInstructions[block.Id],
				entryKinds,
				entryValues,
				new List<int>(),
				localValues,
				new int?[method.Locals.Length],
				new Dictionary<int, M68kMachinePhi>(),
				blockArguments,
				new int?[method.ParameterCount],
				new Dictionary<int, M68kMachinePhi>()));
		}

		foreach (var state in states)
		{
			if (state.Block.Id != function.EntryBlockId &&
				!state.Block.IsExceptionEntry)
			{
				AddEntryPhis(state);
				AddLocalPhis(state);
				foreach (var (value, index) in state.EntryArguments.Select((value, index) => (value, index)))
				{
					if (value is not { } definition) continue;
					var phi = new M68kMachinePhi(definition, new Dictionary<int, int>());
					state.Block.Phis.Add(phi);
					state.ArgumentPhis.Add(index, phi);
				}
			}
			LowerBlock(
				function,
				method,
				module,
				cpu,
				optimizations,
				state,
				entryBlock,
				argumentValues,
				argumentRegisters,
				aggregateTemporaryHomes);
		}
		AttachCatchValues(function, states);
		ConnectExceptionalEdges(function, states, blocksByOffset);
		PopulatePhiInputs(states);
		LowerLiteralAddressOperands(function, method, module);
		FoldIncomingStackArgumentForwarding(
			function,
			method,
			module,
			argumentValues,
			argumentRegisters);
		EliminateUnneededSpanElementOwners(function);
		MarkVolatileMemoryEffects(function);
		EliminateDeadMachineValues(function);
		PropagateNarrowExpressionWidths(function);
		M68kComparisonPromotion.Run(function);
		M68kMachineIrVerifier.Verify(function);
		M68kConditionFlowOptimizer.Run(function, method, module);
		function.OptimizationStatistics = M68kMachineOptimizer.Run(function, cpu);
		EliminateDeadMachineValues(function);
		EliminateUnusedLocalHomes(function);
		M68kManagedByrefTypeTracker.TrackAndValidate(function, method, module);
		M68kMachineCostAnalysis.Apply(function);
		M68kMachineIrVerifier.Verify(function);
		return function;
	}

	private static void ValidateVolatileAccesses(CilMethod method, CompilationModule module)
	{
		foreach (var source in method.Instructions.Where(i => i.IsVolatile))
		{
			CilType? type = source.OpCode == OpCodes.Ldfld || source.OpCode == OpCodes.Stfld ||
				source.OpCode == OpCodes.Ldsfld || source.OpCode == OpCodes.Stsfld
				? module.ResolveFieldToken((int)source.Operand!, method, source.Offset).Type
				: source.OpCode == OpCodes.Ldobj || source.OpCode == OpCodes.Stobj
					? module.ResolveTypeToken((int)source.Operand!, method, source.Offset) : null;
			if (type is not null && !type.IsSupportedScalar && !type.IsReference &&
				type.Kind is not (CilTypeKind.ManagedPointer or CilTypeKind.UnmanagedPointer or CilTypeKind.FunctionPointer) &&
				!module.IsTransparentScalarType(type))
				throw new M68kCompilationException(M68kDiagnosticIds.UnsupportedInstruction,
					"Volatile access currently requires a scalar or reference type; aggregate accesses are unsupported.", method.DisplayName, source.Offset);
		}
	}

	private static void MarkVolatileMemoryEffects(M68kMachineFunction function)
	{
		foreach (var block in function.Blocks)
		for (int index = 0; index < block.Instructions.Count; index++)
		{
			var instruction = block.Instructions[index];
			if ((instruction.SourceInstruction?.IsVolatile == true || instruction.Origin?.SourceInstruction.IsVolatile == true) &&
				(instruction.MemoryEffect & (M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write)) != 0)
				block.Instructions[index] = instruction with { MemoryEffect = instruction.MemoryEffect | M68kMachineMemoryEffect.Volatile };
		}
	}

	private static void EliminateUnneededSpanElementOwners(M68kMachineFunction function)
	{
		var instructions = function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		if (!instructions.Any(IsSpanElementCopy)) return;
		var pointerProvenance = M68kByrefProvenanceAnalyzer.Analyze(function, allowCallerBorrowedByrefs: false, out _);
		var liveness = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		var pending = new Queue<int>();
		foreach (var instruction in instructions)
		{
			// Preserve ownership for collection, span construction and returned
			// references. Pure synchronous scalar accesses need only the address.
			if (instruction.IsSafepoint)
				foreach (var value in liveness.LiveBefore[instruction.Id])
					if (pointerProvenance.TryGetValue(value, out var pointer) && pointer.OwnerValue is not null) pending.Enqueue(value);
					else EnqueueByref(value);
			if (instruction.TransportsManagedByrefOwner || instruction.Operation == M68kMachineOperation.Return)
				foreach (var value in instruction.Uses) EnqueueByref(value);
		}
		var inputs = new Dictionary<int, IEnumerable<int>>();
		foreach (var instruction in instructions)
			foreach (var definition in instruction.Definitions)
				inputs[definition] = instruction.Uses;
		foreach (var phi in function.Blocks.SelectMany(static block => block.Phis))
			inputs[phi.Definition] = phi.Inputs.Values;
		var needed = new HashSet<int>();
		while (pending.TryDequeue(out var value))
		{
			if (!needed.Add(value) || !inputs.TryGetValue(value, out var sources)) continue;
			foreach (var source in sources)
				if (function.Values[source].Width == M68kMachineValueWidth.Long &&
					function.Values[source].Kind is CilStackValueKind.ManagedPointer or CilStackValueKind.Int32 or CilStackValueKind.AggregateAddress)
					pending.Enqueue(source);
		}
		foreach (var block in function.Blocks)
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var instruction = block.Instructions[index];
				if (!IsSpanElementCopy(instruction) || needed.Contains(instruction.Definitions[0])) continue;
				block.Instructions[index] = instruction with
				{
					Uses = [instruction.Uses[0]],
					ManagedByrefProjection = M68kManagedByrefProjection.None
				};
			}
		void EnqueueByref(int value)
		{
			if (function.Values[value].Kind == CilStackValueKind.ManagedPointer) pending.Enqueue(value);
		}
		static bool IsSpanElementCopy(M68kMachineInstruction instruction) =>
			instruction.Operation == M68kMachineOperation.Copy && instruction.Uses.Length == 2 &&
			instruction.Definitions.Length == 1 && instruction.ManagedByrefProjection == M68kManagedByrefProjection.SpanData;
	}

	private static void FoldIncomingStackArgumentForwarding(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		IReadOnlyList<int?> argumentValues,
		IReadOnlyList<M68kRegister?>? argumentRegisters)
	{
		if (argumentRegisters is null)
		{
			return;
		}

		var argumentByValue = argumentValues
			.Select((value, index) => (value, index))
			.Where(static item => item.value.HasValue)
			.ToDictionary(static item => item.value!.Value, static item => item.index);
		var definitions = function.Blocks
			.SelectMany(static block => block.Instructions)
			.SelectMany(instruction => instruction.Definitions.Select(
				definition => (definition, instruction)))
			.ToDictionary(static item => item.definition, static item => item.instruction);

		foreach (var block in function.Blocks)
		{
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var push = block.Instructions[index];
				if (push.Operation != M68kMachineOperation.OutgoingArgumentPush ||
					push.ArgumentIndex != 4 ||
					push.Uses.Length != 1 ||
					function.Values[push.Uses[0]].IsGcReference ||
					ForwardsToAggressiveGuestMemoryWrapper(block, index, push.IlOffset) ||
					!TryGetIncomingArgument(push.Uses[0], out var argumentIndex) ||
					argumentIndex >= argumentRegisters.Count ||
					argumentRegisters[argumentIndex] is not null)
				{
					continue;
				}

				var scratch = function.CreateValue(
					CilStackValueKind.Int32,
					M68kMachineValueWidth.Long,
					M68kRegisterSet.From(M68kRegister.D0),
					precoloredRegister: M68kRegister.D0);
				// The folded push no longer uses the SSA value. Preserve its
				// parameter identity for direct-call frame provenance.
				if (argumentValues[argumentIndex] is int incoming && function.Values[incoming].Kind == CilStackValueKind.ManagedPointer)
					(function.ForwardedByrefArguments ??= [])[incoming] = argumentIndex;
				block.Instructions[index] = push with
				{
					Operation = M68kMachineOperation.IncomingArgumentPush,
					Uses = [],
					Definitions = [scratch.Id],
					SpillSlotIndex = argumentIndex
				};
			}
		}

		bool ForwardsToAggressiveGuestMemoryWrapper(
			M68kMachineBlock block,
			int pushIndex,
			int ilOffset)
		{
			if (!M68kMachineInliningPolicy.AllowsGuestMemoryWrapper(method))
			{
				return false;
			}
			var call = block.Instructions
				.Skip(pushIndex + 1)
				.TakeWhile(instruction => instruction.IlOffset == ilOffset)
				.FirstOrDefault(static instruction =>
					instruction.Operation == M68kMachineOperation.Call);
			if (call?.Origin?.SourceInstruction is not
				{ Operand: int token } source)
			{
				return false;
			}
			var reference = module.ResolveMethodToken(token, method, source.Offset);
			var candidate = reference.Definition;
			if (source.ConstrainedTypeToken is { } constrainedTypeToken &&
				candidate is not null)
			{
				if (!module.TryResolveConstrainedValueInterfaceImplementation(
						method, constrainedTypeToken, source.Offset, candidate,
						out candidate))
					return false;
			}
			if (candidate is null ||
				(candidate.ImplAttributes & MethodImplAttributes.AggressiveInlining) == 0 ||
				candidate.Instructions.Count > 8 ||
				candidate.Instructions.LastOrDefault()?.OpCode != OpCodes.Ret)
			{
				return false;
			}
			var calls = candidate.Instructions.Where(instruction =>
				instruction.OpCode == OpCodes.Call ||
				instruction.OpCode == OpCodes.Callvirt).ToArray();
			if (calls is not [var intrinsic] || intrinsic.Operand is not int intrinsicToken)
			{
				return false;
			}
			var intrinsicReference = module.ResolveMethodToken(
				intrinsicToken,
				candidate,
				intrinsic.Offset);
			return M68kMachineInliningPolicy.IsGuestMemoryIntrinsic(
				intrinsicReference.ImportName);
		}

		bool TryGetIncomingArgument(int initialValue, out int argumentIndex)
		{
			var value = initialValue;
			var visited = new HashSet<int>();
			while (visited.Add(value))
			{
				if (argumentByValue.TryGetValue(value, out argumentIndex))
				{
					return true;
				}
				if (!definitions.TryGetValue(value, out var definition) ||
					definition.Uses.Length != 1 ||
					!IsForwardingIdentity(definition))
				{
					break;
				}
				value = definition.Uses[0];
			}
			argumentIndex = -1;
			return false;
		}

		bool IsForwardingIdentity(M68kMachineInstruction definition)
		{
			if (definition.Operation == M68kMachineOperation.Copy ||
				definition.Operation == M68kMachineOperation.Convert &&
				definition.SourceInstruction?.OpCode == OpCodes.Conv_U)
			{
				return true;
			}
			if (definition.Operation != M68kMachineOperation.Call ||
				definition.SourceInstruction is not { Operand: int token } source)
			{
				return false;
			}
			return module.ResolveMethodToken(
				token,
				method,
				source.Offset).ImportName == "intrinsic:amiga-vararg-from-value";
		}
	}

	private static void PropagateNarrowExpressionWidths(
		M68kMachineFunction function)
	{
		var instructions = function.Blocks
			.SelectMany(static block => block.Instructions)
			.ToArray();
		var definitions = instructions
			.SelectMany(instruction => instruction.Definitions.Select(
				definition => (definition, instruction)))
			.ToDictionary(static item => item.definition, static item => item.instruction);
		var users = new Dictionary<int, List<M68kMachineInstruction>>();
		foreach (var instruction in instructions)
		{
			foreach (var use in instruction.Uses)
			{
				if (!users.TryGetValue(use, out var valueUsers))
				{
					valueUsers = [];
					users.Add(use, valueUsers);
				}
				valueUsers.Add(instruction);
			}
		}
		var phiInputs = function.Blocks
			.SelectMany(static block => block.Phis)
			.SelectMany(static phi => phi.Inputs.Values)
			.ToHashSet();

		foreach (var conversion in instructions.Where(instruction =>
			instruction.Operation == M68kMachineOperation.Convert &&
			instruction.Uses.Length == 1 &&
			instruction.Definitions.Length == 1 &&
			IsNarrowConversion(instruction.SourceInstruction?.OpCode)))
		{
			var targetKind = function.Values[conversion.Definitions[0]].Kind;
			NarrowExpression(
				conversion.Uses[0],
				targetKind,
				conversion,
				function,
				definitions,
				users,
				phiInputs,
				[]);
		}
	}

	private static void NarrowExpression(
		int valueId,
		CilStackValueKind targetKind,
		M68kMachineInstruction consumer,
		M68kMachineFunction function,
		IReadOnlyDictionary<int, M68kMachineInstruction> definitions,
		IReadOnlyDictionary<int, List<M68kMachineInstruction>> users,
		IReadOnlySet<int> phiInputs,
		HashSet<int> visited)
	{
		if (!visited.Add(valueId) ||
			phiInputs.Contains(valueId) ||
			!definitions.TryGetValue(valueId, out var definition) ||
			!users.TryGetValue(valueId, out var valueUsers) ||
			valueUsers.Count != 1 ||
			valueUsers[0].Id != consumer.Id ||
			!CanNarrowExpressionOperation(definition))
		{
			return;
		}

		var targetWidth = WidthFor(targetKind);
		var value = function.Values[valueId];
		bool useShiftSourceKind = false;
		if (definition.Operation == M68kMachineOperation.Shift &&
			definition.SourceInstruction?.OpCode != OpCodes.Shl)
		{
			// A narrowed left shift retains the same low result bits, but a
			// right shift can move source bits from above the target width into
			// the converted result. Only narrow a right shift when its source
			// was already no wider than that result.
			if (definition.Uses.Length == 0 ||
				function.Values[definition.Uses[0]].Width > targetWidth)
				return;

			// A small source is promoted to Int32 before a CIL shr. Its sign
			// extension determines the vacant bits, even when the conversion
			// consuming the shift has the opposite signedness.
			var sourceKind = function.Values[definition.Uses[0]].Kind;
			if (definition.SourceInstruction?.OpCode == OpCodes.Shr && CilStackValueLayout.IsSmall(sourceKind))
			{
				useShiftSourceKind = true;
				bool signed = sourceKind is CilStackValueKind.SignedByte or CilStackValueKind.SignedWord;
				targetKind = targetWidth == M68kMachineValueWidth.Byte
					? signed ? CilStackValueKind.SignedByte : CilStackValueKind.UnsignedByte
					: signed ? CilStackValueKind.SignedWord : CilStackValueKind.UnsignedWord;
			}
		}
		if (value.Width == M68kMachineValueWidth.Long || useShiftSourceKind && value.Width == targetWidth)
		{
			function.Values[valueId] = value with
			{
				Kind = targetKind,
				Width = targetWidth,
				AllowedRegisters = M68kRegisterSet.Data
			};
		}
		else if (value.Width != targetWidth)
		{
			return;
		}

		var operandCount = definition.Operation == M68kMachineOperation.Shift
			? Math.Min(1, definition.Uses.Length)
			: definition.Uses.Length;
		for (var index = 0; index < operandCount; index++)
		{
			NarrowExpression(
				definition.Uses[index],
				targetKind,
				definition,
				function,
				definitions,
				users,
				phiInputs,
				visited);
		}
	}

	private static bool CanNarrowExpressionOperation(
		M68kMachineInstruction instruction)
	{
		if (instruction.SourceInstruction?.OpCode is var op &&
			(op == OpCodes.Add_Ovf ||
			 op == OpCodes.Add_Ovf_Un ||
			 op == OpCodes.Sub_Ovf ||
			 op == OpCodes.Sub_Ovf_Un ||
			 op == OpCodes.Mul_Ovf ||
			 op == OpCodes.Mul_Ovf_Un))
		{
			return false;
		}

		return instruction.Operation is
			M68kMachineOperation.Copy or
			M68kMachineOperation.Add or
			M68kMachineOperation.Subtract or
			M68kMachineOperation.Multiply or
			M68kMachineOperation.And or
			M68kMachineOperation.Or or
			M68kMachineOperation.Xor or
			M68kMachineOperation.Negate or
			M68kMachineOperation.Not or
			M68kMachineOperation.Shift;
	}

	private static bool IsNarrowConversion(OpCode? op) =>
		op == OpCodes.Conv_I1 || op == OpCodes.Conv_U1 ||
		op == OpCodes.Conv_I2 || op == OpCodes.Conv_U2;

	internal static void EliminateUnusedLocalHomes(M68kMachineFunction function)
	{
		var readHomes = function.Blocks
			.SelectMany(static block => block.Instructions)
			.Where(static instruction =>
				instruction.Operation is
					M68kMachineOperation.LocalLoad or
					M68kMachineOperation.LocalAddress or
					M68kMachineOperation.Unbox or
					M68kMachineOperation.AggregateFieldLoad or
					M68kMachineOperation.AggregateArrayLoad or
					M68kMachineOperation.AggregateIndirectLoad or
					M68kMachineOperation.AggregateIndirectCopy)
			.Select(static instruction => instruction.ArgumentIndex)
			.OfType<int>()
			.ToHashSet();
		var unusedHomes = function.LocalHomes
			.Where(entry => !entry.Value.HasGcReferences && !readHomes.Contains(entry.Key))
			.Select(static entry => entry.Key)
			.ToHashSet();
		if (unusedHomes.Count == 0)
		{
			return;
		}
		foreach (var block in function.Blocks)
		{
			block.Instructions.RemoveAll(instruction =>
				instruction.Operation == M68kMachineOperation.LocalStore &&
				instruction.ArgumentIndex is { } index &&
				unusedHomes.Contains(index));
		}
		foreach (var index in unusedHomes)
		{
			function.LocalHomes.Remove(index);
		}
	}

	private static void EliminateDeadMachineValues(
		M68kMachineFunction function)
	{
		bool changed;
		do
		{
			var phisByDefinition = function.Blocks
				.SelectMany(static block => block.Phis)
				.ToDictionary(static phi => phi.Definition);
			var livePhiValues = function.Blocks
				.SelectMany(static block => block.Instructions)
				.SelectMany(static instruction => instruction.Uses)
				.ToHashSet();
			var pending = new Stack<int>(livePhiValues);
			while (pending.TryPop(out var value))
			{
				if (!phisByDefinition.TryGetValue(value, out var phi))
				{
					continue;
				}
				foreach (var input in phi.Inputs.Values)
				{
					if (livePhiValues.Add(input))
					{
						pending.Push(input);
					}
				}
			}
			changed = false;
			foreach (var block in function.Blocks)
			{
				changed |= block.Phis.RemoveAll(phi =>
					!livePhiValues.Contains(phi.Definition)) != 0;
			}
			var used = function.Blocks
				.SelectMany(static block =>
					block.Instructions.SelectMany(static instruction =>
						instruction.Uses.Concat(
							instruction.LogicalCall?.ArgumentValueIds ?? [])
						.Concat(instruction.LogicalCall?.ResultValueIds ?? []))
					.Concat(block.Phis.SelectMany(static phi =>
						phi.Inputs.Values)))
				.ToHashSet();
			foreach (var block in function.Blocks)
			{
				changed |= block.Instructions.RemoveAll(instruction =>
					instruction.Definitions.Length != 0 &&
					instruction.Definitions.All(definition =>
						!used.Contains(definition)) &&
					IsDeadMachineInstructionRemovable(instruction)) != 0;
			}
		}
		while (changed);

		var referenced = function.Blocks
			.SelectMany(static block =>
				block.Instructions.SelectMany(static instruction =>
					instruction.Uses.Concat(instruction.Definitions)
						.Concat(instruction.LogicalCall?.ArgumentValueIds ?? [])
						.Concat(instruction.LogicalCall?.ResultValueIds ?? []))
				.Concat(block.Phis.SelectMany(static phi =>
					phi.Inputs.Values.Append(phi.Definition))))
			.ToHashSet();
		foreach (var value in function.Values.Keys
			.Where(value => !referenced.Contains(value))
			.ToArray())
		{
			function.Values.Remove(value);
		}
	}

	private static bool IsDeadMachineInstructionRemovable(
		M68kMachineInstruction instruction) =>
		instruction.MemoryEffect == M68kMachineMemoryEffect.None &&
		!instruction.IsSafepoint &&
		!instruction.MayThrow &&
		instruction.Operation is
			M68kMachineOperation.Argument or
			M68kMachineOperation.Copy or
			M68kMachineOperation.Constant or
			M68kMachineOperation.Address or
			M68kMachineOperation.Other;

	private static bool[] GetPromotableLocals(
		CilMethod method,
		CompilationModule module,
		IReadOnlySet<int> leaders,
		IReadOnlySet<int>? excludedLocals = null)
	{
		var result = new bool[method.Locals.Length];
		if (method.ExceptionRegions.Count != 0)
		{
			return result;
		}
		for (var index = 0; index < method.Locals.Length; index++)
		{
			if (excludedLocals?.Contains(index) == true)
			{
				continue;
			}
			var localIndex = index;
			result[index] =
				!method.Instructions.Select((instruction, instructionIndex) =>
						(Instruction: instruction, Index: instructionIndex))
					.Any(item =>
						TryGetLoadLocalAddressIndex(
							item.Instruction,
							out var addressed) &&
						addressed == localIndex &&
						!IsRegisterTransparentAddressAccess(
							method,
							module,
							leaders,
							localIndex,
							item.Index)) &&
				(method.Locals[index].IsSupportedScalar ||
				 method.Locals[index].IsReference ||
				 // Wider nullable values use aggregate-address stack values and
				 // therefore require an addressable local home.
				 module.IsCompactNullableType(method.Locals[index]) ||
				 IsAddressType(method.Locals[index]) ||
				 module.IsTransparentScalarType(method.Locals[index]));
		}
		return result;
	}

	private static bool[] GetPromotableAssignedArguments(CilMethod method, CompilationModule module)
	{
		var result = new bool[method.ParameterCount];
		// Keep scalar assignments in SSA so values, projected owners and readonly
		// referent types follow assignments through loops. Address-taken parameters and exception
		// handlers still require frame storage and remain outside this shape.
		if (method.ExceptionRegions.Count != 0) return result;
		var addressed = method.Instructions
			.Select(instruction => TryGetLoadArgumentAddressIndex(instruction, out var index) ? (int?)index : null)
			.OfType<int>().ToHashSet();
		foreach (var instruction in method.Instructions)
		{
			if (TryGetStoreArgumentIndex(instruction, out var index) &&
				!addressed.Contains(index) && ArgumentType(method, index, module) is { IsSupportedScalar: true, Size: > 0 and <= 4 })
				result[index] = true;
		}
		return result;
	}

	private static bool IsRegisterTransparentAddressAccess(
		CilMethod method,
		CompilationModule module,
		IReadOnlySet<int> leaders,
		int localIndex,
		int addressInstructionIndex)
	{
		if (method.Instructions.Any(i => i.IsVolatile)) return false;
		var localType = method.Locals[localIndex];
		var isTransparentScalar = module.IsTransparentScalarType(localType);
		var isCompactNullable =
			module.IsCompactNullableType(localType);
		if (!isTransparentScalar && !isCompactNullable)
		{
			return false;
		}
		for (var index = addressInstructionIndex + 1;
			index < method.Instructions.Count;
			index++)
		{
			var instruction = method.Instructions[index];
			if (instruction.OpCode == OpCodes.Nop)
			{
				continue;
			}
			if (instruction.OpCode != OpCodes.Call &&
				instruction.OpCode != OpCodes.Callvirt)
			{
				return false;
			}
			var target = module.ResolveMethodToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset);
			if (isCompactNullable)
			{
				return target.ImportName?.StartsWith(
						"intrinsic:nullable-has-value:",
						StringComparison.Ordinal) == true ||
					target.ImportName?.StartsWith(
						"intrinsic:nullable-get-value:",
						StringComparison.Ordinal) == true;
			}
			if (target.ImportName is "intrinsic:aptr-is-null" or "intrinsic:aptr-is-not-null")
			{
				// A second predecessor might instead supply a real managed address.
				for (int i = addressInstructionIndex + 1; i <= index; i++)
					if (leaders.Contains(method.Instructions[i].Offset)) return false;
				return true;
			}
			return target.Signature.ParameterTypes.Length == 0 &&
				target.Signature.ReturnType.DisplayName == "uint" &&
				target.ImportName is { } rawImport &&
				rawImport.StartsWith("intrinsic:", StringComparison.Ordinal) &&
				rawImport.EndsWith("-raw", StringComparison.Ordinal);
		}
		return false;
	}

	private static int FrameHomeSize(
		CompilationModule module,
		CilType type,
		bool includeAlignmentPadding)
	{
		var slotLongs =
			type.IsSupportedScalar && type.Size == 8 ? 2 :
			type.IsNullable && !(module.IsCompactNullableType(type))
				? checked((type.Size + 3) / 4)
				: module.IsSupportedStructType(type)
					? module.GetStructSlotLongs(type)
					: 1;
		if (includeAlignmentPadding &&
			module.RequiresLongAlignedStackAddress(type))
		{
			slotLongs++;
		}
		return checked(slotLongs * 4);
	}

	private static IReadOnlyList<int> GcReferenceOffsets(
		CompilationModule module,
		CilType type,
		string moduleName)
	{
		if (CompilationModule.IsSupportedSpanLikeType(type))
		{
			return [8];
		}
		if (!module.TryGetStructLayout(type, moduleName, out var layout) ||
			layout.ReferenceBitmap == 0)
		{
			return [];
		}
		return Enumerable.Range(0, 32)
			.Where(index => (layout.ReferenceBitmap & (1u << index)) != 0)
			.Select(static index => index * 4)
			.ToArray();
	}

	private static IReadOnlyDictionary<int, int> CreateAggregateTemporaryHomes(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		IReadOnlyList<CilInstruction> reachableInstructions)
	{
		var result = new Dictionary<int, int>();
		var nextHomeIndex = method.Locals.Length;
		foreach (var instruction in reachableInstructions)
		{
			CilType type;
			if (instruction.OpCode == OpCodes.Unbox_Any)
			{
				type = module.ResolveTypeToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset);
			}
			else if (instruction.OpCode == OpCodes.Ldfld ||
				instruction.OpCode == OpCodes.Ldsfld)
			{
				type = module.ResolveFieldToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset).Type;
			}
			else if (instruction.OpCode == OpCodes.Ldelem)
			{
				type = module.ResolveTypeToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset);
			}
			else if (instruction.OpCode == OpCodes.Ldobj)
			{
				type = module.ResolveTypeToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset);
			}
			else
			{
				continue;
			}
			if (!module.TryGetReferenceFreeStructLayout(
					type,
					method.ModuleName,
					out var layout) ||
				!layout.UsesAggregateTransport)
			{
				continue;
			}

			var next = method.Instructions.FirstOrDefault(candidate =>
				candidate.Offset == instruction.NextOffset);
			if (next is not null &&
				TryGetStoreLocalIndex(next, out var localIndex) &&
				localIndex >= 0 &&
				localIndex < method.Locals.Length &&
				method.Locals[localIndex].DisplayName == type.DisplayName &&
				function.LocalHomes.ContainsKey(localIndex))
			{
				continue;
			}

			var homeIndex = nextHomeIndex++;
			function.LocalHomes.Add(
				homeIndex,
				new M68kFrameHome(
					homeIndex,
					layout.Size,
					IsGcReference: false,
					Initialize: layout.ReferenceBitmap != 0,
					GcReferenceOffsets: GcReferenceOffsets(module, type, method.ModuleName)));
			result.Add(instruction.Offset, homeIndex);
		}
		return result;
	}

	private static int AllocateAggregateTemporaryHome(
		M68kMachineFunction function,
		CilMethod method,
		int size,
		IReadOnlyList<int>? gcReferenceOffsets = null,
		bool reusableDirectReturn = false)
	{
		var reusableKey = (size, string.Join(',', gcReferenceOffsets ?? []));
		if (reusableDirectReturn &&
			function.ReusableAggregateReturnHomes.TryGetValue(reusableKey,
				out var reusableHome))
		{
			return reusableHome;
		}
		var homeIndex = function.LocalHomes.Keys
			.Where(index => index >= method.Locals.Length)
			.DefaultIfEmpty(method.Locals.Length - 1)
			.Max() + 1;
		function.LocalHomes.Add(
			homeIndex,
			new M68kFrameHome(
				homeIndex,
				size,
				IsGcReference: false,
				Initialize: gcReferenceOffsets is { Count: > 0 },
				GcReferenceOffsets: gcReferenceOffsets));
		if (reusableDirectReturn)
			function.ReusableAggregateReturnHomes.Add(reusableKey, homeIndex);
		return homeIndex;
	}

	private static bool IsDirectAggregateReturn(CilMethod method,
		CilInstruction call)
	{
		CilInstruction? NextNonNop(int offset)
		{
			while (true)
			{
				var instruction = method.Instructions.FirstOrDefault(candidate =>
					candidate.Offset == offset);
				if (instruction?.OpCode != OpCodes.Nop) return instruction;
				offset = instruction.NextOffset;
			}
		}

		var next = NextNonNop(call.NextOffset);
		if (next?.OpCode == OpCodes.Ret) return true;
		if (next is null || !TryGetStoreLocalIndex(next, out var returnedLocal))
			return false;

		next = NextNonNop(next.NextOffset);
		if (next is not null &&
			(next.OpCode == OpCodes.Br || next.OpCode == OpCodes.Br_S))
		{
			if (next.Operand is not int returnOffset) return false;
			next = NextNonNop(returnOffset);
		}

		if (next is null ||
			!TryGetLoadLocalIndex(next, out var loadedLocal) ||
			loadedLocal != returnedLocal)
			return false;

		next = NextNonNop(next.NextOffset);
		return next?.OpCode == OpCodes.Ret;
	}

	private static CilType ArgumentType(CilMethod method, int argumentIndex, CompilationModule module)
	{
		if (method.Signature.Header.IsInstance)
		{
			if (argumentIndex == 0)
			{
				if (module.IsValueTypeMethod(method) && !module.IsTransparentScalarType(module.GetMethodDeclaringType(method)))
				{
					var owner = method.ConstructedDeclaringType ?? module.GetMethodDeclaringType(method);
					return new CilType(CilTypeKind.ManagedPointer, 4, owner.DisplayName + "&", owner);
				}
				return new CilType(
					CilTypeKind.ManagedReference,
					4,
					method.DisplayName.Split("::", 2, StringSplitOptions.None)[0]);
			}
			argumentIndex--;
		}
		return method.Signature.ParameterTypes[argumentIndex];
	}

	private static bool IsTransparentScalarArgumentLoad(CilInstruction producer,
		CilMethod method, CompilationModule module)
	{
		if (TryGetLoadArgumentIndex(producer, out var argument))
			return module.IsTransparentScalarType(ArgumentType(method, argument, module));
		return false;
	}

	private static int?[] CreateBlockLocalValues(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		IReadOnlyList<bool> promotableLocals)
	{
		var result = new int?[method.Locals.Length];
		for (var index = 0; index < method.Locals.Length; index++)
		{
			if (promotableLocals[index])
			{
				result[index] = CreateValueForType(
					function,
					method.Locals[index],
					module).Id;
			}
		}
		return result;
	}

	private static HashSet<int> FindLeaders(
		CilMethod method,
		CompilationModule module,
		IReadOnlyList<CilInstruction> instructions,
		IReadOnlySet<int> reachableOffsets,
		CilOptimizationPlan optimizations)
	{
		var leaders = new HashSet<int> { instructions[0].Offset };
		foreach (var region in method.ExceptionRegions)
		{
			foreach (var boundary in new[]
				{
					region.TryOffset,
					region.TryEnd,
					region.HandlerOffset,
					region.HandlerEnd
				})
			{
				if (reachableOffsets.Contains(boundary))
				{
					leaders.Add(boundary);
				}
			}
			if (reachableOffsets.Contains(region.HandlerOffset))
			{
				leaders.Add(region.HandlerOffset);
			}
			if (region.FilterOffset >= 0 &&
				reachableOffsets.Contains(region.FilterOffset))
			{
				leaders.Add(region.FilterOffset);
			}
		}

		for (var instructionIndex = 0;
			instructionIndex < instructions.Count;
			instructionIndex++)
		{
			var instruction = instructions[instructionIndex];
			if (method.ExceptionRegions.Count != 0 &&
				MayThrow(instruction.OpCode) &&
				instructionIndex + 1 < instructions.Count &&
				!IsAggregateDirectStorePair(
					method,
					module,
					instruction,
					instructions[instructionIndex + 1]) &&
				!optimizations.IsOptimizationInterior(
					method.Instructions,
					instruction.NextOffset) &&
				reachableOffsets.Contains(instruction.NextOffset))
			{
				leaders.Add(instruction.NextOffset);
			}
			if (instruction.OpCode == OpCodes.Switch)
			{
				foreach (var target in (int[])instruction.Operand!)
				{
					if (reachableOffsets.Contains(target))
					{
						leaders.Add(target);
					}
				}
			}
			else if (instruction.OpCode.FlowControl is
					FlowControl.Branch or FlowControl.Cond_Branch &&
				instruction.Operand is int target &&
				reachableOffsets.Contains(target))
			{
				leaders.Add(target);
			}

			if (EndsBlock(instruction.OpCode) &&
				reachableOffsets.Contains(instruction.NextOffset))
			{
				leaders.Add(instruction.NextOffset);
			}
		}
		return leaders;
	}

	private static bool IsAggregateDirectStorePair(
		CilMethod method,
		CompilationModule module,
		CilInstruction producer,
		CilInstruction consumer)
	{
		if (producer.NextOffset != consumer.Offset ||
			!TryGetStoreLocalIndex(consumer, out var localIndex) ||
			localIndex < 0 || localIndex >= method.Locals.Length)
		{
			return false;
		}
		CilType type;
		if (producer.OpCode == OpCodes.Unbox_Any ||
			producer.OpCode == OpCodes.Ldelem ||
			producer.OpCode == OpCodes.Ldobj)
		{
			type = module.ResolveTypeToken(
				(int)producer.Operand!,
				method,
				producer.Offset);
		}
		else if (producer.OpCode == OpCodes.Ldfld ||
			producer.OpCode == OpCodes.Ldsfld)
		{
			type = module.ResolveFieldToken(
				(int)producer.Operand!,
				method,
				producer.Offset).Type;
		}
		else
		{
			return false;
		}
		return method.Locals[localIndex].DisplayName == type.DisplayName &&
			module.TryGetReferenceFreeStructLayout(
				type,
				method.ModuleName,
				out var layout) &&
			layout.UsesAggregateTransport;
	}

	private static List<IReadOnlyList<CilInstruction>> PartitionBlocks(
		IReadOnlyList<CilInstruction> instructions,
		IReadOnlySet<int> leaders)
	{
		var result = new List<IReadOnlyList<CilInstruction>>();
		var current = new List<CilInstruction>();
		foreach (var instruction in instructions)
		{
			if (current.Count != 0 && leaders.Contains(instruction.Offset))
			{
				result.Add(current);
				current = new List<CilInstruction>();
			}
			current.Add(instruction);
		}
		if (current.Count != 0)
		{
			result.Add(current);
		}
		return result;
	}

	private static void ConnectBlocks(
		M68kMachineFunction function,
		IReadOnlyList<IReadOnlyList<CilInstruction>> blockInstructions,
		IReadOnlyList<M68kMachineBlock> blocks,
		IReadOnlyDictionary<int, M68kMachineBlock> blocksByOffset)
	{
		for (var index = 0; index < blocks.Count; index++)
		{
			var block = blocks[index];
			var last = blockInstructions[index][^1];
			if (last.OpCode == OpCodes.Switch)
			{
				foreach (var target in (int[])last.Operand!)
				{
					AddEdge(function, block, blocksByOffset[target]);
				}
				if (blocksByOffset.TryGetValue(last.NextOffset, out var switchFallthrough))
				{
					AddEdge(function, block, switchFallthrough);
				}
				continue;
			}
			if (last.OpCode.FlowControl == FlowControl.Cond_Branch)
			{
				AddEdge(function, block, blocksByOffset[(int)last.Operand!]);
				if (blocksByOffset.TryGetValue(last.NextOffset, out var fallthrough))
				{
					AddEdge(function, block, fallthrough);
				}
				continue;
			}
			if (last.OpCode.FlowControl == FlowControl.Branch)
			{
				AddEdge(function, block, blocksByOffset[(int)last.Operand!]);
				continue;
			}
			if (last.OpCode.FlowControl is FlowControl.Return or FlowControl.Throw ||
				last.OpCode == OpCodes.Endfinally)
			{
				continue;
			}
			if (index + 1 < blocks.Count)
			{
				AddEdge(function, block, blocks[index + 1]);
			}
		}
	}

	private static void AddEdge(
		M68kMachineFunction function,
		M68kMachineBlock from,
		M68kMachineBlock to)
	{
		function.AddEdge(from, to);
	}

	private static void CreateExceptionRegions(
		M68kMachineFunction function,
		CilMethod method,
		IReadOnlyDictionary<int, M68kMachineBlock> blocksByOffset)
	{
		for (var index = 0; index < method.ExceptionRegions.Count; index++)
		{
			var source = method.ExceptionRegions[index];
			if (!blocksByOffset.TryGetValue(source.HandlerOffset, out var handlerEntry))
			{
				continue;
			}
			var tryBlocks = function.Blocks
				.Where(block => block.StartIlOffset >= source.TryOffset &&
					block.StartIlOffset < source.TryEnd)
				.Select(static block => block.Id)
				.ToArray();
			var handlerBlocks = function.Blocks
				.Where(block => block.StartIlOffset >= source.HandlerOffset &&
					block.StartIlOffset < source.HandlerEnd)
				.Select(static block => block.Id)
				.ToArray();
			var parent = method.ExceptionRegions
				.Select((region, regionIndex) => (region, regionIndex))
				.Where(candidate => candidate.regionIndex != index &&
					candidate.region.TryOffset <= source.TryOffset &&
					candidate.region.TryEnd >= source.HandlerEnd &&
					(candidate.region.TryOffset != source.TryOffset ||
					 candidate.region.TryEnd != source.TryEnd))
				.OrderBy(candidate =>
					candidate.region.TryEnd - candidate.region.TryOffset)
				.Select(static candidate => (int?)candidate.regionIndex)
				.FirstOrDefault();
			function.ExceptionRegions.Add(new M68kMachineExceptionRegion(
				index,
				source,
				handlerEntry.Id,
				tryBlocks,
				handlerBlocks,
				parent));
		}
		foreach (var block in function.Blocks)
		{
			block.ActiveExceptionRegionIds.AddRange(function.ExceptionRegions
				.Where(region => region.TryBlockIds.Contains(block.Id))
				.OrderByDescending(region => region.SourceRegion.TryOffset)
				.ThenBy(region => region.SourceRegion.TryEnd)
				.Select(static region => region.Id));
		}
	}

	private static void AttachCatchValues(
		M68kMachineFunction function,
		IReadOnlyList<BlockBuildState> states)
	{
		var statesByBlock = states.ToDictionary(static state => state.Block.Id);
		foreach (var region in function.ExceptionRegions.Where(static region =>
			region.SourceRegion.IsCatch))
		{
			var state = statesByBlock[region.HandlerEntryBlockId];
			region.CatchValueId = state.EntryValues.FirstOrDefault();
		}
	}

	private static void ConnectExceptionalEdges(
		M68kMachineFunction function,
		IReadOnlyList<BlockBuildState> states,
		IReadOnlyDictionary<int, M68kMachineBlock> blocksByOffset)
	{
		var blocks = function.Blocks.ToDictionary(static block => block.Id);
		var regions = function.ExceptionRegions.ToDictionary(static region => region.Id);
		foreach (var block in function.Blocks.Where(block =>
			block.Instructions.Any(static instruction => instruction.MayThrow)))
		{
			var active = block.ActiveExceptionRegionIds
				.Select(id => regions[id])
				.ToArray();
			if (active.Length == 0)
			{
				continue;
			}
			var innermost = active[0].SourceRegion;
			foreach (var region in active.Where(region =>
				region.SourceRegion.TryOffset == innermost.TryOffset &&
				region.SourceRegion.TryEnd == innermost.TryEnd))
			{
				function.AddEdge(
					block,
					blocks[region.HandlerEntryBlockId],
					M68kMachineEdgeKind.ExceptionDispatch,
					region.Id);
			}
		}

		foreach (var state in states)
		{
			var last = state.Instructions.LastOrDefault();
			if (last is null ||
				last.OpCode != OpCodes.Leave && last.OpCode != OpCodes.Leave_S ||
				last.Operand is not int continuationOffset)
			{
				continue;
			}
			var finallyRegion = function.ExceptionRegions
				.Where(region => region.SourceRegion.IsFinally &&
					last.Offset >= region.SourceRegion.TryOffset &&
					last.Offset < region.SourceRegion.TryEnd)
				.OrderBy(region => region.SourceRegion.TryLength)
				.FirstOrDefault();
			if (finallyRegion is null ||
				!blocksByOffset.TryGetValue(continuationOffset, out var continuation))
			{
				continue;
			}
			function.AddEdge(
				state.Block,
				blocks[finallyRegion.HandlerEntryBlockId],
				M68kMachineEdgeKind.LeaveToFinally,
				finallyRegion.Id);
			foreach (var handlerState in states.Where(candidate =>
				finallyRegion.HandlerBlockIds.Contains(candidate.Block.Id) &&
				candidate.Instructions.LastOrDefault()?.OpCode == OpCodes.Endfinally))
			{
				function.AddEdge(
					handlerState.Block,
					continuation,
					M68kMachineEdgeKind.FinallyContinuation,
					finallyRegion.Id);
			}
		}
	}

	private static void ComputeLoopDepths(M68kMachineFunction function)
	{
		M68kControlFlowAnalysis.ComputeLoopDepths(function);
	}

	private static List<int> CreateStackValues(
		M68kMachineFunction function,
		ImmutableArray<CilStackValueKind> kinds)
	{
		var result = new List<int>(kinds.Length);
		for (var index = 0; index < kinds.Length;)
		{
			var kind = kinds[index];
			if (kind is CilStackValueKind.Int64 or CilStackValueKind.Float64 &&
				index + 1 < kinds.Length &&
				kinds[index + 1] == kind)
			{
				var pair = CreateValue(function, kind, M68kMachineValueWidth.LongPair);
				result.Add(pair.Id);
				result.Add(pair.Id);
				index += 2;
				continue;
			}

			var value = CreateValue(function, kind, WidthFor(kind));
			result.Add(value.Id);
			index++;
		}
		return result;
	}

	private static void AddEntryPhis(BlockBuildState state)
	{
		for (var index = 0; index < state.EntryValues.Count; index++)
		{
			if (index != 0 &&
				state.EntryValues[index] == state.EntryValues[index - 1])
			{
				continue;
			}
			state.Block.Phis.Add(new M68kMachinePhi(
				state.EntryValues[index],
				new Dictionary<int, int>()));
		}
	}

	private static void AddLocalPhis(BlockBuildState state)
	{
		for (var index = 0; index < state.EntryLocals.Length; index++)
		{
			if (state.EntryLocals[index] is not { } value)
			{
				continue;
			}
			var phi = new M68kMachinePhi(value, new Dictionary<int, int>());
			state.Block.Phis.Add(phi);
			state.LocalPhis.Add(index, phi);
		}
	}

	private static void LowerBlock(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		M68kCpuTarget cpu,
		CilOptimizationPlan optimizations,
		BlockBuildState state,
		M68kMachineBlock entryBlock,
		int?[] argumentValues,
		IReadOnlyList<M68kRegister?>? argumentRegisters,
		IReadOnlyDictionary<int, int> aggregateTemporaryHomes)
	{
		var stackKinds = state.EntryKinds;
		var stackValues = new List<int>(state.EntryValues);
		var localValues = (int?[])state.EntryLocals.Clone();
		var assignedArguments = (int?[])state.EntryArguments.Clone();
		var stackVarargsArrays =
			new Dictionary<int, StackVarargsArrayCandidate>();
		for (var instructionIndex = 0;
			instructionIndex < state.Instructions.Count;
			instructionIndex++)
		{
			var instruction = state.Instructions[instructionIndex];
			if (optimizations.TryGet(instruction.Offset, out var optimization))
			{
				var endOffset = method.Instructions[optimization.EndIndex].Offset;
				var localEndIndex = instructionIndex;
				while (localEndIndex < state.Instructions.Count &&
					state.Instructions[localEndIndex].Offset != endOffset)
				{
					localEndIndex++;
				}
				if (localEndIndex >= state.Instructions.Count)
				{
					throw new InvalidOperationException(
						$"IL optimization at IL_{instruction.Offset:X4} crosses a machine block.");
				}
				if (LowerOptimization(
						function,
						state.Block,
						method,
						module,
						cpu,
						optimization,
						instruction,
						state.Instructions[localEndIndex],
						ref stackKinds,
						stackValues))
				{
					instructionIndex = localEndIndex;
					continue;
				}
			}

			if (TryLowerMultiwordUnboxAny(
					function,
					method,
					module,
					cpu,
					state,
					instructionIndex,
					instruction,
					ref stackKinds,
					stackValues,
					aggregateTemporaryHomes,
					out var consumedStore))
			{
				if (consumedStore)
				{
					instructionIndex++;
				}
				continue;
			}

			if (TryLowerReferenceFreeAggregateIndirectOperation(
					function,
					method,
					module,
					state,
					instructionIndex,
					instruction,
					ref stackKinds,
					stackValues,
					aggregateTemporaryHomes,
					out consumedStore))
			{
				if (consumedStore)
				{
					instructionIndex++;
				}
				continue;
			}

			if (TryLowerMultiwordFieldLoad(
					function,
					method,
					module,
					state,
					instructionIndex,
					instruction,
					ref stackKinds,
					stackValues,
					aggregateTemporaryHomes,
					out consumedStore))
			{
				if (consumedStore)
				{
					instructionIndex++;
				}
				continue;
			}

			if (TryLowerMultiwordArrayLoad(
					function,
					method,
					module,
					state,
					instructionIndex,
					instruction,
					ref stackKinds,
					stackValues,
					aggregateTemporaryHomes,
					out consumedStore))
			{
				if (consumedStore)
				{
					instructionIndex++;
				}
				continue;
			}

			if (instruction.OpCode == OpCodes.Dup)
			{
				var duplicatedValue = stackValues[^1];
				var generatedStart = state.Block.Instructions.Count;
				LowerDuplicate(
					function,
					state.Block,
					instruction,
					stackKinds,
					stackValues);
				if (stackVarargsArrays.TryGetValue(
						duplicatedValue,
						out var candidate))
				{
					var alias = stackValues[^1];
					stackVarargsArrays[alias] = candidate;
					AddGeneratedInstructionIds(
						state.Block,
						generatedStart,
						candidate);
				}
				stackKinds = CilStackAnalyzer.ApplyStackEffect(
					method,
					module,
					instruction,
					stackKinds);
				continue;
			}
			if (TryLowerEphemeralSpanStringFormatCall(
					function,
					state.Block,
					method,
					module,
					cpu,
					optimizations,
					instruction,
					ref stackKinds,
					stackValues))
			{
				continue;
			}

			var popSlots = CilStackAnalyzer.GetPopSlotCount(
				method,
				module,
				instruction,
				stackKinds);
			var uses = CollapseStackOperands(
				stackKinds,
				stackValues,
				popSlots);
			if (popSlots != 0)
			{
				stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
			}
			var nextKinds = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				instruction,
				stackKinds);
			IReadOnlyList<int> definitions;
			var operation = OperationFor(instruction.OpCode);
			int? frameIndex = null;
			if (TryGetLoadArgumentIndex(instruction, out var loadedArgument))
			{
				var pushedKinds = nextKinds
					.Skip(stackValues.Count)
					.ToImmutableArray();
				// Explicit single-word struct parameters arrive as by-value bits.
				// Their ldarga home is an address; an ordinary ldarg is not a managed byref.
				if (module.IsTransparentScalarType(ArgumentType(method, loadedArgument, module)))
					pushedKinds = [CilStackValueKind.Int32];
				var stackDefinitions = CreateStackValues(function, pushedKinds);
				stackValues.AddRange(stackDefinitions);
				definitions = stackDefinitions.Distinct().ToArray();
				if (pushedKinds.Length == 1 &&
					pushedKinds[0] == CilStackValueKind.AggregateAddress)
				{
					uses = [];
					operation = M68kMachineOperation.ArgumentAddress;
					frameIndex = loadedArgument;
				}
				else if (assignedArguments[loadedArgument] is { } assignedValue)
				{
					uses = [assignedValue];
					operation = M68kMachineOperation.Copy;
				}
				else if (function.ArgumentHomes.ContainsKey(loadedArgument))
				{
					// Address-taking and unpromoted starg make the parameter's home authoritative.
					// Reload it so every path observes the most recent assignment.
					uses = [];
					operation = M68kMachineOperation.ArgumentLoad;
					frameIndex = loadedArgument;
				}
				else
				{
					var argumentValue = GetOrCreateArgumentValue(
						function,
						entryBlock,
						loadedArgument,
						pushedKinds,
						argumentValues,
						argumentRegisters);
					uses = [argumentValue];
					operation = M68kMachineOperation.Copy;
				}
			}
			else if (TryGetStoreArgumentIndex(instruction, out var assignedArgument) &&
				assignedArguments[assignedArgument] is not null)
			{
				var copy = CreateValueForType(function, ArgumentType(method, assignedArgument, module), module);
				definitions = [copy.Id];
				assignedArguments[assignedArgument] = copy.Id;
				operation = M68kMachineOperation.Copy;
			}
			else if (TryGetLoadLocalIndex(instruction, out var loadedLocal) &&
				localValues[loadedLocal] is { } loadedValue &&
				nextKinds[stackValues.Count] !=
					CilStackValueKind.AggregateAddress)
			{
				var copy = CreateValueForType(
					function,
					method.Locals[loadedLocal],
					module);
				definitions = [copy.Id];
				uses = [loadedValue];
				if (copy.IsRegisterPair)
				{
					stackValues.Add(copy.Id);
				}
				stackValues.Add(copy.Id);
				operation = M68kMachineOperation.Copy;
			}
			else if (TryGetStoreLocalIndex(instruction, out var storedLocal) &&
				localValues[storedLocal] is not null)
			{
				var copy = CreateValueForType(
					function,
					method.Locals[storedLocal],
					module);
				definitions = [copy.Id];
				localValues[storedLocal] = copy.Id;
				operation = M68kMachineOperation.Copy;
			}
			else if (TryGetLoadLocalAddressIndex(
					instruction,
					out var promotedAddressLocal) &&
				localValues[promotedAddressLocal] is { } promotedAddressValue)
			{
				var pushedKinds = nextKinds
					.Skip(stackValues.Count)
					.ToImmutableArray();
				var stackDefinitions = CreateStackValues(function, pushedKinds);
				stackValues.AddRange(stackDefinitions);
				definitions = stackDefinitions.Distinct().ToArray();
				uses = [promotedAddressValue];
				operation = M68kMachineOperation.Copy;
				var promotedValue = function.Values[promotedAddressValue];
				foreach (var definition in definitions)
				{
					var addressValue = function.Values[definition];
					function.Values[definition] = addressValue with
					{
						Kind = promotedValue.Kind,
						Width = promotedValue.Width,
						AllowedRegisters = promotedValue.AllowedRegisters,
						PrecoloredRegister = null,
						IsGcReference = promotedValue.IsGcReference
					};
				}
			}
			else
			{
				var pushedKinds = nextKinds.Skip(stackValues.Count).ToImmutableArray();
				var stackDefinitions = CreateStackValues(function, pushedKinds);
				stackValues.AddRange(stackDefinitions);
				definitions = stackDefinitions.Distinct().ToArray();
				if (instruction.OpCode == OpCodes.Localloc)
				{
					if (uses.Length == 1 &&
						TryGetMachineIntegerConstant(
							state.Block,
							uses[0],
							out var byteCount) &&
						byteCount >= 0)
					{
						operation = M68kMachineOperation.LocalAddress;
						frameIndex = AllocateAggregateTemporaryHome(
							function,
							method,
							Math.Max(byteCount, 1));
						uses = [];
					}
					else
					{
						operation = M68kMachineOperation.DynamicStackAllocate;
						function.HasDynamicStackAllocation = true;
						function.ReservedRegisters =
							function.ReservedRegisters.Add(M68kRegister.A5);
					}
				}
				else if (TryGetLoadLocalIndex(instruction, out loadedLocal))
				{
					operation = pushedKinds.Length == 1 &&
						pushedKinds[0] ==
							CilStackValueKind.AggregateAddress
						? M68kMachineOperation.LocalAddress
						: M68kMachineOperation.LocalLoad;
					frameIndex = loadedLocal;
				}
				else if (TryGetStoreLocalIndex(instruction, out storedLocal))
				{
					operation = M68kMachineOperation.LocalStore;
					frameIndex = storedLocal;
				}
				else if (TryGetStoreArgumentIndex(
					instruction,
					out var storedArgument))
				{
					var type = ArgumentType(method, storedArgument, module);
					var isScalar = type.Size is > 0 and <= 4 &&
						type.Kind != CilTypeKind.ManagedPointer ||
						type.Size == 8 && type.Kind is
							(CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger or CilTypeKind.FloatingPoint);
					if (!isScalar && (!module.TryGetReferenceFreeStructLayout(
							type,
							method.ModuleName,
							out var layout) ||
						!layout.UsesAggregateTransport))
					{
						throw new M68kCompilationException(
							M68kDiagnosticIds.UnsupportedInstruction,
							$"Assigning argument '{type.DisplayName}' with starg is not supported by the current runtime profile.",
							method.DisplayName,
							instruction.Offset);
					}
					operation = M68kMachineOperation.ArgumentStore;
					frameIndex = storedArgument;
				}
				else if (TryGetLoadLocalAddressIndex(
					instruction,
					out var localAddress))
				{
					operation = M68kMachineOperation.LocalAddress;
					frameIndex = localAddress;
				}
				else if (TryGetLoadArgumentAddressIndex(
					instruction,
					out var argumentAddress))
				{
					operation = M68kMachineOperation.ArgumentAddress;
					frameIndex = argumentAddress;
				}
			}
			if (operation == M68kMachineOperation.LocalStore &&
				frameIndex is { } aggregateLocalIndex)
			{
				uses = RewriteMultiwordLocalStore(
					function,
					state.Block,
					method,
					module,
					instruction,
					aggregateLocalIndex,
					uses);
			}
			if (operation == M68kMachineOperation.ArgumentStore &&
				function.ArgumentHomes[frameIndex!.Value].Size > 4 &&
				(uses.Length != 1 ||
				 function.Values[uses[0]].Kind != CilStackValueKind.AggregateAddress &&
				 function.Values[uses[0]].Width != M68kMachineValueWidth.LongPair))
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.UnsupportedInstruction,
					"Storing a multiword argument requires a stable aggregate expression.",
					method.DisplayName,
					instruction.Offset);
			}
			uses = RewriteMultiwordFieldStore(
				function,
				state.Block,
				method,
				module,
				instruction,
				uses);
			if (operation == M68kMachineOperation.Load &&
				(IsIndirectLoad(instruction.OpCode) ||
					instruction.OpCode == OpCodes.Ldfld) &&
				uses.Length == 1 &&
				TryFoldDirectFrameAddress(
					state.Block,
					uses[0],
					method,
					module,
					instruction,
					out var frameLoadOperation,
					out var frameLoadIndex))
			{
				operation = frameLoadOperation;
				frameIndex = frameLoadIndex;
				uses = [];
			}
			if (operation == M68kMachineOperation.Return)
			{
				uses = RewriteMultiwordReturn(
					function,
					state.Block,
					method,
					module,
					instruction,
					uses);
			}
			if (module.GetTriggeredTypeInitializer(method, instruction) is not null)
			{
				state.Block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.TypeInitialize,
					instruction.Offset,
					clobbers: M68kRegisterSet.From(
						M68kRegister.D0,
						M68kRegister.D1,
						M68kRegister.A0,
						M68kRegister.A1),
					memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
					isSafepoint: true,
					mayThrow: true,
					sourceInstruction: instruction));
			}
			if (operation is M68kMachineOperation.LocalAddress or M68kMachineOperation.ArgumentAddress &&
				(TryGetLoadLocalIndex(instruction, out _) || TryGetLoadArgumentIndex(instruction, out _)) &&
				definitions.Count == 1 && function.Values[definitions[0]].Kind == CilStackValueKind.AggregateAddress &&
				NeedsAggregateSnapshot(method, module, state, instructionIndex, nextKinds) &&
				module.TryGetReferenceFreeStructLayout(operation == M68kMachineOperation.LocalAddress ?
					method.Locals[frameIndex!.Value] : ArgumentType(method, frameIndex!.Value, module), method.ModuleName, out var snapshotLayout))
			{
				// ldloc pushes a value, not an alias to storage that later argument
				// evaluation may reuse or mutate before the value is consumed.
				var source = function.CreateValue(CilStackValueKind.AggregateAddress, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
				var snapshotType = operation == M68kMachineOperation.LocalAddress ? method.Locals[frameIndex!.Value] : ArgumentType(method, frameIndex!.Value, module);
				state.Block.Instructions.Add(function.CreateInstruction(operation, instruction.Offset,
					definitions: [source.Id], argumentIndex: frameIndex, sourceInstruction: instruction));
				var home = AllocateAggregateTemporaryHome(function, method, snapshotLayout.Size,
					GcReferenceOffsets(module, snapshotType, method.ModuleName));
				state.Block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.AggregateIndirectLoad, instruction.Offset,
					uses: [source.Id], definitions: definitions, clobbers: function.IndirectAggregateCopyClobbers(snapshotLayout),
					memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
					argumentIndex: home, sourceInstruction: instruction));
			}
			else if (instruction.OpCode == OpCodes.Ldfld &&
				uses.Length == 1 && instructionIndex > 0 &&
				module.ResolveFieldToken((int)instruction.Operand!, method,
					instruction.Offset) is { } scalarField &&
				module.IsTransparentScalarField(scalarField) &&
				((stackKinds[^1] == CilStackValueKind.Int32 &&
					TryGetLoadLocalIndex(state.Instructions[instructionIndex - 1], out _) &&
					CilStackAnalyzer.StackKindForType(scalarField.Type) == CilStackValueKind.Int32) ||
					IsTransparentScalarArgumentLoad(state.Instructions[instructionIndex - 1], method, module)))
			{
				// A by-value transparent local/parameter already carries the field
				// payload, including pointer payloads copied into a larger record.
				// Select it without dereferencing its contents. The producer's
				// declared type excludes ref/out locals, parameters, and instance
				// this; ldloca/ldarga also retain address-based field loads below.
				state.Block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.Copy, instruction.Offset,
					uses: uses, definitions: definitions));
			}
			else if (instruction.OpCode == OpCodes.Box)
			{
				AddConstrainedBox(
					function,
					state.Block,
					method,
					module,
					instruction,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Newarr)
			{
				var generatedStart = state.Block.Instructions.Count;
				AddConstrainedArrayAllocation(
					function,
					state.Block,
					instruction,
					uses,
					definitions);
				if (definitions.Count == 1 &&
					uses.Length == 1 &&
					(IsStackVarargsNewArray(method, module, instruction) ||
					 IsEphemeralParamsNewArray(method, module, instruction)) &&
					TryGetMachineIntegerConstant(
						state.Block,
						uses[0],
						out var varargsLength) &&
					varargsLength >= 0)
				{
					var candidate =
						new StackVarargsArrayCandidate(varargsLength);
					stackVarargsArrays.Add(definitions[0], candidate);
					AddGeneratedInstructionIds(
						state.Block,
						generatedStart,
						candidate);
				}
			}
			else if (instruction.OpCode == OpCodes.Stelem &&
				uses.Length == 3 &&
				stackVarargsArrays.TryGetValue(
					uses[0],
					out var genericStoreCandidate))
			{
				var generatedStart = state.Block.Instructions.Count;
				AddConstrainedArrayAccess(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					operation,
					uses,
					definitions);
				if (!genericStoreCandidate.IsInvalidated &&
					TryGetMachineIntegerConstant(
						state.Block,
						uses[1],
						out var elementIndex) &&
					elementIndex >= 0 &&
					elementIndex < genericStoreCandidate.Elements.Length &&
					genericStoreCandidate.Elements[elementIndex] is null)
				{
					genericStoreCandidate.Elements[elementIndex] = uses[2];
					AddGeneratedInstructionIds(
						state.Block,
						generatedStart,
						genericStoreCandidate);
				}
				else
				{
					genericStoreCandidate.IsInvalidated = true;
				}
			}
			else if (IsMachineArrayAccess(instruction.OpCode))
			{
				var generatedStart = state.Block.Instructions.Count;
				AddConstrainedArrayAccess(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					operation,
					uses,
					definitions);
				if (operation == M68kMachineOperation.ArrayStore &&
					uses.Length == 3 &&
					stackVarargsArrays.TryGetValue(
						uses[0],
						out var storedCandidate) &&
					!storedCandidate.IsInvalidated &&
					TryGetMachineIntegerConstant(
						state.Block,
						uses[1],
						out var elementIndex) &&
					elementIndex >= 0 &&
					elementIndex < storedCandidate.Elements.Length &&
					storedCandidate.Elements[elementIndex] is null)
				{
					storedCandidate.Elements[elementIndex] = uses[2];
					AddGeneratedInstructionIds(
						state.Block,
						generatedStart,
						storedCandidate);
				}
				else if (uses.Length != 0 &&
					stackVarargsArrays.TryGetValue(
						uses[0],
						out var invalidCandidate))
				{
					invalidCandidate.IsInvalidated = true;
				}
			}
			else if (RequiresAddressBase(instruction.OpCode) &&
				operation is not
					M68kMachineOperation.LocalLoad and not
					M68kMachineOperation.ArgumentLoad)
			{
				AddAddressConstrainedOperation(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					operation,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Newobj &&
				module.ResolveMethodToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset).ImportName == "intrinsic:delegate-ctor")
			{
				AddConstrainedDelegateConstruction(
					function,
					state.Block,
					instruction,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Newobj &&
				module.ResolveMethodToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset).Definition is { } valueConstructor &&
				module.IsValueTypeConstructor(valueConstructor))
			{
				AddConstrainedValueTypeConstruction(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Newobj &&
				module.ResolveMethodToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset).ImportName?.StartsWith(
						"intrinsic:nullable-ctor:",
						StringComparison.Ordinal) == true)
			{
				AddConstrainedNullableConstruction(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Newobj &&
				module.ResolveMethodToken((int)instruction.Operand!, method, instruction.Offset).ImportName == "intrinsic:object-ctor")
			{
				AddConstrainedObjectConstruction(function, state.Block, method, module, instruction, cpu, uses, definitions);
			}
			else if (instruction.OpCode == OpCodes.Newobj &&
				module.ResolveMethodToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset).Definition is { } constructor &&
				!module.ResolveMethodToken((int)instruction.Operand!, method, instruction.Offset).IsConstructorFactory &&
				!module.IsTransparentScalarConstructor(constructor))
			{
				AddConstrainedObjectConstruction(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					uses,
					definitions);
			}
			else if (instruction.OpCode == OpCodes.Call ||
				instruction.OpCode == OpCodes.Callvirt ||
				instruction.OpCode == OpCodes.Newobj)
			{
				M68kRegister? stackVarargsRegister = null;
				var usesDefinitionSignature = false;

				var callTarget = module.ResolveMethodToken(
					(int)instruction.Operand!,
					method,
					instruction.Offset);
				if (TryFlattenImmediateBoxedStringFormatCall(
						state.Block,
						callTarget,
						uses,
						out var immediateFormatUses,
						out var immediateFormatInstructionIds))
				{
					uses = immediateFormatUses;
					usesDefinitionSignature = true;
					state.Block.Instructions.RemoveAll(candidateInstruction =>
						immediateFormatInstructionIds.Contains(
							candidateInstruction.Id));
				}
				else if (uses.Length != 0 &&
					TryFindStackVarargsCandidate(
						state.Block,
						uses,
						stackVarargsArrays,
						out var callCandidate,
						out var arrayUseIndex) &&
					TryFlattenStackVarargsCall(
						state.Block,
						method,
						module,
						instruction,
						uses,
						arrayUseIndex,
						callCandidate,
						out var flattenedUses,
						out stackVarargsRegister,
						out usesDefinitionSignature))
				{
					uses = flattenedUses;
					state.Block.Instructions.RemoveAll(candidateInstruction =>
						callCandidate.GeneratedInstructionIds.Contains(
							candidateInstruction.Id));
				}
				AddConstrainedCall(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					uses,
					definitions,
					stackVarargsRegister: stackVarargsRegister,
					useDefinitionSignature: usesDefinitionSignature);
			}
			else if (RequiresFixedDataOperands(instruction.OpCode) &&
				(uses.Length == 0 || function.Values[uses[0]].Kind is not
					(CilStackValueKind.Float32 or CilStackValueKind.Float64)))
			{
				AddFixedDataOperation(
					function,
					state.Block,
					method,
					module,
					instruction,
					cpu,
					operation,
					uses,
					definitions);
			}
			else
			{
				state.Block.Instructions.Add(function.CreateInstruction(
					operation,
					instruction.Offset,
					uses,
					definitions,
					ClobbersFor(method, module, instruction, cpu),
					MemoryEffectFor(operation, instruction.OpCode),
					isSafepoint: IsConservativeSafepoint(instruction.OpCode),
					mayThrow: MayThrow(instruction.OpCode),
					producesConditionCodes: IsComparison(instruction.OpCode),
					sourceInstruction: instruction,
					argumentIndex: frameIndex,
					constantValue: ConstantValueFor(
						function,
						method,
						module,
						operation,
						instruction,
						definitions)));
			}
			stackKinds = nextKinds;
		}
		state.ExitValues.AddRange(stackValues);
		Array.Copy(localValues, state.ExitLocals, localValues.Length);
		Array.Copy(assignedArguments, state.ExitArguments, assignedArguments.Length);
		if (state.Instructions.Count == 0)
		{
			var originalOffset = method.Instructions[0].Offset;
			state.Block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Branch,
				originalOffset,
				sourceInstruction: new CilInstruction(originalOffset,
					OpCodes.Br, method.Instructions[0].Offset, method.Instructions[0].Offset)));
		}
	}

	private static bool TryLowerEphemeralSpanStringFormatCall(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		M68kCpuTarget cpu,
		CilOptimizationPlan optimizations,
		CilInstruction instruction,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues)
	{
		if (!optimizations.TryGetSpanFormat(
				instruction.Offset,
				out var spanFormat))
		{
			return false;
		}

		var popSlots = spanFormat.ElementTypes.Count + 1;
		if (stackKinds.Length < popSlots || stackValues.Count < popSlots)
		{
			throw new M68kCompilationException(
				M68kDiagnosticIds.InvalidEvaluationStack,
				"Ephemeral string.Format span lowering has insufficient stack values.",
				caller.DisplayName,
				instruction.Offset);
		}
		var uses = CollapseStackOperands(
			stackKinds,
			stackValues,
			popSlots);
		stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
		stackKinds = stackKinds.RemoveRange(
			stackKinds.Length - popSlots,
			popSlots).Add(CilStackValueKind.Reference);
		var definitions = CreateStackValues(
			function,
			ImmutableArray.Create(CilStackValueKind.Reference));
		stackValues.AddRange(definitions);
		AddConstrainedCall(
			function,
			block,
			caller,
			module,
			instruction,
			cpu,
			uses,
			definitions,
			useDefinitionSignature: true);
		return true;
	}

	private static bool TryLowerMultiwordUnboxAny(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		M68kCpuTarget cpu,
		BlockBuildState state,
		int instructionIndex,
		CilInstruction instruction,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues,
		IReadOnlyDictionary<int, int> aggregateTemporaryHomes,
		out bool consumedStore)
	{
		consumedStore = false;
		if (instruction.OpCode != OpCodes.Unbox_Any)
		{
			return false;
		}

		var type = module.ResolveTypeToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		if (!module.TryGetReferenceFreeStructLayout(
				type,
				method.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return false;
		}

		var localIndex = -1;
		var hasDirectLocalDestination =
			instructionIndex + 1 < state.Instructions.Count &&
			TryGetStoreLocalIndex(
				state.Instructions[instructionIndex + 1],
				out localIndex) &&
			localIndex >= 0 &&
			localIndex < method.Locals.Length &&
			method.Locals[localIndex].DisplayName == type.DisplayName &&
			function.LocalHomes.ContainsKey(localIndex);
		if (!hasDirectLocalDestination &&
			!aggregateTemporaryHomes.TryGetValue(
				instruction.Offset,
				out localIndex))
		{
			throw new InvalidOperationException(
				$"Multiword expression at IL_{instruction.Offset:X4} has no frame home.");
		}

		var popSlots = CilStackAnalyzer.GetPopSlotCount(
			method,
			module,
			instruction,
			stackKinds);
		var uses = CollapseStackOperands(stackKinds, stackValues, popSlots);
		stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
		state.Block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Unbox,
			instruction.Offset,
			uses,
			clobbers: ClobbersFor(method, module, instruction, cpu),
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			mayThrow: true,
			sourceInstruction: instruction,
			argumentIndex: localIndex));

		var unboxedKinds = CilStackAnalyzer.ApplyStackEffect(
			method,
			module,
			instruction,
			stackKinds);
		if (hasDirectLocalDestination)
		{
			stackKinds = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				state.Instructions[instructionIndex + 1],
				unboxedKinds);
			consumedStore = true;
			return true;
		}

		var address = function.CreateValue(
			CilStackValueKind.AggregateAddress,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		state.Block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalAddress,
			instruction.Offset,
			definitions: [address.Id],
			argumentIndex: localIndex));
		stackValues.Add(address.Id);
		stackKinds = unboxedKinds;
		return true;
	}

	private static bool NeedsAggregateSnapshot(CilMethod method, CompilationModule module, BlockBuildState state,
		int loadIndex, ImmutableArray<CilStackValueKind> kinds)
	{
		var valueSlot = kinds.Length - 1;
		for (var index = loadIndex + 1; index < state.Instructions.Count; index++)
		{
			var next = state.Instructions[index];
			var op = next.OpCode;
			var popped = CilStackAnalyzer.GetPopSlotCount(method, module, next, kinds);
			if (popped > kinds.Length - valueSlot - 1)
				return op == OpCodes.Dup || op == OpCodes.Ldflda;
			// Before consumption, calls or writes may change aliased frame
			// storage. Crossing a control-flow edge also needs a stable value.
			if (op.FlowControl is FlowControl.Call or FlowControl.Branch or FlowControl.Cond_Branch ||
				IsIndirectStore(op) || IsMachineArrayStore(op) || op == OpCodes.Initobj || op == OpCodes.Cpobj ||
				op == OpCodes.Initblk || op == OpCodes.Cpblk || op == OpCodes.Stfld || op == OpCodes.Stsfld ||
				TryGetStoreLocalIndex(next, out _) || TryGetStoreArgumentIndex(next, out _)) return true;
			kinds = CilStackAnalyzer.ApplyStackEffect(method, module, next, kinds);
		}
		return true;
	}

	private static bool TryLowerReferenceFreeAggregateIndirectOperation(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		BlockBuildState state,
		int instructionIndex,
		CilInstruction instruction,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues,
		IReadOnlyDictionary<int, int> aggregateTemporaryHomes,
		out bool consumedStore)
	{
		consumedStore = false;
		var op = instruction.OpCode;
		if (op != OpCodes.Ldobj && op != OpCodes.Stobj &&
			op != OpCodes.Cpobj && op != OpCodes.Initobj)
		{
			return false;
		}

		var type = module.ResolveTypeToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		var hasLayout = op == OpCodes.Initobj
			? module.TryGetIndirectInitializeLayout(
				type,
				method.ModuleName,
				out var layout)
			: module.TryGetReferenceFreeStructLayout(
				type,
				method.ModuleName,
				out layout);
		if (!hasLayout)
		{
			if (op == OpCodes.Cpobj || !type.IsSupportedScalar)
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.UnsupportedInstruction,
					op == OpCodes.Cpobj
						? $"cpobj requires an exact reference-free struct layout, not '{type.DisplayName}'."
						: $"{op.Name} is only supported for the current scalar profile or an exact reference-free struct layout, not '{type.DisplayName}'.",
					method.DisplayName,
					instruction.Offset);
			}
			return false;
		}
		if (!layout.UsesAggregateTransport && op != OpCodes.Cpobj)
		{
			return false;
		}

		var popSlots = CilStackAnalyzer.GetPopSlotCount(
			method,
			module,
			instruction,
			stackKinds);
		var uses = CollapseStackOperands(stackKinds, stackValues, popSlots);
		stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
		uses[0] = AddRegisterClassCopy(
			function,
			state.Block,
			instruction,
			uses[0],
			M68kRegisterSet.Address);

		if (op == OpCodes.Ldobj)
		{
			var localIndex = -1;
			var hasDirectLocalDestination =
				instructionIndex + 1 < state.Instructions.Count &&
				TryGetStoreLocalIndex(
					state.Instructions[instructionIndex + 1],
					out localIndex) &&
				localIndex >= 0 &&
				localIndex < method.Locals.Length &&
				method.Locals[localIndex].DisplayName == type.DisplayName &&
				function.LocalHomes.ContainsKey(localIndex);
			if (!hasDirectLocalDestination &&
				!aggregateTemporaryHomes.TryGetValue(
					instruction.Offset,
					out localIndex))
			{
				localIndex = AllocateAggregateTemporaryHome(
					function,
					method,
					layout.Size, GcReferenceOffsets(module, type, method.ModuleName));
			}

			var definitions = Array.Empty<int>();
			if (!hasDirectLocalDestination)
			{
				var address = function.CreateValue(
					CilStackValueKind.AggregateAddress,
					M68kMachineValueWidth.Long,
					M68kRegisterSet.Address);
				definitions = [address.Id];
				stackValues.Add(address.Id);
			}
			state.Block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.AggregateIndirectLoad,
				instruction.Offset,
				uses,
				definitions,
				function.IndirectAggregateCopyClobbers(layout),
				M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
				mayThrow: true,
				sourceInstruction: instruction,
				argumentIndex: localIndex));

			var loadedKinds = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				instruction,
				stackKinds);
			if (hasDirectLocalDestination)
			{
				stackKinds = CilStackAnalyzer.ApplyStackEffect(
					method,
					module,
					state.Instructions[instructionIndex + 1],
					loadedKinds);
				consumedStore = true;
				return true;
			}
			stackKinds = loadedKinds;
			return true;
		}

		M68kMachineOperation operation;
		int? temporaryHome = null;
		if (op == OpCodes.Stobj)
		{
			if (uses.Length != 2 ||
				function.Values[uses[1]].Kind !=
					CilStackValueKind.AggregateAddress)
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.UnsupportedInstruction,
					$"stobj '{type.DisplayName}' requires a stable aggregate value.",
					method.DisplayName,
					instruction.Offset);
			}
			uses[1] = AddRegisterClassCopy(
				function,
				state.Block,
				instruction,
				uses[1],
				M68kRegisterSet.Address);
			operation = M68kMachineOperation.AggregateIndirectStore;
		}
		else if (op == OpCodes.Cpobj)
		{
			uses[1] = AddRegisterClassCopy(
				function,
				state.Block,
				instruction,
				uses[1],
				M68kRegisterSet.Address);
			temporaryHome = AllocateAggregateTemporaryHome(
				function,
				method,
				layout.Size,
				GcReferenceOffsets(module, type, method.ModuleName));
			operation = M68kMachineOperation.AggregateIndirectCopy;
		}
		else
		{
			operation = M68kMachineOperation.AggregateIndirectInitialize;
		}

		var clobbers = operation == M68kMachineOperation.AggregateIndirectStore
			? function.IndirectAggregateCopyClobbers(layout)
			: M68kRegisterSet.From(M68kRegister.D0);
		if (operation == M68kMachineOperation.AggregateIndirectInitialize &&
			layout.Size >= 32)
		{
			clobbers = clobbers
				.Add(M68kRegister.D1)
				.Add(M68kRegister.A0)
				.Add(M68kRegister.A1);
		}

		state.Block.Instructions.Add(function.CreateInstruction(
			operation,
			instruction.Offset,
			uses,
			clobbers: clobbers,
			memoryEffect: operation ==
				M68kMachineOperation.AggregateIndirectInitialize
					? M68kMachineMemoryEffect.Write
					: M68kMachineMemoryEffect.Read |
						M68kMachineMemoryEffect.Write,
			mayThrow: true,
			sourceInstruction: instruction,
			argumentIndex: temporaryHome));
		stackKinds = CilStackAnalyzer.ApplyStackEffect(
			method,
			module,
			instruction,
			stackKinds);
		return true;
	}

	private static bool TryLowerMultiwordFieldLoad(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		BlockBuildState state,
		int instructionIndex,
		CilInstruction instruction,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues,
		IReadOnlyDictionary<int, int> aggregateTemporaryHomes,
		out bool consumedStore)
	{
		consumedStore = false;
		if (instruction.OpCode != OpCodes.Ldfld &&
			instruction.OpCode != OpCodes.Ldsfld)
		{
			return false;
		}

		var field = module.ResolveFieldToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		if (!module.TryGetReferenceFreeStructLayout(
				field.Type,
				field.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return false;
		}

		var localIndex = -1;
		var hasDirectLocalDestination =
			instructionIndex + 1 < state.Instructions.Count &&
			TryGetStoreLocalIndex(
				state.Instructions[instructionIndex + 1],
				out localIndex) &&
			localIndex >= 0 &&
			localIndex < method.Locals.Length &&
			method.Locals[localIndex].DisplayName == field.Type.DisplayName &&
			function.LocalHomes.ContainsKey(localIndex);
		if (!hasDirectLocalDestination &&
			!aggregateTemporaryHomes.TryGetValue(
				instruction.Offset,
				out localIndex))
		{
			localIndex = AllocateAggregateTemporaryHome(
				function,
				method,
				layout.Size, GcReferenceOffsets(module, field.Type, field.ModuleName));
		}

		var popSlots = CilStackAnalyzer.GetPopSlotCount(
			method,
			module,
			instruction,
			stackKinds);
		var uses = CollapseStackOperands(stackKinds, stackValues, popSlots);
		if (popSlots != 0)
		{
			stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
		}
		if (!field.IsStatic)
		{
			uses[0] = AddRegisterClassCopy(
				function,
				state.Block,
				instruction,
				uses[0],
				M68kRegisterSet.Address);
		}

		if (module.GetTriggeredTypeInitializer(method, instruction) is not null)
		{
			state.Block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.TypeInitialize,
				instruction.Offset,
				clobbers: M68kRegisterSet.From(
					M68kRegister.D0,
					M68kRegister.D1,
					M68kRegister.A0,
					M68kRegister.A1),
				memoryEffect: M68kMachineMemoryEffect.Read |
					M68kMachineMemoryEffect.Write,
				isSafepoint: true,
				mayThrow: true,
				sourceInstruction: instruction));
		}

		var definitions = Array.Empty<int>();
		if (!hasDirectLocalDestination)
		{
			var address = function.CreateValue(
				CilStackValueKind.AggregateAddress,
				M68kMachineValueWidth.Long,
				M68kRegisterSet.Address);
			definitions = [address.Id];
			stackValues.Add(address.Id);
		}
		var clobbers = M68kRegisterSet.From(M68kRegister.D0);
		if (field.IsStatic)
		{
			clobbers = clobbers.Add(M68kRegister.A1);
		}
		state.Block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.AggregateFieldLoad,
			instruction.Offset,
			uses,
			definitions,
			clobbers,
			M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			mayThrow: !field.IsStatic,
			sourceInstruction: instruction,
			argumentIndex: localIndex));

		var loadedKinds = CilStackAnalyzer.ApplyStackEffect(
			method,
			module,
			instruction,
			stackKinds);
		if (hasDirectLocalDestination)
		{
			stackKinds = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				state.Instructions[instructionIndex + 1],
				loadedKinds);
			consumedStore = true;
			return true;
		}

		stackKinds = loadedKinds;
		return true;
	}

	private static bool TryLowerMultiwordArrayLoad(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		BlockBuildState state,
		int instructionIndex,
		CilInstruction instruction,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues,
		IReadOnlyDictionary<int, int> aggregateTemporaryHomes,
		out bool consumedStore)
	{
		consumedStore = false;
		if (instruction.OpCode != OpCodes.Ldelem)
		{
			return false;
		}
		var type = module.ResolveTypeToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		if (!module.TryGetReferenceFreeStructLayout(
				type,
				method.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return false;
		}

		var localIndex = -1;
		var hasDirectLocalDestination =
			instructionIndex + 1 < state.Instructions.Count &&
			TryGetStoreLocalIndex(
				state.Instructions[instructionIndex + 1],
				out localIndex) &&
			localIndex >= 0 &&
			localIndex < method.Locals.Length &&
			method.Locals[localIndex].DisplayName == type.DisplayName &&
			function.LocalHomes.ContainsKey(localIndex);
		if (!hasDirectLocalDestination &&
			!aggregateTemporaryHomes.TryGetValue(
				instruction.Offset,
				out localIndex))
		{
			localIndex = AllocateAggregateTemporaryHome(
				function,
				method,
				layout.Size,
				GcReferenceOffsets(module, type, method.ModuleName));
		}

		var popSlots = CilStackAnalyzer.GetPopSlotCount(
			method,
			module,
			instruction,
			stackKinds);
		var uses = CollapseStackOperands(stackKinds, stackValues, popSlots);
		stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
		uses[0] = AddFixedRegisterCopy(
			function,
			state.Block,
			instruction,
			uses[0],
			M68kRegister.A2);
		uses[1] = AddFixedRegisterCopy(
			function,
			state.Block,
			instruction,
			uses[1],
			M68kRegister.D2);

		var definitions = Array.Empty<int>();
		if (!hasDirectLocalDestination)
		{
			var address = function.CreateValue(
				CilStackValueKind.AggregateAddress,
				M68kMachineValueWidth.Long,
				M68kRegisterSet.Address);
			definitions = [address.Id];
			stackValues.Add(address.Id);
		}
		state.Block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.AggregateArrayLoad,
			instruction.Offset,
			uses,
			definitions,
			M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0),
			M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			mayThrow: true,
			sourceInstruction: instruction,
			argumentIndex: localIndex));

		var loadedKinds = CilStackAnalyzer.ApplyStackEffect(
			method,
			module,
			instruction,
			stackKinds);
		if (hasDirectLocalDestination)
		{
			stackKinds = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				state.Instructions[instructionIndex + 1],
				loadedKinds);
			consumedStore = true;
			return true;
		}
		stackKinds = loadedKinds;
		return true;
	}

	private static bool TryFindStackVarargsCandidate(
		M68kMachineBlock block,
		IReadOnlyList<int> uses,
		IReadOnlyDictionary<int, StackVarargsArrayCandidate> candidates,
		out StackVarargsArrayCandidate candidate,
		out int useIndex)
	{
		for (var index = 0; index < uses.Count; index++)
		{
			if (TryGetStackVarargsCandidate(
					block,
					uses[index],
					candidates,
					out candidate))
			{
				useIndex = index;
				return true;
			}
		}
		candidate = null!;
		useIndex = -1;
		return false;
	}
	private static bool TryGetStackVarargsCandidate(
		M68kMachineBlock block,
		int value,
		IReadOnlyDictionary<int, StackVarargsArrayCandidate> candidates,
		out StackVarargsArrayCandidate candidate)
	{
		var visited = new HashSet<int>();
		while (visited.Add(value))
		{
			if (candidates.TryGetValue(value, out candidate!))
			{
				return true;
			}
			var copy = block.Instructions.LastOrDefault(instruction =>
				instruction.Operation == M68kMachineOperation.Copy &&
				instruction.Definitions.Contains(value) &&
				instruction.Uses.Length == 1);
			if (copy is null)
			{
				break;
			}
			value = copy.Uses[0];
		}

		candidate = null!;
		return false;
	}
	private static void AddGeneratedInstructionIds(
		M68kMachineBlock block,
		int startIndex,
		StackVarargsArrayCandidate candidate)
	{
		for (var index = startIndex; index < block.Instructions.Count; index++)
		{
			candidate.GeneratedInstructionIds.Add(block.Instructions[index].Id);
		}
	}

	private static bool TryFlattenStackVarargsCall(
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		IReadOnlyList<int> uses,
		int arrayUseIndex,
		StackVarargsArrayCandidate candidate,
		out int[] flattenedUses,
		out M68kRegister? varargsRegister,
		out bool usesDefinitionSignature)
	{
		flattenedUses = [];
		varargsRegister = null;
		usesDefinitionSignature = false;
		if (candidate.IsInvalidated ||
			candidate.Elements.Any(static element => element is null))
		{
			return false;
		}
		var target = module.ResolveMethodToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		if (IsEphemeralStringFormatTarget(target))
		{
			if (uses.Count != 2 || arrayUseIndex != 1 ||
				candidate.Elements.Length is < 1 or > 8 ||
				target.Definition is null ||
				target.Definition.Signature.ParameterTypes.Length !=
					candidate.Elements.Length + 1)
			{
				return false;
			}
			var unboxed = new int[candidate.Elements.Length];
			for (var index = 0; index < unboxed.Length; index++)
			{
				if (!TryUnwrapEphemeralBox(
						block,
						candidate.Elements[index]!.Value,
						out unboxed[index],
						out var boxInstructionIds))
				{
					return false;
				}
				candidate.GeneratedInstructionIds.UnionWith(boxInstructionIds);
			}
			flattenedUses = [uses[0], .. unboxed];
			usesDefinitionSignature = true;
			return true;
		}
		if (target.ImportName ==
			"intrinsic:boopsi-do-method-stack-varargs")
		{
			if (uses.Count != 2)
			{
				return false;
			}
			varargsRegister = M68kRegister.A1;
		}
		else if (!TryGetStackVarargsCallInfo(
			module,
			target,
			uses.Count - 1,
			out varargsRegister))
		{
			return false;
		}
		flattenedUses =
		[
			.. uses.Where((_, index) => index != arrayUseIndex),
			.. candidate.Elements.Select(static element => element!.Value)
		];
		return true;
	}

	private static bool IsEphemeralStringFormatTarget(MethodReference target) =>
		target.FrameworkBinding?.Member is
		{
			Name: "Format",
			DeclaringType.MetadataName: "System.String"
		} &&
		target.Definition?.DisplayName.StartsWith(
			"CopperSharp.Runtime.ShadowStringFormat::Format",
			StringComparison.Ordinal) == true;

	private static bool TryFlattenImmediateBoxedStringFormatCall(
		M68kMachineBlock block,
		MethodReference target,
		IReadOnlyList<int> uses,
		out int[] flattenedUses,
		out HashSet<int> generatedInstructionIds)
	{
		flattenedUses = [];
		generatedInstructionIds = [];
		if (!IsEphemeralStringFormatTarget(target) ||
			target.Signature.ParameterTypes.Length is < 2 or > 4 ||
			target.Signature.ParameterTypes.Skip(1).Any(type =>
				type.DisplayName is not ("object" or "System.Object")) ||
			uses.Count != target.Signature.ParameterTypes.Length ||
			target.Definition is null ||
			target.Definition.Signature.ParameterTypes.Length != uses.Count)
		{
			return false;
		}

		var unboxed = new int[uses.Count - 1];
		for (var index = 0; index < unboxed.Length; index++)
		{
			if (!TryUnwrapEphemeralBox(
					block,
					uses[index + 1],
					out unboxed[index],
					out var boxInstructionIds))
			{
				return false;
			}
			generatedInstructionIds.UnionWith(boxInstructionIds);
		}

		flattenedUses = [uses[0], .. unboxed];
		return true;
	}

	private static bool TryUnwrapEphemeralBox(
		M68kMachineBlock block,
		int value,
		out int unboxed,
		out IReadOnlyList<int> boxInstructionIds)
	{
		var visited = new HashSet<int>();
		while (visited.Add(value))
		{
			var definition = block.Instructions.LastOrDefault(instruction =>
				instruction.Definitions.Contains(value));
			if (definition is
				{
					SourceInstruction.OpCode: var sourceOp,
					Uses: [var source]
				} && sourceOp == OpCodes.Box)
			{
				var generated = block.Instructions
					.Where(item => item.IlOffset == definition.IlOffset)
					.Select(static item => item.Id)
					.ToList();
				// AddConstrainedBox contributes exactly one source-register staging
				// copy at the box IL offset. Do not walk through older generated
				// copies: a call-result or another SSA adapter may still have users
				// outside this ephemeral box/array suffix.
				var staging = block.Instructions.LastOrDefault(instruction =>
					instruction.IlOffset == definition.IlOffset &&
					instruction.Definitions.Contains(source));
				if (staging is not
					{
						Operation: M68kMachineOperation.Copy,
						SourceInstruction: null,
						Uses: [var stagingSource]
					})
				{
					break;
				}
				unboxed = stagingSource;
				boxInstructionIds = generated;
				return true;
			}
			if (definition is not
				{
					Operation: M68kMachineOperation.Copy,
					Uses: [var copied]
				})
			{
				break;
			}
			value = copied;
		}
		unboxed = 0;
		boxInstructionIds = [];
		return false;
	}

	private static bool TryGetStackVarargsCallInfo(
		CompilationModule module,
		MethodReference target,
		int fixedUseCount,
		out M68kRegister? varargsRegister)
	{
		varargsRegister = null;
		if (target.Definition?.ExternalCall is not { } externalCall ||
			target.Signature.ParameterTypes.Length == 0 ||
			fixedUseCount != target.Signature.ParameterTypes.Length - 1 ||
			target.Signature.ParameterTypes[^1].ElementType is not
				{ } elementType ||
			(elementType.DisplayName != "uint" &&
			 elementType.DisplayName != "Amiga.AmigaVarArg" &&
			 !module.IsTransparentScalarType(elementType)) ||
			externalCall.Abi.ParameterRegisters.Count == 0)
		{
			return false;
		}
		varargsRegister = externalCall.Abi.ParameterRegisters[^1];
		return true;
	}

	private static bool IsStackVarargsNewArray(
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction)
	{
		var elementType = module.ResolveTypeToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		return elementType.DisplayName == "uint" ||
			elementType.DisplayName == "Amiga.AmigaVarArg" ||
			module.IsTransparentScalarType(elementType);
	}

	private static bool IsEphemeralParamsNewArray(
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction) =>
		module.ResolveTypeToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset).DisplayName == "object";

	private static bool TryGetMachineIntegerConstant(
		M68kMachineBlock block,
		int value,
		out int constant)
	{
		var visited = new HashSet<int>();
		while (visited.Add(value))
		{
			var definition = block.Instructions
				.LastOrDefault(instruction =>
					instruction.Definitions.Contains(value));
			if (definition is null)
			{
				break;
			}
			if ((definition.Operation == M68kMachineOperation.Copy ||
				 definition.Operation == M68kMachineOperation.Convert &&
				 definition.SourceInstruction?.OpCode == OpCodes.Conv_U) &&
				definition.Uses.Length == 1)
			{
				value = definition.Uses[0];
				continue;
			}
			if (definition.Operation == M68kMachineOperation.Constant &&
				definition.ConstantValue is { } constantValue &&
				constantValue.TryGetIntegral(out var integral) &&
				integral is >= int.MinValue and <= int.MaxValue)
			{
				constant = (int)integral;
				return true;
			}
			if (definition.Operation == M68kMachineOperation.Constant &&
				definition.SourceInstruction is { } source)
			{
				return TryGetIlIntegerConstant(source, out constant);
			}
			break;
		}
		constant = 0;
		return false;
	}

	private static bool TryFoldDirectFrameAddress(
		M68kMachineBlock block,
		int addressValue,
		CilMethod method,
		CompilationModule module,
		CilInstruction sourceInstruction,
		out M68kMachineOperation loadOperation,
		out int frameIndex)
	{
		// A managed pointer created by ldloca/ldarga is already a validated
		// frame address. Fold its sole direct load before register allocation so
		// no address temporary or null check is needed.
		loadOperation = default;
		frameIndex = default;
		if (sourceInstruction.OpCode == OpCodes.Ldfld)
		{
			var field = module.ResolveFieldToken(
				(int)sourceInstruction.Operand!,
				method,
				sourceInstruction.Offset);
			if (field.IsStatic || !module.IsTransparentScalarField(field))
			{
				return false;
			}
		}
		M68kMachineInstruction? addressInstruction = null;
		foreach (var instruction in block.Instructions)
		{
			if (!instruction.Definitions.Contains(addressValue))
			{
				continue;
			}
			addressInstruction = instruction;
			break;
		}
		if (addressInstruction is not
			{
				Operation: M68kMachineOperation.LocalAddress or
					M68kMachineOperation.ArgumentAddress,
				Definitions.Length: 1,
				ArgumentIndex: { } index
			} ||
			block.Instructions.Any(instruction =>
				instruction.Uses.Contains(addressValue)))
		{
			return false;
		}
		block.Instructions.Remove(addressInstruction);
		loadOperation = addressInstruction.Operation ==
			M68kMachineOperation.LocalAddress
			? M68kMachineOperation.LocalLoad
			: M68kMachineOperation.ArgumentLoad;
		frameIndex = index;
		return true;
	}

	private static bool TryGetIlIntegerConstant(
		CilInstruction instruction,
		out int constant)
	{
		var op = instruction.OpCode;
		if (op == OpCodes.Ldc_I4_M1)
		{
			constant = -1;
			return true;
		}
		if (op.Value >= OpCodes.Ldc_I4_0.Value &&
			op.Value <= OpCodes.Ldc_I4_8.Value)
		{
			constant = op.Value - OpCodes.Ldc_I4_0.Value;
			return true;
		}
		if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S)
		{
			constant = Convert.ToInt32(instruction.Operand);
			return true;
		}
		constant = 0;
		return false;
	}

	private static int GetOrCreateArgumentValue(
		M68kMachineFunction function,
		M68kMachineBlock entryBlock,
		int argumentIndex,
		ImmutableArray<CilStackValueKind> pushedKinds,
		int?[] argumentValues,
		IReadOnlyList<M68kRegister?>? argumentRegisters)
	{
		if (argumentValues[argumentIndex] is { } prior)
		{
			return prior;
		}
		if (pushedKinds.Length == 0)
		{
			throw new InvalidOperationException(
				$"Argument {argumentIndex} has no machine value kind.");
		}
		var kind = pushedKinds[0];
		var width = kind is CilStackValueKind.Int64 or CilStackValueKind.Float64
			? M68kMachineValueWidth.LongPair
			: WidthFor(kind);
		var value = CreateValue(function, kind, width);
		if (argumentRegisters is not null &&
			argumentIndex < argumentRegisters.Count &&
			argumentRegisters[argumentIndex] is { } register)
		{
			var usesNarrowAddressTransport =
				register >= M68kRegister.A0 &&
				value.Width is
					M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word;
			var incoming = function.CreateValue(
				usesNarrowAddressTransport
					? CilStackValueKind.Int32
					: value.Kind,
				usesNarrowAddressTransport
					? M68kMachineValueWidth.Long
					: value.Width,
				M68kRegisterSet.From(register),
				precoloredRegister: register,
				isGcReference: !usesNarrowAddressTransport && value.IsGcReference,
				spillWeight: value.SpillWeight);
			entryBlock.Instructions.InsertRange(
				0,
				[
					function.CreateInstruction(
						M68kMachineOperation.Argument,
						Math.Max(0, entryBlock.StartIlOffset),
						definitions: [incoming.Id],
						argumentIndex: argumentIndex),
					function.CreateInstruction(
						M68kMachineOperation.Copy,
						Math.Max(0, entryBlock.StartIlOffset),
						uses: [incoming.Id],
						definitions: [value.Id],
						allowCopyCoalescing: !usesNarrowAddressTransport)
				]);
		}
		else
		{
			entryBlock.Instructions.Insert(
				0,
				function.CreateInstruction(
					M68kMachineOperation.Argument,
					Math.Max(0, entryBlock.StartIlOffset),
					definitions: [value.Id],
					argumentIndex: argumentIndex));
		}
		argumentValues[argumentIndex] = value.Id;
		return value.Id;
	}

	private static void LowerDuplicate(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues)
	{
		if (stackValues.Count == 0)
		{
			throw new InvalidOperationException(
				$"Machine IR duplicate at IL_{instruction.Offset:X4} has an empty stack.");
		}
		var source = stackValues[^1];
		var sourceValue = function.Values[source];
		var copy = function.CreateValue(
			sourceValue.Kind,
			sourceValue.Width,
			sourceValue.AllowedRegisters,
			isGcReference: sourceValue.IsGcReference,
			spillWeight: sourceValue.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [source],
			definitions: [copy.Id],
			sourceInstruction: instruction));
		if (sourceValue.IsRegisterPair)
		{
			if (stackKinds.Length < 2 ||
				stackKinds[^1] != sourceValue.Kind ||
				stackKinds[^2] != sourceValue.Kind)
			{
				throw new InvalidOperationException(
					$"Machine IR duplicate at IL_{instruction.Offset:X4} has a malformed 64-bit value.");
			}
			stackValues.Add(copy.Id);
		}
		stackValues.Add(copy.Id);
	}

	private static int[] CollapseStackOperands(
		ImmutableArray<CilStackValueKind> stackKinds,
		IReadOnlyList<int> stackValues,
		int popSlots)
	{
		var result = new List<int>();
		var start = stackValues.Count - popSlots;
		for (var index = start; index < stackValues.Count; index++)
		{
			result.Add(stackValues[index]);
			if (stackKinds[index] is CilStackValueKind.Int64 or CilStackValueKind.Float64 &&
				index + 1 < stackValues.Count &&
				stackKinds[index + 1] == stackKinds[index] &&
				stackValues[index + 1] == stackValues[index])
			{
				index++;
			}
		}
		return result.ToArray();
	}

	private static bool RequiresFixedDataOperands(OpCode op) =>
		op == OpCodes.Mul ||
		op == OpCodes.Mul_Ovf || op == OpCodes.Mul_Ovf_Un ||
		op == OpCodes.Div ||
		op == OpCodes.Div_Un ||
		op == OpCodes.Rem ||
		op == OpCodes.Rem_Un ||
		op == OpCodes.Shl ||
		op == OpCodes.Shr ||
		op == OpCodes.Shr_Un;

	private static void AddConstrainedArrayAllocation(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count != 1 || definitions.Count != 1)
		{
			throw new InvalidOperationException(
				$"Array allocation at IL_{instruction.Offset:X4} has invalid arity.");
		}
		var length = function.Values[uses[0]];
		var fixedLength = function.CreateValue(
			length.Kind,
			length.Width,
			M68kRegisterSet.From(M68kRegister.D2),
			precoloredRegister: M68kRegister.D2);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [length.Id],
			definitions: [fixedLength.Id]));
		var result = function.Values[definitions[0]];
		var fixedResult = function.CreateValue(
			result.Kind,
			result.Width,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0,
			isGcReference: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ArrayAllocate,
			instruction.Offset,
			uses: [fixedLength.Id],
			definitions: [fixedResult.Id],
			clobbers: M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1),
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: instruction));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [fixedResult.Id],
			definitions: definitions));
	}

	private static void AddConstrainedBox(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count != 1 || definitions.Count != 1)
		{
			throw new InvalidOperationException(
				$"Box at IL_{instruction.Offset:X4} has invalid arity: " +
				$"{uses.Count} use(s), {definitions.Count} definition(s).");
		}
		var source = function.Values[uses[0]];
		var boxedType = module.ResolveTypeToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		if (boxedType.Kind == CilTypeKind.ManagedReference)
		{
			// Closed generic CIL still boxes T for null checks when T is a
			// reference type. Its object representation is already on the stack.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses: uses,
				definitions: definitions,
				sourceInstruction: instruction));
			return;
		}
		if (module.TryGetReferenceFreeStructLayout(
				boxedType,
				caller.ModuleName,
				out var structLayout) &&
			structLayout.UsesAggregateTransport)
		{
			var producer = FindFrameValueProducer(block, source.Id);
			if (source.Kind == CilStackValueKind.AggregateAddress)
			{
				// The expression is already materialized in stable frame storage.
			}
			else
			{
				var addressOperation = producer?.Operation switch
				{
					M68kMachineOperation.LocalLoad => M68kMachineOperation.LocalAddress,
					M68kMachineOperation.Argument or M68kMachineOperation.ArgumentLoad =>
						M68kMachineOperation.ArgumentAddress,
					_ => (M68kMachineOperation?)null
				};
				if (addressOperation is null || producer!.ArgumentIndex is null)
				{
					throw new M68kCompilationException(
						M68kDiagnosticIds.UnsupportedInstruction,
						$"Boxing multiword struct '{boxedType.DisplayName}' requires a direct local, argument, or stable aggregate expression.",
						caller.DisplayName,
						instruction.Offset);
				}

				var address = function.CreateValue(
					CilStackValueKind.ManagedPointer,
					M68kMachineValueWidth.Long,
					M68kRegisterSet.DataOrAddress);
				block.Instructions.Add(function.CreateInstruction(
					addressOperation.Value,
					instruction.Offset,
					definitions: [address.Id],
					argumentIndex: producer.ArgumentIndex));
				source = address;
			}
		}
		var fixedSource = function.CreateValue(
			source.Kind,
			source.Width,
			M68kRegisterSet.From(M68kRegister.D2),
			precoloredRegister: M68kRegister.D2);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [source.Id],
			definitions: [fixedSource.Id]));
		var result = function.Values[definitions[0]];
		var fixedResult = function.CreateValue(
			result.Kind,
			result.Width,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0,
			isGcReference: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Box,
			instruction.Offset,
			uses: [fixedSource.Id],
			definitions: [fixedResult.Id],
			clobbers: M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1),
			memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: instruction));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [fixedResult.Id],
			definitions: definitions));
	}

	private static M68kMachineInstruction? FindFrameValueProducer(
		M68kMachineBlock block,
		int valueId)
	{
		var producer = block.Instructions.LastOrDefault(candidate =>
			candidate.Definitions.Contains(valueId));
		while (producer is { Operation: M68kMachineOperation.Copy } &&
			producer.Uses.Length == 1)
		{
			valueId = producer.Uses[0];
			producer = block.Instructions.LastOrDefault(candidate =>
				candidate.Definitions.Contains(valueId));
		}
		return producer;
	}

	private static int[] RewriteMultiwordReturn(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		IReadOnlyList<int> uses)
	{
		if (!module.TryGetReferenceFreeStructLayout(
				method.Signature.ReturnType,
				method.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return uses.ToArray();
		}
		if (uses.Count != 1)
		{
			throw new InvalidOperationException(
				$"Multiword return at IL_{instruction.Offset:X4} has {uses.Count} values.");
		}

		var source = function.Values[uses[0]];
		var producer = FindFrameValueProducer(block, source.Id);
		if (source.Kind == CilStackValueKind.AggregateAddress)
		{
			return [source.Id];
		}

		var addressOperation = producer?.Operation switch
		{
			M68kMachineOperation.LocalLoad => M68kMachineOperation.LocalAddress,
			M68kMachineOperation.Argument or M68kMachineOperation.ArgumentLoad =>
				M68kMachineOperation.ArgumentAddress,
			_ => (M68kMachineOperation?)null
		};
		if (addressOperation is null || producer!.ArgumentIndex is null)
		{
			var detail = producer is null
				? "aggregate values crossing a control-flow merge require the typed multiword stack model"
				: $"producer is {producer.Operation}";
			throw new M68kCompilationException(
				M68kDiagnosticIds.UnsupportedInstruction,
				$"Returning multiword struct '{method.Signature.ReturnType.DisplayName}' requires a direct local, argument, or stable aggregate expression; {detail}.",
				method.DisplayName,
				instruction.Offset);
		}

		var address = function.CreateValue(
			CilStackValueKind.AggregateAddress,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			addressOperation.Value,
			instruction.Offset,
			definitions: [address.Id],
			argumentIndex: producer.ArgumentIndex));
		return [address.Id];
	}

	private static int[] RewriteMultiwordLocalStore(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		int localIndex,
		IReadOnlyList<int> uses)
	{
		var type = method.Locals[localIndex];
		if (!module.TryGetReferenceFreeStructLayout(
				type,
				method.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return uses.ToArray();
		}
		if (uses.Count != 1)
		{
			throw new InvalidOperationException(
				$"Multiword local store at IL_{instruction.Offset:X4} has {uses.Count} values.");
		}

		var source = function.Values[uses[0]];
		var producer = FindFrameValueProducer(block, source.Id);
		if (source.Kind == CilStackValueKind.AggregateAddress)
		{
			return [source.Id];
		}

		var addressOperation = producer?.Operation switch
		{
			M68kMachineOperation.LocalLoad => M68kMachineOperation.LocalAddress,
			M68kMachineOperation.Argument or M68kMachineOperation.ArgumentLoad =>
				M68kMachineOperation.ArgumentAddress,
			_ => (M68kMachineOperation?)null
		};
		if (addressOperation is null || producer!.ArgumentIndex is null)
		{
			throw new M68kCompilationException(
				M68kDiagnosticIds.UnsupportedInstruction,
				$"Storing multiword struct '{type.DisplayName}' requires a direct local, argument, or stable aggregate expression; producer is {producer?.Operation.ToString() ?? "unknown"}.",
				method.DisplayName,
				instruction.Offset);
		}

		var address = function.CreateValue(
			CilStackValueKind.AggregateAddress,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			addressOperation.Value,
			instruction.Offset,
			definitions: [address.Id],
			argumentIndex: producer.ArgumentIndex));
		return [address.Id];
	}

	private static int[] RewriteMultiwordFieldStore(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		IReadOnlyList<int> uses)
	{
		if (instruction.OpCode != OpCodes.Stfld &&
			instruction.OpCode != OpCodes.Stsfld)
		{
			return uses.ToArray();
		}
		var field = module.ResolveFieldToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		if (!module.TryGetReferenceFreeStructLayout(
				field.Type,
				field.ModuleName,
				out var layout) ||
			!layout.UsesAggregateTransport)
		{
			return uses.ToArray();
		}
		var sourceIndex = field.IsStatic ? 0 : 1;
		if (uses.Count <= sourceIndex ||
			function.Values[uses[sourceIndex]].Kind !=
				CilStackValueKind.AggregateAddress)
		{
			throw new M68kCompilationException(
				M68kDiagnosticIds.UnsupportedInstruction,
				$"Storing aggregate field '{field.DisplayName}' requires a stable aggregate expression.",
				method.DisplayName,
				instruction.Offset);
		}
		var rewritten = uses.ToArray();
		if (field.IsStatic)
		{
			rewritten[sourceIndex] = AddRegisterClassCopy(
				function,
				block,
				instruction,
				rewritten[sourceIndex],
				M68kRegisterSet.From(M68kRegister.A0),
				allowCopyCoalescing: false);
		}
		return rewritten;
	}

	private static void AddConstrainedDelegateConstruction(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count != 2 || definitions.Count != 1)
		{
			throw new InvalidOperationException(
				$"Delegate construction at IL_{instruction.Offset:X4} has invalid arity.");
		}
		var target = AddFixedRegisterCopy(
			function,
			block,
			instruction,
			uses[0],
			M68kRegister.A2);
		var method = AddFixedRegisterCopy(
			function,
			block,
			instruction,
			uses[1],
			M68kRegister.A3);
		var result = function.Values[definitions[0]];
		var fixedResult = function.CreateValue(
			result.Kind,
			result.Width,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0,
			isGcReference: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.DelegateCreate,
			instruction.Offset,
			uses: [target, method],
			definitions: [fixedResult.Id],
			clobbers: M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1),
			memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: instruction));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [fixedResult.Id],
			definitions: definitions));
	}

	private static void AddConstrainedArrayAccess(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		M68kMachineOperation operation,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (instruction.OpCode == OpCodes.Ldelema)
		{
			var type = module.ResolveTypeToken((int)instruction.Operand!, method, instruction.Offset);
			if (module.TryGetReferenceFreeStructLayout(type, method.ModuleName, out var layout) && layout.UsesAggregateTransport)
			{
				var array = AddFixedRegisterCopy(function, block, instruction, uses[0], M68kRegister.A2);
				var index = AddFixedRegisterCopy(function, block, instruction, uses[1], M68kRegister.D2);
				var result = function.Values[definitions[0]];
				var address = function.CreateValue(result.Kind, result.Width, M68kRegisterSet.From(M68kRegister.A0),
					precoloredRegister: M68kRegister.A0, isGcReference: result.IsGcReference);
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ArrayAddress, instruction.Offset,
					uses: [array, index], definitions: [address.Id], clobbers: M68kRegisterSet.From(M68kRegister.D1, M68kRegister.A0),
					memoryEffect: M68kMachineMemoryEffect.Read, mayThrow: true, sourceInstruction: instruction));
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, instruction.Offset,
					uses: [address.Id], definitions: definitions));
				return;
			}
		}
		if (instruction.OpCode == OpCodes.Stelem)
		{
			var type = module.ResolveTypeToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset);
			if (module.TryGetReferenceFreeStructLayout(
					type,
					method.ModuleName,
					out var layout) &&
				layout.UsesAggregateTransport)
			{
				if (uses.Count != 3 || definitions.Count != 0 ||
					function.Values[uses[2]].Kind !=
						CilStackValueKind.AggregateAddress)
				{
					throw new M68kCompilationException(
						M68kDiagnosticIds.UnsupportedInstruction,
						$"Storing array element '{type.DisplayName}' requires a stable aggregate expression.",
						method.DisplayName,
						instruction.Offset);
				}
				var aggregateUses = uses.ToArray();
				aggregateUses[0] = AddFixedRegisterCopy(
					function, block, instruction, uses[0], M68kRegister.A2);
				aggregateUses[1] = AddFixedRegisterCopy(
					function, block, instruction, uses[1], M68kRegister.D2);
				aggregateUses[2] = AddFixedRegisterCopy(
					function, block, instruction, uses[2], M68kRegister.A3);
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.AggregateArrayStore,
					instruction.Offset,
					aggregateUses,
					clobbers: M68kRegisterSet.From(
						M68kRegister.D0,
						M68kRegister.D1,
						M68kRegister.A0),
					memoryEffect: M68kMachineMemoryEffect.Write,
					mayThrow: true,
					sourceInstruction: instruction));
				return;
			}
		}
		var isStore = operation == M68kMachineOperation.ArrayStore;
		var isLength = instruction.OpCode == OpCodes.Ldlen;
		if (uses.Count != (isStore ? 3 : isLength ? 1 : 2) ||
			definitions.Count != (isStore ? 0 : 1))
		{
			throw new InvalidOperationException(
				$"Array access at IL_{instruction.Offset:X4} has invalid arity.");
		}
		var constrainedUses = uses.ToArray();
		if (instruction.OpCode == OpCodes.Stelem_Ref)
		{
			constrainedUses[0] = AddFixedRegisterCopy(
				function, block, instruction, uses[0], M68kRegister.A3);
			constrainedUses[1] = AddFixedRegisterCopy(
				function, block, instruction, uses[1], M68kRegister.D3,
				// The 68000 scales this temporary in place. Keep a live loop
				// index separate from the destructive array-store operand.
				allowCopyCoalescing: cpu != M68kCpuTarget.M68000);
			constrainedUses[2] = AddFixedRegisterCopy(
				function, block, instruction, uses[2], M68kRegister.A4);
		}
		else
		{
			constrainedUses[0] = AddRegisterClassCopy(
				function,
				block,
				instruction,
				uses[0],
				M68kRegisterSet.Address);
		}
		if (!isLength)
		{
			var elementSize = ArrayElementSize(instruction.OpCode);
			if (instruction.OpCode != OpCodes.Stelem_Ref)
			{
				constrainedUses[1] = AddRegisterClassCopy(
					function,
					block,
					instruction,
					uses[1],
					M68kRegisterSet.Data,
					allowCopyCoalescing:
						cpu != M68kCpuTarget.M68000 || elementSize == 1);
			}
		}
		var constrainedDefinitions = definitions.ToArray();
		M68kMachineValue? addressResult = null;
		if (operation == M68kMachineOperation.ArrayAddress)
		{
			var result = function.Values[definitions[0]];
			addressResult = function.CreateValue(
				result.Kind,
				result.Width,
				M68kRegisterSet.Address,
				isGcReference: result.IsGcReference,
				spillWeight: result.SpillWeight);
			constrainedDefinitions[0] = addressResult.Id;
		}
		block.Instructions.Add(function.CreateInstruction(
			operation,
			instruction.Offset,
			constrainedUses,
			constrainedDefinitions,
			clobbers: instruction.OpCode == OpCodes.Stelem_Ref
				? M68kRegisterSet.From(
					M68kRegister.D0,
					M68kRegister.D1,
					M68kRegister.D2,
					M68kRegister.A0,
					M68kRegister.A1,
					M68kRegister.A2)
				: M68kRegisterSet.None,
			memoryEffect: isStore
				? M68kMachineMemoryEffect.Write
				: M68kMachineMemoryEffect.Read,
			mayThrow: true,
			sourceInstruction: instruction));
		if (addressResult is not null)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses: [addressResult.Id],
				definitions: definitions));
		}
	}

	private static int AddFixedRegisterCopy(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		int sourceId,
		M68kRegister register,
		bool allowCopyCoalescing = true)
	{
		var source = function.Values[sourceId];
		var constrained = function.CreateValue(
			source.Kind,
			source.Width,
			M68kRegisterSet.From(register),
			precoloredRegister: register,
			isGcReference: source.IsGcReference,
			spillWeight: source.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [sourceId],
			definitions: [constrained.Id],
			sourceInstruction: instruction) with { AllowCopyCoalescing = allowCopyCoalescing });
		return constrained.Id;
	}

	private static void AddAddressConstrainedOperation(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		M68kMachineOperation operation,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count == 0)
		{
			throw new InvalidOperationException(
				$"Address operation at IL_{instruction.Offset:X4} has no base operand.");
		}
		var constrainedUses = uses.ToArray();
		constrainedUses[0] = AddRegisterClassCopy(
			function,
			block,
			instruction,
			uses[0],
			M68kRegisterSet.Address);
		var constrainedDefinitions = definitions.ToArray();
		M68kMachineValue? addressResult = null;
		if (instruction.OpCode == OpCodes.Ldflda)
		{
			var result = function.Values[definitions.Single()];
			addressResult = function.CreateValue(
				result.Kind,
				result.Width,
				M68kRegisterSet.Address,
				isGcReference: result.IsGcReference,
				spillWeight: result.SpillWeight);
			constrainedDefinitions[0] = addressResult.Id;
		}
		M68kMachineValue? spanOwner = null;
		if (instruction.OpCode == OpCodes.Ldfld)
		{
			var field = module.ResolveFieldToken((int)instruction.Operand!, method, instruction.Offset);
			if (field.ModuleName == "System.Private.CoreLib" && field.Type.Kind == CilTypeKind.ManagedPointer &&
				field.ConstructedDeclaringType is { } ownerType && CompilationModule.IsSupportedSpanLikeType(ownerType) &&
				module.GetTypeLayout(field).FieldOffsets[field.Handle] == 0)
			{
				// CoreLib also reads Span._reference directly. Retain the target
				// span's third word just as for MemoryMarshal.GetReference.
				spanOwner = function.CreateValue(CilStackValueKind.Reference, M68kMachineValueWidth.Long,
					M68kRegisterSet.Address, isGcReference: true);
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load, instruction.Offset,
					uses: [constrainedUses[0]], definitions: [spanOwner.Id], memoryEffect: M68kMachineMemoryEffect.Read,
					sourceInstruction: instruction with { OpCode = OpCodes.Ldind_Ref, Operand = null }, memoryOffset: 8, memorySize: 4));
				constrainedUses = [.. constrainedUses, spanOwner.Id];
			}
		}
		block.Instructions.Add(function.CreateInstruction(
			operation,
			instruction.Offset,
			constrainedUses,
			constrainedDefinitions,
			ClobbersFor(method, module, instruction, cpu),
			MemoryEffectFor(operation, instruction.OpCode),
			isSafepoint: IsConservativeSafepoint(instruction.OpCode),
			mayThrow: MayThrow(instruction.OpCode),
			producesConditionCodes: IsComparison(instruction.OpCode),
			sourceInstruction: instruction) with
		{
			ManagedByrefProjection = spanOwner is null ? M68kManagedByrefProjection.None : M68kManagedByrefProjection.SpanData
		});
		if (addressResult is not null)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses: [addressResult.Id],
				definitions: definitions));
		}
	}

	private static int AddRegisterClassCopy(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		int sourceId,
		M68kRegisterSet allowedRegisters,
		bool allowCopyCoalescing = true)
	{
		var source = function.Values[sourceId];
		var constrained = function.CreateValue(
			source.Kind,
			source.Width,
			allowedRegisters,
			isGcReference: source.IsGcReference,
			spillWeight: source.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [sourceId],
			definitions: [constrained.Id],
			sourceInstruction: instruction,
			allowCopyCoalescing: allowCopyCoalescing));
		return constrained.Id;
	}

	private static int ArrayElementSize(OpCode op) =>
		op == OpCodes.Ldelem_I1 || op == OpCodes.Ldelem_U1 ||
		op == OpCodes.Stelem_I1
			? 1
			: op == OpCodes.Ldelem_I2 || op == OpCodes.Ldelem_U2 ||
				op == OpCodes.Stelem_I2
					? 2
					: op == OpCodes.Ldelem_I8 || op == OpCodes.Stelem_I8 || op == OpCodes.Ldelem_R8 || op == OpCodes.Stelem_R8
						? 8
						: 4;

	private static void AddFixedDataOperation(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		M68kMachineOperation operation,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count != 2 || definitions.Count != 1)
		{
			throw new InvalidOperationException(
				$"Fixed operation at IL_{instruction.Offset:X4} has an invalid arity.");
		}
		var constantShiftCount = 0;
		var hasConstantShiftCount = operation == M68kMachineOperation.Shift &&
			TryGetMachineIntegerConstant(block, uses[1], out constantShiftCount);
		var fixedUses = new int[hasConstantShiftCount ? 1 : 2];
		var isLongMultiply = operation == M68kMachineOperation.Multiply &&
			function.Values[definitions[0]].Kind == CilStackValueKind.Int64;
		var isLongShift = operation == M68kMachineOperation.Shift &&
			function.Values[definitions[0]].Kind == CilStackValueKind.Int64;
		for (var index = 0; index < fixedUses.Length; index++)
		{
			var source = function.Values[uses[index]];
			var register = index == 0 ? M68kRegister.D0 : isLongMultiply || isLongShift ? M68kRegister.D2 : M68kRegister.D1;
			var fixedValue = function.CreateValue(
				source.Kind,
				source.Width,
				M68kRegisterSet.From(register),
				precoloredRegister: register,
				isGcReference: source.IsGcReference,
				spillWeight: source.SpillWeight);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses: [source.Id],
				definitions: [fixedValue.Id]));
			fixedUses[index] = fixedValue.Id;
		}
		var result = function.Values[definitions[0]];
		var fixedResult = function.CreateValue(
			result.Kind,
			result.Width,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0,
			isGcReference: result.IsGcReference,
			spillWeight: result.SpillWeight);
		var fixedClobbers = ClobbersFor(method, module, instruction, cpu)
			.Add(M68kRegister.D0);
		if (!hasConstantShiftCount)
		{
			fixedClobbers = fixedClobbers.Add(M68kRegister.D1);
		}
		if (isLongMultiply)
			fixedClobbers = fixedClobbers.Add(M68kRegister.D2).Add(M68kRegister.D3)
				.Add(M68kRegister.D4).Add(M68kRegister.D5).Add(M68kRegister.D6);
		if (isLongShift) fixedClobbers = fixedClobbers.Add(M68kRegister.D1).Add(M68kRegister.D2);
		// Variable wide shifts retain the unshifted half in D3 for the cross-half bits.
		if (isLongShift && !hasConstantShiftCount) fixedClobbers = fixedClobbers.Add(M68kRegister.D3);
		block.Instructions.Add(function.CreateInstruction(
			operation,
			instruction.Offset,
			fixedUses,
			[fixedResult.Id],
			fixedClobbers,
			MemoryEffectFor(instruction.OpCode),
			mayThrow: MayThrow(instruction.OpCode),
			immediate: hasConstantShiftCount
				? constantShiftCount & (isLongShift ? 63 : 31)
				: null,
			sourceInstruction: instruction));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [fixedResult.Id],
			definitions: definitions));
	}

	private static bool LowerOptimization(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod method,
		CompilationModule module,
		M68kCpuTarget cpu,
		CilOptimization optimization,
		CilInstruction first,
		CilInstruction last,
		ref ImmutableArray<CilStackValueKind> stackKinds,
		List<int> stackValues)
	{
		switch (optimization.Kind)
		{
			case CilOptimizationKind.Suppress:
			case CilOptimizationKind.EphemeralSpanScaffolding:
				return true;

			case CilOptimizationKind.DiscardCallResult:
			{
				var popSlots = CilStackAnalyzer.GetPopSlotCount(
					method,
					module,
					first,
					stackKinds);
				var uses = CollapseStackOperands(
					stackKinds,
					stackValues,
					popSlots);
				stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
				AddConstrainedCall(
					function,
					block,
					method,
					module,
					first,
					cpu,
					uses,
					Array.Empty<int>());
				stackKinds = ApplyRangeStackEffect(
					method,
					module,
					optimization,
					stackKinds);
				return true;
			}

			case CilOptimizationKind.ComparisonBranch:
			{
				var popSlots = stackKinds.Length != 0 &&
					stackKinds[^1] is CilStackValueKind.Int64 or CilStackValueKind.Float64 ? 4 : 2;
				var uses = CollapseStackOperands(
					stackKinds,
					stackValues,
					popSlots);
				stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
				var condition = ComparisonCondition(first.OpCode);
				if (!optimization.BranchOnComparisonTrue)
				{
					condition = InvertCondition(condition);
				}
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.ConditionalBranch,
					last.Offset,
					uses: uses,
					sourceInstruction: new CilInstruction(
						last.Offset,
						OpCodes.Brtrue,
						optimization.BranchTarget,
						last.NextOffset),
					branchCondition: new M68kMachineBranchCondition(
						M68kMachineConditionSourceKind.Compare,
						condition,
						first)));
				stackKinds = ApplyRangeStackEffect(
					method,
					module,
					optimization,
					stackKinds);
				return true;
			}

			case CilOptimizationKind.PredicateBranch:
			{
				var popSlots = CilStackAnalyzer.GetPopSlotCount(
					method,
					module,
					first,
					stackKinds);
				var uses = CollapseStackOperands(
					stackKinds,
					stackValues,
					popSlots);
				stackValues.RemoveRange(stackValues.Count - popSlots, popSlots);
				var predicateCondition = PredicateCondition(method, module, first);
				if (!optimization.BranchOnComparisonTrue)
					predicateCondition = InvertCondition(predicateCondition);

				if (uses.Length == 1 && TryGetPointerBits(function, block, method, module, first,
					uses[0], out var pointer))
				{
					block.Instructions.Add(function.CreateInstruction(
						M68kMachineOperation.ConditionalBranch, last.Offset, uses: [pointer],
						sourceInstruction: new CilInstruction(last.Offset, OpCodes.Brtrue,
							optimization.BranchTarget, last.NextOffset),
						branchCondition: new M68kMachineBranchCondition(
							M68kMachineConditionSourceKind.Test, predicateCondition)));
					stackKinds = ApplyRangeStackEffect(method, module, optimization, stackKinds);
					return true;
				}

				var instructionStart = block.Instructions.Count;
				AddConstrainedCall(
					function,
					block,
					method,
					module,
					first,
					cpu,
					uses,
					Array.Empty<int>());
				var predicateIndex = block.Instructions.FindLastIndex(
					static instruction =>
						instruction.Operation == M68kMachineOperation.Call);
				if (predicateIndex < instructionStart)
				{
					throw new InvalidOperationException(
						"Predicate branch lowering did not produce a call instruction.");
				}
				block.Instructions[predicateIndex] =
					block.Instructions[predicateIndex] with
					{
						Operation = M68kMachineOperation.ConditionalBranch,
						IlOffset = last.Offset,
						MemoryEffect = M68kMachineMemoryEffect.Read,
						IsSafepoint = false,
						MayThrow = false,
						ProducesConditionCodes = false,
						SourceInstruction = new CilInstruction(
							last.Offset,
							OpCodes.Brtrue,
							optimization.BranchTarget,
							last.NextOffset),
						BranchCondition = new M68kMachineBranchCondition(
							M68kMachineConditionSourceKind.Predicate,
							predicateCondition,
							first)
					};
				stackKinds = ApplyRangeStackEffect(
					method,
					module,
					optimization,
					stackKinds);
				return true;
			}

			default:
				return false;
		}
	}

	private static ImmutableArray<CilStackValueKind> ApplyRangeStackEffect(
		CilMethod method,
		CompilationModule module,
		CilOptimization optimization,
		ImmutableArray<CilStackValueKind> stack)
	{
		for (var index = optimization.StartIndex;
			index <= optimization.EndIndex;
			index++)
		{
			stack = CilStackAnalyzer.ApplyStackEffect(
				method,
				module,
				method.Instructions[index],
				stack);
		}
		return stack;
	}

	private static void AddConstrainedObjectConstruction(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (definitions.Count != 1)
		{
			throw new InvalidOperationException(
				"Managed object construction must define one reference.");
		}
		var result = function.Values[definitions[0]];
		var allocatedResult = function.CreateValue(
			result.Kind,
			result.Width,
			M68kRegisterSet.From(M68kRegister.A0),
			precoloredRegister: M68kRegister.A0,
			isGcReference: true,
			spillWeight: result.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ObjectAllocate,
			instruction.Offset,
			definitions: [allocatedResult.Id],
			clobbers: M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1),
			memoryEffect:
				M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: instruction));
		var stableResult = function.CreateValue(
			result.Kind,
			result.Width,
			result.AllowedRegisters,
			isGcReference: true,
			spillWeight: result.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [allocatedResult.Id],
			definitions: [stableResult.Id]));

		var constructorCall = new CilInstruction(
			instruction.Offset,
			OpCodes.Call,
			instruction.Operand,
			instruction.NextOffset);
		AddConstrainedCall(
			function,
			block,
			caller,
			module,
			constructorCall,
			cpu,
			[stableResult.Id, .. uses],
			[],
			hasInstanceArgumentOverride: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [stableResult.Id],
			definitions: definitions));
	}

	private static void AddConstrainedNullableConstruction(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		var target = module.ResolveMethodToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		if (definitions.Count != 1 ||
			target.ConstructedDeclaringType is not { } nullableType ||
			!module.TryGetReferenceFreeStructLayout(
				nullableType,
				caller.ModuleName,
				out var layout))
		{
			throw new InvalidOperationException(
				"Nullable construction requires one exact aggregate result.");
		}

		var home = AllocateAggregateTemporaryHome(
			function,
			caller,
			layout.Size,
			GcReferenceOffsets(module, nullableType, caller.ModuleName));
		var result = function.Values[definitions[0]];
		function.Values[definitions[0]] = result with
		{
			Kind = CilStackValueKind.AggregateAddress,
			Width = M68kMachineValueWidth.Long,
			AllowedRegisters = M68kRegisterSet.Address,
			PrecoloredRegister = null,
			IsGcReference = false,
			IsRematerializable = false
		};
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalAddress,
			instruction.Offset,
			definitions: definitions,
			argumentIndex: home));
		var callAddress = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalAddress,
			instruction.Offset,
			definitions: [callAddress.Id],
			argumentIndex: home));
		AddConstrainedCall(
			function,
			block,
			caller,
			module,
			instruction with { OpCode = OpCodes.Call },
			cpu,
			[callAddress.Id, .. uses],
			[],
			hasInstanceArgumentOverride: true);
	}

	private static void AddConstrainedValueTypeConstruction(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		var target = module.ResolveMethodToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		var definition = target.Definition ??
			throw new InvalidOperationException("Value-type construction requires a direct constructor.");
		var valueType = target.ConstructedDeclaringType ?? module.GetMethodDeclaringType(definition);
		if (definitions.Count != 1 ||
			!module.TryGetReferenceFreeStructLayout(
				valueType,
				definition.ModuleName,
				out var layout))
		{
			throw new M68kCompilationException(
				M68kDiagnosticIds.UnsupportedInstruction,
				$"Value-type construction requires one reference-free aggregate result for '{valueType.DisplayName}'.",
				caller.DisplayName,
				instruction.Offset);
		}

		var home = AllocateAggregateTemporaryHome(
			function,
			caller,
			layout.Size,
			GcReferenceOffsets(module, valueType, definition.ModuleName));
		var isTransparentScalar = module.IsTransparentScalarType(valueType);
		var result = function.Values[definitions[0]];
		function.Values[definitions[0]] = result with
		{
			Kind = isTransparentScalar ? result.Kind : CilStackValueKind.AggregateAddress,
			Width = M68kMachineValueWidth.Long,
			AllowedRegisters = isTransparentScalar
				? M68kRegisterSet.DataOrAddress
				: M68kRegisterSet.Address,
			PrecoloredRegister = null,
			IsGcReference = false,
			IsRematerializable = false
		};
		if (!isTransparentScalar)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.LocalAddress,
				instruction.Offset,
				definitions: definitions,
				argumentIndex: home));
		}
		var callAddress = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalAddress,
			instruction.Offset,
			definitions: [callAddress.Id],
			argumentIndex: home));
		AddConstrainedCall(
			function,
			block,
			caller,
			module,
			instruction with { OpCode = OpCodes.Call },
			cpu,
			[callAddress.Id, .. uses],
			[],
			hasInstanceArgumentOverride: true);
		if (isTransparentScalar)
		{
			// A one-word value is passed by its payload, not by the temporary's
			// address. Execute the constructor first: it may transform its input
			// or accept several arguments even when the resulting layout is scalar.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.LocalLoad,
				instruction.Offset,
				definitions: definitions,
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction,
				argumentIndex: home,
				memorySize: 4));
		}
	}

	private static void AddConstrainedCall(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions,
		bool? hasInstanceArgumentOverride = null,
		M68kRegister? stackVarargsRegister = null,
		bool useDefinitionSignature = false)
	{
		var target = module.ResolveMethodToken(
			(int)instruction.Operand!,
			caller,
			instruction.Offset);
		if (target.IsConstructorFactory && instruction.OpCode != OpCodes.Newobj)
			throw new M68kCompilationException(M68kDiagnosticIds.UnsupportedInstruction, "Target string constructor factories require newobj.", caller.DisplayName, instruction.Offset);
		var abiTarget = (useDefinitionSignature || target.IsConstructorFactory) && target.Definition is not null
			? target with { Signature = target.Definition.Signature }
			: target;
		// Direct calls of the empty base constructor have no emitted body.
		// The receiver has already been evaluated. Do not generate call
		// clobbers, stack roots or ABI copies for this no-op. NEWOBJ still
		// allocates and initializes the object on its own lowering path.
		if (instruction.OpCode == OpCodes.Call && target.ImportName == "intrinsic:object-ctor" &&
			target.Definition == null && uses.Count == 1 && definitions.Count == 0 &&
			hasInstanceArgumentOverride != false && stackVarargsRegister == null)
			return;
		if (target.ImportName is "intrinsic:corelib-char-span-data" or "intrinsic:corelib-byte-span-data")
		{
			if (uses.Count != 1 || definitions.Count != 1)
				throw new InvalidOperationException($"Span data projection at IL_{instruction.Offset:X4} has invalid arity.");
			var spanUses = uses.ToList();
			_ = RewriteMultiwordCallArguments(function, block, caller, module, instruction, target, spanUses, false);
			// Loading the retained owner separately gives byref rooting an SSA
			// edge even when the original span is overwritten before collection.
			var owner = function.CreateValue(CilStackValueKind.Reference,
				M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true);
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load,
				instruction.Offset, uses: spanUses, definitions: [owner.Id],
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction with { OpCode = OpCodes.Ldind_Ref, Operand = null },
				memoryOffset: 8, memorySize: 4));
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load,
				instruction.Offset, uses: [spanUses[0], owner.Id], definitions: definitions,
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction with { OpCode = OpCodes.Ldind_I, Operand = null },
				memorySize: 4) with { ManagedByrefProjection = M68kManagedByrefProjection.SpanData });
			return;
		}
		if (target.ImportName == "intrinsic:aptr-null")
		{
			if (uses.Count != 0 || definitions.Count != 1)
			{
				throw new InvalidOperationException(
					$"APTR.Null at IL_{instruction.Offset:X4} has invalid arity.");
			}
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Constant,
				instruction.Offset,
				definitions: definitions,
				sourceInstruction: instruction,
				constantValue: M68kMachineConstant.Int32(0)));
			return;
		}
		if (target.ImportName is "intrinsic:aptr-is-null" or "intrinsic:aptr-is-not-null" &&
			uses.Count == 1 && definitions.Count <= 1 &&
			TryGetPointerBits(function, block, caller, module, instruction, uses[0], out var pointer))
		{
			if (definitions.Count == 0) return;
			var zero = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data);
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, instruction.Offset,
				definitions: [zero.Id], constantValue: M68kMachineConstant.Int32(0),
				sourceInstruction: instruction with { OpCode = OpCodes.Ldc_I4_0, Operand = null }));
			var comparison = target.ImportName == "intrinsic:aptr-is-null" ? OpCodes.Ceq : OpCodes.Cgt_Un;
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Compare, instruction.Offset,
				uses: [pointer, zero.Id], definitions: definitions, producesConditionCodes: true,
				sourceInstruction: instruction with { OpCode = comparison, Operand = null }));
			return;
		}
		if (target.ImportName == "intrinsic:aptr-raw" &&
			uses.Count == 1 && definitions.Count == 1)
		{
			var sourceIndex = caller.Instructions.ToList().FindIndex(candidate => candidate.Offset == instruction.Offset);
			if (sourceIndex > 0 && TryGetLoadLocalAddressIndex(caller.Instructions[sourceIndex - 1], out var local) &&
				!function.LocalHomes.ContainsKey(local))
			{
				// A register-promoted APTR already carries its payload. Expose
				// Raw as an identity before allocation instead of reserving an
				// address register for a load which the emitter would later omit.
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy,
					instruction.Offset, uses, definitions, sourceInstruction: instruction));
				return;
			}
		}
		if (target.ImportName == "intrinsic:aptr-raw" &&
			uses.Count == 1 && definitions.Count == 1 &&
			TryFoldDirectFrameAddress(block, uses[0], caller, module, instruction,
				out var frameLoadOperation, out var frameLoadIndex))
		{
			// Raw projections of transparent pointer wrappers are ordinary long
			// reads. A private ldarga/ldloca source already proves the address is
			// valid, just as for a direct ldind/ldfld read of the same home. Expose
			// that access so read-only argument homes can later become SSA values.
			block.Instructions.Add(function.CreateInstruction(frameLoadOperation,
				instruction.Offset, definitions: definitions,
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction, argumentIndex: frameLoadIndex,
				memorySize: 4));
			return;
		}
		if (target.ImportName?.StartsWith(
				M68kMemoryModel.LibraryBaseGetPrefix,
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				M68kMemoryModel.LibraryBaseSetPrefix,
				StringComparison.Ordinal) == true)
		{
			AddPlatformBaseIntrinsic(
				function,
				block,
				instruction,
				target.ImportName,
				uses,
				definitions);
			return;
		}
		var callInstruction = instruction;
		CilMethod? constrainedImplementation = null;
		var dereferencesConstrainedReference = false;
		if (instruction.ConstrainedTypeToken is { } constrainedTypeToken &&
			target.Definition is { } constrainedDeclaration)
		{
			var constrainedType = module.ResolveTypeToken(
				constrainedTypeToken,
				caller,
				instruction.Offset);
			if (constrainedDeclaration.Signature.Header.IsInstance &&
				constrainedType.Kind == CilTypeKind.ManagedReference)
			{
				// constrained. supplies &T. For a closed reference T, load the
				// object reference and retain the original callvirt so the normal
				// interface/vtable path preserves dynamic dispatch and null checks.
				dereferencesConstrainedReference = true;
				callInstruction = instruction with { ConstrainedTypeToken = null };
			}
			else
			{
				constrainedImplementation =
					module.ResolveConstrainedInterfaceImplementation(
						caller,
						constrainedTypeToken,
						instruction.Offset,
						constrainedDeclaration);
				if (constrainedType.IsEnum && constrainedImplementation.ModuleName == "CopperSharp.Runtime.Managed" &&
					constrainedImplementation.DisplayName == "CopperSharp.Runtime.ShadowBoxedEnum::ToString")
				{
					// Enum.ToString inherits a reference receiver; constrained. must
					// box the exact narrow/pair value before calling the enum adapter.
					var pair = constrainedType.Size == 8;
					var bits = function.CreateValue(pair ? CilStackValueKind.Int64 : CilStackValueKind.Int32,
						pair ? M68kMachineValueWidth.LongPair : M68kMachineValueWidth.Long,
						pair ? M68kRegisterSet.DataPairStarts : M68kRegisterSet.Data);
					var address = AddRegisterClassCopy(function, block, instruction, uses[0], M68kRegisterSet.Address);
					var signed = constrainedType.Kind == CilTypeKind.SignedInteger;
					var load = pair ? OpCodes.Ldind_I8 : constrainedType.Size == 1 ? (signed ? OpCodes.Ldind_I1 : OpCodes.Ldind_U1) :
						constrainedType.Size == 2 ? (signed ? OpCodes.Ldind_I2 : OpCodes.Ldind_U2) : OpCodes.Ldind_I4;
					block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load, instruction.Offset,
						uses: [address], definitions: [bits.Id], memoryEffect: M68kMachineMemoryEffect.Read, memorySize: constrainedType.Size,
						sourceInstruction: instruction with { OpCode = load, Operand = null, ConstrainedTypeToken = null }));
					var box = function.CreateValue(CilStackValueKind.Reference, M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true);
					AddConstrainedBox(function, block, caller, module,
						instruction with { OpCode = OpCodes.Box, Operand = constrainedTypeToken, ConstrainedTypeToken = null }, [bits.Id], [box.Id]);
					var boxedUses = uses.ToArray(); boxedUses[0] = box.Id; uses = boxedUses;
				}
				if (constrainedImplementation.ModuleName == "System.Private.CoreLib" &&
					constrainedImplementation.DisplayName == "System.ValueType::ToString")
				{
					var receiver = uses[0];
					if (module.TryGetReferenceFreeStructLayout(constrainedType, caller.ModuleName, out var boxedLayout) &&
						!boxedLayout.UsesAggregateTransport)
					{
						var bits = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data);
						receiver = AddRegisterClassCopy(function, block, instruction, receiver, M68kRegisterSet.Address);
						block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load, instruction.Offset,
							uses: [receiver], definitions: [bits.Id], memoryEffect: M68kMachineMemoryEffect.Read, memorySize: 4,
							sourceInstruction: instruction with { OpCode = OpCodes.Ldind_I4, Operand = null, ConstrainedTypeToken = null }));
						receiver = bits.Id;
					}
					else
					{
						var payload = function.CreateValue(CilStackValueKind.AggregateAddress, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
						block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, instruction.Offset, uses: [receiver], definitions: [payload.Id]));
						receiver = payload.Id;
					}
					var box = function.CreateValue(CilStackValueKind.Reference, M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true);
					AddConstrainedBox(function, block, caller, module,
						instruction with { OpCode = OpCodes.Box, Operand = constrainedTypeToken, ConstrainedTypeToken = null }, [receiver], [box.Id]);
					var boxedUses = uses.ToArray(); boxedUses[0] = box.Id; uses = boxedUses;
				}
				target = MethodReference.ForDefinition(constrainedImplementation);
				abiTarget = target;
			}
		}
		if (M68kEmptyCallAnalysis.IsEmptyConstrainedValueImplementation(constrainedImplementation))
		{
			// Argument evaluation and any triggered type initializer have already
			// been emitted. A resolved value-type receiver needs no callvirt null
			// check; dropping its empty body here also drops unused ABI shuffles.
			return;
		}
		if (IsLiteralAddressIntrinsic(target.ImportName))
		{
			AddLiteralAddressIntrinsic(
				function,
				block,
				instruction,
				uses,
				definitions);
			return;
		}
		if (target.ImportName is
				"intrinsic:amiga-vararg-from-value" or
				"intrinsic:aptr-from-pointer" or
				"intrinsic:aptr-to-uint32" &&
			uses.Count == 1 &&
			definitions.Count == 1)
		{
			// These wrappers preserve all four input bytes without dereferencing
			// them. Expose that identity before inlining and ABI lowering, so an
			// ordinary pointer-conversion helper can disappear into its caller and
			// forwarding varargs can retain their incoming stack slot.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses,
				definitions,
				sourceInstruction: instruction));
			return;
		}
		var isPromotedCompactNullableAccess =
			IsPromotedCompactNullableAccess(
				function,
				module,
				target,
				uses);
		if (isPromotedCompactNullableAccess &&
			IsCompactNullableIdentityGetter(target.ImportName) &&
			uses.Count == 1 &&
			definitions.Count == 1)
		{
			// A promoted compact nullable is represented by its scalar payload.
			// Its parameterless value access is therefore a true register copy,
			// not an address-based call. Keeping that fact in machine IR lets the
			// allocator coalesce directly into a later D- or A-bank ABI register.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses,
				definitions,
				sourceInstruction: instruction));
			return;
		}
		var transportsManagedByrefOwner = IsSpanByrefConstructor(
			target.ImportName);
		var constructsSpanValue = IsSpanValueConstructor(target.ImportName);
		var constructsMemoryValue =
			instruction.OpCode == OpCodes.Newobj &&
			IsMemoryValueConstructor(target.ImportName);
		var effectiveReturnType = constructsSpanValue || constructsMemoryValue
			? target.ConstructedDeclaringType ??
				throw new InvalidOperationException(
					"Aggregate intrinsic constructor has no constructed declaring type.")
			: abiTarget.Signature.ReturnType;
		if (definitions.Count == 1 &&
			target.Definition?.ExternalCall is not null &&
			module.IsCompactNullableType(effectiveReturnType))
		{
			// Transparent one-word values, including their compact nullable form,
			// are raw bits rather than dereferenceable managed addresses. Preserve
			// that bank freedom from the call result through promoted locals and
			// fixed external-call adapters.
			var result = function.Values[definitions[0]];
			function.Values[definitions[0]] = result with
			{
				Kind = CilStackValueKind.ManagedPointer,
				Width = M68kMachineValueWidth.Long,
				AllowedRegisters = M68kRegisterSet.DataOrAddress,
				PrecoloredRegister = null,
				IsGcReference = false
			};
		}
		CilTypeLayout multiwordReturnLayout = null!;
		var hasMultiwordReturn = !module.IsTransparentScalarType(
			effectiveReturnType) &&
			module.TryGetReferenceFreeStructLayout(
				effectiveReturnType,
				target.Definition?.ModuleName ?? caller.ModuleName,
				out multiwordReturnLayout) &&
			multiwordReturnLayout.UsesAggregateTransport;
		var isSpanAggregateReturn =
			constructsSpanValue ||
			constructsMemoryValue ||
			target.ImportName == "intrinsic:initialized-data-span" ||
			target.ImportName is "intrinsic:span-from-array-range-value:char" or "intrinsic:span-from-array-start:char" ||
			target.ImportName?.StartsWith(
				"intrinsic:span-from-array:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-from-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-slice-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-slice-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:memory-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-memory-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-from-memory:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-from-memory:",
				StringComparison.Ordinal) == true;
		// Parameterless managed interface calls share the direct call's hidden
		// stack return pointer. Explicit interface arguments can require boxed
		// receiver stack adaptation, which is not yet supported for these returns.
		if (hasMultiwordReturn &&
			(target.Definition is not { } returnDefinition ||
			 returnDefinition.IsImport ||
			 returnDefinition.ExternalCall is not null ||
			 returnDefinition.DeclaringTypeIsInterface && returnDefinition.Signature.ParameterTypes.Length != 0) &&
			!isSpanAggregateReturn)
		{
			throw new M68kCompilationException(
				M68kDiagnosticIds.UnsupportedInstruction,
				$"Multiword return '{target.Signature.ReturnType.DisplayName}' requires a managed target; imported returns and interface returns with explicit arguments require unimplemented adapters.",
				caller.DisplayName,
				instruction.Offset);
		}
		var sourceUses = uses.ToList();
		int? spanConstructorDestination = null;
		if (constructsSpanValue && instruction.OpCode != OpCodes.Newobj && target.Signature.Header.IsInstance)
		{
			// C# may initialize a span local with ldloca; call .ctor instead of
			// newobj. Use that receiver as the hidden buffer, with the same source
			// argument and owner transport shape as a value-producing constructor.
			spanConstructorDestination = sourceUses[0];
			sourceUses.RemoveAt(0);
			hasInstanceArgumentOverride = false;
		}
		if (dereferencesConstrainedReference)
		{
			if (sourceUses.Count == 0)
			{
				throw new InvalidOperationException(
					$"Constrained call at IL_{instruction.Offset:X4} has no receiver.");
			}
			var receiver = function.CreateValue(
				CilStackValueKind.Reference,
				M68kMachineValueWidth.Long,
				M68kRegisterSet.Address,
				isGcReference: true);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Load,
				instruction.Offset,
				uses: [sourceUses[0]],
				definitions: [receiver.Id],
				memoryEffect: M68kMachineMemoryEffect.Read,
				mayThrow: true,
				sourceInstruction: new CilInstruction(
					instruction.Offset,
					OpCodes.Ldind_Ref,
					null,
				instruction.Offset)));
			sourceUses[0] = receiver.Id;
		}
		var isZeroLibraryBaseSet =
			target.ImportName?.StartsWith(
				"intrinsic:amiga-library-base-set:",
				StringComparison.Ordinal) == true &&
			sourceUses.Count == 1 &&
			TryGetMachineIntegerConstant(block, sourceUses[0], out var libraryBaseValue) &&
			libraryBaseValue == 0;
		if (isZeroLibraryBaseSet)
		{
			// The allocated emitter writes CLR.L directly for a null library base.
			// Removing the logical argument lets dead-value elimination discard the
			// otherwise-unused APTR.Null producer and its ABI staging move.
			sourceUses.Clear();
		}
		var logicalOrigin = function.OriginAt(
			instruction.Offset,
			callInstruction) ??
			throw new InvalidOperationException(
				$"Logical call at IL_{instruction.Offset:X4} has no source origin.");
		var logicalCall = new M68kMachineLogicalCall(
			DispatchKindFor(instruction, target, constrainedImplementation),
			target.Definition is { } logicalTarget
				? ImmutableArray.Create(logicalTarget.Identity)
				: ImmutableArray<CilMethodIdentity>.Empty,
			sourceUses.ToImmutableArray(),
			definitions.ToImmutableArray(),
			instruction.OpCode == OpCodes.Callvirt,
			logicalOrigin);
		var aggregateArguments = RewriteMultiwordCallArguments(
			function,
			block,
			caller,
			module,
			instruction,
			abiTarget,
			sourceUses,
			hasInstanceArgumentOverride ??
				(abiTarget.Signature.Header.IsInstance &&
					(instruction.OpCode != OpCodes.Newobj ||
					 target.ImportName?.StartsWith(
						"intrinsic:nullable-ctor:",
						StringComparison.Ordinal) == true)));
		int? spanElementOwner = null;
		if (target.ImportName?.StartsWith("intrinsic:span-get-item:", StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith("intrinsic:readonly-span-get-item:", StringComparison.Ordinal) == true)
		{
			// The returned element reference outlives the getter call and may
			// outlive the span itself. Capture the owner before ABI staging.
			var owner = function.CreateValue(CilStackValueKind.Reference,
				M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true);
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Load,
				instruction.Offset, uses: [sourceUses[0]], definitions: [owner.Id],
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction with { OpCode = OpCodes.Ldind_Ref, Operand = null },
				memoryOffset: 8, memorySize: 4));
			spanElementOwner = owner.Id;
		}
		var argumentConstraints = (stackVarargsRegister is not null
			? GetStackVarargsArgumentRegisters(target, uses.Count)
			: GetCallArgumentRegisters(
				function,
				module,
				abiTarget,
				sourceUses,
				hasInstanceArgumentOverride ??
					(abiTarget.Signature.Header.IsInstance &&
						(instruction.OpCode != OpCodes.Newobj ||
						 target.ImportName?.StartsWith(
						"intrinsic:nullable-ctor:",
						StringComparison.Ordinal) == true)),
				aggregateArguments.Keys.ToHashSet()))
			.ToList();
		if (IsCompactNullableIntrinsic(module, target) &&
			target.ImportName?.StartsWith(
				"intrinsic:nullable-has-value:",
				StringComparison.Ordinal) == true &&
			argumentConstraints.Count != 0 &&
			sourceUses.Count != 0)
		{
			// A promoted compact value has a DataOrAddress source, while a
			// frame-backed compact nullable still has an Address-only source. Carry
			// that existing requirement through instead of blindly forcing A0/A1.
			argumentConstraints[0] = CallArgumentConstraint.RegisterClass(
				function.Values[sourceUses[0]].AllowedRegisters);
		}
		// Static abstract interface calls can also have a constrained implementation,
		// but their first argument is not a receiver and must retain its normal ABI.
		if (constrainedImplementation is not null &&
			(hasInstanceArgumentOverride ?? abiTarget.Signature.Header.IsInstance) &&
			argumentConstraints.Count != 0 &&
			module.IsTransparentScalarType(new CilType(
				CilTypeKind.ValueType,
				4,
				constrainedImplementation.DisplayName.Split(
					"::",
					2,
					StringSplitOptions.None)[0])))
		{
			// Transparent one-word value-type instance methods use the existing
			// D0 receiver ABI, but constrained. supplies a managed pointer. Keep
			// the pointer unchanged and move it to D0; the callee materializes A0
			// before field access. Non-transparent structs retain the A0 ABI.
			argumentConstraints[0] = CallArgumentConstraint.Fixed(M68kRegister.D0);
		}
		int? embeddedDisplacement = null;
		if (target.ImportName is "intrinsic:aptr-bit-test-and-set8" or "intrinsic:aptr-bit-test-and-clear8" &&
			TryGetMachineIntegerConstant(block, sourceUses[1], out var constantBit))
		{
			embeddedDisplacement = constantBit & 7;
			sourceUses.RemoveAt(1);
			argumentConstraints.RemoveAt(1);
		}

		if (target.ImportName is
				"intrinsic:aptr-increment-word-zero" or "intrinsic:aptr-decrement-word-negative" or "intrinsic:aptr-increment-byte-zero" or "intrinsic:aptr-decrement-byte-negative" or "intrinsic:aptr-increment-long-zero" or "intrinsic:aptr-decrement-long-negative" or
				"intrinsic:aptr-read-uint8" or "intrinsic:aptr-read-uint16" or "intrinsic:aptr-read-uint32" or
				"intrinsic:aptr-or-uint32" or "intrinsic:aptr-and-uint32" or "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16" or "intrinsic:aptr-write-uint32" &&
			sourceUses.Count > 1 &&
			TryGetMachineIntegerConstant(
				block,
				sourceUses[1],
				out var constantDisplacement) &&
			constantDisplacement is >= short.MinValue and <= short.MaxValue)
		{
			embeddedDisplacement = constantDisplacement;
			sourceUses.RemoveAt(1);
			argumentConstraints.RemoveAt(1);
		}
		if (embeddedDisplacement is null &&
			target.ImportName is
				"intrinsic:aptr-increment-word-zero" or "intrinsic:aptr-decrement-word-negative" or "intrinsic:aptr-increment-byte-zero" or "intrinsic:aptr-decrement-byte-negative" or "intrinsic:aptr-increment-long-zero" or "intrinsic:aptr-decrement-long-negative" or
				"intrinsic:aptr-read-uint8" or "intrinsic:aptr-read-uint16" or "intrinsic:aptr-read-uint32" or
				"intrinsic:aptr-or-uint32" or "intrinsic:aptr-and-uint32" or "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16" or "intrinsic:aptr-write-uint32" &&
			argumentConstraints.Count != 0)
		{
			argumentConstraints[0] = argumentConstraints[0] with
			{
				AllowCopyCoalescing = false
			};
		}
		if (embeddedDisplacement is not null &&
			target.ImportName is "intrinsic:aptr-or-uint32" or "intrinsic:aptr-and-uint32" or "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16" or "intrinsic:aptr-write-uint32" &&
			argumentConstraints.Count != 0)
		{
			// A constant displacement leaves the value as a direct memory-store
			// operand; it does not need the legacy D1 ABI scratch register.
			if (target.ImportName is "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16")
			{
				// The store itself truncates. Keep the converted SSA value for
				// other consumers that need its zero-extended upper bits.
				var conversion = block.Instructions.LastOrDefault(i => i.Definitions.Contains(sourceUses[^1]));
				var truncate = target.ImportName == "intrinsic:aptr-write-uint8" ? OpCodes.Conv_U1 : OpCodes.Conv_U2;
				if (conversion is { Operation: M68kMachineOperation.Convert, Uses: [var input] } &&
					conversion.SourceInstruction?.OpCode == truncate &&
					function.Values[input] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
					sourceUses[^1] = input;
			}
			argumentConstraints[^1] = CallArgumentConstraint.RegisterClass(
				target.ImportName == "intrinsic:aptr-write-uint32" &&
				function.Values[sourceUses[^1]].Width == M68kMachineValueWidth.Long
					? M68kRegisterSet.DataOrAddress : M68kRegisterSet.Data);
		}
		if (target.ImportName is "intrinsic:runtime-divide-unsigned-word-packed" or
			"intrinsic:runtime-divide-unsigned-word-packed-or-max")
		{
			// DIVU.W reads only the low word. Avoid its zero extension when the
			// conversion is merely staging this operand.
			var conversion = block.Instructions.LastOrDefault(i => i.Definitions.Contains(sourceUses[1]));
			if (conversion is { Operation: M68kMachineOperation.Convert, Uses: [var input] } &&
				conversion.SourceInstruction?.OpCode == OpCodes.Conv_U2 &&
				function.Values[input] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
				sourceUses[1] = input;
		}
		var constrainedUses = sourceUses.ToArray();
		int? aggregateReturnHome = null;
		var stackArgumentBytes = 0;
		if (hasMultiwordReturn)
		{
			int returnAddressId;
			if (spanConstructorDestination is { } destination)
				returnAddressId = destination;
			else
			{
				aggregateReturnHome = AllocateAggregateTemporaryHome(
					function,
					caller,
					multiwordReturnLayout.Size,
					GcReferenceOffsets(
						module,
						effectiveReturnType,
						target.Definition?.ModuleName ?? caller.ModuleName),
					reusableDirectReturn: IsDirectAggregateReturn(caller, instruction));
				var returnAddress = function.CreateValue(
					CilStackValueKind.AggregateAddress,
					M68kMachineValueWidth.Long,
					M68kRegisterSet.Address);
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.LocalAddress,
					instruction.Offset,
					definitions: [returnAddress.Id],
					argumentIndex: aggregateReturnHome));
				returnAddressId = returnAddress.Id;
			}
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.OutgoingArgumentPush,
				instruction.Offset,
				uses: [returnAddressId],
				memoryEffect: M68kMachineMemoryEffect.Write,
				argumentIndex: 4));
			stackArgumentBytes = 4;
		}
		var duplicatesSecondDataArgumentForInterface =
			target.Definition is { DeclaringTypeIsInterface: true } &&
			target.Signature.Header.IsInstance &&
			target.Signature.ParameterTypes.Length == 2 &&
			target.Signature.ParameterTypes.All(parameter =>
				parameter.IsSupportedScalar &&
				parameter.Size <= 4 &&
				!IsAddressType(parameter)) &&
			constrainedUses.Length >= 3;
		if (duplicatesSecondDataArgumentForInterface)
		{
			// Preserve the normal interface ABI in D0/D1 for class targets,
			// while making the second value available at 4(SP) to a boxed
			// transparent-scalar thunk whose payload receiver consumes D0.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.OutgoingArgumentPush,
				instruction.Offset,
				uses: [constrainedUses[2]],
				memoryEffect: M68kMachineMemoryEffect.Write,
				argumentIndex: 4));
			stackArgumentBytes = 4;
		}
		var duplicatesLongPairArgumentForInterface =
			target.Definition is { DeclaringTypeIsInterface: true } &&
			target.Signature.Header.IsInstance &&
			target.Signature.ParameterTypes is [var longPairParameter] &&
			longPairParameter.IsSupportedScalar &&
			longPairParameter.Size == 8 &&
			constrainedUses.Length >= 2;
		if (duplicatesLongPairArgumentForInterface)
		{
			// Class implementations consume the pair in D0:D1. A boxed
			// transparent-scalar receiver needs D0 for its payload address,
			// so its shared value-type body consumes the duplicate stack pair.
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.OutgoingArgumentPush,
				instruction.Offset,
				uses: [constrainedUses[1]],
				memoryEffect: M68kMachineMemoryEffect.Write,
				argumentIndex: 8));
			stackArgumentBytes = checked(stackArgumentBytes + 8);
		}
		for (var index = Math.Min(constrainedUses.Length, argumentConstraints.Count) - 1;
			index >= 0;
			index--)
		{
			if (!argumentConstraints[index].IsStack)
			{
				continue;
			}
			var source = function.Values[constrainedUses[index]];
			var bytes = aggregateArguments.TryGetValue(index, out var aggregate)
				? checked((aggregate.Size + 3) & ~3)
				: source.Width == M68kMachineValueWidth.LongPair ? 8 : 4;
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.OutgoingArgumentPush,
				instruction.Offset,
				uses: [source.Id],
				memoryEffect: M68kMachineMemoryEffect.Write,
				argumentIndex: bytes) with { AggregateArgumentBytes = aggregate?.Size ?? 0,
					ByteAlignedAggregateArgument = aggregate?.FieldAlignment == 1 });
			stackArgumentBytes = checked(stackArgumentBytes + bytes);
		}
		var argumentIndices = Enumerable.Range(0, Math.Min(constrainedUses.Length, argumentConstraints.Count));
		// A native call can consume every data register. Set up address arguments
		// first, since an integer address or a spill reload may still need a data
		// register on its way to the fixed address register.
		if (argumentConstraints.Count(constraint => constraint.FixedRegister is >= M68kRegister.D0 and <= M68kRegister.D7) == M68kRegisterSet.Data.Count)
			argumentIndices = argumentIndices.OrderBy(index => argumentConstraints[index].FixedRegister is >= M68kRegister.D0 and <= M68kRegister.D7);
		foreach (var index in argumentIndices)
		{
			var constraint = argumentConstraints[index];
			if (constraint.IsStack)
			{
				continue;
			}
			var source = function.Values[constrainedUses[index]];
			var usesNarrowAddressTransport =
				constraint.FixedRegister is { } fixedRegister &&
				fixedRegister >= M68kRegister.A0 &&
				source.Width is
					M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word;
			var constrainedValue = function.CreateValue(
				usesNarrowAddressTransport
					? CilStackValueKind.Int32
					: source.Kind,
				usesNarrowAddressTransport
					? M68kMachineValueWidth.Long
					: source.Width,
				constraint.Registers,
				precoloredRegister: constraint.FixedRegister,
				isGcReference: !usesNarrowAddressTransport && source.IsGcReference,
				spillWeight: source.SpillWeight);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				uses: [source.Id],
				definitions: [constrainedValue.Id],
				sourceInstruction: instruction,
				allowCopyCoalescing:
					constraint.AllowCopyCoalescing && !usesNarrowAddressTransport));
			constrainedUses[index] = constrainedValue.Id;
		}

		var constrainedDefinitions = hasMultiwordReturn
			? Array.Empty<int>()
			: definitions.ToArray();
		M68kMachineValue? fixedReturn = null;
		var packedWordDivision = target.ImportName is "intrinsic:runtime-divide-unsigned-word-packed" or "intrinsic:runtime-divide-unsigned-word-packed-or-max";
		if (definitions.Count == 1 && (packedWordDivision || target.ImportName == "intrinsic:runtime-multiply-unsigned-low-words"))
		{
			// DIVU overwrites the dividend, so its result must never alias the
			// staged divisor. The destination can use any other data register.
			var result = function.Values[definitions[0]];
			var available = packedWordDivision
				? M68kRegisterSet.Data.Remove(M68kRegister.D1) : M68kRegisterSet.Data;
			fixedReturn = function.CreateValue(result.Kind, result.Width,
				available, spillWeight: result.SpillWeight);
			constrainedDefinitions[0] = fixedReturn.Id;
		}
		else if (!hasMultiwordReturn &&
			definitions.Count == 1 &&
			target.ImportName is not ("intrinsic:aptr-bit-test-and-set8" or "intrinsic:aptr-bit-test-and-clear8" or "intrinsic:aptr-increment-word-zero" or "intrinsic:aptr-decrement-word-negative" or "intrinsic:aptr-increment-byte-zero" or "intrinsic:aptr-decrement-byte-negative" or "intrinsic:aptr-increment-long-zero" or "intrinsic:aptr-decrement-long-negative" or
				"intrinsic:aptr-read-uint8" or "intrinsic:aptr-read-uint16" or "intrinsic:aptr-read-uint32") &&
			!HasFlexibleScalarReturn(target.ImportName))
		{
			var result = function.Values[definitions[0]];
			var returnRegister = GetCallReturnRegister(target, result);
			fixedReturn = function.CreateValue(
				result.Kind,
				result.Width,
				M68kRegisterSet.From(returnRegister),
				precoloredRegister: returnRegister,
				isGcReference: result.IsGcReference,
				spillWeight: result.SpillWeight);
			constrainedDefinitions[0] = fixedReturn.Id;
		}
		var registerUses = constrainedUses
			.Where((_, index) =>
				index >= argumentConstraints.Count ||
					!argumentConstraints[index].IsStack)
			.ToList();
		var hasExplicitPlatformBase = false;
		M68kExternalCallConvention? platformBaseConvention = null;
		if (target.Definition?.ExternalCall is { } externalCall)
		{
			hasExplicitPlatformBase = true;
			platformBaseConvention = externalCall.Convention;
			if (externalCall.Convention.BaseSource !=
				M68kExternalBaseSource.Argument)
			{
				registerUses.Add(AddExplicitPlatformBase(
					function,
					block,
					callInstruction,
					externalCall.Convention));
			}
		}
		var isNonThrowingAddressIntrinsic =
			(transportsManagedByrefOwner && !IsLengthCheckedSpanByrefConstructor(target.ImportName)) ||
			target.ImportName == "intrinsic:span-from-array-ctor:char" ||
			IsNonThrowingMemoryIntrinsic(target.ImportName) ||
				target.ImportName is
				"intrinsic:corelib-memmove-char" or "intrinsic:corelib-memmove-uint32" or "intrinsic:corelib-memmove-bytes" or
				"intrinsic:corelib-fill-char" or
				"intrinsic:corelib-null-char-ref" or
				"intrinsic:corelib-add-char-ref" or "intrinsic:corelib-add-int32-ref" or "intrinsic:corelib-add-byte-ref" or
				"intrinsic:runtime-divide-unsigned-word-packed" or "intrinsic:runtime-divide-unsigned-word-packed-or-max" or "intrinsic:runtime-multiply-unsigned-low-words" or
				"intrinsic:copperstart-probe-cpu" or
				"intrinsic:m68k-write-cache-control" or
				"intrinsic:m68k-read-stack-pointer" or
				"intrinsic:copperstart-disable-rom-overlay" or
				"intrinsic:copperstart-disable-interrupts" or
				"intrinsic:copperstart-restore-interrupts" or
				"intrinsic:copperstart-stop" or
				"intrinsic:copperstart-bootstrap-stack" or
				"intrinsic:string-equality" or
				"intrinsic:string-inequality" or
				"intrinsic:runtime-string-hash" or
				"intrinsic:runtime-nullable-integral-hash:32" or
				"intrinsic:runtime-type-from-handle" or "intrinsic:runtime-type-not-equals" ||
			target.ImportName?.StartsWith(
				"intrinsic:runtime-integral-equals:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:runtime-integral-hash:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:runtime-floating-hash:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:runtime-floating-equals:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-from-array:",
				StringComparison.Ordinal) == true ||
			(!IsLengthCheckedSpanByrefConstructor(target.ImportName) &&
			 target.ImportName?.StartsWith("intrinsic:readonly-span-from-", StringComparison.Ordinal) == true) ||
			target.ImportName?.StartsWith(
				"intrinsic:span-length:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-length:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-is-empty:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-is-empty:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-sequence-equal:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:runtimehelpers-is-reference-or-contains-references:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-get-value-or-default-no-argument:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-get-value-or-default:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-has-value:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-ctor:",
				StringComparison.Ordinal) == true ||
			target.ImportName is
			"intrinsic:address-of-ref" or
			"intrinsic:address-to-ref" or
			"intrinsic:ref-cast" or
			"intrinsic:hook-address-of" or
			"intrinsic:boopsi-message-address-of";
		var isNonGcIntrinsic = isNonThrowingAddressIntrinsic ||
			target.ImportName is "intrinsic:span-from-array-ctor:object" or "intrinsic:span-from-array-ctor:string" ||
			IsLengthCheckedSpanByrefConstructor(target.ImportName) ||
			target.ImportName is "intrinsic:corelib-char-array-data" or "intrinsic:corelib-reference-array-data" or "intrinsic:corelib-string-data" ||
			target.ImportName is "intrinsic:span-from-array-range:char" or "intrinsic:span-from-array-range:string" or "intrinsic:span-from-array-range:object" or "intrinsic:span-from-array-range-mutable:object" or "intrinsic:span-from-array-range-mutable:string" or "intrinsic:span-from-array-range-value:char" or "intrinsic:span-from-array-start:char" ||
			IsMemoryIntrinsic(target.ImportName) ||
			target.ImportName?.StartsWith(
				"intrinsic:span-copy-to:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-copy-to:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-get-item:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-get-item:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-slice-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-slice-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-get-value:",
				StringComparison.Ordinal) == true;
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			instruction.Offset,
			registerUses,
			constrainedDefinitions,
			ClobbersFor(caller, module, callInstruction, cpu),
			M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			isSafepoint: !isNonGcIntrinsic,
			mayThrow: !isNonThrowingAddressIntrinsic,
			sourceInstruction: callInstruction,
			stackVarargsRegister: stackVarargsRegister,
			immediate: isZeroLibraryBaseSet ? 0 : embeddedDisplacement,
			transportsManagedByrefOwner: transportsManagedByrefOwner,
			logicalCall: logicalCall,
			platformBaseConvention: platformBaseConvention,
			hasExplicitPlatformBase: hasExplicitPlatformBase) with
		{
			AllowsAddressRegisterResult = target.ImportName == "intrinsic:aptr-read-uint32",
			ManagedByrefSourceArgumentCount = IsLengthCheckedSpanByrefConstructor(target.ImportName) ? 2 : 1,
			// These private void methods consume the span synchronously in CopyTo.
			// The source remains rooted in the caller for the complete operation;
			// the span cannot be returned or stored in StringBuilder's heap fields.
			BorrowsSpanOwnerFromCaller = target.ImportName == "intrinsic:readonly-span-from-ref-length:char" &&
				(module.FrameworkImplementationPack?.EnableUnlistedManagedBodies == true ||
				 module.FrameworkImplementationPack?.IsPinnedStringBuilderInput == true) &&
				caller.ModuleName == "System.Private.CoreLib" &&
				caller.Signature.Header.IsInstance && caller.Signature.ReturnType.IsVoid &&
				(caller.DisplayName == "System.Text.StringBuilder::AppendWithExpansion" && caller.Signature.ParameterTypes is
					[{ Kind: CilTypeKind.ManagedPointer, ElementType.Kind: CilTypeKind.Character }, { Kind: CilTypeKind.SignedInteger, Size: 4 }] ||
				 caller.DisplayName == "System.Text.StringBuilder::ReplaceInPlaceAtChunk" && caller.Signature.ParameterTypes is
					[{ Kind: CilTypeKind.ManagedPointer, ElementType.DisplayName: "System.Text.StringBuilder" },
					 { Kind: CilTypeKind.ManagedPointer, ElementType.Kind: CilTypeKind.SignedInteger, ElementType.Size: 4 },
					 { Kind: CilTypeKind.ManagedPointer, ElementType.Kind: CilTypeKind.Character }, { Kind: CilTypeKind.SignedInteger, Size: 4 }]),
			ManagedByrefProjection = target.ImportName switch
			{
				"intrinsic:corelib-null-char-ref" => M68kManagedByrefProjection.Null,
				"intrinsic:corelib-string-data" => M68kManagedByrefProjection.ObjectData,
				"intrinsic:corelib-char-array-data" or "intrinsic:corelib-reference-array-data" => M68kManagedByrefProjection.ArrayData,
				"intrinsic:corelib-add-char-ref" or "intrinsic:corelib-add-int32-ref" or "intrinsic:corelib-add-byte-ref" => M68kManagedByrefProjection.ElementOffset,
				"intrinsic:ref-cast" or "intrinsic:address-of-ref" or "intrinsic:address-to-ref" => M68kManagedByrefProjection.Identity,
				_ => M68kManagedByrefProjection.None
			}
		});
		if (stackArgumentBytes != 0)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.OutgoingArgumentCleanup,
				instruction.Offset,
				argumentIndex: stackArgumentBytes));
		}
		if (fixedReturn is not null)
		{
			var returnedValue = fixedReturn.Id;
			if (target.Definition is { } borrowedReturnDefinition &&
				CilManagedByrefSummary.TryGetBorrowedParameterReturn(
					borrowedReturnDefinition,
					out var returnedArgumentIndex) &&
				returnedArgumentIndex < sourceUses.Count)
			{
				// The exact ldarg;ret summary proves the native result aliases the
				// original argument. Reusing that SSA value retains its owner/frame
				// provenance without widening the internal return ABI.
				returnedValue = sourceUses[returnedArgumentIndex];
			}
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				instruction.Offset,
				// The second operand transports ownership without changing the
				// native copy, which uses only the returned address in Uses[0].
				uses: spanElementOwner is { } retainedOwner ? [returnedValue, retainedOwner] : [returnedValue],
				definitions: definitions) with
			{
				ManagedByrefProjection = spanElementOwner is not null ? M68kManagedByrefProjection.SpanData : M68kManagedByrefProjection.None
			});
		}
		else if (aggregateReturnHome is { } returnHome && definitions.Count != 0)
		{
			if (definitions.Count != 1)
			{
				throw new InvalidOperationException(
					$"Multiword call at IL_{instruction.Offset:X4} has {definitions.Count} results.");
			}
			var result = function.Values[definitions[0]];
			function.Values[definitions[0]] = result with
			{
				Kind = CilStackValueKind.AggregateAddress,
				Width = M68kMachineValueWidth.Long,
				AllowedRegisters = M68kRegisterSet.Address,
				PrecoloredRegister = null,
				IsGcReference = false,
				IsRematerializable = false
			};
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.LocalAddress,
				instruction.Offset,
				definitions: definitions,
				argumentIndex: returnHome));
		}
	}

	private static void AddPlatformBaseIntrinsic(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		string importName,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		var isLoad = importName.StartsWith(
			M68kMemoryModel.LibraryBaseGetPrefix,
			StringComparison.Ordinal);
		var prefix = isLoad
			? M68kMemoryModel.LibraryBaseGetPrefix
			: M68kMemoryModel.LibraryBaseSetPrefix;
		var libraryTypeName = importName[prefix.Length..];
		if (isLoad
			? uses.Count != 0 || definitions.Count != 1
			: uses.Count != 1 || definitions.Count != 0)
		{
			throw new InvalidOperationException(
				$"Library-base {(isLoad ? "load" : "store")} at " +
				$"IL_{instruction.Offset:X4} has invalid arity.");
		}

		var slotSymbol = $"_{(libraryTypeName == "IffParse" ? "IFFParse" : libraryTypeName)}LibraryBase";
		var identity = libraryTypeName == "TimerDevice"
			? "timer.device"
			: $"{libraryTypeName.ToLowerInvariant()}.library";
		var convention = new M68kExternalCallConvention(
			identity,
			M68kExternalBaseSource.WritableSlot,
			M68kRegister.A6,
			0,
			SlotSymbol: slotSymbol);
		var memoryObject = M68kMemoryModel.LibraryBaseObject(slotSymbol);
		if (isLoad)
		{
			var result = function.Values[definitions[0]];
			function.Values[definitions[0]] = result with
			{
				AllowedRegisters = M68kRegisterSet.DataOrAddress,
				PrecoloredRegister = null
			};
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.PlatformBaseLoad,
				instruction.Offset,
				definitions: definitions,
				memoryEffect: M68kMachineMemoryEffect.Read,
				sourceInstruction: instruction,
				exactMemoryAccesses:
				[
					new M68kExactMemoryAccess(
						memoryObject,
						M68kExactMemoryAccessKind.Read,
						definitions[0])
				],
				platformBaseConvention: convention));
			return;
		}

		var isZero = TryGetMachineIntegerConstant(block, uses[0], out var value) &&
			value == 0;
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.PlatformBaseStore,
			instruction.Offset,
			uses: isZero ? [] : uses,
			memoryEffect: M68kMachineMemoryEffect.Write,
			sourceInstruction: instruction,
			immediate: isZero ? 0 : null,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memoryObject,
					M68kExactMemoryAccessKind.Write,
					isZero ? null : uses[0])
			],
			platformBaseConvention: convention));
	}

	private static int AddExplicitPlatformBase(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		M68kExternalCallConvention convention)
	{
		var baseValue = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		if (convention.BaseSource == M68kExternalBaseSource.Immediate)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Constant,
				instruction.Offset,
				definitions: [baseValue.Id],
				constantValue: M68kMachineConstant.Int32(
					unchecked((int)convention.InitialValue)),
				sourceInstruction: instruction));
		}
		else
		{
			if (convention.BaseSource == M68kExternalBaseSource.CachedPointer &&
				convention.CacheRegister is { } cacheRegister)
			{
				function.ReservedRegisters =
					function.ReservedRegisters.Add(cacheRegister);
			}
			var exactAccesses = convention.BaseSource ==
					M68kExternalBaseSource.WritableSlot &&
				convention.SlotSymbol is { } slotSymbol
					? new[]
					{
						new M68kExactMemoryAccess(
							M68kMemoryModel.LibraryBaseObject(slotSymbol),
							M68kExactMemoryAccessKind.Read,
							baseValue.Id)
					}
					: Array.Empty<M68kExactMemoryAccess>();
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.PlatformBaseLoad,
				instruction.Offset,
				definitions: [baseValue.Id],
				memoryEffect: convention.BaseSource ==
					M68kExternalBaseSource.WritableSlot
						? M68kMachineMemoryEffect.Read
						: M68kMachineMemoryEffect.None,
				sourceInstruction: instruction,
				exactMemoryAccesses: exactAccesses,
				platformBaseConvention: convention));
		}

		var fixedBase = function.CreateValue(
			baseValue.Kind,
			baseValue.Width,
			M68kRegisterSet.From(convention.BaseRegister),
			precoloredRegister: convention.BaseRegister,
			spillWeight: baseValue.SpillWeight);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			instruction.Offset,
			uses: [baseValue.Id],
			definitions: [fixedBase.Id],
			sourceInstruction: instruction));
		return fixedBase.Id;
	}

	private static M68kMachineCallDispatchKind DispatchKindFor(
		CilInstruction instruction,
		MethodReference target,
		CilMethod? constrainedImplementation)
	{
		if (target.Definition?.ExternalCall is not null)
		{
			return M68kMachineCallDispatchKind.External;
		}
		if (target.Definition?.IsImport == true || target.Definition is null)
		{
			return M68kMachineCallDispatchKind.Import;
		}
		if (constrainedImplementation is not null)
		{
			return M68kMachineCallDispatchKind.Constrained;
		}
		if (instruction.OpCode != OpCodes.Callvirt)
		{
			return M68kMachineCallDispatchKind.Direct;
		}
		return target.Definition.DeclaringTypeIsInterface
			? M68kMachineCallDispatchKind.Interface
			: M68kMachineCallDispatchKind.Virtual;
	}

	private static void AddLiteralAddressIntrinsic(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction instruction,
		IReadOnlyList<int> uses,
		IReadOnlyList<int> definitions)
	{
		if (uses.Count != 1 || definitions.Count > 1)
		{
			throw new InvalidOperationException(
				$"Literal intrinsic at IL_{instruction.Offset:X4} has invalid arity.");
		}
		if (definitions.Count == 0)
		{
			return;
		}

		// Although transparent pointer wrappers are represented as one-word
		// scalars in CIL, this intrinsic produces an address. Let allocation keep
		// it in an address register when its consumer requires one, avoiding a
		// redundant MOVE.L #label,Dn / MOVEA.L Dn,An pair.
		var result = function.Values[definitions[0]];
		function.Values[definitions[0]] = result with
		{
			AllowedRegisters = M68kRegisterSet.DataOrAddress
		};

		// Retain the SSA operand until all phi inputs are available. Lowering then
		// replaces it with a native-address graph before GC and allocation analysis.
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			instruction.Offset,
			uses: uses,
			definitions: definitions,
			sourceInstruction: instruction));
	}

	// Lower from SSA provenance rather than physical CIL adjacency. Clone only
	// the native-address graph so other consumers retain managed string values.
	private static void LowerLiteralAddressOperands(
		M68kMachineFunction function, CilMethod method, CompilationModule module)
	{
		var producers = function.Blocks.SelectMany(block => block.Instructions
			.SelectMany(instruction => instruction.Definitions.Select(value =>
				(value, block, instruction))))
			.ToDictionary(item => item.value);
		var phis = function.Blocks.SelectMany(block => block.Phis
			.Select(phi => (phi.Definition, block, phi)))
			.ToDictionary(item => item.Definition);
		var calls = function.Blocks.SelectMany(block => block.Instructions
			.Where(instruction => instruction.Operation == M68kMachineOperation.Call &&
				instruction.SourceInstruction?.Operand is int token &&
				IsLiteralAddressIntrinsic(module.ResolveMethodToken(token, method,
					instruction.IlOffset).ImportName))
			.Select(instruction => (block, instruction))).ToArray();
		foreach (var (block, call) in calls)
		{
			// Keep the established direct-literal graph and register allocation.
			// Only merges require a separate native-address transport graph.
			if (producers.TryGetValue(call.Uses[0], out var direct) &&
				direct.instruction.Operation == M68kMachineOperation.Address &&
				direct.instruction.SourceInstruction is { OpCode: var directOp, Operand: int directToken } &&
				directOp == OpCodes.Ldstr)
			{
				block.Instructions[block.Instructions.IndexOf(call)] = call with
				{
					Uses = ImmutableArray<int>.Empty,
					Immediate = directToken
				};
				continue;
			}
			var clones = new Dictionary<int, int>();
			var foundLiteral = false;
			int Clone(int value)
			{
				if (clones.TryGetValue(value, out var existing)) return existing;
				var native = function.CreateValue(CilStackValueKind.Int32,
					M68kMachineValueWidth.Long, M68kRegisterSet.DataOrAddress).Id;
				clones.Add(value, native);
				if (phis.TryGetValue(value, out var merge))
				{
					var inputs = merge.phi.Inputs.ToDictionary(pair => pair.Key,
						pair => Clone(pair.Value));
					merge.block.Phis.Add(new M68kMachinePhi(native, inputs));
					return native;
				}
				if (producers.TryGetValue(value, out var producer))
				{
					var source = producer.instruction;
					M68kMachineInstruction replacement;
					if (source.Operation == M68kMachineOperation.Address &&
						source.SourceInstruction is { OpCode: var op, Operand: int literal } &&
						op == OpCodes.Ldstr)
					{
						foundLiteral = true;
						replacement = function.CreateInstruction(M68kMachineOperation.Call,
							call.IlOffset, definitions: [native],
							sourceInstruction: call.SourceInstruction, immediate: literal);
					}
					else if (source.Operation == M68kMachineOperation.Copy &&
						source.Uses.Length == 1 && source.Definitions.Length == 1)
					{
						replacement = function.CreateInstruction(M68kMachineOperation.Copy,
							source.IlOffset, uses: [Clone(source.Uses[0])], definitions: [native],
							sourceInstruction: source.SourceInstruction);
					}
					else throw Unsupported();
					producer.block.Instructions.Insert(
						producer.block.Instructions.IndexOf(source) + 1, replacement);
					return native;
				}
				throw Unsupported();
			}
			M68kCompilationException Unsupported() => new(
				M68kDiagnosticIds.UnsupportedInstruction,
				"Literal address intrinsic requires a value derived only from string literals.",
				method.DisplayName, call.IlOffset);
			var operand = Clone(call.Uses[0]);
			if (!foundLiteral) throw Unsupported();
			block.Instructions[block.Instructions.IndexOf(call)] = function.CreateInstruction(
				M68kMachineOperation.Copy, call.IlOffset, uses: [operand],
				definitions: call.Definitions, sourceInstruction: call.SourceInstruction);
		}
	}

	private static bool HasFlexibleScalarReturn(string? importName) =>
		importName?.StartsWith(
			"intrinsic:nullable-get-value:",
			StringComparison.Ordinal) == true ||
		importName?.StartsWith(
			"intrinsic:nullable-get-value-or-default-no-argument:",
			StringComparison.Ordinal) == true ||
		importName?.StartsWith(
			"intrinsic:amiga-library-base-get:",
			StringComparison.Ordinal) == true;

	// A promoted ldloca already carries the transparent scalar. An address
	// of a real frame home needs one load, just like the Raw projection.
	// Keep byref and field receivers on their ordinary indirect path.
	private static bool TryGetPointerBits(M68kMachineFunction function, M68kMachineBlock block,
		CilMethod method, CompilationModule module, CilInstruction call, int receiver, out int bits)
	{
		bits = receiver;
		var target = module.ResolveMethodToken((int)call.Operand!, method, call.Offset);
		if (target.ImportName is not ("intrinsic:aptr-is-null" or "intrinsic:aptr-is-not-null"))
			return false;
		if (block.Instructions.LastOrDefault(i => i.Definitions.Contains(receiver)) is
			{ Operation: M68kMachineOperation.Copy, SourceInstruction: { } source } &&
			TryGetLoadLocalAddressIndex(source, out var index) && !function.LocalHomes.ContainsKey(index))
			return true;
		if (!TryFoldDirectFrameAddress(block, receiver, method, module, call, out var load, out var frameIndex))
			return false;
		bits = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
		block.Instructions.Add(function.CreateInstruction(load, call.Offset, definitions: [bits],
			memoryEffect: M68kMachineMemoryEffect.Read, sourceInstruction: call,
			argumentIndex: frameIndex, memorySize: 4));
		return true;
	}

	private static bool IsPromotedCompactNullableAccess(
		M68kMachineFunction function,
		CompilationModule module,
		MethodReference target,
		IReadOnlyList<int> uses)
	{
		if (!IsCompactNullableIntrinsic(module, target) || uses.Count == 0)
		{
			return false;
		}
		var definition = function.Blocks
			.SelectMany(static block => block.Instructions)
			.LastOrDefault(candidate => candidate.Definitions.Contains(uses[0]));
		return definition is
			{
				Operation: M68kMachineOperation.Copy,
				SourceInstruction: { } source
			} &&
			TryGetLoadLocalAddressIndex(
				source,
				out var localIndex) &&
			!function.LocalHomes.ContainsKey(localIndex);
	}

	private static bool IsCompactNullableIntrinsic(
		CompilationModule module,
		MethodReference target) =>
		target.ImportName?.StartsWith(
			"intrinsic:nullable-",
			StringComparison.Ordinal) == true &&
		target.ImportName.LastIndexOf(':') is var separator &&
		separator >= 0 &&
		module.IsTransparentScalarType(new CilType(
			CilTypeKind.ValueType,
			4,
			target.ImportName[(separator + 1)..]));

	private static bool IsCompactNullableIdentityGetter(string? importName) =>
		importName?.StartsWith(
			"intrinsic:nullable-get-value:",
			StringComparison.Ordinal) == true ||
		importName?.StartsWith(
			"intrinsic:nullable-get-value-or-default-no-argument:",
			StringComparison.Ordinal) == true;

	private static IReadOnlyDictionary<int, CilTypeLayout> RewriteMultiwordCallArguments(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilMethod caller,
		CompilationModule module,
		CilInstruction instruction,
		MethodReference target,
		List<int> uses,
		bool hasInstanceArgument)
	{
		var result = new Dictionary<int, CilTypeLayout>();
		var admitsImportedSpanValue =
			target.ImportName is "intrinsic:corelib-char-span-data" or "intrinsic:corelib-byte-span-data" ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-from-span:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-sequence-equal:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-copy-to:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-copy-to:",
				StringComparison.Ordinal) == true ||
			IsMemoryIntrinsic(target.ImportName);
		var definition = target.Definition;
		if (!admitsImportedSpanValue &&
			(definition is null || definition.IsImport) ||
			definition?.ExternalCall is not null)
		{
			return result;
		}

		var firstParameterUse = hasInstanceArgument ? 1 : 0;
		var parameterTypes = definition?.Signature.ParameterTypes ??
			target.Signature.ParameterTypes;
		var parameterModuleName = definition?.ModuleName ?? caller.ModuleName;
		for (var parameterIndex = 0;
			parameterIndex < parameterTypes.Length;
			parameterIndex++)
		{
			var parameter = parameterTypes[parameterIndex];
			if (!module.TryGetReferenceFreeStructLayout(
					parameter,
					parameterModuleName,
					out var layout) ||
				!layout.UsesAggregateTransport)
			{
				continue;
			}

			var useIndex = firstParameterUse + parameterIndex;
			if (useIndex >= uses.Count)
			{
				throw new InvalidOperationException(
					$"Call at IL_{instruction.Offset:X4} has no value for multiword parameter {parameterIndex}.");
			}
			var producer = FindFrameValueProducer(block, uses[useIndex]);
			var addressOperation = producer?.Operation switch
			{
				M68kMachineOperation.LocalLoad => M68kMachineOperation.LocalAddress,
				M68kMachineOperation.Argument or M68kMachineOperation.ArgumentLoad =>
					M68kMachineOperation.ArgumentAddress,
				_ => (M68kMachineOperation?)null
			};
			if (function.Values[uses[useIndex]].Kind ==
					CilStackValueKind.AggregateAddress &&
				(!admitsImportedSpanValue || addressOperation is null))
			{
				result.Add(useIndex, layout);
				continue;
			}
			if (addressOperation is null || producer!.ArgumentIndex is null)
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.UnsupportedInstruction,
					$"Passing multiword struct '{parameter.DisplayName}' requires a direct local or argument value; other expression values require the pending multiword evaluation-stack representation.",
					caller.DisplayName,
					instruction.Offset);
			}

			var address = function.CreateValue(
				CilStackValueKind.ManagedPointer,
				M68kMachineValueWidth.Long,
				M68kRegisterSet.Address);
			block.Instructions.Add(function.CreateInstruction(
				addressOperation.Value,
				instruction.Offset,
				definitions: [address.Id],
				argumentIndex: producer.ArgumentIndex));
			uses[useIndex] = address.Id;
			result.Add(useIndex, layout);
		}
		return result;
	}

	private static bool IsLiteralAddressIntrinsic(string? name) =>
		name is
			"intrinsic:cstring-from-literal" or
			"intrinsic:amiga-vararg-from-literal" or
			"intrinsic:aptr-export-address";

	private static bool IsLengthCheckedSpanByrefConstructor(string? name) =>
		name is "intrinsic:readonly-span-from-ref-length:char" or "intrinsic:span-from-ref-length:char" or "intrinsic:readonly-span-from-ref-length:object";

	private static bool IsSpanByrefConstructor(string? name) =>
		IsLengthCheckedSpanByrefConstructor(name) ||
		name?.StartsWith(
			"intrinsic:span-from-ref:",
			StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:readonly-span-from-ref:",
			StringComparison.Ordinal) == true;

	private static bool IsSpanValueConstructor(string? name) =>
		IsSpanByrefConstructor(name) ||
		name is "intrinsic:span-from-array-ctor:char" or "intrinsic:span-from-array-ctor:object" or "intrinsic:span-from-array-ctor:string" or "intrinsic:readonly-span-from-array-ctor:char" or "intrinsic:readonly-span-from-array-ctor:string" or "intrinsic:readonly-span-from-array-ctor:object" ||
		name is "intrinsic:span-from-array-range:char" or "intrinsic:span-from-array-range:string" or "intrinsic:span-from-array-range:object" or "intrinsic:span-from-array-range-mutable:object" or "intrinsic:span-from-array-range-mutable:string" ||
		name?.StartsWith(
			"intrinsic:span-from-pointer:",
			StringComparison.Ordinal) == true;

	private static bool IsMemoryValueConstructor(string? name) =>
		name?.StartsWith(
			"intrinsic:memory-from-array",
			StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:readonly-memory-from-array",
			StringComparison.Ordinal) == true;

	private static bool IsMemoryIntrinsic(string? name) =>
		name?.StartsWith("intrinsic:memory-", StringComparison.Ordinal) == true ||
		name?.StartsWith("intrinsic:readonly-memory-", StringComparison.Ordinal) == true ||
		name?.StartsWith("intrinsic:span-from-memory:", StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:readonly-span-from-memory:",
			StringComparison.Ordinal) == true;

	private static bool IsMemoryCopyIntrinsic(string? name) =>
		name?.StartsWith("intrinsic:memory-copy-to:", StringComparison.Ordinal) == true ||
		name?.StartsWith("intrinsic:memory-try-copy-to:", StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:readonly-memory-copy-to:",
			StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:readonly-memory-try-copy-to:",
			StringComparison.Ordinal) == true;

	private static bool IsNonThrowingMemoryIntrinsic(string? name) =>
		IsMemoryIntrinsic(name) &&
		name?.Contains("-range:", StringComparison.Ordinal) != true &&
		name?.Contains("-start:", StringComparison.Ordinal) != true &&
		name?.Contains("-slice-", StringComparison.Ordinal) != true &&
		name?.Contains("memory-copy-to:", StringComparison.Ordinal) != true;

	private readonly record struct CallArgumentConstraint(
		bool IsStack,
		M68kRegisterSet Registers,
		M68kRegister? FixedRegister,
		bool AllowCopyCoalescing = true)
	{
		public static CallArgumentConstraint Stack =>
			new(true, M68kRegisterSet.None, null);

		public static CallArgumentConstraint Fixed(M68kRegister register) =>
			new(false, M68kRegisterSet.From(register), register);

		public static CallArgumentConstraint RegisterClass(
			M68kRegisterSet registers,
			bool allowCopyCoalescing = true) =>
			new(false, registers, null, allowCopyCoalescing);
	}

	private static IReadOnlyList<CallArgumentConstraint>
		GetStackVarargsArgumentRegisters(
			MethodReference target,
			int useCount)
	{
		if (target.ImportName ==
			"intrinsic:boopsi-do-method-stack-varargs")
		{
			return Enumerable.Range(0, useCount)
				.Select(static index =>
					index == 0
						? CallArgumentConstraint.Fixed(M68kRegister.A0)
						: CallArgumentConstraint.Stack)
				.ToArray();
		}
		var fixedParameterCount =
			target.Signature.ParameterTypes.Length - 1;
		var fixedRegisters =
			target.Definition!.ExternalCall!.Abi.ParameterRegisters;
		return Enumerable.Range(0, useCount)
			.Select(index =>
				index < fixedParameterCount
					? CallArgumentConstraint.Fixed(fixedRegisters[index])
					: CallArgumentConstraint.Stack)
			.ToArray();
	}

	private static IReadOnlyList<CallArgumentConstraint> GetCallArgumentRegisters(
		M68kMachineFunction function,
		CompilationModule module,
		MethodReference target,
		IReadOnlyList<int> uses,
		bool hasInstanceArgument,
		IReadOnlySet<int> forcedStackUses)
	{
		if (target.ImportName == "intrinsic:copperstart-restore-interrupts")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName?.StartsWith(
				"intrinsic:amiga-library-base-set:",
				StringComparison.Ordinal) == true)
		{
			if (uses.Count == 0)
			{
				return [];
			}
			// The store emitter accepts either bank as its source effective
			// address, so retain the producer's register whenever possible.
			return [CallArgumentConstraint.RegisterClass(
				M68kRegisterSet.DataOrAddress)];
		}
		if (target.ImportName == "intrinsic:runtime-floating-equals:32")
		{
			// D0 carries the Boolean result and is also the emitter's only scratch.
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.D1),
				CallArgumentConstraint.Fixed(M68kRegister.D2)
			];
		}
		if (target.ImportName == "intrinsic:runtime-integral-hash:64")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName == "intrinsic:runtime-multiply-unsigned-low-words")
		{
			return [CallArgumentConstraint.RegisterClass(M68kRegisterSet.Data),
				CallArgumentConstraint.RegisterClass(M68kRegisterSet.Data)];
		}
		if (target.ImportName is "intrinsic:runtime-divide-unsigned-word-packed" or "intrinsic:runtime-divide-unsigned-word-packed-or-max")
		{
			return [CallArgumentConstraint.RegisterClass(M68kRegisterSet.Data),
				CallArgumentConstraint.Fixed(M68kRegister.D1)];
		}
		if (target.ImportName == "intrinsic:runtime-int64-split")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.A0)
			];
		}
		if (target.ImportName == "intrinsic:runtime-int64-combine")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.D2),
				CallArgumentConstraint.Fixed(M68kRegister.D3)
			];
		}
		if (target.ImportName == "intrinsic:runtime-floating-hash:32")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.D1)];
		}
		if (target.ImportName == "intrinsic:runtime-floating-hash:64")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.D2)];
		}
		if (target.ImportName == "intrinsic:runtime-nullable-integral-hash:32")
		{
			return [CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address)];
		}
		if (target.ImportName == "intrinsic:runtime-floating-equals:64")
		{
			// Keep both contiguous input pairs disjoint from the D0 result scratch.
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.D2),
				CallArgumentConstraint.Fixed(M68kRegister.D4)
			];
		}
		if (target.ImportName == "intrinsic:runtime-integral-equals:64")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D2)
			];
		}
		if (target.ImportName == "intrinsic:runtime-allocate-string")
		{
			// D2 survives the allocator and its optional collection path, allowing
			// the emitter to reuse the exact requested length after allocation.
			return [CallArgumentConstraint.Fixed(M68kRegister.D2)];
		}
		if (target.ImportName == "intrinsic:initialize-array")
			return [CallArgumentConstraint.Fixed(M68kRegister.A1), CallArgumentConstraint.Fixed(M68kRegister.A2)];
		if (target.ImportName == "intrinsic:initialized-data-span")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName is "intrinsic:corelib-memmove-char" or "intrinsic:corelib-memmove-uint32" or "intrinsic:corelib-memmove-bytes")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A1),
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.D2)];
		}
		if (target.ImportName == "intrinsic:corelib-fill-char")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A1),
				CallArgumentConstraint.Fixed(M68kRegister.D2),
				CallArgumentConstraint.Fixed(M68kRegister.D3)];
		}
		if (target.ImportName is "intrinsic:corelib-add-char-ref" or "intrinsic:corelib-add-int32-ref" or "intrinsic:corelib-add-byte-ref")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName is "intrinsic:corelib-string-data" or "intrinsic:corelib-char-array-data" or "intrinsic:corelib-reference-array-data")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0)];
		}
		if (target.ImportName == "intrinsic:runtime-set-string-char")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.D3),
				CallArgumentConstraint.Fixed(M68kRegister.D4)
			];
		}
		if (target.ImportName == "intrinsic:string-concat-two")
		{
			// Both references remain explicit roots in preserved registers across
			// the result allocation and its optional collection path.
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.A3)
			];
		}
		if (target.ImportName == "intrinsic:string-substring")
		{
			// The source remains a traced root while the result is allocated.
			// Indices use preserved data registers so allocation and collection
			// cannot destroy the requested source range.
			return uses.Count == 3
				? [
					CallArgumentConstraint.Fixed(M68kRegister.A2),
					CallArgumentConstraint.Fixed(M68kRegister.D3),
					CallArgumentConstraint.Fixed(M68kRegister.D4)
				]
				: [
					CallArgumentConstraint.Fixed(M68kRegister.A2),
					CallArgumentConstraint.Fixed(M68kRegister.D3)
				];
		}
		if (target.ImportName == "intrinsic:string-copy-to-char-array")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.D3),
				CallArgumentConstraint.Fixed(M68kRegister.A3),
				CallArgumentConstraint.Fixed(M68kRegister.D4),
				CallArgumentConstraint.Fixed(M68kRegister.D5)
			];
		}
		if (target.ImportName == "intrinsic:string-copy-to-span-char")
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.A3)
			];
		}
		if (target.ImportName == "intrinsic:string-to-char-array")
		{
			return uses.Count == 3
				? [
					CallArgumentConstraint.Fixed(M68kRegister.A2),
					CallArgumentConstraint.Fixed(M68kRegister.D3),
					CallArgumentConstraint.Fixed(M68kRegister.D4)
				]
				: [CallArgumentConstraint.Fixed(M68kRegister.A2)];
		}
		if (target.ImportName is
			"intrinsic:string-starts-with-ordinal" or
			"intrinsic:string-ends-with-ordinal" or
			"intrinsic:string-contains-ordinal" or
			"intrinsic:string-index-of-ordinal")
		{
			return uses.Count == 3
				? [
					CallArgumentConstraint.Fixed(M68kRegister.A2),
					CallArgumentConstraint.Fixed(M68kRegister.A3),
					CallArgumentConstraint.Fixed(M68kRegister.D3)
				]
				: [
					CallArgumentConstraint.Fixed(M68kRegister.A2),
					CallArgumentConstraint.Fixed(M68kRegister.A3)
				];
		}
		if (target.ImportName == "intrinsic:memory-from-array-start:char")
		{
			return hasInstanceArgument
				? [CallArgumentConstraint.Fixed(M68kRegister.A0), CallArgumentConstraint.Fixed(M68kRegister.A1), CallArgumentConstraint.Fixed(M68kRegister.D0)]
				: [CallArgumentConstraint.Fixed(M68kRegister.A0), CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName?.Contains(
				"memory-from-array-range:",
				StringComparison.Ordinal) == true)
		{
			return hasInstanceArgument
				? [
					CallArgumentConstraint.Fixed(M68kRegister.A0),
					CallArgumentConstraint.Fixed(M68kRegister.A1),
					CallArgumentConstraint.Fixed(M68kRegister.D0),
					CallArgumentConstraint.Fixed(M68kRegister.D1)
				]
				:
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D1)
			];
		}
		if (target.ImportName?.Contains(
				"memory-from-array:",
				StringComparison.Ordinal) == true)
		{
			return hasInstanceArgument
				? [
					CallArgumentConstraint.Fixed(M68kRegister.A0),
					CallArgumentConstraint.Fixed(M68kRegister.A1)
				]
				: [CallArgumentConstraint.Fixed(M68kRegister.A0)];
		}
		if (target.ImportName?.Contains(
				"memory-slice-range:",
				StringComparison.Ordinal) == true)
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D1)
			];
		}
		if (target.ImportName?.Contains(
				"memory-slice-start:",
				StringComparison.Ordinal) == true)
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0)
			];
		}
		if (IsMemoryCopyIntrinsic(target.ImportName))
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.A1)
			];
		}
		if (IsMemoryIntrinsic(target.ImportName))
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0)];
		}
		if (target.ImportName is "intrinsic:span-from-array-range:char" or "intrinsic:span-from-array-range:string" or "intrinsic:span-from-array-range:object" or "intrinsic:span-from-array-range-mutable:object" or "intrinsic:span-from-array-range-mutable:string" or "intrinsic:span-from-array-range-value:char")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D1)];
		}
		if (target.ImportName == "intrinsic:span-from-array-start:char")
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0), CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (IsLengthCheckedSpanByrefConstructor(target.ImportName))
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0), CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName?.StartsWith(
				"intrinsic:span-from-pointer:",
				StringComparison.Ordinal) == true)
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0)
			];
		}
		if (target.ImportName?.StartsWith(
				"intrinsic:span-copy-to:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-copy-to:",
				StringComparison.Ordinal) == true)
		{
			return
			[
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.A1)
			];
		}
		if (IsSpanByrefConstructor(target.ImportName) ||
			target.ImportName is "intrinsic:span-from-array-ctor:char" or "intrinsic:span-from-array-ctor:object" or "intrinsic:span-from-array-ctor:string" ||
			target.ImportName?.StartsWith(
				"intrinsic:span-from-array:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-from-",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-length:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-length:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:span-is-empty:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-is-empty:",
				StringComparison.Ordinal) == true)
		{
			return [CallArgumentConstraint.Fixed(M68kRegister.A0)];
		}
		if (target.ImportName?.StartsWith(
			"intrinsic:span-slice-start:",
			StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-slice-start:",
			StringComparison.Ordinal) == true)
		{
			return [
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName?.StartsWith(
			"intrinsic:span-slice-range:",
			StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-slice-range:",
			StringComparison.Ordinal) == true)
		{
			return [
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D1)];
		}
		if (target.ImportName?.StartsWith(
			"intrinsic:span-get-item:",
			StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:readonly-span-get-item:",
			StringComparison.Ordinal) == true)
		{
			return [
				CallArgumentConstraint.Fixed(M68kRegister.A0),
				CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName?.StartsWith(
				"intrinsic:nullable-ctor:",
				StringComparison.Ordinal) == true ||
			target.ImportName?.StartsWith(
				"intrinsic:nullable-get-value-or-default:",
				StringComparison.Ordinal) == true)
		{
			return [
				CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address),
				CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName is "intrinsic:aptr-bit-test-and-set8" or "intrinsic:aptr-bit-test-and-clear8")
		{
			return [CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address),
				CallArgumentConstraint.RegisterClass(M68kRegisterSet.Data)];
		}
		if (target.ImportName is "intrinsic:aptr-increment-word-zero" or "intrinsic:aptr-decrement-word-negative" or "intrinsic:aptr-increment-byte-zero" or "intrinsic:aptr-decrement-byte-negative" or "intrinsic:aptr-increment-long-zero" or "intrinsic:aptr-decrement-long-negative" or
				"intrinsic:aptr-read-uint8" or "intrinsic:aptr-read-uint16" or "intrinsic:aptr-read-uint32" ||
			target.ImportName?.StartsWith(
				"intrinsic:file-info-block-read-int32:",
				StringComparison.Ordinal) == true)
		{
			if (uses.Count == 1)
			{
				return [CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address)];
			}
			return [
				CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address),
				CallArgumentConstraint.Fixed(M68kRegister.D0)];
		}
		if (target.ImportName is
			"intrinsic:delegate-combine" or
			"intrinsic:delegate-remove")
		{
			return [
				CallArgumentConstraint.Fixed(M68kRegister.A2),
				CallArgumentConstraint.Fixed(M68kRegister.A3)];
		}
		if (target.ImportName is "intrinsic:aptr-or-uint32" or "intrinsic:aptr-and-uint32" or "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16" or "intrinsic:aptr-write-uint32")
		{
			return [
				CallArgumentConstraint.RegisterClass(M68kRegisterSet.Address),
				CallArgumentConstraint.Fixed(M68kRegister.D0),
				CallArgumentConstraint.Fixed(M68kRegister.D1)];
		}
		if (IsAddressBaseIntrinsic(target.ImportName))
		{
			var destructiveBase = target.ImportName is
				"intrinsic:iff-handle-stream" or
				"intrinsic:iff-handle-set-stream";
			return Enumerable.Range(0, uses.Count)
				.Select(index => index == 0
					? CallArgumentConstraint.RegisterClass(
						M68kRegisterSet.Address,
						allowCopyCoalescing: !destructiveBase)
					: CallArgumentConstraint.Fixed(M68kRegister.D0))
				.ToArray();
		}
		if (target.ImportName == "intrinsic:boopsi-do-method")
		{
			return Enumerable.Range(0, uses.Count)
				.Select(static index =>
					index == 0
						? CallArgumentConstraint.Fixed(M68kRegister.A0)
						: CallArgumentConstraint.Stack)
				.ToArray();
		}
		if (target.Definition?.ExternalCall is { } externalCall)
		{
			return externalCall.Abi.ParameterRegisters
				.Select(CallArgumentConstraint.Fixed)
				.ToArray();
		}
		if (target.Definition?.InternalRegisterAbi is { } internalAbi)
			return internalAbi.ParameterRegisters.Select(CallArgumentConstraint.Fixed).ToArray();
		if (target.Definition?.ImportAbi is { } importAbi)
		{
			return importAbi.ParameterRegisters
				.Select(CallArgumentConstraint.Fixed)
				.ToArray();
		}
		if (hasInstanceArgument &&
			target.Definition is { Name: not ".ctor" } instanceDefinition &&
			module.IsTransparentScalarType(
				target.ConstructedDeclaringType ??
				new CilType(
					CilTypeKind.ValueType,
					4,
					instanceDefinition.DisplayName.Split(
						"::",
						StringSplitOptions.None)[0])))
		{
			// A transparent one-word value-type body receives its managed
			// receiver address in D0. The evaluation stack still represents
			// ldloca/ldarga as a managed pointer, so the ordinary kind-based
			// rule below would incorrectly route the receiver through A0.
			var transparentResult = new List<CallArgumentConstraint>
			{
				CallArgumentConstraint.Fixed(M68kRegister.D0)
			};
			var nextTransparentData = 1;
			var nextTransparentAddress = 0;
			for (var parameterIndex = 0;
				parameterIndex < target.Signature.ParameterTypes.Length;
				parameterIndex++)
			{
				var parameter = target.Definition is { } definition &&
					parameterIndex < definition.Signature.ParameterTypes.Length
						? definition.Signature.ParameterTypes[parameterIndex]
						: target.Signature.ParameterTypes[parameterIndex];
				var parameterUseIndex = parameterIndex + 1;
				if (forcedStackUses.Contains(parameterUseIndex))
				{
					transparentResult.Add(CallArgumentConstraint.Stack);
				}
				else if (parameter.Kind != CilTypeKind.GenericParameter &&
					IsAddressType(parameter) &&
					nextTransparentAddress < 2)
				{
					transparentResult.Add(CallArgumentConstraint.Fixed(
						(M68kRegister)((int)M68kRegister.A0 + nextTransparentAddress++)));
				}
				else if (parameter.Kind != CilTypeKind.GenericParameter &&
					parameter.Size != 8 &&
					nextTransparentData < 2)
				{
					transparentResult.Add(CallArgumentConstraint.Fixed(
						(M68kRegister)((int)M68kRegister.D0 + nextTransparentData++)));
				}
				else if (parameter.Kind != CilTypeKind.GenericParameter &&
					parameter.Size != 8 &&
					nextTransparentAddress < 2)
				{
					transparentResult.Add(CallArgumentConstraint.Fixed(
						(M68kRegister)((int)M68kRegister.A0 + nextTransparentAddress++)));
				}
				else
				{
					transparentResult.Add(CallArgumentConstraint.Stack);
				}
			}
			return transparentResult;
		}

		var result = new List<CallArgumentConstraint>();
		var nextData = 0;
		var nextAddress = 0;
		var useIndex = 0;
		if (hasInstanceArgument)
		{
			var instanceIsAddress = useIndex < uses.Count &&
				function.Values[uses[useIndex]].Kind is
					CilStackValueKind.Reference or
					CilStackValueKind.ManagedPointer;
			result.Add(CallArgumentConstraint.Fixed(
				instanceIsAddress ? M68kRegister.A0 : M68kRegister.D0));
			if (instanceIsAddress)
			{
				nextAddress = 1;
			}
			else
			{
				nextData = 1;
			}
			useIndex++;
		}
		for (var parameterIndex = 0;
			parameterIndex < target.Signature.ParameterTypes.Length;
			parameterIndex++)
		{
			var parameter = target.Definition is { } definition &&
				parameterIndex < definition.Signature.ParameterTypes.Length
					? definition.Signature.ParameterTypes[parameterIndex]
					: target.Signature.ParameterTypes[parameterIndex];
			var parameterUseIndex = useIndex + parameterIndex;
			if (forcedStackUses.Contains(parameterUseIndex))
			{
				result.Add(CallArgumentConstraint.Stack);
			}
			else if (parameter.Kind != CilTypeKind.GenericParameter &&
				parameter.IsSupportedScalar &&
				parameter.Size == 8 &&
				nextData == 0)
			{
				result.Add(CallArgumentConstraint.Fixed(M68kRegister.D0));
				nextData = 2;
			}
			else if (parameter.Kind != CilTypeKind.GenericParameter &&
				IsAddressType(parameter) &&
				nextAddress < 2)
			{
				result.Add(CallArgumentConstraint.Fixed(
					(M68kRegister)((int)M68kRegister.A0 + nextAddress++)));
			}
			else if (parameter.Kind != CilTypeKind.GenericParameter &&
				parameter.Size != 8 &&
				nextData < 2)
			{
				result.Add(CallArgumentConstraint.Fixed(
					(M68kRegister)((int)M68kRegister.D0 + nextData++)));
			}
			else if (parameter.Kind != CilTypeKind.GenericParameter &&
				parameter.Size != 8 &&
				nextAddress < 2)
			{
				result.Add(CallArgumentConstraint.Fixed(
					(M68kRegister)((int)M68kRegister.A0 + nextAddress++)));
			}
			else
			{
				result.Add(CallArgumentConstraint.Stack);
			}
		}
		return result;
	}

	private static M68kRegister GetCallReturnRegister(
		MethodReference target,
		M68kMachineValue result)
	{
		if (target.ImportName is
			"intrinsic:bptr-address" or
			"intrinsic:bptr-from-address")
		{
			// BPTR conversion is implemented by two long shifts.  The converted
			// bits may subsequently be copied to either register bank, but the
			// intrinsic itself must execute in a data register: 68000 shift
			// instructions cannot target an address register.
			return M68kRegister.D0;
		}
		if (target.Definition?.ExternalCall is { } externalCall)
		{
			return externalCall.Abi.ReturnRegister;
		}
		if (target.Definition?.ImportAbi is { } importAbi)
		{
			return importAbi.ReturnRegister;
		}
		if (target.Definition?.Signature.ReturnType.Kind ==
			CilTypeKind.GenericParameter)
		{
			return M68kRegister.D0;
		}
		return IsAddressType(target.Definition?.Signature.ReturnType ??
			target.Signature.ReturnType) || result.Kind is
			CilStackValueKind.Reference or
			CilStackValueKind.ManagedPointer
				? M68kRegister.A0
				: M68kRegister.D0;
	}

	private static bool IsAddressType(CilType type) =>
		type.Kind is
			CilTypeKind.ManagedReference or
			CilTypeKind.ManagedPointer or
			CilTypeKind.UnmanagedPointer or
			CilTypeKind.FunctionPointer ||
		type.Kind == CilTypeKind.ValueType &&
		type.DisplayName is
			"Amiga.APTR" or "Amiga.BPTR" or
			"Amiga.STRPTR" or "Amiga.CONST_STRPTR" or
			"Amiga.WSTRPTR" or "Amiga.CONST_WSTRPTR" or
			"Amiga.CString";

	private static bool IsAddressBaseIntrinsic(string? name) =>
		name == "intrinsic:runtime-nullable-integral-hash:32" ||
		name?.StartsWith("intrinsic:nullable-has-value:", StringComparison.Ordinal) == true ||
		name?.StartsWith("intrinsic:nullable-get-value:", StringComparison.Ordinal) == true ||
		name?.StartsWith(
			"intrinsic:nullable-get-value-or-default-no-argument:",
			StringComparison.Ordinal) == true ||
		name is
			"intrinsic:aptr-raw" or
			"intrinsic:aptr-is-null" or
			"intrinsic:aptr-is-not-null" or
			"intrinsic:iff-handle-stream" or
			"intrinsic:iff-handle-set-stream" or
			"intrinsic:string-char" or
			"intrinsic:string-length";

	private static void PopulatePhiInputs(IReadOnlyList<BlockBuildState> states)
	{
		var statesById = states.ToDictionary(static state => state.Block.Id);
		foreach (var state in states)
		{
			if (state.Block.Phis.Count == 0)
			{
				continue;
			}
			foreach (var predecessorId in state.Block.Predecessors)
			{
				var predecessor = statesById[predecessorId];
				if (predecessor.ExitValues.Count != state.EntryValues.Count)
				{
					throw new InvalidOperationException(
						$"Machine IR edge {predecessorId}->{state.Block.Id} has incompatible stack arity.");
				}
				for (var slot = 0; slot < state.EntryValues.Count; slot++)
				{
					if (slot != 0 &&
						state.EntryValues[slot] == state.EntryValues[slot - 1])
					{
						continue;
					}
					var phi = state.Block.Phis.Single(item =>
						item.Definition == state.EntryValues[slot]);
					((Dictionary<int, int>)phi.Inputs).Add(
						predecessorId,
						predecessor.ExitValues[slot]);
				}
				foreach (var (localIndex, phi) in state.LocalPhis)
				{
					if (predecessor.ExitLocals[localIndex] is not { } input)
					{
						throw new InvalidOperationException(
							$"Machine IR edge {predecessorId}->{state.Block.Id} " +
							$"has no value for local {localIndex}.");
					}
					((Dictionary<int, int>)phi.Inputs).Add(predecessorId, input);
				}
				foreach (var (argumentIndex, phi) in state.ArgumentPhis)
				{
					var input = predecessor.ExitArguments[argumentIndex] ??
						throw new InvalidOperationException($"Machine IR edge {predecessorId}->{state.Block.Id} has no value for argument {argumentIndex}.");
					((Dictionary<int, int>)phi.Inputs).Add(predecessorId, input);
				}
			}
		}
	}

	private static M68kMachineValue CreateValueForType(
		M68kMachineFunction function,
		CilType type,
		CompilationModule module)
	{
		var kind = module.IsTransparentScalarType(type) ||
			module.IsCompactNullableType(type)
			? CilStackValueKind.ManagedPointer
			: CilStackAnalyzer.StackKindForType(type);
		return CreateValue(
			function,
			kind,
			kind is CilStackValueKind.Int64 or CilStackValueKind.Float64
				? M68kMachineValueWidth.LongPair
				: WidthFor(kind));
	}

	private static M68kMachineValue CreateValue(
		M68kMachineFunction function,
		CilStackValueKind kind,
		M68kMachineValueWidth width)
	{
		var allowed = width switch
		{
			M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word =>
				M68kRegisterSet.Data,
			M68kMachineValueWidth.LongPair =>
				M68kRegisterSet.DataPairStarts,
			_ when kind == CilStackValueKind.AggregateAddress =>
				M68kRegisterSet.Address,
			_ when kind is
				CilStackValueKind.Reference or
				CilStackValueKind.ManagedPointer =>
				M68kRegisterSet.DataOrAddress,
			_ => M68kRegisterSet.Data
		};
		return function.CreateValue(
			kind,
			width,
			allowed,
			isGcReference: kind == CilStackValueKind.Reference);
	}

	private static M68kMachineValueWidth WidthFor(CilStackValueKind kind) =>
		kind switch
		{
			CilStackValueKind.BooleanByte or
				CilStackValueKind.UnsignedByte or
				CilStackValueKind.SignedByte =>
				M68kMachineValueWidth.Byte,
			CilStackValueKind.UnsignedWord or
				CilStackValueKind.SignedWord =>
				M68kMachineValueWidth.Word,
			CilStackValueKind.Int64 or CilStackValueKind.Float64 => M68kMachineValueWidth.LongPair,
			_ => M68kMachineValueWidth.Long
		};

	private static bool TryGetLoadArgumentIndex(
		CilInstruction instruction,
		out int index)
	{
		var op = instruction.OpCode;
		if (op.Value >= OpCodes.Ldarg_0.Value &&
			op.Value <= OpCodes.Ldarg_3.Value)
		{
			index = op.Value - OpCodes.Ldarg_0.Value;
			return true;
		}
		if (op == OpCodes.Ldarg || op == OpCodes.Ldarg_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = default;
		return false;
	}

	private static bool TryGetLoadArgumentAddressIndex(
		CilInstruction instruction,
		out int index)
	{
		if (instruction.OpCode == OpCodes.Ldarga ||
			instruction.OpCode == OpCodes.Ldarga_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = 0;
		return false;
	}

	private static bool TryGetStoreArgumentIndex(
		CilInstruction instruction,
		out int index)
	{
		if (instruction.OpCode == OpCodes.Starg ||
			instruction.OpCode == OpCodes.Starg_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = default;
		return false;
	}

	private static M68kMachineOperation OperationFor(OpCode op)
	{
		if (op == OpCodes.Nop)
		{
			return M68kMachineOperation.Other;
		}
		if (IsIntegerConstant(op) ||
			op == OpCodes.Sizeof ||
			op == OpCodes.Ldc_I8 ||
			op == OpCodes.Ldc_R4 ||
			op == OpCodes.Ldc_R8 ||
			op == OpCodes.Ldnull)
		{
			return M68kMachineOperation.Constant;
		}
		if (op == OpCodes.Ldstr || op == OpCodes.Ldtoken)
		{
			return M68kMachineOperation.Address;
		}
		if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
		{
			return M68kMachineOperation.FunctionAddress;
		}
		if (op == OpCodes.Call || op == OpCodes.Callvirt ||
			op == OpCodes.Newobj)
		{
			return M68kMachineOperation.Call;
		}
		if (op == OpCodes.Newarr)
		{
			return M68kMachineOperation.ArrayAllocate;
		}
		if (op == OpCodes.Localloc)
		{
			return M68kMachineOperation.LocalAddress;
		}
		if (op == OpCodes.Isinst || op == OpCodes.Castclass)
		{
			return M68kMachineOperation.TypeTest;
		}
		if (op == OpCodes.Box)
		{
			return M68kMachineOperation.Box;
		}
		if (op == OpCodes.Unbox || op == OpCodes.Unbox_Any)
		{
			return M68kMachineOperation.Unbox;
		}
		if (op == OpCodes.Ldelema)
		{
			return M68kMachineOperation.ArrayAddress;
		}
		if (IsMachineArrayStore(op))
		{
			return M68kMachineOperation.ArrayStore;
		}
		if (IsMachineArrayLoad(op) || op == OpCodes.Ldlen)
		{
			return M68kMachineOperation.ArrayLoad;
		}
		if (op == OpCodes.Add || op == OpCodes.Add_Ovf)
		{
			return M68kMachineOperation.Add;
		}
		if (op == OpCodes.Sub)
		{
			return M68kMachineOperation.Subtract;
		}
		if (op == OpCodes.Mul || op == OpCodes.Mul_Ovf || op == OpCodes.Mul_Ovf_Un)
		{
			return M68kMachineOperation.Multiply;
		}
		if (op == OpCodes.Div || op == OpCodes.Div_Un)
		{
			return M68kMachineOperation.Divide;
		}
		if (op == OpCodes.Rem || op == OpCodes.Rem_Un)
		{
			return M68kMachineOperation.Remainder;
		}
		if (op == OpCodes.And)
		{
			return M68kMachineOperation.And;
		}
		if (op == OpCodes.Or)
		{
			return M68kMachineOperation.Or;
		}
		if (op == OpCodes.Xor)
		{
			return M68kMachineOperation.Xor;
		}
		if (op == OpCodes.Neg)
		{
			return M68kMachineOperation.Negate;
		}
		if (op == OpCodes.Not)
		{
			return M68kMachineOperation.Not;
		}
		if (op == OpCodes.Shl || op == OpCodes.Shr || op == OpCodes.Shr_Un)
		{
			return M68kMachineOperation.Shift;
		}
		if (IsComparison(op))
		{
			return M68kMachineOperation.Compare;
		}
		if (op == OpCodes.Ret)
		{
			return M68kMachineOperation.Return;
		}
		if (op == OpCodes.Throw || op == OpCodes.Rethrow)
		{
			return M68kMachineOperation.Throw;
		}
		if (op == OpCodes.Switch)
		{
			return M68kMachineOperation.Switch;
		}
		if (op.FlowControl == FlowControl.Cond_Branch)
		{
			return M68kMachineOperation.ConditionalBranch;
		}
		if (op.FlowControl == FlowControl.Branch)
		{
			return M68kMachineOperation.Branch;
		}
		if (op.Name?.StartsWith("ld", StringComparison.Ordinal) == true)
		{
			return M68kMachineOperation.Load;
		}
		if (op.Name?.StartsWith("st", StringComparison.Ordinal) == true)
		{
			return M68kMachineOperation.Store;
		}
		if (op.Name?.StartsWith("conv", StringComparison.Ordinal) == true)
		{
			return M68kMachineOperation.Convert;
		}
		return M68kMachineOperation.Other;
	}

	private static M68kMachineConstant? ConstantValueFor(
		M68kMachineFunction function,
		CilMethod method,
		CompilationModule module,
		M68kMachineOperation operation,
		CilInstruction instruction,
		IReadOnlyList<int> definitions)
	{
		if (operation != M68kMachineOperation.Constant ||
			definitions.Count != 1)
		{
			return null;
		}
		var boolean = function.Values[definitions[0]].Kind ==
			CilStackValueKind.BooleanByte;
		if (instruction.OpCode == OpCodes.Sizeof)
		{
			var type = module.ResolveTypeToken(
				(int)instruction.Operand!, method, instruction.Offset);
			// CIL sizeof on a reference type measures its reference slot, not
			// the instance payload. Generic CoreLib copies use this byte stride.
			if (type is { Kind: CilTypeKind.ManagedReference, Size: 4 })
				return M68kMachineConstant.Int32(4);
			if (type.Kind is CilTypeKind.Boolean or CilTypeKind.Character or CilTypeKind.SignedInteger or
				CilTypeKind.UnsignedInteger or CilTypeKind.NativeInteger or CilTypeKind.FloatingPoint or
				CilTypeKind.UnmanagedPointer or CilTypeKind.FunctionPointer)
				return M68kMachineConstant.Int32(type.Size);
			if (!module.TryGetReferenceFreeStructLayout(
				type, method.ModuleName, out var layout))
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.UnsupportedInstruction,
					$"sizeof requires a fixed-layout value type, not '{type.DisplayName}'.",
					method.DisplayName,
					instruction.Offset);
			}
			return M68kMachineConstant.Int32(layout.Size);
		}
		return M68kMachineConstant.TryFromCil(
			instruction,
			boolean,
			out var constant)
				? constant
				: null;
	}

	private static bool IsMachineArrayAccess(OpCode op) =>
		op == OpCodes.Ldelema ||
		op == OpCodes.Ldlen ||
		IsMachineArrayLoad(op) ||
		IsMachineArrayStore(op);

	private static bool IsMachineArrayLoad(OpCode op) =>
		op == OpCodes.Ldelem ||
		op == OpCodes.Ldelem_I1 ||
		op == OpCodes.Ldelem_U1 ||
		op == OpCodes.Ldelem_I2 ||
		op == OpCodes.Ldelem_U2 ||
		op == OpCodes.Ldelem_I4 ||
		op == OpCodes.Ldelem_U4 ||
		op == OpCodes.Ldelem_I8 ||
		op == OpCodes.Ldelem_R4 ||
		op == OpCodes.Ldelem_R8 ||
		op == OpCodes.Ldelem_I ||
		op == OpCodes.Ldelem_Ref;

	private static bool IsMachineArrayStore(OpCode op) =>
		op == OpCodes.Stelem ||
		op == OpCodes.Stelem_I1 ||
		op == OpCodes.Stelem_I2 ||
		op == OpCodes.Stelem_I4 ||
		op == OpCodes.Stelem_I8 ||
		op == OpCodes.Stelem_R4 ||
		op == OpCodes.Stelem_R8 ||
		op == OpCodes.Stelem_I ||
		op == OpCodes.Stelem_Ref;

	private static bool RequiresAddressBase(OpCode op) =>
		op == OpCodes.Ldfld ||
		op == OpCodes.Ldflda ||
		op == OpCodes.Stfld ||
		op == OpCodes.Initobj ||
		IsIndirectLoad(op) ||
		IsIndirectStore(op);

	private static bool IsIntegerConstant(OpCode op) =>
		op == OpCodes.Ldc_I4_M1 ||
		(op.Value >= OpCodes.Ldc_I4_0.Value &&
		 op.Value <= OpCodes.Ldc_I4_8.Value) ||
		op == OpCodes.Ldc_I4_S ||
		op == OpCodes.Ldc_I4;

	private static M68kRegisterSet ClobbersFor(
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction,
		M68kCpuTarget cpu)
	{
		var op = instruction.OpCode;
		if (op == OpCodes.Initobj)
		{
			// Scalar/single-slot initialization falls through to the allocated
			// initobj emitter, which materializes zero in D0. Multiword aggregate
			// initialization has a separate lowering with its own scratch set.
			return M68kRegisterSet.From(M68kRegister.D0);
		}
		if (op == OpCodes.Localloc)
		{
			return M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1);
		}
		if ((op == OpCodes.Ldfld || op == OpCodes.Ldsfld ||
			 op == OpCodes.Stfld || op == OpCodes.Stsfld) &&
			module.ResolveFieldToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset) is { } field &&
			module.TryGetReferenceFreeStructLayout(
				field.Type,
				field.ModuleName,
				out var fieldLayout) &&
			fieldLayout.UsesAggregateTransport)
		{
			var result = M68kRegisterSet.From(M68kRegister.D0);
			return field.IsStatic
				? result.Add(M68kRegister.A1)
				: result;
		}
		if ((TryGetStoreLocalIndex(instruction, out var storedLocal) &&
			module.TryGetReferenceFreeStructLayout(
				method.Locals[storedLocal],
				method.ModuleName,
				out var localLayout) &&
			localLayout.UsesAggregateTransport) ||
			TryGetStoreArgumentIndex(instruction, out var storedArgument) &&
			module.TryGetReferenceFreeStructLayout(
				ArgumentType(method, storedArgument, module),
				method.ModuleName,
				out var argumentLayout) &&
			argumentLayout.UsesAggregateTransport)
		{
			return M68kRegisterSet.From(M68kRegister.D0);
		}
		if (op == OpCodes.Call || op == OpCodes.Callvirt ||
			op == OpCodes.Newobj)
		{
			var target = module.ResolveMethodToken(
				(int)instruction.Operand!,
				method,
				instruction.Offset);
			if (instruction.ConstrainedTypeToken is { } constrainedTypeToken &&
				target.Definition is { } declaration &&
				module.TryResolveConstrainedValueInterfaceImplementation(
					method, constrainedTypeToken, instruction.Offset, declaration,
					out var implementation))
			{
				// A closed value-type receiver calls its implementation directly.
				// Interface-dispatch scratch registers are not touched by that call;
				// use the concrete target's ABI (including external clobbers) instead.
				target = MethodReference.ForDefinition(implementation);
			}
			if (target.Definition is null &&
				target.ImportName == "intrinsic:runtime-nullable-integral-hash:32")
			{
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				target.ImportName?.StartsWith(
					"intrinsic:runtime-integral-equals:",
					StringComparison.Ordinal) == true)
			{
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				target.ImportName?.StartsWith(
					"intrinsic:runtime-integral-hash:",
					StringComparison.Ordinal) == true)
			{
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				target.ImportName?.StartsWith(
					"intrinsic:runtime-floating-hash:",
					StringComparison.Ordinal) == true)
			{
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				target.ImportName?.StartsWith(
					"intrinsic:runtime-floating-equals:",
					StringComparison.Ordinal) == true)
			{
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				target.ImportName?.StartsWith(
					"intrinsic:runtimehelpers-is-reference-or-contains-references:",
					StringComparison.Ordinal) == true)
			{
				return M68kRegisterSet.None;
			}
			if (target.ImportName is "intrinsic:runtime-divide-unsigned-word-packed" or "intrinsic:runtime-divide-unsigned-word-packed-or-max" or "intrinsic:runtime-multiply-unsigned-low-words")
				return M68kRegisterSet.None;
			if (target.ImportName == "intrinsic:runtime-object-memberwise-clone")
				return M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1, M68kRegister.D2, M68kRegister.A0, M68kRegister.A1, M68kRegister.A2);
			if (target.Definition is null &&
				target.ImportName is
					"intrinsic:aptr-bit-test-and-set8" or
					"intrinsic:aptr-bit-test-and-clear8" or
					"intrinsic:aptr-increment-word-zero" or "intrinsic:aptr-decrement-word-negative" or "intrinsic:aptr-increment-byte-zero" or "intrinsic:aptr-decrement-byte-negative" or "intrinsic:aptr-increment-long-zero" or "intrinsic:aptr-decrement-long-negative" or
				"intrinsic:aptr-read-uint8" or "intrinsic:aptr-read-uint16" or "intrinsic:aptr-read-uint32" or
					"intrinsic:aptr-or-uint32" or "intrinsic:aptr-and-uint32" or "intrinsic:aptr-write-uint8" or "intrinsic:aptr-write-uint16" or "intrinsic:aptr-write-uint32" or
					"intrinsic:aptr-raw" or
					"intrinsic:iff-handle-stream" or
					"intrinsic:iff-handle-set-stream" or
					"intrinsic:object-reference-equals" or "intrinsic:runtime-type-from-handle" or "intrinsic:runtime-type-not-equals" or "intrinsic:runtime-type-is-enum" or
					"intrinsic:runtime-enum-data" or "intrinsic:runtime-enum-low" or "intrinsic:runtime-enum-high" or
					"intrinsic:corelib-null-char-ref" or
					"intrinsic:string-char" or
					"intrinsic:string-length")
			{
				// These intrinsics lower to one effective-address operation or a
				// straight-line comparison.
				// Their explicit uses/definitions already describe every register
				// they touch, so caller-save clobbers would manufacture needless
				// live-range preservation around ordinary loads and stores.
				return M68kRegisterSet.None;
			}
			if (target.Definition is null &&
				(target.ImportName?.StartsWith(
					"intrinsic:nullable-",
					StringComparison.Ordinal) == true ||
				 target.ImportName is
					"intrinsic:aptr-is-null" or
					"intrinsic:aptr-is-not-null"))
			{
				return M68kRegisterSet.From(
					M68kRegister.D0,
					M68kRegister.D1);
			}
			if (target.Definition?.ExternalCall is { } externalCall)
			{
				var result = externalCall.Convention.PreservesInputRegisters
					? (target.Signature.ReturnType.IsVoid ? M68kRegisterSet.None :
						M68kRegisterSet.From(externalCall.Abi.ReturnRegister))
					: RegistersUsedByAbi(externalCall.Abi,
						target.Signature, includeVoidReturn: false);
				foreach (var register in externalCall.Convention.ClobberedRegisters ?? [])
				{
					result = result.Add(register);
				}
				if (!externalCall.Convention.PreservesInputRegisters)
					result = result.Add(externalCall.Convention.BaseRegister);
				if (externalCall.Convention.CacheRegister is { } cache)
				{
					result = result.Add(cache);
				}
				if (externalCall.Convention.ExceptionStatusRegister is { } status)
				{
					result = result.Add(status);
				}
				return result;
			}
			if (target.Definition?.ImportAbi is { } importAbi)
			{
				return RegistersUsedByAbi(importAbi, target.Signature);
			}
			var clobbers = M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1);
			if (target.ImportName is
				"intrinsic:string-equality" or
				"intrinsic:string-inequality")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName == "intrinsic:runtime-string-hash")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.A2);
			}
			if (target.ImportName == "intrinsic:string-concat-two")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A4)
					.Add(M68kRegister.A5);
			}
			if (target.ImportName == "intrinsic:string-substring")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.D4)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3)
					.Add(M68kRegister.A4);
			}
			if (target.ImportName == "intrinsic:string-copy-to-char-array")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.D4)
					.Add(M68kRegister.D5)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName == "intrinsic:string-copy-to-span-char")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName == "intrinsic:string-to-char-array")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.D4)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3)
					.Add(M68kRegister.A4);
			}
			if (target.ImportName is
				"intrinsic:string-starts-with-ordinal" or
				"intrinsic:string-ends-with-ordinal")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName is
				"intrinsic:string-contains-ordinal" or
				"intrinsic:string-index-of-ordinal")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.D4)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName is "intrinsic:corelib-memmove-char" or "intrinsic:corelib-memmove-uint32" or "intrinsic:corelib-memmove-bytes")
			{
				return clobbers.Add(M68kRegister.D2).Add(M68kRegister.D3)
					.Add(M68kRegister.A2).Add(M68kRegister.A3);
			}
			if (target.ImportName is "intrinsic:span-from-array-ctor:object" or "intrinsic:span-from-array-ctor:string")
				return clobbers.Add(M68kRegister.D3);
			if (target.ImportName == "intrinsic:initialized-data-span") return clobbers.Add(M68kRegister.D3);
			if (target.ImportName == "intrinsic:initialize-array") return clobbers.Add(M68kRegister.A2).Add(M68kRegister.D2).Add(M68kRegister.D3);
			if (target.ImportName == "intrinsic:corelib-fill-char")
			{
				return clobbers.Add(M68kRegister.D2);
			}
			if (target.ImportName?.StartsWith(
					"intrinsic:span-slice-",
					StringComparison.Ordinal) == true ||
				target.ImportName is "intrinsic:span-from-array-range:char" or "intrinsic:span-from-array-range:string" or "intrinsic:span-from-array-range:object" or "intrinsic:span-from-array-range-mutable:object" or "intrinsic:span-from-array-range-mutable:string" or "intrinsic:span-from-array-range-value:char" or "intrinsic:span-from-array-start:char" ||
				target.ImportName?.StartsWith(
					"intrinsic:readonly-span-slice-",
					StringComparison.Ordinal) == true)
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.A2);
			}
			if (IsMemoryCopyIntrinsic(target.ImportName))
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (IsMemoryIntrinsic(target.ImportName))
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.A2);
			}
			if (target.ImportName?.StartsWith(
					"intrinsic:span-copy-to:",
					StringComparison.Ordinal) == true ||
				target.ImportName?.StartsWith(
					"intrinsic:readonly-span-copy-to:",
					StringComparison.Ordinal) == true)
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.ImportName == "intrinsic:delegate-invoke")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.D3)
					.Add(M68kRegister.D4)
					.Add(M68kRegister.D5)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3)
					.Add(M68kRegister.A4);
			}
			if (target.ImportName == "intrinsic:delegate-combine")
			{
				return M68kRegisterSet.From(
					M68kRegister.D0,
					M68kRegister.D1,
					M68kRegister.D2,
					M68kRegister.D3,
					M68kRegister.D4,
					M68kRegister.A0,
					M68kRegister.A1,
					M68kRegister.A4,
					M68kRegister.A5);
			}
			if (target.ImportName == "intrinsic:delegate-remove")
			{
				return M68kRegisterSet.From(
					M68kRegister.D0,
					M68kRegister.D1,
					M68kRegister.D2,
					M68kRegister.D3,
					M68kRegister.D4,
					M68kRegister.D5,
					M68kRegister.D6,
					M68kRegister.D7,
					M68kRegister.A0,
					M68kRegister.A1,
					M68kRegister.A4,
					M68kRegister.A5);
			}
			if (target.ImportName is
				"intrinsic:delegate-equality" or
				"intrinsic:delegate-inequality")
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3)
					.Add(M68kRegister.A4)
					.Add(M68kRegister.A5);
			}
			if (target.Definition?.DeclaringTypeIsInterface == true)
			{
				return clobbers
					.Add(M68kRegister.D2)
					.Add(M68kRegister.A2)
					.Add(M68kRegister.A3);
			}
			if (target.Definition is { } definition &&
				RequiresVirtualDispatch(instruction, definition))
			{
				return clobbers.Add(M68kRegister.A2);
			}
			return clobbers;
		}
		if (op == OpCodes.Newarr)
		{
			return M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.D2,
				M68kRegister.A0,
				M68kRegister.A1);
		}
		if (op == OpCodes.Isinst || op == OpCodes.Castclass)
		{
			return M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1,
				M68kRegister.A2);
		}
		if (op == OpCodes.Unbox || op == OpCodes.Unbox_Any)
		{
			return M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1);
		}
		if (op == OpCodes.Ldvirtftn)
		{
			return M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.D2,
				M68kRegister.A0,
				M68kRegister.A1,
				M68kRegister.A2,
				M68kRegister.A3);
		}
		if (op == OpCodes.Mul_Ovf)
		{
			return cpu == M68kCpuTarget.M68000
				? M68kRegisterSet.From(M68kRegister.D2, M68kRegister.D3)
				: M68kRegisterSet.None;
		}
		if (op == OpCodes.Mul_Ovf_Un)
		{
			return cpu is M68kCpuTarget.M68040 or M68kCpuTarget.M68060
				? M68kRegisterSet.None : M68kRegisterSet.From(M68kRegister.D2);
		}
		if (op == OpCodes.Mul && cpu == M68kCpuTarget.M68000)
		{
			return M68kRegisterSet.From(M68kRegister.D2, M68kRegister.D3);
		}
		if (op == OpCodes.Div || op == OpCodes.Div_Un ||
			op == OpCodes.Rem || op == OpCodes.Rem_Un)
		{
			return cpu == M68kCpuTarget.M68000
				? M68kRegisterSet.From(
					M68kRegister.D2,
					M68kRegister.D3,
					M68kRegister.D4,
					M68kRegister.D5,
					M68kRegister.D6)
				: M68kRegisterSet.From(M68kRegister.D2);
		}
		if (op == OpCodes.Switch)
		{
			return M68kRegisterSet.From(M68kRegister.D0);
		}
		return M68kRegisterSet.None;
	}

	private static bool RequiresVirtualDispatch(
		CilInstruction instruction,
		CilMethod method) =>
		instruction.OpCode == OpCodes.Callvirt &&
		method.IsVirtual &&
		!method.IsFinal &&
		!method.DeclaringTypeIsSealed;

	private static bool IsIndirectLoad(OpCode op) =>
		op == OpCodes.Ldind_I1 ||
		op == OpCodes.Ldind_U1 ||
		op == OpCodes.Ldind_I2 ||
		op == OpCodes.Ldind_U2 ||
		op == OpCodes.Ldind_I4 ||
		op == OpCodes.Ldind_U4 ||
		op == OpCodes.Ldind_I ||
		op == OpCodes.Ldind_I8 ||
		op == OpCodes.Ldind_R4 ||
		op == OpCodes.Ldind_R8 ||
		op == OpCodes.Ldind_Ref ||
		op == OpCodes.Ldobj;

	private static bool IsIndirectStore(OpCode op) =>
		op == OpCodes.Stind_I1 ||
		op == OpCodes.Stind_I2 ||
		op == OpCodes.Stind_I4 ||
		op == OpCodes.Stind_I ||
		op == OpCodes.Stind_I8 ||
		op == OpCodes.Stind_R4 ||
		op == OpCodes.Stind_R8 ||
		op == OpCodes.Stind_Ref ||
		op == OpCodes.Stobj;

	private static M68kRegisterSet RegistersUsedByAbi(
		CilRegisterAbi abi,
		System.Reflection.Metadata.MethodSignature<CilType> signature,
		bool includeVoidReturn = true)
	{
		var result = includeVoidReturn || !signature.ReturnType.IsVoid
			? M68kRegisterSet.From(abi.ReturnRegister) : M68kRegisterSet.None;
		for (var index = 0; index < abi.ParameterRegisters.Count; index++)
		{
			var register = abi.ParameterRegisters[index];
			result = result.Add(register);
			if (index < signature.ParameterTypes.Length &&
				signature.ParameterTypes[index].IsSupportedScalar &&
				signature.ParameterTypes[index].Size == 8 &&
				register >= M68kRegister.D0 &&
				register < M68kRegister.D7)
			{
				result = result.Add(register + 1);
			}
		}
		return result;
	}

	private static M68kMachineMemoryEffect MemoryEffectFor(OpCode op)
	{
		if (IsIntegerConstant(op) || op == OpCodes.Ldc_I8 ||
			op == OpCodes.Ldnull ||
			op == OpCodes.Ldstr ||
			op.Name?.StartsWith("ldloc", StringComparison.Ordinal) == true ||
			op.Name?.StartsWith("ldarg", StringComparison.Ordinal) == true)
		{
			return M68kMachineMemoryEffect.None;
		}
		if (op == OpCodes.Call || op == OpCodes.Callvirt ||
			op == OpCodes.Newobj || op == OpCodes.Newarr)
		{
			return M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write;
		}
		if (op.Name?.StartsWith("st", StringComparison.Ordinal) == true ||
			op == OpCodes.Initobj)
		{
			return M68kMachineMemoryEffect.Write;
		}
		if (op.Name?.StartsWith("ld", StringComparison.Ordinal) == true)
		{
			return M68kMachineMemoryEffect.Read;
		}
		return M68kMachineMemoryEffect.None;
	}

	private static M68kMachineMemoryEffect MemoryEffectFor(
		M68kMachineOperation operation,
		OpCode op) =>
		operation switch
		{
			M68kMachineOperation.LocalLoad =>
				M68kMachineMemoryEffect.Read,
			M68kMachineOperation.ArgumentLoad =>
				M68kMachineMemoryEffect.Read,
			M68kMachineOperation.LocalStore =>
				M68kMachineMemoryEffect.Write,
			M68kMachineOperation.ArgumentStore =>
				M68kMachineMemoryEffect.Write,
			M68kMachineOperation.LocalAddress or
				M68kMachineOperation.ArgumentAddress =>
				M68kMachineMemoryEffect.None,
			_ => MemoryEffectFor(op)
		};

	private static bool IsConservativeSafepoint(OpCode op) =>
		op == OpCodes.Call || op == OpCodes.Callvirt ||
		op == OpCodes.Newobj || op == OpCodes.Newarr || op == OpCodes.Box;

	private static bool MayThrow(OpCode op) =>
		IsConservativeSafepoint(op) ||
		op == OpCodes.Add_Ovf || op == OpCodes.Conv_Ovf_I4_Un ||
		op == OpCodes.Mul_Ovf || op == OpCodes.Mul_Ovf_Un ||
		op == OpCodes.Throw || op == OpCodes.Castclass || op == OpCodes.Ldvirtftn ||
		op == OpCodes.Unbox || op == OpCodes.Unbox_Any ||
		op == OpCodes.Div || op == OpCodes.Div_Un ||
		op == OpCodes.Rem || op == OpCodes.Rem_Un ||
		op.Name?.Contains("elem", StringComparison.Ordinal) == true ||
		op.Name?.Contains("ind", StringComparison.Ordinal) == true ||
		op.Name?.Contains("fld", StringComparison.Ordinal) == true;

	private static bool IsComparison(OpCode op) =>
		op == OpCodes.Ceq ||
		op == OpCodes.Cgt ||
		op == OpCodes.Cgt_Un ||
		op == OpCodes.Clt ||
		op == OpCodes.Clt_Un;

	private static M68kCondition ComparisonCondition(OpCode op) =>
		op == OpCodes.Ceq
			? M68kCondition.Equal
			: op == OpCodes.Cgt
				? M68kCondition.GreaterThan
				: op == OpCodes.Cgt_Un
					? M68kCondition.Higher
					: op == OpCodes.Clt
						? M68kCondition.LessThan
						: M68kCondition.CarrySet;

	private static M68kCondition PredicateCondition(
		CilMethod method,
		CompilationModule module,
		CilInstruction instruction)
	{
		var target = module.ResolveMethodToken(
			(int)instruction.Operand!,
			method,
			instruction.Offset);
		return target.ImportName == "intrinsic:aptr-is-null"
			? M68kCondition.Equal
			: M68kCondition.NotEqual;
	}

	private static M68kCondition InvertCondition(M68kCondition condition) =>
		(M68kCondition)((int)condition ^ 1);

	private static bool EndsBlock(OpCode op) =>
		op.FlowControl is
			FlowControl.Branch or
			FlowControl.Cond_Branch or
			FlowControl.Return or
			FlowControl.Throw ||
		op == OpCodes.Switch ||
		op == OpCodes.Endfinally;

	private static bool TryGetLoadLocalIndex(
		CilInstruction instruction,
		out int index)
	{
		var op = instruction.OpCode;
		if (op.Value >= OpCodes.Ldloc_0.Value &&
			op.Value <= OpCodes.Ldloc_3.Value)
		{
			index = op.Value - OpCodes.Ldloc_0.Value;
			return true;
		}
		if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = 0;
		return false;
	}

	private static bool TryGetStoreLocalIndex(
		CilInstruction instruction,
		out int index)
	{
		var op = instruction.OpCode;
		if (op.Value >= OpCodes.Stloc_0.Value &&
			op.Value <= OpCodes.Stloc_3.Value)
		{
			index = op.Value - OpCodes.Stloc_0.Value;
			return true;
		}
		if (op == OpCodes.Stloc || op == OpCodes.Stloc_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = 0;
		return false;
	}

	private static bool TryGetLoadLocalAddressIndex(
		CilInstruction instruction,
		out int index)
	{
		if (instruction.OpCode == OpCodes.Ldloca ||
			instruction.OpCode == OpCodes.Ldloca_S)
		{
			index = Convert.ToInt32(instruction.Operand);
			return true;
		}
		index = 0;
		return false;
	}
}
