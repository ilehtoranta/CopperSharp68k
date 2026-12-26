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

public sealed class M68kClampTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(32, 2676, 36, 896, 32, 315, 32, 315, nameof(ClampFixture.Fade), 1, "fade")]
    [CpuBudget(24, 2648, 26, 889, 24, 312, 24, 312, nameof(ClampFixture.FixedFade), 1, "fade")]
    [CpuBudget(32, 2718, 36, 905, 32, 321, 32, 321, nameof(ClampFixture.FadeWord), 2, "fade")]
    [CpuBudget(32, 3506, 36, 911, 32, 325, 32, 325, nameof(ClampFixture.FadeLong), 4, "fade")]
    [CpuBudget(36, 2936, 38, 960, 36, 380, 36, 380, nameof(ClampFixture.Raise), 1, "inc")]
    [CpuBudget(32, 2340, 36, 824, 32, 267, 32, 267, nameof(ClampFixture.DecPositive), -2, "pos")]
    [CpuBudget(38, 2956, 40, 946, 38, 328, 38, 328, nameof(ClampFixture.ClearBit), 1, "bit")]
    [CpuBudget(36, 2952, 40, 946, 36, 327, 36, 327, nameof(ClampFixture.AddMasked), 1, "masked")]
    [CpuBudget(34, 2444, 36, 850, 34, 296, 34, 296, nameof(ClampFixture.LimitByte), 1, "limit")]
    [CpuBudget(36, 3372, 40, 1070, 36, 373, 36, 373, nameof(ClampFixture.Reload), 1, "reload")]
    [CpuBudget(32, 2242, 36, 803, 32, 253, 32, 253, nameof(ClampFixture.Negate), -2, "neg")]
    [CpuBudget(38, 3046, 42, 1030, 38, 377, 38, 377, nameof(ClampFixture.ClampWord), -2, "byte")]
    [CpuBudget(40, 3696, 44, 1096, 40, 379, 40, 379, nameof(ClampFixture.ClampInt), 4, "byte")]
    [CpuBudget(30, 3018, 32, 1024, 30, 374, 30, 374, nameof(ClampFixture.FixedClamp), -2, "byte")]
    [CpuBudget(44, 3684, 48, 1186, 46, 503, 46, 503, nameof(ClampFixture.ClampSigned), -2, "sbyte")]
    [CpuBudget(46, 4192, 50, 1281, 46, 585, 46, 585, nameof(ClampFixture.ClampToShort), 4, "short")]
    [CpuBudget(42, 3860, 46, 1137, 42, 420, 42, 420, nameof(ClampFixture.ClampToWord), 4, "word")]
    [CpuBudget(46, 4158, 50, 1301, 46, 507, 46, 507, nameof(ClampFixture.Bounded), -2, "range")]
    [CpuBudget(44, 4398, 48, 1362, 44, 506, 44, 506, nameof(ClampFixture.ClampInPlace), -2, "range")]
    [CpuBudget(38, 2674, 40, 917, 38, 340, 38, 340, nameof(ClampFixture.Brighten), 1, "bright")]
    [CpuBudget(38, 2672, 40, 917, 38, 339, 38, 339, nameof(ClampFixture.Darken), 1, "dark")]
    [CpuBudget(40, 2974, 44, 1048, 40, 356, 40, 356, nameof(ClampFixture.SaturateAdd), 1, "satadd")]
    [CpuBudget(40, 2982, 44, 1048, 40, 360, 40, 360, nameof(ClampFixture.SaturateSub), 1, "satsub")]
    [CpuBudget(36, 2966, 36, 979, 36, 359, 36, 359, nameof(ClampFixture.AbsBytes), 1, "sad")]
    [CpuBudget(30, 2942, 30, 974, 30, 357, 30, 357, nameof(ClampFixture.FixedAbs), 1, "sad")]
    [CpuBudget(38, 2984, 38, 980, 38, 365, 38, 365, nameof(ClampFixture.AbsWords), 2, "sad")]
    [CpuBudget(38, 2980, 38, 980, 38, 363, 38, 363, nameof(ClampFixture.AbsSigned), -2, "sad")]
    [CpuBudget(36, 2970, 36, 979, 36, 361, 36, 361, nameof(ClampFixture.AbsSByte), -1, "sad")]
    [CpuBudget(36, 3684, 36, 979, 36, 362, 36, 362, nameof(ClampFixture.AbsInt), 4, "sad")]
    [CpuBudget(32, 2438, 32, 785, 32, 291, 32, 291, nameof(ClampFixture.AbsOne), -2, "abs")]
    [CpuBudget(30, 2740, 30, 784, 30, 289, 30, 289, nameof(ClampFixture.AbsOneInt), 4, "abs")]
    [CpuBudget(38, 5614, 42, 2390, 38, 456, 38, 456, nameof(ClampFixture.Distance), 1, "dist")]
    [CpuBudget(36, 6094, 38, 2259, 36, 391, 36, 391, nameof(ClampFixture.DistanceWord), -2, "dist")]
    [CpuBudget(40, 2982, 40, 1046, 40, 360, 40, 360, nameof(ClampFixture.Delta), 1, "delta")]
    [CpuBudget(40, 2992, 40, 1046, 40, 365, 40, 365, nameof(ClampFixture.DeltaWord), 2, "delta")]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string name, int width, string operation)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(ClampFixture).Assembly.Location,
            EntryPoint = typeof(ClampFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(asm);
        if (operation is "byte" or "word" or "short")
        {
            var code = asm.GetInstructionStream();
            int select = Assert.Single(code.Where(op => (op.Opcode & 0xFFF8) == 0x5CC0)).Offset;
            Assert.Contains(code, op => op.Offset == select - 2 && (op.Opcode & 0xFF00) ==
                (operation == "short" ? 0x6700 : 0x6300));
        }
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int source = 0x20000, second = 0x70000, target = 0xC0000;
        int stride = Math.Abs(width);
        int size = operation switch
        {
            "byte" or "sbyte" or "bright" or "dark" or "satadd" or "satsub" => 1,
            "short" or "word" or "range" => 2, _ => stride
        };
        bool sum = operation is "abs" or "sad" or "dist";
        bool separate = operation is "byte" or "sbyte" or "short" or "word" or "bright" or "dark"
            or "satadd" or "satsub" or "delta" || name == nameof(ClampFixture.Bounded);
        int[] counts = name.StartsWith("Fixed", StringComparison.Ordinal)
            ? [64] : [64, 0, 1, 2, 5, 15, 16, 33, 32768, 65535];
        int[] edges = [0, -1, 1, 127, 128, -128, -129, 254, 255, 256, -100, 100, -101, 101, 8,
            32767, -32768, 32768, -32769, 65535, 65536, 65534, int.MaxValue, int.MinValue, 239, 240, 16, 17];
        foreach (int count in counts)
        {
            int[] outputs = separate && count == 64 ? [target, source, source + stride] : [separate ? target : source];
            foreach (int dst in outputs)
            {
                bus.WriteLong(0x2000, count == 0 ? uint.MaxValue : source);
                bus.WriteLong(0x2004, 0xdead0000u | (uint)count);
                bus.WriteLong(0x2008, count == 0 ? uint.MaxValue : (uint)dst);
                bus.WriteLong(0x200C, count == 0 ? uint.MaxValue : second);
                bus.WriteLong(0xF0000, 0x1000);
                if (separate) Array.Fill(bus.Memory, (byte)0xA5, dst - 4, size * count + 8);
                for (int i = 0; i < count; i++)
                {
                    int x = i < edges.Length ? edges[i] : unchecked((int)(i * 0x9E3779B9u + 71));
                    int y = i < edges.Length ? edges[(i + 1) % edges.Length] : unchecked(i * 3571 + 29);
                    if (count == 15) x = y = 0;
                    if (count == 16 || count >= 32768) { x = i % 2 == 0 ? -1 : 32767; y = i % 2 == 0 ? 0 : -32768; }
                    Write(bus.Memory, source + i * stride, stride, x);
                    Write(bus.Memory, second + i * stride, stride, y);
                }
                var reference = (byte[])bus.Memory.Clone();
                var trace = count == 64 && name is nameof(ClampFixture.Fade) or nameof(ClampFixture.Reload)
                    ? new UpdateBus(bus) : null;
                var accesses = new List<(uint Address, bool Write)>();
                int expected = sum ? 0 : count;
                for (int i = 0; i < count; i++)
                {
                    int x = Read(reference, source + i * stride, width);
                    if (trace != null)
                    {
                        uint address = (uint)(source + i);
                        accesses.Add((address, false));
                        if (x == 0) continue;
                        if (operation == "reload") accesses.Add((address, false));
                        accesses.Add((address, true));
                    }
                    int y = Read(reference, second + i * stride, width);
                    int d = unchecked(x - y);
                    int abs = unchecked((int)Math.Abs((long)d));
                    if (sum)
                    {
                        expected = unchecked(expected + (operation == "abs" ? (int)Math.Abs((long)x) :
                            operation == "dist" ? d * d : abs));
                        continue;
                    }
                    int value = operation switch
                    {
                        "fade" or "reload" => x == 0 ? x : unchecked(x - 1),
                        "inc" => Math.Min(255, x + 1), "pos" => x > 0 ? x - 1 : x,
                        "bit" => x & ~8, "masked" => (x & 8) != 0 ? x + 3 : x,
                        "limit" => Math.Min(x, 127), "neg" => Math.Abs(x),
                        "byte" => Math.Clamp(x, 0, 255), "sbyte" => Math.Clamp(x, -128, 127),
                        "short" => Math.Clamp(x, -32768, 32767), "word" => Math.Clamp(x, 0, 65535),
                        "range" => Math.Clamp(x, -100, 100), "bright" => Math.Min(x + 16, 255),
                        "dark" => Math.Max(x - 16, 0), "satadd" => Math.Min(x + y, 255),
                        "satsub" => Math.Max(d, 0), "delta" => abs, _ => throw new InvalidOperationException()
                    };
                    Write(reference, dst + i * size, size, value);
                }
                using var cpu = M68kCoreFactory.Default.Create(model, (IM68kBus?)trace ?? bus);
                cpu.Reset(0x10000 + image.EntryPoint, 0xF0000);
                for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
                for (int n = 0; n < 8000 + 100 * count && cpu.State.ProgramCounter != 0x1000; n++)
                    cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0xF0004u, cpu.State.A[7]);
                Assert.Equal((uint)expected, cpu.State.D[0]);
                if (trace != null) Assert.Equal(accesses, trace.Accesses);
                Assert.True(reference.AsSpan(dst - 4, count * size + 8)
                    .SequenceEqual(bus.Memory.AsSpan(dst - 4, count * size + 8)));
                if (count == 64 && dst == (separate ? target : source))
                {
                    output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                    Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
                }
            }
        }
    }

    // Record the order of byte reads and writes, including stores that
    // would leave the final memory image unchanged.
    private sealed class UpdateBus(TestBus bus) : IM68kBus
    {
        public readonly List<(uint Address, bool Write)> Accesses = [];

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind)
        {
            Accesses.Add((address, false));
            return bus.ReadByte(address, ref cycle, kind);
        }

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind)
        {
            Accesses.Add((address, true));
            bus.WriteByte(address, value, ref cycle, kind);
        }

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind) =>
            bus.ReadWord(address, ref cycle, kind);
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind) =>
            bus.ReadLong(address, ref cycle, kind);
        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind) =>
            bus.WriteWord(address, value, ref cycle, kind);
        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind) =>
            bus.WriteLong(address, value, ref cycle, kind);
        public void ResetExternalDevices(long cycle) => bus.ResetExternalDevices(cycle);
        public bool HasHostGateway(uint address) => bus.HasHostGateway(address);
        public bool TryInvokeHostGateway(uint pc, uint token, M68kCpuState state) =>
            bus.TryInvokeHostGateway(pc, token, state);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("different-base", false)]
    [InlineData("wrong-width", false)]
    [InlineData("live-sample", false)]
    [InlineData("live-flags", false)]
    [InlineData("extra-entry", false)]
    [InlineData("other-cpu", true)]
    public void ConditionalUpdateRequiresPrivateSampleAndMatchingStore(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0284); a.EmitLong(65535);
        a.EmitWord(0x7400);
        a.EmitBranch(M68kCondition.True, "method:fade:BB1");
        a.Mark("method:fade:BB2");
        a.EmitWord(0x5282);
        a.Mark("method:fade:BB1");
        a.EmitWord(0xB484);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2043); a.EmitWord(0xD1C2);
        a.EmitWord(0x1210); a.EmitWord(0x4A01);
        a.EmitBranch(M68kCondition.Equal, "method:fade:BB2");
        if (variant == "extra-entry") a.Mark("external");
        a.EmitWord(variant == "different-base" ? (ushort)0x2045 : (ushort)0x2043);
        a.EmitWord(0xD1C2); a.EmitWord(0x5301);
        a.EmitWord(variant == "wrong-width" ? (ushort)0x3081 : (ushort)0x1081);
        a.EmitBranch(M68kCondition.True, "method:fade:BB2");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(variant == "live-sample" ? 18 : 16), 0, 128, 128,
            variant == "live-flags" ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("different-limit", false)]
    [InlineData("negative-addend", false)]
    [InlineData("wrong-replacement", false)]
    [InlineData("other-cpu", true)]
    public void SaturationRequiresCarryToMatchTheOriginalComparison(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0283); a.EmitLong(65535);
        a.EmitWord(0x7200);
        a.EmitBranch(M68kCondition.True, "method:clip:BB1");
        a.Mark("method:clip:BB2");
        a.EmitWord(0x2042); a.EmitWord(0xD1C1);
        a.EmitWord(0x1005); a.EmitWord(0x1080);
        a.EmitWord(0x5281);
        a.Mark("method:clip:BB1");
        a.EmitWord(0xB283);
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        a.EmitWord(0x2044); a.EmitWord(0xD1C1);
        a.EmitWord(0x7A00); a.EmitWord(0x1A10);
        a.EmitWord(variant == "negative-addend" ? (ushort)0x70F0 : (ushort)0x7010);
        a.EmitWord(0xDA40); // ADD.W D0,D5
        a.EmitWord(0x303C); a.EmitWord(variant == "different-limit" ? (ushort)254 : (ushort)255);
        a.EmitWord(0xBA80);
        a.EmitBranch(M68kCondition.LessOrEqual, "method:clip:BB2");
        a.EmitWord(0x2A3C); a.EmitLong(variant == "wrong-replacement" ? 254u : 255u);
        a.EmitBranch(M68kCondition.True, "method:clip:BB2");
        a.Mark("exit");
        ReturnDataRegister(a, 3);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("named-negation", false)]
    [InlineData("wrong-negation", false)]
    [InlineData("other-cpu", true)]
    public void AbsoluteDifferenceRequiresPrivateNegation(string variant, bool fold)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x0284); a.EmitLong(65535);
        a.EmitWord(0x7A00); a.EmitWord(0x7600);
        a.EmitBranch(M68kCondition.True, "method:abs:BB1");
        a.Mark("method:abs:BB2");
        a.EmitWord(0x2042); a.EmitWord(0xD1C3);
        a.EmitWord(0x7200); a.EmitWord(0x1210);
        a.EmitWord(0x2046); a.EmitWord(0xD1C3);
        a.EmitWord(0x7000); a.EmitWord(0x1010);
        a.EmitWord(0x9280); a.EmitWord(0x4A81);
        a.EmitBranch(M68kCondition.LessThan, "method:abs:BB3");
        a.Mark("method:abs:BB4");
        a.EmitWord(0xDA81); a.EmitWord(0x5283);
        a.Mark("method:abs:BB1");
        a.EmitWord(0xB684);
        a.EmitBranch(M68kCondition.LessThan, "method:abs:BB2");
        ReturnDataRegister(a, 5);
        a.Mark("method:abs:BB3");
        if (variant == "named-negation") a.Mark("external");
        a.EmitWord(variant == "wrong-negation" ? (ushort)0x4480 : (ushort)0x4481);
        a.EmitBranch(M68kCondition.True, "method:abs:BB4");
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => i.Kind == M68kInstructionKind.Dbcc));
    }

    private static void ReturnDataRegister(M68kAssembler a, int source)
    {
        a.EmitWord((ushort)(0x2000 | source));
        a.SetInstructionEffects(a.Offset, new(1, 0, 128, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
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

public static unsafe class ClampFixture
{
    public static int Fade()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) p[i] = (byte)(x - 1);
        }
        return count;
    }

    public static int FixedFade()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) p[i] = (byte)(x - 1);
        }
        return count;
    }

    public static int FadeWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) p[i] = (ushort)(x - 1);
        }
        return count;
    }

    public static int FadeLong()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 0) p[i] = (int)(x - 1);
        }
        return count;
    }

    public static int Raise()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x != 255) p[i] = (byte)(x + 1);
        }
        return count;
    }

    public static int DecPositive()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > 0) p[i] = (short)(x - 1);
        }
        return count;
    }

    public static int ClearBit()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if ((x & 8) != 0) p[i] = (byte)(x & ~8);
        }
        return count;
    }

    public static int AddMasked()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if ((x & 8) != 0) p[i] = (byte)(x + 3);
        }
        return count;
    }

    public static int LimitByte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x > 127) p[i] = 127;
        }
        return count;
    }

    public static int Reload()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            if (p[i] != 0) p[i]--;
        }
        return count;
    }

    public static int Negate()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            var x = p[i];
            if (x < 0) p[i] = (short)-x;
        }
        return count;
    }

    public static int ClampWord()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < 0) x = 0;
            if (x > 255) x = 255;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int ClampInt()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < 0) x = 0;
            if (x > 255) x = 255;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int FixedClamp()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < 0) x = 0;
            if (x > 255) x = 255;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int ClampSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (sbyte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < -128) x = -128;
            if (x > 127) x = 127;
            dst[i] = (sbyte)x;
        }
        return count;
    }

    public static int ClampToShort()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < -32768) x = -32768;
            if (x > 32767) x = 32767;
            dst[i] = (short)x;
        }
        return count;
    }

    public static int ClampToWord()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < 0) x = 0;
            if (x > 65535) x = 65535;
            dst[i] = (ushort)x;
        }
        return count;
    }

    public static int Bounded()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (short*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < -100) x = -100;
            if (x > 100) x = 100;
            dst[i] = (short)x;
        }
        return count;
    }

    public static int ClampInPlace()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i];
            if (x < -100) x = -100;
            if (x > 100) x = 100;
            p[i] = (short)x;
        }
        return count;
    }

    public static int Brighten()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i] + 16;
            if (x > 255) x = 255;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int Darken()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i] - 16;
            if (x < 0) x = 0;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int SaturateAdd()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i] + q[i];
            if (x > 255) x = 255;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int SaturateSub()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            int x = p[i] - q[i];
            if (x < 0) x = 0;
            dst[i] = (byte)x;
        }
        return count;
    }

    public static int AbsBytes()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int FixedAbs()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        const int count = 64;
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsWords()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsSigned()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (short*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsSByte()
    {
        var p = (sbyte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (sbyte*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsInt()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (int*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsOne()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int AbsOneInt()
    {
        var p = (int*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i];
            sum += d < 0 ? -d : d;
        }
        return sum;
    }

    public static int Distance()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
        }
        return sum;
    }

    public static int DistanceWord()
    {
        var p = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var q = (short*)APTR.ReadUInt32((APTR)0x200C, 0);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            sum += d * d;
        }
        return sum;
    }

    public static int Delta()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            dst[i] = (byte)(d < 0 ? -d : d);
        }
        return count;
    }

    public static int DeltaWord()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var q = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        for (int i = 0; i < count; i++)
        {
            int d = p[i] - q[i];
            dst[i] = (ushort)(d < 0 ? -d : d);
        }
        return count;
    }
}
