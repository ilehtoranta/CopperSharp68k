using System.Buffers.Binary;
using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(6, 8, 6, 2, 6, 1, 6, 1, "PcLoadPointer")]
    [CpuBudget(6, 16, 6, 3, 6, 1, 6, 1, "PcLoadBase")]
    [CpuBudget(6, 16, 6, 3, 6, 1, 6, 1, "PcLoadValue")]
    [CpuBudget(10, 24, 10, 5, 10, 2, 10, 2, "PcLoadPair")]
    [CpuBudget(6, 8, 6, 2, 6, 1, 6, 1, "PcLoadPadding")]
    [CpuBudget(8, 12, 10, 5, 8, 2, 8, 2, "PcLoadLone")]
    [CpuBudget(14, 32, 18, 11, 14, 4, 14, 4, "PcLoadSeparate")]
    [CpuBudget(8, 12, 8, 3, 8, 1, 8, 1, "PcLoadIndirect")]
    [CpuBudget(8, 12, 8, 3, 8, 1, 8, 1, "PcLoadOverride")]
    [CpuBudget(8, 12, 8, 3, 8, 1, 8, 1, "PcLoadEntry")]
    [CpuBudget(12, 28, 12, 5, 12, 1, 12, 1, "PcLoadEmbedded")]
    public void RelaxOnlyWholeLoadsWithoutNewPadding(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        string variant = shape["PcLoad".Length..];
        bool aligned = target == M68kCpuTarget.M68020 && variant is "Pair" or "Padding" or "Lone" or "Separate";
        bool shorten = variant is not ("Addend" or "Override" or "Entry" or "Embedded") &&
            !(aligned && variant is "Lone" or "Separate");
        int before = 0, after = 0;
        long baseline = 0, peak = 0;
        foreach (bool compact in new[] { false, true })
        {
            var a = new M68kAssembler { PreferPcRelativeLoads = compact };
            if (variant is "Lone" or "Separate") a.EmitWord(0x4E71);
            if (variant == "Override")
                a.SetInstructionEffects(a.Offset, new(0, 0, 0, 4, M68kConditionCodeSet.None, M68kConditionCodeSet.None,
                    M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            if (variant == "Embedded")
            {
                a.EmitWord(0x23FC); // MOVE.L #$0000247C,slot
                a.EmitLong(0x247C);
            }
            else a.EmitWord(variant switch { "Base" => 0x2C79, "Value" => 0x2639, _ => 0x247C });
            if (variant == "Entry") a.Mark("public:inside");
            a.EmitAddress("slot", addend: variant == "Addend" ? 4 : 0);
            if (variant == "Separate")
            {
                a.Mark("middle");
                if (aligned) a.RequestLongAlignment("middle");
                a.EmitWord(0x4E71);
            }
            if (variant is "Pair" or "Separate")
            {
                a.EmitWord(0x2C79);
                a.EmitAddress("slot");
            }
            a.Mark("end");
            if (aligned) a.RequestLongAlignment("end");
            a.EmitWord(0x4E75);
            a.MarkDataStart();
            a.MarkWritableDataStart();
            a.Mark("slot");
            a.EmitLong(0x81000000);
            a.EmitLong(0);
            var linked = a.Link(0, new Dictionary<string, uint>());
            int size = linked.Labels["end"] + 2;
            if (compact) after = size;
            else before = size;
            int loads = variant is "Pair" or "Separate" ? 2 : 1;
            Assert.Equal(compact && shorten ? 0 : loads, linked.Relocations.Count);
            if (aligned) Assert.Equal(0, linked.Labels["end"] & 3);
            foreach (uint load in new uint[] { 0x10000, 0x20000 })
            foreach (int flags in new[] { 0, 16, 31 })
            {
                var bus = new TestBus();
                linked.Bytes.CopyTo(bus.Memory.AsSpan((int)load));
                foreach (var fixup in linked.Relocations)
                {
                    uint at = load + (uint)fixup.Offset;
                    bus.WriteLong(at, bus.ReadLong(at) + load);
                }
                using var core = M68kCoreFactory.Default.Create(model, bus);
                core.Reset(load, 0x80000);
                var state = core.State;
                state.StatusRegister = (ushort)(0x2700 | flags);
                uint end = load + (uint)linked.Labels["end"], slot = load + (uint)linked.Labels["slot"];
                for (int step = 0; step < 8 && state.ProgramCounter != end; step++) core.ExecuteInstruction();
                Assert.Equal(end, state.ProgramCounter);
                if (variant == "Embedded") Assert.Equal(0x247Cu, bus.ReadLong(slot));
                else if (variant == "Value") Assert.Equal(0x81000000u, state.D[3]);
                else if (variant != "Base") Assert.Equal(slot + (variant == "Addend" ? 4u : 0u), state.A[2]);
                if (variant is "Pair" or "Base" or "Separate") Assert.Equal(0x81000000u, state.A[6]);
                int expected = variant switch { "Value" => (flags & 16) | 8, "Embedded" => flags & 16, _ => flags };
                Assert.Equal((ushort)(0x2700 | expected), state.StatusRegister);
                if (compact) peak = Math.Max(peak, state.Cycles);
                else baseline = Math.Max(baseline, state.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} {shape} {after} {peak} {before} {baseline}");
        Assert.InRange(after, 1, bytes);
        Assert.InRange(peak, 1, Math.Min(cycles, baseline));
        int saving = variant is "Pair" or "Separate" || aligned ? 4 : 2;
        Assert.Equal(shorten ? before - saving : before, after);
    }

    [Theory]
    [InlineData("Bss")]
    [InlineData("External")]
    [InlineData("Far")]
    [InlineData("Interior")]
    [InlineData("Span")]
    public void HunkReferencesPreserveSeparateAndAddressedStorage(string shape)
    {
        var a = new M68kAssembler { PreferPcRelativeLoads = true };
        a.Mark("entry");
        a.EmitWord(0x247C);
        a.EmitAddress("slot", external: shape == "External");
        a.EmitWord(0x4E75);
        a.MarkDataStart();
        if (shape == "Far") for (int i = 0; i < 16384; i++) a.EmitWord(0);
        if (shape is "Interior" or "Span") a.EmitAddress("entry", addend: shape == "Span" ? 6 : 4);
        a.MarkWritableDataStart();
        if (shape == "Bss") a.MarkBssStart();
        a.Mark("slot");
        a.EmitLong(0);
        var linked = a.Link(0, new Dictionary<string, uint> { ["slot"] = 0x40000 });
        Assert.Equal(0x247C, BinaryPrimitives.ReadUInt16BigEndian(linked.Bytes));
        Assert.Equal(shape == "External" ? 0x40000u : (uint)linked.Labels["slot"],
            BinaryPrimitives.ReadUInt32BigEndian(linked.Bytes.AsSpan(2)));
        if (shape is "Interior" or "Span")
            Assert.Equal(shape == "Span" ? 6u : 4u,
                BinaryPrimitives.ReadUInt32BigEndian(linked.Bytes.AsSpan(8)));
    }
}
