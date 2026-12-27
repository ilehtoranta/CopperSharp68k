/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Runtime;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kOperandCostTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(6, 30, 6, 6, 6, 2, 6, 2)]
    public void ConditionalBitUpdate(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles)
    {
        long peak = 0;
        foreach (bool set in new[] { false, true })
        foreach (ushort bit in new ushort[] { 0, 7, 16, 31 })
        {
            var a = new M68kAssembler();
            a.EmitWord(0x0800); a.EmitWord(bit); // BTST #bit,D0
            a.EmitBranch(set ? M68kCondition.NotEqual : M68kCondition.Equal, "done");
            a.EmitWord(set ? (ushort)0x08C0 : (ushort)0x0880); a.EmitWord(bit);
            a.Mark("done");
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.InRange(code.Length, 1, bytes);
            foreach (uint value in new[] { 0u, uint.MaxValue })
            {
                var bus = new TestBus();
                code.CopyTo(bus.Memory, 0x10000);
                bus.WriteLong(0x200000, 0x1000);
                using var cpu = M68kCoreFactory.Default.Create(model, bus);
                cpu.Reset(0x10000, 0x200000);
                cpu.State.D[0] = value;
                for (int n = 0; n < 8 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(set ? value | (1u << bit) : value & ~(1u << bit), cpu.State.D[0]);
                Assert.Equal(value == 0, (cpu.State.StatusRegister & 4) != 0);
                peak = Math.Max(peak, (long)cpu.State.Cycles);
            }
        }
        Assert.InRange(peak, 1, cycles);
    }

    private static M68kAssembler ProductLoop(M68kCpuTarget target, string guard)
    {
        bool split = target == M68kCpuTarget.M68000;
        const string head = "method:product:BB1", body = "method:product:BB2", done = "method:product:BB3";
        var a = new M68kAssembler();
        a.EmitWord(guard == "unbounded" ? (ushort)0x72FF : (ushort)0x721F);
        a.EmitWord(split ? (ushort)0xC081 : (ushort)0xC881); // count &= mask
        a.EmitWord(guard == "start" ? (ushort)0x7C01 : (ushort)0x7C00);
        if (split)
        {
            a.EmitWord(0x2802);
            a.EmitBranch(M68kCondition.True, head);
        }
        else
        {
            a.Mark(head);
            a.EmitWord(0x2006);
            a.EmitWord(0xB084);
            a.EmitBranch(M68kCondition.CarryClear, done);
        }
        a.Mark(body);
        if (guard == "entry") a.Mark("external_entry");
        a.EmitWord(split ? (ushort)0x2004 : (ushort)0x2002);
        a.EmitWord(0x2206);
        if (split)
        {
            foreach (ushort word in new ushort[] { 0x2400, 0x2601, 0x4842, 0x4843, 0xC4C1,
                0xC6C0, 0xD443, 0x4842, 0x4242, 0xC0C1, 0xD082 })
                a.EmitWord(guard == "operation" && word == 0xC6C0 ? (ushort)0xC7C0 : word);
        }
        else
        {
            a.EmitWord(guard == "operation" ? (ushort)0x4C02 : (ushort)0x4C01);
            a.EmitWord(0x0800);
        }
        a.EmitWord(guard switch
        {
            "alias" => 0xD480, "memory" => 0x2080, "stack" => 0xDFC0, _ => 0xD1C0
        });
        a.EmitWord(0xB185);
        a.EmitWord(0x5286);
        if (split)
        {
            a.EmitWord(0x2007);
            a.Mark(head);
            a.EmitWord(0xBC80);
            a.EmitBranch(M68kCondition.CarryClear, done);
            a.EmitWord(0x2E00);
        }
        a.EmitBranch(M68kCondition.True, split ? body : head);
        a.Mark(done);
        int live = guard switch
        {
            "index" => 64, "count" => split ? 1 : 16, "temporary" => split ? 8 : 2, _ => 0
        };
        a.SetInstructionEffects(a.Offset, new((ushort)(32 | live), 0, 129, 128,
            guard == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(target);
        return a;
    }

    [Theory]
    [InlineData("unbounded")]
    [InlineData("start")]
    [InlineData("entry")]
    [InlineData("operation")]
    [InlineData("alias")]
    [InlineData("memory")]
    [InlineData("stack")]
    [InlineData("index")]
    [InlineData("count")]
    [InlineData("temporary")]
    [InlineData("flags")]
    public void KeepObservableProductLoop(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            // A live D1 still needs its index copy. Otherwise the
            // multiply can read D6 directly, with D0 as its product.
            var code = ProductLoop(target, guard).GetInstructionStream();
            if (target == M68kCpuTarget.M68000)
                Assert.Contains(code, op => op.Opcode == 0xC0C6);
            else
            {
                int source = guard switch { "operation" => 2, "temporary" => 1, _ => 6 };
                Assert.Contains(code, op => op.Opcode == (0x4C00 | source) && op.ExtensionWord == 0x0800);
            }
        }
    }

    [Theory]
    [CpuBudget(22, 1102, 22, 259, 22, 130, 22, 130)]
    public void SharedProductWrapsAtFullWidth(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles)
    {
        var a = ProductLoop(target, "");
        M68kBudgetChecks.AssertStackFree(a);
        Assert.Contains(a.GetInstructionStream(), op => op.Kind == M68kInstructionKind.Dbcc);
        Assert.DoesNotContain(a.GetInstructionStream(), op => op.Opcode is 0xC0C1 or 0xC0C6 or 0x4C01);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        var bus = new TestBus();
        code.CopyTo(bus.Memory, 0x10000);
        long peak = 0;
        foreach (uint x in new uint[] { 0, 1, 0x10001, 0x7FFFFFFF, 0x80000000, uint.MaxValue })
        for (uint count = 0; count <= 31; count++)
        {
            uint sum = 3, checksum = 1;
            for (uint index = 0; index < count; index++)
            {
                sum += x * index;
                checksum ^= x * index;
            }
            bus.WriteLong(0x200000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000, 0x200000);
            cpu.State.D[target == M68kCpuTarget.M68000 ? 0 : 4] = 0xFFFFFFE0 | count;
            cpu.State.D[2] = x;
            cpu.State.D[5] = 1;
            cpu.State.A[0] = 3;
            for (int n = 0; n < 180 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(sum, cpu.State.A[0]);
            Assert.Equal(checksum, cpu.State.D[5]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
        output.WriteLine($"PRODUCT {target} {code.Length} {peak} {Convert.ToHexString(code)}");
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    private static uint Walk(uint x, uint y, uint step)
    {
        uint sum = 0;
        for (uint i = 0; i < (y & 31); i++) sum += (x + step * i) & ~3u;
        return sum;
    }

    private static uint Reduce(uint x, uint y, int mode)
    {
        uint a = 0, b = 1, c = 3;
        for (uint i = 0; i < (y & 31); i++)
        {
            uint v = mode == 3 ? x * i : x + i;
            a += v;
            c += mode == 2 ? i : v;
            b ^= mode == 1 ? x - i : v;
        }
        return a + b + c;
    }

    private static uint Accumulate(uint x, uint y, int mode)
    {
        uint a = 0, b = 1, c = 3;
        for (uint i = 0; i < (y & 31); i++)
        {
            a += x + i;
            b ^= x + i;
            c += b;
        }
        return mode == 0 ? a + b : mode == 1 ? a + b + c : a ^ b;
    }

    private static uint ExitSum(uint x, uint y, uint step, bool early = false)
    {
        uint count = y & 31;
        if (early && count > 3) count = 3;
        return x * count + count * (count - 1) / 2 + count * step;
    }

    private static uint Series(uint x, uint y, uint start, uint step, uint offsetStep)
    {
        uint result = x;
        for (uint i = 0; i < (y & 31); i++)
            result = (result + start + offsetStep * i) ^ (start + step * i);
        return result;
    }

    private static uint LoopTerm(uint x, uint y, int mode)
    {
        uint result = 0;
        for (uint i = 0; i < (y & 31); i++)
        {
            uint term = mode == 3 ? x & 0x00ff00ff : ((mode == 2 ? x + i : x) & 255) << 8;
            result += (mode is 1 or 3 ? i ^ 17u : i) + term;
        }
        return result;
    }

    [Theory]
    [CpuBudget(28, 118, 28, 26, 28, 12, 28, 12, nameof(OperandFixture.AddFromPointer))]
    [CpuBudget(32, 126, 32, 28, 32, 13, 32, 13, nameof(OperandFixture.FieldOffset))]
    [CpuBudget(38, 164, 38, 37, 38, 17, 38, 17, nameof(OperandFixture.JoinByteSum))]
    [CpuBudget(26, 106, 26, 24, 26, 10, 26, 10, nameof(OperandFixture.Window))]
    [CpuBudget(36, 158, 34, 34, 36, 13, 36, 13, nameof(OperandFixture.SignedWindow))]
    [CpuBudget(20, 92, 20, 20, 20, 7, 20, 7, nameof(OperandFixture.SetOld))]
    [CpuBudget(20, 94, 20, 20, 20, 7, 20, 7, nameof(OperandFixture.ClearOld))]
    [CpuBudget(26, 102, 26, 23, 26, 9, 26, 9, nameof(OperandFixture.FlipOld))]
    [CpuBudget(28, 106, 28, 23, 28, 12, 28, 12, nameof(OperandFixture.NextPtr))]
    [CpuBudget(14, 74, 14, 18, 14, 6, 14, 6, nameof(OperandFixture.PrevPtr))]
    [CpuBudget(26, 106, 26, 24, 26, 10, 26, 10, nameof(OperandFixture.WideWindow))]
    [CpuBudget(28, 110, 28, 25, 28, 11, 28, 11, nameof(OperandFixture.LiveWindow))]
    [CpuBudget(28, 102, 28, 23, 28, 9, 28, 9, nameof(OperandFixture.OtherBit))]
    [CpuBudget(46, 176, 46, 39, 46, 19, 46, 19, nameof(OperandFixture.AddressClobber))]
    [CpuBudget(50, 1830, 58, 379, 50, 232, 50, 232, nameof(OperandFixture.AffineMismatch))]
    [CpuBudget(30, 148, 30, 33, 30, 13, 30, 13, nameof(OperandFixture.CarryEqual))]
    [CpuBudget(34, 156, 34, 35, 34, 15, 34, 15, nameof(OperandFixture.BorrowEqual))]
    [CpuBudget(40, 154, 40, 34, 40, 16, 40, 16, nameof(OperandFixture.AddressJoin))]
    [CpuBudget(22, 80, 22, 19, 22, 7, 22, 7, nameof(OperandFixture.AddressSplit))]
    [CpuBudget(46, 1578, 56, 349, 46, 200, 46, 200, nameof(OperandFixture.AffineStride))]
    [CpuBudget(46, 1578, 56, 349, 46, 200, 46, 200, nameof(OperandFixture.AffineOffset))]
    [CpuBudget(32, 150, 32, 33, 32, 12, 32, 12, nameof(OperandFixture.CarryStep))]
    [CpuBudget(34, 154, 34, 34, 34, 13, 34, 13, nameof(OperandFixture.BorrowStep))]
    [CpuBudget(28, 142, 28, 33, 28, 12, 28, 12, nameof(OperandFixture.CarryFlag))]
    [CpuBudget(30, 146, 32, 35, 32, 14, 32, 14, nameof(OperandFixture.BorrowFlag))]
    [CpuBudget(42, 264, 42, 60, 42, 23, 42, 23, nameof(OperandFixture.RepeatMix))]
    [CpuBudget(58, 2664, 66, 661, 58, 264, 58, 264, nameof(OperandFixture.TermMask))]
    [CpuBudget(30, 148, 30, 35, 30, 12, 30, 12, nameof(OperandFixture.NegFlag))]
    [CpuBudget(30, 148, 30, 35, 30, 12, 30, 12, nameof(OperandFixture.PlusFlag))]
    [CpuBudget(30, 156, 30, 36, 30, 13, 30, 13, nameof(OperandFixture.MinusFlag))]
    [CpuBudget(30, 148, 30, 34, 30, 13, 30, 13, nameof(OperandFixture.Bump))]
    [CpuBudget(32, 156, 32, 36, 32, 13, 32, 13, nameof(OperandFixture.Choice))]
    [CpuBudget(46, 994, 54, 260, 48, 109, 48, 109, nameof(OperandFixture.FixedTerm))]
    [CpuBudget(58, 2680, 70, 666, 58, 266, 58, 266, nameof(OperandFixture.CallTerm))]
    [CpuBudget(48, 2330, 60, 504, 48, 262, 48, 262, nameof(OperandFixture.Changing))]
    [CpuBudget(16, 84, 16, 19, 16, 6, 16, 6, nameof(OperandFixture.SameArgs))]
    [CpuBudget(20, 102, 20, 24, 20, 8, 20, 8, nameof(OperandFixture.SameMix))]
    [CpuBudget(38, 228, 38, 50, 38, 19, 38, 19, nameof(OperandFixture.SplitArgs))]
    [CpuBudget(30, 146, 30, 33, 30, 12, 30, 12, nameof(OperandFixture.ReadArgs))]
    [CpuBudget(40, 1214, 50, 256, 40, 138, 40, 138, nameof(OperandFixture.Twins))]
    [CpuBudget(42, 1206, 50, 285, 42, 138, 42, 138, nameof(OperandFixture.Paired))]
    [CpuBudget(50, 1706, 60, 381, 50, 232, 50, 232, nameof(OperandFixture.Different))]
    [CpuBudget(42, 184, 42, 41, 42, 16, 42, 16, nameof(OperandFixture.JoinMask))]
    [CpuBudget(56, 198, 58, 45, 56, 17, 56, 17, nameof(OperandFixture.DeepMask))]
    [CpuBudget(32, 156, 32, 33, 32, 12, 32, 12, nameof(OperandFixture.CallMask))]
    [CpuBudget(18, 98, 16, 38, 16, 6, 16, 6, nameof(OperandFixture.ProductAlign))]
    [CpuBudget(22, 116, 20, 40, 20, 7, 20, 7, nameof(OperandFixture.ProductBits))]
    [CpuBudget(16, 104, 16, 20, 16, 6, 16, 6, nameof(OperandFixture.SignShift))]
    [CpuBudget(30, 158, 30, 35, 30, 13, 30, 13, nameof(OperandFixture.BoundShift))]
    [CpuBudget(32, 210, 32, 36, 32, 14, 32, 14, nameof(OperandFixture.WideShift))]
    [CpuBudget(16, 78, 16, 18, 16, 7, 16, 7, nameof(OperandFixture.WordMask))]
    [CpuBudget(50, 276, 50, 62, 50, 24, 50, 24, nameof(OperandFixture.BothCalls))]
    [CpuBudget(20, 92, 20, 21, 20, 6, 20, 6, nameof(OperandFixture.ReturnMask))]
    [CpuBudget(22, 100, 22, 22, 22, 7, 22, 7, nameof(OperandFixture.ArgumentMask))]
    [CpuBudget(20, 92, 20, 21, 20, 7, 20, 7, nameof(OperandFixture.ArgumentTest))]
    [CpuBudget(54, 236, 54, 53, 56, 20, 56, 20, nameof(OperandFixture.Uncertain))]
    [CpuBudget(34, 156, 34, 34, 34, 13, 34, 13, nameof(OperandFixture.Disjoint))]
    [CpuBudget(12, 70, 12, 16, 12, 5, 12, 5, nameof(OperandFixture.PackedLow))]
    [CpuBudget(36, 164, 36, 35, 38, 14, 38, 14, nameof(OperandFixture.Overlap))]
    [CpuBudget(42, 990, 56, 292, 42, 109, 42, 109, nameof(OperandFixture.ExitFour))]
    [CpuBudget(40, 978, 54, 288, 40, 108, 40, 108, nameof(OperandFixture.ExitOne))]
    [CpuBudget(58, 420, 68, 86, 58, 52, 58, 52, nameof(OperandFixture.ExitBreak))]
    [CpuBudget(58, 1494, 70, 325, 56, 174, 56, 174, nameof(OperandFixture.Products))]
    [CpuBudget(12, 74, 12, 16, 12, 5, 12, 5, nameof(OperandFixture.SetFlag))]
    [CpuBudget(12, 74, 12, 16, 12, 5, 12, 5, nameof(OperandFixture.Impossible))]
    [CpuBudget(28, 102, 28, 23, 28, 9, 28, 9, nameof(OperandFixture.Maybe))]
    [CpuBudget(42, 1222, 52, 258, 42, 139, 42, 139, nameof(OperandFixture.Stride))]
    [CpuBudget(50, 1350, 62, 322, 50, 172, 50, 172, nameof(OperandFixture.OddStride))]
    [CpuBudget(30, 160, 30, 35, 30, 13, 30, 13, nameof(OperandFixture.StrideTest))]
    [CpuBudget(52, 1478, 62, 321, 52, 172, 52, 172, nameof(OperandFixture.Shared))]
    [CpuBudget(58, 1738, 70, 356, 58, 205, 58, 205, nameof(OperandFixture.Distinct))]
    [CpuBudget(58, 1738, 66, 353, 58, 205, 58, 205, nameof(OperandFixture.Separated))]
    [CpuBudget(44, 1214, 54, 287, 44, 139, 44, 139, nameof(OperandFixture.Dual))]
    [CpuBudget(52, 1478, 62, 321, 52, 172, 52, 172, nameof(OperandFixture.Triple))]
    [CpuBudget(40, 1916, 44, 429, 40, 198, 40, 198, nameof(OperandFixture.Fold))]
    [CpuBudget(30, 136, 30, 31, 30, 13, 30, 13, nameof(OperandFixture.WordCall))]
    [CpuBudget(18, 112, 18, 26, 18, 8, 18, 8, nameof(OperandFixture.SignedCall))]
    [CpuBudget(24, 128, 24, 28, 24, 9, 24, 9, nameof(OperandFixture.Narrow))]
    [CpuBudget(56, 240, 56, 54, 60, 23, 60, 23, nameof(OperandFixture.Mixed))]
    [CpuBudget(18, 102, 18, 22, 18, 8, 18, 8, nameof(OperandFixture.ShiftMask))]
    [CpuBudget(24, 102, 24, 22, 24, 8, 24, 8, nameof(OperandFixture.Packed))]
    [CpuBudget(42, 176, 42, 38, 42, 13, 42, 13, nameof(OperandFixture.Merge))]
    [CpuBudget(38, 176, 38, 40, 40, 14, 40, 14, nameof(OperandFixture.Unknown))]
    [CpuBudget(30, 148, 30, 33, 30, 11, 30, 11, nameof(OperandFixture.SafeAdd))]
    [CpuBudget(20, 130, 20, 42, 20, 9, 20, 9, nameof(OperandFixture.Scale))]
    [CpuBudget(24, 194, 24, 51, 24, 10, 24, 10, nameof(OperandFixture.UnsignedProduct))]
    [CpuBudget(674, 1392, 670, 315, 670, 106, 670, 106, nameof(OperandFixture.GuardedAdd))]
    [CpuBudget(30, 152, 30, 32, 30, 13, 30, 13, nameof(OperandFixture.Combine))]
    [CpuBudget(26, 144, 26, 30, 26, 11, 26, 11, nameof(OperandFixture.KeepLeft))]
    [CpuBudget(32, 160, 32, 33, 32, 14, 32, 14, nameof(OperandFixture.Chain))]
    [CpuBudget(56, 210, 56, 46, 56, 16, 56, 16, nameof(OperandFixture.Base))]
    [CpuBudget(70, 308, 70, 67, 70, 26, 70, 26, nameof(OperandFixture.Local))]
    [CpuBudget(80, 352, 80, 75, 80, 31, 80, 31, nameof(OperandFixture.Replace))]
    public void Compiled(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string name)
    {
        bool checks = name is nameof(OperandFixture.SafeAdd) or nameof(OperandFixture.Scale) or
            nameof(OperandFixture.UnsignedProduct) or nameof(OperandFixture.GuardedAdd);
        var image = M68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(OperandFixture).Assembly.Location,
            EntryPoint = typeof(OperandFixture).FullName + "::" + name, IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
            RuntimeProfile = checks ? M68kRuntimeProfile.Application : M68kRuntimeProfile.Freestanding,
            MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = checks ? M68kExceptionMode.Full : M68kExceptionMode.Yolo
        });
        M68kBudgetChecks.AssertAllocation(image, savedBytes: name is nameof(OperandFixture.Mixed) or
            nameof(OperandFixture.Uncertain) ? 4 : 0);
        Assert.InRange(image.Code.Length, 1, bytes);
        var bus = new TestBus();
        image.Code.CopyTo(bus.Memory.AsSpan(0x10000));
        foreach (var relocation in image.Relocations)
        {
            uint at = 0x10000 + (uint)relocation.Offset;
            bus.WriteLong(at, bus.ReadLong(at) + 0x10000);
        }
        const uint mask = 0x00ff00ff;
        static uint AffineSum(uint x, uint y, uint start, uint step = 2)
        {
            uint sum = 0;
            for (uint i = 0; i < (y & 31); i++)
                sum += ((start + step * i) ^ x) + (start + 2 * i);
            return sum;
        }
        long peak = 0;
        uint[] values = [0, 1, 0x7fff, 0x8000, 0xffff, 0x7fffffff, 0x80000000, uint.MaxValue];
        uint[] inputs = name is nameof(OperandFixture.Window) or nameof(OperandFixture.SignedWindow) or
            nameof(OperandFixture.LiveWindow) or nameof(OperandFixture.WideWindow) or nameof(OperandFixture.OtherBit) or
            nameof(OperandFixture.SetOld) or nameof(OperandFixture.ClearOld) or nameof(OperandFixture.FlipOld)
            ? [.. values, 3, 4, 5, 7, 8, 9, 10, 11, 16, 24, 25, 26, 499, 500, 501, 0x80000004, 0x80000005, 0x80000006]
            : values;
        foreach (uint x in inputs)
        foreach (uint y in values)
        {
            uint expected = name switch
            {
                nameof(OperandFixture.SafeAdd) => (uint)((short)x + (ushort)y),
                nameof(OperandFixture.Scale) => (ushort)x * 100u + 50u,
                nameof(OperandFixture.UnsignedProduct) => (uint)(ushort)x * (ushort)y,
                nameof(OperandFixture.GuardedAdd) => (long)(int)x + (int)y is < int.MinValue or > int.MaxValue ? 0xDEAD42EFu : x + y,
                nameof(OperandFixture.Combine) => (x + y) ^ (x - y),
                nameof(OperandFixture.KeepLeft) => (x ^ (y + 3)) + x,
                nameof(OperandFixture.Chain) => (x | y) + ((y - x) ^ x),
                nameof(OperandFixture.Base) => y == 0 ? x : x + y,
                nameof(OperandFixture.Local) => y == 0 ? x : x + y,
                nameof(OperandFixture.Replace) => y == 0 ? x : x + (x ^ y),
                nameof(OperandFixture.SetFlag) => x + 1,
                nameof(OperandFixture.Impossible) => x - 1,
                nameof(OperandFixture.Maybe) => (x & 16) != 0 ? x + 1 : x - 1,
                nameof(OperandFixture.Stride) => Walk(x & ~3u, y, 4),
                nameof(OperandFixture.OddStride) => Walk(x & ~3u, y, 3),
                nameof(OperandFixture.StrideTest) => (x & ~3u) + 4 * (y & 31),
                nameof(OperandFixture.Products) => Reduce(x & 255, y, 3),
                nameof(OperandFixture.Shared) => Reduce(x, y, 0),
                nameof(OperandFixture.Distinct) => Reduce(x, y, 1),
                nameof(OperandFixture.Separated) => Reduce(x, y, 2),
                nameof(OperandFixture.WordMask) => x & 65535,
                nameof(OperandFixture.BothCalls) => (x | 16) + 1 + ((y & 16) != 0 ? y + 1 : y - 1),
                nameof(OperandFixture.ReturnMask) => x & 0x00ff00ff,
                nameof(OperandFixture.ArgumentMask) => (x & 0x00ff00ff) + 1,
                nameof(OperandFixture.ArgumentTest) => (x | 16) + 1,
                nameof(OperandFixture.Uncertain) => (y == 0 ? x & 255 : x) & 0x00ff00ff,
                nameof(OperandFixture.Disjoint) => (x & 0x00ff0000) + (y & 255),
                nameof(OperandFixture.PackedLow) => 0x40,
                nameof(OperandFixture.Overlap) => ((x & 511) + (y & 255)) & 511,
                nameof(OperandFixture.ExitFour) => ExitSum(x, y, 4),
                nameof(OperandFixture.ExitOne) => ExitSum(x, y, 1),
                nameof(OperandFixture.ExitBreak) => ExitSum(x, y, 4, true),
                nameof(OperandFixture.Twins) => Series(x, y, 0, 1, 1),
                nameof(OperandFixture.Paired) => Series(x, y, 7, 3, 3),
                nameof(OperandFixture.Different) => Series(x, y, 7, 3, 4),
                nameof(OperandFixture.JoinMask) => ((x ^ mask) + (y == 0 ? 1u : 2u)) ^ mask,
                nameof(OperandFixture.DeepMask) => y == 0 ? x ^ mask : y == 1 ? (x ^ mask) + 1 : ((x ^ mask) + y) ^ mask,
                nameof(OperandFixture.CallMask) => ((x ^ mask) + y) ^ mask,
                nameof(OperandFixture.ProductAlign) => x * 12,
                nameof(OperandFixture.ProductBits) => (x * 40) | 2,
                nameof(OperandFixture.SignShift) => (x & 0x7fffffffu) >> 8,
                nameof(OperandFixture.BoundShift) => (x & 255) << (int)(y & 7),
                nameof(OperandFixture.WideShift) => ((x & 255) << (int)y) & 65535,
                nameof(OperandFixture.RepeatMix) => ((x << 3) ^ x) + ((y << 3) ^ y),
                nameof(OperandFixture.TermMask) => LoopTerm(x, y, 3),
                nameof(OperandFixture.NegFlag) => y == 0 ? x : x - 8,
                nameof(OperandFixture.PlusFlag) => x + (y == 0 ? 0u : 4u),
                nameof(OperandFixture.MinusFlag) => x - (y == 0 ? 3u : 0u),
                nameof(OperandFixture.Bump) => x + (x < y ? 1u : 0u),
                nameof(OperandFixture.Choice) => x + (y == 0 ? 4u : 5u),
                nameof(OperandFixture.FixedTerm) => LoopTerm(x, y, 0),
                nameof(OperandFixture.CallTerm) => LoopTerm(x, y, 1),
                nameof(OperandFixture.Changing) => LoopTerm(x, y, 2),
                nameof(OperandFixture.SameArgs) => x + x,
                nameof(OperandFixture.SameMix) => (x << 3) ^ x,
                nameof(OperandFixture.SplitArgs) => x + x + x + y,
                nameof(OperandFixture.ReadArgs) => x + y,
                nameof(OperandFixture.AddressClobber) => (x & 4) == 0 ? x + (x == 0 ? 0u : y) + 13 : y + 13 + 19,
                nameof(OperandFixture.AffineMismatch) => AffineSum(x, y, 4, 3),
                nameof(OperandFixture.CarryEqual) => x + y <= y ? 1u : 0u,
                nameof(OperandFixture.BorrowEqual) => x - y >= x ? 1u : 0u,
                nameof(OperandFixture.AddressJoin) => (x & 4) == 0 ? x + x + 13 : y + x + 19,
                nameof(OperandFixture.AddressSplit) => x + (x == 0 ? 13u : 19u),
                nameof(OperandFixture.AffineStride) => AffineSum(x, y, 0),
                nameof(OperandFixture.AffineOffset) => AffineSum(x, y, 4),
                nameof(OperandFixture.CarryStep) => x + y + (x + y < y ? 1u : 0u),
                nameof(OperandFixture.BorrowStep) => x - y - (x - y > x ? 1u : 0u),
                nameof(OperandFixture.CarryFlag) => x + y < y ? 1u : 0u,
                nameof(OperandFixture.BorrowFlag) => x - y > x ? 1u : 0u,
                nameof(OperandFixture.AddFromPointer) => x + ((x & 4) == 0 ? x : y),
                nameof(OperandFixture.FieldOffset) => x + ((x & 4) == 0 ? 13u : 19u),
                nameof(OperandFixture.JoinByteSum) => (y == 0 ? (byte)x : (byte)(x + y)) + x,
                nameof(OperandFixture.Window) => x >= 4 && x <= 500 ? 1u : 0u,
                nameof(OperandFixture.SignedWindow) => (int)x >= 10 && (int)x <= 25 ? y : 0u,
                nameof(OperandFixture.SetOld) => (x & 8) != 0 ? x + 1 : x | 8,
                nameof(OperandFixture.ClearOld) => (x & 8) == 0 ? x + 1 : x & ~8u,
                nameof(OperandFixture.FlipOld) => (x & 8) == 0 ? (x ^ 8) + 1 : x ^ 8,
                nameof(OperandFixture.NextPtr) => (x + y) ^ 13,
                nameof(OperandFixture.PrevPtr) => (y + 13) ^ x,
                nameof(OperandFixture.WideWindow) => x >= 8 && x < 0x80000005u ? 1u : 0u,
                nameof(OperandFixture.LiveWindow) => x >= 4 && x <= 500 ? x : 0u,
                nameof(OperandFixture.OtherBit) => (x & 8) != 0 ? x + 1 : x | 16,
                nameof(OperandFixture.Dual) => Accumulate(x, y, 0),
                nameof(OperandFixture.Triple) => Accumulate(x, y, 1),
                nameof(OperandFixture.Fold) => Accumulate(x, y, 2),
                nameof(OperandFixture.WordCall) => (ushort)x + 7u,
                nameof(OperandFixture.SignedCall) => (uint)((short)x + 5),
                nameof(OperandFixture.Narrow) => (byte)x + 9u,
                nameof(OperandFixture.Mixed) => (ushort)(y == 0 ? x & 255 : x) + 1u,
                nameof(OperandFixture.ShiftMask) => (x & 255) << 8,
                nameof(OperandFixture.Packed) => (x & 0x00ff00ff) | 0x80000000u,
                nameof(OperandFixture.Merge) => y == 0 ? x & 255 : (x & 255) << 8,
                nameof(OperandFixture.Unknown) => (y == 0 ? x & 255 : x) & 65535,
                _ => throw new InvalidOperationException()
            };
            bus.WriteLong(0x4000, x);
            bus.WriteLong(0x4004, y);
            bus.WriteLong(0x4008, 13);
            bus.WriteLong(0x400c, 19);
            bus.WriteLong(0x200000, 0x1000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            cpu.Reset(0x10000 + image.EntryPoint, 0x200000);
            for (int k = 0; k < 100000 && cpu.State.ProgramCounter != 0x1000; k++)
                cpu.ExecuteInstruction();
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x200004u, cpu.State.A[7]);
            Assert.Equal(expected, cpu.State.D[0]);
            peak = Math.Max(peak, (long)cpu.State.Cycles);
        }
        output.WriteLine($"BENCH {target} {name} {image.Code.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
    }
}

public static unsafe class OperandFixture
{
    private static uint X() => *(uint*)0x4000;
    private static uint Y() => *(uint*)0x4004;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Color(uint x) => x & 0x00ff00ff;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Adjust(uint x) => (x & 0x00ff00ff) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Flagged(uint x) => (x & 16) != 0 ? x + 1 : x - 1;

    public static uint WordMask() => Word() & 65535;
    public static uint BothCalls() => Flagged(X() | 16) + Flagged(Y());
    public static uint ReturnMask() => Color(X()) & 0x00ff00ff;
    public static uint ArgumentMask() => Adjust(X() & 0x00ff00ff);
    public static uint ArgumentTest() => Flagged(X() | 16);
    public static uint Uncertain() => Either(X(), Y()) & 0x00ff00ff;
    public static uint Disjoint() => ((X() & 0x00ff0000) + (Y() & 255)) & 0x00ff00ff;
    public static uint PackedLow() => ((X() << 8) | 0x40) & 255;
    public static uint Overlap() => ((X() & 511) + (Y() & 255)) & 511;

    public static uint ExitFour()
    {
        uint x = X(), count = Y() & 31, sum = 0, offset = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x + i;
            offset += 4;
        }
        return sum + offset;
    }

    public static uint ExitOne()
    {
        uint x = X(), count = Y() & 31, sum = 0, offset = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x + i;
            offset += 1;
        }
        return sum + offset;
    }

    public static uint ExitBreak()
    {
        uint x = X(), count = Y() & 31, sum = 0, offset = 0;
        for (uint i = 0; i < count; i++)
        {
            if (i == 3) break;
            sum += x + i;
            offset += 4;
        }
        return sum + offset;
    }

    public static uint Twins()
    {
        uint sum = X(), count = Y() & 31, offset = 0;
        for (uint i = 0; i < count; i += 1)
        {
            sum = (sum + offset) ^ i;
            offset += 1;
        }
        return sum;
    }

    public static uint Paired()
    {
        uint sum = X(), count = Y() & 31, offset = 7;
        for (uint i = 7; i < 7 + count * 3; i += 3)
        {
            sum = (sum + offset) ^ i;
            offset += 3;
        }
        return sum;
    }

    public static uint Different()
    {
        uint sum = X(), count = Y() & 31, offset = 7;
        for (uint i = 7; i < 7 + count * 3; i += 3)
        {
            sum = (sum + offset) ^ i;
            offset += 4;
        }
        return sum;
    }

    private const uint Mask = 0x00ff00ff;

    public static uint JoinMask()
    {
        uint x = X(), y = Y(), v = x ^ Mask;
        if (y == 0) v++; else v += 2;
        return v ^ Mask;
    }

    public static uint DeepMask()
    {
        uint x = X(), y = Y(), v = x ^ Mask;
        if (y == 0) return v;
        if (y == 1) return v + 1;
        return (v + y) ^ Mask;
    }

    public static uint CallMask()
    {
        uint x = X() ^ Mask;
        return (x + Y()) ^ Mask;
    }

    public static uint ProductAlign() => (X() * 12) & ~3u;
    public static uint ProductBits()
    {
        uint value = X() * 40;
        return (value & 7) == 0 ? value | 2 : 1;
    }

    public static uint SignShift() => (uint)(((int)(X() & 0x7fffffff) >> 8) & 0x7fffff);
    public static uint BoundShift() => ((X() & 255) << (int)(Y() & 7)) & 65535;
    public static uint WideShift() => ((X() & 255) << (int)Y()) & 65535;

    public static uint RepeatMix()
    {
        uint x = X(), y = Y();
        return PairMix(x, x) + PairMix(y, y);
    }

    public static uint TermMask()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
            sum += MixIndex(i) + (x & 0x00ff00ff);
        return sum;
    }

    public static uint NegFlag() => X() + (Y() == 0 ? 0u : unchecked((uint)-8));

    public static uint PlusFlag() => X() + (Y() == 0 ? 0u : 4u);
    public static uint MinusFlag() => X() - (Y() == 0 ? 3u : 0u);
    public static uint Choice() => X() + (Y() == 0 ? 4u : 5u);
    public static uint Bump()
    {
        uint x = X();
        return x + (x < Y() ? 1u : 0u);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MixIndex(uint i) => i ^ 17;

    public static uint FixedTerm()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
            sum += i + ((x & 255) << 8);
        return sum;
    }

    public static uint CallTerm()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
            sum += MixIndex(i) + ((x & 255) << 8);
        return sum;
    }

    public static uint Changing()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
            sum += i + (((x + i) & 255) << 8);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint PairSum(uint a, uint b) => a + b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint PairMix(uint a, uint b) => (a << 3) ^ b;

    public static uint SameArgs()
    {
        uint v = X();
        return PairSum(v, v);
    }

    public static uint SameMix()
    {
        uint v = X();
        return PairMix(v, v);
    }

    public static uint SplitArgs()
    {
        uint v = X();
        return PairSum(v, v) + PairSum(v, Y());
    }

    public static uint ReadArgs() => PairSum(X(), Y());

    public static uint AddressClobber()
    {
        uint x = X();
        uint* p = (uint*)(0x4000 + (x & 4));
        uint a = p[0];
        if (x != 0) a += p[1];
        return a + p[2];
    }

    public static uint AffineMismatch()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0, offset = 4; i < count; i++, offset += 3)
            sum += (offset ^ x) + ((i << 1) + 4);
        return sum;
    }

    public static uint CarryEqual()
    {
        uint x = X(), y = Y();
        return x + y <= y ? 1u : 0u;
    }

    public static uint BorrowEqual()
    {
        uint x = X(), y = Y();
        return x - y >= x ? 1u : 0u;
    }

    public static uint AddressJoin()
    {
        uint x = X();
        uint* p = (uint*)(0x4000 + (x & 4));
        uint a = p[0];
        if (x != 0) a += x;
        return a + p[2];
    }

    public static uint AddressSplit()
    {
        uint* p = (uint*)0x4000;
        uint a = p[0];
        return a + (a == 0 ? p[2] : p[3]);
    }

    public static uint AffineStride()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0, offset = 0; i < count; i++, offset += 2)
            sum += (offset ^ x) + ((i << 1));
        return sum;
    }

    public static uint AffineOffset()
    {
        uint x = X(), count = Y() & 31, sum = 0;
        for (uint i = 0, offset = 4; i < count; i++, offset += 2)
            sum += (offset ^ x) + ((i << 1) + 4);
        return sum;
    }

    public static uint CarryStep()
    {
        uint x = X(), y = Y(), z = x + y;
        return z < y ? z + 1 : z;
    }

    public static uint CarryFlag()
    {
        uint x = X(), y = Y(), z = x + y;
        return z < y ? 1u : 0u;
    }

    public static uint BorrowStep()
    {
        uint x = X(), y = Y(), z = x - y;
        return z > x ? z - 1 : z;
    }

    public static uint BorrowFlag()
    {
        uint x = X(), y = Y(), z = x - y;
        return z > x ? 1u : 0u;
    }

    public static uint AddFromPointer()
    {
        uint x = X();
        uint* p = (uint*)(0x4000 + (x & 4));
        return x + *p;
    }

    public static uint FieldOffset()
    {
        uint x = X();
        uint* p = (uint*)(0x4000 + (x & 4));
        p++;
        return x + p[1];
    }

    public static uint JoinByteSum()
    {
        uint x = X(), y = Y();
        byte value = (byte)x;
        if (y != 0) value += (byte)y;
        return (uint)(byte)value + x;
    }

    public static uint Window()
    {
        uint x = X();
        if (x < 4 || x > 500) return 0;
        return 1;
    }

    public static uint SignedWindow()
    {
        int x = (int)X();
        uint y = Y();
        if (x < 10 || x > 25) return 0;
        return y;
    }

    public static uint SetOld()
    {
        uint x = X();
        if ((x & 8) != 0) return x + 1;
        return x | 8;
    }

    public static uint ClearOld()
    {
        uint x = X();
        if ((x & 8) == 0) return x + 1;
        return x & ~8u;
    }

    public static uint FlipOld()
    {
        uint x = X(), z = x ^ 8;
        if ((x & 8) != 0) return z;
        return z + 1;
    }

    public static uint NextPtr()
    {
        uint* p = (uint*)0x4000;
        uint a = *p++;
        a += *p++;
        return a ^ *p;
    }

    public static uint PrevPtr()
    {
        uint* p = (uint*)0x400c;
        uint a = *--p;
        a += *--p;
        return a ^ *--p;
    }

    public static uint WideWindow()
    {
        uint x = X();
        if (x < 8 || x >= 0x80000005u) return 0;
        return 1;
    }

    public static uint LiveWindow()
    {
        uint x = X();
        if (x < 4 || x > 500) return 0;
        return x;
    }

    public static uint OtherBit()
    {
        uint x = X();
        if ((x & 8) != 0) return x + 1;
        return x | 16;
    }

    public static uint SetFlag()
    {
        uint x = X();
        return ((x | 16) & 16) != 0 ? x + 1 : x - 1;
    }

    public static uint Impossible()
    {
        uint x = X();
        return (x & 0x55) == 0x20 ? x + 1 : x - 1;
    }

    public static uint Maybe()
    {
        uint x = X();
        return (x & 16) != 0 ? x + 1 : x - 1;
    }

    public static uint Stride()
    {
        uint x = X() & ~3u, count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x & ~3u;
            x += 4;
        }
        return sum;
    }

    public static uint OddStride()
    {
        uint x = X() & ~3u, count = Y() & 31, sum = 0;
        for (uint i = 0; i < count; i++)
        {
            sum += x & ~3u;
            x += 3;
        }
        return sum;
    }

    public static uint StrideTest()
    {
        uint x = X() & ~3u, count = Y() & 31;
        for (uint i = 0; i < count; i++)
        {
            if ((x & 3) != 0) return 7;
            x += 4;
        }
        return x;
    }

    public static uint Products()
    {
        uint x = X() & 255, count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x * i;
            c += x * i;
            b ^= x * i;
        }
        return a + b + c;
    }

    public static uint Shared()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += x + i;
            b ^= x + i;
        }
        return a + b + c;
    }

    public static uint Distinct()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += x + i;
            b ^= x - i;
        }
        return a + b + c;
    }

    public static uint Separated()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            c += i;
            b ^= x + i;
        }
        return a + b + c;
    }

    public static uint Dual()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            b ^= x + i;
        }
        return a + b;
    }

    public static uint Triple()
    {
        uint x = X(), count = Y() & 31, a = 0, b = 1, c = 3;
        for (uint i = 0; i < count; i++)
        {
            a += x + i;
            b ^= x + i;
            c += b;
        }
        return a + b + c;
    }

    public static uint Fold()
    {
        uint count = Y() & 31, a = 0, b = 1;
        for (uint i = 0; i < count; i++)
        {
            uint v = *(uint*)0x4000 + i;
            a += v;
            b ^= v;
        }
        return a ^ b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Word() => X() & 65535;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Signed() => (short)X();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ushort Small() => (byte)X();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Either(uint x, uint y) => y == 0 ? x & 255 : x;

    public static uint WordCall() => (ushort)Word() + 7u;
    public static int SignedCall() => (short)Signed() + 5;
    public static uint Narrow() => (byte)Small() + 9u;
    public static uint Mixed() => (ushort)Either(X(), Y()) + 1u;
    public static uint ShiftMask() => ((X() & 255) << 8) & 65535;
    public static uint Packed() => ((X() & 0x00ff00ff) | 0x80000000u) & 0x80ff00ff;
    public static uint Merge()
    {
        uint x = X(), y = Y();
        uint t = y == 0 ? x & 255 : (x & 255) << 8;
        return t & 65535;
    }
    public static uint Unknown()
    {
        uint x = X(), y = Y();
        uint t = y == 0 ? x & 255 : x;
        return t & 65535;
    }

    public static int SafeAdd()
    {
        int x = (short)X(), y = (ushort)Y();
        return checked(x + y);
    }

    public static int Scale()
    {
        int x = (ushort)X();
        return checked(x * 100 + 50);
    }

    public static uint UnsignedProduct()
    {
        uint x = (ushort)X(), y = (ushort)Y();
        return checked(x * y);
    }

    public static int GuardedAdd()
    {
        int x = (int)X(), y = (int)Y();
        try { return checked(x + y); }
        catch (OverflowException) { return unchecked((int)0xDEAD42EF); }
    }

    public static uint Combine()
    {
        uint x = X(), y = Y();
        return (x + y) ^ (x - y);
    }

    public static uint KeepLeft()
    {
        uint x = X(), y = Y();
        return (x ^ (y + 3)) + x;
    }

    public static uint Chain()
    {
        uint x = X(), y = Y();
        return (x | y) + ((y - x) ^ x);
    }

    private struct Pair { public uint First, Second; }
    private static Pair data;

    public static uint Base()
    {
        uint x = X(), y = Y();
        data.First = x;
        data.Second = y;
        uint a = data.First;
        if (y == 0) return a;
        return a + data.Second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Init(ref Pair p, uint x, uint y)
    {
        p.First = x;
        p.Second = y;
    }

    public static uint Local()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        if (p.Second == 0) return a;
        return a + p.Second;
    }

    public static uint Replace()
    {
        Pair p = default;
        Init(ref p, X(), Y());
        uint a = p.First;
        if (p.Second == 0) return a;
        p.Second ^= a;
        return a + p.Second;
    }
}
