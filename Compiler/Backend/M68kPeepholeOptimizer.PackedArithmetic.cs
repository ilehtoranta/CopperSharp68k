/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // The 68000 shifts one position at a time. When the same value
    // feeds two immediate shifts, continue the second from the first
    // result. The last bit shifted out (C/X) is still the same.
    private bool TryContinueShift(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu != M68kCpuTarget.M68000 || i + 3 >= code.Count) return false;
        int copy = code[i].Opcode, first = code[i + 1].Opcode;
        int next = code[i + 2].Opcode, second = code[i + 3].Opcode;
        int input = copy & 7, prior = copy >> 9 & 7, output = next >> 9 & 7;
        if ((copy & 0xF1F8) != 0x2000 || input == prior ||
            (next & 0xF1FF) != (0x2000 | input) || (first & 7) != prior ||
            (second & 7) != output || (first & 0xF1F8) != (second & 0xF1F8) ||
            (first & 0xF1F8) is not (0xE080 or 0xE088 or 0xE188 or 0xE098 or 0xE198)) return false;
        int a = (first >> 9) & 7, b = (second >> 9) & 7;
        if (b == 0) b = 8;
        if (a == 0 || a >= b || !CanRewriteRegisterWindow(code, i, i + 3, flow)) return false;
        _buffer.WriteWord(code[i + 2].Offset, (next & 0xFFF8) | prior);
        _buffer.WriteWord(code[i + 3].Offset, (second & 0xF1FF) | (b - a) << 9);
        return true;
    }

    // In a repeated unsigned division, the outgoing quotient is often
    // copied to Dr and straight back to Dq. Start in Dq on the first
    // trip. The nonzero divisor and narrow dividend guarantee that DIVUL
    // writes Dr before its previous value can be observed.
    private bool TryStartInQuotientRegister(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu == M68kCpuTarget.M68000 || i == 0 || i + 3 >= code.Count) return false;
        int copy = code[i].Opcode, dividend = copy >> 9 & 7, remainder = copy & 7;
        int literal = code[i + 1].Opcode, divisor = literal >> 9 & 7;
        var divide = code[i + 2];
        if ((copy & 0xF1F8) != 0x2000 || (literal & 0xF180) != 0x7000 || (literal & 127) == 0 ||
            (dividend == remainder || dividend == divisor || remainder == divisor) || divide.Opcode != (0x4C40 | divisor) ||
            divide.ExtensionWord != (dividend << 12 | remainder) ||
            flow.PredecessorsOf(i) is not [var a, var b]) return false;
        int back = Math.Max(a, b), at = code[i].Offset;
        if (Math.Min(a, b) != i - 1 || back <= i + 3 ||
            code[back].Kind != M68kInstructionKind.ConditionalBranch ||
            code[back].TargetOffset != at || (code[back].Opcode & 0xF000) != 0x6000 ||
            code[back - 1].Opcode != (0x2000 | remainder << 9 | dividend) ||
            !PlainOperand(code[back - 1]) || flow.PredecessorsOf(back) is not [var from] || from != back - 1 ||
            code[back - 1].Offset + 2 != code[back].Offset || _assembler.TryGetInstructionEffects(code[back].Offset, out _) ||
            !HasOnlyLocalEntries(code[back], code, flow.PredecessorsOf(back)) ||
            !HasOnlyLocalEntries(code[i], code, flow.PredecessorsOf(i)) ||
            !CanRewriteRegisterWindow(code, i, i + 2, flow) || RisksLoopPadding(at + 2, 2)) return false;

        int mask = 1 << remainder | 1 << dividend;
        for (int j = i - 1; j >= 0 && j >= i - 12; j--)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || !PlainOperand(op)) return false;
            if ((op.Opcode & 0xFFF8) == (0x2000 | remainder << 9))
            {
                if (!CanRewriteRegisterWindow(code, j, i - 1, flow)) return false;
                _buffer.WriteWord(op.Offset, 0x2000 | dividend << 9 | (op.Opcode & 7));
                MoveLabelsToOffset(at, at + 2, at + 2);
                _buffer.RemoveBytes(at, 2);
                return true;
            }
            if (!flow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                ((facts.Effects.UsesData | facts.Effects.DefinesData) & mask) != 0) return false;
        }
        return false;
    }

    // Unsigned quotient estimate for division by ten. The shift/add
    // series scales 3n/4 by (16/15)(1 - 2^-32), then divides by 8.
    // The first two shifts lose at most 5/4, the next three less than
    // one each. The total deficit is at most
    // 1/10 + (5/4 + 3) * (16/15) / 8 + 7/8 < 2, so the estimate is
    // floor(n/10) or one less. The unsigned correction is exact.
    private bool TryFoldDecimalDivision(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (_cpu == M68kCpuTarget.M68000 || i + 25 >= code.Count ||
            (code[i].Opcode & 0xF1F8) != 0x2000) return false;
        int r = code[i].Opcode & 7, q = code[i].Opcode >> 9 & 7;
        int t = code[i + 2].Opcode >> 9 & 7, divisor = code[i + 17].Opcode >> 9 & 7;
        if (code[i + 1].Opcode != (0xE288 | q) || code[i + 2].Opcode != (0x2000 | t << 9 | r) ||
            code[i + 3].Opcode != (0xE488 | t) || !RunBody.Distinct(q, r, t, divisor)) return false;
        int add = 0xD080 | q << 9 | t, copy = 0x2000 | t << 9 | q, sub = 0x9080 | r << 9 | t;
        if (code[i + 4].Opcode != add ||
            code[i + 5].Opcode != copy || code[i + 6].Opcode != (0xE888 | t) || code[i + 7].Opcode != add ||
            code[i + 8].Opcode != copy || code[i + 9].Opcode != (0xE088 | t) || code[i + 10].Opcode != add ||
            code[i + 11].Opcode != copy || code[i + 12].Opcode != (0x4240 | t) ||
            code[i + 13].Opcode != (0x4840 | t) || code[i + 14].Opcode != add ||
            code[i + 15].Opcode != (0xE688 | q) || code[i + 16].Opcode != copy ||
            code[i + 17].Opcode != (0x700A | divisor << 9) || code[i + 18].Opcode != (0x4C00 | divisor) ||
            code[i + 18].Length != 4 || (code[i + 18].ExtensionWord & 0xF7FF) != t << 12 ||
            code[i + 19].Opcode != sub || code[i + 20].Opcode != (0x700A | t << 9) ||
            code[i + 21].Opcode != (0xB080 | r << 9 | t) || code[i + 23].Opcode != (0x5280 | q) ||
            code[i + 24].Opcode != sub) return false;

        var check = code[i + 22];
        var jump = code[i + 25];
        int at = code[i].Offset;
        if ((check.Opcode & 0xFF00) != 0x6500 || !TryGetBranch(check.Offset, out var branch) ||
            (jump.Opcode & 0xFF00) != 0x6000 || !TryGetBranch(jump.Offset, out var end) ||
            branch.Target != end.Target || jump.TargetOffset is not int exit ||
            exit >= at && exit <= jump.Offset || !flow.TryGetFacts(jump.Offset, out var result) ||
            result.LiveConditionsAfter != M68kConditionCodeSet.None ||
            (result.LiveDataAfter & (1 << t | 1 << divisor)) != 0 ||
            !CanRewriteRegisterWindow(code, i, i + 21, flow) ||
            !HasSingleLoopEntry(at, jump.Offset, branch, at, at) ||
            _assembler.HasRequestedAlignmentInRange(at + 1, jump.Offset + 1)) return false;
        for (int j = i + 22; j <= i + 25; j++)
        {
            var op = code[j];
            if (op.Offset != code[j - 1].Offset + code[j - 1].Length ||
                !op.IsDecoded || HasInternalLabel(op) || HasAddressFixup(op) ||
                _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                (j == i + 23 || j == i + 24) && !PlainOperand(op)) return false;
        }

        // The narrow dividend form of DIVUL.L consumes only Dq and
        // writes Dr:Dq. In particular it never requests a 64-bit divide.
        _buffer.Branches.Remove(branch);
        MoveLabelsToOffset(at + 2, jump.Offset, at);
        _buffer.WriteWord(at + 2, 0x700A | divisor << 9);
        _buffer.WriteWord(at + 4, 0x4C40 | divisor);
        _buffer.WriteWord(at + 6, q << 12 | r);
        _buffer.RemoveBytes(at + 8, jump.Offset - at - 8);
        return true;
    }

    // (x >> 8) | (y << 24) discards the low byte of x. Replace
    // that byte first and rotate it to the top. Keep any intervening
    // longword read at its full width, even for an aliased source.
    private bool TryFoldByteFunnel(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if ((code[i].Opcode & 0xFFF8) != 0xE088 || i + 1 >= code.Count) return false;
        int low = code[i].Opcode & 7, n = i + 1;
        var load = code[n];
        // A literal incoming byte can also be inserted before the rotate.
        if ((load.Opcode & 0xFFF8) is 0x0080 or 0x0A80 or 0x0680 &&
            (load.Opcode & 7) == low && load.Length == 6 && (load.ExtensionLong & 0xFFFFFF) == 0 &&
            flow.TryGetFacts(load.Offset, out var literal) &&
            (literal.LiveConditionsAfter & (M68kConditionCodeSet.Carry | M68kConditionCodeSet.Extend)) == 0 &&
            CanRewriteRegisterWindow(code, i, n, flow) && !RisksLoopPadding(load.Offset + 6, 2))
        {
            int start = code[i].Offset;
            MoveLabelsToOffset(load.Offset, start + 8, start);
            _buffer.WriteWord(start, 0x103C | low << 9); // MOVE.B #incoming,Dn
            _buffer.WriteWord(start + 2, (ushort)(load.ExtensionLong >> 24));
            _buffer.WriteWord(start + 4, 0xE098 | low);
            _buffer.RemoveBytes(start + 6, 2);
            return true;
        }
        if (i + 3 >= code.Count) return false;
        bool read = (load.Opcode & 0xF1F8) == 0x2010;
        bool staged = (load.Opcode & 0xF1F8) == 0x2000;
        if (read || staged) n++;
        int high = code[n].Opcode & 7, count = -1;
        if ((code[n].Opcode & 0xF1FF) == 0x7018) // MOVEQ #24,Dc
        {
            count = code[n++].Opcode >> 9 & 7;
            high = code[n].Opcode & 7;
            if (count == low || high == count || code[n++].Opcode != (0xE1A8 | count << 9 | high))
                return false;
        }
        else
        {
            if (n + 3 >= code.Count) return false;
            int shift = 0xE188 | high;
            if (!(code[n].Opcode == shift && code[n + 1].Opcode == shift && code[n + 2].Opcode == shift ||
                code[n].Opcode == (0xE148 | high) && code[n + 1].Opcode == (0x4840 | high) &&
                code[n + 2].Opcode == (0x4240 | high))) return false;
            n += 3;
        }
        int inserted = staged ? load.Opcode & 7 : high;
        if (low == high || inserted == low || (read || staged) && (load.Opcode >> 9 & 7) != high ||
            n >= code.Count) return false;
        var combine = code[n];
        int op = combine.Opcode, kind = op & 0xF1F8;
        if (kind is not (0x8080 or 0xB180 or 0xD080) ||
            ((op & 7) != high || (op >> 9 & 7) != low) && ((op & 7) != low || (op >> 9 & 7) != high) ||
            !flow.TryGetFacts(combine.Offset, out var output) ||
            (output.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return false;
        int dest = kind == 0xB180 ? op & 7 : op >> 9 & 7;
        if ((output.LiveDataAfter & (1 << (dest == low ? high : low))) != 0 ||
            count >= 0 && (output.LiveDataAfter & (1 << count)) != 0) return false;

        bool storeLow = dest == high && n + 1 < code.Count &&
            (code[n + 1].Opcode & 0xF1FF) == (0x2080 | high) &&
            flow.TryGetFacts(code[n + 1].Offset, out var after) && (after.LiveDataAfter & (1 << high)) == 0;
        // A direct store can cost an alignment NOP on the 020. Keep
        // the copy in that case and still remove two instructions.
        if (storeLow && RisksLoopPadding(combine.Offset + 2, combine.Offset - code[i].Offset - (read ? 4 : 2)))
            storeLow = false;
        bool copy = dest == high && !storeLow;
        int at = code[i].Offset, end = combine.Offset + 2;
        int size = 4 + (read ? 2 : 0) + (copy ? 2 : 0);
        if (!copy && (output.LiveConditionsAfter & M68kConditionCodeSet.Carry) != 0 ||
            end - at <= size || RisksLoopPadding(end, end - at - size) ||
            !CanRewriteRegisterWindow(code, i, storeLow ? n + 1 : n, flow)) return false;

        if (storeLow) _buffer.WriteWord(end, (code[n + 1].Opcode & ~7) | low);
        MoveLabelsToOffset(at + 2, end, at);
        if (read)
        {
            _buffer.WriteWord(at, load.Opcode);
            at += 2;
        }
        _buffer.WriteWord(at, 0x1000 | low << 9 | inserted); // MOVE.B high,low
        _buffer.WriteWord(at + 2, 0xE098 | low); // ROR.L #8,low
        if (copy) _buffer.WriteWord(at + 4, 0x2000 | high << 9 | low);
        int tail = code[i].Offset + size;
        _buffer.RemoveBytes(tail, end - tail);
        return true;
    }

    // Each lane replaces its low byte with the byte from the next
    // word, rotates it into place and writes back. Alternate the two
    // registers across a pair of lanes to retain both incoming words.
    private bool TryRetainPackedWords(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 7 >= code.Count || (code[i].Opcode & 0xF1F8) != 0x2010) return false;
        int high = code[i].Opcode >> 9 & 7, low = code[i + 1].Opcode >> 9 & 7;
        if (high == low) return false;
        int incoming = code[i].Opcode & 7;
        if (incoming >= 7) return false;
        int insert = 0x1000 | low << 9 | high, rotate = 0xE098 | low;
        if (code[i + 1].Opcode != insert || code[i + 2].Opcode != rotate ||
            (code[i + 3].Opcode & 0xF1FF) != (0x2080 | low) ||
            code[i + 4].Opcode != (0x2010 | low << 9 | incoming) ||
            !_assembler.SeparateFrameWords(code[i + 3], code[i + 4])) return false;

        // A final register byte can go into the retained word directly.
        if ((code[i + 5].Opcode & 0xFFF8) == (0x1000 | low << 9) &&
            code[i + 6].Opcode == rotate && code[i + 7].Opcode == (0x2080 | incoming << 9 | low))
        {
            int from = code[i + 5].Opcode & 7;
            int at = code[i + 4].Offset, after = code[i + 7].Offset + 2;
            if (from == low || after != at + 8 || !flow.TryGetFacts(code[i + 7].Offset, out var store) ||
                (store.LiveDataAfter & (1 << high | 1 << low)) != 0 ||
                RisksLoopPadding(after, 2) ||
                !CanRewriteRegisterWindow(code, i, i + 7, flow) ||
                !CanFoldAcrossUnreferencedIlLabels(at, after, allowUnreferencedMarkers: true)) return false;
            MoveLabelsToOffset(at + 1, after, at);
            _buffer.WriteWord(at, 0x1000 | high << 9 | from);
            _buffer.WriteWord(at + 2, 0xE098 | high);
            _buffer.WriteWord(at + 4, 0x2080 | incoming << 9 | high);
            _buffer.RemoveBytes(at + 6, 2);
            return true;
        }

        int next = code[i + 5].Opcode & 7;
        if (i + 9 >= code.Count || next >= 7 || incoming == next ||
            code[i + 5].Opcode != (0x2010 | high << 9 | next) ||
            code[i + 6].Opcode != insert || code[i + 7].Opcode != rotate ||
            code[i + 8].Opcode != (0x2080 | incoming << 9 | low) ||
            code[i + 9].Opcode != (0x2010 | low << 9 | next)) return false;

        var reload = code[i + 9];
        int start = code[i + 4].Offset, end = reload.Offset + 2;
        if (end != start + 12 ||
            !_assembler.SeparateFrameWords(code[i + 8], reload) ||
            !flow.TryGetFacts(reload.Offset, out var output) ||
            (output.LiveDataAfter & (1 << high)) != 0 ||
            (output.LiveConditionsAfter & ~M68kConditionCodeSet.Extend) != 0 ||
            !CanRewriteRegisterWindow(code, i, i + 9, flow) ||
            !CanFoldAcrossUnreferencedIlLabels(start, end, allowUnreferencedMarkers: true)) return false;

        MoveLabelsToOffset(start + 1, end, start);
        _buffer.WriteWord(start, 0x2010 | low << 9 | next);
        _buffer.WriteWord(start + 2, 0x1000 | high << 9 | low);
        _buffer.WriteWord(start + 4, 0xE098 | high);
        _buffer.WriteWord(start + 6, 0x2080 | incoming << 9 | high);
        _buffer.RemoveBytes(start + 8, 4);
        return true;
    }
}
