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

public sealed class M68kTransformTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(20, 1984, 20, 526, 20, 133, 20, 133, nameof(TransformFixture.Negate), true)]
    [CpuBudget(20, 1984, 20, 526, 20, 133, 20, 133, nameof(TransformFixture.Invert), true)]
    [CpuBudget(24, 2624, 24, 718, 24, 261, 24, 261, nameof(TransformFixture.Invert), false)]
    [CpuBudget(32, 3168, 36, 855, 32, 263, 32, 263, nameof(TransformFixture.Add), false)]
    [CpuBudget(32, 3168, 36, 855, 32, 263, 32, 263, nameof(TransformFixture.Sub), false)]
    [CpuBudget(34, 3552, 38, 919, 34, 327, 34, 327, nameof(TransformFixture.Xor), false)]
    public void Transform(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, bool ram)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(TransformFixture).Assembly.Location,
            EntryPoint = typeof(TransformFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = ram ? new() { FoldNativeRamUpdates = true } : null,
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(cpuTarget));

        M68kBudgetChecks.AssertAllocation(image);
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x101000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const uint aBase = 0x20000, bBase = 0x60000;
        foreach (int count in new[] { 64, 0, 1, 13, 65535 })
        {
            uint dest = entry is nameof(TransformFixture.Negate) or nameof(TransformFixture.Invert)
                ? aBase : count == 13 ? aBase + 4 : 0xa0000u;
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : aBase);
            bus.WriteLong(0x2004, count == 0 ? uint.MaxValue : bBase);
            bus.WriteLong(0x2008, count == 0 ? uint.MaxValue : dest);
            bus.WriteLong(0x200c, 0xdead0000u | (uint)count);
            bus.WriteLong(0x100000, 0x1000);
            for (uint i = 0; i < count; i++)
            {
                bus.WriteLong(aBase + i * 4, unchecked(0x80000000u + i * 0x87654321u));
                bus.WriteLong(bBase + i * 4, 0xfffffff0u - i);
            }
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            for (uint i = 0; i < count; i++)
            {
                uint x = expected.ReadLong(aBase + 4 * i), y = expected.ReadLong(bBase + 4 * i);
                expected.WriteLong(dest + 4 * i, unchecked(entry switch
                {
                    nameof(TransformFixture.Negate) => 0u - x,
                    nameof(TransformFixture.Invert) => ~x,
                    nameof(TransformFixture.Add) => x + y,
                    nameof(TransformFixture.Sub) => x - y,
                    nameof(TransformFixture.Xor) => x ^ y,
                    _ => throw new InvalidOperationException()
                }));
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 8000 + 24 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.True(expected.Memory.AsSpan(0x1fffc, 0xc0010).SequenceEqual(bus.Memory.AsSpan(0x1fffc, 0xc0010)));
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
}

public static unsafe class TransformFixture
{
    public static void Negate()
    {
        var a = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) a[i] = -a[i];
    }

    public static void Invert()
    {
        var a = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) a[i] = ~a[i];
    }

    public static void Add()
    {
        var a = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (int*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = a[i] + b[i];
    }

    public static void Sub()
    {
        var a = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (int*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = a[i] - b[i];
    }

    public static void Xor()
    {
        var a = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (int*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = a[i] ^ b[i];
    }
}
