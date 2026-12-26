/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kLoopKernelTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(28, 2128, 28, 593, 28, 200, 28, 200, nameof(KernelFixture.Totals))]
    [CpuBudget(38, 2156, 40, 599, 38, 205, 38, 205, nameof(KernelFixture.Compound))]
    [CpuBudget(18, 1464, 20, 590, 18, 132, 18, 132, nameof(KernelFixture.Copy))]
    [CpuBudget(18, 1976, 20, 590, 18, 132, 18, 132, nameof(KernelFixture.CopyLong))]
    [CpuBudget(18, 1464, 20, 590, 18, 132, 18, 132, nameof(KernelFixture.CopyWord))]
    [CpuBudget(16, 1196, 16, 458, 16, 132, 16, 132, nameof(KernelFixture.Fill))]
    [CpuBudget(18, 1200, 20, 460, 18, 132, 18, 132, nameof(KernelFixture.FillWord))]
    [CpuBudget(28, 1478, 28, 656, 28, 134, 28, 134, nameof(KernelFixture.Mismatch))]
    [CpuBudget(24, 1206, 24, 525, 24, 133, 24, 133, nameof(KernelFixture.Find))]
    [CpuBudget(40, 1514, 40, 664, 40, 139, 40, 139, nameof(KernelFixture.Runtime))]
    [CpuBudget(30, 1544, 30, 686, 30, 140, 30, 140, nameof(KernelFixture.Uneven))]
    [CpuBudget(50, 1144, 52, 268, 50, 105, 50, 105, nameof(KernelFixture.Escaped))]
    [CpuBudget(18, 536, 20, 158, 18, 36, 18, 36, nameof(KernelFixture.Copy), true)]
    [CpuBudget(18, 1016, 20, 302, 18, 68, 18, 68, nameof(KernelFixture.CopyWord), true)]
    [CpuBudget(20, 404, 20, 124, 20, 36, 20, 36, nameof(KernelFixture.Fill), true)]
    [CpuBudget(20, 756, 20, 236, 20, 68, 20, 68, nameof(KernelFixture.FillWord), true)]
    [CpuBudget(18, 1486, 20, 599, 18, 134, 18, 134, nameof(KernelFixture.CopyTail), true)]
    [CpuBudget(16, 396, 16, 122, 16, 36, 16, 36, nameof(KernelFixture.FillZero), true)]
    public void Kernel(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, bool widen = false)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(KernelFixture).Assembly.Location,
            EntryPoint = typeof(KernelFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = widen ? new() { WidenAlignedRamTransfers = true } : null,
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(cpuTarget));
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        const int source = 0x20000, destination = 0x40000;
        if (entry == nameof(KernelFixture.Escaped))
        {
            Assert.Equal(KernelFixture.Escaped(), Run(source, destination, 0, true));
        }
        else if (entry is nameof(KernelFixture.Totals) or nameof(KernelFixture.Compound))
        {
            foreach (int count in new[] { 0, 1, 64, 13 })
            {
                uint x = 7, y = 3;
                if (entry == nameof(KernelFixture.Compound)) x += (uint)count;
                for (int n = 0; n < count; n++)
                {
                    uint item = unchecked(0xfffffff0u + (uint)n);
                    bus.WriteLong((uint)(source + 4 * n), item);
                    x = unchecked(x + item);
                    y ^= x;
                }
                if (entry == nameof(KernelFixture.Compound)) y = unchecked(y + x);
                Assert.Equal(unchecked(x + y), Run(source, destination, count, count == 64));
            }
        }
        else if (entry is nameof(KernelFixture.Copy) or nameof(KernelFixture.CopyWord) or
            nameof(KernelFixture.CopyLong) or nameof(KernelFixture.Fill) or nameof(KernelFixture.FillWord) or
            nameof(KernelFixture.CopyTail) or nameof(KernelFixture.FillZero))
        {
            int width = entry switch
            {
                nameof(KernelFixture.CopyLong) => 4,
                nameof(KernelFixture.CopyWord) or nameof(KernelFixture.FillWord) => 2,
                _ => 1
            };
            int length = entry == nameof(KernelFixture.CopyTail) ? 65 : 64;
            foreach (int offset in widen ? new[] { 512 } : new[] { 512, width, 0, -width })
            {
                int start = source + (widen ? 2 : width == 1 ? 1 : 0);
                int first = start - 8;
                var actual = bus.Memory.AsSpan(first, 800);
                for (int n = 0; n < actual.Length; n++) actual[n] = (byte)(n * 37 + n / 256);
                var expected = actual.ToArray();
                for (int n = 8; n < 8 + width * length; n++)
                    expected[n + offset] = entry switch
                    {
                        nameof(KernelFixture.Fill) => 0x55,
                        nameof(KernelFixture.FillZero) => 0,
                        nameof(KernelFixture.FillWord) => (byte)(n % 2 == 0 ? 0x12 : 0x34),
                        _ => expected[n]
                    };
                Run(start, start + offset, length, offset == 512);
                Assert.Equal(expected, actual.ToArray());
            }
        }
        else
        {
            int[] counts = entry switch
            {
                nameof(KernelFixture.Runtime) => [64, 0, 1, 32768, 65535],
                nameof(KernelFixture.Uneven) => [67],
                _ => [64]
            };
            foreach (int count in counts)
            foreach (int hit in new[] { -1, 0, count / 2, count - 1 }.Distinct())
            {
                if (hit >= count) continue;
                bus.Memory.AsSpan(source, count).Fill(17);
                bus.Memory.AsSpan(destination, count).Fill(17);
                if (hit >= 0) bus.Memory[source + hit] = 0;
                uint result = Run(count == 0 ? -1 : source, count == 0 ? -1 : destination, count,
                    hit == -1 && count == counts[0]);
                Assert.Equal(unchecked((uint)hit), result);
            }
        }

        uint Run(int from, int to, int count, bool measure)
        {
            bus.WriteLong(0x2000, unchecked((uint)from));
            bus.WriteLong(0x2004, unchecked((uint)to));
            bus.WriteLong(0x2008, (uint)count | 0xdead0000);
            bus.WriteLong(0x80000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x80000);
            for (int n = 0; n < 150000 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (measure)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
            return cpu.State.D[0];
        }
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("live-temp", false)]
    [InlineData("live-cursor", false)]
    [InlineData("same-cursor", false)]
    [InlineData("base-written", false)]
    [InlineData("indexed-value", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void TransferNeedsPrivateCursorsAndStableBases(string guard, bool folded)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7400); // MOVEQ #0,D2
        a.EmitBranch(M68kCondition.True, "method:transfer:BB0002");
        a.Mark("copy");
        a.EmitWord(0x2243); a.EmitWord(0xD3C2); // A1 = D3 + D2
        if (guard == "extra-entry") a.Mark("entry");
        int cursor = guard == "same-cursor" ? 1 : 0;
        int temp = guard == "base-written" ? 4 : 0;
        a.EmitWord((ushort)(0x2044 | cursor << 9));
        a.EmitWord((ushort)(0xD1C2 | cursor << 9));
        a.EmitWord((ushort)(0x1010 | temp << 9 | cursor));
        a.EmitWord((ushort)(0x1280 | (guard == "indexed-value" ? 2 : temp)));
        a.EmitWord(0x5282);
        a.Mark("method:transfer:BB0002");
        a.EmitWord(0x0C82); a.EmitLong(64);
        a.EmitBranch(M68kCondition.LessThan, "copy");
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live-temp" ? 1 : 0), 0,
            (ushort)(guard == "live-cursor" ? 129 : 128), 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(folded, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Opcode == 0x12D8));
    }
}

public static unsafe class KernelFixture
{
    private struct Pair { public uint X, Y; }
    public static uint Escaped()
    {
        Pair state;
        state.X = 7;
        state.Y = 3;
        for (int i = 0; i < 8; i++)
        {
            state.X += state.Y;
            Mutate(ref state.X);
        }
        return state.X;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Mutate(ref uint value) => value ^= 0x1234;

    public static uint Totals()
    {
        Pair state;
        state.X = 7;
        state.Y = 3;
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            state.X += a[i];
            state.Y ^= state.X;
        }
        return state.X + state.Y;
    }

    public static uint Compound()
    {
        Pair state;
        state.X = 7;
        state.Y = 3;
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        state.X += (uint)count;
        for (int i = 0; i < count; i++)
        {
            state.X += a[i];
            state.Y ^= state.X;
        }
        state.Y += state.X;
        return state.X + state.Y;
    }

    public static void Copy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = a[i];
    }

    public static void Fill()
    {
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = 0x55;
    }

    public static void CopyTail()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 65; i++) b[i] = a[i];
    }

    public static void FillZero()
    {
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = 0;
    }

    public static void CopyLong()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = a[i];
    }

    public static void CopyWord()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = a[i];
    }

    public static void FillWord()
    {
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) b[i] = 0x1234;
    }

    public static int Mismatch()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++) if (a[i] != b[i]) return i;
        return -1;
    }

    public static int Find()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        for (int i = 0; i < 64; i++) if (a[i] == 0) return i;
        return -1;
    }

    public static int Uneven()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 67; i++) if (a[i] != b[i]) return i;
        return -1;
    }

    public static int Runtime()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) if (a[i] != b[i]) return i;
        return -1;
    }
}
