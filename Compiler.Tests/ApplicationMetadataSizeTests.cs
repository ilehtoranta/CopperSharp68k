using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed partial class CompilerExecutionTests
{
	[Theory]
	[InlineData(M68kPeepholeOptimizationMode.FixedPoint)]
	[InlineData(M68kPeepholeOptimizationMode.Disabled)]
	public void ApplicationMetadataCompactExceptionPathsExecute(M68kPeepholeOptimizationMode mode)
	{
		foreach (var flags in Enumerable.Range(0, 8))
		{
			var result = M68kCompiler.Compile(new M68kCompilationRequest {
				AssemblyPath = FixtureAssembly, EntryPoint = typeof(ApplicationMetadataFixtures).FullName + "::ExceptionPaths",
				Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
				ExceptionMode = M68kExceptionMode.Full, IncludedExportNames = [], Hunk = new() { IncludeSymbols = false },
				PeepholeOptimization = mode, CodeSizeOptimizations = new() {
					PruneApplicationUnwindMetadata = (flags & 1) != 0, NarrowApplicationExceptionSites = (flags & 2) != 0,
					ShareApplicationUnwindRestores = (flags & 4) != 0 }
			});
			Assert.Equal((flags & 2) != 0, result.Map.Contains("pass=NarrowApplicationExceptionSites", StringComparison.Ordinal));
			foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
			foreach (var load in new uint[] { 0x10000, 0x20000 })
				Assert.Equal(42u, Execute(LoadApplicationSizeHunk(result.Image, load, 0x40000), model, load + result.EntryPoint,
					maxInstructions: 5_000_000, afterReturn: state => Assert.Equal(StackPointer + 4, state.A[7])));
		}
	}

	[Theory]
	[InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000)]
	[InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020)]
	[InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040)]
	[InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060)]
	public void ApplicationMetadataRelocatesDynamicFramesWithInitializerCleanup(
		M68kCpuTarget target, M68kCpuModel model)
	{
		foreach (bool narrow in new[] { false, true })
		foreach (var mode in new[] { M68kPeepholeOptimizationMode.Bounded, M68kPeepholeOptimizationMode.FixedPoint })
		{
			var result = M68kCompiler.Compile(new M68kCompilationRequest
			{
				AssemblyPath = FixtureAssembly,
				EntryPoint = typeof(M68kInitializationFixtures).FullName + "::" + nameof(M68kInitializationFixtures.MixedEntry),
				Cpu = target, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
				ExceptionMode = M68kExceptionMode.Full, IncludedExportNames = [], Hunk = new() { IncludeSymbols = false },
				PeepholeOptimization = mode,
				CodeSizeOptimizations = new() { NarrowApplicationExceptionSites = narrow }
			});
			foreach (uint load in new uint[] { 0x10000, 0x20000 })
				Assert.Equal(42u, Execute(LoadApplicationSizeHunk(result.Image, load, 0x40000),
					model, load + result.EntryPoint, maxInstructions: 10000,
					afterReturn: state => Assert.Equal(StackPointer + 4, state.A[7])));
		}
	}

	[Fact]
	public void ApplicationMetadataPassesReduceSizeIndependently()
	{
		var previous = new M68kCodeSizeOptions { PruneApplicationUnwindMetadata = false, NarrowApplicationExceptionSites = false, ShareApplicationUnwindRestores = false };
		var request = new M68kCompilationRequest {
			AssemblyPath = Path.Combine(AppContext.BaseDirectory, "ConsoleIO.dll"), EntryPoint = "ConsoleIOExample.Program::Main",
			Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Full, Hunk = new() { IncludeSymbols = false }, CodeSizeOptimizations = previous
		};
		var baseline = AmigaM68kCompiler.Compile(request);
		foreach (var policy in new[] { previous with { PruneApplicationUnwindMetadata = true },
			previous with { NarrowApplicationExceptionSites = true }, new M68kCodeSizeOptions() })
		{
			var result = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = policy });
			Assert.True(result.Image.Length < baseline.Image.Length);
			Assert.Equal(policy.NarrowApplicationExceptionSites,
				result.Map.Contains("pass=NarrowApplicationExceptionSites", StringComparison.Ordinal));
		}
	}

	[Fact]
	public void ApplicationMetadataSharedRestoresPreserveEverySavedRegister()
	{
		var request = new M68kCompilationRequest {
			AssemblyPath = Path.Combine(AppContext.BaseDirectory, "StopwatchBenchmark.dll"), EntryPoint = "StopwatchBenchmarkExample.Program::Main",
			Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Full, Hunk = new() { IncludeSymbols = false },
			CodeSizeOptimizations = new() { ShareApplicationUnwindRestores = false, RelativeApplicationUnwindRestores = false, ShareApplicationUnwindHelper = false }
		};
		var before = AmigaM68kCompiler.Compile(request);
		var after = AmigaM68kCompiler.Compile(request with { CodeSizeOptimizations = new() { RelativeApplicationUnwindRestores = false, ShareApplicationUnwindHelper = false } });
		Assert.True(after.Image.Length < before.Image.Length);
		var restores = after.Relocations.Where(relocation => relocation.Target.StartsWith("runtime:method-unwind-restore:", StringComparison.Ordinal)).ToArray();
		Assert.Contains(restores.Where(r => Read(after, r.Offset - 4) != 0)
			.GroupBy(relocation => Read(after, relocation.Offset)), group =>
			group.Select(relocation => Read(after, relocation.Offset - 8)).Distinct().Count() > 1);
		var empty = Assert.Single(restores.Where(r => Read(after, r.Offset - 4) == 0)
			.Select(r => Read(after, r.Offset)).Distinct());
		Assert.Equal(0x4E75, BinaryPrimitives.ReadUInt16BigEndian(after.Code.AsSpan((int)empty, 2)));
		foreach (var relocation in restores)
		foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040, M68kCpuModel.M68060 })
		{
			var old = before.Relocations.Single(item => item.Target == relocation.Target);
			Assert.Equal(Run(before, old.Offset, model), Run(after, relocation.Offset, model));
		}
		static uint Read(M68kCompilationResult result, int offset) => BinaryPrimitives.ReadUInt32BigEndian(result.Code.AsSpan(offset, 4));
		uint[] Run(M68kCompilationResult result, int pointerOffset, M68kCpuModel model)
		{
			const uint load = 0x10000, context = 0x50000, frame = 0x52000;
			var bus = LoadApplicationSizeHunk(result.Image, load, 0x40000);
			var frameBytes = Read(result, pointerOffset - 8);
			bus.WriteLong(context + 16, load + (uint)pointerOffset - 8);
			for (uint i = 0; i < 11; i++)
			{
				bus.WriteLong(frame + frameBytes + i * 4, 0x12340000 + i);
				bus.WriteLong(context + 24 + i * 4, 0x76540000 + i);
			}
			// Private thunks restore registers directly. A6 points at the
			// exception context until the saved A6 itself is restored.
			var values = new uint[22];
			const uint cursor = 0x11223344;
			Execute(bus, model, load + Read(result, pointerOffset), initialize: state => {
				state.D[1] = cursor; state.A[1] = frame; state.A[6] = context;
			}, afterReturn: state => {
				Assert.Equal(cursor, state.D[1]); Assert.Equal(StackPointer + 4, state.A[7]);
				for (int i = 0; i < 11; i++)
				{
					values[i] = i < 6 ? state.D[i + 2] : state.A[i - 4];
					values[11 + i] = bus.ReadLong(context + 24 + (uint)i * 4);
				}
			});
			int saved = (int)Read(result, pointerOffset - 4) / 4;
			for (int i = 0; i < saved; i++)
				Assert.Contains(0x12340000u + (uint)i, values.Take(11));
			return values;
		}
	}

	[Fact]
	public void ApplicationMetadataNarrowLookupRejectsTruncatedPcAliases()
	{
		var result = AmigaM68kCompiler.Compile(new M68kCompilationRequest {
			AssemblyPath = Path.Combine(AppContext.BaseDirectory, "ConsoleIO.dll"), EntryPoint = "ConsoleIOExample.Program::Main",
			Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Full, Hunk = new() { IncludeSymbols = false }, CodeSizeOptimizations = new()
		});
		Assert.Contains("pass=NarrowApplicationExceptionSites", result.Map);
		// Lookup now falls through into dispatch. Stop at the actual hit and
		// miss targets to exercise the linked code without running a handler.
		byte[] prologue = [0x92, 0x89, 0x30, 0x01, 0x48, 0xC0, 0xB2, 0x80]; // SUB.L A1,D1 through CMP.L D0,D1
		var lookup = result.Code.AsSpan().IndexOf(prologue) - 4;
		Assert.True(lookup >= 0);
		Assert.Equal(0x43FA, BinaryPrimitives.ReadUInt16BigEndian(result.Code.AsSpan(lookup, 2)));
		var guard = lookup + 4 + prologue.Length;
		var compare = result.Code.AsSpan(guard, 16).IndexOf(new byte[] { 0xB2, 0x51, 0x67 });
		Assert.True(compare >= 0);
		uint miss = BranchTarget(guard, 0x66);
		uint hit = BranchTarget(guard + compare + 2, 0x67);
		Assert.NotEqual(miss, hit);
		foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040, M68kCpuModel.M68060 })
		foreach (var load in new uint[] { 0x10000, 0x20000 })
		{
			var bus = LoadApplicationSizeHunk(result.Image, load, 0x40000);
			var table = load + result.Symbols.Single(symbol => symbol.Name == "__c68k_method_table").Address;
			var count = bus.ReadLong(table);
			Assert.True(count >= 8);
			var first = new Dictionary<uint, uint>();
			using var cpu = M68kCoreFactory.Default.Create(model, bus);
			for (uint index = 0; index < count; index++)
			{
				var row = table + 4 + index * 8; // ConsoleIO has four narrow fields.
				var pc = unchecked(table + (uint)(short)bus.ReadWord(row));
				first.TryAdd(pc, row);
				foreach (var delta in new[] { 0, 1, 65536, -65536 })
				{
					cpu.Reset(load + (uint)lookup, StackPointer);
					cpu.State.D[1] = unchecked(pc + (uint)delta);
					for (int n = 0; n < count * 8 + 32 &&
						cpu.State.ProgramCounter != load + hit && cpu.State.ProgramCounter != load + miss; n++)
						cpu.ExecuteInstruction();
					Assert.Equal(load + (delta == 0 ? hit : miss), cpu.State.ProgramCounter);
					Assert.Equal(StackPointer, cpu.State.A[7]);
					if (delta == 0) Assert.Equal(first[pc], cpu.State.A[1]);
				}
			}
		}

		uint BranchTarget(int at, byte opcode)
		{
			Assert.Equal(opcode, result.Code[at]);
			int displacement = unchecked((sbyte)result.Code[at + 1]);
			if (displacement == 0)
				displacement = BinaryPrimitives.ReadInt16BigEndian(result.Code.AsSpan(at + 2, 2));
			return checked((uint)(at + 2 + displacement));
		}
	}

	[Fact]
	public void ApplicationMetadataLargeDisplacementsFallBackWithoutChangingBehavior()
	{
		var request = new M68kCompilationRequest {
			AssemblyPath = FixtureAssembly, EntryPoint = typeof(ApplicationMetadataFixtures).FullName + "::LargeTable",
			Cpu = M68kCpuTarget.M68000, OutputFormat = M68kOutputFormat.Hunk, RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Full, IncludedExportNames = [], Hunk = new() { IncludeSymbols = false },
			CodeSizeOptimizations = new() { NarrowApplicationExceptionSites = false }
		};
		var wide = M68kCompiler.Compile(request);
		var automatic = M68kCompiler.Compile(request with { CodeSizeOptimizations = new() });
		Assert.True(wide.Code.Length > short.MaxValue);
		var table = (int)wide.Symbols.Single(symbol => symbol.Name == "__c68k_method_table").Address;
		Assert.True(BinaryPrimitives.ReadUInt32BigEndian(wide.Code.AsSpan(table, 4)) >= 8);
		Assert.True(BinaryPrimitives.ReadInt32BigEndian(wide.Code.AsSpan(table + 4, 4)) < short.MinValue);
		Assert.Equal(wide.Image, automatic.Image);
		Assert.DoesNotContain("pass=NarrowApplicationExceptionSites", automatic.Map);
		foreach (var model in new[] { M68kCpuModel.M68000, M68kCpuModel.M68020, M68kCpuModel.M68040 })
		foreach (var load in new uint[] { 0x10000, 0x20000 })
			Assert.Equal(42u, Execute(LoadApplicationSizeHunk(automatic.Image, load, 0x40000), model, load + automatic.EntryPoint));
	}
}

public sealed class ApplicationNarrowDataTests
{
	[Theory]
	[InlineData(-32769, false)]
	[InlineData(-32768, true)]
	[InlineData(-1, true)]
	[InlineData(0, true)]
	[InlineData(32767, true)]
	[InlineData(32768, false)]
	public void SignedOffsetsAreCheckedAfterLayout(int displacement, bool fits)
	{
		var assembler = new M68kAssembler();
		assembler.MarkDataStart();
		assembler.Mark(displacement < 0 ? "target" : "basis");
		for (var i = 0; i < Math.Abs(displacement); i++) assembler.EmitByte(0);
		assembler.Mark(displacement < 0 ? "basis" : "target");
		assembler.AlignWord(); assembler.Mark("value");
		assembler.EmitRelativeDataWord("target", "basis");
		if (!fits) Assert.Throws<M68kNarrowDataOverflowException>(() => assembler.Link(0, new Dictionary<string, uint>()));
		else foreach (var origin in new uint[] { 0, 0x10000, 0x20000 })
		{
			var linked = assembler.Link(origin, new Dictionary<string, uint>());
			Assert.Empty(linked.Relocations);
			Assert.Equal(displacement, BinaryPrimitives.ReadInt16BigEndian(linked.Bytes.AsSpan(assembler.Labels["value"], 2)));
		}
	}
}

public static class ApplicationMetadataFixtures
{
	public static int ExceptionPaths()
	{
		var total = CompilerFixtures.TryCatchEntry() + CompilerFixtures.FinallyEntry() +
			CompilerFixtures.CrossMethodCatchEntry() + CompilerFixtures.NestedCatchEntry() +
			CompilerFixtures.RethrowEntry() + CompilerFixtures.ExceptionalFinallyEntry() +
			CompilerFixtures.CalleeSaveExceptionUnwindEntry() + CompilerFixtures.DynamicStackallocExceptionUnwindEntry();
		return total == 7 * 42 + 3 ? 42 : 0;
	}

	private const string P64 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
	private const string P256 = P64 + P64 + P64 + P64;
	private const string P1024 = P256 + P256 + P256 + P256;
	private const string P4096 = P1024 + P1024 + P1024 + P1024;
	private const string P16384 = P4096 + P4096 + P4096 + P4096;
	public static int LargeTable()
	{
		var length = Length(P16384) + Length(P16384) + Length(P16384) + Length(P16384) +
			Length(P16384) + Length(P16384) + Length(P16384) + Length(P16384) + Length(P16384);
		return length == 9 * 16384 ? 42 : 0;
	}
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static int Length(string text) => text.Length;
}
