/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kRangeSelectionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, true)]
    [InlineData(M68kCpuTarget.M68020, true)]
    [InlineData(M68kCpuTarget.M68040, true)]
    [InlineData(M68kCpuTarget.M68060, true)]
    public void GuardProvesOnlyTheArrayWhoseLengthWasTested(M68kCpuTarget cpu, bool proven)
    {
        using var module = new CompilationModule(typeof(RangeFixture).Assembly.Location);
        var cil = module.ResolveEntryPoint(typeof(RangeFixture).FullName + "::" + nameof(RangeFixture.Fill));
        var f = CilMachineIrBuilder.Build(cil, module, cpu);
        M68kMachineOptimizer.Run(f, cpu);
        M68kMachineArithmeticOptimizer.Run(f, cpu, module);
        var code = f.Blocks.SelectMany(b => b.Instructions).ToArray();
        var load = Assert.Single(code, op => op.Operation == M68kMachineOperation.ArrayLoad && op.Uses.Length == 2);
        var store = Assert.Single(code, op => op.Operation == M68kMachineOperation.ArrayStore);
        Assert.Equal(proven, load.ArrayBoundsProven);
        Assert.False(store.ArrayBoundsProven);
    }

    [Theory]
    [InlineData(-65537, 65535, 2, 32767, false, true)]
    [InlineData(-65538, 65535, 2, 32767, false, false)]
    [InlineData(-65536, 65536, 2, 32767, false, false)]
    [InlineData(-32768, 32767, -32768, -1, false, false)]
    [InlineData(-32767, 32768, -32768, -1, false, true)]
    [InlineData(int.MinValue, 0, -1, -1, false, false)]
    [InlineData(-1, 1, -2, 3, false, false)]
    [InlineData(-1, 1, 1, 32768, false, false)]
    [InlineData(0, 131071, 2, 65535, true, true)]
    [InlineData(0, 131072, 2, 65535, true, false)]
    [InlineData(0, 100, 0, 2, true, false)]
    [InlineData(-1, 100, 1, 2, true, false)]
    [InlineData(0, 100, 1, 65536, true, false)]
    public void DivisionRequiresNonzeroWordAndFittingQuotient(int min, int max, int divisorMin, int divisorMax,
        bool unsigned, bool fits) =>
        Assert.Equal(fits, M68kMachineArithmeticOptimizer.CanUseWordDivision(
            new(min, max), new(divisorMin, divisorMax), unsigned));

    [Theory]
    [InlineData(0, 65536, 1, 0, 65535)]
    [InlineData(3, 64, 3, 3, 63)]
    [InlineData(64, 0, -1, 1, 64)]
    [InlineData(0, int.MaxValue, 2, null, null)]
    [InlineData(64, 0, -2, null, null)]
    [InlineData(0, 0, 1, null, null)]
    public void InductionBoundsIncludeExitOnlyAtHeader(int start, int limit, int step, int? low, int? high)
    {
        var f = new M68kMachineFunction("range-loop", 0);
        var entry = new M68kMachineBlock(0, 0);
        var test = new M68kMachineBlock(1, 10);
        var body = new M68kMachineBlock(2, 20);
        var exit = new M68kMachineBlock(3, 30);
        f.Blocks.AddRange([entry, test, body, exit]);
        entry.Successors.Add(1);
        test.Predecessors.AddRange([0, 2]);
        test.Successors.AddRange([2, 3]);
        body.Predecessors.Add(1);
        body.Successors.Add(1);
        exit.Predecessors.Add(1);
        int Value() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        int Constant(int n)
        {
            int id = Value();
            entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Constant, 0,
                definitions: [id], constantValue: M68kMachineConstant.Int32(n)));
            return id;
        }
        int index = Value(), local = Value(), next = Value();
        test.Phis.Add(new(index, new Dictionary<int, int> { [0] = Constant(start), [2] = next }));
        test.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch, 10,
            uses: [index, Constant(limit)], branchCondition: new(M68kMachineConditionSourceKind.Compare,
                step > 0 ? M68kCondition.LessThan : M68kCondition.GreaterThan)));
        body.Phis.Add(new(local, new Dictionary<int, int> { [1] = index }));
        body.Instructions.Add(f.CreateInstruction(step > 0 ? M68kMachineOperation.Add : M68kMachineOperation.Subtract,
            20, uses: [local, Constant(Math.Abs(step))], definitions: [next]));
        var ranges = new M68kIntegerRangeAnalysis(f);
        if (low is int min && high is int max)
        {
            Assert.Equal(new M68kIntegerRangeAnalysis.Bounds(min, max), ranges.Get(local));
            Assert.Equal(new M68kIntegerRangeAnalysis.Bounds(min + Math.Min(step, 0), max + Math.Max(step, 0)), ranges.Get(index));
        }
        else
        {
            Assert.Null(ranges.Get(local));
            Assert.Null(ranges.Get(index));
        }
    }

    [Theory]
    [CpuBudget(846, 8328, 838, 1084, 834, 409, 834, 409, nameof(RangeFixture.ArrayLoop))]
    [CpuBudget(38, 5976, 36, 2131, 38, 457, 38, 457, nameof(RangeFixture.Product))]
    [CpuBudget(40, 266, 48, 71, 48, 18, 48, 18, nameof(RangeFixture.Signed))]
    [CpuBudget(38, 252, 38, 46, 38, 11, 38, 11, nameof(RangeFixture.Unsigned))]
    [CpuBudget(42, 274, 52, 74, 52, 20, 52, 20, nameof(RangeFixture.Negative))]
    public void ExecuteRangeFixture(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        bool array = entry == nameof(RangeFixture.ArrayLoop);
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RangeFixture).Assembly.Location,
            EntryPoint = typeof(RangeFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = array ? M68kRuntimeProfile.Application : M68kRuntimeProfile.Freestanding,
            Imports = array ? new Dictionary<string, uint> { [M68kRuntimeImports.Allocate] = 0x2800 } : new Dictionary<string, uint>(),
            MemoryManagement = array ? M68kMemoryManagement.ExternalAllocator : M68kMemoryManagement.None,
            ExceptionMode = array ? M68kExceptionMode.Full : M68kExceptionMode.Yolo,
            Hunk = new() { IncludeSymbols = false }
        });
        var bus = new TestBus();
        image.Code.CopyTo(bus.Memory, 0x10000);
        foreach (var relocation in image.Relocations)
        {
            var address = 0x10000u + (uint)relocation.Offset;
            bus.WriteLong(address, bus.ReadLong(address) + 0x10000);
        }
        if (array) bus.RegisterGateway(0x2800, state => state.D[0] = 0x4000);
        foreach (uint x in new uint[] { 64, 0, 1, 255, 32767, 32768, 65535, 65536, 131071, 0x80000000, uint.MaxValue })
        {
            uint y = x switch
            {
                131071 or 32768 => 0, // smallest divisor and largest magnitude dividends
                65535 => 255,
                _ => unchecked(x * 257 + 19)
            };
            bus.WriteLong(0x2000, x);
            bus.WriteLong(0x2004, y);
            int a = (short)x, b = (int)(y & 255) + 2;
            uint expected = entry switch
            {
                nameof(RangeFixture.ArrayLoop) => 2016,
                nameof(RangeFixture.Product) => (x & 65535) * 2016,
                nameof(RangeFixture.Signed) => unchecked((uint)(a / b + a % b)),
                nameof(RangeFixture.Unsigned) => (x & 131071) / (uint)b,
                nameof(RangeFixture.Negative) => unchecked((uint)(a % -b - a / -b)),
                _ => throw new InvalidOperationException()
            };
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 30000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(expected, cpu.State.D[0]);
            if (x == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange(image.Code.Length, 1, maxBytes);
                Assert.InRange(cpu.State.Cycles, 1, maxCycles);
            }
            if (array) break;
        }
    }
}

public sealed partial class CompilerExecutionTests
{
    [Theory]
    [InlineData(M68kPeepholeOptimizationMode.Disabled)]
    [InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
    public void ArrayRangeChecksPreserveExceptions(M68kPeepholeOptimizationMode mode)
    {
        var image = Compile(M68kCpuTarget.M68000, M68kOutputFormat.Hunk,
            typeof(RangeFixture).FullName + "::" + nameof(RangeFixture.CheckBounds),
            imports: new Dictionary<string, uint> { [M68kRuntimeImports.Allocate] = 0x2800 },
            peepholeOptimization: mode);
        var bus = CreateHunkBus(image);
        _ = RegisterBumpAllocator(bus, 0x2800);
        Assert.Equal(31u, Execute(bus, M68kCpuModel.M68000, HunkLoadAddress + image.EntryPoint));
    }
}

public static class RangeFixture
{
    public static int CheckBounds()
    {
        var data = new int[3];
        int flags = 0;
        try { _ = Read(data, -1); } catch (IndexOutOfRangeException) { flags |= 1; }
        try { _ = Read(data, int.MinValue); } catch (IndexOutOfRangeException) { flags |= 2; }
        try { _ = Read(data, data.Length); } catch (IndexOutOfRangeException) { flags |= 4; }
        try { _ = Read(null!, -1); } catch (NullReferenceException) { flags |= 8; }
        try { Fill(new int[4], data); } catch (IndexOutOfRangeException) { flags |= 16; }
        return flags;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Read(int[] data, int index) => data[index];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Fill(int[] source, int[] destination)
    {
        for (int i = 0; i < source.Length; i++) destination[i] = source[i];
    }

    public static int ArrayLoop()
    {
        var data = new int[64];
        int sum = 0;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = i;
            sum += data[i];
        }
        return sum;
    }

    public static uint Product()
    {
        uint scale = APTR.ReadUInt32((APTR)0x2000, 0) & 65535;
        uint sum = 0;
        for (uint i = 0; i < 64; i++) sum += i * scale;
        return sum;
    }

    public static int Signed()
    {
        int a = (short)APTR.ReadUInt32((APTR)0x2000, 0);
        int b = (int)(APTR.ReadUInt32((APTR)0x2004, 0) & 255) + 2;
        return a / b + a % b;
    }

    public static uint Unsigned()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0) & 131071;
        uint b = (APTR.ReadUInt32((APTR)0x2004, 0) & 255) + 2;
        return a / b;
    }

    public static int Negative()
    {
        int a = (short)APTR.ReadUInt32((APTR)0x2000, 0);
        int b = -((int)(APTR.ReadUInt32((APTR)0x2004, 0) & 255) + 2);
        return a % b - a / b;
    }
}
