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

public sealed class M68kRunTests(ITestOutputHelper output)
{
    [Fact]
    public void KnownZeroUpperBytesStillUseByteNegation()
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7000); // MOVEQ #0,D0
        a.EmitWord(0xB282); // CMP.L D2,D1
        a.EmitWord(0x55C0); // SCS D0
        a.EmitWord(0x4880);
        a.EmitWord(0x48C0);
        a.EmitWord(0x4480);
        a.SetInstructionEffects(a.Offset, new(1, 0, 128, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        Assert.Contains(M68kInstructionDataflow.Analyze(a).Instructions, op => op.Opcode == 0x4400);
    }

    [Theory]
    [InlineData("encode", "", true)]
    [InlineData("encode", "short-run", false)]
    [InlineData("encode", "wrong-byte", false)]
    [InlineData("encode", "live", false)]
    [InlineData("encode", "external", false)]
    [InlineData("encode", "other-cpu", true)]
    [InlineData("decode", "", true)]
    [InlineData("decode", "unbounded", false)]
    [InlineData("decode", "wrong-byte", false)]
    [InlineData("decode", "live", false)]
    [InlineData("decode", "external", false)]
    [InlineData("decode", "other-cpu", true)]
    [InlineData("carry", "", true)]
    [InlineData("carry", "wrong-compare", false)]
    [InlineData("carry", "flags", false)]
    [InlineData("carry", "external", false)]
    [InlineData("carry", "other-cpu", true)]
    [InlineData("pair", "", true)]
    [InlineData("pair", "live", false)]
    [InlineData("pair", "wrong-compare", false)]
    [InlineData("pair", "flags", false)]
    [InlineData("pair", "other-cpu", true)]
    [InlineData("select", "", true)]
    [InlineData("select", "returns", false)]
    [InlineData("select", "external", false)]
    [InlineData("select", "flags", false)]
    [InlineData("select", "other-cpu", true)]
    public void RequiresPrivateControlFlowAndDeadTemporaries(string pattern, string variant, bool optimized)
    {
        var a = new M68kAssembler();
        void Emit(params int[] words)
        {
            foreach (int word in words) a.EmitWord((ushort)word);
        }
        void Return(int live)
        {
            a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
                variant == "flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
        int mask, wanted;
        if (pattern == "encode")
        {
            Emit(0x0282, 0, 65535);
            a.EmitBranch(M68kCondition.True, "method:rle:BB1");
            a.Mark("method:rle:BB2");
            Emit(0x5289, 0x5382, 0x5284);
            a.Mark("method:rle:BB3");
            Emit(0x7000, 0x4A82);
            a.EmitBranch(M68kCondition.LessOrEqual, "method:rle:BB4");
            Emit(0x303C, variant == "short-run" ? 127 : 255, 0xB880);
            a.EmitBranch(M68kCondition.GreaterOrEqual, "method:rle:BB4");
            Emit(0x1011, 0xB003);
            a.EmitBranch(M68kCondition.Equal, "method:rle:BB2");
            a.Mark("method:rle:BB4");
            if (variant == "external") a.Mark("external");
            Emit(0x204A, 0x5288, 0x1004, 0x1480, 0x2448, 0x528A,
                variant == "wrong-byte" ? 0x1084 : 0x1083, 0x2649);
            a.Mark("method:rle:BB1");
            Emit(0x4A82);
            a.EmitBranch(M68kCondition.LessOrEqual, "exit");
            Emit(0x224B, 0x5289, 0x1613, 0x5382, 0x7801);
            a.EmitBranch(M68kCondition.True, "method:rle:BB3");
            a.Mark("exit");
            Emit(0x200A);
            Return(variant == "live" ? 5 : 1);
            (mask, wanted) = (0xF1F8, 0xB010);
        }
        else if (pattern == "decode")
        {
            if (variant != "unbounded") Emit(0x0283, 0, 65535);
            Emit(0x7A00);
            a.EmitBranch(M68kCondition.True, "method:rle:BB1");
            a.Mark("method:rle:BB2");
            Emit(0x5285);
            a.Mark("method:rle:BB1");
            Emit(0x2005, 0xB083);
            a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
            Emit(0x204A, 0x5288, 0x7000, 0x1012, 0x2240, 0x2448, 0x528A, 0x1010, 0x2400);
            a.Mark("method:rle:BB3");
            Emit(0x2209, 0x5389, 0x4A81);
            a.EmitBranch(M68kCondition.LessOrEqual, "method:rle:BB2");
            if (variant == "external") a.Mark("external");
            Emit(0x200B, 0x5280, variant == "wrong-byte" ? 0x1681 : 0x1682, 0x2640);
            a.EmitBranch(M68kCondition.True, "method:rle:BB3");
            a.Mark("exit");
            Emit(0x200B);
            Return(variant == "live" ? 9 : 1);
            (mask, wanted) = (0xFFF8, 0x51C8);
        }
        else if (pattern == "select")
        {
            Emit(0xB280);
            a.EmitBranch(M68kCondition.CarrySet, "method:select:BB2");
            Emit(0x7000);
            Return(variant == "returns" ? 3 : 1);
            a.Mark("method:select:BB2");
            if (variant == "external") a.Mark("external");
            Emit(0x70FF);
            Return(1);
            (mask, wanted) = (0xF1F8, 0x9180);
        }
        else
        {
            Emit(0xD282);
            if (pattern == "pair") Emit(0xD3C0);
            Emit(variant == "wrong-compare" ? 0xB283 : 0xB282);
            if (pattern == "pair") Emit(0x55C0, 0x4880, 0x48C0, 0x4480, 0xD3C0);
            else
            {
                a.EmitBranch(M68kCondition.CarryClear, "exit");
                if (variant == "external") a.Mark("external");
                Emit(0x5289);
                a.Mark("exit");
            }
            Emit(0x2609);
            Return(variant == "live" ? 11 : 10);
            (mask, wanted) = (0xF1F8, pattern == "carry" ? 0x9180 : 0xD180);
        }
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Equal(optimized, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & mask) == wanted));
    }

    [Theory]
    [CpuBudget(54, 4250, 60, 1133, 56, 629, 56, 629, nameof(RunFixture.Encode))]
    [CpuBudget(44, 1984, 46, 725, 44, 233, 44, 233, nameof(RunFixture.Decode))]
    [CpuBudget(44, 1984, 46, 725, 44, 233, 44, 233, nameof(RunFixture.DecodePointer))]
    [CpuBudget(54, 4250, 56, 1130, 56, 629, 56, 629, nameof(RunFixture.EncodePointer))]
    [CpuBudget(30, 116, 30, 22, 30, 10, 30, 10, nameof(RunFixture.AddCarry))]
    [CpuBudget(30, 120, 40, 30, 40, 15, 40, 15, nameof(RunFixture.AddPair))]
    [CpuBudget(32, 120, 32, 23, 32, 11, 32, 11, nameof(RunFixture.SubCarry))]
    [CpuBudget(30, 120, 38, 29, 38, 14, 38, 14, nameof(RunFixture.SubPair))]
    [CpuBudget(12, 58, 12, 12, 12, 4, 12, 4, nameof(RunFixture.SelectMask))]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, nameof(RunFixture.SelectByte))]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, nameof(RunFixture.SelectFlag))]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, nameof(RunFixture.SelectPair))]
    [CpuBudget(16, 64, 14, 14, 14, 5, 14, 5, nameof(RunFixture.SelectSignedMask))]
    [CpuBudget(14, 60, 14, 13, 14, 5, 14, 5, nameof(RunFixture.SelectInvertedByte))]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, nameof(RunFixture.SelectSmall))]
    [CpuBudget(16, 64, 16, 14, 16, 6, 16, 6, nameof(RunFixture.SelectNegative))]
    [CpuBudget(18, 64, 18, 14, 18, 5, 18, 5, nameof(RunFixture.SelectSigned))]
    [CpuBudget(22, 82, 22, 17, 22, 7, 22, 7, nameof(RunFixture.SelectValue))]
    [CpuBudget(26, 100, 26, 21, 26, 8, 26, 8, nameof(RunFixture.SelectTwo))]
    public void Compiled(M68kCpuTarget cpuTarget, M68kCpuModel model, int bytes, int cycles,
        string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(RunFixture).Assembly.Location,
            EntryPoint = typeof(RunFixture).FullName + "::" + name, IncludedExportNames = [],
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
        var bus = new TestBus(0x100000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int dst = 0x20000;
        long measured = 0;
        bool runs = name.StartsWith("Encode", StringComparison.Ordinal) || name.StartsWith("Decode", StringComparison.Ordinal);
        if (runs)
        {
            bool encode = name[0] == 'E';
            foreach (int length in new[] { 64, 0, 1, 2, 254, 255, 256, 511, 65535 })
            {
                byte[] raw = Enumerable.Range(0, length).Select(i => (byte)(i / 4 * 37)).ToArray();
                CheckRun(raw);
                CheckRun(Enumerable.Repeat((byte)255, length).ToArray());
                CheckRun(Enumerable.Range(0, length).Select(i => (byte)i).ToArray());
            }
            if (!encode) CheckRun([1, 2, 3], [0, 44, 1, 1, 0, 22, 1, 2, 1, 3, 0, 55]);

            void CheckRun(byte[] raw, byte[]? pairs = null)
            {
                if (pairs == null)
                {
                    List<byte> data = [];
                    for (int i = 0; i < raw.Length;)
                    {
                        int start = i;
                        byte value = raw[i++];
                        while (i < raw.Length && i - start < 255 && raw[i] == value) i++;
                        data.Add((byte)(i - start));
                        data.Add(value);
                    }
                    pairs = data.ToArray();
                }
                var source = encode ? raw : pairs;
                var expected = encode ? pairs : raw;
                int address = bus.Memory.Length - source.Length;
                source.CopyTo(bus.Memory, address);
                Array.Fill(bus.Memory, (byte)0xBB, dst - 1, expected.Length + 2);
                Run((uint)address, (uint)(encode ? source.Length : source.Length / 2) | 0xABCD0000,
                    dst, 0, (uint)expected.Length, 500 + 100 * raw.Length);
                Assert.True(expected.AsSpan().SequenceEqual(bus.Memory.AsSpan(dst, expected.Length)));
                Assert.Equal(0xBB, bus.Memory[dst - 1]);
                Assert.Equal(0xBB, bus.Memory[dst + expected.Length]);
            }
        }
        else
        {
            uint[] values = [0x80000000, 0, 1, 2, 0x7FFFFFFF, 0xFFFFFFFE, 0xFFFFFFFF, 0x5555AAAA];
            foreach (uint a in values)
            foreach (uint b in values)
            foreach (uint x in values)
            {
                uint y = ~b;
                ulong left = ((ulong)x << 32) | a;
                ulong right = ((ulong)(name.EndsWith("Pair", StringComparison.Ordinal) ? y : 0) << 32) | b;
                ulong result = name.StartsWith("Add", StringComparison.Ordinal) ? left + right : left - right;
                uint expected = name switch
                {
                    "SelectMask" => a < b ? uint.MaxValue : 0,
                    "SelectByte" => a < b ? 255u : 0,
                    "SelectFlag" => a == b ? 0u : 1,
                    "SelectPair" => a < b ? 9u : 8,
                    "SelectSignedMask" => (int)a >= (int)b ? 0u : uint.MaxValue,
                    "SelectInvertedByte" => a != b ? 0u : 255u,
                    "SelectSmall" => (int)a > (int)b ? 57u : 0u,
                    "SelectNegative" => (int)a < (int)b ? unchecked((uint)-8) : unchecked((uint)-7),
                    "SelectSigned" => (int)a < (int)b ? 1u : uint.MaxValue,
                    "SelectValue" => a < b ? x : 0,
                    "SelectTwo" => a < b ? x : y,
                    _ => (uint)(result >> 32)
                };
                Run(a, b, x, y, expected, 200);
                if (!name.StartsWith("Select", StringComparison.Ordinal)) Assert.Equal((uint)result, bus.ReadLong(0x2010));
            }
        }
        output.WriteLine($"BENCH {cpuTarget} {name} {image.Code.Length} {measured}");
        Assert.InRange(measured, 1, cycles);

        void Run(uint a, uint b, uint x, uint y, uint expected, int limit)
        {
            bus.WriteLong(0x2000, a);
            bus.WriteLong(0x2004, b);
            bus.WriteLong(0x2008, x);
            bus.WriteLong(0x200C, y);
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int i = 0; i < 8; i++) cpu.State.D[i] = 0xCAFE0000u + (uint)i;
            for (int n = 0; n < limit && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            // The mixed case alone can hide a regression on the
            // all-equal path or the mismatch path through every packet.
            if (runs && name.StartsWith("Encode", StringComparison.Ordinal) && (b & 65535) == 64)
            {
                var (constant, distinct) = cpuTarget switch
                {
                    M68kCpuTarget.M68000 => (3800, 5690),
                    M68kCpuTarget.M68020 when name == nameof(RunFixture.EncodePointer) => (980, 1610),
                    M68kCpuTarget.M68020 => (983, 1613),
                    M68kCpuTarget.M68040 => (584, 773),
                    M68kCpuTarget.M68060 => (584, 773),
                    _ => throw new ArgumentOutOfRangeException(nameof(cpuTarget))
                };
                int budget = expected switch { 2 => constant, 128 => distinct, _ => cycles };
                Assert.InRange((long)cpu.State.Cycles, 1, budget);
            }
            // Report the first 64-byte stream or the worst scalar path.
            if (measured == 0 || !runs) measured = Math.Max(measured, (long)cpu.State.Cycles);
        }
    }
}

public static unsafe class RunFixture
{
    public static int Encode()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int i = 0, j = 0;
        while (i < n)
        {
            byte value = p[i++];
            int run = 1;
            while (i < n && run < 255 && p[i] == value)
            {
                i++;
                run++;
            }
            dst[j++] = (byte)run;
            dst[j++] = value;
        }
        return j;
    }

    public static int Decode()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            int run = p[2 * i];
            byte value = p[2 * i + 1];
            for (int k = 0; k < run; k++) dst[j++] = value;
        }
        return j;
    }

    public static int DecodePointer()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var end = dst;
        for (int i = 0; i < n; i++)
        {
            int run = *p++;
            byte value = *p++;
            while (run-- > 0) *end++ = value;
        }
        return (int)(end - dst);
    }

    public static int EncodePointer()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int n = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var dst = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var end = dst;
        while (n > 0)
        {
            byte value = *p++;
            n--;
            int run = 1;
            while (n > 0 && run < 255 && *p == value)
            {
                p++;
                n--;
                run++;
            }
            *end++ = (byte)run;
            *end++ = value;
        }
        return (int)(end - dst);
    }

    public static int AddCarry()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint hi = APTR.ReadUInt32((APTR)0x2008, 0);
        uint low = a + b;
        if (low < a) hi++;
        APTR.WriteUInt32((APTR)0x2010, 0, low);
        return (int)hi;
    }

    public static int AddPair()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint hi = APTR.ReadUInt32((APTR)0x2008, 0), extra = APTR.ReadUInt32((APTR)0x200C, 0);
        uint low = a + b;
        hi = hi + extra + (low < a ? 1u : 0u);
        APTR.WriteUInt32((APTR)0x2010, 0, low);
        return (int)hi;
    }

    public static int SubCarry()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint hi = APTR.ReadUInt32((APTR)0x2008, 0);
        uint low = a - b;
        if (a < b) hi--;
        APTR.WriteUInt32((APTR)0x2010, 0, low);
        return (int)hi;
    }

    public static int SubPair()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint hi = APTR.ReadUInt32((APTR)0x2008, 0), extra = APTR.ReadUInt32((APTR)0x200C, 0);
        uint low = a - b;
        hi = hi - extra - (a < b ? 1u : 0u);
        APTR.WriteUInt32((APTR)0x2010, 0, low);
        return (int)hi;
    }

    public static int SelectMask()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return a < b ? -1 : 0;
    }

    public static int SelectByte()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return a < b ? 255 : 0;
    }

    public static int SelectFlag()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return a == b ? 0 : 1;
    }

    public static int SelectPair()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return a < b ? 9 : 8;
    }

    public static int SelectSignedMask()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return (int)a >= (int)b ? 0 : -1;
    }

    public static int SelectInvertedByte()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return a != b ? 0 : 255;
    }

    public static int SelectSmall()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return (int)a > (int)b ? 57 : 0;
    }

    public static int SelectNegative()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return (int)a < (int)b ? -8 : -7;
    }

    public static int SelectSigned()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        return (int)a < (int)b ? 1 : -1;
    }

    public static int SelectValue()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint x = APTR.ReadUInt32((APTR)0x2008, 0);
        return a < b ? (int)x : 0;
    }

    public static int SelectTwo()
    {
        uint a = APTR.ReadUInt32((APTR)0x2000, 0), b = APTR.ReadUInt32((APTR)0x2004, 0);
        uint x = APTR.ReadUInt32((APTR)0x2008, 0), y = APTR.ReadUInt32((APTR)0x200C, 0);
        return a < b ? (int)x : (int)y;
    }
}
