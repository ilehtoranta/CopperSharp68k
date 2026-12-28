/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
    // With both index and sum assigned to address registers, an
    // integer reduction may rebuild a scaled data operand on every
    // trip. Keep that operand in its original data register instead.
    private bool TryAdvanceAddressTerm(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 8 >= code.Count) return false;
        int index = code[i].Opcode & 7, length = code[i + 1].Opcode & 7;
        if (index == 7 || code[i].Opcode != (0x91C8 | index << 9 | index) ||
            code[i + 1].Opcode != (0xB1C0 | index << 9 | length) ||
            (code[i + 2].Opcode & 0xFF00) != 0x6400 ||
            (code[i + 3].Opcode & 0xF1FF) != (0x2008 | index)) return false;

        int term = code[i + 3].Opcode >> 9 & 7, at = i + 4, scaled = term;
        bool copied = (code[at].Opcode & 0xF1FF) == (0x2000 | term);
        if (copied)
        {
            if (i + 10 >= code.Count) return false;
            scaled = code[at++].Opcode >> 9 & 7;
            if (scaled == term) return false;
        }
        int op = code[at++].Opcode;
        int shift = op == (0xD080 | scaled << 9 | scaled) ? 1 :
            (op & 0xF1FF) == (0xE188 | scaled) ? op >> 9 & 7 : 0;
        if (shift is < 1 or > 3 || term == length || scaled == length) return false;
        int stride = 1 << shift;
        if (copied)
        {
            int combine = code[at++].Opcode;
            if (combine == (0xD080 | term << 9 | scaled)) stride++;
            else if (combine == (0x9080 | term << 9 | scaled)) stride = 1 - stride;
            else return false;
        }
        int use = code[at].Opcode, sum = use >> 9 & 7;
        int end = code[at + 3].Offset;
        if (stride > 8 || sum == 7 || sum == index ||
            (use & 0xF1FF) != (0xD1C0 | term) && (use & 0xF1FF) != (0x91C0 | term) ||
            code[at + 1].Opcode != (0x5288 | index) || !flow.TryGetFacts(end, out var output) ||
            (output.LiveAddressBefore & (1 << index)) != 0 ||
            !PrivateCountdown(code, i, i + 1, at + 2, (1 << length) | (1 << term) | (1 << scaled), flow,
                out var done, out var repeat)) return false;
        var plan = new ArithmeticStream();
        plan.Setup.Add(0x7000 | term << 9);
        plan.Body.Add(use);
        plan.Body.Add((stride > 0 ? 0x5080 : 0x5180) | (Math.Abs(stride) & 7) << 9 | term);
        return EmitArithmeticStream(code[i].Offset, end, length, length, 0, plan, repeat.Target,
            done.Target, [repeat, done], longCountdown: true, testLongLength: true);
    }

    // The setup and test belong to the same loop. No other branch,
    // address, call or public entry can reach the removed instructions.
    private bool PrivateCountdown(IReadOnlyList<M68kEmittedInstruction> code, int i, int test, int last,
        int dead, M68kInstructionDataflow flow, out BranchFixup done, out BranchFixup repeat,
        bool keepFlags = false)
    {
        done = repeat = default;
        int start = code[i].Offset, end = code[last + 1].Offset;
        var back = code[last];
        if ((back.Opcode & 0xFF00) != 0x6000 || back.TargetOffset != code[test].Offset ||
            code[test + 1].TargetOffset != end ||
            !TryGetBranch(code[test + 1].Offset, out done) || !TryGetBranch(back.Offset, out repeat) ||
            !HasSingleLoopEntry(start, end, repeat, start, back.Offset) || HasNamedEntry(start, end) ||
            !flow.TryGetFacts(end, out var exit) || (exit.LiveDataBefore & dead) != 0 ||
            !keepFlags && exit.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        for (int n = i; n <= last; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        return true;
    }

    // Sum (i + b) in reverse as n + ... + 1 and seed the
    // accumulator with (b - 1) * n. This removes the second
    // induction register. Keep the zero result in the load.
    private void UseBiasedCountdown(ArithmeticStream plan, int counter, int sum, int bias)
    {
        if (plan.LengthLoad is not { } load || plan.Prefix is not { Count: 1 } ||
            plan.Body.Count != 2 || plan.Setup.Count != 1) return;
        int op = plan.Body[0] & 0xF1F8;
        if (op is not (0xD080 or 0x9080)) return;
        int factor = op == 0xD080 ? bias - 1 : 1 - bias;
        int scale = Math.Abs(factor);
        // A single trip must amortize the setup. The 020 uses
        // two register doubles instead of a slow immediate shift.
        if (_cpu == M68kCpuTarget.M68000 && factor is not (-1 or 1 or 2 or 4) ||
            _cpu == M68kCpuTarget.M68020 && factor is not (-2 or -1 or 1 or 2 or 3 or 4) ||
            factor is not (-8 or -4 or -2 or -1 or 1 or 2 or 3 or 4 or 5 or 7 or 8 or 9)) return;
        int power = scale switch { 3 => 2, 5 => 4, 7 or 9 => 8, _ => scale };
        plan.Prefix = null;
        plan.LengthLoad = load with { Opcode = (ushort)((load.Opcode & 0xF1FF) | sum << 9) };
        plan.Setup.Clear();
        plan.Setup.Add(0x2000 | counter << 9 | sum);
        if (factor < 0) plan.Setup.Add(0x4480 | sum);
        if (power == 2 || power == 4 && _cpu == M68kCpuTarget.M68020)
        {
            plan.Setup.Add(0xD080 | sum << 9 | sum);
            if (power == 4) plan.Setup.Add(0xD080 | sum << 9 | sum);
        }
        else if (power != 1)
            plan.Setup.Add(0xE188 | System.Numerics.BitOperations.Log2((uint)power) << 9 | sum);
        if (power != scale)
            plan.Setup.Add((scale < power ? 0x9080 : 0xD080) | sum << 9 | counter);
        plan.Body.Clear();
        plan.Body.Add(op | sum << 9 | counter);
    }

    // A wrapping term a*i + b can advance in its old temporary.
    // The setup is needed only on the nonempty path. All operands
    // are full longwords, including the reduction and the step.
    private static int InductIndexTerm(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int step, int index, int length, int sum, ArithmeticStream plan, int live, out int bias)
    {
        bias = 0;
        int load = code[first].Opcode, temp = load >> 9 & 7;
        if (step - first == 2 && load == (0xD080 | sum << 9 | index) && code[first + 1].Opcode == load)
        {
            plan.Setup.Add(0x7000 | index << 9);
            plan.Body.Add(load);
            plan.Body.Add(0x5480 | index);
            return 2;
        }
        if (step - first is < 3 or > 5 || load != (0x2000 | temp << 9 | index) ||
            !RunBody.Distinct(temp, length, sum, index) || (live & (1 << temp)) != 0) return 0;
        int stride = 1, use = code[step - 1].Opcode, stop = step - 1;
        if (use != (0xB180 | temp << 9 | sum) && ((use & 0x0FFF) != (0x80 | sum << 9 | temp) ||
            (use >> 12) is not (8 or 9 or 12 or 13))) return 0;
        // An absolute addend can feed a wrapping sum directly. It
        // still executes exactly once on every nonempty iteration.
        var read = code[step - 2];
        bool sample = read.Length == 4 && read.Opcode == (0xD0B8 | temp << 9) &&
            (use & 0xF1F8) == 0xD080;
        if (sample) stop--;
        int saved = -1;
        for (int j = first + 1; j < stop; j++)
        {
            int adjust = code[j].Opcode;
            if (code[j].Length != 2) return 0;
            if (j == first + 1 && (adjust & 0xF1FF) == (0x2000 | temp))
            {
                // A scale such as 3*i can retain a copy while
                // shifting the other operand.
                saved = adjust >> 9 & 7;
                if (!RunBody.Distinct(saved, length, sum, index, temp) || (live & (1 << saved)) != 0)
                    return 0;
            }
            else if ((adjust & 0xF100) == 0x7000 && j + 1 < stop)
            {
                int reg = adjust >> 9 & 7, scale = adjust & 255;
                var mul = code[++j];
                if (scale is < 2 or > 127 || !RunBody.Distinct(reg, length, sum, index, temp) ||
                    reg == saved || (live & (1 << reg)) != 0 || mul.Length != 4 ||
                    mul.Opcode != (0x4C00 | reg) || mul.ExtensionWord != (temp << 12 | 0x0800)) return 0;
                stride *= scale;
                bias *= scale;
            }
            else if ((adjust & 0xF0FF) == (0x5080 | temp))
            {
                int value = (adjust >> 9 & 7) == 0 ? 8 : adjust >> 9 & 7;
                bias += (adjust & 0x0100) == 0 ? value : -value;
            }
            else if (adjust == (0xD080 | temp << 9 | index) ||
                saved >= 0 && adjust == (0xD080 | temp << 9 | saved)) stride++;
            else if (saved >= 0 && adjust == (0x9080 | temp << 9 | saved)) stride--;
            else
            {
                int shift = adjust == (0xD080 | temp << 9 | temp) ? 1 :
                    (adjust & 0xF1FF) == (0xE188 | temp) ? adjust >> 9 & 7 : 0;
                if (shift is < 1 or > 6) return 0;
                stride <<= shift;
                bias <<= shift;
            }
        }
        if (stride is < 1 or > 127 || bias is < -128 or > 127) return 0;
        plan.Setup.Add(0x7000 | temp << 9 | (bias & 255));
        if (stride > 8) plan.Setup.Add(0x7000 | index << 9 | stride);
        if (sample)
        {
            plan.Body.Add(0xD0B8 | sum << 9);
            plan.Body.Add(read.ExtensionWord);
        }
        plan.Body.Add(use);
        plan.Body.Add(stride <= 8 ? 0x5080 | (stride & 7) << 9 | temp : 0xD080 | temp << 9 | index);
        return stride;
    }

    // With an even stride the sum equals n * ((stride / 2) * n
    // + bias - stride / 2). Halving the constant avoids forming
    // the high word of a wide product. Keep the empty edge short.
    private bool TryEmitIndexProduct(int begin, int end, int length, int sum, int stride, int bias,
        ArithmeticStream plan, BranchFixup repeat, BranchFixup done, M68kEmittedInstruction? load = null)
    {
        int half = stride / 2, delta = bias - half;
        if (_cpu is not (M68kCpuTarget.M68040 or M68kCpuTarget.M68060) ||
            stride < 2 || (stride & (stride - 1)) != 0 || delta is < -8 or > 8 ||
            plan.Body.Count != 2 || (plan.Body[0] & 0xF1F8) is not (0xD080 or 0x9080)) return false;
        int use = plan.Body[0];
        bool subtract = (use >> 12) == 9;
        int bytes = 8 + (half != 1 ? 2 : 0) + (delta != 0 ? 2 : 0) +
            (load == null ? 4 : subtract ? 2 : 0);
        if (end - begin < bytes) return false;

        _assembler.RetireLoopAlignments(begin, end);
        MoveLabelsToOffset(begin + 2, end, begin);
        _buffer.Branches.Remove(repeat);
        _buffer.Branches.Remove(done);
        int tail = begin, result = sum;
        if (load is { } input)
        {
            // A zero length read straight into the accumulator is
            // also the result. Preserve the address, width and order.
            _buffer.WriteWord(input.Offset, (input.Opcode & 0xF1FF) | sum << 9);
        }
        else
        {
            // An existing initial value must survive the product.
            result = use & 7;
            Write(0x4A80 | length);
        }
        _buffer.Labels[done.Target] = end;
        _buffer.Branches.Add(new(tail, done.Target));
        Write(0x6702);
        Write(load == null ? 0x2000 | result << 9 | length : 0x2000 | length << 9 | sum);
        if (half != 1)
            Write(0xE188 | System.Numerics.BitOperations.Log2((uint)half) << 9 | result);
        if (delta != 0)
            Write((delta < 0 ? 0x5180 : 0x5080) | (Math.Abs(delta) & 7) << 9 | result);
        Write(0x4C00 | length);
        Write(0x0800 | result << 12);
        if (load == null) Write(use);
        else if (subtract) Write(0x4480 | result);
        if (tail < end) _buffer.RemoveBytes(tail, end - tail);
        return true;

        void Write(int word)
        {
            _buffer.WriteWord(tail, word);
            tail += 2;
        }
    }

    // Scheduling can place an independent accumulator load after
    // the length. Keep both reads in place and rotate only the
    // private branch-to-latch region that follows them.
    private bool TryFoldRotatedIndexTerm(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 7 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000 ||
            (code[i + 1].Opcode & 0xFF00) != 0x6000 ||
            code[i + 1].TargetOffset is not int at || !TryGetInstructionIndex(code, at, out int test) ||
            test < i + 5 || test > i + 8 || test + 2 >= code.Count) return false;
        int index = code[i].Opcode >> 9 & 7, length = code[test].Opcode & 7;
        int step = test - 1;
        var (_, sum) = LongOperands(code[step - 1].Opcode);
        int begin = code[i].Offset, end = code[test + 2].Offset;
        if (!RunBody.Distinct(index, length, sum) ||
            code[step].Opcode != (0x5280 | index) || code[test].Opcode != (0xB080 | index << 9 | length) ||
            (code[test + 1].Opcode & 0xFF00) != 0x6500 || code[test + 1].TargetOffset != code[i + 2].Offset ||
            !TryGetBranch(code[i + 1].Offset, out var entry) ||
            !TryGetBranch(code[test + 1].Offset, out var repeat) ||
            !HasSingleLoopEntry(begin, end, repeat, begin, code[test + 1].Offset) ||
            HasNamedEntry(begin, end) || !flow.TryGetFacts(end, out var exit) ||
            (exit.LiveDataBefore & ((1 << length) | (1 << index))) != 0 ||
            exit.LiveConditionsBefore != M68kConditionCodeSet.None) return false;
        for (int j = i; j <= test + 1; j++)
        {
            var op = code[j];
            if (op.Offset + op.Length != code[j + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
        }
        var plan = new ArithmeticStream();
        int stride = InductIndexTerm(code, i + 2, step, index, length, sum, plan,
            exit.LiveDataBefore, out int bias);
        if (stride == 0) return false;
        return TryEmitIndexProduct(begin, end, length, sum, stride, bias, plan, repeat, entry) ||
            EmitArithmeticStream(begin, end, length, length, 0, plan, repeat.Target, entry.Target,
                [repeat, entry], longCountdown: true, testLongLength: true);
    }

    // Induct the combined sample when the original loop recomputes
    // k * (base + i) for each element. Repeated addition and the
    // running value agree modulo 2^32, including across wraparound.
    private static bool TryInductScaledSample(IReadOnlyList<M68kEmittedInstruction> code,
        int first, int step, int index, int length, int sum, ArithmeticStream plan,
        M68kInstructionDataflow flow)
    {
        if (step - first is < 5 or > 11) return false;
        int load = code[first].Opcode, basis = load & 15, temp = load >> 9 & 7;
        int copy = code[first + 2].Opcode, term = copy >> 9 & 7;
        if ((load & 0xF1F0) != 0x2000 || basis == 15 ||
            !RunBody.Distinct(basis, temp, term, index, length, sum) ||
            code[first + 1].Opcode != (0xD080 | temp << 9 | index) ||
            copy != (0x2000 | term << 9 | temp)) return false;
        for (int n = first + 3; n < step - 1; n++)
            if (code[n].Opcode != (0xD080 | term << 9 | temp)) return false;
        int use = code[step - 1].Opcode;
        bool xor = use == (0xB180 | term << 9 | sum);
        if (!xor && ((use & 0x0FFF) != (0x80 | sum << 9 | term) ||
                (use >> 12) is not (8 or 9 or 12 or 13)) ||
            !flow.TryGetFacts(code[step + 2].Offset, out var exit) ||
            (exit.LiveDataBefore & (1 << temp | 1 << term)) != 0)
            return false;

        plan.Setup.Add(load);
        for (int n = first + 2; n < step - 1; n++) plan.Setup.Add(code[n].Opcode);
        plan.Body.Add(use);
        int scale = step - first - 3;
        plan.Body.Add(0x5080 | (scale & 7) << 9 | term);
        return true;
    }

    // An indexed reduction can retain its ascending index and use the
    // private length copy for loop control. On empty input the original
    // length already has the accumulator's initial value (zero).
    private bool TryUseIndexedLength(IReadOnlyList<M68kEmittedInstruction> code, int seed,
        M68kInstructionDataflow flow)
    {
        if (seed + 6 >= code.Count || (code[seed].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[seed].Opcode >> 9 & 7;
        // A scheduled length copy may immediately follow the index
        // seed. In that case the accumulator is already initialized.
        bool lateCopy = (code[seed + 1].Opcode & 0xF1F8) == 0x2000;
        int i = seed, touched = 0;
        if (!lateCopy)
        {
            // Other accumulators may have independent seeds. They still
            // need to be initialized when the loop executes zero times.
            if (seed < 2) return false;
            i = seed - 2;
            while ((code[i].Opcode & 0xF1F8) != 0x2000 && (code[i].Opcode & 0xF1FE) != 0x2038)
            {
                if (i == 0 || seed - i >= 8) return false;
                var literal = code[i + 1];
                int reg = literal.Opcode >> 9 & 7;
                if ((literal.Opcode & 0xF100) == 0x7000 || (literal.Opcode & 0xF1FF) == 0x203C)
                    touched |= 1 << reg;
                else if ((literal.Opcode & 0xF1FF) != 0x307C || reg == 7) return false;
                i--;
            }
        }
        var copy = code[lateCopy ? seed + 1 : i];
        bool absolute = (copy.Opcode & 0xF1FE) == 0x2038;
        int length = copy.Opcode >> 9 & 7;
        int sum = absolute ? code[i + 1].Opcode >> 9 & 7 : copy.Opcode & 7;
        if (!RunBody.Distinct(length, sum, index) ||
            !lateCopy && code[i + 1].Opcode != (0x7000 | sum << 9) ||
            (touched & (1 << length | 1 << sum | 1 << index)) != 0) return false;
        int test = seed + (lateCopy ? 2 : 1);
        int dead = (1 << length) | (1 << index);
        // A loop-invariant MOVEQ can bias an index reduction as
        // two consecutive additions. Start that index at the bias.
        bool quickBias = (code[test].Opcode & 0xF100) == 0x7000;
        if (quickBias || (code[test].Opcode & 0xF1FF) == 0x203C && code[test].Length == 6)
        {
            int mask = code[test].Opcode >> 9 & 7;
            if (mask == sum || (dead & (1 << mask)) != 0) return false;
            dead |= 1 << mask;
            test++;
        }
        if (code[test].Opcode != (0xB080 | index << 9 | length) ||
            (code[test + 1].Opcode & 0xFF00) != 0x6400 || test + 4 >= code.Count) return false;

        int step = test + 2;
        bool indexed = false;
        for (; step + 2 < code.Count && step <= test + 14; step++)
        {
            var op = code[step];
            if (op.Opcode == (0x5280 | index)) break;
            bool read = op.Length == 4 && (op.Opcode & 0xF1FF) == 0xD0B8;
            bool literal = op.Length == 6 && (op.Opcode & 0xF1FF) == 0x203C;
            bool address = (op.Opcode & 0xF1F8) is 0xD1C0 or 0x91C0 or 0x2008;
            bool product = _cpu != M68kCpuTarget.M68000 && op.Length == 4 &&
                (op.Opcode & 0xFFF8) == 0x4C00 && (op.ExtensionWord & 0x8FFF) == 0x0800;
            if (op.Kind != M68kInstructionKind.Normal ||
                !(read || literal || product || op.Length == 2 && IsCountedLoopInstruction(op.Opcode)) ||
                !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                f.Effects.WritesMemory != M68kMemorySet.None ||
                !read && f.Effects.ReadsMemory != M68kMemorySet.None ||
                ((f.Effects.UsesAddress | f.Effects.DefinesAddress) & (address ? 128 : 255)) != 0 ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & (1 << length)) != 0 ||
                (f.Effects.DefinesData & (1 << index)) != 0 ||
                f.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
            indexed |= (f.Effects.UsesData & (1 << index)) != 0;
        }
        if (!indexed || step < test + 4 || step + 2 >= code.Count || step > test + 14 ||
            !flow.TryGetFacts(code[step + 2].Offset, out var exit)) return false;
        bool canKeep = absolute && test == seed + 1 &&
            code[step].Offset - code[test + 2].Offset == 2 * (step - test - 2);
        bool keepCompare = canKeep &&
            ((exit.LiveDataBefore & dead) != 0 || exit.LiveConditionsBefore != M68kConditionCodeSet.None);
        if (!PrivateCountdown(code, i, test, step + 1, keepCompare ? 0 : dead, flow,
                out var done, out var repeat, keepFlags: keepCompare)) return false;

        var plan = new ArithmeticStream();
        int start = code[i].Offset, end = code[step + 2].Offset;
        if (absolute)
        {
            // Keep the original load as the only memory operation in
            // the preheader. Its flags can guard the entire loop if
            // the independent zero seed precedes the read.
            plan.LengthLoad = copy;
            plan.Prefix = [code[i + 1].Opcode];
        }
        else if (!lateCopy) plan.Setup.Add(code[i + 1].Opcode);
        for (int at = code[i + 2].Offset; at < code[seed].Offset; at += 2)
            (plan.Prefix ??= []).Add(_buffer.ReadWord(at));
        int afterSeed = seed + (lateCopy ? 2 : 1);
        if (quickBias)
        {
            int first = code[test + 2].Opcode, last = code[test + 3].Opcode;
            int extra = code[afterSeed].Opcode >> 9 & 7;
            int add = 0xD080 | sum << 9;
            if (step != test + 4 || !(first == (add | index) && last == (add | extra) ||
                    last == (add | index) && first == (add | extra))) return false;
            plan.Setup.Add(code[afterSeed].Opcode);
            plan.Body.Add(add | extra);
            plan.Body.Add(0x5280 | extra);
            UseBiasedCountdown(plan, length, sum, unchecked((sbyte)code[afterSeed].Opcode));
            return EmitArithmeticStream(start, end, length, sum, 0, plan, repeat.Target,
                done.Target, [repeat, done], longCountdown: true, compactEntry: true);
        }
        int bias = 0;
        int stride = keepCompare || test != afterSeed ? 0 :
            InductIndexTerm(code, test + 2, step, index, length, sum, plan, exit.LiveDataBefore, out bias);
        if (stride == 1) UseBiasedCountdown(plan, length, sum, bias);
        if (absolute && seed == i + 2 && TryEmitIndexProduct(code[i + 1].Offset, end, length, sum,
                stride, bias, plan, repeat, done, copy)) return true;
        if (stride == 0 && (keepCompare || test != afterSeed ||
            !TryInductScaledSample(code, test + 2, step, index, length, sum, plan, flow)))
        {
            // CMP.L saves two cycles over SUBQ.L at a 68000 latch.
            // Retaining the comparison also preserves both operands
            // and the flags at exit. A zero load has the same NZVC as
            // CMP.L 0,0 and neither instruction changes X.
            if (canKeep && (keepCompare || _cpu == M68kCpuTarget.M68000))
            {
                plan.Prefix!.Add(code[seed].Opcode);
                plan.LatchCompare = code[test].Opcode;
            }
            else plan.Setup.Add(code[seed].Opcode);
            for (int at = code[afterSeed].Offset; at < code[test].Offset; at += 2)
                plan.Setup.Add(_buffer.ReadWord(at));
            for (int at = code[test + 2].Offset; at < code[step + 1].Offset; at += 2)
                plan.Body.Add(_buffer.ReadWord(at));
        }
        return EmitArithmeticStream(start, end, length, sum, 0, plan, repeat.Target,
            done.Target, [repeat, done], longCountdown: true, compactEntry: true);
    }

    // A tail call can pass a decremented argument through two copies.
    // Once the transferred counter and its input both die at exit, keep
    // counting in the argument and let SUBQ supply the repeat condition.
    private bool TryFoldTailCountdown(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        // Register coalescing can leave the counter in its input
        // register. The exchange loop then starts directly at TST.
        bool copied = (code[i].Opcode & 0xF1F8) == 0x2000;
        int test = copied ? i + 1 : i;
        if (test + 5 >= code.Count) return false;
        int source = code[i].Opcode & 7, counter = copied ? code[i].Opcode >> 9 & 7 : source;
        if (copied && source == counter || code[test].Opcode != (0x4A80 | counter) ||
            (code[test + 1].Opcode & 0xFF00) != 0x6700) return false;

        bool swap = code[test + 2].Opcode == (0x5380 | counter);
        if (!swap && !copied) return false;
        int back = test + (swap ? 4 : 6);
        if (back + 1 >= code.Count) return false;
        int start = code[i].Offset, end = code[back + 1].Offset;
        int pair = (1 << counter) | (1 << source);
        if (!PrivateCountdown(code, i, test, back, pair, flow, out var done, out var repeat)) return false;

        if (!swap)
        {
            var step = code[i + 5];
            var (input, sum) = LongOperands(step.Opcode);
            if (code[i + 3].Opcode != (0x2000 | source << 9 | counter) ||
                code[i + 4].Opcode != (0x5380 | source) ||
                (step.Opcode & 0xF1F8) is not (0xD080 or 0x9080 or 0x8080 or 0xC080 or 0xB180) ||
                input != counter || (pair & (1 << sum)) != 0 ||
                code[i + 6].Opcode != (0x2000 | counter << 9 | source)) return false;
            var plan = new ArithmeticStream();
            plan.Body.Add((step.Opcode & 0xF1F8) == 0xB180 ?
                (step.Opcode & 0xF1FF) | source << 9 : (step.Opcode & ~7) | source);
            return EmitArithmeticStream(start, end, source, source, 0, plan, repeat.Target,
                done.Target, [repeat, done], longCountdown: true, testLongLength: true);
        }

        // Two independent exchanges cancel. Test parity once, retaining
        // the original EXG for odd counts, including data/address pairs.
        var exchange = code[test + 3];
        if ((exchange.Opcode & 0xF1F8) is not (0xC140 or 0xC148 or 0xC188) ||
            !flow.TryGetFacts(exchange.Offset, out var f) ||
            ((f.Effects.UsesData | f.Effects.DefinesData) & pair) != 0 ||
            ((f.Effects.UsesAddress | f.Effects.DefinesAddress) & 128) != 0) return false;
        // A private address register can just be a staging copy of
        // the odd result. Select its original data source directly.
        int odd = exchange.Opcode;
        if (!copied && i > 0 && (odd & 0xF1F8) == 0xC188)
        {
            var move = code[i - 1];
            int address = odd & 7, data = odd >> 9 & 7, alternate = move.Opcode & 7;
            if (move.Opcode == (0x2040 | address << 9 | alternate) &&
                alternate != source && alternate != data && move.Offset + 2 == start &&
                PlainOperand(move) && flow.TryGetFacts(end, out var output) &&
                (output.LiveAddressBefore & (1 << address)) == 0 &&
                HasSingleLoopEntry(move.Offset, end, repeat, move.Offset, code[back].Offset) &&
                !HasNamedEntry(move.Offset, end) &&
                !_assembler.HasRequestedAlignmentInRange(move.Offset + 1, end))
            {
                odd = 0x2000 | data << 9 | alternate;
                start = move.Offset;
            }
        }
        // On the 020 a bit test costs an extra cycle on zero input.
        // Retain the empty guard unless a copy also disappeared.
        bool guarded = !copied && start == code[i].Offset && _cpu == M68kCpuTarget.M68020;
        bool bit = !guarded && _cpu == M68kCpuTarget.M68020;
        _assembler.RetireLoopAlignments(start, end);
        MoveLabelsToOffset(start + 2, end, start);
        _buffer.Branches.Remove(repeat);
        _buffer.Branches.Remove(done);
        if (guarded)
        {
            _buffer.WriteWord(start, 0x4A80 | source);
            _buffer.Branches.Add(new(start + 2, done.Target));
            _buffer.WriteWord(start + 2, 0x6702);
            start += 4;
        }
        _buffer.WriteWord(start, (bit ? 0x0800 : 0xE208) | source); // BTST #0 or LSR.B #1
        if (bit) _buffer.WriteWord(start + 2, 0);
        int branch = start + (bit ? 4 : 2);
        _buffer.Branches.Add(new(branch, done.Target));
        _buffer.WriteWord(branch, bit ? 0x6702 : 0x6402);
        _buffer.WriteWord(branch + 2, odd);
        _buffer.RemoveBytes(branch + 4, end - branch - 4);
        return true;
    }

    // A counter used only in the comparison can be replaced by the
    // remaining unsigned length. Keep the order of every body operation.
    private bool TryUseRemainingLength(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 6 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7, length = code[i + 1].Opcode & 7;
        // A final immediate shift of the bound also establishes Z.
        // Leave the shift in the preheader and branch on it directly.
        var adjust = code[i + 1];
        bool shifted = adjust.Length == 2 && (adjust.Opcode & 0xF0F8) is 0xE080 or 0xE088;
        int test = i + (shifted ? 2 : 1);
        if (index == length || code[test].Opcode != (0xB080 | index << 9 | length) ||
            (code[test + 1].Opcode & 0xFF00) != 0x6400) return false;
        int pair = (1 << index) | (1 << length);
        int readData = 0;
        int step = test + 2;
        for (; step + 2 < code.Count && step <= test + 14; step++)
        {
            var op = code[step];
            if (op.Opcode == (0x5280 | index)) break;
            bool read = IsAbsoluteLoad(op);
            if (op.Kind != M68kInstructionKind.Normal ||
                !read && (op.Length != 2 || !(IsCountedLoopInstruction(op.Opcode) ||
                    (op.Opcode & 0xF1F8) == 0xC140)) ||
                !flow.TryGetFacts(op.Offset, out var f) || f.Effects.IsBarrier ||
                !read && (f.Effects.ReadsMemory | f.Effects.WritesMemory) != M68kMemorySet.None ||
                (f.Effects.UsesAddress | f.Effects.DefinesAddress) != 0 ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & pair) != 0 ||
                f.Effects.ReadsConditions != M68kConditionCodeSet.None) return false;
            // A narrow absolute load preserves upper bits but does not
            // consume them. Any following use is checked independently.
            if (!read) readData |= f.Effects.UsesData;
        }
        if (step == test + 2 || step + 2 >= code.Count || step > test + 14) return false;
        int start = code[i].Offset, end = code[step + 2].Offset;
        if (!PrivateCountdown(code, i, test, step + 1, pair, flow, out var done, out var repeat)) return false;
        var plan = new ArithmeticStream();
        if (shifted) plan.LengthLoad = adjust;
        // A final literal need only be written once on nonempty input.
        // Leave every preceding read in the loop, even if the literal
        // overwrites its destination. The latch supplies its own flags.
        int last = step;
        var tail = code[step - 1];
        if (step > test + 3 && (tail.Opcode & 0xF100) == 0x7000 &&
            (readData & (1 << (tail.Opcode >> 9 & 7))) == 0)
        {
            plan.Finish = tail.Opcode;
            last--;
        }
        for (int n = test + 2; n < last; n++)
        {
            var op = code[n];
            plan.Body.Add(op.Opcode);
            if (op.Length > 2) plan.Body.Add(op.ExtensionWord);
            if (op.Length == 6) plan.Body.Add(op.LastExtensionWord);
        }
        return EmitArithmeticStream(start, end, length, length, 0, plan, repeat.Target,
            done.Target, [repeat, done], longCountdown: true, testLongLength: true);
    }

    // After word-count selection, a full literal assignment following
    // an absolute read can also move past DBRA. The read has no input
    // registers, DBRA ignores CCR, and every entry takes at least one trip.
    private bool TrySinkCountdownLiteral(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (i == 0 || i + 1 >= code.Count || (code[i].Opcode & 0xF100) != 0x7000) return false;
        var load = code[i - 1];
        var literal = code[i];
        var back = code[i + 1];
        int counter = back.Opcode & 7;
        if ((back.Opcode & 0xFFF8) != 0x51C8 || back.TargetOffset != load.Offset ||
            (literal.Opcode >> 9 & 7) == counter || (load.Opcode >> 9 & 7) == counter ||
            !IsAbsoluteLoad(load) || !PlainOperand(load) || !PlainOperand(literal) ||
            load.Offset + load.Length != literal.Offset || literal.Offset + 2 != back.Offset ||
            back.Length != 4 || HasInternalLabel(back) || HasAddressFixup(back) ||
            _assembler.TryGetInstructionEffects(back.Offset, out _) ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !HasSingleLoopEntry(load.Offset, back.Offset + 4, repeat, load.Offset, back.Offset) ||
            HasNamedEntry(load.Offset, back.Offset + 4) ||
            _assembler.HasRequestedAlignmentInRange(load.Offset + 1, back.Offset + 4)) return false;
        _buffer.WriteWord(literal.Offset, back.Opcode);
        _buffer.WriteWord(back.Offset, 0);
        _buffer.WriteWord(back.Offset + 2, literal.Opcode);
        _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { OpcodeOffset = literal.Offset };
        return true;
    }

    private static bool IsAbsoluteLoad(M68kEmittedInstruction op) =>
        IsShortAbsoluteLoad(op) || op.Length == 6 && (op.Opcode & 0xF1FF) is 0x1039 or 0x2039 or 0x3039;

    // A fixed address is independent of both loop registers. Keep its
    // load in place in the body, even if the memory changes on every read.
    private static bool IsShortAbsoluteLoad(M68kEmittedInstruction op) =>
        op.Length == 4 && (op.Opcode & 0xF1FF) is 0x1038 or 0x2038 or 0x3038;

    // Folding a frame base or the complete read/add/store can leave
    // a direct access to d16(SP). Neither form changes the frame base.
    private static bool IsFixedFrameAccess(M68kEmittedInstruction op) =>
        IsFrameRead(op.Opcode) || op.Length == 4 &&
        ((op.Opcode & 0xFFF8) == 0x2F40 || (op.Opcode & 0xF1FF) is 0xD1AF or 0x91AF);

    // In a full-length call loop, pass base + i by advancing the base
    // itself. The call stays in its original place with its fixup and
    // effects. The long counter handles lengths outside DBRA's range.
    private bool TryAdvanceCallArgument(IReadOnlyList<M68kEmittedInstruction> code,
        int init, int back, M68kInstructionDataflow flow, BranchFixup repeat)
    {
        if (back < init + 7) return false;
        int head = init + 1, start = code[init].Offset, exit = code[back + 1].Offset;
        int index = code[init].Opcode >> 9 & 7, length = code[head].Opcode & 7;
        var check = code[head + 1];
        var copy = code[head + 2];
        var add = code[head + 3];
        var invoke = code[head + 4];
        int argument = copy.Opcode >> 9 & 7;
        if ((copy.Opcode & 0xF1F8) != 0x2000 || (add.Opcode & 0xFFF8) != (0xD080 | argument << 9) ||
            invoke.Kind != M68kInstructionKind.Call ||
            !_assembler.TryGetInstructionEffects(invoke.Offset, out var call) ||
            (call.UsesData & (1 << argument)) == 0) return false;
        int basis = copy.Opcode & 7, other = add.Opcode & 7;
        if (basis == index) (basis, other) = (other, basis);
        int privateData = (1 << index) | (1 << length) | (1 << basis);
        if (other != index || !RunBody.Distinct(index, length, basis, argument) ||
            ((call.UsesData | call.DefinesData) & privateData) != 0 ||
            !flow.TryGetFacts(exit, out var after) || (after.LiveDataBefore & privateData) != 0 ||
            after.LiveConditionsBefore != M68kConditionCodeSet.None || HasNamedEntry(start, exit) ||
            RisksLoopPadding(exit, 2)) return false;
        // The enclosing rotation pass already proved single entry, a
        // returning internal call and a straight-line register body.
        for (int p = head + 5; p < back - 1; p++)
            if (!flow.TryGetFacts(code[p].Offset, out var f) || f.Effects.IsBarrier ||
                ((f.Effects.UsesData | f.Effects.DefinesData) & privateData) != 0) return false;

        int empty = (check.Opcode & 0xFF00) == 0x6400 ? 0x6700 : 0x6F00; // BEQ or BLE
        _buffer.WriteWord(code[head].Offset, 0x4A80 | length);
        _buffer.WriteWord(check.Offset, empty | (check.Opcode & 255));
        _buffer.WriteWord(copy.Offset, 0x2000 | argument << 9 | basis);
        _buffer.WriteWord(add.Offset, 0x5280 | basis);
        _buffer.WriteWord(code[back - 1].Offset, 0x5380 | length);
        _buffer.WriteWord(code[back].Offset, 0x6600 | (code[back].Opcode & 255));
        _assembler.RetireLoopAlignments(start, exit, repeat.Target);
        _buffer.Labels[repeat.Target] = copy.Offset;
        MoveLabelsToOffset(start, start + 2, start + 2);
        _buffer.RemoveBytes(start, 2);
        return true;
    }

    // Keep an observable ascending index. After DBRA selection has had its
    // chance, rotate [compare, exit branch, body, BRA] into [BRA to test,
    // body, compare, continue branch]. A known first iteration skips the BRA.
    // The last ADDQ/SUBQ already tells whether the trip count is
    // zero. Branch straight to the body after the first iteration.
    // The entry test and its zero-trip path remain unchanged.
    private bool TryRotateCountdown(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i < 3 || i + 1 >= code.Count) return false;
        var back = code[i];
        var step = code[i - 1];
        if ((back.Opcode & 0xFF00) != 0x6000 || (step.Opcode & 0xF038) != 0x5000 ||
            (step.Opcode & 0xC0) == 0xC0 || back.TargetOffset is not int head || head >= step.Offset ||
            back.Offset - head > 116 || !TryGetBranch(back.Offset, out var repeat) ||
            step.Offset + 2 != back.Offset || flow.PredecessorsOf(i) is not [var prior] || prior != i - 1 ||
            !step.IsDecoded || !back.IsDecoded || HasInternalLabel(back) || HasControlTransferAddend(back) ||
            !HasOnlyLocalEntries(back, code, [prior]) || HasAddressFixup(step) || HasAddressFixup(back) ||
            _assembler.TryGetInstructionEffects(step.Offset, out _) ||
            _assembler.TryGetInstructionEffects(back.Offset, out _)) return false;
        int first = InstructionIndexAtOrAfter(code, head);
        if (first < 0 || first + 3 > i || code[first].Offset != head ||
            code[first].Opcode != (0x4A00 | (step.Opcode & 0xC7))) return false;
        var stop = code[first + 1];
        int body = code[first + 2].Offset, exit = back.Offset + back.Length;
        if ((stop.Opcode & 0xFF00) == 0x6F00)
            return TryRotatePositiveCountdown(code, first, i, flow, repeat);
        const M68kConditionCodeSet changed = M68kConditionCodeSet.Carry | M68kConditionCodeSet.Overflow;
        if (!code[first].IsDecoded || !stop.IsDecoded || stop.Offset != head + 2 ||
            (stop.Opcode & 0xFF00) != 0x6700 ||
            stop.TargetOffset != exit || stop.Offset + stop.Length != body ||
            code[i + 1].Offset != exit || !TryGetBranch(stop.Offset, out _) ||
            _assembler.TryGetInstructionEffects(head, out _) ||
            _assembler.TryGetInstructionEffects(stop.Offset, out _) ||
            !flow.TryGetFacts(body, out var enter) || (enter.LiveConditionsBefore & changed) != 0 ||
            !flow.TryGetFacts(exit, out var leave) || (leave.LiveConditionsBefore & changed) != 0 ||
            RotatedBodyLabel(body) is not { } target) return false;
        _buffer.WriteWord(back.Offset, 0x6600 | (back.Opcode & 255));
        _buffer.Branches[_buffer.Branches.IndexOf(repeat)] = repeat with { Target = target };
        _referencedLabelNames.Add(target);
        _unrelocatableLabelNames.Add(target);
        return true;
    }

    // With a positive seed, the initial TST/BLE always enters the body.
    // The test can follow the decrement instead. A call or assignment
    // that may change the counter still needs TST to handle signed wrap.
    private bool TryRotatePositiveCountdown(IReadOnlyList<M68kEmittedInstruction> code, int first,
        int latch, M68kInstructionDataflow flow, BranchFixup repeat)
    {
        if (first < 1 || first + 3 >= latch) return false;
        var seed = code[first - 1];
        var test = code[first];
        var stop = code[first + 1];
        var step = code[latch - 1];
        var back = code[latch];
        int reg = step.Opcode & 7, head = test.Offset;
        int body = code[first + 2].Offset, exit = back.Offset + back.Length;
        if (step.Opcode != (0x5380 | reg) || (seed.Opcode & 0xFF80) != (0x7000 | reg << 9) ||
            (seed.Opcode & 127) == 0 || seed.Offset + 2 != head ||
            !PlainOperand(seed) || !PlainOperand(test) || stop.Offset != head + 2 ||
            !stop.IsDecoded || stop.Kind != M68kInstructionKind.ConditionalBranch ||
            stop.TargetOffset != exit || stop.Offset + stop.Length != body || code[latch + 1].Offset != exit ||
            !TryGetBranch(stop.Offset, out _) || HasControlTransferAddend(stop) || HasInternalLabel(stop) ||
            _assembler.TryGetInstructionEffects(stop.Offset, out _) ||
            _assembler.HasRequestedAlignmentInRange(head + 1, exit) ||
            flow.PredecessorsOf(first).Count != 2 || !flow.PredecessorsOf(first).Contains(first - 1) ||
            !flow.PredecessorsOf(first).Contains(latch) ||
            flow.PredecessorsOf(first + 1) is not [var beforeStop] || beforeStop != first ||
            !HasOnlyLocalEntries(test, code, [first - 1, latch]) ||
            !HasOnlyLocalEntries(stop, code, [first])) return false;

        // A preserved counter takes values 1..127 before SUBQ. Subtraction
        // produces the same NZVC as TST even when a flag is live on exit.
        bool omit = true;
        for (int n = first + 2; n < latch; n++)
        {
            var op = code[n];
            if (op.Offset != code[n - 1].Offset + code[n - 1].Length || !op.IsDecoded ||
                op.Kind is not (M68kInstructionKind.Normal or M68kInstructionKind.Call) ||
                op.IsNonReturning || !flow.TryGetFacts(op.Offset, out var facts)) return false;
            if (omit && (flow.PredecessorsOf(n) is not [var prior] || prior != n - 1 ||
                !HasOnlyLocalEntries(op, code, [n - 1]))) omit = false;
            if (n == latch - 1) continue;
            if (op.Kind == M68kInstructionKind.Call)
            {
                if (!_assembler.TryGetInstructionEffects(op.Offset, out var call) ||
                    call.IndirectBranchTargets is not null || (call.DefinesData & (1 << reg)) != 0) omit = false;
            }
            else if (facts.Effects.IsBarrier || (facts.Effects.DefinesData & (1 << reg)) != 0) omit = false;
        }

        // Move the existing test when it is still needed. Relocations,
        // instruction effects and the register ABI stay with the call.
        if (RisksLoopPadding(exit, omit ? body - head : stop.Length)) return false;
        if (!omit)
        {
            int Place(int offset) => offset < head || offset >= back.Offset ? offset :
                offset < stop.Offset ? offset + back.Offset - stop.Offset : offset - 2;
            _buffer.RotateCodeRanges(head, stop.Offset, back.Offset, Place,
                (name, at) => name == repeat.Target ? head : Place(at));
        }
        else
        {
            // MOVEQ left the upper word clear. On the 68000 subtracting
            // from just the low word saves four cycles per iteration.
            if (_cpu == M68kCpuTarget.M68000) _buffer.WriteWord(step.Offset, 0x5340 | reg);
            MoveLabelsToOffset(stop.Offset, body, head);
        }
        _buffer.WriteWord(back.Offset, (omit ? 0x6600 : 0x6E00) | (back.Opcode & 255));
        _buffer.RemoveBytes(head, omit ? body - head : stop.Length);
        return true;
    }

    private string? RotatedBodyLabel(int body)
    {
        var scope = _assembler.AnalysisLabelNames;
        string? label = _buffer.Labels.FirstOrDefault(l => l.Value == body &&
            (scope == null || scope.Contains(l.Key))).Key;
        if (label != null || scope != null) return label;
        label = $"generated:rotated-body:{body:X}";
        if (_buffer.Labels.ContainsKey(label)) return null;
        _buffer.Labels.Add(label, body);
        return label;
    }

    // Moving a long-aligned loop header past one MOVEQ may cost
    // a padding word. Remember the distance to the back edge before
    // removing an address instruction in that particular loop.
    private Dictionary<string, int>? _originalLoopSpans;

    private void RecordAddressSaving(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        if (_cpu != M68kCpuTarget.M68020) return;
        for (int j = i + 1; j < code.Count && j <= i + 36; j++)
        {
            var back = code[j];
            if (back.Kind != M68kInstructionKind.UnconditionalBranch) continue;
            if (back.TargetOffset is int head && head < code[i].Offset &&
                _assembler.HasRequestedAlignmentInRange(head, head + 1) &&
                TryGetBranch(back.Offset, out var repeat))
                (_originalLoopSpans ??= new(StringComparer.Ordinal)).TryAdd(repeat.Target, back.Offset - head);
            break;
        }
    }

    // A nested loop can leave through a preceding block instead of
    // falling through at the latch. A free register already saved by
    // the method can count trips while the ascending index stays live.
    private bool TryCountDetachedLoop(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i + 7 >= code.Count || (code[i].Opcode & 0xF1FF) != 0x7000) return false;
        int index = code[i].Opcode >> 9 & 7;
        var limit = code[i + 1];
        bool immediate = limit.Opcode == (0x0C80 | index) && limit.Length == 6;
        int bodyIndex = i + (immediate ? 3 : 4);
        var test = code[bodyIndex - 2];
        var branch = code[bodyIndex - 1];
        int scratch = limit.Opcode >> 9 & 7, mask = immediate ? 0 : 1 << scratch;
        int trips = immediate ? unchecked((int)limit.ExtensionLong) : limit.Opcode & 127;
        if (trips is < 3 or > 127 ||
            !immediate && ((limit.Opcode & 0xF180) != 0x7000 || index == scratch ||
                test.Opcode != (0xB080 | index << 9 | scratch)) ||
            (branch.Opcode & 0xFF00) is not (0x6400 or 0x6C00 or 0x6200 or 0x6E00) || branch.Length is not (2 or 4) ||
            branch.TargetOffset is not int exit || exit >= code[i].Offset ||
            !TryGetBranch(branch.Offset, out var leave) ||
            !flow.TryGetFacts(exit, out var after) || after.LiveConditionsBefore != M68kConditionCodeSet.None ||
            !flow.TryGetFacts(code[bodyIndex].Offset, out var entry) ||
            entry.LiveConditionsBefore != M68kConditionCodeSet.None ||
            ((entry.LiveDataBefore | after.LiveDataBefore) & mask) != 0 ||
            !CanRewriteRegisterWindow(code, i + 1, bodyIndex - 2, flow) || !PlainOperand(code[i]) ||
            code[i].Offset + 2 != limit.Offset || test.Offset + test.Length != branch.Offset ||
            branch.Offset + branch.Length != code[bodyIndex].Offset || HasInternalLabel(branch) ||
            _assembler.TryGetInstructionEffects(branch.Offset, out _)) return false;

        bool called = false;
        int free = 0xFC & ~(entry.LiveDataBefore | after.LiveDataBefore | 1 << index | mask);
        int last = bodyIndex;
        for (; last + 1 < code.Count && last <= i + 36; last++)
        {
            var op = code[last];
            if (op.Offset + op.Length != code[last + 1].Offset || op.Offset - exit > 112) return false;
            if (op.Opcode == (0x5280 | index)) break;
            if (!flow.TryGetFacts(op.Offset, out var facts) ||
                !TryGetInductionEffects(op, facts, out var effects) ||
                (effects.DefinesData & (1 << index)) != 0) return false;
            called |= op.Kind == M68kInstructionKind.Call;
            free &= ~(effects.UsesData | effects.DefinesData);
        }
        if (!called || free == 0 || last + 2 >= code.Count || last > i + 36 ||
            !PlainOperand(code[last])) return false;
        var back = code[last + 1];
        if ((back.Opcode & 0xFF00) != 0x6000 || back.Length is not (2 or 4) || back.TargetOffset != limit.Offset ||
            !TryGetBranch(back.Offset, out var repeat) ||
            !IsPrivateInductionLoop(code, i + 1, flow, code[i].Offset, back, repeat) ||
            RisksLoopPadding(back.Offset + back.Length, branch.Length - (immediate ? 0 : 2))) return false;

        // A long immediate already saves a word after relaxation.
        // Otherwise a requested alignment must fit within this loop's
        // earlier savings, even if a new NOP is required.
        if (!immediate && _assembler.HasRequestedAlignmentInRange(limit.Offset, limit.Offset + 1) &&
            (_originalLoopSpans == null || !_originalLoopSpans.TryGetValue(repeat.Target, out int original) ||
                original < back.Offset - limit.Offset + 2)) return false;

        int saved = i - 1;
        while (saved >= 0 && saved >= i - 96 && code[saved].Opcode != 0x48E7) saved--;
        if (saved < 0 || saved < i - 96 || !PlainOperand(code[saved])) return false;
        int spare = 2;
        while (spare < 8 && ((free & (1 << spare)) == 0 ||
            (code[saved].ExtensionWord & (1 << (15 - spare))) == 0)) spare++;
        if (spare == 8) return false;

        // A short exit branch and the old comparison already pay for
        // the trip count and DBRA. The old BRA stays as the exit jump.
        int head = limit.Offset + 2, body = branch.Offset + branch.Length;
        int shift = body - head, dbra = back.Offset - shift;
        int done = _buffer.Branches.IndexOf(leave), again = _buffer.Branches.IndexOf(repeat);
        int Place(int at) => at < head || at >= back.Offset ? at :
            at < body ? at + back.Offset - body : at - shift;
        _buffer.RotateCodeRanges(head, body, back.Offset, Place,
            (name, at) => name == repeat.Target ? head : Place(at));
        _buffer.Branches[done] = leave with { OpcodeOffset = back.Offset };
        _buffer.Branches[again] = new BranchFixup(dbra, repeat.Target, CanRelaxToShort: false);
        int initial = (branch.Opcode & 0xFF00) is 0x6200 or 0x6E00 ? trips : trips - 1;
        _buffer.WriteWord(limit.Offset, 0x7000 | spare << 9 | initial);
        _buffer.WriteWord(dbra, 0x51C8 | spare);
        _buffer.WriteWord(dbra + 2, 0);
        if (shift > 4) _buffer.RemoveBytes(dbra + 4, shift - 4);
        return true;
    }

    // BRA head / body / Bcc exit / head / BRA body. Put the head
    // first so both the entry and the path into the body fall through.
    // The test remains after the body, with the opposite branch sense.
    private bool TryRotateSplitLoop(IReadOnlyList<M68kEmittedInstruction> code, int i)
    {
        var entry = code[i];
        int start = entry.Offset;
        if ((entry.Opcode & 0xFF00) != 0x6000 || entry.TargetOffset is not int head ||
            head <= start || head - start > 120 || !TryGetInstructionIndex(code, head, out int j) ||
            j < i + 3 || !TryGetBranch(start, out var first)) return false;
        var test = code[j - 1];
        int body = code[i + 1].Offset;
        if (test.Kind != M68kInstructionKind.ConditionalBranch || (test.Opcode & 0xF000) != 0x6000 ||
            test.TargetOffset is not int end || end <= head || end - start > 124 ||
            !TryGetInstructionIndex(code, end, out int exit) || exit < j + 2 ||
            !TryGetBranch(test.Offset, out var done)) return false;
        var jump = code[exit - 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset != body ||
            !TryGetBranch(jump.Offset, out var back) ||
            !HasSingleLoopEntry(start, end, back, start, start + 1) || HasNamedEntry(start, end) ||
            _assembler.HasRequestedAlignmentInRange(start + 1, body) ||
            _assembler.HasRequestedAlignmentInRange(body + 1, head) ||
            _assembler.HasRequestedAlignmentInRange(head + 1, end) ||
            _assembler.HasRequestedAlignmentInRange(body, body + 1) &&
            _assembler.HasRequestedAlignmentInRange(head, head + 1)) return false;
        for (int n = i; n < exit; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded ||
                HasInternalLabel(op) || HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _))
                return false;
            if (n == i || n == j - 1 || n == exit - 1) continue;
            // Keep each block straight-line, without PC-relative operands.
            if (op.Kind != M68kInstructionKind.Normal ||
                !(IsCountedLoopInstruction(op.Opcode) || (op.Opcode & 0xFFF8) is
                    0x4A00 or 0x4A40 or 0x4A80 or 0x4C40)) return false;
        }

        int headLength = jump.Offset - head, bodyLength = test.Offset - body;
        int latch = start + headLength + bodyLength;
        // Both unconditional branches disappear. One alignment word inside
        // the loop and one after it still fit in the vacated space.
        Span<ushort> words = stackalloc ushort[(headLength + bodyLength) / 2];
        for (int n = 0; n < words.Length; n++)
        {
            int at = 2 * n;
            words[n] = _buffer.ReadWord(at < headLength ? head + at : body + at - headLength);
        }
        // Keep IL markers and aliases on the corresponding instructions.
        var labels = _buffer.Labels;
        foreach (var (name, at) in labels.Where(p => p.Value >= body && p.Value < end).ToArray())
            labels[name] = at < head ? start + headLength + at - body : start + at - head;
        _buffer.Branches.Remove(first);
        _buffer.Branches.Remove(done);
        _buffer.Branches.Remove(back);
        for (int n = 0; n < words.Length; n++) _buffer.WriteWord(start + n * 2, words[n]);
        _buffer.WriteWord(latch, (test.Opcode & 0xFF00) ^ 0x0102);
        _buffer.Branches.Add(new(latch, first.Target));
        _buffer.RemoveBytes(latch + 2, end - latch - 2);
        return true;
    }

    // A detached loop may select a fallback value before a common store:
    // fallback, store, test, Bcc exit, sample, Bcc fallback, BRA store.
    // Enter at the same test. Put the sample first so both paths can
    // fall through to the test and only one back edge remains.
    private bool TryRotateSelectedValue(IReadOnlyList<M68kEmittedInstruction> code, int i,
        M68kInstructionDataflow flow)
    {
        if (i < 3 || code[i].Kind != M68kInstructionKind.ConditionalBranch ||
            (code[i].Opcode & 0xF000) != 0x6000 || code[i].TargetOffset is not int end ||
            end <= code[i].Offset || end - code[i].Offset > 120 ||
            !TryGetInstructionIndex(code, end, out int exit) || exit < i + 4) return false;
        var jump = code[exit - 1];
        var choose = code[exit - 2];
        var test = code[i - 1];
        if ((jump.Opcode & 0xFF00) != 0x6000 || jump.TargetOffset is not int join ||
            choose.Kind != M68kInstructionKind.ConditionalBranch || (choose.Opcode & 0xF000) != 0x6000 ||
            choose.TargetOffset is not int start || start >= join || join >= test.Offset ||
            end - start > 120 || !TryGetInstructionIndex(code, start, out int first) || first == 0 ||
            !TryGetInstructionIndex(code, join, out _) ||
            code[first - 1].Kind != M68kInstructionKind.UnconditionalBranch ||
            code[first - 1].Offset + code[first - 1].Length != start ||
            (test.Opcode & 0xF1F8) != 0xB080 ||
            !TryGetBranch(code[i].Offset, out var done) || !TryGetBranch(choose.Offset, out var select) ||
            !TryGetBranch(jump.Offset, out var back)) return false;

        var incoming = flow.PredecessorsOf(i - 1);
        if (incoming.Count != 2 || !incoming.Contains(i - 2)) return false;
        int entry = incoming[0] == i - 2 ? incoming[1] : incoming[0];
        if (entry < exit || (code[entry].Opcode & 0xFF00) != 0x6000 ||
            code[entry].TargetOffset != test.Offset || !TryGetBranch(code[entry].Offset, out var enter) ||
            !HasSingleLoopEntry(start - 1, end, enter, start, end) ||
            _assembler.HasRequestedAlignmentInRange(start, test.Offset) ||
            _assembler.HasRequestedAlignmentInRange(test.Offset + 1, end)) return false;
        int sample = code[i + 1].Offset;
        string? repeat = _buffer.Labels.FirstOrDefault(p => p.Value == sample).Key;
        if (repeat == null) return false;
        for (int n = first; n < exit; n++)
        {
            var op = code[n];
            if (op.Offset + op.Length != code[n + 1].Offset || !op.IsDecoded || HasInternalLabel(op) ||
                HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _)) return false;
            if (n == i || n >= exit - 2 || n == i - 1) continue;
            bool indexed = op.Opcode >> 12 is 1 or 2 or 3 && op.Length == 4 && (op.ExtensionWord & 0x100) == 0 &&
                ((op.Opcode & 0x38) == 0x30 && (op.Opcode >> 6 & 7) == 0 ||
                 (op.Opcode & 0x1C0) == 0x180 && (op.Opcode & 0x38) == 0);
            if (op.Kind != M68kInstructionKind.Normal ||
                !(indexed || IsCountedLoopInstruction(op.Opcode) ||
                    (op.Opcode & 0xFFF8) is 0x0C00 or 0x0C40 or 0x0C80)) return false;
        }

        int selectAt = start + choose.Offset - sample;
        // A 020 header can separate the two old word branches from
        // their targets. Keep the comparison aligned without putting
        // an executed NOP between the store and the test.
        bool aligned = _assembler.HasRequestedAlignmentInRange(test.Offset, test.Offset + 1);
        bool wide = aligned && ((selectAt - start) & 2) == 0;
        if (aligned && (_cpu != M68kCpuTarget.M68020 || choose.Length != 4 || jump.Length != 4))
            return false;
        int fallback = selectAt + (wide ? 4 : 2), latch = fallback + code[i].Offset - start;
        // The original exit guard relaxes to a short branch on the
        // same side of the alignment as its target.
        int saved = aligned ? (wide ? 4 : 6) : end - latch - 2;
        if (RisksLoopPadding(end, saved)) return false;
        Span<ushort> words = stackalloc ushort[(latch + 2 - start) / 2];
        for (int at = start; at <= latch; at += 2)
            words[(at - start) / 2] = at == latch ? (ushort)((code[i].Opcode & 0xFF00) ^ 0x0102)
                : at == selectAt ? (ushort)((choose.Opcode & 0xFF00) ^ (wide ? 0x0100 : 0x0102))
                : wide && at == selectAt + 2 ? (ushort)0
                : _buffer.ReadWord(at < selectAt ? sample + at - start : start + at - fallback);
        var labels = _buffer.Labels;
        foreach (var (name, at) in labels.Where(p => p.Value >= start && p.Value < end).ToArray())
            labels[name] = at < sample ? fallback + at - start :
                at == jump.Offset ? fallback + join - start : start + at - sample;
        _buffer.Branches.Remove(done);
        _buffer.Branches.Remove(select);
        _buffer.Branches.Remove(back);
        for (int n = 0; n < words.Length; n++) _buffer.WriteWord(start + n * 2, words[n]);
        _buffer.Branches.Add(new(selectAt, back.Target, CanRelaxToShort: !wide));
        _buffer.Branches.Add(new(latch, repeat));
        _buffer.RemoveBytes(latch + 2, end - latch - 2);
        return true;
    }

    private bool TryRotateIndexLoop(M68kInstructionDataflow dataflow)
    {
        var code = ExecutableCandidates(dataflow);
        for (int i = 1; i + 1 < code.Count; i++)
        {
            var back = code[i];
            if (back.Kind != M68kInstructionKind.UnconditionalBranch || (back.Opcode & 0xFF00) != 0x6000 ||
                back.TargetOffset is not { } head || head >= back.Offset || back.Offset - head > 120 ||
                (code[i - 1].Opcode & 0xFFF8) != 0x5280 || !TryGetBranch(back.Offset, out var repeat)) continue;
            int counter = code[i - 1].Opcode & 7;
            int first = InstructionIndexAtOrAfter(code, head);
            if (first < 1 || first + 3 >= i || code[first].Offset != head) continue;
            int init = first - 1;
            if (TryFoldOneBasedReduction(code, init, dataflow)) return true;
            // Avoid an unconditional entry jump even on zero-trip input.
            // A literal mask may separate the index seed from the test.
            int seed = (code[init].Opcode & 0xF1FF) == 0x203C ||
                (code[init].Opcode & 0xF100) == 0x7000 && (code[init].Opcode & 255) != 0 ? init - 1 : init;
            if (seed > 0 && (code[seed].Opcode & 0xF1F8) == 0x2000) seed--;
            if (seed >= 0 && TryUseIndexedLength(code, seed, dataflow)) return true;
            // A positive invariant limit can be either a MOVEQ or a
            // full long literal, for instance 256 in a byte-domain sum.
            bool hoisted = TryReadLoopLimit(code[init], out int limit, out int trips) && trips > 0 &&
                limit != counter && code[first].Opcode == (0xB080 | counter << 9 | limit);
            if (hoisted) init--;
            if (init < 0 || code[init].Opcode != (0x7000 | counter << 9)) continue;
            int test = first, scratch = -1;
            // Keep a comparison copy at body entry when it also supplies
            // an argument. Compare the index itself at the latch.
            int operand = counter;
            if ((code[test].Opcode & 0xF1FF) == (0x2000 | counter))
            {
                operand = code[test++].Opcode >> 9 & 7;
                if (operand == counter || test + 3 >= i) continue;
            }
            bool copy = operand != counter;
            if ((code[test].Opcode & 0xF180) == 0x7000)
            {
                scratch = code[test].Opcode >> 9 & 7;
                if (scratch == counter || scratch == operand || (code[test].Opcode & 127) == 0) continue;
                test++;
            }
            var compare = code[test];
            bool immediate = compare.Opcode == (0x0C80 | operand) && compare.Length == 6;
            if (immediate ? scratch >= 0 :
                (compare.Opcode & 0xFFF8) != (0xB080 | operand << 9) ||
                scratch >= 0 && (compare.Opcode & 7) != scratch) continue;
            var branch = code[test + 1];
            int body = code[test + 2].Offset, exit = code[i + 1].Offset;
            if (branch.Kind != M68kInstructionKind.ConditionalBranch || branch.TargetOffset != exit ||
                (branch.Opcode & 0xFF00) is not (0x6400 or 0x6C00 or 0x6200 or 0x6E00) ||
                !TryGetBranch(branch.Offset, out var leave) ||
                !dataflow.TryGetFacts(body, out var entry) ||
                !HasSingleLoopEntry(code[init].Offset, exit, repeat, body, back.Offset)) continue;
            bool knownTrip = (hoisted || scratch >= 0 || immediate && compare.ExtensionLong is > 0 and <= int.MaxValue) &&
                entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                (scratch < 0 || (entry.LiveDataBefore & (1 << scratch)) == 0);
            if (!knownTrip && (copy || (branch.Opcode & 0xFF00) is 0x6200 or 0x6E00) ||
                copy && (!dataflow.TryGetFacts(exit, out var output) ||
                    (output.LiveDataBefore & (1 << operand)) != 0)) continue;
            bool safe = true, needsCountdown = false, fixedCall = false;
            int bound = compare.Opcode & 7;
            bool variable = !knownTrip && !immediate && first == test && bound != counter;
            // An inclusive comparison reaches limit + 1 at exit. Keep
            // that value representable even when the limit is 32767.
            bool inclusive = (branch.Opcode & 0xFF00) is 0x6200 or 0x6E00;
            bool wordTest = knownTrip && immediate &&
                compare.ExtensionLong <= (inclusive ? short.MaxValue - 1 : short.MaxValue);
            for (int n = init; n <= i; n++)
            {
                var op = code[n];
                if (wordTest && n >= test + 2 && n < i - 1 &&
                    (!dataflow.TryGetFacts(op.Offset, out var facts) || facts.Effects.IsBarrier ||
                        (facts.Effects.DefinesData & (1 << counter)) != 0)) wordTest = false;
                if (!op.IsDecoded || op.Offset + op.Length != code[n + 1].Offset || HasInternalLabel(op))
                { safe = false; break; }
                // On a guaranteed first trip the body stays intact. The call
                // can read or change the full index. Keep the long compare.
                if (knownTrip && n >= test + 2 && n < i - 1 && op.Kind == M68kInstructionKind.Call &&
                    !op.IsNonReturning && IsInternalLoopCall(op) &&
                    (op.TargetOffset is not { } target || target < head || target >= exit) &&
                    (!_assembler.TryGetInstructionEffects(op.Offset, out var effects) ||
                        effects.IndirectBranchTargets is null))
                {
                    fixedCall = true;
                    wordTest = false;
                    continue;
                }
                // Rotate the call with its fixup and ABI annotation. The
                // callee must leave both the index and the bound untouched.
                if (variable && n >= test + 2 && n < i - 1 && op.Kind == M68kInstructionKind.Call &&
                    !op.IsNonReturning && IsInternalLoopCall(op) &&
                    _assembler.TryGetInstructionEffects(op.Offset, out var call) && call.StackDelta == 0 &&
                    call.ReadsConditions == M68kConditionCodeSet.None && call.IndirectBranchTargets is null &&
                    ((call.UsesData | call.DefinesData) & ((1 << bound) | (1 << counter))) == 0)
                {
                    needsCountdown = true;
                    continue;
                }
                bool fixedAccess = variable && n >= test + 2 &&
                    (IsShortAbsoluteLoad(op) || IsFixedFrameAccess(op));
                needsCountdown |= fixedAccess;
                // The trip count is known before entry. A register
                // product in a short mapped sum is nontrapping and
                // needs no incoming flags, even on the first iteration.
                bool product = knownTrip && i == test + 6 && n == test + 3 &&
                    ((op.Opcode & 0xF0F8) == 0xC0C0 ||
                     _cpu != M68kCpuTarget.M68000 && (op.Opcode & 0xFFF8) == 0x4C00 &&
                     op.Length == 4 && (op.ExtensionWord & 0x8FFF) == 0x0800);
                if (HasAddressFixup(op) || _assembler.TryGetInstructionEffects(op.Offset, out _) ||
                    n != i && n != test + 1 && (op.Kind != M68kInstructionKind.Normal ||
                        n >= test + 2 && !IsCountedLoopInstruction(op.Opcode) && !fixedAccess && !product))
                { safe = false; break; }
            }
            if (!safe) continue;

            // If the original ascending index is used in the body, the
            // dead length can count down independently. Enter through DBRA
            // so that a zero length skips the body without a separate test.
            // The 020 favors CMP/Bcc with a separate ascending index.
            // Moving a call or fixed load behind an entry branch may also
            // cost another alignment word, so leave those loops in place.
            bool countdown = _cpu != M68kCpuTarget.M68020 && variable &&
                entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                branch.Length == 4 && back.Length == 4 && leave.CanRelaxToShort &&
                dataflow.TryGetFacts(exit, out var after) && after.LiveConditionsBefore == M68kConditionCodeSet.None &&
                (after.LiveDataBefore & (1 << bound)) == 0 &&
                HasUnsignedWordBound(code, init, bound, dataflow, out _, acceptQuickMask: true);
            if (countdown)
            {
                int framePointers = 0;
                for (int n = test + 2; n < i; n++)
                {
                    // Calls were checked against both registers above.
                    if (code[n].Kind == M68kInstructionKind.Call)
                    {
                        framePointers = 0;
                        continue;
                    }
                    int reg = code[n].Opcode >> 9 & 7;
                    bool frame = IsFixedFrameAccess(code[n]) ||
                        (code[n].Opcode & 0xF1F8) is 0x2080 or 0x2140 &&
                        (framePointers & (1 << reg)) != 0;
                    // Keep memory traversals with the pointer induction
                    // pass and its cursor, stride and alias checks.
                    if (!dataflow.TryGetFacts(code[n].Offset, out var f) || f.Effects.IsBarrier ||
                        !frame && ((f.Effects.ReadsMemory | f.Effects.WritesMemory) != M68kMemorySet.None &&
                            !IsShortAbsoluteLoad(code[n]) ||
                            (f.Effects.UsesAddress | f.Effects.DefinesAddress) != 0) ||
                        ((f.Effects.UsesData | f.Effects.DefinesData) & (1 << bound)) != 0 ||
                        n < i - 1 && (f.Effects.DefinesData & (1 << counter)) != 0)
                    {
                        countdown = false;
                        break;
                    }
                    framePointers &= ~f.Effects.DefinesAddress;
                    if (IsFrameAddress(code[n].Opcode)) framePointers |= 1 << reg;
                }
            }

            if (variable && !countdown && first == test && i == test + 4 &&
                (code[test + 2].Opcode & 0xF1F8) == 0xD080 &&
                TryUseRemainingLength(code, init, dataflow)) return true;
            if (needsCountdown && !countdown)
            {
                if (variable && test == init + 1 && entry.LiveConditionsBefore == M68kConditionCodeSet.None &&
                    TryAdvanceCallArgument(code, init, i, dataflow, repeat)) return true;
                continue;
            }
            if (variable && !countdown && _cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68020 &&
                TryReverseIndexReduction(code, init, dataflow, guardEntry: true)) return true;
            if (copy || fixedCall)
            {
                // A sole back edge still targets the old header. Keep the
                // optional MOVE there and drop the first (untaken) branch.
                int start = copy ? head + 2 : head;
                int shift = branch.Offset - start;
                int Map(int offset) => offset < start || offset >= back.Offset ? offset :
                    offset < branch.Offset ? offset + back.Offset - branch.Offset : offset - shift;
                _buffer.RotateCodeRanges(start, branch.Offset, back.Offset, Map,
                    (name, at) => name == repeat.Target ? head : Map(at));
                if (copy)
                    _buffer.WriteWord(back.Offset - compare.Length, immediate ? 0x0C80 | counter :
                        0xB080 | counter << 9 | scratch);
                _buffer.WriteWord(back.Offset, ((branch.Opcode & 0xFF00) ^ 0x100) | (back.Opcode & 255));
                _buffer.RemoveBytes(start, branch.Length);
                return true;
            }
            string? label = RotatedBodyLabel(body);
            if (label == null) continue;
            int move = branch.Offset - head;
            int Place(int offset) => offset < head || offset >= back.Offset ? offset :
                offset < branch.Offset ? offset + back.Offset - branch.Offset : offset - move;
            int repeatIndex = _buffer.Branches.IndexOf(repeat);
            _buffer.Branches[repeatIndex] = repeat with { Target = label };
            _buffer.Branches[_buffer.Branches.IndexOf(leave)] = leave with { Target = repeat.Target };
            _buffer.RotateCodeRanges(head, branch.Offset, back.Offset, Place, (_, at) => Place(at));
            _buffer.WriteWord(back.Offset, ((branch.Opcode & 0xFF00) ^ 0x100) | (back.Opcode & 255));
            _referencedLabelNames.Add(label);
            _unrelocatableLabelNames.Add(label);
            if (countdown)
            {
                int latch = back.Offset - move;
                _assembler.MoveLoopAlignment(repeat.Target, label);
                _buffer.Branches[repeatIndex] =
                    new BranchFixup(latch, label, CanRelaxToShort: false);
                MoveLabelsToOffset(latch + 2, exit, latch);
                _buffer.WriteWord(latch, 0x51C8 | bound);
                _buffer.WriteWord(latch + 2, 0);
                _buffer.RemoveBytes(latch + 4, exit - latch - 4);
                // The original span is bounded by 120 bytes, so the short
                // jump stays in range even if alignment inserts a word.
                MoveLabelsToOffset(head + 2, head + 4, head);
                _buffer.WriteWord(head, 0x6002);
                _buffer.RemoveBytes(head + 2, 2);
                return true;
            }
            // A zero-based index with just the latch increment stays in
            // 0..bound. Word subtraction gives identical NZVC throughout
            // this range and needs no scratch register for the bound.
            if (wordTest)
            {
                int at = back.Offset - move;
                _buffer.WriteWord(at, 0x0C40 | counter);
                _buffer.WriteWord(at + 2, (int)compare.ExtensionLong);
                _buffer.RemoveBytes(at + 4, 2);
            }
            if (knownTrip) _buffer.RemoveBytes(head, branch.Length);
            else _buffer.WriteWord(head, 0x6000 | (branch.Opcode & 255));
            return true;
        }
        return false;
    }
}
