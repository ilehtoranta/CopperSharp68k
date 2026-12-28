/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using Xunit.Abstractions;
using Packet = CopperSharp.Compiler.Tests.BufferInitializationFixture.Packet;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFrameArgumentTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(180, 700, 182, 218, 182, 65, 182, 65, "FrameArgsThree", 12, 8, 8, 8)]
    [CpuBudget(184, 728, 186, 222, 186, 67, 186, 67, "FrameArgsFour", 12, 8, 8, 8)]
    [CpuBudget(194, 764, 196, 228, 196, 70, 196, 70, "FrameArgsFive", 12, 8, 8, 8)]
    [CpuBudget(216, 864, 216, 256, 216, 74, 216, 74, "FrameArgsSwapped", 32, 28, 28, 28)]
    [CpuBudget(220, 876, 220, 260, 220, 75, 220, 75, "FrameArgsPartial", 32, 28, 28, 28)]
    [CpuBudget(224, 892, 224, 261, 224, 76, 224, 76, "FrameArgsObserved", 32, 28, 28, 28)]
    public void BuildPrivateArguments(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, int saved00, int saved20, int saved40, int saved60)
    {
        string entry = shape["FrameArgs".Length..];
        using var program = new M68kIntegerTestProgram(typeof(FrameArgumentFixture), entry, target, freestanding: true);
        long peak = 0;
        foreach (var (a, b) in new[] { (0, 0), (1, -2), (-1, 0x11223344), (int.MinValue, 0x1234),
            (int.MaxValue, int.MinValue), (-104, 0x7FFF) })
        {
            int sum = unchecked(entry switch
            {
                "Three" => a + 3 * b + 5 * (a ^ b),
                "Four" => a + 3 * b + 5 * (a ^ b) + 7 * (a - b),
                "Five" => a + 3 * b + 5 * (a ^ b) + 7 * (a - b) + 9 * (a + b),
                "Swapped" => b + 3 * a + 5 * (a ^ b),
                "Partial" => (a << 16) + 3 * b + 5 * (a ^ b),
                "Observed" => 2 * a + 3 * b + 5 * (a ^ b),
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            });
            int expected = unchecked(sum + (b ^ 0x5135) + ((a & 1) != 0 ? 31 : 11));
            peak = Math.Max(peak, program.Execute(a, b, expected));
        }
        output.WriteLine($"BENCH {target} {shape} {program.Image.Code.Length} {peak} {program.Image.AllocationStatistics.Sum(m => m.SavedBytes)}");
        M68kBudgetChecks.AssertAllocation(program.Image, model switch
        {
            M68kCpuModel.M68000 => saved00,
            M68kCpuModel.M68020 => saved20,
            M68kCpuModel.M68040 => saved40,
            M68kCpuModel.M68060 => saved60,
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        });
        Assert.InRange(program.Image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class FrameArgumentFixture
{
    [M68kImport("intrinsic:address-of-ref")]
    private static extern APTR AddressOf(ref Packet value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Consume(uint address, int length, bool flag)
    {
        APTR p = APTR.FromPointer(address);
        *(int*)0x4010 = unchecked((int)(APTR.ReadUInt32(p, 0) + APTR.ReadUInt32(p, 4) * 3 +
            APTR.ReadUInt32(p, 8) * 5 + APTR.ReadUInt32(p, 12) * 7 + APTR.ReadUInt32(p, 16) * 9)
            + length + (flag ? 31 : 11));
    }

    public static int Three()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackThree(a, b, a ^ b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackThree(uint a, uint b, uint c, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt32(p, 0, a);
        APTR.WriteUInt32(p, 4, b);
        APTR.WriteUInt32(p, 8, c);
        Consume(address, length, flag);
    }

    public static int Four()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackFour(a, b, a ^ b, a - b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackFour(uint a, uint b, uint c, uint d, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt32(p, 0, a);
        APTR.WriteUInt32(p, 4, b);
        APTR.WriteUInt32(p, 8, c);
        APTR.WriteUInt32(p, 12, d);
        Consume(address, length, flag);
    }

    public static int Five()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackFive(a, b, a ^ b, a - b, a + b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackFive(uint a, uint b, uint c, uint d, uint e, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt32(p, 0, a);
        APTR.WriteUInt32(p, 4, b);
        APTR.WriteUInt32(p, 8, c);
        APTR.WriteUInt32(p, 12, d);
        APTR.WriteUInt32(p, 16, e);
        Consume(address, length, flag);
    }

    public static int Swapped()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackSwapped(a, b, a ^ b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackSwapped(uint a, uint b, uint c, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt32(p, 0, b);
        APTR.WriteUInt32(p, 4, a);
        APTR.WriteUInt32(p, 8, c);
        Consume(address, length, flag);
    }

    public static int Partial()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackPartial(a, b, a ^ b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackPartial(uint a, uint b, uint c, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt16(p, 0, (ushort)a);
        APTR.WriteUInt32(p, 4, b);
        APTR.WriteUInt32(p, 8, c);
        Consume(address, length, flag);
    }

    public static int Observed()
    {
        uint a = *(uint*)0x4000, b = *(uint*)0x4004;
        PackObserved(a, b, a ^ b, (int)b ^ 0x5135, (a & 1) != 0);
        return *(int*)0x4010;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PackObserved(uint a, uint b, uint c, int length, bool flag)
    {
        Packet buffer = default;
        uint address = APTR.ToUInt32(AddressOf(ref buffer));
        APTR p = APTR.FromPointer(address);
        APTR.WriteUInt32(p, 0, a);
        APTR.WriteUInt32(p, 4, b);
        APTR.WriteUInt32(p, 8, c);
        length += (int)APTR.ReadUInt32(p, 0);
        Consume(address, length, flag);
    }
}
