using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;
using Amiga;
using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public sealed class GeneratedCodeSizeExecutionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FoldedWordMasksRemainOperandsOfTheMemoryUpdate(bool rom)
    {
        var request = new M68kCompilationRequest
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.UpdateWordFlags),
            Cpu = M68kCpuTarget.M68000,
            RuntimeProfile = rom ? M68kRuntimeProfile.Rom : M68kRuntimeProfile.Freestanding,
            OutputFormat = rom ? M68kOutputFormat.KickstartRom : M68kOutputFormat.Hunk,
            ExceptionMode = M68kExceptionMode.Yolo, MemoryManagement = M68kMemoryManagement.None,
            IncludedExportNames = [], Hunk = new() { IncludeSymbols = false },
            CodeSizeOptimizations = new()
            {
                SizeFirstCosts = true, CompactGuestMemory = true, NarrowOperations = true,
                FoldNativeRamUpdates = true, RemoveRedundantTransport = true,
                OptimizeRomRegisterTransfers = true, ReuseRomImmediates = true
            }
        };
        var program = AmigaM68kCompiler.Compile(request);
        foreach (var cpu in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (var initial in new uint[] { 0, 0x12340567, 0xffff, uint.MaxValue })
        {
            var results = Guest(program, cpu, 0x10000, 0x40004, initial, rom);
            Assert.Equal(initial | 0x80002000u, results[1]);
            Assert.Equal(initial | 0x80002000u, results[0]);
        }
    }

    [Fact]
    public void DisplacedMaskBeforeInlineCallKeepsBothOperations()
    {
        var request = new M68kCompilationRequest
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.DisplacedUpdateEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom,
            ExceptionMode = M68kExceptionMode.Yolo, MemoryManagement = M68kMemoryManagement.None,
            IncludedExportNames = [],
            CodeSizeOptimizations = new()
            {
                SizeFirstCosts = true, CompactGuestMemory = true, NarrowOperations = true,
                RemoveRedundantTransport = true, OptimizeRomRegisterTransfers = true,
                ReuseRomImmediates = true, ShareInstructionTails = true
            }
        };
        var program = AmigaM68kCompiler.Compile(request);
        foreach (var cpu in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (var mask in new uint[] { 0, 0x12340567, 0xffff, uint.MaxValue })
        {
            var results = Guest(program, cpu, 0, 0x40004, mask, rom: true);
            Assert.Equal(0x5a5a5a5au & mask, results[0]);
            Assert.Equal(255u, results[2]);
        }
    }

    [Fact]
    public void UnsignedPairOrderUsesTheFirstDifferentWord()
    {
        var program = AmigaM68kCompiler.Compile(new M68kCompilationRequest
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.PairOrderEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom,
            MemoryManagement = M68kMemoryManagement.None, ExceptionMode = M68kExceptionMode.Yolo,
            IncludedExportNames = [],
            CodeSizeOptimizations = new() { SizeFirstCosts = true, OptimizeRomRegisterTransfers = true }
        });
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (var high in new uint[] { 0, 0x7fffffff, 0x80000000, uint.MaxValue })
        foreach (var low in new uint[] { 0, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            var a = ((ulong)high << 32) | low;
            Assert.Equal(GeneratedSizeFixtures.PairOrder(a, 0x800000007fffffffUL),
                Guest(program, model, 0, high, low, rom: true)[0]);
        }
    }

    [Fact]
    public void EquivalentExitCallsMergeOnlyMatchingInputs()
    {
        M68kCompilationResult Compile(bool compact) => AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.ExitWorkEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, IncludedExportNames = [],
            CodeSizeOptimizations = new() { SizeFirstCosts = true, OptimizeRomRegisterTransfers = compact }
        });
        var baseline = Compile(false);
        var optimized = Compile(true);
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint first in new uint[] { 0, 1, 2, 3, 5, 6, 8, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            uint second = first ^ 0x624035cb;
            var expected = Guest(baseline, model, 0, first, second, rom: true);
            var actual = Guest(optimized, model, 0, first, second, rom: true);
            Assert.Equal(expected, actual);
        }
        Assert.True(optimized.Code.Length < baseline.Code.Length, $"{baseline.Code.Length} -> {optimized.Code.Length}");
    }

    [Fact]
    public void RegisterEntryKeepsD1AcrossCallsWithAnotherSecondArgument()
    {
        var result = AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.PreservedInputAddress),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, IncludedExportNames = [],
            CodeSizeOptimizations = new() { SizeFirstCosts = true, OptimizeRomRegisterTransfers = true }
        });
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        {
            var bus = new CountedBus(0x1000000);
            result.Image.CopyTo(bus.Memory, 0xF80000);
            using var cpu = M68kCoreFactory.Default.Create(model, bus);
            Call(result.EntryPoint, 0);
            uint address = cpu.State.D[0];
            Assert.InRange(address, 0xF80000u, 0xFFFFFEu);
            foreach (uint value in new uint[] { 0, 3, 10, 0x9abcdef0, uint.MaxValue })
            {
                Call(address, value);
                Assert.Equal(value, cpu.State.D[1]);
                Assert.Equal(value == 0 ? 123u : (value + 1) ^ 0x12345678, cpu.State.D[0]);
                Assert.Equal(0x87654321u, cpu.State.D[2]);
                Assert.Equal(0x12340001u, cpu.State.A[6]);
            }

            void Call(uint pc, uint value)
            {
                bus.WriteLong(0x80000, 0x1000);
                cpu.Reset(pc, 0x80000);
                cpu.State.D[1] = value;
                cpu.State.D[2] = 0x87654321u;
                cpu.State.A[6] = 0x12340001u;
                for (int step = 0; step < 500 && cpu.State.ProgramCounter != 0x1000; step++)
                    cpu.ExecuteInstruction();
                Assert.Equal(0x1000u, cpu.State.ProgramCounter);
                Assert.Equal(0x80004u, cpu.State.A[7]);
            }
        }
    }

    [Fact]
    public void SingleUseHelperKeepsNestedAddressInsideLastByrefArgument()
    {
        M68kCompilationResult Compile(bool inline) => AmigaM68kCompiler.Compile(new()
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.AddressFieldEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo, IncludedExportNames = [],
            CodeSizeOptimizations = new()
            {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = true,
                InlineSingleUseMethods = inline, InlineMemoryHelpers = true
            }
        });
        var baseline = Compile(false);
        var optimized = Compile(true);
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (var first in new uint[] { 0, 1, 0x7fffffff, 0x80000000, uint.MaxValue })
        {
            uint last = first ^ 0x5a55a55a;
            var expected = Guest(baseline, model, 0, first, last, rom: true);
            var actual = Guest(optimized, model, 0, first, last, rom: true);
            Assert.Equal(last, actual[0]);
            Assert.Equal(expected, actual);
        }
        Assert.Contains(baseline.Symbols, s => s.Name.Contains("::WriteAddressRecord"));
        Assert.DoesNotContain(optimized.Symbols, s => s.Name.Contains("::WriteAddressRecord"));
    }

    [Fact]
    public void InlinedPredicatesKeepBranchDirectionAndMaterializedResults()
    {
        var program = AmigaM68kCompiler.Compile(new M68kCompilationRequest
        {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.PredicatesEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom,
            MemoryManagement = M68kMemoryManagement.None, ExceptionMode = M68kExceptionMode.Yolo,
            IncludedExportNames = [],
            CodeSizeOptimizations = new()
            {
                SizeFirstCosts = true, InlineMemoryHelpers = true, OptimizeRomRegisterTransfers = true
            }
        });
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (var a in new uint[] { 0, 1, 0x7fffffff, 0x80000000, uint.MaxValue })
        foreach (var b in new uint[] { 0, 1, 0x7fffffff, 0x80000000, uint.MaxValue - 2, uint.MaxValue - 1, uint.MaxValue })
        {
            var predicate = new GeneratedSizeFixtures.Bounds();
            var result = GeneratedSizeFixtures.Predicates(ref predicate, a, b);
            if (a == uint.MaxValue) result |= 64;
            if (b < uint.MaxValue - 1) result |= 128;
            Assert.Equal(result,
                Guest(program, model, 0, a, b, rom: true)[0]);
        }
    }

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

    [Fact]
    public void SequentialLongwordTransfersPreserveReadWriteOrder()
    {
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.TransferEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = true, RemoveRedundantTransport = true
            }
        };
        var before = AmigaM68kCompiler.Compile(request);
        var after = AmigaM68kCompiler.Compile(request with {
            CodeSizeOptimizations = request.CodeSizeOptimizations with { CompactGuestMemory = true }
        });
        Assert.True(after.Code.Length < before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 1, 0x7ffffffc, 0x93aa8123, uint.MaxValue })
        {
            uint salt = value ^ 0x45231a6e;
            var expected = Guest(before, model, 0, value, salt, rom: true);
            Assert.Equal(expected, Guest(after, model, 0, value, salt, rom: true));
        }
    }

    [Theory]
    [InlineData(nameof(GeneratedSizeFixtures.WideRegisterEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.WideNestedEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.WideTenEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ContextEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.UnusedLocalEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ObservedLocalEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.FrameFieldsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.IndexedBaseEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.PointerCompareEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ByteReturnEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ArgumentChainEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.JoinedCopiesEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.SharedReturnsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.RepeatedAddressEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ScalarReceiverEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ConstrainedReceiverEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.FrameIndexEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.SpillLoadEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.NestedPointerEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.UnreadFieldsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.JoinSuffixEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.AddressArgumentsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.WideFrameEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.FrameComparisonEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.LiveAcrossCallsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.NestedRecordEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ForwardedRegistersEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.FieldCopiesEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.FieldReadsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.IncomingSpillEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.WidePairsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.LongResultFlagsEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.StructInitializerEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ReassignRecordEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.ReturnRecordEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.RepeatedErrorEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.LiteralConsumerEntry))]
    public void PrivateRomRegisterArgumentsPreserveLiveValuesAndStack(string name)
    {
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + name,
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() { SizeFirstCosts = true }
        };
        var before = AmigaM68kCompiler.Compile(request);
        var after = AmigaM68kCompiler.Compile(request with {
            CodeSizeOptimizations = new() {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = true,
                EliminateRedundantInitialization = true, RemoveRedundantTransport = true,
                ShareInstructionTails = true, ShareReturnSequences = true, ClusterInternalCalls = true,
                ReuseIncomingArgumentHomes = true
            }
        });
        if (name is nameof(GeneratedSizeFixtures.WideRegisterEntry) or nameof(GeneratedSizeFixtures.UnusedLocalEntry)
            or nameof(GeneratedSizeFixtures.NestedRecordEntry) or nameof(GeneratedSizeFixtures.FieldCopiesEntry)
            or nameof(GeneratedSizeFixtures.UnreadFieldsEntry))
            Assert.True(after.Code.Length < before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 1, 0x7fff, 0x80000000, 0x93aa8123, uint.MaxValue })
        {
            uint salt = value ^ 0x45231a6e;
            var expected = Guest(before, model, 0, value, salt, rom: true);
            Assert.Equal(expected, Guest(after, model, 0, value, salt, rom: true));
        }
    }

    [Fact]
    public void ConstantSelectorsKeepVaryingAndByrefInputs()
    {
        M68kCompilationResult Compile(bool elide) => AmigaM68kCompiler.Compile(new() {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.SelectorsEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = true, ElideUnusedRegisterArguments = elide
            }
        });
        var before = Compile(false);
        var after = Compile(true);
        Assert.True(after.Code.Length < before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 1, 0x7fff, 0x80000000, 0x93aa8123, uint.MaxValue })
        {
            uint other = value ^ 0x81b3ee92;
            Assert.Equal(Guest(before, model, 0, value, other, rom: true),
                Guest(after, model, 0, value, other, rom: true));
        }
    }

    [Fact]
    public void ConstrainedPlatformConstantsRemoveOnlyUnreachableBranches()
    {
        M68kCompilationResult Compile(bool inline) => AmigaM68kCompiler.Compile(new() {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + nameof(GeneratedSizeFixtures.PlatformGetterEntry),
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = true, InlineMemoryHelpers = inline
            }
        });
        var before = Compile(false);
        var after = Compile(true);
        foreach (var member in new[] { "::UseOptionalPointer", "::UseOptionalFlag" })
        {
            Assert.Contains(member, before.Map);
            Assert.DoesNotContain(member, after.Map);
        }
        Assert.True(after.Code.Length < before.Code.Length);
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 1, 0x80000000, uint.MaxValue })
            Assert.Equal(Guest(before, model, 0, value, rom: true), Guest(after, model, 0, value, rom: true));
    }

    [Theory]
    [InlineData(nameof(GeneratedSizeFixtures.OutResultEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.OutAliasEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.OutLoopEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.OutReuseEntry))]
    [InlineData(nameof(GeneratedSizeFixtures.OutReadEntry))]
    public void PrivateOutputRegistersRespectFlowAndAliases(string name)
    {
        M68kCompilationResult Compile(bool compact) => AmigaM68kCompiler.Compile(new() {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + name,
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() {
                SizeFirstCosts = true, OptimizeRomRegisterTransfers = compact, ShareIdenticalMethods = true
            }
        });
        var before = Compile(false);
        var after = Compile(true);
        if (name == nameof(GeneratedSizeFixtures.OutResultEntry))
            Assert.True(after.Code.Length < before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 1, 2, 37, 0x7fffffff, 0x80000000, uint.MaxValue })
            Assert.Equal(Guest(before, model, 0, value, 0x8300000d, rom: true),
                Guest(after, model, 0, value, 0x8300000d, rom: true));
    }

    [Theory]

    [InlineData(nameof(GeneratedSizeFixtures.LowBitEntry), true)]
    [InlineData(nameof(GeneratedSizeFixtures.RotateSignEntry), false)]
    [InlineData(nameof(GeneratedSizeFixtures.LiteralEntry), true)]
    [InlineData(nameof(GeneratedSizeFixtures.MaskEntry), true)]
    public void PollingOptionsRetainTheSelectedTest(string entry, bool polling)
    {
        M68kCompilationResult Compile(bool keep) => AmigaM68kCompiler.Compile(new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + entry,
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Freestanding,
            OutputFormat = M68kOutputFormat.Hunk, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [], Hunk = new() { IncludeSymbols = false },
            CodeSizeOptimizations = new() {
                NarrowOperations = true, CompactGuestMemory = true, RemoveRedundantTransport = true,
                PreserveRotateOverflowTests = keep && !polling, PreservePollingPhase = keep && polling
            }
        });
        var compact = Compile(false);
        var timed = Compile(true);
        Assert.Equal(compact.Code.Length + 2, timed.Code.Length);
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68EC020 })
        foreach (uint value in new uint[] { 0, 1, 2, 0x80000000, 0x80000001, uint.MaxValue })
            Assert.Equal(Guest(compact, model, 0x10000, value), Guest(timed, model, 0x10000, value));
    }

    [Theory]
    [InlineData(nameof(GeneratedSizeFixtures.RomOrderedAccess))]
    [InlineData(nameof(GeneratedSizeFixtures.RomAliasingAccess))]
    [InlineData(nameof(GeneratedSizeFixtures.RomFieldAccess))]
    [InlineData(nameof(GeneratedSizeFixtures.ShortPredicateEntry))]
    public void SmallRomAccessorsKeepAccessOrderAndWidths(string name)
    {
        var request = new M68kCompilationRequest {
            AssemblyPath = typeof(GeneratedSizeFixtures).Assembly.Location,
            EntryPoint = typeof(GeneratedSizeFixtures).FullName + "::" + name,
            Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
            OutputFormat = M68kOutputFormat.KickstartRom, ExceptionMode = M68kExceptionMode.Yolo,
            MemoryManagement = M68kMemoryManagement.None, IncludedExportNames = [],
            CodeSizeOptimizations = new() { SizeFirstCosts = true }
        };
        var before = AmigaM68kCompiler.Compile(request);
        var after = AmigaM68kCompiler.Compile(request with {
            CodeSizeOptimizations = new() { SizeFirstCosts = true, InlineMemoryHelpers = true }
        });
        if (name == nameof(GeneratedSizeFixtures.RomFieldAccess))
            Assert.True(after.Code.Length < before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        if (name == nameof(GeneratedSizeFixtures.RomOrderedAccess))
            Assert.True(after.Code.Length <= before.Code.Length, $"{before.Code.Length} -> {after.Code.Length}");
        foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020 })
        foreach (uint value in new uint[] { 0, 0x7fff, 0x80000000, 0x93aa8123, uint.MaxValue })
        {
            uint salt = value ^ 0x45231a6e;
            Assert.Equal(Guest(before, model, 0, value, salt, rom: true),
                Guest(after, model, 0, value, salt, rom: true));
        }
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
    public static uint TransferEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var input = APTR.ReadUInt32(buffer, 0);
        // Both directions overlap. The forward case propagates the first
        // value through all the stores, the reverse case shifts the range.
        var next = APTR.FromPointer(buffer.Raw + 4);
        APTR.WriteUInt32(buffer, 24, ~input);
        APTR.WriteUInt32(buffer, 28, 0x9ca7d812);
        if ((input & 1) != 0) Transfer(buffer, next);
        else Transfer(next, buffer);
        return (input + APTR.ReadUInt32(buffer, 24)) ^ APTR.ReadUInt32(buffer, 28);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Transfer(APTR source, APTR destination)
    {
        APTR.WriteUInt32(destination, 0, APTR.ReadUInt32(source, 0));
        APTR.WriteUInt32(destination, 4, APTR.ReadUInt32(source, 4));
        APTR.WriteUInt32(destination, 8, APTR.ReadUInt32(source, 8));
        APTR.WriteUInt32(destination, 12, APTR.ReadUInt32(source, 12));
        APTR.WriteUInt32(destination, 16, APTR.ReadUInt32(source, 16));
        APTR.WriteUInt32(destination, 20, APTR.ReadUInt32(source, 20));
    }

    public static uint LiteralConsumerEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var value = APTR.ReadUInt32(buffer, 0);
        var offset = APTR.FromPointer(buffer.Raw + 244);
        if (value >= 0x80000000u)
            APTR.WriteUInt32(offset, 0, (value ^ 0x80000000u) + 256);
        else if (value > 255)
            APTR.WriteUInt32(offset, 0, value & 0x7fffu);
        else
            APTR.WriteUInt32(offset, 0, value | 512);
        return (value - 256) ^ APTR.ReadUInt32(offset, 0);
    }

    private struct ErrorRecord
    {
        public uint Reason, Detail;
    }

    public static uint RepeatedErrorEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var value = APTR.ReadUInt32(buffer, 0);
        var first = new ErrorRecord { Reason = 1, Detail = 2 };
        var second = new ErrorRecord { Reason = 3, Detail = 4 };
        bool ok = CheckValue(ref first, ref second, value);
        return (ok ? 1u : 0u) ^ first.Reason ^ (first.Detail << 8) ^
            (second.Reason << 16) ^ (second.Detail << 24);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckValue(ref ErrorRecord first, ref ErrorRecord second, uint value)
    {
        if (value == 0) return FailValue(ref first, 213);
        if (value == 1) return FailValue(ref second, 213);
        if (value == 0x7fff) return FailValue(ref first, 212);
        if (value == 0x80000000) { first.Detail = 213; return false; }
        if (value == uint.MaxValue) return FailValue(ref first, 213);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FailValue(ref ErrorRecord record, uint code)
    {
        record.Reason = code;
        return false;
    }

    public static uint LiteralEntry() => 65535;
    public static uint MaskEntry() => Mask(APTR.ReadUInt32(APTR.FromPointer(0x40000), 0));

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Mask([M68kRegister(M68kRegister.D0)] uint input)
    {
        if ((input & 0xFFFC07C0) == 0) APTR.WriteUInt32(APTR.FromPointer(0x40000), 8, input + 1);
        return input;
    }

    public static uint LowBitEntry() => LowBit(APTR.ReadUInt32(APTR.FromPointer(0x40000), 0));
    public static uint RotateSignEntry() => RotateSign(APTR.ReadUInt32(APTR.FromPointer(0x40000), 0));

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint LowBit([M68kRegister(M68kRegister.D0)] uint input)
    {
        if ((input & 1) != 0) APTR.WriteUInt32(APTR.FromPointer(0x40000), 8, 55);
        return 17;
    }

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint RotateSign([M68kRegister(M68kRegister.D0)] uint input)
    {
        uint rotated = (input >> 1) | (input << 31);
        if ((int)rotated >= 0) APTR.WriteUInt32(APTR.FromPointer(0x40000), 8, rotated);
        return 17;
    }

    public static uint ForwardedRegistersEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        var a = x + 7;
        var b = y - 11;
        var c = (x ^ y) * 3;
        var mixed = Forward(ref a, x, ref b, y, ref c, buffer);
        return mixed + (a ^ (b + c));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Forward(ref uint a, uint x, ref uint b, uint y, ref uint c, APTR buffer)
    {
        var first = RotateArguments(ref c, ref a, buffer, y, ref b, x);
        var next = RotateArguments(ref c, ref b, buffer, y + first, ref a, x);
        return first + next + x + y + a - b + c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint RotateArguments(ref uint a, ref uint b, APTR buffer, uint x, ref uint c, uint y)
    {
        a = (x ^ b) + c;
        b = a - y;
        APTR.WriteUInt32(buffer, 8, x + b);
        c += x ^ y;
        return a - c;
    }

    public static uint IncomingSpillEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        return ManyScalars(x, y, y + 3, x - y, (byte)x, x + 5, y - 6, x & y, (ushort)y,
            x - 9, x + y, x + 11, x - 12, y + 13, x ^ y, y + 15, (byte)y, (ushort)x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ManyScalars(uint a, uint b, uint c, uint d, byte e, uint f, uint g, uint h,
        ushort i, uint j, uint k, uint l, uint m, uint n, uint o, uint p, byte q, ushort r)
    {
        var first = MixScalars(p, q, r, o, h, e, f, g, i, j, l);
        var second = MixScalars(j, i, m, n, k, b, d, p, a, q, c);
        return first + second * 3 + (a ^ (b + f)) + (q ^ (h + r));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MixScalars(uint a, uint b, uint c, uint d, uint e, uint f,
        uint g, uint h, uint i, uint j, uint k) =>
        (a + b * 3) ^ (c - d * 5) ^ (e + f * 7) ^ (g - h * 9) ^ (i + j * 11) ^ k;

    private interface IOptionalPlatform
    {
        APTR Context { get; }
        bool Enabled { get; }
    }

    private struct AbsentPlatform : IOptionalPlatform
    {
        public APTR Context => APTR.Null;
        public bool Enabled => false;
    }

    private struct CountingPlatform : IOptionalPlatform
    {
        public uint Calls;
        public APTR Context { get { Calls++; return APTR.Null; } }
        public bool Enabled { get { Calls++; return (Calls & 2) != 0; } }
    }

    public static uint PlatformGetterEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint initial = APTR.ReadUInt32(buffer, 0);
        var absent = default(AbsentPlatform);
        var counting = new CountingPlatform { Calls = initial };
        uint result = WithOptions(ref absent, initial);
        APTR.WriteUInt32(buffer, 4, Observe(ref counting, result));
        APTR.WriteUInt32(buffer, 8, counting.Calls);
        return result ^ counting.Calls;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint WithOptions<T>(ref T platform, uint value) where T : struct, IOptionalPlatform
    {
        var pointer = platform.Context;
        if (pointer.IsNotNull) return UseOptionalPointer(pointer);
        if (platform.Enabled) return UseOptionalFlag(value);
        return unchecked(value + 17);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Observe<T>(ref T platform, uint value) where T : struct, IOptionalPlatform
    {
        var pointer = platform.Context;
        if (pointer.IsNotNull) return pointer.Raw;
        return platform.Enabled ? value : ~value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint UseOptionalPointer(APTR pointer) => APTR.ReadUInt32(pointer, 12);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint UseOptionalFlag(uint value) => (value >> 3) ^ (value << 7);

    public static uint ConstrainedReceiverEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var first = new Accumulator { Value = APTR.ReadUInt32(buffer, 0) };
        var second = new Accumulator { Value = APTR.ReadUInt32(buffer, 4) };
        var seed = Step(ref first, second.Value, buffer);
        return Step(ref second, seed, buffer) ^ second.Value ^ first.Value;
    }

    private interface IAccumulator
    {
        uint Mix(uint value, APTR buffer, uint offset, uint salt);
    }

    private struct Accumulator : IAccumulator
    {
        public uint Value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Mix(uint value, APTR buffer, uint offset, uint salt)
        {
            Value = unchecked((Value ^ value) + salt);
            APTR.WriteUInt32(buffer, (int)offset, Value);
            return Value ^ value;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Step<T>(ref T receiver, uint seed, APTR buffer) where T : struct, IAccumulator =>
        receiver.Mix(seed, buffer, 8, 201) ^ receiver.Mix(seed + 1, buffer, 12, 453);

    public static uint ScalarReceiverEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var first = new WordState { Value = APTR.ReadUInt32(buffer, 0) };
        var second = new WordState { Value = APTR.ReadUInt32(buffer, 4) };
        var seed = first.Next(second.Value);
        var result = second.Store(buffer, seed, first.Value, second.Value, 8);
        return result ^ first.Store(buffer, result, seed, first.Value, 12) ^ second.Next(seed);
    }

    private struct WordState
    {
        public uint Value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Next(uint salt) => unchecked((Value ^ salt) + 1);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Store(APTR buffer, uint seed, uint a, uint b, int offset)
        {
            uint x = Next(a) ^ unchecked(seed + b);
            APTR.WriteUInt32(buffer, offset, x);
            return x ^ Value;
        }
    }

    public struct Chunk
    {
        public uint First, Second, Third, Fourth, Last;
    }

    public struct Payload
    {
        public Chunk Begin, Middle, End;
        public uint Marker;
        public ushort Tag;
    }

    public struct Packet
    {
        public uint Version;
        public Payload Data;
        public ushort Fence;
    }

    public static uint FieldCopiesEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        Packet source = default, destination = default;
        source.Version = y;
        source.Data.Begin.First = x;
        source.Data.Begin.Last = y;
        source.Data.End.Third = unchecked(x + y);
        source.Data.Marker = x ^ (y >> 1);
        source.Data.Tag = (ushort)(x >> 16);
        destination.Version = x;
        destination.Fence = (ushort)y;
        CopyFields(ref source, ref destination);
        CopyFields(ref destination, ref destination);
        APTR.WriteUInt32(buffer, 4, destination.Data.Middle.First ^ destination.Data.End.Third);
        APTR.WriteUInt32(buffer, 8, destination.Data.Marker + destination.Data.Middle.Last);
        APTR.WriteUInt32(buffer, 12, (uint)destination.Data.Tag << 16 | destination.Fence);
        return source.Version ^ destination.Version ^ destination.Data.Begin.First ^ source.Data.Begin.Last;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyFields(ref Packet source, ref Packet target)
    {
        var snapshot = source.Data;
        source.Data.Begin.Last++;
        target.Data = snapshot;
        target.Data.Middle = target.Data.Begin;
        target.Data.Begin.First ^= source.Version;
    }

    public static uint FrameIndexEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var x = APTR.ReadUInt32(buffer, 0);
        var y = APTR.ReadUInt32(buffer, 4);
        UpdateSlot(ref x, ref y, x);
        if ((x & 1) != 0) UpdateSlot(ref y, ref x, y);
        UpdateSlot(ref x, ref y, y);
        APTR.WriteUInt32(buffer, Slot(2), x);
        APTR.WriteUInt32(buffer, Slot(4), y);
        return x ^ y;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Slot(int index) => 4 + index * 4;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdateSlot(ref uint x, ref uint y, uint old)
    {
        x ^= y;
        y = unchecked((x & 1) == 0 ? y + old : old - x);
    }

    public static uint SharedReturnsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0);
        if (x == 0) return 7;
        APTR.WriteUInt8(buffer, 8, 1);
        if (x == 1) return 7;
        if (x == 0x7fff) return 8;
        APTR.WriteUInt8(buffer, 9, 2);
        if ((int)x < 0 && x != uint.MaxValue) return 7;
        return x ^ APTR.ReadUInt32(buffer, 4);
    }

    public static uint RepeatedAddressEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0);
        uint y = APTR.ReadUInt32(buffer, 4);
        Accumulate(ref x, ref y);
        Accumulate(ref y, ref x);
        Accumulate(ref x, ref y);
        Accumulate(ref x, ref x);
        APTR.WriteUInt32(buffer, 8, x);
        return y;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Accumulate(ref uint x, ref uint y)
    {
        x = unchecked(x + y + 1);
        y ^= x;
    }

    public static uint ShortPredicateEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0);
        uint y = APTR.ReadUInt32(buffer, 4);
        uint flags = Fits(x, y) ? 1u : 0u;
        if (Fits(x, 1)) flags |= 2;
        if (Fits(1, y)) flags |= 4;
        return flags;
    }

    private static bool Fits(uint start, uint size) => start <= uint.MaxValue - size;

    public static uint ByteReturnEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint state = APTR.ReadUInt32(buffer, 4);
        uint result = ByteResult(ref state, buffer, 0) ? 1u : 0u;
        if (ByteResult(ref state, buffer, 1)) result |= 2;
        if (ByteResult(ref state, buffer, 2)) result |= 4;
        if (ByteResult(ref state, buffer, 3)) result |= 8;
        return result ^ state;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ByteResult(ref uint state, APTR buffer, int index)
    {
        var value = APTR.ReadUInt8(buffer, index);
        if (value == 0) return false;
        if (value == 255) return true;
        // The store can leave different flags from the Boolean result.
        bool low = value < 128;
        state = unchecked(state + value);
        return low;
    }

    public static uint ArgumentChainEntry()
    {
        var start = APTR.FromPointer(0x40000);
        var other = APTR.FromPointer(start.Raw + 4);
        uint state = APTR.ReadUInt32(start, 0);
        var third = APTR.FromPointer(start.Raw + 8);
        var fourth = APTR.FromPointer(start.Raw + 12);
        var first = ChainStep(ref state, start, other, third, fourth);
        return first ^ ChainStep(ref state, other, start, fourth, third) ^ state;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ChainStep(ref uint state, APTR a, APTR b, APTR c, APTR d)
    {
        var left = APTR.ReadUInt32(a, 0);
        if (ByteResult(ref state, b, 0)) APTR.WriteUInt32(c, 0, left);
        if (ByteResult(ref state, b, 1)) APTR.WriteUInt32(d, 0, state);
        return left ^ APTR.ReadUInt32(a, 0) ^ APTR.ReadUInt32(b, 0) ^ c.Raw ^ d.Raw;
    }

    public static uint JoinedCopiesEntry()
    {
        var p = APTR.FromPointer(0x40000);
        APTR.WriteUInt32(p, 8, APTR.ReadUInt32(p, 0));
        APTR.WriteUInt16(p, 12, APTR.ReadUInt16(p, 4));
        APTR.WriteUInt8(p, 14, APTR.ReadUInt8(p, 1));
        var low = APTR.ReadUInt8(p, 3);
        // Both paths enter the store. A branch to this instruction must
        // prevent the load on just one path being fused with it.
        var result = low != 0 ? APTR.ReadUInt32(p, 4) : APTR.ReadUInt32(p, 8);
        APTR.WriteUInt32(p, 16, result);
        return APTR.ReadUInt32(p, 16);
    }

    public static uint PointerCompareEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var a = APTR.ReadUInt32(buffer, 0);
        var b = APTR.ReadUInt32(buffer, 4);
        return CompareAddresses(ref b, APTR.FromPointer(a), APTR.FromPointer(b)) ^
            CompareAddresses(ref a, APTR.FromPointer(b), APTR.FromPointer(a)) ^
            CompareAddresses(ref b, APTR.FromPointer(a), APTR.FromPointer(a));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint CompareAddresses(ref uint x, APTR left, APTR right)
    {
        var a = left.Raw;
        var b = right.Raw;
        if (a == 0) return x;
        if (a == b) return unchecked(x + a);
        if (b < a) return unchecked(a - b);
        return (int)a < (int)b ? a : b;
    }

    public static uint IndexedBaseEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var input = APTR.ReadUInt32(buffer, 0);
        return InspectRecords(ref input, buffer, (int)(input & 4));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint InspectRecords(ref uint context, APTR buffer, int offset)
    {
        // The record probe can consume its last copy of the indexed base.
        // The caller must still see the original base for both following reads.
        var empty = EmptyRecord(ref context, buffer, offset);
        return APTR.ReadUInt32(buffer, 0) ^ (empty ? 0u : APTR.ReadUInt32(buffer, offset + 4));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmptyRecord(ref uint context, APTR buffer, int offset) =>
        APTR.ReadUInt32(buffer, offset + 4) == 0 || APTR.ReadUInt8(buffer, offset + 1) == 0;

    public static uint UnusedLocalEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var pair = default(AccessorPair);
        var value = IgnorePair(ref pair, APTR.ReadUInt32(buffer, 0));
        APTR.WriteUInt32(buffer, 4, value);
        return value;
    }

    public static uint FrameFieldsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        AccessorPair left, right;
        left.Left = APTR.ReadUInt32(buffer, 0);
        left.Right = APTR.ReadUInt32(buffer, 4);
        right.Left = unchecked(left.Left + 19);
        right.Right = left.Right ^ 42;
        if (left.Left != 0) right.Right = ObservePair(ref right, ref left, left.Left);
        var value = TenArguments(ref left.Right, right.Right, right.Left, left.Left,
            left.Right, right.Left, left.Left, right.Right, left.Right, ref right.Left);
        APTR.WriteUInt32(buffer, 4, left.Right);
        APTR.WriteUInt32(buffer, 8, right.Left);
        return value ^ left.Left ^ right.Right;
    }

    public static uint ObservedLocalEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var pair = default(AccessorPair);
        var value = IgnorePair(ref pair, APTR.ReadUInt32(buffer, 0));
        if (value != 0) pair.Right = value;
        var result = ObservePair(ref pair, ref pair, value);
        APTR.WriteUInt32(buffer, 4, pair.Left);
        return result ^ pair.Right;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint IgnorePair(ref AccessorPair pair, uint value) => unchecked(value * 3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ObservePair(ref AccessorPair a, ref AccessorPair b, uint value)
    {
        a.Left = unchecked(value + a.Left);
        b.Right ^= b.Left;
        return b.Left;
    }

    public static uint ContextEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var a = APTR.ReadUInt32(buffer, 0);
        var b = APTR.ReadUInt32(buffer, 4);
        var x = ChangeContext(ref a, ref b, 5);
        var y = ChangeContext(ref b, ref a, x);
        var z = ChangeContext(ref a, ref a, y);
        APTR.WriteUInt32(buffer, 4, b);
        return unchecked(a + x + y + z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ChangeContext(ref uint a, ref uint b, uint extra)
    {
        b ^= a;
        a = unchecked(a + extra);
        return unchecked(b - extra);
    }

    public static uint WideTenEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var a = APTR.ReadUInt32(buffer, 0);
        var b = APTR.ReadUInt32(buffer, 4);
        var x = TenArguments(ref a, b, 1, 2, 3, 4, 5, 6, 7, ref b);
        var y = TenArguments(ref b, x, 11, 12, 13, 14, 15, 16, 17, ref a);
        APTR.WriteUInt32(buffer, 4, a);
        return unchecked(x + y + b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint TenArguments(ref uint a, uint b, uint c, uint d, uint e, uint f, uint g, uint h, uint i, ref uint j)
    {
        var t = MixEight(b, c, d, e, f, g, h, i);
        a ^= t;
        j = unchecked(a + h + j);
        return t ^ j;
    }

    public struct NumberFields
    {
        public uint First, Second, Third;
        public ushort Short;
        public byte Last;
    }

    public struct Envelope
    {
        public uint Prefix;
        public NumberFields Payload;
    }

    public static uint NestedRecordEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        Envelope record = default;
        uint initial = APTR.ReadUInt32(buffer, 0), salt = APTR.ReadUInt32(buffer, 4);
        SetNestedRecord(ref record, initial, salt);
        var copy = record.Payload;
        APTR.WriteUInt32(buffer, 4, record.Payload.Third);
        SetNestedRecord(ref record, salt, initial);
        APTR.WriteUInt32(buffer, 8, copy.Second ^ record.Payload.Second);
        APTR.WriteUInt32(buffer, 12, (uint)record.Payload.Short + copy.Short);
        return record.Prefix ^ record.Payload.First ^ copy.First ^ record.Payload.Last;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetNestedRecord(ref Envelope target, uint x, uint y)
    {
        target.Prefix = unchecked(x + 1);
        target.Payload.First = x;
        target.Payload.Second = y;
        target.Payload.Third = x ^ y;
        target.Payload.Short = (ushort)y;
        target.Payload.Last = (byte)(x >> 24);
    }

    public static uint FieldReadsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var record = new NumberFields {
            First = APTR.ReadUInt32(buffer, 0), Second = APTR.ReadUInt32(buffer, 4)
        };
        var other = record;
        var a = ReadFields(ref record, ref record);
        var b = ReadFields(ref record, ref other);
        return (a ^ b) + record.Second + other.First;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadFields(ref NumberFields record, ref NumberFields alias)
    {
        var sum = record.First - record.Second;
        if (record.First > 2) sum += record.First & record.Second;
        alias.First = unchecked(sum + 5);
        sum ^= record.First;
        UpdateField(ref alias, record.First);
        return (record.Second + record.First) ^ sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdateField(ref NumberFields item, uint value) => item.Second += value;

    public static uint WidePairsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        var first = unchecked((ulong)M68kRuntime.CombineInt64(y, x));
        var second = unchecked((ulong)M68kRuntime.CombineInt64(x + y, x ^ y));
        var both = MergePositions(x, first, buffer, y, second, x ^ 4);
        var low = M68kRuntime.SplitUInt64(both, out var high);
        return (low + y) ^ (high - x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong MergePositions(uint lead, ulong left, APTR target, uint middle, ulong right, uint last)
    {
        var value = (left + middle) ^ (right - last);
        APTR.WriteUInt32(target, 4, M68kRuntime.SplitUInt64(left, out var upper) + lead);
        return value + upper;
    }

    public static uint OutLoopEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var x = APTR.ReadUInt32(buffer, 0);
        var first = ScanValue(x, out var a);
        var second = ScanValue(first, out var b);
        APTR.WriteUInt32(buffer, 8, a.Raw);
        return (a.Raw ^ second) + first - b.Raw;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ScanValue(uint x, out APTR found)
    {
        found = APTR.Null;
        uint count = x & 7;
        while (count != 0)
        {
            if ((x & 2) != 0) found = APTR.FromPointer(0x1200 + count);
            x = (x >> 1) ^ count;
            --count;
        }
        return x ^ 0x54001111;
    }

    public static uint OutReuseEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var x = APTR.ReadUInt32(buffer, 0);
        var a = Factor(x, out var result);
        APTR.WriteUInt32(buffer, 8, result);
        var b = Factor(result, out result);
        return a ^ (result + b);
    }

    public static uint OutReadEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var x = APTR.ReadUInt32(buffer, 0);
        var slot = APTR.ReadUInt32(buffer, 4);
        var answer = Increment(x, ref slot);
        APTR.WriteUInt32(buffer, 8, slot);
        return answer ^ slot;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Increment(uint x, ref uint result)
    {
        var seen = result;
        if (x != 0) result = x + 17;
        return seen;
    }

    public static uint OutResultEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var x = APTR.ReadUInt32(buffer, 0);
        var first = Factor(x, out var a);
        var second = Factor(first, out var b);
        APTR.WriteUInt32(buffer, 8, a);
        return (a ^ second) + first - b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Factor(uint x, out uint adjustment)
    {
        adjustment = x + 1;
        if (x == 0) return 7;
        if ((x & 1) != 0) adjustment = x ^ 0x8a123456;
        return x * 5 + 2;
    }

    public static uint OutAliasEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0);
        uint y = APTR.ReadUInt32(buffer, 4);
        var a = Publish(x, out y, ref y);
        APTR.WriteUInt32(buffer, 8, y);
        var b = Publish(x, out var other, ref y);
        return a ^ (b + other);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Publish(uint x, out uint result, ref uint observer)
    {
        result = x + 13;
        var seen = observer;
        result = x - 9;
        return seen;
    }

    public static uint LongResultFlagsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        // The low byte can be zero while other bits (including the sign) are set.
        uint result = MaskLong(x) == 0 ? 17u : 7u;
        if (MaskLong(y) != 0) result ^= 29;
        if (MaskLong(x ^ 0x80000000) == 0) result += 5;
        if (MixedFlags(x, y) != 0) result |= 0x400;
        if (MixedFlags(y, x) == 0) result |= 0x200;
        APTR.WriteUInt32(buffer, 8, result);
        return result ^ MaskLong(y + x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MaskLong(uint value) => value & 0x8000ff00;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MixedFlags(uint value, uint selector)
    {
        if ((selector & 1) != 0) return value;
        return value + 1;
    }

    public struct BuildRecord
    {
        public uint Position, Flags, Width, Height, Row;
    }

    public static uint StructInitializerEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var record = new BuildRecord
        {
            Position = APTR.ReadUInt32(buffer, 0), Row = APTR.ReadUInt32(buffer, 4), Width = 7
        };
        return RecordValue(ref record);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint RecordValue(ref BuildRecord record) =>
        record.Position + record.Flags + record.Width + record.Height + record.Row;

    public static uint ReassignRecordEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        var record = new BuildRecord { Position = x, Width = 3, Height = y };
        // The second initializer observes the old record before assigning it.
        record = new BuildRecord { Position = y, Row = RecordValue(ref record), Flags = x };
        return RecordValue(ref record);
    }

    public static uint ReturnRecordEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var record = NewRecord(APTR.ReadUInt32(buffer, 0), APTR.ReadUInt32(buffer, 4));
        APTR.WriteUInt32(buffer, 8, record.Flags ^ record.Row);
        return RecordValue(ref record);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BuildRecord NewRecord(uint x, uint y) =>
        new() { Position = x, Flags = x + 5, Row = y, Height = x ^ y };

    public static uint SpillLoadEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        uint a = SpillMix(x), b = SpillMix(y), c = SpillMix(a ^ b);
        uint d = SpillMix(x ^ a), e = SpillMix(y ^ b), f = SpillMix(d ^ c);
        uint g = SpillMix(c ^ e), h = SpillMix(b ^ f), i = SpillMix(g ^ x);
        uint j = SpillMix(a ^ e), k = SpillMix(f ^ y), l = SpillMix(h ^ c);
        uint m = SpillMix(x ^ g), n = SpillMix(y ^ h), o = SpillMix(b ^ d);
        APTR.WriteUInt32(buffer, 4, x ^ m ^ d ^ b ^ n ^ a ^ h ^ g);
        if (x != 0)
            APTR.WriteUInt32(buffer, 8, o + y + g + e + i + h + a + m);
        return (a + b + c + d + e + f + g + h) ^ (i + j + k + l + m + n + o + x + y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint SpillMix(uint data) => (data * 5 + 13) ^ (data >> 9);

    private struct Pointers
    {
        public APTR Start, End;
        public bool Active;
    }

    private struct RangeState
    {
        public uint Field;
        public Pointers Range;
    }

    public static uint NestedPointerEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        RangeState record = default;
        uint initial = APTR.ReadUInt32(buffer, 0), salt = APTR.ReadUInt32(buffer, 4);
        SetRange(ref record, initial, salt);
        var copy = record.Range;
        APTR.WriteUInt32(buffer, 0, record.Range.Start.Raw);
        SetRange(ref record, salt, initial);
        APTR.WriteUInt32(buffer, 4, record.Range.End.Raw);
        return copy.Start.Raw ^ record.Range.Start.Raw ^ (record.Range.Active ? 5u : 7u);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetRange(ref RangeState target, uint x, uint y)
    {
        target.Range.Start = APTR.FromPointer(x);
        target.Range.End = APTR.FromPointer(y);
        target.Range.Active = x < y;
    }

    public static uint UpdateWordFlags()
    {
        var words = (ushort*)APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        *words |= 0x8000;
        words++;
        *words |= 0x2000;
        return APTR.ReadUInt32(APTR.FromPointer(0x40004), 0);
    }

    public static uint UnreadFieldsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        AccessorPair pair;
        pair.Left = PublishUnusedField(APTR.ReadUInt32(buffer, 0), buffer);
        pair.Right = APTR.ReadUInt32(buffer, 4);
        var value = IgnorePair(ref pair, APTR.ReadUInt32(buffer, 8));
        APTR.WriteUInt32(buffer, 4, value);
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint PublishUnusedField(uint original, APTR buffer)
    {
        APTR.WriteUInt32(buffer, 8, original ^ 99);
        return original + 1;
    }

    public static uint DisplacedUpdateEntry()
    {
        var p = APTR.FromPointer(APTR.ReadUInt32(APTR.FromPointer(0x40000), 0));
        APTR.WriteUInt32(p, 30, 0x5a5a5a5au);
        return DisplacedUpdate(p, APTR.ReadUInt32(p, 0));
    }

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint DisplacedUpdate([M68kRegister(M68kRegister.A6)] APTR p,
        [M68kRegister(M68kRegister.D0)] uint mask)
    {
        APTR.AndUInt32(p, 30, mask);
        FinishDisplacedUpdate(p);
        return APTR.ReadUInt32(p, 30);
    }

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishDisplacedUpdate([M68kRegister(M68kRegister.A6)] APTR p)
    {
        if (APTR.DecrementByteIsNegative(p, 4))
            APTR.WriteUInt16(p, 6, 0x4000);
    }

    public static uint JoinSuffixEntry()
    {
        var p = APTR.FromPointer(0x40000);
        var value = APTR.ReadUInt32(p, 0);
        var salt = APTR.ReadUInt32(p, 4);
        uint code;
        if (value == 1)
        {
            APTR.WriteUInt32(p, 8, value);
            code = 42;
        }
        else if (value == 0x7fff)
        {
            APTR.WriteUInt32(p, 8, salt);
            code = 41;
        }
        else if ((int)value < 0)
        {
            APTR.WriteUInt32(p, 12, value);
            code = 42;
        }
        else if (value == salt)
        {
            code = 7;
        }
        else
        {
            APTR.WriteUInt32(p, 12, salt);
            code = 42;
        }
        // A shared suffix must preserve the separate inputs to this join.
        APTR.WriteUInt32(p, 16, code);
        return (value ^ salt) + code;
    }

    public static uint PairOrderEntry()
    {
        var p = APTR.FromPointer(0x40000);
        var a = unchecked((ulong)M68kRuntime.CombineInt64(APTR.ReadUInt32(p, 0), APTR.ReadUInt32(p, 4)));
        return PairOrder(a, 0x800000007fffffffUL);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint PairOrder(ulong a, ulong b)
    {
        uint result = a == b ? 4u : 0u;
        if (a < b) result |= 1;
        if (a > b) result |= 2;
        if (a <= b) result |= 8;
        if (a >= b) result |= 16;
        return result;
    }

    public interface IBounds
    {
        bool Contains(uint address, uint length);
        bool Contains(APTR p, uint count);
        bool Negative(int n);
        bool Equal(uint a, uint b);
    }

    public struct Bounds : IBounds
    {
        public bool Contains(uint address, uint length) => address <= uint.MaxValue - length;
        public bool Contains(APTR p, uint count) => p.Raw <= uint.MaxValue - count;
        public bool Negative(int n) => n < 0;
        public bool Equal(uint a, uint b) => a == b;
    }

    public static uint PredicatesEntry()
    {
        var p = APTR.FromPointer(0x40000);
        var predicate = new Bounds();
        var a = APTR.ReadUInt32(p, 0);
        var b = APTR.ReadUInt32(p, 4);
        return Predicates(ref predicate, a, b) | AddressTests(ref predicate, APTR.FromPointer(a), APTR.FromPointer(b));
    }

    // Inlining can expose a comparison of a pointer with an unsigned
    // bound under a previously folded zero test. Cover both directions.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint AddressTests<T>(ref T predicate, APTR a, APTR b) where T : struct, IBounds
    {
        uint result = 0;
        if (!predicate.Contains(a, 1)) result |= 64;
        if (predicate.Contains(b, 2)) result |= 128;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint Predicates<T>(ref T predicate, uint a, uint b) where T : struct, IBounds
    {
        uint result = 0;
        if (!predicate.Contains(a, b)) result |= 1;
        if (predicate.Negative(unchecked((int)a))) result |= 2;
        if (predicate.Equal(a, b)) result |= 4;
        if (predicate.Contains(b, a)) result |= 8;
        var both = predicate.Contains(a, a);
        if (!both) result |= 16;
        if (both && predicate.Equal(0, b)) result |= 32;
        return result;
    }

    // Mix state carried over two calls with temporary pointers, an out
    // slot and a scalar argument. All four addresses remain live.
    public static uint AddressArgumentsEntry()
    {
        var p = APTR.FromPointer(0x40000);
        var q = APTR.FromPointer(0x40004);
        var a = new AccessorCell { Value = APTR.ReadUInt32(p, 0) };
        var b = new AccessorCell { Value = APTR.ReadUInt32(q, 0) };
        var first = AddressArguments(ref a, p, ref b, out var saved, q, 0);
        var last = AddressArguments(ref b, q, ref a, out var next, p, saved);
        return (a.Value ^ b.Value) + first + last + next;
    }

    private struct AccessorCell
    {
        internal uint Value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Sample(APTR p, APTR q) => (Value ^ APTR.ReadUInt32(p, 0)) + APTR.ReadUInt32(q, 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint AddressArguments(ref AccessorCell a, APTR p, ref AccessorCell b,
        out uint output, APTR q, uint salt)
    {
        output = a.Sample(q, p) + b.Sample(p, q) + salt;
        a.Value += output;
        b.Value ^= APTR.ReadUInt32(q, 0);
        return a.Value * 2 + b.Value;
    }

    public static uint SelectorsEntry()
    {
        var p = APTR.FromPointer(0x40000);
        uint state = APTR.ReadUInt32(p, 0);
        uint first = Select(ref state, p, 0, true, APTR.ReadUInt32(p, 4), 0x10200u);
        uint next = Select(ref state, p, 7, true, first, 0x10200u);
        return (next ^ state) + first;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Select(ref uint state, APTR p, uint op, bool commit, uint value, uint mask)
    {
        if (!commit)
        {
            state = value + 5;
            APTR.WriteUInt32(p, 4, state);
        }
        if (mask != 0x10200u) return state ^ 0xff00ffu;
        uint result = op == 0 ? state + value : state ^ value;
        state += APTR.ReadUInt32(p, 4) + op;
        return result ^ mask;
    }

    // Exercise frame slots at offset zero and nonzero displacements. Use
    // different halves, modify both through a byref and consume flags after
    // reloading. The calls must preserve all surrounding live words.
    public static uint WideFrameEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        var a = unchecked((ulong)M68kRuntime.CombineInt64(x, y));
        var b = unchecked((ulong)M68kRuntime.CombineInt64(y, x));
        var c = (a + x) ^ b;
        MixPositions(ref a, ref b, ref c);
        if (b < c) a += b;
        MixPositions(ref c, ref a, ref b);
        var low = M68kRuntime.SplitUInt64((a - b) ^ c, out var high);
        APTR.WriteUInt32(buffer, 0, high);
        return (low + x) ^ (high - y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MixPositions(ref ulong a, ref ulong b, ref ulong c)
    {
        var value = a;
        a = b + 1;
        b ^= c;
        c -= value;
    }

    private struct AddressRecord
    {
        public uint First, Second, Third;
        public APTR Last;
    }

    public static uint AddressFieldEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        var record = new AddressRecord {
            First = APTR.ReadUInt32(buffer, 0),
            Second = 23, Third = 42,
            Last = APTR.FromPointer(APTR.ReadUInt32(buffer, 4))
        };
        WriteAddressRecord(buffer, in record);
        return APTR.ReadUInt32(buffer, 20);
    }

    private static void WriteAddressRecord(APTR buffer, in AddressRecord record)
    {
        APTR.WriteUInt32(buffer, 8, record.First);
        APTR.WriteUInt32(buffer, 12, record.Second);
        APTR.WriteUInt32(buffer, 16, record.Third);
        APTR.WriteUInt32(buffer, 20, record.Last.Raw);
    }

    public static uint FrameComparisonEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint first = APTR.ReadUInt32(buffer, 0), second = APTR.ReadUInt32(buffer, 4);
        uint x = first, y = second;
        AddToFrame(ref x, ref y);
        uint result = x < second ? first + y : second - x;
        if (y >= first) result ^= 0x80000000u;
        if (x != 1) result += x;
        APTR.WriteUInt32(buffer, 0, x);
        APTR.WriteUInt32(buffer, 4, y);
        return result;
    }

    private static void AddToFrame(ref uint x, ref uint y)
    {
        x++;
        y -= 3;
    }

    public static uint ExitWorkEntry()
    {
        var p = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(p, 0);
        uint y = APTR.ReadUInt32(p, 4);
        if (x == 0) return FinishExit(p, x, x, 101) + 77;
        if (x == 1) return FinishExit(p, x, y, 101) + 77;
        if (x == 2) return FinishExit(p, x, y, 202) + 77;
        if (x == 3) return FinishExit(p, x, y, 303) + 77;
        if (x == 5) return FinishExit(p, x, y, 404) + 77;
        if (x < 7) return FinishExit(p, y, x, 505) + 77;
        return FinishExit(p, x, y, x) + 78;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint FinishExit(APTR p, uint left, uint right, uint code)
    {
        APTR.WriteUInt32(p, 8, left + code);
        APTR.WriteUInt32(p, 12, right - left);
        return (left ^ code) + right;
    }

    public static uint PreservedInputAddress() =>
        unchecked((uint)(nuint)(delegate*<uint, uint>)&PreservedInput);

    [M68kInternalRegisterAbi, M68kPreserveD1]
    private static uint PreservedInput([M68kRegister(M68kRegister.D1)] uint value) =>
        value == 0 ? 123u : ConsumeOther(value + 1, 0x12345678);

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ConsumeOther([M68kRegister(M68kRegister.D0)] uint first,
        [M68kRegister(M68kRegister.D1)] uint other) => first ^ other;

    // A long-lived source and loop inputs compete with short-lived
    // arguments. Keep enough results live to require real spill slots.
    public static uint LiveAcrossCallsEntry()
    {
        var buffer = APTR.FromPointer(0x40000);
        uint x = APTR.ReadUInt32(buffer, 0), y = APTR.ReadUInt32(buffer, 4);
        uint a = SpillMix(x), b = SpillMix(y), c = SpillMix(x + y);
        uint d = SpillMix(x ^ a), e = SpillMix(y ^ b), f = SpillMix(d ^ c);
        uint g = SpillMix(c ^ e), h = SpillMix(b ^ f), i = SpillMix(g ^ x);
        uint j = SpillMix(a ^ e), k = SpillMix(f ^ y), l = SpillMix(h ^ c);
        for (int n = 0; n < 5; n++)
        {
            a = (x & 1) != 0 ? SpillMix(a + b) : SpillMix(a ^ c);
            g = SpillMix(g + e + y);
            x = (x >> 1) ^ SpillMix(h + x + a + g);
        }
        APTR.WriteUInt32(buffer, 8, x + d + g + j);
        return (a + b + c + d + e + f + g + h) ^ (i + j + k + l + x + y);
    }

    public struct AccessorPair
    {
        public uint Left, Right;
    }

    public static uint RomFieldAccess()
    {
        var address = APTR.FromPointer(0x40000);
        AccessorPair fields;
        fields.Left = APTR.ReadUInt32(address, 0);
        fields.Right = APTR.ReadUInt32(address, 4);
        var a = SumFields(ref fields);
        fields.Right = a;
        var b = SumFields(ref fields);
        APTR.WriteUInt32(address, 4, b);
        return a ^ b;
    }

    public static uint SumFields(ref AccessorPair fields) => unchecked(fields.Left + fields.Right);

    public static uint RomOrderedAccess()
    {
        var address = APTR.FromPointer(0x40000);
        var value = ReadBoth(address);
        APTR.WriteUInt16(address, 4, (ushort)value);
        return value ^ ReadBoth(address);
    }

    public static uint ReadBoth(APTR address) =>
        unchecked(APTR.ReadUInt32(address, 0) + APTR.ReadUInt16(address, 4));

    public static uint RomAliasingAccess()
    {
        var first = APTR.FromPointer(0x40000);
        var second = APTR.FromPointer(0x40004);
        StoreAndRead(first, second, APTR.ReadUInt8(first, 1));
        var a = StoreAndRead(second, second, 0x9d);
        return a ^ StoreAndRead(first, second, 0xf1);
    }

    public static uint StoreAndRead(APTR target, APTR source, byte value)
    {
        APTR.WriteUInt8(target, 1, value);
        return APTR.ReadUInt16(source, 0);
    }

    public static uint WideRegisterEntry()
    {
        var input = APTR.ReadUInt32(APTR.FromPointer(0x40000), 0);
        var a = MixEight(input, 2, 3, 4, 5, 6, 7, 8);
        var b = MixEight(a, 21, 31, 41, 51, 61, 71, 81);
        return MixEight(b, 23, 33, 43, 53, 63, 73, 83);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MixEight(uint a, uint b, uint c, uint d, uint e, uint f, uint g, uint h) =>
        unchecked(((a + c) ^ (b - d)) + ((e ^ g) - (f + h)));

    public static uint WideNestedEntry()
    {
        var output = APTR.FromPointer(0x40000);
        var a = APTR.ReadUInt32(output, 0);
        var b = APTR.ReadUInt32(output, 4);
        var state = a ^ b;
        var first = Update(output, a, b, state, ref state);
        var next = Update(output, b, a, first, ref state);
        return unchecked(first + next + state + a + b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Update(APTR output, uint x, uint y, uint seed, ref uint state)
    {
        var mix = MixEight(state, seed, y, x, x ^ seed, y ^ seed, x, y);
        state = mix ^ x ^ y;
        APTR.WriteUInt32(output, 4, state);
        return unchecked(mix + seed);
    }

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
