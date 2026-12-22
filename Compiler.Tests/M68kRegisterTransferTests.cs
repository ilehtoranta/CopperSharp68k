using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kRegisterTransferTests
{
    [Theory]
    [InlineData(0x2441, 0x3440)] // MOVEA
    [InlineData(0xD5C1, 0xD4C0)] // ADDA
    [InlineData(0x95C1, 0x94C0)] // SUBA
    public void AddressWordOperandsSignExtendAndRetainTheMemoryUpdate(int use, int word)
    {
        foreach (int source in new[] { 1, 3, 0x10, 0x18, 0x28 })
        {
            ushort[] ops = source switch
            {
                1 => [0x48C1, (ushort)use],
                0x28 => [0x3228, 0xFFFE, 0x48C1, (ushort)use],
                _ => [(ushort)(0x3200 | source), 0x48C1, (ushort)use]
            };
            byte[] original = Build(ops, false), optimized = Build(ops, true);
            Assert.Equal(word | source, optimized[0] << 8 | optimized[1]);
            Assert.Equal(source == 0x28 ? 6 : 4, optimized.Length);
            foreach (uint value in new uint[] { 0, 0x7fff, 0x8000, 0xffff, 0xdead1234 })
            {
                var before = Execute(original, value);
                var after = Execute(optimized, value);
                Assert.Equal(before.Address, after.Address);
                Assert.Equal(before.Pointer, after.Pointer);
                Assert.Equal(before.Flags & 16, after.Flags & 16);
                Assert.True(after.Cycles < before.Cycles);
            }
        }
    }

    [Theory]
    [InlineData(0xB781, 0)]      // EOR.L D3,D1
    [InlineData(0xD283, 0)]      // ADD.L D3,D1
    [InlineData(0x8283, 0)]      // OR.L D3,D1
    [InlineData(0xC283, 0)]      // AND.L D3,D1
    [InlineData(0xB781, 0x5E81)] // ADDQ.L #7,D1
    [InlineData(0xD283, 0x5181)] // SUBQ.L #8,D1
    public void CommutedUpdateRetainsResultAndLiveFlags(int operation, int quick)
    {
        ushort[] ops = quick == 0 ? [(ushort)operation, 0x2601] : [(ushort)operation, (ushort)quick, 0x2601];
        var live = M68kConditionCodeSet.Extend | M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
        if (quick == 0 && operation != 0xD283) live = M68kConditionCodeSet.All;
        var original = Build(ops, false, live);
        var optimized = Build(ops, true, live);
        Assert.Equal(original.Length - 2, optimized.Length);
        foreach (uint value in new uint[] { 0, 1, 7, 0x7fffffff, 0x80000000, 0xffffffff })
        {
            var before = Execute(original, value);
            var after = Execute(optimized, value);
            Assert.Equal(before.Result, after.Result);
            // Hardware CCR bit positions differ from M68kConditionCodeSet.
            int mask = live == M68kConditionCodeSet.All ? 31 : 28;
            Assert.Equal(before.Flags & mask, after.Flags & mask);
            Assert.True(after.Cycles < before.Cycles);
        }
    }

    [Fact]
    public void TransfersRespectLiveTemporariesFlagsEntriesAndExplicitEffects()
    {
        ushort[] address = [0x48C1, 0xD5C1];
        ushort[] copy = [0xB781, 0x5E81, 0x2601];
        foreach (var ops in new[] { address, copy })
        {
            var original = Build(ops, false);
            Assert.Equal(original, Build(ops, true, M68kConditionCodeSet.Carry));
            Assert.Equal(original, Build(ops, true, M68kConditionCodeSet.Overflow));
            Assert.Equal(original, Build(ops, true, guard: "live"));
            Assert.Equal(original, Build(ops, true, guard: "entry"));
            Assert.Equal(original, Build(ops, true, guard: "effects"));
            Assert.Equal(Build(ops, true), Build(ops, true, guard: "cpu"));
        }
        Assert.Equal(Build(address, false), Build(address, true, M68kConditionCodeSet.Zero));
        ushort[] alias = [0x321A, 0x48C1, 0xD5C1]; // (A2)+ and destination A2
        Assert.Equal(0x32, Build(alias, true)[0]);
    }

    [Fact]
    public void PointerAdvanceCannotCrossAnEntryOrAnAddressUse()
    {
        ushort[] ops = [0x2210, 0xB383, 0x5888]; // MOVE.L (A0),D1 / EOR.L D1,D3 / ADDQ.L #4,A0
        var original = Build(ops, false);
        var optimized = Build(ops, true);
        Assert.Equal(0x18, optimized[1]);
        Assert.Equal(original.Length - 2, optimized.Length);
        Assert.Equal(original, Build(ops, true, guard: "entry"));
        Assert.Equal(original, Build(ops, true, guard: "effects"));
        ops[1] = 0x2608; // MOVE.L A0,D3
        Assert.Equal(0x10, Build(ops, true, guard: "live")[1]);
    }

    private static byte[] Build(ushort[] ops, bool optimize,
        M68kConditionCodeSet live = M68kConditionCodeSet.Extend, string guard = "")
    {
        var a = new M68kAssembler();
        foreach (ushort op in ops)
        {
            if (a.Offset == 2 && guard == "entry") a.Mark("otherEntry");
            if (a.Offset == 2 && guard == "effects")
                a.SetInstructionEffects(a.Offset, new(255, 0, 255, 0, M68kConditionCodeSet.All,
                    M68kConditionCodeSet.None, M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
            a.EmitWord(op);
        }
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live" ? 255 : 253), 0, 255, 128,
            live, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (optimize) a.OptimizeForCpu(guard == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    private static (uint Result, uint Address, uint Pointer, ushort Flags, long Cycles) Execute(byte[] code, uint value)
    {
        var bus = new TestBus(0x81000);
        code.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        bus.WriteLong(0x2000, (value << 16) | (~value & 0xffff));
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.A[0] = 0x2002;
        cpu.State.A[2] = 0x12345678;
        cpu.State.D[1] = value;
        cpu.State.D[3] = value ^ 0x80000001;
        cpu.State.StatusRegister = 0x2710;
        for (int i = 0; i < 10 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        return (cpu.State.D[3], cpu.State.A[2], cpu.State.A[0], cpu.State.StatusRegister, cpu.State.Cycles);
    }
}
