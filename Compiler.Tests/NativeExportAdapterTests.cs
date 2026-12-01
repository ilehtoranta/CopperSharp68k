using Copper68k;
using Amiga;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class NativeExportAdapterTests
{
    [Theory]
    [InlineData(M68kPeepholeOptimizationMode.Disabled)]
    [InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
    public void HunkResidentExportIsAlignedAndCallableAfterRelocation(M68kPeepholeOptimizationMode mode)
    {
        const uint load = 0x10000, stack = 0x80000, returned = 0x1000;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::ResidentLink",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location, typeof(DosHunkSegmentHeaderCodec).Assembly.Location],
            IncludedExportNames = ["native.test.resident-segment"],
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = mode,
            OutputFormat = M68kOutputFormat.Hunk, Hunk = new() { IncludeSymbols = false },
        });
        var entry = load + image.Symbols.Single(symbol => symbol.Name == "native.test.resident-segment").Address;
        var code = ResidentCodeSizeExecutionTests.LoadImage(image.Image, load);
        var bus = new TestBus();
        code.CopyTo(bus.Memory, (int)load);
        Assert.Equal(0u, entry & 3u);
        Assert.Equal(16u, bus.ReadLong(entry - 8));
        Assert.Equal(0u, bus.ReadLong(entry - 4));
        Assert.Equal(0x4EF9, bus.ReadWord(entry));

        uint Invoke(uint target, uint argument)
        {
            bus.WriteLong(stack, returned);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(target, stack);
            cpu.State.D[0] = argument;
            for (var i = 0; i < 1000 && cpu.State.ProgramCounter != returned; i++)
                cpu.ExecuteInstruction();
            Assert.Equal(returned, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            return cpu.State.D[0];
        }

        Assert.Equal((entry - 4) >> 2, Invoke(load + image.EntryPoint, 0));
        Assert.Equal(42u, Invoke(entry, 25));
        Assert.Equal(code, bus.Memory.AsSpan((int)load, code.Length).ToArray());
    }

    [Fact]
    public void BankedVectorTablesPreserveTheCallerStackOnAResumableDivideTrap()
    {
        const uint load = 0x10000, stack = 0x80000, trap = 0x2000;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::Empty",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = ["native.test.banked-vectors"],
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint,
            OutputFormat = M68kOutputFormat.Hunk, Hunk = new() { IncludeSymbols = false },
        });
        var baseAddress = load + image.Symbols.Single(symbol => symbol.Name == "native.test.banked-vectors").Address;
        var code = ResidentCodeSizeExecutionTests.LoadImage(image.Image, load);
        var bus = new TestBus();
        code.CopyTo(bus.Memory, (int)load);
        bus.WriteLong(5 * 4, trap);
        bus.WriteWord(trap, 0x4E73); // RTE
        Assert.Equal(0x4AFC, bus.ReadWord(baseAddress + 32 * 4));
        Assert.Equal(unchecked((ushort)(-33 * 6)), bus.ReadWord(baseAddress + 32 * 4 + 2));
        foreach (var (slot, divisor, expectedTrap) in new (uint, uint, bool)[]
        {
            (1, 0, false), (31, 0, true), (32, 0, true), (32, 0x10000, false), (63, 0, false),
        })
        {
            bus.WriteLong(stack, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(baseAddress + (slot - 1) * M68kExportAttribute.LibraryVectorEntrySize, stack);
            cpu.State.StatusRegister = 0x2700;
            cpu.State.D[0] = 100;
            cpu.State.D[1] = divisor;
            var trapped = false;
            for (var i = 0; i < 1000 && cpu.State.ProgramCounter != 0x1000; i++)
            {
                if (cpu.State.ProgramCounter == trap)
                {
                    Assert.False(trapped);
                    Assert.Equal(stack - 6, cpu.State.A[7]);
                    Assert.Equal(100u, cpu.State.D[0]);
                    Assert.Equal(0u, cpu.State.D[1]);
                    trapped = true;
                }
                cpu.ExecuteInstruction();
            }
            Assert.Equal(expectedTrap, trapped);
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(100 + slot, cpu.State.D[0]);
            Assert.Equal(divisor, cpu.State.D[1]);
        }
        Assert.Equal(code, bus.Memory.AsSpan((int)load, code.Length).ToArray());
    }

    [Theory]
    [InlineData(M68kPeepholeOptimizationMode.Disabled)]
    [InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
    public void LinkedVectorTableDispatchesSlotsAndRestoresTheSavedFrame(M68kPeepholeOptimizationMode peephole)
    {
        const uint load = 0x10000, stack = 0x80000;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::Empty",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = ["native.test.vectors"],
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = peephole, OutputFormat = M68kOutputFormat.Hunk,
            Hunk = new() { IncludeSymbols = false },
        });
        const uint stride = M68kExportAttribute.LibraryVectorEntrySize;
        var address = load + image.Symbols.Single(symbol => symbol.Name == "native.test.vectors").Address;
        var code = ResidentCodeSizeExecutionTests.LoadImage(image.Image, load);
        var bus = new TestBus();
        code.CopyTo(bus.Memory, (int)load);
        for (uint slot = 2; slot < 31; slot++)
        {
            var vector = address + (slot - 1) * stride;
            Assert.Equal(0x4AFC, bus.ReadWord(vector));
            Assert.Equal(unchecked((ushort)(-6 * (int)slot)), bus.ReadWord(vector + 2));
        }
        foreach (var slot in new uint[] { 1, 31 })
        {
            bus.WriteLong(stack, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(address + (slot - 1) * stride, stack);
            for (var i = 0; i < 8; i++) cpu.State.D[i] = 0x1200u + (uint)i;
            for (var i = 0; i < 7; i++) cpu.State.A[i] = 0x2300u + (uint)i;
            for (var i = 0; i < 1000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(0x3506u + slot, cpu.State.D[0]);
            Assert.Equal(0x2300u, cpu.State.D[1]);
            for (var i = 2; i < 8; i++) Assert.Equal(0x1200u + (uint)i, cpu.State.D[i]);
            for (var i = 0; i < 7; i++) Assert.Equal(0x2300u + (uint)i, cpu.State.A[i]);
        }
        Assert.Equal(code, bus.Memory.AsSpan((int)load, code.Length).ToArray());
    }

    [Fact]
    public void ScalarExportPreservesCallerA6AcrossExecBaseInitialization()
    {
        const uint load = 0x10000, stack = 0x80000, exec = 0x4000;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::Empty",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = ["native.test.exec-base"],
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, OutputFormat = M68kOutputFormat.Hunk,
            Hunk = new() { IncludeSymbols = false },
        });
        var bus = new TestBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, load).CopyTo(bus.Memory, (int)load);
        bus.WriteLong(4, exec);
        bus.WriteWord(unchecked((uint)(exec + ExecLvo.FindTask)), 0x7003);
        bus.WriteWord(unchecked((uint)(exec + ExecLvo.FindTask + 2)), 0x4E75);
        bus.WriteLong(stack, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(load + image.Symbols.Single(symbol => symbol.Name == "native.test.exec-base").Address, stack);
        cpu.State.D[1] = 0x11223344;
        cpu.State.A[0] = 0x22334455;
        cpu.State.A[1] = 0x2345;
        cpu.State.A[6] = 0x4321;
        for (var i = 0; i < 1000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(stack + 4, cpu.State.A[7]);
        Assert.Equal(0x6669u, cpu.State.D[0]);
        Assert.Equal(0x11223344u, cpu.State.D[1]);
        Assert.Equal(0x22334455u, cpu.State.A[0]);
        Assert.Equal(0x2345u, cpu.State.A[1]);
        Assert.Equal(0x4321u, cpu.State.A[6]);
    }

    [Theory]
    [InlineData(M68kPeepholeOptimizationMode.Disabled)]
    [InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
    public void ScalarExportPreservesScratchAcrossLongCounterUpdates(M68kPeepholeOptimizationMode peephole)
    {
        const uint load = 0x10000, stack = 0x80000, counter = 0x3002;
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::Empty",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = ["native.test.counter"],
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = peephole, OutputFormat = M68kOutputFormat.Hunk,
            Hunk = new() { IncludeSymbols = false },
        });
        var entry = load + image.Symbols.Single(symbol => symbol.Name == "native.test.counter").Address;
        foreach (var (before, increment, after, result) in new (uint, uint, uint, uint)[]
        {
            (65535, 1, 65536, 0), (uint.MaxValue, 1, 0, 0x1234),
            (65536, 0, 65535, 0), (0, 0, uint.MaxValue, 0x1234),
        })
        {
            var bus = new TestBus();
            ResidentCodeSizeExecutionTests.LoadImage(image.Image, load).CopyTo(bus.Memory, (int)load);
            bus.WriteLong(stack, 0x1000);
            bus.WriteWord(counter - 2, 0xAAAA);
            bus.WriteWord(counter + 4, 0xBBBB);
            bus.WriteLong(counter, before);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(entry, stack);
            cpu.State.D[0] = increment;
            cpu.State.D[1] = 0x11223344;
            cpu.State.A[0] = 0x22334455;
            cpu.State.A[1] = counter - 2;
            for (var i = 0; i < 1000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(result, cpu.State.D[0]);
            Assert.Equal(result == 0, (cpu.State.StatusRegister & 4) != 0);
            Assert.Equal(0x11223344u, cpu.State.D[1]);
            Assert.Equal(0x22334455u, cpu.State.A[0]);
            Assert.Equal(counter - 2, cpu.State.A[1]);
            Assert.Equal(after, bus.ReadLong(counter));
            Assert.Equal(0xAAAA, bus.ReadWord(counter - 2));
            Assert.Equal(0xBBBB, bus.ReadWord(counter + 4));
        }
    }

    [Theory]
    [InlineData(M68kRuntimeProfile.Freestanding)]
    [InlineData(M68kRuntimeProfile.Resident)]
    public void MatchingScalarExportsPublishTheCallableBody(M68kRuntimeProfile profile)
    {
        var result = AmigaM68kCompiler.Compile(new() {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::ReadFromManagedCaller",
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = ["native.test.byte", "native.test.address", "native.test.store"],
            RuntimeProfile = profile, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, OutputFormat = M68kOutputFormat.Hunk,
            Hunk = new() { IncludeSymbols = false }
        });
        foreach (var (name, method) in new[] { ("byte", "ReadByte"), ("address", "Identity"), ("store", "Store") })
        {
            uint address = result.Symbols.Single(s => s.Name == "native.test." + name).Address;
            Assert.Equal(result.Symbols.Single(s => s.Name == typeof(NativeExportFixtures).FullName + "::" + method).Address, address);
            foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
            foreach (uint stack in new uint[] { 0x80000, 0x80002 })
            {
                var bus = new TestBus();
                var code = ResidentCodeSizeExecutionTests.LoadImage(result.Image, 0x10000);
                code.CopyTo(bus.Memory, 0x10000); bus.WriteLong(stack, 0x1000);
                bus.Memory[0x3019] = 0xE7;
                using var cpu = M68kCoreFactory.Default.Create(model, bus);
                cpu.Reset(0x10000 + address, stack); cpu.State.StatusRegister = 0x2700;
                for (int i = 0; i < 8; i++) cpu.State.D[i] = 0x12340000u + (uint)i;
                for (int i = 0; i < 7; i++) cpu.State.A[i] = 0x23450000u + (uint)i;
                cpu.State.A[0] = 0x3000; cpu.State.D[0] = 0xABCDEF81;
                var d = cpu.State.D.ToArray(); var a = cpu.State.A.ToArray();
                for (int n = 0; n < 1000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(stack + 4, cpu.State.A[7]);
                Assert.Equal(d.Skip(2), cpu.State.D.Skip(2)); Assert.Equal(a.Skip(2).Take(5), cpu.State.A.Skip(2).Take(5));
                if (name == "byte") Assert.Equal(0xE7u, cpu.State.D[0]);
                else if (name == "address") Assert.Equal(0x3000u, cpu.State.A[0]);
                else Assert.Equal(0x81, bus.Memory[0x3019]);
                Assert.Equal(code, bus.Memory.AsSpan(0x10000, code.Length).ToArray());
                if (name == "byte")
                {
                    cpu.Reset(0x10000 + result.EntryPoint, stack); cpu.State.StatusRegister = 0x2700;
                    bus.WriteLong(stack, 0x1000);
                    for (int n = 0; n < 1000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
                    Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(0xE7u, cpu.State.D[0]);
                    Assert.Equal(stack + 4, cpu.State.A[7]);
                }
            }
        }
    }

    [Theory]
    [InlineData(M68kRuntimeProfile.Freestanding, false)]
    [InlineData(M68kRuntimeProfile.Freestanding, true)]
    [InlineData(M68kRuntimeProfile.Resident, false)]
    [InlineData(M68kRuntimeProfile.Resident, true)]
    public void RegisterCyclesAndOverflowPreserveNativeAbi(M68kRuntimeProfile profile, bool exportIsEntry)
    {
        string exportName = exportIsEntry ? "native.test.entry" : "native.test.mix";
        var result = AmigaM68kCompiler.Compile(new() {
            AssemblyPath = typeof(NativeExportFixtures).Assembly.Location,
            EntryPoint = typeof(NativeExportFixtures).FullName + "::" + (exportIsEntry ? "EntryMix" : "Empty"),
            ManagedAssemblyPaths = [typeof(APTR).Assembly.Location],
            IncludedExportNames = [exportName],
            RuntimeProfile = profile, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, OutputFormat = M68kOutputFormat.Hunk,
            Hunk = new() { IncludeSymbols = false }
        });
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint seed in new uint[] { 0, 1, 0x80000000, 0xFFFFFFFF })
        foreach (uint stack in new uint[] { 0x80000, 0x80002 })
        {
            var bus = new TestBus();
            var code = ResidentCodeSizeExecutionTests.LoadImage(result.Image, 0x10000);
            code.CopyTo(bus.Memory, 0x10000); bus.WriteLong(stack, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + result.Symbols.Single(s => s.Name == exportName).Address, stack);
            cpu.State.StatusRegister = 0x2700;
            for (int i = 0; i < 8; i++) cpu.State.D[i] = unchecked(seed + (uint)(i * 17));
            for (int i = 0; i < 7; i++) cpu.State.A[i] = unchecked(seed ^ (uint)(0x1234 + i * 71));
            var d = cpu.State.D.ToArray(); var a = cpu.State.A.ToArray();
            uint[] inputs = [a[0], a[1], d[1], d[0], d[2], a[6]];
            for (int i = 0; i < inputs.Length; i++) bus.WriteLong((uint)(0x3000 + 4 * i), inputs[i]);
            uint expected = NativeExportFixtures.Mix(a[0], a[1], d[1], d[0], d[2], a[6]);
            for (int i = 0; i < 1000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            Assert.Equal(d.Skip(2), cpu.State.D.Skip(2)); Assert.Equal(a.Skip(2).Take(5), cpu.State.A.Skip(2).Take(5));
            Assert.Equal(code, bus.Memory.AsSpan(0x10000, code.Length).ToArray());
        }
    }
}

public static class NativeExportFixtures
{
    [M68kExport("native.test.resident-segment", HunkResidentSegment = true)]
    public static uint ResidentSegment([M68kRegister(M68kRegister.D0)] uint input) => input + 17;

    public static uint ResidentLink() => DosHunkSegmentHeaderCodec.FromDataAddress(
        APTR.ExportAddress("native.test.resident-segment")).Raw;

    [M68kExport("native.test.banked-vectors", LibraryVectorCount = 63,
        LibraryVectorMask = (1u << 1) | (1u << 31), LibraryVectorHighMask = 1u | (1u << 31),
        LibraryVectorDivideTrapMask = (1UL << 31) | (1UL << 32))]
    [return: M68kRegister(M68kRegister.D0)]
    public static unsafe uint BankedDispatch([M68kRegister(M68kRegister.D0)] uint slot,
        [M68kRegister(M68kRegister.A0)] APTR registers) => ((LibraryRegisterFrame*)registers.Raw)->D0 + slot;

    [M68kExport("native.test.vectors", LibraryVectorCount = 31, LibraryVectorMask = (1u << 1) | (1u << 31))]
    [return: M68kRegister(M68kRegister.D0)]
    public static unsafe uint Dispatch([M68kRegister(M68kRegister.D0)] uint slot,
        [M68kRegister(M68kRegister.A0)] APTR registers)
    {
        var frame = (LibraryRegisterFrame*)registers.Raw;
        frame->D1 = frame->A0.Raw;
        return frame->D0 + frame->A6.Raw + slot;
    }

    [M68kExport("native.test.exec-base", PreserveScratchRegisters = true)]
    [return: M68kRegister(M68kRegister.D0)]
    public static APTR AddTaskAddress([M68kRegister(M68kRegister.A6)] APTR callerBase,
        [M68kRegister(M68kRegister.A1)] APTR address) => APTR.FromPointer(callerBase.Raw + address.Raw +
            global::Amiga.Exec.FindTask(CString.FromPointer(0)).Raw);

    [M68kExport("native.test.counter", PreserveScratchRegisters = true)]
    [return: M68kRegister(M68kRegister.D0)]
    public static APTR UpdateCounter([M68kRegister(M68kRegister.A1)] APTR address,
        [M68kRegister(M68kRegister.D0)] uint increment) => APTR.FromPointer(
        (increment != 0 ? APTR.IncrementLongIsZero(address, 2) : APTR.DecrementLongIsNegative(address, 2)) ? 0x1234u : 0u);

    public static uint ReadFromManagedCaller() => ReadByte(0x3000u);
    [M68kExport("native.test.byte")]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static uint ReadByte([M68kRegister(M68kRegister.A0)] APTR address) => APTR.ReadUInt8(address, 25);
    [M68kExport("native.test.address")]
    [return: M68kRegister(M68kRegister.A0)]
    public static APTR Identity([M68kRegister(M68kRegister.A0)] APTR address) => address;
    [M68kExport("native.test.store")]
    public static void Store([M68kRegister(M68kRegister.A0)] APTR address,
        [M68kRegister(M68kRegister.D0)] uint value) => APTR.WriteUInt8(address, 25, (byte)value);
    public static void Empty() { }
    [M68kExport("native.test.entry")]
    [return: M68kRegister(M68kRegister.D0)]
    public static uint EntryMix() => Mix(APTR.ReadUInt32(0x3000u, 0), APTR.ReadUInt32(0x3000u, 4),
        APTR.ReadUInt32(0x3000u, 8), APTR.ReadUInt32(0x3000u, 12), APTR.ReadUInt32(0x3000u, 16), APTR.ReadUInt32(0x3000u, 20));
    [M68kExport("native.test.mix")]
    [return: M68kRegister(M68kRegister.D0)]
    public static uint Mix(
        [M68kRegister(M68kRegister.A0)] uint p0,
        [M68kRegister(M68kRegister.A1)] uint p1,
        [M68kRegister(M68kRegister.D1)] uint p2,
        [M68kRegister(M68kRegister.D0)] uint p3,
        [M68kRegister(M68kRegister.D2)] uint p4,
        [M68kRegister(M68kRegister.A6)] uint p5)
        => unchecked(p0 + p1 * 3 + p2 * 5 + p3 * 7 + p4 * 11 + p5 * 13);
}
