/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Runtime;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kOperandCostTests(ITestOutputHelper output)
{
    private static uint Walk(uint x, uint y, uint step)
    {
        uint sum = 0;
        for (uint i = 0; i < (y & 31); i++) sum += (x + step * i) & ~3u;
        return sum;
    }

    private static uint Reduce(uint x, uint y, int mode)
    {
        uint a = 0, b = 1, c = 3;
        for (uint i = 0; i < (y & 31); i++)
        {
            uint v = mode == 3 ? x * i : x + i;
            a += v;
            c += mode == 2 ? i : v;
            b ^= mode == 1 ? x - i : v;
        }
        return a + b + c;
    }

    private static uint Accumulate(uint x, uint y, int mode)
    {
        uint a = 0, b = 1, c = 3;
        for (uint i = 0; i < (y & 31); i++)
        {
            a += x + i;
            b ^= x + i;
            c += b;
        }
        return mode == 0 ? a + b : mode == 1 ? a + b + c : a ^ b;
    }

    [Theory]
    [CpuBudget(98, 7908, 82, 1135, 76, 365, 76, 365, nameof(OperandFixture.Products))]
    [CpuBudget(16, 82, 16, 18, 16, 7, 16, 7, nameof(OperandFixture.SetFlag))]
    [CpuBudget(16, 82, 16, 18, 16, 7, 16, 7, nameof(OperandFixture.Impossible))]
    [CpuBudget(28, 102, 28, 23, 28, 9, 28, 9, nameof(OperandFixture.Maybe))]
    [CpuBudget(48, 1424, 58, 321, 48, 174, 48, 174, nameof(OperandFixture.Stride))]
    [CpuBudget(62, 2302, 70, 447, 62, 331, 62, 331, nameof(OperandFixture.OddStride))]
    [CpuBudget(44, 1172, 54, 289, 44, 142, 44, 142, nameof(OperandFixture.StrideTest))]
    [CpuBudget(64, 2436, 70, 449, 64, 332, 64, 332, nameof(OperandFixture.Shared))]
    [CpuBudget(72, 2936, 76, 541, 72, 426, 72, 426, nameof(OperandFixture.Distinct))]
    [CpuBudget(64, 2436, 70, 449, 64, 332, 64, 332, nameof(OperandFixture.Separated))]
    [CpuBudget(50, 1792, 58, 320, 50, 235, 50, 235, nameof(OperandFixture.Dual))]
    [CpuBudget(68, 2808, 74, 511, 68, 394, 68, 394, nameof(OperandFixture.Triple))]
    [CpuBudget(42, 2350, 44, 429, 42, 261, 42, 261, nameof(OperandFixture.Fold))]
    [CpuBudget(30, 136, 30, 31, 30, 13, 30, 13, nameof(OperandFixture.WordCall))]
    [CpuBudget(18, 112, 18, 26, 18, 8, 18, 8, nameof(OperandFixture.SignedCall))]
    [CpuBudget(26, 132, 26, 29, 26, 10, 26, 10, nameof(OperandFixture.Narrow))]
    [CpuBudget(60, 244, 60, 55, 60, 23, 60, 23, nameof(OperandFixture.Mixed))]
    [CpuBudget(24, 118, 24, 25, 24, 9, 24, 9, nameof(OperandFixture.ShiftMask))]
    [CpuBudget(28, 110, 28, 24, 28, 9, 28, 9, nameof(OperandFixture.Packed))]
    [CpuBudget(46, 180, 46, 39, 46, 14, 46, 14, nameof(OperandFixture.Merge))]
    [CpuBudget(42, 184, 42, 42, 42, 15, 42, 15, nameof(OperandFixture.Unknown))]
    [CpuBudget(30, 148, 30, 33, 30, 11, 30, 11, nameof(OperandFixture.SafeAdd))]
    [CpuBudget(22, 134, 22, 43, 22, 10, 22, 10, nameof(OperandFixture.Scale))]
    [CpuBudget(24, 194, 24, 51, 24, 10, 24, 10, nameof(OperandFixture.UnsignedProduct))]
    [CpuBudget(674, 1392, 670, 315, 670, 106, 670, 106, nameof(OperandFixture.GuardedAdd))]
    [CpuBudget(30, 152, 30, 32, 30, 13, 30, 13, nameof(OperandFixture.Combine))]
    [CpuBudget(26, 144, 26, 30, 26, 11, 26, 11, nameof(OperandFixture.KeepLeft))]
    [CpuBudget(32, 160, 32, 33, 32, 14, 32, 14, nameof(OperandFixture.Chain))]
    [CpuBudget(56, 210, 56, 46, 56, 16, 56, 16, nameof(OperandFixture.Base))]
    [CpuBudget(72, 312, 70, 67, 70, 26, 70, 26, nameof(OperandFixture.Local))]
    [CpuBudget(82, 356, 80, 75, 80, 31, 80, 31, nameof(OperandFixture.Replace))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        bool checks = name is nameof(OperandFixture.SafeAdd) or nameof(OperandFixture.Scale) or
            nameof(OperandFixture.UnsignedProduct) or nameof(OperandFixture.GuardedAdd);
        var image = M68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(OperandFixture).Assembly.Location,
            EntryPoint = typeof(OperandFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
            RuntimeProfile = checks ? M68kRuntimeProfile.Application : M68kRuntimeProfile.Freestanding,
            MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = checks ? M68kExceptionMode.Full : M68kExceptionMode.Yolo
        });
        Assert.InRange(image.Code.Length, 1, bytes);
        if (name is nameof(OperandFixture.SafeAdd) or nameof(OperandFixture.Scale) or
            nameof(OperandFixture.UnsignedProduct) or nameof(OperandFixture.KeepLeft) or nameof(OperandFixture.Base) or
            nameof(OperandFixture.Dual) or nameof(OperandFixture.Triple) or nameof(OperandFixture.Fold) or
            nameof(OperandFixture.WordCall) or nameof(OperandFixture.SignedCall) or nameof(OperandFixture.Narrow) or
            nameof(OperandFixture.ShiftMask) or nameof(OperandFixture.Packed) or nameof(OperandFixture.Merge) or
            nameof(OperandFixture.Unknown) or nameof(OperandFixture.SetFlag) or nameof(OperandFixture.Impossible) or
            nameof(OperandFixture.Maybe) or nameof(OperandFixture.Stride) or nameof(OperandFixture.OddStride) or
            nameof(OperandFixture.StrideTest) or nameof(OperandFixture.Shared) or nameof(OperandFixture.Distinct) or
            nameof(OperandFixture.Separated) or nameof(OperandFixture.Products))
        {
            Assert.NotEmpty(image.AllocationStatistics);
            Assert.All(image.AllocationStatistics, method =>
            {
                Assert.Equal(0, method.SpilledValues);
                Assert.Equal(0, method.SavedBytes);
            });
        }
        if (name == nameof(OperandFixture.Mixed))
        {
            Assert.NotEmpty(image.AllocationStatistics);
            Assert.All(image.AllocationStatistics, method => Assert.Equal(0, method.SpilledValues));
            Assert.InRange(image.AllocationStatistics.Sum(method => method.SavedBytes), 0, 4);
        }
        var bus = new TestBus();
        image.Code.CopyTo(bus.Memory.AsSpan(0x10000));
        foreach (var relocation in image.Relocations)
        {
            uint at = 0x10000 + (uint)relocation.Offset;
            bus.WriteLong(at, bus.ReadLong(at) + 0x10000);
        }
        long peak = 0;
        uint[] values = [0, 1, 0x7fff, 0x8000, 0xffff, 0x7fffffff, 0x80000000, uint.MaxValue];
        foreach (uint x in values)
        foreach (uint y in values)
        {
            uint expected = name switch
            {
                nameof(OperandFixture.SafeAdd) => (uint)((short)x + (ushort)y),
                nameof(OperandFixture.Scale) => (ushort)x * 100u + 50u,
                nameof(OperandFixture.UnsignedProduct) => (uint)(ushort)x * (ushort)y,
                nameof(OperandFixture.GuardedAdd) => (long)(int)x + (int)y is < int.MinValue or > int.MaxValue ? 0xDEAD42EFu : x + y,
                nameof(OperandFixture.Combine) => (x + y) ^ (x - y),
                nameof(OperandFixture.KeepLeft) => (x ^ (y + 3)) + x,
                nameof(OperandFixture.Chain) => (x | y) + ((y - x) ^ x),
                nameof(OperandFixture.Base) => y == 0 ? x : x + y,
                nameof(OperandFixture.Local) => y == 0 ? x : x + y,
                nameof(OperandFixture.Replace) => y == 0 ? x : x + (x ^ y),
                nameof(OperandFixture.SetFlag) => x + 1,
                nameof(OperandFixture.Impossible) => x - 1,
                nameof(OperandFixture.Maybe) => (x & 16) != 0 ? x + 1 : x - 1,
                nameof(OperandFixture.Stride) => Walk(x & ~3u, y, 4),
                nameof(OperandFixture.OddStride) => Walk(x & ~3u, y, 3),
                nameof(OperandFixture.StrideTest) => (x & ~3u) + 4 * (y & 31),
                nameof(OperandFixture.Products) => Reduce(x & 255, y, 3),
                nameof(OperandFixture.Shared) => Reduce(x, y, 0),
                nameof(OperandFixture.Distinct) => Reduce(x, y, 1),
                nameof(OperandFixture.Separated) => Reduce(x, y, 2),
                nameof(OperandFixture.Dual) => Accumulate(x, y, 0),
                nameof(OperandFixture.Triple) => Accumulate(x, y, 1),
                nameof(OperandFixture.Fold) => Accumulate(x, y, 2),
                nameof(OperandFixture.WordCall) => (ushort)x + 7u,
                nameof(OperandFixture.SignedCall) => (uint)((short)x + 5),
                nameof(OperandFixture.Narrow) => (byte)x + 9u,
                nameof(OperandFixture.Mixed) => (ushort)(y == 0 ? x & 255 : x) + 1u,
                nameof(OperandFixture.ShiftMask) => (x & 255) << 8,
                nameof(OperandFixture.Packed) => (x & 0x00ff00ff) | 0x80000000u,
                nameof(OperandFixture.Merge) => y == 0 ? x & 255 : (x & 255) << 8,
                nameof(OperandFixture.Unknown) => (y == 0 ? x & 255 : x) & 65535,
                _ => throw new InvalidOperationException()
            };
            bus.WriteLong(0x4000, x);
            bus.WriteLong(0x4004, y);
            bus.WriteLong(0x200000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x200000);
            for (int k = 0; k < 100000 && cpu.State.ProgramCounter != 0x1000; k++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x200004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class OperandFixture
{
    private static uint X() => *(uint*)0x4000;
    private static uint Y() => *(uint*)0x4004;

    public static uint SetFlag()
    {
        uint x = X();
        return ((x | 16) & 16) != 0 ? x + 1 : x - 1;
    }

    public static uint Impossible()
    {
        uint x = X();
        return (x & 0x55) == 0x20 ? x + 1 : x - 1;
    }

    public static uint Maybe()
    {
        uint x = X();
        return (x & 16) != 0 ? x + 1 : x - 1;
    }

    public static uint Stride()
    {
        uint x = X() & ~3u, count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x & ~3u;
            x += 4;
        }
        return sum;
    }

    public static uint OddStride()
    {
        uint x = X() & ~3u, count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x & ~3u;
            x += 3;
        }
        return sum;
    }

    public static uint StrideTest()
    {
        uint x = X() & ~3u, count = Y() & 31;
        for (uint i = 0; i < count; i++)
        {
            if ((x & 3) != 0) return 7;
            x += 4;
        }
        return x;
    }

    public static uint Products()
    {
        uint x = X() & 255, count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x * i;
            c += x * i;
            b ^= x * i;
        }
        return a + b + c;
    }

    public static uint Shared()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += x + i;
            b ^= x + i;
        }
        return a + b + c;
    }

    public static uint Distinct()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += x + i;
            b ^= x - i;
        }
        return a + b + c;
    }

    public static uint Separated()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += i;
            b ^= x + i;
        }
        return a + b + c;
    }

    public static uint Dual()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            b ^= x + i;
        }
        return a + b;
    }

    public static uint Triple()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            b ^= x + i;
            c += b;
        }
        return a + b + c;
    }

    public static uint Fold()
    {
        uint count = Y() & 31, a = 0, b = 1;
        for (uint i = 0; i < count; i++)
        {
            uint v = *(uint*)0x4000 + i;
            a += v;
            b ^= v;
        }
        return a ^ b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Word() => X() & 65535;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Signed() => (short)X();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ushort Small() => (byte)X();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Either(uint x, uint y) => y == 0 ? x & 255 : x;

    public static uint WordCall() => (ushort)Word() + 7u;
    public static int SignedCall() => (short)Signed() + 5;
    public static uint Narrow() => (byte)Small() + 9u;
    public static uint Mixed() => (ushort)Either(X(), Y()) + 1u;
    public static uint ShiftMask() => ((X() & 255) << 8) & 65535;
    public static uint Packed() => ((X() & 0x00ff00ff) | 0x80000000u) & 0x80ff00ff;
    public static uint Merge()
    {
        uint x = X(), y = Y();
        uint t = y == 0 ? x & 255 : (x & 255) << 8;
        return t & 65535;
    }
    public static uint Unknown()
    {
        uint x = X(), y = Y();
        uint t = y == 0 ? x & 255 : x;
        return t & 65535;
    }

    public static int SafeAdd()
    {
        int x = (short)X(), y = (ushort)Y();
        return checked(x + y);
    }

    public static int Scale()
    {
        int x = (ushort)X();
        return checked(x * 100 + 50);
    }

    public static uint UnsignedProduct()
    {
        uint x = (ushort)X(), y = (ushort)Y();
        return checked(x * y);
    }

    public static int GuardedAdd()
    {
        int x = (int)X(), y = (int)Y();
        try { return checked(x + y); }
        catch (OverflowException) { return unchecked((int)0xDEAD42EF); }
    }

    public static uint Combine()
    {
        uint x = X(), y = Y();
        return (x + y) ^ (x - y);
    }

    public static uint KeepLeft()
    {
        uint x = X(), y = Y();
        return (x ^ (y + 3)) + x;
    }

    public static uint Chain()
    {
        uint x = X(), y = Y();
        return (x | y) + ((y - x) ^ x);
    }

    private struct Pair { public uint First, Second; }
    private static Pair data;

    public static uint Base()
    {
        uint x = X(), y = Y();
        data.First = x;
        data.Second = y;
        uint a = data.First;
        if (y == 0) return a;
        return a + data.Second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Init(ref Pair p, uint x, uint y)
    {
        p.First = x;
        p.Second = y;
    }

    public static uint Local()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        if (p.Second == 0) return a;
        return a + p.Second;
    }

    public static uint Replace()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        if (p.Second == 0) return a;
        p.Second ^= a;
        return a + p.Second;
    }
}
