using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class MemoryLogicalConditionTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    public void RemovingOnlyTheRepeatedTestPreservesEveryCcrAndObservableEntry(M68kCpuTarget target, M68kCpuModel model)
    {
        const string entry = "method:case", test = "method:case:IL_0001";
        foreach (ushort family in new ushort[] { 0xC080, 0x8080 })
        foreach (int ea in new[] { 0x10, 0x28, 0x39 })
        foreach (bool addressTaken in new[] { false, true })
        {
            var a = Create(); var original = a.Link(0x10000, new Dictionary<string, uint>());
            var b = Create(); b.OptimizeForCpu(target); var optimized = b.Link(0x10000, new Dictionary<string, uint>());
            if (!addressTaken) Assert.True(optimized.Bytes.Length < original.Bytes.Length,
                $"family={family:X4}, ea={ea:X2}: {Convert.ToHexString(original.Bytes)} -> {Convert.ToHexString(optimized.Bytes)}");
            foreach (ushort flags in Enumerable.Range(0, 32).Select(n => (ushort)n))
            foreach (uint bits in new uint[] { 0, 0x81234567, uint.MaxValue })
            foreach (var start in addressTaken ? new[] { entry, test } : new[] { entry })
            {
                var before = Run(original, start, bits, flags); var after = Run(optimized, start, bits, flags);
                Assert.Equal(before.Value, after.Value); Assert.Equal(before.Sr, after.Sr);
                Assert.True(after.Cycles <= before.Cycles);
            }

            M68kAssembler Create()
            {
                var code = new M68kAssembler(); code.Mark(entry); code.EmitWord((ushort)(family | ea));
                if (ea == 0x28) code.EmitWord(6);
                if (ea == 0x39) code.EmitLong(0x50000);
                code.Mark(test); code.EmitWord(0x4A80);
                // Read SR explicitly: ordinary RTS does not make CCR live.
                code.EmitWord(0x40C1); code.EmitWord(0x4E75); code.Mark(entry + ":end"); code.MarkDataStart();
                if (addressTaken) code.EmitAddress(test);
                return code;
            }
        }

        (uint Value, ushort Sr, long Cycles) Run(LinkedCode code, string entry, uint bits, ushort flags)
        {
            var bus = new TestBus(0x100000); code.Bytes.CopyTo(bus.Memory, 0x10000);
            bus.WriteLong(0x50000, 0xA1234567); bus.WriteLong(0x50006, 0xB3456789); bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + (uint)code.Labels[entry], 0x80000); cpu.State.A[0] = 0x50000;
            cpu.State.D[0] = bits; cpu.State.StatusRegister = (ushort)(0x2700 | flags);
            for (int i = 0; i < 30 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(0x80004u, cpu.State.A[7]);
            Assert.Equal(cpu.State.StatusRegister, (ushort)cpu.State.D[1]);
            return (cpu.State.D[0], (ushort)cpu.State.D[1], cpu.State.Cycles);
        }
    }
}
