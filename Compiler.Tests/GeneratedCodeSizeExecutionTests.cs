using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Amiga;
using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public sealed class GeneratedCodeSizeExecutionTests
{
    public static IEnumerable<object[]> RawCases()
    {
        foreach (var words in new ushort[][] {
            [0x202f, 12, 0x7201, 0x202f, 12, 0x7000, 0x4e75], // repeated stack reload, flags dead
            [0x202f, 12, 0x7201, 0x202f, 12, 0x4e75], // live flags retain reload
            [0x202f, 12, 0x5280, 0x202f, 12, 0x4e75], // destination modified
            [0x202f, 12, 0x2f42, 12, 0x202f, 12, 0x4e75], // frame slot written
            [0x206f, 12, 0x7201, 0x206f, 12, 0x4e75], // MOVEA preserves flags
            [0x202f, 12, 0x2f40, 16, 0x7000, 0x4e75], // compact long private stack copy
            [0x302f, 12, 0x3f40, 16, 0x7000, 0x4e75], // compact word private stack copy
            [0x102f, 12, 0x1f40, 16, 0x7000, 0x4e75], // compact byte private stack copy
            [0x206f, 12, 0x2f48, 16, 0x2049, 0x4e75], // dead address register long copy
            [0x202f, 12, 0x2f40, 16, 0x4e75], // live data register retains both moves
            [0x2009, 0x2002, 0x4e75], // overwritten full register move, X preserved
            [0x206f, 12, 0x2f48, 12, 0x7000, 0x4e75], // private stack writeback
            [0x2f6f, 12, 12, 0x7000, 0x4e75], // labeled self-move
            [0x2f6f, 12, 12, 0x4e75], // live long flags become a shorter test
            [0x3f6f, 12, 12, 0x4e75], // live word flags
            [0x1f6f, 12, 12, 0x4e75], // live byte flags
            [0x2248, 0xd3c2, 0x7000, 0x1011, 0x4e75], // indexed canonical byte read
            [0x1010, 0x4a00, 0x4e75], // loaded value has only a test consumer
            [0x0280, 0, 255, 0x1280, 0x4e75], // low-byte store needs no wider normalization
            [0x0280, 0, 65535, 0x3280, 0x4e75], // low-word store
            [0x2009, 0x3002, 0x4e75], // partial definition: keep upper bits
            [0x206f, 12, 0x2f48, 12, 0x4e75], // live NZVC: retain writeback
            [0x0280, 0, 255, 0x2280, 0x4e75], // full-width consumer retains mask
            [0x0280, 0, 255, 0x1280, 0x2200, 0x4e75], // later full consumer
        }) foreach (var flags in Enumerable.Range(0, 32))
            yield return [words, flags];
    }

    [Theory, MemberData(nameof(RawCases))]
    public void RegistersFlagsMemoryAndStackAgree(ushort[] words, int flags)
    {
        bool liveResult = words[0] is not (0x1010 or 0x0280);
        var before = Raw(words, false, liveResult);
        var after = Raw(words, true, liveResult);
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040, M68kCpuModel.M68060 }) {
            var a = Run(before, model, flags);
            var b = Run(after, model, flags);
            // D0 is dead in the test/store fixtures, and A1 is an address
            // temporary only in the indexed fixture. Every other output agrees.
            Assert.Equal(a.Flags, b.Flags);
            Assert.Equal(a.Memory, b.Memory);
            Assert.Equal(a.Stack, b.Stack);
            Assert.Equal(a.PrivateStack, b.PrivateStack);
            Assert.Equal(a.Reserved, b.Reserved);
            Assert.Equal(a.Accesses, b.Accesses);
            if (liveResult) Assert.Equal(a.D0, b.D0);
            if (words[0] == 0x2248) Assert.Equal(0xFFu, a.D0);
        }
    }

    [Fact]
    public void RewritesHaveIndependentControlsAndRetainEntryLabels()
    {
        var words = new ushort[] { 0x2f6f, 12, 12, 0x7000, 0x4e75 };
        var before = Raw(words, false);
        var after = Raw(words, true);
        Assert.True(after.Bytes.Length < before.Bytes.Length);
        Assert.Equal(0, after.Labels["start"]);
        Assert.False(new M68kCodeSizeOptions().RemoveRedundantTransport);
        Assert.False(new M68kCodeSizeOptions().CompactGuestMemory);
        Assert.False(new M68kCodeSizeOptions().NarrowOperations);
        Assert.False(new M68kCodeSizeOptions().CompactPrivateStackCopies);
    }

    [Theory]
    [InlineData("RemoveRedundantTransport", M68kRuntimeProfile.Resident)]
    [InlineData("RemoveRedundantTransport", M68kRuntimeProfile.Rom)]
    [InlineData("RemoveRedundantTransport", M68kRuntimeProfile.Freestanding)]
    [InlineData("CompactGuestMemory", M68kRuntimeProfile.Resident)]
    [InlineData("CompactGuestMemory", M68kRuntimeProfile.Rom)]
    [InlineData("CompactGuestMemory", M68kRuntimeProfile.Freestanding)]
    [InlineData("NarrowOperations", M68kRuntimeProfile.Resident)]
    [InlineData("NarrowOperations", M68kRuntimeProfile.Rom)]
    [InlineData("NarrowOperations", M68kRuntimeProfile.Freestanding)]
    [InlineData("EliminateRedundantInitialization", M68kRuntimeProfile.Resident)]
    [InlineData("EliminateRedundantInitialization", M68kRuntimeProfile.Rom)]
    [InlineData("EliminateRedundantInitialization", M68kRuntimeProfile.Freestanding)]
    [InlineData("SizeFirstCosts", M68kRuntimeProfile.Resident)]
    [InlineData("SizeFirstCosts", M68kRuntimeProfile.Rom)]
    [InlineData("SizeFirstCosts", M68kRuntimeProfile.Freestanding)]
    [InlineData("InlineMemoryHelpers", M68kRuntimeProfile.Resident)]
    [InlineData("InlineMemoryHelpers", M68kRuntimeProfile.Rom)]
    [InlineData("InlineMemoryHelpers", M68kRuntimeProfile.Freestanding)]
    [InlineData("ShareArithmeticCores", M68kRuntimeProfile.Resident)]
    [InlineData("ShareArithmeticCores", M68kRuntimeProfile.Rom)]
    [InlineData("ShareArithmeticCores", M68kRuntimeProfile.Freestanding)]
    [InlineData("CompactPrivateStackCopies", M68kRuntimeProfile.Resident)]
    [InlineData("CompactPrivateStackCopies", M68kRuntimeProfile.Rom)]
    [InlineData("CompactPrivateStackCopies", M68kRuntimeProfile.Freestanding)]
    [InlineData("Combined", M68kRuntimeProfile.Resident)]
    [InlineData("Combined", M68kRuntimeProfile.Rom)]
    [InlineData("Combined", M68kRuntimeProfile.Freestanding)]
    public void GeneratedProfilesPreserveAliasingAndRepeatedInvocation(string pass, M68kRuntimeProfile profile)
    {
        var rom = profile == M68kRuntimeProfile.Rom;
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::Entry",
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = profile,
            OutputFormat = rom ? M68kOutputFormat.KickstartRom : M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            Hunk = new() { IncludeSymbols = false }
        };
        var before = AmigaM68kCompiler.Compile(request);
        var policy = new M68kCodeSizeOptions {
            RemoveRedundantTransport = pass is "Combined" or "RemoveRedundantTransport",
            CompactPrivateStackCopies = pass is "Combined" or "CompactPrivateStackCopies",
            CompactGuestMemory = pass is "Combined" or "CompactGuestMemory",
            NarrowOperations = pass is "Combined" or "NarrowOperations",
            EliminateRedundantInitialization = pass is "Combined" or "EliminateRedundantInitialization",
            SizeFirstCosts = pass is "Combined" or "SizeFirstCosts",
            InlineMemoryHelpers = pass is "Combined" or "InlineMemoryHelpers",
            ShareArithmeticCores = pass is "Combined" or "ShareArithmeticCores"
        };
        var after = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = policy });
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
        foreach (var load in new uint[] { 0x10000, 0x20000 })
        foreach (var input in new uint[] { 0, 1, 127, 128, 255, 256, uint.MaxValue }) {
            var a = Guest(before, model, load, input, rom: rom);
            var b = Guest(after, model, load, input, rom: rom);
            Assert.Equal(a, b);
        }
        foreach (var target in new[] { M68kCpuTarget.M68020, M68kCpuTarget.M68040 }) {
            Assert.Equal(AmigaM68kCompiler.Compile(request with { Cpu = target, CodeSizeOptimizations = new() }).Image,
                AmigaM68kCompiler.Compile(request with { Cpu = target, CodeSizeOptimizations = policy }).Image);
        }
    }

    [Theory]
    [InlineData("ArithmeticEntry", "ShareArithmeticCores", false)]
    [InlineData("ArithmeticEntry", "ShareArithmeticCores", true)]
    [InlineData("UnsignedArithmeticEntry", "ShareArithmeticCores", false)]
    [InlineData("UnsignedArithmeticEntry", "ShareArithmeticCores", true)]
    [InlineData("BoundedArithmeticEntry", "ShareArithmeticCores", false)]
    [InlineData("BoundedArithmeticEntry", "ShareArithmeticCores", true)]
    [InlineData("HelperEntry", "InlineMemoryHelpers", false)]
    [InlineData("HelperEntry", "InlineMemoryHelpers", true)]
    public void SharedArithmeticAndBranchedMemoryHelpersPreserveBoundaryValues(string entry, string pass, bool rom)
    {
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + entry,
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = rom ? M68kRuntimeProfile.Rom : M68kRuntimeProfile.Resident,
            OutputFormat = rom ? M68kOutputFormat.KickstartRom : M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [], Hunk = new() { IncludeSymbols = false }
        };
        var before = AmigaM68kCompiler.Compile(request);
        var after = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = new() {
            ShareArithmeticCores = pass == "ShareArithmeticCores", InlineMemoryHelpers = pass == "InlineMemoryHelpers" } });
        if (entry == "BoundedArithmeticEntry")
        {
            // A proven word division is selected even without arithmetic core sharing.
            Assert.Equal(before.Code, after.Code);
            Assert.Contains("pass=BoundedRegisterDivision", after.Map);
        }
        else
        {
            Assert.True(after.Code.Length < before.Code.Length);
            Assert.Contains("pass=" + pass, after.Map);
        }
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
        foreach (var load in new uint[] { 0x10000, 0x20000 })
        foreach (var a in new uint[] { 0, 1, 97, 127, 128, 255, 65535, 0x7fffffff, 0x80000000, uint.MaxValue })
        foreach (var b in new uint[] { 1, 3, 10, 65535, 65536, 0x80000000, uint.MaxValue }) {
            // Copper68k 1.5.1 has no exact 020/040 timing for immediate
            // BCHG in the unchanged signed-negative-divisor prefix. The
            // unsigned fixture covers those same core operands on all CPUs.
            if (entry == "ArithmeticEntry" && model != M68kCpuModel.M68000 && b >= 0x80000000) continue;
            var actual = Guest(after, model, load, a, b, rom);
            Assert.Equal(Guest(before, model, load, a, b, rom), actual);
            if (entry == "BoundedArithmeticEntry")
            {
                uint x = a & 65535, y = (b & 255) + 1;
                Assert.Equal(x / y + x % y, actual[0]);
            }
        }
    }

    [Fact]
    public void CompactStackCopiesRequireDeadRegisterAndPreserveLiveFlags()
    {
        var positive = new ushort[] { 0x202f, 12, 0x2f40, 16, 0x7000, 0x4e75 };
        // The default peepholes can already fold this isolated raw sequence.
        Assert.True(Raw(positive, true).Bytes.Length <= Raw(positive, false).Bytes.Length);
        var live = new ushort[] { 0x202f, 12, 0x2f40, 16, 0x4e75 };
        Assert.Equal(Raw(live, false).Bytes.Length, Raw(live, true).Bytes.Length);
    }

    [Theory]
    [InlineData("ConditionalCStringEntry")]
    [InlineData("ExplicitConditionalCStringEntry")]
    [InlineData("LocalCStringEntry")]
    [InlineData("NestedCStringEntry")]
    [InlineData("MixedManagedCStringEntry")]
    [InlineData("LoopCStringEntry")]
    public void CStringLiteralConversionSelectsTheActualOperand(string entry)
    {
        foreach (var policy in new M68kCodeSizeOptions?[] { null, new() { ValidateLiteralOperands = true } })
        foreach (var peephole in Enum.GetValues<M68kPeepholeOptimizationMode>())
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020, M68kCpuTarget.M68040 }) {
            var compiled = AmigaM68kCompiler.Compile(new M68kCompilationRequest {
                AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
                EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + entry,
                Cpu = target, RuntimeProfile = M68kRuntimeProfile.Resident,
                OutputFormat = M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
                MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
                Hunk = new() { IncludeSymbols = false }, CodeSizeOptimizations = policy,
                PeepholeOptimization = peephole
            });
            foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
            foreach (var load in new uint[] { 0x10000, 0x20000 })
            foreach (var input in new uint[] { 0, 1, uint.MaxValue })
                Assert.Equal(input == 0 ? (uint)'F' : (uint)'T', Guest(compiled, model, load, input)[0]);
        }
    }

    [Theory]
    [InlineData("UnknownCStringEntry")]
    [InlineData("NullableCStringEntry")]
    public void CStringLiteralConversionRejectsUnknownStringProvenance(string entry)
    {
        var error = Assert.Throws<M68kCompilationException>(() => AmigaM68kCompiler.Compile(
            new M68kCompilationRequest {
                AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
                EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + entry,
                Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Resident,
                OutputFormat = M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
                MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = []
            }));
        Assert.Contains("derived only from string literals", error.Message);
    }

    [Theory]
    [InlineData("ScalarRawEntry")]
    [InlineData("LiteralRawEntry")]
    [InlineData("ConditionalRawEntry")]
    [InlineData("ReferenceRawEntry")]
    [InlineData("ValueRawEntry")]
    [InlineData("EmbeddedRawEntry")]
    [InlineData("CustomRawEntry")]
    public void OrdinaryRawGettersReceiveStorageAndRetainTheirBodies(string entry)
    {
        foreach (var peephole in Enum.GetValues<M68kPeepholeOptimizationMode>())
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020, M68kCpuTarget.M68040 }) {
            var compiled = AmigaM68kCompiler.Compile(new M68kCompilationRequest {
                AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
                EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + entry,
                Cpu = target, RuntimeProfile = M68kRuntimeProfile.Resident,
                OutputFormat = M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
                MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
                Hunk = new() { IncludeSymbols = false }
            });
            foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
            foreach (var load in new uint[] { 0x10000, 0x20000 })
            foreach (var input in new uint[] { 0, 1, 0x12345678, uint.MaxValue }) {
                var expected = entry switch {
                    "LiteralRawEntry" => (uint)'L',
                    "ConditionalRawEntry" => input == 0 ? (uint)'F' : (uint)'T',
                    "CustomRawEntry" => input ^ 0x55aa55aa,
                    _ => input
                };
                Assert.Equal(expected, Guest(compiled, model, load, input)[0]);
            }
        }
    }

    [Fact]
    public void LoopPhiCleanupRetainsUpdatesAcrossCallsAndZeroIterationLoops()
    {
        foreach (var peephole in Enum.GetValues<M68kPeepholeOptimizationMode>())
        foreach (var target in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020, M68kCpuTarget.M68040 }) {
            var compiled = AmigaM68kCompiler.Compile(new M68kCompilationRequest {
                AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
                EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::LoopPhiEntry",
                Cpu = target, RuntimeProfile = M68kRuntimeProfile.Resident,
                OutputFormat = M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
                MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
                Hunk = new() { IncludeSymbols = false },
                CodeSizeOptimizations = new() { SimplifyLoopPhis = true }
            });
            foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
            foreach (var load in new uint[] { 0x10000, 0x20000 })
            foreach (var input in new uint[] { 0, 1, 2, 7, 8, 0x12345678, uint.MaxValue }) {
                var stable = input ^ 0x12345678;
                var expected = stable;
                for (uint index = 0; index < (input & 7); index++)
                    expected = unchecked((expected + stable + index) ^ 0x55aa55aa);
                Assert.Equal(expected, Guest(compiled, model, load, input)[0]);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopPhiPolicyIsOptInAndRestrictedToItsQualifiedProfile(bool rom)
    {
        Assert.False(new M68kCodeSizeOptions().SimplifyLoopPhis);
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::LoopPressureEntry",
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = rom ? M68kRuntimeProfile.Rom : M68kRuntimeProfile.Resident,
            OutputFormat = rom ? M68kOutputFormat.KickstartRom : M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            Hunk = new() { IncludeSymbols = false }
        };
        var baseline = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = new() });
        var candidate = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = new() { SimplifyLoopPhis = true } });
        foreach (var target in new[] { M68kCpuTarget.M68020, M68kCpuTarget.M68040 }) {
            var unsupported = request with { Cpu = target };
            Assert.Equal(AmigaM68kCompiler.Compile(unsupported with { CodeSizeOptimizations = new() }).Image,
                AmigaM68kCompiler.Compile(unsupported with { CodeSizeOptimizations = new() { SimplifyLoopPhis = true } }).Image);
        }
        // Cover zero trips, both loop arms, and unsigned wraparound. Check
        // the actual result as well as equality of the guest observations.
        foreach (var (input, expected) in new (uint Input, uint Expected)[] {
            (0, 0x12345678), (1, 0x7ec74517), (2, 0x32541504),
            (7, 0xd9ba6e6a), (0x80000007, 0x59ba6e6a), (uint.MaxValue, 0xb9430672)
        }) {
            var without = Guest(baseline, M68kCpuModel.M68000, 0x10000, input, rom: rom);
            var with = Guest(candidate, M68kCpuModel.M68000, 0x10000, input, rom: rom);
            Assert.Equal(expected, without[0]);
            Assert.Equal(without, with);
        }
        var application = request with { RuntimeProfile = M68kRuntimeProfile.Application, OutputFormat = M68kOutputFormat.Hunk };
        Assert.Equal(AmigaM68kCompiler.Compile(application with { CodeSizeOptimizations = new() }).Image,
            AmigaM68kCompiler.Compile(application with { CodeSizeOptimizations = new() { SimplifyLoopPhis = true } }).Image);
        Assert.True(candidate.Code.Length < baseline.Code.Length, $"LoopPhi baseline {baseline.Code.Length}; candidate {candidate.Code.Length}");
    }

    private static LinkedCode Raw(ushort[] words, bool enabled, bool liveResult = false)
    {
        var assembler = new M68kAssembler {
            GeneratedCodeSizeOptions = enabled ? new() { RemoveRedundantTransport = true, CompactPrivateStackCopies = true,
                CompactGuestMemory = true, NarrowOperations = true } : null,
            GeneratedCodeSizeRanges = [("start", "end")]
        };
        assembler.Mark("start");
        foreach (var word in words) assembler.EmitWord(word);
        // Both runs apply the normal peepholes. Keep D0 live at RTS
        // whenever the test observes it, including after a partial MOVE.
        assembler.SetInstructionEffects(assembler.Offset - 2, new((ushort)(liveResult ? 0x00fd : 0x00fc), 0, 0x00fc, 0x80,
            M68kConditionCodeSet.All, M68kConditionCodeSet.None, M68kMemorySet.Stack,
            M68kMemorySet.None, 4, true, false));
        assembler.Mark("end");
        assembler.MarkDataStart();
        assembler.EmitAddress("start");
        assembler.OptimizeForM68000();
        return assembler.Link(0x10000, new Dictionary<string, uint>());
    }

    private sealed record Observation(uint D0, ushort Flags, uint Stack, byte[] Memory, uint[] Reserved, uint[] Accesses, byte[] PrivateStack);
    private static Observation Run(LinkedCode code, M68kCpuModel model, int flags)
    {
        var bus = new CountedBus();
        code.Bytes.CopyTo(bus.Memory, 0x10000);
        bus.WriteLong(0x80000, 0x1000); bus.WriteLong(0x8000c, 0x40000);
        bus.WriteLong(0x40000, 0x80ffabcd);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        cpu.Reset(0x10000, 0x80000); cpu.State.StatusRegister = (ushort)(0x2700 | flags);
        cpu.State.D[0] = 0xabcdef80; cpu.State.D[2] = 1;
        cpu.State.A[0] = cpu.State.A[1] = 0x40000;
        cpu.State.A[5] = 0x5a5a5a5a; cpu.State.A[6] = 0x6a6a6a6a;
        for (var step = 0; step < 100 && cpu.State.ProgramCounter != 0x1000; step++) cpu.ExecuteInstruction();
        Assert.Equal(0x1000u, cpu.State.ProgramCounter);
        return new(cpu.State.D[0], cpu.State.StatusRegister, cpu.State.A[7],
            bus.Memory.AsSpan(0x40000, 16).ToArray(), [cpu.State.A[5], cpu.State.A[6]], bus.Accesses.ToArray(), bus.Memory.AsSpan(0x80008, 24).ToArray());
    }

    private static uint[] Guest(M68kCompilationResult result, M68kCpuModel model, uint load, uint input, uint divisor = 0, bool rom = false)
    {
        var bus = new CountedBus(rom ? 0x1000000 : 0x100000);
        if (rom) result.Image.CopyTo(bus.Memory, 0xF80000);
        else ResidentCodeSizeExecutionTests.LoadImage(result.Image, load).CopyTo(bus.Memory, (int)load);
        bus.WriteLong(0x40000, input); bus.WriteLong(0x40004, divisor);
        using var cpu = M68kCoreFactory.Default.Create(model, bus);
        var observations = new List<uint>();
        for (var invocation = 0; invocation < 3; invocation++) {
            bus.WriteLong(0x80000, 0x1000); cpu.Reset((rom ? 0u : load) + result.EntryPoint, 0x80000);
            for (var step = 0; step < 10000 && cpu.State.ProgramCounter != 0x1000; step++) {
                cpu.ExecuteInstruction(); Assert.False(cpu.State.Halted);
            }
            Assert.Equal(0x1000u, cpu.State.ProgramCounter);
            Assert.Equal(0x80004u, cpu.State.A[7]);
            observations.Add(cpu.State.D[0]); observations.Add(bus.ReadLong(0x40004));
            observations.AddRange(bus.Memory.AsSpan(0x40008, 16).ToArray().Select(v => (uint)v));
        }
        return observations.Concat(bus.Accesses).ToArray();
    }

    private sealed class CountedBus(int bytes = 0x100000) : IM68kBus
    {
        private readonly TestBus inner = new(bytes);
        internal byte[] Memory => inner.Memory;
        internal List<uint> Accesses { get; } = [];
        internal void WriteLong(uint address, uint value) => inner.WriteLong(address, value);
        internal uint ReadLong(uint address) => inner.ReadLong(address);
        private void Record(uint address, int width, bool write) {
            Assert.False(write && address >= 0xF80000, "Guest code must not write to the ROM image.");
            if (address >= 0x40000 && address < 0x40020) Accesses.Add(address | ((uint)width << 24) | (write ? 0x80000000u : 0));
        }
        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 1, false); return inner.ReadByte(address, ref cycle, kind);
        }
        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 2, false); return inner.ReadWord(address, ref cycle, kind);
        }
        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 4, false); return inner.ReadLong(address, ref cycle, kind);
        }
        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 1, true); inner.WriteByte(address, value, ref cycle, kind);
        }
        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 2, true); inner.WriteWord(address, value, ref cycle, kind);
        }
        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind kind) {
            Record(address, 4, true); inner.WriteLong(address, value, ref cycle, kind);
        }
        public void ResetExternalDevices(long cycle) => inner.ResetExternalDevices(cycle);
    }
}

public static unsafe class GeneratedSizeFixtures
{
    public static uint LoopPressureEntry() {
        var input = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        var result = input ^ 0x12345678;
        // Keep two independent values live across a no-inline call on each arm.
        // A single shared invariant no longer produces a size delta.
        var addend = unchecked(input + 3u) ^ 0x1938ba40u;
        var mask = unchecked(input + 4u) ^ 0x193905bfu;
        for (uint index = 0; index < (input & 7); index++) {
            if ((index & 1) == 0) result = LoopPhiMix(unchecked(result + index + addend));
            else result = LoopPhiMix(result ^ input ^ mask);
        }
        return result;
    }
    public static uint LoopPhiEntry() {
        var input = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        var stable = input ^ 0x12345678;
        var result = stable;
        for (uint index = 0; index < (input & 7); index++)
            result = LoopPhiMix(unchecked(result + stable + index));
        return result;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint LoopPhiMix(uint value) => value ^ 0x55aa55aa;

    public static uint ScalarRawEntry() {
        AmigaVarArg value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        return value.Raw;
    }
    public static uint LiteralRawEntry() {
        AmigaVarArg value = "Literal";
        return APTR.ReadUInt8(APTR.FromPointer(value.Raw), 0);
    }
    public static uint ConditionalRawEntry() {
        AmigaVarArg value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) == 0 ? "False" : "True";
        return APTR.ReadUInt8(APTR.FromPointer(value.Raw), 0);
    }
    public static uint ReferenceRawEntry() {
        AmigaVarArg value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        return ReadRawReference(ref value);
    }
    public static uint ValueRawEntry() {
        AmigaVarArg value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        return ReadRawValue(value);
    }
    private struct RawHolder { public AmigaVarArg Value; }
    public static uint EmbeddedRawEntry() {
        var holder = new RawHolder { Value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) };
        return holder.Value.Raw;
    }
    private struct CustomRawValue {
        public uint Value;
        public uint Raw => Value ^ 0x55aa55aa;
    }
    public static uint CustomRawEntry() {
        var value = new CustomRawValue { Value = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) };
        return value.Raw;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadRawReference(ref AmigaVarArg value) => value.Raw;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadRawValue(AmigaVarArg value) => value.Raw;

    public static uint LocalCStringEntry()
    {
        string text;
        if (APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) != 0) text = "True";
        else text = "False";
        return APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(CString.FromLiteral(text))), 0);
    }
    public static uint NestedCStringEntry()
    {
        var input = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        CString text = input == 0 ? "False" : input == 1 ? "True" : "Third";
        return APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(text)), 0);
    }
    public static uint MixedManagedCStringEntry()
    {
        string text = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) != 0 ? "True" : "False";
        var native = CString.FromLiteral(text);
        // The managed value must retain its UTF-16 layout and length header.
        return text.Length == 4 || text.Length == 5
            ? APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(native)), 0) : 0u;
    }
    public static uint LoopCStringEntry()
    {
        var input = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        string text = "False";
        for (var index = 0; index < 3; index++)
            if (input != 0) text = "True";
        return APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(CString.FromLiteral(text))), 0);
    }
    public static uint NullableCStringEntry()
    {
        string text = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) != 0 ? "True" : null!;
        return CString.ToUInt32(CString.FromLiteral(text));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string UnknownString() => "True";
    public static uint UnknownCStringEntry() => CString.ToUInt32(CString.FromLiteral(UnknownString()));

    public static uint ConditionalCStringEntry()
    {
        var choose = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) != 0;
        CString text = choose ? "True" : "False";
        return APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(text)), 0);
    }

    public static uint ExplicitConditionalCStringEntry()
    {
        var choose = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0) != 0;
        CString text = choose ? (CString)"True" : (CString)"False";
        return APTR.ReadUInt8(APTR.FromPointer(CString.ToUInt32(text)), 0);
    }

    public static uint Entry() {
        var input = *(uint*)0x40000;
        var p = APTR.FromPointer(0x40008);
        APTR.WriteUInt8(p, (int)(input & 7), (byte)input);
        APTR.WriteUInt8(p, 0, (byte)input);
        APTR.WriteUInt16(p, 2, (ushort)input);
        APTR.WriteUInt32(p, 4, input);
        var a = Read(p, input & 3);
        *(uint*)0x40004 += a;
        return a + APTR.ReadUInt16(p, 2) + APTR.ReadUInt32(p, 4);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Read(APTR p, uint offset) => APTR.ReadUInt8(p, (int)offset);
    public static uint ArithmeticEntry() {
        var a = *(uint*)0x40000; var b = *(uint*)0x40004;
        return Divide(a, b) ^ Remainder(a + 0x12345678, b) ^ (uint)Signed((int)a, (int)b);
    }
    public static uint UnsignedArithmeticEntry() {
        var a = *(uint*)0x40000; var b = *(uint*)0x40004;
        return Divide(a, b) ^ Remainder(a + 0x12345678, b);
    }
    public static uint BoundedArithmeticEntry() {
        var a = *(uint*)0x40000 & 65535; var b = (*(uint*)0x40004 & 255) + 1;
        return a / b + a % b;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Divide(uint a, uint b) => a / b;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Remainder(uint a, uint b) => a % b;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Signed(int a, int b) => a / b + a % b;
    public static uint HelperEntry() {
        var a = *(uint*)0x40000;
        var p = APTR.FromPointer(0x40008);
        var value = Choose(a);
        Pair(value);
        return (uint)APTR.ReadUInt8(p, 0) + APTR.ReadUInt8(p, 1) + value;
    }
    private static uint Choose(uint a) => a < 128 ? a + 7 : a - 19;
    // Use one argument and fixed guest addresses so this positive fixture
    // stays a memory leaf when pointer/wrapper argument allocation changes.
    // Stack-dependent helpers are intentionally excluded by the inliner.
    private static void Pair(uint value) {
        *(byte*)0x40008 = (byte)value;
        *(byte*)0x40009 = (byte)(value + 1);
    }
}
