/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Copper68k;
using CopperSharp.Compiler.Metadata;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kSlotTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2)]
    public void StackOperand(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles)
    {
        foreach (int opcode in new[] { 0xD082, 0x9082, 0xC082, 0x8082, 0xB082 })
        {
            var a = Pair(opcode);
            var baseline = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            var binary = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.Equal(bytes, binary.Length);
            var bus = new TestBus(0x100000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            long peak = 0, old = 0;
            foreach (uint x in new uint[] { 0, 1, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
            foreach (uint y in new uint[] { 0, 1, 0x80000000, uint.MaxValue })
            {
                var before = Run(baseline, x, y);
                var after = Run(binary, x, y);
                Assert.Equal(before.result, after.result);
                Assert.Equal(before.flags, after.flags);
                Assert.True(after.cost <= before.cost);
                peak = Math.Max(peak, after.cost);
                old = Math.Max(old, before.cost);
            }
            output.WriteLine($"STACK {target} {opcode:X} {baseline.Length}/{old} {binary.Length}/{peak}");
            Assert.InRange(peak, 1, cycles);

            (uint result, ushort flags, long cost) Run(byte[] code, uint x, uint y)
            {
                code.CopyTo(bus.Memory, 0x10000);
                bus.WriteLong(0x18000, 0x1000);
                bus.WriteLong(0x18008, y);
                cpu.Reset(0x10000, 0x18000);
                cpu.State.StatusRegister = 0x271F;
                cpu.State.D[0] = x;
                cpu.State.D[2] = 123;
                long start = (long)cpu.State.Cycles;
                for (int k = 0; k < 5 && cpu.State.ProgramCounter != 0x1000; k++) cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0x18004u, cpu.State.A[7]);
                return (cpu.State.D[0], cpu.State.StatusRegister, (long)cpu.State.Cycles - start);
            }
        }
    }

    [Fact]
    public void StackIndirectKeepsTheOriginalAddressingMode()
    {
        foreach (var target in Enum.GetValues<M68kCpuTarget>())
        {
            var a = new M68kAssembler();
            a.EmitWord(0x2417); // MOVE.L (SP),D2
            a.EmitWord(0xD082); // ADD.L D2,D0
            a.SetInstructionEffects(a.Offset, new(1, 0, 128, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            Assert.Equal(0xD097, M68kInstructionDataflow.Analyze(a).Instructions[0].Opcode);
        }
    }

    [Theory]
    [InlineData(0xD082, true, false)]
    [InlineData(0xD082, false, true)]
    [InlineData(0xD482, false, false)]
    [InlineData(0xB580, false, false)]
    public void KeepObservableReload(int opcode, bool live, bool entry)
    {
        var a = Pair(opcode, live, entry);
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        Assert.Contains(M68kInstructionDataflow.Analyze(a).Instructions, op => op.Opcode == 0x242F);
    }

    [Fact]
    public void AllocationRebuildsComplementAfterFixedRegisterClobber()
    {
        var f = new M68kMachineFunction("complement", 0);
        var b = new M68kMachineBlock(0, 0);
        f.Blocks.Add(b);
        int Scalar(M68kRegisterSet registers) =>
            f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, registers).Id;
        int x = Scalar(M68kRegisterSet.Data);
        int bits = Scalar(M68kRegisterSet.From(M68kRegister.D2));
        int result = Scalar(M68kRegisterSet.Data);
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Not, 1, uses: [x], definitions: [bits]));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Other, 2,
            clobbers: M68kRegisterSet.From(M68kRegister.D2)));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Add, 3, uses: [x, bits], definitions: [result]));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 4, uses: [result]));
        var allocated = M68kRegisterAllocatorPipeline.Run(f);
        Assert.Contains(bits, allocated.Spills.RematerializedValues);
        Assert.Equal(0, allocated.Spills.FrameBytes);
        Assert.True(b.Instructions.FindIndex(i => i.Operation == M68kMachineOperation.Not) >
            b.Instructions.FindIndex(i => i.Operation == M68kMachineOperation.Other));
    }

    [Theory]
    [InlineData("single", true)]
    [InlineData("shift", true)]
    [InlineData("large-shift", false)]
    [InlineData("checked", false)]
    [InlineData("twice", true)]
    [InlineData("many", false)]
    [InlineData("dead-input", false)]
    [InlineData("spilled-input", false)]
    [InlineData("throw", false)]
    [InlineData("flags", false)]
    public void RebuildOnlyCheapValuesWithLiveInputs(string variant, bool rebuild)
    {
        var f = new M68kMachineFunction("rematerialize", 0);
        var b = new M68kMachineBlock(0, 0);
        f.Blocks.Add(b);
        int Scalar() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;
        int x = Scalar(), y = Scalar(), sum = Scalar();
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [y], argumentIndex: 1));
        bool shift = variant is "shift" or "large-shift";
        var operation = shift ? M68kMachineOperation.Shift : M68kMachineOperation.Add;
        b.Instructions.Add(f.CreateInstruction(operation, 1, uses: shift ? [x] : [x, y], definitions: [sum],
            sourceInstruction: new CilInstruction(1, shift ? OpCodes.Shl :
                variant == "checked" ? OpCodes.Add_Ovf : OpCodes.Add, null, 2),
            immediate: shift ? variant == "shift" ? 3 : 12 : null,
            mayThrow: variant == "throw", producesConditionCodes: variant == "flags"));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Call, 2));
        int result = x;
        int count = variant == "many" ? 3 : variant == "twice" ? 2 : 1;
        for (int i = 0; i < count; i++)
        {
            int next = Scalar();
            b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Xor, 3, uses: [result, sum], definitions: [next]));
            result = next;
        }
        int last = Scalar(), ret = Scalar();
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Or, 4,
            uses: [result, variant == "dead-input" ? x : y], definitions: [last]));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.And, 5, uses: [last, x], definitions: [ret]));
        b.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 6, uses: [ret]));
        var live = M68kLivenessAnalysis.Analyze(f);
        var at = M68kLivenessAnalysis.AnalyzeInstructions(f, live);
        var spills = new HashSet<int> { sum };
        if (variant == "spilled-input") spills.Add(y);
        var layout = M68kSpillSlotAllocator.Allocate(f, M68kInterferenceBuilder.Build(f, live), spills, liveness: at);
        Assert.Equal(rebuild, layout.RematerializedValues.Contains(sum));
        Assert.Equal(rebuild, layout.FrameBytes == 0);
        M68kSpillRewriter.Rewrite(f, layout, at);
        if (!rebuild) return;
        Assert.DoesNotContain(b.Instructions, i => i.Operation is M68kMachineOperation.SpillLoad or M68kMachineOperation.SpillStore);
        var rebuilt = b.Instructions.Where(i => i.Operation == operation).ToArray();
        Assert.Equal(count, rebuilt.Length);
        Assert.All(rebuilt, op =>
        {
            Assert.Equal(shift ? new[] { x } : new[] { x, y }, op.Uses);
            if (shift) Assert.Equal(3, op.Immediate);
            Assert.Equal(M68kMachineOperation.Xor, b.Instructions[b.Instructions.IndexOf(op) + 1].Operation);
        });
    }

    private static M68kAssembler Pair(int opcode, bool live = false, bool entry = false)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x242F);
        a.EmitWord(8);
        if (entry) a.Mark("other");
        a.EmitWord((ushort)opcode);
        a.SetInstructionEffects(a.Offset, new((ushort)(live ? 5 : 1), 0, 128, 128,
            M68kConditionCodeSet.All, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        return a;
    }
}
