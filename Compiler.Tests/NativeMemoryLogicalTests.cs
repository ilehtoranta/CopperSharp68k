using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class NativeMemoryLogicalTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    public void MemoryOperandsPreserveReadsBranchesAndLiveInputs(M68kCpuTarget target, M68kCpuModel model)
    {
        string[] exports = ["memory.and", "memory.or", "memory.zero", "memory.negative", "memory.large",
            "memory.update", "memory.live-input", "memory.write-between", "memory.two-uses", "memory.branch-between", "memory.branch-result"];
        var expected = new List<(uint Value, ushort Sr, string Accesses, long Cycles, uint[] Memory)>();
        foreach (bool optimized in new[] { false, true })
        {
            var code = AmigaM68kCompiler.Compile(new() {
                AssemblyPath = typeof(NativeMemoryLogicalFixture).Assembly.Location,
                EntryPoint = typeof(NativeMemoryLogicalFixture).FullName + "::Empty", IncludedExportNames = exports,
                Cpu = target, MemoryManagement = M68kMemoryManagement.None, ExceptionMode = M68kExceptionMode.Yolo,
                RuntimeProfile = M68kRuntimeProfile.Freestanding, OutputFormat = M68kOutputFormat.Hunk,
                PeepholeOptimization = optimized ? M68kPeepholeOptimizationMode.FixedPoint : M68kPeepholeOptimizationMode.Disabled
            });
            if (optimized) {
                Assert.Contains("operation=NativeMemoryAnd", code.Map);
                Assert.Contains("operation=NativeMemoryOr", code.Map);
            }
            var bus = new LogicalBus(); code.Code.CopyTo(bus.Inner.Memory.AsSpan(0x10000));
            foreach (var relocation in code.Relocations) {
                uint at = 0x10000u + (uint)relocation.Offset;
                bus.Inner.WriteLong(at, bus.Inner.ReadLong(at) + 0x10000);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            int scenario = 0;
            foreach (var entry in exports)
            foreach (uint bits in new uint[] { 0, 1, 0x80000000, 0xFFFFFFFF, 0x12345678 })
            {
                bus.Inner.Memory.AsSpan(0x5FFF0, 0x8020).Fill(0xA5);
                bus.Inner.WriteLong(0x5FFFC, 0x81234567); bus.Inner.WriteLong(0x60000, 0x92ABCDEF);
                bus.Inner.WriteLong(0x60006, 0xF0123456); bus.Inner.WriteLong(0x68000, 0x76543210);
                bus.Inner.WriteLong(0x80000, 0x1000);
                cpu.Reset(0x10000 + code.Symbols.Single(s => s.Name == entry).Address, 0x80000);
                cpu.State.StatusRegister = 0x2715;
                for (int n = 0; n < 8; n++) cpu.State.D[n] = 0xD0000000u + (uint)n;
                for (int n = 0; n < 7; n++) cpu.State.A[n] = 0xA0000000u + (uint)n;
                cpu.State.D[0] = bits; cpu.State.D[1] = 0xFF00FF00; cpu.State.A[0] = 0x60000;
                bus.Accesses.Clear();
                for (int n = 0; n < 1000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter); Assert.Equal(0x80004u, cpu.State.A[7]);
                var oracle = entry switch {
                    "memory.and" => 0xF0123456u & bits,
                    "memory.or" => 0xF0123456u | bits,
                    "memory.negative" => 0x81234567u | bits,
                    "memory.large" => 0x76543210u & bits,
                    "memory.update" => (0x92ABCDEFu & 0xFF00FF00) | bits,
                    "memory.branch-between" when bits == 0 => 17u,
                    "memory.branch-result" => (0x92ABCDEFu & bits) == 0 ? 1u : 2u,
                    _ => 0x92ABCDEFu & bits
                };
                Assert.Equal(oracle, cpu.State.D[0]);
                for (int n = 2; n < 8; n++) Assert.Equal(0xD0000000u + (uint)n, cpu.State.D[n]);
                for (int n = 2; n < 7; n++) Assert.Equal(0xA0000000u + (uint)n, cpu.State.A[n]);
                var current = (cpu.State.D[0], cpu.State.StatusRegister, string.Join(',', bus.Accesses), cpu.State.Cycles,
                    new[] { bus.Inner.ReadLong(0x60000), bus.Inner.ReadLong(0x60004) });
                if (!optimized) expected.Add(current);
                else {
                    var old = expected[scenario];
                    Assert.Equal(old.Value, current.Item1);
                    // CCR is unspecified by these C# register entries. Check
                    // mode/interrupt state and observable conditional results.
                    Assert.Equal(old.Sr & 0xFF00, current.Item2 & 0xFF00);
                    Assert.Equal(old.Accesses, current.Item3); Assert.Equal(old.Memory, current.Item5);
                    Assert.True(current.Item4 <= old.Cycles, $"{entry}: {old.Cycles} -> {current.Item4}");
                }
                scenario++;
            }
        }
    }

    private sealed class LogicalBus : IM68kBus
    {
        public readonly TestBus Inner = new(0x100000);
        public readonly List<string> Accesses = [];
        private void Note(string kind, uint at, int size, uint value) { if (at is >= 0x5FFF0 and <= 0x68010) Accesses.Add($"{kind}:{at:X}:{size}:{value:X}"); }
        public byte ReadByte(uint a, ref long c, M68kBusAccessKind k) { var v = Inner.ReadByte(a, ref c, k); Note("R", a, 1, v); return v; }
        public ushort ReadWord(uint a, ref long c, M68kBusAccessKind k) { var v = Inner.ReadWord(a, ref c, k); Note("R", a, 2, v); return v; }
        public uint ReadLong(uint a, ref long c, M68kBusAccessKind k) { var v = Inner.ReadLong(a, ref c, k); Note("R", a, 4, v); return v; }
        public void WriteByte(uint a, byte v, ref long c, M68kBusAccessKind k) { Note("W", a, 1, v); Inner.WriteByte(a, v, ref c, k); }
        public void WriteWord(uint a, ushort v, ref long c, M68kBusAccessKind k) { Note("W", a, 2, v); Inner.WriteWord(a, v, ref c, k); }
        public void WriteLong(uint a, uint v, ref long c, M68kBusAccessKind k) { Note("W", a, 4, v); Inner.WriteLong(a, v, ref c, k); }
        public void ResetExternalDevices(long c) => Inner.ResetExternalDevices(c);
        public bool HasHostGateway(uint a) => Inner.HasHostGateway(a);
        public bool TryInvokeHostGateway(uint a, uint t, M68kCpuState s) => Inner.TryInvokeHostGateway(a, t, s);
    }
}
