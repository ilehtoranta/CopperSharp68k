/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Keep a single observable store of the original width. A literal
    // can replace the temporary if it is dead and is not the EA index.
    private bool TryFoldLiteralStore(M68kEmittedInstruction load, M68kEmittedInstruction store,
        M68kInstructionDataflow flow)
    {
        int kind = load.Opcode & 0xF1FF;
        bool quick = (kind & 0xF100) == 0x7000;
        if (!quick && kind is not (0x103C or 0x203C or 0x303C)) return false;
        int temp = load.Opcode >> 9 & 7;
        int mode = store.Opcode >> 6 & 7, ea = store.Opcode >> 9 & 7;
        if ((store.Opcode & 63) != temp || mode < 2 || (mode == 7 ? ea > 1 : ea == 7)) return false;
        int width = (store.Opcode >> 12) switch { 1 => 1, 3 => 2, 2 => 4, _ => 0 };
        int end = store.Offset + store.Length;
        int saved = load.Length - (width == 4 ? 4 : 2);
        if (width == 0 || kind == 0x103C && width != 1 || kind == 0x303C && width == 4 ||
            saved < 0 || saved == 0 && _cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
            mode == 6 && ((store.ExtensionWord & 0x0100) != 0 || (store.ExtensionWord >> 12) == temp) ||
            store.Length != (mode < 5 ? 2 : mode == 7 && ea == 1 ? 6 : 4) ||
            !CanFoldOperands(load, store) || !flow.TryGetFacts(store.Offset, out var output) ||
            output.Effects.IsBarrier || (output.LiveDataAfter & (1 << temp)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
            saved > 0 && RisksLoopPadding(end, saved)) return false;

        MoveLabelsToOffset(load.Offset + 1, end, load.Offset);
        ApplyLiteralStore(load, store, width);
        return true;
    }

    private void ApplyLiteralStore(M68kEmittedInstruction load, M68kEmittedInstruction store, int width)
    {
        uint literal = load.Length == 2 ? unchecked((uint)(sbyte)load.Opcode) :
            load.Length == 6 ? load.ExtensionLong : load.ExtensionWord;
        int saved = load.Length - (width == 4 ? 4 : 2);
        _buffer.WriteWord(load.Offset, (store.Opcode & 0xFFC0) | 0x3C);
        // Long literals already occupy the correct two extension words.
        if (width < 4) _buffer.WriteWord(load.Offset + 2, width == 1 ? (byte)literal : (ushort)literal);
        // Slide the original EA extensions into place without copying.
        if (saved > 0) _buffer.RemoveBytes(store.Offset + 2 - saved, saved);
    }

    // The literal is the left operand, so the load can become the
    // right operand of SUB and CMP as well as a commutative operation.
    // Materializing the literal first must not change an index register.
    private bool TryFoldReadWithLiteral(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        var read = code[i];
        var literal = code[i + 1];
        var use = code[i + 2];
        int width = DataMoveWidth(read.Opcode);
        int mode = read.Opcode >> 3 & 7;
        if (width == 0 || (read.Opcode & 63) is < 16 or > 57 ||
            mode == 6 && (read.ExtensionWord & 0x0100) != 0 ||
            read.Length != (mode < 5 ? 2 : (read.Opcode & 63) == 57 ? 6 : 4) ||
            (literal.Opcode & 0xF100) != 0x7000 &&
            (literal.Opcode & 0xF1FF) is not (0x103C or 0x303C or 0x203C)) return false;
        int data = read.Opcode >> 9 & 7, dest = literal.Opcode >> 9 & 7, end = use.Offset + 2;
        int size = width == 1 ? 0 : width == 2 ? 0x40 : 0x80;
        if (data == dest || use.Length != 2 || (use.Opcode >> 12) is not (8 or 9 or 11 or 12 or 13) ||
            (use.Opcode & 0xFFF) != (dest << 9 | size | data) ||
            !CanFoldOperands(read, literal) || !CanFoldOperands(literal, use) ||
            !flow.TryGetFacts(read.Offset, out var input) || input.Effects.IsBarrier ||
            (input.Effects.UsesData & (1 << dest)) != 0 || (input.Effects.UsesAddress & 128) != 0 ||
            !flow.TryGetFacts(use.Offset, out var output) || (output.LiveDataAfter & (1 << data)) != 0 ||
            _assembler.HasRequestedAlignmentInRange(read.Offset + 1, end) || RisksLoopPadding(end, 2)) return false;

        // Copy extension words backwards before overwriting the old load.
        int offset = read.Offset + literal.Length;
        for (int j = read.Length - 2; j > 0; j -= 2)
            _buffer.WriteWord(offset + j, _buffer.ReadWord(read.Offset + j));
        _buffer.WriteWord(offset, (use.Opcode & 0xFFC0) | (read.Opcode & 63));
        _buffer.WriteWord(read.Offset, literal.Opcode);
        if (literal.Length == 6)
        {
            _buffer.WriteWord(read.Offset + 2, (int)(literal.ExtensionLong >> 16));
            _buffer.WriteWord(read.Offset + 4, (ushort)literal.ExtensionLong);
        }
        else if (literal.Length == 4) _buffer.WriteWord(read.Offset + 2, literal.ExtensionWord);
        MoveLabelsToOffset(read.Offset + 1, end, read.Offset);
        _buffer.RemoveBytes(use.Offset, 2);
        return true;
    }

    // In a left-associated chain the allocator may put just the last
    // load in the result register. Exchange the private prefix's two
    // registers and read that operand directly. Keep each memory access
    // in the original order, including repeated reads of one location.
    private bool TryFoldLastRead(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || (code[i].Opcode & 0xF1C0) != 0x2000) return false;
        var read = code[i];
        var combine = code[i + 1];
        int op = combine.Opcode, mode = read.Opcode >> 3 & 7;
        int result = read.Opcode >> 9 & 7, temp = op & 7;
        int pair = (1 << result) | (1 << temp), end = combine.Offset + 2;
        if (mode < 2 || mode == 7 && (read.Opcode & 7) > 1 || result == temp ||
            (op >> 12) is not (8 or 12 or 13) || (op & 0x0FF8) != (result << 9 | 0x80) ||
            !CanFoldOperands(read, combine) || RisksLoopPadding(end, 2) ||
            !flow.TryGetFacts(read.Offset, out var input) || input.Effects.IsBarrier ||
            (input.Effects.UsesData & pair) != 0 || (input.Effects.UsesAddress & 128) != 0 ||
            !flow.TryGetFacts(combine.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0) return false;

        const int limit = 12;
        Span<(int Opcode, int Index)> words = stackalloc (int, int)[limit];
        for (int n = i - 1; n >= 0 && i - n <= limit; n--)
        {
            var opBefore = code[n];
            if (!CanFoldOperands(opBefore, code[n + 1]) ||
                !flow.TryGetFacts(opBefore.Offset, out var facts) || facts.Effects.IsBarrier ||
                !TryExchangeDataFields(opBefore, temp, out int word, out int ext, result)) return false;
            words[i - n - 1] = (word, ext);
            if ((facts.LiveDataBefore & pair) != 0) continue;
            for (int p = n; p < i; p++) ApplyDataExchange(code[p], words[i - p - 1]);
            _buffer.WriteWord(read.Offset, (op & 0xFFC0) | (read.Opcode & 63));
            MoveLabelsToOffset(combine.Offset, end, end);
            _buffer.RemoveBytes(combine.Offset, 2);
            return true;
        }
        return false;
    }

    // Copying the old accumulator aside, loading into it and
    // combining the copy can be a single memory-source operation.
    // ADD sets the same carry and overflow in either operand order.
    private bool TryFoldSavedOperand(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count || (code[i].Opcode & 0x01F8) != 0 ||
            (code[i].Opcode >> 12) is not (1 or 2 or 3)) return false;
        var copy = code[i];
        var read = code[i + 1];
        var combine = code[i + 2];
        int temp = copy.Opcode >> 9 & 7, sum = copy.Opcode & 7;
        int family = read.Opcode >> 12, mode = read.Opcode >> 3 & 7;
        int size = family switch { 1 => 0, 3 => 0x40, _ => 0x80 };
        int op = combine.Opcode, end = combine.Offset + 2;
        if (sum == temp || (read.Opcode & 0x0FC0) != sum << 9 || family is not (1 or 2 or 3) ||
            copy.Opcode >> 12 != family && copy.Opcode >> 12 != 2 ||
            mode < 2 || mode == 7 && (read.Opcode & 7) > 1 ||
            (op >> 12) is not (8 or 12 or 13) || (op & 0x0FFF) != (sum << 9 | size | temp) ||
            !CanFoldOperands(copy, read) || !CanFoldOperands(read, combine) ||
            _assembler.HasRequestedAlignmentInRange(copy.Offset + 1, end) ||
            !flow.TryGetFacts(read.Offset, out var input) || input.Effects.IsBarrier ||
            (input.Effects.UsesData & (1 << temp)) != 0 ||
            (input.Effects.UsesAddress & 128) != 0 ||
            !flow.TryGetFacts(combine.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0) return false;
        _buffer.WriteWord(read.Offset, (op & 0xFFC0) | (read.Opcode & 63));
        MoveLabelsToOffset(combine.Offset, end, end);
        _buffer.RemoveBytes(combine.Offset, 2);
        _buffer.RemoveBytes(copy.Offset, 2);
        return true;
    }

    // An annotated call may leave a zero accumulator untouched.
    // Remove an identity only after proving one continuous definition
    // on every path reaching it. The seed can remain for other users.
    private bool TryRemoveIdentityOperand(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        if (i == 0) return false;
        var use = code[i];
        int kind = use.Opcode & 0xF1F8;
        bool and = kind is 0xC000 or 0xC040 or 0xC080;
        bool xor = kind is 0xB100 or 0xB140 or 0xB180;
        if (!and && !xor && kind is not (0xD000 or 0xD040 or 0xD080 or 0x9000 or 0x9040 or 0x9080 or
            0x8000 or 0x8040 or 0x8080)) return false;
        int source = xor ? use.Opcode >> 9 & 7 : use.Opcode & 7;
        // An ADD or SUB of a zero register to itself explicitly clears
        // X. A bare RTS need not have an annotated condition-code ABI.
        // Keep this idiom even when the data result is already zero.
        if (kind >> 12 is 9 or 13 && (use.Opcode >> 9 & 7) == source) return false;
        if (use.Length != 2 || !PlainOperand(use) || !flow.TryGetFacts(use.Offset, out var facts) ||
            !facts.ConditionsAreDeadAfter || RisksLoopPadding(use.Offset + 2, 2)) return false;
        int expected = 0x7000 | source << 9 | (and ? 255 : 0);
        for (int j = i - 1; j >= 0 && j >= i - 12; j--)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || !op.IsDecoded ||
                !flow.TryGetFacts(op.Offset, out var prior)) return false;
            if (op.Opcode == expected)
            {
                if (!PlainOperand(op) || HasNamedEntry(op.Offset, use.Offset + 2) ||
                    _assembler.HasRequestedAlignmentInRange(op.Offset + 1, use.Offset + 2) ||
                    !CanReassignLoad(code, j, i, flow, latch: -1)) return false;
                _buffer.RemoveBytes(use.Offset, 2);
                return true;
            }
            if ((prior.Effects.DefinesData & (1 << source)) != 0) return false;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (op.IsNonReturning || !_assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            }
            else if (op.Kind is not (M68kInstructionKind.Normal or M68kInstructionKind.ConditionalBranch) ||
                prior.Effects.IsBarrier || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        return false;
    }

    // Schedule a register copy before a load so the load supplies the
    // exact N/Z/V/C result needed by TST. All three instructions preserve X.
    private bool TryScheduleTestedLoad(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        var load = code[i];
        int mode = load.Opcode >> 3 & 7;
        if (i + 2 >= code.Count || mode is < 2 or > 6 || (load.Opcode & 7) == 7 ||
            load.Length != (mode < 5 ? 2 : 4)) return false;
        int testBase = (load.Opcode & 0xF1C0) switch
        {
            0x1000 => 0x4A00, // MOVE.B <ea>,Dn
            0x3000 => 0x4A40,
            0x2000 => 0x4A80,
            _ => 0
        };
        if (testBase == 0) return false;

        var copy = code[i + 1];
        var test = code[i + 2];
        int result = load.Opcode >> 9 & 7;
        if (test.Opcode != (testBase | result) || test.Length != 2 || copy.Length != 2 ||
            (copy.Opcode >> 9 & 7) == result) return false;
        // A data source must not read the register just loaded. Only
        // register sources and MOVEQ are independent of the memory read.
        if ((copy.Opcode & 0xF100) != 0x7000 &&
            (copy.Opcode & 0xF1F8) != 0x2008 &&
            ((copy.Opcode & 0xF1F8) != 0x2000 || (copy.Opcode & 7) == result)) return false;
        // Only a brief index extension can move with the load. The
        // four-bit index number includes the data/address register bit.
        if (mode == 6 && ((load.ExtensionWord & 0x0100) != 0 ||
            (load.ExtensionWord >> 12) == (copy.Opcode >> 9 & 7))) return false;
        // A copy out of an updated base must see the new address.
        if (mode is 3 or 4 && (copy.Opcode & 0xF1FF) == (0x2008 | (load.Opcode & 7))) return false;
        int end = test.Offset + 2;
        if (!CanFoldOperands(load, copy) || !CanFoldOperands(copy, test) ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) || RisksLoopPadding(end, 2)) return false;

        MoveLabelsToOffset(copy.Offset, end, load.Offset);
        _buffer.WriteWord(load.Offset, copy.Opcode);
        _buffer.WriteWord(load.Offset + 2, load.Opcode);
        if (load.Length == 4) _buffer.WriteWord(load.Offset + 4, load.ExtensionWord);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;
    }

    // Run after loop recognition, keeping each memory access at its original width.
    private bool TryFoldAllocatedOperands(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var use = code[i + 1];
            if (TryReuseNativeRamFlags(code, i + 1, flow) ||
                TryFoldLoadedChoice(code, i, flow) ||
                TryFoldShiftedBitChoice(code, i, flow) ||
                TryReverseIndexReduction(code, i, flow) ||
                TryFoldRepeatedUpdate(code, i, flow) ||
                TryRemoveIdentityOperand(code, i, flow) ||
                TryFoldEdgeArithmetic(code, i, flow) ||
                TryFoldOneBasedReduction(code, i, flow) ||
                TryFoldRotatedReduction(code, i, flow) ||
                TryFoldRotatedIndexTerm(code, i, flow) ||
                TryFoldLimitedCount(code, i, flow) ||
                TryUseCountdownResult(code, i, flow) ||
                TryFoldTailCountdown(code, i, flow) ||
                TrySinkCountdownLiteral(code, i) ||
                TryRotateCountdown(code, i, flow) ||
                TryUseRemainingLength(code, i, flow) ||
                TryAdvanceAddressTerm(code, i, flow) ||
                TryFoldGuardedArgument(code, i, flow) ||
                TryPruneGuardedSave(code, i, flow) ||
                TryPruneMaskedReturn(code, i, flow) ||
                TryPruneLeafSaves(code, i, flow) ||
                TryFoldCappedReduction(code, i, flow) ||
                TryFoldFinalStride(code, i, flow) ||
                TryReconstructDbraResult(code, i, flow) ||
                TryDropUnusedIndex(code, i, flow) ||
                TryReconstructRuntimeResult(code, i, flow) ||
                TryFoldIndexTerms(code, i, flow) ||
                TryFoldScaledBound(code, i, flow) ||
                TryFoldSavedBound(code, i, flow) ||
                TryFoldIndexStores(code, i, flow) ||
                TryFoldLinearReduction(code, i, flow) ||
                TryFoldProgression(code, i, flow) ||
                TryFoldRotatedCounter(code, i, flow) ||
                TryReuseResultFlags(code, i, flow) ||
                TryFuseArithmeticSign(code, i, flow) ||
                TryFoldProvenBranch(code, i, flow) ||
                TryRemoveDeadGuardCopy(code, i, flow) ||
                TryFoldLoopStep(code, i, flow) ||
                TryShareGuardedStep(code, i, flow) ||
                TryFuseGuardedSubtract(code, i, flow) ||
                TryScheduleTestedLoad(code, i) ||
                TryTestBoundary(code, i, flow) ||
                TryFoldSignBit(code, i, flow) ||
                TryHoistBranchOperation(code, i, flow) ||
                TryFoldBranchFallthrough(code, i) ||
                TryMergeBranchSuffix(code, i, flow) ||
                TryFoldReturnOperand(code, i, flow) ||
                TryReassignCommutativeDestination(code, i, flow) ||
                TryPropagateUnaryOperand(code, i, flow) ||
                TryCancelRegisterArithmetic(code, i, flow) ||
                TryFoldScaledDisplacement(code, i, flow) ||
                TryFoldModularImmediate(code, i, flow) ||
                TryFoldNarrowLiteral(code, i, flow) ||
                TryFoldRegisterMasks(code, i, flow) ||
                TryMinimizeRegisterLogic(code, i, flow) ||
                TryFoldTruncatedLogic(code, i, flow) ||
                TryFoldStagedImmediates(code, i, flow) ||
                TryFoldImmediateChain(code, i, flow) ||
                TryFoldRegisterConstants(code, i, flow) ||
                TryRemoveOverwrittenPart(code, i, flow) ||
                // The shared-sample recognizer needs the original EXT.L.
                (first.Opcode & 0xFFF8) == 0x48C0 &&
                    TryFoldSignedAddressOperand(code, i, flow, afterLoops: true) ||
                TryCancelKnownShifts(code, i, flow) ||
                TryFoldShiftCount(code, i, flow) ||
                TryFoldLongShift(code, i, flow) ||
                TryDiscardUnusedUpperBits(code, i, flow) ||
                TryUseShiftCountRegister(code, i, flow) ||
                TryFoldAddressSource(code, i, flow) ||
                TryShareEffectiveAddress(code, i, flow) ||
                TryReuseLoopCursor(code, i, flow) ||
                TryFoldSeparatedAddressCopy(code, i, flow) ||
                TryCoalesceAddressBase(code, i, flow) ||
                TryFoldFixedCopy(first, use, flow) ||
                TryPackFrameWords(code, i, flow) ||
                TryFoldShortAddressLoad(code, i, flow) ||
                TryRetargetNarrowRead(code, i, flow) ||
                TryShortenAbsoluteOperand(first) ||
                TryCombineAddressAdjustment(code, i, flow) ||
                TryExtractRegisterField(code, i, flow) ||
                // The run-length recognizer needs separate cursor steps.
                TryUseScanBase(code, i, flow) ||
                TryFoldPointerPair(code, i, flow) ||
                TryFoldMaskedAddress(code, i, flow) ||
                TryStepBetweenReads(code, i, flow) ||
                TryFoldAddressStep(code, i, flow) ||
                TryFoldFixedAccess(code, i, flow) ||
                TryAdjustLiveAddress(code, i, flow) ||
                TryReuseGuardLoad(code, i, flow) ||
                TryAssignGuardedLoad(code, i, flow) ||
                TryKeepGuardResult(code, i, flow) ||
                TryFoldBooleanStep(code, i, flow) ||
                TryFoldSavedOperand(code, i, flow) ||
                TryFoldLastRead(code, i, flow) ||
                TryFoldFixedPair(code, i, flow) ||
                TryFoldScannedDistance(code, i, flow) ||
                TrySkipLoopSeed(code, i, flow) ||
                TryShareWordCounterLoad(code, i, flow) ||
                TryExtractMaskedRead(code, i, flow) ||
                TryCopyMaskedValue(code, i, flow) ||
                TryMaskInPlace(code, i, flow) ||
                TryUseWordQuotient(code, i, flow) ||
                TryJoinWords(code, i, flow) ||
                TryPackWordPair(code, i, flow) ||
                TryDropSplitSwap(code, i, flow) ||
                TryNarrowMaskResult(code, i, flow) ||
                TryRemoveZeroSkip(code, i, flow) ||
                TryMergeZeroReturns(code, i, flow) ||
                TryShareGuardedReturn(code, i, flow) ||
                TryDropProvenClear(code, i, flow) ||
                TryRetargetNarrowCopy(code, i, flow) ||
                TryFoldMaskedArithmetic(code, i, flow) ||
                TryStartNarrowArithmetic(code, i, flow) ||
                TryFoldNeutralOperand(code, i, flow) ||
                TryDropCarriedIdentity(code, i, flow) ||
                TryDiscardRegisterSeed(code, i, flow) ||
                TryFoldLongOperand(code, i, flow) ||
                TryFoldLiteralStore(first, use, flow) ||
                TryFoldLiteralOperand(first, use, flow) ||
                TryQuickPartialLiteral(code, i, flow) ||
                TryNarrowDeadImmediate(code, i, flow) ||
                TryFoldAccumulatorTerms(code, i, flow) ||
                TryFoldStoredStep(code, i, flow) ||
                TryShareQuickStep(code, i, flow) ||
                TryFoldRegisterExchange(code, i, flow) ||
                TryBypassRegisterShuffle(code, i, flow) ||
                TryKeepGuardedAccumulator(code, i, flow) ||
                TryReturnGuardedResult(code, i, flow) ||
                TryAssignSquareAccumulator(code, i, flow) ||
                TryAssignPrefixResult(code, i, flow) ||
                TryFoldAddressResult(code, i, flow) ||
                TryAssignAddressAccumulator(code, i, flow) ||
                TryAssignAddressAccumulator(code, i, flow, moveTemporary: true) ||
                TryAssignSeedRegisters(code, i, flow) ||
                TryRetargetCalculation(code, i, flow) ||
                TryCoalesceLastUse(code, i, flow) ||
                TryAssignReturnRegister(code, i, flow) ||
                TryDeriveRegisterConstant(code, i, flow) ||
                TryReuseRegisterValue(code, i, flow) ||
                TryUseReleasedLiteral(first, flow) ||
                TryFoldHighMaskGuard(code, i, flow) ||
                TryBuildShortLiteral(first, flow) ||
                TryNarrowCommonPrefix(code, i, flow) ||
                TryReuseEffectiveAddress(code, i, flow) ||
                TryFoldBaseDisplacement(code, i, flow) ||
                // Normalization can reuse matching flags without a TST.
                TryRemoveNormalization(code, i, flow) ||
                TryRemoveKnownExtension(code, i, flow) ||
                TryFoldKnownMask(code, i, flow)) return true;
            int temp = first.Opcode >> 9 & 7;
            int mode = first.Opcode >> 3 & 7;
            int size = (first.Opcode >> 12) switch { 1 => 0, 3 => 1, 2 => 2, _ => -1 };
            // A plain frame read has the same width, address and SP
            // before and after folding. Never absorb a stack adjustment.
            bool stackRead = (first.Opcode & 7) == 7 && mode < 7;
            bool frameOperand = stackRead && mode is 2 or 5 && _cpu == M68kCpuTarget.M68000 &&
                _assembler.GeneratedCodeSizeOptions is { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true,
                    PreservePollingPhase: false };
            if (size < 0 || (first.Opcode & 0x01C0) != 0 || mode < 2 ||
                stackRead && !frameOperand || !PlainOperand(first)) continue;

            // Absolute and brief indexed sources also fit the ordinary
            // arithmetic forms. Preserve the exact extension words and
            // access width. Exclude PC-relative and full extension formats.
            bool extended = mode >= 6;
            if (extended)
            {
                if (mode == 6 && (first.ExtensionWord & 0x0100) != 0 ||
                    mode == 7 && (first.Opcode & 7) > 1 ||
                    first.Length != ((first.Opcode & 63) == 57 ? 6 : 4) ||
                    RisksLoopPadding(use.Offset + 2, 2)) continue;
            }
            else
            {
                if (first.Length != (mode == 5 ? 4 : 2)) continue;
            }
            if (TryCompareLoadedConstant(code, i, flow, temp, size) ||
                TryReverseMemoryComparison(code, i, flow, temp, size) ||
                !stackRead && mode != 6 && TryFoldMemoryPredicate(code, i, flow, temp, size)) return true;

            // Keep the memory read and its address update at the load.
            // Move only the register operation, across a short unique path.
            int touched = 0, prior = i;
            var written = M68kConditionCodeSet.None;
            for (int step = 0; step < (extended ? 1 : 4); step++)
            {
                int next = prior + 1;
                if (code[prior].Kind == M68kInstructionKind.UnconditionalBranch)
                {
                    if (code[prior].TargetOffset is not int target) break;
                    next = InstructionIndexAtOrAfter(code, target);
                    if (next <= prior || next >= code.Count || code[next].Offset != target) break;
                }
                if (next >= code.Count) break;
                use = code[next];
                var inputs = flow.PredecessorsOf(next);
                if (inputs is not [var pred] || pred != prior || !use.IsDecoded || HasInternalLabel(use) ||
                    HasAddressFixup(use) || _assembler.TryGetInstructionEffects(use.Offset, out _) ||
                    !flow.TryGetFacts(use.Offset, out var facts) || facts.Effects.IsBarrier ||
                    !HasOnlyLocalEntries(use, code, inputs)) break;
                if (use.Kind == M68kInstructionKind.UnconditionalBranch &&
                    (use.Opcode & 0xFF00) == 0x6000 && TryGetBranch(use.Offset, out _))
                {
                    prior = next;
                    continue;
                }
                if (use.Kind != M68kInstructionKind.Normal || use.Length != 2) break;
                int destination = use.Opcode >> 9 & 7;
                if ((use.Opcode & 0x01FF) == (size << 6 | temp) && destination != temp &&
                    (use.Opcode & 0xF000) is 0x8000 or 0x9000 or 0xB000 or 0xC000 or 0xD000)
                {
                    if ((touched & (1 << destination)) != 0 || (facts.LiveDataAfter & (1 << temp)) != 0 ||
                        (written & facts.Effects.WritesConditions & facts.LiveConditionsAfter) != 0 ||
                        !CanFoldAcrossUnreferencedIlLabels(first.Offset, first.Offset + first.Length)) break;
                    _buffer.WriteWord(first.Offset, (use.Opcode & 0xFFC0) | (first.Opcode & 63));
                    MoveLabelsToOffset(use.Offset, use.Offset + 2, use.Offset + 2);
                    _buffer.RemoveBytes(use.Offset, 2);
                    return true;
                }

                // Exclude memory, trapping operations, stack changes and
                // consumers of the original MOVE flags (including X chains).
                var effects = facts.Effects;
                if (effects.ReadsConditions != 0 || effects.ReadsMemory != 0 || effects.WritesMemory != 0 ||
                    effects.StackDelta != 0 || (effects.DefinesAddress & 128) != 0 ||
                    (use.Opcode & 0xF1F8) is not (0x2040 or 0x2048 or 0x2000 or 0x2008 or
                        0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180 or 0x5080 or 0x5180) &&
                    (use.Opcode & 0xF100) != 0x7000) break;
                touched |= effects.UsesData | effects.DefinesData;
                if ((touched & (1 << temp)) != 0) break;
                written |= effects.WritesConditions;
                prior = next;
            }
        }
        // First give normalization a chance to replace a long mask with
        // a test (or nothing). Dropping the initial MOVEQ too early can
        // leave a six-byte ANDI.L to re-establish the upper bits and NZ.
        for (int i = 0; i + 1 < code.Count; i++)
            if (TryRemoveUpperInitialization(code, i, flow) || TryRemoveUnusedLoopClear(code, i, flow) ||
                TryConsumeStackSlot(code[i], code[i + 1])) return true;
        if (_cpu == M68kCpuTarget.M68000)
            for (int i = 0; i + 1 < code.Count; i++)
                if (TryNarrowDeadCalculation(code, i, flow)) return true;
        if (_cpu == M68kCpuTarget.M68020)
            for (int i = 0; i + 2 < code.Count; i++)
                if (TryFoldAlignedLoopRead(code, i, flow) || TryFillLoopPadding(code, i, flow) ||
                    // Let the index reduction choose its result register
                    // before spending the spare word on a cursor copy.
                    TryFoldSeparatedAddressCopy(code, i, flow, allowPadding: true)) return true;
        // First let literal masks become bit operations and narrow copies.
        for (int i = 0; i + 2 < code.Count; i++)
            if (TryFoldReadWithLiteral(code, i, flow)) return true;
        if (_cpu == M68kCpuTarget.M68020)
            for (int i = 0; i + 1 < code.Count; i++)
                if (TryKeepAlignedAbsoluteRead(code, i, flow)) return true;
        if (_cpu == M68kCpuTarget.M68020)
            for (int i = 0; i + 2 < code.Count; i++)
                if (TryPairLoopAddress(code, i, flow)) return true;
        return false;
    }

    // Two short forms preserve longword alignment as a pair. Prefer a
    // redundant register copy. Otherwise look for a short exit over
    // the same aligned loop.
    private bool TryPairLoopAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if (!RisksLoopPadding(load.Offset + load.Length, 2)) return false;
        bool absolute = load.Length == 6 && (load.Opcode & 0xF1FF) is 0x2039 or 0x2079 &&
            IsSignedWord(load.ExtensionLong) && PlainOperand(load) &&
            CanFoldAcrossUnreferencedIlLabels(load.Offset, load.Offset + 6) &&
            !_assembler.HasReturnAddressInRange(load.Offset + 1, load.Offset + 6) &&
            !_assembler.HasRequestedAlignmentInRange(load.Offset + 1, load.Offset + 6);
        bool literal = !absolute && load.Length == 4 && CanFoldShortAddressLoad(code, i, flow, afterLoops: true) &&
            !_assembler.HasRequestedAlignmentInRange(load.Offset + 1, load.Offset + 6);
        if (literal && i + 3 < code.Count && code[i + 2].Offset == load.Offset + 6 &&
            code[i + 2].Length == 4 && CanFoldShortAddressLoad(code, i + 2, flow, afterLoops: true) &&
            !_assembler.HasRequestedAlignmentInRange(load.Offset + 6, load.Offset + 12))
        {
            ApplyShortAddressLoad(code[i + 2], code[i + 3]);
            ApplyShortAddressLoad(load, code[i + 1]);
            return true;
        }
        int replacement = 0;
        bool copy = !literal && CanRetargetNarrowCopy(code, i, flow, out replacement);
        if (!absolute && !copy && !literal) return false;
        if ((!absolute || !copy) && !TryShortenAlignedGuard(code, i + (absolute ? 1 : 2), load.Offset))
            return false;
        if (copy) ApplyRetargetedCopy(load, code[i + 1], replacement);
        if (absolute)
        {
            _buffer.WriteWord(load.Offset, (copy ? replacement : load.Opcode) & ~1);
            _buffer.WriteWord(load.Offset + 2, (ushort)load.ExtensionLong);
            _buffer.RemoveBytes(load.Offset + 4, 2);
        }
        if (literal) ApplyShortAddressLoad(load, code[i + 1]);
        return true;
    }

    // The branch and the earlier load each lose one word. Leave room
    // for a padding word at every possible instruction in the span.
    private bool TryShortenAlignedGuard(IReadOnlyList<M68kEmittedInstruction> code, int first, int start)
    {
        int p = first;
        for (; p < code.Count; p++)
        {
            if (p >= first + 8) return false;
            var op = code[p];
            if (op.Offset != code[p - 1].Offset + code[p - 1].Length ||
                !op.IsDecoded || HasInternalLabel(op) || _assembler.TryGetInstructionEffects(op.Offset, out _))
                return false;
            if (op.Kind != M68kInstructionKind.Normal) break;
        }
        if (p >= code.Count) return false;
        var guard = code[p];
        int at = guard.Offset;
        if (guard.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
            guard.Length != 4 || (guard.Opcode & 0xF0FF) != 0x6000 ||
            !TryGetBranch(at, out var branch) || !branch.CanRelaxToShort || branch.PreferFastFallthrough ||
            guard.TargetOffset is not int exit || exit - at is < 6 or > 64 ||
            !TryGetInstructionIndex(code, exit, out _) ||
            !_assembler.HasRequestedAlignmentInRange(at + 4, exit + 1) ||
            guard.Kind == M68kInstructionKind.UnconditionalBranch &&
                ((exit & 2) != 0 || _assembler.HasAlignmentPaddingAt(exit)) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, at + 4) ||
            _assembler.HasReturnAddressInRange(at + 1, at + 4) ||
            !CanFoldAcrossUnreferencedIlLabels(at, at + 4)) return false;
        _buffer.WriteWord(at, guard.Opcode | 2);
        _buffer.RemoveBytes(at + 2, 2);
        return true;
    }

    // When the short form would introduce a NOP before a 68020 loop,
    // a six-byte absolute read can replace MOVEA.W and the indirect
    // read in place. It saves one or two cycles without moving the loop.
    private bool TryKeepAlignedAbsoluteRead(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var address = code[i];
        var read = code[i + 1];
        int end = read.Offset + 2;
        if ((address.Opcode & 0xF1FF) != 0x307C || !CanFoldShortAddressLoad(code, i, flow, afterLoops: true) ||
            !RisksLoopPadding(end, 2) || _assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) ||
            !LeadsToAlignedLoop(code, i + 2, end, flow, requirePadding: false)) return false;

        // Both MOVEA.W and the short absolute mode sign-extend the literal.
        MoveLabelsToOffset(read.Offset, end, address.Offset);
        _buffer.WriteWord(address.Offset, (read.Opcode & 0xFFC0) | 0x39);
        _buffer.WriteWord(address.Offset + 2, (address.ExtensionWord & 0x8000) == 0 ? 0 : 0xFFFF);
        _buffer.WriteWord(read.Offset, address.ExtensionWord);
        return true;
    }

    // A short absolute read saves two modeled 68020 cycles, exactly
    // the cost of an alignment NOP. Only use this fallback when it can
    // remove padding. Require the read on every path into the padding
    // and try the paired, padding-free rewrites first.
    private bool TryFoldAlignedLoopRead(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (code[i].Length != 4 || !CanFoldShortAddressLoad(code, i, flow)) return false;
        if (!ConsumesLoopPadding(code, i + 2, code[i + 1].Offset + 2, flow)) return false;
        ApplyShortAddressLoad(code[i], code[i + 1]);
        return true;
    }

    // With a positive MOVEQ seed, the loop makes at least two
    // transfers. Execute the first in the padding NOP. The remaining
    // DBRA finishes at the same $FFFF and the last MOVE sets NZVC.
    internal void PeelPaddedTransfers()
    {
        var code = _assembler.GetExecutableInstructionStream();
        for (int i = 2; i + 1 < code.Count; i++)
        {
            var latch = code[i + 1];
            if (latch.Kind != M68kInstructionKind.Dbcc || (latch.Opcode & 0xFFF8) != 0x51C8) continue;
            var move = code[i];
            var pad = code[i - 1];
            var seed = code[i - 2];
            int counter = latch.Opcode & 7, src = move.Opcode & 7, mode = move.Opcode >> 3 & 7;
            if (latch.TargetOffset != move.Offset || move.Offset + 2 != latch.Offset ||
                !_assembler.HasAlignmentPaddingAt(move.Offset) || !TryGetBranch(latch.Offset, out _) ||
                move.Length != 2 || (move.Opcode >> 12) is not (1 or 2 or 3) ||
                (move.Opcode >> 6 & 7) is not (3 or 4) || (move.Opcode >> 9 & 7) == 7 ||
                (mode == 0 ? src == counter : mode is not (3 or 4) || src == 7) ||
                pad.Opcode != 0x4E71 || pad.Offset + 2 != move.Offset ||
                (seed.Opcode & 0xFF80) != (0x7000 | counter << 9) || (seed.Opcode & 127) == 0 ||
                !CanFoldOperands(seed, pad) || !PlainOperand(move) ||
                !latch.IsDecoded || HasInternalLabel(latch) || HasAddressFixup(latch) ||
                _assembler.TryGetInstructionEffects(latch.Offset, out _) ||
                !HasOnlyLocalEntries(pad, code, [i - 2]) || !HasOnlyLocalEntries(move, code, [i - 1, i + 1]) ||
                !HasOnlyLocalEntries(latch, code, [i])) continue;

            _buffer.WriteWord(seed.Offset, seed.Opcode - 1);
            _buffer.WriteWord(pad.Offset, move.Opcode);
            _assembler.ForgetMovedPadding(move.Offset, move.Offset + 1);
        }
    }

    // In a fixed DBcc loop, use a one-word return constant to fill a
    // requested longword boundary. The back edge still skips the seed.
    private bool TryFillLoopPadding(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var latch = code[i];
        if (latch.Kind != M68kInstructionKind.Dbcc || i + 2 >= code.Count ||
            (code[i + 1].Opcode & 0xF100) != 0x7000 || code[i + 2].Kind != M68kInstructionKind.Return ||
            latch.TargetOffset is not int at || !TryGetBranch(latch.Offset, out _) ||
            !TryGetInstructionIndex(code, at, out int head) || head < 1 || head >= i ||
            !_assembler.HasRequestedAlignmentInRange(at, at + 1)) return false;
        bool padded = _assembler.HasAlignmentPaddingAt(at);
        var padding = code[head - 1];
        var result = code[i + 1];
        int end = result.Offset + 2, data = 1 << (result.Opcode >> 9 & 7);
        if (padded != ((at & 2) == 0) || _assembler.HasRequestedAlignmentInRange(at + 1, end) ||
            !PlainOperand(result) || !flow.TryGetFacts(at, out var input) ||
            (input.LiveConditionsBefore & ~M68kConditionCodeSet.Extend) != 0 ||
            !flow.TryGetFacts(result.Offset, out var output) ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            padded && (padding.Opcode != 0x4E71 || !PlainOperand(padding) || RisksLoopPadding(end, 2) ||
                _assembler.HasReturnAddressInRange(padding.Offset, at))) return false;

        if ((data & (1 << (latch.Opcode & 7))) != 0 || !PrivateCountdownBody(code, head, i, flow, data))
            return false;
        if (padded)
        {
            _assembler.ForgetMovedPadding(at, at + 1);
            _buffer.WriteWord(padding.Offset, result.Opcode);
            MoveLabelsToOffset(result.Offset, end, end);
            _buffer.RemoveBytes(result.Offset, 2);
        }
        else
        {
            // Before final alignment the NOP may not yet exist. Rotate
            // the seed before the header and keep the exit at RTS.
            int Place(int offset) => offset >= at && offset < end ? offset + 2 : offset;
            _buffer.RotateCodeRanges(at, result.Offset, end, Place, (_, offset) => Place(offset));
        }
        return true;
    }

    private bool ConsumesLoopPadding(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int previous, M68kInstructionDataflow flow) =>
        LeadsToAlignedLoop(code, first, previous, flow, requirePadding: true);

    private bool LeadsToAlignedLoop(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int previous, M68kInstructionDataflow flow, bool requirePadding)
    {
        for (int n = first; n < code.Count && n <= first + 18; n++)
        {
            var op = code[n];
            if (op.Offset != previous) return false;
            if (_assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 1))
            {
                if (requirePadding && (op.Offset & 2) == 0 && !_assembler.HasAlignmentPaddingAt(op.Offset)) return false;
                for (int p = n; p < code.Count && p < n + 48; p++)
                {
                    if (code[p].Kind == M68kInstructionKind.Dbcc && code[p].TargetOffset == op.Offset &&
                        TryGetBranch(code[p].Offset, out _))
                        return true;
                    if (code[p].Kind == M68kInstructionKind.Return) break;
                }
                return false;
            }
            var incoming = flow.PredecessorsOf(n);
            if (incoming is not [var before] || before != n - 1 || !HasOnlyLocalEntries(op, code, incoming) ||
                !op.IsDecoded || HasInternalLabel(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                op.Kind is not (M68kInstructionKind.Normal or M68kInstructionKind.ConditionalBranch) ||
                _assembler.HasRequestedAlignmentInRange(op.Offset + 1, op.Offset + op.Length)) return false;
            previous += op.Length;
        }
        return false;
    }

    // Trace the effective address and all potential holders backwards in
    // parallel. Different paths can compute the same address differently.
    private readonly record struct AddressTerm(int Base, int Offset, bool Indexed);

    private int AvailableAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int address, bool indexed, Span<int> differences = default)
    {
        int ext = code[i].ExtensionWord, budget = 24;
        Span<AddressTerm> terms = stackalloc AddressTerm[8];
        for (int r = 0; r < 7; r++) terms[r] = new(r, 0, false);
        terms[7] = new(address, indexed ? unchecked((sbyte)ext) : unchecked((short)ext), indexed);
        return Before(i, terms, differences);

        int Before(int at, ReadOnlySpan<AddressTerm> state, Span<int> offsets)
        {
            if (at == 0 || budget <= 0) return 0;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return 0;
            int common = 127;
            Span<AddressTerm> prior = stackalloc AddressTerm[8];
            Span<int> edge = stackalloc int[7];
            bool first = true;
            foreach (int p in incoming)
            {
                if (--budget < 0) return 0;
                var op = code[p];
                if (p >= at)
                {
                    // A back edge is never a definition. Retain only terms
                    // invariant through a straight, single-entry DBRA body.
                    if (incoming.Count != 2 || (op.Opcode & 0xFFF8) != 0x51C8 ||
                        op.Kind != M68kInstructionKind.Dbcc || op.TargetOffset != code[at].Offset ||
                        !TryGetBranch(op.Offset, out _) || p - at > budget) return 0;
                    int changed = 0;
                    for (int k = at; k <= p; k++)
                    {
                        var body = code[k];
                        if (k != p && !PlainOperand(body) || !body.IsDecoded ||
                            _assembler.TryGetInstructionEffects(body.Offset, out _) ||
                            k != at && (flow.PredecessorsOf(k) is not [var prev] || prev != k - 1 ||
                                !HasOnlyLocalEntries(body, code, flow.PredecessorsOf(k))) ||
                            !flow.TryGetFacts(body.Offset, out var loop) || loop.Effects.IsBarrier ||
                            indexed && (loop.Effects.DefinesData & (1 << (ext >> 12 & 7))) != 0) return 0;
                        changed |= loop.Effects.DefinesAddress;
                    }
                    budget -= p - at;
                    if ((changed & (1 << state[7].Base)) != 0) return 0;
                    for (int r = 0; r < 7; r++)
                        if (state[r].Base < 0 || (changed & (1 << state[r].Base)) != 0) common &= ~(1 << r);
                    continue;
                }
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                    (indexed && (f.Effects.DefinesData & (1 << (ext >> 12 & 7))) != 0)) return 0;
                if (op.Kind != M68kInstructionKind.Normal &&
                    (op.Kind is not (M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch) ||
                     (op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _))) return 0;

                state.CopyTo(prior);
                if (f.Effects.DefinesAddress != 0)
                {
                    var definition = AddressDefinition(op, indexed ? ext >> 8 : -1, out int dest);
                    for (int r = 0; r < prior.Length; r++)
                    {
                        var term = prior[r];
                        if (term.Base < 0 || (f.Effects.DefinesAddress & (1 << term.Base)) == 0) continue;
                        prior[r] = term.Base != dest || definition.Base is < 0 or 7 ||
                            term.Indexed && definition.Indexed ? new(-1, 0, false) :
                            new(definition.Base, unchecked(term.Offset + definition.Offset),
                                term.Indexed || definition.Indexed);
                    }
                }
                if (prior[7].Base < 0) return 0;
                int matches = 0;
                for (int r = 0; r < 7; r++)
                {
                    if (prior[r].Base != prior[7].Base || prior[r].Indexed != prior[7].Indexed) continue;
                    int delta = unchecked(prior[7].Offset - prior[r].Offset);
                    if (offsets.IsEmpty && delta != 0) continue;
                    edge[r] = delta;
                    matches |= 1 << r;
                }
                if (matches == 0) matches = Before(p, prior, offsets.IsEmpty ? default : edge);
                common &= matches;
                // A shared base alone is insufficient. Every edge must
                // also agree on the residual displacement for that base.
                if (!offsets.IsEmpty)
                    for (int r = 0; r < 7; r++)
                        if ((common & (1 << r)) != 0)
                        {
                            if (first) offsets[r] = edge[r];
                            else if (offsets[r] != edge[r]) common &= ~(1 << r);
                        }
                first = false;
                if (common == 0) return 0;
            }
            return first ? 0 : common;
        }
    }

    private static AddressTerm AddressDefinition(M68kEmittedInstruction op, int index, out int dest)
    {
        int w = op.Opcode, src = w & 7;
        dest = w >> 9 & 7;
        int displacement = unchecked((short)op.ExtensionWord);
        if ((w & 0xF1F8) == 0x2048) return new(src, 0, false);
        if ((w & 0xF1F8) == 0x41E8) return new(src, displacement, false);
        if ((w & 0xF1F8) == 0x41F0 && (op.ExtensionWord >> 8) == index)
            return new(src, unchecked((sbyte)op.ExtensionWord), true);
        if (TryGetAddressAdjustment(op, out var adjustment))
        {
            dest = adjustment.Register;
            return new(dest, adjustment.Displacement, false);
        }
        // Account for an existing update without changing the memory access.
        int width = (w >> 12) switch { 1 => 1, 3 => 2, 2 => 4, _ => 0 };
        if (width != 0)
        {
            bool store = (w & 0x38) == 0;
            int mode = store ? w >> 6 & 7 : w >> 3 & 7;
            if (mode is 3 or 4 && (store || DataMoveWidth(w) != 0))
            {
                if (!store) dest = src;
                return new(dest, mode == 3 ? width : -width, false);
            }
        }
        return new(-1, 0, false);
    }

    // After direct operands have been selected, a live base may still
    // be used as a value before the next literal. Reuse it only along
    // one straight path, stopping on updates (including postincrement).
    private bool TryAdjustLiveAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if (i < 2 || (load.Opcode & 0xF1FF) is not (0x307C or 0x207C)) return false;
        int reg = load.Opcode >> 9 & 7, mask = 1 << reg;
        if (reg == 7 || !PlainOperand(load)) return false;
        bool observed = false;
        for (int p = i - 1; p >= 0 && p >= i - 8; p--)
        {
            var prior = code[p];
            if (!CanFoldOperands(prior, code[p + 1]) ||
                flow.PredecessorsOf(p + 1) is not [var pred] || pred != p ||
                !HasOnlyLocalEntries(code[p + 1], code, [p]) ||
                !flow.TryGetFacts(prior.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if ((facts.Effects.DefinesAddress & mask) == 0)
            {
                observed |= (facts.Effects.UsesAddress & mask) != 0;
                continue;
            }
            if (!observed || (prior.Opcode & 0xF1FF) is not (0x307C or 0x207C) ||
                (prior.Opcode >> 9 & 7) != reg) return false;
            int delta = unchecked(Literal(load) - Literal(prior));
            if (delta is < short.MinValue or > short.MaxValue) return false;
            int size = AddressAdjustmentSize(delta);
            int end = load.Offset + load.Length;
            if (size >= load.Length || RisksLoopPadding(end, load.Length - size) ||
                _assembler.HasRequestedAlignmentInRange(prior.Offset + 1, end)) return false;
            WriteAddressAdjustment(load.Offset, reg, delta);
            _buffer.RemoveBytes(load.Offset + size, load.Length - size);
            return true;
        }
        return false;

        static int Literal(M68kEmittedInstruction op) =>
            op.Length == 4 ? unchecked((short)op.ExtensionWord) : unchecked((int)op.ExtensionLong);
    }

    // Prefer exact matches. Brief indexes with a common base, index width
    // and scale also allow signed displacement differences.
    // The memory operation stays in place, at the same width and address.
    private bool TryReuseEffectiveAddress(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var use = code[i];
        if (i == 0 || use.Length != 4) return false;
        int word = use.Opcode;
        bool store = (word >> 12) is 1 or 2 or 3 && (word & 0x38) == 0;
        bool lea = (word & 0xF1C0) == 0x41C0;
        bool alu = (word >> 12) is 8 or 9 or 11 or 12 or 13 && (word >> 6 & 7) <= 2;
        if (!store && !lea && !alu && DataMoveWidth(word) == 0) return false;
        int mode = store ? word >> 6 & 7 : word >> 3 & 7;
        int address = store ? word >> 9 & 7 : word & 7;
        if (mode is not (5 or 6) || address == 7 || (lea && (word >> 9 & 7) == 7) ||
            !PlainOperand(use)) return false;
        int index = 0;
        if (mode == 6)
        {
            int ext = use.ExtensionWord;
            if ((ext & 0x8100) != 0 || (_cpu == M68kCpuTarget.M68000 && (ext & 0x600) != 0)) return false;
            index = 1 << (ext >> 12 & 7);
        }

        int changed = 0, affineBase = -1, delta = 0;
        for (int p = i - 1; p >= 0 && p >= i - 12; p--)
        {
            var prior = code[p];
            if (!CanFoldOperands(prior, code[p + 1]) ||
                !flow.TryGetFacts(prior.Offset, out var facts) || facts.Effects.IsBarrier ||
                (facts.Effects.DefinesAddress & (1 << address)) != 0 ||
                (facts.Effects.DefinesData & index) != 0) break;
            int holder = prior.Opcode >> 9 & 7;
            if ((prior.Opcode & 0xF1FF) == (0x41C0 | mode << 3 | address) &&
                prior.Length == 4 && holder != 7 && (changed & (1 << holder)) == 0)
            {
                if (!CanFoldAcrossUnreferencedIlLabels(prior.Offset, use.Offset + 4)) return false;
                if (prior.ExtensionWord != use.ExtensionWord)
                {
                    if (mode == 6 && affineBase < 0 && (prior.ExtensionWord >> 8) == (use.ExtensionWord >> 8))
                    {
                        affineBase = holder;
                        delta = unchecked((sbyte)use.ExtensionWord) - unchecked((sbyte)prior.ExtensionWord);
                    }
                    changed |= facts.Effects.DefinesAddress;
                    continue;
                }
                return UseHolder(holder);
            }
            changed |= facts.Effects.DefinesAddress;
        }
        if (affineBase < 0)
        {
            int holders = AvailableAddress(code, i, flow, address, mode == 6);
            if (holders != 0) return UseHolder(System.Numerics.BitOperations.TrailingZeroCount((uint)holders));
            if (!lea || mode != 6) return false;
            Span<int> offsets = stackalloc int[7];
            holders = AvailableAddress(code, i, flow, address, true, offsets);
            if (holders == 0) return false;
            affineBase = System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
            delta = offsets[affineBase];
        }

        bool UseHolder(int holder)
        {
            if (RisksLoopPadding(use.Offset + 4, 2)) return false;
            int replacement = lea ? 0x2048 | (word & 0xE00) | holder :
                store ? (word & 0xF03F) | holder << 9 | 0x80 : (word & 0xFFC0) | 0x10 | holder;
            _buffer.WriteWord(use.Offset, replacement);
            _buffer.RemoveBytes(use.Offset + 2, 2);
            return true;
        }

        if (lea)
        {
            // Fold a private indexed LEA and its following access together.
            // A signed brief displacement difference may exceed eight bits.
            int temp = word >> 9 & 7;
            var access = code[i + 1];
            int op = access.Opcode;
            bool write = (op >> 12) is 1 or 2 or 3 && (op & 0x38) == 0;
            int m = write ? op >> 6 & 7 : op >> 3 & 7;
            if ((!write && DataMoveWidth(op) == 0) || m is not (2 or 5) ||
                (write ? op >> 9 & 7 : op & 7) != temp || access.Length != (m == 2 ? 2 : 4) ||
                !CanFoldOperands(use, access) || !flow.TryGetFacts(access.Offset, out var after) ||
                (after.LiveAddressAfter & (1 << temp)) != 0) return false;
            if (m == 5) delta += unchecked((short)access.ExtensionWord);
            if (delta is < short.MinValue or > short.MaxValue ||
                RisksLoopPadding(access.Offset + access.Length, access.Length)) return false;
            MoveLabelsToOffset(access.Offset, access.Offset + access.Length, use.Offset);
            _buffer.RemoveBytes(access.Offset, access.Length);
            word = op;
            store = write;
        }
        // At equal size only MOVE loads and stores on 000/020 showed a
        // cycle saving. On 040/060 require the LEA removal above.
        else if (alu || _cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020)) return false;

        _buffer.WriteWord(use.Offset, store ? (word & 0xF03F) | affineBase << 9 | 0x140 :
            (word & 0xFFC0) | 0x28 | affineBase);
        _buffer.WriteWord(use.Offset + 2, unchecked((ushort)delta));
        return true;
    }

    // LEA d(An),Am or an immediate adjustment followed by an access
    // through Am. Only simple and brief data-indexed EAs are eligible.
    private bool TryFoldBaseDisplacement(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var use = code[i + 1];
        int temp = first.Opcode >> 9 & 7, address = temp;
        int offset = unchecked((short)first.ExtensionWord);
        if ((first.Opcode & 0xF1F8) == 0x2048 && first.Length == 2) // MOVEA.L An,Am
        {
            address = first.Opcode & 7;
            offset = 0;
        }
        else if ((first.Opcode & 0xF1F8) == 0x41E8 && first.Length == 4) // LEA d16(An),Am
            address = first.Opcode & 7;
        else if ((first.Opcode & 0xF1FF) is 0xD0FC or 0x90FC && first.Length == 4)
        {
            if ((first.Opcode & 0xF000) == 0x9000) offset = -offset;
        }
        else if ((first.Opcode & 0xF0F8) == 0x5088 && first.Length == 2)
        {
            // ADDQ/SUBQ encode 8 as zero in the usual destination field.
            offset = temp == 0 ? 8 : temp;
            if ((first.Opcode & 0x100) != 0) offset = -offset;
            temp = address = first.Opcode & 7;
        }
        else return false;
        if (temp == 7 || address == 7) return false;

        int op = use.Opcode;
        bool move = (op >> 12) is 1 or 2 or 3;
        bool store = move && (op & 0x38) == 0;
        bool load = move && (op & 0x1C0) == 0;
        bool arithmetic = (op >> 12) is 8 or 9 or 11 or 12 or 13 && (op >> 6 & 7) <= 2;
        bool lea = (op & 0xF1C0) == 0x41C0;
        int target = op >> 9 & 7;
        if (lea ? target == 7 : !store && !load && !arithmetic) return false;
        int mode = store ? op >> 6 & 7 : op >> 3 & 7;
        if (mode is not (2 or 5 or 6) || (store ? op >> 9 & 7 : op & 7) != temp ||
            use.Length != (mode == 2 ? 2 : 4)) return false;
        bool indexed = mode == 6;
        if (indexed)
        {
            // Keep the index register, width and scale. Exclude address
            // indexes (which may alias Am) and full extension words.
            int ext = use.ExtensionWord;
            if ((ext & 0x8100) != 0 || (_cpu == M68kCpuTarget.M68000 && (ext & 0x600) != 0))
                return false;
            offset += unchecked((sbyte)ext);
            if (offset is < sbyte.MinValue or > sbyte.MaxValue) return false;
        }
        else if (mode == 5) offset += unchecked((short)use.ExtensionWord);
        int length = !indexed && offset == 0 ? 2 : 4;
        if (offset is < short.MinValue or > short.MaxValue ||
            !CanFoldOperands(first, use) || !flow.TryGetFacts(use.Offset, out var facts) ||
            ((!lea || target != temp) && (facts.LiveAddressAfter & (1 << temp)) != 0)) return false;

        // A copy followed by an in-place adjustment and an access can
        // shrink even when the adjustment and access alone break even.
        int start = first.Offset, end = use.Offset + use.Length;
        if (address == temp && i > 0 && (code[i - 1].Opcode & 0xFFF8) == (0x2048 | temp << 9) &&
            (code[i - 1].Opcode & 7) != 7 && CanFoldOperands(code[i - 1], first) &&
            CanFoldAcrossUnreferencedIlLabels(code[i - 1].Offset, end))
        {
            start = code[i - 1].Offset;
            address = code[i - 1].Opcode & 7;
        }
        if (length >= end - start || (indexed && RisksLoopPadding(end, end - start - length))) return false;
        int newMode = indexed ? 6 : offset == 0 ? 2 : 5;
        int replacement = store ? (op & 0xF03F) | address << 9 | newMode << 6 :
            (op & 0xFFC0) | newMode << 3 | address;
        if (lea && !indexed && offset == 0) replacement = 0x2048 | target << 9 | address;
        MoveLabelsToOffset(start + 1, end, start);
        _buffer.WriteWord(start, replacement);
        if (indexed) _buffer.WriteWord(start + 2, (use.ExtensionWord & 0xFF00) | (offset & 255));
        else if (offset != 0) _buffer.WriteWord(start + 2, unchecked((ushort)offset));
        _buffer.RemoveBytes(start + length, end - start - length);
        return true;
    }

    // A word or byte write preserves the rest of Dn. Walk backwards
    // through copies and joins, requiring a proof on every incoming edge.
    private bool TryRemoveNormalization(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var test = code[i];
        int kind = test.Opcode & 0xFFF8;
        bool mask = kind == 0x0280 && test.Length == 6 && test.ExtensionLong is 255 or 65535;
        if ((!mask && kind is not (0x4880 or 0x48C0)) || !PlainOperand(test) ||
            !flow.TryGetFacts(test.Offset, out var facts)) return false;
        int budget = 32;
        int register = test.Opcode & 7;
        if (!Normalized(i, register)) return false;
        int end = test.Offset + test.Length;
        var needed = facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend;
        budget = 24;
        if (needed != 0 && !MatchingFlags(i))
        {
            // The value already fits. A full-width test recreates NZVC
            // exactly, including N for an unsigned byte with bit 7 set.
            if (!mask) return false;
            _buffer.WriteWord(test.Offset, 0x4A80 | register);
            _buffer.RemoveBytes(test.Offset + 2, test.Length - 2);
            return true;
        }
        MoveLabelsToOffset(test.Offset, end, end);
        _buffer.RemoveBytes(test.Offset, test.Length);
        return true;

        bool MatchingFlags(int at)
        {
            var incoming = flow.PredecessorsOf(at);
            if (at == 0 || incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier) return false;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                {
                    if ((op.Opcode & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
                }
                else if (op.Kind != M68kInstructionKind.Normal) return false;
                if ((prior.Effects.WritesConditions & needed) == 0)
                {
                    if ((prior.Effects.DefinesData & (1 << register)) != 0 || !MatchingFlags(p)) return false;
                    continue;
                }

                int word = op.Opcode;
                if ((word & 0xF100) == 0x7000 && (word >> 9 & 7) == register ||
                    word == test.Opcode && !mask) continue;
                // MOVE sets NZ and clears VC. Arithmetic can only supply
                // NZ here: unlike a logical mask, it may set carry/overflow.
                bool move = (word >> 12) is 1 or 2 or 3 && (word & 0x1C0) == 0;
                bool alu = (word >> 12) is 8 or 9 or 12 or 13 && (word >> 6 & 7) <= 2;
                if ((word >> 9 & 7) != register || !move && !alu ||
                    alu && (needed & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow)) != 0) return false;
                int size = move ? (word >> 12) switch { 1 => 0, 3 => 1, _ => 2 } : word >> 6 & 3;
                if (mask)
                {
                    if (size < (test.ExtensionLong == 255 ? 0 : 1) ||
                        size < 2 && (needed & M68kConditionCodeSet.Negative) != 0) return false;
                }
                else if (size != (kind == 0x4880 ? 1 : 2)) return false;
            }
            return true;
        }

        bool Normalized(int at, int reg)
        {
            var incoming = flow.PredecessorsOf(at);
            if (at == 0 || incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return false;
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return false;
                var op = code[p];
                if (!op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                    _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !flow.TryGetFacts(op.Offset, out var prior) || prior.Effects.IsBarrier) return false;
                int word = op.Opcode;
                if (op.Kind is M68kInstructionKind.ConditionalBranch or M68kInstructionKind.UnconditionalBranch)
                {
                    if ((word & 0xF000) != 0x6000 || !TryGetBranch(op.Offset, out _)) return false;
                }
                else if (op.Kind != M68kInstructionKind.Normal) return false;
                int source = reg;
                if ((prior.Effects.DefinesData & (1 << reg)) != 0)
                {
                    if (((word & 0xF100) == 0x7000 && (!mask || (word & 128) == 0)) ||
                        word == (0x4280 | reg)) continue;
                    if (!mask && (word == test.Opcode || word == (0x49C0 | reg))) continue;
                    if (mask && word == (0x0280 | reg) && (op.ExtensionLong & ~test.ExtensionLong) == 0)
                        continue;
                    if ((word & 0xF1F8) == (0x2000 | reg << 9)) source = word & 7; // MOVE.L Dm,Dn
                    else if (!mask || !PreservesUpperBits(word, reg, test.ExtensionLong)) return false;
                }
                if (!Normalized(p, source)) return false;
            }
            return true;
        }
    }

    private static bool PreservesUpperBits(int word, int reg, uint mask)
    {
        if ((word & 0xFFC0) == (0x1000 | reg << 9)) return true;
        if (mask == 65535 && (word & 0xFFC0) == (0x3000 | reg << 9)) return true;
        // Byte/word ADD, SUB, AND and OR into Dn, including wraparound.
        int maxSize = mask == 255 ? 0 : 1;
        return (word >> 12) is 8 or 9 or 12 or 13 && (word >> 9 & 7) == reg &&
            (word >> 6 & 7) <= maxSize;
    }

    // Load into the cleared register when the temporary only supplies
    // the low byte or word. The final MOVE still tests the same width.
    private bool TryRetargetNarrowRead(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        var load = code[i];
        var clear = code[i + 1];
        var copy = code[i + 2];
        int op = load.Opcode, temp = op >> 9 & 7, dest = clear.Opcode >> 9 & 7;
        int mode = op >> 3 & 7;
        if ((op & 0xF1C0) is not (0x1000 or 0x3000) || temp == dest ||
            !(mode is >= 2 and <= 5 && (op & 7) != 7 || mode == 7 && (op & 7) <= 1) ||
            load.Length is not (2 or 4 or 6) || clear.Opcode != (0x7000 | dest << 9) ||
            copy.Opcode != ((op & 0xF000) | dest << 9 | temp) ||
            !CanFoldOperands(load, clear) || !CanFoldOperands(clear, copy) ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, copy.Offset + 2) ||
            !flow.TryGetFacts(copy.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            RisksLoopPadding(copy.Offset + 2, 2)) return false;

        MoveLabelsToOffset(load.Offset + 2, copy.Offset + 2, load.Offset);
        for (int n = load.Length - 2; n > 0; n -= 2)
            _buffer.WriteWord(load.Offset + n + 2, _buffer.ReadWord(load.Offset + n));
        _buffer.WriteWord(load.Offset, clear.Opcode);
        _buffer.WriteWord(load.Offset + 2, (op & 0xF1FF) | dest << 9);
        _buffer.RemoveBytes(copy.Offset, 2);
        return true;
    }

    // Numeric absolute long operands can use a sign-extended word.
    // Symbolic addresses must keep their relocation and full width.
    private bool TryShortenAbsoluteOperand(M68kEmittedInstruction op)
    {
        if (op.Length != 6 || !IsSignedWord(op.ExtensionLong)) return false;
        int word = op.Opcode;
        // A single absolute extension may now be on a memory-source
        // arithmetic instruction. Only shorten a sign-extendible address,
        // never the operand itself or a literal operand with the same bits.
        // The modeled 020 MOVEA.W from absolute short costs one extra cycle.
        if (_cpu == M68kCpuTarget.M68020 && (word & 0xF1FF) == 0x3079) return false;
        bool load = (word & 0xF1FF) is 0x1039 or 0x2039 or 0x3039 or 0x2079 or 0x3079 ||
            (word & 0x013F) == 0x39 && (word & 0xC0) != 0xC0 && word >> 12 is 8 or 9 or 11 or 12 or 13;
        if (!load && (word & 0xFFF8) is not (0x13C0 or 0x23C0 or 0x33C0 or 0x23C8 or 0x33C8)) return false;
        int start = op.Offset, end = start + op.Length;
        if (!PlainOperand(op) || _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(start, end) || RisksLoopPadding(end, 2)) return false;
        _buffer.WriteWord(start, word & ~(load ? 1 : 0x200));
        _buffer.WriteWord(start + 2, (ushort)op.ExtensionLong);
        _buffer.RemoveBytes(start + 4, 2);
        return true;
    }

    // Eliminate a private constant base even for a displaced access.
    // MOVEA.W sign-extends before the displacement is added. Only the
    // resulting address decides whether absolute short is encodable.
    // The guard can leave the empty result in the return register.
    // For a zero guard, exchange the two loads so the zero also reaches
    // D0. Both registers hold the same value again after the copy.
    private bool TryKeepGuardResult(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 5 >= code.Count) return false;
        int n = i;
        bool seeded = (code[i].Opcode & 0xFF00) == 0x7000;
        if (seeded) n++;
        var load = code[n];
        if ((load.Opcode & 0xF1FE) != 0x2038 || (load.Opcode >> 9 & 7) == 0 ||
            !PlainOperand(load)) return false;
        int temp = load.Opcode >> 9 & 7;
        var guard = code[n + 1];
        if (guard.Kind != M68kInstructionKind.ConditionalBranch ||
            guard.TargetOffset is not int at || at <= guard.Offset + guard.Length ||
            !TryGetBranch(guard.Offset, out var jump) || !IsPrivateControlFlowLabel(jump.Target) ||
            seeded && !CanFoldOperands(code[i], load) || load.Offset + load.Length != guard.Offset ||
            HasInternalLabel(guard) || HasAddressFixup(guard) || _assembler.TryGetInstructionEffects(guard.Offset, out _) ||
            flow.PredecessorsOf(n + 1) is not [var prior] || prior != n ||
            !HasOnlyLocalEntries(guard, code, [n])) return false;
        int cold = InstructionIndexAtOrAfter(code, at);
        if (cold < n + 4 || cold + 1 >= code.Count || code[cold].Offset != at ||
            code[cold].Opcode != (seeded ? code[i].Opcode : 0x7000) ||
            code[cold + 1].Opcode != 0x4E75 || code[cold - 1].Opcode != 0x4E75 ||
            code[cold + 1].Offset != at + 2 || !PlainOperand(code[cold]) ||
            !flow.TryGetFacts(at, out var facts) ||
            (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            flow.PredecessorsOf(cold) is not [var from] || from != n + 1 ||
            !HasOnlyLocalEntries(code[cold], code, [from]) ||
            _assembler.HasRequestedAlignmentInRange(code[i].Offset + 1, at + 2) ||
            _assembler.HasReturnAddressInRange(code[i].Offset + 1, at + 2) ||
            RisksLoopPadding(at + 2, 2)) return false;
        if (!seeded)
        {
            var copy = code[n + 2];
            if ((guard.Opcode & 0xFF00) != 0x6700 || copy.Opcode != (0x2000 | temp) ||
                copy.Offset != guard.Offset + guard.Length || !PlainOperand(copy) ||
                (facts.LiveDataAfter & (1 << temp)) != 0 ||
                flow.PredecessorsOf(n + 2) is not [var pred] || pred != n + 1 ||
                !HasOnlyLocalEntries(copy, code, [pred])) return false;
            _buffer.WriteWord(load.Offset, load.Opcode & ~0x0E00);
            _buffer.WriteWord(copy.Offset, 0x2000 | temp << 9);
        }
        _buffer.RemoveBytes(at, 2);
        return true;
    }

    // Load the address directly into the register that consumes it.
    // The intervening instructions may compute arguments or read inputs,
    // but neither address register can be live through them.
    private bool TryCoalesceAddressBase(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var address = code[i];
        if ((address.Opcode & 0xF1F8) is not (0x2048 or 0x41D0 or 0x41E8) || !PlainOperand(address)) return false;
        int temp = address.Opcode >> 9 & 7;
        if (temp == 7) return false;
        int touched = 0;
        for (int j = i + 1; j < code.Count && j <= i + 6; j++)
        {
            var op = code[j];
            if (code[j - 1].Offset + code[j - 1].Length != op.Offset ||
                !PlainOperand(op) || !flow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier) return false;
            if ((op.Opcode & 0xF1FF) == (0x2048 | temp))
            {
                int dest = op.Opcode >> 9 & 7;
                int end = op.Offset + 2;
                if (dest == 7 || dest == temp || (touched & (1 << dest)) != 0 ||
                    (facts.LiveAddressAfter & (1 << temp)) != 0 || RisksLoopPadding(end, 2) ||
                    _assembler.HasRequestedAlignmentInRange(address.Offset + 1, end) ||
                    _assembler.HasReturnAddressInRange(address.Offset + 1, end) ||
                    HasNamedEntry(address.Offset, end) ||
                    !CanReassignLoad(code, i, j, flow, latch: -1)) return false;
                _buffer.WriteWord(address.Offset, (address.Opcode & ~0x0E00) | dest << 9);
                _buffer.RemoveBytes(op.Offset, 2);
                return true;
            }
            touched |= facts.Effects.UsesAddress | facts.Effects.DefinesAddress;
            if ((touched & (1 << temp)) != 0) return false;
        }
        return false;
    }

    // A numeric absolute source and a simple destination fit one MOVE.
    // The two accesses occur in the same order and write identical NZVC.
    private bool TryFoldFixedCopy(M68kEmittedInstruction load, M68kEmittedInstruction store,
        M68kInstructionDataflow flow)
    {
        int register = load.Opcode >> 9 & 7;
        if (load.Opcode >> 12 is not (1 or 2 or 3) || (load.Opcode & 0x1FE) != 0x38 ||
            (store.Opcode & 0xF03F) != ((load.Opcode & 0xF000) | register) ||
            (store.Opcode >> 6 & 7) is not (2 or 5) ||
            !flow.TryGetFacts(store.Offset, out var facts) || (facts.LiveDataAfter & (1 << register)) != 0)
            return false;
        int end = store.Offset + store.Length;
        if (RisksLoopPadding(end, 2) || _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
            !CanFoldOperands(load, store)) return false;
        MoveLabelsToOffset(store.Offset, end, load.Offset);
        _buffer.WriteWord(load.Offset, (store.Opcode & 0xFFC0) | (load.Opcode & 63));
        _buffer.RemoveBytes(store.Offset, 2);
        return true;
    }

    // The address and the adjustment are both numeric. Fold them in
    // 32 bits first, then choose MOVEA.W only for a sign-extended word.
    // The regular fixed-operand pass can drop the base when it dies.
    private bool TryCombineAddressLiteral(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int last, int displacement, int reg, M68kInstructionDataflow flow)
    {
        var address = code[first];
        if (reg == 7 || (address.Opcode & 0xF1FF) is not (0x307C or 0x207C) ||
            (address.Opcode >> 9 & 7) != reg || !PlainOperand(address)) return false;
        for (int n = first + 1; n <= last; n++)
            if (!PlainOperand(code[n]) || code[n - 1].Offset + code[n - 1].Length != code[n].Offset)
                return false;
        uint value = address.Length == 4 ? unchecked((uint)(short)address.ExtensionWord) : address.ExtensionLong;
        value = unchecked(value + (uint)displacement);
        bool narrow = IsSignedWord(value);
        int start = address.Offset, end = code[last].Offset + code[last].Length;
        int saved = end - start - (narrow ? 4 : 6);
        if (saved <= 0 || RisksLoopPadding(end, saved) || HasNamedEntry(start, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !CanReassignLoad(code, first, last, flow, latch: -1)) return false;
        MoveLabelsToOffset(code[first + 1].Offset, end, start);
        _buffer.WriteWord(start, (narrow ? 0x307C : 0x207C) | reg << 9);
        if (!narrow) _buffer.WriteWord(start + 2, (int)(value >> 16));
        _buffer.WriteWord(start + (narrow ? 2 : 4), (ushort)value);
        _buffer.RemoveBytes(end - saved, saved);
        return true;
    }

    private bool TryCombineAddressAdjustment(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if ((code[i].Opcode & 0xF1FF) is not (0x307C or 0x207C)) return false;
        return TryGetAddressAdjustment(code[i + 1], out var adjustment) &&
            TryCombineAddressLiteral(code, i, i + 1, adjustment.Displacement, adjustment.Register, flow);
    }

    private bool TrySelectFixedAccess(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, out (int Use, int Opcode, uint Value, int Saved) plan)
    {
        plan = default;
        if (i + 1 >= code.Count) return false;
        var address = code[i];
        if ((address.Opcode & 0xF1FF) is not (0x307C or 0x207C)) return false;
        int temp = address.Opcode >> 9 & 7;
        var next = code[i + 1];
        bool literal = (next.Opcode & 0xF100) == 0x7000;
        int use = i + (literal ? 2 : 1);
        if (use >= code.Count) return false;
        var access = code[use];
        int op = access.Opcode, dest = op >> 9 & 7;
        bool disp = access.Length == 4;
        if (temp == 7 || access.Length is not (2 or 4) ||
            address.Length != ((address.Opcode & 0x1000) != 0 ? 4 : 6)) return false;

        bool source = (op & 0x38) == 0 || (op & 0x38) == 8 && (op >> 12) != 1 && (op & 7) != temp;
        bool store = (op >> 12) is 1 or 2 or 3 && source && dest == temp && (op >> 6 & 7) == (disp ? 5 : 2);
        // A MOVEQ supplying the store can stay in front of it. MOVEA
        // does not change flags and the literal has no address input.
        if (literal && (!store || (op & 63) != (next.Opcode >> 9 & 7) ||
            !PlainOperand(next) || next.Length != 2 || next.Offset + 2 != access.Offset)) return false;
        if (!store)
        {
            if ((op & 63) != ((disp ? 0x28 : 0x10) | temp)) return false;
            bool arithmetic = (op & 0x1C0) <= 0x80 && (op >> 12) is 8 or 9 or 11 or 12 or 13;
            bool movea = (op & 0xF1C0) is 0x2040 or 0x3040 && dest != 7;
            if (!arithmetic && !movea && DataMoveWidth(op) == 0) return false;
        }

        uint value = address.Length == 4 ? unchecked((uint)(short)address.ExtensionWord) : address.ExtensionLong;
        if (disp) value = unchecked(value + (uint)(short)access.ExtensionWord);
        bool narrow = IsSignedWord(value);
        int start = address.Offset, end = access.Offset + access.Length;
        int saved = address.Length + access.Length - (narrow ? 4 : 6);
        if (saved <= 0 || !PlainOperand(address) || !PlainOperand(access) ||
            address.Offset + address.Length != next.Offset || HasNamedEntry(start, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !CanReassignLoad(code, i, use, flow, latch: -1) ||
            !flow.TryGetFacts(access.Offset, out var output) ||
            (output.LiveAddressAfter & ~output.Effects.DefinesAddress & (1 << temp)) != 0)
            return false;

        int word = store ? (op & 0xF00F) | (narrow ? 0x01C0 : 0x03C0)
                         : (op & 0xFFC0) | (narrow ? 0x38 : 0x39);
        plan = (use, word, value, saved);
        return true;
    }

    private bool TryFoldFixedAccess(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int precedingBytes = 0)
    {
        if (!TrySelectFixedAccess(code, i, flow, out var plan)) return false;
        var (use, word, value, saved) = plan;
        var next = code[i + 1];
        var access = code[use];
        int start = code[i].Offset, end = access.Offset + access.Length;

        // A two-byte saving before an aligned 68020 loop can add
        // a padding word. Fold two adjacent accesses together when
        // their combined saving keeps the alignment unchanged.
        if (RisksLoopPadding(end, precedingBytes + saved) &&
            (precedingBytes != 0 || use + 2 >= code.Count || end != code[use + 1].Offset ||
             _assembler.HasRequestedAlignmentInRange(end, end + 1) ||
             !TryFoldFixedAccess(code, use + 1, flow, saved))) return false;

        // Only the effective address changes. Keep the access width,
        // instruction order, destination register and condition codes.
        if (use != i + 1)
        {
            MoveLabelsToOffset(next.Offset, access.Offset, start);
            _buffer.WriteWord(start, next.Opcode);
            start += 2;
        }
        MoveLabelsToOffset(access.Offset, end, start);
        _buffer.WriteWord(start, word);
        if (!IsSignedWord(value)) _buffer.WriteWord(start + 2, (int)(value >> 16));
        _buffer.WriteWord(start + (IsSignedWord(value) ? 2 : 4), (ushort)value);
        _buffer.RemoveBytes(end - saved, saved);
        return true;
    }

    // Load the count after the independent accumulator seed. MOVE.L
    // produces the same NZVC as TST.L, and neither instruction writes X.
    // A late copy of a dead length can likewise be assigned at
    // the load when it does not overwrite the accumulator.
    private bool TryReuseGuardLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if ((load.Opcode & 0xF1FE) != 0x2038 || i + 2 >= code.Count) return false;
        int target = load.Opcode >> 9 & 7;
        var seed = code[i + 1];
        var test = code[i + 2];
        int end = test.Offset + 2;
        int result = target;
        if (test.Opcode != (0x4A80 | target))
        {
            result = test.Opcode >> 9 & 7;
            if (test.Opcode != (0x2000 | result << 9 | target) || (seed.Opcode >> 9 & 7) == result ||
                !flow.TryGetFacts(test.Offset, out var output) || (output.LiveDataAfter & (1 << target)) != 0)
                return false;
        }
        // In the compact one-based countdown the short guard and
        // removal of the copy allow a four-byte aligned body. Any
        // remaining padding precedes the target of the back edge.
        bool guardedLoop = result != target && i + 7 < code.Count && load.Length == 4 &&
            (load.Offset & 3) == 0 && (code[i + 4].Opcode & 0xF1FF) == (0xD080 | result) &&
            (code[i + 3].Opcode & 0xFF00) == 0x6700 && code[i + 3].TargetOffset == code[i + 7].Offset &&
            code[i + 5].Opcode == (0x5380 | result) &&
            (code[i + 6].Opcode & 0xFF00) == 0x6600 && code[i + 6].TargetOffset == code[i + 4].Offset &&
            _assembler.HasRequestedAlignmentInRange(code[i + 4].Offset, code[i + 4].Offset + 1);
        if ((seed.Opcode & 0xF100) != 0x7000 || (seed.Opcode >> 9 & 7) == target ||
            !guardedLoop && RisksLoopPadding(end, 2) ||
            !PlainOperand(load) || !PlainOperand(seed) || !PlainOperand(test) ||
            load.Offset + load.Length != seed.Offset || seed.Offset + 2 != test.Offset ||
            _assembler.HasReturnAddressInRange(load.Offset + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
            HasNamedEntry(load.Offset, end) || !CanReassignLoad(code, i, i + 2, flow, latch: -1))
            return false;
        int start = load.Offset;
        MoveLabelsToOffset(seed.Offset, end, start);
        _buffer.WriteWord(start, seed.Opcode);
        _buffer.WriteWord(start + 2, (load.Opcode & 0xF1FF) | result << 9);
        _buffer.WriteWord(start + 4, load.ExtensionWord);
        if (load.Length == 6) _buffer.WriteWord(start + 6, load.LastExtensionWord);
        _buffer.RemoveBytes(test.Offset, 2);
        return true;
    }

    // A branch around a call may leave an extra argument transfer
    // on the nonempty path. Retarget the original load only when the
    // branch target observes neither the old nor the new register.
    private bool TryAssignGuardedLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        if ((load.Opcode & 0xF1FE) != 0x2038 || !PlainOperand(load)) return false;
        int temp = load.Opcode >> 9 & 7, touched = 0, target = -1;
        for (int j = i + 1; j <= i + 7 && j < code.Count; j++)
        {
            var op = code[j];
            if (code[j - 1].Offset + code[j - 1].Length != op.Offset ||
                !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (op.Kind == M68kInstructionKind.ConditionalBranch)
            {
                if (target >= 0 || op.TargetOffset is not int exit || exit <= op.Offset + op.Length ||
                    HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    !TryGetBranch(op.Offset, out _) || !flow.TryGetFacts(exit, out var taken)) return false;
                touched |= taken.LiveDataBefore;
                target = exit;
            }
            else if (!PlainOperand(op) || facts.Effects.IsBarrier) return false;
            else if (target >= 0 && (op.Opcode & 0xF1FF) == (0x2000 | temp))
            {
                int dest = op.Opcode >> 9 & 7;
                int end = op.Offset + 2;
                if (dest == temp || (touched & (1 << dest)) != 0 || target <= end ||
                    (facts.LiveDataAfter & (1 << temp)) != 0 ||
                    (facts.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
                    RisksLoopPadding(end, 2) || HasNamedEntry(load.Offset, end) ||
                    _assembler.HasRequestedAlignmentInRange(load.Offset + 1, end) ||
                    _assembler.HasReturnAddressInRange(load.Offset + 1, end) ||
                    !CanReassignLoad(code, i, j, flow, latch: -1)) return false;
                _buffer.WriteWord(load.Offset, (load.Opcode & ~0x0E00) | dest << 9);
                _buffer.RemoveBytes(op.Offset, 2);
                return true;
            }
            touched |= facts.Effects.UsesData | facts.Effects.DefinesData;
            if ((touched & (1 << temp)) != 0) return false;
        }
        return false;
    }

    // In a commutative combination the first load can go into the
    // result and the second can be the source of the operation. Preserve
    // both reads, in order, even when they refer to the same address.
    private bool TryFoldFixedPair(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var second = code[i + 1];
        if (i + 2 >= code.Count || (first.Opcode & 0xF1FE) != 0x2038 ||
            (second.Opcode & 0xF1FE) != 0x2038) return false;
        var combine = code[i + 2];
        int temp = first.Opcode >> 9 & 7, result = second.Opcode >> 9 & 7;
        int op = combine.Opcode;
        int start = first.Offset, end = combine.Offset + 2;
        if (temp == result || (op & 0xF1F8) is not (0xD080 or 0x8080 or 0xC080) ||
            (op & 7) != temp || (op >> 9 & 7) != result || combine.Length != 2 ||
            !CanFoldOperands(first, second) || !CanFoldOperands(second, combine) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !flow.TryGetFacts(combine.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            RisksLoopPadding(end, 2)) return false;
        _buffer.WriteWord(start, (first.Opcode & 0xF1FF) | result << 9);
        _buffer.WriteWord(second.Offset, (op & 0xFFC0) | (second.Opcode & 63));
        MoveLabelsToOffset(combine.Offset, end, end);
        _buffer.RemoveBytes(combine.Offset, 2);
        return true;
    }

    // Store a long split into the high and low words of a newly
    // allocated frame slot. A7 is word aligned, and this sequence
    // has not yet exposed its address. Never widen a guest store.
    private bool TryPackFrameWords(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (code[i].Opcode != 0x598F || i + 7 >= code.Count) return false;
        int n = i + 1;
        var load = code[n];
        bool read = (load.Opcode & 0xF1FE) == 0x2038;
        if (read) n++;
        if (n + 5 >= code.Count) return false;
        var address = code[n];
        int pointer = address.Opcode >> 9 & 7;
        int input = code[n + 1].Opcode & 7, temp = code[n + 1].Opcode >> 9 & 7;
        var store = code[n + 5];
        int end = store.Offset + store.Length;
        if ((address.Opcode & 0xF1FF) != 0x41D7 || pointer == 7 ||
            (code[n + 1].Opcode & 0xF1F8) != 0x2000 || input == temp ||
            read && (load.Opcode >> 9 & 7) != input ||
            code[n + 2].Opcode != (0x4840 | temp) ||
            code[n + 3].Opcode != (0x3080 | pointer << 9 | temp) ||
            code[n + 4].Opcode != (0x3000 | temp << 9 | input) ||
            store.Opcode != (0x3F40 | temp) || store.ExtensionWord != 2 ||
            !flow.TryGetFacts(store.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0 ||
            (output.LiveConditionsAfter & (M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero)) != 0)
            return false;
        int start = code[i].Offset;
        bool push = read && (output.LiveDataAfter & (1 << input)) == 0;
        int size = push ? load.Length + 2 : address.Offset - start + 4;
        if (RisksLoopPadding(end, end - start - size) || HasNamedEntry(start, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !CanReassignLoad(code, i, n + 5, flow, latch: -1)) return false;
        for (int j = i; j <= n + 5; j++)
            if (!PlainOperand(code[j]) ||
                j != i && code[j - 1].Offset + code[j - 1].Length != code[j].Offset) return false;
        MoveLabelsToOffset(start + 2, end, start);
        if (push)
        {
            _buffer.WriteWord(start, 0x2F00 | (load.Opcode & 63));
            _buffer.WriteWord(start + 2, load.ExtensionWord);
            if (load.Length == 6) _buffer.WriteWord(start + 4, load.LastExtensionWord);
            _buffer.WriteWord(start + load.Length, address.Opcode);
        }
        else _buffer.WriteWord(address.Offset + 2, 0x2E80 | input);
        _buffer.RemoveBytes(start + size, end - start - size);
        return true;
    }

    private bool TryFoldShortAddressLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool beforeLoops = false)
    {
        var address = code[i];
        var read = code[i + 1];
        // Preserve the established patterns for loop recognition, then
        // consider all CPU models and all three widths after selection.
        if (beforeLoops && _cpu != M68kCpuTarget.M68000 &&
            (address.Length != 6 || (read.Opcode & 0xF1F8) != 0x2010)) return false;
        if (beforeLoops && (read.Opcode & 0xF1F8) is not (0x2010 or 0x2050)) return false;
        if (!CanFoldShortAddressLoad(code, i, flow, afterLoops: !beforeLoops) || RisksLoopPadding(read.Offset + 2, address.Length - 2))
            return false;
        ApplyShortAddressLoad(address, read);
        return true;
    }

    private bool CanFoldShortAddressLoad(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, bool afterLoops = false)
    {
        var address = code[i];
        var read = code[i + 1];
        int temp = address.Opcode >> 9 & 7;
        if (temp == 7 || read.Length != 2 || (read.Opcode & 63) != (0x10 | temp) ||
            !((address.Opcode & 0xF1FF) == 0x307C && address.Length == 4 ||
              (address.Opcode & 0xF1FF) == 0x207C && address.Length == 6 && IsSignedWord(address.ExtensionLong)))
            return false;
        bool movea = (read.Opcode & 0xF1F8) is 0x2050 or 0x3050;
        if (movea ? (read.Opcode >> 9 & 7) == 7 : DataMoveWidth(read.Opcode) == 0) return false;
        // An eliminated loop can leave private block labels on the read.
        // Query actual incoming edges and keep both operands free of fixups.
        return !HasAddressFixup(address) && CanForwardLoadedRegister(code, i, flow) &&
            flow.TryGetFacts(read.Offset, out var facts) &&
            ((facts.LiveAddressAfter & ~facts.Effects.DefinesAddress & (1 << temp)) == 0 ||
             afterLoops && AddressClearedBeforeUse(code, i + 1, flow, temp));
    }

    private int ShortAddressPartner(IReadOnlyList<M68kEmittedInstruction> code, int start, int end,
        M68kInstructionDataflow flow)
    {
        for (int p = start; p + 1 < end; p++)
            if (code[p].Length == 4 && CanFoldShortAddressLoad(code, p, flow))
                return p;
        return -1;
    }

    private void ApplyShortAddressLoad(M68kEmittedInstruction address, M68kEmittedInstruction read)
    {
        // Absolute short and MOVEA.W sign-extend the same 16 bits. Retain
        // the memory width and destination, including a self-overwriting base.
        MoveLabelsToOffset(read.Offset, read.Offset + read.Length, address.Offset);
        _buffer.WriteWord(address.Offset, (read.Opcode & 0xFFC0) | 0x38);
        _buffer.WriteWord(address.Offset + 2, address.Length == 4 ? address.ExtensionWord : (ushort)address.ExtensionLong);
        _buffer.RemoveBytes(address.Offset + 4, address.Length + read.Length - 4);
    }

    // Constant materialization may straddle an IL marker. Preserve the
    // register form for loop recognition, then fold a final use even
    // when the consumer reads only the low byte or word.
    private bool TryFoldLiteralOperand(M68kEmittedInstruction load, M68kEmittedInstruction use,
        M68kInstructionDataflow flow)
    {
        int temp = load.Opcode >> 9 & 7;
        if ((load.Opcode & 0xF1FF) != 0x203C || load.Length != 6 || use.Length != 2 ||
            unchecked((int)load.ExtensionLong) is >= sbyte.MinValue and <= sbyte.MaxValue ||
            !TryGetImmediateDataOperation(use.Opcode, temp, out ushort opcode, out int width, afterLoops: true) ||
            !flow.TryGetFacts(use.Offset, out var output) || (output.LiveDataAfter & (1 << temp)) != 0 ||
            !CanFoldOperands(load, use) || RisksLoopPadding(use.Offset + 2, width == 4 ? 2 : 4))
            return false;

        MoveLabelsToOffset(load.Offset + 2, use.Offset + 2, load.Offset);
        _buffer.WriteWord(load.Offset, opcode);
        if (width < 4)
            _buffer.WriteWord(load.Offset + 2, (int)(load.ExtensionLong & (width == 1 ? 255u : 65535u)));
        int end = load.Offset + (width == 4 ? 6 : 4);
        _buffer.RemoveBytes(end, use.Offset + 2 - end);
        return true;
    }

    // Two adjacent values written at a memory-held offset. The first
    // write may alias the offset itself, so keep both reads and both
    // writes in order. Only redirect the staging registers and fold
    // the second displacement into its brief index extension.
    private bool TryFoldPairedIndexedStores(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 7 >= code.Count) return false;
        int hold = code[i].Opcode, copy = code[i + 1].Opcode;
        int temp = hold >> 9 & 7, second = hold & 7, first = copy & 7;
        if ((hold & 0xF1F8) != 0x2000 || (copy & 0xFFF8) != (0x2000 | second << 9) ||
            !RunBody.Distinct(temp, first, second)) return false;

        int next = i + 2, baseCopy = code[next].Opcode;
        bool expanded = (baseCopy & 0xF1F8) == 0x2008; // MOVE.L An,Dn
        int address = baseCopy & 7, saved = baseCopy >> 9 & 7;
        int data = 1 << first | 1 << second | 1 << temp;
        if (expanded)
        {
            if (i + 12 >= code.Count || (data & (1 << saved)) != 0) return false;
            data |= 1 << saved;
            next++;
        }
        int read = code[next++].Opcode, cursor = read & 7;
        if ((read & 0xFFF8) != (0x2010 | first << 9) || cursor == 7) return false;
        if (expanded)
        {
            if (code[next++].Opcode != (0x2040 | address << 9 | saved) ||
                code[next++].Opcode != (0xD1C0 | address << 9 | first)) return false;
        }
        var write = code[next++];
        int size = write.Opcode & 0xF000;
        address = write.Opcode >> 9 & 7;
        if (address == cursor || address == 7 || size is not (0x1000 or 0x2000 or 0x3000) ||
            (write.Opcode & 0x1FF) != ((expanded ? 0x80 : 0x180) | second) ||
            (expanded ? address != (baseCopy & 7) :
                write.Length != 4 || write.ExtensionWord != (first << 12 | 0x800))) return false;

        int index = expanded ? second : first;
        if (code[next++].Opcode != (0x2010 | index << 9 | cursor)) return false;
        int step = code[next++].Opcode;
        if ((step & 0xF0FF) != (0x5080 | index)) return false;
        int bias = (step >> 9 & 7) is 0 ? 8 : step >> 9 & 7;
        if ((step & 0x100) != 0) bias = -bias;
        if (expanded && (code[next++].Opcode != (0x2040 | address << 9 | saved) ||
            code[next++].Opcode != (0x2000 | first << 9 | second))) return false;
        // A previous copy fold may already have selected the saved
        // value as the source of the final store.
        int source = temp;
        if (code[next].Opcode == (size | second << 9 | temp))
        {
            source = second;
            next++;
        }
        if (next + 1 >= code.Count || code[next++].Opcode != (0xD1C0 | address << 9 | first) ||
            code[next].Opcode != (size | 0x80 | address << 9 | source) ||
            !flow.TryGetFacts(code[next].Offset, out var output) || (output.LiveDataAfter & data) != 0 ||
            (output.LiveAddressAfter & (1 << address)) != 0 ||
            (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
            !CanRewriteRegisterWindow(code, i, next, flow)) return false;

        int at = code[i].Offset, end = code[next].Offset + 2;
        if (RisksLoopPadding(end, end - at - 12)) return false;
        int store = size | address << 9 | 0x180;
        _buffer.WriteWord(at, 0x2010 | temp << 9 | cursor);
        _buffer.WriteWord(at + 2, store | first);
        _buffer.WriteWord(at + 4, temp << 12 | 0x800);
        _buffer.WriteWord(at + 6, read);
        _buffer.WriteWord(at + 8, store | second);
        _buffer.WriteWord(at + 10, first << 12 | 0x800 | (bias & 255));
        MoveLabelsToOffset(at + 2, end, end);
        _buffer.RemoveBytes(at + 12, end - at - 12);
        return true;
    }

    private bool PlainOperand(M68kEmittedInstruction op) =>
        op.IsDecoded && op.Kind == M68kInstructionKind.Normal && !HasAddressFixup(op) &&
        !HasInternalLabel(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _);

    private bool CanFoldOperands(M68kEmittedInstruction first, M68kEmittedInstruction use)
    {
        int end = use.Offset + use.Length;
        return first.Offset + first.Length == use.Offset && PlainOperand(first) && PlainOperand(use) &&
            !_assembler.HasReturnAddressInRange(first.Offset + 1, end) &&
            CanFoldAcrossUnreferencedIlLabels(first.Offset, end);
    }
}
