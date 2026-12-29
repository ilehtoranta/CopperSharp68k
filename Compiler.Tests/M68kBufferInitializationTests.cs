/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kBufferInitializationTests(ITestOutputHelper output)
{
    private readonly record struct Cost(int Bytes, int Cycles, int Saved = 0);

    public static IEnumerable<object[]> Cases()
    {
        (string Name, Cost M00, Cost M20, Cost M40, Cost M60)[] cases =
        [
            (nameof(BufferInitializationFixture.Whole), new(108, 430, 4), new(96, 151), new(96, 32), new(96, 32)),
            (nameof(BufferInitializationFixture.HalfSlot), new(50, 206), new(50, 41), new(50, 16), new(50, 16)),
            (nameof(BufferInitializationFixture.Sequential), new(100, 320), new(100, 65), new(100, 31), new(100, 31)),
            (nameof(BufferInitializationFixture.Overlapping), new(104, 320), new(104, 67), new(104, 31), new(104, 31)),
            (nameof(BufferInitializationFixture.Partial), new(110, 434, 4), new(96, 154), new(96, 32), new(96, 32)),
            (nameof(BufferInitializationFixture.Subword), new(114, 446, 4), new(100, 159), new(100, 34), new(100, 34)),
            (nameof(BufferInitializationFixture.TwoHalves), new(114, 442, 4), new(100, 158), new(100, 33), new(100, 33)),
            (nameof(BufferInitializationFixture.Hole), new(118, 458, 4), new(104, 163), new(104, 35), new(104, 35)),
            (nameof(BufferInitializationFixture.ReadBefore), new(126, 486, 4), new(112, 166), new(112, 38), new(112, 38)),
            (nameof(BufferInitializationFixture.Indirect), new(130, 760, 4), new(116, 286), new(116, 58), new(116, 58)),
            (nameof(BufferInitializationFixture.Dynamic), new(132, 494, 4), new(118, 168), new(118, 42), new(118, 42)),
            (nameof(BufferInitializationFixture.Fields), new(110, 434, 4), new(96, 154), new(96, 32), new(96, 32)),
            (nameof(BufferInitializationFixture.Raw), new(132, 526, 4), new(118, 189), new(118, 42), new(118, 42)),
            (nameof(BufferInitializationFixture.Empty), new(110, 434, 4), new(96, 156), new(96, 32), new(96, 32)),
        ];
        foreach (var (name, m00, m20, m40, m60) in cases)
        {
            yield return Row(name, M68kCpuTarget.M68000, m00);
            yield return Row(name, M68kCpuTarget.M68020, m20);
            yield return Row(name, M68kCpuTarget.M68040, m40);
            yield return Row(name, M68kCpuTarget.M68060, m60);
        }
        static object[] Row(string name, M68kCpuTarget cpu, Cost cost) =>
            [name, cpu, cost.Bytes, cost.Cycles, cost.Saved];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void OverwriteBeforeRead(string name, M68kCpuTarget target, int bytes, int cycles, int saved)
    {
        using var program = new M68kIntegerTestProgram(typeof(BufferInitializationFixture), name, target, freestanding: true);
        M68kBudgetChecks.AssertAllocation(program.Image, saved);
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        long peak = 0;
        foreach (var (left, right) in new[] { (0, 0), (1, 2), (-1, 4), (0x12345678, -99),
            (int.MaxValue, int.MinValue), (-0x23344, 0x7FFFFF07) })
        {
            // The buffers are big-endian. Every gap and every unwritten
            // byte of a partial store must still read as zero.
            int expected = unchecked(name switch
            {
                nameof(BufferInitializationFixture.Whole) => left * 15 + right * 10,
                nameof(BufferInitializationFixture.HalfSlot) => (left << 16) + right,
                nameof(BufferInitializationFixture.Sequential) or nameof(BufferInitializationFixture.Overlapping) =>
                    ((int)((uint)left >> 24) ^ right) + ((int)((uint)right >> 24) - left),
                nameof(BufferInitializationFixture.Partial) => left + 5 * right,
                nameof(BufferInitializationFixture.Subword) => (left << 16) + 5 * right,
                nameof(BufferInitializationFixture.TwoHalves) => (left << 16) + (ushort)right,
                nameof(BufferInitializationFixture.Hole) => (left << 24) + (byte)right,
                nameof(BufferInitializationFixture.ReadBefore) => left + 3 * right,
                nameof(BufferInitializationFixture.Indirect) => 4 * left + 9 * right,
                nameof(BufferInitializationFixture.Dynamic) => (right & 4) == 0 ? left : 3 * left,
                nameof(BufferInitializationFixture.Fields) => left + 3 * right,
                nameof(BufferInitializationFixture.Raw) => left + 9 * right,
                nameof(BufferInitializationFixture.Empty) => 0,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            });
            peak = Math.Max(peak, program.Execute(left, right, expected));
        }
        output.WriteLine($"BENCH {target} Buffer{name} {program.Image.Code.Length} {peak}");
        if (name == nameof(BufferInitializationFixture.Sequential))
            Assert.StartsWith("518F", Convert.ToHexString(program.Image.Code.AsSpan())); // SUBQ.L #8,SP
        if (name == nameof(BufferInitializationFixture.Overlapping))
            Assert.StartsWith("4FEFFFF0", Convert.ToHexString(program.Image.Code.AsSpan())); // LEA -16(SP),SP
        if (name == nameof(BufferInitializationFixture.HalfSlot))
            Assert.Contains("426F0006", Convert.ToHexString(program.Image.Code.AsSpan()));
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class BufferInitializationFixture
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct Packet { public uint X, Y, Z, W, V; }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct Pair { public int Prefix; public ushort High, Low; }

    // A one-field Words in another declaring type must not determine this layout.
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct Words { public int First, Second; }

    public static int Sequential()
    {
        Words a, b;
        a.First = *(int*)0x4000;
        a.Second = *(int*)0x4004;
        int first = *(byte*)&a ^ a.Second;
        b.First = *(int*)0x4004;
        b.Second = *(int*)0x4000;
        return first + (*(byte*)&b - b.Second);
    }

    public static int Overlapping()
    {
        Words a, b;
        a.First = *(int*)0x4000;
        a.Second = *(int*)0x4004;
        b.First = *(int*)0x4004;
        b.Second = *(int*)0x4000;
        return (*(byte*)&a ^ a.Second) + (*(byte*)&b - b.Second);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ObservePair(Pair* pair) => pair->Prefix + *(int*)&pair->High;

    public static int HalfSlot()
    {
        Pair pair;
        pair.Prefix = *(int*)0x4004;
        pair.High = (ushort)*(uint*)0x4000;
        return ObservePair(&pair);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Observe(APTR p) => (int)(APTR.ReadUInt32(p, 0) +
        APTR.ReadUInt32(p, 4) * 3u + APTR.ReadUInt32(p, 8) * 5u + APTR.ReadUInt32(p, 12) * 7u + APTR.ReadUInt32(p, 16) * 9u);

    public static int Whole()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt32(p, 0, x);
        APTR.WriteUInt32(p, 4, y);
        APTR.WriteUInt32(p, 8, x);
        APTR.WriteUInt32(p, 12, y);
        APTR.WriteUInt32(p, 16, x);
        return Observe(p);
    }

    public static int Partial()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt32(p, 0, x);
        APTR.WriteUInt32(p, 8, y);
        return Observe(p);
    }

    public static int Subword()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt16(p, 0, (ushort)x);
        APTR.WriteUInt32(p, 8, y);
        return Observe(p);
    }

    public static int TwoHalves()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt16(p, 0, (ushort)x);
        APTR.WriteUInt16(p, 2, (ushort)y);
        return Observe(p);
    }

    public static int Hole()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt8(p, 0, (byte)x);
        APTR.WriteUInt8(p, 3, (byte)y);
        return Observe(p);
    }

    public static int ReadBefore()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt32(p, 0, x);
        uint a = APTR.ReadUInt32(p, 4);
        APTR.WriteUInt32(p, 4, y);
        return Observe(p) + (int)a;
    }

    public static int Indirect()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt32(p, 0, x);
        APTR.WriteUInt32(p, 4, (uint)Observe(p));
        APTR.WriteUInt32(p, 16, y);
        return Observe(p);
    }

    public static int Dynamic()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        APTR.WriteUInt32(p, (int)(y & 4), x);
        return Observe(p);
    }

    public static int Fields()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        t.X = x;
        t.Y = y;
        return Observe(p);
    }

    public static int Raw()
    {
        uint x = *(uint*)0x4000, y = *(uint*)0x4004;
        Packet t = default;
        APTR p = APTR.FromPointer((uint)&t);
        uint* q = (uint*)&t;
        q[0] = x;
        q[4] = y;
        return Observe(p);
    }

    public static int Empty()
    {
        Packet t = default;
        return Observe(APTR.FromPointer((uint)&t));
    }
}
