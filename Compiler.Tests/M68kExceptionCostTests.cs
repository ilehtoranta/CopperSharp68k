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

public sealed class M68kExceptionCostTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(24, 82, 24, 16, 24, 7, 24, 7, nameof(CompilerFixtures.AddressNullBranchInTryEntry))]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, nameof(CompilerFixtures.FinallyEntry))]
    [CpuBudget(292, 494, 292, 115, 292, 52, 292, 52, nameof(CompilerFixtures.TryCatchEntry))]
    [CpuBudget(346, 804, 346, 189, 346, 84, 346, 84, nameof(CompilerFixtures.TypedCatchEntry))]
    [CpuBudget(2848, 2546, 2956, 574, 2816, 207, 2816, 207, nameof(CompilerFixtures.CustomExceptionCatchEntry))]
    [CpuBudget(348, 544, 348, 127, 348, 52, 348, 52, nameof(CompilerFixtures.CrossMethodCatchEntry))]
    [CpuBudget(346, 700, 346, 165, 346, 72, 346, 72, nameof(CompilerFixtures.NestedCatchEntry))]
    [CpuBudget(386, 1052, 386, 244, 386, 108, 386, 108, nameof(CompilerFixtures.RethrowEntry))]
    [CpuBudget(432, 852, 432, 195, 432, 82, 432, 82, nameof(CompilerFixtures.ExceptionalFinallyEntry))]
    [CpuBudget(580, 1302, 580, 286, 580, 117, 580, 117, nameof(CompilerFixtures.CrossMethodFinallyCatchEntry))]
    [CpuBudget(90, 58, 26, 14, 26, 6, 26, 6, nameof(CompilerFixtures.DivideByZeroCatchEntry))]
    [CpuBudget(68, 58, 26, 14, 26, 6, 26, 6, nameof(CompilerFixtures.UnsignedDivideByZeroCatchEntry))]
    [CpuBudget(26, 112, 26, 23, 26, 10, 26, 10, nameof(CompilerFixtures.NullDereferenceCatchEntry))]
    [CpuBudget(568, 1142, 500, 230, 500, 74, 500, 74, nameof(CompilerFixtures.CalleeSaveExceptionUnwindEntry))]
    [CpuBudget(382, 578, 382, 128, 382, 52, 382, 52, nameof(CompilerFixtures.A5PromotionThroughFramelessEntry))]
    public void Dispatch(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name) =>
        Execute(target, model, bytes, cycles, typeof(CompilerFixtures), name);

    [Theory]
    [CpuBudget(12, 44, 12, 9, 12, 6, 12, 6, nameof(M68kFinallyFixtures.LocalValues), false)]
    [CpuBudget(282, 308, 282, 66, 282, 26, 282, 26, nameof(M68kFinallyFixtures.SeparateTargets), true)]
    [CpuBudget(282, 368, 282, 80, 282, 29, 282, 29, nameof(M68kFinallyFixtures.Fallthrough), true)]
    [CpuBudget(512, 1046, 510, 236, 510, 99, 510, 99, nameof(M68kFinallyFixtures.CheckedLeave), true)]
    [CpuBudget(64, 214, 64, 46, 64, 17, 64, 17, nameof(M68kFinallyFixtures.Cleanup), false)]
    [CpuBudget(410, 704, 410, 162, 410, 68, 410, 68, nameof(M68kFinallyFixtures.ThrowFromCleanup), false)]
    [CpuBudget(98, 58, 34, 14, 34, 6, 34, 6, nameof(M68kFinallyFixtures.OrderedCatch), false)]
    [CpuBudget(94, 58, 30, 14, 30, 6, 30, 6, nameof(M68kFinallyFixtures.NestedMismatch), false)]
    [CpuBudget(548, 1336, 478, 290, 478, 122, 478, 122, nameof(M68kFinallyFixtures.NonlocalFault), false)]
    [CpuBudget(436, 502, 372, 114, 372, 49, 372, 49, nameof(M68kFinallyFixtures.ActiveCatch), false)]
    [CpuBudget(34, 82, 34, 18, 34, 7, 34, 7, nameof(M68kFinallyFixtures.CheckedBaseCatch), false)]
    [CpuBudget(450, 748, 450, 174, 450, 71, 450, 71, nameof(M68kFinallyFixtures.CheckedBaseUnwind), false)]
    public void FinallyContinuation(
        M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name, bool needsHelper) =>
        Execute(target, model, bytes, cycles, typeof(M68kFinallyFixtures), name, needsHelper);

    [Theory]
    [CpuBudget(694, 1054, 708, 245, 708, 95, 708, 95, typeof(CompilerFixtures), nameof(CompilerFixtures.DynamicStackallocNegativeCountEntry))]
    [CpuBudget(1204, 2266, 1212, 529, 1212, 198, 1212, 198, typeof(CompilerFixtures), nameof(CompilerFixtures.DynamicStackallocExceptionUnwindEntry))]
    [CpuBudget(876, 2056, 808, 450, 804, 174, 804, 174, typeof(TypeInitializationRuntimeFixtures), nameof(TypeInitializationRuntimeFixtures.FailureEntry))]
    [CpuBudget(64, 232, 64, 49, 64, 16, 64, 16, typeof(TypeInitializationRuntimeFixtures), nameof(TypeInitializationRuntimeFixtures.RecursiveEntry))]
    [CpuBudget(62, 302, 62, 63, 62, 22, 62, 22, typeof(TypeInitializationRuntimeFixtures), nameof(TypeInitializationRuntimeFixtures.OnceOnlyEntry))]
    [CpuBudget(1478, 2870, 1396, 644, 1396, 246, 1396, 246, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.MixedEntry))]
    [CpuBudget(90, 522, 90, 114, 90, 42, 90, 42, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.RepeatedEntry))]
    [CpuBudget(98, 462, 98, 104, 98, 39, 98, 39, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.JoinEntry))]
    [CpuBudget(76, 538, 78, 118, 76, 52, 76, 52, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.LoopEntry))]
    [CpuBudget(108, 474, 108, 104, 108, 39, 108, 39, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.SeparateEntry))]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, typeof(CompilerFixtures), nameof(CompilerFixtures.ConstructedGenericStaticInitializerTemplateEntry))]
    [CpuBudget(20, 68, 20, 17, 20, 4, 20, 4, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.MutableEntry))]
    [CpuBudget(52, 172, 52, 39, 52, 13, 52, 13, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.EscapedEntry))]
    [CpuBudget(28, 312, 30, 70, 28, 42, 28, 42, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.BeforeLoopEntry))]
    [CpuBudget(178, 722, 178, 157, 178, 51, 178, 51, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.AdjacentStatesEntry))]
    [CpuBudget(88, 236, 88, 64, 88, 24, 88, 24, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.VolatileEntry))]
    [CpuBudget(24, 84, 24, 17, 24, 6, 24, 6, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.DistinctValuesEntry))]
    [CpuBudget(16, 48, 16, 11, 16, 4, 16, 4, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.WideConstantEntry))]
    [CpuBudget(80, 252, 80, 58, 80, 18, 80, 18, typeof(M68kInitializationFixtures), nameof(M68kInitializationFixtures.InlinedAddressEntry))]
    public void InitializationAndDynamicFrames(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, Type fixtures, string name) =>
        Execute(target, model, bytes, cycles, fixtures, name);

    [Fact]
    public void AssemblyGivesEveryPackedStateByteItsOwnLabel()
    {
        var fixtures = typeof(M68kInitializationFixtures);
        var image = M68kCompiler.Compile(new()
        {
            AssemblyPath = fixtures.Assembly.Location,
            EntryPoint = fixtures.FullName + "::" + nameof(M68kInitializationFixtures.AdjacentStatesEntry),
            IncludedExportNames = [], Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Assembly,
            RuntimeProfile = M68kRuntimeProfile.Application, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Full
        });
        var text = Assert.IsType<string>(image.Text).ReplaceLineEndings("\n");
        var states = text.Split('\n').Where(line => line.EndsWith("_003Astate:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, states.Distinct().Count());
        foreach (var state in states)
        {
            Assert.Contains(state + "\n\tdc.b\t$00", text, StringComparison.Ordinal);
            Assert.Contains("tst.b\t" + state[..^1], text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AssemblyRetainsInitializerStateAndWrapperSymbols()
    {
        var fixtures = typeof(TypeInitializationRuntimeFixtures);
        var image = M68kCompiler.Compile(new()
        {
            AssemblyPath = fixtures.Assembly.Location,
            EntryPoint = fixtures.FullName + "::" + nameof(TypeInitializationRuntimeFixtures.FailureEntry),
            IncludedExportNames = [], Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Assembly,
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
            RuntimeProfile = M68kRuntimeProfile.Application, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Full
        });
        var text = Assert.IsType<string>(image.Text);
        string Symbol(string suffix) => Assert.Single(text.Split('\n', StringSplitOptions.TrimEntries),
            line => line.EndsWith("_003A" + suffix + ":", StringComparison.Ordinal))[..^1];
        string state = Symbol("state"), wrapper = Symbol("wrapper");
        Assert.Contains("tst.b\t" + state, text, StringComparison.Ordinal);
        Assert.Contains("st\t" + state, text, StringComparison.Ordinal);
        Assert.Contains("move.b\t#$01," + state, text, StringComparison.Ordinal);
        Assert.Contains("movea.l\t#" + wrapper + ",a0", text, StringComparison.Ordinal);
        Assert.Contains("move.l\t(a6)," + Symbol("wrapper_003Ainner"), text, StringComparison.Ordinal);
        Assert.Contains("move.l\t#" + wrapper + ",(a6)", text, StringComparison.Ordinal);
    }

    private void Execute(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        Type fixtures, string name, bool? needsHelper = null)
    {
        bool custom = name == nameof(CompilerFixtures.CustomExceptionCatchEntry);
        var image = M68kCompiler.Compile(new()
        {
            AssemblyPath = fixtures.Assembly.Location,
            EntryPoint = fixtures.FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
            RuntimeProfile = M68kRuntimeProfile.Application,
            MemoryManagement = custom ? M68kMemoryManagement.ManagedPoolMarkSweepGc : M68kMemoryManagement.None,
            Heap = new M68kHeapOptions { StartAddress = 0x4000, Size = 0x2000 },
            ExceptionMode = M68kExceptionMode.Full
        });
        if (needsHelper is bool expected)
            Assert.Equal(expected, image.Map.Contains("__c68k_exception_endfinally", StringComparison.Ordinal));

        int savedBytes = name switch
        {
            nameof(M68kFinallyFixtures.NonlocalFault) or
            nameof(CompilerFixtures.CalleeSaveExceptionUnwindEntry) => target == M68kCpuTarget.M68000 ? 20 : 4,
            nameof(CompilerFixtures.CustomExceptionCatchEntry) => target == M68kCpuTarget.M68000 ? 164 : 156,
            nameof(M68kInitializationFixtures.JoinEntry) or
            nameof(M68kInitializationFixtures.SeparateEntry) => 4,
            nameof(M68kInitializationFixtures.RepeatedEntry) or
            nameof(M68kInitializationFixtures.LoopEntry) or
            nameof(M68kInitializationFixtures.BeforeLoopEntry) => 8,
            nameof(CompilerFixtures.DynamicStackallocNegativeCountEntry) or
            nameof(CompilerFixtures.DynamicStackallocExceptionUnwindEntry) => 12,
            nameof(TypeInitializationRuntimeFixtures.FailureEntry) => target == M68kCpuTarget.M68000 ? 20 : 4,
            nameof(M68kInitializationFixtures.MixedEntry) => target == M68kCpuTarget.M68000 ? 28 : 12,
            _ => 0
        };
        M68kBudgetChecks.AssertAllocation(image, savedBytes);
        if (name == nameof(M68kInitializationFixtures.WideConstantEntry)) Assert.Empty(image.Relocations);

        const uint address = 0x10000, stack = 0x200000, done = 0x1000;
        var bus = new TestBus(0x210000);
        image.Code.CopyTo(bus.Memory.AsSpan((int)address));
        foreach (var relocation in image.Relocations)
        {
            uint at = address + (uint)relocation.Offset;
            bus.WriteLong(at, bus.ReadLong(at) + address);
        }

        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        bus.WriteLong(stack, done);
        cpu.Reset(address + image.EntryPoint, stack);
        for (int i = 2; i < 8; i++) cpu.State.D[i] = 0xD0000000u + (uint)i;
        for (int i = 2; i < 7; i++) cpu.State.A[i] = 0xA00000u + (uint)i;
        for (int n = 0; n < 10000 && cpu.State.ProgramCounter != done; n++) cpu.ExecuteInstruction();
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {cpu.State.Cycles}");
        Assert.Equal(done, cpu.State.ProgramCounter);
        Assert.Equal(stack + 4, cpu.State.A[7]);
        uint expectedResult = name switch
        {
            nameof(CompilerFixtures.FinallyEntry) => 3u,
            nameof(TypeInitializationRuntimeFixtures.OnceOnlyEntry) => 83u,
            _ => 42u
        };
        Assert.Equal(expectedResult, cpu.State.D[0]);
        // A terminating application root can use D2 as scratch. Check
        // the specific live value or an untouched register in those cases.
        const uint initial = 0xD0000002u;
        uint scratch = name switch
        {
            nameof(TypeInitializationRuntimeFixtures.OnceOnlyEntry) => 41u,
            nameof(M68kInitializationFixtures.RepeatedEntry) or
            nameof(M68kInitializationFixtures.JoinEntry) or
            nameof(M68kInitializationFixtures.DistinctValuesEntry) => 21u,
            nameof(M68kInitializationFixtures.AdjacentStatesEntry) => 34u,
            nameof(M68kInitializationFixtures.VolatileEntry) => 42u,
            nameof(M68kInitializationFixtures.SeparateEntry) => 28u,
            _ => initial
        };
        Assert.True(cpu.State.D[2] == initial || cpu.State.D[2] == scratch);
        for (int i = 3; i < 8; i++) Assert.Equal(0xD0000000u + (uint)i, cpu.State.D[i]);
        for (int i = 2; i < 7; i++) Assert.Equal(0xA00000u + (uint)i, cpu.State.A[i]);
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange((long)cpu.State.Cycles, 1, cycles);
    }

    [Theory]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, 0x000, 0, false)]
    [CpuBudget(8, 44, 8, 10, 8, 3, 8, 3, 0x001, 0, false)]
    [CpuBudget(12, 68, 14, 16, 12, 3, 12, 3, 0x003, 0, false)]
    [CpuBudget(16, 76, 18, 16, 14, 3, 14, 3, 0x060, 16, false)]
    [CpuBudget(12, 88, 20, 22, 12, 3, 12, 3, 0x007, 0, false)]
    [CpuBudget(20, 104, 26, 22, 20, 5, 20, 5, 0x015, 16, false)]
    [CpuBudget(12, 104, 16, 27, 12, 3, 12, 3, 0x00F, 0, false)]
    [CpuBudget(14, 124, 28, 32, 14, 3, 14, 3, 0x01F, 16, false)]
    [CpuBudget(12, 136, 12, 36, 12, 3, 12, 3, 0x03F, 0, false)]
    [CpuBudget(14, 140, 32, 36, 14, 3, 14, 3, 0x03F, 16, false)]
    [CpuBudget(14, 156, 14, 41, 14, 3, 14, 3, 0x07F, 16, false)]
    [CpuBudget(34, 180, 52, 41, 34, 9, 34, 9, 0x555, 16, false)]
    [CpuBudget(14, 220, 14, 55, 14, 4, 14, 4, 0x7FF, 0, false)]
    [CpuBudget(16, 224, 16, 56, 16, 4, 16, 4, 0x7FF, 32720, false)]
    [CpuBudget(18, 98, 20, 22, 18, 5, 18, 5, 0x003, 65_536, true)]
    [CpuBudget(36, 234, 46, 57, 36, 9, 36, 9, 0x5B7, 65_536, true)]
    [CpuBudget(20, 250, 20, 61, 20, 6, 20, 6, 0x7FF, 65_536, true)]
    [CpuBudget(12, 52, 12, 11, 12, 4, 12, 4, 0x400, 16, false)]
    [CpuBudget(20, 84, 20, 17, 18, 5, 18, 5, 0x401, 16, false)]
    [CpuBudget(16, 76, 18, 18, 14, 3, 14, 3, 0x003, 32_764, false)]
    [CpuBudget(14, 140, 16, 38, 14, 3, 14, 3, 0x03F, 32_764, false)]
    [CpuBudget(20, 236, 20, 58, 20, 5, 20, 5, 0x7FF, 65_536, false)]
    [CpuBudget(24, 130, 26, 28, 24, 7, 24, 7, 0x015, 0, true)]
    [CpuBudget(18, 84, 20, 19, 18, 4, 18, 4, 0x003, 65_536, false)]
    [CpuBudget(14, 76, 18, 16, 14, 3, 14, 3, 0x003, 4, false)]
    [CpuBudget(14, 76, 18, 16, 14, 3, 14, 3, 0x060, 8, false)]
    [CpuBudget(18, 84, 20, 17, 18, 5, 18, 5, 0x401, 4, false)]
    [CpuBudget(18, 80, 18, 16, 16, 4, 16, 4, 0x005, 12, false)]
    public void RestoreRegisters(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        int mask, int frameBytes, bool variable)
    {
        const uint address = 0x10000, stack = 0x200000, done = 0x1000;
        const uint descriptor = 0x50000, context = 0x51000, frame = 0x52000;
        var saved = Enumerable.Range(0, 11).Where(i => (mask & (1 << i)) != 0).ToArray();
        var a = new M68kAssembler();
        M68kCodeGenerator.EmitUnwindRestore(a, target,
            [.. saved.Select(i => (M68kRegister)(i < 6 ? i + 2 : i + 4))], variable ? null : frameBytes);
        var code = a.Link(address, new Dictionary<string, uint>()).Bytes;
        Assert.InRange(code.Length, 1, bytes);
        M68kBudgetChecks.AssertStackFree(a);
        var bus = new TestBus(0x210000);
        code.CopyTo(bus.Memory, (int)address);
        bus.WriteLong(descriptor, (uint)frameBytes);
        bus.WriteLong(context + 16, descriptor);

        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        foreach (int extend in new[] { 0, 16 })
        {
            bus.WriteLong(stack, done);
            cpu.Reset(address, stack);
            cpu.State.A[1] = frame;
            cpu.State.D[1] = 0xD100_0000u;
            cpu.State.StatusRegister = (ushort)(0x2700 | extend);
            for (int i = 0; i < 11; i++)
            {
                if (i < 6) cpu.State.D[i + 2] = 0x3300_0000u + (uint)i;
                else cpu.State.A[i - 4] = 0x3300_0000u + (uint)i;
                bus.WriteLong(context + 24 + (uint)i * 4, 0x1100_0000u + (uint)i);
            }
            cpu.State.A[6] = context;
            for (int i = 0; i < saved.Length; i++)
            {
                // The early CPUs push a pair individually, most recent first in memory.
                bool reverse = saved.Length == 2 && target is M68kCpuTarget.M68000 or M68kCpuTarget.M68020;
                int slot = reverse ? 1 - i : i;
                bus.WriteLong(frame + (uint)(frameBytes + slot * 4), 0x2200_0000u + (uint)saved[i]);
            }
            long start = cpu.State.Cycles;
            for (int n = 0; n < 32 && cpu.State.ProgramCounter != done; n++) cpu.ExecuteInstruction();
            Assert.Equal(done, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(0xD100_0000u, cpu.State.D[1]);
            Assert.Equal(extend, cpu.State.StatusRegister & 16);
            for (int i = 0; i < 11; i++)
            {
                bool restored = (mask & (1 << i)) != 0;
                Assert.Equal((restored ? 0x2200_0000u : 0x1100_0000u) + (uint)i,
                    bus.ReadLong(context + 24 + (uint)i * 4));
                uint initial = i == 10 ? context : 0x3300_0000u + (uint)i;
                Assert.Equal(restored ? 0x2200_0000u + (uint)i : initial,
                    i < 6 ? cpu.State.D[i + 2] : cpu.State.A[i - 4]);
            }
            if (extend == 0)
                output.WriteLine($"BENCH {target} Restore{mask:X3}F{frameBytes}V{variable} {code.Length} {cpu.State.Cycles - start}");
            Assert.InRange(cpu.State.Cycles - start, 1, cycles);
        }
    }

    [Theory]
    [CpuBudget(10, 30, 10, 8, 10, 3, 10, 3, 0, false, false, 0, 0, 0, 0)]
    [CpuBudget(14, 52, 14, 12, 14, 5, 14, 5, 1, false, false, 50, 11, 5, 5)]
    [CpuBudget(36, 144, 36, 38, 36, 18, 36, 18, 2, true, true, 80, 20, 11, 11)]
    [CpuBudget(36, 4_394, 36, 1_413, 36, 518, 36, 518, 127, true, true, 80, 20, 11, 11)]
    [CpuBudget(28, 5_174, 28, 1_418, 28, 518, 28, 518, 128, true, false, 64, 14, 7, 7)]
    [CpuBudget(26, 5_210, 24, 1_429, 26, 521, 26, 521, 129, false, false, 60, 14, 6, 6)]
    [CpuBudget(26, 2_616_370, 24, 719_498, 26, 261_637, 26, 261_637, 65408, false, false, 60, 14, 6, 6)]
    [CpuBudget(26, 2_616_406, 24, 719_509, 26, 261_641, 26, 261_641, 65409, false, false, 56, 14, 6, 6)]
    [CpuBudget(26, 2_621_446, 24, 720_895, 26, 262_145, 26, 262_145, 65535, false, false, 56, 14, 6, 6)]
    [CpuBudget(36, 2_228_300, 34, 720_913, 36, 262_154, 36, 262_154, 65536, true, true, 80, 21, 11, 11)]
    [CpuBudget(24, 3_145_816, 24, 720_917, 24, 327_689, 24, 327_689, 65537, false, false, 56, 14, 5, 5)]
    public void UnwindRows(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        int count, bool relative, bool narrow, int first00, int first20, int first40, int first60)
    {
        int firstLimit = target switch
        {
            M68kCpuTarget.M68000 => first00,
            M68kCpuTarget.M68020 => first20,
            M68kCpuTarget.M68040 => first40,
            M68kCpuTarget.M68060 => first60,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        CheckUnwindRows(target, model, bytes, cycles, count, relative, narrow, firstLimit, sequential: false);
        if (!relative && !narrow)
            CheckUnwindRows(target, model, bytes, cycles, count, relative, narrow, firstLimit, sequential: true);
    }

    private void CheckUnwindRows(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        int count, bool relative, bool narrow, int firstLimit, bool sequential)
    {
        const uint address = 0x10000, table = 0x20000, stack = 0x200000, done = 0x1000;
        int stride = narrow ? 10 : 20;
        var a = new M68kAssembler();
        M68kCodeGenerator.EmitUnwindSiteSearch(a, target, count, stride, relative, narrow, "miss", sequential);
        a.EmitWord(0x7001); // MOVEQ #1,D0
        a.EmitWord(0x4E75);
        a.Mark("miss");
        a.EmitWord(0x7000); // MOVEQ #0,D0
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(target);
        var code = a.Link(address, new Dictionary<string, uint>()).Bytes;
        M68kBudgetChecks.AssertStackFree(a);
        var bus = new TestBus(0x210000);
        code.CopyTo(bus.Memory, (int)address);
        bus.WriteLong(table, (uint)count);
        uint Row(int index) => table + 4 + (uint)(index * stride);
        void Key(int index, uint key)
        {
            if (narrow) bus.WriteWord(Row(index), unchecked((ushort)key));
            else bus.WriteLong(Row(index), key);
        }

        // Two equal keys must resolve to the first row. The next key must
        // never match, even if a word counter wraps.
        const uint key = 0xFFFF8012;
        uint pc = relative ? unchecked(table + key) : key;
        Key(count, key);
        long peak = 0, first = 0;
        void Check(uint resume, int expected)
        {
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            bus.WriteLong(stack, done);
            cpu.Reset(address, stack);
            cpu.State.A[1] = table;
            cpu.State.D[1] = resume;
            for (int n = 0; n < count * 8 + 32 && cpu.State.ProgramCounter != done; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(done, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(expected >= 0 ? 1u : 0u, cpu.State.D[0]);
            if (expected >= 0) Assert.Equal(Row(expected) + (sequential ? 4u : 0u), cpu.State.A[1]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
            if (expected == 0) first = (long)cpu.State.Cycles;
        }

        Check(pc, -1);
        if (count != 0)
        {
            Key(count - 1, key);
            Check(pc, count - 1);
            Key(0, key);
            Check(pc, 0);
            if (narrow) Check(pc + 0x10000, -1);
        }
        output.WriteLine($"ROWS {target} {count} {sequential} {code.Length} {peak} {Convert.ToHexString(code)} {first}");
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
        Assert.InRange(first, count == 0 ? 0 : 1, firstLimit);
    }
}

public static class M68kFinallyFixtures
{
    private static int _marker;

    public static int LocalValues() => Local(37);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Local(int input)
    {
        int value = input;
        try { value = unchecked(value + 4); }
        finally { value ^= 3; }
        return value;
    }

    public static int SeparateTargets() => Choose(0) + 25;
    public static int Fallthrough() => Choose(1) + 17;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Choose(int input)
    {
        int value = 12;
        try
        {
            if (input == 0) goto Done;
            value += 5;
        }
        finally { value += 5; }
        value += 3;
    Done:
        return value;
    }

    public static int OrderedCatch()
    {
        try { return 84 / _marker; }
        catch (OverflowException) { return 20; }
        catch (ArithmeticException) { return 42; }
        catch (Exception) { return 11; }
    }

    public static int NestedMismatch()
    {
        try
        {
            try { return 84 / _marker; }
            catch (NullReferenceException) { return 7; }
        }
        catch (DivideByZeroException) { return 42; }
    }

    public static int NonlocalFault()
    {
        try { return Unmatched(); }
        catch (ArithmeticException) { return 42; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Unmatched()
    {
        try { return 84 / _marker; }
        catch (NullReferenceException) { return 1; }
    }

    public static int ActiveCatch()
    {
        try { return 84 / _marker; }
        catch (DivideByZeroException error) { return error == null ? 1 : 42; }
    }

    public static int CheckedBaseUnwind()
    {
        try { return Overflow(); }
        catch (ArithmeticException) { return 42; }
        catch (Exception) { return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Overflow() => checked((_marker + int.MaxValue) + 1);

    public static int CheckedBaseCatch()
    {
        try { return checked((_marker + int.MaxValue) + 1); }
        catch (ArithmeticException) { return 42; }
        catch (Exception) { return 1; }
    }

    public static int CheckedLeave()
    {
        _marker = 0;
        try { return Increment(int.MaxValue); }
        catch (OverflowException) { return _marker; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Increment(int value)
    {
        int result;
        try { result = checked(value + 1); }
        finally { _marker = 42; }
        return result;
    }

    public static int ThrowFromCleanup()
    {
        try { return Finish(int.MaxValue); }
        catch (OverflowException) { return 42; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Finish(int value)
    {
        int result;
        try { result = 21; }
        finally { result = checked(value + 1); }
        return result;
    }

    public static int Cleanup()
    {
        _marker = 0;
        int result;
        try { result = 21; }
        finally { Mark(); }
        return result + _marker;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Mark() => _marker = 21;
}

public static class M68kInitializationFixtures
{
    private static class Values
    {
        public static int Value;
        static Values() { Value = Seed(); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Seed() => 7;
    }

    public static int RepeatedEntry() => Branch(1) + Branch(0) + 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Branch(int take)
    {
        int value = Values.Value;
        if (take != 0) value += Values.Value;
        return value + Values.Value;
    }

    public static int JoinEntry() => Join(0) + Join(1) + 21;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Join(int take)
    {
        int value = 0;
        if (take != 0) value = Values.Value;
        return value + Values.Value;
    }

    public static int LoopEntry() => Loop(5);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Loop(int count)
    {
        int value = Values.Value;
        while (count-- > 0) value += Values.Value;
        return value;
    }

    public static int SeparateEntry() => Separate(0) + Separate(1) + 14;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Separate(int take)
    {
        int value;
        if (take != 0) value = Values.Value - 1;
        else value = Values.Value + 1;
        return value + Values.Value;
    }

    private static class Negative
    {
        public static int Value;
        static Negative() { Value = -17; }
    }

    public static int MutableEntry()
    {
        Negative.Value += 59;
        return Negative.Value;
    }

    private static class Escaped
    {
        public static int Value;
        static Escaped() { Value = 41; }
    }

    public static int EscapedEntry() => Bump(ref Escaped.Value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Bump(ref int value) => ++value;

    public static int BeforeLoopEntry() => Sum(5);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Sum(int count)
    {
        int value = Literal.Value;
        while (count-- > 0) value += Literal.Value;
        return value;
    }

    private static class Literal
    {
        public static int Value;
        static Literal() { Value = 7; }
    }

    private static int _attempts;
    public static int MixedEntry() => Mixed(3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Mixed(int count)
    {
        Span<int> scratch = stackalloc int[count];
        scratch[0] = 41;
        try { return Failing.Value; }
        catch (TypeInitializationException) { return scratch[0] + _attempts; }
    }

    private static class Failing
    {
        public static int Value;
        static Failing()
        {
            _attempts++;
            Value = 1 / (_attempts - 1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Seven() => 7;

    private static class First
    {
        public static int Value;
        static First() { Value = Seven(); }
    }

    private static class Second
    {
        public static int Value;
        static Second() { Value = Seven() + 1; }
    }

    private static class Third
    {
        public static int Value;
        static Third() { Value = Seven() + 2; }
    }

    private static class Fourth
    {
        public static int Value;
        static Fourth() { Value = Seven() + 3; }
    }

    public static int AdjacentStatesEntry() =>
        First.Value + Second.Value + Third.Value + Fourth.Value + Second.Value;

    private static class Volatile
    {
        public static volatile int Value;
        static Volatile() { Value = 21; }
    }

    public static int VolatileEntry() => Volatile.Value + Volatile.Value;

    private static class Pair<T>
    {
        public static int Value;
        static Pair() { Value = 21; }
    }

    public static int DistinctValuesEntry()
    {
        Pair<int>.Value += 3;
        return Pair<uint>.Value + Pair<int>.Value - 3;
    }

    private static class WideConstant
    {
        public static uint Value;
        static WideConstant() { Value = 0x8000002A; }
    }

    public static int WideConstantEntry() => unchecked((int)(WideConstant.Value & 0x7FFFFFFF));

    private static class AddressTaken
    {
        public static int Value;
        static AddressTaken() { Value = 41; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddOne() { Bump(ref AddressTaken.Value); }

    public static int InlinedAddressEntry()
    {
        AddOne();
        return AddressTaken.Value;
    }
}
