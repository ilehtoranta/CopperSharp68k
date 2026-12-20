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
    [InlineData(nameof(PrefixFixture.PrefixLong), 4, 4, "sum", 30, 2396)]
    [InlineData(nameof(PrefixFixture.FixedLong), 4, 4, "sum", 24, 2368)]
    [InlineData(nameof(PrefixFixture.SeedLong), 4, 4, "seed", 32, 2404)]
    [InlineData(nameof(PrefixFixture.PrefixByte), 1, 4, "sum", 34, 2528)]
    [InlineData(nameof(PrefixFixture.PrefixWord), 2, 4, "sum", 34, 2528)]
    [InlineData(nameof(PrefixFixture.DeltaByte), -1, 4, "seed", 38, 2792)]
    [InlineData(nameof(PrefixFixture.DeltaWord), -2, 4, "seed", 32, 2276)]
    [InlineData(nameof(PrefixFixture.FixedDelta), -2, 4, "seed", 26, 2252)]
    [InlineData(nameof(PrefixFixture.DecodeByte), 1, 1, "seed", 38, 2536)]
    [InlineData(nameof(PrefixFixture.DecodeWord), 2, 2, "seed", 36, 2280)]
    [InlineData(nameof(PrefixFixture.DecodeSigned), -2, 2, "seed", 32, 2020)]
    [InlineData(nameof(PrefixFixture.InPlace), 4, 4, "inplace", 28, 2388)]
    [InlineData(nameof(PrefixFixture.DecodeInPlace), 1, 1, "inplace", 34, 2520)]
    [InlineData(nameof(PrefixFixture.RunningSub), -2, 4, "sub", 32, 2276)]
    [InlineData(nameof(PrefixFixture.AvgByte), 1, 1, "avg", 42, 2800)]
    [InlineData(nameof(PrefixFixture.AvgWord), 2, 2, "avg", 42, 2800)]
    [InlineData(nameof(PrefixFixture.FixedAvg), 1, 1, "avg", 30, 2764)]
    [InlineData(nameof(PrefixFixture.AvgSigned), -2, 2, "avg", 50, 3956)]
    [InlineData(nameof(PrefixFixture.AvgSByte), -1, 1, "avg", 50, 3572)]
    [InlineData(nameof(PrefixFixture.RoundByte), 1, 1, "round", 46, 3060)]
    [InlineData(nameof(PrefixFixture.RoundWord), 2, 2, "round", 46, 3060)]
    [InlineData(nameof(PrefixFixture.MixByte), 1, 1, "mix", 52, 3704)]
    [InlineData(nameof(PrefixFixture.MixWord), 2, 2, "mix", 52, 4600)]
    [InlineData(nameof(PrefixFixture.BlendInPlace), 1, 1, "blend", 38, 2784)]
    [InlineData(nameof(PrefixFixture.Midpoint), 1, 1, "mid", 52, 4084)]
    [InlineData(nameof(PrefixFixture.MaskByte), 1, 1, "gt", 46, 2106)]
    [InlineData(nameof(PrefixFixture.MaskWord), 2, 1, "gt", 44, 2150)]
    [InlineData(nameof(PrefixFixture.MaskLong), 4, 1, "gt", 46, 2488)]
    [InlineData(nameof(PrefixFixture.MaskSigned), -2, 1, "lt", 44, 2108)]
    [InlineData(nameof(PrefixFixture.FixedMask), 1, 1, "gt", 34, 2070)]
    [InlineData(nameof(PrefixFixture.MaskEqual), 1, 1, "eq", 46, 2052)]
    [InlineData(nameof(PrefixFixture.MaskZero), 1, 1, "zero", 42, 2040)]
    [InlineData(nameof(PrefixFixture.MaskNotZero), 1, 1, "nz", 42, 2144)]
    [InlineData(nameof(PrefixFixture.BitMask), 1, 1, "bit", 44, 2356)]
    [InlineData(nameof(PrefixFixture.BoolByte), 1, 1, "bool", 44, 2354)]
    [InlineData(nameof(PrefixFixture.BoolWord), 2, 1, "bool", 44, 2402)]
    [InlineData(nameof(PrefixFixture.BoolZero), 1, 1, "boolnz", 40, 2392)]
    [InlineData(nameof(PrefixFixture.InvertMask), 1, 1, "inverse", 46, 2110)]
    [InlineData(nameof(PrefixFixture.MaskInPlace), 1, 1, "maskin", 40, 2086)]
    public void CompiledLoop(string name, int width, int size, string operation, int maxBytes, int maxCycles)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(PrefixFixture).Assembly.Location,
            EntryPoint = typeof(PrefixFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(asm.RenderAssembly(M68kCpuTarget.M68000));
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
                using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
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
                    output.WriteLine($"BENCH {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                    Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
                }
            }
        }
    }

    [Theory]
    [InlineData("prefix", "", true)]
    [InlineData("prefix", "live-sample", false)]
    [InlineData("prefix", "wrong-store", false)]
    [InlineData("prefix", "other-cpu", false)]
    [InlineData("average", "", true)]
    [InlineData("average", "live-sample", false)]
    [InlineData("average", "wrong-shift", false)]
    [InlineData("average", "wrong-width", false)]
    [InlineData("average", "other-cpu", false)]
    [InlineData("mask", "", true)]
    [InlineData("mask", "extra-entry", false)]
    [InlineData("mask", "wrong-mask", false)]
    [InlineData("mask", "live-flags", false)]
    [InlineData("mask", "other-cpu", false)]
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
