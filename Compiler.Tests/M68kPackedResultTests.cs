/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kPackedResultTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(12, 48, 12, 10, 12, 4, 12, 4, "Masks")]
    [CpuBudget(8, 28, 8, 8, 8, 4, 8, 4, "Pack")]
    [CpuBudget(14, 48, 14, 12, 14, 7, 14, 7, "Flags")]
    [CpuBudget(16, 56, 16, 12, 16, 6, 16, 6, "Live")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "Zero")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "Byte")]
    [CpuBudget(10, 36, 14, 11, 14, 6, 14, 6, "Sign")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "Width")]
    public void Execute(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        const uint start = 0x10000, stack = 0x20000, done = 0x1000;
        var bus = new TestBus(0x21000);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        int size = 0;
        long peak = 0;
        foreach (var mode in new[] { M68kPeepholeOptimizationMode.Bounded, M68kPeepholeOptimizationMode.FixedPoint })
        {
            var a = new M68kAssembler();
            switch (name)
            {
                case "Masks":
                    a.EmitWord(0x0280); a.EmitLong(255);
                    a.EmitWord(0x0280); a.EmitLong(127);
                    a.EmitBranch(M68kCondition.Equal, "done");
                    a.EmitWord(0x5280);
                    break;
                case "Pack":
                case "Flags":
                case "Live":
                    a.EmitWord(0x4840); // SWAP D0
                    a.EmitWord(0x4240); // CLR.W D0
                    a.EmitWord(0x0281); a.EmitLong(65535);
                    a.EmitWord(0x8081); // OR.L D1,D0
                    if (name == "Live") a.EmitWord(0xD081); // ADD.L D1,D0
                    if (name == "Flags")
                    {
                        a.EmitBranch(M68kCondition.Minus, "done");
                        a.EmitWord(0x5280);
                    }
                    break;
                case "Zero":
                    a.EmitWord(0x4240);
                    a.EmitWord(0x4240);
                    break;
                default:
                    if (target == M68kCpuTarget.M68000)
                    {
                        a.EmitWord(0x7000);
                        a.EmitWord(0x1001); // MOVE.B D1,D0
                        if (name == "Sign") a.EmitWord(0x4A80); // TST.L D0
                    }
                    else
                    {
                        a.EmitWord(0xE9C1); // BFEXTU D1{24:8},D2 or D1{24:D0},D2
                        a.EmitWord(name == "Width" ? (ushort)0x2620 : (ushort)0x2608);
                        a.EmitWord(0x2002); // MOVE.L D2,D0
                    }
                    if (name == "Sign")
                    {
                        // Bit seven can set N on the field extraction. The long copy clears N.
                        a.EmitBranch(M68kCondition.Minus, "done");
                        a.EmitWord(0x5280);
                    }
                    break;
            }
            a.Mark("done");
            // RTS conservatively reads every D register. Overwrite the
            // temporary only in the cases where it really dies here.
            if (name is "Pack" or "Flags") a.EmitWord(0x7207); // MOVEQ #7,D1
            if (name is "Byte" or "Width" or "Sign") a.EmitWord(0x7407); // MOVEQ #7,D2
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target, peepholeOptimization: mode);
            var code = a.Link(start, new Dictionary<string, uint>()).Bytes;
            size = Math.Max(size, code.Length);
            M68kBudgetChecks.AssertStackFree(a);
            code.CopyTo(bus.Memory, (int)start);
            uint[] values = [0, 1, 8, 31, 32, 127, 128, 255, 0x8000, 0xFFFF, 0xFFFF0000, uint.MaxValue];
            foreach (uint x in values)
            foreach (uint y in values)
            {
                bus.WriteLong(stack, done);
                cpu.Reset(start, stack);
                cpu.State.D[0] = x;
                cpu.State.D[1] = y;
                for (int i = 0; i < 16 && cpu.State.ProgramCounter != done; i++) cpu.ExecuteInstruction();
                Assert.Equal(done, cpu.State.ProgramCounter);
                Assert.Equal(stack + 4, cpu.State.A[7]);
                uint pair = (x << 16) | (ushort)y;
                int width = (int)(x & 31);
                uint expected = name switch
                {
                    "Masks" => (x & 127) is 0 ? 0u : (x & 127) + 1,
                    "Pack" => pair,
                    "Flags" => (int)pair < 0 ? pair : pair + 1,
                    "Live" => unchecked(pair + (ushort)y),
                    "Zero" => x & 0xFFFF0000,
                    "Sign" => (byte)y + 1u,
                    "Width" when target != M68kCpuTarget.M68000 =>
                        System.Numerics.BitOperations.RotateLeft(y, 24) >> ((32 - width) & 31),
                    _ => (byte)y
                };
                Assert.Equal(expected, cpu.State.D[0]);
                peak = Math.Max(peak, (long)cpu.State.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} Packed{name} {size} {peak}");
        Assert.InRange(size, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}
