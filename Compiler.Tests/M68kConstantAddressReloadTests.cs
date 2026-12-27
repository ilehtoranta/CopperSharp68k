using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kConstantAddressReloadTests
{
    [Theory]
    [CpuBudget(18, 60, 18, 15, 18, 5, 18, 5, 0)]
    [CpuBudget(18, 60, 18, 15, 18, 5, 18, 5, 3)]
    [CpuBudget(18, 60, 18, 15, 18, 5, 18, 5, 6)]
    public void ReusesAddressAcrossStoresWithoutChangingRegistersMemoryOrFlags(
        M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, int address) =>
        Check(target, model, bytes, cycles, address, "");

    [Theory]
    [CpuBudget(20, 68, 20, 17, 20, 6, 20, 6)]
    public void OutgoingConditionalBranchPreservesBothPaths(
        M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles) =>
        Check(target, model, bytes, cycles, 0, "outgoing");

    [Theory]
    [CpuBudget(14, 48, 14, 10, 14, 3, 14, 3)]
    public void IndependentAbsoluteStoresAvoidADeadBase(
        M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles) =>
        Check(target, model, bytes, cycles, 0, "direct");

    private static void Check(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        int address, string guard)
    {
        byte[] before = Build(false, address, guard, target);
        byte[] after = Build(true, address, guard, target);
        // Absolute stores may already shorten the control image. Pin
        // the size of the shared-base sequence independently of that.
        if (guard == "direct")
            Assert.Equal("33C00001300233C0000130044E75", Convert.ToHexString(after));
        else
            Assert.True(after.Length < before.Length);
        Assert.InRange(after.Length, 1, bytes);
        for (ushort ccr = 0; ccr < 32; ccr++)
        {
            string original = Run(before, model, ccr, out long prior);
            Assert.Equal(original, Run(after, model, ccr, out long cost));
            Assert.InRange(cost, 1, Math.Min(prior, cycles));
        }
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("clobber")]
    [InlineData("postincrement")]
    [InlineData("effects")]
    [InlineData("different")]
    [InlineData("stack")]
    public void KeepsReloadWhenItsValueOrEntryIsNotGuaranteed(string guard)
    {
        int reg = guard == "stack" ? 7 : 0;
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
            Assert.Equal(Build(false, reg, guard, target), Build(true, reg, guard, target));
    }

    private static byte[] Build(bool enabled, int address, string guard, M68kCpuTarget target)
    {
        var a = new M68kAssembler {
            GeneratedCodeSizeOptions = new() { RemoveRedundantTransport = enabled },
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        a.Mark("start");
        if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "reload");
        int count = guard.Length == 0 || guard == "outgoing" ? 3 : 2;
        for (int n = 0; n < count; n++)
        {
            if (n == 1 && guard == "entry") a.Mark("reload");
            if (n == 1 && guard.Length == 0) a.Mark("unreferenced");
            a.EmitWord((ushort)(0x207C | address << 9));
            a.EmitLong((uint)(0x13000 + (guard == "different" && n == 1 ? 16 : 0)));
            if (n == 0 && guard == "outgoing") a.EmitBranch(M68kCondition.NotEqual, "return");
            int store = a.Offset;
            a.EmitWord((ushort)(0x3140 | address << 9)); // MOVE.W D0,disp(An)
            a.EmitWord((ushort)(n * 2 + (guard == "direct" ? 2 : 0)));
            if (n == 0 && guard == "effects")
                a.SetInstructionEffects(store, new(1, 0, (ushort)(1 << address), 0,
                    M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                    M68kMemorySet.None, M68kMemorySet.All, 0, false, false));
            if (n == 0 && guard == "clobber") {
                a.EmitWord((ushort)(0x2041 | address << 9)); // MOVEA.L D1,An
                a.EmitWord((ushort)(0x3080 | address << 9)); // observe the changed address
            }
            if (n == 0 && guard == "postincrement") a.EmitWord((ushort)(0x30C0 | address << 9));
        }
        a.Mark("return"); int ret = a.Offset; a.EmitWord(0x4E75);
        ushort live = guard == "direct" ? (ushort)0x7E : (ushort)0x7F;
        a.SetInstructionEffects(ret, new(0xFF, 0, live, 0x80,
            M68kConditionCodeSet.All, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.Mark("end"); a.OptimizeForCpu(target);
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    private static string Run(byte[] code, M68kCpuModel model, ushort ccr, out long cycles)
    {
        var bus = new TestBus(0x20000);
        code.CopyTo(bus.Memory, 0x10000); bus.WriteLong(0x18000, 0x1000);
        Array.Fill(bus.Memory, (byte)0x3C, 0x12FFC, 32);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000, 0x18000); cpu.State.StatusRegister = (ushort)(0x2700 | ccr);
        for (int n = 0; n < 8; n++) cpu.State.D[n] = 0xA55AFF00u ^ (uint)n;
        for (int n = 0; n < 7; n++) cpu.State.A[n] = (uint)(0x4000 + n * 0x100);
        for (int n = 0; n < 100 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0x18004u, cpu.State.A[7]);
        cycles = (long)cpu.State.Cycles;
        return string.Join(",", cpu.State.D) + ":" + string.Join(",", cpu.State.A) + ":" +
            cpu.State.StatusRegister + ":" + Convert.ToHexString(bus.Memory.AsSpan(0x12FFC, 32));
    }
}
