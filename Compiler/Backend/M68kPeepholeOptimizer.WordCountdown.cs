namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Both loop layouts can materialize the limit in a temporary before
    // CMP.L. Large constants use MOVE.L and small ones fit MOVEQ.
    private static bool TryReadLoopLimit(M68kEmittedInstruction op, out int reg, out int count)
    {
        reg = op.Opcode >> 9 & 7;
        if ((op.Opcode & 0xF180) == 0x7000)
        {
            count = op.Opcode & 127;
            return true;
        }
        if ((op.Opcode & 0xF1FF) == 0x203C && op.Length == 6 && op.ExtensionLong <= int.MaxValue)
        {
            count = (int)op.ExtensionLong;
            return true;
        }
        reg = -1;
        count = 0;
        return false;
    }

    // MOVE #start,Dn / CMP.L bound,Dn / BGE exit / body / ADDQ.L #1,Dn / BRA compare.
    // The low word holds trips - 1. Guard zero before entering a variable loop.
    private bool TryFoldCountedLoop(M68kInstructionDataflow dataflow)
    {
        // Recognize loops from their register and memory effects on every
        // target. Select the countdown instruction when emitting the loop.
        var code = ExecutableCandidates(dataflow);
        if (_assembler.GeneratedCodeSizeOptions?.FuseReadOnlyLoops == true &&
            TryFuseReadOnlyLoops(code, dataflow)) return true;
        for (int i = 0; i + 2 < code.Count; i++)
        {
            var init = code[i];
            if ((init.Opcode & 0xF1F8) == 0x2000 && TryFoldShiftCopies(code, i, dataflow)) return true;
            if (i + 6 >= code.Count) continue;
            if ((init.Opcode & 0xF1FF) is 0x7000 or 0x70FF && TryFoldBitCount(code, i, dataflow)) return true;
            if ((init.Opcode & 0xFF00) == 0x6000 && TryFoldRunLength(code, i, dataflow)) return true;
            if (((init.Opcode & 0xF1FF) == 0x7000 || (init.Opcode & 0xF1F0) == 0x2040) &&
                TryFoldZeroScan(code, i, dataflow)) return true;
            if ((init.Opcode & 0xFFF8) == 0x5380 && // SUBQ.L #1,Dn
                HasUnsignedWordBound(code, i, init.Opcode & 7, dataflow) &&
                TryFoldReverseLoop(code, i, null, init.Opcode & 7, dataflow)) return true;
            int start;
            int index = init.Opcode >> 9 & 7;
            bool addressIndex = index < 7 && init.Opcode == (0x91C8 | index << 9 | index);
            if ((init.Opcode & 0xF180) == 0x7000 && init.Length == 2) start = init.Opcode & 127;
            else if (addressIndex) { start = 0; index += 8; }
            else if (index < 7 && init.Opcode == (0x307C | index << 9) && init.ExtensionWord is >= 1 and <= MaxWindowOrigin)
            {
                addressIndex = true;
                start = init.ExtensionWord;
                index += 8;
            }
            else if ((init.Opcode & 0xF1FF) == 0x203C && init.Length == 6 && init.ExtensionLong <= int.MaxValue)
                start = (int)init.ExtensionLong;
            else continue;
            int counter = index;
            int header = i + 1;
            var first = code[header];
            if (start == 0 && TryFoldChannelLoop(code, i, index, dataflow)) return true;
            if (start == 0 && first.Kind == M68kInstructionKind.UnconditionalBranch &&
                TryFoldRowLoop(code, i, index, dataflow)) return true;
            if (start == 0 && first.Kind == M68kInstructionKind.UnconditionalBranch &&
                TryFoldGuardedReduction(code, i, index, dataflow)) return true;
            if (start == 0 && first.Kind == M68kInstructionKind.UnconditionalBranch &&
                TryFoldClampedStream(code, i, index, dataflow)) return true;
            if (start == 0 && first.Kind == M68kInstructionKind.UnconditionalBranch &&
                TryFoldAbsoluteStream(code, i, index, dataflow)) return true;
            if (start == 0 && TryFoldLimbLoop(code, i, index, dataflow)) return true;
            if (start <= MaxWindowOrigin && TryFoldArithmeticStream(code, i, index, start, dataflow)) return true;
            if (addressIndex && start > 1) continue;
            if (!addressIndex && start == 0 && first.Kind == M68kInstructionKind.UnconditionalBranch &&
                TryFoldBottomTestedTransfer(code, i, counter, dataflow)) return true;
            if (!addressIndex && start <= ushort.MaxValue && first.Opcode == (0x4A80 | counter) &&
                TryFoldReverseLoop(code, i, start + 1, counter, dataflow)) return true;
            // Copies into an unused comparison operand can survive allocation.
            int operand = counter;
            int partialCopy = -1;
            if (addressIndex)
            {
                if ((first.Opcode & 0xF1FF) != (0x2000 | index)) continue;
                operand = counter = first.Opcode >> 9 & 7;
                header++;
            }
            else if ((first.Opcode & 0xF1FF) == (0x2000 | counter) &&
                ((code[header + 1].Opcode & 0xFFF8) == (0xB080 | (first.Opcode & 0xE00)) ||
                 TryReadLoopLimit(code[header + 1], out int loaded, out _) &&
                 code[header + 2].Opcode == (0xB080 | (first.Opcode & 0xE00) | loaded)))
            {
                operand = first.Opcode >> 9 & 7;
                if (operand == counter) continue;
                header++;
            }
            else if ((first.Opcode & 0xF1FF) == (0x2000 | counter) && first.Length == 2 &&
                dataflow.TryGetFacts(first.Offset, out var copyFacts) &&
                (copyFacts.LiveDataAfter & (1 << (first.Opcode >> 9 & 7))) == 0) header++;
            else if (!addressIndex && start == 0 && (first.Opcode & 0xF1FF) == (0x2000 | counter) &&
                code[header + 1].Opcode == (0x0C80 | counter))
            {
                // A later MOVE.W preserves the upper half of the copy. Only
                // discard it when the product consumes just the low half.
                partialCopy = first.Opcode >> 9 & 7;
                header++;
            }
            if (TryReadLoopLimit(code[header], out int limit, out int final))
            {
                if (limit == counter || limit == operand ||
                    code[header + 1].Opcode != (0xB080 | operand << 9 | limit)) continue;
                header++;
            }
            var compare = code[header];
            var test = code[header + 1];
            int bound = compare.Opcode & 7;
            if (limit < 0) final = (int)compare.ExtensionLong;
            bool variable = limit < 0 && (compare.Opcode & 0xFFF8) == (0xB080 | operand << 9) && compare.Length == 2;
            if (variable)
            {
                if (start > 1 || start == 0 && init.Length != 2 || bound == counter || bound == operand ||
                    !addressIndex && header != i + 1 && operand == counter ||
                    !HasUnsignedWordBound(code, i, bound, dataflow)) continue;
            }
            else if (limit < 0 && (compare.Opcode != (0x0C80 | counter) || compare.Length != 6) ||
                final <= start || final - start > 65536) continue;
            if (test.Kind != M68kInstructionKind.ConditionalBranch ||
                (test.Opcode & 0xFF00) is not (0x6C00 or 0x6400) ||
                test.TargetOffset is not { } exit || exit <= test.Offset + test.Length ||
                !TryGetBranch(test.Offset, out _)) continue;

            int end = InstructionIndexAtOrAfter(code, exit);
            if (end < header + 5 || end == code.Count || code[end].Offset != exit ||
                !dataflow.TryGetFacts(exit, out var after) ||
                after.LiveConditionsBefore != M68kConditionCodeSet.None) continue;
            var add = code[end - 2];
            var back = code[end - 1];
            int bodyIndex = header + 2;
            int body = code[bodyIndex].Offset;
            int comparedIndex = -1;
            if (operand != counter)
            {
                if (!dataflow.TryGetFacts(body, out var entry) ||
                    (after.LiveDataBefore & (1 << operand)) != 0) continue;
                if ((entry.LiveDataBefore & (1 << operand)) != 0)
                {
                    if (start != 0 || addressIndex) continue;
                    comparedIndex = operand;
                }
            }
            if (limit >= 0 && (after.LiveDataBefore & (1 << limit)) != 0) continue;
            // A parallel copy at the latch can follow the index increment.
            // Keep it in the loop, moving it into the vacated ADDQ slot
            // only after the loop proof has rejected other incoming edges.
            bool trailingCopy = !variable && !addressIndex && start == 0 && operand == index &&
                partialCopy < 0 && (add.Opcode & 0xF1F8) == 0x2000 &&
                code[end - 3].Opcode == (0x5280 | index) && CanForwardLoadedRegister(code, end - 3, dataflow);
            if (!trailingCopy && add.Opcode != (0x5280 | index) || add.Length != 2 ||
                back.Kind != M68kInstructionKind.UnconditionalBranch || (back.Opcode & 0xFF00) != 0x6000 ||
                back.TargetOffset != first.Offset || !TryGetBranch(back.Offset, out var branch) ||
                body - (add.Offset + 2) < short.MinValue) continue;

            bool restore = (after.LiveDataBefore & (1 << counter)) != 0;
            if (variable && restore || addressIndex && (restore || (after.LiveAddressBefore & (1 << (index - 8))) != 0)) continue;
            // An address index is copied to a data scratch for comparison.
            // If that scratch is reused for scaling, count in the dead bound
            // instead. No part of the body may depend on the comparison copy.
            bool countInBound = variable && addressIndex;
            if (countInBound && (!dataflow.TryGetFacts(body, out var incoming) ||
                (incoming.LiveDataBefore & (1 << counter)) != 0)) continue;
            var parallel = trailingCopy ? null : comparedIndex >= 0
                ? PlanWordScale(code, bodyIndex, end - 2, index, after.LiveAddressBefore,
                    after.LiveDataBefore, comparedIndex)
                  ?? PlanWordProduct(code, bodyIndex, end - 2, index, after.LiveAddressBefore,
                    after.LiveDataBefore, comparedIndex)
                  ?? (variable ? PlanCursorAndRegisterTail(code, bodyIndex, end - 2, counter,
                    after.LiveAddressBefore, dataflow, comparedIndex) : null)
                : partialCopy >= 0 ? PlanWordProduct(code, bodyIndex, end - 2, counter, after.LiveAddressBefore,
                    after.LiveDataBefore, partialCopy)
                : start == 1 ? PlanWindow(code, bodyIndex, end - 2, index, countInBound ? bound : counter,
                    after.LiveAddressBefore, after.LiveDataBefore, start)
                : start == 0 ? PlanStreamBody(code, bodyIndex, end - 2, index, countInBound ? bound : counter,
                    limit, variable, after.LiveAddressBefore, after.LiveDataBefore, dataflow, i) : null;
            if (variable && start == 1 && parallel is null) continue;
            // A matched transfer can reuse the comparison register for a
            // partial load when only the loaded bits reach the store.
            if (limit >= 0 && parallel is not { Transfer: true } &&
                (!dataflow.TryGetFacts(body, out var before) || (before.LiveDataBefore & (1 << limit)) != 0))
                continue;
            if ((addressIndex || partialCopy >= 0 || comparedIndex >= 0) && parallel is null) continue;
            var pointer = !trailingCopy && parallel is null && !variable && start == 0
                ? PlanPointerInduction(code, bodyIndex, end - 2, counter, after.LiveAddressBefore, dataflow, allowStride: true)
                : null;
            int boundMask = variable ? 1 << bound : 0;
            if (!IsIndependentLoopBody(code, i, bodyIndex, end, counter, boundMask, pointer, parallel, dataflow,
                    out bool readsBound, trailingCopy) ||
                !HasSingleLoopEntry(init.Offset, exit, branch, body, add.Offset)) continue;

            var invariant = !trailingCopy && pointer is null && parallel is null ? PlanInvariantAddress(code, bodyIndex, end - 2, dataflow) : null;
            int count = variable ? final - start : WidenTransfer(parallel, final - start, body, add.Offset);
            bool reuseBound = variable && !readsBound && (after.LiveDataBefore & boundMask) == 0;
            if (countInBound && !reuseBound) continue;
            int seed = init.Offset + (pointer is { Initialize: not 0 } ? 2 : 0);
            int setupBytes = count <= 128 ? 2 : 4;
            int restoreBytes = !restore ? 0 : final <= 127 ? 2 : 6;
            // The constant form needs at most 14 control bytes including
            // counter restoration. The variable form retains its exit guard.
            int branchIndex = _buffer.Branches.IndexOf(branch);
            if (trailingCopy) _buffer.WriteWord(code[end - 3].Offset, add.Opcode);
            MoveLabelsToOffset(add.Offset, exit, add.Offset);
            int finish = parallel?.Finish ?? 0;
            int delta = 4 + restoreBytes + (finish == 0 ? 0 : 2) - (exit - add.Offset);
            if (delta > 0) _buffer.InsertBytes(back.Offset, delta);
            if (delta < 0) _buffer.RemoveBytes(add.Offset, -delta);
            _buffer.Branches[branchIndex] = new BranchFixup(add.Offset, branch.Target);
            _buffer.WriteWord(add.Offset, 0x51C8 | (reuseBound ? bound : counter));
            _buffer.WriteWord(add.Offset + 2, 0);
            if (finish != 0) _buffer.WriteWord(add.Offset + 4 + restoreBytes, finish);
            // Write the whole latch before shortening any part of the body.
            if (restoreBytes == 2) _buffer.WriteWord(add.Offset + 4, 0x7000 | counter << 9 | final);
            if (restoreBytes == 6)
            {
                _buffer.WriteWord(add.Offset + 4, 0x203C | counter << 9);
                _buffer.WriteWord(add.Offset + 6, final >> 16);
                _buffer.WriteWord(add.Offset + 8, final);
            }
            if (invariant is { } address)
            {
                // Fall through the setup once. Only DBRA skips it. The zero
                // trip guard, when present, stays before the setup.
                _buffer.Labels[branch.Target] = address.RepeatAt;
                if (address.Duplicates is { } duplicates)
                    for (int j = duplicates.Count - 1; j >= 0; j--)
                    {
                        var duplicate = duplicates[j];
                        MoveLabelsToOffset(duplicate.Offset, duplicate.Offset + duplicate.Length, duplicate.Offset);
                        _buffer.RemoveBytes(duplicate.Offset, duplicate.Length);
                    }
            }
            if (parallel is not null)
            {
                MoveLabelsToOffset(body + 2, add.Offset, body);
                // A replicated byte literal can need one extra word. Reuse
                // space from the eliminated constant comparison before it.
                if (parallel.Transfer && !variable)
                    body = Math.Min(body, add.Offset - 2 * (parallel.Setup.Count + parallel.Body.Count));
                int at = body;
                foreach (int word in parallel.Setup) { _buffer.WriteWord(at, word); at += 2; }
                _buffer.Labels[branch.Target] = at;
                foreach (int word in parallel.Body) { _buffer.WriteWord(at, word); at += 2; }
                _buffer.RemoveBytes(at, add.Offset - at);
            }
            else if (pointer is { } plan)
            {
                if (plan.Initialize != 0) _buffer.WriteWord(init.Offset, plan.Initialize);
                MoveLabelsToOffset(body + 2, plan.End, body);
                _buffer.WriteWord(body, plan.Load);
                int at = body + 2;
                if (plan.Displacement != 0) { _buffer.WriteWord(at, plan.Displacement); at += 2; }
                // Address-register ADDQ and LEA preserve the load's flags.
                int reg = plan.Load & 7;
                if (plan.Advance is > 0 and <= 8)
                {
                    _buffer.WriteWord(at, 0x5088 | (plan.Advance & 7) << 9 | reg);
                    at += 2;
                }
                else if (plan.Advance > 8)
                {
                    _buffer.WriteWord(at, 0x41E8 | reg << 9 | reg);
                    _buffer.WriteWord(at + 2, plan.Advance);
                    at += 4;
                }
                if (at < plan.End) _buffer.RemoveBytes(at, plan.End - at);
            }
            if (variable)
            {
                // Guard before setting up cursors, including on an empty range.
                _buffer.WriteWord(test.Offset, 0x6500 | (test.Opcode & 255));
                MoveLabelsToOffset(first.Offset, test.Offset, body);
                int at = init.Offset;
                if (!reuseBound)
                {
                    _buffer.WriteWord(at, 0x2000 | counter << 9 | bound);
                    at += 2;
                }
                // A window starting at 1 needs count - 2. Borrow skips
                // both empty and singleton inputs before the first read.
                _buffer.WriteWord(at, (start == 1 ? 0x5540 : 0x5340) | (reuseBound ? bound : counter));
                _buffer.RemoveBytes(at + 2, test.Offset - at - 2);
                return true;
            }
            MoveLabelsToOffset(first.Offset, body, body);
            _buffer.RemoveBytes(seed + setupBytes, body - seed - setupBytes);
            if (setupBytes == 2) _buffer.WriteWord(seed, 0x7000 | counter << 9 | (count - 1));
            else
            {
                _buffer.WriteWord(seed, 0x303C | counter << 9);
                _buffer.WriteWord(seed + 2, count - 1);
            }
            return true;
        }
        return false;
    }

    private bool HasUnsignedWordBound(IReadOnlyList<M68kEmittedInstruction> code, int init,
        int bound, M68kInstructionDataflow dataflow)
        => HasUnsignedWordBound(code, init, bound, dataflow, out _);

    private bool HasUnsignedWordBound(IReadOnlyList<M68kEmittedInstruction> code, int init,
        int bound, M68kInstructionDataflow dataflow, out int mask, int lookback = 8, bool acceptQuickMask = false)
    {
        // Walk only a straight-line prefix. A partial write proves a range
        // only if all the untouched high bits were cleared first.
        int end = code[init].Offset + code[init].Length;
        mask = ushort.MaxValue;
        bool partial = false;
        for (int i = init - 1; i >= 0 && i >= init - lookback; i--)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal ||
                op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                !dataflow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
            if ((facts.Effects.DefinesData & (1 << bound)) == 0) continue;
            if ((op.Opcode & 0xFFF8) == (0xC080 | bound << 9) && i > 0)
            {
                var literal = code[i - 1];
                int temp = op.Opcode & 7;
                // The last register pass can put the constant in either
                // operand of a commutative AND.
                int target = literal.Opcode >> 9 & 7;
                bool quick = acceptQuickMask && (target == temp || target == bound) &&
                    (literal.Opcode & 0xF180) == 0x7000;
                if (temp == bound || !quick && (literal.Opcode != (0x203C | temp << 9) ||
                    literal.Length != 6 || literal.ExtensionLong > ushort.MaxValue) ||
                    !literal.IsDecoded || literal.Kind != M68kInstructionKind.Normal ||
                    literal.Offset + literal.Length != op.Offset ||
                    HasInternalLabel(literal) || HasAddressFixup(literal) ||
                    _assembler.TryGetInstructionEffects(literal.Offset, out _)) return false;
                if (!partial) mask = quick ? literal.Opcode & 127 : (int)literal.ExtensionLong;
                return StraightLine(literal.Offset);
            }
            if (op.Opcode == (0x0280 | bound) && op.Length == 6 && op.ExtensionLong <= ushort.MaxValue)
            {
                if (!partial) mask = (int)op.ExtensionLong;
                return StraightLine(op.Offset);
            }
            if (partial && op.Opcode == (0x7000 | bound << 9)) return StraightLine(op.Offset);
            if ((op.Opcode & 0xFFC0) != (0x1000 | bound << 9) &&
                (op.Opcode & 0xFFC0) != (0x3000 | bound << 9)) return false;
            partial = true;
        }
        return false;

        bool StraightLine(int offset) => CanFoldAcrossUnreferencedIlLabels(offset, end) &&
            !_assembler.HasReturnAddressInRange(offset + 1, end);
    }

    private bool IsIndependentLoopBody(IReadOnlyList<M68kEmittedInstruction> code,
        int start, int body, int end, int counter, int boundMask, PointerInduction? pointer,
        ParallelPointers? parallel, M68kInstructionDataflow dataflow, out bool readsBound, bool trailingCopy = false)
    {
        int step = end - (trailingCopy ? 3 : 2);
        readsBound = false;
        if (!dataflow.TryGetFacts(code[body].Offset, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        for (int i = start; i < end; i++)
        {
            var op = code[i];
            if (!op.IsDecoded || op.Offset + op.Length != code[i + 1].Offset || HasInternalLabel(op)) return false;
            if (op.Kind == M68kInstructionKind.Call && i >= body && i < end - 2)
            {
                // Leave the call and its fixup intact. Only trust a direct,
                // returning internal call with a complete published ABI.
                if (pointer != null || boundMask != 0 || op.IsNonReturning ||
                    !_assembler.TryGetInstructionEffects(op.Offset, out var call) ||
                    call.StackDelta != 0 || call.ReadsConditions != M68kConditionCodeSet.None ||
                    ((call.UsesData | call.DefinesData) & (1 << counter)) != 0 ||
                    !IsInternalLoopCall(op)) return false;
                continue;
            }
            // An absolute access can stay byte-for-byte in an otherwise
            // unchanged loop body. Do not copy, widen or hoist its fixup.
            bool absolute = pointer is null && parallel is null && i >= body && i < step &&
                IsAbsoluteDataTransfer(op);
            if (HasAddressFixup(op) && (!absolute || !HasOnlyLongOperandFixup(op)) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (i < body || i == step || i == end - 1) continue;
            if (parallel != null)
            {
                if (boundMask != 0)
                {
                    if (!dataflow.TryGetFacts(op.Offset, out var original) ||
                        (original.Effects.DefinesData & boundMask) != 0) return false;
                    readsBound |= (original.Effects.UsesData & boundMask) != 0;
                }
                continue;
            }
            if (pointer is { } plan && op.Offset < plan.End) continue;
            // A forward conditional may skip work, but cannot skip the latch.
            // An already reduced inner DBRA must stay inside the outer body.
            bool conditional = op.Kind == M68kInstructionKind.ConditionalBranch &&
                (op.Opcode & 0xF000) == 0x6000 && op.TargetOffset > op.Offset;
            bool nested = op.Kind == M68kInstructionKind.Dbcc && (op.Opcode & 0xFFF8) == 0x51C8 &&
                op.TargetOffset < op.Offset;
            if (conditional || nested)
            {
                if (pointer != null || op.TargetOffset is not { } target ||
                    target < code[body].Offset || target > code[step].Offset ||
                    !TryInstructionAt(code, target, out _) || !TryGetBranch(op.Offset, out _)) return false;
            }
            else if (op.Kind != M68kInstructionKind.Normal ||
                !absolute && !IsCountedLoopInstruction(op.Opcode) && !IsFrameAddress(op.Opcode)) return false;
            if (!dataflow.TryGetFacts(op.Offset, out var facts) ||
                facts.Effects.IsBarrier || !conditional && facts.Effects.ReadsConditions != M68kConditionCodeSet.None ||
                (facts.Effects.DefinesData & boundMask) != 0 ||
                (pointer is { } p && (((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & p.AddressMask) != 0 ||
                    (facts.Effects.DefinesData & p.BaseMask) != 0)) ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & (1 << counter)) != 0 ||
                ((facts.Effects.UsesAddress | facts.Effects.DefinesAddress) & 0x80) != 0 &&
                    (pointer is not null || boundMask != 0 || !IsFrameRead(op.Opcode))) return false;
            readsBound |= (facts.Effects.UsesData & boundMask) != 0;
        }
        return true;
    }

    // A copy of SP or a constant-offset load does not adjust the frame.
    // Keep it in the loop in the same position relative to calls and stores.
    private static bool IsFrameAddress(ushort opcode) =>
        (opcode & 0xF1FF) is 0x41D7 or 0x41EF or 0x204F && (opcode >> 9 & 7) != 7;

    private static bool IsFrameRead(ushort opcode) =>
        (opcode & 0xF1FF) is 0x2017 or 0x202F || IsFrameAddress(opcode);

    private static bool IsAbsoluteDataTransfer(M68kEmittedInstruction op) =>
        op.Length == 6 && (op.Opcode >> 12) is 1 or 2 or 3 &&
        ((op.Opcode & 0x01FF) == 0x0039 || (op.Opcode & 0x0FF8) == 0x03C0);

    private bool HasOnlyLongOperandFixup(M68kEmittedInstruction op) =>
        op.Length == 6 && HasAddressFixupAt(op.Offset + 2) &&
        !HasAddressFixupBetween(op.Offset, op.Offset + 2) && !HasAddressFixupBetween(op.Offset + 3, op.Offset + 6);

    private bool IsInternalLoopCall(M68kEmittedInstruction op)
    {
        if (op.Opcode == 0x4EB9)
            return _buffer.Addresses.Any(a => a.Offset == op.Offset + 2 && !a.External && a.Addend == 0 &&
                a.Target.StartsWith("method:", StringComparison.Ordinal));
        return (op.Opcode & 0xFF00) == 0x6100 && TryGetBranch(op.Offset, out var branch) &&
            branch.Target.StartsWith("method:", StringComparison.Ordinal);
    }

    private static bool IsCountedLoopInstruction(ushort opcode)
    {
        // DBRA preserves the body's flags. These ordinary operations do not
        // depend on incoming CCR. Branches and induction are checked separately.
        int mode = opcode >> 3 & 7;
        if ((opcode >> 12) is 1 or 2 or 3) return mode <= 5 && (opcode >> 6 & 7) <= 5;
        if ((opcode & 0xF100) == 0x7000) return true; // MOVEQ
        if ((opcode & 0xF1F8) == 0x41E8) return true; // LEA d16(An),Am
        if ((opcode & 0xFFF8) is 0x4840 or 0x0240) return true; // SWAP, ANDI.W #n,Dn
        if ((opcode & 0xF1C0) is 0xD0C0 or 0x90C0) return mode is 0 or 2 or 3 or 5; // ADDA/SUBA.W
        if ((opcode & 0xF1C0) is 0xD080 or 0x9080 or 0xC080 or 0x8080 or 0xD1C0 or 0x91C0)
            return mode <= 5; // ADD/SUB/AND/OR/ADDA/SUBA.L <ea>,Rn
        if ((opcode & 0xF1F8) == 0xB180) return true; // EOR.L Dn,Dm
        if ((opcode & 0xF0F8) == 0x5080) return true; // ADDQ/SUBQ.L #n,Dn
        if ((opcode & 0xFFF8) is 0x0080 or 0x0280 or 0x0480 or 0x0680 or 0x0A80)
            return true; // ORI/ANDI/SUBI/ADDI/EORI.L #n,Dn
        // Immediate long shifts and rotates, excluding rotate through extend.
        return (opcode & 0xF0E0) == 0xE080 && (opcode & 0x18) != 0x10;
    }

    private bool HasSingleLoopEntry(int start, int exit, BranchFixup back, int body, int latch)
    {
        bool Interior(string label) => _buffer.Labels.TryGetValue(label, out int at) && at > start && at < exit;
        // Keep independently named entries stable even without local callers.
        // IL positions and allocated block boundaries are compiler markers.
        if (HasNamedEntry(start, exit, back.Target)) return false;
        // Only the original back edge may enter the comparison. Also protect
        // label-plus-addend references spanning any part of the shortened loop.
        var entries = _addressEntryBoundaryIndex ??= new AddressEntryBoundaryIndex(_buffer);
        return !entries.BlocksReplacement(start, exit) &&
            !_assembler.HasReturnAddressInRange(start + 1, exit) &&
            !_buffer.Branches.Any(b => b != back && Interior(b.Target) &&
                (b.OpcodeOffset < body || b.OpcodeOffset >= latch)) &&
            !_buffer.PcRelative.Any(p => Interior(p.Target) ||
                p.DisplacementOffset >= start && p.DisplacementOffset < exit) &&
            !_buffer.InstructionEffectOverrides.Values.Any(e => e.IndirectBranchTargets?.Any(Interior) == true);
    }

    // A rotated loop may have its preheader after the loop in the
    // instruction stream. Use the existing entry jump to start at the
    // body and replace the increment/test/back edge with one DBRA.
    private bool TryFoldRotatedCounter(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        var entry = code[i + 1];
        if ((seed.Opcode & 0xF1FF) != 0x7000 || (entry.Opcode & 0xFF00) != 0x6000 ||
            entry.Kind != M68kInstructionKind.UnconditionalBranch || entry.TargetOffset is not int target ||
            !TryGetInstructionIndex(code, target, out int test) || test < 2 || test + 2 >= code.Count)
            return false;

        int counter = seed.Opcode >> 9 & 7, bit = 1 << counter;
        var add = code[test - 1];
        int cmp = test;
        if (TryReadLoopLimit(code[test], out int limit, out int count))
        {
            // A register compare is common on the 020. The materialized
            // limit must be dead on both successors of the test.
            cmp++;
            if (cmp + 2 >= code.Count || limit == counter || !PlainOperand(code[test]) ||
                code[cmp].Opcode != (0xB080 | counter << 9 | limit) ||
                !flow.TryGetFacts(code[cmp].Offset, out var output) || (output.LiveDataAfter & (1 << limit)) != 0 ||
                flow.PredecessorsOf(cmp) is not [var load] || load != test || !Private(cmp)) return false;
        }
        else
        {
            if (code[cmp].Opcode != (0x0C80 | counter) || code[cmp].Length != 6) return false;
            count = unchecked((int)code[cmp].ExtensionLong);
        }
        var back = code[cmp + 1];
        var exit = code[cmp + 2];
        if (count is not (>= 1 and <= 128 or 65536) ||
            add.Opcode != (0x5280 | counter) || add.Offset + 2 != target ||
            back.Kind != M68kInstructionKind.ConditionalBranch || (back.Opcode & 0xFF00) is not (0x6D00 or 0x6500) ||
            back.Offset != code[cmp].Offset + code[cmp].Length || back.Offset + back.Length != exit.Offset ||
            back.TargetOffset is not int header || !TryGetInstructionIndex(code, header, out int start) ||
            start == 0 || start >= test - 1 || test - start > 32 || (i + 2 > start && i < cmp + 2) ||
            Math.Abs(entry.Offset - header) > 32000 ||
            !TryGetBranch(entry.Offset, out var jump) || !TryGetBranch(back.Offset, out var loop) ||
            !flow.TryGetFacts(header, out var first) || first.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !flow.TryGetFacts(exit.Offset, out var after) || (after.LiveDataBefore & bit) != 0 ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !PlainOperand(seed) || !PlainOperand(add) || !PlainOperand(code[cmp]) ||
            !CanFoldAcrossUnreferencedIlLabels(seed.Offset, seed.Offset + 2) ||
            _assembler.HasRequestedAlignmentInRange(target + 1, exit.Offset) ||
            RisksLoopPadding(exit.Offset, exit.Offset - add.Offset - 4) &&
                (count < 2 || !PaddingFollowsLoop())) return false;

        if (flow.PredecessorsOf(test) is not { Count: 2 } arrivals ||
            !arrivals.Contains(i + 1) || !arrivals.Contains(test - 1) ||
            flow.PredecessorsOf(cmp + 1) is not [var producer] || producer != cmp ||
            flow.PredecessorsOf(i + 1) is not [var init] || init != i ||
            !Private(i + 1) || !Private(test) || !Private(cmp + 1)) return false;

        for (int n = start; n < test; n++)
        {
            var op = code[n];
            if (!Private(n) || !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier)
                return false;
            foreach (int p in flow.PredecessorsOf(n))
                if ((p < start || p >= test - 1) && !(n == start && p == cmp + 1)) return false;
            if (n == test - 1) break;
            if (((facts.Effects.DefinesData | facts.Effects.UsesData) & bit) != 0) return false;
            if (op.Kind == M68kInstructionKind.Normal)
            {
                if (!IsCountedLoopInstruction(op.Opcode)) return false;
            }
            else if (op.Kind != M68kInstructionKind.ConditionalBranch ||
                op.TargetOffset is not int dest || dest <= op.Offset || dest > add.Offset ||
                !TryGetInstructionIndex(code, dest, out _) || !TryGetBranch(op.Offset, out _)) return false;
        }

        _assembler.MoveLoopAlignment(jump.Target, loop.Target);
        _buffer.WriteWord(seed.Offset, seed.Opcode | ((count - 1) & 255));
        _buffer.Branches[_buffer.Branches.IndexOf(jump)] = jump with { Target = loop.Target };
        _buffer.Branches[_buffer.Branches.IndexOf(loop)] = new BranchFixup(add.Offset, loop.Target);
        MoveLabelsToOffset(add.Offset + 2, exit.Offset, add.Offset);
        _buffer.WriteWord(add.Offset, 0x51C8 | counter);
        _buffer.WriteWord(add.Offset + 2, 0);
        _buffer.RemoveBytes(add.Offset + 4, exit.Offset - add.Offset - 4);
        return true;

        // A new alignment NOP on this one fallthrough is paid for by
        // the removed comparisons. Reject any independent path to it.
        bool PaddingFollowsLoop()
        {
            for (int n = cmp + 2; n < code.Count && n <= cmp + 6; n++)
            {
                int offset = code[n].Offset;
                if (_assembler.HasRequestedAlignmentInRange(offset, offset + 1)) return true;
                if (flow.PredecessorsOf(n) is not [var p] || p != n - 1 || !Private(n) ||
                    code[n].Kind != M68kInstructionKind.Normal) return false;
            }
            return false;
        }

        bool Private(int n)
        {
            var op = code[n];
            return op.IsDecoded && (n == 0 || code[n - 1].Offset + code[n - 1].Length == op.Offset) &&
                !HasAddressFixup(op) && !HasInternalLabel(op) && !_assembler.TryGetInstructionEffects(op.Offset, out _) &&
                HasOnlyLocalEntries(op, code, flow.PredecessorsOf(n));
        }
    }

    private bool TryFoldWordCountdown(M68kInstructionDataflow dataflow)
    {
        var instructions = ExecutableCandidates(dataflow);
        for (int i = 0; i + 2 < instructions.Count; i++)
        {
            var decrement = instructions[i]; var constant = instructions[i + 1];
            bool immediate = constant.Length == 4 && (constant.Opcode & 0xFFF8) == 0x0C40 &&
                _buffer.ReadWord(constant.Offset + 2) == 0xFFFF;
            if (!immediate && i + 3 >= instructions.Count) continue;
            var compare = immediate ? constant : instructions[i + 2];
            var branch = instructions[i + (immediate ? 2 : 3)];
            int counter = decrement.Opcode & 7, scratch = (constant.Opcode >> 9) & 7;
            if (decrement.Length != 2 || (decrement.Opcode & 0xFFF8) != 0x5340 ||
                constant.Offset != decrement.Offset + 2 ||
                (immediate ? (compare.Opcode & 7) != counter :
                    constant.Length != 6 || (constant.Opcode & 0xF1FF) != 0x203C ||
                    _buffer.ReadLong(constant.Offset + 2) != 0xFFFF ||
                    compare.Offset != constant.Offset + 6 || compare.Length != 2 ||
                    compare.Opcode != (0xB040 | (counter << 9) | scratch) || counter == scratch) ||
                branch.Offset != compare.Offset + compare.Length || branch.Kind != M68kInstructionKind.ConditionalBranch ||
                (branch.Opcode & 0xFF00) != 0x6600 || branch.Length is not (2 or 4) ||
                branch.TargetOffset is not { } target || target > decrement.Offset ||
                target - (decrement.Offset + 2) < short.MinValue ||
                !TryGetBranch(branch.Offset, out _) ||
                !CanFoldAcrossUnreferencedIlLabels(decrement.Offset, branch.Offset + branch.Length, true) ||
                IsReferencedLabelAt(constant.Offset) || IsReferencedLabelAt(compare.Offset) || IsReferencedLabelAt(branch.Offset) ||
                _assembler.TryGetInstructionEffects(decrement.Offset, out _) ||
                _assembler.TryGetInstructionEffects(constant.Offset, out _) ||
                _assembler.TryGetInstructionEffects(compare.Offset, out _) ||
                _assembler.TryGetInstructionEffects(branch.Offset, out _) ||
                !dataflow.TryGetFacts(branch.Offset, out var facts) ||
                facts.LiveConditionsAfter != M68kConditionCodeSet.None ||
                (!immediate && (facts.LiveDataAfter & (1 << scratch)) != 0)) continue;
            // ushort decrement wraps exactly like DBRA's low-word update. Only
            // the -1 sentinel is recognized; this is not a 32-bit trip-count guess.
            RelocateLabels(constant.Offset, decrement.Offset);
            RelocateLabels(compare.Offset, decrement.Offset);
            RelocateLabels(branch.Offset, decrement.Offset);
            _buffer.RemoveBytes(decrement.Offset, branch.Offset - decrement.Offset);
            if (branch.Length == 2) _buffer.InsertBytes(decrement.Offset + 2, 2);
            _buffer.WriteWord(decrement.Offset, 0x51C8 | counter);
            _buffer.WriteWord(decrement.Offset + 2, 0);
            return true;
        }
        return false;
    }
}
