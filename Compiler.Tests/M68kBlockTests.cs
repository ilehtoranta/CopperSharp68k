/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kBlockTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(M68kCpuTarget.M68020, false, false)]
    [InlineData(M68kCpuTarget.M68040, false, false)]
    [InlineData(M68kCpuTarget.M68060, false, false)]
    [InlineData(M68kCpuTarget.M68020, true, false)]
    [InlineData(M68kCpuTarget.M68040, false, true)]
    [InlineData(M68kCpuTarget.M68060, true, true)]
    public void ShiftThroughTemporaryPreservesLiveOutputs(M68kCpuTarget target, bool carry, bool temporary)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2002); // MOVE.L D2,D0
        a.EmitWord(0xE288); // LSR.L #1,D0
        a.EmitWord(0x2400); // MOVE.L D0,D2
        a.SetInstructionEffects(a.Offset, new((ushort)(temporary ? 5 : 4), 0, 128, 128,
            carry ? M68kConditionCodeSet.Carry : M68kConditionCodeSet.None, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(target);
        var code = M68kInstructionDataflow.Analyze(a).Instructions;
        // Shifting D2 directly preserves X. A final MOVE.L restores
        // the live copy in D0 and clears carry without changing X.
        Assert.Equal(carry || temporary ? new[] { 0xE28A, 0x2002, 0x4E75 } : new[] { 0xE28A, 0x4E75 },
            code.Select(i => (int)i.Opcode).ToArray());
    }

    [Theory]
    [InlineData("join", "exact", true)]
    [InlineData("join", "gap", false)]
    [InlineData("join", "duplicate", false)]
    [InlineData("join", "external", false)]
    [InlineData("join", "live", false)]
    [InlineData("join", "flags", false)]
    [InlineData("join", "other-cpu", true)]
    [InlineData("count", "exact", true)]
    [InlineData("count", "live", false)]
    [InlineData("count", "flags", false)]
    [InlineData("count", "other-cpu", true)]
    [InlineData("count", "mask", false)]
    [InlineData("scan", "exact", true)]
    [InlineData("scan", "live", false)]
    [InlineData("scan", "mask", false)]
    [InlineData("scan", "external", false)]
    [InlineData("scan", "flags", false)]
    [InlineData("scan", "other-cpu", true)]
    public void RequiresExactPatternAndDeadScratch(string pattern, string variant, bool optimized)
    {
        var a = new M68kAssembler();
        void Emit(params int[] words)
        {
            foreach (int word in words) a.EmitWord((ushort)word);
        }
        const string loop = "method:block:BB1";
        int live, mask, wanted;
        if (pattern == "join")
        {
            Emit(0x0287, 0, 0xffff, 0x7C00);
            a.Mark(loop);
            Emit(0xBC87);
            a.EmitBranch(M68kCondition.GreaterOrEqual, "exit");
            for (int field = 0; field < 3; field++)
            {
                if (field == 1 && variant == "external") a.Mark("external");
                Emit(0x2206, 0x2401, 0xD482, 0xD481, 0x2002);
                if (field == 1) Emit(0x5280);
                if (field == 2) Emit(variant == "gap" ? 0x5680 : 0x5480);
                Emit(0x2649, 0xD7C0, variant == "duplicate" ? 0x2445 : 0x2445 - field, 0xD5C6, 0x1012, 0x1680);
            }
            Emit(0x5286);
            live = variant == "live" ? 192 : 128;
            mask = 0xF1F8;
            wanted = 0x10D8;
        }
        else if (pattern == "count")
        {
            Emit(0x7200);
            a.Mark(loop);
            Emit(0x4A82);
            a.EmitBranch(M68kCondition.Equal, "exit");
            Emit(variant == "mask" ? 0x7002 : 0x7001, 0xC082, 0xD280, 0xE28A);
            live = variant == "live" ? 3 : 2;
            mask = 0xF1F8;
            wanted = 0xD140;
        }
        else
        {
            Emit(0x7200, 0x4A82);
            a.EmitBranch(M68kCondition.NotEqual, loop);
            Emit(0x7020, 0x4E75);
            a.Mark(loop);
            Emit(0x0802, variant == "mask" ? 1 : 0);
            a.EmitBranch(M68kCondition.NotEqual, "exit");
            if (variant == "external") a.Mark("external");
            Emit(0x5281, 0xE28A);
            live = variant == "live" ? 6 : 2;
            mask = 0xFF00;
            wanted = 0x6400;
        }
        a.EmitBranch(M68kCondition.True, loop);
        a.Mark("exit");
        a.SetInstructionEffects(a.Offset, new((ushort)live, 0, 128, 128,
            variant == "flags" ? M68kConditionCodeSet.Extend : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        Emit(0x4E75);
        a.OptimizeForCpu(variant == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        output.WriteLine(a.RenderAssembly(M68kCpuTarget.M68000));
        Assert.Equal(optimized, M68kInstructionDataflow.Analyze(a).Instructions.Any(i => (i.Opcode & mask) == wanted));
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (var b in Budgets)
        {
            yield return [b.Name, b.Width, b.Channels, M68kCpuTarget.M68000, b.Size00, b.Cycles00];
            yield return [b.Name, b.Width, b.Channels, M68kCpuTarget.M68020, b.Size20, b.Cycles20];
            yield return [b.Name, b.Width, b.Channels, M68kCpuTarget.M68040, b.Size40, b.Cycles40];
            yield return [b.Name, b.Width, b.Channels, M68kCpuTarget.M68060, b.Size60, b.Cycles60];
        }
    }

    private static readonly (string Name, int Width, int Channels, int Size00, int Cycles00,
        int Size20, int Cycles20, int Size40, int Cycles40, int Size60, int Cycles60)[] Budgets =
    [
        (nameof(BlockFixture.CopyByte), 1, 0, 356, 2268, 350, 728, 372, 196, 372, 196),
        (nameof(BlockFixture.Join3Byte), 1, 3, 44, 3072, 50, 1053, 44, 268, 44, 268),
        (nameof(BlockFixture.Join4Byte), 1, 4, 54, 3868, 60, 1313, 54, 333, 54, 333),
        (nameof(BlockFixture.Split3Byte), 1, -3, 50, 3084, 50, 1053, 44, 268, 44, 268),
        (nameof(BlockFixture.Split4Byte), 1, -4, 54, 3864, 64, 1316, 56, 336, 56, 336),
        (nameof(BlockFixture.CopyWord), 2, 0, 276, 2272, 274, 732, 290, 191, 290, 191),
        (nameof(BlockFixture.Join3Word), 2, 3, 52, 3088, 54, 1056, 48, 270, 48, 270),
        (nameof(BlockFixture.Join4Word), 2, 4, 60, 3876, 62, 1316, 62, 339, 62, 339),
        (nameof(BlockFixture.Split3Word), 2, -3, 52, 3088, 54, 1056, 48, 270, 48, 270),
        (nameof(BlockFixture.Split4Word), 2, -4, 60, 3876, 62, 1316, 62, 339, 62, 339),
        (nameof(BlockFixture.CopyLong), 4, 0, 276, 2788, 274, 732, 290, 191, 290, 191),
        (nameof(BlockFixture.Join3Long), 4, 3, 52, 4624, 54, 1056, 48, 270, 48, 270),
        (nameof(BlockFixture.Join4Long), 4, 4, 60, 5924, 62, 1316, 62, 339, 62, 339),
        (nameof(BlockFixture.Split3Long), 4, -3, 52, 4624, 54, 1056, 48, 270, 48, 270),
        (nameof(BlockFixture.Split4Long), 4, -4, 60, 5924, 62, 1316, 62, 339, 62, 339),
        (nameof(BlockFixture.Sparse), 0, 0, 24, 1138, 26, 237, 24, 166, 24, 166),
        (nameof(BlockFixture.Dense), 0, 0, 20, 938, 20, 265, 20, 133, 20, 133),
        (nameof(BlockFixture.Fixed), 0, 0, 22, 820, 24, 302, 22, 102, 22, 102),
        (nameof(BlockFixture.TestBits), 0, 0, 20, 938, 24, 269, 20, 133, 20, 133),
        (nameof(BlockFixture.Leading), 0, 0, 24, 752, 28, 171, 24, 101, 24, 101),
        (nameof(BlockFixture.Trailing), 0, 0, 24, 816, 28, 235, 24, 101, 24, 101),
        (nameof(BlockFixture.First), 0, 0, 24, 816, 28, 235, 24, 101, 24, 101),
        (nameof(BlockFixture.Last), 0, 0, 18, 942, 22, 237, 20, 102, 20, 102),
        (nameof(BlockFixture.Length), 0, 0, 18, 814, 22, 237, 20, 102, 20, 102),
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Compiled(string name, int width, int channels, M68kCpuTarget target, int bytes, int cycles)
    {
        var model = target switch
        {
            M68kCpuTarget.M68000 => M68kCpuModel.M68000,
            M68kCpuTarget.M68020 => M68kCpuModel.M68020,
            M68kCpuTarget.M68040 => M68kCpuModel.M68040,
            M68kCpuTarget.M68060 => M68kCpuModel.M68060,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(BlockFixture).Assembly.Location,
            EntryPoint = typeof(BlockFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var asm = new M68kAssembler();
        for (int n = 0; n < image.Code.Length; n += 2)
            asm.EmitWord((ushort)(image.Code[n] << 8 | image.Code[n + 1]));
        if (channels != 0)
        {
            var instructions = M68kInstructionDataflow.Analyze(asm).Instructions;
            Assert.Equal(target != M68kCpuTarget.M68020, instructions.Any(i => (i.Opcode & 0xFFF8) == 0x51C8));
            if (target == M68kCpuTarget.M68020)
                Assert.Contains(instructions, i => (i.Opcode & 0xFFF8) == 0x5380);
        }
        output.WriteLine($"ASM {target} {name} " + string.Join(" ", asm.RenderAssembly(target)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus(0x400000);
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        const int buffer = 0x90000;
        long measured = 0;
        if (width == 0)
        {
            foreach (uint value in new uint[] { 0, 1, 0x80000000, 0xFFFFFFFF, 0xAAAAAAAA, 0x55555555,
                0x7FFFFFFF, 0x12345678, 0x0000FFFF, 0xFFFF0000 }) CheckBits(value);
            for (int i = 0; i < 32; i++)
            {
                CheckBits(1u << i);
                CheckBits(~(1u << i));
            }
            for (uint i = 0; i < 256; i++) CheckBits(i * 0x9E3779B9);
        }
        else if (channels == 0)
        {
            foreach (int count in new[] { 0, 1, 2, 15, 63, 64, 65, 127, 128, 65535, 65536, 65537, 131073 })
            {
                foreach (int gap in new[] { -width, 0, width, count * width + 4 })
                    CheckCopy(count, buffer, buffer + gap);
                if (width == 1) CheckCopy(count, buffer + 1, buffer + 3);
            }
        }
        else
        {
            foreach (int count in new[] { 0, 1, 2, 7, 64, 65535 }) CheckLayout(count, false);
            CheckLayout(64, true);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {measured}");
        Assert.InRange(measured, 1, cycles);

        uint Execute(int limit, bool measure)
        {
            bus.WriteLong(0x18000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int r = 0; r < 8; r++) cpu.State.D[r] = 0xCAFE0000u + (uint)r;
            for (int n = 0; n < limit && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            if (measure) measured = Math.Max(measured, (long)cpu.State.Cycles);
            return cpu.State.D[0];
        }

        void CheckBits(uint x)
        {
            bus.WriteLong(0x2000, x);
            int expected = name switch
            {
                "First" => x == 0 ? -1 : BitOperations.TrailingZeroCount(x),
                "Trailing" => BitOperations.TrailingZeroCount(x),
                "Leading" => BitOperations.LeadingZeroCount(x),
                "Last" => 31 - BitOperations.LeadingZeroCount(x),
                "Length" => 32 - BitOperations.LeadingZeroCount(x),
                _ => BitOperations.PopCount(x)
            };
            Assert.Equal((uint)expected, Execute(1000, true));
        }

        void CheckCopy(int count, int src, int dst)
        {
            int length = count * width, start = Math.Min(src, dst) - 4;
            int size = Math.Abs(dst - src) + length + 8;
            var region = bus.Memory.AsSpan(start, size);
            for (int i = 0; i < size; i++) region[i] = (byte)(i * 73 + (i >> 7));
            var expected = region.ToArray();
            Array.Copy(expected, src - start, expected, dst - start, length);
            bus.WriteLong(0x2000, (uint)src);
            bus.WriteLong(0x2004, (uint)dst);
            bus.WriteLong(0x2008, (uint)count);
            Execute(500 + count * 16, count == 64);
            Assert.True(region.SequenceEqual(expected));
        }

        void CheckLayout(int count, bool overlap)
        {
            int fields = Math.Abs(channels);
            int[] planes = [0x200000, 0x250000, 0x2A0000, 0x2F0000];
            if (overlap) planes[1] = buffer + width;
            bus.WriteLong(0x2000, buffer);
            bus.WriteLong(0x2004, 0xDEAD0000u | (uint)count);
            int length = count * width;
            Fill(buffer, fields * length, 71);
            for (int field = 0; field < fields; field++)
            {
                bus.WriteLong((uint)(0x2008 + 4 * field), (uint)planes[field]);
                Fill(planes[field], length, 37 * field);
            }
            var expected = (byte[])bus.Memory.Clone();
            for (int i = 0; i < count; i++)
            for (int field = 0; field < fields; field++)
            {
                int record = buffer + (i * fields + field) * width, plane = planes[field] + i * width;
                Array.Copy(expected, channels > 0 ? plane : record, expected, channels > 0 ? record : plane, width);
            }
            Assert.Equal((uint)count, Execute(500 + 100 * count, count == 64 && !overlap));
            Assert.True(expected.AsSpan(buffer - 4).SequenceEqual(bus.Memory.AsSpan(buffer - 4)));

            void Fill(int start, int size, int seed)
            {
                for (int i = -4; i < size + 4; i++) bus.Memory[start + i] = (byte)(seed + i * 19 + (i >> 8));
            }
        }
    }
}

public static unsafe class BlockFixture
{
    public static void CopyByte()
    {
        var source = (void*)APTR.ReadUInt32((APTR)0x2000, 0);
        var destination = (void*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        new Span<byte>(source, count).CopyTo(new Span<byte>(destination, count));
    }

    public static int Join3Byte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            p[3 * i] = a[i];
            p[3 * i + 1] = b[i];
            p[3 * i + 2] = c[i];
        }
        return count;
    }

    public static int Join4Byte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (byte*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            p[4 * i] = a[i];
            p[4 * i + 1] = b[i];
            p[4 * i + 2] = c[i];
            p[4 * i + 3] = d[i];
        }
        return count;
    }

    public static int Split3Byte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[3 * i];
            b[i] = p[3 * i + 1];
            c[i] = p[3 * i + 2];
        }
        return count;
    }

    public static int Split4Byte()
    {
        var p = (byte*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (byte*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (byte*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (byte*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (byte*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[4 * i];
            b[i] = p[4 * i + 1];
            c[i] = p[4 * i + 2];
            d[i] = p[4 * i + 3];
        }
        return count;
    }

    public static void CopyWord()
    {
        var source = (void*)APTR.ReadUInt32((APTR)0x2000, 0);
        var destination = (void*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        new Span<ushort>(source, count).CopyTo(new Span<ushort>(destination, count));
    }

    public static int Join3Word()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            p[3 * i] = a[i];
            p[3 * i + 1] = b[i];
            p[3 * i + 2] = c[i];
        }
        return count;
    }

    public static int Join4Word()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (ushort*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            p[4 * i] = a[i];
            p[4 * i + 1] = b[i];
            p[4 * i + 2] = c[i];
            p[4 * i + 3] = d[i];
        }
        return count;
    }

    public static int Split3Word()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[3 * i];
            b[i] = p[3 * i + 1];
            c[i] = p[3 * i + 2];
        }
        return count;
    }

    public static int Split4Word()
    {
        var p = (ushort*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (ushort*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (ushort*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (ushort*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (ushort*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[4 * i];
            b[i] = p[4 * i + 1];
            c[i] = p[4 * i + 2];
            d[i] = p[4 * i + 3];
        }
        return count;
    }

    public static void CopyLong()
    {
        var source = (void*)APTR.ReadUInt32((APTR)0x2000, 0);
        var destination = (void*)APTR.ReadUInt32((APTR)0x2004, 0);
        int count = (int)APTR.ReadUInt32((APTR)0x2008, 0);
        new Span<uint>(source, count).CopyTo(new Span<uint>(destination, count));
    }

    public static int Join3Long()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            p[3 * i] = a[i];
            p[3 * i + 1] = b[i];
            p[3 * i + 2] = c[i];
        }
        return count;
    }

    public static int Join4Long()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (uint*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            p[4 * i] = a[i];
            p[4 * i + 1] = b[i];
            p[4 * i + 2] = c[i];
            p[4 * i + 3] = d[i];
        }
        return count;
    }

    public static int Split3Long()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2010, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[3 * i];
            b[i] = p[3 * i + 1];
            c[i] = p[3 * i + 2];
        }
        return count;
    }

    public static int Split4Long()
    {
        var p = (uint*)APTR.ReadUInt32((APTR)0x2000, 0);
        int count = (ushort)APTR.ReadUInt32((APTR)0x2004, 0);
        var a = (uint*)APTR.ReadUInt32((APTR)0x2008, 0);
        var b = (uint*)APTR.ReadUInt32((APTR)0x200C, 0);
        var c = (uint*)APTR.ReadUInt32((APTR)0x2010, 0);
        var d = (uint*)APTR.ReadUInt32((APTR)0x2014, 0);
        for (int i = 0; i < count; i++)
        {
            a[i] = p[4 * i];
            b[i] = p[4 * i + 1];
            c[i] = p[4 * i + 2];
            d[i] = p[4 * i + 3];
        }
        return count;
    }

    public static int Sparse()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        while (x != 0)
        {
            x &= x - 1;
            count++;
        }
        return count;
    }

    public static int Dense()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        while (x != 0)
        {
            count += (int)(x & 1);
            x >>= 1;
        }
        return count;
    }

    public static int Fixed()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        for (int i = 0; i < 32; i++)
        {
            count += (int)(x & 1);
            x >>= 1;
        }
        return count;
    }

    public static int TestBits()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        while (x != 0)
        {
            if ((x & 1) != 0) count++;
            x >>= 1;
        }
        return count;
    }

    public static int Leading()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        if (x == 0) return 32;
        while ((x & 0x80000000u) == 0)
        {
            count++;
            x <<= 1;
        }
        return count;
    }

    public static int Trailing()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        if (x == 0) return 32;
        while ((x & 1) == 0)
        {
            count++;
            x >>= 1;
        }
        return count;
    }

    public static int First()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        if (x == 0) return -1;
        while ((x & 1) == 0)
        {
            x >>= 1;
            count++;
        }
        return count;
    }

    public static int Last()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        count = -1;
        while (x != 0)
        {
            x >>= 1;
            count++;
        }
        return count;
    }

    public static int Length()
    {
        uint x = APTR.ReadUInt32((APTR)0x2000, 0);
        int count = 0;
        while (x != 0)
        {
            x >>= 1;
            count++;
        }
        return count;
    }
}
