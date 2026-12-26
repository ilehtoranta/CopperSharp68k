/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kBlendTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("blend", "", true)]
    [InlineData("blend", "live", false)]
    [InlineData("blend", "external", false)]
    [InlineData("blend", "other-cpu", true)]
    [InlineData("blend", "flags", false)]
    [InlineData("blend", "wrong-mask", false)]
    [InlineData("blend", "wrong-op", false)]
    [InlineData("shift", "", true)]
    [InlineData("shift", "live", false)]
    [InlineData("shift", "external", false)]
    [InlineData("shift", "other-cpu", true)]
    [InlineData("shift", "flags", false)]
    [InlineData("shift", "wrong-shift", false)]
    [InlineData("shift", "nonzero", false)]
    [InlineData("palette", "", true)]
    [InlineData("palette", "live", false)]
    [InlineData("palette", "external", false)]
    [InlineData("palette", "other-cpu", true)]
    [InlineData("palette", "flags", false)]
    [InlineData("palette", "wrong-table", false)]
    [InlineData("palette", "wrong-offset", false)]
    [InlineData("add", "", true)]
    [InlineData("add", "live", false)]
    [InlineData("add", "external", false)]
    [InlineData("add", "other-cpu", true)]
    [InlineData("add", "flags", false)]
    [InlineData("add", "wrong-compare", false)]
    [InlineData("add", "nonzero", false)]
    [InlineData("add", "extb", true)]
    [InlineData("add", "word-only", false)]
    [InlineData("add", "wrong-flag", false)]
    [InlineData("add", "unsupported-extb", false)]
    [InlineData("shift", "logical", true)]
    [InlineData("shift", "short-count", false)]
    [InlineData("shift", "wrong-direction", false)]
    public void RequiresExactStreamAndDeadScratch(string pattern, string variant, bool optimized)
    {
        var a = new M68kAssembler();
        void Emit(params int[] words)
        {
            foreach (int word in words) a.EmitWord((ushort)word);
        }
        void Entry()
        {
            if (variant == "external") a.Mark("external");
        }
        void Test(int comparison)
        {
            a.Mark("method:stream:BB1");
            Emit(comparison);
            a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        }
        int mask, wanted, live;
        switch (pattern)
        {
            case "blend":
                Emit(0x0283, 0, 65535, 0x7E00);
                Test(0xBE83);
                Emit(0x1831, 0x7800, 0x2445, 0xD5C7, 0x2046, 0xD1C7, 0x1410, 0x1004, 0xC400);
                Entry();
                Emit(0x2007, 0x2045, 0xD1C0, 0x1210, variant == "wrong-mask" ? 0x1006 : 0x1004,
                    0x4600, 0xC001, variant == "wrong-op" ? 0xC002 : 0x8002, 0x1480, 0x5287);
                a.EmitBranch(M68kCondition.True, "method:stream:BB1");
                (mask, wanted, live) = (0xF1F8, 0xB100, 8);
                break;
            case "shift":
                Emit(0x0283, 0, 65535, variant == "nonzero" ? 0x7801 : 0x7800, 0x7A00);
                a.EmitBranch(M68kCondition.True, "method:stream:BB1");
                a.Mark("method:stream:BB2");
                Emit(0x2005, 0xE588, 0x2831, 0x0800, 0x2005, 0xE588, 0x2448, 0xD5C0,
                    0x2004, variant == "logical" ? 0xE388 : 0xD080, 0x8082, 0x2480);
                Entry();
                if (variant is "logical" or "short-count" or "wrong-direction")
                    Emit(0xE08C, 0xE08C, variant == "wrong-direction" ? 0xE18C : 0xE08C,
                        variant == "short-count" ? 0xEC8C : 0xEE8C, 0x5285);
                else Emit(0x4244, 0x4844, 0xE08C, variant == "wrong-shift" ? 0xEC8C : 0xEE8C, 0x5285);
                Test(0xBA83);
                Emit(0x2404);
                a.EmitBranch(M68kCondition.True, "method:stream:BB2");
                (mask, wanted, live) = (0xF1F8, 0xD180, 16);
                break;
            case "add":
                Emit(0x0284, 0, 65535, variant == "nonzero" ? 0x7401 : 0x7400, 0x91C8);
                a.Mark("method:stream:BB1");
                Emit(0x2008, 0xB084);
                a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
                Emit(0x2008, 0xE588, 0x2C31, 0x0800, 0x2008, 0xE588, 0x2443, 0xD5C0, 0x2012,
                    0x2206, 0xD280, 0x2A01, 0xDA82, 0x2006, 0xB280, 0x55C2);
                bool extb = variant is "extb" or "word-only" or "wrong-flag" or "unsupported-extb";
                if (extb) Emit(variant == "word-only" ? 0x4882 : 0x49C2);
                else Emit(0x4882, 0x48C2);
                Emit(0x4482);
                Entry();
                Emit(0x2001, variant == "wrong-compare" ? 0xBA86 : 0xBA80,
                    variant == "wrong-flag" ? 0x54C0 : 0x55C0);
                if (extb) Emit(0x49C0);
                else Emit(0x4880, 0x48C0);
                Emit(0x4480, 0x8480, 0x2008, 0xE588, 0x2385, 0x0800, 0x5288);
                a.EmitBranch(M68kCondition.True, "method:stream:BB1");
                (mask, wanted, live) = (0xF1F8, 0xD180, 4);
                break;
            default:
                Emit(0x0283, 0, 65535, 0x7200);
                Test(0xB283);
                Emit(0x2444, 0xD5C1, 0x7400, 0x1412, 0x2001, 0xD080, 0x2649, 0xD7C0,
                    0x2002, 0xE880, 0x1030, 0x0800, 0x1680);
                Entry();
                Emit(0x2001, 0xD080, variant == "wrong-offset" ? 0x5480 : 0x5280,
                    0x2649, 0xD7C0, 0x700F, 0xC082, variant == "wrong-table" ? 0x1034 : 0x1030,
                    0x0800, 0x1680, 0x5281);
                a.EmitBranch(M68kCondition.True, "method:stream:BB1");
                (mask, wanted, live) = (0xF1F8, 0x10F0, 8);
                break;
        }
        a.Mark("exit");
        if (variant == "live") live |= 1;
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            variant == "flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        var cpu = variant is "other-cpu" or "extb" or "word-only" or "wrong-flag" or
            "logical" or "short-count" or "wrong-direction" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000;
        a.OptimizeForCpu(cpu);
        output.WriteLine(a.RenderAssembly(cpu));
        Assert.Equal(optimized, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & mask) == wanted));
    }

    [Theory]
    [CpuBudget(46, 4072, 46, 1430, 46, 585, 46, 585, nameof(BlendFixture.BlendByte), 1, "Blend")]
    [CpuBudget(44, 3560, 44, 1238, 44, 521, 44, 521, nameof(BlendFixture.CachedByte), 1, "Cached")]
    [CpuBudget(42, 3048, 46, 1048, 42, 457, 42, 457, nameof(BlendFixture.MaskByte), 1, "Mask")]
    [CpuBudget(42, 3304, 42, 1174, 42, 457, 42, 457, nameof(BlendFixture.MergeByte), 1, "Merge")]
    [CpuBudget(46, 4072, 50, 1432, 46, 585, 46, 585, nameof(BlendFixture.BlendWord), 2, "Blend")]
    [CpuBudget(44, 3560, 48, 1240, 44, 521, 44, 521, nameof(BlendFixture.CachedWord), 2, "Cached")]
    [CpuBudget(42, 3048, 46, 1048, 42, 457, 42, 457, nameof(BlendFixture.MaskWord), 2, "Mask")]
    [CpuBudget(42, 3304, 46, 1176, 42, 457, 42, 457, nameof(BlendFixture.MergeWord), 2, "Merge")]
    [CpuBudget(46, 6120, 46, 1430, 46, 585, 46, 585, nameof(BlendFixture.BlendLong), 4, "Blend")]
    [CpuBudget(44, 5352, 44, 1238, 44, 521, 44, 521, nameof(BlendFixture.CachedLong), 4, "Cached")]
    [CpuBudget(42, 4584, 46, 1048, 42, 457, 42, 457, nameof(BlendFixture.MaskLong), 4, "Mask")]
    [CpuBudget(42, 4968, 42, 1174, 42, 457, 42, 457, nameof(BlendFixture.MergeLong), 4, "Merge")]
    [CpuBudget(36, 2524, 36, 916, 36, 329, 36, 329, nameof(BlendFixture.AddWord), 2, "Add")]
    [CpuBudget(34, 3544, 36, 916, 34, 328, 34, 328, nameof(BlendFixture.AddLong), 4, "Add")]
    [CpuBudget(36, 2524, 36, 916, 36, 329, 36, 329, nameof(BlendFixture.SubWord), 2, "Sub")]
    [CpuBudget(34, 3544, 36, 916, 34, 328, 34, 328, nameof(BlendFixture.SubLong), 4, "Sub")]
    [CpuBudget(34, 2012, 34, 724, 34, 265, 34, 265, nameof(BlendFixture.LeftWord), 2, "Left")]
    [CpuBudget(32, 2776, 32, 723, 32, 264, 32, 264, nameof(BlendFixture.LeftLong), 4, "Left")]
    [CpuBudget(32, 2268, 32, 918, 32, 264, 32, 264, nameof(BlendFixture.RightWord), 2, "Right")]
    [CpuBudget(32, 2910, 32, 918, 32, 264, 32, 264, nameof(BlendFixture.RightLong), 4, "Right")]
    [CpuBudget(38, 3672, 42, 1109, 38, 456, 38, 456, nameof(BlendFixture.ExpandByte), 1, "Expand")]
    [CpuBudget(38, 3672, 42, 1109, 38, 456, 38, 456, nameof(BlendFixture.SwapByte), 1, "Swap")]
    [CpuBudget(48, 4972, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.PaletteByte), 1, "Palette")]
    [CpuBudget(52, 5484, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.PaletteWord), 2, "Palette")]
    [CpuBudget(54, 6760, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.PaletteLong), 4, "Palette")]
    [CpuBudget(48, 4972, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.ReverseByte), 1, "Reverse")]
    [CpuBudget(52, 5484, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.ReverseWord), 2, "Reverse")]
    [CpuBudget(54, 6760, 50, 1496, 48, 458, 48, 458, nameof(BlendFixture.ReverseLong), 4, "Reverse")]
    public void Compiled(M68kCpuTarget cpuTarget, M68kCpuModel model, int bytes, int cycles,
        string name, int width, string op)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(BlendFixture).Assembly.Location,
            EntryPoint = typeof(BlendFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(asm);
        output.WriteLine($"ASM {name} " + string.Join(" ", asm.RenderAssembly(cpuTarget)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x200000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int buffer = 0x40000, table = 0x100000;
        var expected = new byte[bus.Memory.Length];
        bool palette = op is "Palette" or "Reverse";
        bool expand = palette || op is "Expand" or "Swap";
        bool limbs = op is "Add" or "Sub" or "Left" or "Right";
        int bits = width * 8;
        uint mask = uint.MaxValue >> (32 - bits);
        foreach (int count in new[] { 64, 0, 1, 2, 7, 17, 256, 65535 })
        {
            int length = count * (expand ? 1 : width);
            int src = bus.Memory.Length - length;
            Check(count, src, buffer, 0);
            if (count != 64) continue;
            Check(count, src, buffer, 1);
            Check(count, src, buffer, 2);
            Check(count, buffer, buffer, 0);
            Check(count, buffer, buffer + width, 0);
            Check(count, src, table + width, 0);
        }

        void Check(int count, int src, int dst, int pattern)
        {
            int size = count * width * (expand ? 2 : 1);
            int stride = expand ? 1 : width;
            int entries = palette ? 16 : count;
            uint uniform = pattern == 0 ? 0xA5F00F55u : pattern == 1 ? 0 : uint.MaxValue;
            Array.Fill(bus.Memory, (byte)0xBB, dst - 1, size + 2);
            for (int i = 0; i < entries; i++)
                Write(bus.Memory, table + i * width, width, pattern == 0 ? 0x97531E2Du * (uint)i : uniform);
            for (int i = 0; i < count; i++)
            {
                Write(bus.Memory, dst + i * width, width, pattern == 0 ? 0x1234FEDCu + 0x731593u * (uint)i :
                    pattern == 1 ? 0 : mask);
                Write(bus.Memory, src + i * stride, stride, pattern == 0 ? 0x9E3779B9u * (uint)i :
                    i == 0 ? 1u : op is "Add" or "Sub" ? 0u : mask);
            }
            bus.Memory.AsSpan(table, entries * width).CopyTo(expected.AsSpan(table));
            bus.Memory.AsSpan(src, count * stride).CopyTo(expected.AsSpan(src));
            bus.Memory.AsSpan(dst - 1, size + 2).CopyTo(expected.AsSpan(dst - 1));
            uint carry = 0;
            for (int i = 0; i < count; i++)
            {
                uint x = Read(expected, src + i * stride, stride);
                if (expand)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int key = (int)((j == 0) == (op is "Expand" or "Palette") ? x >> 4 : x & 15);
                        uint value = palette ? Read(expected, table + key * width, width) : (uint)key;
                        Write(expected, dst + (2 * i + j) * width, width, value);
                    }
                    continue;
                }
                int at = dst + i * width;
                uint old = Read(expected, at, width);
                if (limbs)
                {
                    ulong result = op switch
                    {
                        "Add" => (ulong)old + x + carry,
                        "Sub" => unchecked((ulong)old - x - carry),
                        "Left" => ((ulong)x << 1) | carry,
                        _ => (x >> 1) | carry
                    };
                    carry = op == "Right" ? (x & 1) << (bits - 1) : (uint)((result >> bits) & 1);
                    Write(expected, at, width, (uint)result);
                }
                else
                {
                    uint m = op == "Mask" ? uniform : Read(expected, table + i * width, width);
                    Write(expected, at, width, (x & m) | (old & ~m));
                }
            }
            bus.WriteLong(0x2000, (uint)src);
            bus.WriteLong(0x2004, 0xABCD0000u | (uint)count);
            bus.WriteLong(0x2008, (uint)dst);
            bus.WriteLong(0x200C, op == "Mask" ? uniform : table);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int i = 0; i < 500 + 100 * count && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(limbs ? carry : (uint)count, cpu.State.D[0]);
            Assert.True(expected.AsSpan(dst - 1, size + 2).SequenceEqual(bus.Memory.AsSpan(dst - 1, size + 2)));
            if (count == 64 && dst == buffer && src != dst && pattern == 0)
            {
                output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} {cpu.State.Cycles}");
                Assert.InRange((long)cpu.State.Cycles, 1, cycles);
            }
        }
    }

    private static uint Read(byte[] data, int at, int width) => width switch
    {
        1 => data[at],
        2 => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)),
        _ => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at))
    };

    private static void Write(byte[] data, int at, int width, uint value)
    {
        if (width == 1) data[at] = (byte)value;
        else if (width == 2) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), (ushort)value);
        else BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), value);
    }
}

public static unsafe class BlendFixture
{
    public static int BlendByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((src[i] & mask[i]) | (dst[i] & ~mask[i]));
        }
        return count;
    }

    public static int CachedByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var m = mask[i];
            dst[i] = (byte)((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MaskByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint m = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MergeByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var old = dst[i];
            dst[i] = (byte)(old ^ ((old ^ src[i]) & mask[i]));
        }
        return count;
    }

    public static int BlendWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((src[i] & mask[i]) | (dst[i] & ~mask[i]));
        }
        return count;
    }

    public static int CachedWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var m = mask[i];
            dst[i] = (ushort)((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MaskWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint m = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MergeWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var old = dst[i];
            dst[i] = (ushort)(old ^ ((old ^ src[i]) & mask[i]));
        }
        return count;
    }

    public static int BlendLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = ((src[i] & mask[i]) | (dst[i] & ~mask[i]));
        }
        return count;
    }

    public static int CachedLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var m = mask[i];
            dst[i] = ((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MaskLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint m = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = ((src[i] & m) | (dst[i] & ~m));
        }
        return count;
    }

    public static int MergeLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var mask = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            var old = dst[i];
            dst[i] = (old ^ ((old ^ src[i]) & mask[i]));
        }
        return count;
    }

    public static int AddWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint value = (uint)dst[i] + src[i] + carry;
            dst[i] = (ushort)value;
            carry = (value >> 16);
        }
        return (int)carry;
    }

    public static int AddLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint a = dst[i], b = src[i];
            uint part = a + b;
            uint value = part + carry;
            carry = (part < a ? 1u : 0u) | (value < part ? 1u : 0u);
            dst[i] = value;
        }
        return (int)carry;
    }

    public static int SubWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint value = (uint)dst[i] - src[i] - carry;
            dst[i] = (ushort)value;
            carry = (value >> 16) & 1;
        }
        return (int)carry;
    }

    public static int SubLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint a = dst[i], b = src[i];
            uint part = a - b;
            uint value = part - carry;
            carry = (a < b ? 1u : 0u) | (part < carry ? 1u : 0u);
            dst[i] = value;
        }
        return (int)carry;
    }

    public static int LeftWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint x = src[i];
            dst[i] = (ushort)((x << 1) | carry);
            carry = x >> 15;
        }
        return (int)carry;
    }

    public static int LeftLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint x = src[i];
            dst[i] = ((x << 1) | carry);
            carry = x >> 31;
        }
        return (int)carry;
    }

    public static int RightWord()
    {
        var src = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint x = src[i];
            dst[i] = (ushort)((x >> 1) | carry);
            carry = (x & 1) << 15;
        }
        return (int)carry;
    }

    public static int RightLong()
    {
        var src = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            uint x = src[i];
            dst[i] = ((x >> 1) | carry);
            carry = (x & 1) << 31;
        }
        return (int)carry;
    }

    public static int ExpandByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = (byte)(v >> 4);
            dst[2 * i + 1] = (byte)(v & 15);
        }
        return count;
    }

    public static int SwapByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        uint carry = 0;
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = (byte)(v & 15);
            dst[2 * i + 1] = (byte)(v >> 4);
        }
        return count;
    }

    public static int PaletteByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v >> 4];
            dst[2 * i + 1] = table[v & 15];
        }
        return count;
    }

    public static int PaletteWord()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v >> 4];
            dst[2 * i + 1] = table[v & 15];
        }
        return count;
    }

    public static int PaletteLong()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v >> 4];
            dst[2 * i + 1] = table[v & 15];
        }
        return count;
    }

    public static int ReverseByte()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v & 15];
            dst[2 * i + 1] = table[v >> 4];
        }
        return count;
    }

    public static int ReverseWord()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v & 15];
            dst[2 * i + 1] = table[v >> 4];
        }
        return count;
    }

    public static int ReverseLong()
    {
        var src = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var table = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            byte v = src[i];
            dst[2 * i] = table[v & 15];
            dst[2 * i + 1] = table[v >> 4];
        }
        return count;
    }
}
