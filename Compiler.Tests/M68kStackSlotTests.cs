/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kStackSlotTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(18, 90, 18, 21, 18, 8, 18, 8, "Data", 1)]
    [CpuBudget(18, 90, 18, 21, 18, 8, 18, 8, "Data", 2)]
    [CpuBudget(18, 106, 18, 22, 18, 8, 18, 8, "Data", 4)]
    [CpuBudget(18, 106, 18, 22, 18, 8, 18, 8, "Address", 4)]
    [CpuBudget(18, 96, 18, 21, 18, 8, 18, 8, "Clear", 1)]
    [CpuBudget(18, 96, 18, 21, 18, 8, 18, 8, "Clear", 2)]
    [CpuBudget(18, 116, 18, 23, 18, 8, 18, 8, "Clear", 4)]
    [CpuBudget(18, 106, 18, 22, 18, 8, 18, 8, "Overwrite", 4)]
    [CpuBudget(20, 114, 20, 23, 20, 9, 20, 9, "Entry", 4)]
    [CpuBudget(20, 114, 20, 23, 20, 9, 20, 9, "ReadSp", 4)]
    [CpuBudget(20, 114, 20, 23, 20, 9, 20, 9, "Stack", 4)]
    [CpuBudget(20, 114, 20, 23, 20, 9, 20, 9, "Join", 4)]
    public void KeepArgumentsAndClearReturnedSlots(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int size)
    {
        var bus = new TestBus(0x4000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        Compare(target, bytes, cycles, $"RootSlots{shape}{size}", cpu, Assemble, Run);

        (uint, uint, uint, uint, int, uint) Run(byte[] code, uint sample, ushort status)
        {
            code.CopyTo(bus.Memory, 0x100);
            bus.WriteLong(0x3F00, 0x20);
            bus.WriteLong(0x3EFC, 0xBADCCAFE);
            cpu.Reset(0x100, shape == "Overwrite" ? 0x3EFCu : 0x3F00u);
            cpu.State.D[0] = sample;
            cpu.State.D[1] = 0x55667788;
            cpu.State.D[2] = 0x44332211;
            cpu.State.A[0] = ~sample;
            cpu.State.StatusRegister = status;
            for (int i = 0; i < 16 && cpu.State.ProgramCounter != 0x20; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x20u, cpu.State.ProgramCounter);
            Assert.Equal(0x3F04u, cpu.State.A[7]);
            var d = cpu.State.D;
            return (d[0], d[1], d[2], cpu.State.A[1], cpu.State.StatusRegister & 31, size == 4 ? bus.ReadLong(0x3EFC) : bus.ReadWord(0x3EFE));
        }

        byte[] Assemble(bool optimize)
        {
            var a = new M68kAssembler();
            if (shape == "Overwrite") a.EmitWord(0x4297);
            else a.EmitWord((ushort)(size == 4 ? 0x598F : 0x558F));
            if (shape == "Entry") a.Mark("entry");
            a.EmitWord((ushort)(shape == "ReadSp" ? 0x220F : 0x7203));
            a.EmitWord(0x2241);
            ushort clear = (ushort)(size == 1 ? 0x4217 : size == 2 ? 0x4257 : 0x4297);
            int src = shape switch { "Address" or "Overwrite" => 8, "Stack" => 15, _ => 0 };
            a.EmitWord(shape == "Clear" ? clear :
                (ushort)((size == 1 ? 0x1E80 : size == 2 ? 0x3E80 : 0x2E80) | src));
            a.EmitBsr("sample");
            a.MarkReturnAddress("slot");
            a.EmitWord(clear);
            if (shape == "Join") a.Mark("independent");
            a.EmitWord((ushort)(size == 4 ? 0x588F : 0x548F));
            a.EmitWord(0x4E75);
            a.Mark("sample");
            a.EmitWord((ushort)(size == 1 ? 0x142F : size == 2 ? 0x342F : 0x242F));
            a.EmitWord(4);
            a.EmitWord(0x4E75);
            if (optimize) a.OptimizeForCpu(target, peepholeOptimization: M68kPeepholeOptimizationMode.FixedPoint);
            return a.Link(0x100, new Dictionary<string, uint>()).Bytes;
        }
    }

    [Theory]
    [CpuBudget(16, 76, 16, 16, 16, 7, 16, 7, "Again", 0)]
    [CpuBudget(20, 84, 20, 17, 20, 7, 20, 7, "Again", 4)]
    [CpuBudget(20, 96, 20, 20, 20, 9, 20, 9, "Bypass", 0)]
    [CpuBudget(26, 108, 26, 22, 26, 9, 26, 9, "Bypass", 4)]
    [CpuBudget(18, 88, 18, 18, 18, 8, 18, 8, "Source", 0)]
    [CpuBudget(24, 100, 24, 20, 24, 8, 24, 8, "Source", 4)]
    [CpuBudget(18, 96, 18, 19, 18, 8, 18, 8, "Alias", 0)]
    [CpuBudget(24, 108, 24, 21, 24, 8, 24, 8, "Alias", 4)]
    [CpuBudget(16, 84, 16, 17, 16, 7, 16, 7, "Entry", 0)]
    [CpuBudget(22, 96, 22, 19, 22, 7, 22, 7, "Entry", 4)]
    [CpuBudget(20, 92, 20, 20, 20, 9, 20, 9, "Flags", 0)]
    [CpuBudget(26, 104, 26, 22, 26, 9, 26, 9, "Flags", 4)]
    public void KeepFirstPublicationAcrossSingleEntryGuards(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, int displacement)
    {
        var bus = new TestBus(0x4000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        Compare(target, bytes, cycles, $"RepeatedStores{shape}{displacement}", cpu, Assemble, Run);

        (uint, uint, uint, uint, uint, int, uint) Run(byte[] code, uint sample, ushort status)
        {
            code.CopyTo(bus.Memory, 0x100);
            bus.WriteLong(0x3F00, 0x20);
            bus.WriteLong(0x508, sample);
            uint slot = 0x3EF8u + (uint)displacement;
            bus.WriteLong(slot, 0xBADCCAFE);
            cpu.Reset(0x100, 0x3EF8);
            cpu.State.D[0] = 0xAFAFAFAF;
            cpu.State.D[1] = ~sample;
            cpu.State.D[3] = 0xA5A5A5A5;
            cpu.State.A[0] = 0x500;
            cpu.State.A[1] = slot;
            cpu.State.StatusRegister = status;
            for (int i = 0; i < 16 && cpu.State.ProgramCounter != 0x20; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x20u, cpu.State.ProgramCounter);
            Assert.Equal(0x3F04u, cpu.State.A[7]);
            var d = cpu.State.D;
            return (d[0], d[1], d[2], d[3], cpu.State.A[0], cpu.State.StatusRegister & 31, bus.ReadLong(slot));
        }

        byte[] Assemble(bool optimize)
        {
            var a = new M68kAssembler();
            if (shape == "Bypass") a.EmitBranch(M68kCondition.Equal, "join");
            Store();
            a.EmitWord(0x2028); // MOVE.L 8(A0),D0
            a.EmitWord(8);
            a.EmitBranch(M68kCondition.Equal, "end");
            switch (shape)
            {
                case "Source": a.EmitWord(0x2041); break; // MOVEA.L D1,A0
                case "Alias": a.EmitWord(0x2281); break;  // MOVE.L D1,(A1)
                case "Entry": a.Mark("entry"); break;
                default: a.EmitWord(0x7000); break;
            }
            if (shape == "Bypass") a.Mark("join");
            Store();
            if (shape == "Flags") a.EmitWord(0x57C3); // SEQ D3
            a.Mark("end");
            a.EmitWord((ushort)(displacement == 0 ? 0x2417 : 0x242F));
            if (displacement != 0) a.EmitWord(4);
            a.EmitWord(0x508F); // ADDQ.L #8,A7
            a.EmitWord(0x4E75);
            if (optimize) a.OptimizeForCpu(target, peepholeOptimization: M68kPeepholeOptimizationMode.FixedPoint);
            return a.Link(0x100, new Dictionary<string, uint>()).Bytes;

            void Store()
            {
                a.EmitWord((ushort)(displacement == 0 ? 0x2E88 : 0x2F48));
                if (displacement != 0) a.EmitWord(4);
            }
        }
    }

    [Theory]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "Diamond")]
    [CpuBudget(16, 52, 16, 12, 16, 8, 16, 8, "Bypass")]
    [CpuBudget(16, 60, 16, 12, 16, 8, 16, 8, "UsesX")]
    [CpuBudget(16, 56, 16, 15, 16, 8, 16, 8, "ZeroCount")]
    [CpuBudget(16, 90, 16, 20, 16, 8, 16, 8, "Callee")]
    [CpuBudget(10, 52, 10, 10, 10, 5, 10, 5, "Return")]
    public void PreserveFlagsOnAllPathsToACallerOrCallee(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool store = shape is "Callee" or "Return";
        var bus = new TestBus(0x4000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        Compare(target, bytes, cycles, "ObservedFlags" + shape, cpu, Assemble, Run);

        (uint, uint, uint, uint, int, uint) Run(byte[] code, uint sample, ushort status)
        {
            code.CopyTo(bus.Memory, 0x100);
            bus.WriteLong(0x3F00, 0x20);
            bus.WriteLong(0x3EFC, 0xBADCCAFE);
            cpu.Reset(0x100, !store ? 0x3F00u : 0x3EFCu);
            cpu.State.D[0] = 0xAFAFAFAF;
            cpu.State.D[1] = 0xFEDCBA98;
            cpu.State.D[2] = sample;
            cpu.State.D[3] = 0xA5A5A5A5;
            cpu.State.A[0] = 0x500;
            cpu.State.StatusRegister = status;
            for (int i = 0; i < 16 && cpu.State.ProgramCounter != 0x20; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x20u, cpu.State.ProgramCounter);
            Assert.Equal(0x3F04u, cpu.State.A[7]);
            var d = cpu.State.D;
            return (d[0], d[1], d[2], d[3], cpu.State.StatusRegister & 31, bus.ReadLong(0x3EFC));
        }

        byte[] Assemble(bool optimize)
        {
            var a = new M68kAssembler();
            if (!store)
            {
                a.EmitWord(0x7200); // MOVEQ #0,D1
                a.EmitWord(0x7001); // MOVEQ #1,D0
                a.EmitWord(0xD281); // ADD.L D1,D1 clears X
                a.EmitWord(0x4A82); // TST.L D2
                a.EmitBranch(M68kCondition.Equal, "join");
                if (shape == "UsesX") a.EmitWord(0xD181); // ADDX.L D1,D0
                else a.EmitWord(0x7007);
                if (shape == "Bypass") a.EmitWord(0xD480); // ADD.L D0,D2
                a.Mark("join");
                if (shape == "ZeroCount") a.EmitWord(0xE3AA); // LSL.L D1,D2
                else if (shape != "Bypass") a.EmitWord(0xD480);
            }
            else
            {
                a.EmitWord(0x2E88); // MOVE.L A0,(A7)
                a.EmitWord(0x7000); // MOVEQ #0,D0 sets Z
                a.EmitWord(0x2E88);
                if (shape == "Callee") a.EmitBsr("observe");
                a.EmitWord(0x588F);
            }
            a.EmitWord(0x4E75);
            if (shape == "Callee")
            {
                a.Mark("observe");
                a.EmitWord(0x57C3); // SEQ D3 observes Z on entry
                a.EmitWord(0x4E75);
            }
            if (optimize) a.OptimizeForCpu(target, peepholeOptimization: M68kPeepholeOptimizationMode.FixedPoint);
            return a.Link(0x100, new Dictionary<string, uint>()).Bytes;
        }
    }

    [Theory]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "RoundTrip")]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "ReadTemp")]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "Live")]
    [CpuBudget(12, 52, 12, 12, 12, 6, 12, 6, "ReadSp")]
    [CpuBudget(10, 48, 10, 11, 10, 5, 10, 5, "Source")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "Temp")]
    [CpuBudget(16, 64, 16, 14, 16, 8, 16, 8, "Index")]
    [CpuBudget(14, 56, 14, 13, 14, 7, 14, 7, "Alternate")]
    public void PreserveAddressValuesAcrossPushes(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var bus = new TestBus(0x4000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        Compare(target, bytes, cycles, "AddressCopies" + shape, cpu, Assemble, Run);

        (uint, uint, uint, uint, uint, uint, int) Run(byte[] code, uint sample, ushort status)
        {
            code.CopyTo(bus.Memory, 0x100);
            bus.WriteLong(0x3F00, 0x20);
            cpu.Reset(0x100, 0x3F00);
            cpu.State.D[0] = ~sample;
            cpu.State.D[1] = 0xFEDCBA98;
            cpu.State.D[2] = 0xAFAFAFAF;
            cpu.State.D[3] = 0xA5A5A5A5;
            cpu.State.A[0] = sample;
            cpu.State.A[2] = 0x11223344;
            cpu.State.StatusRegister = status;
            for (int i = 0; i < 16 && cpu.State.ProgramCounter != 0x20; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x20u, cpu.State.ProgramCounter);
            Assert.Equal(0x3F04u, cpu.State.A[7]);
            var d = cpu.State.D;
            return (d[0], d[1], d[2], d[3], cpu.State.A[0], cpu.State.A[2], cpu.State.StatusRegister & 31);
        }

        byte[] Assemble(bool optimize)
        {
            var a = new M68kAssembler();
            a.EmitWord(0x2448); // MOVEA.L A0,A2
            a.EmitWord(0x2F00); // MOVE.L D0,-(A7)
            a.EmitWord(0x7203);
            switch (shape)
            {
                case "ReadTemp": a.EmitWord(0x260A); break;
                case "Source": a.EmitWord(0x2041); break;
                case "Temp": a.EmitWord(0x2441); break;
                case "Index": a.EmitWord(0xD5C1); break;
                case "Alternate": a.Mark("entry"); break;
                case "ReadSp": a.EmitWord(0x260F); break;
            }
            a.EmitWord(0x204A); // MOVEA.L A2,A0
            a.EmitWord(0x2408); // MOVE.L A0,D2
            if (shape == "Live") a.EmitWord(0x260A); // MOVE.L A2,D3
            a.EmitWord(0x245F); // MOVEA.L (A7)+,A2
            a.EmitWord(0x4E75);
            if (optimize) a.OptimizeForCpu(target, peepholeOptimization: M68kPeepholeOptimizationMode.FixedPoint);
            return a.Link(0x100, new Dictionary<string, uint>()).Bytes;
        }
    }

    private void Compare<T>(M68kCpuTarget target, int bytes, int cycles, string name, IM68kCore cpu,
        Func<bool, byte[]> assemble, Func<byte[], uint, ushort, T> run)
    {
        var original = assemble(false);
        var optimized = assemble(true);
        long peak = 0;
        foreach (uint sample in new uint[] { 0, 1, 0x80000000, 0x12345678, uint.MaxValue })
        foreach (ushort status in new ushort[] { 0x2700, 0x271F })
        {
            var expected = run(original, sample, status);
            long previous = (long)cpu.State.Cycles;
            Assert.Equal(expected, run(optimized, sample, status));
            Assert.InRange((long)cpu.State.Cycles, 1, previous);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
        output.WriteLine($"BENCH {target} {name} {optimized.Length} {peak}");
        Assert.InRange(optimized.Length, 1, Math.Min(bytes, original.Length));
        Assert.InRange(peak, 1, cycles);
    }
}
