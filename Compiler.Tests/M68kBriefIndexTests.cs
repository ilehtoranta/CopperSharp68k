/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kBriefIndexTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    [InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060)]
    public void SignedLoadAndScaledStore(M68kCpuTarget target, M68kCpuModel model)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x48C1); // EXT.L D1
        a.EmitWord(0x2030); // MOVE.L (-4,A0,D1.L),D0
        a.EmitWord(0x18FC);
        a.EmitWord(0xE58A); // LSL.L #2,D2
        a.EmitWord(0x2380); // MOVE.L D0,(2,A1,D2.L)
        a.EmitWord(0x2802);
        Return(a);
        a.OptimizeForCpu(target);
        var bytes = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.Equal(target == M68kCpuTarget.M68000 ? 12 : 10, bytes.Length);
        var bus = new TestBus(0x80000);
        bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x18000, 0x1000);
        bus.WriteLong(0x2FFF8, 0xFEDCBA98);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000, 0x18000);
        cpu.State.A[0] = 0x30000;
        cpu.State.A[1] = 0x40000;
        cpu.State.D[1] = 0x1234FFFC;
        cpu.State.D[2] = 3;
        for (int i = 0; i < 10 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(0xFEDCBA98u, bus.ReadLong(0x4000E));
    }

    [Theory]
    [InlineData("live")]
    [InlineData("extend")]
    [InlineData("entry")]
    [InlineData("source")]
    [InlineData("overflow")]
    public void KeepObservableOrUnencodableShift(string variant)
    {
        var a = new M68kAssembler();
        a.EmitWord(0xE58A);
        if (variant == "entry") a.Mark("external");
        a.EmitWord((ushort)(variant == "source" ? 0x2382 : 0x2380));
        a.EmitWord((ushort)(variant == "overflow" ? 0x2C02 : 0x2802));
        Return(a, variant == "live" ? 4 : 0, variant == "extend");
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        Assert.Contains(M68kInstructionDataflow.Analyze(a).Instructions, op => op.Opcode == 0xE58A);
    }

    private static void Return(M68kAssembler a, int live = 0, bool extend = false)
    {
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            extend ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
    }
}
