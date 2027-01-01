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
    [InlineData(nameof(RangeFixture.LiteralTable), true)]
    [InlineData(nameof(RangeFixture.LiteralTooShort), false)]
    [InlineData(nameof(RangeFixture.LiteralNegative), false)]
    [InlineData(nameof(RangeFixture.DynamicTable), false)]
    public void LiteralIndexNeedsBothBoundsAndTheExactString(string entry, bool proven)
    {
        using var module = new CompilationModule(typeof(RangeFixture).Assembly.Location);
        var cil = module.ResolveEntryPoint(typeof(RangeFixture).FullName + "::" + entry);
        var function = CilMachineIrBuilder.Build(cil, module, M68kCpuTarget.M68000);
        M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);
        M68kMachineArithmeticOptimizer.Run(function, M68kCpuTarget.M68000, module);
        var access = Assert.Single(function.Blocks.SelectMany(b => b.Instructions),
            op => op.Operation == M68kMachineOperation.Call);
        Assert.Equal(proven, access.ArrayBoundsProven);
        if (proven)
        {
            Assert.False(access.MayThrow);
            Assert.False(access.IsSafepoint);
        }
    }

    [Theory]
    [InlineData(nameof(RangeFixture.ChunkedText), true)]
    [InlineData(nameof(RangeFixture.ChunkedArray), true)]
    [InlineData(nameof(RangeFixture.SumText), true)]
    [InlineData(nameof(RangeFixture.OtherString), false)]
    [InlineData(nameof(RangeFixture.Overshoot), false)]
    [InlineData(nameof(RangeFixture.SkipIndex), false)]
    [InlineData(nameof(RangeFixture.NegativeStart), false)]
    [InlineData(nameof(RangeFixture.LongerArray), false)]
    public void CountedAccessRequiresTheSameBufferAndUnitStep(string entry, bool proven)
    {
        using var module = new CompilationModule(typeof(RangeFixture).Assembly.Location);
        var cil = module.ResolveEntryPoint(typeof(RangeFixture).FullName + "::" + entry);
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var f = CilMachineIrBuilder.Build(cil, module, target);
            M68kMachineOptimizer.Run(f, target);
            M68kMachineArithmeticOptimizer.Run(f, target, module);
            var access = Assert.Single(f.Blocks.SelectMany(b => b.Instructions),
                op => op.Operation is M68kMachineOperation.ArrayLoad or M68kMachineOperation.Call &&
                    op.Uses.Length == 2);
            Assert.Equal(proven, access.ArrayBoundsProven);
            if (proven && access.Operation == M68kMachineOperation.Call)
            {
                Assert.False(access.MayThrow);
                Assert.False(access.IsSafepoint);
            }
        }
    }

    [Theory]
    [InlineData(nameof(RangeFixture.ArrayLoop), false, true)]
    [InlineData(nameof(RangeFixture.OtherArray), false, true)]
    [InlineData(nameof(RangeFixture.OtherArray), true, false)]
    [InlineData(nameof(RangeFixture.OtherArray), false, false)]
    [InlineData(nameof(RangeFixture.OtherElement), false, false)]
    [InlineData(nameof(RangeFixture.TruncatedElement), false, false)]
    [InlineData(nameof(RangeFixture.ChangedElement), false, false)]
    public void OnlyForwardAnIdenticalStoredElement(string entry, bool volatileLoad, bool forwarded)
    {
        using var module = new CompilationModule(typeof(RangeFixture).Assembly.Location);
        var cil = module.ResolveEntryPoint(typeof(RangeFixture).FullName + "::" + entry);
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var function = CilMachineIrBuilder.Build(cil, module, target);
            static bool Element(M68kMachineInstruction op) =>
                op.Operation == M68kMachineOperation.ArrayLoad && op.Uses.Length == 2;
            // Build already ran the optimizer. For a volatile access,
            // start from a retained load and make the two owners equal.
            if (entry == nameof(RangeFixture.OtherArray) && (volatileLoad || forwarded))
            {
                var block = Assert.Single(function.Blocks.Where(b => b.Instructions.Any(Element)));
                var store = Assert.Single(block.Instructions, op => op.Operation == M68kMachineOperation.ArrayStore);
                int n = block.Instructions.FindIndex(Element);
                var load = block.Instructions[n];
                block.Instructions[n] = load with
                {
                    Uses = [store.Uses[0], load.Uses[1]],
                    MemoryEffect = volatileLoad ? load.MemoryEffect | M68kMachineMemoryEffect.Volatile : load.MemoryEffect
                };
                M68kMachineOptimizer.Run(function, target);
            }
            if (entry == nameof(RangeFixture.ArrayLoop))
                Assert.True(function.OptimizationStatistics?.LoadsForwarded > 0);
            var code = function.Blocks.SelectMany(b => b.Instructions).ToArray();
            Assert.Contains(code, op => op.Operation == M68kMachineOperation.ArrayStore);
            Assert.Equal(!forwarded, code.Any(Element));
        }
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
    [CpuBudget(518, 1838, 522, 552, 518, 207, 518, 207, nameof(RangeFixture.ArrayLoop))]
    [CpuBudget(494, 138, 494, 29, 494, 13, 494, 13, nameof(RangeFixture.ByteArraySize))]
    [CpuBudget(504, 158, 504, 34, 508, 12, 508, 12, nameof(RangeFixture.WordArraySize))]
    [CpuBudget(498, 146, 498, 31, 500, 12, 500, 12, nameof(RangeFixture.LongArraySize))]
    [CpuBudget(494, 138, 494, 29, 494, 13, 494, 13, nameof(RangeFixture.ZeroArraySize))]
    [CpuBudget(634, 240, 634, 54, 634, 21, 634, 21, nameof(RangeFixture.RuntimeArraySize))]
    [CpuBudget(10, 86, 10, 30, 10, 3, 10, 3, nameof(RangeFixture.Product))]
    [CpuBudget(30, 242, 34, 64, 36, 12, 36, 12, nameof(RangeFixture.Signed))]
    [CpuBudget(30, 232, 30, 42, 32, 8, 32, 8, nameof(RangeFixture.Unsigned))]
    [CpuBudget(32, 250, 38, 67, 40, 14, 40, 14, nameof(RangeFixture.Negative))]
    public void ExecuteRangeFixture(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry)
    {
        var (length, width) = entry switch
        {
            nameof(RangeFixture.ArrayLoop) => (64, 4),
            nameof(RangeFixture.ByteArraySize) => (37, 1),
            nameof(RangeFixture.WordArraySize) => (131, 2),
            nameof(RangeFixture.LongArraySize) => (23, 8),
            nameof(RangeFixture.ZeroArraySize) => (0, 4),
            nameof(RangeFixture.RuntimeArraySize) => (64, 4),
            _ => (0, 0)
        };
        bool array = width != 0;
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
        int allocations = 0;
        uint allocationSize = (uint)(M68kRuntimeAbi.ArrayDataOffset + width * length);
        if (array) bus.RegisterGateway(0x2800, state =>
        {
            allocations++;
            Assert.Equal(allocationSize, state.D[0]);
            state.D[1] = 0xDEADBEEF;
            state.D[0] = 0x4000;
        });
        bool runtimeLength = entry == nameof(RangeFixture.RuntimeArraySize);
        uint[] inputs = runtimeLength
            ? [64, 0, 1, 255, 65535, 65536, 0x3FFFFFFC]
            : [64, 0, 1, 255, 32767, 32768, 65535, 65536, 131071, 0x80000000, uint.MaxValue];
        foreach (uint x in inputs)
        {
            if (runtimeLength)
            {
                allocations = 0;
                length = (int)x;
                allocationSize = (uint)M68kRuntimeAbi.ArrayDataOffset + x * (uint)width;
            }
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
                _ when array => (uint)length,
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
                M68kBudgetChecks.AssertAllocation(image);
                Assert.InRange(image.Code.Length, 1, maxBytes);
                Assert.InRange(cpu.State.Cycles, 1, maxCycles);
            }
            if (array)
            {
                Assert.Equal(1, allocations);
                Assert.NotEqual(0u, bus.ReadLong(0x4000));
                Assert.Equal(allocationSize, bus.ReadLong(0x4004));
                Assert.Equal((uint)length, bus.ReadLong(0x4008));
                if (entry == nameof(RangeFixture.ArrayLoop))
                    for (int n = 0; n < length; n++)
                        Assert.Equal((uint)n, bus.ReadLong((uint)(0x400C + 4 * n)));
                if (!runtimeLength) break;
                Assert.InRange(cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
}

public sealed partial class CompilerExecutionTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    [InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060)]
    public void ArraySizeFoldingKeepsOverflowAndAllocationFailure(M68kCpuTarget target, M68kCpuModel model)
    {
        var image = Compile(target, M68kOutputFormat.Hunk,
            typeof(RangeFixture).FullName + "::" + nameof(RangeFixture.AllocationFailures),
            imports: new Dictionary<string, uint> { [M68kRuntimeImports.Allocate] = 0x2800 });
        var bus = CreateHunkBus(image);
        int allocations = 0;
        bus.WriteLong(0x2000, uint.MaxValue);
        bus.RegisterGateway(0x2800, state =>
        {
            allocations++;
            Assert.Equal(49u, state.D[0]);
            state.D[0] = 0;
        });
        Assert.Equal(7u, Execute(bus, model, HunkLoadAddress + image.EntryPoint));
        Assert.Equal(1, allocations);
    }

    [Theory]
    [CpuBudget(1608, 8342, 1566, 1842, 1564, 710, 1564, 710, M68kPeepholeOptimizationMode.Disabled)]
    [CpuBudget(1576, 8288, 1534, 1824, 1530, 708, 1530, 708, M68kPeepholeOptimizationMode.Bounded)]
    [CpuBudget(1536, 8098, 1504, 1803, 1498, 702, 1498, 702, M68kPeepholeOptimizationMode.FixedPoint)]
    public void ArrayRangeChecksPreserveExceptions(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, M68kPeepholeOptimizationMode mode) =>
        AssertRangeExecution(target, model, bytes, cycles, mode, nameof(RangeFixture.CheckBounds),
            target == M68kCpuTarget.M68000 ? 4 : 0, 31u);

    [Theory]
    [CpuBudget(2386, 14194, 2382, 3450, 2380, 1313, 2380, 1313, M68kPeepholeOptimizationMode.Disabled)]
    [CpuBudget(2348, 14044, 2348, 3412, 2346, 1304, 2346, 1304, M68kPeepholeOptimizationMode.Bounded)]
    [CpuBudget(2238, 13784, 2230, 3356, 2226, 1287, 2226, 1287, M68kPeepholeOptimizationMode.FixedPoint)]
    public void CheckedReferenceCopiesPreserveExceptions(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, M68kPeepholeOptimizationMode mode) =>
        AssertRangeExecution(target, model, bytes, cycles, mode, nameof(RangeFixture.CheckAliases),
            8, 1023u);

    [Theory]
    [CpuBudget(3242, 24342, 3320, 5862, 3218, 2321, 3218, 2321, M68kPeepholeOptimizationMode.Disabled)]
    [CpuBudget(3174, 24018, 3252, 5791, 3154, 2300, 3154, 2300, M68kPeepholeOptimizationMode.Bounded)]
    [CpuBudget(3020, 23022, 3108, 5655, 3004, 2215, 3004, 2215, M68kPeepholeOptimizationMode.FixedPoint)]
    public void ChunkedAccessPreservesExceptions(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, M68kPeepholeOptimizationMode mode) =>
        AssertRangeExecution(target, model, bytes, cycles, mode, nameof(RangeFixture.CheckChunks),
            88, 4095u);

    private void AssertRangeExecution(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        M68kPeepholeOptimizationMode mode, string entry, int saved, uint expected)
    {
        var image = Compile(target, M68kOutputFormat.Hunk,
            typeof(RangeFixture).FullName + "::" + entry,
            imports: new Dictionary<string, uint> { [M68kRuntimeImports.Allocate] = 0x2800 },
            peepholeOptimization: mode);
        M68kBudgetChecks.AssertAllocation(image, savedBytes: saved);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = CreateHunkBus(image);
        _ = RegisterBumpAllocator(bus, 0x2800);
        long elapsed = 0;
        Assert.Equal(expected, Execute(bus, model, HunkLoadAddress + image.EntryPoint,
            afterReturn: state => elapsed = state.Cycles));
        Assert.InRange(elapsed, 1, cycles);
    }
}

public static class RangeFixture
{
    public static int LiteralTable(int i) => "01234567"[i & 7];
    public static int LiteralTooShort(int i) => "0123456"[i & 7];
    public static int LiteralNegative(int i) => "01234567"[(i & 7) - 1];
    public static int DynamicTable(string text, int i) => text[i & 7];

    public static int AllocationFailures()
    {
        int flags = 0;
        try { _ = RuntimeArraySize(); } catch (OverflowException) { flags |= 1; }
        try { _ = OversizeArray(); } catch (OverflowException) { flags |= 2; }
        try { _ = ByteArraySize(); } catch (OutOfMemoryException) { flags |= 4; }
        return flags;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OversizeArray() => new int[0x3FFFFFFD].Length;

    public static int CheckAliases()
    {
        int result = 0;
        var data = new int[2];
        data[1] = 7;
        if (ReadText("abc", 1) == 200) result |= 1;
        if (ReadText("abc", 3) == 3) result |= 2;
        if (SelectLength(data, null!, false) == 4) result |= 4;
        if (ReadElement(data, 1) == 9) result |= 8;
        try { _ = ReadText(null!, -1); } catch (NullReferenceException) { result |= 16; }
        try { _ = ReadText("ab", -1); } catch (IndexOutOfRangeException) { result |= 32; }
        try { _ = SelectLength(data, null!, true); } catch (NullReferenceException) { result |= 64; }
        try { _ = ReadElement(null!, 1); } catch (NullReferenceException) { result |= 128; }
        try { _ = ReadElement(data, 2); } catch (IndexOutOfRangeException) { result |= 256; }
        var box = new Box { Data = data };
        try { _ = Replace(box, null!); } catch (NullReferenceException) { result |= 512; }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadText(string value, int start)
    {
        int sum = 0;
        for (int i = start; i < value.Length; i++) sum += value[i];
        return sum + value.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadElement(int[] data, int index) => data.Length + data[index];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SelectLength(int[] first, int[] second, bool replace)
    {
        int length = first.Length;
        var selected = replace ? second : first;
        return length + selected.Length;
    }

    private sealed class Box
    {
        public int[] Data = null!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Replace(Box box, int[] next)
    {
        int length = box.Data.Length;
        box.Data = next;
        return length + box.Data.Length;
    }

    public static int CheckChunks()
    {
        int result = 0;
        var values = new int[5];
        values[0] = 3;
        values[4] = 9;
        if (ChunkedText("ABCDE") == 335) result |= 1;
        if (ChunkedText("") == 0) result |= 2;
        if (ChunkedText("A\u0101\u0102Z") == 281) result |= 4;
        if (ChunkedArray(values) == 12) result |= 8;
        if (SumText("abc") == 294) result |= 16;
        try { _ = ChunkedText(null!); } catch (NullReferenceException) { result |= 32; }
        try { _ = OtherString("abc", "ab"); } catch (IndexOutOfRangeException) { result |= 64; }
        try { _ = OtherString("a", null!); } catch (NullReferenceException) { result |= 128; }
        try { _ = Overshoot("abc"); } catch (IndexOutOfRangeException) { result |= 256; }
        try { _ = SkipIndex("abcd"); } catch (IndexOutOfRangeException) { result |= 512; }
        try { _ = NegativeStart("a", -1); } catch (IndexOutOfRangeException) { result |= 1024; }
        try { _ = LongerArray(values); } catch (IndexOutOfRangeException) { result |= 2048; }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ChunkedText(string value)
    {
        int index = 0, sum = 0;
        while (index < value.Length)
        {
            int left = value.Length - index;
            int count = left < 3 ? left : 3;
            for (int i = 0; i < count; i++)
            {
                int c = value[index++];
                sum += c > 255 ? '?' : c;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ChunkedArray(int[] data)
    {
        int index = 0, sum = 0;
        while (index < data.Length)
        {
            int left = data.Length - index;
            int count = left < 2 ? left : 2;
            for (int i = 0; i < count; i++) sum += data[index++];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int SumText(string text)
    {
        int sum = 0;
        for (int i = 0; i < text.Length; i++) sum += text[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int OtherString(string limit, string data)
    {
        int sum = 0;
        for (int i = 0; i < limit.Length; i++) sum += data[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Overshoot(string value)
    {
        int index = 0, sum = 0;
        while (index < value.Length)
        {
            int left = value.Length - index;
            int count = left < 3 ? left : 4;
            for (int i = 0; i < count; i++) sum += value[index++];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int SkipIndex(string value)
    {
        int index = 0, sum = 0;
        while (index < value.Length)
        {
            int left = value.Length - index;
            int count = left < 3 ? left : 3;
            for (int i = 0; i < count; i++)
            {
                sum += value[index];
                index += 2;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int NegativeStart(string value, int index)
    {
        int sum = 0;
        while (index < value.Length)
        {
            int left = value.Length - index;
            int count = left < 3 ? left : 3;
            for (int i = 0; i < count; i++) sum += value[index++];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int LongerArray(int[] data)
    {
        int index = 0, sum = 0;
        while (index < data.Length)
        {
            int left = data.Length - index + 1;
            int count = left < 2 ? left : 2;
            for (int i = 0; i < count; i++) sum += data[index++];
        }
        return sum;
    }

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

    public static int ByteArraySize() => new byte[37].Length;
    public static int WordArraySize() => new ushort[131].Length;
    public static int LongArraySize() => new long[23].Length;
    public static int ZeroArraySize() => new int[0].Length;
    public static int RuntimeArraySize() => new int[(int)APTR.ReadUInt32((APTR)0x2000, 0)].Length;

    public static int OtherArray(int[] data, int[] other)
    {
        int sum = 0;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = i;
            sum += other[i];
        }
        return sum;
    }

    public static int OtherElement(int[] data, int i, int j)
    {
        data[i] = i;
        return data[j] + i;
    }

    public static int TruncatedElement(byte[] data, int i)
    {
        data[i] = (byte)i;
        return data[i] + i;
    }

    public static int ChangedElement(int[] data, int[] other, int i)
    {
        data[i] = i;
        other[i] = i;
        return data[i] + i;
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
