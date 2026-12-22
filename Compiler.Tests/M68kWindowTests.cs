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

public sealed class M68kWindowTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(54, 3156, 62, 875, 58, 352, 58, 352, nameof(WindowFixture.RollByte), 1, "sum", 8)]
    [CpuBudget(52, 3368, 58, 932, 56, 375, 56, 375, nameof(WindowFixture.RollWord), 2, "sum", 4)]
    [CpuBudget(48, 2704, 54, 760, 52, 239, 52, 239, nameof(WindowFixture.RollSigned), -2, "sum", 8)]
    [CpuBudget(46, 3124, 54, 813, 50, 254, 50, 254, nameof(WindowFixture.RollLong), 4, "sum", 4)]
    [CpuBudget(36, 2668, 42, 753, 40, 234, 40, 234, nameof(WindowFixture.FixedRoll), -2, "sum", 8)]
    [CpuBudget(58, 4164, 66, 1099, 62, 464, 62, 464, nameof(WindowFixture.AverageByte), 1, "avg", 8)]
    [CpuBudget(52, 3712, 58, 984, 56, 351, 56, 351, nameof(WindowFixture.AverageSigned), -2, "avg", 8)]
    [CpuBudget(56, 4328, 62, 1172, 60, 495, 60, 495, nameof(WindowFixture.AverageWord), 2, "avg", 4)]
    [CpuBudget(52, 3936, 58, 984, 56, 351, 56, 351, nameof(WindowFixture.AverageLong), 4, "avg", 8)]
    [CpuBudget(44, 3568, 50, 988, 48, 396, 48, 396, nameof(WindowFixture.NextSum), 1, "next", 8)]
    [CpuBudget(38, 3052, 46, 861, 42, 267, 42, 267, nameof(WindowFixture.NextSigned), -2, "next", 4)]
    [CpuBudget(48, 4720, 54, 1244, 52, 524, 52, 524, nameof(WindowFixture.NextAverage), 1, "nextavg", 8)]
    [CpuBudget(54, 4088, 58, 1170, 54, 493, 54, 493, nameof(WindowFixture.NarrowByte), 1, "narrow", 4)]
    [CpuBudget(52, 3488, 58, 984, 56, 351, 56, 351, nameof(WindowFixture.NarrowWord), -2, "narrow", 8)]
    [CpuBudget(52, 4456, 54, 1368, 52, 588, 52, 588, nameof(WindowFixture.SmoothByte), 1, "smooth", 3)]
    [CpuBudget(52, 5352, 58, 1436, 54, 589, 54, 589, nameof(WindowFixture.SmoothWord), 2, "smooth", 3)]
    [CpuBudget(56, 6116, 60, 1817, 58, 780, 58, 780, nameof(WindowFixture.SmoothSigned), -2, "smooth", 3)]
    [CpuBudget(54, 4396, 58, 1350, 54, 580, 54, 580, nameof(WindowFixture.CenterByte), 1, "center", 3)]
    [CpuBudget(40, 4420, 42, 1361, 40, 583, 40, 583, nameof(WindowFixture.FixedSmooth), 1, "smooth", 3)]
    [CpuBudget(40, 3040, 42, 1046, 40, 330, 40, 330, nameof(WindowFixture.ThreeByte), 1, "three", 3)]
    [CpuBudget(40, 3040, 46, 1050, 42, 331, 42, 331, nameof(WindowFixture.ThreeWord), 2, "three", 3)]
    [CpuBudget(56, 5224, 58, 1560, 56, 652, 56, 652, nameof(WindowFixture.FourByte), 1, "four", 4)]
    [CpuBudget(56, 6120, 62, 1628, 58, 653, 58, 653, nameof(WindowFixture.FourWord), 2, "four", 4)]
    [CpuBudget(62, 7140, 66, 2137, 64, 908, 64, 908, nameof(WindowFixture.FourSigned), -2, "four", 4)]
    [CpuBudget(44, 5188, 46, 1553, 44, 647, 44, 647, nameof(WindowFixture.FixedFour), 1, "four", 4)]
    [CpuBudget(24, 260, 36, 170, 34, 85, 34, 85, nameof(WindowFixture.PackByte), 1, "msb", 8)]
    [CpuBudget(24, 468, 36, 330, 34, 165, 34, 165, nameof(WindowFixture.PackWord), 1, "msb", 16)]
    [CpuBudget(24, 1012, 36, 650, 34, 325, 34, 325, nameof(WindowFixture.PackLong), 1, "msb", 32)]
    [CpuBudget(22, 288, 40, 178, 36, 93, 36, 93, nameof(WindowFixture.PackLow), 1, "lsb", 8)]
    [CpuBudget(24, 340, 44, 210, 40, 109, 40, 109, nameof(WindowFixture.PackBit), 1, "bit", 8)]
    [CpuBudget(30, 1996, 46, 1238, 42, 651, 42, 651, nameof(WindowFixture.PackCount), 1, "msb", 0)]
    [CpuBudget(28, 2248, 50, 1302, 44, 715, 44, 715, nameof(WindowFixture.PackLowCount), 1, "lsb", 0)]
    [CpuBudget(26, 304, 40, 188, 36, 85, 36, 85, nameof(WindowFixture.InsertByte), 1, "insert", 8)]
    [CpuBudget(28, 304, 32, 97, 32, 48, 32, 48, nameof(WindowFixture.UnpackByte), 1, "unpack", 8)]
    [CpuBudget(28, 544, 32, 177, 32, 88, 32, 88, nameof(WindowFixture.UnpackWord), 1, "unpack", 16)]
    [CpuBudget(28, 1152, 32, 337, 32, 168, 32, 168, nameof(WindowFixture.UnpackLong), 1, "unpack", 32)]
    [CpuBudget(26, 332, 28, 111, 26, 45, 26, 45, nameof(WindowFixture.ExpandLow), 1, "expand", 8)]
    [CpuBudget(38, 2400, 40, 790, 38, 330, 38, 330, nameof(WindowFixture.ExpandCount), 1, "expand", 0)]
    [CpuBudget(26, 304, 26, 102, 26, 38, 26, 38, nameof(WindowFixture.ExpandMask), 1, "expandmask", 8)]
    [CpuBudget(56, 3708, 60, 1121, 56, 591, 56, 591, nameof(WindowFixture.SmoothByte), 1, "smooth", 3, true)]
    [CpuBudget(56, 4604, 60, 1185, 58, 592, 58, 592, nameof(WindowFixture.SmoothWord), 2, "smooth", 3, true)]
    [CpuBudget(58, 4860, 62, 1315, 60, 656, 60, 656, nameof(WindowFixture.SmoothSigned), -2, "smooth", 3, true)]
    [CpuBudget(58, 3660, 60, 1103, 58, 583, 58, 583, nameof(WindowFixture.CenterByte), 1, "center", 3, true)]
    [CpuBudget(44, 3672, 44, 1110, 44, 586, 44, 586, nameof(WindowFixture.FixedSmooth), 1, "smooth", 3, true)]
    [CpuBudget(46, 2800, 48, 924, 40, 330, 40, 330, nameof(WindowFixture.ThreeByte), 1, "three", 3, true)]
    [CpuBudget(46, 2800, 52, 928, 48, 461, 48, 461, nameof(WindowFixture.ThreeWord), 2, "three", 3, true)]
    [CpuBudget(62, 3976, 66, 1189, 56, 652, 56, 652, nameof(WindowFixture.FourByte), 1, "four", 4, true)]
    [CpuBudget(62, 4872, 66, 1253, 64, 658, 64, 658, nameof(WindowFixture.FourWord), 2, "four", 4, true)]
    [CpuBudget(64, 5128, 68, 1384, 66, 722, 66, 722, nameof(WindowFixture.FourSigned), -2, "four", 4, true)]
    [CpuBudget(50, 3940, 50, 1178, 44, 647, 44, 647, nameof(WindowFixture.FixedFour), 1, "four", 4, true)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string name, int width, string operation, int span, bool reuse = false)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(WindowFixture).Assembly.Location,
            EntryPoint = typeof(WindowFixture).FullName + "::" + name, IncludedExportNames = [],
            CodeSizeOptimizations = new() { ReuseSlidingWindowLoads = reuse },
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x100000);
        var expected = new byte[bus.Memory.Length];
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int buffer = 0x20000, target = 0x80000;
        bool rolling = operation is "sum" or "avg" or "next" or "nextavg" or "narrow";
        bool pack = operation is "msb" or "lsb" or "bit" or "insert";
        bool unpack = operation is "unpack" or "expand" or "expandmask";
        int stride = Math.Abs(width);
        int size = rolling && operation != "narrow" ? 4 : stride;
        int start = operation is "sum" or "avg" or "narrow" ? span : operation == "center" ? 1 : 0;
        int fixedCount = pack || unpack ? span : name.StartsWith("Fixed", StringComparison.Ordinal) ? 64 : 0;
        int[] counts = fixedCount != 0 ? [fixedCount] : [64, 0, 1, 2, 3, 4, 5, 7, 8, 9, 17, 33, 65535];
        foreach (int count in counts)
        {
            bool overlap = !reuse && !pack && !unpack && count == 64;
            int[] outputs = overlap ? [target, buffer, buffer + Math.Max(stride, size), buffer + 16] : [target];
            foreach (int dst in outputs)
            {
                Run(count, dst, 0x7FFFFFF8, count == (fixedCount == 0 ? 64 : fixedCount) && dst == target);
                if (dst == target && count <= 64)
                {
                    Run(count, dst, 0x80000007, false);
                    Run(count, dst, 0xA5941F01, false);
                    Run(count, dst, 0, false);
                }
            }
        }

        if ((pack || unpack) && fixedCount == 8)
            for (uint pattern = 0; pattern <= 255; pattern++)
                Run(8, target, pattern, false);

        void Run(int count, int dst, uint seed, bool measure)
        {
            bool empty = count <= start;
            // End one input exactly at the RAM boundary to catch speculative loads.
            int samples = pack || unpack ? count : rolling ? count + (start == 0 ? span : 0) :
                count + span - 1 - start;
            int source = seed == 0xA5941F01 ? bus.Memory.Length - samples * stride : buffer;
            bus.WriteLong(0x2000, empty ? uint.MaxValue : (uint)(unpack ? dst : source));
            bus.WriteLong(0x2004, 0xDEAD0000u | (uint)count);
            bus.WriteLong(0x2008, empty ? uint.MaxValue : (uint)dst);
            bus.WriteLong(0x200C, seed);
            bus.WriteLong(0x18000, 0x1000);
            Array.Fill(bus.Memory, (byte)0xA5, dst - 4, count * size + 8);
            int[] edges = [0, -1, 1, 127, 128, -128, 254, 255, 256, 32767, -32768, 32768,
                65535, int.MinValue, int.MaxValue, -1, -1, -1, -1];
            for (int i = 0; i < samples; i++)
            {
                int value = pack && count == 8 && seed <= 255 && i < 8 ? -(int)((seed >> (7 - i)) & 1) :
                    seed == 0 ? 0 : seed == 0x80000007 ? -1 :
                    i < edges.Length && seed == 0x7FFFFFF8 ? edges[i] : unchecked((int)(i * 0x9E3779B9u + seed));
                Write(bus.Memory, source + i * stride, stride, value);
            }
            bus.Memory.AsSpan(source, samples * stride).CopyTo(expected.AsSpan(source));
            bus.Memory.AsSpan(dst - 4, count * size + 8).CopyTo(expected.AsSpan(dst - 4));
            int Sample(int i) => Read(expected, source + i * stride, width);
            int sum = (int)seed;
            uint bits = operation == "insert" || unpack ? seed : 0;
            for (int i = start; i < count; i++)
            {
                int value;
                if (rolling)
                {
                    int first = start == 0 ? i : i - span;
                    sum = unchecked(sum + Sample(first + span) - Sample(first));
                    value = operation is "sum" or "next" ? sum : sum >> (span == 4 ? 2 : 3);
                }
                else if (pack)
                {
                    int shift = operation == "lsb" ? 0 : operation == "bit" ? 3 : 7;
                    bits = (bits << 1) | (uint)((Sample(i) >> shift) & 1);
                    continue;
                }
                else if (unpack)
                {
                    value = operation == "unpack" ? (int)((bits >> (span - 1 - i)) & 1) : (int)(bits & 1);
                    if (operation == "expandmask") value = -value;
                    if (operation != "unpack") bits >>= 1;
                }
                else
                {
                    int first = i - start;
                    value = Sample(first) + Sample(first + 1) + Sample(first + 2);
                    if (operation != "three")
                        value = (value + Sample(first + (operation == "four" ? 3 : 1))) >> 2;
                }
                Write(expected, dst + i * size, size, value);
            }
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
            for (int n = 0; n < 8000 + 100 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(rolling ? (uint)sum : pack ? bits : (uint)count, cpu.State.D[0]);
            Assert.True(expected.AsSpan(dst - 4, count * size + 8)
                .SequenceEqual(bus.Memory.AsSpan(dst - 4, count * size + 8)));
            if (measure)
            {
                output.WriteLine($"BENCH {cpuTarget} {name}{(reuse ? "Reuse" : "")} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }
        }
    }

    [Theory]
    [InlineData("roll", "", true)]
    [InlineData("roll", "wrong-base", false)]
    [InlineData("roll", "wrong-origin", false)]
    [InlineData("roll", "live-flags", false)]
    [InlineData("roll", "other-cpu", true)]
    [InlineData("filter", "", true)]
    [InlineData("filter", "wrong-base", false)]
    [InlineData("filter", "wrong-tap", false)]
    [InlineData("filter", "external", false)]
    [InlineData("filter", "live-temp", false)]
    [InlineData("filter", "other-cpu", true)]
    [InlineData("pack", "", true)]
    [InlineData("pack", "wrong-bit", false)]
    [InlineData("pack", "live-flags", false)]
    [InlineData("pack", "live-temp", false)]
    [InlineData("pack", "other-cpu", true)]
    [InlineData("expand", "", true)]
    [InlineData("expand", "live-bits", false)]
    [InlineData("expand", "wrong-mask", false)]
    [InlineData("expand", "other-cpu", true)]
    public void RequiresExactPatternAndDeadScratch(string operation, string variant, bool fold)
    {
        var a = new M68kAssembler();
        void Words(params int[] words)
        {
            foreach (int word in words) a.EmitWord((ushort)word);
        }
        bool roll = operation == "roll";
        int index = roll ? 5 : 1;
        Words(0x7000 | index << 9 | (roll ? variant == "wrong-origin" ? 7 : 8 : 0));
        a.Mark("method:window:BB1");
        Words(0x0C80 | index, 0, 64);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        int mask, expected;
        switch (operation)
        {
            case "roll":
                Words(0x2044, 0xD1C5, 0x7C00, 0x1C10, 0x2005, 0x5180);
                Words(variant == "wrong-base" ? 0x2043 : 0x2044, 0xD1C0, 0x7200, 0x1210);
                Words(0x2006, 0x9081, 0xD3C0, 0x2005, 0xE588, 0x2043, 0xD1C0, 0x2089);
                (mask, expected) = (0xF1F8, 0x41E8); // LEA for the leading cursor
                break;
            case "filter":
                Words(0x2242, 0xD3C1, 0x2044, 0xD1C1, 0x1A10);
                Words(0x2001, 0x5280, 0x2044, 0xD1C0, 0xDA10);
                if (variant == "external") a.Mark("external");
                Words(0x2001, variant == "wrong-tap" ? 0x5680 : 0x5480,
                    variant == "wrong-base" ? 0x2043 : 0x2044, 0xD1C0, 0xDA10, 0x1285);
                (mask, expected) = (0xF1F8, 0xD028); // ADD.B d16(An),Dn
                break;
            case "pack":
                Words(0xD482, 0x2043, 0xD1C1, 0x7000, 0x1010, variant == "wrong-bit" ? 0xEC80 : 0xEE80, 0x8480);
                (mask, expected) = (0xF1F8, 0xD180);
                break;
            default:
                Words(0x2044, 0xD1C1, 0x1403, variant == "wrong-mask" ? 0x7003 : 0x7001,
                    0xC400, 0x1082, 0xE28B);
                (mask, expected) = (0xF1F8, 0xD100);
                break;
        }
        Words(0x5280 | index);
        a.EmitBranch(M68kCondition.True, "method:window:BB1");
        a.Mark("exit");
        if (roll) Words(0x2009);
        int live = variant == "live-bits" ? 8 : variant == "live-temp" ? 1 : 0;
        if (operation == "pack") live |= 4;
        if (roll) live |= 1;
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            variant == "live-flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & mask) == expected));
    }

    private static int Read(byte[] data, int at, int width) => width switch
    {
        1 => data[at], -1 => (sbyte)data[at],
        2 => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)),
        -2 => BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(at)),
        _ => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at))
    };

    private static void Write(byte[] data, int at, int width, int value)
    {
        if (width == 1) data[at] = (byte)value;
        else if (width == 2) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), (ushort)value);
        else BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(at), value);
    }
}

public static unsafe class WindowFixture
{
    public static int RollByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum;
        }
        return sum;
    }

    public static int RollWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 4; i < count; i++)
        {
            sum += p[i] - p[i - 4];
            dst[i] = sum;
        }
        return sum;
    }

    public static int RollSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum;
        }
        return sum;
    }

    public static int RollLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 4; i < count; i++)
        {
            sum += p[i] - p[i - 4];
            dst[i] = sum;
        }
        return sum;
    }

    public static int FixedRoll()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum;
        }
        return sum;
    }

    public static int AverageByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum >> 3;
        }
        return sum;
    }

    public static int AverageSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum >> 3;
        }
        return sum;
    }

    public static int AverageWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 4; i < count; i++)
        {
            sum += p[i] - p[i - 4];
            dst[i] = sum >> 2;
        }
        return sum;
    }

    public static int AverageLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = sum >> 3;
        }
        return sum;
    }

    public static int NextSum()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i + 8] - p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int NextSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i + 4] - p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int NextAverage()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i + 8] - p[i];
            dst[i] = sum >> 3;
        }
        return sum;
    }

    public static int NarrowByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 4; i < count; i++)
        {
            sum += p[i] - p[i - 4];
            dst[i] = (byte)(sum >> 2);
        }
        return sum;
    }

    public static int NarrowWord()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 8; i < count; i++)
        {
            sum += p[i] - p[i - 8];
            dst[i] = (short)(sum >> 3);
        }
        return sum;
    }

    public static int SmoothByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + 2 * p[i + 1] + p[i + 2]) >> 2);
        }
        return count;
    }

    public static int SmoothWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((p[i] + 2 * p[i + 1] + p[i + 2]) >> 2);
        }
        return count;
    }

    public static int SmoothSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (short)((p[i] + 2 * p[i + 1] + p[i + 2]) >> 2);
        }
        return count;
    }

    public static int CenterByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 1; i < count; i++)
        {
            dst[i] = (byte)((p[i - 1] + 2 * p[i] + p[i + 1]) >> 2);
        }
        return count;
    }

    public static int FixedSmooth()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + 2 * p[i + 1] + p[i + 2]) >> 2);
        }
        return count;
    }

    public static int ThreeByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] + p[i + 1] + p[i + 2]);
        }
        return count;
    }

    public static int ThreeWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)(p[i] + p[i + 1] + p[i + 2]);
        }
        return count;
    }

    public static int FourByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + p[i + 1] + p[i + 2] + p[i + 3]) >> 2);
        }
        return count;
    }

    public static int FourWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((p[i] + p[i + 1] + p[i + 2] + p[i + 3]) >> 2);
        }
        return count;
    }

    public static int FourSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (short)((p[i] + p[i + 1] + p[i + 2] + p[i + 3]) >> 2);
        }
        return count;
    }

    public static int FixedFour()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + p[i + 1] + p[i + 2] + p[i + 3]) >> 2);
        }
        return count;
    }

    public static int PackByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (uint)(p[i] >> 7);
        }
        return (int)bits;
    }

    public static int PackWord()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 16;
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (uint)(p[i] >> 7);
        }
        return (int)bits;
    }

    public static int PackLong()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 32;
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (uint)(p[i] >> 7);
        }
        return (int)bits;
    }

    public static int PackLow()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (p[i] & 1u);
        }
        return (int)bits;
    }

    public static int PackBit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | ((uint)(p[i] >> 3) & 1);
        }
        return (int)bits;
    }

    public static int PackCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (uint)(p[i] >> 7);
        }
        return (int)bits;
    }

    public static int PackLowCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint bits = 0;
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (p[i] & 1u);
        }
        return (int)bits;
    }

    public static int InsertByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            bits = (bits << 1) | (uint)(p[i] >> 7);
        }
        return (int)bits;
    }

    public static int UnpackByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)((bits >> (7 - i)) & 1);
        }
        return count;
    }

    public static int UnpackWord()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 16;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)((bits >> (15 - i)) & 1);
        }
        return count;
    }

    public static int UnpackLong()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 32;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)((bits >> (31 - i)) & 1);
        }
        return count;
    }

    public static int ExpandLow()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)(bits & 1);
            bits >>= 1;
        }
        return count;
    }

    public static int ExpandCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)(bits & 1);
            bits >>= 1;
        }
        return count;
    }

    public static int ExpandMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 8;
        uint bits = APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)(0u - (bits & 1));
            bits >>= 1;
        }
        return count;
    }
}
