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

public sealed class M68kStreamFusionTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(34, 2238, 38, 779, 34, 323, 34, 323, nameof(StreamFusionFixture.Delta), 2)]
    [CpuBudget(32, 2264, 38, 792, 32, 327, 32, 327, nameof(StreamFusionFixture.NextDelta), 2)]
    [CpuBudget(32, 2264, 38, 792, 32, 327, 32, 327, nameof(StreamFusionFixture.Adjacent), 2)]
    [CpuBudget(32, 2264, 34, 789, 32, 327, 32, 327, nameof(StreamFusionFixture.ByteDelta), 1)]
    [CpuBudget(32, 3292, 34, 789, 32, 327, 32, 327, nameof(StreamFusionFixture.LongDelta), 4)]
    [CpuBudget(28, 2214, 30, 774, 28, 321, 28, 321, nameof(StreamFusionFixture.FixedDelta), 2)]
    [CpuBudget(36, 2660, 38, 918, 36, 264, 36, 264, nameof(StreamFusionFixture.Masked), 1)]
    [CpuBudget(38, 2916, 38, 918, 36, 264, 36, 264, nameof(StreamFusionFixture.MaskedWord), 2)]
    [CpuBudget(42, 2932, 44, 985, 42, 329, 42, 329, nameof(StreamFusionFixture.Tint), 1)]
    [CpuBudget(44, 3440, 46, 1050, 42, 392, 42, 392, nameof(StreamFusionFixture.TintWord), 2)]
    [CpuBudget(36, 2908, 38, 791, 34, 201, 34, 201, nameof(StreamFusionFixture.Total), 2)]
    [CpuBudget(36, 3420, 38, 791, 34, 201, 34, 201, nameof(StreamFusionFixture.TotalLong), 4)]
    [CpuBudget(30, 2884, 30, 784, 28, 199, 28, 199, nameof(StreamFusionFixture.FixedTotal), 2)]
    [CpuBudget(28, 3152, 32, 916, 28, 262, 28, 262, nameof(StreamFusionFixture.SwapWords), 2)]
    [CpuBudget(32, 5328, 32, 1297, 32, 390, 32, 390, nameof(StreamFusionFixture.SwapLongs), 4)]
    [CpuBudget(24, 3136, 24, 910, 24, 261, 24, 261, nameof(StreamFusionFixture.SwapInPlace), 2)]
    [CpuBudget(22, 3128, 24, 910, 22, 260, 22, 260, nameof(StreamFusionFixture.FixedSwap), 2)]
    [CpuBudget(32, 2482, 34, 838, 32, 259, 32, 259, nameof(StreamFusionFixture.Delta), 2, false)]
    [CpuBudget(30, 2512, 34, 852, 30, 262, 30, 262, nameof(StreamFusionFixture.NextDelta), 2, false)]
    [CpuBudget(28, 2256, 32, 852, 28, 262, 28, 262, nameof(StreamFusionFixture.Adjacent), 2, false)]
    public void CompiledLoop(M68kCpuTarget cpuTarget, M68kCpuModel model, int maxBytes, int maxCycles,
        string entry, int width, bool reuse = true)
    {
        bool previous = entry is "Delta" or "FixedDelta";
        bool window = entry.Contains("Delta") || entry == "Adjacent";
        bool total = entry.Contains("Total");
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(StreamFusionFixture).Assembly.Location,
            EntryPoint = typeof(StreamFusionFixture).FullName + "::" + entry, IncludedExportNames = [],
            CodeSizeOptimizations = new() { ReuseSlidingWindowLoads = window && reuse },
            Cpu = cpuTarget, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        M68kBudgetChecks.AssertAllocation(image);
        M68kBudgetChecks.AssertStackFree(asm);
        output.WriteLine(asm.RenderAssembly(cpuTarget));
        Assert.InRange(image.Code.Length, 1, maxBytes);
        var bus = new TestBus(0x160000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int a = 0x20000;
        const uint mask = 0xdead9583;
        int[] counts = entry.StartsWith("Fixed", StringComparison.Ordinal)
            ? [64] : [64, 0, 1, 2, 3, 7, 13, 257, 32768, 65535];
        foreach (int count in counts)
        {
            int b = (!window || !reuse) && count == 13 ? a + width : 0x80000;
            if (window && !reuse && count == 7) b = a;
            int c = count == 7 ? b + width : count == 3 ? a + width : 0xe0000;
            bool empty = count == 0 || previous && count == 1;
            bus.WriteLong(0x2000, empty ? uint.MaxValue : a);
            bus.WriteLong(0x2004, empty ? uint.MaxValue : (uint)b);
            bus.WriteLong(0x2008, empty ? uint.MaxValue : (uint)c);
            bus.WriteLong(0x200c, 0xdead0000u | (uint)count);
            bus.WriteLong(0x2010, mask);
            bus.WriteLong(0x150000, 0x1000);
            for (int n = 0; n < Math.Max(1024, (count + 1) * width); n++)
            {
                bus.Memory[a + n] = (byte)(13 * n + 71);
                bus.Memory[b + n] = (byte)(37 * n + 185);
                bus.Memory[c + n] = (byte)(17 * n + 23);
            }
            var expected = new TestBus(bus.Memory.Length);
            bus.Memory.CopyTo(expected.Memory, 0);
            uint sum = 0;
            for (int i = previous ? 1 : 0; i < count; i++)
            {
                int offset = i * width;
                if (window)
                {
                    int left = a + offset - (previous ? width : 0);
                    uint x = Read(left), y = Read(left + width);
                    Write(b + offset, unchecked(entry == "Adjacent" ? x + y : y - x));
                }
                else if (entry.Contains("Swap"))
                {
                    uint v = Read(a + offset);
                    Write((entry == "SwapInPlace" ? a : b) + offset,
                        width == 2 ? BinaryPrimitives.ReverseEndianness((ushort)v) : BinaryPrimitives.ReverseEndianness(v));
                }
                else
                {
                    int key = expected.Memory[a + i] & (entry switch { "Masked" => 15, "MaskedWord" => 31, _ => 255 });
                    uint v = Read(b + width * key);
                    if (total) sum = unchecked(sum + (width == 2 ? (uint)(short)v : v));
                    else Write(c + offset, entry.StartsWith("Tint", StringComparison.Ordinal) ? v ^ mask : v);
                }
            }
            var trace = new SourceReadBus(bus);
            using var cpu = M68kCoreFactory.Default.Create(model, trace);
            cpu.Reset(0x10000 + image.EntryPoint, 0x150000);
            for (int n = 0; n < 8000 + 80 * count && cpu.State.ProgramCounter != 0x1000; n++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            if (window)
            {
                int iterations = Math.Max(0, count - (previous ? 1 : 0));
                int reads = empty ? 0 : reuse ? iterations + 1 : 2 * iterations;
                Assert.Equal(width * reads, trace.BytesRead);
            }
            if (total) Assert.Equal(sum, cpu.State.D[0]);
            Assert.True(expected.Memory.AsSpan(a - 4, 0x120008).SequenceEqual(bus.Memory.AsSpan(a - 4, 0x120008)),
                $"Unexpected memory at count {count}");
            if (count == 64)
            {
                output.WriteLine($"BENCH {cpuTarget} {entry}{(reuse ? "" : "Default")} {image.Code.Length} bytes, {cpu.State.Cycles} cycles");
                Assert.InRange((long)cpu.State.Cycles, 1, maxCycles);
            }

            uint Read(int address) => width switch
            {
                1 => expected.Memory[address],
                2 => expected.ReadWord((uint)address),
                _ => expected.ReadLong((uint)address)
            };

            void Write(int address, uint value)
            {
                if (width == 1) expected.Memory[address] = (byte)value;
                else if (width == 2) expected.WriteWord((uint)address, (ushort)value);
                else expected.WriteLong((uint)address, value);
            }
        }
    }

    // Count data bytes in the source region, independent of how the bus
    // splits longword reads. Code, control words and stack are outside it.
    private sealed class SourceReadBus(TestBus bus) : IM68kBus
    {
        public int BytesRead { get; private set; }

        private uint Read(uint address, int width)
        {
            if (address is >= 0x20000 and < 0x70000) BytesRead += width;
            return address;
        }

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind) =>
            bus.ReadByte(Read(address, 1), ref cycle, kind);
        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind) =>
            bus.ReadWord(Read(address, 2), ref cycle, kind);
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind) =>
            bus.ReadLong(Read(address, 4), ref cycle, kind);
        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind) =>
            bus.WriteByte(address, value, ref cycle, kind);
        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind) =>
            bus.WriteWord(address, value, ref cycle, kind);
        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind) =>
            bus.WriteLong(address, value, ref cycle, kind);
        public void ResetExternalDevices(long cycle) => bus.ResetExternalDevices(cycle);
        public bool HasHostGateway(uint address) => false;
        public bool TryInvokeHostGateway(uint pc, uint token, M68kCpuState state) => false;
    }

    [Theory]
    [InlineData("window", "", true)]
    [InlineData("window", "other-base", false)]
    [InlineData("window", "wrong-offset", false)]
    [InlineData("window", "live-value", false)]
    [InlineData("window", "wide-count", false)]
    [InlineData("window", "other-cpu", true)]
    [InlineData("lookup", "", true)]
    [InlineData("lookup", "signed-key", false)]
    [InlineData("lookup", "wrong-scale", false)]
    [InlineData("lookup", "live-value", false)]
    [InlineData("lookup", "extra-entry", false)]
    [InlineData("lookup", "other-cpu", true)]
    [InlineData("swap", "", true)]
    [InlineData("swap", "wrong-shift", false)]
    [InlineData("swap", "wrong-operand", false)]
    [InlineData("swap", "live-flags", false)]
    [InlineData("swap", "live-value", false)]
    [InlineData("swap", "other-cpu", true)]
    public void GuardStreamRewrites(string kind, string guard, bool fold)
    {
        var a = new M68kAssembler();
        if (guard != "wide-count") { a.EmitWord(0x0285); a.EmitLong(65535); }
        a.EmitWord(0x7800);
        a.Mark("test");
        a.EmitWord(0xB885); // CMP.L D5,D4
        a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
        if (kind == "window")
        {
            a.EmitWord(0x2242); a.EmitWord(0xD3C4); // A1 = D2 + i
            a.EmitWord(0x2004); a.EmitWord(guard == "wrong-offset" ? (ushort)0x5480 : (ushort)0x5280);
            a.EmitWord(0x2043); a.EmitWord(0xD1C0);
            a.EmitWord(0x1210); // MOVE.B (A0),D1
            a.EmitWord(guard == "other-base" ? (ushort)0x2046 : (ushort)0x2043);
            a.EmitWord(0xD1C4); a.EmitWord(0x9210);
            a.EmitWord(0x1281);
        }
        else if (kind == "lookup")
        {
            a.EmitWord(0x2043); a.EmitWord(0xD1C4);
            a.EmitWord(guard == "signed-key" ? (ushort)0x72FF : (ushort)0x7200);
            a.EmitWord(0x1210);
            if (guard == "extra-entry") a.Mark("external");
            a.EmitWord(guard == "wrong-scale" ? (ushort)0xE589 : (ushort)0xD241);
            a.EmitWord(0x2042); a.EmitWord(0xD1C1);
            a.EmitWord(0xD2D0); // ADDA.W (A0),A1
        }
        else
        {
            a.EmitWord(0x2004); a.EmitWord(0xD080);
            a.EmitWord(0x2043); a.EmitWord(0xD1C0);
            a.EmitWord(0x3210); // MOVE.W (A0),D1
            a.EmitWord(0x2004); a.EmitWord(0xD080);
            a.EmitWord(0x2042); a.EmitWord(0xD1C0);
            a.EmitWord(0x3001); a.EmitWord(0xE148);
            a.EmitWord(0x3C00);
            a.EmitWord(guard == "wrong-operand" ? (ushort)0x3007 : (ushort)0x3001);
            a.EmitWord(guard == "wrong-shift" ? (ushort)0xEE48 : (ushort)0xE048);
            a.EmitWord(0x8C40); a.EmitWord(0x3086);
        }
        a.EmitWord(0x5284);
        a.EmitBranch(M68kCondition.True, "test");
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)(guard == "live-value" ? 2 : 0), 0,
            (ushort)(kind == "lookup" ? 130 : 128), 128,
            guard == "live-flags" ? M68kConditionCodeSet.Zero : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        int opcode = kind switch { "swap" => 0xE158, "lookup" => 0xD0F0, _ => 0x9018 };
        Assert.Equal(fold, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & 0xF1F8) == opcode));
    }
}

public static unsafe class StreamFusionFixture
{
    public static void Delta()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 1; i < count; i++) b[i] = (short)(a[i] - a[i - 1]);
    }

    public static void NextDelta()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = (short)(a[i + 1] - a[i]);
    }

    public static void Adjacent()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = (ushort)(a[i] + a[i + 1]);
    }

    public static void ByteDelta()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = (byte)(a[i + 1] - a[i]);
    }

    public static void LongDelta()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) b[i] = a[i + 1] - a[i];
    }

    public static void FixedDelta()
    {
        var a = (short*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 1; i < 64; i++) b[i] = (short)(a[i] - a[i - 1]);
    }

    public static void Masked()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = b[a[i] & 15];
    }

    public static void MaskedWord()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++) c[i] = b[a[i] & 31];
    }

    public static void Tint()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        var mask = (byte)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++) c[i] = (byte)(b[a[i]] ^ mask);
    }

    public static void TintWord()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        var mask = (ushort)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++) c[i] = (ushort)(b[a[i]] ^ mask);
    }

    public static int Total()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        int sum = 0;
        for (int i = 0; i < count; i++) sum += b[a[i]];
        return sum;
    }

    public static uint TotalLong()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        uint sum = 0;
        for (int i = 0; i < count; i++) sum += b[a[i]];
        return sum;
    }

    public static int FixedTotal()
    {
        var a = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (short*)APTR.ReadUInt32((APTR)0x2004, 0);
        int sum = 0;
        for (int i = 0; i < 64; i++) sum += b[a[i]];
        return sum;
    }

    public static void SwapWords()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            ushort v = a[i];
            b[i] = (ushort)((v << 8) | (v >> 8));
        }
    }

    public static void SwapLongs()
    {
        var a = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            uint v = a[i];
            b[i] = (v << 24) | ((v << 8) & 0x00ff0000) | ((v >> 8) & 0x0000ff00) | (v >> 24);
        }
    }

    public static void SwapInPlace()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x200c, 0);
        for (int i = 0; i < count; i++)
        {
            ushort v = a[i];
            a[i] = (ushort)((v >> 8) | (v << 8));
        }
    }

    public static void FixedSwap()
    {
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
        {
            ushort v = a[i];
            b[i] = (ushort)((v << 8) | (v >> 8));
        }
    }
}
