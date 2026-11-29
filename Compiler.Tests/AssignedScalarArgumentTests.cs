using Copper68k;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class AssignedScalarArgumentTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
    public void MutatedRegisterArgumentsAvoidHomesAndPreserveTheAbiAcrossLoopMerges(
        M68kCpuTarget target, M68kCpuModel model)
    {
        foreach (var mode in new[] { M68kPeepholeOptimizationMode.Disabled, M68kPeepholeOptimizationMode.FixedPoint })
        {
            var result = AmigaM68kCompiler.Compile(new() {
                AssemblyPath = typeof(AssignedScalarArgumentFixture).Assembly.Location,
                EntryPoint = typeof(AssignedScalarArgumentFixture).FullName + "::Empty",
                IncludedExportNames = ["assigned.mask", "assigned.loop", "assigned.checked-mask", "assigned.unary-live"], Cpu = target,
                MemoryManagement = M68kMemoryManagement.None, ExceptionMode = M68kExceptionMode.Yolo,
                RuntimeProfile = M68kRuntimeProfile.Freestanding, OutputFormat = M68kOutputFormat.Hunk,
                PeepholeOptimization = mode
            });
            var bus = new TestBus(0x100000);
            result.Code.CopyTo(bus.Memory.AsSpan(0x10000));
            foreach (var relocation in result.Relocations) {
                var at = 0x10000u + (uint)relocation.Offset;
                bus.WriteLong(at, bus.ReadLong(at) + 0x10000);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            foreach (var name in new[] { "assigned.mask", "assigned.loop", "assigned.checked-mask", "assigned.unary-live" })
            foreach (var value in new uint[] { 0, 1, 0x80000000, 0xFFFFFFFF })
            foreach (var argument in name != "assigned.loop"
                ? new uint[] { 0, 1, 0x12345678, 0xFFFFFFFF } : new uint[] { 0, 1, 2, 31 })
            {
                const uint previous = 0xCAFE1234;
                bus.WriteLong(0x50000, previous); bus.WriteLong(0x80000, 0x1000);
                bus.WriteLong(0x50004, argument); bus.WriteLong(0x50008, 0x98765432);
                cpu.Reset(0x10000 + result.Symbols.Single(s => s.Name == name).Address, 0x80000);
                cpu.State.D[0] = value; cpu.State.D[1] = argument; cpu.State.A[0] = 0x50000;
                for (int n = 2; n < 8; n++) cpu.State.D[n] = 0xD0000000u + (uint)n;
                for (int n = 2; n < 7; n++) cpu.State.A[n] = 0xA0000000u + (uint)n;
                var minimumStack = 0x80000u;
                for (int n = 0; n < 2000 && cpu.State.ProgramCounter != 0x1000; n++) {
                    cpu.ExecuteInstruction(); minimumStack = Math.Min(minimumStack, cpu.State.A[7]);
                }
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0x80004u, cpu.State.A[7]);
                Assert.InRange(0x80000u - minimumStack, 0u, name == "assigned.mask" ? 0u : 4u);
                var changed = (previous & ~argument) | (value & argument);
                var expected = name == "assigned.loop" ? AssignedScalarArgumentFixture.Loop(value, argument)
                    : name == "assigned.unary-live" ? AssignedScalarArgumentFixture.UnaryLive(value, argument)
                    : name == "assigned.checked-mask" && (changed & argument) != 0 ? previous ^ 0x98765432 : previous;
                Assert.Equal(expected, cpu.State.D[0]);
                Assert.Equal(name is "assigned.mask" or "assigned.checked-mask" ? changed : previous, bus.ReadLong(0x50000));
                for (int n = 2; n < 8; n++) Assert.Equal(0xD0000000u + (uint)n, cpu.State.D[n]);
                for (int n = 2; n < 7; n++) Assert.Equal(0xA0000000u + (uint)n, cpu.State.A[n]);
            }
        }
    }
}
