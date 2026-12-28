/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    private static int ImmediateShiftCount(int opcode) =>
        (opcode >> 9 & 7) is 0 ? 8 : opcode >> 9 & 7;

    // The last bit shifted out is in C. BTST sets Z to its inverse.
    private bool TryReuseShiftCarry(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i == 0 || i + 2 >= code.Count) return false;
        var copy = code[i - 1];
        var shift = code[i];
        var test = code[i + 1];
        var use = code[i + 2];
        int reg = shift.Opcode & 7, saved = test.Opcode & 7;
        if (saved == reg || test.Opcode != (0x0800 | saved) || test.Length != 4 ||
            (use.Opcode & 0x0E00) != 0x0600 || use.Offset != test.Offset + 4) return false;
        int count = ImmediateShiftCount(shift.Opcode);
        if (test.ExtensionWord != ((shift.Opcode & 256) == 0 ? count - 1 : 32 - count)) return false;
        bool branch = use.Kind == M68kInstructionKind.ConditionalBranch;
        if (branch ? (use.Opcode & 0xF000) != 0x6000 || !TryGetBranch(use.Offset, out _)
                   : (use.Opcode & 0xF0F8) != 0x50C0 || !PlainOperand(use)) return false;
        if (!use.IsDecoded || HasInternalLabel(use) || HasAddressFixup(use) ||
            _assembler.TryGetInstructionEffects(use.Offset, out _) ||
            !CanFoldOperands(copy, shift) || !CanFoldOperands(shift, test) ||
            !CanFoldAcrossUnreferencedIlLabels(copy.Offset, use.Offset + use.Length) ||
            _assembler.HasReturnAddressInRange(copy.Offset + 1, use.Offset + use.Length) ||
            !flow.TryGetFacts(use.Offset, out var facts) ||
            (facts.LiveConditionsAfter & M68kConditionCodeSet.Zero) != 0 ||
            !flow.TryGetFacts(test.Offset, out var tested)) return false;
        bool copiedOriginal = copy.Opcode == (0x2000 | saved << 9 | reg);
        if (!copiedOriginal && copy.Opcode != (0x2000 | reg << 9 | saved)) return false;
        bool dropCopy = copiedOriginal && (tested.LiveDataAfter & (1 << saved)) == 0;
        // EQ/NE become CC/CS. Keep the existing branch target and fixup.
        _buffer.WriteWord(use.Offset, use.Opcode ^ 0x0300);
        MoveLabelsToOffset(test.Offset, use.Offset, use.Offset);
        _buffer.RemoveBytes(test.Offset, 4);
        if (dropCopy) _buffer.RemoveBytes(copy.Offset, 2);
        return true;
    }

    // Compose longword rotations modulo 32. SWAP is a half turn. A
    // logical shift acts as a rotation only if every wrapped bit is zero.
    private bool TryComposeRotations(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        int reg = code[i].Opcode & 7, angle = 0, operations = 0;
        uint zeros = 0;
        bool rotate = false;
        for (int j = i; j < code.Count && j <= i + 4; j++)
        {
            var op = code[j];
            int word = op.Opcode, kind = word & 0xF0F8;
            bool swap = (word & 0xFFF8) == 0x4840;
            if (op.Length != 2 || !PlainOperand(op) ||
                (j != i && !CanFoldOperands(code[j - 1], op))) break;
            if (!swap && kind is not (0xE098 or 0xE088))
            {
                // A plain register move cannot observe the intermediate CCR
                // or change X. Keep the final flag producer after the move.
                if (j != i && ((word & 0xF1F8) == 0x2048 ||
                    (word & 0xF1F8) == 0x2000 && (word & 7) != reg && (word >> 9 & 7) != reg))
                    continue;
                break;
            }
            if ((word & 7) != reg) break;
            int count = swap ? 16 : ImmediateShiftCount(word);
            bool left = (word & 256) != 0;
            if (!swap && kind == 0xE088)
            {
                uint lost = left ? uint.MaxValue << (32 - count) : (1u << count) - 1;
                zeros |= System.Numerics.BitOperations.RotateRight(lost, angle);
            }
            else rotate = true;
            angle = (angle + (left ? count : -count)) & 31;
            operations++;
            if (!rotate || operations < 2 || (angle is > 8 and < 24 && angle != 16) ||
                !flow.TryGetFacts(op.Offset, out var facts)) continue;
            var live = facts.LiveConditionsAfter;
            if ((live & M68kConditionCodeSet.Carry) != 0 ||
                (zeros != 0 && ((live & M68kConditionCodeSet.Extend) != 0 ||
                    !ProvesBits(code, flow, i, reg, zeros, 0)))) continue;

            bool removeLast = angle == 0 && (live & ~M68kConditionCodeSet.Extend) == 0;
            int saved = 2 * (operations - (removeLast ? 0 : 1));
            if (RisksLoopPadding(op.Offset + 2, saved) ||
                !CanFoldAcrossUnreferencedIlLabels(code[i].Offset, op.Offset + 2)) continue;
            int replacement = angle switch
            {
                0 => 0x4A80,
                16 => 0x4840,
                <= 8 => 0xE198 | (angle & 7) << 9,
                _ => 0xE098 | ((32 - angle) & 7) << 9
            };
            if (!removeLast) _buffer.WriteWord(op.Offset, replacement | reg);
            for (int k = removeLast ? j : j - 1; k >= i; k--)
            {
                var old = code[k];
                if ((old.Opcode & 0xF1F8) is 0x2000 or 0x2048) continue;
                MoveLabelsToOffset(old.Offset, old.Offset + 2, old.Offset + 2);
                _buffer.RemoveBytes(old.Offset, 2);
            }
            return true;
        }
        return false;
    }

    // Trace the one bit observed by ANDI's Z back to the original operand.
    // BTST preserves the other flags and leaves the shifted value uncomputed.
    private bool TryFoldExtractedBit(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var shift = code[i];
        var test = code[i + 1];
        int op = shift.Opcode, reg = op & 7, size = op >> 6 & 3;
        int kind = op & 0xF138;
        if (size == 3 || kind is not (0xE000 or 0xE008 or 0xE108 or 0xE018 or 0xE118 or 0xE028) ||
            (test.Opcode & 0xFF3F) != (0x0200 | reg) || (test.Opcode & 0xC0) == 0xC0 ||
            !CanFoldOperands(shift, test) || !flow.TryGetFacts(test.Offset, out var facts) ||
            (facts.LiveDataAfter & (1 << reg)) != 0 ||
            facts.LiveConditionsAfter != M68kConditionCodeSet.Zero) return false;
        int width = 1 << (test.Opcode >> 6 & 3);
        uint mask = (width == 4 ? test.ExtensionLong : test.ExtensionWord) & WidthMask(width);
        if (!System.Numerics.BitOperations.IsPow2(mask)) return false;
        int bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
        int bits = 8 << size;
        if (bit >= bits) return false;
        bool dynamicCount = kind == 0xE028;
        int index = op >> 9 & 7;
        if (dynamicCount)
        {
            // Register LSR uses six count bits, register BTST uses five.
            if (bits != 32 || bit != 0 || index == reg || !ProvesBits(code, flow, i, index, 32, 0))
                return false;
        }
        else
        {
            int count = ImmediateShiftCount(op);
            bit += (op & 0x100) == 0 ? count : -count;
            if (kind is 0xE018 or 0xE118) bit &= bits - 1;
            else if (kind == 0xE000) bit = Math.Min(bit, bits - 1);
            else if (bit < 0 || bit >= bits) return false;
        }

        int begin = shift.Offset, end = test.Offset + test.Length, source = reg;
        if (i > 0 && (code[i - 1].Opcode & 0xFFF8) == (0x2000 | reg << 9) &&
            CanFoldOperands(code[i - 1], shift))
        {
            begin = code[i - 1].Offset;
            source = code[i - 1].Opcode & 7;
        }
        if (!CanFoldAcrossUnreferencedIlLabels(begin, end) ||
            _assembler.HasRequestedAlignmentInRange(begin + 1, end) ||
            RisksLoopPadding(end, end - begin - (dynamicCount ? 2 : 4))) return false;
        return ReplaceRegisterSequence(begin, end,
            dynamicCount ? [0x0100 | index << 9 | source] : [0x0800 | source, bit], null);
    }

    // Combine immediate shifts or consume a staged count. Only the low
    // six bits of a register count participate. MOVEQ preserves X.
    private bool TryFoldShiftCount(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var load = code[i];
        var shift = code[i + 1];
        int op = shift.Opcode, reg = op & 7, temp = load.Opcode >> 9 & 7;
        int size = op >> 6 & 3;
        int first = load.Opcode;
        if ((op & 0xF000) != 0xE000 || size == 3 || load.Length != 2 || shift.Length != 2) return false;
        bool staged = (op & 0x20) != 0;
        if (staged)
        {
            if ((first & 0xF100) != 0x7000 || (op >> 9 & 7) != temp || temp == reg) return false;
        }
        else if ((first & 0xF0E7) != (op & 0xF0E7) ||
            (first & 0x10) != (op & 0x10) || (op & 0x10) != 0 && (first & 8) != (op & 8)) return false;
        if (!CanRewriteRegisterWindow(code, i, i + 1, flow) || !flow.TryGetFacts(shift.Offset, out var output) ||
            staged && ((output.LiveDataAfter & (1 << temp)) != 0 ||
                IsDataRegisterReadBeforeOverwrite(code, i + 2, temp, flow))) return false;

        int start = load.Offset, end = shift.Offset + 2;
        int count = staged ? first & 63 : ImmediateShiftCount(op), bits = 8 << size;
        int kind = op & 0x118, operand = size << 6 | reg;
        const M68kConditionCodeSet carry = M68kConditionCodeSet.Carry;
        const M68kConditionCodeSet cx = carry | M68kConditionCodeSet.Extend;
        const M68kConditionCodeSet nz = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
        bool Dead(M68kConditionCodeSet flags) => (output.LiveConditionsAfter & flags) == 0 &&
            CanDiscardFlags(code, i + 2, end, flow, flags);
        bool Commit(List<int> words) => !RisksLoopPadding(end, 4 - 2 * words.Count) &&
            ReplaceRegisterSequence(start, end, words, null, allowEqualSize: true);
        // On the 68000, removing an immediate byte rotate saves six
        // fixed cycles. Each additional rotated bit costs two.
        bool Immediate(int n, bool reverse = false) =>
            (_cpu != M68kCpuTarget.M68000 || staged || n <= ImmediateShiftCount(first) + ImmediateShiftCount(op) + 3) &&
            Commit([0xE000 | (n & 7) << 9 | (reverse ? kind ^ 256 : kind) | operand]);

        if (!staged)
        {
            int prefix = ImmediateShiftCount(first);
            bool same = ((first ^ op) & 256) == 0;
            if ((kind & 0x10) != 0)
            {
                int period = bits + ((kind & 8) == 0 ? 1 : 0);
                count += same ? prefix : period - prefix;
            }
            else if (!same)
            {
                // Opposite shifts erase one end. Keep the final NZVC
                // width and account for sign fill and the outgoing X.
                if (prefix != count || !Dead(M68kConditionCodeSet.Extend)) return false;
                if (kind == 0)
                    return bits == 16 && count == 8 && Commit([0x4880 | reg]);
                bool low = (kind & 256) != 0;
                if (low && ((first & 8) == 0 && !Dead(carry) ||
                    kind == 0x100 && !Dead(M68kConditionCodeSet.Overflow))) return false;
                if (bits == count) return Commit([0x4200 | operand]);
                if (bits == 32)
                {
                    if (!Dead(nz)) return false;
                    if (!low)
                        return count == 1 && Dead(carry | M68kConditionCodeSet.Overflow) && Commit([0x0880 | reg, 31]);
                }
                if (low && count == 8 && Dead(nz)) return Commit([0x4200 | reg]);
                int width = Math.Min(16, bits);
                int mask = (1 << width) - 1;
                return Commit([0x0200 | (size == 0 ? 0 : 64) | reg, low ? mask & (mask << count) : mask >> count]);
            }
            else
            {
                // Two narrow doublings by ADD take fewer cycles on
                // the 68000 than a shift by two.
                if (_cpu == M68kCpuTarget.M68000 && size != 2 &&
                    (kind & 256) != 0 && prefix == 1 && count == 1) return false;
                // The second ASL reports overflow only for its own step.
                if (kind == 0x100 && !Dead(M68kConditionCodeSet.Overflow) ||
                    kind == 0 && (first & 8) != 0 || kind == 8 && (first & 8) == 0) return false;
                count += prefix;
            }
        }

        if ((kind & 0x10) != 0)
        {
            // ROX rotates through X. Reversing it preserves both X and C.
            // ROL/ROR instead copy opposite ends of the result into C.
            bool extend = (kind & 8) == 0;
            int period = bits + (extend ? 1 : 0), n = count % period;
            if (n == 0)
            {
                if ((extend || count != 0) && !Dead(carry))
                    return !extend && period == 8 && Immediate(8);
                count = 0;
            }
            else if (n <= 8 && (n <= period - n || !extend && !Dead(carry))) return Immediate(n);
            else if (period - n <= 8 && (extend || Dead(carry))) return Immediate(period - n, true);
            else if (n == 16 && !extend && Dead(carry)) return Commit([0x4840 | reg]);
            else return false;
        }
        if (count == 0)
            return Commit(Dead(nz | carry | M68kConditionCodeSet.Overflow) ? [] : [0x4A00 | operand]);
        if (count <= 8) return Immediate(count);
        if (kind == 0) // ASR
        {
            if (bits == 8) return Immediate(8);
            // ADD/SUBX copies the sign into every bit. Its Z is sticky.
            // Only a shift of at least the width also leaves C=X=sign.
            if (count >= bits - 1 && _cpu == M68kCpuTarget.M68000 &&
                Dead(M68kConditionCodeSet.Zero | (count < bits ? cx : 0)))
                return Commit([0xD000 | reg << 9 | operand, 0x9100 | reg << 9 | operand]);
        }
        else if (count >= bits)
        {
            if (kind == 0x100 && !Dead(M68kConditionCodeSet.Overflow)) return false;
            if (Dead(cx)) return Commit([size == 2 ? 0x7000 | reg << 9 : 0x4200 | operand]);
            // Past the last bit all logical shifts clear both C and X.
            return count > bits && Commit([0x9000 | reg << 9 | operand]);
        }

        if (bits != 32 || count != 16 || _cpu != M68kCpuTarget.M68000 || !Dead(cx)) return false;
        return kind switch
        {
            0 => Commit([0x4840 | reg, 0x48C0 | reg]),
            8 => Commit([0x4240 | reg, 0x4840 | reg]),
            _ => Dead(nz | M68kConditionCodeSet.Overflow) && Commit([0x4840 | reg, 0x4240 | reg])
        };
    }

    // Run after the limb and packed-bit recognizers. Long shifts may
    // already begin with an equivalent 16-bit exchange and extension.
    private bool TryFoldLongShift(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 2 >= code.Count) return false;
        int op = code[i].Opcode, kind = op & 0xFFF8, reg = op & 7;
        int start = code[i].Offset;
        if (kind == 0x4840 && _cpu == M68kCpuTarget.M68000 && code[i + 1].Opcode == (0xE398 | reg))
        {
            // SWAP, ROL.L #1, ANDI.L #$1FFFF implements x >>> 15.
            // ADD.W puts bit 15 in X. Doubling the zero-extended high
            // word with ADDX appends it. Z is sticky but the result
            // can be zero only if the preceding SWAP was also zero.
            var mask = code[i + 2];
            if (mask.Opcode != (0x0280 | reg) ||
                mask.Length != 6 || mask.Offset != start + 4 || mask.ExtensionLong != 0x1FFFF ||
                !CanFoldOperands(code[i], code[i + 1]) || !CanFoldOperands(code[i + 1], mask) ||
                !CanFoldAcrossUnreferencedIlLabels(start, start + 10) ||
                _assembler.HasRequestedAlignmentInRange(start + 1, start + 10) ||
                !flow.TryGetFacts(mask.Offset, out var output) ||
                (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return false;
            return ReplaceRegisterSequence(start, start + 10, [0xD040 | reg << 9 | reg,
                0x4240 | reg, op, 0xD180 | reg << 9 | reg], null);
        }

        int second = code[i + 1].Opcode;
        if (kind == 0x4840 && second == (0x4240 | reg)) kind = 0xE188;
        else if (kind == 0x4240 && second == (0x4840 | reg)) kind = 0xE088;
        else if (kind == 0x4840 && second == (0x48C0 | reg)) kind = 0xE080;
        else if (kind is not (0xE080 or 0xE088 or 0xE188) || second != op) return false;

        int tail = code[i + 2].Opcode;
        if ((tail & 0xF1FF) != (kind | reg)) return false;
        int count = 16 + ImmediateShiftCount(tail);
        int last = i + 2;
        if (count == 24 && i + 3 < code.Count && (code[i + 3].Opcode & 0xF1FF) == (kind | reg))
        {
            count += ImmediateShiftCount(code[++last].Opcode);
            if (count == 32) return false;
        }
        int end = code[last].Offset + 2;
        if (!CanFoldRegisterRange(code, i, last) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, end) ||
            !flow.TryGetFacts(code[last].Offset, out var facts)) return false;
        var live = facts.LiveConditionsAfter;
        bool carryDead = (live & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend)) == 0;
        // Counts over sixteen can occupy three or four instructions.
        // On later cores a register count can reduce both size and cost.
        // Only use a known count or a dead caller-scratch register. The
        // 68000 pays for each shifted bit, even with a register count.
        if (_cpu != M68kCpuTarget.M68000)
        {
            int shift = kind | 0x20 | reg;
            int known = KnownDataRegisters(code, i, flow, 1, (uint)count) & ~(1 << reg);
            if (known != 0 && !RisksLoopPadding(end, end - start - 2))
            {
                int source = System.Numerics.BitOperations.TrailingZeroCount((uint)known);
                return ReplaceRegisterSequence(start, end, [shift | source << 9], null);
            }
            // Keep the cheaper sign/bit extraction by 31 on the 020
            // and the equally short ROL/EXTB and ADD/SUBX on 040/060.
            int free = 3 & ~(facts.LiveDataAfter | (1 << reg));
            bool signMask = kind == 0xE080 && count == 31 && carryDead &&
                (live & M68kConditionCodeSet.Zero) == 0;
            bool prefer = !signMask && (!carryDead || (_cpu == M68kCpuTarget.M68020
                ? count != 31 || kind != 0xE088
                : kind != 0xE080 || count != 24));
            if (free != 0 && prefer && !RisksLoopPadding(end, end - start - 4))
            {
                int temp = (free & 2) != 0 ? 1 : 0;
                return ReplaceRegisterSequence(start, end, [0x7000 | temp << 9 | count, shift | temp << 9], null);
            }
        }

        if (count == 31 && carryDead)
        {
            int clear = 0x7000 | reg << 9, both = reg << 9 | reg;
            // ASR.L #31 replicates the sign bit. SUBX can retain a stale Z.
            if (kind == 0xE080 && (live & M68kConditionCodeSet.Zero) == 0)
                return ReplaceRegisterSequence(start, end, [0xD080 | both, 0x9180 | both], null);
            if (kind != 0xE080 && !RisksLoopPadding(end, 2))
            {
                // MOVEQ clears the destination and sets Z without changing X.
                return ReplaceRegisterSequence(start, end, kind == 0xE188
                    ? [0xE208 | reg, clear, 0xE290 | reg]
                    : [0xD080 | both, clear, 0xD100 | both], null);
            }
        }

        List<int> words;
        if (kind == 0xE080 && count >= 24 && _cpu != M68kCpuTarget.M68000)
        {
            // Rotate the sign byte into place, then sign-extend it.
            // Any remaining ASR supplies the same final X and C.
            if (count == 24 && !carryDead || RisksLoopPadding(end, 2)) return false;
            words = [0xE198 | reg, 0x49C0 | reg];
            if (count > 24) words.Add(code[last].Opcode);
        }
        else if (kind != 0xE080 && count > 24 && carryDead)
        {
            // A short rotation in the opposite direction plus an
            // immediate mask occupies the same eight bytes as four shifts.
            bool left = kind == 0xE188;
            uint mask = left ? uint.MaxValue << count : uint.MaxValue >> count;
            words = [(left ? 0xE098 : 0xE198) | (32 - count) << 9 | reg, 0x0280 | reg,
                (int)(mask >> 16), (ushort)mask];
        }
        else
        {
            if (_cpu != M68kCpuTarget.M68000) return false;
            // Word shifts save two cycles each on the 68000. LSR.W
            // always clears bit 15, so N and Z also describe the long
            // result. EXT.L clears C. CLR.W clobbers N, Z and C.
            if (kind == 0xE080 && (live & M68kConditionCodeSet.Carry) != 0 ||
                kind == 0xE188 && (live & (M68kConditionCodeSet.Negative |
                    M68kConditionCodeSet.Zero | M68kConditionCodeSet.Carry)) != 0) return false;
            words = [];
            if (kind == 0xE088) words.Add(0x4240 | reg);
            if (kind != 0xE188) words.Add(0x4840 | reg);
            for (int j = i + 2; j <= last; j++) words.Add(code[j].Opcode - 0x40);
            if (kind == 0xE080) words.Add(0x48C0 | reg);
            if (kind == 0xE188) { words.Add(0x4840 | reg); words.Add(0x4240 | reg); }
        }
        return ReplaceRegisterSequence(start, end, words, null, allowEqualSize: true);
    }

    // Counts above eight need two immediate shifts. Reuse an existing
    // count or a dead data register available on this path. Keep
    // the two-word form when no such register is available.
    private bool TryUseShiftCountRegister(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        var first = code[i];
        var second = code[i + 1];
        int op = first.Opcode, reg = op & 7;
        if ((op & 0xF1F8) is not (0xE080 or 0xE088 or 0xE188 or 0xE180 or 0xE098 or 0xE198 or
                0xE040 or 0xE048 or 0xE148) ||
            ((op ^ second.Opcode) & 0xF1FF) != 0 || !CanFoldOperands(first, second) ||
            _assembler.HasRequestedAlignmentInRange(first.Offset + 1, second.Offset + 2) ||
            !flow.TryGetFacts(second.Offset, out var output)) return false;
        // ASL records a sign change anywhere in the shift. The last
        // immediate alone does not report a change in the first half.
        if ((op & 0xF1F8) == 0xE180 && (output.LiveConditionsAfter & M68kConditionCodeSet.Overflow) != 0)
            return false;
        int count = ImmediateShiftCount(op) + ImmediateShiftCount(second.Opcode);
        // A 16-bit exchange is cheaper for long right shifts and some
        // left shifts. Word-sized results and rotates have no such shortcut.
        if (count <= 8 || count == 16 && (op & 0xF0F8) is 0xE080 or 0xE088 &&
            (_cpu != M68kCpuTarget.M68020 || (op & 0xF1F8) != 0xE188)) return false;
        int shift = (op & 0xF1FF) | 0x20;
        int known = KnownDataRegisters(code, i, flow, 1, (uint)count) & ~(1 << reg);
        if (known != 0 && !RisksLoopPadding(second.Offset + 2, 2))
        {
            int source = System.Numerics.BitOperations.TrailingZeroCount((uint)known);
            return ReplaceRegisterSequence(first.Offset, second.Offset + 2, [shift | source << 9], null);
        }
        if (_cpu is not (M68kCpuTarget.M68000 or M68kCpuTarget.M68020)) return false;
        // On the 68020, LSR.W needs an already available count to
        // improve on two immediate shifts.
        if (_cpu == M68kCpuTarget.M68020 && (op & 0xF1F8) == 0xE048) return false;
        int dead = 255 & ~(output.LiveDataAfter | (1 << reg));
        if (dead == 0) return false;
        int candidates = 0;
        if (i + 2 < code.Count && code[i + 2].Offset == second.Offset + 2 &&
            PlainOperand(code[i + 2]) && flow.TryGetFacts(code[i + 2].Offset, out var next) &&
            !next.Effects.IsBarrier)
            candidates = dead & next.Effects.DefinesData & ~next.Effects.UsesData;
        for (int n = i - 1; candidates == 0 && n >= 0 && n >= i - 6; n--)
        {
            var incoming = flow.PredecessorsOf(n + 1);
            if (incoming is not [var prior] || prior != n || !HasOnlyLocalEntries(code[n + 1], code, incoming) ||
                !PlainOperand(code[n]) || code[n].Offset + code[n].Length != code[n + 1].Offset ||
                !flow.TryGetFacts(code[n].Offset, out var before) || before.Effects.IsBarrier) break;
            candidates = dead & before.Effects.DefinesData;
        }
        if (candidates == 0)
            candidates = dead & 3; // a volatile D0 or D1 with no later reader
        if (candidates == 0) return false;
        int temp = System.Numerics.BitOperations.TrailingZeroCount((uint)candidates);
        _buffer.WriteWord(first.Offset, 0x7000 | temp << 9 | count);
        _buffer.WriteWord(second.Offset, shift | temp << 9);
        return true;
    }

    // ANDI #k,Dc and MOVEQ #0,Dr share a two-byte MOVEQ when a
    // following byte/word move overwrites the low part of Dr. A shift
    // using Dc can stay between them if it leaves Dr untouched.
    private bool TryShareMaskWithExtension(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (i + 2 >= code.Count) return false;
        var mask = code[i];
        int count = mask.Opcode & 7, size = mask.Opcode & 0xC0;
        uint value = size == 0x80 ? mask.ExtensionLong : mask.ExtensionWord;
        if (value is 0 or > 127) return false;
        var next = code[i + 1];
        bool shifted = (next.Opcode & 0xFE20) == (0xE020 | count << 9) && (next.Opcode & 0xC0) != 0xC0;
        int at = i + (shifted ? 2 : 1);
        if (at + 1 >= code.Count) return false;
        var clear = code[at];
        var move = code[at + 1];
        int dest = clear.Opcode >> 9 & 7;
        if ((clear.Opcode & 0xF1FF) != 0x7000 || count == dest ||
            (move.Opcode & 0xDFF8) != (0x1000 | dest << 9) || (move.Opcode & 7) == dest ||
            (shifted && ((next.Opcode & 7) == dest || !CanFoldOperands(next, clear))) ||
            !CanFoldOperands(mask, next) || !CanFoldOperands(clear, move)) return false;

        // Both forms set N/Z from the mask result and leave X intact.
        _buffer.WriteWord(mask.Offset, 0x7000 | dest << 9 | (int)value);
        _buffer.WriteWord(mask.Offset + 2, 0xC000 | count << 9 | size | dest);
        MoveLabelsToOffset(clear.Offset, clear.Offset + 2, move.Offset);
        _buffer.RemoveBytes(clear.Offset, 2);
        if (mask.Length > 4) _buffer.RemoveBytes(mask.Offset + 4, 2);
        return true;
    }

    private bool TryFoldShiftPairs(M68kInstructionDataflow flow)
    {
        var code = ExecutableCandidates(flow);
        for (int i = 0; i + 1 < code.Count; i++)
        {
            var first = code[i];
            var second = code[i + 1];
            int op = first.Opcode, kind = op & 0xF1F8;
            if ((op & 0xFFF8) is 0x0200 or 0x0240 or 0x0280 && TryShareMaskWithExtension(code, i)) return true;
            if ((op & 0xF000) == 0xE000 && TryFoldExtractedBit(code, i, flow)) return true;
            if (((op & 0xFFF8) == 0x4840 || kind is 0xE088 or 0xE188 or 0xE098 or 0xE198) &&
                TryComposeRotations(code, i, flow)) return true;
            if (kind is not (0xE080 or 0xE088 or 0xE188 or 0xE098 or 0xE198)) continue;
            if (TryReuseShiftCarry(code, i, flow)) return true;
            if (((op ^ second.Opcode) & 0xF0FF) != 0 || !CanFoldOperands(first, second)) continue;
            bool same = ((op ^ second.Opcode) & 0x100) == 0;
            int count = ImmediateShiftCount(op), next = ImmediateShiftCount(second.Opcode);
            // Logical shifts, ASR and ordinary rotates leave the same last
            // shifted bit in C and the same X as one combined immediate.
            if (same && count + next <= 8)
            {
                _buffer.WriteWord(first.Offset, (op & 0xF1FF) | ((count + next) & 7) << 9);
                MoveLabelsToOffset(second.Offset, second.Offset + 2, first.Offset);
                _buffer.RemoveBytes(second.Offset, 2);
                return true;
            }

            if (kind == 0xE080 || count != next || (same && count != 8) || i + 2 >= code.Count) continue;
            var mask = code[i + 2];
            int reg = op & 7;
            bool rotate = (op & 16) != 0;
            if (mask.Opcode != (0x0280 | reg) || mask.Length != 6 ||
                !CanFoldOperands(second, mask) ||
                !CanFoldAcrossUnreferencedIlLabels(first.Offset, mask.Offset + mask.Length) ||
                !flow.TryGetFacts(mask.Offset, out var facts) ||
                (!rotate && (facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0)) continue;

            // Opposite shifts discard one end of the original. Two shifts
            // by eight swap the halves with one half zeroed. Absorb those
            // zeros into ANDI, which supplies NZVC but leaves X alone.
            uint value = mask.ExtensionLong;
            if (!rotate)
            {
                int bits = same ? 16 : count;
                value &= (second.Opcode & 256) != 0 ? uint.MaxValue << bits : uint.MaxValue >> bits;
            }
            _buffer.WriteWord(mask.Offset + 2, (int)(value >> 16));
            _buffer.WriteWord(mask.Offset + 4, (ushort)value);
            if (same) _buffer.WriteWord(first.Offset, 0x4840 | reg);
            MoveLabelsToOffset(second.Offset, mask.Offset + mask.Length, first.Offset);
            _buffer.RemoveBytes(same ? second.Offset : first.Offset, same ? 2 : 4);
            return true;
        }
        return false;
    }
}
