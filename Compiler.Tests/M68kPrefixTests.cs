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

public sealed class M68kPrefixTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(30, 2396, 32, 660, 30, 200, 30, 200, nameof(PrefixFixture.PrefixLong), 4, 4, "sum")]
    [CpuBudget(24, 2368, 24, 654, 24, 198, 24, 198, nameof(PrefixFixture.FixedLong), 4, 4, "sum")]
    [CpuBudget(32, 2404, 40, 667, 36, 202, 36, 202, nameof(PrefixFixture.SeedLong), 4, 4, "seed")]
    [CpuBudget(34, 2528, 38, 727, 34, 265, 34, 265, nameof(PrefixFixture.PrefixByte), 1, 4, "sum")]
    [CpuBudget(34, 2528, 38, 727, 34, 265, 34, 265, nameof(PrefixFixture.PrefixWord), 2, 4, "sum")]
    [CpuBudget(38, 2792, 58, 1627, 58, 973, 58, 973, nameof(PrefixFixture.DeltaByte), -1, 4, "seed")]
    [CpuBudget(32, 2276, 40, 667, 36, 202, 36, 202, nameof(PrefixFixture.DeltaWord), -2, 4, "seed")]
    [CpuBudget(26, 2252, 32, 661, 30, 200, 30, 200, nameof(PrefixFixture.FixedDelta), -2, 4, "seed")]
    [CpuBudget(38, 2536, 44, 794, 42, 331, 42, 331, nameof(PrefixFixture.DecodeByte), 1, 1, "seed")]
    [CpuBudget(36, 2280, 42, 731, 38, 266, 38, 266, nameof(PrefixFixture.DecodeWord), 2, 2, "seed")]
    [CpuBudget(32, 2020, 36, 664, 34, 201, 34, 201, nameof(PrefixFixture.DecodeSigned), -2, 2, "seed")]
    [CpuBudget(28, 2388, 36, 664, 32, 201, 32, 201, nameof(PrefixFixture.InPlace), 4, 4, "inplace")]
    [CpuBudget(34, 2520, 40, 791, 38, 330, 38, 330, nameof(PrefixFixture.DecodeInPlace), 1, 1, "inplace")]
    [CpuBudget(32, 2276, 40, 667, 36, 202, 36, 202, nameof(PrefixFixture.RunningSub), -2, 4, "sub")]
    [CpuBudget(42, 2800, 44, 1113, 42, 331, 42, 331, nameof(PrefixFixture.AvgByte), 1, 1, "avg")]
    [CpuBudget(42, 2800, 48, 1117, 44, 332, 44, 332, nameof(PrefixFixture.AvgWord), 2, 2, "avg")]
    [CpuBudget(30, 2764, 32, 1106, 30, 326, 30, 326, nameof(PrefixFixture.FixedAvg), 1, 1, "avg")]
    [CpuBudget(50, 3956, 54, 1372, 52, 525, 52, 525, nameof(PrefixFixture.AvgSigned), -2, 2, "avg")]
    [CpuBudget(50, 3572, 62, 1881, 62, 1100, 62, 1100, nameof(PrefixFixture.AvgSByte), -1, 1, "avg")]
    [CpuBudget(46, 3060, 50, 1180, 46, 396, 46, 396, nameof(PrefixFixture.RoundByte), 1, 1, "round")]
    [CpuBudget(46, 3060, 50, 1180, 48, 397, 48, 397, nameof(PrefixFixture.RoundWord), 2, 2, "round")]
    [CpuBudget(52, 3704, 54, 1179, 52, 525, 52, 525, nameof(PrefixFixture.MixByte), 1, 1, "mix")]
    [CpuBudget(52, 4600, 58, 1247, 54, 526, 54, 526, nameof(PrefixFixture.MixWord), 2, 2, "mix")]
    [CpuBudget(38, 2784, 40, 1110, 38, 330, 38, 330, nameof(PrefixFixture.BlendInPlace), 1, 1, "blend")]
    [CpuBudget(52, 4084, 56, 1436, 52, 588, 52, 588, nameof(PrefixFixture.Midpoint), 1, 1, "mid")]
    [CpuBudget(46, 2106, 48, 796, 46, 270, 46, 270, nameof(PrefixFixture.MaskByte), 1, 1, "gt")]
    [CpuBudget(44, 2150, 48, 797, 44, 269, 44, 269, nameof(PrefixFixture.MaskWord), 2, 1, "gt")]
    [CpuBudget(46, 2488, 48, 796, 46, 270, 46, 270, nameof(PrefixFixture.MaskLong), 4, 1, "gt")]
    [CpuBudget(44, 2108, 48, 797, 44, 269, 44, 269, nameof(PrefixFixture.MaskSigned), -2, 1, "lt")]
    [CpuBudget(34, 2070, 36, 789, 34, 265, 34, 265, nameof(PrefixFixture.FixedMask), 1, 1, "gt")]
    [CpuBudget(46, 2052, 48, 796, 46, 270, 46, 270, nameof(PrefixFixture.MaskEqual), 1, 1, "eq")]
    [CpuBudget(42, 2040, 44, 793, 42, 269, 42, 269, nameof(PrefixFixture.MaskZero), 1, 1, "zero")]
    [CpuBudget(42, 2144, 44, 793, 42, 269, 42, 269, nameof(PrefixFixture.MaskNotZero), 1, 1, "nz")]
    [CpuBudget(44, 2356, 48, 795, 44, 269, 44, 269, nameof(PrefixFixture.BitMask), 1, 1, "bit")]
    [CpuBudget(44, 2354, 56, 1433, 56, 908, 56, 908, nameof(PrefixFixture.BoolByte), 1, 1, "bool")]
    [CpuBudget(44, 2402, 62, 1627, 60, 1100, 60, 1100, nameof(PrefixFixture.BoolWord), 2, 1, "bool")]
    [CpuBudget(40, 2392, 52, 1430, 52, 907, 52, 907, nameof(PrefixFixture.BoolZero), 1, 1, "boolnz")]
    [CpuBudget(46, 2110, 48, 796, 46, 270, 46, 270, nameof(PrefixFixture.InvertMask), 1, 1, "inverse")]
    [CpuBudget(40, 2086, 44, 794, 40, 268, 40, 268, nameof(PrefixFixture.MaskInPlace), 1, 1, "maskin")]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string name, int width, int size, string operation)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(PrefixFixture).Assembly.Location,
            EntryPoint = typeof(PrefixFixture).FullName + "::" + name, IncludedExportNames = [],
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
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int source = 0x20000, second = 0x68000, target = 0xB0000;
        int stride = Math.Abs(width);
        bool prefix = operation is "seed" or "sub" or "inplace" or "sum";
        bool inPlace = operation is "inplace" or "blend" or "maskin";
        int[] counts = name.StartsWith("Fixed", StringComparison.Ordinal)
            ? [64] : [64, 0, 1, 2, 5, 15, 16, 33, 32768, 65535];
        int[] edges = [0, -1, -1, 1, 127, 128, -128, -129, 254, 255, 256, 8, 9, 127, 127,
            32767, -32768, 32768, -32769, 65535, 65536, 65534, int.MaxValue, int.MinValue];
        foreach (int count in counts)
        {
            int offset = size > 1 && stride == 1 ? 2 : stride;
            int[] outputs = inPlace ? [source] : count == 64 ? [target, source, source + offset, second] : [target];
            foreach (int dst in outputs)
            {
                int parameter = prefix ? int.MaxValue - 7 : count == 15 ? 0 : count == 16 ? -1 : 127;
                int threshold = width switch
                {
                    -2 => (short)parameter, 2 => (ushort)parameter, 1 => (byte)parameter, _ => parameter
                };
                bus.WriteLong(0x2010, (uint)parameter);
                bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : source);
                bus.WriteLong(0x2004, 0xdead0000u | (uint)count);
                bus.WriteLong(0x2008, count == 0 ? uint.MaxValue : (uint)dst);
                bus.WriteLong(0x200C, count == 0 ? uint.MaxValue : second);
                bus.WriteLong(0xF0000, 0x1000);
                Array.Fill(bus.Memory, (byte)0xA5, dst - 4, size * count + 8);
                for (int i = 0; i < count; i++)
                {
                    int x = i < edges.Length ? edges[i] : unchecked((int)(i * 0x9E3779B9u + 71));
                    int y = i < edges.Length ? edges[(i + 1) % edges.Length] : unchecked(i * 3571 + 29);
                    if (count == 15) x = y = 0;
                    if (count == 16 || count >= 32768) { x = i % 2 == 0 ? -1 : 32767; y = i % 2 == 0 ? -1 : -32768; }
                    // Cover 0x0000..0xFFFE. The all-ones pair occurs in the edge cases above.
                    if (count == 65535 && stride == 1 && !prefix) { x = i >> 8; y = i & 255; }
                    Write(bus.Memory, source + i * stride, stride, x);
                    Write(bus.Memory, second + i * stride, stride, y);
                }
                var reference = (byte[])bus.Memory.Clone();
                int sum = operation == "sum" ? 0 : parameter;
                for (int i = 0; i < count; i++)
                {
                    int x = Read(reference, source + i * stride, width);
                    int y = Read(reference, second + i * stride, width);
                    if (prefix) sum = unchecked(operation == "sub" ? sum - x : sum + x);
                    int value = operation switch
                    {
                        "sum" or "seed" or "sub" or "inplace" => sum,
                        "avg" or "blend" or "mid" => (x + y) >> 1,
                        "round" => (x + y + 1) >> 1, "mix" => (3 * x + y) >> 2,
                        "gt" or "maskin" => x > threshold ? 255 : 0,
                        "lt" => x < threshold ? 255 : 0, "eq" => x == threshold ? 255 : 0,
                        "zero" => x == 0 ? 255 : 0, "nz" => x != 0 ? 255 : 0,
                        "bit" => (x & 8) != 0 ? 255 : 0, "bool" => x > threshold ? 1 : 0,
                        "boolnz" => x != 0 ? 1 : 0, "inverse" => x > threshold ? 0 : 255,
                        _ => throw new InvalidOperationException()
                    };
                    Write(reference, dst + i * size, size, value);
                }
                using var cpu = M68kCoreFactory.Default.Create(model, bus);
                cpu.Reset(0x10000 + image.EntryPoint, 0xF0000);
                for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
                for (int n = 0; n < 8000 + 100 * count && cpu.State.ProgramCounter != 0x1000; n++)
                    cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0xF0004u, cpu.State.A[7]);
                Assert.Equal((uint)(prefix ? sum : count), cpu.State.D[0]);
                Assert.True(reference.AsSpan(dst - 4, count * size + 8)
                    .SequenceEqual(bus.Memory.AsSpan(dst - 4, count * size + 8)));
                if (count == 64 && dst == (inPlace ? source : target))
                {
                    output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                    Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
                }
            }
        }
    }

    [Theory]
    [InlineData("prefix", "", true)]
    [InlineData("prefix", "live-sample", false)]
    [InlineData("prefix", "wrong-store", false)]
    [InlineData("prefix", "other-cpu", true)]
    [InlineData("average", "", true)]
    [InlineData("average", "live-sample", false)]
    [InlineData("average", "wrong-shift", false)]
    [InlineData("average", "wrong-width", false)]
    [InlineData("average", "other-cpu", true)]
    [InlineData("mask", "", true)]
    [InlineData("mask", "extra-entry", false)]
    [InlineData("mask", "wrong-mask", false)]
    [InlineData("mask", "live-flags", false)]
    [InlineData("mask", "other-cpu", true)]
    public void StreamRequiresExactOperationsAndPrivateTemporaries(string kind, string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0285); a.EmitLong(65535); // D5 = length
        a.EmitWord(0x7400); // D2 = index
        if (kind == "mask") a.EmitBranch(M68kCondition.True, "method:stream:BB1");
        else
        {
            a.Mark("method:stream:BB1");
            a.EmitWord(0xB485);
            a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        }
        a.Mark("method:stream:BB2");
        if (kind != "prefix") Destination();
        a.EmitWord(0x2044); a.EmitWord(0xD1C2); // A0 = source + index
        if (kind == "mask")
        {
            a.EmitWord(0x1010); a.EmitWord(0xB006); // byte vs D6
            a.EmitBranch(M68kCondition.NotEqual, "method:stream:BB3");
            a.EmitWord(0x7000);
            a.Mark("method:stream:BB4");
        }
        else
        {
            a.EmitWord(0x7200); a.EmitWord(0x1210); // unsigned byte in D1
            if (kind == "prefix")
            {
                a.EmitWord(0xD081); // ADD.L D1,D0
                Destination();
            }
            else
            {
                a.EmitWord(0x2046); a.EmitWord(0xD1C2);
                a.EmitWord(0x7000); a.EmitWord(0x1010);
                a.EmitWord(0xD041); // ADD.W D1,D0
                a.EmitWord(variant == "wrong-shift" ? (ushort)0xE480 : (ushort)0xE280);
            }
        }
        a.EmitWord(variant == "wrong-store" ? (ushort)0x1281 :
            variant == "wrong-width" ? (ushort)0x3280 : (ushort)0x1280);
        a.EmitWord(0x5282);
        if (kind == "mask")
        {
            a.Mark("method:stream:BB1");
            a.EmitWord(0xB485);
            a.EmitBranch(M68kCondition.LessThan, "method:stream:BB2");
        }
        else a.EmitBranch(M68kCondition.True, "method:stream:BB1");
        a.Mark("exit");
        int live = kind == "prefix" ? 1 : 32;
        if (variant == "live-sample") live |= 2;
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            variant == "live-flags" ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (kind == "mask")
        {
            a.Mark("method:stream:BB3");
            if (variant == "extra-entry") a.Mark("external");
            a.EmitWord(0x203C); a.EmitLong(variant == "wrong-mask" ? 254u : 255u);
            a.EmitBranch(M68kCondition.True, "method:stream:BB4");
        }
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => kind switch
        {
            "average" => (i.Opcode & 0xFFF8) == 0xE210,
            "mask" => (i.Opcode & 0xF0F8) == 0x50C0,
            _ => i.Kind == M68kInstructionKind.Dbcc
        }));

        void Destination()
        {
            a.EmitWord(0x2243); a.EmitWord(0xD3C2); // A1 = destination + index
        }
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

public static unsafe class PrefixFixture
{
    public static int PrefixLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int FixedLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int SeedLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int PrefixByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int PrefixWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int DeltaByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int DeltaWord()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int FixedDelta()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int DecodeByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = (byte)sum;
        }
        return sum;
    }

    public static int DecodeWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = (ushort)sum;
        }
        return sum;
    }

    public static int DecodeSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            dst[i] = (ushort)sum;
        }
        return sum;
    }

    public static int InPlace()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            p[i] = sum;
        }
        return sum;
    }

    public static int DecodeInPlace()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
            p[i] = (byte)sum;
        }
        return sum;
    }

    public static int RunningSub()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int sum = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            sum -= p[i];
            dst[i] = sum;
        }
        return sum;
    }

    public static int AvgByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int AvgWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int FixedAvg()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int AvgSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (short*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int AvgSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (sbyte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int RoundByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] + q[i] + 1) >> 1);
        }
        return count;
    }

    public static int RoundWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((p[i] + q[i] + 1) >> 1);
        }
        return count;
    }

    public static int MixByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((3 * p[i] + q[i]) >> 2);
        }
        return count;
    }

    public static int MixWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (ushort)((3 * p[i] + q[i]) >> 2);
        }
        return count;
    }

    public static int BlendInPlace()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)((p[i] + q[i]) >> 1);
        }
        return count;
    }

    public static int Midpoint()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] + ((q[i] - p[i]) >> 1));
        }
        return count;
    }

    public static int MaskByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 255 : 0);
        }
        return count;
    }

    public static int MaskWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 255 : 0);
        }
        return count;
    }

    public static int MaskLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (int)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 255 : 0);
        }
        return count;
    }

    public static int MaskSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (short)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] < threshold ? 255 : 0);
        }
        return count;
    }

    public static int FixedMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 255 : 0);
        }
        return count;
    }

    public static int MaskEqual()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] == threshold ? 255 : 0);
        }
        return count;
    }

    public static int MaskZero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] == 0 ? 255 : 0);
        }
        return count;
    }

    public static int MaskNotZero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] != 0 ? 255 : 0);
        }
        return count;
    }

    public static int BitMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)((p[i] & 8) != 0 ? 255 : 0);
        }
        return count;
    }

    public static int BoolByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 1 : 0);
        }
        return count;
    }

    public static int BoolWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 1 : 0);
        }
        return count;
    }

    public static int BoolZero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] != 0 ? 1 : 0);
        }
        return count;
    }

    public static int InvertMask()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            dst[i] = (byte)(p[i] > threshold ? 0 : 255);
        }
        return count;
    }

    public static int MaskInPlace()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            p[i] = (byte)(p[i] > threshold ? 255 : 0);
        }
        return count;
    }
}
