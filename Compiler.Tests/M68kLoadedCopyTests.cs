using System.Reflection;
using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests(ITestOutputHelper output)
{
    [Theory]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, false)]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, true)]
    public void PostincrementAddressArithmeticKeepsTheReadAndAddressUpdates(
        M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, bool subtract)
    {
        var before = AddressArithmetic(false, subtract);
        var after = AddressArithmetic(true, subtract, target);
        Assert.Equal(bytes, after.Length);
        long peak = 0;
        Assert.Equal(before.Length - 2, after.Length);
        Assert.Equal(subtract ? "93D8" : "D3D8", Convert.ToHexString(after.AsSpan(0, 2)));
        for (ushort flags = 0; flags < 32; flags++)
        {
            var original = Execute(before, model, 128, flags);
            var optimized = Execute(after, model, 128, flags);
            Assert.Equal(original.Accesses, optimized.Accesses);
            Assert.Equal(original.Flags, optimized.Flags);
            Assert.Equal(original.Registers, optimized.Registers);
            Assert.True(optimized.Cycles <= original.Cycles);
            peak = Math.Max(peak, optimized.Cycles);
        }
        output.WriteLine($"BENCH {target} {(subtract ? "PostSubLong" : "PostAddLong")} {after.Length} {peak}");
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("live")]
    [InlineData("flags")]
    [InlineData("stack")]
    public void AddressArithmeticKeepsObservableIntermediateState(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
            Assert.Equal(AddressArithmetic(false, false, target, guard), AddressArithmetic(true, false, target, guard));
    }

    private static byte[] AddressArithmetic(bool optimize, bool subtract,
        M68kCpuTarget target = M68kCpuTarget.M68000, string guard = "")
    {
        var a = new M68kAssembler();
        a.EmitWord(guard == "stack" ? (ushort)0x221F : (ushort)0x2218); // MOVE.L (A0)+,D1
        a.EmitWord((ushort)((subtract ? 0x91C1 : 0xD1C1) | (guard == "base" ? 0 : 0x200)));
        if (guard == "flags")
        {
            a.SetInstructionEffects(a.Offset, new(0, 32, 0, 0, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
            a.EmitWord(0x40C5); // MOVE SR,D5
        }
        if (guard != "live") a.EmitWord(0x7200);
        a.SetInstructionEffects(a.Offset, new(255, 0, 255, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (optimize) a.OptimizeForCpu(target);
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000)]
    [InlineData(M68kCpuTarget.M68020)]
    [InlineData(M68kCpuTarget.M68040)]
    [InlineData(M68kCpuTarget.M68060)]
    public void AbsolutePointerLoadsPreserveSignExtensionAndDestination(M68kCpuTarget target)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x307C); a.EmitWord(0x8000); // MOVEA.W #$8000,A0
        a.EmitWord(0x2050); // MOVEA.L (A0),A0 overwrites its own base
        a.EmitWord(0x227C); a.EmitLong(0xFFFFFFFE); // MOVEA.L #-2,A1
        a.EmitWord(0x2451); // MOVEA.L (A1),A2
        a.EmitWord(0x267C); a.EmitLong(0x00008000); // Positive $8000 needs absolute long
        a.EmitWord(0x2653); // MOVEA.L (A3),A3
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(target);
        var linked = a.Link(0x10000, new Dictionary<string, uint>());
        Assert.Equal("207880002478FFFE2679000080004E75", Convert.ToHexString(linked.Bytes));
    }

    [Theory]
    [CpuBudget(34, 144, 34, 28, 34, 9, 34, 9, "BoundedEightReads")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "BoundedLiveAddress")]
    [CpuBudget(8, 36, 8, 9, 8, 3, 8, 3, "BoundedReadEntry")]
    [CpuBudget(10, 40, 10, 10, 10, 3, 10, 3, "BoundedReadFixup")]
    public void BoundedLiteralReadsPreserveAddressUses(M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        int reads = shape == "BoundedEightReads" ? 8 : 1;
        for (int n = 0; n < reads; n++)
        {
            a.EmitWord(0x227C); // MOVEA.L #address,A1
            if (shape == "BoundedReadFixup") a.EmitAddress("input", external: true);
            else a.EmitLong((uint)(0x3040 + 4 * n));
            if (shape == "BoundedReadEntry") a.Mark("external_entry");
            a.EmitWord((ushort)(0x2029 | n << 9)); // MOVE.L 0(A1),Dn
            a.EmitWord(0);
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, deadBase: shape != "BoundedLiveAddress",
            symbols: new Dictionary<string, uint> { ["input"] = 0x3040 },
            mode: M68kPeepholeOptimizationMode.Bounded);
        Assert.InRange(a.PeepholeOptimizationStatistics.Rewrites, 1, 8);
        if (reads == 8) Assert.Equal(8, a.GetInstructionStream().Count(i => (i.Opcode & 0xF1FF) == 0x2038));
        else Assert.Contains(a.GetInstructionStream(), i => i.Opcode == 0x2011);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("entry")]
    [InlineData("effects")]
    [InlineData("fixup")]
    [InlineData("stack")]
    [InlineData("alignment")]
    public void AbsolutePointerLoadsKeepObservableAddressSetup(string guard)
    {
        var a = new M68kAssembler();
        if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "load");
        if (guard == "fixup") { a.EmitWord(0x207C); a.EmitAddress("external", external: true); }
        else { a.EmitWord(guard == "stack" ? (ushort)0x3E7C : (ushort)0x307C); a.EmitWord(0x3000); }
        if (guard == "entry") a.Mark("load");
        if (guard == "effects")
            a.SetInstructionEffects(a.Offset, new(0, 0, 1, 1, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Indirect, M68kMemorySet.None, 0, false, false));
        a.EmitWord(guard switch { "stack" => 0x2057, "live" => 0x2450, _ => 0x2050 });
        if (guard == "alignment")
        {
            a.Mark("aligned");
            a.RequestLongAlignment("aligned");
        }
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(guard == "alignment" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);
        Assert.Contains(a.GetInstructionStream(), i => (i.Opcode & 0xF1F8) == 0x2050);
    }

    [Theory]
    [InlineData(nameof(LoadedCopyFixture.CopyBytes), "b", 1, false)]
    [InlineData(nameof(LoadedCopyFixture.CopyWords), "w", 2, false)]
    [InlineData(nameof(LoadedCopyFixture.CallCopyBytes), "b", 1, true)]
    public void CompiledNarrowCopyLoopsUsePostincrement(string entry, string suffix, int width, bool called)
    {
        var result = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LoadedCopyFixture).Assembly.Location,
            EntryPoint = typeof(LoadedCopyFixture).FullName + "::" + entry, IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, Hunk = new() { IncludeSymbols = false }
        });
        var loop = called ? nameof(LoadedCopyFixture.CopyBytes) : entry;
        var method = result.Symbols.Single(s => s.Name.EndsWith("LoadedCopyFixture::" + loop));
        var a = new M68kAssembler();
        for (var n = (int)method.Address; n < method.Address + method.Size; n += 2)
            a.EmitWord((ushort)((result.Code[n] << 8) | result.Code[n + 1]));
        var text = a.RenderAssembly(M68kCpuTarget.M68000);
        var bus = new TestBus(0x81000);
        ResidentCodeSizeExecutionTests.LoadImage(result.Image, 0x10000).CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x2000, 0x3000);
        bus.WriteLong(0x2004, 0x3100);
        for (var n = 0; n < 64 * width; n++) bus.Memory[0x3000 + n] = (byte)(n * 31 + 7);
        bus.WriteLong(0x80000, 0x1000);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(0x10000 + result.EntryPoint, 0x80000);
        cpu.State.D[2] = 0xCAFE1234;
        for (var i = 0; i < 5000 && cpu.State.ProgramCounter != 0x1000; i++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        Assert.Equal(bus.Memory.AsSpan(0x3000, 64 * width).ToArray(), bus.Memory.AsSpan(0x3100, 64 * width).ToArray());
        output.WriteLine($"{method.Size} method bytes, {result.Code.Length} code bytes, {cpu.State.Cycles} cycles\n{text}");
        Assert.Matches($@"move\.{suffix}\s+\(a[0-6]\)\+,\(a[0-6]\)\+", text);
        Assert.Matches(@"movea\.l\s+\$2000\.w,a[0-6]", text);
        Assert.Matches(@"movea\.l\s+\$2004\.w,a[0-6]", text);
        Assert.DoesNotMatch(@"moveq\s+#64,d[0-7]", text);
        Assert.Matches(@"moveq\s+#63,d[01]", text);
        Assert.Equal(0xCAFE1234u, cpu.State.D[2]);
        Assert.True(method.Size <= 18 && cpu.State.Cycles <= 1464, text);
    }

    [Theory]
    [InlineData(M68kCpuModel.M68000)]
    [InlineData(M68kCpuModel.M68020)]
    public void OrderedMemoryMovesKeepOverlappingCopiesAndExactBusAccesses(M68kCpuModel model)
    {
        var original = OrderedMemoryMoves(optimize: false);
        var optimized = OrderedMemoryMoves(optimize: true);
        foreach (int distance in new[] { -4, 4, 128 })
        {
            var before = Execute(original, model, distance, 0);
            var after = Execute(optimized, model, distance, 0);
            Assert.Equal(before.Memory, after.Memory);
            Assert.Equal(before.Accesses, after.Accesses);
        }
    }

    private static byte[] OrderedMemoryMoves(bool optimize)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2290); // MOVE.L (A0),(A1)
        for (ushort offset = 4; offset <= 8; offset += 4)
        {
            a.EmitWord(0x2368); // MOVE.L d16(A0),d16(A1)
            a.EmitWord(offset);
            a.EmitWord(offset);
        }
        int ret = a.Offset;
        a.EmitWord(0x4E75);
        a.SetInstructionEffects(ret, new(0, 0, 128, 128, M68kConditionCodeSet.None,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        if (optimize) a.OptimizeForM68000();
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    [Theory]
    [InlineData(M68kCpuModel.M68000)] [InlineData(M68kCpuModel.M68020)] [InlineData(M68kCpuModel.M68040)]
    public void CombinedPostincrementCopiesPreserveEveryAccessAndAllFlags(M68kCpuModel model)
    {
        foreach (int sizeCode in new[] { 1, 2, 3 })
        {
            var before = PostincrementCopy(false, sizeCode: sizeCode);
            var after = PostincrementCopy(true, sizeCode: sizeCode);
            Assert.Equal(before.Length - 2, after.Length);
            foreach (int distance in new[] { -4, 0, 4, 128 })
            for (ushort flags = 0; flags < 32; flags++)
            {
                var original = Execute(before, model, distance, flags);
                var optimized = Execute(after, model, distance, flags);
                Assert.Equal(original.Memory, optimized.Memory); Assert.Equal(original.Registers, optimized.Registers);
                Assert.Equal(original.Flags, optimized.Flags); Assert.Equal(original.Accesses, optimized.Accesses);
            }
        }
    }

    [Theory]
    [InlineData("value")] [InlineData("entry")] [InlineData("effects")] [InlineData("base")]
    public void CombinedCopiesKeepObservableTemporariesAndIndependentEntries(string guard)
        => Assert.Equal(PostincrementCopy(false, guard), PostincrementCopy(true, guard));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void NarrowCopiesRequireMatchingWidthsAndDeadTemporary(int sizeCode)
    {
        foreach (var guard in new[] { "value", "width" })
            Assert.Equal(PostincrementCopy(false, guard, sizeCode), PostincrementCopy(true, guard, sizeCode));
    }

    private static byte[] PostincrementCopy(bool enabled, string guard = "", int sizeCode = 2)
    {
        var a = new M68kAssembler();
        a.Mark("start"); if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "store");
        int load = a.Offset; a.EmitWord((ushort)(sizeCode << 12 | 0x018)); // MOVE (A0)+,D0
        if (guard == "effects") a.SetInstructionEffects(load, new(0, 1, 1, 1, M68kConditionCodeSet.None,
            M68kConditionCodeSet.All, M68kMemorySet.Unknown, M68kMemorySet.None, 0, false, false));
        a.Mark(guard == "entry" ? "store" : "method:fixture:IL_0002");
        var storeSize = guard == "width" ? 2 : sizeCode;
        a.EmitWord((ushort)(storeSize << 12 | (guard == "base" ? 0x0C0 : 0x2C0)));
        int status = a.Offset; a.EmitWord(0x40C5);
        a.SetInstructionEffects(status, new(0, 32, 0, 0, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        if (guard != "value") a.EmitWord(0x7000);
        int ret = a.Offset; a.EmitWord(0x4E75);
        a.SetInstructionEffects(ret, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.Mark("end");
        if (enabled)
        {
            var buffer = (M68kAssemblyBuffer)typeof(M68kAssembler).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a)!;
            var pass = new M68kPeepholeOptimizer(a, buffer, M68kCpuTarget.M68000, M68kClrPolicy.Auto, []);
            typeof(M68kPeepholeOptimizer).GetMethod("TryFoldPostincrementCopy", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pass, [M68kInstructionDataflow.Analyze(a)]);
        }
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000)]
    [InlineData(M68kCpuTarget.M68020)]
    [InlineData(M68kCpuTarget.M68040)]
    [InlineData(M68kCpuTarget.M68060)]
    public void CompiledCSharpPointerAdvancesUsePostincrementInTheFullPipeline(M68kCpuTarget target)
    {
        var result = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LoadedCopyFixture).Assembly.Location,
            EntryPoint = typeof(LoadedCopyFixture).FullName + "::EntryIncrementing", IncludedExportNames = [],
            Cpu = target, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint
        });
        Assert.Empty(result.FrameworkAnalysis.ManagedAllocationSites);
        var method = result.Symbols.Single(s => s.Name.EndsWith("LoadedCopyFixture::CopyIncrementing"));
        var a = new M68kAssembler();
        for (var n = (int)method.Address; n < method.Address + method.Size; n += 2)
            a.EmitWord((ushort)((result.Code[n] << 8) | result.Code[n + 1]));
        var text = a.RenderAssembly(target);
        Assert.Matches(@"move\.l\s+\(a[0-6]\)\+,\(a[0-6]\)\+", text);
    }

    [Theory]
    [InlineData(M68kCpuTarget.M68000)]
    [InlineData(M68kCpuTarget.M68020)]
    [InlineData(M68kCpuTarget.M68040)]
    [InlineData(M68kCpuTarget.M68060)]
    public void BoundedPeepholesFoldAnOrderedCopyWhileDisabledPreservesIt(M68kCpuTarget target)
    {
        byte[] Compile(M68kPeepholeOptimizationMode mode)
        {
            var a = new M68kAssembler();
            a.EmitWord(0x2010); // MOVE.L (A0),D0
            a.EmitWord(0x5888); // ADDQ.L #4,A0
            a.EmitWord(0x2280); // MOVE.L D0,(A1)
            a.EmitWord(0x43E9); // LEA 4(A1),A1
            a.EmitWord(4);
            int ret = a.Offset;
            a.EmitWord(0x4E75);
            a.SetInstructionEffects(ret, new(0, 0, 128, 128, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.OptimizeForCpu(target, peepholeOptimization: mode);
            return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        }

        Assert.Equal(new byte[] { 0x22, 0xD8, 0x4E, 0x75 }, Compile(M68kPeepholeOptimizationMode.Bounded));
        Assert.Equal(new byte[] { 0x20, 0x10, 0x58, 0x88, 0x22, 0x80, 0x43, 0xE9, 0, 4, 0x4E, 0x75 },
            Compile(M68kPeepholeOptimizationMode.Disabled));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68000, false)] [InlineData(M68kCpuModel.M68000, true)]
    [InlineData(M68kCpuModel.M68020, false)] [InlineData(M68kCpuModel.M68020, true)]
    [InlineData(M68kCpuModel.M68040, false)] [InlineData(M68kCpuModel.M68040, true)]
    public void PointerAdvancesPreserveEveryFlagRegisterAndBusAccess(M68kCpuModel model, bool store)
    {
        foreach (int width in new[] { 1, 2, 4 })
        foreach (bool lea in new[] { false, true })
        {
            var before = PointerAdvance(false, store, lea, width: width);
            var after = PointerAdvance(true, store, lea, width: width);
            Assert.True(after.Length < before.Length);
            for (ushort flags = 0; flags < 32; flags++)
            {
                var original = Execute(before, model, 128, flags);
                var optimized = Execute(after, model, 128, flags);
                Assert.Equal(original.Memory, optimized.Memory); Assert.Equal(original.Registers, optimized.Registers);
                Assert.Equal(original.Flags, optimized.Flags); Assert.Equal(original.Accesses, optimized.Accesses);
            }
        }
    }

    [Theory]
    [InlineData("entry")] [InlineData("effects")] [InlineData("base")] [InlineData("stack")]
    public void PointerAdvanceKeepsIndependentEntriesAndBaseAliases(string guard)
        => Assert.Equal(PointerAdvance(false, false, false, guard), PointerAdvance(true, false, false, guard));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void NarrowAdvancesKeepDifferentStridesAndStackUpdates(int width)
    {
        foreach (var guard in new[] { "stride", "stack" })
        foreach (var lea in new[] { false, true })
            Assert.Equal(PointerAdvance(false, false, lea, guard, width), PointerAdvance(true, false, lea, guard, width));
    }

    [Theory]
    [CpuBudget(8, 44, 8, 9, 8, 4, 8, 4, false)]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, true)]
    public void SeparatedPointerUpdates(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, bool reverse)
    {
        long peak = 0;
        foreach (bool store in new[] { false, true })
        foreach (int width in new[] { 1, 2, 4 })
        foreach (bool lea in new[] { false, true })
        {
            var a = new M68kAssembler();
            int address = store ? 1 : 0;
            void Update()
            {
                a.EmitWord((ushort)(lea ? 0x41E8 | address << 9 | address :
                    (reverse ? 0x5188 : 0x5088) | width << 9 | address));
                if (lea) a.EmitWord(unchecked((ushort)(reverse ? -width : width)));
            }
            if (reverse) Update();
            else Transfer();
            a.EmitWord(0xD280); // ADD.L D0,D1
            a.EmitWord(0xB382); // EOR.L D1,D2
            if (reverse) Transfer();
            else Update();
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            var after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            bool keep = reverse && store && width == 4 && target == M68kCpuTarget.M68000;
            // LEA may independently shorten to SUBQ. The store must
            // still use (A1) and preserve the original bus transactions.
            if (keep)
            {
                Assert.True(after.Length <= before.Length);
                Assert.Equal(0x82, after[^3]);
            }
            else Assert.InRange(after.Length, 1, Math.Min(bytes, before.Length - 2));
            foreach (ushort flags in new ushort[] { 0, 15, 16, 31 })
            {
                var original = Execute(before, model, 128, flags);
                var optimized = Execute(after, model, 128, flags);
                Assert.Equal(original.Memory, optimized.Memory);
                Assert.Equal(original.Registers, optimized.Registers);
                Assert.Equal(original.Flags, optimized.Flags);
                Assert.Equal(original.Accesses, optimized.Accesses);
                Assert.True(optimized.Cycles <= original.Cycles);
                if (!keep) peak = Math.Max(peak, optimized.Cycles);
            }

            void Transfer()
            {
                int size = width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
                a.EmitWord((ushort)(size | (store ? 0x282 : 0x010)));
            }
        }
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "AddField")]
    [CpuBudget(4, 28, 4, 6, 4, 2, 4, 2, "StoreAdjust")]
    [CpuBudget(14, 50, 14, 12, 14, 6, 14, 6, "ByteAdd")]
    [CpuBudget(14, 50, 14, 12, 14, 6, 14, 6, "WordAdd")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "Indirect")]
    [CpuBudget(4, 30, 4, 7, 4, 2, 4, 2, "Post")]
    [CpuBudget(4, 32, 4, 8, 4, 2, 4, 2, "Pre")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "Offset")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "ReadField")]
    [CpuBudget(4, 28, 4, 6, 4, 2, 4, 2, "WriteField")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "Adjust")]
    [CpuBudget(12, 54, 12, 12, 12, 5, 12, 5, "SharedBase")]
    [CpuBudget(14, 54, 14, 14, 14, 6, 14, 6, "ByteJoin")]
    [CpuBudget(14, 54, 14, 14, 14, 6, 14, 6, "WordJoin")]
    [CpuBudget(14, 54, 14, 15, 14, 6, 14, 6, "SignJoin")]
    public void AllocatedOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        int maxBytes = 0;
        long peak = 0;
        bool alu = shape is "Indirect" or "Post" or "Pre" or "Offset";
        foreach (int operation in alu ? new[] { 0xD000, 0x9000, 0xB000, 0xC000, 0x8000 } : new[] { 0 })
        foreach (int size in alu ? new[] { 0, 1, 2 } : new[] { 2 })
        {
            var a = new M68kAssembler();
            int dead = -1;
            const string other = "method:operand:BB1", join = "method:operand:BB2";
            if (alu)
            {
                dead = 1;
                int ea = shape switch { "Post" => 0x18, "Pre" => 0x20, "Offset" => 0x28, _ => 0x10 };
                int family = size switch { 0 => 0x1000, 1 => 0x3000, _ => 0x2000 };
                a.EmitWord((ushort)(family | 0x200 | ea)); // MOVE memory,D1
                if (shape == "Offset") a.EmitWord(12);
                a.EmitWord((ushort)(operation | size << 6 | 1)); // op D1,D0
            }
            else if (shape == "StoreAdjust")
            {
                dead = 8;
                a.EmitWord(0xD0FC); a.EmitWord(12); // ADDA.W #12,A0
                a.EmitWord(0x2140); a.EmitWord(0xFFF4); // MOVE.L D0,-12(A0)
            }
            else if (shape is "ReadField" or "WriteField" or "Adjust" or "AddField")
            {
                dead = 10;
                if (shape == "Adjust") { a.EmitWord(0x2448); a.EmitWord(0x588A); } // ADDQ.L #4,A2
                else { a.EmitWord(0x45E8); a.EmitWord(12); } // LEA 12(A0),A2
                a.EmitWord(shape switch { "WriteField" => 0x2540, "AddField" => 0xD0AA, _ => 0x202A });
                a.EmitWord(shape == "WriteField" ? (ushort)0xFFF4 : (ushort)8);
            }
            else if (shape == "SharedBase")
            {
                a.EmitWord(0x45E8); a.EmitWord(12);
                a.EmitBranch(M68kCondition.CarrySet, join);
                a.EmitWord(0x5280);
                a.Mark(join);
                a.EmitWord(0x45E8); a.EmitWord(12);
                a.EmitWord(0xD092);
            }
            else
            {
                bool sign = shape == "SignJoin", word = shape is "WordJoin" or "WordAdd";
                a.EmitBranch(M68kCondition.CarrySet, other);
                if (shape is "ByteAdd" or "WordAdd")
                {
                    a.EmitWord(0x727F);
                    a.EmitWord(word ? (ushort)0xD242 : (ushort)0xD202); // ADD.W/B D2,D1
                }
                else
                {
                    a.EmitWord(sign ? (ushort)0x3210 : (ushort)0x7200);
                    if (sign) a.EmitWord(0x48C1);
                    else a.EmitWord(word ? (ushort)0x3210 : (ushort)0x1210);
                }
                a.EmitBranch(M68kCondition.True, join);
                a.Mark(other);
                a.EmitWord(sign ? (ushort)0x72FF : (ushort)0x7207);
                a.Mark(join);
                if (sign) a.EmitWord(0x48C1);
                else { a.EmitWord(0x0281); a.EmitLong(word ? 65535u : 255u); }
                a.EmitWord(0xD081); // ADD.L D1,D0 replaces all flags
            }
            a.SetInstructionEffects(a.Offset, new((ushort)(dead == 1 ? 253 : 255), 0,
                (ushort)(dead >= 8 ? 127 & ~(1 << (dead - 8)) : 127), 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            var after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            maxBytes = Math.Max(maxBytes, after.Length);
            Assert.True(after.Length < before.Length);
            foreach (ushort flags in new ushort[] { 0, 1, 16, 31 })
            {
                var old = Execute(before, model, 128, flags);
                var actual = Execute(after, model, 128, flags);
                Assert.Equal(old.Accesses, actual.Accesses);
                Assert.Equal(old.Memory, actual.Memory);
                Assert.Equal(old.Flags, actual.Flags);
                for (int r = 0; r < old.Registers.Length; r++)
                    if (r != dead) Assert.Equal(old.Registers[r], actual.Registers[r]);
                peak = Math.Max(peak, actual.Cycles);
                Assert.True(actual.Cycles <= old.Cycles);
            }
        }
        output.WriteLine($"BENCH {target} {shape} {maxBytes} {peak}");
        Assert.InRange(maxBytes, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [InlineData("live-temp")]
    [InlineData("same-register")]
    [InlineData("other-entry")]
    [InlineData("live-address")]
    [InlineData("changed-base")]
    [InlineData("different-offset")]
    [InlineData("wide-write")]
    [InlineData("negative-path")]
    [InlineData("live-flags")]
    [InlineData("partial-sign")]
    public void OperandFoldsPreserveObservableInputs(string shape)
    {
        var a = new M68kAssembler();
        const string join = "method:guard:BB2";
        switch (shape)
        {
            case "live-temp":
            case "same-register":
            case "other-entry":
                if (shape == "other-entry") a.EmitBranch(M68kCondition.CarrySet, join);
                a.EmitWord(0x2218); // MOVE.L (A0)+,D1
                if (shape == "other-entry") a.Mark(join);
                a.EmitWord(shape == "same-register" ? (ushort)0xD281 : (ushort)0xD081);
                if (shape == "other-entry") a.EmitWord(0x7200);
                break;
            case "live-address":
                a.EmitWord(0x45E8); a.EmitWord(12);
                a.EmitWord(0xD0AA); a.EmitWord(8);
                break;
            case "changed-base":
            case "different-offset":
                a.EmitWord(0x45E8); a.EmitWord(12);
                a.EmitBranch(M68kCondition.CarrySet, join);
                a.EmitWord(shape == "changed-base" ? (ushort)0x5888 : (ushort)0x5280);
                a.Mark(join);
                a.EmitWord(0x45E8); a.EmitWord(shape == "different-offset" ? (ushort)16 : (ushort)12);
                a.EmitWord(0xD092);
                break;
            case "partial-sign":
                a.EmitWord(0x72FF);
                a.EmitWord(0x1202); // replacing the low byte invalidates its sign extension
                a.EmitWord(0x4881);
                a.EmitWord(0xD081);
                break;
            default:
                if (shape == "negative-path") a.EmitBranch(M68kCondition.CarrySet, join);
                a.EmitWord(0x7200);
                a.EmitWord(shape == "wide-write" ? (ushort)0x3210 : (ushort)0x1210);
                if (shape == "live-flags") a.EmitWord(0x7400);
                a.Mark(join);
                a.EmitWord(0x0281); a.EmitLong(255);
                if (shape != "live-flags") a.EmitWord(0xD081);
                break;
        }
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        var after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        foreach (ushort flags in new ushort[] { 0, 1, 16, 31 })
        {
            var old = Execute(before, M68kCpuModel.M68000, 128, flags);
            var actual = Execute(after, M68kCpuModel.M68000, 128, flags);
            Assert.Equal(old.Accesses, actual.Accesses);
            Assert.Equal(old.Memory, actual.Memory);
            Assert.Equal(old.Flags, actual.Flags);
            Assert.Equal(old.Registers, actual.Registers);
        }
    }

    [Theory]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "SwapData")]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "SwapAddress")]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "SwapMixed")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "RotateThree")]
    [CpuBudget(8, 34, 12, 9, 8, 4, 8, 4, "RotateFour")]
    public void RegisterPermutation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        int[] registers = shape switch
        {
            "SwapData" => [0, 1],
            "SwapAddress" => [8, 9],
            "SwapMixed" => [8, 1],
            "RotateThree" => [0, 8, 2],
            _ => [0, 1, 2, 3]
        };
        var inputs = registers.Select((r, i) => new M68kParallelCopy(
            M68kStorageLocation.Register((M68kRegister)r),
            M68kStorageLocation.Register((M68kRegister)registers[(i + 1) % registers.Length]))).ToArray();
        var plan = M68kParallelCopyResolver.Resolve(inputs, M68kStorageLocation.Register(M68kRegister.D7), target);
        bool scratch = target == M68kCpuTarget.M68020 && shape == "RotateFour";
        Assert.Equal(inputs.Length + (scratch ? 1 : -1), plan.Count);
        var withoutScratch = M68kParallelCopyResolver.Resolve(inputs, M68kStorageLocation.Temporary(), target);
        Assert.All(withoutScratch, copy => Assert.True(copy.Exchange));
        var a = new M68kAssembler();
        foreach (var copy in plan)
        {
            Assert.Equal(!scratch, copy.Exchange);
            if (copy.Exchange) a.EmitWord(copy.ExchangeOpcode());
            else a.EmitWord((ushort)(0x2000 | copy.Destination.Index << 9 | copy.Source.Index));
        }
        a.EmitWord(0x4E75);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.InRange(code.Length, 1, bytes);
        var baseline = new M68kAssembler();
        void Move(int src, int dst) =>
            baseline.EmitWord((ushort)(0x2000 | (dst & 7) << 9 | (dst >= 8 ? 64 : 0) | src));
        Move(registers[0], 7);
        for (int i = 0; i + 1 < registers.Length; i++) Move(registers[i + 1], registers[i]);
        Move(7, registers[^1]);
        baseline.EmitWord(0x4E75);
        var before = baseline.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.True(code.Length <= before.Length);
        long peak = 0, prior = 0;
        foreach (ushort flags in new ushort[] { 0, 1, 16, 31 })
        {
            var original = Execute(before, model, 128, flags);
            var result = Execute(code, model, 128, flags);
            for (int i = 0; i < original.Registers.Length; i++)
                if (i != 7) Assert.Equal(original.Registers[i], result.Registers[i]);
            if (!scratch)
            {
                Assert.Equal(0xA5550007u, result.Registers[7]);
                Assert.Equal(flags, result.Flags & 31);
            }
            Assert.True(result.Cycles <= original.Cycles);
            peak = Math.Max(peak, result.Cycles);
            prior = Math.Max(prior, original.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {code.Length} {peak} {before.Length} {prior}");
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "ZeroFlags")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "SignFlags")]
    [CpuBudget(10, 36, 10, 10, 10, 5, 10, 5, "StaleFlags")]
    [CpuBudget(6, 34, 6, 8, 6, 3, 6, 3, "AcrossMove")]
    [CpuBudget(8, 46, 8, 9, 8, 4, 8, 4, "AcrossAlu")]
    [CpuBudget(8, 30, 8, 7, 8, 2, 8, 2, "AcrossBranch")]
    public void LiveOperandFlags(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool memory = shape.StartsWith("Across", StringComparison.Ordinal);
        var live = M68kConditionCodeSet.All;
        if (memory)
        {
            a.EmitWord(0x2218); // MOVE.L (A0)+,D1
            if (shape == "AcrossBranch")
            {
                a.EmitBranch(M68kCondition.True, "method:gap:BB2");
                a.EmitWord(0x4E75);
                a.Mark("method:gap:BB2");
            }
            else if (shape == "AcrossAlu")
            {
                a.EmitWord(0x5282); // ADDQ.L #1,D2
                a.EmitWord(0xB583); // EOR.L D2,D3
                live = M68kConditionCodeSet.None;
            }
            else a.EmitWord(0x264A); // MOVEA.L A2,A3
            a.EmitWord(0xD081);
        }
        else
        {
            a.EmitWord(0x7200);
            a.EmitWord(0x1210); // MOVE.B (A0),D1, loaded byte has bit 7 set
            if (shape == "StaleFlags") a.EmitWord(0x7400);
            a.EmitWord(0x0281); a.EmitLong(255);
            if (shape == "ZeroFlags") live = M68kConditionCodeSet.Zero;
        }
        a.SetInstructionEffects(a.Offset, new((ushort)(memory ? 253 : 255), 0, 127, 128, live,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        a.OptimizeForCpu(target);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        long peak = 0, prior = 0;
        foreach (ushort flags in new ushort[] { 0, 1, 16, 31 })
        {
            var original = Execute(before, model, 128, flags);
            var result = Execute(code, model, 128, flags);
            for (int i = 0; i < original.Registers.Length; i++)
                if (!memory || i != 1) Assert.Equal(original.Registers[i], result.Registers[i]);
            int mask = live == M68kConditionCodeSet.All ? 31 : live == M68kConditionCodeSet.Zero ? 4 : 0;
            Assert.Equal(original.Flags & mask, result.Flags & mask);
            Assert.True(result.Cycles <= original.Cycles);
            Assert.Equal(original.Accesses, result.Accesses);
            Assert.Equal(original.Memory, result.Memory);
            prior = Math.Max(prior, original.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {code.Length} {peak} {before.Length} {prior} {Convert.ToHexString(code)}");
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("destination")]
    [InlineData("gap-flags")]
    [InlineData("read-flags")]
    [InlineData("other-entry")]
    [InlineData("memory")]
    [InlineData("overflow")]
    [InlineData("carry")]
    public void OperandDependenciesRetainObservableState(string guard)
    {
        var a = new M68kAssembler();
        const string join = "method:guard:BB3";
        bool mask = guard is "overflow" or "carry";
        if (mask)
        {
            a.EmitWord(guard == "carry" ? (ushort)0x7200 : (ushort)0x727F);
            if (guard == "carry") a.EmitWord(0x1210); // unsigned byte in D1
            a.EmitWord(guard == "carry" ? (ushort)0xD210 : (ushort)0xD202);
            a.EmitWord(0x0281); a.EmitLong(255); // clears V/C and preserves X
        }
        else
        {
            if (guard == "other-entry") a.EmitBranch(M68kCondition.CarrySet, join);
            a.EmitWord(0x2218);
            a.EmitWord(guard switch
            {
                "temp" => 0x2401,          // MOVE.L D1,D2
                "destination" => 0x2400,   // MOVE.L D0,D2
                "gap-flags" => 0x7400,     // MOVEQ #0,D2
                "read-flags" => 0x5BC2,    // SMI D2
                "memory" => 0x2410,        // MOVE.L (A0),D2
                _ => 0x264A
            });
            if (guard == "other-entry") a.Mark(join);
            a.EmitWord(0xD081);
        }
        a.SetInstructionEffects(a.Offset, new((ushort)(mask ? 255 : 253), 0, 127, 128,
            M68kConditionCodeSet.All, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        a.OptimizeForCpu(M68kCpuTarget.M68000);
        var after = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        foreach (ushort flags in new ushort[] { 0, 1, 16, 31 })
        {
            var old = Execute(before, M68kCpuModel.M68000, 128, flags);
            var result = Execute(after, M68kCpuModel.M68000, 128, flags);
            Assert.Equal(old.Flags, result.Flags);
            Assert.Equal(old.Accesses, result.Accesses);
            for (int i = 0; i < old.Registers.Length; i++)
                if (mask || i != 1) Assert.Equal(old.Registers[i], result.Registers[i]);
        }
    }

    private static byte[] PointerAdvance(bool enabled, bool store, bool lea, string guard = "", int width = 4)
    {
        var a = new M68kAssembler();
        a.Mark("start");
        if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "advance");
        int address = guard == "stack" ? 7 : store ? 1 : 0;
        int move = a.Offset;
        var size = width switch { 1 => 0x1000, 2 => 0x3000, _ => 0x2000 };
        a.EmitWord((ushort)(size | (guard == "base" ? 0x050 : store ? 0x280 : 0x010 | address)));
        if (guard == "effects") a.SetInstructionEffects(move, new(0, 1, 1, 0, M68kConditionCodeSet.None,
            M68kConditionCodeSet.All, M68kMemorySet.Unknown, M68kMemorySet.None, 0, false, false));
        if (guard == "entry") a.Mark("advance");
        else a.Mark("method:fixture:IL_0002");
        var stride = guard == "stride" ? 4 : width;
        a.EmitWord((ushort)(lea ? 0x41E8 | address << 9 | address : 0x5088 | stride << 9 | address));
        if (lea) a.EmitWord((ushort)stride);
        int ret = a.Offset; a.EmitWord(0x4E75);
        a.SetInstructionEffects(ret, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.Mark("end");
        if (enabled)
        {
            var buffer = (M68kAssemblyBuffer)typeof(M68kAssembler).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a)!;
            var pass = new M68kPeepholeOptimizer(a, buffer, M68kCpuTarget.M68000, M68kClrPolicy.Auto, []);
            typeof(M68kPeepholeOptimizer).GetMethod("TryFoldMemoryPointerAdvance", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pass, [M68kInstructionDataflow.Analyze(a)]);
        }
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    [Fact]
    public void CompiledCSharpCopiesUseGroupedStoresInTheFullPipeline()
    {
        M68kCompilationResult Compile(bool enabled) => AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(LoadedCopyFixture).Assembly.Location,
            EntryPoint = typeof(LoadedCopyFixture).FullName + "::Entry", IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk,
            RuntimeProfile = M68kRuntimeProfile.Freestanding, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint,
            CodeSizeOptimizations = new() { CompactGuestMemory = enabled, RemoveRedundantTransport = true,
                InlineMemoryHelpers = true, EliminateRedundantInitialization = true, SimplifyLoopPhis = true }
        });
        var before = Compile(false); var after = Compile(true);
        Assert.Empty(after.FrameworkAnalysis.ManagedAllocationSites);
        var oldMethod = before.Symbols.Single(s => s.Name.EndsWith("LoadedCopyFixture::Copy"));
        var newMethod = after.Symbols.Single(s => s.Name.EndsWith("LoadedCopyFixture::Copy"));
        Assert.True(newMethod.Size < oldMethod.Size, after.Map);
        var a = new M68kAssembler();
        for (var n = (int)newMethod.Address; n < newMethod.Address + newMethod.Size; n += 2)
            a.EmitWord((ushort)((after.Code[n] << 8) | after.Code[n + 1]));
        Assert.Matches(@"movem\.l\s+[^\r\n]+,\(a[0-6]\)", a.RenderAssembly(M68kCpuTarget.M68000));
    }

    [Theory]
    [InlineData(M68kCpuModel.M68000)]
    [InlineData(M68kCpuModel.M68020)]
    [InlineData(M68kCpuModel.M68040)]
    public void GroupedCopiesPreserveBytesRegistersFlagsAndEveryBusAccess(M68kCpuModel model)
    {
        foreach (var offsets in new[] { (0, 0), (4, 8), (-8, 4) })
        {
            var before = Build(false, offsets.Item1, offsets.Item2);
            var after = Build(true, offsets.Item1, offsets.Item2);
            Assert.True(after.Length < before.Length);
            foreach (var distance in new[] { -16, -4, 0, 4, 16, 128 })
            foreach (ushort flags in new ushort[] { 0, 0x1F })
            {
                var original = Execute(before, model, distance, flags);
                var optimized = Execute(after, model, distance, flags);
                Assert.Equal(original.Memory, optimized.Memory);
                Assert.Equal(original.Registers, optimized.Registers);
                Assert.Equal(original.Flags, optimized.Flags);
                Assert.Equal(original.Accesses, optimized.Accesses);
            }
        }
    }

    [Theory]
    [InlineData("value")]
    [InlineData("flags")]
    [InlineData("entry")]
    [InlineData("effects")]
    [InlineData("base")]
    public void LiveStateAndIndependentEntriesKeepTheOriginalSequence(string guard)
        => Assert.Equal(Build(false, 0, 0, guard), Build(true, 0, 0, guard));

    private static byte[] Build(bool enabled, int sourceOffset, int destinationOffset, string guard = "")
    {
        var a = new M68kAssembler
        {
            GeneratedCodeSizeOptions = new() { CompactGuestMemory = enabled },
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        a.Mark("start");
        if (guard == "entry") a.EmitBranch(M68kCondition.Equal, "interior");
        int[] registers = guard == "base" ? [8, 3, 1, 0] : [4, 3, 1, 0];
        for (var n = 0; n < 4; n++)
        {
            if (guard == "entry" && n == 2) a.Mark("interior");
            var offset = sourceOffset + n * 4;
            var mode = offset == 0 ? 2 : 5;
            int at = a.Offset;
            a.Mark($"method:fixture:IL_{at:X4}");
            a.EmitWord((ushort)(0x2000 | (registers[n] & 7) << 9 | (registers[n] >> 3) << 6 | mode << 3));
            if (mode == 5) a.EmitWord(unchecked((ushort)offset));
            if (guard == "effects" && n == 1)
                a.SetInstructionEffects(at, new(0, 0, 1, 0, M68kConditionCodeSet.None,
                    M68kConditionCodeSet.All, M68kMemorySet.Unknown, M68kMemorySet.None, 0, false, false));
        }
        for (var n = 0; n < 4; n++)
        {
            var offset = destinationOffset + n * 4;
            var mode = offset == 0 ? 2 : 5;
            a.Mark($"method:fixture:IL_{a.Offset:X4}");
            a.EmitWord((ushort)(0x2000 | 1 << 9 | mode << 6 | (registers[n] >> 3) << 3 | (registers[n] & 7)));
            if (mode == 5) a.EmitWord(unchecked((ushort)offset));
        }
        if (guard == "flags")
        {
            int at = a.Offset; a.EmitWord(0x40C5); // Observe all CCR bits before retiring the values.
            a.SetInstructionEffects(at, new(0, 32, 0, 0, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.None, M68kMemorySet.None, 0, false, false));
        }
        foreach (var register in new[] { 0, 1, 3, 4 })
            if (guard != "value" || register != 4) a.EmitWord((ushort)(0x7000 | register << 9));
        int ret = a.Offset; a.EmitWord(0x4E75);
        a.SetInstructionEffects(ret, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.Mark("end");
        if (enabled)
        {
            var buffer = (M68kAssemblyBuffer)typeof(M68kAssembler).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a)!;
            var pass = new M68kPeepholeOptimizer(a, buffer, M68kCpuTarget.M68000, M68kClrPolicy.Auto, []);
            var flow = M68kInstructionDataflow.Analyze(a, new HashSet<int>());
            typeof(M68kPeepholeOptimizer).GetMethod("TryGroupLoadedLongMemoryCopy", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pass, [flow]);
        }
        return a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "QuickPair")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "QuickGap")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "AndPair")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "OrPair")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "XorCancel")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ImmediatePair")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "BytePredicate")]
    [CpuBudget(6, 28, 6, 8, 6, 2, 6, 2, "DirectByte")]
    [CpuBudget(8, 32, 8, 8, 8, 2, 8, 2, "WordPredicate")]
    [CpuBudget(8, 38, 8, 8, 8, 2, 8, 2, "LongPredicate")]
    [CpuBudget(4, 24, 4, 7, 4, 2, 4, 2, "MemoryTest")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "Difference")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "ImmediateDifference")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "BranchDifference")]
    [CpuBudget(4, 40, 4, 7, 4, 2, 4, 2, "ShiftEight")]
    [CpuBudget(4, 34, 4, 8, 4, 2, 4, 2, "RotateFive")]
    [CpuBudget(10, 36, 10, 9, 10, 3, 10, 3, "ShiftMask")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ReverseMask")]
    [CpuBudget(10, 36, 10, 9, 10, 3, 10, 3, "RotateMask")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "OrAnd")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "XorOr")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "NotXor")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "AllOnes")]
    [CpuBudget(8, 38, 8, 10, 8, 4, 8, 4, "ShiftBranch")]
    [CpuBudget(6, 36, 6, 10, 6, 3, 6, 3, "LeftSet")]
    [CpuBudget(8, 42, 8, 11, 8, 4, 8, 4, "RotateSetLive")]
    public void ImmediateOperands(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        var live = M68kConditionCodeSet.All;
        int mask = 31;
        bool scratch = false;
        void Words(params ushort[] words)
        {
            foreach (var word in words) a.EmitWord(word);
        }
        switch (shape)
        {
            case "ShiftEight": Words(0xE688, 0xEA88); break; // LSR.L #3 then #5
            case "RotateFive": Words(0xE598, 0xE798); break;
            case "ShiftMask":
            case "ReverseMask":
                live &= ~M68kConditionCodeSet.Extend;
                mask = 15;
                if (shape == "ShiftMask") Words(0xE088, 0xE088, 0x0280, 0, 255);
                else Words(0xE988, 0xE888, 0x0280, 0xFFFF, 0xABCD);
                break;
            case "RotateMask": Words(0xE098, 0xE098, 0x0280, 0xF000, 0x1010); break;
            case "OrAnd": Words(0x0080, 0xFF00, 0, 0x0280, 0x00FF, 0xFFFF); break;
            case "XorOr": Words(0x0A80, 0, 0xF000, 0x0080, 0x1010, 0xFFFF); break;
            case "NotXor": Words(0x4680, 0x0A80, 0x1234, 0x5678); break;
            case "AllOnes": Words(0x0A80, 0xFFFF, 0xFFFF); break;
            case "ShiftBranch":
            case "LeftSet":
            case "RotateSetLive":
                live &= ~M68kConditionCodeSet.Zero;
                mask = 27;
                scratch = shape != "RotateSetLive";
                Words(0x2200);
                if (shape == "ShiftBranch")
                {
                    Words(0xE288, 0x0801, 0); // LSR.L #1,D0 / BTST #0,D1
                    a.EmitBranch(M68kCondition.NotEqual, "method:odd:BB2");
                    Words(0x264A);
                    a.Mark("method:odd:BB2");
                }
                else if (shape == "LeftSet") Words(0xE788, 0x0801, 29, 0x57C2);
                else Words(0xE898, 0x0801, 3, 0x56C2);
                break;
            case "QuickPair":
            case "QuickGap":
            case "ImmediatePair":
                live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
                mask = 12;
                if (shape == "ImmediatePair") Words(0x0680, 1, 200, 0x0480, 1, 195);
                else
                {
                    Words(0x5A80);
                    if (shape == "QuickGap") Words(0x2602);
                    Words(0x5580);
                }
                break;
            case "AndPair": Words(0x0280, 0xF0FF, 0x77FF, 0x0280, 0xF7FF, 0x7F07); break;
            case "OrPair": Words(0x0040, 0x8001, 0x0040, 0x1010); break;
            case "XorCancel":
                live = M68kConditionCodeSet.Extend;
                mask = 16;
                Words(0x0A80, 123, 456, 0x0A80, 123, 456);
                break;
            case "BytePredicate":
                scratch = true;
                live = M68kConditionCodeSet.Carry | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend;
                mask = 21;
                Words(0x7200, 0x1218, 0x0C81, 0, 200);
                break;
            case "DirectByte": scratch = true; Words(0x1218, 0x0C01, 200); break;
            case "WordPredicate": scratch = true; Words(0x3228, 6, 0x0C41, 0xA020); break;
            case "LongPredicate": scratch = true; Words(0x2220, 0x0C81, 0x1234, 0x5678); break;
            case "MemoryTest":
                scratch = true;
                live = M68kConditionCodeSet.Zero;
                mask = 4;
                Words(0x7200, 0x1218, 0x4A81);
                break;
            case "Difference": Words(0x2400, 0x9481, 0xB081); break;
            case "ImmediateDifference": Words(0x3400, 0x0442, 0x4010, 0x0C40, 0x4010); break;
            case "BranchDifference":
                Words(0x2400, 0x9481);
                a.EmitBranch(M68kCondition.Equal, "method:diff:BB2");
                Words(0x264A);
                a.Mark("method:diff:BB2");
                Words(0xB081);
                break;
            default: throw new ArgumentException(shape);
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, live, mask);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReassignAdd")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReassignAnd")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReassignOr")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "ReassignXor")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "ReassignGap")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "NegAdd")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "NegSub")]
    [CpuBudget(6, 30, 6, 6, 6, 3, 6, 3, "NotXorRegister")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "NotIncrement")]
    [CpuBudget(4, 22, 4, 5, 4, 2, 4, 2, "NegDecrement")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "CancelSum")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "CancelDifference")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "CancelXor")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "CancelTest")]
    [CpuBudget(2, 16, 2, 4, 2, 1, 2, 1, "CancelDead")]
    public void RegisterArithmetic(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        // Vary D0, use D1 as the temporary and D2 as the result.
        ushort[] words = shape switch
        {
            "ReassignAdd" => [0x2200, 0xD282, 0x2401],
            "ReassignAnd" => [0x2200, 0xC282, 0x2401],
            "ReassignOr" => [0x2200, 0x8282, 0x2401],
            "ReassignXor" => [0x2200, 0xB581, 0x2401],
            "ReassignGap" => [0x2200, 0x2604, 0xC282, 0x2401],
            "NegAdd" => [0x2200, 0x4481, 0xD481],
            "NegSub" => [0x2200, 0x4481, 0x9481],
            "NotXorRegister" => [0x2200, 0x4681, 0xB382],
            "NotIncrement" => [0x4680, 0x5280],
            "NegDecrement" => [0x4480, 0x5380],
            "CancelSum" => [0xD480, 0xD483, 0x9480],
            "CancelDifference" => [0x9480, 0x9483, 0xD480],
            "CancelXor" => [0xB182, 0xB782, 0xB182],
            "CancelTest" => [0xB182, 0xB182],
            "CancelDead" => [0xD480, 0x9480],
            _ => throw new ArgumentException(shape)
        };
        var a = new M68kAssembler();
        foreach (var word in words) a.EmitWord(word);
        bool scratch = words[0] == 0x2200;
        var nz = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero;
        var (live, mask) = shape switch
        {
            "ReassignAdd" => (nz | M68kConditionCodeSet.Extend, 28),
            "NegAdd" or "NegSub" or "NotIncrement" or "NegDecrement" or
                "CancelSum" or "CancelDifference" => (nz, 12),
            "CancelDead" => (M68kConditionCodeSet.None, 0),
            _ => (M68kConditionCodeSet.All, 31)
        };
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, live, mask);
    }

    [Theory]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryHigher")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryLowerSame")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryCarryClear")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryCarrySet")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryEqual")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryNotEqual")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryGreaterEqual")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryLess")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryGreater")]
    [CpuBudget(6, 30, 6, 9, 6, 3, 6, 3, "MemoryLessEqual")]
    [CpuBudget(8, 42, 8, 10, 8, 4, 8, 4, "PostBranch")]
    [CpuBudget(8, 34, 8, 9, 8, 3, 8, 3, "WordField")]
    [CpuBudget(6, 38, 6, 10, 6, 3, 6, 3, "PreLong")]
    [CpuBudget(10, 40, 10, 10, 10, 5, 10, 5, "ReverseJoin")]
    [CpuBudget(10, 40, 10, 10, 10, 5, 10, 5, "ReverseBranch")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "ReverseWord")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaPair")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "LeaZero")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaCopy")]
    [CpuBudget(6, 24, 6, 6, 6, 2, 6, 2, "LeaInPlace")]
    [CpuBudget(6, 32, 6, 7, 6, 2, 6, 2, "CopyQuickLoad")]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "CopyQuickStore")]
    public void ComparisonAndAddressChains(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (var word in words) a.EmitWord(word);
        }
        void Branch(M68kCondition condition)
        {
            a.EmitBranch(condition, "method:comparison:BB2");
            Words(0x264A); // MOVEA.L A2,A3, preserving flags
            a.Mark("method:comparison:BB2");
        }
        bool scratch = true, address = false;
        switch (shape)
        {
            case "PostBranch":
                Words(0x2218, 0xB280);
                Branch(M68kCondition.GreaterThan);
                break;
            case "WordField": Words(0x3228, 6, 0xB240, 0x53C3); break;
            case "PreLong": Words(0x2220, 0xB280, 0x5DC3); break;
            case "ReverseJoin":
                scratch = false;
                Words(0xB081);
                Branch(M68kCondition.Equal);
                Words(0xB280, 0x5EC2);
                break;
            case "ReverseBranch":
                scratch = false;
                Words(0xB081, 0x57C3, 0xB280);
                Branch(M68kCondition.CarrySet);
                break;
            case "ReverseWord":
                scratch = false;
                Words(0xB041, 0x264A, 0xB240, 0x5CC2);
                break;
            case "LeaPair": address = true; Words(0x43E8, 12, 0x45E9, 20); break;
            case "LeaZero": address = true; Words(0x43E8, 12, 0x45E9, 0xFFF4); break;
            case "LeaCopy": address = true; Words(0x2248, 0x45E9, 24); break;
            case "LeaInPlace": address = true; Words(0x43E8, 12, 0x43E9, 0xFFE0); break;
            case "CopyQuickLoad": address = true; Words(0x2248, 0x5889, 0x2029, 8); break;
            case "CopyQuickStore": address = true; Words(0x2248, 0x5989, 0x2280); break;
            default:
                // Compare a variable byte with the low byte of D2, then Scc D3.
                int condition = shape switch
                {
                    "MemoryHigher" => 2, "MemoryLowerSame" => 3,
                    "MemoryCarryClear" => 4, "MemoryCarrySet" => 5,
                    "MemoryEqual" => 7, "MemoryNotEqual" => 6,
                    "MemoryGreaterEqual" => 12, "MemoryLess" => 13,
                    "MemoryGreater" => 14, "MemoryLessEqual" => 15,
                    _ => throw new ArgumentException(shape)
                };
                Words(0x1218, 0xB202, (ushort)(0x50C3 | condition << 8));
                break;
        }
        bool deadBase = address && shape != "LeaInPlace";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch && !address,
            address ? M68kConditionCodeSet.All : M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend,
            address ? 31 : 20, deadBase);
    }

    [Theory]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "ReuseAdd")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "ReuseSub")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "ReuseAnd")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "ReuseOr")]
    [CpuBudget(16, 52, 16, 12, 16, 6, 16, 6, "ReuseXor")]
    [CpuBudget(16, 50, 16, 12, 16, 6, 16, 6, "ReuseCompare")]
    [CpuBudget(20, 64, 20, 14, 20, 8, 20, 8, "ReuseCopied")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "IndexLoad")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "IndexStore")]
    [CpuBudget(8, 38, 8, 9, 8, 3, 8, 3, "IndexScaled")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "IndexZero")]
    [CpuBudget(6, 34, 6, 8, 6, 2, 6, 2, "IndexNegative")]
    [CpuBudget(6, 36, 6, 8, 6, 2, 6, 2, "IndexArithmetic")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "EqualJoin")]
    [CpuBudget(16, 56, 16, 12, 16, 8, 16, 8, "EqualChain")]
    [CpuBudget(14, 52, 14, 11, 14, 7, 14, 7, "EqualReverse")]
    public void PhysicalValues(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (var word in words) a.EmitWord(word);
        }
        void Join()
        {
            Words(0x4A80); // TST.L D0
            a.EmitBranch(M68kCondition.Equal, "method:values:BB2");
            Words(0x264A); // MOVEA.L A2,A3
            a.Mark("method:values:BB2");
        }
        bool indexed = shape.StartsWith("Index", StringComparison.Ordinal);
        if (shape.StartsWith("Reuse", StringComparison.Ordinal))
        {
            Words(0x263C, 0x1234, 0x5678); // MOVE.L #$12345678,D3
            if (shape == "ReuseCopied") Words(0x2803, 0x5283); // only D4 retains the literal
            Join();
            ushort op = shape switch
            {
                "ReuseAdd" => 0x0680, "ReuseSub" => 0x0480, "ReuseAnd" => 0x0280,
                "ReuseOr" => 0x0080, "ReuseXor" or "ReuseCopied" => 0x0A80,
                "ReuseCompare" => 0x0C80, _ => throw new ArgumentException(shape)
            };
            Words(op, 0x1234, 0x5678);
        }
        else if (indexed)
        {
            // D2.W initially holds 2. Keep the unscaled encoding on the 68000.
            switch (shape)
            {
                case "IndexLoad": Words(0x43E8, 12, 0x2231, 0x2008); break;
                case "IndexStore": Words(0x43E8, 16, 0x2380, 0x20FC); break;
                case "IndexScaled":
                    Words(0x7404, 0x43E8, 16, 0x2231,
                        (ushort)(target == M68kCpuTarget.M68000 ? 0x2808 : 0x2C08));
                    break;
                case "IndexZero": Words(0x43E8, 12, 0x2231, 0x20F4); break;
                case "IndexNegative": Words(0x43E8, 0xFFF0, 0x2231, 0x20F8); break;
                case "IndexArithmetic": Words(0x43E8, 8, 0xD0B1, 0x2004); break;
                default: throw new ArgumentException(shape);
            }
        }
        else
        {
            Words(0x2400); // MOVE.L D0,D2
            if (shape == "EqualChain") Words(0x2602); // D3 also equals D0
            Words(0x9882); // SUB.L D2,D4 keeps the initial copy observable
            Join();
            Words(shape switch
            {
                "EqualJoin" => (ushort)0x2400,
                "EqualChain" => (ushort)0x2600,
                "EqualReverse" => (ushort)0x2002,
                _ => throw new ArgumentException(shape)
            });
            Words(0xD882);
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31, indexed);
    }

    [Theory]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "SignSub")]
    [CpuBudget(8, 36, 8, 8, 8, 4, 8, 4, "SignAdd")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "SignNeg")]
    [CpuBudget(6, 30, 6, 7, 6, 3, 6, 3, "SignQuick")]
    [CpuBudget(6, 30, 6, 7, 6, 3, 6, 3, "SignSubQuick")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "SignWord")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "SignByte")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "BitSeven")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "BitFifteen")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "BitThirtyOne")]
    [CpuBudget(8, 36, 8, 10, 8, 4, 8, 4, "BitLoadedWord")]
    [CpuBudget(6, 30, 6, 7, 6, 3, 6, 3, "BitArithmetic")]
    [CpuBudget(16, 58, 16, 13, 16, 7, 16, 7, "HoistQuick")]
    [CpuBudget(16, 58, 16, 13, 16, 7, 16, 7, "HoistXor")]
    [CpuBudget(16, 60, 16, 13, 16, 7, 16, 7, "HoistCompare")]
    public void SignAndBranchPaths(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (var word in words) a.EmitWord(word);
        }
        void Branch(M68kCondition condition)
        {
            a.EmitBranch(condition, "method:sign:BB2");
            Words(0x264A); // MOVEA.L A2,A3, preserving flags
            a.Mark("method:sign:BB2");
        }
        var live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend;
        int mask = 28;
        switch (shape)
        {
            case "SignSub": Words(0x9081, 0x4A80); Branch(M68kCondition.LessThan); break;
            case "SignAdd": Words(0xD081, 0x4A80); Branch(M68kCondition.GreaterOrEqual); break;
            case "SignNeg": Words(0x4480, 0x4A80, 0x5DC2); break;
            case "SignQuick": Words(0x5280, 0x4A80, 0x5CC2); break;
            case "SignSubQuick": Words(0x5380, 0x4A80, 0x5DC2); break;
            case "SignWord": Words(0xD041, 0x4A40, 0x5DC2); break;
            case "SignByte": Words(0x9001, 0x4A00, 0x5CC2); break;
            case "BitSeven":
            case "BitFifteen":
            case "BitThirtyOne":
                live = M68kConditionCodeSet.Extend;
                mask = 16;
                Words(0x0800, (ushort)(shape == "BitSeven" ? 7 : shape == "BitFifteen" ? 15 : 31));
                if (shape == "BitThirtyOne") Branch(M68kCondition.NotEqual);
                else Words(0x57C2);
                break;
            case "BitLoadedWord":
            case "BitArithmetic":
                live = M68kConditionCodeSet.All & ~M68kConditionCodeSet.Zero;
                mask = 27;
                if (shape == "BitLoadedWord")
                {
                    Words(0x3218, 0x0801, 15);
                    Branch(M68kCondition.Equal);
                }
                else Words(0xD081, 0x0800, 31, 0x56C2);
                break;
            case "HoistQuick":
            case "HoistXor":
            case "HoistCompare":
                live = M68kConditionCodeSet.All;
                mask = 31;
                ushort common = (ushort)(shape == "HoistXor" ? 0xB781 : 0x5881);
                Words((ushort)(shape == "HoistCompare" ? 0xB082 : 0x4A80));
                a.EmitBranch(M68kCondition.Equal, "method:arms:BB2");
                Words(common, 0xD282);
                a.EmitBranch(M68kCondition.True, "method:arms:BB3");
                a.Mark("method:arms:BB2");
                Words(common, 0x9282);
                a.Mark("method:arms:BB3");
                Words(0x2A4C); // MOVEA.L A4,A5 preserves the flags from either arm
                break;
            default: throw new ArgumentException(shape);
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, mask);
    }

    [Theory]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "WordToByte")]
    [CpuBudget(14, 48, 14, 11, 14, 7, 14, 7, "LongToWord")]
    [CpuBudget(18, 56, 18, 13, 18, 9, 18, 9, "ByteChain")]
    [CpuBudget(16, 48, 16, 12, 16, 6, 16, 6, "WordMask")]
    [CpuBudget(16, 48, 16, 12, 16, 6, 16, 6, "ByteMask")]
    [CpuBudget(16, 48, 16, 12, 16, 6, 16, 6, "WordXor")]
    [CpuBudget(16, 48, 16, 12, 16, 6, 16, 6, "ByteCompare")]
    [CpuBudget(16, 48, 16, 12, 16, 6, 16, 6, "WordAdd")]
    [CpuBudget(14, 44, 14, 11, 14, 6, 14, 6, "WordLiteral")]
    [CpuBudget(12, 42, 10, 10, 10, 5, 10, 5, "BoolAdd")]
    [CpuBudget(12, 42, 10, 10, 10, 5, 10, 5, "BoolSubtract")]
    [CpuBudget(12, 42, 10, 10, 10, 5, 10, 5, "BoolExtended")]
    [CpuBudget(10, 36, 10, 8, 10, 5, 10, 5, "AlignedCopies")]
    [CpuBudget(14, 44, 14, 10, 14, 5, 14, 5, "AlignedMasks")]
    [CpuBudget(14, 40, 14, 10, 14, 5, 14, 5, "AlignedMixed")]
    public void NarrowAndAligned(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (var word in words) a.EmitWord(word);
        }
        void Join()
        {
            Words(0x4A80);
            a.EmitBranch(M68kCondition.Equal, "method:narrow:BB2");
            Words(0x264A);
            a.Mark("method:narrow:BB2");
        }
        bool boolean = shape.StartsWith("Bool", StringComparison.Ordinal);
        if (boolean)
        {
            Words(0x4A80, (ushort)(shape == "BoolSubtract" ? 0x5DC1 : 0x5CC1));
            if (shape == "BoolExtended" && target != M68kCpuTarget.M68000) Words(0x49C1);
            else Words(0x4881, 0x48C1);
            Words(0x4481, (ushort)(shape == "BoolSubtract" ? 0x9081 : 0xD081));
        }
        else if (shape.StartsWith("Aligned", StringComparison.Ordinal))
        {
            switch (shape)
            {
                case "AlignedCopies":
                    Words(0x2400, 0x9882, 0x3400, 0x9842, 0x1400, 0xD802);
                    break;
                case "AlignedMasks":
                    Words(0x263C, 0x1234, 0x5678, 0x0240, 0x5678, 0x0A42, 0x5678, 0xD482);
                    break;
                case "AlignedMixed":
                    Words(0x263C, 0x1234, 0x5678, 0x3403, 0x9842, 0x1403, 0x0240, 0x5678);
                    break;
            }
            const string header = "method:combined:BB1";
            if (target == M68kCpuTarget.M68020) a.RequestLongAlignment(header);
            a.Mark(header);
        }
        else if (shape is "WordToByte" or "LongToWord" or "ByteChain")
        {
            Words((ushort)(shape == "LongToWord" ? 0x2400 : 0x3400), 0x9842);
            if (shape == "ByteChain") Words(0x1602, 0x9803);
            Join();
            Words((ushort)(shape == "LongToWord" ? 0x3400 : shape == "ByteChain" ? 0x1600 : 0x1400), 0xD880);
        }
        else
        {
            if (shape == "WordLiteral") Words(0x363C, 0x5678);
            else Words(0x263C, 0x1234, 0x5678);
            Join();
            switch (shape)
            {
                case "WordMask": Words(0x0240, 0x5678); break;
                case "ByteMask": Words(0x0200, 0x78); break;
                case "WordXor": Words(0x0A40, 0x5678); break;
                case "ByteCompare": Words(0x0C00, 0x78); break;
                case "WordAdd": Words(0x0640, 0x5678); break;
                case "WordLiteral": Words(0x0400, 0x78); break;
                default: throw new ArgumentException(shape);
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, boolean,
            boolean ? M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero : M68kConditionCodeSet.All,
            boolean ? 12 : 31);
    }

    [Theory]
    [CpuBudget(12, 44, 12, 9, 12, 4, 12, 4, "SetAcross")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "ClearAcross")]
    [CpuBudget(10, 40, 10, 8, 10, 4, 10, 4, "ClearByte")]
    [CpuBudget(10, 36, 10, 8, 10, 4, 10, 4, "ClearWord")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "ShiftLow")]
    [CpuBudget(8, 42, 8, 9, 8, 4, 8, 4, "ShiftHigh")]
    [CpuBudget(22, 62, 22, 14, 22, 6, 22, 6, "KnownJoin")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "NegAddLong")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "NegSubLong")]
    [CpuBudget(8, 28, 8, 7, 8, 3, 8, 3, "NegAddWord")]
    [CpuBudget(6, 24, 6, 6, 6, 3, 6, 3, "NegSubByte")]
    [CpuBudget(16, 66, 16, 15, 16, 7, 16, 7, "TailOne")]
    [CpuBudget(18, 74, 18, 16, 18, 8, 18, 8, "TailPair")]
    [CpuBudget(20, 82, 20, 17, 20, 9, 20, 9, "TailThree")]
    public void MaskAndSuffix(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        const string other = "method:tails:BB2", join = "method:tails:BB3";
        bool negated = shape.StartsWith("Neg", StringComparison.Ordinal);
        if (shape.StartsWith("Tail", StringComparison.Ordinal) || shape == "KnownJoin")
        {
            void Tail()
            {
                if (shape == "TailThree") Words(0xB780);
                if (shape != "TailOne") Words(0xC084);
                Words(0xE488);
            }
            Words(0x4A80);
            a.EmitBranch(M68kCondition.Equal, other);
            if (shape == "KnownJoin") Words(0x0080, 0x3000, 0);
            else { Words(0xD081); Tail(); }
            a.EmitBranch(M68kCondition.True, join);
            a.Mark(other);
            if (shape == "KnownJoin") Words(0x0080, 0x5000, 0);
            else { Words(0x9082); Tail(); }
            a.Mark(join);
            if (shape == "KnownJoin") Words(0x0080, 0x1000, 0);
            Words(0xD880);
        }
        else
        {
            switch (shape)
            {
                case "SetAcross": Words(0x0080, 0x1234, 0x5678, 0xD880, 0x0080, 0x1000, 0x0070); break;
                case "ClearAcross": Words(0x0280, 0x1234, 0x5678, 0xD880, 0x0280, 0xF2FF, 0xFFFF, 0xD880); break;
                case "ClearByte": Words(0x0240, 0x120F, 0xD880, 0x0200, 0x5F, 0xD880); break;
                case "ClearWord": Words(0x0240, 0x1234, 0xD880, 0x0240, 0xF2FF); break;
                case "ShiftLow": Words(0xE788, 0xD880, 0x0280, 0xFFFF, 0xFFFA, 0xD880); break;
                case "ShiftHigh": Words(0xE688, 0xD880, 0x0280, 0x5FFF, 0xFFFF); break;
                case "NegAddLong": Words(0x263C, 0, 1000, 0x0680, 0xFFFF, 0xFC18); break;
                case "NegSubLong": Words(0x263C, 0xFFFF, 0xFC18, 0x0480, 0, 1000); break;
                case "NegAddWord": Words(0x363C, 1000, 0x0640, 0xFC18); break;
                case "NegSubByte": Words(0x7619, 0x0400, 0xE7); break;
                default: throw new ArgumentException(shape);
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            negated ? M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero : M68kConditionCodeSet.All,
            negated ? 12 : 31);
    }

    [Theory]
    [InlineData("branchEntry")]
    [InlineData("memoryTail")]
    [InlineData("differentTail")]
    [InlineData("differentMask")]
    public void MaskAndSuffixGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            void Arm(bool first)
            {
                if (shape == "differentMask")
                {
                    a.EmitWord(0x0080);
                    a.EmitWord(first ? (ushort)0x3000 : (ushort)0x4000);
                    a.EmitWord(0);
                    return;
                }
                a.EmitWord(first ? (ushort)0xD081 : (ushort)0x9082);
                a.EmitWord(shape switch
                {
                    "memoryTail" => 0xD098,
                    "differentTail" when first => 0xE688,
                    _ => 0xE488
                });
            }
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, "method:reject:BB2");
            Arm(true);
            if (shape == "branchEntry") a.Mark("external_entry");
            a.EmitBranch(M68kCondition.True, "method:reject:BB3");
            a.Mark("method:reject:BB2");
            Arm(false);
            a.Mark("method:reject:BB3");
            if (shape == "differentMask")
            {
                a.EmitWord(0x0080);
                a.EmitWord(0x1000);
                a.EmitWord(0);
            }
            a.EmitWord(0xD880);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(10, 40, 10, 8, 10, 4, 10, 4, "BitClearSkip")]
    [CpuBudget(10, 40, 10, 8, 10, 4, 10, 4, "BitSetSkip")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "BitTaken")]
    [CpuBudget(8, 46, 8, 10, 8, 4, 8, 4, "BitShift")]
    [CpuBudget(12, 44, 12, 9, 12, 5, 12, 5, "BitPartial")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "FlagsAdd")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "FlagsWord")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "FlagsByte")]
    [CpuBudget(14, 50, 14, 13, 14, 6, 14, 6, "FlagsJoin")]
    [CpuBudget(12, 40, 12, 10, 12, 4, 12, 4, "FlagsLogical")]
    [CpuBudget(10, 40, 10, 10, 10, 4, 10, 4, "AddressLoad")]
    [CpuBudget(10, 36, 10, 9, 10, 4, 10, 4, "AddressStore")]
    [CpuBudget(10, 42, 10, 10, 10, 4, 10, 4, "AddressAdd")]
    [CpuBudget(10, 32, 10, 8, 10, 4, 10, 4, "AddressLea")]
    [CpuBudget(10, 44, 10, 12, 10, 4, 10, 4, "AddressIndex")]
    public void BitsFlagsAndAddresses(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        const string join = "method:reuse:BB2";
        var live = M68kConditionCodeSet.All;
        int mask = 31;
        if (shape.StartsWith("Bit", StringComparison.Ordinal))
        {
            switch (shape)
            {
                case "BitClearSkip": Words(0x0280, 0xFFFF, 0xEFFF); break;
                case "BitSetSkip": case "BitTaken": Words(0x0080, 0, 0x1000); break;
                case "BitShift": Words(0xE788); break;
                case "BitPartial": Words(0x0080, 0, 0x1000, 0x1001); break;
            }
            Words(0x0800, (ushort)(shape == "BitShift" ? 2 : 12));
            a.EmitBranch(shape is "BitSetSkip" or "BitPartial" ? M68kCondition.Equal : M68kCondition.NotEqual, join);
            Words(0x9882);
            a.Mark(join);
            Words(0xD880);
        }
        else if (shape.StartsWith("Flags", StringComparison.Ordinal))
        {
            if (shape != "FlagsLogical")
            {
                live = M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend;
                mask = 28;
            }
            switch (shape)
            {
                case "FlagsAdd": Words(0xD081, 0x264A, 0x4A80); break;
                case "FlagsWord": Words(0x9041, 0x264A, 0x4A40); break;
                case "FlagsByte": Words(0xD001, 0x264A, 0x4A00); break;
                case "FlagsLogical": Words(0x0080, 0, 0x1234, 0x264A, 0x4A80); break;
                case "FlagsJoin":
                    Words(0x4A80);
                    a.EmitBranch(M68kCondition.Equal, "method:reuse:BB1");
                    Words(0xD081);
                    a.EmitBranch(M68kCondition.True, join);
                    a.Mark("method:reuse:BB1");
                    Words(0x9082);
                    a.Mark(join);
                    Words(0x4A80);
                    break;
            }
            Words(0x57C4);
        }
        else
        {
            if (shape == "AddressIndex") Words(0x45F0, 0x100F, 0x264A, 0x2430, 0x100F);
            else
            {
                Words(0x45E8, 64, 0x264A);
                switch (shape)
                {
                    case "AddressLoad": Words(0x2428, 64); break;
                    case "AddressStore": Words(0x3140, 64); break;
                    case "AddressAdd": Words(0xD0A8, 64); break;
                    case "AddressLea": Words(0x49E8, 64); break;
                    default: throw new ArgumentException(shape);
                }
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, mask);
    }

    [Theory]
    [InlineData("unknownBit")]
    [InlineData("liveZero")]
    [InlineData("armEntry")]
    [InlineData("flagJoin")]
    public void BitsFlagsAndAddressesGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            const string join = "method:reject:BB2";
            if (shape == "flagJoin")
            {
                a.EmitWord(0xD081);
                a.EmitBranch(M68kCondition.Equal, join);
                a.EmitWord(0xD482); // flags describe D2 on this path
                a.Mark(join);
                a.EmitWord(0x4A80);
                a.EmitWord(0x57C4);
                a.EmitWord(0xD880);
            }
            else
            {
                a.EmitWord(0x0040);
                a.EmitWord(0x3000);
                a.EmitWord(0x0800);
                a.EmitWord((ushort)(shape == "unknownBit" ? 11 : 12));
                a.EmitBranch(M68kCondition.NotEqual, join);
                if (shape == "armEntry") a.Mark("external_entry");
                a.EmitWord(0x9882);
                a.Mark(join);
                if (shape == "liveZero") a.EmitWord(0x57C4);
                a.EmitWord(0xD880);
            }
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(14, 40, 14, 10, 14, 4, 14, 4, "PrefixByte")]
    [CpuBudget(14, 40, 14, 10, 14, 4, 14, 4, "PrefixWord")]
    [CpuBudget(14, 40, 14, 10, 14, 4, 14, 4, "PrefixNegative")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ShiftUpper")]
    [CpuBudget(8, 32, 8, 7, 8, 3, 8, 3, "ShiftLower")]
    [CpuBudget(8, 28, 8, 7, 8, 4, 8, 4, "ShiftFlags")]
    [CpuBudget(10, 40, 10, 8, 10, 4, 10, 4, "KnownExtWord")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "KnownExtLong")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "KnownExtNegative")]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "AffineLoad")]
    [CpuBudget(12, 44, 12, 12, 12, 4, 12, 4, "AffineStore")]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "AffineNegative")]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "AffineWide")]
    [CpuBudget(12, 48, 12, 12, 12, 4, 12, 4, "AffineDirect")]
    [CpuBudget(12, 44, 12, 12, 12, 4, 12, 4, "AffineWrite")]
    public void PrefixShiftAffine(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        var live = M68kConditionCodeSet.All;
        int mask = 31;
        bool deadBase = false;
        if (shape.StartsWith("Prefix", StringComparison.Ordinal))
        {
            ushort upper = shape == "PrefixNegative" ? (ushort)0xFEDC : (ushort)0x1234;
            bool small = shape == "PrefixByte";
            Words(0x243C, upper, 0x5600, (ushort)(small ? 0x1400 : 0x3400),
                0x0C82, upper, (ushort)(small ? 0x5680 : 0x8000));
            live = M68kConditionCodeSet.Extend | M68kConditionCodeSet.Carry | M68kConditionCodeSet.Zero;
            mask = 21;
        }
        else switch (shape)
        {
            case "ShiftUpper": Words(0x7400, 0x3400, 0xE98A, 0xE88A, 0xD882); break;
            case "ShiftLower": Words(0x0280, 0xFFFF, 0xFF00, 0xE088, 0xE188, 0xD880); break;
            case "ShiftFlags":
                Words(0x7400, 0x3400, 0xE98A, 0xE88A);
                live &= ~M68kConditionCodeSet.Extend;
                mask = 15;
                break;
            case "KnownExtWord": Words(0x0240, 0x007F, 0xD880, 0x4880, 0xD880); break;
            case "KnownExtLong": Words(0x0280, 0, 0x7FFF, 0xD880, 0x48C0, 0xD880); break;
            case "KnownExtNegative": Words(0x0080, 0xFFFF, 0x8000, 0xD880, 0x48C0, 0xD880); break;
            case "AffineDirect": Words(0x45F0, 0x100F, 0x264A, 0x2430, 0x1013); break;
            case "AffineWrite": Words(0x45F0, 0x100F, 0x264A, 0x3180, 0x1013); break;
            default:
                deadBase = true;
                Words(0x45F0, (ushort)(shape == "AffineWide" ? 0x1081 : 0x100F), 0x264A, 0x43F0);
                switch (shape)
                {
                    case "AffineLoad": Words(0x1013, 0x2411); break;
                    case "AffineStore": Words(0x1013, 0x3280); break;
                    case "AffineNegative": Words(0x10F7, 0x2429, 4); break;
                    case "AffineWide": Words(0x107F, 0x2411); break;
                    default: throw new ArgumentException(shape);
                }
                break;
        }
        bool direct = shape is "AffineDirect" or "AffineWrite";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, live, mask, deadBase,
            sameSize: direct, keepLiteral: direct && target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060);
    }

    [Theory]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "ModWord")]
    [CpuBudget(10, 36, 10, 8, 10, 3, 10, 3, "ModByte")]
    [CpuBudget(8, 32, 8, 7, 8, 2, 8, 2, "ModZero")]
    [CpuBudget(12, 44, 12, 10, 12, 5, 12, 5, "ModStore")]
    [CpuBudget(10, 40, 10, 9, 10, 5, 10, 5, "ModStoreMask")]
    [CpuBudget(6, 32, 6, 7, 6, 3, 6, 3, "ModLogic")]
    [CpuBudget(16, 62, 16, 12, 16, 6, 16, 6, "PathUnsigned")]
    [CpuBudget(16, 62, 16, 12, 16, 6, 16, 6, "PathSigned")]
    [CpuBudget(16, 62, 16, 12, 16, 6, 16, 6, "PathEqual")]
    [CpuBudget(12, 54, 12, 10, 12, 6, 12, 6, "PathReverse")]
    [CpuBudget(14, 54, 14, 11, 14, 5, 14, 5, "PathTaken")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "RotateHalf")]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "RotateCancel")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "RotateGap")]
    [CpuBudget(6, 48, 6, 9, 6, 3, 6, 3, "RotateSwap")]
    [CpuBudget(10, 36, 10, 9, 10, 5, 10, 5, "RotateShift")]
    [CpuBudget(4, 20, 4, 5, 4, 2, 4, 2, "RotateTest")]
    public void ModularPathRotation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        var live = M68kConditionCodeSet.All;
        int mask = 31;
        bool scratch = shape is "ModStore" or "ModStoreMask" or "ModLogic";
        if (shape.StartsWith("Path", StringComparison.Ordinal))
        {
            const string done = "method:path:BB2";
            bool registers = shape == "PathReverse";
            if (registers) Words(0xB081);
            else Words(0x0C80, 0, 200);
            a.EmitBranch(shape switch
            {
                "PathSigned" => M68kCondition.GreaterOrEqual,
                "PathEqual" => M68kCondition.NotEqual,
                _ => M68kCondition.CarryClear
            }, done);
            Words(0xD682); // Clobber flags while preserving the compared operands.
            if (registers) Words(0xB280);
            else Words(0x0C80, 0, 300);
            a.EmitBranch(shape switch
            {
                "PathSigned" => M68kCondition.GreaterThan,
                "PathReverse" => M68kCondition.LowerOrSame,
                "PathTaken" => M68kCondition.CarrySet,
                _ => M68kCondition.CarryClear
            }, done);
            Words(0x9882);
            a.Mark(done);
            Words(0xD880);
        }
        else
        {
            switch (shape)
            {
                case "ModWord": Words(0x0680, 1, 3, 0x0280, 0, 65535); break;
                case "ModByte": Words(0x0480, 0x1234, 0x5605, 0x0280, 0, 255); break;
                case "ModZero": Words(0x0680, 0x1234, 0, 0x0280, 0, 65535); break;
                case "ModStore": Words(0x2200, 0x0681, 0x1234, 0x5678, 0x10C1, 0xD880); break;
                case "ModStoreMask": Words(0x2200, 0x0681, 1, 3, 0x0281, 0, 65535, 0x30C1, 0xD880); break;
                case "ModLogic": Words(0x2200, 0x0A81, 0x1234, 0, 0x30C1, 0xD880); break;
                case "RotateHalf": Words(0xE198, 0xE198, 0xD880); break;
                case "RotateCancel": Words(0xE798, 0xE698, 0xD880); break;
                case "RotateGap": Words(0xE198, 0x2602, 0xE198, 0xD880); break;
                case "RotateSwap": Words(0x4840, 0xE098, 0xD880); break;
                case "RotateShift": Words(0x7400, 0x3400, 0xE18A, 0xE19A, 0xD882); break;
                case "RotateTest":
                    Words(0xE798, 0xE698);
                    live &= ~M68kConditionCodeSet.Carry;
                    mask = 30;
                    break;
                default: throw new ArgumentException(shape);
            }
            if (!scratch && shape.StartsWith("Mod", StringComparison.Ordinal))
            {
                live &= ~M68kConditionCodeSet.Extend;
                mask = 15;
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, live, mask);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("differentOrder")]
    [InlineData("overlap")]
    [InlineData("liveFlags")]
    [InlineData("alternateEntry")]
    [InlineData("bothEdges")]
    public void ModularPathRotationGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            const string done = "method:pathGuard:BB2";
            a.EmitWord(0x0C80);
            a.EmitLong(shape == "differentOrder" ? 0xF0000000u : 200u);
            a.EmitBranch(M68kCondition.CarryClear, shape == "bothEdges" ? "method:pathGuard:BB1" : done);
            a.EmitWord((ushort)(shape == "changed" ? 0xD082 : 0xD682));
            if (shape == "bothEdges") a.Mark("method:pathGuard:BB1");
            if (shape == "alternateEntry") a.Mark("external_entry");
            a.EmitWord(0x0C80);
            a.EmitLong((uint)(shape == "overlap" ? 150 : 300));
            a.EmitBranch(shape == "differentOrder" ? M68kCondition.LessThan : M68kCondition.CarryClear, done);
            if (shape == "liveFlags") a.EmitWord(0x57C3);
            a.EmitWord(0x9882);
            a.Mark(done);
            a.EmitWord(0xD880);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "DeadByte")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "DeadWord")]
    [CpuBudget(8, 36, 8, 7, 8, 4, 8, 4, "DeadAdd")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "DeadAcross")]
    [CpuBudget(14, 50, 14, 12, 14, 6, 14, 6, "DeadBoth")]
    [CpuBudget(12, 36, 12, 9, 12, 4, 12, 4, "LiteralReuse")]
    [CpuBudget(18, 52, 18, 13, 18, 7, 18, 7, "LiteralJoin")]
    [CpuBudget(14, 44, 14, 11, 14, 5, 14, 5, "LiteralSwap")]
    [CpuBudget(14, 46, 14, 10, 14, 5, 14, 5, "LiteralNot")]
    [CpuBudget(16, 52, 16, 11, 16, 6, 16, 6, "LiteralQuick")]
    [CpuBudget(14, 40, 14, 11, 16, 4, 16, 4, "CopySwap")]
    [CpuBudget(14, 42, 14, 10, 16, 4, 16, 4, "CopyNot")]
    [CpuBudget(16, 52, 16, 11, 18, 5, 18, 5, "CopyQuick")]
    [CpuBudget(10, 46, 10, 9, 10, 5, 10, 5, "FallEqual")]
    [CpuBudget(10, 46, 10, 9, 10, 5, 10, 5, "FallUnsigned")]
    [CpuBudget(20, 82, 20, 15, 20, 10, 20, 10, "FallAligned")]
    public void PartialConstantLayout(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        const string join = "method:layout:BB2";
        if (shape.StartsWith("Dead", StringComparison.Ordinal))
        {
            Words((ushort)(shape == "DeadByte" ? 0x1401 : shape == "DeadAdd" ? 0xD441 : 0x3401));
            if (shape is "DeadAcross" or "DeadBoth")
            {
                Words(0x4A80);
                a.EmitBranch(M68kCondition.Equal, join);
                if (shape == "DeadBoth")
                {
                    Words(0x3403);
                    a.EmitBranch(M68kCondition.True, "method:layout:BB3");
                }
                else Words(0xD883);
                a.Mark(join);
            }
            else Words(0xD880);
            Words((ushort)(shape == "DeadByte" ? 0x1400 : 0x3400));
            if (shape == "DeadBoth") a.Mark("method:layout:BB3");
            Words(0xD882);
        }
        else if (shape.StartsWith("Fall", StringComparison.Ordinal))
        {
            void Pair(string suffix, M68kCondition condition)
            {
                a.EmitBranch(condition, "method:layout:BBa" + suffix);
                a.EmitBranch(M68kCondition.True, "method:layout:BBb" + suffix);
                a.Mark("method:layout:BBa" + suffix);
                Words(0xD882);
                a.Mark("method:layout:BBb" + suffix);
            }
            Words(0xB081);
            Pair("1", shape == "FallUnsigned" ? M68kCondition.CarrySet : M68kCondition.Equal);
            if (shape == "FallAligned")
            {
                Words(0x4A80);
                Pair("2", M68kCondition.NotEqual);
                Words(0xD880, 0xD881);
                a.RequestLongAlignment(join);
                a.Mark(join);
            }
            Words(0xD880);
        }
        else
        {
            Words(0x243C, 0x1234, 0x5678, 0x2442);
            // Keep the first literal in D2 until both consumers have read it.
            if (shape is "LiteralSwap" or "LiteralNot" or "LiteralQuick") Words(0xD882);
            if (shape == "LiteralJoin")
            {
                Words(0x4A80);
                a.EmitBranch(M68kCondition.Equal, join);
                Words(0x264A);
                a.Mark(join);
            }
            bool copy = shape.StartsWith("Copy", StringComparison.Ordinal) || shape is "LiteralJoin" or "LiteralReuse";
            Words((ushort)(copy ? 0x263C : 0x243C));
            switch (shape)
            {
                case "LiteralReuse": case "LiteralJoin": Words(0x1234, 0x5678); break;
                case "LiteralSwap": case "CopySwap": Words(0x5678, 0x1234); break;
                case "LiteralNot": case "CopyNot": Words(0xEDCB, 0xA987); break;
                case "LiteralQuick": case "CopyQuick":
                    Words(0x1234, 0x567B, (ushort)(copy ? 0xD883 : 0xD882));
                    break;
                default: throw new ArgumentException(shape);
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31,
            keepLiteral: shape.StartsWith("Copy", StringComparison.Ordinal) &&
                target is M68kCpuTarget.M68040 or M68kCpuTarget.M68060);
    }

    [Theory]
    [InlineData("partialRead")]
    [InlineData("liveFlags")]
    [InlineData("oneArm")]
    [InlineData("literalClobber")]
    [InlineData("quickExtend")]
    [InlineData("branchEntry")]
    [InlineData("singleAligned")]
    public void PartialConstantLayoutGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            void Words(params ushort[] words)
            {
                foreach (ushort word in words) a.EmitWord(word);
            }
            const string done = "method:reject:BB2";
            switch (shape)
            {
                case "partialRead": Words(0x3401, 0xD882, 0x3400); break;
                case "liveFlags": Words(0x1401, 0x57C4, 0x1400); break;
                case "oneArm":
                    Words(0x3401, 0x4A80);
                    a.EmitBranch(M68kCondition.Equal, done);
                    Words(0x3400);
                    a.Mark(done);
                    Words(0xD882);
                    break;
                case "literalClobber":
                    Words(0x243C, 0x1234, 0x5678, 0x2442, 0x1400, 0x263C, 0x1234, 0x5678);
                    break;
                case "quickExtend":
                    Words(0x243C, 0x1234, 0x5678, 0x2442, 0xD882, 0x243C, 0x1234, 0x567B);
                    break;
                default:
                    Words(0xB081);
                    a.EmitBranch(M68kCondition.Equal, "method:reject:BB1");
                    if (shape == "branchEntry") a.Mark("external_entry");
                    a.EmitBranch(M68kCondition.True, done);
                    a.Mark("method:reject:BB1");
                    Words(0xD882);
                    a.Mark(done);
                    Words(0xD880, 0xD881);
                    if (shape == "singleAligned")
                    {
                        a.RequestLongAlignment("loop");
                        a.Mark("loop");
                    }
                    break;
            }
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(14, 52, 14, 13, 14, 6, 14, 6, "JoinLoad")]
    [CpuBudget(14, 48, 14, 12, 14, 6, 14, 6, "JoinStore")]
    [CpuBudget(20, 58, 20, 15, 20, 6, 20, 6, "JoinPaths")]
    [CpuBudget(14, 56, 14, 15, 14, 6, 14, 6, "JoinIndex")]
    [CpuBudget(16, 64, 16, 16, 16, 7, 16, 7, "JoinPost")]
    [CpuBudget(16, 66, 16, 17, 16, 7, 16, 7, "JoinPre")]
    [CpuBudget(12, 46, 12, 9, 12, 4, 12, 4, "RangeHole")]
    [CpuBudget(14, 54, 14, 10, 14, 5, 14, 5, "RangeUpper")]
    [CpuBudget(12, 46, 12, 9, 12, 4, 12, 4, "RangeLower")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "RangeSign")]
    [CpuBudget(12, 48, 12, 9, 12, 4, 12, 4, "RangeMask")]
    [CpuBudget(24, 68, 24, 15, 24, 7, 24, 7, "RangeJoin")]
    [CpuBudget(4, 24, 4, 6, 4, 2, 4, 2, "DynamicSet")]
    [CpuBudget(4, 26, 4, 6, 4, 2, 4, 2, "DynamicClear")]
    [CpuBudget(4, 24, 4, 6, 4, 2, 4, 2, "DynamicToggle")]
    [CpuBudget(4, 22, 4, 6, 4, 2, 4, 2, "DynamicRepeat")]
    [CpuBudget(6, 28, 6, 7, 6, 3, 6, 3, "DynamicMask")]
    public void AffineRangeBits(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        const string join = "method:affine:BB2", other = "method:affine:BB1", end = "method:affine:BB3";
        bool scratch = shape == "DynamicMask";
        if (shape.StartsWith("Join", StringComparison.Ordinal))
        {
            if (shape == "JoinPaths")
            {
                Words(0x4A80);
                a.EmitBranch(M68kCondition.Equal, other);
                Words(0x45E8, 12); // LEA 12(A0),A2
                a.EmitBranch(M68kCondition.True, join);
                a.Mark(other);
                Words(0x2448, 0xD4FC, 12); // MOVEA.L A0,A2 / ADDA.W #12,A2
            }
            else
            {
                if (shape == "JoinIndex") Words(0x45F0, 0x100F);
                else Words(0x45E8, 12);
                if (shape == "JoinPost") Words(0x261A);
                if (shape == "JoinPre") Words(0x2622);
                Words(0x4A80);
                a.EmitBranch(M68kCondition.Equal, join);
                Words(0x284B);
            }
            a.Mark(join);
            switch (shape)
            {
                case "JoinIndex": Words(0x2430, 0x100F); break;
                case "JoinStore": Words(0x3140, 12); break;
                case "JoinPost": Words(0x2428, 16); break;
                case "JoinPre": Words(0x2428, 8); break;
                default: Words(0x2428, 12); break;
            }
        }
        else if (shape.StartsWith("Range", StringComparison.Ordinal))
        {
            if (shape == "RangeMask") Words(0x0280, 0, 127, 0x5680, 0x0280, 0, 255);
            else
            {
                switch (shape)
                {
                    case "RangeHole": Words(0x0280, 0x7FFF, 0xFF0F, 0x0C80, 0, 0x1234); break;
                    case "RangeUpper": Words(0x0280, 0, 255, 0x5080, 0x0C80, 0, 300); break;
                    case "RangeLower": Words(0x0080, 0xC000, 0x1000, 0x0C80, 0x8000, 0); break;
                    case "RangeSign": Words(0x0280, 0x3FFF, 0xFFFF, 0xD880, 0x4A80); break;
                    case "RangeJoin":
                        Words(0x4A80);
                        a.EmitBranch(M68kCondition.Equal, other);
                        Words(0x0280, 0, 0x3FF);
                        a.EmitBranch(M68kCondition.True, join);
                        a.Mark(other);
                        Words(0x0280, 0, 0x7FF);
                        a.Mark(join);
                        Words(0x0C80, 0, 3000);
                        break;
                    default: throw new ArgumentException(shape);
                }
                a.EmitBranch(shape switch
                {
                    "RangeHole" => M68kCondition.Equal,
                    "RangeLower" => M68kCondition.CarrySet,
                    "RangeSign" => M68kCondition.Plus,
                    _ => M68kCondition.CarryClear
                }, end);
                Words(0x4480);
                a.Mark(end);
            }
            Words(0xD880);
        }
        else
        {
            switch (shape)
            {
                case "DynamicSet": case "DynamicClear":
                    Words(0x0101); // BTST D0,D1
                    a.EmitBranch(shape == "DynamicSet" ? M68kCondition.NotEqual : M68kCondition.Equal, end);
                    Words((ushort)(shape == "DynamicSet" ? 0x01C1 : 0x0181));
                    a.Mark(end);
                    break;
                case "DynamicToggle": Words(0x0101, 0x0141); break;
                case "DynamicRepeat": Words(0x0101, 0x0101); break;
                case "DynamicMask": Words(0x2200, 0x0281, 0, 31, 0x03C2); break;
                default: throw new ArgumentException(shape);
            }
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch,
            scratch ? M68kConditionCodeSet.Zero | M68kConditionCodeSet.Extend : M68kConditionCodeSet.All,
            scratch ? 20 : 31);
    }

    [Theory]
    [InlineData("changedBase")]
    [InlineData("changedHolder")]
    [InlineData("changedIndex")]
    [InlineData("disagree")]
    [InlineData("external")]
    [InlineData("wrap")]
    [InlineData("possible")]
    [InlineData("liveCompare")]
    [InlineData("indexLive")]
    [InlineData("alias")]
    [InlineData("wrongBit")]
    [InlineData("wrongCondition")]
    [InlineData("updateEntry")]
    public void AffineRangeBitsGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            void Words(params ushort[] words)
            {
                foreach (ushort word in words) a.EmitWord(word);
            }
            const string join = "method:reject:BB2";
            switch (shape)
            {
                case "changedBase": case "changedHolder": case "changedIndex": case "external":
                    if (shape == "changedIndex") Words(0x45F0, 0x100F);
                    else Words(0x45E8, 12);
                    Words(0x4A80);
                    a.EmitBranch(M68kCondition.Equal, join);
                    switch (shape)
                    {
                        case "changedBase": Words(0x5888); break;
                        case "changedHolder": Words(0x588A); break;
                        case "changedIndex": Words(0xD280); break;
                        default: Words(0x284B); break;
                    }
                    a.Mark(join);
                    if (shape == "external") a.Mark("external_entry");
                    if (shape == "changedIndex") Words(0x2430, 0x100F);
                    else Words(0x2428, 12);
                    break;
                case "indexLive": Words(0x0281, 0, 31, 0x03C2); break;
                case "alias": Words(0x0281, 0, 31, 0x0301); break;
                case "wrongBit": case "wrongCondition": case "updateEntry":
                    Words(0x0101);
                    a.EmitBranch(shape == "wrongCondition" ? M68kCondition.Equal : M68kCondition.NotEqual, join);
                    if (shape == "updateEntry") a.Mark("external_entry");
                    Words((ushort)(shape == "wrongBit" ? 0x05C1 : 0x01C1));
                    a.Mark(join);
                    break;
                default:
                    if (shape == "wrap") Words(0x0080, 0xF000, 0x1000, 0x5080);
                    else Words(0x0280, 0x7FFF, 0xFF0F);
                    if (shape == "disagree")
                    {
                        a.EmitBranch(M68kCondition.Equal, "method:reject:BB1");
                        Words(0x2001);
                        a.Mark("method:reject:BB1");
                    }
                    Words(0x0C80, 0, (ushort)(shape == "possible" ? 0x1204 : 0x1234));
                    a.EmitBranch(shape == "wrap" ? M68kCondition.CarrySet : M68kCondition.Equal, join);
                    if (shape == "liveCompare") Words(0x55C1);
                    Words(0x4480);
                    a.Mark(join);
                    Words(0xD880);
                    break;
            }
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(before, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [CpuBudget(12, 54, 10, 9, 10, 5, 10, 5, "SubtractLong")]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "SubtractSigned")]
    [CpuBudget(10, 44, 10, 9, 10, 5, 10, 5, "SubtractByte")]
    [CpuBudget(22, 74, 16, 12, 16, 6, 16, 6, "SubtractLiteral")]
    [CpuBudget(12, 48, 12, 10, 12, 6, 12, 6, "SubtractQuick")]
    [CpuBudget(12, 52, 12, 10, 12, 6, 12, 6, "SubtractQuickLong")]
    [CpuBudget(14, 58, 12, 10, 12, 6, 12, 6, "SubtractCopy")]
    [CpuBudget(12, 52, 12, 13, 12, 6, 12, 6, "UpperByte")]
    [CpuBudget(12, 52, 12, 13, 12, 6, 12, 6, "UpperWord")]
    [CpuBudget(12, 52, 12, 13, 12, 6, 12, 6, "UpperOnes")]
    [CpuBudget(18, 68, 18, 17, 18, 9, 18, 9, "UpperJoin")]
    [CpuBudget(12, 50, 12, 10, 12, 5, 12, 5, "ExtractBranch")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "ExtractBoolean")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "ExtractLeft")]
    [CpuBudget(10, 40, 10, 9, 10, 4, 10, 4, "ExtractRotate")]
    [CpuBudget(8, 34, 8, 8, 8, 4, 8, 4, "ExtractSign")]
    [CpuBudget(12, 48, 12, 11, 14, 5, 14, 5, "ExtractDynamic")]
    public void CompareUpperExtract(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }
        const string join = "method:fuse:BB2";
        bool scratch = !shape.StartsWith("Upper", StringComparison.Ordinal);
        if (shape.StartsWith("Subtract", StringComparison.Ordinal))
        {
            switch (shape)
            {
                case "SubtractLong": Words(0xB280); break; // CMP.L D0,D1
                case "SubtractSigned": Words(0xB240); break;
                case "SubtractByte": Words(0xB200); break;
                case "SubtractLiteral": Words(0x2200, 0x0C81, 0, 200); break;
                case "SubtractQuick": Words(0x2200, 0x0C41, 8); break;
                case "SubtractQuickLong": Words(0x2200, 0x0C81, 0, 8); break;
                case "SubtractCopy": Words(0x2200, 0xB082); break;
                default: throw new ArgumentException(shape);
            }
            a.EmitBranch(shape == "SubtractSigned" ? M68kCondition.GreaterThan : M68kCondition.CarrySet, join);
            switch (shape)
            {
                case "SubtractLong": Words(0x9280); break;
                case "SubtractSigned": Words(0x9240); break;
                case "SubtractByte": Words(0x9200); break;
                case "SubtractLiteral": Words(0x0481, 0, 200); break;
                case "SubtractQuick": Words(0x5141); break;
                case "SubtractQuickLong": Words(0x5181); break;
                case "SubtractCopy": Words(0x9282); break;
            }
            Words(0xD881); // ADD.L D1,D4 observes the entire result
            a.Mark(join);
            Words(0xD880); // overwrite X on both paths
        }
        else if (!scratch)
        {
            ushort init = (ushort)(shape == "UpperOnes" ? 0x74FF : 0x7400);
            ushort load = (ushort)(shape == "UpperWord" ? 0x3418 : 0x1418);
            Words(init, load, 0xD882); // MOVE.x (A0)+,D2 / ADD.L D2,D4
            if (shape == "UpperJoin")
            {
                Words(0x4A80);
                a.EmitBranch(M68kCondition.Equal, join);
                Words(0x284B);
                a.Mark(join);
            }
            Words(init, load, 0xD682);
        }
        else
        {
            switch (shape)
            {
                case "ExtractBranch": Words(0x2200, 0xEA89, 0x0281, 0, 1); break;
                case "ExtractBoolean": Words(0x2200, 0xE689, 0x0241, 0x10); break;
                case "ExtractLeft": Words(0x2200, 0xE789, 0x0281, 0, 0x40); break;
                case "ExtractRotate": Words(0x2200, 0xE759, 0x0241, 2); break;
                case "ExtractSign": Words(0x2200, 0xE601, 0x0201, 0x80); break;
                case "ExtractDynamic":
                    Words(0x0280, 0, 31, 0x2202, 0xE0A9, 0x0281, 0, 1);
                    break;
                default: throw new ArgumentException(shape);
            }
            if (shape == "ExtractBranch")
            {
                a.EmitBranch(M68kCondition.NotEqual, join);
                Words(0x9882);
                a.Mark(join);
            }
            else Words(0x56C4); // SNE D4
            Words(0xD880);
        }
        bool keepCompare = target == M68kCpuTarget.M68000 &&
            shape is "SubtractLong" or "SubtractLiteral" or "SubtractCopy";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, scratch, M68kConditionCodeSet.All, 31,
            keepLiteral: keepCompare);
    }

    [Theory]
    [InlineData("destLive")]
    [InlineData("extendLive")]
    [InlineData("differentSource")]
    [InlineData("subtractEntry")]
    [InlineData("differentLiteral")]
    [InlineData("upperChanged")]
    [InlineData("upperEntry")]
    [InlineData("upperIndex")]
    [InlineData("shiftLive")]
    [InlineData("shiftFlags")]
    [InlineData("unknownCount")]
    [InlineData("multiBit")]
    [InlineData("shiftEntry")]
    public void CompareUpperExtractGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            void Words(params ushort[] words)
            {
                foreach (ushort word in words) a.EmitWord(word);
            }
            const string join = "method:fuse:BB2";
            bool scratch = shape is not ("destLive" or "shiftLive");
            var live = M68kConditionCodeSet.All;
            switch (shape)
            {
                case "upperChanged": case "upperEntry": case "upperIndex":
                    Words(0x7400, 0x1418, 0xD882);
                    if (shape == "upperChanged")
                    {
                        a.EmitBranch(M68kCondition.Equal, join);
                        Words(0xD480);
                        a.Mark(join);
                        Words(0xB585); // Observe the changed D2 before the next zero extension.
                    }
                    if (shape == "upperEntry") a.Mark("external_entry");
                    Words(0x7400);
                    if (shape == "upperIndex") Words(0x1430, 0x2800); // (A0,D2.L),D2
                    else Words(0x1418);
                    Words(0xD682);
                    break;
                case "shiftLive": case "shiftFlags": case "unknownCount": case "multiBit": case "shiftEntry":
                    Words((ushort)(shape == "unknownCount" ? 0xE0A9 : 0xEA89));
                    if (shape == "shiftEntry") a.Mark("external_entry");
                    Words(0x0281, 0, (ushort)(shape == "multiBit" ? 3 : 1));
                    if (shape != "shiftFlags") live = M68kConditionCodeSet.Zero;
                    break;
                default:
                    if (shape == "differentLiteral") Words(0x0C41, 200);
                    else Words(0xB240);
                    a.EmitBranch(M68kCondition.CarrySet, join);
                    if (shape == "subtractEntry") a.Mark("external_entry");
                    if (shape == "differentLiteral") Words(0x0441, 201);
                    else Words((ushort)(shape == "differentSource" ? 0x9242 : 0x9240));
                    Words(0xD881);
                    a.Mark(join);
                    if (shape != "extendLive") Words(0xD880);
                    break;
            }
            a.SetInstructionEffects(a.Offset, new((ushort)(scratch ? 253 : 255), 0, 127, 128, live,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            // The mask still needs the shifted value. A word shift
            // supplies all its input bits while saving two cycles.
            if (target == M68kCpuTarget.M68000 && shape is "shiftLive" or "shiftEntry" or "multiBit")
                before[1] = 0x49; // LSR.W #5,D1
            var linked = a.Link(0x10000, new Dictionary<string, uint>());
            if (shape == "shiftEntry") Assert.Equal(2, linked.Labels["external_entry"]);
            if (target == M68kCpuTarget.M68020 && shape is "shiftLive" or "multiBit")
            {
                // Both cases forbid a bit test. BFEXTU supplies the value and
                // tests the whole field, including the second bit of mask 3.
                byte field = shape == "multiBit" ? (byte)0x42 : (byte)0x81;
                Assert.Equal(new byte[] { 0xE9, 0xC1, 0x16, field, 0x4E, 0x75 }, linked.Bytes);
                var bus = new TraceBus();
                foreach (uint value in new uint[] { 0, 0x1F, 0x20, 0x40, 0x60, 0xFFFFFF80, uint.MaxValue })
                {
                    // MOVE.L D0,D1 supplies each test value to both sequences.
                    var old = Execute([0x22, 0, .. before], M68kCpuModel.M68020, 128, 31, value, bus);
                    var result = Execute([0x22, 0, .. linked.Bytes], M68kCpuModel.M68020, 128, 31, value, bus);
                    Assert.Equal(old.Registers, result.Registers);
                    Assert.Equal(old.Flags & 4, result.Flags & 4);
                    Assert.True(result.Cycles <= old.Cycles);
                }
            }
            else Assert.Equal(before, linked.Bytes);
        }
    }

    [Theory]
    [CpuBudget(12, 44, 12, 13, 12, 5, 12, 5, "PackSwap")]
    [CpuBudget(14, 48, 14, 14, 14, 6, 14, 6, "PackFlags")]
    [CpuBudget(8, 32, 8, 9, 8, 3, 8, 3, "PackCount")]
    [CpuBudget(12, 44, 12, 13, 12, 5, 12, 5, "PackShift")]
    [CpuBudget(10, 40, 10, 13, 10, 5, 10, 5, "PackPost")]
    [CpuBudget(10, 42, 10, 14, 10, 5, 10, 5, "PackPre")]
    [CpuBudget(12, 44, 12, 13, 12, 5, 12, 5, "PackAdd")]
    [CpuBudget(12, 44, 12, 13, 12, 5, 12, 5, "PackXor")]
    [CpuBudget(10, 36, 10, 11, 10, 5, 10, 5, "PackReg")]
    [CpuBudget(10, 36, 10, 10, 10, 4, 10, 4, "PackCountFlags")]
    [CpuBudget(14, 48, 14, 14, 14, 6, 14, 6, "PackShiftFlags")]
    public void PackWordPair(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        void Words(params ushort[] words)
        {
            foreach (ushort word in words) a.EmitWord(word);
        }

        bool counted = shape is "PackCount" or "PackCountFlags";
        bool shifted = shape is "PackShift" or "PackShiftFlags";
        if (!counted) Words(0x7000, 0x3010); // MOVEQ #0,D0 / MOVE.W (A0),D0
        Words(0x2200);
        if (counted) Words(0x7010, shape == "PackCountFlags" ? (ushort)0xE1A1 : (ushort)0xE1A9);
        else if (shifted) Words(0xE189, 0xE189);
        else Words(0x4841, 0x4241);
        switch (shape)
        {
            case "PackPost": Words(0x3018); break;
            case "PackPre": Words(0x3020); break;
            case "PackReg": Words(0x3002); break;
            default: Words(0x3028, 6); break;
        }
        Words(shape switch { "PackAdd" => (ushort)0xD081, "PackXor" => (ushort)0xB380, _ => (ushort)0x8081 });
        bool flags = shape is "PackFlags" or "PackCountFlags" or "PackShiftFlags";
        var live = flags ? M68kConditionCodeSet.All : M68kConditionCodeSet.None;
        if (counted || shifted) live &= ~M68kConditionCodeSet.Extend;
        int mask = flags ? 31 : 0;
        if (counted || shifted) mask &= ~16;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, live, mask);
    }

    [Theory]
    [InlineData("unknownHigh")]
    [InlineData("tempLive")]
    [InlineData("addExtend")]
    [InlineData("shiftExtend")]
    [InlineData("entry")]
    [InlineData("indexed")]
    [InlineData("tempAsLow")]
    public void PackWordPairGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            void Words(params ushort[] words)
            {
                foreach (ushort word in words) a.EmitWord(word);
            }
            if (shape != "unknownHigh") Words(0x7000, 0x3010);
            Words(0x2200);
            if (shape == "shiftExtend") Words(0x7010, 0xE1A9);
            else Words(0x4841, 0x4241);
            if (shape == "entry") a.Mark("external_entry");
            if (shape == "indexed") Words(0x3030, 0x1000); // MOVE.W (A0,D1.W),D0
            else if (shape == "tempAsLow") Words(0x3001);
            else Words(0x3028, 6);
            a.EmitWord(shape == "addExtend" ? (ushort)0xD081 : (ushort)0x8081);
            var model = Enum.Parse<M68kCpuModel>(target.ToString());
            CheckRegisterSequence(a, target, model, 20, 200, shape, shape != "tempLive",
                M68kConditionCodeSet.All, 31, keepLiteral: true);
        }
    }

    [Theory]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "SignedOne")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "SignedMinusOne")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "UnsignedOne")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "WordOne")]
    [CpuBudget(6, 26, 6, 7, 6, 3, 6, 3, "ByteMinusOne")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "BoundBranch")]
    public void QuickBoundary(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool negative = shape is "SignedMinusOne" or "ByteMinusOne";
        a.EmitWord(negative ? (ushort)0x72FF : (ushort)0x7201);
        a.EmitWord(shape switch { "WordOne" => (ushort)0xB041, "ByteMinusOne" => (ushort)0xB001, _ => (ushort)0xB081 });
        if (shape == "BoundBranch")
        {
            a.EmitBranch(M68kCondition.LessThan, "method:bound:BB1");
            a.EmitWord(0x2400);
            a.Mark("method:bound:BB1");
        }
        else
        {
            int cond = negative ? 14 : shape == "UnsignedOne" ? 5 : 12;
            a.EmitWord((ushort)(0x50C2 | cond << 8)); // Scc D2
        }
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, true, M68kConditionCodeSet.Extend, 16);
    }

    [Theory]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "live")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "flags")]
    [CpuBudget(8, 32, 8, 8, 8, 4, 8, 4, "entry")]
    [CpuBudget(8, 30, 8, 8, 8, 4, 8, 4, "useEntry")]
    public void QuickBoundaryGuards(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x7201);
        if (shape == "entry") a.Mark("external_compare");
        // A word comparison isolates this rewrite from the separate
        // long CMPI selection on the 68040 and 68060.
        a.EmitWord(shape is "flags" or "useEntry" ? (ushort)0xB041 : (ushort)0xB081);
        if (shape == "useEntry") a.Mark("external_use");
        a.EmitWord(0x5DC2);
        var live = shape == "flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.Extend;
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, shape != "live",
            live, shape == "flags" ? 31 : 16, keepLiteral: true);
    }

    [Theory]
    [CpuBudget(12, 88, 12, 20, 12, 12, 12, 12, "Fixed")]
    [CpuBudget(18, 98, 18, 21, 18, 15, 18, 15, "Replaced")]
    [CpuBudget(16, 38, 16, 10, 16, 5, 16, 5, "Zero")]
    [CpuBudget(16, 38, 16, 10, 16, 5, 16, 5, "Negative")]
    [CpuBudget(14, 112, 14, 23, 14, 15, 14, 15, "BodyEntry")]
    [CpuBudget(16, 152, 16, 34, 16, 20, 16, 20, "External")]
    [CpuBudget(16, 3328, 16, 896, 16, 512, 16, 512, "LiveFlags")]
    public void PositiveCountdown(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string head = "method:counter:BB1", exit = "method:counter:BB3";
        var a = new M68kAssembler();
        a.EmitWord(shape switch // MOVEQ #seed,D4
        {
            "LiveFlags" => (ushort)0x787F,
            "Zero" => (ushort)0x7800,
            "Negative" => (ushort)0x78FF,
            _ => (ushort)0x7803
        });
        a.Mark(head);
        if (shape == "External") a.Mark("external_test");
        a.EmitWord(0x4A84); // TST.L D4
        a.EmitBranch(M68kCondition.LessOrEqual, exit);
        a.Mark("method:counter:BB2");
        if (shape == "BodyEntry") a.Mark("external_body");
        if (shape == "LiveFlags") a.EmitWord(0x55C2); // SCS D2
        a.EmitWord(0xD684); // ADD.L D4,D3
        if (shape == "Replaced")
        {
            // INT_MIN - 1 wraps to INT_MAX. The next comparison must
            // use the signed result, even if SUBQ reported overflow.
            a.EmitWord(0x2800); // MOVE.L D0,D4
            a.EmitWord(0x7000); // MOVEQ #0,D0
        }
        a.EmitWord(0x5384); // SUBQ.L #1,D4
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        if (shape == "LiveFlags") a.EmitWord(0x59C1); // SVS D1
        a.EmitWord(0x2003); // MOVE.L D3,D0
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: shape is "Zero" or "Negative" or "External");
        if (shape is "BodyEntry" or "Replaced")
            Assert.Contains("53844A846E", Convert.ToHexString(code), StringComparison.Ordinal); // SUBQ / TST / BGT
        if (shape is "Fixed" or "LiveFlags")
            Assert.Contains(target == M68kCpuTarget.M68000 ? "534466" : "538466",
                Convert.ToHexString(code), StringComparison.Ordinal); // SUBQ.W/L / BNE
    }

    [Theory]
    [CpuBudget(20, 212, 20, 50, 20, 22, 20, 22, "PreservedCall")]
    [CpuBudget(24, 176, 24, 40, 24, 20, 24, 20, "ClobberedCall")]
    [CpuBudget(24, 176, 24, 40, 24, 20, 24, 20, "OpaqueCall")]
    public void CountdownAcrossCall(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        const string entry = "method:caller:BB0", head = "method:caller:BB1", exit = "method:caller:BB3";
        bool preserved = shape == "PreservedCall";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark("helper");
        if (!preserved) a.EmitWord(0x2800); // MOVE.L D0,D4, including INT_MIN
        a.EmitWord(0x7000); // MOVEQ #0,D0
        a.EmitWord(0x4E75);
        a.Mark(entry);
        a.EmitWord(0x7803); // MOVEQ #3,D4
        a.Mark(head);
        a.EmitWord(0x4A84); // TST.L D4
        a.EmitBranch(M68kCondition.LessOrEqual, exit);
        a.Mark("method:caller:BB2");
        a.EmitWord(0xD684); // ADD.L D4,D3
        if (shape != "OpaqueCall")
        {
            a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(
                0xFF, preserved ? (ushort)1 : (ushort)17, 0xFF, 0,
                M68kConditionCodeSet.None, M68kConditionCodeSet.All,
                M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        }
        a.EmitBsr("helper");
        a.EmitWord(0x5384); // SUBQ.L #1,D4
        a.EmitBranch(M68kCondition.True, head);
        a.Mark(exit);
        a.EmitWord(0x2003); // MOVE.L D3,D0
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31);
        var decrement = target == M68kCpuTarget.M68000 ? "534466" : "538466";
        Assert.Contains(preserved ? decrement : "53844A846E", Convert.ToHexString(code), StringComparison.Ordinal);
    }

    [Theory]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "FlagAddress")]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "FlagData")]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "FlagQuick")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "FlagByte")]
    [CpuBudget(6, 28, 6, 8, 6, 3, 6, 3, "FlagWord")]
    [CpuBudget(8, 32, 8, 9, 8, 4, 8, 4, "FlagDependency")]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "FlagWidth")]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "FlagCopyEntry")]
    [CpuBudget(8, 36, 8, 9, 8, 4, 8, 4, "FlagTestEntry")]
    [CpuBudget(6, 32, 6, 8, 6, 3, 6, 3, "FlagLoadEntry")]
    public void ScheduleTestedLoad(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        bool narrow = shape is "FlagByte" or "FlagDependency";
        bool word = shape == "FlagWord";
        if (shape == "FlagLoadEntry") a.Mark("external_load");
        a.EmitWord(narrow ? (ushort)0x1210 : word ? (ushort)0x3210 : (ushort)0x2210); // MOVE (A0),D1
        if (shape == "FlagCopyEntry") a.Mark("external_copy");
        a.EmitWord(shape switch
        {
            "FlagDependency" => (ushort)0x2001, // MOVE.L D1,D0
            "FlagData" => (ushort)0x2002,
            "FlagQuick" => (ushort)0x70FF,
            _ => (ushort)0x2009 // MOVE.L A1,D0
        });
        if (shape == "FlagTestEntry") a.Mark("external_test");
        a.EmitWord(narrow ? (ushort)0x4A01 : word || shape == "FlagWidth" ? (ushort)0x4A41 : (ushort)0x4A81);
        bool guard = shape is "FlagDependency" or "FlagWidth" or "FlagTestEntry" or "FlagCopyEntry";
        CheckRegisterSequence(a, target, model, bytes, cycles, shape, false, M68kConditionCodeSet.All, 31, keepLiteral: guard);
    }

    [Theory]
    [CpuBudget(4, 24, 4, 5, 4, 2, 4, 2, "AddResult")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "SubResult")]
    [CpuBudget(6, 28, 6, 6, 6, 3, 6, 3, "CarryResult")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "PreserveX")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LiveSource")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "LiveAddress")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "OtherEntry")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "ResultEntry")]
    [CpuBudget(8, 32, 8, 7, 8, 4, 8, 4, "NarrowSource")]
    public void AddressResult(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2241); // MOVEA.L D1,A1
        if (shape == "OtherEntry") a.Mark("external_operation");
        a.EmitWord(shape switch
        {
            "AddResult" or "CarryResult" => (ushort)0xD3C0, // ADDA.L D0,A1
            "NarrowSource" => (ushort)0x92C0, // SUBA.W D0,A1
            _ => (ushort)0x93C0 // SUBA.L D0,A1
        });
        if (shape == "ResultEntry") a.Mark("external_result");
        a.EmitWord(0x2009); // MOVE.L A1,D0
        bool guard = shape is not ("AddResult" or "SubResult" or "CarryResult");
        int mask = shape switch { "PreserveX" => 31, "AddResult" => 12, _ => 15 };
        var live = shape switch
        {
            "PreserveX" => M68kConditionCodeSet.All,
            "AddResult" => M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero,
            _ => M68kConditionCodeSet.All & ~M68kConditionCodeSet.Extend
        };
        CheckRegisterSequence(a, target, model, bytes, cycles, shape,
            shape is not ("LiveSource" or "AddResult"), live, mask,
            deadBase: shape != "LiveAddress", keepLiteral: guard);
    }

    private byte[] CheckRegisterSequence(M68kAssembler a, M68kCpuTarget target, M68kCpuModel model,
        int bytes, int cycles, string shape, bool scratch, M68kConditionCodeSet live, int mask, bool deadBase = false, bool sameSize = false,
        bool keepLiteral = false, int deadData = 0, IReadOnlyDictionary<string, uint>? symbols = null, uint[]? extra = null,
        string? method = null, M68kPeepholeOptimizationMode mode = M68kPeepholeOptimizationMode.FixedPoint)
    {
        if (scratch) deadData |= 2;
        a.SetInstructionEffects(a.Offset, new((ushort)(255 & ~deadData), 0, (ushort)(deadBase ? 125 : 127), 128, live,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        if (method != null) a.Mark(method + ":end");
        symbols ??= new Dictionary<string, uint>();
        var before = a.Link(0x10000, symbols).Bytes;
        a.OptimizeForCpu(target, peepholeOptimization: mode);
        var code = a.Link(0x10000, symbols).Bytes;
        long peak = 0, prior = 0;
        var bus = new TraceBus();
        foreach (uint value in new uint[] { 0, 1, 2, 3, 127, 128, 199, 200, 201, 255, 0x7FFF, 0x8000, 0xA5550002, 0x7FFFFFFF, 0x80000000, 0xA5550001, 0xFFFFFFFD, uint.MaxValue }.Concat(extra ?? []))
        {
            ushort flags = (ushort)(value & 31);
            var original = Execute(before, model, 128, flags, value, bus);
            var result = Execute(code, model, 128, flags, value, bus);
            for (int i = 0; i < original.Registers.Length; i++)
                if ((i >= 8 || (deadData & (1 << i)) == 0) && (!deadBase || i != 9)) Assert.Equal(original.Registers[i], result.Registers[i]);
            Assert.Equal(original.Flags & mask, result.Flags & mask);
            if (!original.Accesses.AsSpan().SequenceEqual(result.Accesses)) Assert.Equal(original.Accesses, result.Accesses);
            if (!original.Memory.AsSpan().SequenceEqual(result.Memory)) Assert.Equal(original.Memory, result.Memory);
            Assert.True(result.Cycles <= original.Cycles);
            prior = Math.Max(prior, original.Cycles);
            peak = Math.Max(peak, result.Cycles);
        }
        output.WriteLine($"BENCH {target} {shape} {code.Length} {peak} {before.Length} {prior} {Convert.ToHexString(code)}");
        if (keepLiteral) Assert.Equal(before, code);
        else if (sameSize)
        {
            Assert.Equal(before.Length, code.Length);
            Assert.True(peak < prior);
        }
        else Assert.True(code.Length < before.Length);
        Assert.InRange(code.Length, 1, bytes);
        Assert.InRange(peak, 1, cycles);
        return code;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReversedComparisonRequiresConsistentIncomingFlags(bool clobberZero)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            a.EmitWord(0xB081); // CMP.L D1,D0
            a.EmitBranch(M68kCondition.GreaterThan, "method:incoming:BB2");
            if (clobberZero)
            {
                a.EmitWord(0x0803); // BTST changes Z, needed by the reversed HI
                a.EmitWord(0);
            }
            else a.EmitWord(0xB280); // opposite orientation on this path
            a.EmitWord((ushort)(clobberZero ? 0x57C3 : 0x5BC3)); // SEQ or SMI keeps the producer live
            a.Mark("method:incoming:BB2");
            a.EmitWord(0xB280);
            a.EmitWord(0x55C2); // SCS D2
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.None,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.EndsWith("B28055C24E75", Convert.ToHexString(code));
        }
    }

    [Fact]
    public void ValueEditsCannotPairAcrossAlignedHeaders()
    {
        var a = new M68kAssembler();
        foreach (ushort word in new ushort[] { 0x2400, 0x9882, 0x3400, 0x9842 }) a.EmitWord(word);
        a.RequestLongAlignment("method:split:BB1");
        a.Mark("method:split:BB1");
        a.EmitWord(0x1400);
        a.EmitWord(0xD802);
        a.RequestLongAlignment("method:split:BB2");
        a.Mark("method:split:BB2");
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.Equal("24009882340098421400D8024E75", Convert.ToHexString(code));
    }

    [Fact]
    public void PhysicalValuesKeepAWordBeforeAligned68020Header()
    {
        var a = new M68kAssembler();
        a.EmitWord(0x2400); // MOVE.L D0,D2
        a.EmitWord(0x9882); // SUB.L D2,D4
        a.EmitWord(0x2400); // Removing this would leave a padding NOP.
        a.EmitWord(0xD882);
        const string header = "method:aligned:BB1";
        a.RequestLongAlignment(header);
        a.Mark(header);
        a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
            M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
        a.EmitWord(0x4E75);
        a.OptimizeForCpu(M68kCpuTarget.M68020);
        a.ApplyRequestedAlignments();
        var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
        Assert.Equal("240098822400D8824E75", Convert.ToHexString(code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PhysicalValuesMustAgreeOnBothPaths(bool literal)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            if (literal)
            {
                a.EmitWord(0x243C);
                a.EmitLong(0x12345678);
            }
            else a.EmitWord(0x2400);
            a.EmitWord(0x9882);
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, "method:split:BB2");
            a.EmitWord(0x1403); // MOVE.B D3,D2 on just one edge
            a.EmitWord(0x9882);
            a.Mark("method:split:BB2");
            if (literal)
            {
                a.EmitWord(0x0A80);
                a.EmitLong(0x12345678);
            }
            else a.EmitWord(0x2400);
            a.EmitWord(0x9882);
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            a.OptimizeForCpu(target);
            var code = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            Assert.EndsWith(literal ? "0A801234567898824E75" : "240098824E75", Convert.ToHexString(code));
        }
    }

    [Theory]
    [InlineData("predicate")]
    [InlineData("flags")]
    [InlineData("entry")]
    [InlineData("different")]
    public void SignAndBranchPathsRejectUnsafeHoists(string guard)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            a.EmitWord((ushort)(guard == "predicate" ? 0x4A81 : 0x4A80));
            a.EmitBranch(M68kCondition.Equal, "method:guard:BB2");
            a.EmitWord(0x5881);
            a.EmitWord((ushort)(guard == "flags" ? 0x57C3 : 0xD282));
            a.EmitBranch(M68kCondition.True, "method:guard:BB3");
            a.Mark("method:guard:BB2");
            if (guard == "entry") a.Mark("external_entry");
            a.EmitWord((ushort)(guard == "different" ? 0x5481 : 0x5881));
            a.EmitWord(0x9282);
            a.Mark("method:guard:BB3");
            a.EmitWord(0x2A4C); // Keep a shared continuation before RTS
            a.SetInstructionEffects(a.Offset, new(255, 0, 127, 128, M68kConditionCodeSet.All,
                M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var original = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            Assert.Equal(original, a.Link(0x10000, new Dictionary<string, uint>()).Bytes);
        }
    }

    [Theory]
    [InlineData("signFlags")]
    [InlineData("signWidth")]
    [InlineData("signEntry")]
    [InlineData("bitLive")]
    [InlineData("bitOther")]
    [InlineData("bitLiveZero")]
    [InlineData("byteNotWord")]
    [InlineData("wordNotLong")]
    [InlineData("byteFlags")]
    [InlineData("partialLiteral")]
    [InlineData("booleanCarry")]
    [InlineData("booleanLive")]
    [InlineData("booleanEntry")]
    [InlineData("booleanAlias")]
    [InlineData("literalPartial")]
    [InlineData("literalEntry")]
    [InlineData("indexHigh")]
    [InlineData("indexLow")]
    [InlineData("indexLive")]
    [InlineData("indexEntry")]
    [InlineData("equalPartial")]
    [InlineData("equalFlags")]
    [InlineData("equalEntry")]
    [InlineData("memoryValueLive")]
    [InlineData("memoryFlagsLive")]
    [InlineData("memoryMinus")]
    [InlineData("reverseFlagsLive")]
    [InlineData("reverseClobber")]
    [InlineData("reverseEntry")]
    [InlineData("baseLive")]
    [InlineData("offsetOverflow")]
    [InlineData("baseEntry")]
    [InlineData("resultCarry")]
    [InlineData("resultLive")]
    [InlineData("sourceChanged")]
    [InlineData("negExtend")]
    [InlineData("negLive")]
    [InlineData("unaryCarry")]
    [InlineData("cancelOverflow")]
    [InlineData("cancelSelf")]
    [InlineData("cancelSource")]
    [InlineData("cancelEntry")]
    [InlineData("liveShiftX")]
    [InlineData("differentShift")]
    [InlineData("shiftEntry")]
    [InlineData("mixedMask")]
    [InlineData("liveTestZ")]
    [InlineData("wrongBit")]
    [InlineData("testEntry")]
    [InlineData("liveCarry")]
    [InlineData("differentWidth")]
    [InlineData("dependentCopy")]
    [InlineData("wouldGrow")]
    [InlineData("signed")]
    [InlineData("outOfRange")]
    [InlineData("liveTemp")]
    [InlineData("changedFlags")]
    [InlineData("alias")]
    [InlineData("wrongWidth")]
    [InlineData("alternateEntry")]
    [InlineData("setChanged")]
    [InlineData("clearChanged")]
    [InlineData("negFlags")]
    [InlineData("negClobber")]
    [InlineData("resultOverflow")]
    [InlineData("resultWrongWidth")]
    [InlineData("addressBaseChanged")]
    [InlineData("addressHolderChanged")]
    [InlineData("addressIndexChanged")]
    [InlineData("addressOffsetChanged")]
    [InlineData("prefixSigned")]
    [InlineData("prefixMismatch")]
    [InlineData("shiftExtend")]
    [InlineData("shiftLoss")]
    [InlineData("extensionSign")]
    [InlineData("extensionFlags")]
    [InlineData("affineIndex")]
    [InlineData("affineWidth")]
    [InlineData("affineOverflow")]
    [InlineData("affineLive")]
    [InlineData("modX")]
    [InlineData("modLive")]
    [InlineData("modIndex")]
    [InlineData("modWide")]
    [InlineData("rotateCarry")]
    [InlineData("rotateRead")]
    [InlineData("rotateLoss")]
    [InlineData("rotateX")]
    [InlineData("rotateEntry")]
    public void ImmediateOperandGuards(string shape)
    {
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020,
            M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
        {
            var a = new M68kAssembler();
            ushort[] words = shape switch
            {
                "modX" => [0x0680, 1, 3, 0x0280, 0, 65535],
                "modLive" => [0x0680, 1, 3, 0x30C0, 0xD882],
                "modIndex" => [0x0680, 1, 3, 0x3180, 0x0800, 0xD882],
                "modWide" => [0x0680, 1, 3, 0x0280, 1, 65535, 0xD882],
                "rotateCarry" => [0xE198, 0xE198],
                "rotateRead" => [0xE198, 0x2600, 0xE198, 0xD880],
                "rotateLoss" => [0xE188, 0xE198, 0xD880],
                "rotateX" => [0x7400, 0x3400, 0xE18A, 0xE19A, 0x4A82],
                "rotateEntry" => [0xE198, 0xE198, 0xD880],
                "prefixSigned" => [0x243C, 0x1234, 0, 0x3400, 0x0C82, 0x1234, 0x8000],
                "prefixMismatch" => [0x243C, 0x1234, 0, 0x3400, 0x0C82, 0x1235, 0x8000],
                "shiftExtend" => [0x7400, 0x3400, 0xE98A, 0xE88A],
                "shiftLoss" => [0xE988, 0xE888, 0xD880],
                "extensionSign" => [0x0240, 255, 0xD880, 0x4880, 0xD880],
                "extensionFlags" => [0x0240, 127, 0xD880, 0x4880],
                "affineIndex" => [0x45F0, 0x100F, 0x264A, 0x2430, 0x2013],
                "affineWidth" => [0x45F0, 0x100F, 0x264A, 0x2430, 0x1813],
                "affineOverflow" => [0x45F0, 0x100F, 0x264A, 0x43F0, 0x1013, 0x2429, 0x7FFE],
                "affineLive" => [0x45F0, 0x100F, 0x264A, 0x43F0, 0x1013, 0x2411],
                "resultOverflow" => [0xD081, 0x264A, 0x4A80],
                "resultWrongWidth" => [0xD041, 0x264A, 0x4A80],
                "addressBaseChanged" => [0x45E8, 64, 0x2018, 0x2428, 64],
                "addressHolderChanged" => [0x45E8, 64, 0x201A, 0x2428, 64],
                "addressIndexChanged" => [0x45F0, 0x100F, 0xD280, 0x2430, 0x100F],
                "addressOffsetChanged" => [0x45E8, 64, 0x264A, 0x2428, 68],
                "setChanged" => [0x0080, 0x1234, 0x5678, 0x1001, 0x0080, 0, 0x70],
                "clearChanged" => [0xE788, 0xD081, 0x0280, 0xFFFF, 0xFFFA],
                "negFlags" => [0x263C, 0, 1000, 0x0680, 0xFFFF, 0xFC18],
                "negClobber" => [0x263C, 0, 1000, 0x1601, 0x0680, 0xFFFF, 0xFC18],
                "signFlags" or "signEntry" => [0x9081, 0x4A80, 0x5DC2],
                "signWidth" => [0xD081, 0x4A40, 0x5CC2],
                "bitLive" => [0x0800, 31, 0x56C2],
                "bitOther" => [0x0800, 30, 0x56C2],
                "bitLiveZero" => [0xD081, 0x0800, 31, 0x56C2],
                "byteNotWord" => [0x1400, 0x9802, 0x3400, 0xD880],
                "wordNotLong" => [0x3400, 0x9842, 0x2400, 0xD880],
                "byteFlags" => [0x3400, 0x9842, 0x1400],
                "partialLiteral" => [0x263C, 0x1234, 0x5678, 0x1600, 0x0240, 0x5678],
                "booleanCarry" or "booleanLive" or "booleanEntry" => [0x5DC1, 0x4881, 0x48C1, 0x4481, 0xD081],
                "booleanAlias" => [0x5DC1, 0x4881, 0x48C1, 0x4481, 0xD281],
                "literalPartial" => [0x263C, 0x1234, 0x5678, 0x1600, 0x0A80, 0x1234, 0x5678],
                "literalEntry" => [0x263C, 0x1234, 0x5678, 0x0A80, 0x1234, 0x5678],
                "indexHigh" => [0x43E8, 120, 0x2231, 0x2008],
                "indexLow" => [0x43E8, 0xFF80, 0x2231, 0x20FF],
                "indexLive" or "indexEntry" => [0x43E8, 12, 0x2231, 0x2008],
                "equalPartial" => [0x2400, 0xD882, 0x1403, 0xD882, 0x2400, 0xD882],
                "equalFlags" => [0x2400, 0x9882, 0x2400],
                "equalEntry" => [0x2400, 0x9882, 0x2400, 0xD882],
                "memoryValueLive" or "memoryFlagsLive" => [0x2218, 0xB280, 0x5EC2],
                "memoryMinus" => [0x2218, 0xB280, 0x5BC2],
                "reverseFlagsLive" or "reverseEntry" => [0xB081, 0x57C3, 0xB280, 0x5EC2],
                "reverseClobber" => [0xB081, 0x57C3, 0x2803, 0xB280, 0x5EC2],
                "baseLive" or "baseEntry" => [0x43E8, 12, 0x45E9, 20],
                "offsetOverflow" => [0x43E8, 32767, 0x45E9, 16],
                "resultCarry" => [0x2200, 0xD282, 0x2401],
                "resultLive" => [0x2200, 0xC282, 0x2401],
                "sourceChanged" => [0x2200, 0x2003, 0xC481],
                "negExtend" or "negLive" => [0x2200, 0x4481, 0xD481],
                "unaryCarry" => [0x4680, 0x5280],
                "cancelOverflow" => [0xD480, 0xD483, 0x9480],
                "cancelSelf" => [0xD480, 0xD482, 0x9480],
                "cancelSource" => [0xD480, 0xD083, 0x9480],
                "cancelEntry" => [0xB182, 0xB782, 0xB182],
                "liveShiftX" => [0xE088, 0xE088, 0x0280, 0, 255],
                "differentShift" => [0xE288, 0xE480],
                "shiftEntry" => [0xE288, 0xE488],
                "mixedMask" => [0x0280, 0x00FF, 0x00FF, 0x0080, 0x1000, 0x0010],
                "liveTestZ" or "testEntry" => [0x2200, 0xE288, 0x0801, 0, 0x56C2],
                "wrongBit" => [0x2200, 0xE288, 0x0801, 1, 0x56C2],
                "liveCarry" => [0x5A80, 0x5580],
                "differentWidth" => [0x5A40, 0x5580],
                "dependentCopy" => [0x5A80, 0x2600, 0x5580],
                "wouldGrow" => [0x5080, 0x5080],
                "signed" => [0x7200, 0x1218, 0x0C81, 0, 200],
                "outOfRange" => [0x7200, 0x1218, 0x0C81, 0, 300],
                "liveTemp" => [0x3228, 6, 0x0C41, 0xA020],
                "changedFlags" => [0x2400, 0x9481, 0x2604, 0xB081],
                "alias" => [0x2400, 0x9482, 0xB082],
                "wrongWidth" => [0x2400, 0x9441, 0xB081],
                "alternateEntry" => [0x2400, 0x9481, 0xB081],
                _ => throw new ArgumentException(shape)
            };
            for (int i = 0; i < words.Length; i++)
            {
                if ((shape is "alternateEntry" or "rotateEntry" or "shiftEntry" or "cancelEntry" or "signEntry" && i == 1) ||
                    (shape == "literalEntry" && i == 3) ||
                    (shape is "testEntry" or "reverseEntry" or "baseEntry" or "indexEntry" or "equalEntry" or "booleanEntry" && i == 2))
                    a.Mark("external_entry");
                a.EmitWord(words[i]);
            }
            var live = shape switch
            {
                "memoryValueLive" or "memoryMinus" or "reverseEntry" or "reverseClobber" or
                "signWidth" or "signEntry" or "bitOther" or "negExtend" => M68kConditionCodeSet.Extend,
                "booleanLive" or "booleanEntry" or "booleanAlias" or
                "cancelSelf" or "cancelSource" or "negLive" or
                "prefixMismatch" or "resultWrongWidth" or "negClobber" or "wouldGrow" or "dependentCopy" or "differentWidth" => M68kConditionCodeSet.Zero,
                "wrongBit" or "testEntry" => M68kConditionCodeSet.All & ~M68kConditionCodeSet.Zero,
                "outOfRange" => M68kConditionCodeSet.Carry,
                _ => M68kConditionCodeSet.All
            };
            bool deadData = shape is "signed" or "outOfRange" or "sourceChanged" or "resultCarry" or
                "negExtend" or "memoryFlagsLive" or "memoryMinus" or "booleanCarry" or "booleanEntry";
            bool deadBase = shape is "affineOverflow" or "baseEntry" or "offsetOverflow" or "indexHigh" or "indexLow" or "indexEntry";
            a.SetInstructionEffects(a.Offset, new((ushort)(deadData ? 253 : 255),
                0, (ushort)(deadBase ? 125 : 127), 128, live, M68kConditionCodeSet.None, M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
            var before = a.Link(0x10000, new Dictionary<string, uint>()).Bytes;
            a.OptimizeForCpu(target);
            // Keep the observable boolean and its use, allowing only the
            // equivalent EXTB.L on cores with byte-to-long extension.
            if (target != M68kCpuTarget.M68000 && shape is "booleanLive" or "booleanAlias" or "booleanCarry")
                before = [.. before.AsSpan(0, 2), 0x49, 0xC1, .. before.AsSpan(6)];
            var linked = a.Link(0x10000, new Dictionary<string, uint>());
            if (shape is "equalFlags" or "equalEntry")
            {
                // The first copy feeds only SUB. The second remains the
                // source of NZVC and the destination of the other edge.
                if (shape == "equalEntry") Assert.Equal(2, linked.Labels["external_entry"]);
                before = [0x98, 0x80, .. before.AsSpan(4)];
            }
            if (shape == "booleanEntry")
            {
                // Both extension instructions and the entry at EXT.L
                // survive. The private NEG/ADD suffix becomes SUB.
                Assert.Equal(4, linked.Labels["external_entry"]);
                before = [0x5D, 0xC1, 0x48, 0x81, 0x48, 0xC1, 0x90, 0x81, 0x4E, 0x75];
            }
            Assert.Equal(before, linked.Bytes);
        }
    }

    private sealed record Result(byte[] Memory, uint[] Registers, ushort Flags, (uint, int, bool)[] Accesses, long Cycles);
    private static Result Execute(byte[] code, M68kCpuModel model, int distance, ushort flags,
        uint? input = null, TraceBus? bus = null)
    {
        bus ??= new TraceBus();
        bus.Prepare(code);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000, 0x80000); cpu.State.StatusRegister = (ushort)(0x2700 | flags);
        for (var n = 0; n < 8; n++) cpu.State.D[n] = 0xA5550000u + (uint)n;
        for (var n = 0; n < 7; n++) cpu.State.A[n] = 0xA7770000u + (uint)n;
        if (input is uint sample)
        {
            cpu.State.D[0] = sample;
            bus.Inner.Memory[0x3040] = (byte)sample;
            // Keep the frame operands distinct from the register input
            // and from each other, even when the input is zero.
            bus.Inner.Memory[0x80008] = unchecked((byte)(sample + 1));
            bus.Inner.Memory[0x8000A] = unchecked((byte)(sample - 1));
        }
        cpu.State.A[0] = 0x3040; cpu.State.A[1] = (uint)(0x3040 + distance);
        for (var n = 0; n < 2048 && cpu.State.ProgramCounter != 0x1000; n++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        // An exception vector can lead through empty RAM to the stop
        // address. Require a real return through the original stack too.
        Assert.Equal(0x80004u, cpu.State.A[7]);
        return new([.. bus.Inner.Memory.AsSpan(0x3000, 512), .. bus.Inner.Memory.AsSpan(0x80008, 4)],
            cpu.State.D.ToArray().Concat(cpu.State.A.ToArray()).ToArray(),
            cpu.State.StatusRegister, bus.Accesses.ToArray(), (long)cpu.State.Cycles);
    }

    private sealed class TraceBus : IM68kBus
    {
        public TestBus Inner { get; } = new(0x81000);
        public List<(uint, int, bool)> Accesses { get; } = [];
        private readonly List<(int Address, int Width)> _otherWrites = [];
        private int _codeLength;

        // A row executes both programs on every input. Restore all changed
        // bytes, including stack writes and the tail of a longer program.
        public void Prepare(byte[] code)
        {
            foreach (var (address, width) in _otherWrites) Array.Clear(Inner.Memory, address, width);
            _otherWrites.Clear();
            Accesses.Clear();
            if (_codeLength > code.Length) Array.Clear(Inner.Memory, 0x10000 + code.Length, _codeLength - code.Length);
            _codeLength = code.Length;
            code.CopyTo(Inner.Memory, 0x10000);
            for (var n = 0; n < 512; n++) Inner.Memory[0x3000 + n] = (byte)(n * 31 + 7);
            Inner.WriteLong(0x80000, 0x1000);
        }

        private void Record(uint a, int width, bool write)
        {
            if (write && (a < 0x3000 || (ulong)a + (uint)width > 0x3200)) _otherWrites.Add(((int)a, width));
            if (a is >= 0x3000 and < 0x3200 or >= 0x33000 and < 0x33004 ||
                width == 1 && a is >= 0x80008 and < 0x8000C)
                Accesses.Add((a, width, write));
        }
        public byte ReadByte(uint a, ref long c, M68kBusAccessKind k) { Record(a, 1, false); return Inner.ReadByte(a, ref c, k); }
        public ushort ReadWord(uint a, ref long c, M68kBusAccessKind k) { Record(a, 2, false); return Inner.ReadWord(a, ref c, k); }
        public bool AdvanceSample { get; init; }
        public uint ReadLong(uint a, ref long c, M68kBusAccessKind k)
        {
            Record(a, 4, false);
            uint value = Inner.ReadLong(a, ref c, k);
            if (AdvanceSample && a == 0x3048) Inner.WriteLong(a, unchecked(value + 1));
            return value;
        }
        public void WriteByte(uint a, byte v, ref long c, M68kBusAccessKind k) { Record(a, 1, true); Inner.WriteByte(a, v, ref c, k); }
        public void WriteWord(uint a, ushort v, ref long c, M68kBusAccessKind k) { Record(a, 2, true); Inner.WriteWord(a, v, ref c, k); }
        public void WriteLong(uint a, uint v, ref long c, M68kBusAccessKind k) { Record(a, 4, true); Inner.WriteLong(a, v, ref c, k); }
        public void ResetExternalDevices(long cycle) { }
        public bool HasHostGateway(uint address) => false;
        public bool TryInvokeHostGateway(uint pc, uint token, M68kCpuState state) => false;
    }
}

public static class LoadedCopyFixture
{
    public static void CallCopyBytes() => CopyBytes();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CopyBytes()
    {
        var source = (APTR)APTR.ReadUInt32((APTR)0x2000, 0);
        var destination = (APTR)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
        {
            var value = APTR.ReadUInt8(source, 0);
            source = APTR.FromPointer(source.Raw + 1);
            APTR.WriteUInt8(destination, 0, value);
            destination = APTR.FromPointer(destination.Raw + 1);
        }
    }

    public static void CopyWords()
    {
        var source = (APTR)APTR.ReadUInt32((APTR)0x2000, 0);
        var destination = (APTR)APTR.ReadUInt32((APTR)0x2004, 0);
        for (int i = 0; i < 64; i++)
        {
            var value = APTR.ReadUInt16(source, 0);
            source = APTR.FromPointer(source.Raw + 2);
            APTR.WriteUInt16(destination, 0, value);
            destination = APTR.FromPointer(destination.Raw + 2);
        }
    }

    public static void EntryIncrementing() => CopyIncrementing((APTR)APTR.ReadUInt32((APTR)0x2000, 0), (APTR)APTR.ReadUInt32((APTR)0x2004, 0));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CopyIncrementing(APTR sourceArgument, APTR destinationArgument)
    {
        var source = sourceArgument; var destination = destinationArgument;
        var a = APTR.ReadUInt32(source, 0); source = APTR.FromPointer(source.Raw + 4);
        APTR.WriteUInt32(destination, 0, a); destination = APTR.FromPointer(destination.Raw + 4);
        var b = APTR.ReadUInt32(source, 0); source = APTR.FromPointer(source.Raw + 4);
        APTR.WriteUInt32(destination, 0, b); destination = APTR.FromPointer(destination.Raw + 4);
        var c = APTR.ReadUInt32(source, 0); source = APTR.FromPointer(source.Raw + 4);
        APTR.WriteUInt32(destination, 0, c); destination = APTR.FromPointer(destination.Raw + 4);
        var d = APTR.ReadUInt32(source, 0);
        APTR.WriteUInt32(destination, 0, d);
    }

    public static void Entry() => Copy((APTR)APTR.ReadUInt32((APTR)0x2000, 0), (APTR)APTR.ReadUInt32((APTR)0x2004, 0));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Copy(APTR source, APTR destination)
    {
        var a = APTR.ReadUInt32(source, 0); var b = APTR.ReadUInt32(source, 4);
        var c = APTR.ReadUInt32(source, 8); var d = APTR.ReadUInt32(source, 12);
        APTR.WriteUInt32(destination, 0, a); APTR.WriteUInt32(destination, 4, b);
        APTR.WriteUInt32(destination, 8, c); APTR.WriteUInt32(destination, 12, d);
    }
}
