/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, nameof(FixedReadFixture.InputSum))]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, nameof(FixedReadFixture.InputDifference))]
    [CpuBudget(12, 54, 12, 12, 12, 3, 12, 3, nameof(FixedReadFixture.HighInput))]
    [CpuBudget(12, 56, 12, 11, 12, 4, 12, 4, nameof(FixedReadFixture.TwoReads))]
    [CpuBudget(18, 94, 18, 20, 18, 7, 18, 7, nameof(FixedReadFixture.KeepCall))]
    [CpuBudget(10, 48, 10, 10, 10, 3, 10, 3, nameof(FixedReadFixture.Discard))]
    [CpuBudget(20, 80, 20, 16, 20, 5, 20, 5, nameof(FixedReadFixture.Publish))]
    [CpuBudget(16, 56, 16, 12, 16, 4, 16, 4, nameof(FixedReadFixture.Guarded))]
    [CpuBudget(16, 90, 16, 19, 16, 6, 16, 6, nameof(FixedReadFixture.KeepSecond))]
    [CpuBudget(16, 52, 16, 13, 16, 6, 16, 6, nameof(FixedReadFixture.ByteSum))]
    [CpuBudget(16, 56, 16, 13, 16, 6, 16, 6, nameof(FixedReadFixture.WordSum))]
    [CpuBudget(16, 56, 16, 13, 16, 6, 16, 6, nameof(FixedReadFixture.ByteWord))]
    [CpuBudget(20, 64, 18, 15, 18, 7, 18, 7, nameof(FixedReadFixture.SignedLow))]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, nameof(FixedReadFixture.ByteOnly))]
    [CpuBudget(8, 32, 8, 8, 8, 3, 8, 3, nameof(FixedReadFixture.WordOnly))]
    [CpuBudget(10, 48, 10, 10, 10, 3, 10, 3, nameof(FixedReadFixture.ReadAgain))]
    [CpuBudget(10, 82, 10, 18, 10, 5, 10, 5, nameof(FixedReadFixture.AgainHeld))]
    [CpuBudget(16, 128, 16, 28, 16, 9, 16, 9, nameof(FixedReadFixture.TwiceHeld))]
    [CpuBudget(20, 140, 20, 31, 20, 10, 20, 10, nameof(FixedReadFixture.TwiceFar))]
    [CpuBudget(16, 72, 16, 14, 16, 5, 16, 5, nameof(FixedReadFixture.TwiceThenWrite))]
    [CpuBudget(16, 74, 16, 15, 16, 5, 16, 5, nameof(FixedReadFixture.ThreeReads))]
    [CpuBudget(20, 104, 20, 24, 20, 8, 20, 8, nameof(FixedReadFixture.OneOrTwo))]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, nameof(FixedReadFixture.AddNearPair))]
    [CpuBudget(18, 80, 18, 15, 18, 6, 18, 6, nameof(FixedReadFixture.Intervening))]
    [CpuBudget(10, 50, 10, 11, 10, 3, 10, 3, nameof(FixedReadFixture.TwiceWithOffset))]
    public void CompiledFixedReads(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        var image = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(FixedReadFixture).Assembly.Location,
            EntryPoint = typeof(FixedReadFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        output.WriteLine($"ASM {target} {name} {Convert.ToHexString(image.Code)}");
        M68kBudgetChecks.AssertAllocation(image);
        var bus = new TraceBus();
        ResidentCodeSizeExecutionTests.LoadImage(image.Image, 0x10000).CopyTo(bus.Inner.Memory, 0x10000);
        long peak = 0;
        uint low = 0x18000;
        const uint left = 0x3040, right = 0x3044, far = 0x33000;
        foreach (uint x in new uint[] { 0, 1, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        foreach (uint y in new uint[] { 0, 2, 0xF1234567 })
        {
            bus.Inner.WriteLong(left, x);
            bus.Inner.WriteLong(right, y);
            bus.Inner.WriteLong(far, y);
            bus.Inner.WriteLong(0x18000, 0x1000);
            bus.Accesses.Clear();
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x18000);
            for (int n = 0; n < 128 && cpu.State.ProgramCounter != 0x1000; n++)
            {
                cpu.ExecuteInstruction();
                low = Math.Min(low, cpu.State.A[7]);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x18004u, cpu.State.A[7]);
            var expected = name switch
            {
                nameof(FixedReadFixture.ByteSum) => (byte)x + (uint)(byte)y,
                nameof(FixedReadFixture.WordSum) => (ushort)x + (uint)(ushort)y,
                nameof(FixedReadFixture.ByteWord) => (byte)x ^ (uint)(ushort)y,
                nameof(FixedReadFixture.SignedLow) => unchecked((uint)(sbyte)x) - (byte)y,
                nameof(FixedReadFixture.ByteOnly) => (byte)x,
                nameof(FixedReadFixture.WordOnly) => (ushort)x,
                nameof(FixedReadFixture.InputSum) => x + y,
                nameof(FixedReadFixture.InputDifference) => x - y,
                nameof(FixedReadFixture.HighInput) => y - x,
                nameof(FixedReadFixture.TwoReads) => 0u,
                nameof(FixedReadFixture.KeepCall) => x | y,
                nameof(FixedReadFixture.KeepSecond) => y ^ x,
                nameof(FixedReadFixture.Guarded) => x == 0 ? 1u : y,
                nameof(FixedReadFixture.Publish) => x ^ 0xF1234567u,
                nameof(FixedReadFixture.ReadAgain) or nameof(FixedReadFixture.AgainHeld) => x,
                nameof(FixedReadFixture.TwiceHeld) => x + x,
                nameof(FixedReadFixture.TwiceFar) => 0u,
                nameof(FixedReadFixture.TwiceThenWrite) => x + 1,
                nameof(FixedReadFixture.ThreeReads) => unchecked(x * 3),
                nameof(FixedReadFixture.OneOrTwo) => x == 0 ? 3u : x,
                nameof(FixedReadFixture.AddNearPair) => x + x,
                nameof(FixedReadFixture.Intervening) => x + (y ^ x),
                nameof(FixedReadFixture.TwiceWithOffset) => y,
                _ => y
            };
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);

            // Check every access in order, including repeated reads and
            // discarded results. The 68000 may split a long into two words.
            int at = 0;
            switch (name)
            {
                case nameof(FixedReadFixture.AgainHeld):
                case nameof(FixedReadFixture.ReadAgain):
                    Check(left);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.TwiceHeld):
                    Check(left);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.TwiceFar):
                    Check(far);
                    Check(far);
                    break;
                case nameof(FixedReadFixture.TwiceThenWrite):
                    Check(left);
                    Check(left, write: true);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.ThreeReads):
                    Check(left);
                    Check(left);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.OneOrTwo):
                    Check(left);
                    if (x != 0) Check(left);
                    break;
                case nameof(FixedReadFixture.AddNearPair):
                    Check(left);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.Intervening):
                    Check(left);
                    Check(right);
                    Check(left);
                    break;
                case nameof(FixedReadFixture.TwiceWithOffset):
                    Check(right);
                    Check(right);
                    break;
                default:
                    if (name == nameof(FixedReadFixture.HighInput)) Check(far);
                    if (name == nameof(FixedReadFixture.KeepSecond)) Check(right);
                    int width = name switch
                    {
                        nameof(FixedReadFixture.ByteSum) or nameof(FixedReadFixture.ByteOnly) or
                            nameof(FixedReadFixture.ByteWord) or nameof(FixedReadFixture.SignedLow) => 1,
                        nameof(FixedReadFixture.WordSum) or nameof(FixedReadFixture.WordOnly) => 2,
                        _ => 4
                    };
                    Check(left + (uint)(4 - width), width);
                    if (name == nameof(FixedReadFixture.Publish)) Check(right, write: true);
                    if (name is not (nameof(FixedReadFixture.HighInput) or nameof(FixedReadFixture.KeepSecond) or
                        nameof(FixedReadFixture.ByteOnly) or nameof(FixedReadFixture.WordOnly)) &&
                        (name != nameof(FixedReadFixture.Guarded) || x != 0))
                    {
                        if (name == nameof(FixedReadFixture.ByteWord)) width = 2;
                        uint second = name == nameof(FixedReadFixture.TwoReads) ? left : right;
                        Check(second + (uint)(4 - width), width);
                    }
                    break;
            }
            Assert.Equal(bus.Accesses.Count, at);

            void Check(uint address, int accessWidth = 4, bool write = false)
            {
                for (int used = 0; used < accessWidth;)
                {
                    Assert.True(at < bus.Accesses.Count);
                    var (location, size, store) = bus.Accesses[at++];
                    Assert.Equal(address + (uint)used, location);
                    Assert.Equal(write, store);
                    Assert.True(accessWidth == 4 ? size == 2 || used == 0 && size == 4 : size == accessWidth);
                    used += size;
                }
            }
        }
        bool usesStack = name is nameof(FixedReadFixture.AgainHeld) or nameof(FixedReadFixture.KeepCall) or
            nameof(FixedReadFixture.KeepSecond) or nameof(FixedReadFixture.OneOrTwo) or
            nameof(FixedReadFixture.TwiceFar) or nameof(FixedReadFixture.TwiceHeld);
        Assert.Equal(usesStack ? 0x17FFCu : 0x18000u, low);
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }
}

public static class FixedReadFixture
{
    private static uint X() => APTR.ReadUInt32((APTR)0x3040, 0);
    private static uint Y() => APTR.ReadUInt32((APTR)0x3000, 0x44);
    private static uint Far() => APTR.ReadUInt32((APTR)0x33000, 0);
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Held() => APTR.ReadUInt32((APTR)0x3040, 0);

    private static byte XB() => APTR.ReadUInt8((APTR)0x3043, 0);
    private static byte YB() => APTR.ReadUInt8((APTR)0x3000, 0x47);
    private static ushort XW() => APTR.ReadUInt16((APTR)0x3042, 0);
    private static ushort YW() => APTR.ReadUInt16((APTR)0x3000, 0x46);

    public static uint ByteSum() => XB() + (uint)YB();
    public static uint WordSum() => XW() + (uint)YW();
    public static uint ByteWord() => XB() ^ (uint)YW();
    public static uint SignedLow() => unchecked((uint)(sbyte)XB()) - YB();
    public static uint ByteOnly() => XB();
    public static uint WordOnly() => XW();
    public static uint InputSum() => X() + Y();
    public static uint InputDifference() => X() - Y();
    public static uint HighInput() => Far() - X();
    public static uint TwoReads() => X() ^ X();
    public static uint KeepCall() => Held() | Y();
    public static uint KeepSecond() => Y() ^ Held();
    public static uint Discard() { _ = X(); return Y(); }
    public static uint Guarded() => X() == 0 ? 1u : Y();
    public static uint Publish()
    {
        uint x = X();
        APTR.WriteUInt32((APTR)0x3044, 0, x ^ 0xF1234567);
        return Y();
    }

    public static uint AgainHeld() { _ = Held(); return Held(); }
    public static uint ReadAgain() { _ = X(); return X(); }
    public static uint TwiceHeld() => Held() + Held();
    public static uint TwiceFar() => Far() - Far();
    public static uint TwiceThenWrite() { uint old = X(); APTR.WriteUInt32((APTR)0x3040, 0, old + 1); return X(); }
    public static uint ThreeReads() => X() + X() + X();
    public static uint OneOrTwo() => X() == 0 ? 3u : X();
    public static uint AddNearPair() => X() + X();
    public static uint Intervening() => X() + (Y() ^ X());
    public static uint TwiceWithOffset() => Y() | Y();
}
