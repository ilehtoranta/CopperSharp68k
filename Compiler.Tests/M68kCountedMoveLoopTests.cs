using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kCountedMoveLoopTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(127, true)]
    [InlineData(128, false)]
    [InlineData(129, true)]
    [InlineData(65535, false)]
    [InlineData(65536, true)]
    public void CountedMovesPreserveTripCountAndLiveIndex(int count, bool relaxed)
    {
        var original = Build(count, optimize: false, relaxed: relaxed);
        var optimized = Build(count, optimize: true, relaxed: relaxed);
        Assert.Contains("dbra", optimized.Text);
        Assert.True(optimized.Code.Length <= original.Code.Length);
        var before = Execute(original.Code);
        var after = Execute(optimized.Code);
        Assert.Equal((uint)count, before.Counter);
        Assert.Equal(before.Counter, after.Counter);
        Assert.Equal(0x20000u + (uint)count, after.Destination);
        Assert.Equal(before.Destination, after.Destination);
        Assert.Equal(before.Bytes, after.Bytes);
        Assert.True(after.Cycles < before.Cycles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnobservedIndexNeedsNoRestoration(bool relaxed)
    {
        var optimized = Build(64, true, "dead", relaxed);
        Assert.Contains("dbra", optimized.Text);
        Assert.DoesNotContain("#64,d2", optimized.Text);
        Assert.Equal(0x20040u, Execute(optimized.Code).Destination);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(65537, "")]
    [InlineData(-1, "")]
    [InlineData(64, "read")]
    [InlineData(64, "write")]
    [InlineData(64, "flags")]
    [InlineData(64, "entry")]
    [InlineData(64, "header")]
    [InlineData(64, "address")]
    [InlineData(64, "effects")]
    [InlineData(64, "cpu")]
    [InlineData(64, "stride")]
    [InlineData(64, "stack")]
    [InlineData(64, "condition")]
    [InlineData(64, "add-counter")]
    [InlineData(64, "shift-counter")]
    [InlineData(64, "extend")]
    [InlineData(64, "indexed")]
    public void IneligibleLoopsRetainTheirControlFlow(int count, string guard)
        => Assert.DoesNotContain("dbra", Build(count, true, guard).Text);

    private static (byte[] Code, string Text) Build(int count, bool optimize, string guard = "", bool relaxed = false)
    {
        var a = new M68kAssembler();
        if (guard == "header") a.EmitBranch(M68kCondition.Equal, "test");
        a.Mark("start");
        a.EmitWord(0x7400); // MOVEQ #0,D2
        a.Mark("test");
        a.EmitWord(0x0C82); a.EmitLong(unchecked((uint)count));
        a.EmitBranch(guard == "condition" ? M68kCondition.GreaterThan :
            relaxed ? M68kCondition.CarryClear : M68kCondition.GreaterOrEqual, "exit");
        a.Mark(guard == "entry" ? "independent" : "method:fixture:BB0002");
        if (guard == "effects")
            a.SetInstructionEffects(a.Offset, new(8, 0, 1, 1, M68kConditionCodeSet.None,
                M68kConditionCodeSet.All, M68kMemorySet.None, M68kMemorySet.Indirect, 0, false, false));
        a.EmitWord(guard switch
        {
            "read" => 0x10C2,  // MOVE.B D2,(A0)+
            "write" => 0x1418, // MOVE.B (A0)+,D2
            "stack" => 0x1EC3, // MOVE.B D3,(A7)+
            "add-counter" => 0xD682, // ADD.L D2,D3
            "shift-counter" => 0xE38A, // LSL.L #1,D2
            "extend" => 0xD781, // ADDX.L D1,D3
            "indexed" => 0x2630, // MOVE.L (A0,D2.L),D3
            _ => 0x10C3        // MOVE.B D3,(A0)+
        });
        if (guard == "indexed") a.EmitWord(0x2800);
        a.EmitWord(guard == "stride" ? (ushort)0x5482 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        if (guard == "dead") a.EmitWord(0x7400);
        if (guard == "flags")
            a.SetInstructionEffects(a.Offset, new(255, 0, 255, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (guard == "address") { a.MarkDataStart(); a.EmitAddress("start", addend: 2); }
        if (relaxed) a.RelaxBranches();
        var cpu = guard == "cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000;
        if (optimize) a.OptimizeForCpu(cpu);
        var result = a.Link(0x10000, new Dictionary<string, uint>());
        return (result.Bytes, a.RenderAssembly(cpu));
    }

    private static (uint Counter, uint Destination, byte[] Bytes, long Cycles) Execute(byte[] code)
    {
        var bus = new TestBus(0x81000);
        code.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.A[0] = 0x20000;
        cpu.State.D[2] = 0xDEADBEEF;
        cpu.State.D[3] = 0x97;
        for (int i = 0; i < 400000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        return (cpu.State.D[2], cpu.State.A[0], bus.Memory.AsSpan(0x20000, 65537).ToArray(), cpu.State.Cycles);
    }
}
