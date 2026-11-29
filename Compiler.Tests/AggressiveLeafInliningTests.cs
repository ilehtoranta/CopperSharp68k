using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class AggressiveLeafInliningTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void BranchingTailAndReturningCallsInlineOnlyWithoutAnObservableHelperAddress(bool addressTaken)
    {
        var assembler = new M68kAssembler {
            AggressiveLeafCallerRanges = [("tail", "tail:end"), ("continue", "continue:end")],
            AggressiveLeafHelperRanges = [("helper", "helper:end")]
        };
        assembler.Mark("tail"); assembler.EmitBranch(M68kCondition.True, "helper"); assembler.Mark("tail:end");
        assembler.Mark("continue"); assembler.EmitBsr("helper"); assembler.EmitWord(0x4E71); assembler.EmitWord(0x4E75); assembler.Mark("continue:end");
        assembler.Mark("helper"); assembler.EmitWord(0x532E); assembler.EmitWord(6);
        assembler.EmitBranch(M68kCondition.Plus, "helper:return");
        foreach (var word in new ushort[] { 0x33FC, 0xC000, 0x0005, 0x0010 }) assembler.EmitWord(word);
        assembler.Mark("helper:return"); assembler.EmitWord(0x4E75); assembler.Mark("helper:end");
        assembler.MarkDataStart();
        if (addressTaken) assembler.EmitAddress("helper");
        assembler.OptimizeForM68000();
        var analysis = M68kInstructionDataflow.Analyze(assembler);
        Assert.True(addressTaken != assembler.GeneratedCodeSizeStatistics.ContainsKey("AggressiveLeafInlining"),
            string.Join('\n', analysis.Instructions.Select(i => $"{i.Offset:X}:{i.Opcode:X4} {i.Kind} {M68kInstructionDataflow.GetEffects(i)}")));
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    public void ExplicitBranchingLeafPreservesContinuationRegistersFlagsAndOrderedAccesses(
        M68kCpuTarget target, M68kCpuModel model)
    {
        var observations = new List<(uint D0, ushort Sr, long Cycles, string Writes)>();
        foreach (var optimized in new[] { false, true })
        {
            var result = AmigaM68kCompiler.Compile(new() {
                AssemblyPath = typeof(AggressiveLeafFixture).Assembly.Location,
                EntryPoint = typeof(AggressiveLeafFixture).FullName + "::Empty",
                IncludedExportNames = ["leaf.tail", "leaf.continue"], Cpu = target,
                MemoryManagement = M68kMemoryManagement.None, ExceptionMode = M68kExceptionMode.Yolo,
                RuntimeProfile = M68kRuntimeProfile.Freestanding, OutputFormat = M68kOutputFormat.Hunk,
                PeepholeOptimization = optimized ? M68kPeepholeOptimizationMode.FixedPoint : M68kPeepholeOptimizationMode.Disabled
            });
            if (optimized) Assert.True(result.Map.Contains("AggressiveLeafInlining"), result.Map);
            var bus = new LeafBus();
            result.Code.CopyTo(bus.Inner.Memory.AsSpan(0x10000));
            foreach (var relocation in result.Relocations) {
                var at = 0x10000u + (uint)relocation.Offset;
                bus.Inner.WriteLong(at, bus.Inner.ReadLong(at) + 0x10000);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            int scenario = 0;
            foreach (var name in new[] { "leaf.tail", "leaf.continue" })
            foreach (byte count in new byte[] { 0, 1, 2, 127, 128, 255 })
            foreach (uint stamp in new uint[] { 0, 0x81234567 })
            {
                bus.Inner.Memory.AsSpan(0x50000, 32).Fill(0xA5);
                bus.Inner.Memory[0x50006] = count; bus.Inner.WriteLong(0x80000, 0x1000);
                cpu.Reset(0x10000 + result.Symbols.Single(s => s.Name == name).Address, 0x80000);
                cpu.State.StatusRegister = 0x2715;
                for (int n = 0; n < 8; n++) cpu.State.D[n] = 0xD0000000u + (uint)n;
                for (int n = 0; n < 6; n++) cpu.State.A[n] = 0xA0000000u + (uint)n;
                cpu.State.A[6] = 0x50000; cpu.State.D[0] = stamp;
                bus.Writes.Clear();
                for (int n = 0; n < 1000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(0x80004u, cpu.State.A[7]);
                Assert.Equal(unchecked((byte)(count - 1)), bus.Inner.Memory[0x50006]);
                Assert.Equal(unchecked((sbyte)(count - 1)) < 0 ? 0xC000 : 0xA5A5, bus.Inner.ReadWord(0x50010));
                Assert.Equal(name == "leaf.continue" ? stamp : 0xA5A5A5A5, bus.Inner.ReadLong(0x50000));
                for (int n = 1; n < 8; n++) Assert.Equal(0xD0000000u + (uint)n, cpu.State.D[n]);
                for (int n = 0; n < 6; n++) Assert.Equal(0xA0000000u + (uint)n, cpu.State.A[n]);
                Assert.Equal(0x50000u, cpu.State.A[6]);
                var current = (cpu.State.D[0], cpu.State.StatusRegister, cpu.State.Cycles, string.Join(',', bus.Writes));
                if (!optimized) observations.Add(current);
                else {
                    var prior = observations[scenario];
                    Assert.Equal(prior.D0, current.Item1); Assert.Equal(prior.Sr, current.Item2);
                    Assert.Equal(prior.Writes, current.Item4); Assert.True(current.Item3 < prior.Cycles);
                }
                scenario++;
            }
        }
    }

    private sealed class LeafBus : IM68kBus
    {
        public readonly TestBus Inner = new(0x100000);
        public readonly List<string> Writes = [];
        public void ResetExternalDevices(long cycle) => Inner.ResetExternalDevices(cycle);
        private void Note(uint at, uint value, int bytes) { if (at is >= 0x50000 and < 0x50020) Writes.Add($"{at:X}:{bytes}:{value:X}"); }
        public byte ReadByte(uint at, ref long cycle, M68kBusAccessKind kind) => Inner.ReadByte(at, ref cycle, kind);
        public ushort ReadWord(uint at, ref long cycle, M68kBusAccessKind kind) => Inner.ReadWord(at, ref cycle, kind);
        public uint ReadLong(uint at, ref long cycle, M68kBusAccessKind kind) => Inner.ReadLong(at, ref cycle, kind);
        public void WriteByte(uint at, byte value, ref long cycle, M68kBusAccessKind kind) { Note(at, value, 1); Inner.WriteByte(at, value, ref cycle, kind); }
        public void WriteWord(uint at, ushort value, ref long cycle, M68kBusAccessKind kind) { Note(at, value, 2); Inner.WriteWord(at, value, ref cycle, kind); }
        public void WriteLong(uint at, uint value, ref long cycle, M68kBusAccessKind kind) { Note(at, value, 4); Inner.WriteLong(at, value, ref cycle, kind); }
    }
}
