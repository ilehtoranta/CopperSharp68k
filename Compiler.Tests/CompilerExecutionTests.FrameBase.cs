/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;

namespace CopperSharp.Compiler.Tests;

public sealed partial class CompilerExecutionTests
{
    [Theory]
    [InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000, 1778, 60, 6408)]
    [InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020, 1788, 60, 1371)]
    [InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040, 1778, 60, 547)]
    [InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060, 1778, 60, 547)]
    public void RebuildFramePointerAfterEachNativeWrite(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int saved, int cycles)
    {
        const uint exec = 0x3000, dos = 0x5000, handle = 0x123;
        var image = Compile(target, M68kOutputFormat.Hunk, typeof(ChunkedFrameFixture).FullName + "::Write");
        var bus = CreateHunkBus(image);
        bus.WriteLong(4, exec);
        int start = 0, calls = 0;
        uint buffer = 0;
        bus.RegisterGateway(exec - 552, state => state.D[0] = dos);
        bus.RegisterGateway(exec - 414, state => Assert.Equal(dos, state.A[1]));
        bus.RegisterGateway(dos - 60, state => state.D[0] = handle);
        bus.RegisterGateway(dos - 48, state =>
        {
            Assert.Equal(handle, state.D[1]);
            if (calls++ == 0) buffer = state.D[2];
            Assert.Equal(buffer, state.D[2]);
            int count = Math.Min(20, ChunkedFrameFixture.Sample.Length - start);
            Assert.Equal((uint)count, state.D[3]);
            for (int i = 0; i < count; i++)
            {
                char c = ChunkedFrameFixture.Sample[start++];
                Assert.Equal(c > 255 ? (byte)'?' : (byte)c, bus.Memory[buffer + i]);
            }
            state.D[0] = state.D[3];
            // The caller must reconstruct the frame pointer even if the
            // native code destroys both the argument and address registers.
            state.D[1] = state.D[2] = state.D[3] = 0x55552222;
            state.A[0] = state.A[1] = 0x77773333;
        });
        long actual = 0;
        Assert.Equal(42u, Execute(bus, model, HunkLoadAddress + image.EntryPoint,
            afterReturn: state => actual = (long)state.Cycles));
        Assert.Equal(3, calls);
        Assert.Equal(ChunkedFrameFixture.Sample.Length, start);
        M68kBudgetChecks.AssertAllocation(image, saved);
        Assert.InRange(image.Code.Length, 1, bytes);
        Assert.InRange(actual, 1, cycles);
    }
}

public static class ChunkedFrameFixture
{
    public const string Sample = "abcdefghijklmnopqr\0\u00ff\u0100ABCDEFGHIJ\u00e4abcdefg\u2603\u00fe!";

    public static int Write()
    {
        Console.Write(Sample);
        return 42;
    }
}
