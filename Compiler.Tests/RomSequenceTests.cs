using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class RomSequenceTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(36000, false)]
    [InlineData(0, true)]
    public void SharedCodeUsesTheOriginalStackSlotsAndPreservesFlags(int distance, bool keepInline)
    {
        const uint origin = 0x10000, stack = 0x80000;
        var a = new M68kAssembler { GeneratedCodeSizeOptions = new() { OutlineRomSequences = true } };
        var ranges = new List<(string, string)>();
        for (int n = 0; n < 8; n++)
        {
            var name = $"entry{n}";
            if (keepInline) a.RomBranchIslands.KeepInline.Add(name);
            a.Mark(name);
            a.EmitWord(0x224f); // SP to A1
            a.EmitWord(0x260f); // SP to D3
            a.EmitWord(0x2417); // return address from (SP) to D2
            a.EmitWord(0x202f); a.EmitWord(4); // long at 4(SP) to D0
            a.EmitWord(0x2f40); a.EmitWord(8); // D0 to 8(SP)
            a.EmitWord(0x222f); a.EmitWord(8);
            a.EmitWord(0x41ef); a.EmitWord(12);
            a.EmitWord(0x2081); // D1 to (A0)
            a.EmitWord(0x4e75);
            a.Mark(name + ":end");
            ranges.Add((name, name + ":end"));
        }
        a.GeneratedCodeSizeRanges = ranges;
        for (int i = 0; i < 25000 + distance; i += 2) a.EmitWord(0x4e75);
        int original = a.Offset;
        a.RomBranchIslands.ReserveAfterMethod(a, true);
        a.MarkDataStart();
        var code = a.Link(origin, new Dictionary<string, uint>());
        if (keepInline) Assert.Equal(original, code.Bytes.Length);
        else Assert.True(code.Bytes.Length < original);
        foreach (var (name, _) in ranges)
        {
            var bus = new TestBus(0x100000);
            code.Bytes.CopyTo(bus.Memory, origin);
            bus.WriteLong(stack, 0x1000);
            bus.WriteLong(stack + 4, 0x81234567);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(origin + (uint)code.Labels[name], stack);
            for (int i = 0; i < 18 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(8, cpu.State.StatusRegister & 15);
            Assert.Equal(stack, cpu.State.A[1]);
            Assert.Equal(stack, cpu.State.D[3]);
            Assert.Equal(0x1000u, cpu.State.D[2]);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(stack + 12, cpu.State.A[0]);
            Assert.Equal(0x81234567u, bus.ReadLong(stack + 8));
            Assert.Equal(0x81234567u, bus.ReadLong(stack + 12));
            Assert.Equal(0x81234567u, cpu.State.D[1]);
        }
    }

    [Theory]
    [InlineData(0x2f00)] // MOVE.L D0,-(SP)
    [InlineData(0x201f)] // MOVE.L (SP)+,D0
    [InlineData(0x2e48)] // MOVEA.L A0,SP
    public void StackChangesStayInline(int opcode)
    {
        var a = new M68kAssembler { GeneratedCodeSizeOptions = new() { OutlineRomSequences = true } };
        var ranges = new List<(string, string)>();
        for (int n = 0; n < 8; n++)
        {
            var name = $"entry{n}";
            a.Mark(name);
            for (int i = 0; i < 10; i++) a.EmitWord((ushort)opcode);
            a.EmitWord(0x4e75);
            a.Mark(name + ":end");
            ranges.Add((name, name + ":end"));
        }
        a.GeneratedCodeSizeRanges = ranges;
        for (int i = 0; i < 25000; i += 2) a.EmitWord(0x4e75);
        int original = a.Offset;
        a.RomBranchIslands.ReserveAfterMethod(a, true);
        a.MarkDataStart();
        var code = a.Link(0x10000, new Dictionary<string, uint>());
        Assert.Equal(original, code.Bytes.Length);
    }

    [Fact]
    public void SharedTailCallPreservesTheArgumentsAndOriginalReturnStack()
    {
        const uint origin = 0x10000, stack = 0x80000;
        var a = new M68kAssembler { GeneratedCodeSizeOptions = new() { OutlineRomSequences = true } };
        var ranges = new List<(string, string)>();
        for (int n = 0; n < 8; n++)
        {
            var name = $"entry{n}";
            a.Mark(name);
            a.EmitWord(0x202f); a.EmitWord(4);
            a.EmitCall("method:add");
            a.EmitWord(0x4e75);
            a.Mark(name + ":end");
            ranges.Add((name, name + ":end"));
        }
        a.Mark("method:add");
        a.EmitWord(0xd0af); a.EmitWord(12); // ADD.L 12(SP),D0
        a.EmitWord(0x4e75);
        a.GeneratedCodeSizeRanges = ranges;
        for (int i = 0; i < 25000; i += 2) a.EmitWord(0x4e75);
        a.RomBranchIslands.ReserveAfterMethod(a, true);
        a.MarkDataStart();
        var code = a.Link(origin, new Dictionary<string, uint>());
        Assert.Contains(code.Labels.Keys, label => label.StartsWith("__rom_sequence_"));
        foreach (var (name, _) in ranges)
        {
            var bus = new TestBus(0x100000);
            code.Bytes.CopyTo(bus.Memory, origin);
            bus.WriteLong(stack, 0x1000);
            bus.WriteLong(stack + 4, 17);
            bus.WriteLong(stack + 8, 25);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(origin + (uint)code.Labels[name], stack);
            for (int i = 0; i < 12 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(stack + 4, cpu.State.A[7]);
            Assert.Equal(42u, cpu.State.D[0]);
        }
    }
}
