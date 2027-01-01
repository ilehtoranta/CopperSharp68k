using Copper68k;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class CompilerExportSelectionTests
{
	private static readonly string FixtureAssembly =
		typeof(CompilerFixtures).Assembly.Location;

	[Fact]
	public void EmptyAllowlistExcludesOtherwiseGlobalExportRoot()
	{
		var request = CreateRequest(
			"CopperSharp.Compiler.Tests.CompilerFixtures::ShiftAndCompare") with
		{
			IncludedExportNames = Array.Empty<string>()
		};

		var analysis = AmigaM68kCompiler.AnalyzeFramework(request);
		var result = AmigaM68kCompiler.Compile(request);

		Assert.Equal(1, analysis.RootMethodCount);
		Assert.DoesNotContain(result.Symbols,
			symbol => symbol.Name == "fixture.add");
	}

	[Fact]
	public void NamedAllowlistEmitsAndRootsOnlySelectedExport()
	{
		var request = CreateRequest(
			"CopperSharp.Compiler.Tests.CompilerFixtures::ShiftAndCompare") with
		{
			IncludedExportNames = ["fixture.add"]
		};

		var analysis = AmigaM68kCompiler.AnalyzeFramework(request);
		var result = AmigaM68kCompiler.Compile(request);

		Assert.Equal(2, analysis.RootMethodCount);
		Assert.Single(result.Symbols,
			symbol => symbol.Name == "fixture.add");
	}

	[Fact]
	public void NullAllowlistPreservesAllExportBehavior()
	{
		var result = AmigaM68kCompiler.Compile(CreateRequest(
			"CopperSharp.Compiler.Tests.CompilerFixtures::ShiftAndCompare"));

		Assert.Contains(result.Symbols,
			symbol => symbol.Name == "fixture.add");
	}

	[Fact]
	public void ExportAddressCannotResolveExcludedDeclaration()
	{
		var request = CreateRequest(
			"CopperSharp.Compiler.Tests.CompilerFixtures::ExportAddressEntry") with
		{
			IncludedExportNames = Array.Empty<string>()
		};

		var error = Assert.Throws<M68kCompilationException>(() =>
			AmigaM68kCompiler.Compile(request));

		Assert.Equal(M68kDiagnosticIds.UnresolvedImport, error.DiagnosticId);
		Assert.Contains("fixture.add", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void UnknownAllowlistNameFailsBeforeCodeGeneration()
	{
		var request = CreateRequest(
			"CopperSharp.Compiler.Tests.CompilerFixtures::ShiftAndCompare") with
		{
			IncludedExportNames = ["fixture.missing"]
		};

		var error = Assert.Throws<M68kCompilationException>(() =>
			AmigaM68kCompiler.AnalyzeFramework(request));

		Assert.Equal(M68kDiagnosticIds.InvalidMetadata, error.DiagnosticId);
		Assert.Contains("fixture.missing", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void ManagedExportNeedsAnExplicitRootAndRetainsItsRegisterContract()
	{
		var dependency = typeof(NativeExportFixtures).Assembly;
		var request = CreateRequest(typeof(CompilerFixtures).FullName + "::ShiftAndCompare") with
		{
			ManagedAssemblyPaths = [dependency.Location, typeof(Amiga.APTR).Assembly.Location],
			IncludedExportNames = ["fixture.add"],
			ExceptionMode = M68kExceptionMode.Yolo,
			Hunk = new() { IncludeSymbols = false }
		};
		Assert.DoesNotContain(AmigaM68kCompiler.Compile(request).Symbols,
			symbol => symbol.Name == "native.test.byte");
		request = request with { ManagedExportNames = new Dictionary<string, IReadOnlyList<string>>
		{
			[dependency.GetName().Name!] = ["native.test.byte"]
		} };
		Assert.Equal(3, AmigaM68kCompiler.AnalyzeFramework(request).RootMethodCount);
		var result = AmigaM68kCompiler.Compile(request);
		Assert.Single(result.Symbols, s => s.Name == "fixture.add");
		Assert.DoesNotContain(result.Symbols, s => s.Name == "native.test.store");
		const uint load = 0x10000, stack = 0x80000, returned = 0x1000;
		var target = load + result.Symbols.Single(s => s.Name == "native.test.byte").Address;
		var bus = new TestBus();
		ResidentCodeSizeExecutionTests.LoadImage(result.Image, load).CopyTo(bus.Memory, (int)load);
		bus.WriteLong(stack, returned);
		bus.Memory[0x3019] = 0xE5;
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(target, stack);
		cpu.State.A[0] = 0x3000;
		for (int step = 0; step < 1000 && cpu.State.ProgramCounter != returned; ++step)
			cpu.ExecuteInstruction();
		Assert.Equal(returned, cpu.State.ProgramCounter);
		Assert.Equal(0xE5u, cpu.State.D[0]);
		Assert.Equal(stack + 4, cpu.State.A[7]);
	}

	[Theory]
	[InlineData("missing", "native.test.byte", M68kDiagnosticIds.InvalidInput)]
	[InlineData(null, "fixture.add", M68kDiagnosticIds.InvalidMetadata)]
	public void ManagedExportCannotFallBackToAnotherAssembly(string? assembly, string name, string diagnostic)
	{
		var dependency = typeof(NativeExportFixtures).Assembly;
		var request = CreateRequest(typeof(CompilerFixtures).FullName + "::ShiftAndCompare") with
		{
			ManagedAssemblyPaths = [dependency.Location, typeof(Amiga.APTR).Assembly.Location],
			IncludedExportNames = [],
			ManagedExportNames = new Dictionary<string, IReadOnlyList<string>>
			{
				[assembly ?? dependency.GetName().Name!] = [name]
			}
		};
		var error = Assert.Throws<M68kCompilationException>(() => AmigaM68kCompiler.AnalyzeFramework(request));
		Assert.Equal(diagnostic, error.DiagnosticId);
	}

	private static M68kCompilationRequest CreateRequest(string entry) => new()
	{
		AssemblyPath = FixtureAssembly,
		EntryPoint = entry,
		Cpu = M68kCpuTarget.M68000,
		ClrPolicy = M68kClrPolicy.Always,
		OutputFormat = M68kOutputFormat.Hunk,
		RuntimeProfile = M68kRuntimeProfile.Freestanding,
		MemoryManagement = M68kMemoryManagement.None
	};
}
