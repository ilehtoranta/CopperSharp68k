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
    [Theory]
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
            nameof(OperandFixture.UnsignedProduct) or nameof(OperandFixture.KeepLeft) or nameof(OperandFixture.Base))
        {
            Assert.NotEmpty(image.AllocationStatistics);
            Assert.All(image.AllocationStatistics, method =>
            {
                Assert.Equal(0, method.SpilledValues);
                Assert.Equal(0, method.SavedBytes);
            });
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
