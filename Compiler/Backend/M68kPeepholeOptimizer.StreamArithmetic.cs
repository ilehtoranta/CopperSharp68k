/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // Sign extension commutes with AND, OR and XOR if the seed itself
    // is a sign-extended word. The finish runs only on the nonempty path.
    private bool SignedWordSeed(IReadOnlyList<M68kEmittedInstruction> code, int start, int reg) =>
        TryReductionSeed(code, start, reg, out int seed) && seed == (short)seed;

    private ParallelPointers? PlanNarrowReduction(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int counter, int liveAddresses, int liveData, int start)
    {
        if (end - first is < 5 or > 9) return null;
        int op = code[end - 1].Opcode, value = op & 7, sum = op >> 9 & 7;
        int operation = op & 0xF1F8;
        if (operation is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180)) return null;
        // EOR encodes the accumulator in the low register field.
        if (operation == 0xB180) (value, sum) = (sum, value);
        for (int i = first; i < end; i++)
            if (code[i].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamPointer(code, ref at, end, index, out var input) || at != end - 3 ||
            input.Stride is not (1 or 2) || input.Offset != 0) return null;
        bool unsigned = code[at].Opcode == (0x7000 | value << 9);
        int load = (input.Stride == 1 ? 0x1000 : 0x3000) | value << 9;
        if (code[unsigned ? at + 1 : at].Opcode != (load | input.LoadMode) ||
            !unsigned && (input.Stride != 2 || code[at + 1].Opcode != (0x48C0 | value))) return null;
        int temps = input.Temp | (1 << value);
        int reserved = (1 << index) | (1 << counter);
        int basis = 1 << input.Base;
        if ((temps & (liveData | reserved | basis | (1 << sum))) != 0 ||
            ((reserved | basis) & (1 << sum)) != 0 || (reserved & basis) != 0 ||
            (input.Scratch & (liveAddresses | (reserved >> 8))) != 0) return null;

        var setup = new List<int>();
        int used = liveAddresses | (reserved >> 8);
        int cursor = AllocateStreamCursor(input, basis, input.Scratch, ref used, setup);
        if (cursor < 0) return null;
        if (operation is 0x8080 or 0xC080 or 0xB180)
        {
            int read = load | 0x18 | cursor;
            if (!unsigned)
            {
                if (!SignedWordSeed(code, start, sum)) return new(setup, [read, 0x48C0 | value, op]);
                return new(setup, operation == 0xB180
                    ? [read, op - 0x40]
                    : [(op & 0xFE00) | 0x58 | cursor], Finish: 0x48C0 | sum);
            }
            int size = input.Stride == 1 ? 0 : 0x40;
            // OR and EOR preserve the accumulator's high bits. A nonempty
            // AND clears them exactly once, after the zero-trip guard.
            if (operation == 0xB180)
                return new(setup, [read, 0xB100 | value << 9 | size | sum]);
            if (operation == 0xC080)
            {
                int mask = input.Stride == 1 ? 255 : 65535;
                bool known = TryReductionSeed(code, start, sum, out int seed);
                // An all-ones seed must still return -1 for an empty input.
                // Build just its low bits after the guard on the early CPUs.
                if (known && (seed & mask) == mask && (seed & ~mask) != 0 &&
                    _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020)
                    setup.AddRange([0x7000 | sum << 9, 0x4600 | size | sum]);
                else if (!known || (seed & ~mask) != 0)
                    setup.AddRange([0x0280 | sum, 0, mask]);
            }
            return new(setup, [(op & 0xFE00) | size | 0x18 | cursor]);
        }
        if (unsigned)
        {
            // MOVE.B/W replaces only the sample. Its high bits stay zero
            // across ADD.L/SUB.L and DBRA, including accumulator wraparound.
            setup.Add(code[at].Opcode);
            return new(setup, [load | 0x18 | cursor, op]);
        }
        // ADDA.W and SUBA.W sign-extend the memory operand into a 32-bit
        // accumulator. Keep its transfer back to Dn on the nonempty path.
        int free = 0x3F & ~used;
        if (free == 0) return null;
        int acc = System.Numerics.BitOperations.TrailingZeroCount((uint)free);
        setup.Add(0x2040 | acc << 9 | sum);
        int add = (op & 0xF000) | 0xD8 | acc << 9 | cursor;
        return new(setup, [add], Finish: 0x2008 | sum << 9 | acc);
    }

    // Load, update and store the same element. Only the low bits of the
    // temporary reach memory. The counted-loop checks require dead exit CCR.
    private ParallelPointers? PlanInPlaceUpdate(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData)
    {
        if (end - first is < 5 or > 11) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal || code[n].Length != 2) return null;
        int at = first;
        if (!TryScaledIndex(code, ref at, end, index, false, out int offset, out int width, out _))
            return null;
        // An explicit assignment can compute the same address twice, once
        // for the pending store and once for the load. Require identical
        // scaling, scratch register and base before sharing the cursor.
        int storeCursor = -1;
        if (at != end - 5)
        {
            if (at + 2 >= end - 5) return null;
            int destination = code[at++].Opcode;
            storeCursor = destination >> 9 & 7;
            if ((destination & 0xF1F8) != 0x2040 || storeCursor == 7 ||
                (liveAddresses & (1 << storeCursor)) != 0 ||
                code[at++].Opcode != (0xD1C0 | storeCursor << 9 | offset) ||
                !TryScaledIndex(code, ref at, end, index, false, out int other, out int stride, out _) ||
                at != end - 5 || other != offset || stride != width ||
                (destination & 7) != (code[at].Opcode & 7)) return null;
        }
        int setup = code[at].Opcode, cursor = setup >> 9 & 7;
        int load = code[at + 2].Opcode, value = load >> 9 & 7;
        int store = code[at + 4].Opcode;
        if (storeCursor < 0) storeCursor = cursor;
        int family = width switch { 1 => 0x1000, 2 => 0x3000, 4 => 0x2000, _ => 0 };
        int scratch = (1 << value) | (1 << offset) | (1 << index);
        if (family == 0 || (setup & 0xF1F8) != 0x2040 || cursor == 7 || value == index ||
            (liveAddresses & (1 << cursor)) != 0 || (scratch & (liveData | (1 << (setup & 7)))) != 0 ||
            code[at + 1].Opcode != (0xD1C0 | cursor << 9 | offset) ||
            load != (family | value << 9 | 0x10 | cursor) ||
            store != (family | storeCursor << 9 | 0x80 | value)) return null;

        int op = code[at + 3].Opcode, operation = op & 0xF000;
        int size = width == 4 ? 0x80 : width == 2 ? 0x40 : 0;
        int memory;
        if ((op & 0xF0FF) == (0x5000 | size | value) || // ADDQ / SUBQ
            op == (0x4400 | size | value) || op == (0x4600 | size | value)) // NEG / NOT
            memory = op & ~7;
        else
        {
            int source;
            if (operation is 0x8000 or 0x9000 or 0xC000 or 0xD000 &&
                (op & 0x0FF8) == (value << 9 | size)) source = op & 7;
            else if (operation == 0xB000 && (op & 0x01FF) == (0x100 | size | value))
                source = op >> 9 & 7;
            else return null;
            if ((scratch & (1 << source)) != 0) return null;
            memory = operation | source << 9 | 0x100 | size;
        }
        // Keep separate bus accesses unless the image opts into RAM updates.
        if (_assembler.GeneratedCodeSizeOptions?.FoldNativeRamUpdates == true &&
            LoopRangeEligible(code[first].Offset, code[end].Offset))
            return new([setup], [memory | 0x18 | cursor]);
        return new([setup], [load, op, family | cursor << 9 | 0xC0 | value]);
    }

    // Both factors are words. A word store discards everything except the
    // swapped product's low half, including any overflow from Q15 doubling.
    private static ParallelPointers? PlanWordScale(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData, int comparedIndex = -1)
    {
        if (end - first is < 9 or > 15) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        int dstOffset = comparedIndex;
        if (comparedIndex >= 0)
        {
            // The comparison has already copied the index. Its first
            // use must be the exact doubling for the word destination.
            if (code[at++].Opcode != (0xD080 | comparedIndex << 9 | comparedIndex)) return null;
        }
        else if (!TryScaledIndex(code, ref at, end, index, false, out dstOffset, out int scale, out _) ||
            scale != 2 || at + 2 >= end) return null;
        int address = code[at++].Opcode, dst = address & 7, storeCursor = address >> 9 & 7;
        if ((address & 0xF1F8) != 0x2048 || dst == 7 || storeCursor == 7 || dst == storeCursor ||
            code[at++].Opcode != (0xD1C0 | storeCursor << 9 | dstOffset) ||
            !TryScaledIndex(code, ref at, end, index, false, out int srcOffset, out int stride, out _) ||
            stride != 2 || at >= end - 3) return null;

        int src = code[at].Opcode & 7, loadCursor = src;
        int value = code[end - 1].Opcode & 7;
        if ((code[at].Opcode & 0xF1F8) == 0x2048)
        {
            loadCursor = code[at++].Opcode >> 9 & 7;
            if (loadCursor == src || code[at++].Opcode != (0xD1C0 | loadCursor << 9 | srcOffset)) return null;
            if (code[at].Opcode == (0x7000 | value << 9)) at++;
            if (code[at++].Opcode != (0x3010 | value << 9 | loadCursor)) return null;
        }
        else
        {
            var read = code[at++];
            if (read.Opcode != (0x3030 | value << 9 | src) || read.Length != 4 ||
                read.ExtensionWord != (srcOffset << 12 | 0x0800)) return null;
        }
        int cursors = (1 << dst) | (1 << src) | (1 << storeCursor) | (1 << loadCursor);
        if (src == dst || src == storeCursor || loadCursor == dst || loadCursor == storeCursor ||
            (cursors & (liveAddresses | 0x80)) != 0) return null;

        // A word consumer can already have discarded the high half.
        // Accept an isolated SWAP or a pair of shifts extracting bits 16..31.
        int swap = 0x4840 | value;
        bool singleSwap = code[end - 2].Opcode == swap &&
            (code[end - 3].Opcode & ~0x107) == (0xC0C0 | value << 9);
        int product = end - (singleSwap ? 3 : 4);
        int mul = code[product].Opcode, gain = mul & 7;
        int scratch = (1 << dstOffset) | (1 << srcOffset) | (1 << value);
        if (at > product || value == index || gain == index || (scratch & (liveData | (1 << gain))) != 0 ||
            (mul & ~0x107) != (0xC0C0 | value << 9) ||
            code[end - 1].Opcode != (0x3080 | storeCursor << 9 | value)) return null;
        for (; at < product; at++)
        {
            var op = code[at];
            if (op.Opcode == (0x48C0 | value)) continue;
            if ((liveData & (1 << gain)) != 0 ||
                op.Opcode != (0x48C0 | gain) &&
                !(op.Opcode == (0x0280 | gain) && op.ExtensionLong == 65535)) return null;
        }
        int firstShift = code[end - 3].Opcode, secondShift = code[end - 2].Opcode;
        var loop = new List<int> { 0x3018 | value << 9 | src, mul };
        // The scalar rule can run before the loop header is canonical.
        if (IsQ15Shift(firstShift, secondShift, value) ||
            firstShift == (0xD080 | value << 9 | value) && secondShift == swap)
            loop.Add(0xD080 | value << 9 | value);
        else if (!(singleSwap || firstShift == swap && secondShift == (0x48C0 | value) ||
                   firstShift == (0x4240 | value) && secondShift == swap ||
                   firstShift == secondShift && (firstShift & 0xFFF8) is 0xE080 or 0xE088 &&
                   (firstShift & 7) == value)) return null;
        loop.Add(swap);
        loop.Add(0x30C0 | dst << 9 | value);
        return new([], loop);
    }

    // Bases 0..7 denote Dn copied into the cursor. Bases 8..14 are
    // existing address registers in a brief indexed operand.
    private readonly record struct StreamRead(int Base, int Cursor, int Scratch, int Opcode, int Stride, int Offset)
    {
        public int Value => Opcode >> 9 & 7;
        public int Setup => Base < 8 ? 0x2040 | Cursor << 9 | Base : 0;
    }

    private static bool TryStreamRead(IReadOnlyList<M68kEmittedInstruction> code, ref int at,
        int end, int index, int width, out StreamRead read)
    {
        read = default;
        if (!TryScaledIndex(code, ref at, end, index, true, out int scratch,
            out int stride, out int offset) || scratch == index) return false;
        int move = code[at].Opcode;
        int cursor, basis;
        if ((move & 0xF1F8) == 0x2040)
        {
            cursor = move >> 9 & 7;
            basis = move & 7;
            if (at + 2 >= end || code[at + 1].Opcode != (0xD1C0 | cursor << 9 | scratch)) return false;
            at += 2;
            if (width == 2 && (code[at].Opcode & 0xF1FF) == 0x7000)
            {
                // A zero extension may precede the unsigned word load.
                int clear = code[at++].Opcode;
                if (at >= end || ((clear ^ code[at].Opcode) & 0xE00) != 0) return false;
            }
            if ((code[at].Opcode & 63) != (0x10 | cursor)) return false;
        }
        else
        {
            cursor = move & 7;
            basis = 8 + cursor;
            if ((move & 0x38) != 0x30 || code[at].Length != 4 ||
                code[at].ExtensionWord != (scratch << 12 | 0x0800)) return false;
        }
        int op = code[at++].Opcode;
        if (width == 2 ? (op & 0xF1C0) != 0x3000 : (op & 0xF1C0) is not (0x2000 or 0xD080)) return false;
        read = new(basis, cursor, scratch, op, stride, offset);
        return cursor != 7 && read.Value != index;
    }

    // Two consecutive fields can consume the same cursor. Skip only
    // trailing padding, without reading any byte from it.
    private static bool ShareCursor(StreamRead left, StreamRead right, int width) =>
        left.Base == right.Base && left.Cursor == right.Cursor && left.Offset == 0 &&
        right.Offset == width && right.Stride == left.Stride && left.Stride >= width * 2;

    private static void SkipPadding(List<int> body, int cursor, int bytes)
    {
        if (bytes is > 0 and <= 8) body.Add(0x5088 | (bytes & 7) << 9 | cursor);
        else if (bytes > 8) body.AddRange([0x41E8 | cursor << 9 | cursor, bytes]);
    }

    private static ParallelPointers? PlanRecordSums(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData)
    {
        if (end - first < 6) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int at = first, scratch = 0, sums = 0;
        if (!ReadSum(out var left, out int addX) || !ReadSum(out var right, out int addY) ||
            at != end || !ShareCursor(left, right, 4)) return null;
        int cursor = left.Cursor;
        if ((liveAddresses & (1 << cursor)) != 0 || (liveData & scratch) != 0 ||
            ((scratch | (1 << index)) & (1 << left.Base)) != 0 ||
            (sums & (scratch | (1 << index) | (1 << left.Base) | (1 << (cursor + 8)))) != 0) return null;
        var plan = new ParallelPointers([], [addX, addY]);
        if (left.Setup != 0) plan.Setup.Add(left.Setup);
        SkipPadding(plan.Body, cursor, left.Stride - 8);
        return plan;

        bool ReadSum(out StreamRead read, out int add)
        {
            add = 0;
            if (!TryStreamRead(code, ref at, end, index, 4, out read)) return false;
            scratch |= 1 << read.Scratch;
            int op = read.Opcode;
            if ((op >> 12) == 2)
            {
                if (at >= end) return false;
                op = code[at++].Opcode;
                if ((op & 0xF1F8) is not (0xD080 or 0xD1C0) || (op & 7) != read.Value) return false;
                scratch |= 1 << read.Value;
            }
            int accumulator = (op >> 9 & 7) + ((op & 0x0100) != 0 ? 8 : 0);
            if (accumulator == 15) return false;
            sums |= 1 << accumulator;
            add = (op & ~63) | 0x18 | read.Cursor;
            return true;
        }
    }

    // One MOVE.W, a memory-source MULS/U.W and ADD.L or ADDA.L.
    // The multiply reads only the low halves and replaces the full product.
    private static ParallelPointers? PlanWordProduct(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int end, int index, int liveAddresses, int liveData, int partialCopy = -1)
    {
        if (end - first < 8 || (code[end - 2].Opcode & 0xF1F8) is not (0xC0C0 or 0xC1C0)) return null;
        for (int n = first; n < end; n++)
            if (code[n].Kind != M68kInstructionKind.Normal) return null;
        int at = first;
        if (!TryStreamRead(code, ref at, end - 2, index, 2, out var left) ||
            !TryStreamRead(code, ref at, end - 2, index, 2, out var right) ||
            left.Value == right.Scratch || left.Value == right.Value) return null;
        bool shared = ShareCursor(left, right, 2);
        if (!shared && (left.Cursor == right.Cursor || left.Stride != 2 || right.Stride != 2 ||
            left.Offset != 0 || right.Offset != 0)) return null;

        int x = left.Value, y = right.Value;
        int written = (1 << x) | (1 << y) | (1 << left.Scratch) | (1 << right.Scratch);
        for (; at < end - 2; at++)
        {
            int op = code[at].Opcode;
            if (op == (0x48C0 | x) || op == (0x48C0 | y)) continue;
            if ((op & 0xF1F8) != 0x3000) return null;
            int dest = op >> 9 & 7;
            if (dest == index) return null;
            if ((op & 7) == x && dest != y) x = dest;
            else if ((op & 7) == y && dest != x) y = dest;
            else return null;
            written |= 1 << dest;
        }

        int mul = code[end - 2].Opcode, add = code[end - 1].Opcode;
        int product = mul >> 9 & 7, accumulator = add >> 9 & 7;
        if (!(product == x && (mul & 7) == y || product == y && (mul & 7) == x) ||
            (add & 0xF1F8) is not (0xD080 or 0xD1C0) || (add & 7) != product) return null;
        int pointers = (1 << left.Cursor) | (1 << right.Cursor);
        int bases = (1 << left.Base) | (1 << right.Base);
        if (partialCopy >= 0 && (written & (1 << partialCopy)) == 0 ||
            (pointers & liveAddresses) != 0 || (written & liveData) != 0 ||
            ((written | (1 << index)) & bases) != 0) return null;
        if ((add & 0x0100) == 0 ? ((written | (1 << index)) & (1 << accumulator)) != 0 :
            accumulator == 7 || (pointers & (1 << accumulator)) != 0) return null;
        var setup = new List<int>();
        if (left.Setup != 0) setup.Add(left.Setup);
        if (!shared && right.Setup != 0) setup.Add(right.Setup);
        var plan = new ParallelPointers(setup,
            [0x3018 | product << 9 | left.Cursor, (mul & ~7) | 0x18 | right.Cursor, add]);
        if (shared) SkipPadding(plan.Body, left.Cursor, left.Stride - 4);
        return plan;
    }
}
