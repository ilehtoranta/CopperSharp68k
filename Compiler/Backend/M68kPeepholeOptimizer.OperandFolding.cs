/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Run after loop recognition, keeping each memory access at its original width.
    private bool TryFoldAllocatedOperands(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var use = code[i + 1];
            if (TryFoldShiftedBitChoice(code, i, flow) ||
                TryReverseIndexReduction(code, i, flow) ||
                TryFoldRepeatedUpdate(code, i, flow) ||
                TryFoldOneBasedReduction(code, i, flow) ||
                TryFoldRotatedReduction(code, i, flow) ||
                TryFoldLimitedCount(code, i, flow) ||
                TryFoldTailCountdown(code, i, flow) ||
                TryUseRemainingLength(code, i, flow) ||
                TryFoldGuardedArgument(code, i, flow) ||
                TryPruneLeafSaves(code, i, flow) ||
                TryFoldCappedReduction(code, i, flow) ||
                TryFoldFinalStride(code, i, flow) ||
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
                TryShareGuardedStep(code, i, flow) ||
                TryFuseGuardedSubtract(code, i, flow) ||
                TryTestBoundary(code, i, flow) ||
                TryFoldSignBit(code, i, flow) ||
                TryHoistBranchOperation(code, i, flow) ||
                TryFoldBranchFallthrough(code, i) ||
                TryMergeBranchSuffix(code, i) ||
                TryFoldReturnOperand(code, i, flow) ||
                TryReassignCommutativeDestination(code, i, flow) ||
                TryPropagateUnaryOperand(code, i, flow) ||
                TryCancelRegisterArithmetic(code, i, flow) ||
                TryFoldScaledDisplacement(code, i, flow) ||
                TryFoldModularImmediate(code, i, flow) ||
                TryFoldImmediateChain(code, i, flow) ||
                TryFoldRegisterConstants(code, i, flow) ||
                TryRemoveOverwrittenPart(code, i, flow) ||
                // The shared-sample recognizer needs the original EXT.L.
                (first.Opcode & 0xFFF8) == 0x48C0 &&
                    TryFoldSignedAddressOperand(code, i, flow, afterLoops: true) ||
                TryFoldLongShift(code, i, flow) ||
                TryDiscardUnusedUpperBits(code, i, flow) ||
                TryUseShiftCountRegister(code, i, flow) ||
                TryFoldAddressSource(code, i, flow) ||
                TryShareEffectiveAddress(code, i, flow) ||
                TryReuseLoopCursor(code, i, flow) ||
                TryFoldSeparatedAddressCopy(code, i, flow) ||
                TryFoldShortAddressLoad(code, i, flow) ||
                TryRetargetNarrowRead(code, i, flow) ||
                TryShortenAbsoluteMove(first) ||
                TryFoldFixedAccess(code, i, flow) ||
                TryFoldFixedPair(code, i, flow) ||
                TryFoldScannedDistance(code, i, flow) ||
                TrySkipLoopSeed(code, i, flow) ||
                TryShareWordCounterLoad(code, i, flow) ||
                TryRetargetNarrowCopy(code, i, flow) ||
                TryFoldMaskedArithmetic(code, i, flow) ||
                TryStartNarrowArithmetic(code, i, flow) ||
                TryFoldNeutralOperand(code, i, flow) ||
                TryDropCarriedIdentity(code, i, flow) ||
                TryDiscardRegisterSeed(code, i, flow) ||
                TryFoldLongOperand(code, i, flow) ||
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
                TryAssignAddressAccumulator(code, i, flow) ||
                TryAssignSeedRegisters(code, i, flow) ||
                TryRetargetCalculation(code, i, flow) ||
                TryCoalesceLastUse(code, i, flow) ||
                TryAssignReturnRegister(code, i, flow) ||
                TryDeriveRegisterConstant(code, i, flow) ||
                TryReuseRegisterValue(code, i, flow) ||
                TryUseReleasedLiteral(first, flow) ||
                TryBuildShortLiteral(first, flow) ||
                TryNarrowCommonPrefix(code, i, flow) ||
                TryReuseEffectiveAddress(code, i, flow) ||
                TryFoldBaseDisplacement(code, i, flow) ||
                // Normalization can reuse matching flags without a TST.
                TryRemoveNormalization(code, i, flow) ||
                TryRemoveKnownExtension(code, i, flow) ||
                TryCancelKnownShifts(code, i, flow) ||
                TryFoldKnownMask(code, i, flow)) return true;
            int temp = first.Opcode >> 9 & 7;
            int mode = first.Opcode >> 3 & 7;
            int size = (first.Opcode >> 12) switch { 1 => 0, 3 => 1, 2 => 2, _ => -1 };
            if (size < 0 || (first.Opcode & 0x01C0) != 0 || mode is < 2 or > 5 ||
                (first.Opcode & 7) == 7 || first.Length != (mode == 5 ? 4 : 2) ||
                !PlainOperand(first)) continue;

            if (TryReverseMemoryComparison(code, i, flow, temp, size) ||
                TryFoldMemoryPredicate(code, i, flow, temp, size)) return true;

            // Keep the memory read and its address update at the load.
            // Move only the register operation, across a short unique path.
            int touched = 0, prior = i;
            var written = M68kConditionCodeSet.None;
            for (int step = 0; step < 4; step++)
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
            if (TryRemoveUpperInitialization(code, i, flow)) return true;
        if (_cpu == M68kCpuTarget.M68000)
            for (int i = 0; i + 1 < code.Count; i++)
                if (TryNarrowDeadCalculation(code, i, flow)) return true;
        if (_cpu == M68kCpuTarget.M68020)
            for (int i = 0; i + 2 < code.Count; i++)
                if (TryFoldAlignedLoopRead(code, i, flow)) return true;
        return false;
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

    private bool ConsumesLoopPadding(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int previous, M68kInstructionDataflow flow)
    {
        for (int n = first; n < code.Count && n <= first + 18; n++)
        {
            var op = code[n];
            if (op.Offset != previous) return false;
            if (_assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 1))
            {
                if ((op.Offset & 2) == 0 && !_assembler.HasAlignmentPaddingAt(op.Offset)) return false;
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
        M68kInstructionDataflow flow, int address, bool indexed)
    {
        int ext = code[i].ExtensionWord, budget = 24;
        Span<AddressTerm> terms = stackalloc AddressTerm[8];
        for (int r = 0; r < 7; r++) terms[r] = new(r, 0, false);
        terms[7] = new(address, indexed ? unchecked((sbyte)ext) : unchecked((short)ext), indexed);
        return Before(i, terms);

        int Before(int at, ReadOnlySpan<AddressTerm> state)
        {
            if (at == 0 || budget <= 0) return 0;
            var incoming = flow.PredecessorsOf(at);
            if (incoming.Count == 0 || !HasOnlyLocalEntries(code[at], code, incoming)) return 0;
            int common = 127;
            Span<AddressTerm> prior = stackalloc AddressTerm[8];
            foreach (int p in incoming)
            {
                if (--budget < 0 || p >= at) return 0;
                var op = code[p];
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
                    if (prior[r] == prior[7]) matches |= 1 << r;
                common &= matches != 0 ? matches : Before(p, prior);
                if (common == 0) return 0;
            }
            return common;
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
        if ((w & 0xF1FF) is 0xD0FC or 0x90FC)
            return new(dest, (w & 0xF000) == 0xD000 ? displacement : -displacement, false);
        if ((w & 0xF0F8) is 0x5088 or 0x5048)
        {
            int amount = dest == 0 ? 8 : dest;
            dest = src;
            return new(dest, (w & 256) == 0 ? amount : -amount, false);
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
            return holders != 0 && UseHolder(System.Numerics.BitOperations.TrailingZeroCount((uint)holders));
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
    private bool TryShortenAbsoluteMove(M68kEmittedInstruction op)
    {
        if (op.Length != 6 || !IsSignedWord(op.ExtensionLong)) return false;
        int word = op.Opcode;
        bool load = (word & 0xF1FF) is 0x1039 or 0x3039;
        if (!load && (word & 0xFFF8) is not (0x13C0 or 0x33C0)) return false;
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
    private bool TryFoldFixedAccess(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var address = code[i];
        if ((address.Opcode & 0xF1FF) is not (0x307C or 0x207C)) return false;
        int temp = address.Opcode >> 9 & 7;
        var access = code[i + 1];
        int op = access.Opcode, dest = op >> 9 & 7;
        bool disp = access.Length == 4;
        if (temp == 7 || access.Length is not (2 or 4) ||
            address.Length != ((address.Opcode & 0x1000) != 0 ? 4 : 6)) return false;

        bool store = (op >> 12) is 1 or 2 or 3 && (op & 0x38) == 0 &&
            dest == temp && (op >> 6 & 7) == (disp ? 5 : 2);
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
        int saved = end - start - (narrow ? 4 : 6);
        if (saved <= 0 || RisksLoopPadding(end, saved) || !PlainOperand(address) || !PlainOperand(access) ||
            address.Offset + address.Length != access.Offset || HasNamedEntry(start, end) ||
            _assembler.HasReturnAddressInRange(start + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !CanReassignLoad(code, i, i + 1, flow, latch: -1) ||
            !flow.TryGetFacts(access.Offset, out var output) ||
            (output.LiveAddressAfter & ~output.Effects.DefinesAddress & (1 << temp)) != 0)
            return false;

        // Only the effective address changes. Keep the access width,
        // instruction order, destination register and condition codes.
        int word = store ? (op & 0xF007) | (narrow ? 0x01C0 : 0x03C0)
                         : (op & 0xFFC0) | (narrow ? 0x38 : 0x39);
        MoveLabelsToOffset(access.Offset, end, start);
        _buffer.WriteWord(start, word);
        if (!narrow) _buffer.WriteWord(start + 2, (int)(value >> 16));
        _buffer.WriteWord(start + (narrow ? 2 : 4), (ushort)value);
        _buffer.RemoveBytes(end - saved, saved);
        return true;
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
             afterLoops && ClearedBeforeUse());

        // Preserve the original live ranges for cursor selection. Later
        // a long self-subtraction can kill the old address, even when
        // independent register initializations precede it.
        bool ClearedBeforeUse()
        {
            for (int p = i + 2; p < code.Count && p <= i + 6; p++)
            {
                var op = code[p];
                if (op.Offset != code[p - 1].Offset + code[p - 1].Length || !PlainOperand(op) ||
                    !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier) return false;
                if (op.Opcode == (0x91C8 | temp << 9 | temp)) return true;
                if (((f.Effects.UsesAddress | f.Effects.DefinesAddress) & (1 << temp)) != 0) return false;
            }
            return false;
        }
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
        MoveLabelsToOffset(read.Offset, read.Offset + 2, address.Offset);
        _buffer.WriteWord(address.Offset, (read.Opcode & 0xFFC0) | 0x38);
        _buffer.WriteWord(address.Offset + 2, address.Length == 4 ? address.ExtensionWord : (ushort)address.ExtensionLong);
        _buffer.RemoveBytes(address.Offset + 4, address.Length - 2);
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
