/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer : IM68kOptimizerPass
{
	private static readonly ConstantSynthesisTransform[] M68020ConstantSynthesisTransforms =
	[
		// MC68020 instruction-cache timings: MOVEQ is added separately (2 cycles),
		// SWAP costs 2 cycles, and immediate-count ROR costs 8 cycles.
		new(ConstantSynthesisOperation.Swap, 0, CacheCycles: 2),
		new(ConstantSynthesisOperation.RotateRight, 1, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 2, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 3, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 4, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 5, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 6, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 7, CacheCycles: 8),
		new(ConstantSynthesisOperation.RotateRight, 8, CacheCycles: 8)
	];

	private readonly M68kAssembler _assembler;
	private readonly M68kAssemblyBuffer _buffer;
	private readonly M68kCpuTarget _cpu;
	private readonly M68kClrPolicy _clrPolicy;
	private readonly IReadOnlyList<M68kLoopLayout> _sizeFirstLoops;
	private readonly int _rewriteBudget;
	private readonly HashSet<string> _referencedLabelNames;
	private readonly HashSet<string> _unrelocatableLabelNames;
	private HashSet<int>? _referencedLabelOffsets;
	private HashSet<int>? _unrelocatableLabelOffsets;
	private HashSet<int>? _labelOffsets;
	private IReadOnlySet<int>? _addressFixupOffsets;
	private AddressEntryBoundaryIndex? _addressEntryBoundaryIndex;
	private int[]? _foldBoundaryLabelOffsets;
	private int[]? _controlFlowMethodEnds;
	private Dictionary<int, BranchFixup>? _roundBranches;

	private readonly record struct TerminalBlockLookup(
		int[] MethodEndOffsets,
		int[] LabelOffsets,
		int[] BranchOffsets,
		int[] AddressOffsets,
		int[] PcRelativeOffsets);

	public M68kPeepholeOptimizer(
		M68kAssembler assembler,
		M68kAssemblyBuffer buffer,
		M68kCpuTarget cpu,
		M68kClrPolicy clrPolicy,
		IReadOnlyList<M68kLoopLayout> sizeFirstLoops,
		int rewriteBudget = int.MaxValue)
	{
		_assembler = assembler;
		_buffer = buffer;
		_cpu = cpu;
		_clrPolicy = clrPolicy;
		_sizeFirstLoops = sizeFirstLoops;
		_rewriteBudget = rewriteBudget;
		_referencedLabelNames = new(StringComparer.Ordinal);
		_unrelocatableLabelNames = new(StringComparer.Ordinal);
		foreach (var branch in buffer.Branches)
		{
			_referencedLabelNames.Add(branch.Target);
			_unrelocatableLabelNames.Add(branch.Target);
		}
		foreach (var address in buffer.Addresses)
		{
			if (!address.External)
			{
				_referencedLabelNames.Add(address.Target);
			}
			_unrelocatableLabelNames.Add(address.Target);
		}
		foreach (var reference in buffer.PcRelative)
		{
			_referencedLabelNames.Add(reference.Target);
			_unrelocatableLabelNames.Add(reference.Target);
		}
	}

	public bool Changed { get; private set; }
	public int RewriteCount { get; private set; }

	public void Run() => RunCore(null);

	internal void RunAfterConditionCodes(
		M68kAssembler assembler,
		M68kInstructionDataflow finalAnalysis)
	{
		if (!ReferenceEquals(assembler, _assembler))
		{
			throw new ArgumentException("Analysis handoff requires the same assembler.", nameof(assembler));
		}
		RunCore(finalAnalysis);
	}

	private void RunCore(M68kInstructionDataflow? initialAnalysis)
	{
		using var profile = M68kOptimizationProfiler.Measure("post-emission.peephole");
		Changed = false;
		RewriteCount = 0;
		var rewrites = 0;
		var budgetRewrites = 0;
		var savedCopiesPending = _rewriteBudget != int.MaxValue;
		var leafUpdatesPending = true;
		var wordComparisonsPending = true;
		var memoryChecksPending = true;
		var additionChecksPending = true;
		// Reuse within this invocation, without retaining whole-image storage
		// across the smaller method scopes handled by the same pass instance.
		var referencedOffsetStorage = new HashSet<int>();
		var unrelocatableOffsetStorage = new HashSet<int>();
		var labelOffsetStorage = new HashSet<int>();
		bool changed;
		do
		{
			var appliedRewrites = 0;
			var foldedNewChecks = false;
			M68kOptimizationProfiler.Count("peephole.analysis-rounds");
			_assembler.BeginInstructionAnalysisRoundWithInitialInstructions(initialAnalysis?.Instructions);
			try
			{
				_addressEntryBoundaryIndex = null;
				_foldBoundaryLabelOffsets = null;
				_controlFlowMethodEnds = null;
				_generatedSizeIntervals = null;
				_roundBranches = null;
				_referencedLabelOffsets = ReferencedLabelOffsets(storage: referencedOffsetStorage);
				_unrelocatableLabelOffsets = ReferencedLabelOffsets(
					includeExternalAddresses: true, storage: unrelocatableOffsetStorage);
				_labelOffsets = CurrentLabelOffsets(labelOffsetStorage);
				_addressFixupOffsets = _assembler.AddressFixupOffsets;
				var dataflow = initialAnalysis ??
					M68kInstructionDataflow.Analyze(_assembler, _addressFixupOffsets, "dataflow.caller.peephole");
				// A successful rewrite always starts a fresh analysis next round.
				initialAnalysis = null;
				if (savedCopiesPending)
				{
					savedCopiesPending = false;
					var code = dataflow.Instructions;
					for (int i = 0; i + 2 < code.Count; i++)
						if (TryFoldSavedMaskOperand(code, i, dataflow) || TryBypassAddressTemporary(code, i, dataflow))
						{
							appliedRewrites = 1;
							foldedNewChecks = true;
							break;
						}
				}
				if (appliedRewrites == 0 && leafUpdatesPending)
				{
					leafUpdatesPending = false;
					appliedRewrites = FoldLeafRegisterUpdates(dataflow);
					foldedNewChecks = appliedRewrites != 0;
				}
				if (appliedRewrites == 0 && wordComparisonsPending)
				{
					wordComparisonsPending = false;
					appliedRewrites = FoldWordMemoryComparisons(dataflow);
					foldedNewChecks = appliedRewrites != 0;
				}
				if (appliedRewrites == 0 && additionChecksPending)
				{
					additionChecksPending = false;
					appliedRewrites = FoldUnsignedAdditionChecks(dataflow);
					foldedNewChecks = appliedRewrites != 0;
				}
				if (appliedRewrites == 0 && memoryChecksPending)
				{
					memoryChecksPending = false;
					appliedRewrites = FoldMemoryChecks(dataflow);
				}
				var foldedTransfer = appliedRewrites == 0 && (TryFoldMemoryPointerAdvance(dataflow) ||
					TryFoldPostincrementCopy(dataflow) ||
					(_rewriteBudget == int.MaxValue &&
						(TryGroupLoadedLongMemoryCopy(dataflow) ||
						 TryGroupContiguousLongMemoryPush(dataflow))));
				if (!foldedTransfer && appliedRewrites == 0 && _rewriteBudget == int.MaxValue)
				{
					appliedRewrites = ApplyIndependentLocalBatch(
						dataflow.Instructions);
					if (appliedRewrites == 0)
					{
						appliedRewrites = ApplyMemoryCopyBatch(dataflow);
					}
				}
				changed = foldedTransfer || appliedRewrites != 0 ||
					(!_assembler.HasAnalysisScope &&
						(TryInlineBareReturnBranches() ||
						 TryBypassEmptySwitchEdges() ||
						 TryFoldTailReturn() ||
						 TryLayoutColdTerminalBranch() ||
						 TryRemoveBranchToNextLabel())) ||
				TryFoldBooleanComparisonInversion(dataflow) ||
				TryThreadConstantBooleanEdge(dataflow) ||
				TryPromoteBranchStackSpillToD0() ||
				TryRemoveAliasedRuntimeFrameClear() ||
				TryRemoveRedundantRuntimeFrameClear() ||
				TryRemoveDeadStackStoreBeforeClear(dataflow) ||
				TryHoistZeroMoveAcrossStackClears(dataflow) ||
				TryReuseZeroRegisterForStackStores(dataflow) ||
				TryRemoveExactSameRegisterFrameReload() ||
				// Disabled: this local rewrite corrupts Console.Read/ReadLine state
				// across shared terminal blocks on every supported CPU.
				// TryBypassTerminalStackReloadOnFallthrough(dataflow) ||
				TryCleanupFrameMemoryTransfers(dataflow) ||
				TryReuseFrameLoad(dataflow) ||
				TryForwardStackStoreReload(dataflow) ||
				TryFoldStackOperand(dataflow) ||
				TryReplaceZeroAddressMove() ||
				TryFoldZeroMoveQuickToAddress(dataflow) ||
				TryFoldSmallAbsoluteAddressLoad(dataflow) ||
				TryOptimizeSmallAddressImmediate(dataflow) ||
				TryFoldLiteralAddressOffset(dataflow) ||
				TryFoldConstantAddressDisplacement(dataflow) ||
				TryNarrowAddressArithmeticImmediate() ||
				TryRemoveDeadLongImmediateBeforeOverwrite(dataflow) ||
				TryForwardLongImmediateIntoStackPush(dataflow) ||
				TryFoldLongImmediateIntoSingleUse(dataflow) ||
				TryReplaceStackImmediateWithPea(dataflow) ||
				TryReplaceLeaStackPushWithPea(dataflow) ||
				TryForwardByteCopyIntoEor(dataflow) ||
				TryUseByteDestinationImmediateMoveQuick(dataflow) ||
				TryUseByteImmediateMoveQuick(dataflow) ||
				TryOptimizeDataRegisterImmediate(dataflow) ||
				TrySynthesizeSizeFirstDataRegisterConstant(dataflow) ||
				TryUseDestructiveQuickImmediate(dataflow) ||
				TryFuseRangePredicates(dataflow) ||
				TryReplaceCompareZeroWithTest() ||
				TryUseRegisterCompareForSmallImmediate(dataflow) ||
				TryDistributeMoveQuickAcrossConditionalBranch(dataflow) ||
				TryReplaceAddressNullCheckWithTest(dataflow) ||
				TryCarryNativeRowAddress(dataflow) ||
				TryFoldScaledFieldOffset(dataflow) ||
				TryFoldConditionalCountdown(dataflow) ||
				TryReuseAffineOffset(dataflow) ||
				TryFoldCountedLoop(dataflow) ||
				TryFoldRegisterTransfers(dataflow) ||
				TryFoldWordCountdown(dataflow) ||
				TryFoldNativeRamUpdates(dataflow) ||
				TryFoldNativeRamStoreRun(dataflow) ||
				TryFoldNativeRamStoreIncrement(dataflow) ||
				TryDropWordMultiplyMasks(dataflow) ||
				TryRemoveQuickArithmeticTest(dataflow) ||
				TryRemoveRedundantTest() ||
				TryRemoveRedundantAndTest() ||
				TryRemoveRedundantKnownMoveQuick(dataflow) ||
				TryRemoveRedundantZeroBeforeByteDefinition(dataflow) ||
				TryRemoveDeadMoveQuick(dataflow) ||
				TryRemoveDeadTest(dataflow) ||
				TryRemoveDiscardedStackPush(dataflow) ||
				TryRewriteByteStackPreservation(dataflow) ||
				TryMaterializeZeroExtendedByteCopy(dataflow) ||
				TryRemoveByteMasksBeforeNormalizedAdd() ||
				TryRemoveDeadByteNormalizationBeforeFrameStore(dataflow) ||
				TryFoldNormalizedWordRotateAdd(dataflow) ||
				TryRemoveRedundantZeroBeforeWordMaskStore(dataflow) ||
				TryRetargetZeroExtendedWordLoad(dataflow) ||
				TryMaterializeZeroExtendedWordCopy(dataflow) ||
				TryMaterializeZeroExtendedPartialLoad(dataflow) ||
				TryFoldByteAddIntoFrameStore(dataflow) ||
				TryRemoveSelfMove(dataflow) ||
				TryRemoveDeadAddressRegisterCopyBeforeBranch(dataflow) ||
				TryRemoveRepeatedLea() ||
				TryFoldZeroDisplacementLeaToDataMove(dataflow) ||
				TryFoldLeaToAddressRegisterMove(dataflow) ||
				TryRemoveRedundantAddressRegisterReload(dataflow) ||
				TryFoldBaseIndexMemoryAccess(dataflow) ||
				TryForwardAddressRegisterBase(dataflow) ||
				TryForwardAddressToDataCopyChain(dataflow) ||
				TryForwardDataRegisterCopyChain(dataflow) ||
				TryRemoveCrossBankRoundTrip(dataflow) ||
				TryRemoveDataRegisterRoundTrip(dataflow) ||
				TryFoldDataRegisterCopyUpdate(dataflow) ||
				TryFoldDataRegisterExchange(dataflow) ||
				TryRemoveAddressRegisterRoundTrip(dataflow) ||
				TryFoldAddressToDataRegisterMove(dataflow) ||
				TryForwardAddressRegisterMoveIntoCompare(dataflow) ||
				TryForwardMemoryLoadToAddressPair(dataflow) ||
				TryFoldAddressRegisterMemoryTransfer(dataflow) ||
				TryFoldDataToAddressRegisterMove(dataflow) ||
				TryForwardMoveQuickThroughDataMove(dataflow) ||
				TryFoldMoveQuickIntoQuickArithmetic(dataflow) ||
				TryFuseOwnedMemoryReadModifyWrite(dataflow) ||
				TryForwardLongImmediateThroughRegisterMove(dataflow) ||
				TryForwardRegisterCopyToMemory(dataflow) ||
				(_rewriteBudget != int.MaxValue &&
					TryFoldMemoryCopyThroughDeadDataRegister(dataflow)) ||
				TryRemoveCallToRtsLeaf() ||
				TryFoldLeafMemoryReadCall() ||
				TryFoldLeafMemoryReadCallWithLateAddress() ||
				TryFoldLeafMemoryWriteCall(dataflow) ||
				TryFoldLeafMemoryWriteCallWithLateAddress(dataflow) ||
				TryFoldConstantDirectAddressRead(dataflow) ||
				TryFoldConstantAddressRead(dataflow) ||
				TryForwardMemoryLoadToFinalDataRegister(dataflow) ||
				TryForwardMemoryLoadIntoArithmetic(dataflow) ||
				TryForwardMemoryLoadThroughStackToAddressRegister() ||
				TryFoldShiftPairs(dataflow) ||
				TryUseSwapClearForLongShiftBySixteen(dataflow) ||
				TryCompactCanonicalBooleanMaterialization(dataflow) ||
				TryFoldCarryAndSelect(dataflow) ||
				// Keep the comparison available for multiword carry/borrow idioms.
				TryReuseComparisonFlags(dataflow) ||
				TryFoldZeroExtendedWordAdd(dataflow) ||
				TryNarrowAddition(dataflow) ||
				TryNarrowCompareAddressImmediate() ||
				TryNarrowZeroExtendedRegisterAnd(dataflow) ||
				TryFoldWordConstantRegisterUse(dataflow) ||
				TryRemoveRepeatedMaskAcrossUntouchedRegister(dataflow) ||
				TryCombineBitUpdate(dataflow) ||
				TryUseSingleBitLogicalImmediate(dataflow) ||
				TryNarrowDeadMaskTest(dataflow) ||
				TryFoldDeadWordOperands(dataflow) ||
				TryUseMoveQuickAndMask(dataflow) ||
				TryNarrowLogicalImmediate(dataflow) ||
				TryFoldInitialStackStore(dataflow) ||
				TryGroupOrderedDataRegisterPushes(dataflow) ||
				TryCanonicalizeAddressAdjustments(dataflow) ||
				TryRewriteStackPreservation(dataflow) ||
				TryRemoveRedundantStackShuffle(dataflow) ||
				TryRemoveRedundantStackArgumentShuffle() ||
				TryRemoveZeroExtendedByteRegisterStackRoundTrip() ||
				TryRemoveByteRegisterStackRoundTrip() ||
				TryRemoveByteMaskAndTestBeforeFrameStore() ||
				TryRemoveTerminalWordStoreNormalization(dataflow) ||
				TryReplaceClearStackRoundTrip() ||
				TryReplaceZeroStackPush(dataflow) ||
				TryReplaceZeroRegisterRoundTrip() ||
				TryForwardImmediateStackTemporary() ||
				TryReplaceAddressStackRoundTrip() ||
				TryRemoveStackDuplicateRoundTrip(dataflow) ||
				TryForwardRegisterStackStore() ||
				TryForwardStackLoadToRegister(dataflow) ||
				TryReplaceMemoryStackTransferWithRegister(dataflow) ||
				TryRemoveRegisterStackRoundTrip(dataflow) ||
				TryReplaceCompareRegisterZeroWithTest(dataflow) ||
				TryFoldCopyMoveQuickCompare(dataflow) ||
				TryFoldMoveQuickIntoCompareImmediate(dataflow) ||
				TryRemoveRedundantRegisterSpill(dataflow) ||
				TryRemoveUnusedRegisterStackPreservation() ||
				TryFoldAdjacentStackReleases() ||
					TryCanonicalizeZeroDisplacementEffectiveAddress(dataflow);
				if (!changed)
				{
					changed = TryCleanupApplicationArithmetic(dataflow) ||
						TryRemoveGeneratedTransport(dataflow) ||
						TryCompactGeneratedMemory(dataflow) ||
						TryDeferGeneratedNormalization(dataflow) ||
						TryRemoveDeadInstruction(dataflow) ||
						TryRotateIndexLoop(dataflow) ||
						// Keep the full index expression until stream and loop
						// recognition have exhausted their opportunities.
						TryFoldIndexExpressions(dataflow) ||
						TryFoldAllocatedOperands(dataflow) ||
						TryForwardFieldResult(dataflow) ||
						TryFoldLateRegisterUses(dataflow) ||
						TryNarrowLogicalImmediate(dataflow, useRanges: true) ||
						TryDoubleInsteadOfShift(dataflow) ||
						TryTestAddressForZero(dataflow);
				}
			}
			finally
			{
				_referencedLabelOffsets = null;
				_unrelocatableLabelOffsets = null;
				_labelOffsets = null;
				_addressFixupOffsets = null;
				_addressEntryBoundaryIndex = null;
				_foldBoundaryLabelOffsets = null;
				_controlFlowMethodEnds = null;
				_roundBranches = null;
				_assembler.EndInstructionAnalysisRound();
			}
			Changed |= changed;
			if (changed)
			{
				var completedRewrites = Math.Max(1, appliedRewrites);
				rewrites += completedRewrites;
				// The additional batches each run once outside this budget.
				if (!foldedNewChecks) budgetRewrites += completedRewrites;
				if (budgetRewrites >= _rewriteBudget)
				{
					break;
				}
			}
		}
		while (changed);
		RewriteCount = rewrites;
		M68kOptimizationProfiler.Count("peephole.rewrites", rewrites);
	}

	private int ApplyIndependentLocalBatch(
		IReadOnlyList<M68kEmittedInstruction> instructions)
	{
		var candidates = new List<(M68kEmittedInstruction Instruction, byte Kind)>();
		foreach (var instruction in instructions)
		{
			if ((instruction.Opcode & 0xF1FF) == 0x207C &&
				instruction.Length == 6 &&
				instruction.ExtensionLong == 0 &&
				!HasAddressFixupAt(instruction.Offset + 2))
			{
				candidates.Add((instruction, 1));
				continue;
			}

			var compareFamily = instruction.Opcode & 0xFFF8;
			if (compareFamily == 0x0C80 && instruction.Length == 6 &&
				instruction.ExtensionLong == 0 &&
				!HasAddressFixupAt(instruction.Offset + 2))
			{
				candidates.Add((instruction, 2));
			}
			else if (compareFamily is 0x0C40 or 0x0C00 &&
				instruction.Length == 4 && instruction.ExtensionWord == 0)
			{
				candidates.Add((instruction, 3));
				continue;
			}

			if (!instruction.IsDecoded ||
				instruction.Length < 4 ||
				HasInternalLabel(instruction))
			{
				continue;
			}
			var sizeCode = (instruction.Opcode >> 12) & 0x0F;
			if (sizeCode is 1 or 2 or 3)
			{
				if (((instruction.Opcode >> 3) & 7) == 5 &&
					_buffer.ReadWord(instruction.Offset + 2) == 0)
				{
					candidates.Add((instruction, 4));
				}
				else if (((instruction.Opcode >> 6) & 7) == 5 &&
					_buffer.ReadWord(
						instruction.Offset + instruction.Length - 2) == 0)
				{
					candidates.Add((instruction, 5));
				}
			}
			else if (((instruction.Opcode >> 3) & 7) == 5 &&
				_buffer.ReadWord(
					instruction.Offset + instruction.Length - 2) == 0)
			{
				candidates.Add((instruction, 6));
			}
		}

		var removals = new List<(int Offset, int Count)>(candidates.Count);
		for (var index = candidates.Count - 1; index >= 0; index--)
		{
			var (instruction, kind) = candidates[index];
			if (kind == 1)
			{
				var addressRegister = (instruction.Opcode >> 9) & 7;
				_buffer.WriteWord(instruction.Offset,
					0x91C8 | (addressRegister << 9) | addressRegister);
				removals.Add((instruction.Offset + 2, 4));
				continue;
			}
			if (kind <= 3)
			{
				var testBase = kind == 2 ? 0x4A80 :
					(instruction.Opcode & 0x0040) != 0 ? 0x4A40 : 0x4A00;
				_buffer.WriteWord(instruction.Offset,
					(ushort)(testBase | (instruction.Opcode & 7)));
				removals.Add((instruction.Offset + 2, kind == 2 ? 4 : 2));
				continue;
			}

			var source = kind is 4 or 6;
			_buffer.WriteWord(
				instruction.Offset,
				source
					? (ushort)((instruction.Opcode & 0xFFC7) | 0x0010)
					: (ushort)((instruction.Opcode & 0xFE3F) | 0x0080));
			removals.Add((
				source
					? instruction.Offset + (kind == 4 ? 2 : instruction.Length - 2)
					: instruction.Offset + instruction.Length - 2,
				2));
		}
		_buffer.RemoveByteRanges(removals);
		return candidates.Count;
	}

	private bool RomCopyThroughMarkers(M68kEmittedInstruction load, M68kEmittedInstruction store) =>
		_assembler.GeneratedCodeSizeOptions is { OptimizeRomRegisterTransfers: true, SizeFirstCosts: true } &&
		load.IsDecoded && store.IsDecoded && load.Offset + load.Length == store.Offset &&
		!HasInternalLabel(load) && !HasInternalLabel(store) &&
		!HasAddressFixup(load) && !HasAddressFixup(store) &&
		!_assembler.TryGetInstructionEffects(load.Offset, out _) &&
		!_assembler.TryGetInstructionEffects(store.Offset, out _) &&
		CanFoldAcrossUnreferencedIlLabels(load.Offset, store.Offset + store.Length);

	private int ApplyMemoryCopyBatch(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		var candidates = new List<(M68kEmittedInstruction Load,
			M68kEmittedInstruction Store)>();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var store = instructions[index + 1];
			var sizeCode = (load.Opcode >> 12) & 0x0F;
			var destinationMode = (store.Opcode >> 6) & 7;
			if (sizeCode is not (1 or 2 or 3) ||
				((store.Opcode >> 12) & 0x0F) != sizeCode ||
				((load.Opcode >> 6) & 7) != 0 ||
				((store.Opcode >> 3) & 7) != 0 ||
				((load.Opcode >> 9) & 7) != (store.Opcode & 7) ||
				destinationMode == 6 ||
				!IsReadableMemoryEffectiveAddress(load.Opcode & 0x003F) ||
				!IsWritableMemoryEffectiveAddress(
					(((store.Opcode >> 6) & 7) << 3) |
					((store.Opcode >> 9) & 7)) ||
				HasLabelAt(store.Offset) && !RomCopyThroughMarkers(load, store) ||
				!dataflow.TryGetFacts(store.Offset, out var facts))
			{
				continue;
			}
			var temporary = (load.Opcode >> 9) & 7;
			if ((facts.LiveDataAfter & (1 << temporary)) == 0)
			{
				candidates.Add((load, store));
			}
		}

		foreach (var candidate in candidates)
		{
			if (HasLabelAt(candidate.Store.Offset))
				MoveLabelsToOffset(candidate.Store.Offset, candidate.Store.Offset + 2, candidate.Load.Offset);
			_buffer.WriteWord(candidate.Load.Offset, (ushort)(
				(candidate.Store.Opcode & 0xFFC0) |
				(candidate.Load.Opcode & 0x003F)));
		}
		_buffer.RemoveByteRanges(candidates
			.Select(static candidate => (candidate.Store.Offset, 2))
			.ToArray());
		return candidates.Count;

		static bool IsReadableMemoryEffectiveAddress(int effectiveAddress)
		{
			var mode = (effectiveAddress >> 3) & 7;
			var register = effectiveAddress & 7;
			return mode is >= 2 and <= 6 || mode == 7 && register <= 3;
		}

		static bool IsWritableMemoryEffectiveAddress(int effectiveAddress)
		{
			var mode = (effectiveAddress >> 3) & 7;
			var register = effectiveAddress & 7;
			return mode is >= 2 and <= 6 || mode == 7 && register <= 1;
		}
	}

	internal void RunLayoutCleanup()
	{
		using var profile = M68kOptimizationProfiler.Measure("post-emission.layout-cleanup");
		Changed = false;
		RewriteCount = 0;
		var referencedOffsetStorage = new HashSet<int>();
		var unrelocatableOffsetStorage = new HashSet<int>();
		var labelOffsetStorage = new HashSet<int>();
		bool changed;
		do
		{
			_assembler.BeginInstructionAnalysisRound();
			try
			{
				_addressEntryBoundaryIndex = null;
				_foldBoundaryLabelOffsets = null;
				_controlFlowMethodEnds = null;
				_roundBranches = null;
				_referencedLabelOffsets = ReferencedLabelOffsets(storage: referencedOffsetStorage);
				_unrelocatableLabelOffsets = ReferencedLabelOffsets(
					includeExternalAddresses: true, storage: unrelocatableOffsetStorage);
				_labelOffsets = CurrentLabelOffsets(labelOffsetStorage);
				_addressFixupOffsets = _assembler.AddressFixupOffsets;
				changed = TryInlineBareReturnBranches() ||
					TryBypassEmptySwitchEdges() ||
					TryFoldTailReturn() ||
					TryLayoutColdTerminalBranch() ||
					TryRemoveBranchToNextLabel();
			}
			finally
			{
				_referencedLabelOffsets = null;
				_unrelocatableLabelOffsets = null;
				_labelOffsets = null;
				_addressFixupOffsets = null;
				_addressEntryBoundaryIndex = null;
				_foldBoundaryLabelOffsets = null;
				_controlFlowMethodEnds = null;
				_roundBranches = null;
				_assembler.EndInstructionAnalysisRound();
			}
			Changed |= changed;
			if (changed)
			{
				RewriteCount++;
			}
		}
		while (changed);
	}

	private bool TryCompactCanonicalBooleanMaterialization(
		M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var set = instructions[index];
			if ((set.Opcode & 0xF0F8) != 0x50C0) continue;
			int register = set.Opcode & 7, last = index + 1;
			if (!ReadSampleExtension(instructions, ref last, instructions.Count, 1, register) ||
				last >= instructions.Count || instructions[last].Opcode != (0x4480 | register) ||
				!CanFoldRegisterRange(instructions, index, last) ||
				!dataflow.TryGetFacts(instructions[last].Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None) continue;

			// Scc writes only the low byte. If the other bytes are clear,
			// NEG.B turns $00/$FF into a full-width zero or one.
			var incoming = dataflow.GetDataValueBefore(set.Offset, register);
			int end = instructions[last].Offset + 2;
			if ((incoming.KnownZeroMask & 0xFFFF_FF00u) != 0xFFFF_FF00u ||
				RisksLoopPadding(end, end - set.Offset - 4)) continue;
			return ReplaceRegisterSequence(set.Offset, end, [set.Opcode, 0x4400 | register], null);
		}

		return false;
	}

	private bool TryUseSwapClearForLongShiftBySixteen(
		M68kInstructionDataflow dataflow)
	{
		if (_cpu != M68kCpuTarget.M68000)
		{
			return false;
		}

		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if ((first.Opcode & 0xFFF8) is not (0xE188 or 0xE088) ||
				second.Opcode != first.Opcode ||
				first.Length != 2 ||
				second.Length != 2 ||
				HasLabelAt(second.Offset) ||
				!dataflow.TryGetFacts(second.Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var register = first.Opcode & 7;
			// Left shift: swap, then clear the low word. Logical right shift:
			// clear the low word first, then swap the original high word down.
			bool left = (first.Opcode & 0x0100) != 0;
			_buffer.WriteWord(first.Offset, (ushort)((left ? 0x4840 : 0x4240) | register));
			_buffer.WriteWord(second.Offset, (ushort)((left ? 0x4240 : 0x4840) | register));
			return true;
		}

		return false;
	}

	private bool TryGroupOrderedDataRegisterPushes(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var start = 0; start + 1 < instructions.Count; start++)
		{
			var first = instructions[start];
			if (!TryGetLongRegisterPush(first, out var firstRegister))
			{
				continue;
			}

			var registers = new List<int> { firstRegister };
			var end = start + 1;
			while (end < instructions.Count && registers.Count < 16)
			{
				var push = instructions[end];
				if (!TryGetLongRegisterPush(push, out var register) ||
					register >= registers[^1] ||
					HasLabelAt(push.Offset))
				{
					break;
				}
				registers.Add(register);
				end++;
			}

			// A pair of register pushes has the same size and costs fewer
			// modeled cycles on the 68020.
			if (registers.Count < 2 || _cpu == M68kCpuTarget.M68020 && registers.Count == 2)
			{
				continue;
			}
			var last = instructions[start + registers.Count - 1];
			if (!dataflow.TryGetFacts(last.Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			ushort mask = 0;
			foreach (var register in registers)
			{
				mask |= (ushort)(1 << (15 - register));
			}
			_buffer.WriteWord(first.Offset, 0x48E7); // MOVEM.L Dregisters,-(A7)
			_buffer.WriteWord(first.Offset + 2, mask);
			_buffer.RemoveBytes(
				first.Offset + 4,
				(registers.Count * 2) - 4);
			return true;
		}

		return false;

		static bool TryGetLongRegisterPush(
			M68kEmittedInstruction instruction,
			out int register)
		{
			if (instruction.Length == 2 &&
				(instruction.Opcode & 0xFFF8) is var family &&
				family is 0x2F00 or 0x2F08 &&
				// Predecrement MOVEM stores a decremented A7 on 68020 and later.
				instruction.Opcode != 0x2F0F)
			{
				register = (family == 0x2F08 ? 8 : 0) | (instruction.Opcode & 7);
				return true;
			}
			register = 0;
			return false;
		}
	}

	private bool TryCanonicalizeZeroDisplacementEffectiveAddress(M68kInstructionDataflow flow)
	{
		var code = _assembler.GetInstructionStream();
		for (int i = 0; i < code.Count; i++)
		{
			var instruction = code[i];
			if (!instruction.IsDecoded ||
				instruction.Length < 4 ||
				HasInternalLabel(instruction))
			{
				continue;
			}

			var opcode = instruction.Opcode;
			var sizeCode = (opcode >> 12) & 0x0F;
			if (sizeCode is 1 or 2 or 3)
			{
				// MOVE encodes its source and destination effective addresses in
				// different bit fields. Source extensions precede destination
				// extensions, so canonicalize one operand per optimizer iteration.
				if (((opcode >> 3) & 7) == 5 &&
					_buffer.ReadWord(instruction.Offset + 2) == 0)
				{
					if (i > 0 && TryFoldZeroOffsetLong(code, i - 1, flow)) return true;
					_buffer.WriteWord(
						instruction.Offset,
						(ushort)((opcode & 0xFFC7) | 0x0010)); // 0(An) -> (An)
					_buffer.RemoveBytes(instruction.Offset + 2, 2);
					return true;
				}

				if (((opcode >> 6) & 7) == 5 &&
					_buffer.ReadWord(instruction.Offset + instruction.Length - 2) == 0)
				{
					_buffer.WriteWord(
						instruction.Offset,
						(ushort)((opcode & 0xFE3F) | 0x0080)); // 0(An) -> (An)
					_buffer.RemoveBytes(instruction.Offset + instruction.Length - 2, 2);
					return true;
				}

				continue;
			}

			// For every other decoded instruction the effective-address field is
			// the low six opcode bits. Any opcode-specific extension words precede
			// the effective-address extension, making its displacement the final
			// word of the instruction.
			if (((opcode >> 3) & 7) != 5 ||
				_buffer.ReadWord(instruction.Offset + instruction.Length - 2) != 0)
			{
				continue;
			}

			_buffer.WriteWord(
				instruction.Offset,
				(ushort)((opcode & 0xFFC7) | 0x0010)); // 0(An) -> (An)
			_buffer.RemoveBytes(instruction.Offset + instruction.Length - 2, 2);
			return true;
		}

		return false;
	}

	private bool TrySynthesizeSizeFirstDataRegisterConstant(
		M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if ((instruction.Opcode & 0xF1FF) != 0x203C ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!IsSizeFirstOffset(instruction.Offset) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				!TrySelectM68020ConstantSynthesis(
					instruction.ExtensionLong,
					facts.LiveConditionsAfter,
					out var candidate))
			{
				continue;
			}

			var destination = instruction.Opcode >> 9 & 7;
			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(0x7000 | (destination << 9) | (byte)candidate.MoveQuickValue));
			_buffer.WriteWord(
				instruction.Offset + 2,
				candidate.EncodeTransform(destination));
			_buffer.RemoveBytes(instruction.Offset + candidate.EncodedBytes, 2);
			return true;
		}

		return false;
	}

	private static bool TrySelectM68020ConstantSynthesis(
		uint value,
		M68kConditionCodeSet liveConditions,
		out ConstantSynthesisCandidate selected)
	{
		selected = default;
		var found = false;
		// The direct MOVE.L immediate is 6 bytes and 6 cache-case cycles. Within
		// a size-first loop compare bytes first, then cache cycles for equal sizes.
		var bestBytes = 6;
		var bestCycles = 6;
		for (var seed = (int)sbyte.MinValue; seed <= sbyte.MaxValue; seed++)
		{
			var moveQuickValue = unchecked((uint)(int)seed);
			foreach (var transform in M68020ConstantSynthesisTransforms)
			{
				var transformed = transform.Operation switch
				{
					ConstantSynthesisOperation.Swap =>
						(moveQuickValue << 16) | (moveQuickValue >> 16),
					ConstantSynthesisOperation.RotateRight =>
						RotateRight(moveQuickValue, transform.Count),
					_ => throw new ArgumentOutOfRangeException()
				};
				if (transformed != value)
				{
					continue;
				}

				// MOVE clears C. ROR instead copies its last shifted-out bit to C;
				// reject that alternative only when the differing carry is live.
				var differingConditions = transform.Operation == ConstantSynthesisOperation.RotateRight &&
					((moveQuickValue >> (transform.Count - 1)) & 1) != 0
						? M68kConditionCodeSet.Carry
						: M68kConditionCodeSet.None;
				if ((liveConditions & differingConditions) != 0)
				{
					continue;
				}

				var candidate = new ConstantSynthesisCandidate(
					unchecked((sbyte)seed),
					transform,
					EncodedBytes: 4,
					CacheCycles: 2 + transform.CacheCycles);
				if (candidate.EncodedBytes < bestBytes ||
					candidate.EncodedBytes == bestBytes &&
					candidate.CacheCycles < bestCycles)
				{
					selected = candidate;
					found = true;
					bestBytes = candidate.EncodedBytes;
					bestCycles = candidate.CacheCycles;
				}
			}
		}

		return found;
	}

	private static uint RotateRight(uint value, int count) =>
		(value >> count) | (value << (32 - count));

	private bool TryRemoveRedundantAddressRegisterReload(M68kInstructionDataflow flow)
	{
		var code = ExecutableCandidates(flow);
		for (int i = 1; i + 1 < code.Count; i++)
		{
			var reload = code[i];
			bool lea = (reload.Opcode & 0xF1F8) == 0x41E8 && reload.Length == 4;
			if (!lea && ((reload.Opcode & 0xF1F0) != 0x2040 || reload.Length != 2) ||
				!Plain(reload) || !flow.TryGetFacts(reload.Offset, out var facts)) continue;
			int destination = reload.Opcode >> 9 & 7;
			// A frame address is reusable only along forward paths on which
			// neither the base nor the stack depth changes.
			bool frame = (reload.Opcode & 15) == 15;
			if (destination == 7 || frame && _assembler.GeneratedCodeSizeOptions is not
				{ OptimizeRomRegisterTransfers: true, SizeFirstCosts: true } || lea && (reload.Opcode & 7) == destination) continue;
			int budget = 32;
			if (!Available(i)) continue;
			MoveLabelsToOffset(reload.Offset, reload.Offset + reload.Length, reload.Offset + reload.Length);
			_buffer.RemoveBytes(reload.Offset, reload.Length);
			return true;

			// Prove the same MOVEA.L or LEA reaches every incoming edge. Neither
			// register may have changed, including via auto-increment.
			bool Available(int index)
			{
				var incoming = flow.PredecessorsOf(index);
				if (index == 0 || incoming.Count == 0 || !HasOnlyLocalEntries(code[index], code, incoming))
					return false;
				foreach (int p in incoming)
				{
					if (--budget < 0) return false;
					if (p >= index)
					{
						if (frame || index != i || !incoming.Any(n => n < i) ||
							RisksLoopPadding(reload.Offset + reload.Length, reload.Length) ||
							!PreservesLoopInputs(code, flow, i, p, facts.Effects.UsesData,
								facts.Effects.UsesAddress | (1 << destination))) return false;
						continue;
					}
					var op = code[p];
					if (TryGetLocalRomCallEffects(op, out var call))
					{
						if (frame && call.StackDelta != 0 || (call.DefinesAddress & (facts.Effects.UsesAddress | (1 << destination))) != 0 ||
							(call.DefinesData & facts.Effects.UsesData) != 0 || !Available(p)) return false;
						continue;
					}
					if (!Plain(op)) return false;
					if (op.Opcode == reload.Opcode && op.Length == reload.Length &&
						(!lea || op.ExtensionWord == reload.ExtensionWord)) continue;
					if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
					{
						if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
					}
					else if (op.Kind != M68kInstructionKind.Normal) return false;
					if (!flow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier ||
						frame && prior.Effects.StackDelta != 0 ||
						(prior.Effects.DefinesAddress & (facts.Effects.UsesAddress | (1 << destination))) != 0 ||
						(prior.Effects.DefinesData & facts.Effects.UsesData) != 0 || !Available(p)) return false;
				}
				return true;
			}
		}
		return false;

		bool Plain(M68kEmittedInstruction op) => op.IsDecoded && !HasInternalLabel(op) &&
			!HasAddressFixup(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _);
	}

	private bool TryFoldSmallAbsoluteAddressLoad(M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			if (TryFoldShortAddressLoad(instructions, index, dataflow, beforeLoops: true))
				return true;
		}
		return false;
	}

	// Use a single bounded rewrite for a longword read via a literal
	// address and a zero displacement. An address still live after the
	// read needs MOVEA.W. A disposable one can use absolute short.
	private bool TryFoldZeroOffsetLong(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow, bool shortenLiveAddress = false)
	{
		var address = code[i];
		var read = code[i + 1];
		int temp = read.Opcode & 7;
		if (temp == 7 || read.Length != 4 || (read.Opcode & 0xF1F8) != 0x2028 ||
			read.ExtensionWord != 0 || address.Length != 6 || address.Opcode != (0x207C | temp << 9) ||
			!IsSignedWord(address.ExtensionLong) || HasAddressFixup(address) ||
			!flow.TryGetFacts(read.Offset, out var facts) || !CanForwardLoadedRegister(code, i, flow))
			return false;
		if ((facts.LiveAddressAfter & (1 << temp)) == 0)
		{
			if (RisksLoopPadding(read.Offset + read.Length, 6)) return false;
			ApplyShortAddressLoad(address, read);
			return true;
		}
		if (!shortenLiveAddress) return false;
		_buffer.WriteWord(read.Offset, (read.Opcode & 0xFFC7) | 0x10);
		_buffer.RemoveBytes(read.Offset + 2, 2);
		_buffer.WriteWord(address.Offset, address.Opcode | 0x1000);
		_buffer.RemoveBytes(address.Offset + 2, 2);
		return true;
	}

	private bool TryOptimizeSmallAddressImmediate(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		int narrowCandidate = -1;
		for (var index = 0; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if ((instruction.Opcode & 0xF1FF) != 0x207C ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset))
			{
				continue;
			}

			var destination = instruction.Opcode >> 9 & 7;
			var value = instruction.ExtensionLong;
			if (destination == 7)
			{
				if (IsSignedWord(value))
				{
					if (narrowCandidate < 0) narrowCandidate = index;
				}
				continue;
			}

			if (index != 0)
			{
				var previous = instructions[index - 1];
				if ((previous.Opcode & 0xF1FF) == 0x207C &&
					previous.Length == 6 &&
					!HasAddressFixup(previous))
				{
					var previousDestination = previous.Opcode >> 9 & 7;
					if (previousDestination == destination)
					{
						var displacement = unchecked((int)(value - previous.ExtensionLong));
						if (displacement == 0)
						{
							_buffer.RemoveBytes(instruction.Offset, instruction.Length);
							return true;
						}
						if (displacement is >= -8 and <= 8)
						{
							var count = Math.Abs(displacement);
							var encodedCount = count == 8 ? 0 : count;
							_buffer.WriteWord(
								instruction.Offset,
								(ushort)((displacement < 0 ? 0x5188 : 0x5088) |
									(encodedCount << 9) |
									destination));
							_buffer.RemoveBytes(instruction.Offset + 2, 4);
							return true;
						}
					}
					else if (previous.ExtensionLong == value)
					{
						_buffer.WriteWord(
							instruction.Offset,
							(ushort)(0x2048 |
								(destination << 9) |
								previousDestination));
						_buffer.RemoveBytes(instruction.Offset + 2, 4);
						return true;
					}
				}
			}

			for (var source = 0; source < 8; source++)
			{
				if (!dataflow.GetDataValueBefore(instruction.Offset, source)
						.IsExact(out var sourceValue) ||
					sourceValue != value)
				{
					continue;
				}

				_buffer.WriteWord(
					instruction.Offset,
					(ushort)(0x2040 | (destination << 9) | source));
				_buffer.RemoveBytes(instruction.Offset + 2, 4);
				return true;
			}

			if (IsSignedWord(value))
			{
				if (narrowCandidate < 0) narrowCandidate = index;
			}
		}

		if (narrowCandidate < 0)
		{
			return false;
		}

		var candidate = instructions[narrowCandidate];
		// In bounded mode avoid spending separate rewrites on MOVEA.L,
		// the zero displacement and the absolute read. Keep a live base
		// available for loop recognition on the later processors.
		if ((_cpu == M68kCpuTarget.M68000 || _rewriteBudget != int.MaxValue) &&
			narrowCandidate + 1 < instructions.Count &&
			TryFoldZeroOffsetLong(instructions, narrowCandidate, dataflow,
				shortenLiveAddress: _cpu == M68kCpuTarget.M68000)) return true;

		_buffer.WriteWord(
			candidate.Offset,
			(ushort)(candidate.Opcode | 0x1000)); // MOVEA.L #imm,An -> MOVEA.W
		_buffer.RemoveBytes(candidate.Offset + 2, 2);
		return true;
	}

	private bool IsSizeFirstOffset(int offset) =>
		_cpu == M68kCpuTarget.M68020 &&
		_sizeFirstLoops.Any(loop => loop.Blocks.Any(block =>
			offset >= _buffer.Labels[block.StartLabel] &&
			offset < _buffer.AnalysisAnchors[block.EndLabel]));

	private bool HasAddressFixup(M68kEmittedInstruction instruction) =>
		HasAddressFixupBetween(instruction.Offset,
			instruction.Offset + instruction.Length);

	private static bool IsSignedWord(uint value) =>
		unchecked((int)value) is >= short.MinValue and <= short.MaxValue;

	private bool TryNarrowAddressArithmeticImmediate()
	{
		foreach (var instruction in _assembler.GetInstructionStream())
		{
			var opcodeFamily = instruction.Opcode & 0xF1FF;
			if (opcodeFamily is not 0xD1FC and not 0x91FC ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!IsSignedWord(instruction.ExtensionLong))
			{
				continue;
			}

			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(instruction.Opcode & 0xFEFF)); // ADDA/SUBA.L -> .W
			_buffer.RemoveBytes(instruction.Offset + 2, 2);
			return true;
		}

		return false;
	}

	private bool TryReplaceStackImmediateWithPea(
		M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if (instruction.Opcode != 0x2F3C ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!IsSignedWord(instruction.ExtensionLong) ||
				(_cpu != M68kCpuTarget.M68000 &&
				 !IsSizeFirstOffset(instruction.Offset)) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				(facts.Effects.WritesConditions & facts.LiveConditionsAfter) !=
					M68kConditionCodeSet.None)
			{
				continue;
			}

			_buffer.WriteWord(instruction.Offset, 0x4878); // PEA (xxx).W
			_buffer.RemoveBytes(instruction.Offset + 2, 2);
			return true;
		}

		return false;
	}

	private bool TryReplaceLeaStackPushWithPea(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var lea = instructions[index];
			var push = instructions[index + 1];
			if ((lea.Opcode & 0xF1C0) != 0x41C0 || // LEA <ea>,An
				lea.Length is not (2 or 4 or 6) ||
				(push.Opcode & 0xFFF8) != 0x2F08 || // MOVE.L An,-(A7)
				push.Length != 2 ||
				HasLabelAt(push.Offset) ||
				!dataflow.TryGetFacts(push.Offset, out var pushFacts))
			{
				continue;
			}

			var temporary = (lea.Opcode >> 9) & 7;
			if (temporary == 7 ||
				(push.Opcode & 7) != temporary ||
				(pushFacts.LiveAddressAfter & (1 << temporary)) != 0 ||
				(pushFacts.Effects.WritesConditions &
				 pushFacts.LiveConditionsAfter) != M68kConditionCodeSet.None)
			{
				continue;
			}

			// PEA accepts the same control addressing modes as LEA. Reusing the
			// effective-address bits and extension words keeps stack-relative and
			// PC-relative address calculation anchored at the original instruction.
			_buffer.WriteWord(lea.Offset,
				(ushort)(0x4840 | (lea.Opcode & 0x003F)));
			_buffer.RemoveBytes(push.Offset, push.Length);
			return true;
		}

		return false;
	}

	private bool TryForwardLongImmediateIntoStackPush(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		// Process later arguments first so compacting one argument cannot hide a
		// later independent materialization behind the rewritten stack push.
		for (var pushIndex = instructions.Count - 1; pushIndex >= 1; pushIndex--)
		{
			var push = instructions[pushIndex];
			if ((push.Opcode & 0xFFF8) != 0x2F00 ||
				push.Length != 2 ||
				!dataflow.TryGetFacts(push.Offset, out var pushFacts))
			{
				continue;
			}

			var register = push.Opcode & 7;
			var registerMask = (ushort)(1 << register);
			if ((pushFacts.LiveDataAfter & registerMask) != 0 &&
				!IsDeadStackTransportAfterPush(
					instructions,
					pushIndex + 1,
					register,
					dataflow))
			{
				continue;
			}

			// Keep the search bounded. Generated argument setup normally leaves no
			// more than a few independent register moves between materialization and
			// the stack use.
			var firstCandidate = Math.Max(0, pushIndex - 9);
			for (var candidateIndex = pushIndex - 1;
				candidateIndex >= firstCandidate;
				candidateIndex--)
			{
				var candidate = instructions[candidateIndex];
				if (!candidate.IsDecoded ||
					candidate.Kind != M68kInstructionKind.Normal ||
					!dataflow.TryGetFacts(candidate.Offset, out var candidateFacts) ||
					candidateFacts.Effects.IsBarrier)
				{
					break;
				}

				var definesRegister =
					(candidateFacts.Effects.DefinesData & registerMask) != 0;
				var usesRegister =
					(candidateFacts.Effects.UsesData & registerMask) != 0;
				if ((candidate.Opcode & 0xF1FF) == 0x203C &&
					candidate.Length == 6 &&
					(candidate.Opcode >> 9 & 7) == register)
				{
					if (HasAddressFixup(candidate) ||
						(candidateFacts.Effects.WritesConditions &
						 candidateFacts.LiveConditionsAfter) !=
							M68kConditionCodeSet.None)
					{
						break;
					}

					var value = candidate.ExtensionLong;
					if (!dataflow.GetDataValueBefore(push.Offset, register)
						.IsExact(out var valueAtPush) ||
						valueAtPush != value)
					{
						break;
					}
					var pushOffset = push.Offset - candidate.Length;
					MoveLabelsToOffset(
						candidate.Offset,
						candidate.Offset + candidate.Length,
						candidate.Offset + candidate.Length);
					_buffer.RemoveBytes(candidate.Offset, candidate.Length);

					// Grow at the opcode rather than at the old instruction end so
					// labels and analysis anchors after the push remain after it.
					_buffer.InsertBytes(pushOffset, 4);
					_buffer.InstructionEffectOverrides.Remove(pushOffset + 4);
					_buffer.WriteWord(pushOffset, 0x2F3C); // MOVE.L #value,-(A7)
					_buffer.WriteWord(pushOffset + 2, (ushort)(value >> 16));
					_buffer.WriteWord(pushOffset + 4, (ushort)value);
					return true;
				}

				if (definesRegister || usesRegister)
				{
					break;
				}
			}
		}

		return false;
	}

	private bool TryFoldLongImmediateIntoSingleUse(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var immediate = instructions[index];
			var use = instructions[index + 1];
			if ((immediate.Opcode & 0xF1FF) != 0x203C ||
				immediate.Length != 6 ||
				!dataflow.TryGetFacts(use.Offset, out var useFacts))
			{
				continue;
			}

			var temporary = (immediate.Opcode >> 9) & 7;
			if ((useFacts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			var value = unchecked((int)immediate.ExtensionLong);
			if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
			{
				// MOVEQ plus a register operation is no larger, and is often smaller.
				continue;
			}

			if (TryGetImmediateDataOperation(
					use.Opcode,
					temporary,
					out var replacement,
					out var operandBytes) &&
				use.Length == 2)
			{
				// IL markers often separate a constant from a narrow operation.
				// Keep independently reachable uses and relocation operands intact.
				if (HasLabelAt(use.Offset) && (_cpu != M68kCpuTarget.M68000 || operandBytes != 2) ||
					operandBytes != 4 && HasAddressFixup(immediate) ||
					operandBytes == 2 && !CanFoldRegisterTransfer(instructions, index, index + 1))
				{
					continue;
				}

				_buffer.WriteWord(immediate.Offset, replacement);
				if (operandBytes == 4)
				{
					_buffer.RemoveBytes(use.Offset, use.Length);
				}
				else
				{
					MoveLabelsToOffset(immediate.Offset + 2, use.Offset + 2, immediate.Offset);
					_buffer.WriteWord(
						immediate.Offset + 2,
						unchecked((ushort)value));
					_buffer.RemoveBytes(immediate.Offset + 4, 4);
				}
				return true;
			}

			if (HasLabelAt(use.Offset) || _assembler.TryGetInstructionEffects(use.Offset, out _) ||
				_assembler.TryGetInstructionEffects(immediate.Offset, out _) ||
				_assembler.HasRequestedAlignmentInRange(immediate.Offset + 1, use.Offset + use.Length) ||
				HasInternalLabel(use) || HasInternalLabel(immediate)) continue;
			var sizeCode = (use.Opcode >> 12) & 0x0F;
			var destinationMode = (use.Opcode >> 6) & 7;
			var destinationRegister = (use.Opcode >> 9) & 7;
			if (sizeCode is not (1 or 2 or 3) ||
				((use.Opcode >> 3) & 7) != 0 ||
				(use.Opcode & 7) != temporary ||
				!IsAlterableMemoryDestination(
					destinationMode,
					destinationRegister) ||
				DestinationUsesTemporaryAsDataIndex(
					use,
					destinationMode,
					temporary))
			{
				continue;
			}

			if (sizeCode != 2 && (destinationMode == 7 ||
				HasAddressFixup(immediate) ||
				HasRelocationInRange(use.Offset + 2, use.Offset + use.Length))) continue;
			ApplyLiteralStore(immediate, use, sizeCode == 1 ? 1 : sizeCode == 3 ? 2 : 4);
			return true;
		}

		return false;

		bool HasRelocationInRange(int startOffset, int endOffset) =>
			_buffer.Addresses.Any(fixup =>
				fixup.Offset >= startOffset && fixup.Offset < endOffset) ||
			_buffer.PcRelative.Any(fixup =>
				fixup.DisplacementOffset >= startOffset &&
				fixup.DisplacementOffset < endOffset);

		static bool DestinationUsesTemporaryAsDataIndex(
			M68kEmittedInstruction instruction,
			int mode,
			int register) =>
			mode == 6 &&
			(instruction.ExtensionWord & 0x8000) == 0 &&
			((instruction.ExtensionWord >> 12) & 7) == register;

	}

	private static bool TryGetImmediateDataOperation(
		ushort opcode, int temporary, out ushort replacement, out int operandBytes, bool afterLoops = false)
	{
		int size = opcode & 0xC0;
		int op = opcode & 0xF138;
		bool eor = op == 0xB100;
		int source = eor ? opcode >> 9 & 7 : opcode & 7;
		int destination = eor ? opcode & 7 : opcode >> 9 & 7;
		int immediate = op switch
		{
			0xB000 => 0x0C00, // CMP
			0xC000 => 0x0200, // AND
			0x8000 => 0x0000, // OR
			0xB100 => 0x0A00, // EOR
			0xD000 => 0x0600, // ADD
			0x9000 when afterLoops => 0x0400, // SUB
			_ => -1
		};
		replacement = immediate < 0 ? (ushort)0 : (ushort)(immediate | size | destination);
		operandBytes = 1 << (size >> 6);
		return immediate >= 0 && source == temporary && destination != temporary &&
			size != 0xC0 && (afterLoops || size != 0);
	}

	private static bool IsDeadStackTransportAfterPush(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var registerMask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				return false;
			}

			if (instruction.Kind == M68kInstructionKind.Call)
			{
				// D2-D7 are callee-saved in the internal ABI. Cross a call only
				// when its direct internal target is known; D0/D1 may be arguments
				// and must be killed before every call.
				if (register >= 2 &&
					!instruction.ExternalTarget &&
					instruction.TargetOffset.HasValue)
				{
					continue;
				}
				return false;
			}

			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier ||
				instruction.Kind != M68kInstructionKind.Normal)
			{
				return false;
			}
			if ((facts.Effects.UsesData & registerMask) != 0)
			{
				return false;
			}
			if ((facts.Effects.DefinesData & registerMask) != 0)
			{
				return true;
			}
		}

		return false;
	}

	private bool TryRemoveDeadLongImmediateBeforeOverwrite(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var candidate = instructions[index];
			var overwrite = instructions[index + 1];
			if ((candidate.Opcode & 0xF1FF) != 0x203C ||
				candidate.Length != 6 ||
				HasAddressFixup(candidate) ||
				HasInternalLabel(candidate) ||
				!dataflow.TryGetFacts(candidate.Offset, out var candidateFacts) ||
				!dataflow.TryGetFacts(overwrite.Offset, out var overwriteFacts))
			{
				continue;
			}

			var register = (candidate.Opcode >> 9) & 7;
			var registerMask = (ushort)(1 << register);
			var overwriteIsPartialMove =
				(overwrite.Opcode & 0xF000) is 0x1000 or 0x3000 &&
				((overwrite.Opcode >> 6) & 7) == 0 &&
				((overwrite.Opcode >> 9) & 7) == register;
			if (overwriteIsPartialMove ||
				(overwriteFacts.Effects.UsesData & registerMask) != 0 ||
				(overwriteFacts.Effects.DefinesData & registerMask) == 0 ||
				(candidateFacts.LiveDataAfter & registerMask) != 0 ||
				(candidateFacts.Effects.WritesConditions &
				 candidateFacts.LiveConditionsAfter) != M68kConditionCodeSet.None)
			{
				continue;
			}

			// The next instruction supplies every bit of the register before any use.
			// Removing the dead materialization does not move that potentially faulting
			// instruction or alter its published condition codes.
			_buffer.RemoveBytes(candidate.Offset, candidate.Length);
			return true;
		}

		return false;
	}

	private bool TryOptimizeDataRegisterImmediate(
		M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if ((instruction.Opcode & 0xF1FF) != 0x203C ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var destination = instruction.Opcode >> 9 & 7;
			var value = instruction.ExtensionLong;
			if (dataflow.GetDataValueBefore(instruction.Offset, destination)
				.IsExact(out var currentValue))
			{
				var displacement = unchecked((int)(value - currentValue));
				if (displacement == 0)
				{
					_buffer.RemoveBytes(instruction.Offset, instruction.Length);
					return true;
				}
				if (displacement is >= -8 and <= 8)
				{
					var wordSized = CanAdjustDataConstantAsWord(
						currentValue,
						value,
						displacement);
					var candidateCycles = GetQuickDataRegisterCycles(wordSized);
					if (IsBetterConstantMaterialization(
						candidateBytes: 2,
						candidateCycles))
					{
						_buffer.WriteWord(
							instruction.Offset,
							EncodeQuickDataRegisterAdjustment(
								destination,
								displacement,
								wordSized));
						_buffer.RemoveBytes(instruction.Offset + 2, 4);
						return true;
					}
				}
			}

			if (dataflow.GetDataValueBefore(instruction.Offset, destination)
					.IsExact(out var priorValue) &&
				(priorValue & 0xFFFF0000u) == (value & 0xFFFF0000u))
			{
				_buffer.WriteWord(
					instruction.Offset,
					(ushort)(instruction.Opcode | 0x1000)); // MOVE.L #imm,Dn -> MOVE.W
				_buffer.RemoveBytes(instruction.Offset + 2, 2);
				return true;
			}

			var signedValue = unchecked((int)value);
			int baseValue;
			int displacementFromBase;
			if (signedValue is >= 128 and <= 135)
			{
				baseValue = 127;
				displacementFromBase = signedValue - baseValue;
			}
			else if (signedValue is >= -136 and <= -129)
			{
				baseValue = -128;
				displacementFromBase = signedValue - baseValue;
			}
			else
			{
				continue;
			}

			var sequenceCycles = GetMoveQuickCycles() +
				GetQuickDataRegisterCycles(wordSized: true);
			if (!IsBetterConstantMaterialization(
				candidateBytes: 4,
				sequenceCycles))
			{
				continue;
			}

			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(0x7000 | (destination << 9) | (byte)baseValue));
			_buffer.WriteWord(
				instruction.Offset + 2,
				EncodeQuickDataRegisterAdjustment(
					destination,
					displacementFromBase,
					wordSized: true));
			_buffer.RemoveBytes(instruction.Offset + 4, 2);
			return true;
		}

		return false;
	}

	private bool TryUseByteImmediateMoveQuick(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var immediate = instructions[index];
			var operation = instructions[index + 1];
			if ((immediate.Opcode & 0xF1FF) != 0x303C || // MOVE.W #imm,Dn
				immediate.Length != 4 ||
				(operation.Opcode & 0xF1F8) != 0xB100 || // EOR.B Dn,Dm
				operation.Length != 2 ||
				IsReferencedLabelAt(operation.Offset) ||
				!dataflow.TryGetFacts(operation.Offset, out var operationFacts))
			{
				continue;
			}

			var register = immediate.Opcode >> 9 & 7;
			if ((operation.Opcode >> 9 & 7) != register ||
				(operationFacts.LiveDataAfter & (1 << register)) != 0)
			{
				continue;
			}

			// EOR.B observes only the immediate's low byte and replaces MOVE's
			// condition codes. With Dn dead afterwards, MOVEQ may choose any upper
			// bits and saves one extension word on every supported CPU.
			_buffer.WriteWord(
				immediate.Offset,
				(ushort)(0x7000 |
					(register << 9) |
					(byte)immediate.ExtensionWord));
			_buffer.RemoveBytes(immediate.Offset + 2, 2);
			return true;
		}

		return false;
	}

	private bool TryForwardByteCopyIntoEor(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var copyIndex = 0; copyIndex + 1 < instructions.Count; copyIndex++)
		{
			var copy = instructions[copyIndex];
			if ((copy.Opcode & 0xF1F8) != 0x1000 || // MOVE.B Ds,Dtemporary
				copy.Length != 2 ||
				!dataflow.TryGetFacts(copy.Offset, out var copyFacts) ||
				(copyFacts.Effects.WritesConditions & copyFacts.LiveConditionsAfter) !=
					M68kConditionCodeSet.None)
			{
				continue;
			}

			var source = copy.Opcode & 7;
			var temporary = copy.Opcode >> 9 & 7;
			if (source == temporary)
			{
				continue;
			}

			var sourceMask = (ushort)(1 << source);
			var temporaryMask = (ushort)(1 << temporary);
			var lastCandidate = Math.Min(instructions.Count - 1, copyIndex + 4);
			for (var operationIndex = copyIndex + 1;
				operationIndex <= lastCandidate;
				operationIndex++)
			{
				var operation = instructions[operationIndex];
				if (IsReferencedLabelAt(operation.Offset) ||
					!dataflow.TryGetFacts(operation.Offset, out var operationFacts) ||
					operationFacts.Effects.IsBarrier)
				{
					break;
				}

				var isEor = (operation.Opcode & 0xF1F8) == 0xB100 &&
					operation.Length == 2 &&
					(operation.Opcode >> 9 & 7) == temporary &&
					(operation.Opcode & 7) != temporary;
				if (isEor)
				{
					if ((operationFacts.LiveDataAfter & temporaryMask) != 0)
					{
						break;
					}

					// The copied low byte is unchanged by the independent instructions.
					// EOR.B publishes the same result and final N/Z/V/C state when it
					// reads the original register directly, and the temporary dies here.
					_buffer.WriteWord(
						operation.Offset,
						(ushort)((operation.Opcode & 0xF1FF) | (source << 9)));
					MoveLabelsToOffset(
						copy.Offset,
						copy.Offset + copy.Length,
						copy.Offset + copy.Length);
					_buffer.RemoveBytes(copy.Offset, copy.Length);
					return true;
				}

				if (((operationFacts.Effects.DefinesData |
					  operationFacts.Effects.UsesData) & temporaryMask) != 0 ||
					(operationFacts.Effects.DefinesData & sourceMask) != 0)
				{
					break;
				}
			}
		}

		return false;
	}

	private bool TryUseByteDestinationImmediateMoveQuick(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var immediate = instructions[index];
			var operation = instructions[index + 1];
			if ((immediate.Opcode & 0xF1FF) != 0x203C || // MOVE.L #imm,Dn
				immediate.Length != 6 ||
				HasAddressFixup(immediate) ||
				(operation.Opcode & 0xF1F8) != 0xB100 || // EOR.B Ds,Dn
				operation.Length != 2 ||
				IsReferencedLabelAt(operation.Offset))
			{
				continue;
			}

			var destination = immediate.Opcode >> 9 & 7;
			if ((operation.Opcode & 7) != destination ||
				DataRegisterUpperBytesAreObservedBeforeOverwrite(
					instructions,
					index + 2,
					destination,
					dataflow))
			{
				continue;
			}

			// EOR.B consumes only the immediate's low byte and overwrites MOVE's
			// conditions. When all later observations are byte-sized until a full
			// register overwrite, MOVEQ may choose the compact sign-extended upper
			// bits without changing any observable result or condition code.
			_buffer.WriteWord(
				immediate.Offset,
				(ushort)(0x7000 |
					(destination << 9) |
					(byte)immediate.ExtensionLong));
			_buffer.RemoveBytes(immediate.Offset + 2, 4);
			return true;
		}

		return false;
	}

	private bool DataRegisterUpperBytesAreObservedBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var mask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (IsReferencedLabelAt(instruction.Offset) ||
				instruction.Kind == M68kInstructionKind.Return ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier)
			{
				return true;
			}

			var usesRegister = (facts.Effects.UsesData & mask) != 0;
			var definesRegister = (facts.Effects.DefinesData & mask) != 0;
			if (usesRegister && !ObservesOnlyLowByte(instruction, register))
			{
				return true;
			}

			if (!definesRegister)
			{
				continue;
			}

			if (usesRegister)
			{
				// A byte-sized read/modify/write retains the unobserved upper bytes.
				continue;
			}

			var isLongMoveToRegister =
				(instruction.Opcode & 0xF000) == 0x2000 &&
				((instruction.Opcode >> 6) & 7) == 0 &&
				((instruction.Opcode >> 9) & 7) == register;
			var isMoveQuick =
				(instruction.Opcode & 0xF100) == 0x7000 &&
				((instruction.Opcode >> 9) & 7) == register;
			var isClearLong =
				(instruction.Opcode & 0xFFF8) == 0x4280 &&
				(instruction.Opcode & 7) == register;
			return !(isLongMoveToRegister || isMoveQuick || isClearLong);
		}

		return true;
	}

	private bool TryUseDestructiveQuickImmediate(
		M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if (instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				continue;
			}

			var opcodeFamily = instruction.Opcode & 0xFFF8;
			var destination = instruction.Opcode & 7;
			var immediate = unchecked((int)instruction.ExtensionLong);
			int subtractCount;
			if (opcodeFamily == 0x0C80 &&
				immediate is >= 1 and <= 8 &&
				(facts.LiveDataAfter & (1 << destination)) == 0 &&
				(facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) == 0)
			{
				// CMPI and SUBQ produce identical N/Z/V/C subtraction flags.
				// SUBQ additionally writes the destination and X, so both must be dead.
				subtractCount = immediate;
			}
			else if (opcodeFamily == 0x0680 &&
				immediate is >= -8 and <= -1 &&
				(facts.LiveConditionsAfter &
					(M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend)) == 0)
			{
				// Adding -n and subtracting n have the same result and N/Z/V flags,
				// but their carry and extend results differ.
				subtractCount = -immediate;
			}
			else
			{
				continue;
			}

			_buffer.WriteWord(
				instruction.Offset,
				EncodeQuickDataRegisterAdjustment(
					destination,
					-subtractCount,
					wordSized: false));
			_buffer.RemoveBytes(instruction.Offset + 2, 4);
			return true;
		}

		return false;
	}

	private static bool CanAdjustDataConstantAsWord(
		uint currentValue,
		uint value,
		int displacement)
	{
		if ((currentValue & 0xFFFF0000) != (value & 0xFFFF0000))
		{
			return false;
		}

		var adjusted = displacement > 0
			? (ushort)((currentValue & 0xFFFF) + displacement)
			: (ushort)((currentValue & 0xFFFF) - -displacement);
		return adjusted == (ushort)value;
	}

	private static ushort EncodeQuickDataRegisterAdjustment(
		int destination,
		int displacement,
		bool wordSized)
	{
		var count = Math.Abs(displacement);
		var encodedCount = count == 8 ? 0 : count;
		var opcode = displacement < 0
			? wordSized ? 0x5140 : 0x5180
			: wordSized ? 0x5040 : 0x5080;
		return (ushort)(opcode | (encodedCount << 9) | destination);
	}

	private bool IsBetterConstantMaterialization(
		int candidateBytes,
		int candidateCycles)
	{
		// CPU manual timings and Copper68k's executable timing profiles.
		// Prefer execution time first, then encoded size when cycles tie.
		const int immediateBytes = 6;
		var immediateCycles = _cpu switch
		{
			M68kCpuTarget.M68000 => 12,
			M68kCpuTarget.M68020 => 6,
			M68kCpuTarget.M68040 => 1,
			M68kCpuTarget.M68060 => 1,
			_ => throw new ArgumentOutOfRangeException()
		};
		return candidateCycles < immediateCycles ||
			candidateCycles == immediateCycles && candidateBytes < immediateBytes;
	}

	private int GetMoveQuickCycles() => _cpu switch
	{
		M68kCpuTarget.M68000 => 4,
		M68kCpuTarget.M68020 => 2,
		M68kCpuTarget.M68040 => 1,
		M68kCpuTarget.M68060 => 1,
		_ => throw new ArgumentOutOfRangeException()
	};

	private int GetQuickDataRegisterCycles(bool wordSized) => _cpu switch
	{
		M68kCpuTarget.M68000 => wordSized ? 4 : 8,
		// The MC68020 cache-case table gives both ADDQ and SUBQ to Rn
		// two clocks, independently of operand width.
		M68kCpuTarget.M68020 => 2,
		M68kCpuTarget.M68040 => 1,
		M68kCpuTarget.M68060 => 1,
		_ => throw new ArgumentOutOfRangeException()
	};

	private bool TryRemoveSelfMove(M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in _assembler.GetInstructionStream())
		{
			// A compiler-owned stack slot is ordinary RAM, so reading it and writing
			// the identical value back has no observable memory effect. Keep indirect
			// and absolute forms because those may address MMIO. MOVE does not alter X;
			// only the condition codes it actually writes need to be dead.
			var opcode = instruction.Opcode;
			var sizeFamily = opcode & 0xF000;
			if (instruction.Length == 6 &&
				sizeFamily is 0x1000 or 0x2000 or 0x3000 &&
				(opcode & 0x01FF) == 0x016F &&
				((opcode >> 9) & 7) == 7 &&
				_buffer.ReadWord(instruction.Offset + 2) ==
					_buffer.ReadWord(instruction.Offset + 4) &&
				dataflow.TryGetFacts(instruction.Offset, out var stackFacts) &&
				(stackFacts.Effects.WritesConditions &
					stackFacts.LiveConditionsAfter) == M68kConditionCodeSet.None &&
				!IsReferencedLabelAt(instruction.Offset))
			{
				_buffer.RemoveBytes(instruction.Offset, instruction.Length);
				return true;
			}

			if (instruction.Length != 2)
			{
				continue;
			}
			if (sizeFamily is 0x1000 or 0x2000 or 0x3000 &&
				((opcode >> 3) & 7) == 0 &&
				((opcode >> 6) & 7) == 0 &&
				(opcode & 7) == ((opcode >> 9) & 7) &&
				dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				if (facts.LiveConditionsAfter == M68kConditionCodeSet.None &&
					!IsReferencedLabelAt(instruction.Offset))
				{
					_buffer.RemoveBytes(instruction.Offset, instruction.Length);
				}
				else
				{
					var testBase = sizeFamily switch
					{
						0x1000 => 0x4A00,
						0x3000 => 0x4A40,
						_ => 0x4A80
					};
					_buffer.WriteWord(
						instruction.Offset,
						(ushort)(testBase | (opcode & 7)));
				}
				return true;
			}
			if ((opcode & 0xF1F8) == 0x2048 &&
				(opcode & 7) == ((opcode >> 9) & 7) &&
				!IsReferencedLabelAt(instruction.Offset))
			{
				_buffer.RemoveBytes(instruction.Offset, instruction.Length);
				return true;
			}
		}
		return false;
	}

	private bool TryLayoutColdTerminalBranch()
	{
		var instructions = _assembler.GetInstructionStream();
		TerminalBlockLookup? terminalLookup = null;
		for (var conditionalIndex = 0; conditionalIndex < instructions.Count; conditionalIndex++)
		{
			var conditional = instructions[conditionalIndex];
			if (conditional.Kind != M68kInstructionKind.ConditionalBranch ||
				conditional.Length != 4 ||
				!TryGetBranch(conditional.Offset, out var conditionalBranch) ||
				IsAllocatedBlockLabel(conditionalBranch.Target) ||
				!_buffer.Labels.TryGetValue(conditionalBranch.Target, out var failureOffset))
			{
				continue;
			}

			var successIndex = conditionalIndex + 1;
			var unconditionalIndex = successIndex;
			while (unconditionalIndex < instructions.Count &&
				instructions[unconditionalIndex].Offset < failureOffset)
			{
				if (!IsInternalBlockInstruction(
					instructions[unconditionalIndex],
					instructions[successIndex].Offset,
					failureOffset))
				{
					break;
				}

				unconditionalIndex++;
			}

			if (unconditionalIndex >= instructions.Count ||
				instructions[unconditionalIndex].Offset != failureOffset - 4)
			{
				continue;
			}

			var unconditional = instructions[unconditionalIndex];
			if (unconditional.Kind != M68kInstructionKind.UnconditionalBranch ||
				unconditional.Length != 4 ||
				!TryGetBranch(unconditional.Offset, out var unconditionalBranch) ||
				!_buffer.Labels.TryGetValue(unconditionalBranch.Target, out var tailOffset) ||
				unconditional.Offset + unconditional.Length != failureOffset ||
				// The cold layout may replace an empty switch-edge branch
				// after branch inversion. Preserve addends into that stub.
				!CanFoldAcrossUnreferencedIlLabels(unconditional.Offset, failureOffset))
			{
				continue;
			}

			// Most rounds have no candidate with the required branch/block shape.
			// Build global boundary/fixup facts only after those checks pass. A
			// failed candidate leaves the buffer unchanged, so later candidates
			// in this invocation can share the lookup; a successful edit returns.
			terminalLookup ??= CreateTerminalBlockLookup();
			if (!TryGetTerminalBlockEnd(
				tailOffset,
				failureOffset,
				instructions,
				terminalLookup.Value,
				out var tailEnd))
			{
				continue;
			}

			var tailLength = tailEnd - tailOffset;
			var tail = _buffer.Bytes.GetRange(tailOffset, tailLength);
			var newFailureOffset = unconditional.Offset + tailLength;
			var movedEntryLabels = _buffer.Labels
				.Where(label => label.Value == failureOffset ||
					label.Value >= tailOffset && label.Value < tailEnd)
				.ToArray();
			var movedEndAnchors = _buffer.AnalysisAnchors
				.Where(anchor => anchor.Value > unconditional.Offset &&
					anchor.Value <= tailEnd)
				.ToArray();
			var tailEffects = _buffer.InstructionEffectOverrides
				.Where(effect => effect.Key >= tailOffset && effect.Key < tailEnd)
				.ToArray();

			// Replace only the branch. Buffer mutations keep every section boundary
			// and retained instruction/fixup offset in sync, including the suffix.
			_buffer.RemoveBytes(unconditional.Offset, unconditional.Length);
			_buffer.InsertBytes(unconditional.Offset, tailLength);
			for (var index = 0; index < tailLength; index++)
			{
				_buffer.Bytes[unconditional.Offset + index] = tail[index];
			}

			foreach (var (label, offset) in movedEntryLabels)
			{
				_buffer.Labels[label] = offset == failureOffset
					? newFailureOffset
					: unconditional.Offset + offset - tailOffset;
			}
			foreach (var (anchor, offset) in movedEndAnchors)
			{
				// Analysis anchors mark block ends: a shared boundary follows the
				// preceding block. The failure end stays after the failure bytes,
				// while tail ends follow the first copy, like the tail entry labels.
				_buffer.AnalysisAnchors[anchor] = offset <= failureOffset
					? newFailureOffset
					: offset <= tailOffset
						? newFailureOffset + offset - failureOffset
						: unconditional.Offset + offset - tailOffset;
			}
			foreach (var (offset, effects) in tailEffects)
			{
				// The original tail retains its effects after the failure block;
				// the newly inserted success-path copy needs the same overrides.
				_buffer.InstructionEffectOverrides.Add(
					unconditional.Offset + offset - tailOffset, effects);
			}
			return true;
		}

		return false;
	}

	private static bool IsAllocatedBlockLabel(string label) =>
		label.Contains("_003ABB", StringComparison.Ordinal);

	private bool TryRemoveRedundantRuntimeFrameClear()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if (first.Opcode != 0x42AD ||
				first.Length != 4 ||
				second.Opcode != first.Opcode ||
				second.Length != first.Length ||
				second.ExtensionWord != first.ExtensionWord ||
				IsReferencedLabelAt(second.Offset))
			{
				continue;
			}

			_buffer.RemoveBytes(second.Offset, second.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveDeadStackStoreBeforeClear(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var store = instructions[index];
			var clear = instructions[index + 1];
			if ((store.Opcode & 0xF000) != 0x2000 ||
				!TryGetMoveDestination(store, out var storeMode, out var storeRegister) ||
				storeMode is not (2 or 5) ||
				((store.Opcode >> 3) & 7) > 1 ||
				(clear.Opcode & 0xFFC0) != 0x4280 ||
				(clear.Opcode >> 3 & 7) != storeMode ||
				(clear.Opcode & 7) != storeRegister ||
				clear.Length != (storeMode == 5 ? 4 : 2) ||
				storeMode == 5 && clear.ExtensionWord != store.ExtensionWord ||
				IsReferencedLabelAt(clear.Offset) ||
				dataflow.GetAddressAliasBefore(store.Offset, storeRegister).Kind !=
					M68kAddressAliasKind.Stack)
			{
				continue;
			}

			MoveLabelsToOffset(store.Offset, clear.Offset, clear.Offset);
			_buffer.RemoveBytes(store.Offset, store.Length);
			return true;
		}

		return false;
	}

	// MOVE.L d16(SP),Dt followed by OP.L Dt,Dn. The memory-source
	// form performs the same read and sets the same final flags (MOVE
	// preserves X). EOR has no equivalent memory-source encoding.
	private bool TryFoldStackOperand(M68kInstructionDataflow dataflow)
	{
		var code = dataflow.Instructions;
		for (int i = 1; i < code.Count; i++)
		{
			var load = code[i - 1];
			var op = code[i];
			if ((load.Opcode & 0xF1FF) is not (0x2017 or 0x202F) ||
				(op.Opcode & 0xF1F8) is not (0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB080) ||
				load.Offset + load.Length != op.Offset || op.Length != 2 ||
				HasLabelBetween(load.Offset, op.Offset + op.Length) ||
				HasAddressFixupBetween(load.Offset, op.Offset + op.Length) ||
				_buffer.InstructionEffectOverrides.ContainsKey(load.Offset) ||
				_buffer.InstructionEffectOverrides.ContainsKey(op.Offset) ||
				_buffer.AnalysisAnchors.Values.Contains(op.Offset)) continue;
			int temp = (load.Opcode >> 9) & 7;
			if ((op.Opcode & 7) != temp || ((op.Opcode >> 9) & 7) == temp ||
				!dataflow.TryGetFacts(op.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << temp)) != 0) continue;
			_buffer.WriteWord(load.Offset, (ushort)((op.Opcode & 0xFFC0) | (load.Opcode & 0x3F)));
			_buffer.RemoveBytes(op.Offset, 2);
			return true;
		}
		return false;
	}

	// Private basic-block labels can mark fallthroughs between a store
	// and its reload, especially at try boundaries. Require no incoming
	// branch, pointer, return address, or independent entry at that load.
	private bool CanForwardFrameReload(M68kEmittedInstruction store, M68kEmittedInstruction reload) =>
		store.Offset + store.Length == reload.Offset && PlainOperand(store) && PlainOperand(reload) &&
		!_assembler.HasRequestedAlignmentInRange(reload.Offset, reload.Offset + reload.Length) &&
		HasOnlyLocalEntries(reload, [], []) &&
		CanFoldAcrossUnreferencedIlLabels(store.Offset, reload.Offset + reload.Length,
			allowUnreferencedMarkers: true);

	private bool TryForwardStackStoreReload(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var store = instructions[index];
			var reload = instructions[index + 1];
			if ((store.Opcode & 0xF038) != 0x2000 ||
				!TryGetMoveDestination(store, out var storeMode, out var baseRegister) ||
				storeMode is not (2 or 5) ||
				(reload.Opcode & 0xF1C0) != 0x2000 ||
				(reload.Opcode >> 3 & 7) != storeMode ||
				(reload.Opcode & 7) != baseRegister ||
				reload.Length != (storeMode == 5 ? 4 : 2) ||
				storeMode == 5 && reload.ExtensionWord != store.ExtensionWord ||
				!CanForwardFrameReload(store, reload) ||
				dataflow.GetAddressAliasBefore(store.Offset, baseRegister).Kind !=
					M68kAddressAliasKind.Stack)
			{
				continue;
			}

			var source = store.Opcode & 7;
			var destination = (reload.Opcode >> 9) & 7;
			var destinationIsRead = source != destination &&
				IsDataRegisterReadBeforeOverwrite(
					instructions,
					index + 2,
					destination,
					dataflow,
					treatReturnAsRead: true);
			if (destinationIsRead)
			{
				_buffer.WriteWord(
					reload.Offset,
					(ushort)(0x2000 | (destination << 9) | source));
				if (reload.Length > 2)
				{
					_buffer.RemoveBytes(reload.Offset + 2, reload.Length - 2);
				}
			}
			else
			{
				MoveLabelsToOffset(
					reload.Offset,
					reload.Offset + reload.Length,
					store.Offset);
				_buffer.RemoveBytes(reload.Offset, reload.Length);
			}
			return true;
		}

		return false;
	}

	private bool TryRemoveExactSameRegisterFrameReload()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var store = instructions[index];
			var reload = instructions[index + 1];
			if (store.Length != 4 ||
				reload.Length != 4 ||
				(store.Opcode & 0xFFF0) != 0x2F40 ||
				store.ExtensionWord != reload.ExtensionWord ||
				!CanForwardFrameReload(store, reload))
			{
				continue;
			}

			var sourceIsAddress = (store.Opcode & 8) != 0;
			var sourceRegister = store.Opcode & 7;
			if (sourceIsAddress && sourceRegister == 7)
			{
				// Reloading A7 changes the stack pointer and is not redundant.
				continue;
			}

			var expectedReload = sourceIsAddress
				? 0x206F | (sourceRegister << 9) // MOVEA.L d16(A7),An
				: 0x202F | (sourceRegister << 9); // MOVE.L d16(A7),Dn
			if (reload.Opcode != expectedReload)
			{
				continue;
			}

			// The store and reload observe the same compiler-owned frame slot with
			// no intervening instruction.  The register already contains the stored
			// value.  MOVEA does not affect flags; for a data register, both MOVE
			// instructions produce the same N/Z/V/C state (and leave X unchanged).
			MoveLabelsToOffset(
				reload.Offset,
				reload.Offset + reload.Length,
				store.Offset);
			_buffer.RemoveBytes(reload.Offset, reload.Length);
			return true;
		}

		return false;
	}

	private bool TryBypassTerminalStackReloadOnFallthrough(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var store = instructions[index];
			var reload = instructions[index + 1];
			var release = instructions[index + 2];
			if ((store.Opcode & 0xF038) != 0x2000 ||
				store.Length != 4 ||
				!TryGetMoveDestination(store, out var storeMode, out var storeBase) ||
				storeMode != 5 ||
				storeBase != 7 ||
				(reload.Opcode & 0xF1C0) != 0x2000 ||
				reload.Length != 4 ||
				((reload.Opcode >> 3) & 7) != 5 ||
				(reload.Opcode & 7) != 7 ||
				reload.ExtensionWord != store.ExtensionWord ||
				(store.Opcode & 7) != ((reload.Opcode >> 9) & 7) ||
				!IsReferencedLabelAt(reload.Offset) ||
				IsReferencedLabelAt(store.Offset) ||
				!IsPositiveStackRelease(release) ||
				!dataflow.TryGetFacts(reload.Offset, out var reloadFacts) ||
				reloadFacts.LiveConditionsAfter != M68kConditionCodeSet.None ||
				dataflow.GetAddressAliasBefore(store.Offset, 7).Kind !=
					M68kAddressAliasKind.Stack)
			{
				continue;
			}

			var targetOffset = reload.Offset + reload.Length;
			var target = _buffer.Labels
				.FirstOrDefault(label => label.Value == targetOffset).Key;
			if (target is null)
			{
				target = $"generated:terminal-reload-bypass:{store.Offset:X}";
				var suffix = 0;
				while (_buffer.Labels.ContainsKey(target))
				{
					target = $"generated:terminal-reload-bypass:{store.Offset:X}:{++suffix}";
				}
				_buffer.Labels.Add(target, targetOffset);
			}

			// Dn already contains the value this edge stored, but the store can
			// also publish exception/finally state. Preserve it and insert a
			// fallthrough-only branch around the common reload. Existing labeled
			// cleanup/leave predecessors continue to enter at the shifted reload.
			_buffer.InsertBytes(reload.Offset, 4, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			_buffer.WriteWord(reload.Offset, 0x6000); // BRA.W
			_buffer.WriteWord(reload.Offset + 2, 0);
			_buffer.Branches.Add(new BranchFixup(reload.Offset, target));
			return true;
		}

		return false;
	}

	private bool TryHoistZeroMoveAcrossStackClears(
		M68kInstructionDataflow dataflow)
	{
		if (_clrPolicy == M68kClrPolicy.Always)
		{
			return false;
		}

		var instructions = dataflow.Instructions;
		for (var moveIndex = 1; moveIndex < instructions.Count; moveIndex++)
		{
			var moveQuick = instructions[moveIndex];
			if ((moveQuick.Opcode & 0xF1FF) != 0x7000 ||
				moveQuick.Length != 2 ||
				IsReferencedLabelAt(moveQuick.Offset))
			{
				continue;
			}

			var zeroRegister = (moveQuick.Opcode >> 9) & 7;
			var zeroMask = (ushort)(1 << zeroRegister);
			var clears = new List<M68kEmittedInstruction>();
			for (var cursor = moveIndex - 1;
				cursor >= 0 && moveIndex - cursor <= 8;
				cursor--)
			{
				var candidate = instructions[cursor];
				if (candidate.Opcode == 0x42AF &&
					candidate.Length == 4 &&
					!IsReferencedLabelAt(candidate.Offset))
				{
					clears.Add(candidate);
					continue;
				}

				if (clears.Count == 0 &&
					!IsReferencedLabelAt(candidate.Offset) &&
					dataflow.TryGetFacts(candidate.Offset, out var facts) &&
					!facts.Effects.IsBarrier &&
					(facts.Effects.UsesData & zeroMask) == 0 &&
					(facts.Effects.DefinesData & zeroMask) == 0 &&
					facts.Effects.ReadsConditions == M68kConditionCodeSet.None &&
					facts.Effects.WritesConditions == M68kConditionCodeSet.None &&
					facts.Effects.ReadsMemory == M68kMemorySet.None &&
					facts.Effects.WritesMemory == M68kMemorySet.None)
				{
					continue;
				}

				break;
			}

			if (clears.Count == 0)
			{
				continue;
			}

			var firstOffset = clears[^1].Offset;
			_buffer.RemoveBytes(moveQuick.Offset, moveQuick.Length);
			_buffer.InsertBytes(firstOffset, 2);
			_buffer.WriteWord(firstOffset, moveQuick.Opcode);
			foreach (var clear in clears)
			{
				_buffer.WriteWord(
					clear.Offset + 2,
					0x2F40 | zeroRegister); // MOVE.L Dn,d16(A7)
			}
			return true;
		}

		return false;
	}

	private bool TryReuseZeroRegisterForStackStores(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		var referencedLabelOffsets = _referencedLabelOffsets ?? ReferencedLabelOffsets();
		var addressFixupOffsets = CurrentAddressFixupOffsets();
		var rewrites = new List<(M68kEmittedInstruction Store, int Register)>();
		var selectedOffsets = new HashSet<int>();
		for (var zeroIndex = 0; zeroIndex + 1 < instructions.Count; zeroIndex++)
		{
			var zero = instructions[zeroIndex];
			var zeroRegister = (zero.Opcode & 0xFFF8) == 0x4280 && zero.Length == 2
				? zero.Opcode & 7 // CLR.L Dn
				: (zero.Opcode & 0xF1FF) == 0x7000 && zero.Length == 2
					? (zero.Opcode >> 9) & 7 // MOVEQ #0,Dn
					: -1;
			if (zeroRegister < 0)
			{
				continue;
			}

			var zeroMask = (ushort)(1 << zeroRegister);
			for (var cursor = zeroIndex + 1;
				cursor < instructions.Count && cursor - zeroIndex <= 8;
				cursor++)
			{
				var candidate = instructions[cursor];
				if (referencedLabelOffsets.Contains(candidate.Offset))
				{
					break;
				}

				if (candidate.Opcode is 0x2F7C or 0x2B7C &&
					candidate.Length == 8 &&
					!addressFixupOffsets.Contains(candidate.Offset + 2) &&
					_buffer.ReadLong(candidate.Offset + 2) == 0)
				{
					if (selectedOffsets.Add(candidate.Offset))
					{
						rewrites.Add((candidate, zeroRegister));
					}
					continue;
				}

				if (IsFrameStoreFromDataRegister(candidate, zeroRegister))
				{
					continue;
				}

				if (!dataflow.TryGetFacts(candidate.Offset, out var facts) ||
					candidate.Kind != M68kInstructionKind.Normal ||
					facts.Effects.IsBarrier ||
					(facts.Effects.DefinesData & zeroMask) != 0)
				{
					break;
				}
			}
		}

		for (var index = rewrites.Count - 1; index >= 0; index--)
		{
			var (store, register) = rewrites[index];
			var registerStore = store.Opcode == 0x2F7C
				? 0x2F40 // MOVE.L Dn,d16(A7)
				: 0x2B40; // MOVE.L Dn,d16(A5)
			_buffer.WriteWord(store.Offset, registerStore | register);
			_buffer.RemoveBytes(store.Offset + 2, 4);
		}
		return rewrites.Count != 0;
	}

	private static bool IsFrameStoreFromDataRegister(
		M68kEmittedInstruction instruction,
		int register)
	{
		var size = instruction.Opcode & 0xF000;
		var sourceMode = (instruction.Opcode >> 3) & 7;
		var destinationMode = (instruction.Opcode >> 6) & 7;
		var destinationRegister = (instruction.Opcode >> 9) & 7;
		return instruction.Length == 4 &&
			size is 0x1000 or 0x2000 or 0x3000 &&
			sourceMode == 0 &&
			(instruction.Opcode & 7) == register &&
			destinationMode == 5 &&
			destinationRegister is 5 or 7;
	}

	private static bool IsPositiveStackRelease(M68kEmittedInstruction instruction)
	{
		if ((instruction.Opcode & 0xF1FF) == 0x508F)
		{
			return true; // ADDQ.L #n,A7
		}
		if ((instruction.Opcode & 0xF1FF) is 0xD0FC or 0xD1FC)
		{
			return ((instruction.Opcode >> 9) & 7) == 7;
		}
		return (instruction.Opcode & 0xFFFF) == 0x4FEF &&
			unchecked((short)instruction.ExtensionWord) > 0; // LEA d(A7),A7
	}

	private static bool TryGetMoveDestination(
		M68kEmittedInstruction instruction,
		out int mode,
		out int register)
	{
		mode = (instruction.Opcode >> 6) & 7;
		register = (instruction.Opcode >> 9) & 7;
		return mode is not (0 or 1);
	}

	private bool TryRemoveAliasedRuntimeFrameClear()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var aliasIndex = 1; aliasIndex + 1 < instructions.Count; aliasIndex++)
		{
			var alias = instructions[aliasIndex];
			var frameClear = instructions[aliasIndex + 1];
			if (alias.Opcode != 0x2A4F || // MOVEA.L A7,A5
				alias.Length != 2 ||
				frameClear.Opcode != 0x42AD || // CLR.L d16(A5)
				frameClear.Length != 4 ||
				IsReferencedLabelAt(alias.Offset) ||
				IsReferencedLabelAt(frameClear.Offset))
			{
				continue;
			}

			var matchingStackClear = false;
			for (var clearIndex = aliasIndex - 1; clearIndex >= 0; clearIndex--)
			{
				var stackClear = instructions[clearIndex];
				if (stackClear.Opcode != 0x42AF || // CLR.L d16(A7)
					stackClear.Length != 4 ||
					IsReferencedLabelAt(stackClear.Offset))
				{
					break;
				}

				matchingStackClear |= stackClear.ExtensionWord == frameClear.ExtensionWord;
			}

			if (!matchingStackClear)
			{
				continue;
			}

			_buffer.RemoveBytes(frameClear.Offset, frameClear.Length);
			return true;
		}

		return false;
	}

	private static bool IsInternalBlockInstruction(
		M68kEmittedInstruction instruction,
		int blockStart,
		int blockEnd)
	{
		if (instruction.Kind is M68kInstructionKind.Normal or M68kInstructionKind.Call)
		{
			return true;
		}

		return instruction.TargetOffset is { } targetOffset &&
			targetOffset >= blockStart &&
			targetOffset < blockEnd;
	}

	private bool TryGetTerminalBlockEnd(
		int tailOffset,
		int failureOffset,
		IReadOnlyList<M68kEmittedInstruction> instructions,
		TerminalBlockLookup lookup,
		out int tailEnd)
	{
		tailEnd = 0;
		// This layout expects a failure block followed by its own tail.
		// A backward edge can point at an already shared epilogue in
		// another method. Moving its labels would also retarget distant
		// incoming branches and can put them out of displacement range.
		if (tailOffset <= failureOffset ||
			tailOffset >= NextOffsetAfter(lookup.MethodEndOffsets, failureOffset, int.MaxValue))
			return false;
		var candidateTailEnd = NextOffsetAfter(
			lookup.MethodEndOffsets,
			tailOffset,
			NextOffsetAfter(lookup.LabelOffsets, tailOffset, _buffer.Bytes.Count));
		if (candidateTailEnd <= tailOffset ||
			candidateTailEnd - 2 < tailOffset ||
			_buffer.ReadWord(candidateTailEnd - 2) != 0x4E75 ||
			HasOffsetInRange(lookup.BranchOffsets, failureOffset, candidateTailEnd) ||
			HasOffsetInRange(lookup.AddressOffsets, failureOffset, candidateTailEnd) ||
			HasOffsetInRange(lookup.PcRelativeOffsets, failureOffset, candidateTailEnd))
		{
			return false;
		}

		var instructionIndex = LowerBoundInstruction(instructions, tailOffset);
		var hasTailInstruction = false;
		var lastKind = M68kInstructionKind.Normal;
		for (; instructionIndex < instructions.Count; instructionIndex++)
		{
			var instruction = instructions[instructionIndex];
			if (instruction.Offset >= candidateTailEnd)
			{
				break;
			}
			if (instruction.Kind is not (M68kInstructionKind.Normal or M68kInstructionKind.Return))
			{
				return false;
			}

			hasTailInstruction = true;
			lastKind = instruction.Kind;
		}
		if (!hasTailInstruction || lastKind != M68kInstructionKind.Return)
		{
			return false;
		}

		tailEnd = candidateTailEnd;
		return true;
	}

	private TerminalBlockLookup CreateTerminalBlockLookup()
	{
		var labelOffsets = new int[_buffer.Labels.Count];
		var methodEndOffsets = new List<int>();
		var labelIndex = 0;
		foreach (var label in _buffer.Labels)
		{
			labelOffsets[labelIndex++] = label.Value;
			if (label.Key.EndsWith(":end", StringComparison.Ordinal))
			{
				methodEndOffsets.Add(label.Value);
			}
		}

		var branchOffsets = _buffer.Branches
			.Select(static branch => branch.OpcodeOffset)
			.ToArray();
		var addressOffsets = _buffer.Addresses
			.Select(static address => address.Offset)
			.ToArray();
		var pcRelativeOffsets = _buffer.PcRelative
			.Select(static reference => reference.DisplacementOffset)
			.ToArray();
		var methodEnds = methodEndOffsets.ToArray();
		Array.Sort(methodEnds);
		Array.Sort(labelOffsets);
		Array.Sort(branchOffsets);
		Array.Sort(addressOffsets);
		Array.Sort(pcRelativeOffsets);
		return new TerminalBlockLookup(
			methodEnds,
			labelOffsets,
			branchOffsets,
			addressOffsets,
			pcRelativeOffsets);
	}

	private static int NextOffsetAfter(int[] sortedOffsets, int offset, int fallback)
	{
		var low = 0;
		var high = sortedOffsets.Length;
		while (low < high)
		{
			var middle = low + ((high - low) >> 1);
			if (sortedOffsets[middle] <= offset)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}

		return low < sortedOffsets.Length ? sortedOffsets[low] : fallback;
	}

	private static bool HasOffsetInRange(int[] sortedOffsets, int start, int end)
	{
		var low = 0;
		var high = sortedOffsets.Length;
		while (low < high)
		{
			var middle = low + ((high - low) >> 1);
			if (sortedOffsets[middle] < start)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}

		return low < sortedOffsets.Length && sortedOffsets[low] < end;
	}

	private static int LowerBoundInstruction(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int offset)
	{
		var low = 0;
		var high = instructions.Count;
		while (low < high)
		{
			var middle = low + ((high - low) >> 1);
			if (instructions[middle].Offset < offset)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}

		return low;
	}

	private bool TryGetBranch(int offset, out BranchFixup branch)
	{
		// A successful edit ends the round. Keep the first list entry for each
		// offset, matching the scan below, and discard the lookup in finally.
		if (_addressFixupOffsets is not null)
		{
			if (_roundBranches is null)
			{
				_roundBranches = new(_buffer.Branches.Count);
				foreach (var fixup in _buffer.Branches)
					_roundBranches.TryAdd(fixup.OpcodeOffset, fixup);
			}
			return _roundBranches.TryGetValue(offset, out branch);
		}

		// Direct helper calls outside a round must observe current metadata.
		branch = default;
		for (var index = 0; index < _buffer.Branches.Count; index++)
		{
			if (_buffer.Branches[index].OpcodeOffset == offset)
			{
				branch = _buffer.Branches[index];
				return true;
			}
		}

		return false;
	}

	private bool TryRemoveDataRegisterRoundTrip(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if ((first.Opcode & 0xF1F8) != 0x2000 ||
				first.Length != 2 ||
				(second.Opcode & 0xF1F8) != 0x2000 ||
				second.Length != 2 ||
				IsReferencedLabelAt(second.Offset))
			{
				continue;
			}

			var sourceRegister = first.Opcode & 7;
			var temporaryRegister = (first.Opcode >> 9) & 7;
			if (sourceRegister == temporaryRegister ||
				(second.Opcode & 7) != temporaryRegister ||
				((second.Opcode >> 9) & 7) != sourceRegister ||
				!dataflow.TryGetFacts(second.Offset, out var facts))
			{
				continue;
			}

			var temporaryRemainsLive = IsDataRegisterReadBeforeOverwrite(
				instructions,
				index + 2,
				temporaryRegister,
				dataflow);
			if (!temporaryRemainsLive &&
				!IsReferencedLabelAt(first.Offset) &&
				facts.LiveConditionsAfter == M68kConditionCodeSet.None)
			{
				MoveLabelsToOffset(
					first.Offset + first.Length,
					second.Offset + second.Length,
					first.Offset);
				_buffer.RemoveBytes(second.Offset, second.Length);
				_buffer.RemoveBytes(first.Offset, first.Length);
			}
			else if (!temporaryRemainsLive &&
				!IsReferencedLabelAt(first.Offset))
			{
				_buffer.WriteWord(
					first.Offset,
					(ushort)(0x4A80 | sourceRegister)); // TST.L Dn
				_buffer.RemoveBytes(second.Offset, second.Length);
			}
			else
			{
				// Both moves publish the same long value and therefore the same
				// N/Z/V/C flags. Keep the first copy when its destination remains
				// live, but do not copy the unchanged value back to its source.
				_buffer.RemoveBytes(second.Offset, second.Length);
			}

			return true;
		}

		return false;
	}

	private bool TryRemoveCrossBankRoundTrip(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if (first.Length != 2 ||
				second.Length != 2 ||
				IsReferencedLabelAt(second.Offset) ||
				!dataflow.TryGetFacts(first.Offset, out var firstFacts) ||
				!dataflow.TryGetFacts(second.Offset, out var secondFacts))
			{
				continue;
			}

			// MOVEA.L Dn,An; MOVE.L An,Dn copies a value out and immediately
			// copies the unchanged value back. Only the address copy and the final
			// MOVE condition codes can be observable.
			if ((first.Opcode & 0xF1F8) == 0x2040 &&
				(second.Opcode & 0xF1F8) == 0x2008)
			{
				var dataRegister = first.Opcode & 7;
				var addressRegister = first.Opcode >> 9 & 7;
				if ((second.Opcode & 7) != addressRegister ||
					(second.Opcode >> 9 & 7) != dataRegister)
				{
					continue;
				}

				var addressLive =
					(secondFacts.LiveAddressAfter & (1 << addressRegister)) != 0;
				var conditionsLive =
					(secondFacts.Effects.WritesConditions &
					 secondFacts.LiveConditionsAfter) != M68kConditionCodeSet.None;
				if (addressLive)
				{
					if (conditionsLive)
					{
						continue;
					}
					_buffer.RemoveBytes(second.Offset, second.Length);
					return true;
				}

				if (IsReferencedLabelAt(first.Offset))
				{
					continue;
				}
				if (conditionsLive)
				{
					_buffer.WriteWord(
						first.Offset,
						(ushort)(0x4A80 | dataRegister)); // TST.L Dn
					_buffer.RemoveBytes(second.Offset, second.Length);
				}
				else
				{
					_buffer.RemoveBytes(second.Offset, second.Length);
					_buffer.RemoveBytes(first.Offset, first.Length);
				}
				return true;
			}

			// MOVE.L An,Dn; MOVEA.L Dn,An writes the original address value back.
			// The second instruction has no flag effect and is always redundant; the
			// first remains when its data result or MOVE condition codes are observed.
			if ((first.Opcode & 0xF1F8) == 0x2008 &&
				(second.Opcode & 0xF1F8) == 0x2040)
			{
				var addressRegister = first.Opcode & 7;
				var dataRegister = first.Opcode >> 9 & 7;
				if ((second.Opcode & 7) != dataRegister ||
					(second.Opcode >> 9 & 7) != addressRegister)
				{
					continue;
				}

				var dataLive =
					(secondFacts.LiveDataAfter & (1 << dataRegister)) != 0;
				var conditionsLive =
					(firstFacts.Effects.WritesConditions &
					 secondFacts.LiveConditionsAfter) != M68kConditionCodeSet.None;
				if (!dataLive && !conditionsLive &&
					!IsReferencedLabelAt(first.Offset))
				{
					_buffer.RemoveBytes(second.Offset, second.Length);
					_buffer.RemoveBytes(first.Offset, first.Length);
				}
				else
				{
					_buffer.RemoveBytes(second.Offset, second.Length);
				}
				return true;
			}
		}

		return false;
	}

	private bool TryForwardDataRegisterCopyChain(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if ((first.Opcode & 0xF1F8) != 0x2000 ||
				first.Length != 2 ||
				(second.Opcode & 0xF1F8) != 0x2000 ||
				second.Length != 2 ||
				IsReferencedLabelAt(second.Offset) ||
				!dataflow.TryGetFacts(second.Offset, out var facts))
			{
				continue;
			}

			var source = first.Opcode & 7;
			var temporary = (first.Opcode >> 9) & 7;
			var destination = (second.Opcode >> 9) & 7;
			if (source == temporary ||
				(second.Opcode & 7) != temporary ||
				destination == source ||
				destination == temporary ||
				(facts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// Both MOVEs publish the same value and condition codes. Write it to
			// the final destination directly when the temporary dies here.
			_buffer.WriteWord(
				first.Offset,
				0x2000 | (destination << 9) | source);
			_buffer.RemoveBytes(second.Offset, second.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveRepeatedLea()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if ((first.Opcode & 0xF1F8) != 0x41D0 ||
				((first.Opcode >> 9) & 7) == (first.Opcode & 7) ||
				first.Length != second.Length ||
				first.Opcode != second.Opcode ||
				first.ExtensionWord != second.ExtensionWord ||
				first.ExtensionLong != second.ExtensionLong ||
				IsReferencedLabelAt(second.Offset))
			{
				continue;
			}

			// LEA does not alter condition codes. Repeating the exact same address
			// calculation into the same register has no observable effect.
			_buffer.RemoveBytes(second.Offset, second.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldZeroDisplacementLeaToDataMove(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var lea = instructions[index];
			var move = instructions[index + 1];
			var leaMode = (lea.Opcode >> 3) & 7;
			if ((lea.Opcode & 0xF1C0) != 0x41C0 ||
				leaMode is not (2 or 5) ||
				(leaMode == 5 && (lea.Length != 4 || lea.ExtensionWord != 0)) ||
				(leaMode == 2 && lea.Length != 2) ||
				(move.Opcode & 0xF1F8) != 0x2008 ||
				move.Length != 2 ||
				IsReferencedLabelAt(move.Offset) ||
				!dataflow.TryGetFacts(move.Offset, out var facts))
			{
				continue;
			}

			var temporaryAddress = (lea.Opcode >> 9) & 7;
			if ((move.Opcode & 7) != temporaryAddress ||
				(facts.LiveAddressAfter & (1 << temporaryAddress)) != 0)
			{
				continue;
			}

			var sourceAddress = lea.Opcode & 7;
			var destinationData = (move.Opcode >> 9) & 7;
			_buffer.WriteWord(
				lea.Offset,
				(ushort)(0x2008 | (destinationData << 9) | sourceAddress));
			_buffer.RemoveBytes(lea.Offset + 2, lea.Length - 2 + move.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldLeaToAddressRegisterMove(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var lea = instructions[index];
			var moveAddress = instructions[index + 1];
			if ((lea.Opcode & 0xF1C0) != 0x41C0 ||
				(moveAddress.Opcode & 0xF1F8) is not (0x2048 or 0x41D0) ||
				moveAddress.Length != 2 ||
				!CanForwardLoadedRegister(instructions, index, dataflow) ||
				RisksLoopPadding(moveAddress.Offset + 2, 2) ||
				!dataflow.TryGetFacts(moveAddress.Offset, out var moveFacts))
			{
				continue;
			}

			var temporary = (lea.Opcode >> 9) & 7;
			if (temporary == 7 || (moveAddress.Opcode & 7) != temporary ||
				((moveAddress.Opcode >> 9) & 7) == 7 ||
				((moveAddress.Opcode >> 9) & 7) != temporary &&
					(moveFacts.LiveAddressAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			var destination = (moveAddress.Opcode >> 9) & 7;
			_buffer.WriteWord(
				lea.Offset,
				(ushort)((lea.Opcode & 0xF1FF) | (destination << 9)));
			_buffer.RemoveBytes(moveAddress.Offset, moveAddress.Length);
			return true;
		}

		return false;
	}

	private bool TryForwardAddressToDataCopyChain(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if ((first.Opcode & 0xF1F8) != 0x2008 ||
				first.Length != 2 ||
				(second.Opcode & 0xF1F8) != 0x2000 ||
				second.Length != 2 ||
				IsReferencedLabelAt(second.Offset) ||
				!dataflow.TryGetFacts(second.Offset, out var facts))
			{
				continue;
			}

			var temporary = (first.Opcode >> 9) & 7;
			var destination = (second.Opcode >> 9) & 7;
			if ((second.Opcode & 7) != temporary ||
				destination == temporary ||
				(facts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// Both long MOVEs publish the same N/Z/V/C state. Move the address
			// directly to the final data register when the temporary dies here.
			_buffer.WriteWord(
				first.Offset,
				(ushort)(0x2008 | (destination << 9) | (first.Opcode & 7)));
			_buffer.RemoveBytes(second.Offset, second.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveDeadAddressRegisterCopyBeforeBranch(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if ((instruction.Opcode & 0xF1F8) != 0x2040 ||
				instruction.Length != 2 ||
				instructions[index + 1].Kind != M68kInstructionKind.ConditionalBranch ||
				HasInternalLabel(instruction))
			{
				continue;
			}

			var addressRegister = (instruction.Opcode >> 9) & 7;
			if (IsAddressRegisterReadBeforeOverwrite(
				instructions,
				index + 1,
				addressRegister,
				dataflow))
			{
				continue;
			}

			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldDataRegisterExchange(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			var third = instructions[index + 2];
			if ((first.Opcode & 0xF1F8) != 0x2000 ||
				first.Length != 2 ||
				(second.Opcode & 0xF1F8) != 0x2000 ||
				second.Length != 2 ||
				(third.Opcode & 0xF1F8) != 0x2000 ||
				third.Length != 2 ||
				HasLabelAt(second.Offset) ||
				HasLabelAt(third.Offset) ||
				!dataflow.TryGetFacts(third.Offset, out var facts))
			{
				continue;
			}

			var firstSource = first.Opcode & 7;
			var temporary = (first.Opcode >> 9) & 7;
			var secondSource = second.Opcode & 7;
			var secondDestination = (second.Opcode >> 9) & 7;
			var thirdSource = third.Opcode & 7;
			var thirdDestination = (third.Opcode >> 9) & 7;
			if (firstSource == temporary ||
				firstSource == secondSource ||
				secondDestination != firstSource ||
				thirdSource != temporary ||
				thirdDestination != secondSource ||
				temporary == secondSource ||
				(facts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			_buffer.WriteWord(
				first.Offset,
				(ushort)(0xC140 | (firstSource << 9) | secondSource)); // EXG Dn,Dm
			if (facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				// EXG does not affect CCR, whereas the final MOVE.L did. TST.L on the
				// final destination recreates its exact N/Z/V/C state and preserves X.
				_buffer.WriteWord(second.Offset, (ushort)(0x4A80 | secondSource));
				_buffer.RemoveBytes(third.Offset, third.Length);
			}
			else
			{
				_buffer.RemoveBytes(second.Offset, second.Length);
				_buffer.RemoveBytes(third.Offset - second.Length, third.Length);
			}
			return true;
		}

		return false;
	}

	// A root tail transfer can pass a load directly in D0/D1. In a
	// whole-image analysis MOVEM in the callee can look like a use of
	// the incoming temporary. The explicit ABI includes every argument,
	// reserved register and caller-owned value that must survive.
	private bool TryLoadTailArgument(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow)
	{
		var copy = code[i];
		var tail = code[i + 1];
		int reg = copy.Opcode >> 9 & 7, temp = copy.Opcode & 7;
		if (reg > 1 || temp < 2 || copy.Offset + 2 != tail.Offset ||
			tail.Kind != M68kInstructionKind.UnconditionalBranch || tail.ExternalTarget ||
			tail.TargetOffset == null || HasControlTransferAddend(tail) ||
			!_assembler.TryGetInstructionEffects(tail.Offset, out var abi) || !abi.IsRegisterTailCall ||
			(abi.UsesData & (1 << reg | 1 << temp)) != 1 << reg ||
			abi.ReadsConditions != M68kConditionCodeSet.None || RisksLoopPadding(tail.Offset, 2)) return false;

		for (int j = i - 1; j >= 0 && j >= i - 6; j--)
		{
			var op = code[j];
			if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return false;
			if ((op.Opcode & 0xFFC0) == (0x2000 | temp << 9) && ((op.Opcode & 0x38) is 0x10 or 0x28 || (op.Opcode & 0x3F) is 0x38 or 0x39))
			{
				if (!CanRewriteRegisterWindow(code, j, i, flow)) return false;
				_buffer.WriteWord(op.Offset, (op.Opcode & 0xF1FF) | reg << 9);
				MoveLabelsToOffset(copy.Offset, tail.Offset, tail.Offset);
				_buffer.RemoveBytes(copy.Offset, 2);
				return true;
			}
			if (((f.Effects.UsesData | f.Effects.DefinesData) & (1 << reg | 1 << temp)) != 0) break;
		}
		return false;
	}

	// Several direct calls can share these tiny leaves. Recognize
	// independent copy/update/return sequences in a single backwards
	// sweep so they never displace a rewrite in a hotter caller.
	private int FoldLeafRegisterUpdates(M68kInstructionDataflow flow)
	{
		var code = flow.Instructions;
		int count = 0;
		for (int i = code.Count - 2; i >= 0; i--)
		{
			var copy = code[i];
			if ((copy.Opcode & 0xF1F8) != 0x2000) continue;
			if (TryLoadTailArgument(code, i, flow))
			{
				count++;
				continue;
			}
			if (i + 3 >= code.Count || code[i + 3].Opcode != 0x4E75 ||
				i != 0 && _buffer.Labels.MethodEndAtOrBefore(copy.Offset) != copy.Offset) continue;
			int source = copy.Opcode & 7, temp = copy.Opcode >> 9 & 7;
			var back = code[i + 2];
			if (source != temp && back.Opcode == (0x2000 | source << 9 | temp) &&
				flow.TryGetFacts(back.Offset, out var output) &&
				TryRedirectUnaryUpdate(code, i, flow, output, source, temp))
			{
				count++;
				i -= 3;
			}
		}
		return count;
	}

	// A full copy out and back around a single-register operation
	// updates the source in place, even for a byte or word change.
	// Retain the final full-width MOVE if its flags or copy are needed.
	private bool TryRedirectUnaryUpdate(IReadOnlyList<M68kEmittedInstruction> code, int i,
		M68kInstructionDataflow flow, M68kInstructionDataflowFacts output, int source, int temp)
	{
		var operation = code[i + 1];
		int op = operation.Opcode, size = op >> 6 & 3;
		bool unary = (op & 0xFFF8) is 0x4840 or 0x4880 or 0x48C0 or 0x49C0; // SWAP, EXT
		if ((op & 7) != temp || !unary && (size == 3 ||
			(op & 0xF038) != 0x5000 && (op & 0xF020) != 0xE000 &&
			(op & 0xFF38) is not (0x4400 or 0x4600 or 0x0000 or 0x0200 or 0x0400 or 0x0600 or 0x0A00)) ||
			!CanRewriteRegisterWindow(code, i, i + 2, flow) ||
			!flow.TryGetFacts(operation.Offset, out var facts) || facts.Effects.IsBarrier ||
			facts.Effects.DefinesData != 1 << temp || (facts.Effects.UsesData & ~(1 << temp)) != 0)
			return false;
		var live = output.LiveConditionsAfter;
		bool keep = (output.LiveDataAfter & (1 << temp)) != 0 ||
			(live & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0 ||
			(size != 2 || unary) && (live & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0;
		int last = code[i + 2].Offset, start = code[i].Offset;
		if (keep && RisksLoopPadding(last + 2, 2)) return false;
		_buffer.WriteWord(operation.Offset, (op & ~7) | source);
		if (keep) _buffer.WriteWord(last, 0x2000 | temp << 9 | source);
		else
		{
			MoveLabelsToOffset(last, last + 2, last + 2);
			_buffer.RemoveBytes(last, 2);
		}
		MoveLabelsToOffset(start, start + 2, start + 2);
		_buffer.RemoveBytes(start, 2);
		return true;
	}

	private bool TryFoldDataRegisterCopyUpdate(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var copy = instructions[index];
			var arithmetic = instructions[index + 1];
			var copyBack = instructions[index + 2];
			if ((copy.Opcode & 0xF1F8) != 0x2000 ||
				copy.Length != 2 ||
				(copyBack.Opcode & 0xF1F8) != 0x2000 ||
				copyBack.Length != 2 ||
				IsReferencedLabelAt(arithmetic.Offset) ||
				IsReferencedLabelAt(copyBack.Offset) ||
				!dataflow.TryGetFacts(copyBack.Offset, out var facts))
			{
				continue;
			}

			var source = copy.Opcode & 7;
			var temporary = (copy.Opcode >> 9) & 7;
			var temporaryRemainsLive =
				(facts.LiveDataAfter & (1 << temporary)) != 0;
			if (source == temporary ||
				(copyBack.Opcode & 7) != temporary ||
				((copyBack.Opcode >> 9) & 7) != source)
			{
				continue;
			}

			var registerDestinationOperation = arithmetic.Opcode & 0xF1F8;
			var isRegisterDestination = registerDestinationOperation is
				0xD080 or 0x9080 or 0x8080 or 0xC080;
			var isEor = (arithmetic.Opcode & 0xF1F8) == 0xB180;
			if (arithmetic.Length != 2 ||
				isRegisterDestination && ((arithmetic.Opcode >> 9) & 7) != temporary ||
				isEor && (arithmetic.Opcode & 7) != temporary ||
				!isRegisterDestination && !isEor)
			{
				continue;
			}

			var isAddOrSubtract = registerDestinationOperation is 0xD080 or 0x9080;
			if (!temporaryRemainsLive &&
				isAddOrSubtract &&
				(facts.LiveConditionsAfter &
				 (M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) != 0)
			{
				continue;
			}

			var operand = isEor
				? (arithmetic.Opcode >> 9) & 7
				: arithmetic.Opcode & 7;
			if (operand == temporary)
			{
				operand = source;
			}
			var replacement = isEor
				? (ushort)((arithmetic.Opcode & 0xF1F8) | (operand << 9) | source)
				: (ushort)((arithmetic.Opcode & 0xF1F8) | (source << 9) | operand);
			_buffer.WriteWord(copy.Offset, replacement);
			if (temporaryRemainsLive)
			{
				_buffer.WriteWord(
					arithmetic.Offset,
					(ushort)(0x2000 | (temporary << 9) | source));
				_buffer.RemoveBytes(copyBack.Offset, copyBack.Length);
			}
			else
			{
				_buffer.RemoveBytes(copyBack.Offset, copyBack.Length);
				_buffer.RemoveBytes(arithmetic.Offset, arithmetic.Length);
			}
			return true;
		}

		return false;
	}

	private bool IsDataRegisterReadBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow,
		bool treatReturnAsRead = false)
	{
		var mask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				return treatReturnAsRead || ReturnUsesRegister(instruction.Offset, register, address: false);
			}
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier &&
				instruction.Kind is not (M68kInstructionKind.ConditionalBranch or
					M68kInstructionKind.Dbcc or
					M68kInstructionKind.UnconditionalBranch))
			{
				return true;
			}
			if ((facts.Effects.UsesData & mask) != 0)
			{
				return true;
			}
			if ((facts.Effects.DefinesData & mask) != 0)
			{
				return false;
			}
			if (instruction.Kind is M68kInstructionKind.ConditionalBranch or
				M68kInstructionKind.Dbcc &&
				IsBranchTargetReadBeforeOverwrite(
					instructions,
					instruction.TargetOffset,
					register,
					addressRegister: false,
					dataflow))
			{
				return true;
			}
			if (instruction.Kind == M68kInstructionKind.UnconditionalBranch)
			{
				return IsBranchTargetReadBeforeOverwrite(
					instructions,
					instruction.TargetOffset,
					register,
					addressRegister: false,
					dataflow);
			}
		}

		return false;
	}

	private bool TryForwardAddressRegisterBase(M68kInstructionDataflow dataflow)
	{
		if (TryForwardLeaToMemoryLoad(dataflow) ||
			TryForwardLeaToMemoryStore(dataflow))
		{
			return true;
		}

		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var copy = instructions[index];
			var memory = instructions[index + 1];
			if ((copy.Opcode & 0xF1F8) != 0x2048 ||
				copy.Length != 2 ||
				IsReferencedLabelAt(memory.Offset) ||
				!dataflow.TryGetFacts(memory.Offset, out var facts))
			{
				continue;
			}
			var source = copy.Opcode & 7;
			var temporary = (copy.Opcode >> 9) & 7;
			if (source > 6 || temporary > 6 || source == temporary ||
				IsAddressRegisterReadBeforeOverwrite(
					instructions,
					index + 2,
					temporary,
					dataflow))
			{
				continue;
			}

			var opcode = memory.Opcode;
			var sizeCode = (opcode >> 12) & 0xF;
			if (sizeCode is not (1 or 2 or 3))
			{
				continue;
			}
			var sourceMode = (opcode >> 3) & 7;
			var destinationMode = (opcode >> 6) & 7;
			if (sourceMode is 2 or 5 or 6 && (opcode & 7) == temporary)
			{
				opcode = (ushort)((opcode & ~7) | source);
			}
			else if (destinationMode is 2 or 5 or 6 &&
				((opcode >> 9) & 7) == temporary)
			{
				opcode = (ushort)((opcode & ~(7 << 9)) | (source << 9));
			}
			else
			{
				continue;
			}

			_buffer.WriteWord(memory.Offset, opcode);
			MoveLabelsToOffset(copy.Offset, memory.Offset, copy.Offset);
			_buffer.RemoveBytes(copy.Offset, copy.Length);
			return true;
		}
		return false;
	}

	private bool TryFoldBaseIndexMemoryAccess(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var copyIndex = 0; copyIndex + 2 < instructions.Count; copyIndex++)
		{
			var copy = instructions[copyIndex];
			if ((copy.Opcode & 0xF1F8) != 0x2048 || // MOVEA.L An,Atemp
				copy.Length != 2)
			{
				continue;
			}

			var baseRegister = copy.Opcode & 7;
			var temporary = copy.Opcode >> 9 & 7;
			if (baseRegister == 7 ||
				temporary == 7 ||
				baseRegister == temporary)
			{
				continue;
			}

			// Generated argument/value setup can sit between the base copy and ADDA.
			// Search only a small local window and leave those independent instructions
			// in their original order.
			var lastAddIndex = Math.Min(copyIndex + 3, instructions.Count - 2);
			for (var addIndex = copyIndex + 1;
				addIndex <= lastAddIndex;
				addIndex++)
			{
				var add = instructions[addIndex];
				var access = instructions[addIndex + 1];
				var addUsesDataIndex = (add.Opcode & 0xF1F8) == 0xD1C0;
				var addUsesAddressIndex = (add.Opcode & 0xF1F8) == 0xD1C8;
				var sizeCode = (access.Opcode >> 12) & 0x0F;
				var sourceMode = (access.Opcode >> 3) & 7;
				var sourceRegister = access.Opcode & 7;
				var destinationMode = (access.Opcode >> 6) & 7;
				var destinationRegister = (access.Opcode >> 9) & 7;
				if ((!addUsesDataIndex && !addUsesAddressIndex) || // ADDA.L Rn,Atemp
					add.Length != 2 ||
					(add.Opcode >> 9 & 7) != temporary ||
					sizeCode is not (1 or 2 or 3) ||
					IsReferencedLabelAt(add.Offset) ||
					IsReferencedLabelAt(access.Offset) ||
					HasInternalLabel(access) ||
					!dataflow.TryGetFacts(access.Offset, out var accessFacts) ||
					!InterveningInstructionsPreserveBaseIndexAddress(
						instructions,
						copyIndex + 1,
						addIndex,
						temporary,
						baseRegister,
						dataflow))
				{
					continue;
				}

				var indexRegister = add.Opcode & 7;
				var isLoad = sourceMode == 2 &&
					sourceRegister == temporary &&
					(destinationMode == 0 ||
						(destinationMode == 1 && sizeCode == 2));
				var registerStore = destinationMode == 2 &&
					destinationRegister == temporary &&
					(sourceMode == 0 || (sourceMode == 1 && sizeCode == 2)) &&
					access.Length == 2;
				var stackStore = destinationMode == 2 &&
					destinationRegister == temporary &&
					sourceRegister == 7 &&
					((sourceMode == 2 && access.Length == 2) ||
						(sourceMode == 5 && access.Length == 4));
				if ((addUsesAddressIndex && indexRegister == temporary) ||
					(!isLoad && !registerStore && !stackStore) ||
					(isLoad && destinationMode == 1 &&
						destinationRegister == temporary) ||
					(registerStore && sourceMode == 1 &&
						sourceRegister == temporary) ||
					((accessFacts.LiveAddressAfter & (1 << temporary)) != 0 &&
					 IsLinearAddressRegisterReadBeforeOverwrite(
						 instructions,
						 addIndex + 2,
						 temporary,
						 dataflow)))
				{
					continue;
				}

				// The brief indexed mode performs the same full-width addition. MOVEA
				// and ADDA do not touch flags, while the indexed MOVE retains the access's
				// condition-code and source-before-destination behavior.
				var replacement = isLoad
					? (ushort)((access.Opcode & ~0x3F) | (6 << 3) | baseRegister)
					: (ushort)((access.Opcode & 0xF03F) |
						(baseRegister << 9) | (6 << 6));
				var sourceExtensionBytes = stackStore && sourceMode == 5 ? 2 : 0;
				var extensionOffset = access.Offset + 2 + sourceExtensionBytes;
				// Grow the access instruction before the following instruction. Its
				// entry labels and the access's end anchors must skip the new extension.
				_buffer.InsertBytes(extensionOffset, 2,
					shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
				_buffer.WriteWord(access.Offset, replacement);
				_buffer.WriteWord(
					extensionOffset,
					(ushort)((addUsesAddressIndex ? 0x8000 : 0) |
						(indexRegister << 12) | 0x0800)); // Rn.L, scale 1, d8=0
				_buffer.RemoveBytes(add.Offset, add.Length);
				_buffer.RemoveBytes(copy.Offset, copy.Length);
				return true;
			}
		}

		return false;
	}

	private bool IsLinearAddressRegisterReadBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var registerMask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			// Compiler-internal anchors with no incoming reference are not control-flow
			// merges. Only a referenced label ends this linear liveness proof.
			if (IsReferencedLabelAt(instruction.Offset) ||
				instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				return true;
			}

			// Require a concrete full overwrite on this linear path. Unknown
			// opcodes conservatively report every address register as used.
			if ((facts.Effects.UsesAddress & registerMask) != 0)
			{
				return true;
			}
			if ((facts.Effects.DefinesAddress & registerMask) != 0)
			{
				return !IsKnownFullAddressRegisterOverwrite(
					instruction,
					register);
			}
		}

		return true;
	}

	private static bool IsKnownFullAddressRegisterOverwrite(
		M68kEmittedInstruction instruction,
		int register)
	{
		var opcode = instruction.Opcode;
		return (opcode & 0xF1C0) == 0x2040 && // MOVEA.[WL] <ea>,An
			((opcode >> 9) & 7) == register ||
			(opcode & 0xF1C0) == 0x41C0 && // LEA <ea>,An
				((opcode >> 9) & 7) == register;
	}

	private bool InterveningInstructionsPreserveBaseIndexAddress(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int endIndex,
		int temporary,
		int baseRegister,
		M68kInstructionDataflow dataflow)
	{
		var temporaryMask = (ushort)(1 << temporary);
		var baseMask = (ushort)(1 << baseRegister);
		for (var index = startIndex; index < endIndex; index++)
		{
			var instruction = instructions[index];
			if (IsReferencedLabelAt(instruction.Offset) ||
				instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier ||
				facts.Effects.StackDelta is not (null or 0) ||
				facts.Effects.ReadsMemory != M68kMemorySet.None ||
				facts.Effects.WritesMemory != M68kMemorySet.None ||
				(facts.Effects.UsesAddress & temporaryMask) != 0 ||
				(facts.Effects.DefinesAddress &
				 (temporaryMask | baseMask)) != 0)
			{
				return false;
			}
		}

		return true;
	}

	private bool TryForwardLeaToMemoryLoad(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var lea = instructions[index];
			var load = instructions[index + 1];
			var leaMode = lea.Opcode >> 3 & 7;
			var loadMode = load.Opcode >> 3 & 7;
			if ((lea.Opcode & 0xF1C0) != 0x41C0 ||
				leaMode is not (2 or 5) ||
				lea.Length != (leaMode == 2 ? 2 : 4) ||
				loadMode is not (2 or 5) ||
				load.Length < (loadMode == 2 ? 2 : 4) ||
				((load.Opcode >> 12) & 0xF) is not (1 or 2 or 3) ||
				IsReferencedLabelAt(load.Offset))
			{
				continue;
			}

			var addressRegister = (lea.Opcode >> 9) & 7;
			var destinationMode = load.Opcode >> 6 & 7;
			var destinationRegister = load.Opcode >> 9 & 7;
			if (addressRegister == 7 ||
				(load.Opcode & 7) != addressRegister ||
				destinationMode != 0 &&
				(destinationMode != 1 || (load.Opcode >> 12) != 2) &&
				!IsAlterableMemoryDestination(destinationMode, destinationRegister) ||
				DestinationUsesAddressRegister(load, destinationMode,
					destinationRegister, addressRegister) ||
				!dataflow.TryGetFacts(load.Offset, out _) ||
				IsAddressRegisterReadBeforeOverwrite(
					instructions,
					index + 2,
					addressRegister,
					dataflow))
			{
				continue;
			}

			var baseRegister = lea.Opcode & 7;
			var displacement = (leaMode == 5 ? (short)lea.ExtensionWord : 0) +
				(loadMode == 5 ? (short)load.ExtensionWord : 0);
			if (displacement is < short.MinValue or > short.MaxValue)
			{
				continue;
			}
			var replacementMode = displacement == 0 ? 2 : 5;
			var replacement = (ushort)((load.Opcode & ~0x3F) |
				(replacementMode << 3) | baseRegister);
			var originalSourceExtensionBytes = loadMode == 5 ? 2 : 0;
			var destinationExtensionBytes = load.Length - 2 -
				originalSourceExtensionBytes;
			var destinationExtensions = new ushort[destinationExtensionBytes / 2];
			for (var extension = 0; extension < destinationExtensions.Length;
				extension++)
			{
				destinationExtensions[extension] = _buffer.ReadWord(load.Offset + 2 +
					originalSourceExtensionBytes + extension * 2);
			}
			_buffer.WriteWord(lea.Offset, replacement);
			var replacementLength = 2;
			if (replacementMode == 5)
			{
				_buffer.WriteWord(lea.Offset + 2, unchecked((ushort)displacement));
				replacementLength = 4;
			}
			for (var extension = 0; extension < destinationExtensions.Length;
				extension++)
			{
				_buffer.WriteWord(lea.Offset + replacementLength,
					destinationExtensions[extension]);
				replacementLength += 2;
			}
			var originalEnd = load.Offset + load.Length;
			_buffer.RemoveBytes(lea.Offset + replacementLength,
				originalEnd - lea.Offset - replacementLength);
			return true;
		}

		return false;
	}

	private bool TryForwardLeaToMemoryStore(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var lea = instructions[index];
			var leaMode = lea.Opcode >> 3 & 7;
			if ((lea.Opcode & 0xF1C0) != 0x41C0 ||
				leaMode is not (2 or 5) ||
				lea.Length != (leaMode == 2 ? 2 : 4))
			{
				continue;
			}

			var temporary = lea.Opcode >> 9 & 7;
			var baseRegister = lea.Opcode & 7;
			if (temporary == 7 || temporary == baseRegister)
			{
				continue;
			}
			var temporaryMask = (ushort)(1 << temporary);
			var baseMask = (ushort)(1 << baseRegister);
			var lastStoreIndex = Math.Min(index + 3, instructions.Count - 1);
			for (var storeIndex = index + 1; storeIndex <= lastStoreIndex;
				storeIndex++)
			{
				var store = instructions[storeIndex];
				var storeMode = store.Opcode >> 6 & 7;
				var sourceMode = store.Opcode >> 3 & 7;
				if (((store.Opcode >> 12) & 0xF) is not (1 or 2 or 3) ||
					storeMode is not (2 or 5) ||
					sourceMode is not (0 or 1) ||
					(store.Opcode >> 9 & 7) != temporary ||
					(sourceMode == 1 && (store.Opcode & 7) == temporary) ||
					IsReferencedLabelAt(store.Offset) ||
					!dataflow.TryGetFacts(store.Offset, out var storeFacts) ||
					// Generated diagnostic positions do not enter the store.
					// Referenced positions and return sites still block folding.
					HasNamedEntry(lea.Offset, store.Offset + store.Length, allowGeneratedMarkers: true) ||
					_assembler.HasReturnAddressInRange(lea.Offset + 1, store.Offset + store.Length) ||
					!PlainOperand(lea) || !PlainOperand(store) ||
					!CanFoldAcrossUnreferencedIlLabels(lea.Offset, store.Offset + store.Length, true) ||
					!InterveningInstructionsPreserveLeaBase(
						instructions,
						index + 1,
						storeIndex,
						temporaryMask,
						baseMask,
						dataflow))
				{
					continue;
				}

				var displacement =
					(leaMode == 5 ? (short)lea.ExtensionWord : 0) +
					(storeMode == 5 ? (short)store.ExtensionWord : 0);
				// A following call is a barrier for the linear walk. For
				// a frame alias use the proven call effects on all paths.
				var deadFrameBase = baseRegister == 7 && (storeFacts.LiveAddressAfter & temporaryMask) == 0;
				if (displacement is < short.MinValue or > short.MaxValue ||
					(storeMode == 2 && displacement != 0) ||
					!deadFrameBase && IsAddressRegisterReadBeforeOverwrite(
						instructions,
						storeIndex + 1,
						temporary,
						dataflow))
				{
					continue;
				}

				var replacement = (ushort)((store.Opcode & ~(7 << 9)) |
					(baseRegister << 9));
				_buffer.WriteWord(store.Offset, replacement);
				if (storeMode == 5)
				{
					_buffer.WriteWord(store.Offset + 2,
						unchecked((ushort)displacement));
				}
				MoveLabelsToOffset(lea.Offset, instructions[index + 1].Offset,
					lea.Offset);
				_buffer.RemoveBytes(lea.Offset, lea.Length);
				return true;
			}
		}

		return false;
	}

	private bool InterveningInstructionsPreserveLeaBase(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int endIndex,
		ushort temporaryMask,
		ushort baseMask,
		M68kInstructionDataflow dataflow)
	{
		for (var index = startIndex; index < endIndex; index++)
		{
			var instruction = instructions[index];
			if (IsReferencedLabelAt(instruction.Offset) ||
				instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier ||
				facts.Effects.StackDelta is not (null or 0) ||
				(facts.Effects.UsesAddress & temporaryMask) != 0 ||
				(facts.Effects.DefinesAddress &
					(temporaryMask | baseMask)) != 0)
			{
				return false;
			}
		}
		return true;
	}

	// ABI setup can separate a MOVEA and its inverse by argument
	// pushes. MOVEA preserves all flags. Reads of the temporary keep
	// the initial copy, but neither address may have been reassigned.
	private bool TryRemoveAddressRegisterRoundTrip(M68kInstructionDataflow flow)
	{
		var code = ExecutableCandidates(flow);
		for (int i = 0; i + 1 < code.Count; i++)
		{
			var first = code[i];
			int source = first.Opcode & 7, temp = first.Opcode >> 9 & 7;
			if ((first.Opcode & 0xF1F8) != 0x2048 || first.Length != 2 || source == 7 ||
				temp == 7 || temp == source || !PlainOperand(first)) continue;
			bool used = false;
			for (int j = i + 1; j < code.Count && j <= i + 6; j++)
			{
				var op = code[j];
				if (!PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier)
					break;
				if (op.Opcode == (0x2048 | source << 9 | temp))
				{
					if (!CanRewriteRegisterWindow(code, i, j, flow)) break;
					bool keep = used || (facts.LiveAddressAfter & (1 << temp)) != 0 ||
						IsAddressRegisterReadBeforeOverwrite(code, j + 1, temp, flow);
					if (keep && RisksLoopPadding(op.Offset + 2, 2)) break;
					MoveLabelsToOffset(op.Offset, op.Offset + 2, op.Offset + 2);
					_buffer.RemoveBytes(op.Offset, 2);
					if (!keep) _buffer.RemoveBytes(first.Offset, 2);
					return true;
				}
				if ((facts.Effects.DefinesAddress & (1 << source | 1 << temp)) != 0) break;
				used |= (facts.Effects.UsesAddress & (1 << temp)) != 0;
			}
		}
		return false;
	}

	private static int InstructionIndexAtOrAfter(
		IReadOnlyList<M68kEmittedInstruction> instructions, int offset)
	{
		// Decoded streams are ordered by byte offset, with one entry per
		// instruction. Avoid rebuilding an O(image-size) dictionary per proof.
		var low = 0;
		var high = instructions.Count;
		while (low < high)
		{
			var middle = low + ((high - low) / 2);
			if (instructions[middle].Offset < offset) low = middle + 1;
			else high = middle;
		}
		return low;
	}

	private static bool TryGetInstructionIndex(
		IReadOnlyList<M68kEmittedInstruction> instructions, int offset, out int index)
	{
		index = InstructionIndexAtOrAfter(instructions, offset);
		return index < instructions.Count && instructions[index].Offset == offset;
	}

	// Respect explicit return contracts on both fallthrough and taken
	// paths. A copy back into the source can be redundant even when
	// the temporary itself is a caller-visible result.
	private bool ReturnUsesRegister(int offset, int register, bool address) =>
		_assembler.TryGetInstructionEffects(offset, out var effects)
			? ((address ? effects.UsesAddress : effects.UsesData) & (1 << register)) != 0
			: address && register == 0 && _assembler.ImplicitReturnMayUseA0;

	private bool IsBranchTargetReadBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int? targetOffset,
		int register,
		bool addressRegister,
		M68kInstructionDataflow dataflow)
	{
		if (!targetOffset.HasValue ||
			!TryGetInstructionIndex(instructions, targetOffset.Value, out var startIndex))
		{
			return addressRegister && register == 0;
		}
		var pending = new Stack<int>();
		var visited = new HashSet<int>();
		pending.Push(startIndex);
		var mask = (ushort)(1 << register);

		while (pending.Count != 0)
		{
			var index = pending.Pop();
			if (!visited.Add(index))
			{
				continue;
			}

			var instruction = instructions[index];
			// A0 may carry a pointer result through the epilogue.
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				if (ReturnUsesRegister(instruction.Offset, register, addressRegister)) return true;
				continue;
			}
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				return true;
			}

			var uses = addressRegister
				? facts.Effects.UsesAddress
				: facts.Effects.UsesData;
			var definitions = addressRegister
				? facts.Effects.DefinesAddress
				: facts.Effects.DefinesData;
			if ((uses & mask) != 0 || facts.Effects.IsBarrier)
			{
				return true;
			}
			if ((definitions & mask) != 0)
			{
				continue;
			}

			var next = index + 1;
			switch (instruction.Kind)
			{
				case M68kInstructionKind.ConditionalBranch:
				case M68kInstructionKind.Dbcc:
					PushTarget(instruction.TargetOffset);
					PushNext();
					break;
				case M68kInstructionKind.UnconditionalBranch:
					PushTarget(instruction.TargetOffset);
					break;
				default:
					PushNext();
					break;
			}

			void PushTarget(int? targetOffset)
			{
				if (targetOffset.HasValue &&
					TryGetInstructionIndex(instructions, targetOffset.Value, out var targetIndex))
				{
					pending.Push(targetIndex);
				}
			}

			void PushNext()
			{
				if (next < instructions.Count)
				{
					pending.Push(next);
				}
			}
		}

		return false;
	}

	private bool IsAddressRegisterReadBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var mask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				return ReturnUsesRegister(instruction.Offset, register, address: true);
			}
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier)
			{
				return true;
			}
			if ((facts.Effects.UsesAddress & mask) != 0)
			{
				return true;
			}
			if ((facts.Effects.DefinesAddress & mask) != 0)
			{
				return false;
			}
			if (instruction.Kind == M68kInstructionKind.UnconditionalBranch)
				return IsBranchTargetReadBeforeOverwrite(instructions, instruction.TargetOffset,
					register, addressRegister: true, dataflow);
			if (instruction.Kind is M68kInstructionKind.ConditionalBranch or
				M68kInstructionKind.Dbcc &&
				IsBranchTargetReadBeforeOverwrite(
					instructions,
					instruction.TargetOffset,
					register,
					addressRegister: true,
					dataflow))
			{
				return true;
			}
		}
		return false;
	}

	private bool TryFoldDataToAddressRegisterMove(
		M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		IReadOnlyList<M68kEmittedInstruction>? callTargetInstructions = null;
		var callTargetProofs = new Dictionary<(int TargetOffset, int Register), bool>();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveData = instructions[index];
			var moveAddress = instructions[index + 1];
			if ((moveData.Opcode & 0xF000) != 0x2000 ||
				((moveData.Opcode >> 6) & 7) != 0 ||
				moveAddress.Length != 2 ||
				(moveAddress.Opcode & 0xF1F8) != 0x2040 ||
				IsReferencedLabelAt(moveAddress.Offset) ||
				!dataflow.TryGetFacts(moveData.Offset, out var moveFacts) ||
				!dataflow.TryGetFacts(moveAddress.Offset, out _))
			{
				continue;
			}

			var temporary = (moveData.Opcode >> 9) & 7;
			if ((moveAddress.Opcode & 7) != temporary ||
				(moveFacts.LiveConditionsAfter & moveFacts.Effects.WritesConditions) !=
					M68kConditionCodeSet.None ||
				!dataflow.TryGetFacts(moveAddress.Offset, out var addressFacts) ||
				(addressFacts.LiveDataAfter & (1 << temporary)) != 0 &&
					IsDataRegisterReadBeforeOverwriteWithKnownCalls(
						instructions, index + 2, temporary, dataflow,
						ref callTargetInstructions, callTargetProofs,
						moveFacts.Effects.WritesConditions))
			{
				continue;
			}

			var destination = (moveAddress.Opcode >> 9) & 7;
			var replacement = (ushort)(
				(moveData.Opcode & 0xF03F) |
				(destination << 9) |
				0x0040);
			_buffer.WriteWord(moveData.Offset, replacement);
			_buffer.RemoveBytes(moveAddress.Offset, moveAddress.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldAddressToDataRegisterMove(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveAddress = instructions[index];
			var moveData = instructions[index + 1];
			if ((moveAddress.Opcode & 0xF1C0) != 0x2040 ||
				(moveData.Opcode & 0xF1F8) != 0x2008 ||
				moveData.Length != 2 ||
				!CanForwardLoadedRegister(instructions, index, dataflow))
			{
				continue;
			}

			var addressRegister = (moveAddress.Opcode >> 9) & 7;
			var destinationDataRegister = (moveData.Opcode >> 9) & 7;
			if (addressRegister == 7 ||
				(moveData.Opcode & 7) != addressRegister ||
				!dataflow.TryGetFacts(moveData.Offset, out var facts) ||
				(facts.LiveAddressAfter & (1 << addressRegister)) != 0)
			{
				continue;
			}

			ApplyRetargetedCopy(moveAddress, moveData,
				(moveAddress.Opcode & 0xF03F) | (destinationDataRegister << 9));
			return true;
		}

		return false;
	}

	private bool TryForwardAddressRegisterMoveIntoCompare(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var move = instructions[index];
			var compare = instructions[index + 1];
			if ((move.Opcode & 0xF1F8) != 0x2008 || // MOVE.L An,Dtemporary
				move.Length != 2 ||
				(compare.Opcode & 0xF1C0) != 0xB080 || // CMP.L Dtemporary,Ddestination
				((compare.Opcode >> 3) & 7) != 0 ||
				compare.Length != 2 ||
				HasLabelAt(move.Offset) ||
				!dataflow.TryGetFacts(compare.Offset, out var compareFacts))
			{
				continue;
			}

			var addressRegister = move.Opcode & 7;
			var temporary = (move.Opcode >> 9) & 7;
			if ((compare.Opcode & 7) != temporary ||
				((compare.Opcode >> 9) & 7) == temporary ||
				(compareFacts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// CMP.L accepts an address register as its source effective address. This
			// preserves the original subtraction and condition codes while removing a
			// dead data-register transport. Do not fold when the temporary is also the
			// comparison destination: that destination was defined by the MOVE.
			_buffer.WriteWord(
				compare.Offset,
				(ushort)((compare.Opcode & 0xFFC0) | 0x0008 | addressRegister));
			_buffer.RemoveBytes(move.Offset, move.Length);
			return true;
		}

		return false;
	}

	private bool TryForwardMemoryLoadToAddressPair(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var load = instructions[index];
			var firstCopy = instructions[index + 1];
			var secondCopy = instructions[index + 2];
			var sourceMode = (load.Opcode >> 3) & 7;
			var sourceRegister = load.Opcode & 7;
			if ((load.Opcode & 0xF000) != 0x2000 || // MOVE.L <ea>,Dtemp
				((load.Opcode >> 6) & 7) != 0 ||
				!IsReadableMemoryEffectiveAddress(sourceMode, sourceRegister) ||
				(firstCopy.Opcode & 0xF1F8) != 0x2040 || // MOVEA.L Dtemp,Afirst
				firstCopy.Length != 2 ||
				(secondCopy.Opcode & 0xF1F8) != 0x2040 || // MOVEA.L Dtemp,Asecond
				secondCopy.Length != 2 ||
				HasLabelAt(firstCopy.Offset) ||
				HasLabelAt(secondCopy.Offset) ||
				!dataflow.TryGetFacts(load.Offset, out var loadFacts) ||
				!dataflow.TryGetFacts(secondCopy.Offset, out var secondFacts))
			{
				continue;
			}

			var temporary = (load.Opcode >> 9) & 7;
			var firstAddress = (firstCopy.Opcode >> 9) & 7;
			if ((firstCopy.Opcode & 7) != temporary ||
				(secondCopy.Opcode & 7) != temporary ||
				loadFacts.LiveConditionsAfter != M68kConditionCodeSet.None ||
				(secondFacts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// The data temporary is copied only into address registers. Retarget the
			// memory read to the first address register, then copy that address to the
			// second. MOVEA has no condition-code effect, so this is valid only when
			// the original MOVE.L flags are dead.
			_buffer.WriteWord(
				load.Offset,
				(ushort)((load.Opcode & 0xF03F) | (firstAddress << 9) | 0x0040));
			_buffer.WriteWord(
				secondCopy.Offset,
				(ushort)((secondCopy.Opcode & 0xFFF8) | 0x0008 | firstAddress));
			_buffer.RemoveBytes(firstCopy.Offset, firstCopy.Length);
			return true;
		}

		return false;

		static bool IsReadableMemoryEffectiveAddress(int mode, int register) =>
			mode is >= 2 and <= 6 || mode == 7 && register <= 3;
	}

	private bool TryFoldAddressRegisterMemoryTransfer(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var store = instructions[index + 1];
			if ((load.Opcode & 0xF1C0) != 0x2040 || // MOVEA.L <ea>,An
				(store.Opcode & 0xF038) != 0x2008 || // MOVE.L An,<ea>
				!load.IsDecoded ||
				!store.IsDecoded ||
				HasLabelAt(store.Offset) ||
				!dataflow.TryGetFacts(load.Offset, out var loadFacts) ||
				!dataflow.TryGetFacts(store.Offset, out var storeFacts))
			{
				continue;
			}

			var temporary = load.Opcode >> 9 & 7;
			var destinationMode = store.Opcode >> 6 & 7;
			var destinationRegister = store.Opcode >> 9 & 7;
			var temporaryMask = (ushort)(1 << temporary);
			if (temporary == 7 ||
				(store.Opcode & 7) != temporary ||
				!IsAlterableMemoryDestination(
					destinationMode,
					destinationRegister) ||
				(loadFacts.Effects.UsesAddress & temporaryMask) != 0 ||
				DestinationUsesAddressRegister(
					store,
					destinationMode,
					destinationRegister,
					temporary) ||
				(storeFacts.LiveAddressAfter & temporaryMask) != 0)
			{
				continue;
			}

			// MOVE evaluates its source before its destination. Removing the dead
			// address temporary therefore preserves both memory effects and the
			// N/Z/V/C result of the original store. Dropping only the second opcode
			// leaves its destination extension words after the source extensions.
			var replacement = (ushort)(
				0x2000 |
				(store.Opcode & 0x0FC0) |
				(load.Opcode & 0x003F));
			_buffer.WriteWord(load.Offset, replacement);
			_buffer.RemoveBytes(store.Offset, 2);
			return true;
		}

		return false;
	}

	private static bool IsAlterableMemoryDestination(int mode, int register) =>
		mode is >= 2 and <= 6 ||
		mode == 7 && register is 0 or 1;

	private static bool DestinationUsesAddressRegister(
		M68kEmittedInstruction instruction,
		int mode,
		int baseRegister,
		int register)
	{
		if (mode is >= 2 and <= 6 && baseRegister == register)
		{
			return true;
		}
		return mode == 6 &&
			(instruction.ExtensionWord & 0x8000) != 0 &&
			((instruction.ExtensionWord >> 12) & 7) == register;
	}

	private bool TryForwardMoveQuickThroughDataMove(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveQuick = instructions[index];
			var moveData = instructions[index + 1];
			if ((moveQuick.Opcode & 0xF100) != 0x7000 ||
				moveQuick.Length != 2 ||
				(moveData.Opcode & 0xF1F8) != 0x2000 ||
				moveData.Length != 2 ||
				IsReferencedLabelAt(moveQuick.Offset) ||
				IsReferencedLabelAt(moveData.Offset))
			{
				continue;
			}

			var sourceRegister = moveQuick.Opcode >> 9 & 7;
			var destinationRegister = moveData.Opcode >> 9 & 7;
			if ((moveData.Opcode & 7) != sourceRegister ||
				sourceRegister != destinationRegister &&
				(!dataflow.TryGetFacts(moveData.Offset, out var facts) ||
				 (facts.LiveDataAfter & (1 << sourceRegister)) != 0))
			{
				continue;
			}

			_buffer.WriteWord(
				moveQuick.Offset,
				(ushort)(0x7000 | (destinationRegister << 9) | (moveQuick.Opcode & 0x00FF)));
			_buffer.RemoveBytes(moveData.Offset, moveData.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveRedundantKnownMoveQuick(M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if ((instruction.Opcode & 0xF100) != 0x7000 ||
				instruction.Length != 2 ||
				!PlainOperand(instruction) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var register = (instruction.Opcode >> 9) & 7;
			var immediate = unchecked((uint)(int)(sbyte)(instruction.Opcode & 0xFF));
			if (!dataflow.GetDataValueBefore(instruction.Offset, register)
				.IsExact(out var value) ||
				value != immediate || RisksLoopPadding(instruction.Offset + 2, 2))
			{
				continue;
			}

			// A branch to a repeated comparison can encounter the same
			// MOVEQ twice. Each way into the second copy must be local and
			// carry the exact same value. MOVEQ never changes X.
			if (IsReferencedLabelAt(instruction.Offset))
			{
				if (!TryGetInstructionIndex(dataflow.Instructions, instruction.Offset, out var index) ||
					index == 0 || index + 1 >= dataflow.Instructions.Count ||
					(dataflow.Instructions[index + 1].Opcode & 0xF1C0) != 0xB080 ||
					dataflow.PredecessorsOf(index).Count == 0 ||
					!HasOnlyLocalEntries(instruction, dataflow.Instructions, dataflow.PredecessorsOf(index)))
					continue;
				MoveLabelsToOffset(instruction.Offset, instruction.Offset + 2, instruction.Offset + 2);
			}

			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveDeadMoveQuick(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if ((instruction.Opcode & 0xF100) != 0x7000 ||
				instruction.Length != 2 ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				continue;
			}

			var register = (instruction.Opcode >> 9) & 7;
			if (index + 1 < instructions.Count &&
				IsPartialMoveDefinition(instructions[index + 1], register))
			{
				// Register liveness is intentionally tracked at whole-register
				// granularity. A following MOVE.B/MOVE.W defines that register in
				// the dataflow graph, but retains the upper bytes physically. Keep
				// the MOVEQ which establishes those bytes for a later canonical
				// byte/ushort use.
				continue;
			}
			if ((facts.LiveDataAfter & (1 << register)) != 0 ||
				(facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
				HasInternalLabel(instruction))
			{
				continue;
			}

			// Labels exactly at the instruction remain at the same byte offset;
			// after removal they naturally name the following instruction.
			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			return true;
		}

		return false;

		static bool IsPartialMoveDefinition(
			M68kEmittedInstruction instruction,
			int register) =>
			(instruction.Opcode & 0xF000) is 0x1000 or 0x3000 &&
			((instruction.Opcode >> 6) & 7) == 0 &&
			((instruction.Opcode >> 9) & 7) == register;
	}

	private bool TryRemoveRedundantZeroBeforeByteDefinition(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var zero = instructions[index];
			var byteDefinition = instructions[index + 1];
			if ((zero.Opcode & 0xF1FF) != 0x7000 || // MOVEQ #0,Dn
				zero.Length != 2 ||
				(byteDefinition.Opcode & 0xF000) != 0x1000 || // MOVE.B <ea>,Dn
				((byteDefinition.Opcode >> 6) & 7) != 0 ||
				!byteDefinition.IsDecoded ||
				byteDefinition.Kind != M68kInstructionKind.Normal ||
				HasInternalLabel(zero) ||
				HasLabelAt(byteDefinition.Offset))
			{
				continue;
			}

			var register = (zero.Opcode >> 9) & 7;
			if (((byteDefinition.Opcode >> 9) & 7) != register ||
				ByteMoveSourceUsesDataRegister(byteDefinition, register) ||
				!UpperDataBytesAreUnobservedUntilFullOverwrite(
					instructions,
					index + 2,
					register,
					dataflow))
			{
				continue;
			}

			// The adjacent byte definition replaces MOVEQ's N/Z/V/C state. Every
			// subsequent observation is byte-sized until a proved full overwrite,
			// so the zeroed upper 24 bits cannot affect execution or published flags.
			_buffer.RemoveBytes(zero.Offset, zero.Length);
			return true;
		}

		return false;

		static bool ByteMoveSourceUsesDataRegister(
			M68kEmittedInstruction instruction,
			int register)
		{
			var sourceMode = (instruction.Opcode >> 3) & 7;
			var sourceRegister = instruction.Opcode & 7;
			if (sourceMode == 0)
			{
				return sourceRegister == register;
			}

			var indexed = sourceMode == 6 ||
				sourceMode == 7 && sourceRegister == 3;
			return indexed &&
				(instruction.ExtensionWord & 0x8000) == 0 &&
				((instruction.ExtensionWord >> 12) & 7) == register;
		}
	}

	private bool UpperDataBytesAreUnobservedUntilFullOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var registerMask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			// Unreferenced diagnostic/layout anchors do not split execution. A real
			// incoming branch still terminates the byte-observation proof below.
			if (IsReferencedLabelAt(instruction.Offset) ||
				instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier)
			{
				return false;
			}

			if (IsKnownFullDataRegisterOverwrite(
					instruction,
					register,
					facts.Effects))
			{
				return true;
			}

			var usesRegister = (facts.Effects.UsesData & registerMask) != 0;
			var definesRegister = (facts.Effects.DefinesData & registerMask) != 0;
			if (usesRegister && !ObservesOnlyLowByte(instruction, register) ||
				definesRegister && !usesRegister)
			{
				return false;
			}
		}

		return false;
	}

	private bool TryFoldMoveQuickIntoQuickArithmetic(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveQuick = instructions[index];
			var arithmetic = instructions[index + 1];
			var arithmeticOperation = arithmetic.Opcode & 0xF1F8;
			if ((moveQuick.Opcode & 0xF100) != 0x7000 ||
				moveQuick.Length != 2 ||
				(arithmeticOperation != 0xD080 && arithmeticOperation != 0x9080) ||
				arithmetic.Length != 2 ||
				// The replacement stays at MOVEQ's offset, so a block-entry label
				// remains valid.  A label on the removed arithmetic must be preserved.
				IsReferencedLabelAt(arithmetic.Offset))
			{
				continue;
			}

			var immediate = unchecked((sbyte)(moveQuick.Opcode & 0xFF));
			var sourceRegister = (moveQuick.Opcode >> 9) & 7;
			var destinationRegister = (arithmetic.Opcode >> 9) & 7;
			if (immediate is < 1 or > 8 ||
				sourceRegister == destinationRegister ||
				(arithmetic.Opcode & 7) != sourceRegister ||
				!dataflow.TryGetFacts(arithmetic.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << sourceRegister)) != 0)
			{
				continue;
			}

			var isSubtraction = arithmeticOperation == 0x9080;
			var encodedImmediate = immediate == 8 ? 0 : immediate;
			_buffer.WriteWord(
				moveQuick.Offset,
				(ushort)((isSubtraction ? 0x5180 : 0x5080) |
					(encodedImmediate << 9) |
					destinationRegister)); // ADDQ/SUBQ.L #n,Dn
			_buffer.RemoveBytes(arithmetic.Offset, arithmetic.Length);
			return true;
		}

		return false;
	}

	private bool TryFuseOwnedMemoryReadModifyWrite(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var loadIndex = 0; loadIndex + 2 < instructions.Count; loadIndex++)
		{
			var load = instructions[loadIndex];
			var arithmeticIndex = loadIndex + 1;
			M68kEmittedInstruction? middle = null;
			if (!TryGetReadModifyWriteArithmetic(
					instructions[arithmeticIndex],
					out _,
					out _,
					out _) &&
				!TryGetQuickReadModifyWriteArithmetic(
					instructions[arithmeticIndex],
					out _,
					out _,
					out _))
			{
				if (loadIndex + 3 >= instructions.Count ||
					(instructions[arithmeticIndex].Opcode & 0xF100) != 0x7000 ||
					instructions[arithmeticIndex].Length != 2 ||
					IsReferencedLabelAt(instructions[arithmeticIndex].Offset))
				{
					continue;
				}
				middle = instructions[arithmeticIndex++];
			}

			var arithmetic = instructions[arithmeticIndex];
			var store = instructions[arithmeticIndex + 1];
			var isQuickArithmetic = TryGetQuickReadModifyWriteArithmetic(
				arithmetic,
				out var immediateSubtract,
				out var immediateCount,
				out var quickResultRegister);
			var isRegisterArithmetic = TryGetReadModifyWriteArithmetic(
					arithmetic,
					out var registerSubtract,
					out var arithmeticSource,
					out var registerResultRegister);
			var resultRegister = isQuickArithmetic
				? quickResultRegister
				: registerResultRegister;
			if ((!isQuickArithmetic && !isRegisterArithmetic) ||
				!TryGetOwnedExactLongMovePair(
					load,
					store,
					out var loadedRegister,
					out var destinationEa) ||
				(store.Opcode & 7) != resultRegister ||
				HasNamedEntry(load.Offset, store.Offset + store.Length) ||
				!CanFoldAcrossUnreferencedIlLabels(load.Offset, store.Offset + store.Length, true) ||
				IsReferencedLabelAt(arithmetic.Offset) ||
				IsReferencedLabelAt(store.Offset) ||
				!dataflow.TryGetFacts(store.Offset, out var storeFacts))
			{
				continue;
			}
			var subtract = isQuickArithmetic ? immediateSubtract : registerSubtract;
			var scratch = middle is { } literal ? (literal.Opcode >> 9) & 7 : -1;
			if (scratch == loadedRegister) continue;
			// A repeated indexed operand can designate a different address
			// if the load or the arithmetic has overwritten its index.
			if ((destinationEa >> 3) == 6)
			{
				int index = load.ExtensionWord >> 12;
				if ((load.ExtensionWord & 0x0100) != 0 || index == loadedRegister ||
					index == scratch || index == resultRegister) continue;
			}

			int deltaRegister;
			if (isQuickArithmetic)
			{
				if (loadedRegister != resultRegister)
				{
					continue;
				}
				deltaRegister = -1;
			}
			else if (loadedRegister == resultRegister)
			{
				deltaRegister = arithmeticSource;
			}
			else if (!subtract && loadedRegister == arithmeticSource)
			{
				deltaRegister = resultRegister;
			}
			else
			{
				continue;
			}
			var loadedRegisterIsLive =
				(storeFacts.LiveDataAfter & (1 << loadedRegister)) != 0;
			if ((!isQuickArithmetic && deltaRegister == loadedRegister) ||
				(storeFacts.LiveDataAfter & (1 << resultRegister)) != 0 ||
				loadedRegister == resultRegister && loadedRegisterIsLive ||
				(storeFacts.LiveConditionsAfter &
				 (M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) != 0)
			{
				continue;
			}

			ushort replacement;
			var usesQuickEncoding = false;
			if (isQuickArithmetic)
			{
				usesQuickEncoding = true;
				var encodedCount = immediateCount == 8 ? 0 : immediateCount;
				replacement = (ushort)(
					(subtract ? 0x5180 : 0x5080) |
					(encodedCount << 9) |
					destinationEa);
			}
			else if (dataflow.GetDataValueBefore(
					arithmetic.Offset,
					deltaRegister).IsExact(out var exactValue) &&
				TryNormalizeQuickMemoryArithmetic(
					exactValue,
					subtract,
					out var quickSubtract,
					out var quickCount) &&
				(quickSubtract == subtract || (storeFacts.LiveConditionsAfter & M68kConditionCodeSet.Extend) == 0))
			{
				usesQuickEncoding = true;
				var encodedCount = quickCount == 8 ? 0 : quickCount;
				replacement = (ushort)(
					(quickSubtract ? 0x5180 : 0x5080) |
					(encodedCount << 9) |
					destinationEa);
			}
			else
			{
				replacement = (ushort)(
					(subtract ? 0x9180 : 0xD180) |
					(deltaRegister << 9) |
					destinationEa);
			}

			_buffer.WriteWord(store.Offset, replacement);
			_buffer.RemoveBytes(arithmetic.Offset, arithmetic.Length);
			if (usesQuickEncoding &&
				middle is { } removableMiddle &&
				deltaRegister >= 0 &&
				(storeFacts.LiveDataAfter & (1 << deltaRegister)) == 0)
			{
				_buffer.RemoveBytes(removableMiddle.Offset, removableMiddle.Length);
			}
			if (!loadedRegisterIsLive)
			{
				MoveLabelsToOffset(load.Offset + 1, load.Offset + load.Length, load.Offset);
				_buffer.RemoveBytes(load.Offset, load.Length);
			}
			return true;
		}

		return false;
	}

	private static bool TryGetQuickReadModifyWriteArithmetic(
		M68kEmittedInstruction instruction,
		out bool subtract,
		out int count,
		out int resultRegister)
	{
		var operation = instruction.Opcode & 0xF1F8;
		subtract = operation == 0x5180;
		count = (instruction.Opcode >> 9) & 7;
		count = count == 0 ? 8 : count;
		resultRegister = instruction.Opcode & 7;
		return instruction.Length == 2 &&
			(operation == 0x5080 || subtract);
	}

	private static bool TryGetReadModifyWriteArithmetic(
		M68kEmittedInstruction instruction,
		out bool subtract,
		out int sourceRegister,
		out int destinationRegister)
	{
		var operation = instruction.Opcode & 0xF1F8;
		subtract = operation == 0x9080;
		sourceRegister = instruction.Opcode & 7;
		destinationRegister = (instruction.Opcode >> 9) & 7;
		return instruction.Length == 2 &&
			(operation == 0xD080 || subtract);
	}

	private bool TryGetOwnedExactLongMovePair(
		M68kEmittedInstruction load,
		M68kEmittedInstruction store,
		out int loadedRegister,
		out int destinationEa)
	{
		loadedRegister = (load.Opcode >> 9) & 7;
		var loadMode = (load.Opcode >> 3) & 7;
		var loadRegister = load.Opcode & 7;
		var storeMode = (store.Opcode >> 6) & 7;
		var storeRegister = (store.Opcode >> 9) & 7;
		destinationEa = (storeMode << 3) | storeRegister;
		if ((load.Opcode & 0xF1C0) != 0x2000 ||
			(store.Opcode & 0xF000) != 0x2000 ||
			((store.Opcode >> 3) & 7) != 0 ||
			!IsAlterableMemoryDestination(storeMode, storeRegister))
		{
			return false;
		}

		if (loadMode == 7 && loadRegister is 1 or 2 &&
			storeMode == 7 && storeRegister == 1)
		{
			var destination = _buffer.Addresses.FirstOrDefault(fixup =>
				fixup.Offset == store.Offset + 2 && !fixup.External);
			if (destination.Target is null) return false;
			if (loadRegister == 2)
			{
				var pc = _buffer.PcRelative.FirstOrDefault(fixup =>
					fixup.DisplacementOffset == load.Offset + 2);
				return destination.Addend == 0 && pc.Target == destination.Target;
			}
			var source = _buffer.Addresses.FirstOrDefault(fixup =>
				fixup.Offset == load.Offset + 2 && !fixup.External);
			return source.Target == destination.Target && source.Addend == destination.Addend;
		}

		return loadMode == storeMode &&
			loadRegister == storeRegister &&
			loadRegister is 5 or 7 &&
			loadMode is 2 or 5 or 6 &&
			load.Length == store.Length &&
			(loadMode == 2 || load.ExtensionWord == store.ExtensionWord);
	}

	private static bool TryNormalizeQuickMemoryArithmetic(
		uint value,
		bool subtract,
		out bool normalizedSubtract,
		out int count)
	{
		var signed = unchecked((int)value);
		normalizedSubtract = subtract;
		if (signed is >= 1 and <= 8)
		{
			count = signed;
			return true;
		}
		if (signed is >= -8 and <= -1)
		{
			count = -signed;
			normalizedSubtract = !subtract;
			return true;
		}

		count = 0;
		return false;
	}

	private bool TryForwardLongImmediateThroughRegisterMove(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var immediate = instructions[index];
			var move = instructions[index + 1];
			if ((immediate.Opcode & 0xF1FF) != 0x203C ||
				immediate.Length != 6 ||
				move.Length != 2 ||
				IsReferencedLabelAt(immediate.Offset) ||
				IsReferencedLabelAt(move.Offset))
			{
				continue;
			}

			var sourceRegister = immediate.Opcode >> 9 & 7;
			var movesToData = (move.Opcode & 0xF1F8) == 0x2000;
			var movesToAddress = (move.Opcode & 0xF1F8) == 0x2040;
			if ((!movesToData && !movesToAddress) ||
				(move.Opcode & 7) != sourceRegister ||
				!dataflow.TryGetFacts(move.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << sourceRegister)) != 0)
			{
				continue;
			}

			var destinationRegister = move.Opcode >> 9 & 7;
			_buffer.WriteWord(
				immediate.Offset,
				(ushort)(
					(movesToAddress ? 0x207C : 0x203C) |
					(destinationRegister << 9)));
			MoveLabelsToOffset(
				move.Offset,
				move.Offset + move.Length,
				immediate.Offset);
			_buffer.RemoveBytes(move.Offset, move.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldMemoryCopyThroughDeadDataRegister(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var store = instructions[index + 1];
			var sizeCode = (load.Opcode >> 12) & 0x0F;
			var destinationMode = (store.Opcode >> 6) & 7;
			if (sizeCode is not (1 or 2 or 3) ||
				((store.Opcode >> 12) & 0x0F) != sizeCode ||
				((load.Opcode >> 6) & 7) != 0 ||
				((store.Opcode >> 3) & 7) != 0 ||
				((load.Opcode >> 9) & 7) != (store.Opcode & 7) ||
				destinationMode == 6 ||
				!IsReadableMemoryEffectiveAddress(load.Opcode & 0x003F) ||
				!IsWritableMemoryEffectiveAddress(
					(((store.Opcode >> 6) & 7) << 3) |
					((store.Opcode >> 9) & 7)) ||
				HasLabelAt(store.Offset) && !RomCopyThroughMarkers(load, store) ||
				!dataflow.TryGetFacts(store.Offset, out var facts))
			{
				continue;
			}

			var temporary = (load.Opcode >> 9) & 7;
			if ((facts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// MOVE evaluates the source EA and read before the destination EA and
			// write. Combining the adjacent pair therefore preserves memory access,
			// auto-update, and final condition-code semantics while removing one
			// opcode word (and four MC68000 cycles). Indexed destinations are excluded
			// above because their EA may consume the value just loaded into the
			// temporary data register.
			if (HasLabelAt(store.Offset)) MoveLabelsToOffset(store.Offset, store.Offset + 2, load.Offset);
			_buffer.WriteWord(load.Offset, (ushort)(
				(store.Opcode & 0xFFC0) | (load.Opcode & 0x003F)));
			_buffer.RemoveBytes(store.Offset, 2);
			return true;
		}

		return false;

		static bool IsReadableMemoryEffectiveAddress(int effectiveAddress)
		{
			var mode = (effectiveAddress >> 3) & 7;
			var register = effectiveAddress & 7;
			return mode is >= 2 and <= 6 || mode == 7 && register <= 3;
		}

		static bool IsWritableMemoryEffectiveAddress(int effectiveAddress)
		{
			var mode = (effectiveAddress >> 3) & 7;
			var register = effectiveAddress & 7;
			return mode is >= 2 and <= 6 || mode == 7 && register <= 1;
		}
	}

	private bool TryForwardRegisterCopyToMemory(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var copy = instructions[index];
			var store = instructions[index + 1];
			var storeSize = (store.Opcode >> 12) & 0x0F;
			var destinationMode = (store.Opcode >> 6) & 7;
			var destinationRegister = (store.Opcode >> 9) & 7;
			var sourceMode = (copy.Opcode >> 3) & 7;
			if ((copy.Opcode & 0xF000) != 0x2000 || // MOVE.L Dn/An,Dtemp
				((copy.Opcode >> 6) & 7) != 0 ||
				copy.Length != 2 ||
				sourceMode is not (0 or 1) ||
				storeSize is not (1 or 2 or 3) ||
				((store.Opcode >> 3) & 7) != 0 ||
				!IsAlterableMemoryDestination(destinationMode, destinationRegister) ||
				IsReferencedLabelAt(store.Offset) ||
				!dataflow.TryGetFacts(store.Offset, out var storeFacts))
			{
				continue;
			}
			if (sourceMode == 1 && storeSize == 1)
			{
				// Address-register direct has no byte-sized MOVE encoding.
				continue;
			}

			var source = copy.Opcode & 7;
			var temporary = copy.Opcode >> 9 & 7;
			if ((sourceMode == 0 && source == temporary) ||
				(store.Opcode & 7) != temporary ||
				(storeFacts.LiveDataAfter & (1 << temporary)) != 0 ||
				DestinationUsesDataRegister(
					store,
					destinationMode,
					temporary))
			{
				continue;
			}

			// The store consumes only the selected low byte/word/long of the copied
			// value and publishes the final flags. Read the same bits directly from
			// the source data or address register when the temporary dies here.
			_buffer.WriteWord(
				store.Offset,
				(ushort)((store.Opcode & ~0x003F) | (copy.Opcode & 0x003F)));
			_buffer.RemoveBytes(copy.Offset, copy.Length);
			return true;
		}

		return false;

		static bool DestinationUsesDataRegister(
			M68kEmittedInstruction instruction,
			int mode,
			int register) =>
			mode == 6 &&
			(instruction.ExtensionWord & 0x8000) == 0 &&
			((instruction.ExtensionWord >> 12) & 7) == register;
	}

	private bool TryForwardMemoryLoadToFinalDataRegister(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		IReadOnlyList<M68kEmittedInstruction>? callTargetInstructions = null;
		var callTargetProofs = new Dictionary<(int TargetOffset, int Register), bool>();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var copy = instructions[index + 1];
			var sizeCode = (load.Opcode >> 12) & 0x0F;
			var sourceMode = (load.Opcode >> 3) & 7;
			var sourceRegister = load.Opcode & 7;
			if (sizeCode is not (1 or 2 or 3) ||
				((load.Opcode >> 6) & 7) != 0 ||
				!IsReadableMemoryEffectiveAddress(sourceMode, sourceRegister) ||
				((copy.Opcode >> 12) & 0x0F) != sizeCode ||
				((copy.Opcode >> 6) & 7) != 0 ||
				((copy.Opcode >> 3) & 7) != 0 ||
				copy.Length != 2 ||
				(copy.Opcode & 7) != ((load.Opcode >> 9) & 7) ||
				!CanForwardLoadedRegister(instructions, index, dataflow) ||
				!dataflow.TryGetFacts(copy.Offset, out var copyFacts))
			{
				continue;
			}

			var temporary = (load.Opcode >> 9) & 7;
			var destination = (copy.Opcode >> 9) & 7;
			if (destination == temporary ||
				(copyFacts.LiveDataAfter & (1 << temporary)) != 0 &&
				IsDataRegisterReadBeforeOverwriteWithKnownCalls(
					instructions,
					index + 2,
					temporary,
					dataflow,
					ref callTargetInstructions,
					callTargetProofs))
			{
				continue;
			}

			// MOVE evaluates its source EA before writing the data register. Retargeting
			// therefore also preserves indexed and auto-updating source semantics. Equal
			// byte/word/long values publish the same final N/Z/V/C state and leave X
			// unchanged, while avoiding the temporary register copy.
			ApplyRetargetedCopy(load, copy, (load.Opcode & 0xF1FF) | (destination << 9));
			return true;
		}

		return false;

		static bool IsReadableMemoryEffectiveAddress(int mode, int register) =>
			mode is >= 2 and <= 6 || mode == 7 && register <= 3;
	}

	private bool IsDataRegisterReadBeforeOverwriteWithKnownCalls(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow,
		ref IReadOnlyList<M68kEmittedInstruction>? callTargetInstructions,
		Dictionary<(int TargetOffset, int Register), bool> callTargetProofs,
		M68kConditionCodeSet changedConditions = M68kConditionCodeSet.None)
	{
		if (startIndex >= instructions.Count)
		{
			return true;
		}

		var pending = new Stack<(int Index, M68kConditionCodeSet Conditions)>();
		var visited = new HashSet<(int Index, M68kConditionCodeSet Conditions)>();
		var registerMask = (ushort)(1 << register);
		pending.Push((startIndex, changedConditions));

		while (pending.TryPop(out var state))
		{
			if (!visited.Add(state))
			{
				continue;
			}

			var (index, conditions) = state;
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return || HasControlTransferAddend(instruction))
			{
				return true;
			}
			if (instruction.Kind == M68kInstructionKind.Call)
			{
				if (instruction.ExternalTarget ||
					instruction.TargetOffset is not { } targetOffset ||
					CallTargetReadsDataRegisterBeforeOverwrite(
						targetOffset,
						register,
						ref callTargetInstructions,
						callTargetProofs) ||
					conditions != M68kConditionCodeSet.None &&
						CallTargetReadsConditionsBeforeOverwrite(
							targetOffset, conditions, callTargetInstructions!))
				{
					return true;
				}

				// The proved callee overwrites the incoming value on every path.
				// Nothing after the returning call can observe that original value.
				continue;
			}
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier)
			{
				return true;
			}
			if ((facts.Effects.UsesData & registerMask) != 0 ||
				(facts.Effects.ReadsConditions & conditions) != M68kConditionCodeSet.None)
			{
				return true;
			}
			if (IsKnownFullDataRegisterOverwrite(
					instruction,
					register,
					facts.Effects))
			{
				continue;
			}
			conditions &= ~facts.Effects.WritesConditions;

			var nextIndex = index + 1;
			switch (instruction.Kind)
			{
				case M68kInstructionKind.ConditionalBranch:
				case M68kInstructionKind.Dbcc:
					if (!PushTarget(instruction.TargetOffset) ||
						!PushNext())
					{
						return true;
					}
					break;
				case M68kInstructionKind.UnconditionalBranch:
					if (!PushTarget(instruction.TargetOffset))
					{
						return true;
					}
					break;
				default:
					if (!PushNext())
					{
						return true;
					}
					break;
			}

			bool PushTarget(int? targetOffset)
			{
				if (!targetOffset.HasValue ||
					!TryGetInstructionIndex(instructions, targetOffset.Value, out var targetIndex))
				{
					return false;
				}
				pending.Push((targetIndex, conditions));
				return true;
			}

			bool PushNext()
			{
				if (nextIndex >= instructions.Count)
				{
					return false;
				}
				pending.Push((nextIndex, conditions));
				return true;
			}
		}

		return false;
	}

	private bool CallTargetReadsDataRegisterBeforeOverwrite(
		int targetOffset,
		int register,
		ref IReadOnlyList<M68kEmittedInstruction>? callTargetInstructions,
		Dictionary<(int TargetOffset, int Register), bool> proofs)
	{
		var key = (targetOffset, register);
		// Refresh even on a proof-cache hit so the condition-code proof sees
		// this callee rather than whichever callee was inspected last.
		callTargetInstructions = GetCallTargetInstructions(targetOffset, out var methodEnd);
		if (callTargetInstructions is null) return true;
		if (proofs.TryGetValue(key, out var cached))
		{
			return cached;
		}

		// Mark recursion/cycles conservatively before walking the target.
		proofs[key] = true;
		var instructions = callTargetInstructions!;
		if (!TryGetInstructionIndex(instructions, targetOffset, out var startIndex))
		{
			return true;
		}
		var pending = new Stack<int>();
		var visited = new HashSet<int>();
		var registerMask = (ushort)(1 << register);
		pending.Push(startIndex);
		while (pending.TryPop(out var index))
		{
			if (!visited.Add(index))
			{
				continue;
			}
			var instruction = instructions[index];
			if (instruction.Offset >= methodEnd ||
				HasControlTransferAddend(instruction) ||
				instruction.Kind is M68kInstructionKind.Return or
					M68kInstructionKind.Call)
			{
				return true;
			}

			var effects = _assembler.TryGetInstructionEffects(
				instruction.Offset,
				out var annotated)
				? annotated
				: M68kInstructionDataflow.GetEffects(instruction);
			if (effects.IsBarrier ||
				(effects.UsesData & registerMask) != 0)
			{
				return true;
			}
			if (IsKnownFullDataRegisterOverwrite(
					instruction,
					register,
					effects))
			{
				continue;
			}

			var nextIndex = index + 1;
			switch (instruction.Kind)
			{
				case M68kInstructionKind.ConditionalBranch:
				case M68kInstructionKind.Dbcc:
					if (!PushTarget(instruction.TargetOffset) ||
						!PushNext())
					{
						return true;
					}
					break;
				case M68kInstructionKind.UnconditionalBranch:
					if (!PushTarget(instruction.TargetOffset))
					{
						return true;
					}
					break;
				default:
					if (!PushNext())
					{
						return true;
					}
					break;
			}

			bool PushTarget(int? branchTarget)
			{
				if (!branchTarget.HasValue ||
					branchTarget.Value < targetOffset ||
					branchTarget.Value >= methodEnd ||
					!TryGetInstructionIndex(instructions, branchTarget.Value, out var targetIndex))
				{
					return false;
				}
				pending.Push(targetIndex);
				return true;
			}

			bool PushNext()
			{
				if (nextIndex >= instructions.Count ||
					instructions[nextIndex].Offset >= methodEnd)
				{
					return false;
				}
				pending.Push(nextIndex);
				return true;
			}
		}

		proofs[key] = false;
		return false;
	}

	private static bool IsKnownFullDataRegisterOverwrite(
		M68kEmittedInstruction instruction,
		int register,
		M68kInstructionEffects effects)
	{
		var registerMask = (ushort)(1 << register);
		if ((effects.DefinesData & registerMask) == 0 ||
			(effects.UsesData & registerMask) != 0)
		{
			return false;
		}

		var opcode = instruction.Opcode;
		return (opcode & 0xF000) == 0x2000 &&
			((opcode >> 6) & 7) == 0 &&
			((opcode >> 9) & 7) == register ||
			(opcode & 0xF100) == 0x7000 &&
				((opcode >> 9) & 7) == register ||
			(opcode & 0xFFF8) == 0x4280 && (opcode & 7) == register;
	}

	private bool TryForwardMemoryLoadIntoArithmetic(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var arithmetic = instructions[index + 1];
			var sourceMode = (load.Opcode >> 3) & 7;
			var arithmeticOperation = arithmetic.Opcode & 0xF000;
			var addressArithmetic = (arithmetic.Opcode & 0xF1F8) is
				0xD1C0 or 0x91C0 or 0xD0C0 or 0x90C0; // ADDA/SUBA Dn,An
			var operandSize = (load.Opcode & 0xF000) switch
			{
				0x1000 => 0, // byte
				0x3000 => 1, // word
				0x2000 => 2, // long
				_ => -1,
			};
			if (operandSize < 0 ||
				((load.Opcode >> 6) & 7) != 0 ||
				!load.IsDecoded ||
				load.Length is not (2 or 4 or 6) ||
				sourceMode < 2 ||
				sourceMode == 7 && (load.Opcode & 7) == 4 ||
				!arithmetic.IsDecoded ||
				arithmetic.Length != 2 ||
				arithmeticOperation is not (0x9000 or 0xB000 or 0xD000) ||
				(arithmetic.Opcode & 0x38) != 0 ||
				(addressArithmetic
					? operandSize != ((arithmetic.Opcode & 0x100) == 0 ? 1 : 2) ||
						sourceMode is not (2 or 3 or 4 or 5) || (load.Opcode & 7) == 7 ||
						load.Offset + load.Length != arithmetic.Offset || HasAddressFixup(load) ||
						_assembler.HasReturnAddressInRange(load.Offset + 1, arithmetic.Offset + 2) ||
						_assembler.HasRequestedAlignmentInRange(load.Offset + 1, arithmetic.Offset + 2) ||
						RisksLoopPadding(arithmetic.Offset + 2, 2)
					: ((arithmetic.Opcode >> 6) & 7) != operandSize) ||
				IsReferencedLabelAt(arithmetic.Offset) ||
				HasInternalLabel(load) || HasInternalLabel(arithmetic) ||
				!CanFoldAcrossUnreferencedIlLabels(load.Offset, arithmetic.Offset + arithmetic.Length) ||
				_assembler.TryGetInstructionEffects(load.Offset, out _) ||
				_assembler.TryGetInstructionEffects(arithmetic.Offset, out _) ||
				!dataflow.TryGetFacts(arithmetic.Offset, out var facts))
			{
				continue;
			}

			var temporary = (load.Opcode >> 9) & 7;
			var destination = (arithmetic.Opcode >> 9) & 7;
			if ((arithmetic.Opcode & 7) != temporary ||
				(addressArithmetic
					? destination == 7 || destination == (load.Opcode & 7) ||
						(facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0
					: destination == temporary) ||
				(facts.LiveDataAfter & (1 << temporary)) != 0)
			{
				continue;
			}

			// Keep the access at its original position and width. ADD/SUB replace
			// every flag written by MOVE. ADDA/SUBA preserve all flags, so only
			// X may be live for them. CMP, like MOVE, preserves X. The dead
			// temporary's preserved upper bits are unobservable at every width.
			var replacement = (ushort)(
				(arithmetic.Opcode & 0xFFC0) |
				(load.Opcode & 0x003F));
			_buffer.WriteWord(load.Offset, replacement);
			if (load.Length >= 4)
			{
				_buffer.WriteWord(load.Offset + 2, load.ExtensionWord);
			}
			if (load.Length >= 6)
			{
				_buffer.WriteWord(load.Offset + 4, (ushort)load.ExtensionLong);
			}
			_buffer.RemoveBytes(arithmetic.Offset, arithmetic.Length);
			return true;
		}

		return false;
	}

	private bool TryGroupContiguousLongMemoryPush(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var start = 0; start + 2 < instructions.Count; start++)
		{
			if (!TryDecodePush(instructions[start], out var sourceBase,
				out var firstDisplacement) || sourceBase == 7 ||
				HasAddressFixup(instructions[start]))
			{
				continue;
			}

			var run = 1;
			while (start + run < instructions.Count && run < 16 &&
				TryDecodePush(instructions[start + run], out var nextSource,
					out var nextDisplacement) &&
				nextSource == sourceBase &&
				nextDisplacement == firstDisplacement - run * 4 &&
				!HasLabelAt(instructions[start + run].Offset) &&
				!HasAddressFixup(instructions[start + run]))
			{
				run++;
			}
			if (run < 3) continue;

			for (var count = run; count >= 3; count--)
			{
				var last = instructions[start + count - 1];
				if (!dataflow.TryGetFacts(last.Offset, out var facts) ||
					facts.LiveConditionsAfter != M68kConditionCodeSet.None)
				{
					continue;
				}

				var available = (ushort)(
					(~facts.LiveDataAfter & 0x00FF) |
					((~facts.LiveAddressAfter & 0x00FF) << 8));
				available &= (ushort)~(1 << (8 + sourceBase));
				available &= 0x7FFF; // A7 is the destination stack pointer.
				ushort mask = 0;
				var selected = 0;
				for (var register = 0; register < 16 && selected < count; register++)
				{
					if ((available & (1 << register)) == 0) continue;
					mask |= (ushort)(1 << register);
					selected++;
				}
				if (selected != count) continue;

				var lowestDisplacement = firstDisplacement - (count - 1) * 4;
				var originalLength = 0;
				for (var index = 0; index < count; index++)
					originalLength += instructions[start + index].Length;
				var loadLength = lowestDisplacement == 0 ? 4 : 6;
				const int storeLength = 4;
				if (loadLength + storeLength >= originalLength) continue;

				var offset = instructions[start].Offset;
				offset += WriteLoadMovem(offset, sourceBase,
					lowestDisplacement, mask);
				_buffer.WriteWord(offset, 0x48E7); // MOVEM.L registers,-(A7)
				_buffer.WriteWord(offset + 2, ReverseBits(mask));
				offset += storeLength;
				_buffer.RemoveBytes(offset,
					originalLength - loadLength - storeLength);
				return true;
			}
		}
		return false;

		bool TryDecodePush(M68kEmittedInstruction instruction,
			out int sourceBase, out int displacement)
		{
			sourceBase = displacement = 0;
			if ((instruction.Opcode & 0xFFC0) != 0x2F00) return false;
			var sourceMode = instruction.Opcode >> 3 & 7;
			if (sourceMode is not (2 or 5)) return false;
			sourceBase = instruction.Opcode & 7;
			displacement = sourceMode == 5
				? unchecked((short)instruction.ExtensionWord) : 0;
			return instruction.Length == (sourceMode == 5 ? 4 : 2);
		}

		static ushort ReverseBits(ushort value)
		{
			ushort result = 0;
			for (var bit = 0; bit < 16; bit++)
			{
				if ((value & (1 << bit)) != 0)
					result |= (ushort)(1 << (15 - bit));
			}
			return result;
		}

		int WriteLoadMovem(int offset, int addressRegister,
			int displacement, ushort mask)
		{
			var mode = displacement == 0 ? 2 : 5;
			_buffer.WriteWord(offset,
				(ushort)(0x4CC0 | (mode << 3) | addressRegister));
			_buffer.WriteWord(offset + 2, mask);
			if (displacement == 0) return 4;
			_buffer.WriteWord(offset + 4, unchecked((ushort)displacement));
			return 6;
		}
	}

	private bool TryForwardMemoryLoadThroughStackToAddressRegister()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var load = instructions[index];
			var push = instructions[index + 1];
			var middle = instructions[index + 2];
			var pop = instructions[index + 3];
			var call = instructions[index + 4];
			if ((load.Opcode & 0xF1FF) != 0x2039 ||
				load.Length != 6 ||
				push.Length != 2 ||
				(middle.Opcode & 0xF1FF) != 0x207A ||
				middle.Length != 4 ||
				!IsStackAddressLoad(pop) ||
				!HasAddressFixupAt(load.Offset + 2) ||
				!_buffer.PcRelative.Any(reference => reference.DisplacementOffset == middle.Offset + 2) ||
				(call.Kind != M68kInstructionKind.Call &&
					(call.Opcode & 0xFFF8) != 0x4EE8) ||
				IsReferencedLabelAt(push.Offset) ||
				IsReferencedLabelAt(middle.Offset) ||
				IsReferencedLabelAt(pop.Offset) ||
				(push.Opcode & 0xFFF8) != 0x2F00)
			{
				continue;
			}

			var dataRegister = (load.Opcode >> 9) & 7;
			var pushedDataRegister = push.Opcode & 7;
			var addressRegister = (pop.Opcode >> 9) & 7;
			if (dataRegister != pushedDataRegister)
			{
				continue;
			}

			MoveLabelsToOffset(push.Offset, pop.Offset + pop.Length, load.Offset);
			_buffer.WriteWord(
				load.Offset,
				(ushort)(0x2079 | (addressRegister << 9)));
			_buffer.RemoveBytes(push.Offset, pop.Offset + pop.Length - push.Offset);
			return true;
		}

		return false;
	}

	private bool TryFoldLeafMemoryReadCall()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 3 < instructions.Count; index++)
		{
			var push = instructions[index];
			var receiver = instructions[index + 1];
			var call = instructions[index + 2];
			var cleanup = instructions[index + 3];
			if (!TryDecodeDirectLongRegisterPush(push, out var offsetRegister) ||
				!TryDecodeDirectLongRegisterMove(receiver, destination: 0, out _) ||
				offsetRegister == 1 || offsetRegister == 8 ||
				call.Kind != M68kInstructionKind.Call ||
				call.Length is not (4 or 6) ||
				cleanup.Opcode != 0x588F || cleanup.Length != 2 ||
				HasLabelAt(receiver.Offset) && !CanRelocateLabels(receiver.Offset) ||
				HasLabelAt(call.Offset) ||
				HasLabelAt(cleanup.Offset) && !CanRelocateLabels(cleanup.Offset) ||
				!TryResolveInternalLeafCall(call, out var targetOffset,
					out var branchIndex, out var addressIndex) ||
				!TryGetLeafMemoryReadWidth(targetOffset, out var width))
			{
				continue;
			}

			var originalLength = cleanup.Offset + cleanup.Length - push.Offset;
			var replacementLength = width == 4 ? 6 : 8;
			if (originalLength <= replacementLength) continue;

			if (branchIndex >= 0) _buffer.Branches.RemoveAt(branchIndex);
			if (addressIndex >= 0) _buffer.Addresses.RemoveAt(addressIndex);
			MoveLabelsToOffset(receiver.Offset,
				receiver.Offset + receiver.Length, push.Offset);
			MoveLabelsToOffset(cleanup.Offset,
				cleanup.Offset + cleanup.Length, push.Offset + replacementLength);
			_buffer.WriteWord(push.Offset, 0x2041); // MOVEA.L D1,A0
			_buffer.WriteWord(push.Offset + 2, (ushort)(
				offsetRegister < 8
					? 0xD1C0 | offsetRegister // ADDA.L Dn,A0
					: 0xD1C8 | (offsetRegister - 8))); // ADDA.L An,A0
			if (width == 4)
				_buffer.WriteWord(push.Offset + 4, 0x2010); // MOVE.L (A0),D0
			else
			{
				_buffer.WriteWord(push.Offset + 4, 0x7000); // MOVEQ #0,D0
				_buffer.WriteWord(push.Offset + 6,
					width == 1 ? 0x1010 : 0x3010); // MOVE.B/W (A0),D0
			}
			_buffer.RemoveBytes(push.Offset + replacementLength,
				originalLength - replacementLength);
			return true;
		}
		return false;
	}

	private bool TryRemoveCallToRtsLeaf()
	{
		var instructions = _assembler.GetInstructionStream();
		foreach (var call in instructions)
		{
			if (call.Kind != M68kInstructionKind.Call ||
				call.IsNonReturning ||
				call.Length is not (4 or 6) ||
				(HasLabelAt(call.Offset) && !CanRelocateLabels(call.Offset)) ||
				!TryResolveInternalLeafCall(call, out var targetOffset,
					out var branchIndex, out var addressIndex) ||
				targetOffset < 0 || targetOffset + 1 >= _buffer.Bytes.Count ||
				_buffer.ReadWord(targetOffset) != 0x4E75)
			{
				continue;
			}

			if (branchIndex >= 0) _buffer.Branches.RemoveAt(branchIndex);
			if (addressIndex >= 0) _buffer.Addresses.RemoveAt(addressIndex);
			MoveLabelsToOffset(call.Offset, call.Offset + call.Length, call.Offset);
			_buffer.RemoveBytes(call.Offset, call.Length);
			return true;
		}
		return false;
	}

	private bool TryFoldLeafMemoryReadCallWithLateAddress()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var push = instructions[index];
			var receiver = instructions[index + 1];
			var address = instructions[index + 2];
			var call = instructions[index + 3];
			var cleanup = instructions[index + 4];
			if (!TryDecodeDirectLongRegisterPush(push, out var offsetRegister) ||
				!TryDecodeDirectLongRegisterMove(receiver, destination: 0, out _) ||
				!TryDecodeDirectLongRegisterMove(address, destination: 1, out _) ||
				offsetRegister == 1 || offsetRegister == 8 ||
				call.Kind != M68kInstructionKind.Call ||
				call.Length is not (4 or 6) ||
				cleanup.Opcode != 0x588F || cleanup.Length != 2 ||
				HasLabelAt(receiver.Offset) && !CanRelocateLabels(receiver.Offset) ||
				HasLabelAt(address.Offset) && !CanRelocateLabels(address.Offset) ||
				HasLabelAt(call.Offset) ||
				HasLabelAt(cleanup.Offset) && !CanRelocateLabels(cleanup.Offset) ||
				!TryResolveInternalLeafCall(call, out var targetOffset,
					out var branchIndex, out var addressIndex) ||
				!TryGetLeafMemoryReadWidth(targetOffset, out var width))
			{
				continue;
			}

			var originalLength = cleanup.Offset + cleanup.Length - push.Offset;
			var replacementLength = width == 4 ? 8 : 10;
			if (originalLength <= replacementLength) continue;
			if (branchIndex >= 0) _buffer.Branches.RemoveAt(branchIndex);
			if (addressIndex >= 0) _buffer.Addresses.RemoveAt(addressIndex);
			MoveLabelsToOffset(receiver.Offset,
				address.Offset + address.Length, push.Offset);
			MoveLabelsToOffset(cleanup.Offset,
				cleanup.Offset + cleanup.Length, push.Offset + replacementLength);
			_buffer.WriteWord(push.Offset, address.Opcode); // MOVE.L address,D1
			_buffer.WriteWord(push.Offset + 2, 0x2041); // MOVEA.L D1,A0
			_buffer.WriteWord(push.Offset + 4, (ushort)(
				offsetRegister < 8
					? 0xD1C0 | offsetRegister
					: 0xD1C8 | (offsetRegister - 8)));
			if (width == 4)
				_buffer.WriteWord(push.Offset + 6, 0x2010); // MOVE.L (A0),D0
			else
			{
				_buffer.WriteWord(push.Offset + 6, 0x7000); // MOVEQ #0,D0
				_buffer.WriteWord(push.Offset + 8,
					width == 1 ? 0x1010 : 0x3010); // MOVE.B/W (A0),D0
			}
			_buffer.RemoveBytes(push.Offset + replacementLength,
				originalLength - replacementLength);
			return true;
		}
		return false;
	}

	private static bool TryDecodeDirectLongRegisterPush(
		M68kEmittedInstruction instruction, out int register)
	{
		register = 0;
		if (instruction.Length != 2) return false;
		if ((instruction.Opcode & 0xFFF8) == 0x2F00)
		{
			register = instruction.Opcode & 7;
			return true;
		}
		if ((instruction.Opcode & 0xFFF8) != 0x2F08) return false;
		register = 8 + (instruction.Opcode & 7);
		return true;
	}

	private static bool TryDecodeDirectLongRegisterMove(
		M68kEmittedInstruction instruction, int destination, out int source)
	{
		source = 0;
		if (instruction.Length != 2 ||
			(instruction.Opcode & 0xF000) != 0x2000 ||
			(instruction.Opcode >> 6 & 7) != 0 ||
			(instruction.Opcode >> 9 & 7) != destination)
		{
			return false;
		}
		var mode = instruction.Opcode >> 3 & 7;
		if (mode is not (0 or 1)) return false;
		source = (mode == 0 ? 0 : 8) + (instruction.Opcode & 7);
		return true;
	}

	private bool TryResolveInternalLeafCall(M68kEmittedInstruction call,
		out int targetOffset, out int branchIndex, out int addressIndex)
	{
		targetOffset = 0;
		branchIndex = addressIndex = -1;
		for (var candidate = 0; candidate < _buffer.Branches.Count; candidate++)
		{
			var fixup = _buffer.Branches[candidate];
			if (fixup.OpcodeOffset != call.Offset ||
				!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
			branchIndex = candidate;
			return true;
		}
		for (var candidate = 0; candidate < _buffer.Addresses.Count; candidate++)
		{
			var fixup = _buffer.Addresses[candidate];
			if (fixup.Offset != call.Offset + 2 || fixup.External ||
				!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
			addressIndex = candidate;
			return true;
		}
		return false;
	}

	private bool TryGetLeafMemoryReadWidth(int offset, out int width)
	{
		width = 0;
		if (offset < 0 || offset + 11 >= _buffer.Bytes.Count ||
			_buffer.ReadWord(offset) != 0x202F ||
			_buffer.ReadWord(offset + 2) != 4 ||
			_buffer.ReadWord(offset + 4) != 0x2041 ||
			_buffer.ReadWord(offset + 6) != 0xD1C0)
		{
			return false;
		}
		if (_buffer.ReadWord(offset + 8) == 0x2010 &&
			_buffer.ReadWord(offset + 10) == 0x4E75)
		{
			width = 4;
			return true;
		}
		if (offset + 13 >= _buffer.Bytes.Count ||
			_buffer.ReadWord(offset + 8) != 0x7000 ||
			_buffer.ReadWord(offset + 12) != 0x4E75)
		{
			return false;
		}
		var load = _buffer.ReadWord(offset + 10);
		if (load == 0x1010) width = 1;
		else if (load == 0x3010) width = 2;
		return width != 0;
	}

	private bool TryGetLeafMemoryWriteWidth(int offset, out int width)
	{
		width = 0;
		if (offset < 0 || offset + 21 >= _buffer.Bytes.Count ||
			_buffer.ReadWord(offset) != 0x2F02 ||
			_buffer.ReadWord(offset + 2) != 0x242F ||
			_buffer.ReadWord(offset + 4) != 12 ||
			_buffer.ReadWord(offset + 6) != 0x202F ||
			_buffer.ReadWord(offset + 8) != 8 ||
			_buffer.ReadWord(offset + 10) != 0x2041)
		{
			return false;
		}
		if (_buffer.ReadWord(offset + 12) == 0x2202 &&
			_buffer.ReadWord(offset + 14) == 0xD1C0 &&
			_buffer.ReadWord(offset + 16) == 0x2081 &&
			_buffer.ReadWord(offset + 18) == 0x241F &&
			_buffer.ReadWord(offset + 20) == 0x4E75)
		{
			width = 4;
			return true;
		}
		if (offset + 23 >= _buffer.Bytes.Count ||
			_buffer.ReadWord(offset + 12) != 0x7200 ||
			_buffer.ReadWord(offset + 16) != 0xD1C0 ||
			_buffer.ReadWord(offset + 20) != 0x241F ||
			_buffer.ReadWord(offset + 22) != 0x4E75)
		{
			return false;
		}
		var narrow = _buffer.ReadWord(offset + 14);
		var store = _buffer.ReadWord(offset + 18);
		if (narrow == 0x1202 && store == 0x1081) width = 1;
		else if (narrow == 0x3202 && store == 0x3081) width = 2;
		return width != 0;
	}

	private bool TryFoldConstantAddressRead(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var constant = instructions[index];
			var address = instructions[index + 1];
			var moveAddress = instructions[index + 2];
			var addOffset = instructions[index + 3];
			var load = instructions[index + 4];
			if ((constant.Opcode & 0xF100) != 0x7000 ||
				constant.Length != 2 ||
				!TryGetDirectRegisterMove(address, destination: 1,
					out var addressSource) ||
				moveAddress.Opcode != 0x2041 || moveAddress.Length != 2 ||
				addOffset.Opcode != (0xD1C0 | (constant.Opcode >> 9 & 7)) ||
				addOffset.Length != 2 ||
				load.Opcode != 0x2010 || load.Length != 2 ||
				HasLabelAt(address.Offset) && !CanRelocateLabels(address.Offset) ||
				HasLabelAt(moveAddress.Offset) && !CanRelocateLabels(moveAddress.Offset) ||
				HasLabelAt(addOffset.Offset) && !CanRelocateLabels(addOffset.Offset) ||
				HasLabelAt(load.Offset) && !CanRelocateLabels(load.Offset) ||
				!dataflow.TryGetFacts(load.Offset, out var facts))
			{
				continue;
			}

			var constantRegister = constant.Opcode >> 9 & 7;
			if (constantRegister != 0 &&
				(facts.LiveDataAfter & (1 << constantRegister)) != 0)
			{
				continue;
			}
			var displacement = unchecked((sbyte)constant.Opcode);
			var keepD1 = (facts.LiveDataAfter & (1 << 1)) != 0;
			var offset = constant.Offset;
			if (keepD1)
			{
				_buffer.WriteWord(offset, address.Opcode);
				_buffer.WriteWord(offset + 2, 0x2041); // MOVEA.L D1,A0
				offset += 4;
			}
			else
			{
				_buffer.WriteWord(offset, (ushort)(addressSource < 8
					? 0x2040 | addressSource
					: 0x2048 | (addressSource - 8))); // MOVEA.L source,A0
				offset += 2;
			}
			if (displacement == 0)
			{
				_buffer.WriteWord(offset, 0x2010); // MOVE.L (A0),D0
				offset += 2;
			}
			else
			{
				_buffer.WriteWord(offset, 0x2028); // MOVE.L d16(A0),D0
				_buffer.WriteWord(offset + 2, unchecked((ushort)displacement));
				offset += 4;
			}
			var originalEnd = load.Offset + load.Length;
			MoveLabelsToOffset(address.Offset, originalEnd, constant.Offset);
			_buffer.RemoveBytes(offset, originalEnd - offset);
			return true;
		}
		return false;

		static bool TryGetDirectRegisterMove(M68kEmittedInstruction instruction,
			int destination, out int source)
		{
			source = 0;
			if (instruction.Length != 2 ||
				(instruction.Opcode & 0xF000) != 0x2000 ||
				(instruction.Opcode >> 6 & 7) != 0 ||
				(instruction.Opcode >> 9 & 7) != destination)
				return false;
			var mode = instruction.Opcode >> 3 & 7;
			if (mode is not (0 or 1)) return false;
			source = (mode == 0 ? 0 : 8) + (instruction.Opcode & 7);
			return true;
		}
	}

	private bool TryFoldLeafMemoryWriteCall(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var valuePush = instructions[index];
			var offsetPush = instructions[index + 1];
			var receiver = instructions[index + 2];
			var call = instructions[index + 3];
			var cleanup = instructions[index + 4];
			if (!TryGetMemoryPushSource(valuePush, out var valueMode,
					out var valueRegister) ||
				!TryGetDirectRegisterPush(offsetPush, out var offsetRegister) ||
				offsetRegister == 8 ||
				valueMode is 1 or 2 or 5 && valueRegister == 0 ||
				!TryGetDirectRegisterMove(receiver, destination: 0, out _) ||
				call.Kind != M68kInstructionKind.Call || call.Length is not (4 or 6) ||
				cleanup.Opcode != 0x508F || cleanup.Length != 2 ||
				HasLabelAt(offsetPush.Offset) && !CanRelocateLabels(offsetPush.Offset) ||
				HasLabelAt(receiver.Offset) && !CanRelocateLabels(receiver.Offset) ||
				HasLabelAt(call.Offset) ||
				HasLabelAt(cleanup.Offset) && !CanRelocateLabels(cleanup.Offset) ||
				!TryResolveInternalCall(call, out var targetOffset,
					out var branchIndex, out var addressIndex) ||
				!TryGetLeafMemoryWriteWidth(targetOffset, out var width) ||
				!dataflow.TryGetFacts(cleanup.Offset, out var facts) ||
				(facts.LiveDataAfter & 0x0003) != 0 ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var originalLength = cleanup.Offset + cleanup.Length - valuePush.Offset;
			var replacementLength = 6 + valuePush.Length;
			if (replacementLength >= originalLength) continue;
			if (branchIndex >= 0) _buffer.Branches.RemoveAt(branchIndex);
			if (addressIndex >= 0) _buffer.Addresses.RemoveAt(addressIndex);
			MoveLabelsToOffset(offsetPush.Offset,
				call.Offset + call.Length, valuePush.Offset);
			MoveLabelsToOffset(cleanup.Offset,
				cleanup.Offset + cleanup.Length,
				valuePush.Offset + replacementLength);
			var offset = valuePush.Offset;
			_buffer.WriteWord(offset, 0x2041); // MOVEA.L D1,A0
			_buffer.WriteWord(offset + 2, (ushort)(offsetRegister < 8
				? 0xD1C0 | offsetRegister
				: 0xD1C8 | (offsetRegister - 8))); // ADDA.L offset,A0
			offset += 4;
			_buffer.WriteWord(offset,
				0x2000 | (valuePush.Opcode & 0x003F)); // MOVE.L value,D0
			if (valuePush.Length >= 4)
				_buffer.WriteWord(offset + 2, valuePush.ExtensionWord);
			if (valuePush.Length >= 6)
				_buffer.WriteWord(offset + 4, (ushort)valuePush.ExtensionLong);
			offset += valuePush.Length;
			_buffer.WriteWord(offset, width switch
			{
				1 => 0x1080, // MOVE.B D0,(A0)
				2 => 0x3080, // MOVE.W D0,(A0)
				_ => 0x2080, // MOVE.L D0,(A0)
			});
			offset += 2;
			_buffer.RemoveBytes(offset, originalLength - replacementLength);
			return true;
		}
		return false;

		static bool TryGetMemoryPushSource(M68kEmittedInstruction instruction,
			out int mode, out int register)
		{
			mode = register = 0;
			if ((instruction.Opcode & 0xFFC0) != 0x2F00) return false;
			mode = instruction.Opcode >> 3 & 7;
			register = instruction.Opcode & 7;
			if (mode is not (0 or 1 or 2 or 5)) return false;
			return instruction.Length == (mode == 5 ? 4 : 2);
		}

		static bool TryGetDirectRegisterPush(
			M68kEmittedInstruction instruction, out int register)
		{
			register = 0;
			if (instruction.Length != 2) return false;
			if ((instruction.Opcode & 0xFFF8) == 0x2F00)
			{
				register = instruction.Opcode & 7;
				return true;
			}
			if ((instruction.Opcode & 0xFFF8) != 0x2F08) return false;
			register = 8 + (instruction.Opcode & 7);
			return true;
		}

		static bool TryGetDirectRegisterMove(M68kEmittedInstruction instruction,
			int destination, out int source)
		{
			source = 0;
			if (instruction.Length != 2 ||
				(instruction.Opcode & 0xF000) != 0x2000 ||
				(instruction.Opcode >> 6 & 7) != 0 ||
				(instruction.Opcode >> 9 & 7) != destination)
				return false;
			var mode = instruction.Opcode >> 3 & 7;
			if (mode is not (0 or 1)) return false;
			source = (mode == 0 ? 0 : 8) + (instruction.Opcode & 7);
			return true;
		}

		bool TryResolveInternalCall(M68kEmittedInstruction call,
			out int targetOffset, out int branchIndex, out int addressIndex)
		{
			targetOffset = 0;
			branchIndex = addressIndex = -1;
			for (var candidate = 0; candidate < _buffer.Branches.Count; candidate++)
			{
				var fixup = _buffer.Branches[candidate];
				if (fixup.OpcodeOffset != call.Offset ||
					!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
				branchIndex = candidate;
				return true;
			}
			for (var candidate = 0; candidate < _buffer.Addresses.Count; candidate++)
			{
				var fixup = _buffer.Addresses[candidate];
				if (fixup.Offset != call.Offset + 2 || fixup.External ||
					!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
				addressIndex = candidate;
				return true;
			}
			return false;
		}

	}

	private bool TryFoldLeafMemoryWriteCallWithLateAddress(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 5 < instructions.Count; index++)
		{
			var valuePush = instructions[index];
			var offsetPush = instructions[index + 1];
			var receiver = instructions[index + 2];
			var address = instructions[index + 3];
			var call = instructions[index + 4];
			var cleanup = instructions[index + 5];
			if (!TryGetMemoryPushSource(valuePush, out var valueMode,
					out var valueRegister) ||
				!TryGetDirectRegisterPush(offsetPush, out var offsetRegister) ||
				offsetRegister == 8 ||
				!TryGetDirectRegisterMove(receiver, destination: 0, out _) ||
				!TryGetDirectRegisterMove(address, destination: 1,
					out var addressRegister) ||
				call.Kind != M68kInstructionKind.Call || call.Length is not (4 or 6) ||
				cleanup.Opcode != 0x508F || cleanup.Length != 2 ||
				HasLabelAt(offsetPush.Offset) && !CanRelocateLabels(offsetPush.Offset) ||
				HasLabelAt(receiver.Offset) && !CanRelocateLabels(receiver.Offset) ||
				HasLabelAt(address.Offset) && !CanRelocateLabels(address.Offset) ||
				HasLabelAt(call.Offset) ||
				HasLabelAt(cleanup.Offset) && !CanRelocateLabels(cleanup.Offset) ||
				!TryResolveInternalCall(call, out var targetOffset,
					out var branchIndex, out var addressIndex) ||
				!TryGetLeafMemoryWriteWidth(targetOffset, out var width) ||
				!dataflow.TryGetFacts(cleanup.Offset, out var facts) ||
				(facts.LiveDataAfter & 0x0003) != 0 ||
				facts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var valueUsesA0 = valueMode is 1 or 2 or 5 && valueRegister == 0;
			if (valueUsesA0 && (addressRegister == 0 || offsetRegister == 0))
				continue;
			var originalLength = cleanup.Offset + cleanup.Length - valuePush.Offset;
			var replacementLength = 6 + valuePush.Length;
			if (replacementLength >= originalLength) continue;
			if (branchIndex >= 0) _buffer.Branches.RemoveAt(branchIndex);
			if (addressIndex >= 0) _buffer.Addresses.RemoveAt(addressIndex);
			MoveLabelsToOffset(offsetPush.Offset,
				call.Offset + call.Length, valuePush.Offset);
			MoveLabelsToOffset(cleanup.Offset,
				cleanup.Offset + cleanup.Length,
				valuePush.Offset + replacementLength);

			var offset = valuePush.Offset;
			if (valueUsesA0)
			{
				EmitValueLoad(valuePush, offset);
				offset += valuePush.Length;
			}
			EmitAddressLoad(addressRegister, offset);
			offset += 2;
			_buffer.WriteWord(offset, (ushort)(offsetRegister < 8
				? 0xD1C0 | offsetRegister
				: 0xD1C8 | (offsetRegister - 8))); // ADDA.L offset,A0
			offset += 2;
			if (!valueUsesA0)
			{
				EmitValueLoad(valuePush, offset);
				offset += valuePush.Length;
			}
			_buffer.WriteWord(offset, width switch
			{
				1 => 0x1080, // MOVE.B D0,(A0)
				2 => 0x3080, // MOVE.W D0,(A0)
				_ => 0x2080, // MOVE.L D0,(A0)
			});
			offset += 2;
			_buffer.RemoveBytes(offset, originalLength - replacementLength);
			return true;
		}
		return false;

		void EmitValueLoad(M68kEmittedInstruction valuePush, int offset)
		{
			_buffer.WriteWord(offset, 0x2000 | (valuePush.Opcode & 0x003F));
			if (valuePush.Length >= 4)
				_buffer.WriteWord(offset + 2, valuePush.ExtensionWord);
			if (valuePush.Length >= 6)
				_buffer.WriteWord(offset + 4, (ushort)valuePush.ExtensionLong);
		}

		void EmitAddressLoad(int sourceRegister, int offset) =>
			_buffer.WriteWord(offset, (ushort)(sourceRegister < 8
				? 0x2040 | sourceRegister
				: 0x2048 | (sourceRegister - 8))); // MOVEA.L source,A0

		static bool TryGetMemoryPushSource(M68kEmittedInstruction instruction,
			out int mode, out int register)
		{
			mode = register = 0;
			if ((instruction.Opcode & 0xFFC0) != 0x2F00) return false;
			mode = instruction.Opcode >> 3 & 7;
			register = instruction.Opcode & 7;
			if (mode is not (0 or 1 or 2 or 5)) return false;
			return instruction.Length == (mode == 5 ? 4 : 2);
		}

		static bool TryGetDirectRegisterPush(
			M68kEmittedInstruction instruction, out int register)
		{
			register = 0;
			if (instruction.Length != 2) return false;
			if ((instruction.Opcode & 0xFFF8) == 0x2F00)
			{
				register = instruction.Opcode & 7;
				return true;
			}
			if ((instruction.Opcode & 0xFFF8) != 0x2F08) return false;
			register = 8 + (instruction.Opcode & 7);
			return true;
		}

		static bool TryGetDirectRegisterMove(M68kEmittedInstruction instruction,
			int destination, out int source)
		{
			source = 0;
			if (instruction.Length != 2 ||
				(instruction.Opcode & 0xF000) != 0x2000 ||
				(instruction.Opcode >> 6 & 7) != 0 ||
				(instruction.Opcode >> 9 & 7) != destination)
				return false;
			var mode = instruction.Opcode >> 3 & 7;
			if (mode is not (0 or 1)) return false;
			source = (mode == 0 ? 0 : 8) + (instruction.Opcode & 7);
			return true;
		}

		bool TryResolveInternalCall(M68kEmittedInstruction call,
			out int targetOffset, out int branchIndex, out int addressIndex)
		{
			targetOffset = 0;
			branchIndex = addressIndex = -1;
			for (var candidate = 0; candidate < _buffer.Branches.Count; candidate++)
			{
				var fixup = _buffer.Branches[candidate];
				if (fixup.OpcodeOffset != call.Offset ||
					!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
				branchIndex = candidate;
				return true;
			}
			for (var candidate = 0; candidate < _buffer.Addresses.Count; candidate++)
			{
				var fixup = _buffer.Addresses[candidate];
				if (fixup.Offset != call.Offset + 2 || fixup.External ||
					!_buffer.Labels.TryGetValue(fixup.Target, out targetOffset)) continue;
				addressIndex = candidate;
				return true;
			}
			return false;
		}

	}

	private bool TryFoldConstantDirectAddressRead(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 3 < instructions.Count; index++)
		{
			var constant = instructions[index];
			var moveAddress = instructions[index + 1];
			var addOffset = instructions[index + 2];
			var load = instructions[index + 3];
			if ((constant.Opcode & 0xF100) != 0x7000 || constant.Length != 2 ||
				!IsDirectRegisterMoveA0(moveAddress) ||
				addOffset.Opcode != (0xD1C0 | (constant.Opcode >> 9 & 7)) ||
				addOffset.Length != 2 ||
				load.Opcode != 0x2010 || load.Length != 2 ||
				HasLabelAt(moveAddress.Offset) && !CanRelocateLabels(moveAddress.Offset) ||
				HasLabelAt(addOffset.Offset) && !CanRelocateLabels(addOffset.Offset) ||
				HasLabelAt(load.Offset) && !CanRelocateLabels(load.Offset) ||
				!dataflow.TryGetFacts(load.Offset, out var facts))
			{
				continue;
			}
			var constantRegister = constant.Opcode >> 9 & 7;
			if (constantRegister != 0 &&
				(facts.LiveDataAfter & (1 << constantRegister)) != 0)
				continue;

			var displacement = unchecked((sbyte)constant.Opcode);
			var offset = constant.Offset;
			_buffer.WriteWord(offset, moveAddress.Opcode);
			offset += 2;
			if (displacement == 0)
			{
				_buffer.WriteWord(offset, 0x2010);
				offset += 2;
			}
			else
			{
				_buffer.WriteWord(offset, 0x2028);
				_buffer.WriteWord(offset + 2, unchecked((ushort)displacement));
				offset += 4;
			}
			var originalEnd = load.Offset + load.Length;
			MoveLabelsToOffset(moveAddress.Offset, originalEnd, constant.Offset);
			_buffer.RemoveBytes(offset, originalEnd - offset);
			return true;
		}
		return false;

		static bool IsDirectRegisterMoveA0(M68kEmittedInstruction instruction)
		{
			if (instruction.Length != 2 ||
				(instruction.Opcode & 0xF000) != 0x2000 ||
				(instruction.Opcode >> 6 & 7) != 1 ||
				(instruction.Opcode >> 9 & 7) != 0)
				return false;
			return (instruction.Opcode >> 3 & 7) is 0 or 1;
		}
	}

	private static bool IsStackAddressLoad(M68kEmittedInstruction instruction) =>
		(instruction.Opcode & 0xF1FF) == 0x2057 && instruction.Length == 2 ||
		(instruction.Opcode & 0xF1FF) == 0x206F &&
			instruction.Length == 4 &&
			instruction.ExtensionWord == 0;

	private bool TryFoldAdjacentStackReleases()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var first = instructions[index];
			var second = instructions[index + 1];
			if (first.Opcode != 0x4FEF || first.Length != 4 ||
				second.Opcode != 0x4FEF || second.Length != 4 ||
				IsReferencedLabelAt(first.Offset) || IsReferencedLabelAt(second.Offset) ||
				HasAddressFixupAt(first.Offset + 2) || HasAddressFixupAt(second.Offset + 2))
			{
				continue;
			}
			var combined = unchecked((short)first.ExtensionWord) + unchecked((short)second.ExtensionWord);
			if (combined is <= 0 or > short.MaxValue)
			{
				continue;
			}
			_buffer.WriteWord(first.Offset + 2, combined);
			_buffer.RemoveBytes(second.Offset, second.Length);
			return true;
		}
		return false;
	}

	private bool TryRemoveUnusedRegisterStackPreservation()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var push = instructions[index];
			var move = instructions[index + 1];
			var pop = instructions[index + 2];
			if ((push.Opcode & 0xFFF8) != 0x2F00 || push.Length != 2 ||
				(pop.Opcode & 0xF1FF) != 0x201F || pop.Length != 2 ||
				((push.Opcode & 7) != ((pop.Opcode >> 9) & 7)) ||
				move.Length != 6 || (move.Opcode & 0x3000) != 0x2000 ||
				((move.Opcode >> 3) & 7) != 5 ||
				(move.Opcode & 7) != 7 || ((move.Opcode >> 6) & 7) != 5 ||
				((move.Opcode >> 9) & 7) != 7 ||
				IsReferencedLabelAt(push.Offset) || IsReferencedLabelAt(move.Offset) ||
				IsReferencedLabelAt(pop.Offset) || HasAddressFixupAt(move.Offset + 2) ||
				HasAddressFixupAt(move.Offset + 4))
			{
				continue;
			}
			var source = unchecked((short)move.ExtensionWord) - 4;
			var destination = unchecked((short)_buffer.ReadWord(move.Offset + 4)) - 4;
			_buffer.WriteWord(move.Offset + 2, source);
			_buffer.WriteWord(move.Offset + 4, destination);
			_buffer.RemoveBytes(pop.Offset, pop.Length);
			_buffer.RemoveBytes(push.Offset, push.Length);
			return true;
		}
		return false;
	}

	private bool TryRemoveRedundantRegisterSpill(M68kInstructionDataflow dataflow)
	{
		// Earlier successful rewrites short-circuit the round before this check.
		// The round's original snapshot is therefore still the current input.
		var instructions = dataflow.Instructions;
		M68kOptimizationProfiler.Count("dataflow.spill-snapshot-reuses");

		for (var pushIndex = 0; pushIndex + 2 < instructions.Count; pushIndex++)
		{
			var push = instructions[pushIndex];
			var reload = instructions[pushIndex + 1];
			var pushesRegister = (push.Opcode & 0xFFF8) == 0x2F00 &&
				push.Length == 2;
			var pushesImmediate = push.Opcode == 0x2F3C &&
				push.Length == 6;
			if ((!pushesRegister && !pushesImmediate) ||
				(reload.Opcode & 0xF1FF) != 0x2017 ||
				reload.Length != 2 ||
				(pushesRegister &&
					(push.Opcode & 7) != ((reload.Opcode >> 9) & 7)) ||
				IsReferencedLabelAt(reload.Offset))
			{
				continue;
			}

			var cleanupIndex = pushIndex + 2;
			while (cleanupIndex < instructions.Count &&
				instructions[cleanupIndex].Opcode != 0x588F)
			{
				var expression = instructions[cleanupIndex];
				if (IsReferencedLabelAt(expression.Offset) ||
					!dataflow.TryGetFacts(expression.Offset, out var facts) ||
					expression.Kind != M68kInstructionKind.Normal ||
					facts.Effects.IsBarrier ||
					facts.Effects.ReadsMemory != M68kMemorySet.None ||
					facts.Effects.WritesMemory != M68kMemorySet.None ||
					(facts.Effects.UsesAddress & (1 << 7)) != 0 ||
					(facts.Effects.DefinesAddress & (1 << 7)) != 0 ||
					facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
					facts.Effects.StackDelta is { } stackDelta && stackDelta != 0)
				{
					break;
				}

				cleanupIndex++;
			}

			if (cleanupIndex >= instructions.Count ||
				instructions[cleanupIndex].Length != 2 ||
				IsReferencedLabelAt(instructions[cleanupIndex].Offset))
			{
				continue;
			}
			if (instructions[cleanupIndex].Opcode != 0x588F)
			{
				continue;
			}

			_buffer.Labels.MoveOffsets(push.Offset,
				instructions[cleanupIndex].Offset + instructions[cleanupIndex].Length,
				push.Offset, includeStart: false);

			_buffer.RemoveBytes(instructions[cleanupIndex].Offset, instructions[cleanupIndex].Length);
			_buffer.RemoveBytes(reload.Offset, reload.Length);
			if (pushesImmediate)
			{
				var destinationRegister = (reload.Opcode >> 9) & 7;
				_buffer.WriteWord(
					push.Offset,
					(ushort)(0x203C | (destinationRegister << 9))); // MOVE.L #value,Dn
			}
			else
			{
				_buffer.RemoveBytes(push.Offset, push.Length);
			}
			return true;
		}

		return false;
	}

	private bool TryRewriteStackPreservation(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var store = instructions[index];
			var constant = instructions[index + 1];
			var shuffle = instructions[index + 2];
			var canonicalZeroDisplacementShuffle =
				shuffle.Opcode == 0x2F57 && shuffle.Length == 4;
			if (store.Length != 2 ||
				(store.Opcode & 0xFFF8) != 0x2E80 ||
				constant.Length != 2 ||
				(constant.Opcode & 0xF100) != 0x7000 ||
				(!canonicalZeroDisplacementShuffle &&
				 (shuffle.Opcode != 0x2F6F ||
				  shuffle.Length != 6 ||
				  shuffle.ExtensionWord != 0)) ||
				IsReferencedLabelAt(store.Offset) ||
				IsReferencedLabelAt(constant.Offset) ||
				IsReferencedLabelAt(shuffle.Offset))
			{
				continue;
			}

			var sourceRegister = store.Opcode & 7;
			var constantRegister = (constant.Opcode >> 9) & 7;
			if (sourceRegister != constantRegister)
			{
				continue;
			}

			// MC68040 issues one integer instruction per clock, so the compact
			// three-instruction final-store form below is faster there. Keep the
			// register-preserving alternative for the dual-pipeline MC68060.
			if (_cpu == M68kCpuTarget.M68060 &&
				TryGetScratchRegister(instructions, index + 2, sourceRegister, dataflow, out var scratchRegister))
			{
				if (canonicalZeroDisplacementShuffle)
				{
					// Make room for MOVE.L scratch,d16(A7); the zero-displacement
					// source was already shortened from d16(A7) to (A7).
					_buffer.InsertBytes(shuffle.Offset + 2, 2);
				}
				_buffer.WriteWord(
					store.Offset,
					0x2000 | (scratchRegister << 9) | sourceRegister);
				_buffer.WriteWord(
					shuffle.Offset,
					0x2E80 | sourceRegister);
				_buffer.WriteWord(
					shuffle.Offset + 2,
					0x2F40 | scratchRegister);
				return true;
			}

			// Store the original value in its final slot before the constant overwrites
			// the source register, then materialize the constant in the first slot.
			var destinationDisplacement = _buffer.ReadWord(
				shuffle.Offset + (canonicalZeroDisplacementShuffle ? 2 : 4));
			_buffer.WriteWord(store.Offset, 0x2F40 | sourceRegister);
			_buffer.WriteWord(store.Offset + 2, destinationDisplacement);
			_buffer.WriteWord(store.Offset + 4, constant.Opcode);
			_buffer.WriteWord(
				store.Offset + 6,
				0x2E80 | sourceRegister);
			if (!canonicalZeroDisplacementShuffle)
			{
				_buffer.RemoveBytes(store.Offset + 8, 2);
			}
			return true;
		}

		return false;
	}

	private bool TryRewriteByteStackPreservation(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 6 < instructions.Count; index++)
		{
			var save = instructions[index];
			var push = instructions[index + 1];
			var reload = instructions[index + 2];
			var copy = instructions[index + 3];
			var restore = instructions[index + 4];
			var add = instructions[index + 5];
			var store = instructions[index + 6];
			if (!TryGetByteFrameLoad(save, out var preservedRegister, out _) ||
				!TryGetByteRegisterStackPush(push.Opcode, out var pushedRegister) ||
				!TryGetByteFrameLoad(reload, out var reloadedRegister, out var reloadDisplacement) ||
				!TryGetByteDataMove(copy, out var copiedRegister, out var temporaryRegister) ||
				!TryGetByteRegisterStackPop(restore.Opcode, out var restoredRegister) ||
				!TryGetByteDataAdd(add, out var addSourceRegister, out var addDestinationRegister) ||
				!TryGetByteFrameStore(store, out var storedRegister) ||
				preservedRegister != pushedRegister ||
				preservedRegister != reloadedRegister ||
				preservedRegister != restoredRegister ||
				preservedRegister != addDestinationRegister ||
				preservedRegister != storedRegister ||
				preservedRegister != copiedRegister ||
				temporaryRegister != addSourceRegister ||
				!CanRemoveByteStackPreservation(
					push,
					reload,
					copy,
					restore,
					add,
					store,
					preservedRegister,
					temporaryRegister,
					dataflow,
					instructions,
					index + 6,
					out var preservePrimaryRegister))
			{
				continue;
			}

			var unshiftedReloadDisplacement = reloadDisplacement - 2;
			if (unshiftedReloadDisplacement < short.MinValue ||
				unshiftedReloadDisplacement > short.MaxValue)
			{
				continue;
			}

			// Dtemporary is dead until COPY overwrites it, so retain the first byte
			// there rather than using a two-byte stack slot.  The byte push made
			// subsequent A7-relative loads two bytes larger; undo that bias too.
			_buffer.WriteWord(
				save.Offset,
				(ushort)(0x102F | (temporaryRegister << 9)));
			_buffer.WriteWord(
				reload.Offset + 2,
				unchecked((ushort)unshiftedReloadDisplacement));
			_buffer.WriteWord(
				add.Offset,
				(ushort)(0xD000 | (preservedRegister << 9) | temporaryRegister));
			MoveLabelsToOffset(push.Offset, push.Offset + push.Length, save.Offset);
			MoveLabelsToOffset(copy.Offset, copy.Offset + copy.Length, reload.Offset);
			if (preservePrimaryRegister)
			{
				_buffer.WriteWord(
					restore.Offset,
					(ushort)(0x1000 | (preservedRegister << 9) | temporaryRegister));
			}
			else
			{
				_buffer.WriteWord(
					store.Offset,
					(ushort)(0x1F40 | temporaryRegister));
				MoveLabelsToOffset(restore.Offset, restore.Offset + restore.Length, add.Offset);
				_buffer.RemoveBytes(restore.Offset, restore.Length);
			}
			_buffer.RemoveBytes(copy.Offset, copy.Length);
			_buffer.RemoveBytes(push.Offset, push.Length);
			return true;
		}

		return false;
	}

	private bool CanRemoveByteStackPreservation(
		M68kEmittedInstruction push,
		M68kEmittedInstruction reload,
		M68kEmittedInstruction copy,
		M68kEmittedInstruction restore,
		M68kEmittedInstruction add,
		M68kEmittedInstruction store,
		int preservedRegister,
		int temporaryRegister,
		M68kInstructionDataflow dataflow,
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int storeIndex,
		out bool preservePrimaryRegister)
	{
		preservePrimaryRegister = false;
		if (IsReferencedLabelAt(push.Offset) ||
			IsReferencedLabelAt(reload.Offset) ||
			IsReferencedLabelAt(copy.Offset) ||
			IsReferencedLabelAt(restore.Offset) ||
			IsReferencedLabelAt(add.Offset) ||
			IsReferencedLabelAt(store.Offset) ||
			!dataflow.TryGetFacts(store.Offset, out var storeFacts))
		{
			return false;
		}

		var temporaryRegisterMask = (ushort)(1 << temporaryRegister);
		if ((storeFacts.LiveDataAfter & temporaryRegisterMask) != 0 &&
			!IsDataRegisterOverwrittenBeforeUse(
				instructions,
				storeIndex + 1,
				temporaryRegister,
				dataflow))
		{
			return false;
		}

		preservePrimaryRegister =
			(storeFacts.LiveDataAfter & (1 << preservedRegister)) != 0;
		return true;
	}

	private static bool IsDataRegisterOverwrittenBeforeUse(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var registerMask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				return false;
			}

			if (TryGetByteFrameLoad(instruction, out var frameLoadRegister, out _))
			{
				if (frameLoadRegister == register)
				{
					return true;
				}

				continue;
			}

			if (TryGetByteFrameStore(instruction, out var frameStoreRegister))
			{
				if (frameStoreRegister == register)
				{
					return false;
				}

				continue;
			}

			if (TryGetByteDataMove(
					instruction,
					out var byteMoveSourceRegister,
					out var byteMoveDestinationRegister))
			{
				if (byteMoveSourceRegister == register)
				{
					return false;
				}

				if (byteMoveDestinationRegister == register)
				{
					return true;
				}

				continue;
			}

			if (facts.Effects.IsBarrier && IsStackOnlyMove(instruction.Opcode))
			{
				continue;
			}

			if ((facts.Effects.UsesData & registerMask) != 0)
			{
				return false;
			}

			if ((facts.Effects.DefinesData & registerMask) != 0)
			{
				return true;
			}

			if (facts.Effects.IsBarrier)
			{
				return false;
			}
		}

		return false;
	}

	private static bool IsStackOnlyMove(ushort opcode)
	{
		if ((opcode & 0xF000) is not (0x1000 or 0x2000 or 0x3000))
		{
			return false;
		}

		var sourceMode = (opcode >> 3) & 7;
		var sourceRegister = opcode & 7;
		var destinationMode = (opcode >> 6) & 7;
		var destinationRegister = (opcode >> 9) & 7;
		return sourceRegister == 7 && destinationRegister == 7 &&
			sourceMode is >= 2 and <= 6 && destinationMode is >= 2 and <= 6;
	}

	private static bool TryGetByteFrameLoad(
		M68kEmittedInstruction instruction,
		out int register,
		out int displacement)
	{
		if (instruction.Length == 4 && (instruction.Opcode & 0xF1FF) == 0x102F)
		{
			register = (instruction.Opcode >> 9) & 7;
			displacement = unchecked((short)instruction.ExtensionWord);
			return true;
		}

		register = 0;
		displacement = 0;
		return false;
	}

	private static bool TryGetByteFrameStore(
		M68kEmittedInstruction instruction,
		out int register)
	{
		if (instruction.Length == 4 && (instruction.Opcode & 0xFFF8) == 0x1F40)
		{
			register = instruction.Opcode & 7;
			return true;
		}

		register = 0;
		return false;
	}

	private static bool TryGetByteDataMove(
		M68kEmittedInstruction instruction,
		out int sourceRegister,
		out int destinationRegister)
	{
		if (instruction.Length == 2 && (instruction.Opcode & 0xF1F8) == 0x1000)
		{
			sourceRegister = instruction.Opcode & 7;
			destinationRegister = (instruction.Opcode >> 9) & 7;
			return true;
		}

		sourceRegister = 0;
		destinationRegister = 0;
		return false;
	}

	private static bool TryGetByteDataAdd(
		M68kEmittedInstruction instruction,
		out int sourceRegister,
		out int destinationRegister)
	{
		if (instruction.Length == 2 && (instruction.Opcode & 0xF1F8) == 0xD000)
		{
			sourceRegister = instruction.Opcode & 7;
			destinationRegister = (instruction.Opcode >> 9) & 7;
			return true;
		}

		sourceRegister = 0;
		destinationRegister = 0;
		return false;
	}

	private bool TryGetScratchRegister(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int shuffleIndex,
		int sourceRegister,
		M68kInstructionDataflow dataflow,
		out int scratchRegister)
	{
		if (!dataflow.TryGetFacts(instructions[shuffleIndex].Offset, out var shuffleFacts))
		{
			scratchRegister = -1;
			return false;
		}

		for (var register = 0; register < 8; register++)
		{
			if (register == sourceRegister ||
				(shuffleFacts.LiveDataAfter & (1 << register)) != 0 &&
				!IsClobberedByFollowingExternalCall(instructions, shuffleIndex, register, dataflow))
			{
				continue;
			}

			scratchRegister = register;
			return true;
		}

		scratchRegister = -1;
		return false;
	}

	private static bool IsClobberedByFollowingExternalCall(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int shuffleIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var registerMask = (ushort)(1 << register);
		for (var index = shuffleIndex + 1; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if ((instruction.Opcode & 0xFFC0) == 0x4E80)
			{
				return true;
			}

			if (instruction.Kind == M68kInstructionKind.Call)
			{
				return instruction.ExternalTarget;
			}

			if (instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				(facts.Effects.UsesData & registerMask) != 0 ||
				(facts.Effects.DefinesData & registerMask) != 0)
			{
				return false;
			}
		}

		return false;
	}

	private bool TryRemoveRedundantStackArgumentShuffle()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 3 < instructions.Count; index++)
		{
			var firstPush = instructions[index];
			var secondPush = instructions[index + 1];
			var firstPop = instructions[index + 2];
			var secondPop = instructions[index + 3];
			if (firstPush.Opcode != 0x2F17 ||
				firstPush.Length != 2 ||
				secondPush.Opcode != 0x2F2F ||
				secondPush.Length != 4 ||
				(firstPop.Opcode & 0xF1FF) != 0x201F ||
				firstPop.Length != 2 ||
				(secondPop.Opcode & 0xF1FF) != 0x205F ||
				secondPop.Length != 2 ||
				IsReferencedLabelAt(secondPush.Offset) ||
				IsReferencedLabelAt(firstPop.Offset) ||
				IsReferencedLabelAt(secondPop.Offset))
			{
				continue;
			}

			var sourceDisplacement = unchecked((short)secondPush.ExtensionWord);
			var originalDisplacement = sourceDisplacement - 4;
			if (originalDisplacement < short.MinValue || originalDisplacement > short.MaxValue)
			{
				continue;
			}

			var dataRegister = (firstPop.Opcode >> 9) & 7;
			var addressRegister = (secondPop.Opcode >> 9) & 7;
			var replacementLength = originalDisplacement == 0 ? 4 : 6;
			var endOffset = secondPop.Offset + secondPop.Length;

			_buffer.Labels.MoveOffsets(firstPush.Offset, endOffset, firstPush.Offset, includeStart: false);

			_buffer.WriteWord(
				firstPush.Offset,
				(ushort)(originalDisplacement == 0
					? 0x2017 | (dataRegister << 9)
					: 0x202F | (dataRegister << 9)));
			if (originalDisplacement != 0)
			{
				_buffer.WriteWord(firstPush.Offset + 2, unchecked((ushort)originalDisplacement));
			}

			_buffer.WriteWord(firstPush.Offset + replacementLength - 2, (ushort)(0x2057 | (addressRegister << 9)));
			_buffer.RemoveBytes(firstPush.Offset + replacementLength, endOffset - firstPush.Offset - replacementLength);
			return true;
		}

		return false;
	}

	private bool TryReplaceZeroRegisterRoundTrip()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var zero = instructions[index];
			var push = instructions[index + 1];
			var pop = instructions[index + 2];
			var dataRegister = (zero.Opcode >> 9) & 7;
			if ((zero.Opcode & 0xF100) != 0x7000 ||
				(zero.Opcode & 0xFF) != 0 ||
				zero.Length != 2 ||
				push.Opcode != (ushort)(0x2F00 | dataRegister) ||
				push.Length != 2 ||
				pop.Opcode != (ushort)(0x201F | (dataRegister << 9)) ||
				pop.Length != 2 ||
				IsReferencedLabelAt(push.Offset) ||
				IsReferencedLabelAt(pop.Offset))
			{
				continue;
			}

			MoveLabelsToOffset(push.Offset, pop.Offset + pop.Length, zero.Offset);
			_buffer.WriteWord(zero.Offset, (ushort)(0x4280 | dataRegister));
			_buffer.RemoveBytes(zero.Offset + 2, push.Length + pop.Length);
			return true;
		}

		return false;
	}

	private bool TryReplaceZeroStackPush(M68kInstructionDataflow dataflow)
	{
		// On MC68000, CLR.L -(A7) and MOVEQ+MOVE.L take the same total
		// cycles, but CLR performs a read-before-write bus cycle.  This is a
		// size optimization only on that CPU, not a speed optimization.
		if (_cpu == M68kCpuTarget.M68000)
		{
			return false;
		}

		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var zero = instructions[index];
			var push = instructions[index + 1];
			var dataRegister = (zero.Opcode >> 9) & 7;
			if ((zero.Opcode & 0xF1FF) != 0x7000 ||
				zero.Length != 2 ||
				push.Opcode != (ushort)(0x2F00 | dataRegister) ||
				push.Length != 2 ||
				IsReferencedLabelAt(push.Offset) ||
				!dataflow.TryGetFacts(push.Offset, out var pushFacts) ||
				(pushFacts.LiveDataAfter & (1 << dataRegister)) != 0)
			{
				continue;
			}

			_buffer.WriteWord(zero.Offset, 0x42A7); // CLR.L -(A7)
			_buffer.RemoveBytes(push.Offset, push.Length);
			return true;
		}

		return false;
	}

	private bool TryReplaceClearStackRoundTrip()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var clear = instructions[index];
			var pop = instructions[index + 1];
			if (clear.Opcode != 0x42A7 ||
				clear.Length != 2 ||
				(pop.Opcode & 0xF1FF) != 0x201F ||
				pop.Length != 2 ||
				IsReferencedLabelAt(pop.Offset))
			{
				continue;
			}

			var dataRegister = (pop.Opcode >> 9) & 7;
			MoveLabelsToOffset(pop.Offset, pop.Offset + pop.Length, clear.Offset);
			_buffer.WriteWord(clear.Offset, (ushort)(0x4280 | dataRegister)); // CLR.L Dn
			_buffer.RemoveBytes(pop.Offset, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveZeroExtendedByteRegisterStackRoundTrip()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var push = instructions[index];
			var widen = instructions[index + 1];
			var pop = instructions[index + 2];
			if (push.Length != 2 ||
				!TryGetByteRegisterStackPush(push.Opcode, out var sourceRegister) ||
				widen.Length != 2 ||
				(widen.Opcode & 0xF100) != 0x7000 ||
				(widen.Opcode & 0xFF) != 0 ||
				pop.Length != 2 ||
				!TryGetByteRegisterStackPop(pop.Opcode, out var destinationRegister) ||
				sourceRegister == destinationRegister ||
				IsReferencedLabelAt(widen.Offset) ||
				IsReferencedLabelAt(pop.Offset))
			{
				continue;
			}

			MoveLabelsToOffset(
				widen.Offset,
				pop.Offset + pop.Length,
				push.Offset);
			_buffer.WriteWord(
				push.Offset,
				(ushort)(0x7000 | (destinationRegister << 9)));
			_buffer.WriteWord(
				push.Offset + push.Length,
				(ushort)(0x1000 | (destinationRegister << 9) | sourceRegister));
			_buffer.RemoveBytes(pop.Offset, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveByteRegisterStackRoundTrip()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var pop = instructions[index + 1];
			if (push.Length != 2 ||
				!TryGetByteRegisterStackPush(push.Opcode, out var sourceRegister) ||
				pop.Length != 2 ||
				!TryGetByteRegisterStackPop(pop.Opcode, out var destinationRegister) ||
				IsReferencedLabelAt(pop.Offset))
			{
				continue;
			}

			var replacement = sourceRegister == destinationRegister
				? (ushort)(0x4A00 | sourceRegister) // TST.B Dn preserves the final MOVE.B flags.
				: (ushort)(0x1000 | (destinationRegister << 9) | sourceRegister);
			MoveLabelsToOffset(
				push.Offset + push.Length,
				pop.Offset + pop.Length,
				push.Offset);
			_buffer.WriteWord(push.Offset, replacement);
			_buffer.RemoveBytes(pop.Offset, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveByteMaskAndTestBeforeFrameStore()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var mask = instructions[index];
			var test = instructions[index + 1];
			var store = instructions[index + 2];
			var dataRegister = mask.Opcode & 7;
			if (mask.Opcode != (ushort)(0x0280 | dataRegister) ||
				mask.Length != 6 ||
				_buffer.ReadLong(mask.Offset + 2) != 0x000000FF ||
				test.Opcode != (ushort)(0x4A00 | dataRegister) ||
				test.Length != 2 ||
				store.Opcode != (ushort)(0x1F40 | dataRegister) ||
				store.Length != 4)
			{
				continue;
			}

			// MOVE.B to the frame slot writes the same byte and establishes the
			// same final condition codes as TST.B, so neither predecessor is needed.
			MoveLabelsToOffset(mask.Offset, test.Offset + test.Length, store.Offset);
			_buffer.RemoveBytes(mask.Offset, mask.Length + test.Length);
			return true;
		}

		return false;
	}

	private bool TryMaterializeZeroExtendedByteCopy(
		M68kInstructionDataflow dataflow)
	{
		const M68kConditionCodeSet logicalConditions =
			M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow |
			M68kConditionCodeSet.Carry;
		var instructions = dataflow.Instructions;
		for (var copyIndex = 0; copyIndex + 1 < instructions.Count; copyIndex++)
		{
			var copy = instructions[copyIndex];
			if ((copy.Opcode & 0xF1F8) != 0x2000 ||
				copy.Length != 2 ||
				!dataflow.TryGetFacts(copy.Offset, out var copyFacts) ||
				copyFacts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var source = copy.Opcode & 7;
			var destination = (copy.Opcode >> 9) & 7;
			if (source == destination)
			{
				continue;
			}

			var destinationMask = (ushort)(1 << destination);
			for (var index = copyIndex + 1; index < instructions.Count; index++)
			{
				var instruction = instructions[index];
				if (IsReferencedLabelAt(instruction.Offset) ||
					!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
					facts.Effects.IsBarrier)
				{
					break;
				}

				if (instruction.Opcode == (ushort)(0x0280 | destination) &&
					instruction.Length == 6 &&
					instruction.ExtensionLong == 0x000000FF &&
					(facts.LiveConditionsAfter & logicalConditions) == 0)
				{
					var redundantMasks = new List<M68kEmittedInstruction> { instruction };
					for (var laterIndex = index + 1;
						laterIndex < instructions.Count;
						laterIndex++)
					{
						var later = instructions[laterIndex];
						if (IsReferencedLabelAt(later.Offset) ||
							!dataflow.TryGetFacts(later.Offset, out var laterFacts) ||
							laterFacts.Effects.IsBarrier)
						{
							break;
						}
						if (later.Opcode == instruction.Opcode &&
							later.Length == instruction.Length &&
							later.ExtensionLong == instruction.ExtensionLong &&
							(laterFacts.LiveConditionsAfter & logicalConditions) == 0)
						{
							redundantMasks.Add(later);
							continue;
						}
						if ((laterFacts.Effects.DefinesData & destinationMask) != 0)
						{
							break;
						}
					}

					foreach (var redundantMask in redundantMasks.AsEnumerable().Reverse())
					{
						_buffer.RemoveBytes(redundantMask.Offset, redundantMask.Length);
					}
					_buffer.InsertBytes(copy.Offset, 2);
					_buffer.WriteWord(
						copy.Offset,
						0x7000 | (destination << 9)); // MOVEQ #0,Dd
					_buffer.WriteWord(
						copy.Offset + 2,
						0x1000 | (destination << 9) | source); // MOVE.B Ds,Dd
					return true;
				}

				if ((facts.Effects.DefinesData & destinationMask) != 0 ||
					(facts.Effects.UsesData & destinationMask) != 0 &&
					!ObservesOnlyLowByte(instruction, destination))
				{
					break;
				}
			}
		}

		return false;
	}

	private bool TryMaterializeZeroExtendedWordCopy(
		M68kInstructionDataflow dataflow)
	{
		const M68kConditionCodeSet logicalConditions =
			M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow |
			M68kConditionCodeSet.Carry;
		var instructions = dataflow.Instructions;
		for (var copyIndex = 0; copyIndex + 1 < instructions.Count; copyIndex++)
		{
			var copy = instructions[copyIndex];
			var adjacentNormalization = instructions[copyIndex + 1];
			if ((copy.Opcode & 0xF1F8) == 0x2000 &&
				copy.Length == 2 &&
				(copy.Opcode & 7) != ((copy.Opcode >> 9) & 7) &&
				!IsReferencedLabelAt(adjacentNormalization.Offset) &&
				(adjacentNormalization.Opcode & 0xFFF8) == 0x0280 &&
				adjacentNormalization.Length == 6 &&
				adjacentNormalization.ExtensionLong == 0x0000FFFF &&
				(adjacentNormalization.Opcode & 7) == ((copy.Opcode >> 9) & 7) &&
				dataflow.TryGetFacts(adjacentNormalization.Offset, out var adjacentFacts) &&
				(adjacentFacts.LiveConditionsAfter & logicalConditions) == 0)
			{
				var longSource = copy.Opcode & 7;
				var longDestination = (copy.Opcode >> 9) & 7;
				_buffer.WriteWord(
					copy.Offset,
					0x7000 | (longDestination << 9)); // MOVEQ #0,Dd
				_buffer.WriteWord(
					adjacentNormalization.Offset,
					0x3000 | (longDestination << 9) | longSource); // MOVE.W Ds,Dd
				_buffer.RemoveBytes(adjacentNormalization.Offset + 2, 4);
				return true;
			}
			if ((copy.Opcode & 0xF1F8) != 0x3000 ||
				copy.Length != 2 ||
				!dataflow.TryGetFacts(copy.Offset, out var copyFacts) ||
				copyFacts.LiveConditionsAfter != M68kConditionCodeSet.None)
			{
				continue;
			}

			var source = copy.Opcode & 7;
			var destination = (copy.Opcode >> 9) & 7;
			if (source == destination)
			{
				continue;
			}
			var destinationMask = (ushort)(1 << destination);
			for (var index = copyIndex + 1; index < instructions.Count; index++)
			{
				var instruction = instructions[index];
				if (IsReferencedLabelAt(instruction.Offset) ||
					!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
					facts.Effects.IsBarrier)
				{
					break;
				}
				if (instruction.Opcode == (ushort)(0x0280 | destination) &&
					instruction.Length == 6 &&
					instruction.ExtensionLong == 0x0000FFFF &&
					(facts.LiveConditionsAfter & logicalConditions) == 0)
				{
					_buffer.RemoveBytes(instruction.Offset, instruction.Length);
					_buffer.InsertBytes(copy.Offset, 2);
					_buffer.WriteWord(
						copy.Offset,
						0x7000 | (destination << 9)); // MOVEQ #0,Dd
					return true;
				}

				var isWordRegisterShift =
					(instruction.Opcode & 0xF0C0) == 0xE040 &&
					(instruction.Opcode & 7) == destination;
				if (!isWordRegisterShift &&
					((facts.Effects.DefinesData & destinationMask) != 0 ||
					 (facts.Effects.UsesData & destinationMask) != 0))
				{
					break;
				}
			}
		}

		return false;
	}

	private bool TryRetargetZeroExtendedWordLoad(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 3 < instructions.Count; index++)
		{
			var clearSource = instructions[index];
			var load = instructions[index + 1];
			var clearDestination = instructions[index + 2];
			var copy = instructions[index + 3];
			if ((clearSource.Opcode & 0xF1FF) != 0x7000 ||
				clearSource.Length != 2 ||
				(load.Opcode & 0xF1FF) != 0x3039 ||
				load.Length != 6 ||
				(clearDestination.Opcode & 0xF1FF) != 0x7000 ||
				clearDestination.Length != 2 ||
				(copy.Opcode & 0xF1F8) != 0x3000 ||
				copy.Length != 2)
			{
				continue;
			}

			var source = (clearSource.Opcode >> 9) & 7;
			var destination = (clearDestination.Opcode >> 9) & 7;
			if (source == destination ||
				((load.Opcode >> 9) & 7) != source ||
				(copy.Opcode & 7) != source ||
				((copy.Opcode >> 9) & 7) != destination ||
				IsReferencedLabelAt(load.Offset) ||
				IsReferencedLabelAt(clearDestination.Offset) ||
				IsReferencedLabelAt(copy.Offset) ||
				!dataflow.TryGetFacts(copy.Offset, out var copyFacts) ||
				(copyFacts.LiveDataAfter & (1 << source)) != 0)
			{
				continue;
			}

			// Both the original copy and the retargeted load establish flags from
			// the same word value, so the final condition-code state is unchanged.
			_buffer.WriteWord(
				clearSource.Offset,
				0x7000 | (destination << 9));
			_buffer.WriteWord(
				load.Offset,
				(load.Opcode & 0xF1FF) | (destination << 9));
			_buffer.RemoveBytes(clearDestination.Offset, 4);
			return true;
		}

		return false;
	}

	private bool TryRemoveRedundantZeroBeforeWordMaskStore(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var clear = instructions[index];
			var copy = instructions[index + 1];
			var mask = instructions[index + 2];
			var set = instructions[index + 3];
			var store = instructions[index + 4];
			var destination = clear.Opcode >> 9 & 7;
			if ((clear.Opcode & 0xF1FF) != 0x7000 || clear.Length != 2 ||
				(copy.Opcode & 0xF1F8) != 0x3000 || copy.Length != 2 ||
				((copy.Opcode >> 9) & 7) != destination ||
				(mask.Opcode & 0xFFF8) != 0x0240 || mask.Length != 4 ||
				(mask.Opcode & 7) != destination ||
				(set.Opcode & 0xFFF8) != 0x0040 || set.Length != 4 ||
				(set.Opcode & 7) != destination ||
				(copy.Opcode & 7) == destination ||
				!UsesLowWordOnly(store, destination) ||
				!dataflow.TryGetFacts(store.Offset, out var storeFacts) ||
				(storeFacts.LiveDataAfter & (1 << destination)) != 0 ||
				!CanRewriteRegisterWindow(instructions, index, index + 4, dataflow))
			{
				continue;
			}

			// The copy overwrites the clear's flags. Both the address
			// and all subsequent users must be independent of the high word.
			_buffer.RemoveBytes(clear.Offset, clear.Length);
			return true;
		}

		return false;
	}

	private bool TryMaterializeZeroExtendedPartialLoad(
		M68kInstructionDataflow dataflow)
	{
		const M68kConditionCodeSet logicalConditions =
			M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow |
			M68kConditionCodeSet.Carry;
		var instructions = dataflow.Instructions;
		for (var loadIndex = 0; loadIndex + 1 < instructions.Count; loadIndex++)
		{
			var load = instructions[loadIndex];
			var sizeFamily = load.Opcode & 0xF000;
			if (sizeFamily is not (0x1000 or 0x3000) ||
				((load.Opcode >> 6) & 7) != 0)
			{
				continue;
			}

			var destination = (load.Opcode >> 9) & 7;
			var sourceMode = (load.Opcode >> 3) & 7;
			var sourceRegister = load.Opcode & 7;
			if (sourceMode == 0 && sourceRegister == destination ||
				sourceMode == 6 ||
				sourceMode == 7 && sourceRegister == 3)
			{
				// Clearing the destination first would change a self-copy or an
				// indexed effective address that reads the same data register.
				continue;
			}

			var destinationMask = (ushort)(1 << destination);
			var normalizationMask = sizeFamily == 0x1000
				? 0x000000FFu
				: 0x0000FFFFu;
			for (var index = loadIndex + 1; index < instructions.Count; index++)
			{
				var instruction = instructions[index];
				if (IsReferencedLabelAt(instruction.Offset) ||
					!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
					facts.Effects.IsBarrier)
				{
					break;
				}

				if (instruction.Opcode == (ushort)(0x0280 | destination) &&
					instruction.Length == 6 &&
					instruction.ExtensionLong == normalizationMask &&
					(facts.LiveConditionsAfter & logicalConditions) == 0)
				{
					// MOVEQ plus a partial MOVE is smaller and faster than retaining
					// the original upper bits and clearing them with ANDI.L later.
					_buffer.RemoveBytes(instruction.Offset, instruction.Length);
					_buffer.InsertBytes(load.Offset, 2);
					_buffer.WriteWord(load.Offset, 0x7000 | (destination << 9));
					return true;
				}

				if ((facts.Effects.DefinesData & destinationMask) != 0 ||
					(facts.Effects.UsesData & destinationMask) != 0)
				{
					break;
				}
			}
		}

		return false;
	}

	private static bool ObservesOnlyLowByte(
		M68kEmittedInstruction instruction,
		int register)
	{
		var opcode = instruction.Opcode;
		if ((opcode & 0xF000) == 0x1000 &&
			((opcode >> 3) & 7) == 0 &&
			(opcode & 7) == register)
		{
			return true; // MOVE.B Dn,<ea>
		}

		if ((opcode & 0xF000) is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000 &&
			(opcode & 0x00C0) == 0)
		{
			return (((opcode >> 3) & 7) == 0 && (opcode & 7) == register) ||
				((opcode >> 9) & 7) == register;
		}

		return (opcode & 0xFFF8) == 0x4A00 && (opcode & 7) == register; // TST.B Dn
	}

	private bool TryRemoveByteMasksBeforeNormalizedAdd()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 1; index + 1 < instructions.Count; index++)
		{
			var add = instructions[index];
			if (!TryGetByteDataAdd(add, out var sourceRegister, out var destinationRegister) ||
				!IsByteNormalization(instructions[index + 1], destinationRegister))
			{
				continue;
			}

			var firstIndex = index;
			while (firstIndex > 0 &&
				TryGetByteNormalizationRegister(
					instructions[firstIndex - 1],
					out var normalizedRegister) &&
				(normalizedRegister == sourceRegister ||
				 normalizedRegister == destinationRegister))
			{
				firstIndex--;
			}
			if (firstIndex == index)
			{
				continue;
			}

			var firstMask = instructions[firstIndex];
			// ADD.B observes only the low bytes, and the following mask establishes
			// the complete zero-extended result. Any input masks are therefore dead.
			MoveLabelsToOffset(
				firstMask.Offset,
				add.Offset + add.Length,
				firstMask.Offset);
			_buffer.RemoveBytes(firstMask.Offset, add.Offset - firstMask.Offset);
			return true;
		}

		return false;
	}

	private bool TryRemoveDeadByteNormalizationBeforeFrameStore(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var mask = instructions[index];
			var store = instructions[index + 1];
			if (!TryGetByteNormalizationRegister(mask, out var register) ||
				!TryGetByteFrameStore(store, out var storedRegister) ||
				storedRegister != register ||
				!dataflow.TryGetFacts(store.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << register)) != 0 &&
				!IsReplacedByNormalizedWord(
					instructions,
					index + 2,
					register,
					dataflow))
			{
				continue;
			}

			// The mask leaves the stored low byte unchanged, and MOVE.B replaces
			// all condition codes written by it. With the register dead afterwards,
			// its zero-extended upper bits are unobservable.
			_buffer.RemoveBytes(mask.Offset, mask.Length);
			return true;
		}

		return false;
	}

	private bool IsReplacedByNormalizedWord(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int index,
		int register,
		M68kInstructionDataflow dataflow)
	{
		if (index + 1 >= instructions.Count)
		{
			return false;
		}

		var move = instructions[index];
		var normalization = instructions[index + 1];
		return (move.Opcode & 0xF000) == 0x3000 && // MOVE.W <ea>,Dn
			((move.Opcode >> 6) & 7) == 0 &&
			((move.Opcode >> 9) & 7) == register &&
			((move.Opcode >> 3) & 7) == 0 && // Keep the proof to MOVE.W Dm,Dn.
			dataflow.TryGetFacts(move.Offset, out _) &&
			(normalization.Opcode & 0xFFF8) == 0x0280 &&
			(normalization.Opcode & 7) == register &&
			normalization.Length == 6 &&
			_buffer.ReadLong(normalization.Offset + 2) == 0x0000FFFF;
	}

	private bool IsByteNormalization(
		M68kEmittedInstruction instruction,
		int register) =>
		TryGetByteNormalizationRegister(instruction, out var normalizedRegister) &&
		normalizedRegister == register;

	private bool TryGetByteNormalizationRegister(
		M68kEmittedInstruction instruction,
		out int register)
	{
		register = instruction.Opcode & 7;
		return (instruction.Opcode & 0xFFF8) == 0x0280 &&
			instruction.Length == 6 &&
			_buffer.ReadLong(instruction.Offset + 2) == 0x000000FF;
	}

	private bool TryFoldByteAddIntoFrameStore(M68kInstructionDataflow dataflow)
	{
		var code = ExecutableCandidates(dataflow);
		for (int i = 0; i + 2 < code.Count; i++)
		{
			var load = code[i];
			if (!TryGetByteFrameLoad(load, out int loaded, out int displacement)) continue;
			var add = code[i + 1];
			var store = code[i + 2];
			if ((add.Opcode & 0xF1F8) != 0xD000 || add.Length != 2 ||
				!TryGetByteFrameStore(store, out int result) || (short)store.ExtensionWord != displacement ||
				(add.Opcode >> 9 & 7) != result) continue;

			// A dead result alone does not prove that the old byte at
			// this stack offset was an input to the addition.
			int source = add.Opcode & 7;
			if (source == result || loaded != result && loaded != source ||
				!dataflow.TryGetFacts(store.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << loaded | 1 << result)) != 0 ||
				(facts.LiveConditionsAfter & (M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry)) != 0 ||
				!CanRewriteRegisterWindow(code, i, i + 2, dataflow) ||
				RisksLoopPadding(store.Offset + store.Length, load.Length + add.Length)) continue;

			// ADD.B preserves the original read, write, N, Z and X.
			int delta = loaded == result ? source : result;
			_buffer.WriteWord(store.Offset, 0xD12F | delta << 9);
			MoveLabelsToOffset(load.Offset + 1, store.Offset + 1, load.Offset);
			_buffer.RemoveBytes(load.Offset, store.Offset - load.Offset);
			return true;
		}

		return false;
	}

	private bool TryFoldNormalizedWordRotateAdd(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		if (TryFoldDeferredWordRotateAdd(dataflow, instructions))
		{
			return true;
		}

		const int unmaskedPatternLength = 12;
		for (var index = 0; index + unmaskedPatternLength <= instructions.Count; index++)
		{
			var firstMove = instructions[index];
			var firstMask = instructions[index + 1];
			var leftShift = instructions[index + 2];
			var save = instructions[index + 3];
			var secondMove = instructions[index + 4];
			var secondMask = instructions[index + 5];
			var rightShiftEight = instructions[index + 6];
			var rightShiftThree = instructions[index + 7];
			var combine = instructions[index + 8];
			var possibleByteMask = instructions[index + 9];
			var hasByteMask =
				TryGetByteNormalizationRegister(possibleByteMask, out var normalizedByteRegister) &&
				possibleByteMask.Length == 6 &&
				_buffer.ReadLong(possibleByteMask.Offset + 2) == 0x000000FF;
			var addIndex = index + (hasByteMask ? 10 : 9);
			var patternLength = hasByteMask ? 13 : unmaskedPatternLength;
			if (index + patternLength > instructions.Count)
			{
				continue;
			}
			var add = instructions[addIndex];
			var copyBack = instructions[addIndex + 1];
			var resultMask = instructions[addIndex + 2];

			if ((firstMove.Opcode & 0xF1F8) != 0x3000 || // MOVE.W Ds,Dt
				firstMove.Length != 2 ||
				(secondMove.Opcode & 0xF1F8) != 0x3000 ||
				secondMove.Length != 2)
			{
				continue;
			}

			var source = firstMove.Opcode & 7;
			var temporary = (firstMove.Opcode >> 9) & 7;
			var savedLeft = (save.Opcode >> 9) & 7;
			var byteValue = add.Opcode & 7;
			if (source == temporary ||
				source == savedLeft ||
				source == byteValue ||
				hasByteMask && normalizedByteRegister != byteValue ||
				(firstMask.Opcode & 0xFFF8) != 0x0280 ||
				(firstMask.Opcode & 7) != temporary ||
				firstMask.Length != 6 ||
				_buffer.ReadLong(firstMask.Offset + 2) != 0x0000FFFF ||
				(leftShift.Opcode & 0xF1F8) != 0xE188 ||
				(leftShift.Opcode & 7) != temporary ||
				QuickCount(leftShift.Opcode) != 5 ||
				(save.Opcode & 0xF1F8) != 0x2000 ||
				(save.Opcode & 7) != temporary ||
				save.Length != 2 ||
				secondMove.Opcode != firstMove.Opcode ||
				secondMask.Opcode != firstMask.Opcode ||
				secondMask.Length != 6 ||
				_buffer.ReadLong(secondMask.Offset + 2) != 0x0000FFFF ||
				(rightShiftEight.Opcode & 0xF1F8) != 0xE080 ||
				(rightShiftEight.Opcode & 7) != temporary ||
				QuickCount(rightShiftEight.Opcode) != 8 ||
				(rightShiftThree.Opcode & 0xF1F8) != 0xE080 ||
				(rightShiftThree.Opcode & 7) != temporary ||
				QuickCount(rightShiftThree.Opcode) != 3 ||
				(combine.Opcode & 0xF1F8) != 0x8080 ||
				(combine.Opcode & 7) != savedLeft ||
				((combine.Opcode >> 9) & 7) != temporary ||
				(add.Opcode & 0xF1F8) != 0xD080 ||
				(add.Opcode & 7) != byteValue ||
				((add.Opcode >> 9) & 7) != temporary ||
				(copyBack.Opcode & 0xF1F8) != 0x2000 ||
				(copyBack.Opcode & 7) != temporary ||
				((copyBack.Opcode >> 9) & 7) != source ||
				(resultMask.Opcode & 0xFFF8) != 0x0280 ||
				(resultMask.Opcode & 7) != source ||
				resultMask.Length != 6 ||
				_buffer.ReadLong(resultMask.Offset + 2) != 0x0000FFFF ||
				IsDataRegisterReadBeforeOverwrite(
					instructions,
					index + patternLength,
					temporary,
					dataflow) ||
				IsDataRegisterReadBeforeOverwrite(
					instructions,
					index + patternLength,
					savedLeft,
					dataflow))
			{
				continue;
			}

			var endOffset = resultMask.Offset + resultMask.Length;
			if (instructions
				.Skip(index + 1)
				.Take(patternLength - 1)
				.Any(instruction => IsReferencedLabelAt(instruction.Offset)))
			{
				continue;
			}

			var offset = firstMove.Offset;
			MoveLabelsToOffset(offset + firstMove.Length, endOffset, offset);
			_buffer.WriteWord(offset, 0xE158 | (5 << 9) | source); // ROL.W #5,Ds
			var replacementLength = 10;
			var addOffset = 2;
			if (hasByteMask)
			{
				_buffer.WriteWord(offset + 2, 0x0280 | byteValue); // ANDI.L #$FF,Db
				_buffer.WriteWord(offset + 4, 0);
				_buffer.WriteWord(offset + 6, 0x00FF);
				addOffset = 8;
				replacementLength = 16;
			}
			_buffer.WriteWord(offset + addOffset, 0xD040 | (source << 9) | byteValue); // ADD.W Db,Ds
			_buffer.WriteWord(offset + addOffset + 2, 0x0280 | source); // ANDI.L #$FFFF,Ds
			_buffer.WriteWord(offset + addOffset + 4, 0);
			_buffer.WriteWord(offset + addOffset + 6, 0xFFFF);
			_buffer.RemoveBytes(
				offset + replacementLength,
				endOffset - offset - replacementLength);
			return true;
		}

		return false;
	}

	// These rotate temporaries are changed only in their low words. A MOVE.W
	// into one can therefore kill the changed bits while preserving its high word.
	private static bool IsDataLowWordReadBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var indexByOffset = instructions.Select((instruction, index) => (instruction.Offset, index))
			.ToDictionary(item => item.Offset, item => item.index);
		var pending = new Stack<int>();
		var visited = new HashSet<int>();
		pending.Push(startIndex);
		var mask = 1 << register;
		while (pending.Count != 0)
		{
			var index = pending.Pop();
			if (index >= instructions.Count || !visited.Add(index)) continue;
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return) continue;
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) || facts.Effects.IsBarrier)
				return true;

			var opcode = instruction.Opcode;
			if ((opcode & 0xFFC0) == (0x3000 | (register << 9)))
			{
				var sourceMode = (opcode >> 3) & 7;
				var sourceRegister = opcode & 7;
				// Indexed operands can consume the very word being overwritten.
				if (sourceMode == 0 && sourceRegister != register ||
					sourceMode is >= 1 and <= 5 ||
					sourceMode == 7 && sourceRegister is 0 or 1 or 2 or 4)
					continue;
			}
			if ((facts.Effects.UsesData & mask) != 0) return true;
			if ((facts.Effects.DefinesData & mask) != 0) continue;
			if (instruction.Kind is M68kInstructionKind.ConditionalBranch or
				M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc)
			{
				if (instruction.ExternalTarget || instruction.TargetOffset is not { } target ||
					!indexByOffset.TryGetValue(target, out var targetIndex)) return true;
				pending.Push(targetIndex);
				if (instruction.Kind == M68kInstructionKind.UnconditionalBranch) continue;
			}
			pending.Push(index + 1);
		}
		return false;
	}

	private bool TryFoldDeferredWordRotateAdd(
		M68kInstructionDataflow dataflow,
		IReadOnlyList<M68kEmittedInstruction> instructions)
	{
		const int unmaskedPatternLength = 9;
		for (var index = 0; index + unmaskedPatternLength <= instructions.Count; index++)
		{
			var firstMove = instructions[index];
			var leftShift = instructions[index + 1];
			var save = instructions[index + 2];
			var secondMove = instructions[index + 3];
			var rightShiftEight = instructions[index + 4];
			var rightShiftThree = instructions[index + 5];
			var combine = instructions[index + 6];
			var possibleByteMask = instructions[index + 7];
			var hasByteMask =
				TryGetByteNormalizationRegister(possibleByteMask, out var normalizedByteRegister) &&
				possibleByteMask.Length == 6 &&
				_buffer.ReadLong(possibleByteMask.Offset + 2) == 0x000000FF;
			var addIndex = index + (hasByteMask ? 8 : 7);
			var copyBackIndex = addIndex + 1;
			if (copyBackIndex >= instructions.Count)
			{
				continue;
			}

			var add = instructions[addIndex];
			var copyBack = instructions[copyBackIndex];
			var source = firstMove.Opcode & 7;
			var temporary = (firstMove.Opcode >> 9) & 7;
			var savedLeft = (save.Opcode >> 9) & 7;
			var byteValue = add.Opcode & 7;
			var result = (copyBack.Opcode >> 9) & 7;
			var combined = (combine.Opcode >> 9) & 7;
			var combineSource = combine.Opcode & 7;
			var resultMaskIndex = copyBackIndex + 1;
			var hasResultMask = resultMaskIndex < instructions.Count &&
				(instructions[resultMaskIndex].Opcode & 0xFFF8) == 0x0280 &&
				(instructions[resultMaskIndex].Opcode & 7) == result &&
				instructions[resultMaskIndex].Length == 6 &&
				_buffer.ReadLong(instructions[resultMaskIndex].Offset + 2) == 0x0000FFFF;
			var patternLength = resultMaskIndex - index + (hasResultMask ? 1 : 0);
			var lastInstruction = hasResultMask
				? instructions[resultMaskIndex]
				: copyBack;

			if ((firstMove.Opcode & 0xF1F8) != 0x3000 || // MOVE.W Ds,Dt
				firstMove.Length != 2 ||
				source == temporary ||
				source == savedLeft ||
				source == byteValue ||
				temporary == savedLeft ||
				temporary == byteValue ||
				savedLeft == byteValue ||
				hasByteMask && normalizedByteRegister != byteValue ||
				(leftShift.Opcode & 0xF1F8) != 0xE148 || // LSL.W #5,Dt
				(leftShift.Opcode & 7) != temporary ||
				QuickCount(leftShift.Opcode) != 5 ||
				(save.Opcode & 0xF1F8) != 0x3000 || // MOVE.W Dt,Dl
				(save.Opcode & 7) != temporary ||
				save.Length != 2 ||
				secondMove.Opcode != firstMove.Opcode ||
				(rightShiftEight.Opcode & 0xF1F8) != 0xE048 || // LSR.W #8,Dt
				(rightShiftEight.Opcode & 7) != temporary ||
				QuickCount(rightShiftEight.Opcode) != 8 ||
				(rightShiftThree.Opcode & 0xF1F8) != 0xE048 ||
				(rightShiftThree.Opcode & 7) != temporary ||
				QuickCount(rightShiftThree.Opcode) != 3 ||
				(combine.Opcode & 0xF1F8) != 0x8040 || // OR.W Dl,Dt or Dt,Dl
				!((combineSource == savedLeft && combined == temporary) ||
				  (combineSource == temporary && combined == savedLeft)) ||
				(add.Opcode & 0xF1F8) != 0xD040 || // ADD.W Db,Dt
				((add.Opcode >> 9) & 7) != combined ||
				(copyBack.Opcode & 0xF1F8) != 0x2000 || // MOVE.L Dt,Ds
				(copyBack.Opcode & 7) != combined ||
				result == temporary ||
				result == savedLeft ||
				result == byteValue ||
				!hasResultMask &&
					(!dataflow.TryGetFacts(copyBack.Offset, out var copyBackFacts) ||
					 copyBackFacts.LiveConditionsAfter != M68kConditionCodeSet.None) ||
				IsDataLowWordReadBeforeOverwrite(
					instructions,
					index + patternLength,
					temporary,
					dataflow) ||
				IsDataLowWordReadBeforeOverwrite(
					instructions,
					index + patternLength,
					savedLeft,
					dataflow) ||
				instructions
					.Skip(index + 1)
					.Take(patternLength - 1)
					.Any(instruction => IsReferencedLabelAt(instruction.Offset)))
			{
				continue;
			}

			var offset = firstMove.Offset;
			var endOffset = lastInstruction.Offset + lastInstruction.Length;
			MoveLabelsToOffset(offset + firstMove.Length, endOffset, offset);
			var rotateOffset = 0;
			var sameUpperWord =
				TrySplitWordRange(dataflow.GetDataValueBefore(offset, source), out _, out _, out var sourceUpper) &&
				TrySplitWordRange(dataflow.GetDataValueBefore(offset, combined), out _, out _, out var combinedUpper) &&
				sourceUpper == combinedUpper;
			if (!hasResultMask && !sameUpperWord)
			{
				// The original MOVE.L copies the combined scratch's upper word.
				// Preserve it even when it differs from the source's upper word.
				var lowSource = source;
				if (result == source)
				{
					lowSource = combined == temporary ? savedLeft : temporary;
					_buffer.WriteWord(offset, 0x3000 | (lowSource << 9) | source);
					rotateOffset = 2;
				}
				_buffer.WriteWord(offset + rotateOffset, 0x2000 | (result << 9) | combined);
				_buffer.WriteWord(offset + rotateOffset + 2, 0x3000 | (result << 9) | lowSource);
				rotateOffset += 4;
			}
			else if (result != source)
			{
				_buffer.WriteWord(
					offset,
					0x2000 | (result << 9) | source); // MOVE.L Ds,Dr
				rotateOffset = 2;
			}
			_buffer.WriteWord(
				offset + rotateOffset,
				0xE158 | (5 << 9) | result); // ROL.W #5,Dr
			var addOffset = rotateOffset + 2;
			var replacementLength = addOffset + 2;
			if (hasByteMask)
			{
				_buffer.WriteWord(offset + addOffset, 0x0280 | byteValue); // ANDI.L #$FF,Db
				_buffer.WriteWord(offset + addOffset + 2, 0);
				_buffer.WriteWord(offset + addOffset + 4, 0x00FF);
				addOffset += 6;
				replacementLength += 6;
			}
			_buffer.WriteWord(offset + addOffset, 0xD040 | (result << 9) | byteValue); // ADD.W Db,Dr
			if (hasResultMask)
			{
				_buffer.WriteWord(offset + addOffset + 2, 0x0280 | result); // ANDI.L #$FFFF,Dr
				_buffer.WriteWord(offset + addOffset + 4, 0);
				_buffer.WriteWord(offset + addOffset + 6, 0xFFFF);
				replacementLength += 6;
			}
			_buffer.RemoveBytes(offset + replacementLength, endOffset - offset - replacementLength);
			return true;
		}

		return false;
	}

	private bool TryRemoveStackDuplicateRoundTrip(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var duplicate = instructions[index];
			var pop = instructions[index + 1];
			if (duplicate.Opcode != 0x2F17 ||
				duplicate.Length != 2 ||
				pop.Length != 2 ||
				IsReferencedLabelAt(pop.Offset) ||
				!TryGetRegisterStackPop(pop.Opcode, out var destinationIsAddress, out var destinationRegister) ||
				destinationIsAddress &&
				(!dataflow.TryGetFacts(pop.Offset, out var facts) ||
				 facts.LiveConditionsAfter != M68kConditionCodeSet.None))
			{
				continue;
			}

			var opcode = destinationIsAddress
				? 0x2057 | (destinationRegister << 9)
				: 0x2017 | (destinationRegister << 9);
			MoveLabelsToOffset(pop.Offset, pop.Offset + pop.Length, duplicate.Offset);
			_buffer.WriteWord(duplicate.Offset, (ushort)opcode);
			_buffer.RemoveBytes(duplicate.Offset + duplicate.Length, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryForwardImmediateStackTemporary()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var pushIndex = 0; pushIndex + 3 < instructions.Count; pushIndex++)
		{
			var push = instructions[pushIndex];
			if (push.Opcode != 0x2F3C ||
				push.Length != 6)
			{
				continue;
			}

			var reloadIndex = pushIndex + 1;
			while (reloadIndex < instructions.Count &&
				instructions[reloadIndex].Opcode == 0x42AF &&
				instructions[reloadIndex].Length == 4 &&
				unchecked((short)instructions[reloadIndex].ExtensionWord) >= 4)
			{
				reloadIndex++;
			}

			if (reloadIndex + 1 >= instructions.Count)
			{
				continue;
			}

			var reload = instructions[reloadIndex];
			var cleanup = instructions[reloadIndex + 1];
			if ((reload.Opcode & 0xF1FF) != 0x2017 ||
				reload.Length != 2 ||
				cleanup.Opcode != 0x588F ||
				cleanup.Length != 2 ||
				IsReferencedLabelAt(reload.Offset) ||
				IsReferencedLabelAt(cleanup.Offset))
			{
				continue;
			}

			var destinationRegister = (reload.Opcode >> 9) & 7;
			_buffer.WriteWord(
				push.Offset,
				(ushort)(0x203C | (destinationRegister << 9))); // MOVE.L #value,Dn
			for (var index = pushIndex + 1; index < reloadIndex; index++)
			{
				var frameClear = instructions[index];
				_buffer.WriteWord(
					frameClear.Offset + 2,
					unchecked((ushort)(
						(short)frameClear.ExtensionWord - 4)));
			}

			if (reloadIndex + 2 < instructions.Count &&
				instructions[reloadIndex + 2].Kind == M68kInstructionKind.Call)
			{
				// Calls receive values through the ABI, never through condition
				// codes, so the reload's flags are unobservable here.
				MoveLabelsToOffset(
					reload.Offset,
					cleanup.Offset + cleanup.Length,
					cleanup.Offset + cleanup.Length);
				_buffer.RemoveBytes(cleanup.Offset, cleanup.Length);
				_buffer.RemoveBytes(reload.Offset, reload.Length);
				return true;
			}

			// The intervening CLR instructions replace the immediate's flags.
			// Retain the reload's final N/Z/V/C result without reading the stack.
			_buffer.WriteWord(
				reload.Offset,
				(ushort)(0x4A80 | destinationRegister)); // TST.L Dn
			MoveLabelsToOffset(
				cleanup.Offset,
				cleanup.Offset + cleanup.Length,
				cleanup.Offset + cleanup.Length);
			_buffer.RemoveBytes(cleanup.Offset, cleanup.Length);
			return true;
		}

		return false;
	}

	private bool TryReplaceAddressStackRoundTrip()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var pushAddress = instructions[index];
			var duplicate = instructions[index + 1];
			var popData = instructions[index + 2];
			if ((pushAddress.Opcode & 0xFFF8) != 0x4850 ||
				pushAddress.Length != 2 ||
				duplicate.Opcode != 0x2F17 ||
				duplicate.Length != 2 ||
				(popData.Opcode & 0xF1FF) != 0x201F ||
				popData.Length != 2 ||
				IsReferencedLabelAt(duplicate.Offset) ||
				IsReferencedLabelAt(popData.Offset))
			{
				continue;
			}

			var addressRegister = pushAddress.Opcode & 7;
			var dataRegister = (popData.Opcode >> 9) & 7;
			MoveLabelsToOffset(duplicate.Offset, popData.Offset + popData.Length, pushAddress.Offset);
			_buffer.WriteWord(pushAddress.Offset, (ushort)(0x2F08 | addressRegister));
			_buffer.WriteWord(
				pushAddress.Offset + 2,
				(ushort)(0x2008 | (dataRegister << 9) | addressRegister));
			_buffer.RemoveBytes(pushAddress.Offset + 4, duplicate.Length + popData.Length - 2);
			return true;
		}

		return false;
	}

	private bool TryRemoveRegisterStackRoundTrip(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var pop = instructions[index + 1];
			if (push.Length != 2 ||
				pop.Length != 2 ||
				IsReferencedLabelAt(pop.Offset) ||
				!TryGetRegisterStackPush(push.Opcode, out var sourceIsAddress, out var sourceRegister) ||
				!TryGetRegisterStackPop(pop.Opcode, out var destinationIsAddress, out var destinationRegister) ||
				destinationIsAddress &&
				(!dataflow.TryGetFacts(pop.Offset, out var facts) ||
				 facts.LiveConditionsAfter != M68kConditionCodeSet.None))
			{
				continue;
			}

			var opcode = (sourceIsAddress, destinationIsAddress) switch
			{
				(false, false) => 0x2000 | (destinationRegister << 9) | sourceRegister,
				(false, true) => 0x2040 | (destinationRegister << 9) | sourceRegister,
				(true, false) => 0x2008 | (destinationRegister << 9) | sourceRegister,
				(true, true) => 0x2048 | (destinationRegister << 9) | sourceRegister
			};
			MoveLabelsToOffset(push.Offset + push.Length, pop.Offset + pop.Length, push.Offset);
			_buffer.WriteWord(push.Offset, (ushort)opcode);
			_buffer.RemoveBytes(push.Offset + 2, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryForwardRegisterStackStore()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var store = instructions[index + 1];
			if (push.Length != 2 ||
				(push.Opcode & 0xFFF8) != 0x2F00 ||
				IsReferencedLabelAt(store.Offset))
			{
				continue;
			}

			var sourceRegister = push.Opcode & 7;
			ushort replacement;
			if (store.Opcode == 0x2F5F && store.Length == 4)
			{
				replacement = (ushort)(0x2F40 | sourceRegister); // MOVE.L Dn,d16(A7)
			}
			else if (store.Opcode == 0x23DF && store.Length == 6)
			{
				replacement = (ushort)(0x23C0 | sourceRegister); // MOVE.L Dn,abs.l
			}
			else
			{
				continue;
			}

			MoveLabelsToOffset(store.Offset, store.Offset + store.Length, push.Offset);
			_buffer.WriteWord(push.Offset, replacement);
			_buffer.RemoveBytes(store.Offset, 2);
			return true;
		}

		return false;
	}

	private bool TryForwardStackLoadToRegister(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var pop = instructions[index + 1];
			if (IsReferencedLabelAt(pop.Offset) ||
				!TryGetRegisterStackPop(
					pop.Opcode,
					out var destinationIsAddress,
					out var destinationRegister) ||
				destinationIsAddress &&
					(!dataflow.TryGetFacts(pop.Offset, out var facts) ||
					 !facts.ConditionsAreDeadAfter))
			{
				continue;
			}

			ushort replacement;
			if (push.Opcode == 0x2F2F && push.Length == 4)
			{
				replacement = (ushort)((destinationIsAddress ? 0x206F : 0x202F) |
					(destinationRegister << 9));
			}
			else if (push.Opcode == 0x2F39 && push.Length == 6)
			{
				replacement = (ushort)((destinationIsAddress ? 0x2079 : 0x2039) |
					(destinationRegister << 9));
			}
			else
			{
				continue;
			}

			MoveLabelsToOffset(pop.Offset, pop.Offset + pop.Length, push.Offset);
			_buffer.WriteWord(push.Offset, replacement);
			_buffer.RemoveBytes(pop.Offset, pop.Length);
			return true;
		}

		return false;
	}

	private bool TryReplaceMemoryStackTransferWithRegister(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var store = instructions[index + 1];
			if (push.Opcode != 0x2F2F ||
				push.Length != 4 ||
				IsReferencedLabelAt(store.Offset) ||
				!dataflow.TryGetFacts(store.Offset, out var storeFacts))
			{
				continue;
			}

			var destinationKind = store.Opcode switch
			{
				0x2F5F when store.Length == 4 => 0,
				0x23DF when store.Length == 6 => 1,
				_ => -1
			};
			if (destinationKind < 0)
			{
				continue;
			}

			var scratchRegister = Enumerable.Range(0, 8)
				.FirstOrDefault(
					register => (storeFacts.LiveDataAfter & (1 << register)) == 0,
					-1);
			if (scratchRegister < 0)
			{
				continue;
			}

			_buffer.WriteWord(
				push.Offset,
				(ushort)(0x202F | (scratchRegister << 9))); // MOVE.L d16(A7),Dn
			_buffer.WriteWord(
				store.Offset,
				(ushort)((destinationKind == 0 ? 0x2F40 : 0x23C0) |
					scratchRegister));
			return true;
		}

		return false;
	}

	private void MoveLabelsToOffset(int startOffset, int endOffset, int targetOffset)
	{
		_assembler.ForgetMovedPadding(startOffset, endOffset);
		_buffer.Labels.MoveOffsets(startOffset, endOffset, targetOffset);
	}

	private static bool TryGetRegisterStackPush(ushort opcode, out bool addressRegister, out int register)
	{
		if ((opcode & 0xFFF8) == 0x2F00)
		{
			addressRegister = false;
			register = opcode & 7;
			return true;
		}
		if ((opcode & 0xFFF8) == 0x2F08)
		{
			addressRegister = true;
			register = opcode & 7;
			return true;
		}

		addressRegister = false;
		register = 0;
		return false;
	}

	private static bool TryGetRegisterStackPop(ushort opcode, out bool addressRegister, out int register)
	{
		if ((opcode & 0xF1FF) == 0x201F)
		{
			addressRegister = false;
			register = (opcode >> 9) & 7;
			return true;
		}
		if ((opcode & 0xF1FF) == 0x205F)
		{
			addressRegister = true;
			register = (opcode >> 9) & 7;
			return true;
		}

		addressRegister = false;
		register = 0;
		return false;
	}

	private static bool TryGetByteRegisterStackPush(ushort opcode, out int register)
	{
		if ((opcode & 0xFFF8) == 0x1F00)
		{
			register = opcode & 7;
			return true;
		}

		register = 0;
		return false;
	}

	private static bool TryGetByteRegisterStackPop(ushort opcode, out int register)
	{
		if ((opcode & 0xF1FF) == 0x101F)
		{
			register = (opcode >> 9) & 7;
			return true;
		}

		register = 0;
		return false;
	}

	private bool IsReferencedLabelAt(int offset)
	{
		return _referencedLabelOffsets?.Contains(offset) ??
			(_buffer.Branches.Any(branch =>
			_buffer.Labels.TryGetValue(branch.Target, out var target) && target == offset) ||
			_buffer.Addresses.Any(address =>
				!address.External &&
				_buffer.Labels.TryGetValue(address.Target, out var target) && target == offset) ||
			_buffer.PcRelative.Any(reference =>
				_buffer.Labels.TryGetValue(reference.Target, out var target) && target == offset));
	}

	private bool HasLabelAt(int offset) =>
		_labelOffsets?.Contains(offset) ?? _buffer.HasLabelAt(offset);

	private HashSet<int> CurrentLabelOffsets(HashSet<int>? storage = null)
	{
		var result = storage ?? new HashSet<int>();
		result.Clear();
		if (_assembler.AnalysisLabelNames is not { } labelNames)
		{
			result.UnionWith(_buffer.Labels.Values);
			return result;
		}

		foreach (var labelName in labelNames)
		{
			if (_buffer.Labels.TryGetValue(labelName, out var offset))
			{
				result.Add(offset);
			}
		}
		return result;
	}

	private IReadOnlySet<int> CurrentAddressFixupOffsets() =>
		_addressFixupOffsets ?? _assembler.AddressFixupOffsets;

	private bool HasAddressFixupAt(int offset) =>
		CurrentAddressFixupOffsets().Contains(offset);

	private bool HasAddressFixupBetween(int startOffset, int endOffset)
	{
		var fixups = CurrentAddressFixupOffsets();
		for (var offset = startOffset; offset < endOffset; offset++)
		{
			if (fixups.Contains(offset))
			{
				return true;
			}
		}
		return false;
	}

	private HashSet<int> ReferencedLabelOffsets(
		bool includeExternalAddresses = false, HashSet<int>? storage = null)
	{
		// Retain capacity only. Every round rebuilds membership from current
		// offsets; the active snapshots are discarded as soon as an edit commits.
		var result = storage ?? new HashSet<int>();
		result.Clear();
		var referencedNames = includeExternalAddresses
			? _unrelocatableLabelNames
			: _referencedLabelNames;
		if (_assembler.AnalysisLabelNames is not { } labelNames)
		{
			foreach (var labelName in referencedNames)
			{
				if (_buffer.Labels.TryGetValue(labelName, out var offset))
				{
					result.Add(offset);
				}
			}
			return result;
		}

		foreach (var labelName in labelNames)
		{
			if (referencedNames.Contains(labelName) &&
				_buffer.Labels.TryGetValue(labelName, out var offset))
			{
				result.Add(offset);
			}
		}
		return result;
	}

	private bool TryRemoveRedundantStackShuffle(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 4 < instructions.Count; index++)
		{
			var firstPush = instructions[index];
			var constant = instructions[index + 1];
			var secondPush = instructions[index + 2];
			var firstPop = instructions[index + 3];
			var secondPop = instructions[index + 4];
			if (firstPush.Length != 2 ||
				(firstPush.Opcode & 0xFFF8) != 0x2F00 ||
				constant.Length != 2 ||
				(constant.Opcode & 0xF1FF) != 0x7000 ||
				secondPush.Length != 2 ||
				secondPush.Opcode != (ushort)(0x2F00 | ((constant.Opcode >> 9 & 7))) ||
				firstPop.Length != 2 ||
				(firstPop.Opcode & 0xF1FF) != 0x201F ||
				secondPop.Length != 2 ||
				secondPop.Opcode != (ushort)(0x201F | ((firstPush.Opcode & 7) << 9)) ||
				!dataflow.TryGetFacts(secondPop.Offset, out var secondPopFacts) ||
				!secondPopFacts.ConditionsAreDeadAfter ||
				IsReferencedLabelAt(constant.Offset) ||
				IsReferencedLabelAt(secondPush.Offset) ||
				IsReferencedLabelAt(firstPop.Offset) ||
				IsReferencedLabelAt(secondPop.Offset))
			{
				continue;
			}

			_buffer.WriteWord(
				constant.Offset,
				(constant.Opcode & 0xF1FF) | (((firstPop.Opcode >> 9) & 7) << 9));
			_buffer.Labels.MoveOffsets(firstPush.Offset,
				secondPop.Offset + secondPop.Length, constant.Offset, includeStart: false);

			foreach (var instruction in new[] { secondPop, firstPop, secondPush, firstPush })
			{
				_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			}
			return true;
		}

		return false;
	}

	private bool TryReplaceAddressNullCheckWithTest(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveAddress = instructions[index];
			var compare = instructions[index + 1];
			if ((moveAddress.Opcode & 0xF1F8) != 0x2040 ||
				moveAddress.Length != 2 ||
				(compare.Opcode & 0xF1FF) != 0xB0FC ||
				compare.Length != 4 ||
				compare.ExtensionWord != 0 ||
				IsReferencedLabelAt(compare.Offset) ||
				!dataflow.TryGetFacts(compare.Offset, out _))
			{
				continue;
			}

			var addressRegister = (moveAddress.Opcode >> 9) & 7;
			if (((compare.Opcode >> 9) & 7) != addressRegister)
			{
				continue;
			}

			var sourceRegister = moveAddress.Opcode & 7;
			if (IsAddressRegisterReadBeforeOverwrite(
				instructions,
				index + 2,
				addressRegister,
				dataflow))
			{
				_buffer.WriteWord(
					compare.Offset,
					0x4A80 | sourceRegister); // CMPA.W #0,An -> TST.L Dn
				_buffer.RemoveBytes(compare.Offset + 2, 2);
			}
			else
			{
				_buffer.WriteWord(
					moveAddress.Offset,
					0x4A80 | sourceRegister); // TST.L Dn
				_buffer.RemoveBytes(compare.Offset, compare.Length);
			}
			return true;
		}

		return false;
	}

	private bool TryReplaceCompareRegisterZeroWithTest(M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var zero = instructions[index];
			var compare = instructions[index + 1];
			if (zero.Length != 2 ||
				(zero.Opcode & 0xF1FF) != 0x7000 ||
				(zero.Opcode & 0xFF) != 0 ||
				(compare.Opcode & 0xF1F8) != 0xB080 ||
				compare.Length != 2 ||
				(compare.Opcode & 7) != (zero.Opcode >> 9 & 7) ||
				// A direct incoming edge to CMP would bypass MOVEQ.  When CMP
				// itself is not a target, every edge entering MOVEQ executes both
				// adjacent instructions, so its block-entry labels can move.
				IsReferencedLabelAt(compare.Offset) ||
				!dataflow.TryGetFacts(compare.Offset, out var compareFacts))
			{
				continue;
			}

			var destination = (compare.Opcode >> 9) & 7;
			_buffer.WriteWord(compare.Offset, (ushort)(0x4A80 | destination));
			var zeroRegister = (zero.Opcode >> 9) & 7;
			if ((compareFacts.LiveDataAfter & (1 << zeroRegister)) != 0 ||
				destination == zeroRegister)
			{
				// Keep MOVEQ when its zero value is still observable, but the
				// compare itself is still exactly equivalent to TST.L.
				return true;
			}

			_buffer.Labels.MoveOffsetsAt(zero.Offset, compare.Offset);
			_buffer.RemoveBytes(zero.Offset, zero.Length);
			return true;
		}

		return false;
	}

	private bool TryFoldMoveQuickIntoCompareImmediate(
		M68kInstructionDataflow dataflow)
	{
		// On the 68020 a quick constant and register comparison
		// cost fewer cycles and save one extension word.
		if (_cpu == M68kCpuTarget.M68020)
		{
			return false;
		}

		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var moveQuick = instructions[index];
			var compare = instructions[index + 1];
			if ((moveQuick.Opcode & 0xF100) != 0x7000 ||
				moveQuick.Length != 2 ||
				(moveQuick.Opcode & 0xFF) == 0 ||
				(compare.Opcode & 0xF1F8) != 0xB080 ||
				compare.Length != 2 ||
				(compare.Opcode & 7) != ((moveQuick.Opcode >> 9) & 7) ||
				((compare.Opcode >> 9) & 7) == ((moveQuick.Opcode >> 9) & 7) ||
				IsReferencedLabelAt(compare.Offset) ||
				!dataflow.TryGetFacts(compare.Offset, out var facts))
			{
				continue;
			}

			var constantRegister = (moveQuick.Opcode >> 9) & 7;
			if ((facts.LiveDataAfter & (1 << constantRegister)) != 0)
			{
				continue;
			}

			var destinationRegister = (compare.Opcode >> 9) & 7;
			if (!CanFoldOperands(moveQuick, compare) ||
				_buffer.Labels.HasOffset(moveQuick.Offset) && HasNamedEntry(moveQuick.Offset - 1, compare.Offset + compare.Length)) continue;
			// A live loaded operand followed by Scc still needs the
			// register. Do not expand its compact compare into CMPI.
			if (index > 0 && index + 2 < instructions.Count &&
				(instructions[index + 2].Opcode & 0xF0F8) == 0x50C0 &&
				(instructions[index - 1].Opcode & 0xFFC0) == (0x2000 | destinationRegister << 9) &&
				(instructions[index - 1].Opcode & 63) is >= 16 and <= 57 &&
				((facts.LiveDataAfter & (1 << destinationRegister)) != 0 ||
				 (instructions[index - 1].Opcode & 0x38) == 0x30)) continue;
			if (_cpu == M68kCpuTarget.M68060 &&
				index > 0 &&
				!IsReferencedLabelAt(moveQuick.Offset))
			{
				var priorCopy = instructions[index - 1];
				if (priorCopy.Length == 2 &&
					(priorCopy.Opcode & 0xF1F8) == 0x2000 &&
					(priorCopy.Opcode & 7) == destinationRegister &&
					((priorCopy.Opcode >> 9) & 7) != destinationRegister)
				{
					// Preserve the source-register CMP form introduced below;
					// otherwise the next optimizer iteration would fold it back
					// into the longer CMPI form.
					continue;
				}
			}
			var hasCopiedCompareSource = false;
			var immediateDestination = destinationRegister;
			if (index > 0 && !IsReferencedLabelAt(moveQuick.Offset))
			{
				var copy = instructions[index - 1];
				if (copy.Length == 2 &&
					(copy.Opcode & 0xF1F8) == 0x2000 &&
					((copy.Opcode >> 9) & 7) == destinationRegister)
				{
					// MOVE.L Dsrc,Ddst followed by MOVEQ/CMP can keep the
					// copy for later uses while comparing the original source.
					// When the long CMPI form is selected, MOVEQ is removed
					// below, so Dsrc still holds the copied value at CMPI.
					immediateDestination = copy.Opcode & 7;
					hasCopiedCompareSource = true;
				}
			}

			var immediate = unchecked((uint)(int)(sbyte)(moveQuick.Opcode & 0xFF));
			if (_cpu == M68kCpuTarget.M68000)
			{
				// Keep the four-byte register compare unless its input
				// can take a destructive SUBQ. A preceding copy can keep
				// the original value live in the other register.
				if (immediate is < 1 or > 8 ||
					(facts.LiveDataAfter & (1 << immediateDestination)) != 0 ||
					(facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
					hasCopiedCompareSource && !CanFoldOperands(instructions[index - 1], moveQuick)) continue;
				_buffer.WriteWord(moveQuick.Offset, 0x5180 | ((int)immediate & 7) << 9 | immediateDestination);
				MoveLabelsToOffset(compare.Offset, compare.Offset + 2, compare.Offset + 2);
				_buffer.RemoveBytes(compare.Offset, 2);
				return true;
			}
			if (_cpu == M68kCpuTarget.M68060 && hasCopiedCompareSource)
			{
				// On the superscalar MC68060, avoid the long CMPI
				// extension when a register compare can use the dead constant
				// register (or another dead data-register scratch).
				var compareSource = constantRegister;
				if (compareSource == immediateDestination)
				{
					compareSource = -1;
					for (var candidate = 0; candidate < 8; candidate++)
					{
						if (candidate == immediateDestination ||
							candidate == destinationRegister ||
							(facts.LiveDataAfter & (1 << candidate)) != 0)
						{
							continue;
						}
						compareSource = candidate;
						break;
					}
				}

				if (compareSource >= 0)
				{
					_buffer.WriteWord(
						moveQuick.Offset,
						(ushort)(0x7000 |
							(compareSource << 9) |
							(moveQuick.Opcode & 0xFF))); // MOVEQ #imm,Dscratch
					_buffer.WriteWord(
						compare.Offset,
						(ushort)(0xB080 |
							(immediateDestination << 9) |
							compareSource)); // CMP.L Dscratch,Dn
					return true;
				}
			}

			_buffer.WriteWord(
				moveQuick.Offset,
				(ushort)(0x0C80 | immediateDestination)); // CMPI.L #imm,Dn
			_buffer.RemoveBytes(compare.Offset, compare.Length);
			_buffer.InsertBytes(moveQuick.Offset + 2, 4, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			_buffer.WriteWord(moveQuick.Offset + 2, (ushort)(immediate >> 16));
			_buffer.WriteWord(moveQuick.Offset + 4, (ushort)immediate);
			return true;
		}

		return false;
	}

	private bool TryUseRegisterCompareForSmallImmediate(
		M68kInstructionDataflow dataflow)
	{
		if (_cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020))
		{
			return false;
		}

		foreach (var compare in _assembler.GetInstructionStream())
		{
			if ((compare.Opcode & 0xFFF8) != 0x0C80 ||
				compare.Length != 6 ||
				!PlainOperand(compare) || RisksLoopPadding(compare.Offset + 6, 2) ||
				!dataflow.TryGetFacts(compare.Offset, out var facts))
			{
				continue;
			}

			var immediate = unchecked((int)compare.ExtensionLong);
			if (immediate == 0 || immediate is < sbyte.MinValue or > sbyte.MaxValue)
			{
				continue;
			}

			var destination = compare.Opcode & 7;
			int limit = _cpu == M68kCpuTarget.M68000 ? 2 : 8;
			for (var scratch = 0; scratch < limit; scratch++)
			{
				if (scratch == destination ||
					(facts.LiveDataAfter & (1 << scratch)) != 0)
				{
					continue;
				}

				// Use only a dead volatile register on the 68000.
				_buffer.WriteWord(
					compare.Offset,
					(ushort)(0x7000 | (scratch << 9) | (byte)immediate));
				_buffer.WriteWord(
					compare.Offset + 2,
					(ushort)(0xB080 | (destination << 9) | scratch));
				_buffer.RemoveBytes(compare.Offset + 4, 2);
				return true;
			}
		}

		return false;
	}

	private bool TryFoldCopyMoveQuickCompare(
		M68kInstructionDataflow dataflow)
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var copy = instructions[index];
			var moveQuick = instructions[index + 1];
			var compare = instructions[index + 2];
			if ((copy.Opcode & 0xF1F8) != 0x2000 ||
				copy.Length != 2 ||
				(moveQuick.Opcode & 0xF100) != 0x7000 ||
				moveQuick.Length != 2 ||
				(moveQuick.Opcode & 0xFF) == 0 ||
				(compare.Opcode & 0xF1F8) != 0xB080 ||
				compare.Length != 2 ||
				IsReferencedLabelAt(moveQuick.Offset) ||
				IsReferencedLabelAt(compare.Offset) ||
				!dataflow.TryGetFacts(compare.Offset, out var facts))
			{
				continue;
			}

			var sourceRegister = copy.Opcode & 7;
			var destinationRegister = (copy.Opcode >> 9) & 7;
			var constantRegister = (moveQuick.Opcode >> 9) & 7;
			if (sourceRegister == destinationRegister ||
				(compare.Opcode & 7) != constantRegister ||
				((compare.Opcode >> 9) & 7) != destinationRegister ||
				constantRegister == destinationRegister ||
				(facts.LiveDataAfter &
				 ((1 << sourceRegister) |
				  (1 << destinationRegister) |
				  (1 << constantRegister))) != 0)
			{
				continue;
			}

			if (_cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020)
			{
				// Dsrc is the value being compared and is dead afterwards.
				// Put the constant in the dead copy destination instead:
				//   MOVE.L Dsrc,Ddst; MOVEQ #k,Dsrc; CMP.L Dsrc,Ddst
				// becomes
				//   MOVEQ #k,Ddst; CMP.L Ddst,Dsrc
				// This is four cache-case clocks and four bytes on MC68020.
				_buffer.WriteWord(
					copy.Offset,
					(ushort)(0x7000 |
						(destinationRegister << 9) |
						(moveQuick.Opcode & 0xFF)));
				_buffer.WriteWord(
					moveQuick.Offset,
					(ushort)(0xB080 |
						(sourceRegister << 9) |
						destinationRegister));
				_buffer.RemoveBytes(compare.Offset, compare.Length);
				return true;
			}

			var immediate = unchecked((uint)(int)(sbyte)(moveQuick.Opcode & 0xFF));
			_buffer.RemoveBytes(compare.Offset, compare.Length);
			_buffer.RemoveBytes(moveQuick.Offset, moveQuick.Length);
			_buffer.WriteWord(
				copy.Offset,
				(ushort)(0x0C80 | sourceRegister)); // CMPI.L #imm,Dn
			_buffer.InsertBytes(copy.Offset + 2, 4, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			_buffer.WriteWord(copy.Offset + 2, (ushort)(immediate >> 16));
			_buffer.WriteWord(copy.Offset + 4, (ushort)immediate);
			return true;
		}

		return false;
	}

	private bool TryPromoteBranchStackSpillToD0()
	{
		var instructions = _assembler.GetInstructionStream();
		var instructionIndexByOffset = instructions
			.Select((instruction, index) => (instruction.Offset, index))
			.ToDictionary(static item => item.Offset, static item => item.index);

		for (var popIndex = 0; popIndex < instructions.Count; popIndex++)
		{
			var pop = instructions[popIndex];
			if (pop.Opcode != 0x2F5F || pop.Length != 4 ||
				!TryGetLabelsAt(pop.Offset, out var targetLabels))
			{
				continue;
			}

			var incomingBranches = _buffer.Branches
				.Where(branch => targetLabels.Contains(branch.Target))
				.ToArray();
			if (incomingBranches.Length == 0)
			{
				continue;
			}

			var pushOffsets = new HashSet<int>();
			if (HasFallthroughPredecessor(instructions, popIndex))
			{
				if (!TryGetPreviousPushD0(instructions, popIndex, out var fallthroughPush))
				{
					continue;
				}

				pushOffsets.Add(fallthroughPush.Offset);
			}

			var valid = true;
			foreach (var branch in incomingBranches)
			{
				if (!instructionIndexByOffset.TryGetValue(branch.OpcodeOffset, out var branchIndex) ||
					instructions[branchIndex].Kind != M68kInstructionKind.UnconditionalBranch ||
					!TryGetPreviousPushD0(instructions, branchIndex, out var branchPush))
				{
					valid = false;
					break;
				}

				pushOffsets.Add(branchPush.Offset);
			}

			if (!valid)
			{
				continue;
			}

			// Replace MOVE.L (A7)+,d16(A7) with MOVE.L D0,d16(A7).
			// Removing the balanced pushes leaves A7 at the same depth.
			_buffer.WriteWord(pop.Offset, 0x2F40);
			foreach (var pushOffset in pushOffsets.OrderByDescending(static offset => offset))
			{
				_buffer.RemoveBytes(pushOffset, 2);
			}
			return true;
		}

		return false;
	}

	private bool TryReplaceZeroAddressMove()
	{
		var instructions = _assembler.GetInstructionStream();
		foreach (var instruction in instructions)
		{
			if ((instruction.Opcode & 0xF1FF) != 0x207C ||
				instruction.Length != 6 ||
				instruction.ExtensionLong != 0 ||
				HasAddressFixupAt(instruction.Offset + 2))
			{
				continue;
			}

			var addressRegister = (instruction.Opcode >> 9) & 7;
			_buffer.WriteWord(
				instruction.Offset,
				0x91C8 | (addressRegister << 9) | addressRegister);
			_buffer.RemoveBytes(instruction.Offset + 2, 4);
			return true;
		}

		return false;
	}

	private bool TryFoldZeroMoveQuickToAddress(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var zero = instructions[index];
			var moveAddress = instructions[index + 1];
			if ((zero.Opcode & 0xF1FF) != 0x7000 ||
				(zero.Opcode & 0x00FF) != 0 ||
				zero.Length != 2 ||
				(moveAddress.Opcode & 0xF1F8) != 0x2040 ||
				moveAddress.Length != 2 ||
				HasLabelAt(moveAddress.Offset) ||
				!dataflow.TryGetFacts(moveAddress.Offset, out var moveFacts))
			{
				continue;
			}

			var temporary = (zero.Opcode >> 9) & 7;
			if ((moveAddress.Opcode & 7) != temporary ||
				(moveFacts.LiveDataAfter & (1 << temporary)) != 0 ||
				(moveFacts.LiveConditionsAfter &
				 M68kConditionCodeSet.All) != M68kConditionCodeSet.None)
			{
				continue;
			}

			var destination = (moveAddress.Opcode >> 9) & 7;
			_buffer.WriteWord(
				zero.Offset,
				(ushort)(0x91C8 | (destination << 9) | destination));
			_buffer.RemoveBytes(moveAddress.Offset, moveAddress.Length);
			return true;
		}

		return false;
	}

	private bool TryGetLabelsAt(int offset, out HashSet<string> labels)
	{
		labels = _buffer.Labels
			.Where(label => label.Value == offset)
			.Select(static label => label.Key)
			.ToHashSet(StringComparer.Ordinal);
		return labels.Count != 0;
	}

	private static bool HasFallthroughPredecessor(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int instructionIndex) =>
		instructionIndex > 0 &&
		instructions[instructionIndex - 1].Kind is not
			M68kInstructionKind.UnconditionalBranch and not
			M68kInstructionKind.Return;

	private static bool TryGetPreviousPushD0(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int instructionIndex,
		out M68kEmittedInstruction push)
	{
		push = default;
		if (instructionIndex == 0)
		{
			return false;
		}

		var candidate = instructions[instructionIndex - 1];
		if (candidate.Opcode != 0x2F00 || candidate.Length != 2)
		{
			return false;
		}

		push = candidate;
		return true;
	}

	private bool TryRemoveDeadTest(M68kInstructionDataflow dataflow)
	{
		foreach (var instruction in dataflow.Instructions)
		{
			if ((instruction.Opcode & 0xFFF8) != 0x4A80 ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				!facts.ConditionsAreDeadAfter)
			{
				continue;
			}

			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			return true;
		}

		return false;
	}

	private bool TryRemoveDiscardedStackPush(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var push = instructions[index];
			var cleanup = instructions[index + 1];
			var isRegisterPush =
				((push.Opcode & 0xFFF8) == 0x2F00 ||
				 (push.Opcode & 0xFFF8) == 0x2F08) &&
				push.Length == 2;
			var isImmediatePush = push.Opcode == 0x2F3C &&
				push.Length == 6;
			if ((!isRegisterPush && !isImmediatePush) ||
				cleanup.Opcode != 0x588F ||
				cleanup.Length != 2 ||
				IsReferencedLabelAt(push.Offset) ||
				IsReferencedLabelAt(cleanup.Offset) ||
				!dataflow.TryGetFacts(push.Offset, out var pushFacts) ||
				!pushFacts.ConditionsAreDeadAfter)
			{
				continue;
			}

			var endOffset = cleanup.Offset + cleanup.Length;
			MoveLabelsToOffset(push.Offset, endOffset, endOffset);
			_buffer.RemoveBytes(push.Offset, endOffset - push.Offset);
			return true;
		}

		return false;
	}

	private bool TryRemoveDeadInstruction(M68kInstructionDataflow dataflow)
	{
		if (dataflow.Instructions.Any(static instruction =>
			instruction.Kind is
				M68kInstructionKind.ConditionalBranch or
				M68kInstructionKind.UnconditionalBranch or
				M68kInstructionKind.Dbcc or
				M68kInstructionKind.Call))
		{
			return false;
		}
		foreach (var instruction in dataflow.Instructions)
		{
			if (!instruction.IsDecoded ||
				instruction.Kind != M68kInstructionKind.Normal ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				continue;
			}

			var effects = facts.Effects;
			var producesValue =
				effects.DefinesData != 0 ||
				effects.DefinesAddress != 0 ||
				effects.WritesConditions != M68kConditionCodeSet.None;
			if (!effects.CanRemoveWhenOutputsDead ||
				effects.IsBarrier ||
				!producesValue ||
				(effects.DefinesData & facts.LiveDataAfter) != 0 ||
				(effects.DefinesAddress & facts.LiveAddressAfter) != 0 ||
				(effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
				effects.ReadsMemory != M68kMemorySet.None ||
				effects.WritesMemory != M68kMemorySet.None ||
				effects.StackDelta != 0 ||
				HasInternalLabel(instruction))
			{
				continue;
			}

			_buffer.RemoveBytes(instruction.Offset, instruction.Length);
			return true;
		}

		return false;
	}

	// An indexed word store may read the entire source register
	// again as a long index. Leave full extension formats alone.
	private static bool MayReadHighIndex(int extension, int register) =>
		(extension & 0x100) != 0 || (extension & 0xF800) == (0x0800 | register << 12);

	private static bool UsesLowWordOnly(M68kEmittedInstruction move, int source) =>
		(move.Opcode & 0xF03F) == (0x3000 | source) &&
		((move.Opcode >> 6 & 7) != 6 || !MayReadHighIndex(move.ExtensionWord, source));

	private bool TryRemoveTerminalWordStoreNormalization(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var mask = instructions[index];
			if (mask.Length != 6 ||
				(mask.Opcode & 0xFFF8) != 0x0280 ||
				mask.ExtensionLong != 0x0000FFFF ||
				IsReferencedLabelAt(mask.Offset))
			{
				continue;
			}

			var register = mask.Opcode & 7;
			var registerMask = (ushort)(1 << register);
			for (var nextIndex = index + 1;
				nextIndex < instructions.Count && nextIndex <= index + 4;
				nextIndex++)
			{
				var next = instructions[nextIndex];
				if (IsReferencedLabelAt(next.Offset) ||
					!dataflow.TryGetFacts(next.Offset, out var facts) ||
					facts.Effects.IsBarrier ||
					facts.Effects.ReadsConditions != M68kConditionCodeSet.None)
				{
					break;
				}

				if (UsesLowWordOnly(next, register))
				{
					// MOVEA.W consumes a word but leaves the mask's flags intact.
					if ((facts.LiveDataAfter & registerMask) == 0 &&
						((next.Opcode >> 6 & 7) != 1 ||
							(facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) == 0) &&
						CanRewriteRegisterWindow(instructions, index, nextIndex, dataflow))
					{
						_buffer.RemoveBytes(mask.Offset, mask.Length);
						return true;
					}
					break;
				}

				if ((facts.Effects.UsesData & registerMask) != 0 ||
					(facts.Effects.DefinesData & registerMask) != 0 ||
					facts.Effects.WritesConditions != M68kConditionCodeSet.None)
				{
					break;
				}
			}
		}

		return false;
	}

	private bool HasInternalLabel(M68kEmittedInstruction instruction)
	{
		return HasLabelBetween(instruction.Offset,
			instruction.Offset + instruction.Length);
	}

	private bool HasLabelBetween(int startOffset, int endOffset)
	{
		if (_labelOffsets is not null)
		{
			for (var offset = startOffset + 1; offset < endOffset; offset++)
			{
				if (_labelOffsets.Contains(offset))
				{
					return true;
				}
			}
			return false;
		}

		return _buffer.Labels.Values.Any(offset =>
			offset > startOffset && offset < endOffset);
	}

	private bool TryFoldZeroExtendedWordAdd(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 2 < instructions.Count; index++)
		{
			var mask = instructions[index];
			var moveQuick = instructions[index + 1];
			var add = instructions[index + 2];
			if (mask.Length != 6 ||
				(mask.Opcode & 0xFFF8) != 0x0280 ||
				mask.ExtensionLong != ushort.MaxValue ||
				moveQuick.Length != 2 ||
				(moveQuick.Opcode & 0xF100) != 0x7000 ||
				unchecked((sbyte)(byte)moveQuick.Opcode) < 0 ||
				(add.Opcode & 0xF1F8) != 0xD080 ||
				(add.Opcode & 7) != (mask.Opcode & 7) ||
				((add.Opcode >> 9) & 7) != ((moveQuick.Opcode >> 9) & 7) ||
				(mask.Opcode & 7) == ((moveQuick.Opcode >> 9) & 7) ||
				IsReferencedLabelAt(moveQuick.Offset) ||
				IsReferencedLabelAt(add.Offset) ||
				!dataflow.TryGetFacts(add.Offset, out var facts) ||
				!facts.ConditionsAreDeadAfter ||
				(facts.LiveDataAfter & (1 << (mask.Opcode & 7))) != 0)
			{
				continue;
			}

			// A nonzero addend can carry out of the word. Zero-extend into
			// the result register, then add at full width (65535 + 1 = 65536).
			int amount = moveQuick.Opcode & 127;
			int result = moveQuick.Opcode >> 9 & 7;
			if (amount > 8 || !CanFoldRegisterTransfer(instructions, index, index + 2)) continue;
			_buffer.WriteWord(mask.Offset, 0x7000 | result << 9);
			_buffer.WriteWord(mask.Offset + 2, 0x3000 | result << 9 | (mask.Opcode & 7));
			if (amount != 0) _buffer.WriteWord(mask.Offset + 4, 0x5080 | (amount & 7) << 9 | result);
			int keep = amount == 0 ? 4 : 6;
			MoveLabelsToOffset(mask.Offset + 2, add.Offset + 2, mask.Offset);
			_buffer.RemoveBytes(mask.Offset + keep, add.Offset + 2 - mask.Offset - keep);
			return true;
		}

		return false;
	}

	private bool TryNarrowAddition(M68kInstructionDataflow dataflow)
	{
		// Select consumers before producers. ADD.L carries a precise sum
		// range through the CFG, while ADD.W may leave any low word behind.
		// Narrowing a producer first would discard the proof for its users.
		var instructions = dataflow.Instructions;
		bool propagate = _cpu == M68kCpuTarget.M68000;
		for (int n = 0; n < instructions.Count; n++)
		{
			var instruction = instructions[propagate ? instructions.Count - 1 - n : n];
			var opcode = instruction.Opcode;
			bool subtract = propagate && (opcode & 0xF1F8) == 0x9080;
			if (!subtract && (opcode & 0xF1F8) != 0xD080 && (opcode & 0xFFF8) != 0x0680) continue;
			if (!instruction.IsDecoded || HasInternalLabel(instruction) || HasAddressFixup(instruction) ||
				_assembler.TryGetInstructionEffects(instruction.Offset, out _) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) || !facts.ConditionsAreDeadAfter)
			{
				continue;
			}

			if ((opcode & 0xFFF8) == 0x0680 &&
				instruction.Length == 6)
			{
				if (!CanFoldAcrossUnreferencedIlLabels(instruction.Offset, instruction.Offset + 6) ||
					_assembler.HasReturnAddressInRange(instruction.Offset + 1, instruction.Offset + 6)) continue;
				var destination = opcode & 7;
				if (!PreservesUpperWord(
					dataflow.GetDataValueBefore(instruction.Offset, destination),
					M68kValueRange.Exact(instruction.ExtensionLong)))
				{
					continue;
				}

				_buffer.WriteWord(instruction.Offset, 0x0640 | destination); // ADDI.L -> ADDI.W
				_buffer.RemoveBytes(instruction.Offset + 2, 2);
				return true;
			}

			if (instruction.Length != 2)
			{
				continue;
			}

			var source = opcode & 7;
			var destinationRegister = (opcode >> 9) & 7;
			if (!PreservesUpperWord(
				dataflow.GetDataValueBefore(instruction.Offset, destinationRegister),
				dataflow.GetDataValueBefore(instruction.Offset, source), subtract))
			{
				continue;
			}

			_buffer.WriteWord(instruction.Offset, opcode - 0x40); // ADD/SUB.L Dm,Dn -> ADD/SUB.W Dm,Dn
			return true;
		}

		return false;
	}

	private bool TryNarrowCompareAddressImmediate()
	{
		foreach (var instruction in _assembler.GetInstructionStream())
		{
			if ((instruction.Opcode & 0xF1FF) != 0xB1FC ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				!IsSignedWord(instruction.ExtensionLong) ||
				IsReferencedLabelAt(instruction.Offset))
			{
				continue;
			}

			// The word immediate is sign-extended before the 32-bit address
			// comparison, so every signed-word literal has identical flags.
			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(instruction.Opcode & 0xFEFF));
			_buffer.RemoveBytes(instruction.Offset + 2, 2);
			return true;
		}

		return false;
	}

	private static bool PreservesUpperWord(
		M68kValueRange destination,
		M68kValueRange source, bool subtract = false)
	{
		if (!TrySplitWordRange(destination, out var destinationLowMinimum, out var destinationLowMaximum, out _) ||
			!TrySplitWordRange(source, out var sourceLowMinimum, out var sourceLowMaximum, out var sourceUpper))
		{
			return false;
		}

		// Both addition and subtraction preserve the high half if the
		// source high half plus the low-half carry or borrow is zero mod 2^16.
		var minimumCarry = subtract ? destinationLowMaximum < sourceLowMinimum :
			destinationLowMinimum + sourceLowMinimum > ushort.MaxValue;
		var maximumCarry = subtract ? destinationLowMinimum < sourceLowMaximum :
			destinationLowMaximum + sourceLowMaximum > ushort.MaxValue;
		return minimumCarry == maximumCarry &&
			((sourceUpper + (minimumCarry ? 1u : 0u)) & ushort.MaxValue) == 0;
	}

	private static bool TrySplitWordRange(
		M68kValueRange range,
		out uint lowMinimum,
		out uint lowMaximum,
		out uint upper)
	{
		lowMinimum = 0;
		lowMaximum = 0;
		upper = 0;
		if (!range.IsKnown ||
			(range.Minimum >> 16) != (range.Maximum >> 16))
		{
			return false;
		}

		lowMinimum = range.Minimum & ushort.MaxValue;
		lowMaximum = range.Maximum & ushort.MaxValue;
		upper = range.Minimum >> 16;
		return true;
	}

	private bool TryNarrowLogicalImmediate(M68kInstructionDataflow dataflow, bool useRanges = false)
	{
		var code = dataflow.Instructions;
		for (int i = 0; i < code.Count; i++)
		{
			var op = code[i];
			int operation = op.Opcode & 0xFFF8;
			if (op.Length != 6 || operation is not (0x0280 or 0x0080 or 0x0A80) ||
				!PlainOperand(op) || !dataflow.TryGetFacts(op.Offset, out var facts)) continue;
			int reg = op.Opcode & 7;
			uint immediate = op.ExtensionLong;
			bool and = operation == 0x0280;
			uint cleared = and ? ~immediate & 0xFFFF0000u : 0;
			if (!and && (immediate & 0xFFFF0000u) != 0) continue;
			var live = facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero);
			if (cleared != 0 || live != 0)
			{
				// Normally combine mask chains and reuse flags first. On the
				// 68000, keeping a zero-filled word load and ANDI.W beats a
				// partial word load and ANDI.L by four cycles at equal size.
				if (!useRanges && (_cpu != M68kCpuTarget.M68000 || !and || i == 0 ||
					(code[i - 1].Opcode & 0xFFC0) != (0x3000 | reg << 9))) continue;
				if (!HasOnlyLocalEntries(op, code, dataflow.PredecessorsOf(i)) ||
					RisksLoopPadding(op.Offset + 6, 2)) continue;
				uint zero = dataflow.GetDataValueBefore(op.Offset, reg).KnownZeroMask;
				if ((cleared & ~zero) != 0 || !useRanges && (zero | immediate) == uint.MaxValue) continue;
				// With a zero high word, both tests of Z agree. If N is
				// live, bit 15 must also be clear after the operation.
				if (live != 0 && (zero & 0xFFFF0000u) != 0xFFFF0000u) continue;
				uint possible = and ? immediate & ~zero : immediate | ~zero;
				if ((live & M68kConditionCodeSet.Negative) != 0 && (possible & 0x8000) != 0) continue;
			}

			if (and && (immediate & 0xFFFF) == 0)
			{
				// CLR.W preserves X and clears V/C just like ANDI.L.
				_buffer.WriteWord(op.Offset, 0x4240 | reg);
				_buffer.RemoveBytes(op.Offset + 2, 4);
			}
			else
			{
				_buffer.WriteWord(op.Offset, op.Opcode - 0x40); // long to word
				_buffer.RemoveBytes(op.Offset + 2, 2);
			}
			return true;
		}
		return false;
	}

	private bool TryFoldWordConstantRegisterUse(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var constant = instructions[index];
			if ((constant.Opcode & 0xF1FF) != 0x203C ||
				constant.Length != 6 ||
				!PlainOperand(constant) ||
				IsReferencedLabelAt(constant.Offset) ||
				(constant.ExtensionLong & 0xFFFF0000u) != 0)
			{
				continue;
			}

			var source = constant.Opcode >> 9 & 7;
			var sourceMask = (ushort)(1 << source);
			for (var useIndex = index + 1;
				useIndex < instructions.Count && useIndex <= index + 4;
				useIndex++)
			{
				var use = instructions[useIndex];
				if (IsReferencedLabelAt(use.Offset) || !PlainOperand(use) ||
					instructions[useIndex - 1].Offset + instructions[useIndex - 1].Length != use.Offset ||
					dataflow.PredecessorsOf(useIndex) is not [var prior] || prior != useIndex - 1 ||
					!HasOnlyLocalEntries(use, instructions, dataflow.PredecessorsOf(useIndex)) ||
					!dataflow.TryGetFacts(use.Offset, out var useFacts) ||
					useFacts.Effects.IsBarrier ||
					useFacts.Effects.ReadsConditions != M68kConditionCodeSet.None)
				{
					break;
				}

				var isWordCopy =
					(use.Opcode & 0xF1F8) == 0x3000 &&
					(use.Opcode & 7) == source;
				var logicalFamily = use.Opcode & 0xF1F8;
				var isWordOperation = logicalFamily is 0x8040 or 0xC040 or 0xB040 &&
					(use.Opcode & 7) == source;
				var isLongAnd = (use.Opcode & 0xF1F8) == 0xC080;
				if (isLongAnd)
				{
					var andSource = use.Opcode & 7;
					var andDestination = use.Opcode >> 9 & 7;
					var sourceIsConstant = andSource == source;
					var destinationIsConstant = andDestination == source;
					var destinationRange = dataflow.GetDataValueBefore(
						use.Offset,
						andDestination);
					var destinationUpperWordIsZero =
						(destinationRange.KnownZeroMask & 0xFFFF0000u) == 0xFFFF0000u;
					var sourceConstantIsDead = sourceIsConstant && (useFacts.LiveDataAfter & sourceMask) == 0;
					// AND.L with a zero-extended word mask defines all 32 bits.
					// A word move alone would keep stale high bits in the return value.
					if (destinationIsConstant && andSource != source && constant.ExtensionLong == 0xFFFF &&
						useIndex == index + 1 && useFacts.LiveConditionsAfter == M68kConditionCodeSet.None)
					{
						_buffer.WriteWord(constant.Offset, (ushort)(0x7000 | (source << 9))); // MOVEQ #0,Dd
						_buffer.WriteWord(constant.Offset + 2, (ushort)(0x3000 | (source << 9) | andSource));
						_buffer.RemoveBytes(use.Offset, use.Length);
						_buffer.RemoveBytes(constant.Offset + 4, 2);
						return true;
					}
					var constantUpperWordIsUnobserved = destinationIsConstant && andSource != source &&
						!InterveningInstructionTouchesRegister(instructions, index + 1, useIndex, andSource, dataflow) &&
						!IsDataRegisterUpperWordObservedBeforeOverwrite(
							instructions,
							useIndex + 1,
							source,
							dataflow, observeReturn: source <= 1);
					if ((sourceConstantIsDead && destinationUpperWordIsZero ||
						constantUpperWordIsUnobserved) &&
						useFacts.LiveConditionsAfter == M68kConditionCodeSet.None &&
						!InterveningInstructionTouchesRegister(
							instructions,
							index + 1,
							useIndex,
							andDestination,
							dataflow))
					{
						if (destinationIsConstant)
						{
							_buffer.WriteWord(
								constant.Offset,
								(ushort)(0x3000 | (source << 9) | andSource)); // MOVE.W Dn,Dconstant
							_buffer.WriteWord(
								constant.Offset + 2,
								(ushort)(0x0240 | source)); // ANDI.W #mask,Dconstant
							_buffer.WriteWord(
								constant.Offset + 4,
								(ushort)constant.ExtensionLong);
							_buffer.RemoveBytes(use.Offset, use.Length);
						}
						else
						{
							_buffer.WriteWord(
								constant.Offset,
								(ushort)(0x0240 | andDestination)); // ANDI.W #mask,Dn
							_buffer.RemoveBytes(constant.Offset + 2, 2);
							_buffer.RemoveBytes(use.Offset - 2, use.Length);
						}
						return true;
					}
				}
				if (isWordCopy || isWordOperation)
				{
					var destination = use.Opcode >> 9 & 7;
					// Folding the literal deletes its entire definition. Even a
					// later word read or partial write can require that definition.
					if (destination == source || (useFacts.LiveDataAfter & sourceMask) != 0 ||
						InterveningInstructionTouchesRegister(
							instructions,
							index + 1,
							useIndex,
							destination,
							dataflow))
					{
						break;
					}

					var replacement = isWordCopy
						? 0x303C | (destination << 9) // MOVE.W #imm,Dn
						: logicalFamily switch
						{
							0x8040 => 0x0040 | destination, // ORI.W
							0xC040 => 0x0240 | destination, // ANDI.W
							0xB040 => 0x0C40 | destination, // CMPI.W
							_ => 0x0A40 | destination // EORI.W
						};
					// Keep the operation at its original use. Intervening
					// instructions may have set flags consumed after this point.
					_buffer.InsertBytes(use.Offset + 2, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
					_buffer.WriteWord(use.Offset, replacement);
					_buffer.WriteWord(use.Offset + 2, unchecked((ushort)constant.ExtensionLong));
					_buffer.RemoveBytes(constant.Offset, constant.Length);
					return true;
				}

				if ((useFacts.Effects.UsesData & sourceMask) != 0 ||
					(useFacts.Effects.DefinesData & sourceMask) != 0)
				{
					break;
				}
			}
		}

		return false;
	}

	private bool TryNarrowZeroExtendedRegisterAnd(M68kInstructionDataflow flow)
	{
		var code = flow.Instructions;
		// Each immediate costs two extra bytes. The entire source
		// definition must disappear to pay for every replacement.
		Span<int> uses = stackalloc int[3];
		for (int i = 0; i + 1 < code.Count; i++)
		{
			var def = code[i];
			if ((def.Opcode & 0xE1FF) != 0x203C || def.Length is not (4 or 6)) continue;
			uint mask = def.Length == 6 ? def.ExtensionLong : def.ExtensionWord;
			if (mask > 0x7FFF || IsReferencedLabelAt(def.Offset) ||
				!flow.TryGetFacts(def.Offset, out var origin) ||
				(origin.Effects.WritesConditions & origin.LiveConditionsAfter) != 0) continue;

			int source = def.Opcode >> 9 & 7, bit = 1 << source, count = 0;
			for (int j = i + 1; j < code.Count && count * 2 < def.Length; j++)
			{
				var op = code[j];
				if (op.Kind != M68kInstructionKind.Normal || !flow.TryGetFacts(op.Offset, out var facts) ||
					facts.Effects.IsBarrier || (facts.Effects.DefinesData & bit) != 0) break;
				if ((facts.Effects.UsesData & bit) == 0) continue;

				// With the high word zero and the sign bit of the mask clear,
				// the word operation preserves the entire result and NZVC.
				int dest = op.Opcode >> 9 & 7;
				if ((op.Opcode & 0xF1FF) != (0xC080 | source) || op.Length != 2 || dest == source ||
					(flow.GetDataValueBefore(op.Offset, dest).KnownZeroMask & 0xFFFF0000u) != 0xFFFF0000u)
					break;
				uses[count++] = j;
				if ((facts.LiveDataAfter & bit) != 0) continue;
				// Equal-sized pairs and triples break even on the 68020.
				// A word definition may also keep an earlier mask live.
				if (_cpu == M68kCpuTarget.M68020 && count * 2 == def.Length &&
					(def.Length != 4 || !FreesPriorMask(i, source)) ||
					!CanRewriteRegisterWindow(code, i, j, flow) ||
					count > 1 && RisksLoopPadding(op.Offset + 2, def.Length - 2 * count)) break;

				for (int n = count - 1; n >= 0; n--)
				{
					var use = code[uses[n]];
					_buffer.InsertBytes(use.Offset + 2, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
					_buffer.WriteWord(use.Offset, 0x0240 | (use.Opcode >> 9 & 7));
					_buffer.WriteWord(use.Offset + 2, (ushort)mask);
				}
				_buffer.RemoveBytes(def.Offset, def.Length);
				return true;
			}
		}
		return false;

		bool FreesPriorMask(int current, int source)
		{
			int bit = 1 << source;
			bool used = false;
			for (int k = current - 1; k >= 0; k--)
			{
				var op = code[k];
				if (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) break;
				if ((facts.Effects.DefinesData & bit) != 0)
					return used && op.Opcode == (0x203C | source << 9) && op.ExtensionLong <= 0x7FFF &&
						(facts.LiveConditionsAfter & facts.Effects.WritesConditions) == 0 &&
						!IsReferencedLabelAt(op.Offset) && CanRewriteRegisterWindow(code, k, current, flow);
				if ((facts.Effects.UsesData & bit) == 0) continue;
				if (used || (op.Opcode & 0xF1FF) != (0xC080 | source) ||
					(flow.GetDataValueBefore(op.Offset, op.Opcode >> 9 & 7).KnownZeroMask & 0xFFFF0000u) != 0xFFFF0000u)
					break;
				used = true;
			}
			return false;
		}
	}

	private static bool IsDataRegisterUpperWordObservedBeforeOverwrite(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int register,
		M68kInstructionDataflow dataflow, bool observeReturn = false)
	{
		var mask = (ushort)(1 << register);
		for (var index = startIndex; index < instructions.Count; index++)
		{
			var instruction = instructions[index];
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				return observeReturn || !dataflow.TryGetFacts(instruction.Offset, out var ret) ||
					(ret.Effects.UsesData & mask) != 0;
			}
			if (!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				facts.Effects.IsBarrier ||
				instruction.Kind is M68kInstructionKind.ConditionalBranch or
					M68kInstructionKind.UnconditionalBranch or
					M68kInstructionKind.Dbcc)
			{
				return true;
			}

			var isWordMoveSource =
				(instruction.Opcode & 0xF000) == 0x3000 &&
				((instruction.Opcode >> 3) & 7) == 0 &&
				(instruction.Opcode & 7) == register;
			var isWordMoveDestination =
				(instruction.Opcode & 0xF1C0) == 0x3000 &&
				((instruction.Opcode >> 9) & 7) == register;
			var wordBinaryFamily = instruction.Opcode & 0xF1C0;
			var isWordBinaryDestination =
				wordBinaryFamily is 0x8040 or 0x9040 or 0xC040 or 0xD040 &&
				((instruction.Opcode >> 9) & 7) == register;
			var isWordImmediateDestination =
				(instruction.Opcode & 0xFFF8) is 0x0040 or 0x0240 or 0x0A40 &&
				(instruction.Opcode & 7) == register;
			// A word source or destination does not bound the width
			// of a second use in an effective address.
			if (isWordMoveSource && !UsesLowWordOnly(instruction, register) ||
				(isWordMoveDestination || isWordBinaryDestination) &&
				((instruction.Opcode >> 3 & 7) == 6 || (instruction.Opcode & 63) == 59) &&
				MayReadHighIndex(instruction.ExtensionWord, register)) return true;

			if (isWordMoveSource ||
				isWordMoveDestination ||
				isWordBinaryDestination ||
				isWordImmediateDestination)
			{
				continue;
			}

			if ((facts.Effects.UsesData & mask) != 0)
			{
				return true;
			}
			if ((facts.Effects.DefinesData & mask) != 0)
			{
				return false;
			}
		}

		return false;
	}

	private static bool InterveningInstructionTouchesRegister(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int startIndex,
		int endIndex,
		int register,
		M68kInstructionDataflow dataflow)
	{
		var mask = (ushort)(1 << register);
		for (var index = startIndex; index < endIndex; index++)
		{
			if (!dataflow.TryGetFacts(instructions[index].Offset, out var facts) ||
				((facts.Effects.UsesData | facts.Effects.DefinesData) & mask) != 0)
			{
				return true;
			}
		}
		return false;
	}

	private bool TryUseMoveQuickAndMask(
		M68kInstructionDataflow dataflow)
	{
		var code = dataflow.Instructions;
		for (int i = 0; i < code.Count; i++)
		{
			var instruction = code[i];
			if ((instruction.Opcode & 0xFFF8) != 0x0280 ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts))
			{
				continue;
			}

			var signedMask = unchecked((int)instruction.ExtensionLong);
			if (signedMask == 0 || signedMask is < sbyte.MinValue or > sbyte.MaxValue)
			{
				continue;
			}

			var canUseWordImmediate =
				(instruction.ExtensionLong & 0xFFFF0000u) == 0xFFFF0000u &&
				(facts.LiveConditionsAfter &
					(M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) == 0;
			var baselineBytes = canUseWordImmediate ? 4 : 6;
			var baselineCycles = GetLogicalImmediateDataRegisterCycles(canUseWordImmediate);
			const int candidateBytes = 4;
			var candidateCycles = GetMoveQuickCycles() + GetLogicalDataRegisterCycles();
			var generallyProfitable =
				candidateBytes <= baselineBytes && candidateCycles <= baselineCycles;
			var cacheSizeProfitable =
				candidateBytes < baselineBytes && IsSizeFirstOffset(instruction.Offset);
			if (!generallyProfitable && !cacheSizeProfitable)
			{
				continue;
			}

			var destination = instruction.Opcode & 7;
			var scratch = -1;
			for (var priority = 0; priority < 8; priority++)
			{
				var candidate = priority switch
				{
					0 => 1,
					1 => 0,
					_ => priority
				};
				if (candidate != destination &&
					(facts.LiveDataAfter & (1 << candidate)) == 0)
				{
					scratch = candidate;
					break;
				}
			}

			if (scratch < 0)
			{
				continue;
			}

			// A following MOVEQ can supply the combined mask directly.
			// Avoid using a bounded rewrite on a temporary mask that
			// would have to be removed again on the next iteration.
			if (_rewriteBudget != int.MaxValue && TryFoldStagedImmediates(code, i, dataflow))
				return true;

			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(0x7000 | (scratch << 9) | (byte)signedMask));
			_buffer.WriteWord(
				instruction.Offset + 2,
				(ushort)(0xC080 | (destination << 9) | scratch));
			_buffer.RemoveBytes(instruction.Offset + 4, 2);
			return true;
		}

		return false;
	}

	private bool TryUseSingleBitLogicalImmediate(
		M68kInstructionDataflow dataflow)
	{
		const M68kConditionCodeSet logicalConditions =
			M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow |
			M68kConditionCodeSet.Carry;
		foreach (var instruction in dataflow.Instructions)
		{
			var operation = instruction.Opcode & 0xFFF8;
			if (operation is not (0x0080 or 0x0280 or 0x0A80) ||
				instruction.Length != 6 ||
				HasAddressFixup(instruction) ||
				IsReferencedLabelAt(instruction.Offset) ||
				!dataflow.TryGetFacts(instruction.Offset, out var facts) ||
				(facts.LiveConditionsAfter & logicalConditions) != 0)
			{
				continue;
			}

			var immediate = operation == 0x0280 ? ~instruction.ExtensionLong : instruction.ExtensionLong;
			if (immediate == 0 || (immediate & (immediate - 1)) != 0)
			{
				continue;
			}

			var bit = System.Numerics.BitOperations.TrailingZeroCount(immediate);
			var baselineWordSized = bit < 16;
			var baselineBytes = baselineWordSized ? 4 : 6;
			var baselineCycles = GetLogicalImmediateDataRegisterCycles(baselineWordSized);
			const int candidateBytes = 4;
			var candidateCycles = GetImmediateBitChangeDataRegisterCycles(bit);
			if (_cpu == M68kCpuTarget.M68000 && operation == 0x0280) candidateCycles += 2;
			var generallyProfitable =
				candidateBytes <= baselineBytes && candidateCycles <= baselineCycles;
			var cacheSizeProfitable =
				candidateBytes < baselineBytes && IsSizeFirstOffset(instruction.Offset);
			if (!generallyProfitable && !cacheSizeProfitable)
			{
				continue;
			}

			var destination = instruction.Opcode & 7;
			var bitOpcode = operation switch
			{
				0x0080 => 0x08C0, // BSET
				0x0280 => 0x0880, // BCLR
				_ => 0x0840 // BCHG
			};
			_buffer.WriteWord(
				instruction.Offset,
				(ushort)(bitOpcode | destination));
			_buffer.WriteWord(instruction.Offset + 2, (ushort)bit);
			_buffer.RemoveBytes(instruction.Offset + 4, 2);
			return true;
		}

		return false;
	}

	private int GetLogicalImmediateDataRegisterCycles(bool wordSized) => _cpu switch
	{
		M68kCpuTarget.M68000 => wordSized ? 8 : 16,
		M68kCpuTarget.M68020 => wordSized ? 4 : 6,
		M68kCpuTarget.M68040 => 1,
		M68kCpuTarget.M68060 => 1,
		_ => throw new ArgumentOutOfRangeException()
	};

	private int GetLogicalDataRegisterCycles() => _cpu switch
	{
		M68kCpuTarget.M68000 => 4,
		M68kCpuTarget.M68020 => 2,
		M68kCpuTarget.M68040 => 1,
		M68kCpuTarget.M68060 => 1,
		_ => throw new ArgumentOutOfRangeException()
	};

	private int GetImmediateBitChangeDataRegisterCycles(int bit) => _cpu switch
	{
		// On the MC68000, immediate BCHG/BSET takes two extra cycles for bits 16-31.
		M68kCpuTarget.M68000 => bit < 16 ? 10 : 12,
		M68kCpuTarget.M68020 => 4,
		M68kCpuTarget.M68040 => 1,
		M68kCpuTarget.M68060 => 1,
		_ => throw new ArgumentOutOfRangeException()
	};

	private bool TryRemoveRepeatedMaskAcrossUntouchedRegister(
		M68kInstructionDataflow dataflow)
	{
		const M68kConditionCodeSet logicalConditions =
			M68kConditionCodeSet.Negative |
			M68kConditionCodeSet.Zero |
			M68kConditionCodeSet.Overflow |
			M68kConditionCodeSet.Carry;
		foreach (var mask in dataflow.Instructions)
		{
			if ((mask.Opcode & 0xFFF8) != 0x0280 ||
				mask.Length != 6 ||
				HasAddressFixup(mask) ||
				!dataflow.TryGetFacts(mask.Offset, out var maskFacts) ||
				(maskFacts.LiveConditionsAfter & logicalConditions) != 0)
			{
				continue;
			}

			var immediate = mask.ExtensionLong;
			var incoming = dataflow.GetDataValueBefore(mask.Offset, mask.Opcode & 7);
			var maskIsContiguousLowBits =
				(immediate & unchecked(immediate + 1)) == 0;
			var clearedBits = ~immediate;
			if ((incoming.KnownZeroMask & clearedBits) == clearedBits ||
				incoming.IsKnown &&
				(maskIsContiguousLowBits && incoming.Maximum <= immediate ||
				 incoming.IsExact(out var exact) && (exact & immediate) == exact))
			{
				_buffer.RemoveBytes(mask.Offset, mask.Length);
				return true;
			}
		}

		return false;
	}

	private bool TryFoldTailReturn()
	{
		bool CanRemoveReturn(int at)
		{
			if (!HasLabelAt(at)) return true;
			if (!_assembler.IsOmittedCatchReturn(at) || RisksLoopPadding(at + 2, 2) ||
				(_addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer))
					.BlocksReplacement(at - 1, at + 2)) return false;
			// Earlier return inlining can have removed the last branch
			// since the labels for this pass were collected.
			foreach (var (name, offset) in _buffer.Labels)
			{
				if (offset < at || offset >= at + 2) continue;
				if (offset != at || _assembler.ReferencesTarget(name) ||
					!name.StartsWith("generated:unwind_site:", StringComparison.Ordinal) &&
					!IsLocalMethodMarker(name))
					return false;
			}
			return true;
		}

		var codeEnd = _buffer.DataStartOffset ?? _buffer.Bytes.Count;
		for (var index = _buffer.Branches.Count - 1; index >= 0; index--)
		{
			var branch = _buffer.Branches[index];
			if (branch.OpcodeOffset + 5 >= codeEnd ||
				_buffer.ReadWord(branch.OpcodeOffset) != 0x6100 ||
				_buffer.ReadWord(branch.OpcodeOffset + 4) != 0x4E75 ||
				HasLabelAt(branch.OpcodeOffset + 4) &&
					!CanTailCallWithSharedReturn(branch.Target))
			{
				continue;
			}

			_buffer.WriteWord(branch.OpcodeOffset, 0x6000); // BSR.W -> BRA.W
			_buffer.InstructionEffectOverrides.Remove(branch.OpcodeOffset);
			_buffer.Branches.RemoveAt(index);
			_buffer.Branches.Insert(index, branch);
			if (CanRemoveReturn(branch.OpcodeOffset + 4))
			{
				_buffer.RemoveBytes(branch.OpcodeOffset + 4, 2);
			}
			return true;
		}

		for (var index = _buffer.Addresses.Count - 1; index >= 0; index--)
		{
			var address = _buffer.Addresses[index];
			var opcodeOffset = address.Offset - 2;
			if (opcodeOffset < 0 ||
				opcodeOffset + 7 >= codeEnd ||
				_buffer.ReadWord(opcodeOffset) != 0x4EB9 ||
				_buffer.ReadWord(opcodeOffset + 6) != 0x4E75 ||
				address.External ||
				HasLabelAt(opcodeOffset + 6) &&
					(address.Addend != 0 || !CanTailCallWithSharedReturn(address.Target)))
			{
				continue;
			}

			_buffer.WriteWord(opcodeOffset, 0x4EF9); // JSR -> JMP
			_buffer.InstructionEffectOverrides.Remove(opcodeOffset);
			// A conditional caller can share this RTS with a path that skipped the call.
			if (CanRemoveReturn(opcodeOffset + 6))
			{
				_buffer.RemoveBytes(opcodeOffset + 6, 2);
			}
			return true;
		}

		var instructions = _assembler.GetExecutableInstructionStream();
		for (var index = instructions.Count - 2; index >= 0; index--)
		{
			var call = instructions[index];
			var returnInstruction = instructions[index + 1];
			if (call.Kind != M68kInstructionKind.Call ||
				call.Length != 4 ||
				(call.Opcode & 0xFFF8) != 0x4EA8 ||
				returnInstruction.Kind != M68kInstructionKind.Return ||
				returnInstruction.Offset != call.Offset + call.Length ||
				IsReferencedLabelAt(returnInstruction.Offset))
			{
				continue;
			}

			_buffer.WriteWord(call.Offset, call.Opcode + 0x40); // JSR d16(An) -> JMP d16(An)
			MoveLabelsToOffset(
				returnInstruction.Offset,
				returnInstruction.Offset + returnInstruction.Length,
				call.Offset);
			_buffer.RemoveBytes(returnInstruction.Offset, returnInstruction.Length);
			return true;
		}

		return false;
	}

	private bool TryReplaceCompareZeroWithTest()
	{
		foreach (var instruction in _assembler.GetExecutableInstructionStream())
		{
			// Operand words can look like CMPI #0. Rewriting them would corrupt
			// immediate constants or addressing extensions and destroy boundaries.
			if (!instruction.IsDecoded) continue;
			var offset = instruction.Offset;
			var opcode = instruction.Opcode;
			if (instruction.Length == 6 && (opcode & 0xFFF8) == 0x0C80 &&
				!HasAddressFixupAt(offset + 2) &&
				_buffer.ReadLong(offset + 2) == 0)
			{
				_buffer.WriteWord(offset, (ushort)(0x4A80 | (opcode & 7))); // CMPI.L #0,Dn -> TST.L Dn
				_buffer.RemoveBytes(offset + 2, 4);
				return true;
			}

			if (instruction.Length == 4 && (opcode & 0xFFF8) == 0x0C40 &&
				_buffer.ReadWord(offset + 2) == 0)
			{
				_buffer.WriteWord(offset, (ushort)(0x4A40 | (opcode & 7))); // CMPI.W #0,Dn -> TST.W Dn
				_buffer.RemoveBytes(offset + 2, 2);
				return true;
			}

			if (instruction.Length == 4 && (opcode & 0xFFF8) == 0x0C00 &&
				_buffer.ReadWord(offset + 2) == 0)
			{
				_buffer.WriteWord(offset, (ushort)(0x4A00 | (opcode & 7))); // CMPI.B #0,Dn -> TST.B Dn
				_buffer.RemoveBytes(offset + 2, 2);
				return true;
			}
		}

		return false;
	}

	private bool TryRemoveBranchToNextLabel()
	{
		var (startOffset, endOffset) = _assembler.GetAnalysisRange();
		for (var index = _buffer.Branches.Count - 1; index >= 0; index--)
		{
			var branch = _buffer.Branches[index];
			if (branch.OpcodeOffset < startOffset || branch.OpcodeOffset >= endOffset)
			{
				continue;
			}
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			var length = (opcode & 0x00FF) == 0 ? 4 : 2;
			if ((opcode & 0xF000) != 0x6000 ||
				(opcode & 0xFF00) == 0x6100 ||
				branch.OpcodeOffset + length > _buffer.Bytes.Count ||
				!_buffer.Labels.TryGetValue(branch.Target, out var targetOffset) ||
				targetOffset != branch.OpcodeOffset + length ||
				!CanFoldAcrossUnreferencedIlLabels(branch.OpcodeOffset, targetOffset))
			{
				continue;
			}

			_buffer.Branches.RemoveAt(index);
			_buffer.RemoveBytes(branch.OpcodeOffset, length);
			return true;
		}

		return false;
	}

	private bool TryRemoveRedundantTest()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var move = instructions[index];
			var testInstruction = instructions[index + 1];
			var offset = move.Offset;
			if (!move.IsDecoded || !testInstruction.IsDecoded ||
				testInstruction.Offset != move.Offset + move.Length || testInstruction.Length != 2)
				continue;
			if (!TryGetFlagSettingMoveLength(
				offset,
				out var moveLength,
				out var destination) || moveLength != move.Length)
			{
				continue;
			}

			var testOffset = offset + moveLength;
			if (HasLabelAt(testOffset) &&
				!CanRelocateLabels(testOffset))
			{
				continue;
			}

			var test = _buffer.ReadWord(testOffset);
			if ((test & 0xFFF8) != 0x4A80 ||
				destination != (test & 7))
			{
				continue;
			}

			RelocateLabels(testOffset, offset);
			_buffer.RemoveBytes(testOffset, 2);
			return true;
		}

		return false;
	}

	private bool TryDistributeMoveQuickAcrossConditionalBranch(
		M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		for (var index = 0; index + 3 < instructions.Count; index++)
		{
			var move = instructions[index];
			var moveQuick = instructions[index + 1];
			var test = instructions[index + 2];
			var branch = instructions[index + 3];
			if ((move.Opcode & 0xF1F8) != 0x2000 ||
				move.Length != 2 ||
				(moveQuick.Opcode & 0xF100) != 0x7000 ||
				moveQuick.Length != 2 ||
				(test.Opcode & 0xFFF8) != 0x4A80 ||
				test.Length != 2 ||
				(test.Opcode & 7) != ((move.Opcode >> 9) & 7) ||
				((moveQuick.Opcode >> 9) & 7) == ((move.Opcode >> 9) & 7) ||
				branch.Kind != M68kInstructionKind.ConditionalBranch ||
				branch.TargetOffset is not { } targetOffset ||
				targetOffset <= branch.Offset + branch.Length ||
				IsReferencedLabelAt(moveQuick.Offset) ||
				IsReferencedLabelAt(test.Offset) ||
				IsReferencedLabelAt(branch.Offset) ||
				!TryGetBranch(branch.Offset, out var branchFixup))
			{
				continue;
			}

			var moveQuickRegister = (moveQuick.Opcode >> 9) & 7;
			var moveQuickMask = 1 << moveQuickRegister;
			var fallthroughOffset = branch.Offset + branch.Length;
			if (!dataflow.TryGetFacts(fallthroughOffset, out var fallthroughFacts) ||
				!dataflow.TryGetFacts(targetOffset, out var targetFacts))
			{
				continue;
			}
			var needsFallthroughMove =
				(fallthroughFacts.LiveDataBefore & moveQuickMask) != 0;
			var needsTargetMove =
				(targetFacts.LiveDataBefore & moveQuickMask) != 0;
			if (needsFallthroughMove &&
				(IsReferencedLabelAt(fallthroughOffset) ||
				 fallthroughFacts.LiveConditionsBefore != M68kConditionCodeSet.None) ||
				needsTargetMove &&
				(!HasUniqueBranchPredecessor(instructions, index + 3, targetOffset) ||
				 targetFacts.LiveConditionsBefore != M68kConditionCodeSet.None ||
				 _buffer.Addresses.Any(address =>
					 !address.External &&
					 string.Equals(address.Target, branchFixup.Target, StringComparison.Ordinal)) ||
				 _buffer.PcRelative.Any(reference =>
					 string.Equals(reference.Target, branchFixup.Target, StringComparison.Ordinal))))
			{
				continue;
			}

			var moveQuickOpcode = moveQuick.Opcode;
			_buffer.RemoveBytes(moveQuick.Offset, moveQuick.Length + test.Length);
			var shiftedBranchOffset = move.Offset + move.Length;
			if (needsFallthroughMove)
			{
				_buffer.InsertBytes(shiftedBranchOffset + branch.Length, 2);
				_buffer.WriteWord(shiftedBranchOffset + branch.Length, moveQuickOpcode);
			}
			if (needsTargetMove)
			{
				if (!_buffer.Labels.TryGetValue(branchFixup.Target, out var shiftedTargetOffset))
				{
					throw new InvalidOperationException("Conditional branch target disappeared during MOVEQ distribution.");
				}
				_buffer.InsertBytes(shiftedTargetOffset, 2);
				_buffer.WriteWord(shiftedTargetOffset, moveQuickOpcode);
			}
			return true;
		}

		return false;
	}

	private static bool HasUniqueBranchPredecessor(
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int branchIndex,
		int targetOffset)
	{
		var targetIndex = -1;
		var branchPredecessors = 0;
		var matchingBranchIndex = -1;
		for (var index = 0; index < instructions.Count; index++)
		{
			if (instructions[index].Offset == targetOffset)
			{
				targetIndex = index;
			}
			if (instructions[index].TargetOffset == targetOffset &&
				instructions[index].Kind is M68kInstructionKind.ConditionalBranch or
					M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Dbcc)
			{
				branchPredecessors++;
				matchingBranchIndex = index;
			}
		}

		if (targetIndex < 0 ||
			branchPredecessors != 1 ||
			matchingBranchIndex != branchIndex)
		{
			return false;
		}

		if (targetIndex == 0)
		{
			return true;
		}
		return instructions[targetIndex - 1].Kind is
			M68kInstructionKind.UnconditionalBranch or M68kInstructionKind.Return;
	}

	private bool TryRemoveRedundantAndTest()
	{
		var instructions = _assembler.GetInstructionStream();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var and = instructions[index];
			var test = instructions[index + 1];
			// ANDI.W and TST.W define identical NZVC and both retain X.
			if (_assembler.GeneratedCodeSizeOptions?.NarrowOperations == true &&
				(and.Opcode & 0xFFF8) == 0x0240 && and.Length == 4 &&
				test.Opcode == (0x4A40 | (and.Opcode & 7)) && test.Length == 2 &&
				and.IsDecoded && test.IsDecoded && test.Offset == and.Offset + 4 &&
				GeneratedSizeEligible(and.Offset, test.Offset + 2) &&
				CanFoldAcrossUnreferencedIlLabels(and.Offset, test.Offset + 2) &&
				!HasInternalLabel(test) && !HasAddressFixup(test) &&
				!_assembler.TryGetInstructionEffects(and.Offset, out _) &&
				!_assembler.TryGetInstructionEffects(test.Offset, out _))
			{
				MoveLabelsToOffset(test.Offset, test.Offset + 2, and.Offset);
				_buffer.RemoveBytes(test.Offset, 2);
				_assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.NarrowOperations), 2);
				return true;
			}
			// AND/OR <ea>,Dn set the same NZVC as TST.L Dn and retain X.
			// Keep the memory read (including MMIO); remove only the repeated test.
			if ((and.Opcode & 0xF1C0) is not (0xC080 or 0x8080) ||
				!and.IsDecoded || !test.IsDecoded || test.Offset != and.Offset + and.Length ||
				(test.Opcode & 0xFFF8) != 0x4A80 ||
				test.Length != 2 ||
				(test.Opcode & 7) != ((and.Opcode >> 9) & 7) ||
				IsReferencedLabelAt(test.Offset) || HasInternalLabel(test) ||
				!CanFoldAcrossUnreferencedIlLabels(and.Offset, test.Offset + test.Length, allowUnreferencedMarkers: true) ||
				_assembler.TryGetInstructionEffects(and.Offset, out _) ||
				_assembler.TryGetInstructionEffects(test.Offset, out _))
			{
				continue;
			}

			_buffer.RemoveBytes(test.Offset, test.Length);
			return true;
		}

		return false;
	}

	private bool CanRelocateLabels(int sourceOffset)
	{
		if (_unrelocatableLabelOffsets is not null)
		{
			return !_unrelocatableLabelOffsets.Contains(sourceOffset);
		}

		foreach (var label in _buffer.Labels
			.Where(item => item.Value == sourceOffset)
			.Select(static item => item.Key))
		{
			if (_buffer.Branches.Any(branch =>
					string.Equals(branch.Target, label, StringComparison.Ordinal)) ||
				_buffer.Addresses.Any(address =>
					string.Equals(address.Target, label, StringComparison.Ordinal)) ||
				_buffer.PcRelative.Any(fixup =>
					string.Equals(fixup.Target, label, StringComparison.Ordinal)))
			{
				return false;
			}
		}
		return true;
	}

	private void RelocateLabels(int sourceOffset, int destinationOffset)
		=> _buffer.Labels.MoveOffsetsAt(sourceOffset, destinationOffset);

	private bool TryCanonicalizeAddressAdjustments(M68kInstructionDataflow dataflow)
	{
		// An immediate or displacement word can itself encode LEA, ADDA
		// or two quick operations. Only visit decoded instruction starts.
		var code = ExecutableCandidates(dataflow);
		for (int i = 0; i < code.Count; i++)
		{
			var op = code[i];
			if (!TryGetAddressAdjustment(op, out var first) || !PlainOperand(op)) continue;
			int end = op.Offset + op.Length;
			if (_assembler.HasReturnAddressInRange(op.Offset + 1, end) ||
				_assembler.HasRequestedAlignmentInRange(op.Offset + 1, end) ||
				!CanFoldAcrossUnreferencedIlLabels(op.Offset, end)) continue;

			// A temporary overflow need not prevent a later adjustment
			// from bringing the net displacement back into word range.
			int total = first.Displacement, best = total, limit = end;
			if (first.Register != 7 && TryFoldSeparatedUpdates(code, i, first)) return true;
			if (first.Register != 7 && TryFoldCursorMoves(code, i, first)) return true;
			for (int j = i + 1; j < code.Count && j - i < 32; j++)
			{
				var next = code[j];
				if (!TryGetAddressAdjustment(next, out var adjustment) ||
					first.Register != adjustment.Register || HasLabelAt(next.Offset) ||
					!CanFoldOperands(code[j - 1], next) ||
					_assembler.HasRequestedAlignmentInRange(next.Offset, next.Offset + next.Length)) break;
				total = unchecked(total + adjustment.Displacement);
				if (total is >= short.MinValue and <= 32768 || next.Offset + next.Length - op.Offset > 6)
				{
					best = total;
					limit = next.Offset + next.Length;
				}
			}

			// A single word-immediate ADDA/SUBA can become an equally
			// small, faster LEA on the 68000. Save bounded rewrites
			// for reductions that also remove bytes.
			bool fasterLea = _cpu == M68kCpuTarget.M68000 && _rewriteBudget == int.MaxValue &&
				(op.Opcode & 0xF1FF) is 0xD0FC or 0x90FC &&
				best is >= short.MinValue and <= short.MaxValue;
			if (limit == end && !fasterLea && best != 0 &&
				(op.Length == 2 || best is < -8 or > 8)) continue;
			int size = AddressAdjustmentSize(best);
			int saved = limit - op.Offset - size;
			// Two quick updates already tie LEA on the 68020.
			if (saved == 0 && _cpu == M68kCpuTarget.M68020 || RisksLoopPadding(limit, saved)) continue;

			WriteAddressAdjustment(op.Offset, first.Register, best);
			if (saved != 0) _buffer.RemoveBytes(op.Offset + size, saved);
			return true;
		}

		return false;
	}

	private bool TryFoldCursorMoves(IReadOnlyList<M68kEmittedInstruction> code, int update, AddressAdjustment step)
	{
		// Walk backwards from the final pointer. Only MOVE between Dn and
		// a single cursor can participate, so no other operand sees it advance.
		int remaining = step.Displacement;
		if (remaining is < -64 or > 64 or 0) return false;
		bool forward = remaining > 0;
		bool stores = false;
		// Repeated predecrements cost more than the displaced reads on 020.
		if (!forward && _cpu == M68kCpuTarget.M68020) return false;
		int end = code[update].Offset + code[update].Length;
		for (int j = update - 1; j >= 0 && update - j <= 16; j--)
		{
			var op = code[j];
			int width = (op.Opcode >> 12) switch { 1 => 1, 2 => 4, 3 => 2, _ => 0 };
			if (width == 0 || HasLabelAt(code[j + 1].Offset) || !CanFoldOperands(op, code[j + 1]) ||
				_assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + op.Length)) break;
			int src = op.Opcode & 63, dst = (op.Opcode >> 6) & 7;
			int mode;
			if (dst == 0 && (src & 7) == step.Register) mode = src >> 3;
			else if (src < 8 && ((op.Opcode >> 9) & 7) == step.Register)
			{
				if (_assembler.GeneratedCodeSizeOptions?.FoldNativeRamUpdates != true) break;
				stores = true;
				mode = dst;
			}
			else break;
			if (mode is not (2 or 5) || op.Length != (mode == 2 ? 2 : 4)) break;
			int offset = mode == 2 ? 0 : unchecked((short)op.ExtensionWord);
			if (offset != (forward ? remaining - width : remaining)) break;
			remaining += forward ? -width : width;
			if (remaining != 0) continue;
			int saved = end - op.Offset - 2 * (update - j);
			if (update - j < 3 || RisksLoopPadding(end, saved) ||
				stores && !LoopRangeEligible(op.Offset, end) ||
				_buffer.PcRelative.Any(f => f.DisplacementOffset >= op.Offset && f.DisplacementOffset < end)) break;
			_buffer.RemoveBytes(code[update].Offset, code[update].Length);
			for (int k = update - 1; k >= j; k--)
			{
				var move = code[k];
				int shift = (move.Opcode & 0x1C0) == 0 ? 3 : 6;
				_buffer.WriteWord(move.Offset, (move.Opcode & ~(7 << shift)) | ((forward ? 3 : 4) << shift));
				if (move.Length == 4) _buffer.RemoveBytes(move.Offset + 2, 2);
			}
			if (stores) _assembler.RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.FoldNativeRamUpdates), saved);
			return true;
		}
		return false;
	}

	private bool TryFoldSeparatedUpdates(IReadOnlyList<M68kEmittedInstruction> code, int i, AddressAdjustment first)
	{
		var start = code[i];
		for (int j = i + 1; j < code.Count && j - i <= 8; j++)
		{
			var op = code[j];
			int end = op.Offset + op.Length;
			if (HasLabelAt(op.Offset) || !CanFoldOperands(code[j - 1], op) ||
				_assembler.HasRequestedAlignmentInRange(op.Offset, end)) break;
			// Only non-trapping Dn operations. Both updates preserve all flags.
			if (op.Length == 2 && ((op.Opcode & 0xF100) == 0x7000 || // MOVEQ
				(op.Opcode & 0xF1F8) is 0x2000 or 0x3000 or 0x1000 or
					0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xB180)) continue;
			if (j == i + 1 || !TryGetAddressAdjustment(op, out var last) ||
				last.Register != first.Register) break;
			int sum = unchecked(first.Displacement + last.Displacement);
			int size = AddressAdjustmentSize(sum);
			if (size > start.Length || RisksLoopPadding(end, start.Length + op.Length - size)) break;
			WriteAddressAdjustment(start.Offset, first.Register, sum);
			_buffer.RemoveBytes(op.Offset, op.Length);
			if (start.Length > size) _buffer.RemoveBytes(start.Offset + size, start.Length - size);
			return true;
		}
		return false;
	}

	private static bool TryGetAddressAdjustment(M68kEmittedInstruction op, out AddressAdjustment adjustment)
	{
		adjustment = default;
		ushort opcode = op.Opcode;
		if (op.Length == 2 && (opcode & 0xF1F8) is 0x5088 or 0x5188 or 0x5048 or 0x5148)
		{
			int count = QuickCount(opcode);
			adjustment = new AddressAdjustment(opcode & 7, (opcode & 0x0100) == 0 ? count : -count);
			return true;
		}

		int register = opcode >> 9 & 7;
		if (register == (opcode & 7) && (op.Length == 2 && (opcode & 0xF1F8) == 0x41D0 ||
			op.Length == 4 && (opcode & 0xF1F8) == 0x41E8))
		{
			adjustment = new AddressAdjustment(register, op.Length == 2 ? 0 : unchecked((short)op.ExtensionWord));
			return true;
		}

		// ADDA.W/SUBA.W sign extend before the longword address update.
		if (op.Length == 4 && (opcode & 0xF1FF) is 0xD0FC or 0x90FC ||
			op.Length == 6 && (opcode & 0xF1FF) is 0xD1FC or 0x91FC)
		{
			int value = op.Length == 4 ? unchecked((short)op.ExtensionWord) : unchecked((int)op.ExtensionLong);
			adjustment = new AddressAdjustment(register, (opcode & 0x4000) == 0 ? unchecked(-value) : value);
			return true;
		}

		return false;
	}

	private static int AddressAdjustmentSize(int displacement) => displacement switch
	{
		0 => 0,
		>= -8 and <= 8 => 2,
		>= short.MinValue and <= 32768 => 4,
		_ => 6
	};

	private void WriteAddressAdjustment(int offset, int register, int displacement)
	{
		if (displacement == 0) return;
		if (displacement is >= -8 and <= 8)
		{
			_buffer.WriteWord(offset, EncodeAddressQuick(register, Math.Abs(displacement), subtract: displacement < 0));
		}
		else if (displacement is >= short.MinValue and <= short.MaxValue)
		{
			_buffer.WriteWord(offset, 0x41E8 | register << 9 | register);
			_buffer.WriteWord(offset + 2, unchecked((ushort)displacement));
		}
		else if (displacement == 32768)
		{
			// SUBA.W #-32768,An reaches one step beyond signed LEA.
			_buffer.WriteWord(offset, 0x90FC | register << 9);
			_buffer.WriteWord(offset + 2, 0x8000);
		}
		else
		{
			_buffer.WriteWord(offset, 0xD1FC | register << 9);
			_buffer.WriteWord(offset + 2, displacement >> 16);
			_buffer.WriteWord(offset + 4, displacement);
		}
	}

	private bool TryGetFlagSettingMoveLength(
		int offset,
		out int length,
		out int destination)
	{
		length = 0;
		destination = 0;
		if (offset + 1 >= _buffer.Bytes.Count)
		{
			return false;
		}

		var opcode = _buffer.ReadWord(offset);
		// EXT.W tests only the low word. Its upper word may be nonzero.
		if ((opcode & 0xFFF8) is 0x48C0 or 0x49C0)
		{
			destination = opcode & 7;
			length = 2;
			return true;
		}

		if ((opcode & 0xF000) != 0x2000 ||
			((opcode >> 6) & 7) != 0)
		{
			return false;
		}

		destination = (opcode >> 9) & 7;
		var sourceMode = (opcode >> 3) & 7;
		var sourceRegister = opcode & 7;
		length = sourceMode switch
		{
			0 or 1 or 2 or 3 or 4 => 2,
			5 or 6 => 4,
			7 => sourceRegister is 0 or 2 or 3 ? 4 :
				sourceRegister is 1 or 4 ? 6 : 0,
			_ => 0
		};
		return length != 0 && offset + length <= _buffer.Bytes.Count;
	}

	private bool TryReadWord(int offset, out ushort value)
	{
		if (offset + 1 >= _buffer.Bytes.Count)
		{
			value = 0;
			return false;
		}

		value = _buffer.ReadWord(offset);
		return true;
	}

	private bool TryReadLong(int offset, out uint value)
	{
		if (offset + 3 >= _buffer.Bytes.Count)
		{
			value = 0;
			return false;
		}

		value = _buffer.ReadLong(offset);
		return true;
	}

	private static ushort EncodeAddressQuick(int register, int bytes, bool subtract) =>
		(ushort)((subtract ? 0x5188 : 0x5088) |
			((bytes == 8 ? 0 : bytes) << 9) |
			register);

	private static int QuickCount(ushort opcode)
	{
		var count = (opcode >> 9) & 7;
		return count == 0 ? 8 : count;
	}

	private enum ConstantSynthesisOperation : byte
	{
		Swap,
		RotateRight
	}

	private readonly record struct ConstantSynthesisTransform(
		ConstantSynthesisOperation Operation,
		int Count,
		int CacheCycles);

	private readonly record struct ConstantSynthesisCandidate(
		sbyte MoveQuickValue,
		ConstantSynthesisTransform Transform,
		int EncodedBytes,
		int CacheCycles)
	{
		internal ushort EncodeTransform(int destination) => Transform.Operation switch
		{
			ConstantSynthesisOperation.Swap => (ushort)(0x4840 | destination),
			ConstantSynthesisOperation.RotateRight => (ushort)(
				0xE098 |
				((Transform.Count == 8 ? 0 : Transform.Count) << 9) |
				destination),
			_ => throw new ArgumentOutOfRangeException()
		};
	}

	private readonly record struct AddressAdjustment(int Register, int Displacement);
}
