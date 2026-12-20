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

public sealed class M68kFilterTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(nameof(FilterFixture.MaxByte), 1, ">", -1, 50, 2308)]
    [InlineData(nameof(FilterFixture.MinByte), 1, "<", 255, 52, 2178)]
    [InlineData(nameof(FilterFixture.LastMax), 1, ">=", 0, 48, 2248)]
    [InlineData(nameof(FilterFixture.LastMin), 2, "<=", 65535, 56, 2260)]
    [InlineData(nameof(FilterFixture.MaxWord), 2, ">", 0, 52, 2186)]
    [InlineData(nameof(FilterFixture.MinWord), 2, "<", 65536, 58, 2320)]
    [InlineData(nameof(FilterFixture.MinSigned), -2, "<", 32767, 56, 2194)]
    [InlineData(nameof(FilterFixture.MaxSigned), -2, ">", -32768, 56, 2194)]
    [InlineData(nameof(FilterFixture.MaxLong), 4, ">", int.MinValue, 56, 2596)]
    [InlineData(nameof(FilterFixture.FixedMax), 1, ">", -1, 34, 2258)]
    [InlineData(nameof(FilterFixture.FixedMin), 2, "<", 65535, 44, 2152)]
    [InlineData(nameof(FilterFixture.FixedFullMax), 1, ">", 127, 38, 2097230)]
    [InlineData(nameof(FilterFixture.FixedOddMin), 2, "<", 65535, 52, 16536)]
    [InlineData(nameof(FilterFixture.MaxSeed), 1, ">", 127, 48, 2164)]
    [InlineData(nameof(FilterFixture.MaxSByte), -1, ">", -128, 48, 2176)]
    [InlineData(nameof(FilterFixture.ByteSumXor), 1, "sumxor", 0, 36, 2016)]
    [InlineData(nameof(FilterFixture.WordSumXor), 2, "sumxor", 0, 38, 2024)]
    [InlineData(nameof(FilterFixture.SignedSumXor), -2, "sumxor", 0, 40, 2536)]
    [InlineData(nameof(FilterFixture.LongSumXor), 4, "sumxor", 0, 36, 2532)]
    [InlineData(nameof(FilterFixture.FixedSumXor), 1, "sumxor", 0, 30, 1992)]
    [InlineData(nameof(FilterFixture.ByteAndOr), 1, "andor", 0, 36, 2016)]
    [InlineData(nameof(FilterFixture.WordAndOr), 2, "andor", 0, 46, 2036)]
    [InlineData(nameof(FilterFixture.LongAndOr), 4, "andor", 0, 44, 2544)]
    [InlineData(nameof(FilterFixture.ByteSumOr), 1, "sumor", 0, 36, 2016)]
    [InlineData(nameof(FilterFixture.WordSumSquares), -2, "squares", 0, 42, 5232)]
    [InlineData(nameof(FilterFixture.ByteSumSquares), 1, "squares", 0, 46, 5492)]
    [InlineData(nameof(FilterFixture.ByteSumCount), 1, "sumcount", 0, 38, 2398)]
    [InlineData(nameof(FilterFixture.WordSumMax), 2, "summax", 0, 42, 2670)]
    [InlineData(nameof(FilterFixture.KeepByte), 1, "nz", 0, 40, 2206)]
    [InlineData(nameof(FilterFixture.KeepWord), 2, "nz", 0, 44, 2224)]
    [InlineData(nameof(FilterFixture.KeepLong), 4, "nz", 0, 44, 2686)]
    [InlineData(nameof(FilterFixture.FixedKeep), 1, "nz", 0, 30, 2174)]
    [InlineData(nameof(FilterFixture.KeepZero), 1, "zero", 0, 40, 1978)]
    [InlineData(nameof(FilterFixture.KeepHigh), 1, "high", 0, 48, 2368)]
    [InlineData(nameof(FilterFixture.KeepLow), -2, "low", 0, 52, 2302)]
    [InlineData(nameof(FilterFixture.KeepBit), 1, "bit", 0, 44, 2732)]
    [InlineData(nameof(FilterFixture.KeepEqual), 2, "eq", 0, 52, 2344)]
    [InlineData(nameof(FilterFixture.CopyIf), 1, "same", 0, 40, 2710)]
    [InlineData(nameof(FilterFixture.KeepNegative), -2, "neg", 0, 44, 2182)]
    public void CompiledLoop(string name, int width, string operation, int seed, int maxBytes, int maxCycles)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(FilterFixture).Assembly.Location,
            EntryPoint = typeof(FilterFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        output.WriteLine(asm.RenderAssembly(M68kCpuTarget.M68000));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0xC0000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int source = 0x20000;
        int stride = Math.Abs(width);
        int threshold = width == 1 ? 127 : width == 2 ? 32768 : -1;
        bool filter = operation is "nz" or "zero" or "high" or "low" or "bit" or "eq" or "same" or "neg";
        bool extremum = operation is ">" or "<" or ">=" or "<=";
        bool fixedSize = name.StartsWith("Fixed", StringComparison.Ordinal);
        int[] counts = name switch
        {
            nameof(FilterFixture.FixedFullMax) => [65536],
            nameof(FilterFixture.FixedOddMin) => [513],
            _ when fixedSize => [64],
            _ => [64, 0, 1, 2, 5, 15, 16, 17, 32768, 65535]
        };
        foreach (int count in counts)
        for (int pass = 0; pass < (count == 65536 ? 2 : 1); pass++)
        {
            bool miss = pass == 1;
            int[] destinations = filter && count == 64 ? [0x70000, source, source - stride, source + stride] : [0x70000];
            foreach (int destination in destinations)
            {
                bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : source);
                bus.WriteLong(0x2004, 0xdead0000u | (uint)count);
                bus.WriteLong(0x2008, count == 0 ? uint.MaxValue : (uint)destination);
                bus.WriteLong(0x200C, (uint)threshold);
                bus.WriteLong(0xB0000, 0x1000);
                if (filter) Array.Fill(bus.Memory, (byte)0xA5, destination - 4, stride * count + 8);
                for (int i = 0; i < count; i++)
                {
                    uint raw = unchecked((uint)(i * 0x9e3779b9 + 71));
                    if (i % 5 == 1) raw = (uint)threshold;
                    if (i % 5 == 2) raw = 0;
                    if (i % 5 == 3) raw = uint.MaxValue;
                    if (i % 5 == 4) raw = 1u << (stride * 8 - 1);
                    if (count == 15) raw = (uint)(15 - i);
                    if (count == 16) raw = (uint)i;
                    if (count == 17) raw = 0;
                    if (count >= 32768)
                        raw = i == count - 1 && count >= 65535 && !miss ? operation switch
                        {
                            "<" or "<=" => width < 0 ? 0x8000u : 0u,
                            _ => width switch { -1 => 127u, -2 => 32767u, 4 => int.MaxValue, _ => uint.MaxValue }
                        } : 1;
                    uint at = (uint)(source + i * stride);
                    if (stride == 1) bus.Memory[at] = (byte)raw;
                    else if (stride == 2) bus.WriteWord(at, (ushort)raw);
                    else bus.WriteLong(at, raw);
                }
                // Follow the original read/write order even if output overlaps unread input.
                var reference = filter ? (byte[])bus.Memory.Clone() : bus.Memory;
                int best = seed, position = -1, a = operation == "andor" ? -1 : 0, b = 0, written = 0;
                for (int i = 0; i < count; i++)
                {
                    int at = source + i * stride;
                    int x = width switch
                    {
                        1 => reference[at], -1 => (sbyte)reference[at],
                        2 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(reference.AsSpan(at)),
                        -2 => System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(reference.AsSpan(at)),
                        _ => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(reference.AsSpan(at))
                    };
                    if (filter)
                    {
                        bool keep = operation switch
                        {
                            "nz" or "same" => x != 0, "zero" => x == 0, "high" => x > threshold,
                            "eq" => x == threshold, "low" => x < threshold, "bit" => (x & 8) != 0,
                            "neg" => x < 0, _ => throw new InvalidOperationException()
                        };
                        if (keep)
                        {
                            int offset = operation == "same" ? i : written++;
                            Array.Copy(reference, at, reference, destination + offset * stride, stride);
                        }
                    }
                    else if (extremum)
                    {
                        bool win = operation switch
                        {
                            ">" => x > best, "<" => x < best, ">=" => x >= best, _ => x <= best
                        };
                        if (win) { best = x; position = i; }
                    }
                    else
                    {
                        a = operation == "andor" ? a & x : unchecked(a + x);
                        b = operation switch
                        {
                            "sumxor" => b ^ x, "sumor" or "andor" => b | x,
                            "squares" => unchecked(b + x * x), "sumcount" => b + (x != 0 ? 1 : 0),
                            "summax" => Math.Max(x, b), _ => throw new InvalidOperationException()
                        };
                    }
                }
                int expected = filter ? (operation == "same" ? count : written) :
                    extremum ? position : unchecked(a + (b << 1));
                using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
                cpu.Reset(0x10000 + image.EntryPoint, 0xB0000);
                for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
                for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++)
                    cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0xB0004u, cpu.State.A[7]);
                Assert.Equal((uint)expected, cpu.State.D[0]);
                if (filter) Assert.True(reference.AsSpan(destination - 4, count * stride + 8)
                    .SequenceEqual(bus.Memory.AsSpan(destination - 4, count * stride + 8)));
                if (count is 64 or 513 or 65536 && !miss && destination == 0x70000)
                {
                    output.WriteLine($"BENCH {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                    Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
                }
            }
        }
    }

    [Theory]
    [InlineData("index", true)]
    [InlineData("non-sentinel", false)]
    [InlineData("wrong-index", false)]
    [InlineData("filter", true)]
    [InlineData("wrong-store", false)]
    [InlineData("output-offset", false)]
    [InlineData("unrestored-bound", false)]
    [InlineData("live-sample", false)]
    [InlineData("live-flags", false)]
    [InlineData("live-cursors", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", false)]
    public void GuardedUpdatesRequireStableInputsAndPrivateRegisters(string variant, bool fold)
    {
        bool index = variant is "index" or "non-sentinel" or "wrong-index";
        var a = new M68kAssembler();
        a.EmitWord(0x0286); a.EmitLong(65535); // D6 = length
        if (index) a.EmitWord(0x7A00); // D5 = maximum
        a.EmitWord(index && variant != "non-sentinel" ? (ushort)0x76FF :
            variant == "output-offset" ? (ushort)0x7601 : (ushort)0x7600);
        a.EmitWord(0x7400); // D2 = index
        a.EmitBranch(M68kCondition.True, "method:update:BB1");
        a.Mark("method:update:BB2");
        a.EmitWord(0x5282);
        a.Mark("method:update:BB1");
        a.EmitWord(0xB486);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2044); a.EmitWord(0xD1C2);
        a.EmitWord(0x1210); // Byte sample in D1
        if (index)
        {
            a.EmitWord(0x7000); a.EmitWord(0x1001); a.EmitWord(0xB085);
            a.EmitBranch(M68kCondition.LessOrEqual, "method:update:BB2");
            a.EmitWord(0x7A00); a.EmitWord(0x1A01);
            a.EmitWord(variant == "wrong-index" ? (ushort)0x2601 : (ushort)0x2602);
        }
        else
        {
            a.EmitWord(0x4A01);
            a.EmitBranch(M68kCondition.Equal, "method:update:BB2");
            if (variant == "extra-entry") a.Mark("external");
            a.EmitWord(0x2003); a.EmitWord(0x5280); // D0 = written + 1
            a.EmitWord(0x2045); a.EmitWord(0xD1C3);
            a.EmitWord(variant == "wrong-store" ? (ushort)0x1080 : (ushort)0x1081);
            a.EmitWord(0x2600);
            if (variant == "unrestored-bound") a.EmitWord(0x2C00);
        }
        a.EmitBranch(M68kCondition.True, "method:update:BB2");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(variant == "live-sample" ? 10 : 8), 0,
            (ushort)(variant == "live-cursors" ? 254 : 128), 128,
            variant == "live-flags" ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("two-reads", false)]
    [InlineData("different-source", false)]
    [InlineData("live-sample", false)]
    [InlineData("aliased-base", false)]
    [InlineData("other-cpu", false)]
    public void SharedAccumulatorRequiresOnePrivateSample(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0285); a.EmitLong(65535);
        a.EmitWord(0x7600); a.EmitWord(0x7400); a.EmitWord(0x7200);
        a.EmitBranch(M68kCondition.True, "method:shared:BB1");
        a.Mark("method:shared:BB2");
        a.EmitWord(variant == "aliased-base" ? (ushort)0x2043 : (ushort)0x2044);
        a.EmitWord(0xD1C1); a.EmitWord(0x7000); a.EmitWord(0x1010);
        a.EmitWord(0xD680); // ADD.L D0,D3
        if (variant == "two-reads") a.EmitWord(0x1010);
        a.EmitWord(variant == "different-source" ? (ushort)0xBD82 : (ushort)0xB182);
        a.EmitWord(0x5281);
        a.Mark("method:shared:BB1");
        a.EmitWord(0xB285);
        a.EmitBranch(M68kCondition.LessThan, "method:shared:BB2");
        a.SetInstructionEffects(a.Offset, new((ushort)(variant == "live-sample" ? 13 : 12), 0, 128, 128,
            M68kConditionCodeSet.None, M68kConditionCodeSet.None, M68kMemorySet.Stack,
            M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        Assert.Equal(fold, code.Any(i => i.Opcode == 0xB102) && code.Any(i => i.Opcode == 0x1018));
    }
}

public static unsafe class FilterFixture
{
    public static int MaxByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = -1, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int MinByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 255, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < best) { best = x; position = i; }
        }
        return position;
    }

    public static int LastMax()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 0, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x >= best) { best = x; position = i; }
        }
        return position;
    }

    public static int LastMin()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 65535, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x <= best) { best = x; position = i; }
        }
        return position;
    }

    public static int MaxWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 0, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int MinWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 65536, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < best) { best = x; position = i; }
        }
        return position;
    }

    public static int MinSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 32767, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < best) { best = x; position = i; }
        }
        return position;
    }

    public static int MaxSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = -32768, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int MaxLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = int.MinValue, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int FixedMax()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        int best = -1, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int FixedFullMax()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int best = 127, position = -1;
        for (int i = 0; i < 65536; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int FixedOddMin()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int best = 65535, position = -1;
        for (int i = 0; i < 513; i++)
        {
            var x = p[i];
            if (x < best) { best = x; position = i; }
        }
        return position;
    }

    public static int FixedMin()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        int best = 65535, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < best) { best = x; position = i; }
        }
        return position;
    }

    public static int MaxSeed()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = 127, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int MaxSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int best = -128, position = -1;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > best) { best = x; position = i; }
        }
        return position;
    }

    public static int ByteSumXor()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b ^= x;
        }
        return a + (b << 1);
    }

    public static int WordSumXor()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b ^= x;
        }
        return a + (b << 1);
    }

    public static int SignedSumXor()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b ^= x;
        }
        return a + (b << 1);
    }

    public static int LongSumXor()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b ^= x;
        }
        return a + (b << 1);
    }

    public static int FixedSumXor()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b ^= x;
        }
        return a + (b << 1);
    }

    public static int ByteAndOr()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = -1, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a &= x; b |= x;
        }
        return a + (b << 1);
    }

    public static int WordAndOr()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = -1, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a &= x; b |= x;
        }
        return a + (b << 1);
    }

    public static int LongAndOr()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = -1, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a &= x; b |= x;
        }
        return a + (b << 1);
    }

    public static int ByteSumOr()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b |= x;
        }
        return a + (b << 1);
    }

    public static int WordSumSquares()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b += x * x;
        }
        return a + (b << 1);
    }

    public static int ByteSumSquares()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; b += x * x;
        }
        return a + (b << 1);
    }

    public static int ByteSumCount()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; if (x != 0) b++;
        }
        return a + (b << 1);
    }

    public static int WordSumMax()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            a += x; if (x > b) b = x;
        }
        return a + (b << 1);
    }

    public static int KeepByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) dst[written++] = x;
        }
        return written;
    }

    public static int KeepWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) dst[written++] = x;
        }
        return written;
    }

    public static int KeepLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (int*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) dst[written++] = x;
        }
        return written;
    }

    public static int FixedKeep()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) dst[written++] = x;
        }
        return written;
    }

    public static int KeepZero()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x == 0) dst[written++] = x;
        }
        return written;
    }

    public static int KeepHigh()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (byte)APTR.ReadUInt32((APTR)0x200C, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > threshold) dst[written++] = x;
        }
        return written;
    }

    public static int KeepLow()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (short)APTR.ReadUInt32((APTR)0x200C, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < threshold) dst[written++] = x;
        }
        return written;
    }

    public static int KeepBit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if ((x & 8) != 0) dst[written++] = x;
        }
        return written;
    }

    public static int KeepEqual()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var threshold = (ushort)APTR.ReadUInt32((APTR)0x200C, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x == threshold) dst[written++] = x;
        }
        return written;
    }

    public static int CopyIf()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) dst[i] = x;
        }
        return count;
    }

    public static int KeepNegative()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < 0) dst[written++] = x;
        }
        return written;
    }
}
