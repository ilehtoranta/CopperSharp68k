using Copper68k;
using CopperSharp.Compiler.Backend;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kFrameLoadReuseTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0x242F, 0x242F, false)] // D2 to D2, flags dead
    [InlineData(0x242F, 0x242F, true)]  // D2 to D2, flags live
    [InlineData(0x242F, 0x282F, true)]  // D2 to D4
    [InlineData(0x242F, 0x246F, true)]  // D2 to A2
    [InlineData(0x246F, 0x282F, true)]  // A2 to D4
    [InlineData(0x246F, 0x246F, true)]  // A2 to A2
    public void ReusesLongwordWithoutChangingRegisterOrFlagResults(int first, int last, bool flags)
    {
        var original = Build(first, last, flags, false);
        var optimized = Build(first, last, flags, true);
        Assert.True(optimized.Length < original.Length);
        foreach (var value in new uint[] { 0, 0x80000000, 0x12345678, uint.MaxValue })
        foreach (ushort ccr in new ushort[] { 0, 0x1F })
        {
            var before = Execute(original, value, ccr);
            var after = Execute(optimized, value, ccr);
            Assert.Equal(before.Registers, after.Registers);
            Assert.Equal(before.Status, after.Status);
            Assert.True(after.Cycles < before.Cycles);
            if (value == 0 && ccr == 0)
                output.WriteLine($"Frame load {original.Length}/{optimized.Length} bytes, {before.Cycles}/{after.Cycles} cycles");
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("alias")]
    [InlineData("stack")]
    [InlineData("entry")]
    [InlineData("slot")]
    [InlineData("effects")]
    [InlineData("guest")]
    [InlineData("call")]
    [InlineData("narrow")]
    public void KeepsIndependentOrInvalidatedReads(string guard)
    {
        var first = guard == "guest" ? 0x2428 : 0x242F;
        var last = guard switch { "guest" => 0x2828, "narrow" => 0x382F, _ => 0x282F };
        Assert.Equal(Build(first, last, true, false, guard), Build(first, last, true, true, guard));
    }

    [Fact]
    public void LaterCpuAlsoReusesFrameLoads() =>
        Assert.Equal(Build(0x242F, 0x282F, true, true), Build(0x242F, 0x282F, true, true, "cpu"));

    private static byte[] Build(int first, int last, bool flags, bool optimize, string guard = "")
    {
        var a = new M68kAssembler();
        if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "reload");
        a.EmitWord((ushort)first); a.EmitWord(12);
        a.EmitWord(guard switch
        {
            "partial" => 0x1403, // MOVE.B D3,D2
            "alias" => 0x2083,   // MOVE.L D3,(A0)
            "stack" => 0x588F,   // ADDQ.L #4,A7
            "call" => 0x4E90,    // JSR (A0)
            _ => 0x5283          // ADDQ.L #1,D3
        });
        a.Mark(guard == "entry" ? "reload" : "method:reload:IL_0006");
        if (guard == "effects")
            a.SetInstructionEffects(a.Offset, new(0, 16, 128, 0, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.Stack, M68kMemorySet.None, 0, true, false));
        a.EmitWord((ushort)last); a.EmitWord(guard == "slot" ? (ushort)16 : (ushort)12);
        if (!flags) a.EmitWord(0xD083); // ADD.L D3,D0 replaces all flags.
        a.SetInstructionEffects(a.Offset, new(255, 0, 255, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (optimize) a.OptimizeForCpu(guard == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    private static (uint[] Registers, ushort Status, long Cycles) Execute(byte[] code, uint value, ushort ccr)
    {
        var bus = new TestBus(0x81000);
        code.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        bus.WriteLong(0x8000C, value);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.StatusRegister = (ushort)(0x2700 | ccr);
        cpu.State.D[3] = 0x7FFFFFFF;
        for (int i = 0; i < 10 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        return (cpu.State.D.ToArray().Concat(cpu.State.A.ToArray()).ToArray(), cpu.State.StatusRegister, cpu.State.Cycles);
    }
}
