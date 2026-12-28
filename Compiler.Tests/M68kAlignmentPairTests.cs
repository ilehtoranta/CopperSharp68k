/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using Copper68k;
using CopperSharp.Compiler.Backend;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kAlignmentPairTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "AlignPairLoadFirst")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "AlignPairGuardFirst")]
    [CpuBudget(142, 820, 144, 139, 142, 68, 142, 68, "AlignPairFar")]
    [CpuBudget(14, 52, 16, 11, 14, 4, 14, 4, "AlignPairInside")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "AlignPairAnchored")]
    [CpuBudget(134, 780, 134, 131, 134, 65, 134, 65, "AlignPairLastShort")]
    public void GuardAndLoadShareAnAlignmentRegion(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool aligned = target == M68kCpuTarget.M68020;
        bool first = shape == "AlignPairGuardFirst";
        bool distant = shape == "AlignPairFar";
        bool entry = shape == "AlignPairInside", anchor = shape == "AlignPairAnchored";
        int stores = distant ? 65 : shape == "AlignPairLastShort" ? 62 : 1;
        long baseline = 0, peak = 0;
        int original = 0, size = 0;
        foreach (bool compact in new[] { false, true })
        {
            // Exercise the final layout on the same instruction stream,
            // independent of earlier branch and register optimizations.
            var a = new M68kAssembler { PreferPcRelativeLoads = compact };
            a.OptimizeForCpu(target);
            void Guard()
            {
                a.Mark("guard");
                if (anchor) a.MarkAnalysisAnchor("measure");
                a.EmitBranch(M68kCondition.Equal, "exit");
            }
            if (first) Guard();
            a.Mark("load");
            a.EmitWord(0x2C79); // MOVEA.L slot,A6
            if (entry) a.Mark("visible");
            a.EmitAddress("slot");
            if (!first) Guard();
            a.EmitWord(0x22C0); // MOVE.L D0,(A1)+
            a.Mark("loop");
            if (aligned) a.RequestLongAlignment("loop");
            for (int i = 0; i < stores; i++) a.EmitWord(0x22C0);
            a.Mark("exit");
            a.EmitWord(0x4E75);
            a.MarkDataStart();
            a.MarkWritableDataStart();
            a.Mark("slot");
            a.EmitLong(0x13572468);
            var linked = a.Link(0, new Dictionary<string, uint>());
            Assert.Equal(linked.Bytes, a.Link(0, new Dictionary<string, uint>()).Bytes);
            if (aligned) Assert.Equal(0, linked.Labels["loop"] & 3);
            bool shorter = compact && !entry && !(aligned && distant);
            Assert.Equal(shorter ? 0 : 1, linked.Relocations.Count);
            int guard = linked.Labels["guard"];
            Assert.Equal(!distant && (!aligned || shorter), linked.Bytes[guard + 1] != 0);
            if (anchor) Assert.Equal(guard, a.AnalysisAnchors["measure"]);
            if (entry) Assert.Equal(linked.Labels["load"] + 2, linked.Labels["visible"]);
            if (compact) size = linked.Labels["exit"] + 2;
            else original = linked.Labels["exit"] + 2;
            foreach (uint load in new uint[] { 0x10000, 0x20000 })
            foreach (bool taken in new[] { false, true })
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
                state.StatusRegister = (ushort)(taken ? 0x2714 : 0x2710);
                state.D[0] = 0x8ACE0001;
                state.A[1] = 0x4000;
                state.A[6] = 0xABCDEF;
                uint exit = load + (uint)linked.Labels["exit"];
                for (int step = 0; step < 80 && state.ProgramCounter != exit; step++) core.ExecuteInstruction();
                Assert.Equal(exit, state.ProgramCounter);
                Assert.Equal(first && taken ? 0xABCDEFu : 0x13572468u, state.A[6]);
                Assert.Equal(taken ? 0x4000u : (uint)(0x4000 + 4 * (stores + 1)), state.A[1]);
                Assert.Equal((ushort)(taken ? 0x2714 : 0x2718), state.StatusRegister);
                if (compact) peak = Math.Max(peak, state.Cycles);
                else baseline = Math.Max(baseline, state.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} {shape} {size} {peak} {original} {baseline}");
        Assert.InRange(size, 1, Math.Min(bytes, original));
        Assert.InRange(peak, 1, Math.Min(cycles, baseline));
    }

    [Theory]
    [InlineData("Entry")]
    [InlineData("Displacement")]
    [InlineData("Callback")]
    [InlineData("Fallthrough")]
    [InlineData("Limit")]
    [InlineData("Alignment")]
    public void PaddingMayOnlyMoveBehindAReturn(string shape)
    {
        var a = new M68kAssembler();
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        a.Mark("method:first");
        a.EmitBsr("method:second");
        int boundary = shape == "Limit" ? 128 : 8;
        int tail = shape == "Displacement" ? 4 : 2;
        while (a.Offset < boundary + 2 - tail) a.EmitWord(0x4E71);
        if (tail == 4) a.EmitWord(0x303C); // MOVE.W #$4E75,D0
        a.EmitWord(shape == "Fallthrough" ? (ushort)0x4E71 : (ushort)0x4E75);
        a.MarkAnalysisAnchor("method:first:BB0000:end");
        a.Mark("method:first:end");
        a.Mark("method:second");
        if (shape == "Alignment") a.RequestLongAlignment("method:second");
        if (shape == "Callback") a.MarkReturnAddress("resume");
        a.EmitWord(0x2601); // MOVE.L D1,D3
        a.Mark("method:second:BB0000");
        a.RequestLongAlignment("method:second:BB0000");
        a.EmitWord(0x2003);
        a.EmitWord(0x4E75);
        a.Mark("method:second:end");
        var linked = a.Link(0, new Dictionary<string, uint>());
        Assert.Equal(linked.Bytes, a.Link(0, new Dictionary<string, uint>()).Bytes);
        int start = linked.Labels["method:second"];
        int header = linked.Labels["method:second:BB0000"];
        Assert.Equal(0, header & 3);
        Assert.Equal(0x2601, BinaryPrimitives.ReadUInt16BigEndian(linked.Bytes.AsSpan(start)));
        int displacement = linked.Bytes[1] != 0 ? (sbyte)linked.Bytes[1] :
            BinaryPrimitives.ReadInt16BigEndian(linked.Bytes.AsSpan(2));
        Assert.Equal(start, 2 + displacement);
        int finish = boundary + (linked.Bytes[1] == 0 ? 2 : 0);
        Assert.Equal(finish, a.AnalysisAnchors["method:first:BB0000:end"]);
        Assert.Equal(shape == "Alignment" ? start : finish, linked.Labels["method:first:end"]);
        Assert.Equal(shape == "Entry" ? 2 : 4, header - start);
        if (shape == "Callback") Assert.Equal(start, linked.Labels["resume"]);
    }

    [Theory]
    [CpuBudget(16, 38, 16, 10, 16, 4, 16, 4, "ExitPairDifferent")]
    [CpuBudget(16, 38, 16, 10, 16, 4, 16, 4, "ExitPairSame")]
    [CpuBudget(132, 1560, 132, 202, 132, 194, 132, 194, "ExitPairBack")]
    [CpuBudget(136, 1588, 136, 206, 136, 197, 136, 197, "ExitPairFarBack")]
    [CpuBudget(132, 1560, 136, 203, 132, 194, 132, 194, "ExitPairBss")]
    public void ShortBranchesStayInRangeAcrossLoopHeaders(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        bool back = shape is "ExitPairBack" or "ExitPairFarBack" or "ExitPairBss";
        bool same = shape == "ExitPairSame", far = shape == "ExitPairFarBack", bss = shape == "ExitPairBss";
        long peak = 0, baseline = 0;
        int original = 0, size = 0;
        foreach (bool optimize in new[] { false, true })
        {
            var a = new M68kAssembler();
            if (optimize) a.OptimizeForCpu(target);
            int adds = far ? 63 : 62;
            if (back)
            {
                a.EmitWord(0x7003);
                a.Mark("repeat");
                a.EmitWord(0x5281); // ADDQ.L #1,D1
                a.Mark("head");
                for (int i = 1; i < adds; i++) a.EmitWord(0x5281);
                a.EmitWord(0x5380); // SUBQ.L #1,D0
                a.Mark("branch");
                a.EmitBranch(M68kCondition.NotEqual, "repeat");
            }
            else
            {
                a.Mark("branch");
                a.EmitBranch(M68kCondition.Equal, "first");
                a.EmitBranch(M68kCondition.Minus, same ? "first" : "second");
                a.Mark("head");
                a.EmitWord(0x7001);
                a.EmitWord(0x4E75);
                a.Mark("first");
                a.EmitWord(0x7002);
                a.EmitWord(0x4E75);
                a.Mark("second");
                a.EmitWord(0x7003);
            }
            if (target == M68kCpuTarget.M68020) a.RequestLongAlignment("head");
            a.EmitWord(0x4E75);
            a.Mark("end");
            if (bss)
            {
                a.MarkDataStart();
                a.MarkWritableDataStart();
                a.MarkBssStart();
                a.Mark("storage");
                a.EmitLong(0);
            }
            var linked = a.Link(0, new Dictionary<string, uint>());
            if (bss) Assert.Equal(0, linked.Labels["storage"] & 3);
            if (target == M68kCpuTarget.M68020)
            {
                Assert.Equal(0, linked.Labels["head"] & 3);
                Assert.Equal(optimize && !far && !bss, linked.Bytes[linked.Labels["branch"] + 1] != 0);
            }
            if (optimize) size = linked.Labels["end"];
            else original = linked.Labels["end"];
            foreach (int flags in new[] { 0, 4, 8, 12 })
            {
                var bus = new TestBus();
                linked.Bytes.CopyTo(bus.Memory.AsSpan(0x10000));
                bus.WriteLong(0x80000, 0x200);
                using var core = M68kCoreFactory.Default.Create(model, bus);
                core.Reset(0x10000, 0x80000);
                var state = core.State;
                state.StatusRegister = (ushort)(0x2700 | flags);
                state.D[1] = 0;
                for (int step = 0; step < 240 && state.ProgramCounter != 0x200; step++) core.ExecuteInstruction();
                Assert.Equal(0x200u, state.ProgramCounter);
                Assert.Equal(0x80004u, state.A[7]);
                Assert.Equal(back ? 0u : flags == 0 ? 1u : flags == 8 && !same ? 3u : 2u, state.D[0]);
                Assert.Equal(back ? (uint)(3 * adds) : 0u, state.D[1]);
                if (optimize) peak = Math.Max(peak, state.Cycles);
                else baseline = Math.Max(baseline, state.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} {shape} {size} {peak} {original} {baseline}");
        Assert.InRange(size, 1, Math.Min(bytes, original));
        Assert.InRange(peak, 1, Math.Min(cycles, baseline));
    }
}
