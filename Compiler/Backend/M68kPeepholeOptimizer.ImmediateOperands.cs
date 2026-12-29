/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // CMPI encodes the literal before the EA displacement. Preserve the
    // original read width, including any predecrement or postincrement.
    private bool TryFoldMemoryPredicate(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow, int temp, int size)
    {
        var load = code[i];
        var test = code[i + 1];
        int op = test.Opcode & 0xFF38;
        if (op is not (0x4A00 or 0x0C00) || (test.Opcode & 7) != temp ||
            !flow.TryGetFacts(test.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0 &&
            !BitsAreUnobserved(flow, code, i + 2, temp, uint.MaxValue, generatedOnly: false)) return false;

        bool compare = op == 0x0C00;
        int width = test.Opcode >> 6 & 3;
        if (test.Length != (compare ? width == 2 ? 6 : 4 : 2)) return false;
        int start = load.Offset;
        uint literal = !compare ? 0u : width == 2 ? test.ExtensionLong : test.ExtensionWord;
        if (width != size)
        {
            // Zero extension preserves equality and unsigned ordering only.
            if (width != 2 || i == 0 || code[i - 1].Opcode != (0x7000 | temp << 9) ||
                !CanFoldOperands(code[i - 1], load) ||
                (facts.LiveConditionsAfter & (M68kConditionCodeSet.Negative |
                    M68kConditionCodeSet.Overflow)) != 0 ||
                literal > (size == 0 ? 255u : 65535u)) return false;
            start = code[i - 1].Offset;
        }
        int end = test.Offset + test.Length;
        if (!CanFoldReadComparison(code, i, flow, start, end)) return false;
        int next = start + 2;
        // A dead sample register can hold a signed byte constant.
        // Compare in reverse, keeping the read width and the address
        // update. Other consumers may still test Z or the original X.
        if (compare && size == 2 && FitsMoveQ(literal) &&
            i + 2 < code.Count && TryReverseConsumer(test, code[i + 2], flow, out int reversed) &&
            !RisksLoopPadding(end, 4))
        {
            _buffer.WriteWord(start, 0x7000 | temp << 9 | ((int)literal & 255));
            _buffer.WriteWord(next, 0xB080 | temp << 9 | (load.Opcode & 63));
            _buffer.WriteWord(code[i + 2].Offset, reversed);
            next += 2;
        }
        else
        {
            if (RisksLoopPadding(end, end - start - load.Length - (compare ? size == 2 ? 4 : 2 : 0)))
                return false;
            _buffer.WriteWord(start, op | size << 6 | (load.Opcode & 63));
            if (compare)
            {
                if (size == 2)
                {
                    _buffer.WriteWord(next, (int)(literal >> 16));
                    next += 2;
                }
                _buffer.WriteWord(next, (ushort)literal);
                next += 2;
            }
        }
        if (load.Length == 6)
        {
            _buffer.WriteWord(next, (int)(load.ExtensionLong >> 16));
            _buffer.WriteWord(next + 2, (ushort)load.ExtensionLong);
            next += 4;
        }
        else if (load.Length == 4)
        {
            _buffer.WriteWord(next, load.ExtensionWord);
            next += 2;
        }
        MoveLabelsToOffset(start + 1, end, start);
        _buffer.RemoveBytes(next, end - next);
        return true;
    }

    // For a scaled offset, add the displacement in elements before
    // scaling when it becomes a quick immediate. The wrapped result and
    // N/Z agree. Carry, overflow and extend can differ.
    private bool TryFoldScaledDisplacement(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var scale = code[i];
        int reg = scale.Opcode & 7;
        int shift = scale.Opcode == (0xD080 | reg << 9 | reg) ? 1 :
            (scale.Opcode & 0xF1F0) == 0xE180 ? ImmediateShiftCount(scale.Opcode) : 0;
        if (shift == 0) return false;

        var add = code[i + 1];
        int scratch = -1, delta;
        if ((add.Opcode & 0xF100) == 0x7000 && i + 2 < code.Count)
        {
            scratch = add.Opcode >> 9 & 7;
            if (reg == scratch || !CanFoldOperands(add, code[i + 2])) return false;
            delta = unchecked((sbyte)add.Opcode);
            add = code[i + 2];
            if (add.Opcode == (0x9080 | reg << 9 | scratch)) delta = -delta;
            else if (add.Opcode != (0xD080 | reg << 9 | scratch)) return false;
        }
        else
        {
            if (add.Length != 6 || (add.Opcode & 7) != reg ||
                (add.Opcode & 0xFFF8) is not (0x0680 or 0x0480)) return false;
            delta = unchecked((int)add.ExtensionLong);
            if ((add.Opcode & 0x0200) == 0) delta = unchecked(-delta);
        }

        int amount = delta >> shift, end = add.Offset + add.Length;
        if (amount is < -8 or 0 or > 8 || amount << shift != delta ||
            !CanFoldOperands(scale, code[i + 1]) || !flow.TryGetFacts(add.Offset, out var output) ||
            (output.LiveConditionsAfter & ArithmeticSideFlags) != 0 ||
            scratch >= 0 && ((output.LiveDataAfter & (1 << scratch)) != 0 || RisksLoopPadding(end, 2)))
            return false;
        int quick = (amount > 0 ? 0x5080 : 0x5180) | (Math.Abs(amount) & 7) << 9 | reg;
        return ReplaceRegisterSequence(scale.Offset, end, [quick, scale.Opcode], null);
    }

    // Only the low byte/word survives the mask or store. Arithmetic in
    // that width has the same residue, but may produce a different X.
    private bool TryFoldModularImmediate(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var op = code[i];
        int kind = op.Opcode & 0xFFF8, reg = op.Opcode & 7;
        if (op.Length != 6 || kind is not (0x0680 or 0x0480 or 0x0080 or 0x0280 or 0x0A80) ||
            !CanFoldOperands(op, code[i + 1]) || !flow.TryGetFacts(op.Offset, out var facts)) return false;
        bool arithmetic = kind is 0x0680 or 0x0480;
        if (arithmetic && (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return false;

        var next = code[i + 1];
        bool masked = next.Opcode == (0x0280 | reg) && next.Length == 6 &&
            next.ExtensionLong is 255 or 65535;
        int storeIndex = i + (masked ? 2 : 1);
        int width = masked ? (next.ExtensionLong == 255 ? 1 : 2) : 0;
        int end = next.Offset;
        if (storeIndex < code.Count)
        {
            var store = code[storeIndex];
            int storeWidth = (store.Opcode >> 12) switch { 1 => 1, 3 => 2, _ => 0 };
            if (storeWidth != 0 && (!masked || storeWidth <= width) &&
                (store.Opcode & 63) == reg && (store.Opcode >> 6 & 7) is >= 2 and <= 5 &&
                (store.Opcode >> 9 & 7) != 7 && (!masked || CanFoldOperands(next, store)) &&
                flow.TryGetFacts(store.Offset, out var output) &&
                (output.LiveDataAfter & (1 << reg)) == 0)
            {
                width = storeWidth;
                end = store.Offset;
            }
        }
        if (width == 0 || !CanFoldAcrossUnreferencedIlLabels(op.Offset, end)) return false;
        uint mask = WidthMask(width);
        uint value = op.ExtensionLong & mask;
        int size = width == 1 ? 0 : 0x40;
        int opcode = (kind & 0xFF00) | size | reg;
        int length = 4;
        if (value == (kind == 0x0280 ? mask : 0)) length = 0;
        else if (arithmetic)
        {
            uint add = kind == 0x0680 ? value : unchecked(0u - value) & mask;
            uint sub = unchecked(0u - add) & mask;
            if (Math.Min(add, sub) <= 8)
            {
                opcode = (add <= 8 ? 0x5000 : 0x5100) | (int)(Math.Min(add, sub) & 7) << 9 | size | reg;
                length = 2;
            }
        }
        else if (width == 1 && kind != 0x0280) return false; // no byte ORI/EORI decoder

        int saved = end - op.Offset - length;
        if (RisksLoopPadding(end, saved)) return false;
        MoveLabelsToOffset(op.Offset, end, length == 0 ? end : op.Offset);
        if (length != 0) _buffer.WriteWord(op.Offset, opcode);
        if (length == 4) _buffer.WriteWord(op.Offset + 2, (int)value);
        _buffer.RemoveBytes(op.Offset + length, saved);
        return true;
    }

    // A staged byte or word literal can feed a single same-size
    // register operation directly. The consumer overwrites NZVC,
    // and MOVE leaves X unchanged. EOR encodes the source in bits
    // 11..9, unlike the other register operations here.
    private bool TryFoldNarrowLiteral(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if (seed.Length != 4 || (seed.Opcode & 0xF1FF) is not (0x103C or 0x303C)) return false;
        int size = (seed.Opcode & 0x2000) == 0 ? 0 : 0x40;
        var use = code[i + 1];
        if (use.Length != 2 || (use.Opcode & 0xC0) != size) return false;
        int opcode = (use.Opcode & 0xF138) switch
        {
            0x8000 => 0x0000, // OR
            0xC000 => 0x0200, // AND
            0x9000 => 0x0400, // SUB
            0xD000 => 0x0600, // ADD
            0xB100 => 0x0A00, // EOR
            0xB000 => 0x0C00, // CMP
            _ => -1
        };
        int temp = seed.Opcode >> 9 & 7;
        int source = use.Opcode & 7, dest = use.Opcode >> 9 & 7;
        if (opcode == 0x0A00) (source, dest) = (dest, source);
        int end = use.Offset + 2;
        if (opcode < 0 || source != temp || dest == temp || RisksLoopPadding(end, 2) ||
            !CanRewriteRegisterWindow(code, i, i + 1, flow) || !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << temp)) != 0) return false;
        int literal = size == 0 ? seed.ExtensionWord & 255 : seed.ExtensionWord;
        return ReplaceRegisterSequence(seed.Offset, end, [opcode | size | dest, literal], null);
    }

    private bool TryDropMaskedBits(IReadOnlyList<M68kEmittedInstruction> code, int i, int j,
        M68kInstructionDataflow flow, uint changed)
    {
        // MOVEQ stages a mask for a two-register operation. Drop
        // an earlier logical immediate only if that operation
        // overwrites every bit it could have changed. Both steps
        // replace NZVC and preserve X.
        if (j + 1 < code.Count && (code[j].Opcode & 0xF100) == 0x7000)
        {
            var last = code[j];
            var first = code[i];
            bool quick = (first.Opcode & 0xF100) == 0x7000;
            int reg = quick ? code[i + 1].Opcode >> 9 & 7 : first.Opcode & 7;
            int length = quick ? 4 : first.Length;
            int temp = last.Opcode >> 9 & 7;
            var combine = code[j + 1];
            int op = combine.Opcode & 0xF1FF;
            uint staged = unchecked((uint)(sbyte)last.Opcode);
            if (temp != reg && (combine.Opcode >> 9 & 7) == reg &&
                (op == (0xC080 | temp) && (changed & staged) == 0 ||
                 op == (0x8080 | temp) && (changed & ~staged) == 0) &&
                CanFoldOperands(last, combine) && CanRewriteRegisterWindow(code, i, j + 1, flow) &&
                !RisksLoopPadding(combine.Offset + combine.Length, length))
            {
                MoveLabelsToOffset(first.Offset + 1, first.Offset + length, first.Offset);
                _buffer.RemoveBytes(first.Offset, length);
                return true;
            }
        }
        return false;
    }

    // The allocator may hoist two masks on opposite sides of a
    // conversion into different registers. Compose their low bits in
    // the existing destination. No new loop-carried register is needed.
    private bool TryFoldRegisterMasks(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int clipAt = (code[i].Opcode & 0xFFF8) == 0x0280 ? i : i + 1;
        if (clipAt + 1 >= code.Count) return false;
        var clip = code[clipAt];
        if ((clip.Opcode & 0xFFF8) != 0x0280 || clip.Length != 6 ||
            clip.ExtensionLong is not (255 or 65535)) return false;
        int reg = clip.Opcode & 7;
        uint mask = clip.ExtensionLong;
        var first = code[i];
        var last = code[clipAt + 1];
        // Without a preceding operation, compose with the identity (OR zero).
        int a = 0, x = -1;
        uint left = 0;
        bool lowWordOnly = false, composedMask = false;
        int size = first.Opcode >> 6 & 3;
        if ((last.Opcode & 0xC0) != 0x80 || !Logical(last, reg, out int b, out int y) ||
            clipAt != i && (size == 3 || size == 0 && mask != 255 || !Logical(first, reg, out a, out x)) ||
            !CanRewriteRegisterWindow(code, i, clipAt + 1, flow) || !Literal(y, out uint right)) return false;
        if (x == y) left = right;
        else if (x >= 0 && !Literal(x, out left)) return false;
        if (!TryCombineLogic(a, left, b, right, mask, out int kind, out uint value)) return false;

        // Above the conversion width the input to the second
        // operation is zero. OR and EOR copy the high literal bits.
        uint high = b == 0x200 ? 0 : right & ~mask;
        if (kind == 0x200 && value == mask && high != 0)
            (kind, value) = (0, 0);
        value |= high;
        int end = last.Offset + last.Length;
        // Folding a mask built with several instructions can displace a
        // cheaper narrow operation. Limit those folds to complements.
        bool complement = kind == 0xA00 && (value & mask) == mask;
        bool extendedProof = lowWordOnly || composedMask;
        if (extendedProof && !complement) return false;
        int src = value == right ? y : !lowWordOnly && value == left ? x : -1;
        if (src < 0 && kind == 0x200 && high == 0 && (right & mask) == value && Fits(i))
            src = y;
        // A different live register may already hold the entire result
        // mask. Do not retain an otherwise dead literal to use it here.
        if (src < 0 && kind == 0x200 && high == 0 && flow.TryGetFacts(last.Offset, out var output))
        {
            int holders = KnownDataRegisters(code, i, flow, 4, value) &
                output.LiveDataAfter & ~(1 << reg);
            if (holders != 0) src = System.Numerics.BitOperations.TrailingZeroCount((uint)holders);
        }
        List<int> words;
        if (kind == LiteralResult)
        {
            int move = LiteralOpcode(2, reg, value, out int length);
            words = length == 2 ? [move] : src >= 0 ? [0x2000 | reg << 9 | src] :
                [move, (int)(value >> 16), (ushort)value];
        }
        else
        {
            if (kind == 0x200 && high == 0)
                words = src < 0 ? [0x0280 | reg, 0, (int)value] : [0xC080 | reg << 9 | src];
            else if (kind == 0 && high == ~mask)
                words = src < 0 ? [0x0080 | reg, (int)(value >> 16), (ushort)value] : [0x8080 | reg << 9 | src];
            // Initialize the untouched bits of a partial copy to the
            // opposite of the desired high bits. A long NOT then produces
            // the entire result and its NZVC without a separate ANDI.
            else if (complement && (src < 0 || value == mask || value == uint.MaxValue) &&
                CanSeedPartialCopy(out int copyAt))
            {
                first = code[copyAt];
                int transfer = (mask == 255 ? 0x1000 : 0x3000) | (first.Opcode & 0xFFF);
                // Coalesce the next use of the input before mask cleanup
                // can consume the remaining bounded rewrites. The copy
                // follows the instruction that consumes the masked result.
                int next = clipAt + 3;
                if (_rewriteBudget != int.MaxValue && (transfer & 8) == 0 && next + 1 < code.Count &&
                    (code[next].Opcode & 0xF1FF) == (0x2000 | (first.Opcode & 7)) &&
                    flow.TryGetFacts(code[next - 1].Offset, out var consumer) &&
                    (consumer.Effects.UsesData & (1 << reg)) != 0 &&
                    CanRewriteRegisterWindow(code, clipAt + 1, next, flow) &&
                    TryCoalesceLastUse(code, next, flow)) return true;
                if (value == mask || value == uint.MaxValue)
                    words = [0x7000 | reg << 9 | (value == mask ? 255 : 0), transfer, 0x4680 | reg];
                // Reuse the first mask if its high bits already match the
                // seed. Otherwise only the high part of the literal matters.
                else if (x >= 0 && !lowWordOnly && copyAt == i - 1 && (left & ~mask) == (~value & ~mask))
                    words = [0x2000 | reg << 9 | x, transfer, 0x4680 | reg];
                else
                    words = [0x203C | reg << 9, (int)(~value >> 16), (ushort)~value, transfer, 0x4680 | reg];
            }
            // If a second AND already clips the result, or OR can set
            // all high bits, a subsequent pass can drop ANDI.L entirely.
            else if (extendedProof && (b == 0x200 && right == mask || right == ~mask && value == uint.MaxValue))
                return false;
            else if (kind == 0xA00 && value == mask && CanInvertBeforeClip())
                words = [(mask == 255 ? 0x4600 : 0x4640) | reg, 0x0280 | reg, 0, (int)mask];
            else if (kind == 0xA00 && value == uint.MaxValue)
                words = [0x0280 | reg, 0, (int)mask, 0x4680 | reg];
            else if (src >= 0 && kind != 0x200)
                words = [0x0280 | reg, 0, (int)mask,
                    kind == 0 ? 0x8080 | reg << 9 | src : 0xB180 | src << 9 | reg];
            else return false;
        }
        int saved = end - first.Offset - 2 * words.Count;
        // A later pass may remove the ANDI entirely or reuse a mask
        // already in a register. Keep the cheaper of those alternatives.
        if (saved <= 0 ||
            saved < clip.Length - 2 && TryPlanValueEdit(code, clipAt, flow, out _) ||
            saved <= clip.Length && (Fits(clipAt) || CanNarrowBeforeClip())) return false;
        return !RisksLoopPadding(end, saved) && ReplaceRegisterSequence(first.Offset, end, words, null);

        bool CanSeedPartialCopy(out int at)
        {
            at = i - 1;
            // A shared mask may be materialized between the copy and
            // the first logical operation. Only absorb a private load.
            if (x == y && at > 0 && flow.TryGetFacts(last.Offset, out var facts) &&
                (facts.LiveDataAfter & (1 << y)) == 0)
            {
                if (code[at].Opcode == (0x203C | y << 9)) at--;
                else if (at >= 2 && (code[at].Opcode & 0xFF3F) == (0x4600 | y) &&
                    (code[at].Opcode & 0xC0) != 0xC0 &&
                    (code[at - 1].Opcode & 0xFF00) == (0x7000 | y << 9)) at -= 2;
            }
            if (at < 0) return false;
            var move = code[at];
            int input = move.Opcode & 7, width = DataMoveWidth(move.Opcode);
            // The unsigned conversion discards the rest of a wider copy.
            // MOVE.B cannot read an address register.
            if (width < (mask == 255 ? 1 : 2) || (move.Opcode >> 9 & 7) != reg ||
                (move.Opcode & 0x30) != 0 || !CanRewriteRegisterWindow(code, at, i, flow)) return false;
            if ((move.Opcode & 8) != 0) return mask == 65535;
            return input != reg && input != x && input != y &&
                !flow.GetDataValueBefore(move.Offset, input).IsExact(out _);
        }

        bool CanInvertBeforeClip()
        {
            // Bounded cleanup can leave a long literal in the preheader
            // if either operand needs more than a MOVEQ.
            if (_rewriteBudget != int.MaxValue && (lowWordOnly || !FitsMoveQ(left) || !FitsMoveQ(right))) return false;

            // Dropping a hoisted all-ones operand can trade a MOVEQ
            // for a slower loop alignment NOP on the 68020.
            return _cpu != M68kCpuTarget.M68020 || ((left & mask) != mask && (right & mask) != mask) ||
                !_assembler.HasRequestedAlignmentInRange(code[0].Offset, first.Offset + 1);
        }

        // On the 68000 narrowing the preceding operation to a word
        // can also make the conversion redundant. Keep both options.
        bool CanNarrowBeforeClip() => _cpu == M68kCpuTarget.M68000 && clipAt > 0 &&
            (code[clipAt - 1].Opcode & 0xC0) == 0x80 &&
            Logical(code[clipAt - 1], reg, out _, out _) && Fits(clipAt - 1);

        bool Fits(int at) => ProvesBits(code, flow, at, reg, ~mask, 0) ||
            BoundsBefore(code, at, flow, reg).High <= mask;

        static bool Logical(M68kEmittedInstruction op, int reg, out int kind, out int src)
        {
            int word = op.Opcode;
            kind = (word & 0xF138) switch { 0x8000 => 0, 0xC000 => 0x200, 0xB100 => 0xA00, _ => -1 };
            int high = word >> 9 & 7, low = word & 7;
            src = kind == 0xA00 ? high : low;
            return op.Length == 2 && kind >= 0 && src != reg && (kind == 0xA00 ? low : high) == reg;
        }

        // Verify the needed bits at each reaching definition, including
        // all back edges. An alternate entry can bypass the literal.
        bool Literal(int source, out uint expected)
        {
            expected = 0;
            var pending = new Stack<int>();
            var seen = new HashSet<int>();
            pending.Push(i);
            bool defined = false;
            while (pending.TryPop(out int at))
            {
                if (!seen.Add(at)) continue;
                var incoming = flow.PredecessorsOf(at);
                if (seen.Count > 32 || at == 0 || incoming.Count == 0 ||
                    !HasOnlyLocalEntries(code[at], code, incoming)) return false;
                foreach (int p in incoming)
                {
                    var op = code[p];
                    if (!op.IsDecoded || HasInternalLabel(op) ||
                        _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                        !flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier) return false;
                    if ((facts.Effects.DefinesData & (1 << source)) == 0)
                    {
                        pending.Push(p);
                        continue;
                    }
                    if (!PlainOperand(op)) return false;
                    if (!ReadMask(p, source, out uint literal)) return false;
                    if (defined && expected != literal) return false;
                    expected = literal;
                    defined = true;
                }
            }
            return defined;
        }

        bool ReadMask(int p, int source, out uint literal)
        {
            var op = code[p];
            literal = 0;
            if ((op.Opcode & 0xFF00) == (0x7000 | source << 9))
                literal = unchecked((uint)(sbyte)op.Opcode);
            else if (op.Opcode == (0x203C | source << 9))
                literal = op.ExtensionLong;
            else if (source != y && op.Opcode == (0x303C | source << 9))
            {
                // Only the first operand is truncated. Its unknown
                // high word cannot supply a longword mask later.
                literal = op.ExtensionWord;
                lowWordOnly = true;
            }
            else if (p > 0 && (code[p - 1].Opcode & 0xFF00) == (0x7000 | source << 9) &&
                CanRewriteRegisterWindow(code, p - 1, p, flow))
            {
                uint seed = unchecked((uint)(sbyte)code[p - 1].Opcode);
                if ((op.Opcode & 0xFF3F) == (0x4600 | source) && (op.Opcode & 0xC0) != 0xC0)
                    literal = seed ^ WidthMask(1 << (op.Opcode >> 6 & 3));
                else if (op.Opcode == (0x4840 | source))
                {
                    composedMask = true;
                    literal = (seed << 16) | (seed >> 16);
                }
                else if ((op.Opcode & 0xF0FF) == (0x5040 | source))
                {
                    // ADDQ.W and SUBQ.W preserve the high word.
                    composedMask = true;
                    int delta = ImmediateShiftCount(op.Opcode);
                    if ((op.Opcode & 0x100) != 0) delta = -delta;
                    literal = (seed & 0xFFFF0000u) | unchecked((ushort)((int)seed + delta));
                }
                else return false;
            }
            else
            {
                // A shared long literal can feed a copy or its complement.
                bool invert = op.Opcode == (0x4680 | source);
                int copy = invert ? p - 1 : p;
                if (copy <= 0 || (code[copy].Opcode & 0xFFF8) != (0x2000 | source << 9) ||
                    code[copy - 1].Opcode != (0x203C | (code[copy].Opcode & 7) << 9) ||
                    !CanRewriteRegisterWindow(code, copy - 1, p, flow)) return false;
                composedMask = true;
                literal = code[copy - 1].ExtensionLong ^ (invert ? uint.MaxValue : 0u);
            }
            return true;
        }
    }

    // An unsigned conversion may move the input to a temporary
    // while the result register is reused for a literal. Do both
    // masks in the input register if the temporary dies here.
    private bool TryFoldTruncatedLogic(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 4 >= code.Count || (code[i].Opcode & 0xF100) != 0x7000) return false;
        int temp = code[i].Opcode >> 9 & 7, move = code[i + 1].Opcode;
        int reg = move & 7;
        if (temp == reg) return false;
        uint input;
        if ((move & 0xDFF8) == (0x1000 | temp << 9) && (code[i].Opcode & 255) == 0)
            input = (move & 0x2000) == 0 ? 255u : 65535u;
        else if (move == (0xC040 | temp << 9 | reg))
            input = unchecked((ushort)(sbyte)code[i].Opcode);
        else return false;
        var seed = code[i + 2];
        uint constant;
        if ((seed.Opcode & 0xFF00) == (0x7000 | reg << 9))
            constant = unchecked((uint)(sbyte)seed.Opcode);
        else if (seed.Opcode == (0x303C | reg << 9) && seed.Length == 4)
            constant = seed.ExtensionWord;
        else return false;

        int next = i + 3;
        bool added = (code[next].Opcode & 0xF1FF) == (0x5040 | reg);
        if (added)
        {
            if (++next + 1 >= code.Count) return false;
            constant = unchecked(constant + (uint)ImmediateShiftCount(code[next - 1].Opcode));
        }
        int op = code[next].Opcode;
        var mask = code[next + 1];
        int pair = reg << 9 | temp;
        int kind = op == (0x8040 | pair) ? 0 : op == (0xC040 | pair) ? 0x200 :
            op == (0xB140 | temp << 9 | reg) ? 0xA00 : -1;
        int end = mask.Offset + mask.Length;
        if (kind < 0 || mask.Opcode != (0x0280 | reg) || mask.Length != 6 ||
            mask.ExtensionLong is not (255 or 65535) ||
            !CanRewriteRegisterWindow(code, i, next + 1, flow) || !flow.TryGetFacts(mask.Offset, out var output) ||
            (output.LiveDataAfter & (1 << temp)) != 0 ||
            IsDataRegisterReadBeforeOverwrite(code, next + 2, temp, flow) ||
            added && ((output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0 ||
                !CanDiscardFlags(code, next + 2, end, flow))) return false;

        // A nonnegative MOVEQ already clears the high word. The
        // existing narrow operation can often stand on its own.
        if (kind != 0x200 && (ushort)constant <= 127) return false;
        constant &= mask.ExtensionLong;
        input &= mask.ExtensionLong;
        if (kind == 0x200) input &= constant;
        List<int> words = input <= 127
            ? [0x7000 | temp << 9 | (int)input, 0xC080 | reg << 9 | temp]
            : [0x0280 | reg, 0, (int)input];
        if (kind != 0x200 && constant != 0)
        {
            // The final ANDI.L always cleared N. Preserve it when
            // the sign bit of the word result could differ.
            bool longMask = ((input | constant) & 0x8000) != 0 &&
                ((output.LiveConditionsAfter & M68kConditionCodeSet.Negative) != 0 ||
                    !CanDiscardFlags(code, next + 2, end, flow, M68kConditionCodeSet.Negative));
            bool retest = longMask && _cpu == M68kCpuTarget.M68000;
            words.Add(kind | (longMask && !retest ? 0x80 : 0x40) | reg);
            if (longMask && !retest) words.Add(0);
            words.Add((int)constant);
            if (retest) words.Add(0x4A80 | reg);
        }
        return !RisksLoopPadding(end, end - code[i].Offset - words.Count * 2) &&
            ReplaceRegisterSequence(code[i].Offset, end, words, null);
    }

    // A literal may be encoded directly or staged through MOVEQ. The
    // register form of EOR reverses the operand fields used by AND/OR.
    private readonly record struct ConstantStep(int Kind, uint Value, int Source, int Destination, int Scratch, int Last);

    private static bool TryReadConstantStep(IReadOnlyList<M68kEmittedInstruction> code, int i,
        out ConstantStep step)
    {
        step = default;
        if (i >= code.Count) return false;
        var load = code[i];
        if ((load.Opcode & 0xF100) != 0x7000)
        {
            if (!DecodeImmediate(load, out int op, out uint literal)) return false;
            step = new(op, literal, load.Opcode & 7, load.Opcode & 7, -1, i);
            return true;
        }

        if (load.Length != 2 || i + 1 >= code.Count || code[i + 1].Length != 2) return false;
        int word = code[i + 1].Opcode;
        if ((word & 0xC0) == 0xC0) return false;
        int kind = (word & 0xF138) switch
        {
            0x8000 => 0, 0xC000 => 0x200, 0xB100 => 0xA00,
            0xD000 or 0x9000 => 0x600, _ => -1
        };
        if (kind < 0) return false;
        int temp = load.Opcode >> 9 & 7;
        int src = word & 7, dst = word >> 9 & 7;
        if (kind == 0xA00) (dst, src) = (src, dst);
        // A commutative long operation may accumulate into the
        // literal register. For shorter writes its upper lanes would
        // come from the literal instead of the incoming data.
        if (src == dst || src != temp && (dst != temp || (word & 0xC0) != 0x80 ||
            (word & 0xF000) == 0x9000)) return false;
        uint value = unchecked((uint)(sbyte)load.Opcode);
        if ((word & 0xF000) == 0x9000) value = unchecked(0u - value);
        step = new(kind, value, src == temp ? dst : src, dst, temp, i + 1);
        return true;
    }

    private const int LiteralResult = -1;

    // Evaluate each output bit for both possible input bits. Two masks
    // can also give a constant, including a partial-register write.
    private static bool TryCombineLogic(int leftOp, uint left, int rightOp, uint right, uint mask,
        out int kind, out uint value)
    {
        uint zero = Apply(rightOp, Apply(leftOp, 0, left), right) & mask;
        uint ones = Apply(rightOp, Apply(leftOp, mask, left), right) & mask;
        if (zero == ones) (kind, value) = (LiteralResult, zero);
        else if (zero == 0) (kind, value) = (0x200, ones);
        else if (ones == mask) (kind, value) = (0, zero);
        else if ((ones ^ zero) == mask) (kind, value) = (0xA00, zero);
        else { kind = 0; value = 0; return false; }
        return true;

        static uint Apply(int operation, uint input, uint operand) => operation switch
        {
            0 => input | operand,
            0x200 => input & operand,
            _ => input ^ operand
        };
    }

    private static bool FitsMoveQ(uint value) => unchecked((int)value) is >= sbyte.MinValue and <= sbyte.MaxValue;

    private static int LiteralOpcode(int size, int reg, uint value, out int length)
    {
        length = 2;
        if (size == 2 && FitsMoveQ(value))
            return 0x7000 | reg << 9 | (byte)value;
        if (value == 0) return 0x4200 | size << 6 | reg;
        length = size == 2 ? 6 : 4;
        return (size switch { 0 => 0x103C, 1 => 0x303C, _ => 0x203C }) | reg << 9;
    }

    private bool TryFoldStagedImmediates(IReadOnlyList<M68kEmittedInstruction> code,
        int i, M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count ||
            (code[i].Opcode & 0xF100) != 0x7000 && (code[i + 1].Opcode & 0xF100) != 0x7000 ||
            !TryReadConstantStep(code, i, out var a) ||
            !TryReadConstantStep(code, a.Last + 1, out var b) ||
            a.Destination != b.Source || (a.Kind == 0x600) != (b.Kind == 0x600) ||
            !CanRewriteRegisterWindow(code, i, b.Last, flow) ||
            !flow.TryGetFacts(code[b.Last].Offset, out var facts)) return false;
        int next = b.Last + 1;
        bool Observed(int temp) => temp >= 0 && temp != b.Destination && ((facts.LiveDataAfter & (1 << temp)) != 0 ||
            IsDataRegisterReadBeforeOverwrite(code, next, temp, flow));
        if (Observed(a.Scratch) || Observed(b.Scratch) || Observed(a.Destination)) return false;

        int start = code[i].Offset, end = code[b.Last].Offset + code[b.Last].Length;
        int reg = b.Destination, temp = a.Scratch >= 0 && a.Scratch != reg ? a.Scratch :
            b.Scratch >= 0 && b.Scratch != reg ? b.Scratch : a.Destination;
        int leftSize = code[a.Last].Opcode >> 6 & 3, size = code[b.Last].Opcode >> 6 & 3;
        uint mask = WidthMask(1 << size);
        int kind;
        uint value;
        if (a.Kind == 0x600)
        {
            const M68kConditionCodeSet changed = M68kConditionCodeSet.Carry |
                M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Extend;
            if (leftSize != size || (facts.LiveConditionsAfter & changed) != 0 ||
                !CanDiscardFlags(code, next, end, flow, changed)) return false;
            kind = a.Kind;
            value = unchecked(a.Value + b.Value) & mask;
        }
        else
        {
            // Higher lanes outside the first operation pass through.
            // A narrower last operation cannot hide a prior high write.
            uint bits = WidthMask(1 << leftSize);
            uint left = a.Kind == 0x200 ? a.Value | ~bits : a.Value & bits;
            if (((a.Kind == 0x200 ? ~left : left) & ~mask) != 0 ||
                !TryCombineLogic(a.Kind, left, b.Kind, b.Value, mask, out kind, out value)) return false;
        }

        if (kind == LiteralResult)
        {
            int op = LiteralOpcode(size, reg, value, out int length);
            return Commit(length == 2 ? [op] : Immediate(op));
        }
        int operand = size << 6 | reg;
        if (value == (kind == 0x200 ? mask : 0)) return Commit([0x4A00 | operand]);
        // If the result has its own register, the combined constant
        // can start that register directly. No separate copy is needed.
        if (size == 2 && reg != a.Source && FitsMoveQ(value))
        {
            int pair = reg << 9 | a.Source;
            int word = kind switch
            {
                0 => 0x8080 | pair, 0x200 => 0xC080 | pair,
                0xA00 => 0xB180 | a.Source << 9 | reg,
                _ => 0xD080 | pair
            };
            return Commit([0x7000 | reg << 9 | (byte)value, word], copy: false);
        }
        if (kind == 0xA00 && value == mask) return Commit([0x4600 | operand]);
        uint negative = unchecked(0u - value) & mask;
        if (kind == 0x600 && Math.Min(value, negative) <= 8)
            return Commit([(value <= 8 ? 0x5000 : 0x5100) | (int)(Math.Min(value, negative) & 7) << 9 | operand]);

        // When NZ are dead, a word immediate beats a long register
        // operation on the 68000. CLR/NOT can be even smaller. If NZ
        // describe the full result keep TST, unless a single long
        // immediate is faster on the 040/060.
        uint changes = (kind == 0x200 ? ~value : value) & mask;
        bool early = _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
        if (kind != 0x600 && size > 0 && changes <= 65535)
        {
            const M68kConditionCodeSet nz = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
            bool test = (facts.LiveConditionsAfter & nz) != 0 || !CanDiscardFlags(code, next, end, flow, nz);
            if (kind is 0x200 or 0xA00 && (changes == 255 || changes == 65535 && size == 2))
            {
                int narrow = (kind == 0x200 ? 0x4200 : 0x4600) | (changes == 255 ? 0 : 64) | reg;
                if (!test) return Commit([narrow]);
                if (early || leftSize < size && a.Kind == kind && (a.Value & WidthMask(1 << leftSize)) ==
                    (kind == 0x200 ? 0 : changes))
                    return Commit([narrow, 0x4A00 | operand]);
            }
            if (!test && size == 2) return Commit([kind | 0x40 | reg, (ushort)value]);
        }

        // Keep the four-byte staging form when removing a redundant
        // mask would leave that form anyway. For other long immediates
        // the 040 and 060 prefer one instruction. Only reuse a scratch
        // register already overwritten in the original sequence.
        bool alreadyStaged = a.Scratch >= 0 && a.Kind == kind && a.Value == value ||
            b.Scratch >= 0 && b.Kind == kind && b.Value == value;
        if (size == 2 && temp != reg &&
            (early || alreadyStaged) &&
            (FitsMoveQ(value) || kind == 0x600 && value == 128))
        {
            int pair = reg << 9 | size << 6 | temp;
            int word = kind switch
            {
                0 => 0x8000 | pair, 0x200 => 0xC000 | pair,
                0xA00 => 0xB100 | temp << 9 | operand,
                _ => (value == 128 ? 0x9000 : 0xD000) | pair
            };
            return Commit([0x7000 | temp << 9 | (byte)value, word]);
        }
        if (kind != 0x600 && size == 2 && changes <= 65535 && _cpu == M68kCpuTarget.M68000)
            return Commit([kind | 0x40 | reg, (ushort)value, 0x4A80 | reg]);
        if (kind == 0xA00 && size == 2 && ~changes <= 65535 && _cpu == M68kCpuTarget.M68000)
            return Commit([0x0A40 | reg, (ushort)~value, 0x4680 | reg]);
        return Commit(Immediate(kind | operand));

        List<int> Immediate(int op) => size == 2
            ? [op, (int)(value >> 16), (ushort)value] : [op, (ushort)value];

        bool Commit(List<int> words, bool copy = true)
        {
            if (copy && reg != a.Source && (size != 2 || kind != LiteralResult))
            {
                if (words is [var test] && test == (0x4A80 | reg)) words.Clear();
                words.Insert(0, 0x2000 | reg << 9 | a.Source);
            }
            return !RisksLoopPadding(end, end - start - words.Count * 2) &&
                ReplaceRegisterSequence(start, end, words, null);
        }
    }

    private bool TryFoldImmediateChain(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        // The 68000 can already have materialized the first mask
        // with MOVEQ. The second MOVEQ must replace that same register.
        if ((first.Opcode & 0xF100) == 0x7000 && i + 3 < code.Count &&
            (code[i + 2].Opcode & 0xFF00) == (first.Opcode & 0xFF00))
        {
            int temp = first.Opcode >> 9 & 7;
            int word = code[i + 1].Opcode;
            if ((word & 0xF1FF) == (0xC080 | temp) && (word >> 9 & 7) != temp &&
                CanFoldOperands(first, code[i + 1]) &&
                TryDropMaskedBits(code, i, i + 2, flow, ~unchecked((uint)(sbyte)first.Opcode))) return true;
        }
        if ((first.Opcode & 0xFFF8) is 0x0840 or 0x0880 or 0x08C0 && first.Length == 4)
            return TryDropMaskedBits(code, i, i + 1, flow, 1u << (first.ExtensionWord & 31));
        if (!DecodeImmediate(first, out int kind, out uint left)) return false;
        int reg = first.Opcode & 7, firstSize = first.Opcode >> 6 & 3;
        uint firstMask = firstSize switch { 0 => 255, 1 => 65535, _ => uint.MaxValue };
        for (int j = i + 1; j < code.Count && j <= i + 3; j++)
        {
            var last = code[j];
            if (!CanFoldOperands(code[j - 1], last)) break;
            // Independent MOVE.L and MOVEA.L neither read CCR nor modify X.
            if ((last.Opcode & 0xF1F0) is 0x2000 or 0x2040 &&
                (last.Opcode & 15) != reg && ((last.Opcode & 64) != 0 || (last.Opcode >> 9 & 7) != reg))
                continue;
            if (kind != 0x600 && TryDropMaskedBits(code, i, j, flow, (kind == 0x200 ? ~left : left) & firstMask))
                return true;
            int size = firstSize;
            uint mask = firstMask;
            int finalSize = last.Opcode >> 6 & 3;
            if (reg != (last.Opcode & 7) || !DecodeImmediate(last, out int other, out uint right) ||
                !flow.TryGetFacts(last.Offset, out var facts)) break;
            if (size != finalSize)
            {
                // A narrower logical operation leaves higher bits alone.
                // Extend its mask with the identity for those bits before
                // combining at the final width, including byte to word.
                if (size > finalSize || kind == 0x600 || other == 0x600) break;
                left = kind == 0x200 ? left | ~firstMask : left & firstMask;
                mask = finalSize == 1 ? ushort.MaxValue : uint.MaxValue;
                size = finalSize;
            }

            var live = facts.LiveConditionsAfter;
            // The final sign and zero agree even when the intermediate wraps.
            if (kind == 0x600 && (live & (M68kConditionCodeSet.Carry |
                M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Extend)) != 0) break;
            uint value;
            int resultKind = kind;
            if (kind == 0x600 || other == 0x600)
            {
                if (kind != other) break;
                value = unchecked(left + right) & mask;
            }
            else
            {
                if (!TryCombineLogic(kind, left, other, right, mask, out resultKind, out value)) break;
            }
            int length = size == 2 ? 6 : 4;
            int opcode = resultKind | size << 6 | reg;
            uint negative = unchecked(0u - value) & mask;
            if (resultKind == LiteralResult)
                opcode = LiteralOpcode(size, reg, value, out length);
            else if (value == (resultKind == 0x200 ? mask : 0) &&
                (live & (kind == 0x600 ? M68kConditionCodeSet.All :
                    M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend)) == 0)
                length = 0;
            else if (resultKind == 0xA00 && value == mask)
            {
                length = 2;
                opcode = 0x4600 | size << 6 | reg;
            }
            else if (kind == 0x600 && (value is >= 1 and <= 8 || negative is >= 1 and <= 8))
            {
                length = 2;
                opcode = (value <= 8 ? 0x5000 : 0x5100) |
                    (int)(Math.Min(value, negative) & 7) << 9 | size << 6 | reg;
            }
            // Never expand two quick operations into a larger immediate.
            if (length > last.Length ||
                !CanFoldAcrossUnreferencedIlLabels(first.Offset, last.Offset + last.Length)) break;
            MoveLabelsToOffset(first.Offset + 1, last.Offset + last.Length, first.Offset);
            if (length > 0) _buffer.WriteWord(last.Offset, opcode);
            if (length == 6) _buffer.WriteWord(last.Offset + 2, (int)(value >> 16));
            if (length >= 4) _buffer.WriteWord(last.Offset + length - 2, (ushort)value);
            if (length < last.Length) _buffer.RemoveBytes(last.Offset + length, last.Length - length);
            _buffer.RemoveBytes(first.Offset, first.Length);
            return true;
        }
        if (kind == 0xA00 && (left & firstMask) == firstMask && first.Length > 2 && PlainOperand(first) &&
            CanFoldAcrossUnreferencedIlLabels(first.Offset, first.Offset + first.Length))
        {
            _buffer.WriteWord(first.Offset, 0x4600 | firstSize << 6 | reg);
            _buffer.RemoveBytes(first.Offset + 2, first.Length - 2);
            return true;
        }
        return false;
    }

    private static bool DecodeImmediate(M68kEmittedInstruction op, out int kind, out uint value)
    {
        kind = op.Opcode & 0xFF00;
        value = 0;
        int size = op.Opcode >> 6 & 3;
        if ((op.Opcode & 0x38) != 0 || size == 3) return false;
        if (kind == 0x4600 && op.Length == 2)
        {
            kind = 0xA00;
            value = uint.MaxValue;
            return true;
        }
        if ((op.Opcode >> 12) == 5 && op.Length == 2)
        {
            value = (uint)(op.Opcode >> 9 & 7);
            if (value == 0) value = 8;
            if ((op.Opcode & 256) != 0) value = unchecked(0u - value);
            kind = 0x600;
            return true;
        }
        if (kind is not (0 or 0x200 or 0x400 or 0x600 or 0xA00) ||
            op.Length != (size == 2 ? 6 : 4)) return false;
        value = size == 2 ? op.ExtensionLong : op.ExtensionWord;
        if (kind == 0x400)
        {
            value = unchecked(0u - value);
            kind = 0x600;
        }
        return true;
    }

    // Allocation may expose a short constant calculation that crosses
    // partial writes and copies. Every overwritten bit must be known.
    // Untouched high bits still belong to the incoming register.
    private bool TryFoldRegisterConstants(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var seed = code[i];
        if ((seed.Opcode & 0xF100) != 0x7000 &&
            (seed.Opcode & 0xF1FF) is not (0x103C or 0x303C or 0x203C)) return false;
        Span<uint> values = stackalloc uint[8];
        Span<uint> masks = stackalloc uint[8];
        masks.Clear();
        values.Clear();
        int written = 0, end = 0, reg = 0;
        bool setsExtend = false;
        uint value = 0, mask = 0;
        for (int j = i; j < code.Count && j < i + 32; j++)
        {
            var op = code[j];
            if (j == i ? !PlainOperand(op) : !CanFoldOperands(code[j - 1], op)) break;
            if (!flow.TryGetFacts(op.Offset, out var facts) || !facts.Effects.CanRemoveWhenOutputsDead ||
                !EvaluateRegisterOperation(op, values, masks, out int dst, out uint bits, out uint result) ||
                facts.Effects.DefinesData != (1 << dst)) break;
            values[dst] = (values[dst] & ~bits) | (result & bits);
            masks[dst] |= bits;
            written |= 1 << dst;
            setsExtend |= (facts.Effects.WritesConditions & M68kConditionCodeSet.Extend) != 0;
            int live = facts.LiveDataAfter & written;
            if (j == i || !System.Numerics.BitOperations.IsPow2((uint)live)) continue;

            int output = System.Numerics.BitOperations.TrailingZeroCount((uint)live);
            // MULU.W and MULS.W set NZVC on the long result exactly
            // like MOVE.L. A literal of the same size still removes a
            // multiply and can expose a short address displacement.
            bool product = dst == output && (op.Opcode & 0xF0C0) == 0xC0C0;
            if (!facts.ConditionsAreDeadAfter && (!product || setsExtend)) continue;
            int length = masks[output] != uint.MaxValue ? 4 :
                FitsMoveQ(values[output]) ? 2 : 6;
            int next = op.Offset + op.Length;
            int saved = next - seed.Offset - length;
            if (saved < 0 || saved == 0 && !product || RisksLoopPadding(next, saved) ||
                setsExtend && !CanDiscardFlags(code, j + 1, next, flow)) continue;
            (end, reg, mask, value) = (next, output, masks[output], values[output]);
        }
        if (end == 0 || _assembler.HasRequestedAlignmentInRange(seed.Offset + 1, end) ||
            !CanFoldAcrossUnreferencedIlLabels(seed.Offset, end)) return false;

        int dest = reg << 9;
        List<int> words = mask switch
        {
            255 => [0x103C | dest, (int)value],
            65535 => [0x303C | dest, (int)value],
            _ when FitsMoveQ(value) => [0x7000 | dest | (int)(value & 255)],
            _ => [0x203C | dest, (int)(value >> 16), (int)(value & 65535)]
        };
        return ReplaceRegisterSequence(seed.Offset, end, words, null, allowEqualSize: true);
    }

    // A raw RTS may expose flags even if no instruction in the current
    // stream reads them. Follow both sides of small forward diamonds.
    // Every reachable path must overwrite them or end at a return with
    // an explicit contract. Reject loops and out-of-scope edges.
    private bool CanDiscardFlags(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int offset, M68kInstructionDataflow flow,
        M68kConditionCodeSet flags = M68kConditionCodeSet.Extend)
    {
        if (first >= code.Count || code[first].Offset != offset) return false;
        uint pending = 1;
        while (pending != 0)
        {
            int i = first + System.Numerics.BitOperations.TrailingZeroCount(pending);
            pending &= pending - 1;
            var op = code[i];
            if (!op.IsDecoded || !flow.TryGetFacts(op.Offset, out var facts) ||
                (facts.Effects.ReadsConditions & flags) != 0) return false;
            if (op.Kind == M68kInstructionKind.Return)
            {
                if (!_assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
                continue;
            }
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (op.ExternalTarget || HasControlTransferAddend(op) || op.TargetOffset is not int at ||
                    GetCallTargetInstructions(at, out _) is not { } callee ||
                    !TryGetInstructionIndex(callee, at, out _) ||
                    CallTargetReadsConditionsBeforeOverwrite(at, flags, callee)) return false;
                continue;
            }
            if (op.Kind == M68kInstructionKind.Normal)
            {
                if (facts.Effects.IsBarrier) return false;
                if ((facts.Effects.WritesConditions & flags) == flags) continue;
            }
            else if (op.Kind != M68kInstructionKind.ConditionalBranch ||
                (op.Opcode & 0xF000) != 0x6000 || op.TargetOffset is not int target ||
                !TryGetInstructionIndex(code, target, out int index) || index <= i || index - first >= 32)
                return false;
            else pending |= 1u << (index - first);
            if (i + 1 >= code.Count || i + 1 - first >= 32 ||
                code[i + 1].Offset != op.Offset + op.Length) return false;
            pending |= 1u << (i + 1 - first);
        }
        return true;
    }

    private bool EvaluateRegisterOperation(M68kEmittedInstruction op,
        ReadOnlySpan<uint> values, ReadOnlySpan<uint> masks, out int dst, out uint bits, out uint result)
    {
        int word = op.Opcode, src = word & 7, size = word >> 6 & 3;
        dst = word >> 9 & 7;
        bits = uint.MaxValue;
        result = 0;
        if ((word & 0xF100) == 0x7000)
        {
            result = unchecked((uint)(sbyte)word);
            return true;
        }
        int width = DataMoveWidth(word);
        if (width != 0)
        {
            bits = WidthMask(width);
            if ((word & 63) == 0x3C) result = width == 4 ? op.ExtensionLong : op.ExtensionWord;
            else if ((word & 0x38) == 0 && masks[src] >= bits) result = values[src];
            else return false;
            return true;
        }
        int kind = word & 0xFFF8;
        if (kind is 0x4880 or 0x48C0 or 0x49C0 or 0x4840)
        {
            if (kind == 0x49C0 && _cpu == M68kCpuTarget.M68000) return false;
            dst = src;
            if (kind == 0x4880) bits = 65535;
            if (masks[src] < (kind == 0x4840 ? uint.MaxValue : kind == 0x48C0 ? 65535u : 255u)) return false;
            result = kind switch
            {
                0x4840 => System.Numerics.BitOperations.RotateLeft(values[src], 16),
                0x48C0 => unchecked((uint)(short)values[src]),
                _ => unchecked((uint)(sbyte)values[src])
            };
            return true;
        }
        bool immediateProduct = (word & 0xF0FF) == 0xC0FC && op.Length == 4;
        if ((word & 0xF0F8) == 0xC0C0 || immediateProduct)
        {
            if (masks[dst] < 65535 || !immediateProduct && masks[src] < 65535) return false;
            uint factor = immediateProduct ? op.ExtensionWord : values[src];
            result = (word & 0x100) == 0
                ? unchecked((uint)(ushort)values[dst] * (ushort)factor)
                : unchecked((uint)((short)values[dst] * (short)factor));
            return true;
        }
        if (size == 3) return false;
        bits = WidthMask(1 << size);
        if (DecodeImmediate(op, out int operation, out uint operand))
        {
            dst = src;
        }
        else if ((word & 0xF138) is 0xD000 or 0x9000 or 0x8000 or 0xC000 or 0xB100)
        {
            if ((word & 0xF000) == 0xB000) (src, dst) = (dst, src);
            if (masks[src] < bits) return false;
            operand = values[src];
            operation = (word & 0xF000) switch
            {
                0x8000 => 0, 0xC000 => 0x200, 0x9000 => 0x400, 0xD000 => 0x600, _ => 0xA00
            };
        }
        else if ((word & 0xF030) == 0xE000)
        {
            dst = src;
            int count = ImmediateShiftCount(word);
            uint input = values[dst] & bits;
            if ((word & 0x100) != 0) result = input << count;
            else if ((word & 8) != 0) result = input >> count;
            else
            {
                int sign = 32 - (8 << size);
                result = unchecked((uint)((int)(input << sign) >> sign >> count));
            }
            return masks[dst] >= bits;
        }
        else if ((word & 0xFF38) == 0x4400)
        {
            dst = src;
            result = unchecked(0u - values[dst]);
            return masks[dst] >= bits;
        }
        else return false;
        if (masks[dst] < bits) return false;
        result = operation switch
        {
            0 => values[dst] | operand,
            0x200 => values[dst] & operand,
            0x400 => unchecked(values[dst] - operand),
            0x600 => unchecked(values[dst] + operand),
            _ => values[dst] ^ operand
        };
        return true;
    }
}
