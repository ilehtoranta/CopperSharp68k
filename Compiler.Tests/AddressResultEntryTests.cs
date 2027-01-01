using Amiga;
using Copper68k;
using CopperSharp.Targets.Amiga;
using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public sealed class AddressResultEntryTests
{
    private static M68kCompilationRequest Request(string entry, bool rom) => new()
    {
        AssemblyPath = typeof(AddressResultFixtures).Assembly.Location,
        EntryPoint = typeof(AddressResultFixtures).FullName + "::" + entry,
        Cpu = M68kCpuTarget.M68000,
        OutputFormat = rom ? M68kOutputFormat.KickstartRom : M68kOutputFormat.Hunk,
        RuntimeProfile = rom ? M68kRuntimeProfile.Rom : M68kRuntimeProfile.Freestanding,
        ExceptionMode = M68kExceptionMode.Yolo,
        IncludedExportNames = [],
        MemoryManagement = M68kMemoryManagement.None,
        Hunk = new() { IncludeSymbols = false },
        CodeSizeOptimizations = new() { SizeFirstCosts = true, OptimizeRomRegisterTransfers = true }
    };

    [Theory]
    [InlineData(true, M68kCpuModel.M68000)]
    [InlineData(false, M68kCpuModel.M68000)]
    [InlineData(true, M68kCpuModel.M68020)]
    [InlineData(false, M68kCpuModel.M68020)]
    public void FunctionPointerPublishesBothLanesAndIntegerFlags(bool rom, M68kCpuModel model)
    {
        var result = AmigaM68kCompiler.Compile(Request(nameof(AddressResultFixtures.GetAddress), rom));
        var bus = new TestBus();
        if (rom) result.Image.CopyTo(bus.Memory, 0xF80000);
        else ResidentCodeSizeExecutionTests.LoadImage(result.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset((rom ? 0u : 0x10000u) + result.EntryPoint, 0x80000);
        RunToReturn();
        uint entry = cpu.State.D[0];
        foreach (uint value in new uint[] { 0, 1, 0x80000000, uint.MaxValue })
        foreach (uint address in new uint[] { 0, 0xABCDE0 })
        {
            cpu.Reset(entry, 0x80000);
            cpu.State.StatusRegister = 0x270f;
            cpu.State.D[0] = value;
            cpu.State.A[1] = address;
            for (int i = 2; i < 8; i++) cpu.State.D[i] = 0xD0000000 + (uint)i;
            for (int i = 2; i < 7; i++) cpu.State.A[i] = 0xA0000000 + (uint)i;
            RunToReturn();
            Assert.Equal(value, cpu.State.D[0]);
            Assert.Equal(address, cpu.State.A[6]);
            Assert.Equal(value == 0 ? 4 : (int)value < 0 ? 8 : 0, cpu.State.StatusRegister & 15);
            for (int i = 2; i < 8; i++) Assert.Equal(0xD0000000 + (uint)i, cpu.State.D[i]);
            for (int i = 2; i < 6; i++) Assert.Equal(0xA0000000 + (uint)i, cpu.State.A[i]);
        }

        void RunToReturn()
        {
            bus.WriteLong(0x80000, 0x1000);
            for (int i = 0; i < 256 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
        }
    }

    [Theory]
    [InlineData(nameof(AddressResultFixtures.BadCall), "cannot be called")]
    [InlineData(nameof(AddressResultFixtures.InvalidRoot), "function pointers")]
    [InlineData(nameof(AddressResultFixtures.ReturnInt), "UInt64")]
    [InlineData(nameof(AddressResultFixtures.DataRegister), "A0-A6")]
    public void RejectsUnsupportedContracts(string method, string reason)
    {
        var error = Assert.Throws<M68kCompilationException>(() => AmigaM68kCompiler.Compile(Request(method, true)));
        Assert.Contains(reason, error.Message);
    }
}

public static unsafe class AddressResultFixtures
{
    public static uint GetAddress() => unchecked((uint)(nuint)(delegate*<uint, APTR, ulong>)&Entry);

    [M68kAddressResultEntry(M68kRegister.A6)]
    public static ulong Entry([M68kRegister(M68kRegister.D0)] uint value, [M68kRegister(M68kRegister.A1)] APTR address)
        => Combine(value, address);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Combine(uint value, APTR address) =>
        unchecked((ulong)M68kRuntime.CombineInt64(value, address.Raw));

    public static uint BadCall() => (uint)Entry(3, APTR.Null);

    [M68kAddressResultEntry(M68kRegister.A2)]
    public static ulong InvalidRoot() => 0;

    [M68kAddressResultEntry(M68kRegister.A2)]
    public static uint ReturnInt([M68kRegister(M68kRegister.D0)] uint value) => value;

    [M68kAddressResultEntry(M68kRegister.D1)]
    public static ulong DataRegister([M68kRegister(M68kRegister.D0)] uint value) => value;
}
