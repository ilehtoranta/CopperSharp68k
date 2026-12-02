using Copper68k;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class IntegerExportResultTests
{
    [Theory]
    [InlineData("native.clear.high.bit", 0x80)]
    [InlineData("native.toggle.high.bit", 0x40)]
    public void HighBitOperationsUseTheIncomingNativeRegister(string name, byte opcode)
    {
        var result = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(IntegerExportFixture).Assembly.Location,
            EntryPoint = typeof(IntegerExportFixture).FullName + "::Entry",
            IncludedExportNames = [name],
            Cpu = M68kCpuTarget.M68000,
            ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None,
            OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding,
            PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint,
            CodeSizeOptimizations = new() { NarrowOperations = true, RemoveRedundantTransport = true },
        });
        var offset = Assert.Single(result.Symbols, x => x.Name == name).Address;
        // BCLR/BCHG #31,D0 and RTS. Arguments and result stay in D0.
        Assert.Equal(new byte[] { 0x08, opcode, 0x00, 0x1f, 0x4e, 0x75 },
            result.Code.AsSpan((int)offset, 6).ToArray());
    }

    [Theory]
    [InlineData(M68kPeepholeOptimizationMode.Disabled)]
    [InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
    public void ExportsTestIntegerResultAfterRestoringRegisters(M68kPeepholeOptimizationMode optimization)
    {
        const uint load = 0x10000, stack = 0x80000, stop = 0x1000;
        var result = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(IntegerExportFixture).Assembly.Location,
            EntryPoint = typeof(IntegerExportFixture).FullName + "::Entry",
            IncludedExportNames = ["flags.direct", "flags.adapter", "flags.packed.direct", "flags.packed.adapter"],
            Cpu = M68kCpuTarget.M68000,
            ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None,
            OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding,
            PeepholeOptimization = optimization,
        });
        var bus = new TestBus();
        result.Code.CopyTo(bus.Memory.AsSpan((int)load));
        foreach (var relocation in result.Relocations)
        {
            uint address = load + (uint)relocation.Offset;
            bus.WriteLong(address, bus.ReadLong(address) + load);
        }

        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        foreach (var (export, register) in new[] { ("flags.direct", 0), ("flags.adapter", 3) })
        {
            var entry = load + Assert.Single(result.Symbols, symbol => symbol.Name == export).Address;
            foreach (var (left, right, expected) in new[] { (1, 1, 0), (1, 3, -1), (-1, -2, 1) })
            {
                cpu.BeginSubroutine(entry, stack, stop);
                cpu.State.D[0] = unchecked((uint)left);
                cpu.State.D[1] = unchecked((uint)right);
                cpu.State.D[2] = 0x80000000;
                cpu.State.StatusRegister = 0x201f;
                for (int step = 0; step < 1000 && cpu.State.ProgramCounter != stop; step++)
                    cpu.ExecuteInstruction();
                Assert.Equal(stop, cpu.State.ProgramCounter);
                Assert.Equal(0x80000000u, cpu.State.D[2]);
                Assert.Equal(unchecked((uint)expected), cpu.State.D[register]);
                Assert.Equal(expected == 0 ? 4 : expected < 0 ? 8 : 0, cpu.State.StatusRegister & 15);
            }
        }

        foreach (var export in new[] { "flags.packed.direct", "flags.packed.adapter" })
        {
            var entry = load + Assert.Single(result.Symbols, symbol => symbol.Name == export).Address;
            cpu.BeginSubroutine(entry, stack, stop);
            cpu.State.D[0] = 0x456789ab;
            cpu.State.D[1] = 0x12345678;
            cpu.State.StatusRegister = 0x2000;
            for (int step = 0; step < 1000 && cpu.State.ProgramCounter != stop; step++)
                cpu.ExecuteInstruction();
            Assert.Equal(stop, cpu.State.ProgramCounter);
            Assert.Equal(0x456789aau, cpu.State.D[0]);
            Assert.Equal(0x17, cpu.State.StatusRegister & 31);
            if (export == "flags.packed.adapter") Assert.Equal(0x12345678u, cpu.State.D[1]);
        }
    }
}

public static class IntegerExportFixture
{
    public static int Entry() => 0;

    [M68kExport("native.clear.high.bit")]
    public static uint ClearHighBit([M68kRegister(M68kRegister.D0)] uint input) => input & 0x7fffffffu;

    [M68kExport("native.toggle.high.bit")]
    public static uint ToggleHighBit([M68kRegister(M68kRegister.D0)] uint input) => input ^ 0x80000000u;

    [M68kExport("flags.direct", TestIntegerResult = true)]
    public static int Direct([M68kRegister(M68kRegister.D0)] int left, [M68kRegister(M68kRegister.D1)] int right) =>
        left < right ? -1 : left == right ? 0 : 1;

    [M68kExport("flags.adapter", PreserveScratchRegisters = true, TestIntegerResult = true)]
    [return: M68kRegister(M68kRegister.D3)]
    public static int Adapter([M68kRegister(M68kRegister.D0)] int left, [M68kRegister(M68kRegister.D1)] int right) =>
        Direct(left, right);

    [M68kExport("flags.packed.direct", PackedConditionCodes = true)]
    public static long PackedDirect([M68kRegister(M68kRegister.D0)] uint input) =>
        M68kRuntime.CombineInt64(input - 1, 0x17);

    [M68kExport("flags.packed.adapter", PackedConditionCodes = true, PreserveScratchRegisters = true)]
    public static long PackedAdapter([M68kRegister(M68kRegister.D0)] uint input) =>
        PackedDirect(input);
}
