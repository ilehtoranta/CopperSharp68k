/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Amiga;
using Copper68k;
using CopperSharp.Runtime;

namespace CopperSharp.Compiler.Tests;

// Relocate once, then run all inputs on the same core. Each entry takes
// two integers from guest memory and returns one integer in D0.
internal sealed class M68kIntegerTestProgram : IDisposable
{
    private const uint Address = 0x10000, Stack = 0x200000, Done = 0x1000;
    private readonly TestBus bus = new(0x210000);
    private readonly IM68kCore cpu;

    public M68kCompilationResult Image { get; }

    public M68kIntegerTestProgram(Type fixture, string entry, M68kCpuTarget target,
        M68kPeepholeOptimizationMode mode = M68kPeepholeOptimizationMode.Bounded, bool freestanding = false,
        M68kExceptionMode exceptionMode = M68kExceptionMode.Full, bool collectOnAllocation = false)
    {
        Image = M68kCompiler.Compile(new()
        {
            AssemblyPath = fixture.Assembly.Location,
            EntryPoint = fixture.FullName + "::" + entry, IncludedExportNames = [],
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location,
                typeof(APTR).Assembly.Location],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk, PeepholeOptimization = mode,
            RuntimeProfile = freestanding ? M68kRuntimeProfile.Freestanding : M68kRuntimeProfile.Application,
            MemoryManagement = collectOnAllocation ? M68kMemoryManagement.ManagedPoolMarkSweepGc : M68kMemoryManagement.None,
            Heap = collectOnAllocation ? new() { StartAddress = 0x60000, Size = 0x8000 } : new(),
            GcSweepStrategy = collectOnAllocation ? M68kGcSweepStrategy.EveryAllocation : null,
            ExceptionMode = freestanding ? M68kExceptionMode.Yolo : exceptionMode
        });
        Image.Code.CopyTo(bus.Memory.AsSpan((int)Address));
        foreach (var relocation in Image.Relocations)
        {
            uint at = Address + (uint)relocation.Offset;
            bus.WriteLong(at, bus.ReadLong(at) + Address);
        }
        cpu = M68kCoreFactory.Default.Create(Enum.Parse<M68kCpuModel>(target.ToString()), bus);
    }

    public long Execute(int left, int right, int expected)
    {
        // Expose missing initializers even on the first invocation.
        bus.Memory.AsSpan((int)Stack - 65536, 65536).Fill((byte)((left & 1) == 0 ? 0xA5 : 0xFB));
        bus.WriteLong(0x4000, unchecked((uint)left));
        bus.WriteLong(0x4004, unchecked((uint)right));
        bus.WriteLong(Stack, Done);
        cpu.Reset(Address + Image.EntryPoint, Stack);
        for (int i = 2; i < 8; i++) cpu.State.D[i] = 0xD0000000u + (uint)i;
        for (int i = 2; i < 7; i++) cpu.State.A[i] = 0xA00000u + (uint)i;
        for (int i = 0; i < 20000 && cpu.State.ProgramCounter != Done; i++) cpu.ExecuteInstruction();
        Assert.Equal(Done, cpu.State.ProgramCounter);
        Assert.Equal(Stack + 4, cpu.State.A[7]);
        Assert.Equal(expected, unchecked((int)cpu.State.D[0]));
        return (long)cpu.State.Cycles;
    }

    public void Dispose() => cpu.Dispose();
}
