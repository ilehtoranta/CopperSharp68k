using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kCountedMoveLoopTests
{
    [Theory]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(4, "")]
    [InlineData(4, "pointer")]
    [InlineData(4, "scratch")]
    [InlineData(4, "displacement")]
    [InlineData(4, "wrong-stride")]
    [InlineData(4, "base-use")]
    public void ScaledIndexNeedsMatchingStrideAndDeadScratch(int width, string guard)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400);
        a.Mark("test");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        if (width > 1)
        {
            a.EmitWord(0x2802); // MOVE.L D2,D4
            a.EmitWord(width == 2 || guard == "wrong-stride" ? (ushort)0xE38C : (ushort)0xE58C);
        }
        a.EmitWord(width switch { 1 => 0x1630, 2 => 0x3630, _ => 0x2630 });
        a.EmitWord(width == 1 ? (ushort)0x2800 : guard == "displacement" ? (ushort)0x4804 : (ushort)0x4800);
        if (guard == "base-use") a.EmitWord(0x2A08); // MOVE.L A0,D5
        a.EmitWord(0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "scratch" ? 24 : guard == "base-use" ? 40 : 8), 0,
            (ushort)(guard == "pointer" ? 129 : 128), 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForM68000();
        var text = a.RenderAssembly(M68kCpuTarget.M68000);
        Assert.Equal(guard == "", text.Contains("(a0)+"));
        Assert.Equal(guard == "", text.Contains("dbra"));
    }

    [Theory]
    [InlineData(7, 8)]
    [InlineData(7, 64)]
    [InlineData(127, 128)]
    [InlineData(127, 65663)]
    [InlineData(32768, 98304)]
    [InlineData(int.MaxValue - 1, int.MaxValue)]
    public void NonzeroStartRestoresUpperBound(int start, int end)
    {
        var result = Build(end, true, start: start);
        Assert.Equal(end - start > 4, result.Text.Contains("dbra"));
        var state = Execute(result.Code);
        Assert.Equal((uint)end, state.Counter);
        Assert.Equal(0x20000u + (uint)(end - start), state.Destination);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(0x8000)]
    [InlineData(0xffff)]
    public void RuntimeWordLimitSkipsZeroAndPreservesBodyOperand(int trips)
    {
        var original = Build(0, false, "variable");
        var optimized = Build(0, true, "variable");
        Assert.Contains("dbra", optimized.Text);
        Assert.Contains("bcs", optimized.Text);
        Assert.True(optimized.Code.Length <= original.Code.Length);
        var state = Execute(optimized.Code, (uint)trips | 0xabcd0000);
        Assert.Equal(0x20000u + (uint)trips, state.Destination);
        Assert.Equal(Execute(original.Code, (uint)trips | 0xabcd0000).Bytes, state.Bytes);
    }

    [Theory]
    [InlineData("unbounded")]
    [InlineData("bound-entry")]
    [InlineData("changed-bound")]
    [InlineData("live-index")]
    [InlineData("incoming-flags")]
    [InlineData("external-entry")]
    public void ExtendedLoopsRequireCompleteProof(string guard)
        => Assert.DoesNotContain("dbra", Build(6, true, guard).Text);

    [Theory]
    [InlineData("nested", 0x97u, 12)]
    [InlineData("conditional", 0x97u, 6)]
    [InlineData("conditional", 0u, 0)]
    public void InternalBranchesPreserveTripCount(string guard, uint value, int writes)
    {
        var optimized = Build(6, true, guard);
        Assert.Contains("dbra\td2", optimized.Text);
        Assert.Equal(0x20000u + (uint)writes, Execute(optimized.Code, value).Destination);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(127, true)]
    [InlineData(128, false)]
    [InlineData(129, true)]
    [InlineData(130, true)]
    [InlineData(255, true)]
    [InlineData(256, false)]
    [InlineData(258, true)]
    [InlineData(65535, false)]
    [InlineData(65536, true)]
    public void CountedMovesPreserveTripCountAndLiveIndex(int count, bool relaxed)
    {
        var original = Build(count, optimize: false, relaxed: relaxed);
        var optimized = Build(count, optimize: true, relaxed: relaxed);
        Assert.Equal(count > 4, optimized.Text.Contains("dbra"));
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
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(5, 1)]
    [InlineData(129, 1)]
    [InlineData(130, 2)]
    [InlineData(255, 1)]
    [InlineData(256, 2)]
    [InlineData(258, 1)]
    public void UnrollingFitsTheOriginalCountdown(int count, int moves)
    {
        var a = new M68kAssembler();
        if (count <= 128) a.EmitWord((ushort)(0x7400 | (count - 1)));
        else { a.EmitWord(0x343C); a.EmitWord((ushort)(count - 1)); }
        a.Mark("body");
        a.EmitWord(0x10C3);
        a.EmitDbra(2, "body");
        a.EmitWord(0x7400);
        a.EmitWord(0x4E75);
        byte[] before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        a.OptimizeForM68000();
        byte[] after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.True(after.Length <= before.Length);
        Assert.Equal(moves, M68kInstructionDataflow.Analyze(a).Instructions.Count(i => i.Opcode == 0x10C3));
        var original = Execute(before);
        var optimized = Execute(after);
        Assert.Equal(original.Destination, optimized.Destination);
        Assert.Equal(original.Bytes, optimized.Bytes);
        if (moves > 1) Assert.True(optimized.Cycles < original.Cycles);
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
    [InlineData(64, "stride")]
    [InlineData(64, "stack")]
    [InlineData(64, "condition")]
    [InlineData(64, "add-counter")]
    [InlineData(64, "shift-counter")]
    [InlineData(64, "extend")]
    [InlineData(64, "indexed")]
    public void IneligibleLoopsRetainTheirControlFlow(int count, string guard)
        => Assert.DoesNotContain("dbra", Build(count, true, guard).Text);

    [Theory]
    [InlineData(M68kCpuTarget.M68020)]
    [InlineData(M68kCpuTarget.M68040)]
    [InlineData(M68kCpuTarget.M68060)]
    public void LaterTargetsUseCountedMoves(M68kCpuTarget cpu)
        => Assert.Contains("dbra", Build(64, true, cpu: cpu).Text);

    private static (byte[] Code, string Text) Build(int count, bool optimize, string guard = "", bool relaxed = false,
        int start = 0, M68kCpuTarget cpu = M68kCpuTarget.M68000)
    {
        var a = new M68kAssembler();
        bool variable = guard is "variable" or "unbounded" or "changed-bound" or "live-index" or "bound-entry";
        const string latch = "method:fixture:BB0004";
        if (guard == "external-entry") a.EmitBranch(M68kCondition.Equal, latch);
        if (guard == "header") a.EmitBranch(M68kCondition.Equal, "test");
        a.Mark("start");
        if (variable && guard != "unbounded") { a.EmitWord(0x0283); a.EmitLong(0xffff); }
        if (guard == "bound-entry") a.Mark("unmasked");
        if (start <= 127) a.EmitWord((ushort)(0x7400 | start));
        else { a.EmitWord(0x243C); a.EmitLong((uint)start); }
        a.Mark("test");
        if (variable) a.EmitWord(0xB483); // CMP.L D3,D2
        else { a.EmitWord(0x0C82); a.EmitLong(unchecked((uint)count)); }
        a.EmitBranch(guard == "condition" ? M68kCondition.GreaterThan :
            relaxed ? M68kCondition.CarryClear : M68kCondition.GreaterOrEqual, "exit");
        a.Mark(guard == "entry" ? "independent" : "method:fixture:BB0002");
        if (guard == "nested")
        {
            a.EmitWord(0x7801);
            a.Mark("method:fixture:BB0003");
        }
        if (guard == "conditional") a.EmitWord(0x2803); // MOVE.L D3,D4 sets Z
        if (guard is "conditional" or "incoming-flags") a.EmitBranch(M68kCondition.Equal, latch);
        if (guard == "changed-bound") a.EmitWord(0x5383);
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
        if (guard == "nested") a.EmitDbra(4, "method:fixture:BB0003");
        if (guard is "conditional" or "incoming-flags" or "external-entry") a.Mark(latch);
        a.EmitWord(guard == "stride" ? (ushort)0x5482 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        if (guard == "dead" || variable && guard != "live-index") a.EmitWord(0x7400);
        if (guard == "flags")
            a.SetInstructionEffects(a.Offset, new(255, 0, 255, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (guard == "address") { a.MarkDataStart(); a.EmitAddress("start", addend: 2); }
        if (relaxed) a.RelaxBranches();
        if (optimize) a.OptimizeForCpu(cpu);
        var result = a.Link(0x10000, new Dictionary<string, uint>());
        return (result.Bytes, a.RenderAssembly(cpu));
    }

    private static (uint Counter, uint Destination, byte[] Bytes, long Cycles) Execute(byte[] code, uint value = 0x97)
    {
        var bus = new TestBus(0x81000);
        code.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000, 0x80000);
        cpu.State.A[0] = 0x20000;
        cpu.State.D[2] = 0xDEADBEEF;
        cpu.State.D[3] = value;
        for (int i = 0; i < 400000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        return (cpu.State.D[2], cpu.State.A[0], bus.Memory.AsSpan(0x20000, 65537).ToArray(), cpu.State.Cycles);
    }
}
