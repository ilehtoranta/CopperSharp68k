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

public sealed class M68kStreamUpdateTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("update", "", true)]
    [InlineData("update", "live-cursor", false)]
    [InlineData("update", "wrong-width", false)]
    [InlineData("update", "wrong-store", false)]
    [InlineData("update", "index-source", false)]
    [InlineData("scale", "", true)]
    [InlineData("scale", "live-gain", false)]
    [InlineData("scale", "live-cursor", false)]
    [InlineData("scale", "same-base", false)]
    [InlineData("scale", "wrong-shift", false)]
    [InlineData("scale", "wrong-store", false)]
    [InlineData("reverse", "", true)]
    [InlineData("reverse", "live-index", false)]
    [InlineData("reverse", "live-cursor", false)]
    [InlineData("reverse", "live-temp", false)]
    [InlineData("reverse", "wide-count", false)]
    [InlineData("reverse", "other-cpu", true)]
    [InlineData("reverse", "extra-entry", false)]
    public void RequiresSafeOperands(string kind, string guard, bool fold)
    {
        var a = new M68kAssembler();
        bool reverse = kind == "reverse";
        if (guard != "wide-count") { a.EmitWord(0x0285); a.EmitLong(65535); }
        a.EmitWord(reverse ? (ushort)0x5385 : (ushort)0x7400); // SUBQ.L #1,D5 or MOVEQ #0,D2
        a.Mark("test");
        a.EmitWord(reverse ? (ushort)0x4A85 : (ushort)0xB485); // TST.L D5 or CMP.L D5,D2
        a.EmitBranch(reverse ? M68kCondition.LessThan : M68kCondition.GreaterOrEqual, "exit");
        if (reverse)
        {
            a.EmitWord(0x2243); a.EmitWord(0xD3C5); // destination D3 + D5
            if (guard == "extra-entry") a.Mark("external");
            a.EmitWord(0x2044); a.EmitWord(0xD1C5); // source D4 + D5
            a.EmitWord(0x1010); a.EmitWord(0x1280);
        }
        else
        {
            a.EmitWord(0x2002); a.EmitWord(0xD080); // D0 = 2 * D2
            if (kind == "update")
            {
                a.EmitWord(0x2044); a.EmitWord(0xD1C0); a.EmitWord(0x3010);
                a.EmitWord(guard == "index-source" ? (ushort)0xB540 : (ushort)0xB740);
                a.EmitWord(guard == "wrong-width" ? (ushort)0x1080 :
                    guard == "wrong-store" ? (ushort)0x3280 : (ushort)0x3080);
            }
            else
            {
                a.EmitWord(0x2648); a.EmitWord(0xD7C0); // destination A0 + D0
                a.EmitWord(0x2002); a.EmitWord(0xD080);
                a.EmitWord(guard == "same-base" ? (ushort)0x3030 : (ushort)0x3031);
                a.EmitWord(0x0800); // MOVE.W (An,D0.L),D0
                a.EmitWord(0x48C0); a.EmitWord(0x48C3); a.EmitWord(0xC1C3);
                a.EmitWord(guard == "wrong-shift" ? (ushort)0xE080 : (ushort)0x4840);
                a.EmitWord(0x48C0);
                a.EmitWord(guard == "wrong-store" ? (ushort)0x3681 : (ushort)0x3680);
            }
        }
        a.EmitWord(reverse ? (ushort)0x5385 : (ushort)0x5282);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        int live = guard switch { "live-gain" => 8, "live-index" => 32, "live-temp" => 1, _ => 0 };
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, (ushort)(guard == "live-cursor" ? 129 : 128),
            128, M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    private static M68kCompilationResult Compile(string entry, bool ram = false, M68kCpuTarget cpuTarget = M68kCpuTarget.M68000) =>
        AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(StreamUpdateFixture).Assembly.Location,
            EntryPoint = typeof(StreamUpdateFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = ram ? new() { FoldNativeRamUpdates = true } : null,
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });

    [Fact]
    public void SignedHighWordPreservesTheFullResult()
    {
        var image = Compile(nameof(StreamUpdateFixture.HighWord));
        var bus = new TestBus(0x110000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        foreach (int value in new[] { int.MinValue, -65537, -65536, -1, 0, 65535, 65536, int.MaxValue })
        {
            bus.WriteLong(0x2000, (uint)value);
            bus.WriteLong(0x100000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 32 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(value >> 16, (int)cpu.State.D[0]);
        }
    }

    [Theory]
    [CpuBudget(30, 2004, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.Xor))]
    [CpuBudget(28, 2768, 32, 724, 28, 262, 28, 262, nameof(StreamUpdateFixture.Add))]
    [CpuBudget(30, 2004, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.Subtract))]
    [CpuBudget(24, 1980, 24, 717, 24, 261, 24, 261, nameof(StreamUpdateFixture.FixedOr))]
    [CpuBudget(30, 2004, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.And))]
    [CpuBudget(24, 2752, 28, 721, 24, 261, 24, 261, nameof(StreamUpdateFixture.Increment))]
    [CpuBudget(36, 4836, 64, 3418, 62, 1163, 62, 1163, nameof(StreamUpdateFixture.Scale))]
    [CpuBudget(36, 5604, 38, 2262, 36, 328, 36, 328, nameof(StreamUpdateFixture.UnsignedScale))]
    [CpuBudget(28, 4808, 58, 3478, 58, 1160, 56, 1225, nameof(StreamUpdateFixture.FixedScale))]
    [CpuBudget(34, 1644, 36, 663, 34, 139, 34, 139, nameof(StreamUpdateFixture.ReverseCopy))]
    [CpuBudget(36, 1652, 40, 666, 36, 140, 36, 140, nameof(StreamUpdateFixture.ReverseWords))]
    [CpuBudget(36, 2168, 40, 669, 36, 140, 36, 140, nameof(StreamUpdateFixture.ReverseLongs))]
    [CpuBudget(34, 1768, 38, 603, 34, 140, 34, 140, nameof(StreamUpdateFixture.ReverseSum))]
    [CpuBudget(30, 1500, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.Xor), true)]
    [CpuBudget(24, 2000, 32, 724, 28, 262, 28, 262, nameof(StreamUpdateFixture.Add), true)]
    [CpuBudget(30, 1500, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.Subtract), true)]
    [CpuBudget(22, 1472, 24, 717, 24, 261, 24, 261, nameof(StreamUpdateFixture.FixedOr), true)]
    [CpuBudget(30, 1500, 32, 723, 30, 263, 30, 263, nameof(StreamUpdateFixture.And), true)]
    [CpuBudget(20, 1984, 28, 721, 24, 261, 24, 261, nameof(StreamUpdateFixture.Increment), true)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, bool ram = false)
    {
        var image = Compile(entry, ram, cpuTarget);
        var a = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            a.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(a.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x110000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int left = 0x20000, right = 0xb0000;
        bool fixedLength = entry.StartsWith("Fixed", StringComparison.Ordinal);
        bool scale = entry.EndsWith("Scale", StringComparison.Ordinal);
        bool reverse = entry.StartsWith("Reverse", StringComparison.Ordinal);
        int width = entry switch
        {
            nameof(StreamUpdateFixture.Subtract) or nameof(StreamUpdateFixture.ReverseCopy) => 1,
            nameof(StreamUpdateFixture.Add) or nameof(StreamUpdateFixture.Increment)
                or nameof(StreamUpdateFixture.ReverseLongs) or nameof(StreamUpdateFixture.ReverseSum) => 4,
            _ => 2
        };
        foreach (int count in fixedLength ? new[] { 64 } : new[] { 64, 0, 1, 13, 32768, 65535 })
        {
            bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : left);
            int target = count == 13 ? left + width : right;
            bus.WriteLong(0x2004, count == 0 ? uint.MaxValue : (uint)target);
            bus.WriteLong(0x2008, 0xdead0000u | (uint)count);
            uint k = count switch { 1 => 0x8000, 13 => 0x7fff, 32768 => 0xffff, _ => 0xfedc80ff };
            bus.WriteLong(0x200c, k);
            bus.WriteLong(0x100000, 0x1000);
            for (int i = 0; i < 4 * count; i++) bus.Memory[left + i] = (byte)(13 * i + 71);
            if (count == 1) bus.WriteWord(left, 0x8000);
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            uint sum = 0;
            for (int n = 0; n < count; n++)
            {
                int i = reverse ? count - n - 1 : n;
                uint src = (uint)(left + width * i), dst = (uint)(target + width * i);
                switch (entry)
                {
                    case nameof(StreamUpdateFixture.Xor):
                        expected.WriteWord(src, (ushort)(expected.ReadWord(src) ^ k)); break;
                    case nameof(StreamUpdateFixture.And):
                        expected.WriteWord(src, (ushort)(expected.ReadWord(src) & k)); break;
                    case nameof(StreamUpdateFixture.FixedOr):
                        expected.WriteWord(src, (ushort)(expected.ReadWord(src) | k)); break;
                    case nameof(StreamUpdateFixture.Add):
                        expected.WriteLong(src, unchecked(expected.ReadLong(src) + k)); break;
                    case nameof(StreamUpdateFixture.Increment):
                        expected.WriteLong(src, unchecked(expected.ReadLong(src) + 1)); break;
                    case nameof(StreamUpdateFixture.Subtract):
                        expected.Memory[src] = (byte)(expected.Memory[src] - k); break;
                    case nameof(StreamUpdateFixture.Scale):
                    case nameof(StreamUpdateFixture.FixedScale):
                        expected.WriteWord(dst, (ushort)(((short)expected.ReadWord(src) * (short)k) >> 16)); break;
                    case nameof(StreamUpdateFixture.UnsignedScale):
                        expected.WriteWord(dst, (ushort)((expected.ReadWord(src) * (uint)(ushort)k) >> 16)); break;
                    case nameof(StreamUpdateFixture.ReverseSum):
                        sum = unchecked(sum + expected.ReadLong(src)); break;
                    case nameof(StreamUpdateFixture.ReverseCopy):
                    case nameof(StreamUpdateFixture.ReverseWords):
                    case nameof(StreamUpdateFixture.ReverseLongs):
                        Array.Copy(expected.Memory, src, expected.Memory, dst, width); break;
                    default: throw new InvalidOperationException();
                }
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x100000);
            for (int n = 0; n < 8000 + 32 * count && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (entry == nameof(StreamUpdateFixture.ReverseSum)) Assert.Equal(sum, cpu.State.D[0]);
            Assert.True(expected.Memory.AsSpan(left - 4, width * count + 12)
                .SequenceEqual(bus.Memory.AsSpan(left - 4, width * count + 12)), $"Source, count {count}");
            if (scale || reverse)
                Assert.True(expected.Memory.AsSpan(target - 4, width * count + 8)
                    .SequenceEqual(bus.Memory.AsSpan(target - 4, width * count + 8)), $"Destination, count {count}");
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry} RAM={ram} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }
}

public static unsafe class StreamUpdateFixture
{
    public static int HighWord() => (int)APTR.ReadUInt32((APTR)0x2000, 0) >> 16;

    public static void Xor()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var k = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i] ^= k;
    }

    public static void Add()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var k = (uint)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i] += k;
    }

    public static void Subtract()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var k = (byte)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i] -= k;
    }

    public static void FixedOr()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var k = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < 64; i++) a[i] |= k;
    }

    public static void And()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var k = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i] &= k;
    }

    public static void Increment()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) a[i]++;
    }

    public static void Scale()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        var k = (short)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) b[i] = (short)((a[i] * k) >> 16);
    }

    public static void UnsignedScale()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var k = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++) b[i] = (ushort)((uint)(a[i] * k) >> 16);
    }

    public static void FixedScale()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        var k = (short)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < 64; i++) b[i] = (short)((a[i] * k) >> 16);
    }

    public static void ReverseCopy()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = count - 1; i >= 0; i--) b[i] = a[i];
    }

    public static void ReverseWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = count - 1; i >= 0; i--) b[i] = a[i];
    }

    public static void ReverseLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = count - 1; i >= 0; i--) b[i] = a[i];
    }

    public static uint ReverseSum()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2008, 0);
        uint sum = 0;
        for (int i = count - 1; i >= 0; i--) sum += a[i];
        return sum;
    }
}
