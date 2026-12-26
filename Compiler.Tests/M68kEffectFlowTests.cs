/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kEffectFlowTests(ITestOutputHelper output)
{
    private static uint LoopReference(uint x, uint y, bool pressure)
    {
        uint a = 0, b = 1, c = 2, d = 3, e = 4;
        for (uint i = 0; i < y; i++)
        {
            a = ((a + x) ^ 0x12345678) + (i & 0x12345678);
            b += a;
            c ^= b;
            d += c;
            e ^= d;
        }
        return pressure ? a + b + c + d + e : a;
    }

    private static uint TwinReference(uint x, uint y)
    {
        uint a = 0;
        for (uint i = 0; i < y; i++)
            a = (((a + x) ^ 0x12345678) + i) ^ 0x12345678;
        return a;
    }

    private static uint ChangingReference(uint x, uint y)
    {
        uint sum = 0;
        for (uint i = 0; i < y; i++) sum += ((x + i) ^ 37) + 3;
        return sum;
    }

    private static uint ObservedReference(uint x, uint y)
    {
        for (uint i = 0; i < y; i++) x = (x + i) ^ 7;
        return x;
    }

    [Theory]
    [CpuBudget(66, 328, 66, 71, 66, 28, 66, 28, nameof(EffectFlowFixture.ReadOnly))]
    [CpuBudget(76, 374, 76, 81, 76, 33, 76, 33, nameof(EffectFlowFixture.Mutating))]
    [CpuBudget(36, 168, 36, 35, 36, 14, 36, 14, nameof(EffectFlowFixture.Masks))]
    [CpuBudget(46, 178, 46, 39, 46, 16, 46, 16, nameof(EffectFlowFixture.SplitMask))]
    [CpuBudget(54, 330, 46, 76, 46, 18, 46, 18, nameof(EffectFlowFixture.Across))]
    [CpuBudget(52, 338, 48, 82, 48, 19, 48, 19, nameof(EffectFlowFixture.Signed))]
    [CpuBudget(58, 466, 58, 89, 58, 21, 58, 21, nameof(EffectFlowFixture.Other))]
    [CpuBudget(34, 258, 24, 58, 24, 8, 24, 8, nameof(EffectFlowFixture.Direct))]
    [CpuBudget(76, 368, 78, 80, 78, 33, 78, 33, nameof(EffectFlowFixture.Disjoint))]
    [CpuBudget(22, 124, 22, 27, 22, 9, 22, 9, nameof(EffectFlowFixture.Repeat))]
    [CpuBudget(42, 244, 42, 54, 42, 21, 42, 21, nameof(EffectFlowFixture.Distinct))]
    [CpuBudget(32, 162, 32, 37, 32, 14, 32, 14, nameof(EffectFlowFixture.Minimum))]
    [CpuBudget(24, 98, 24, 23, 26, 9, 26, 9, nameof(EffectFlowFixture.Limit))]
    [CpuBudget(16, 128, 16, 28, 16, 9, 16, 9, nameof(EffectFlowFixture.ReadTwice))]
    [CpuBudget(74, 348, 74, 77, 74, 30, 74, 30, nameof(EffectFlowFixture.StoreJoin))]
    [CpuBudget(76, 344, 76, 76, 76, 30, 76, 30, nameof(EffectFlowFixture.DifferentField))]
    [CpuBudget(40, 2846, 44, 568, 40, 297, 40, 297, nameof(EffectFlowFixture.LoopMask))]
    [CpuBudget(40, 2474, 42, 473, 40, 266, 40, 266, nameof(EffectFlowFixture.Twin))]
    [CpuBudget(72, 4182, 76, 770, 72, 497, 72, 497, nameof(EffectFlowFixture.Pressure))]
    [CpuBudget(50, 1024, 58, 204, 44, 16, 44, 16, nameof(EffectFlowFixture.PureLoop))]
    [CpuBudget(50, 2958, 56, 609, 50, 301, 50, 301, nameof(EffectFlowFixture.ChangingLoop))]
    [CpuBudget(32, 276, 36, 78, 32, 27, 32, 27, nameof(EffectFlowFixture.FixedPure))]
    [CpuBudget(48, 228, 48, 48, 48, 19, 48, 19, nameof(EffectFlowFixture.SelectField))]
    [CpuBudget(60, 286, 60, 62, 60, 25, 60, 25, nameof(EffectFlowFixture.CombineFields))]
    [CpuBudget(80, 1632, 88, 335, 80, 190, 80, 190, nameof(EffectFlowFixture.UpdateField))]
    [CpuBudget(94, 5120, 102, 1193, 94, 476, 94, 476, nameof(EffectFlowFixture.Observed))]
    [CpuBudget(18, 98, 18, 22, 18, 6, 18, 6, nameof(EffectFlowFixture.Bounded))]
    [CpuBudget(34, 1242, 44, 260, 34, 141, 34, 141, nameof(EffectFlowFixture.Correlated))]
    [CpuBudget(38, 330, 46, 86, 38, 34, 38, 34, nameof(EffectFlowFixture.Partial))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(EffectFlowFixture).Assembly.Location,
            EntryPoint = typeof(EffectFlowFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint mask = 0x12345678;
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 0xff, 256, 511, 512, 0x7fff, 0x8000, 0xffff, 0x1234abcd, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 1, 2, 7, 32 })
        {
            uint expected = name switch
            {
                nameof(EffectFlowFixture.ReadOnly) => x + x + y,
                nameof(EffectFlowFixture.Mutating) => x + (x ^ 7) + y,
                nameof(EffectFlowFixture.Masks) => ((x & mask) + (y ^ mask)) | mask,
                nameof(EffectFlowFixture.SplitMask) => y == 0 ? (x ^ mask) + 1 : (x ^ mask) + (y & mask),
                nameof(EffectFlowFixture.Across) => (ushort)x / 13u + (y == 0 ? 0u : (ushort)x % 13u),
                nameof(EffectFlowFixture.Signed) => unchecked((uint)((short)x % 13 + (y == 0 ? 0 : (short)x / 13))),
                nameof(EffectFlowFixture.Other) => (ushort)x / 13u + (y == 0 ? 0u : (ushort)x % 17u),
                nameof(EffectFlowFixture.Direct) => (ushort)x / 13u + (ushort)x % 13u,
                nameof(EffectFlowFixture.Disjoint) => x + x + (y ^ 7),
                nameof(EffectFlowFixture.Repeat) => ((x ^ 37) + 3) * 2,
                nameof(EffectFlowFixture.Distinct) => ((x ^ 37) + 3) + ((y ^ 37) + 3),
                nameof(EffectFlowFixture.Minimum) => Math.Min(x, y) + 3,
                nameof(EffectFlowFixture.Limit) => x > 255 ? 255u : x,
                nameof(EffectFlowFixture.ReadTwice) => x + y,
                nameof(EffectFlowFixture.StoreJoin) => y == 0 ? x + 7 : x - 3,
                nameof(EffectFlowFixture.DifferentField) => y == 0 ? x + 7 : y,
                nameof(EffectFlowFixture.LoopMask) => LoopReference(x, y, false),
                nameof(EffectFlowFixture.Twin) => TwinReference(x, y),
                nameof(EffectFlowFixture.Pressure) => LoopReference(x, y, true),
                nameof(EffectFlowFixture.PureLoop) => y * ((x ^ 37) + 3),
                nameof(EffectFlowFixture.ChangingLoop) => ChangingReference(x, y),
                nameof(EffectFlowFixture.FixedPure) => 8 * ((x ^ 37) + 3),
                nameof(EffectFlowFixture.SelectField) => y + 3,
                nameof(EffectFlowFixture.CombineFields) => x ^ y,
                nameof(EffectFlowFixture.UpdateField) => x + y * (y - 1) / 2,
                nameof(EffectFlowFixture.Observed) => ObservedReference(x, y),
                nameof(EffectFlowFixture.Bounded) => 16 * x + 120,
                nameof(EffectFlowFixture.Correlated) => x * y + y * (y - 1) / 2,
                nameof(EffectFlowFixture.Partial) => x * Math.Min(y, 7u),
                _ => throw new InvalidOperationException()
            };
            Check((int)x, (int)y, expected);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
        void Check(int i, int n, uint expected)
        {
            bus.WriteLong(0x2004, (uint)n);
            bus.WriteLong(0x2008, (uint)i);
            Array.Fill(bus.Memory, (byte)0xa5, 0x17f00, 0x100);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int k = 0; k < 5000 && cpu.State.ProgramCounter != 0x1000; k++)
            {
                cpu.ExecuteInstruction();
                // Change the device value as soon as the first helper has read it.
                if (name == nameof(EffectFlowFixture.ReadTwice) && cpu.State.D[0] == (uint)i)
                    bus.WriteLong(0x2008, (uint)n);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
    }
}

public static class EffectFlowFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x2008, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x2004, 0);

    private const uint Mask = 0x12345678;
    private struct Pair
    {
        public uint First;
        public uint Second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Init(ref Pair p, uint x, uint y)
    {
        p.First = x;
        p.Second = y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Look(ref Pair p) => p.Second;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Change(ref Pair p)
    {
        p.First ^= 7;
        return p.Second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ChangeSecond(ref Pair p)
    {
        p.Second ^= 7;
        return p.Second;
    }

    public static uint Disjoint()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        uint b = ChangeSecond(ref p);
        return (a + p.First) + b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Mix(uint x) => (x ^ 37) + 3;

    public static uint Repeat()
    {
        uint x = X();
        return Mix(x) + Mix(x);
    }

    public static uint Distinct()
    {
        uint x = X(), y = Y();
        return Mix(x) + Mix(y);
    }

    public static uint ReadTwice() => X() + X();

    private static uint Min(uint x, uint y)
    {
        if (x < y) return x;
        return y;
    }

    private static uint Clamp(uint x)
    {
        if (x > 255) return 255;
        return x;
    }

    public static uint Minimum() => Min(X(), Y()) + 3;
    public static uint Limit() => Clamp(X());

    public static uint StoreJoin()
    {
        uint x = X(), y = Y();
        Pair p = default;
        Init(ref p, x, y);
        if (y == 0) p.Second = x + 7;
        else p.Second = x - 3;
        return Look(ref p);
    }

    public static uint DifferentField()
    {
        uint x = X(), y = Y();
        Pair p = default;
        Init(ref p, x, y);
        if (y == 0) p.Second = x + 7;
        else p.First = x - 3;
        return Look(ref p);
    }

    public static uint LoopMask()
    {
        uint y = Y(), a = 0;
        for (uint i = 0; i < y; i++)
            a = ((a + APTR.ReadUInt32((APTR)0x2008, 0)) ^ Mask) + (i & Mask);
        return a;
    }

    public static uint Twin()
    {
        uint y = Y(), a = 0;
        for (uint i = 0; i < y; i++)
            a = (((a + APTR.ReadUInt32((APTR)0x2008, 0)) ^ Mask) + i) ^ Mask;
        return a;
    }

    public static uint Pressure()
    {
        uint y = Y(), a = 0, b = 1, c = 2, d = 3, e = 4;
        for (uint i = 0; i < y; i++)
        {
            a = ((a + APTR.ReadUInt32((APTR)0x2008, 0)) ^ Mask) + (i & Mask);
            b += a;
            c ^= b;
            d += c;
            e ^= d;
        }
        return a + b + c + d + e;
    }

    public static uint PureLoop()
    {
        uint x = X(), y = Y(), sum = 0;
        if (y == 0) return 0;
        do { sum += Mix(x); } while (--y != 0);
        return sum;
    }

    public static uint ChangingLoop()
    {
        uint x = X(), y = Y(), sum = 0;
        for (uint i = 0; i < y; i++) sum += Mix(x + i);
        return sum;
    }

    public static uint FixedPure()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 8; i++) sum += Mix(x);
        return sum;
    }

    private static uint Adjust(Pair p) => p.Second + 3;
    private static uint Combine(Pair p) => p.First ^ p.Second;

    public static uint SelectField()
    {
        Pair p = default;
        p.First = X();
        p.Second = Y();
        return Adjust(p);
    }

    public static uint CombineFields()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        return Combine(p);
    }

    public static uint UpdateField()
    {
        uint y = Y();
        Pair p = default;
        Init(ref p, 0, X());
        for (uint i = 0; i < y; i++)
            p.Second = p.Second + i;
        return Look(ref p);
    }

    public static uint Observed()
    {
        uint y = Y();
        Pair p = default;
        Init(ref p, 0, X());
        for (uint i = 0; i < y; i++)
        {
            p.Second = p.Second + i;
            ChangeSecond(ref p);
        }
        return Look(ref p);
    }

    public static uint Bounded()
    {
        uint x = X(), sum = 0;
        for (uint i = 0; i < 16; i++)
            if (i < 32) sum += x + i;
        return sum;
    }

    public static uint Correlated()
    {
        uint x = X(), y = Y(), sum = 0;
        for (uint i = 0; i < y; i++)
            if (i < y) sum += x + i;
        return sum;
    }

    public static uint Partial()
    {
        uint x = X(), y = Y(), sum = 0;
        for (uint i = 0; i < y; i++)
            if (i < 7) sum += x;
        return sum;
    }

    public static uint ReadOnly()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        uint b = Look(ref p);
        return (a + p.First) + b;
    }

    public static uint Mutating()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        uint b = Change(ref p);
        return (a + p.First) + b;
    }

    public static uint Masks()
    {
        uint x = X(), y = Y();
        return ((x & Mask) + (y ^ Mask)) | Mask;
    }

    public static uint SplitMask()
    {
        uint x = X(), y = Y();
        uint t = x ^ Mask;
        if (y == 0) return t + 1;
        return t + (y & Mask);
    }

    public static uint Across()
    {
        uint x = (ushort)X(), y = Y();
        uint q = x / 13;
        if (y == 0) return q;
        return q + x % 13;
    }

    public static uint Signed()
    {
        int x = (short)X();
        uint y = Y();
        int r = x % 13;
        if (y == 0) return (uint)r;
        return (uint)(r + x / 13);
    }

    public static uint Other()
    {
        uint x = (ushort)X(), y = Y();
        uint q = x / 13;
        if (y == 0) return q;
        return q + x % 17;
    }

    public static uint Direct()
    {
        uint x = (ushort)X();
        return x / 13 + x % 13;
    }
}
