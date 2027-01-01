using System.Runtime.CompilerServices;
using Amiga;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;
using CopperSharp.Sdk.Amiga;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class AmigaExternalCallClobberTests
{
	private const uint LoadAddress = 0x0001_0000;
	private const uint StackPointer = 0x0008_0000;
	private const uint ReturnSentinel = 0x0000_1000;
	private const uint ExecBase = 0x0000_4000;
	private const uint Process = 0x0000_5000;
	private const uint Port = Process + 92;
	private const uint Message = 0x0000_6000;
	private static readonly M68kRegister[] VolatileRegisters =
		[M68kRegister.D0, M68kRegister.D1, M68kRegister.A0, M68kRegister.A1];

	[Theory]
	[MemberData(nameof(ExecutionCases))]
	public void CallerProvidedBaseCanShareLibraryIdentityWithSdkSlot(
		M68kCpuTarget target, M68kCpuModel model,
		M68kPeepholeOptimizationMode mode, M68kRuntimeProfile profile)
	{
		var result = Compile(nameof(AmigaExternalCallClobberFixture.MixedDosBases), target, mode, profile);
		var bus = CreateBus(result);
		var calls = new List<uint>();
		foreach (var libraryBase in new uint[] { 0x9000, 0xA000 })
		{
			bus.RegisterGateway(libraryBase - 54, state =>
			{
				Assert.Equal(libraryBase, state.A[6]);
				calls.Add(libraryBase);
				ClobberVolatileRegisters(state, 7);
			});
		}
		Assert.Equal(14u, Execute(result, bus, model));
		Assert.Equal(new uint[] { 0x9000, 0xA000, 0x9000 }, calls);
	}

	[Fact]
	public void LiveBitmapVectorReceivesAComputedAddressWithAllEightDataArguments()
	{
		var result = Compile(nameof(AmigaExternalCallClobberFixture.FullRegisterBitmapCall),
			M68kCpuTarget.M68000, M68kPeepholeOptimizationMode.FixedPoint, M68kRuntimeProfile.Freestanding);
		var bus = CreateBus(result);
		bus.WriteLong(Message, 0x7100);
		var calls = 0;
		bus.RegisterGateway(0x9000 - 30, state =>
		{
			calls++;
			Assert.Equal(0x9000u, state.A[6]);
			Assert.Equal(0x6100u, state.A[0]);
			Assert.Equal(0x6200u, state.A[1]);
			Assert.Equal(0x7000u, state.A[2]);
			Assert.Equal(new uint[] { 3, 5, 7, 9, 11, 13, 0xCA, 0xFF }, state.D.ToArray());
			ClobberVolatileRegisters(state, 2);
		});
		Assert.Equal(2u, Execute(result, bus, M68kCpuModel.M68000));
		Assert.Equal(1, calls);
	}

	[Theory]
	[InlineData(AmigaLibraryBasePolicy.ExecBase)]
	[InlineData(AmigaLibraryBasePolicy.Manual)]
	[InlineData(AmigaLibraryBasePolicy.Provided)]
	[InlineData(AmigaLibraryBasePolicy.CallerProvided)]
	public void EverySupportedAmigaBasePolicyDeclaresTheSameScratchRegisters(
		AmigaLibraryBasePolicy policy)
	{
		var method = new M68kExternalMethod(
			"fixture", "fixture::Call", "fixture", "Call", true,
			[new(typeof(AmigaLibraryAttribute).FullName!, ["fixture.library", (int)policy])],
			[new(typeof(AmigaLvoAttribute).FullName!, [-30])],
			policy == AmigaLibraryBasePolicy.CallerProvided
				? [[new(typeof(M68kRegisterAttribute).FullName!, [(int)M68kRegister.A6])]]
				: [],
			[]);
		var resolver = new AmigaExternalCallResolver(new AmigaCompilationOptions
		{
			LibraryBases = new Dictionary<string, uint> { ["fixture.library"] = ExecBase }
		});

		Assert.True(resolver.TryResolve(method, out var convention));
		Assert.Equal(VolatileRegisters, convention.ClobberedRegisters);
	}

	[Fact]
	public void AmigaIndirectCallsAlsoDeclareTheScratchRegisters()
	{
		var method = new M68kExternalMethod(
			"fixture", "fixture::Call", "fixture", "Call", true, [],
			[new(typeof(AmigaIndirectCallAttribute).FullName!, [(int)M68kRegister.A3])],
			[[new(typeof(M68kRegisterAttribute).FullName!, [(int)M68kRegister.A3])]],
			[]);

		Assert.True(new AmigaExternalCallResolver().TryResolve(method, out var convention));
		Assert.Equal(VolatileRegisters, convention.ClobberedRegisters);
	}

	[Theory]
	[InlineData(M68kPeepholeOptimizationMode.Disabled, true)]
	[InlineData(M68kPeepholeOptimizationMode.FixedPoint, true)]
	[InlineData(M68kPeepholeOptimizationMode.Disabled, false)]
	[InlineData(M68kPeepholeOptimizationMode.FixedPoint, false)]
	public void IndirectEntryPreservesTheCallerAndKeepsTheNativeStackLayout(
		M68kPeepholeOptimizationMode mode, bool stacked)
	{
		var method = stacked ? nameof(AmigaExternalCallClobberFixture.CallEntry) :
			nameof(AmigaExternalCallClobberFixture.TailPosition);
		var result = Compile(method, M68kCpuTarget.M68000, mode, M68kRuntimeProfile.Freestanding);
		var bus = CreateBus(result);
		var calls = 0;
		bus.RegisterGateway(0x7000, state =>
		{
			calls++;
			Assert.Equal(ExecBase, state.A[6]);
			Assert.NotEqual(ReturnSentinel, bus.ReadLong(state.A[7]));
			if (stacked)
			{
				Assert.Equal(7u, bus.ReadLong(state.A[1]));
				Assert.Equal(0x1234u, bus.ReadLong(state.A[7] + 4));
				bus.WriteLong(state.A[1], 11);
			}
			for (var index = 0; index < 8; index++) state.D[index] = 0xD000u + (uint)index;
			for (var index = 0; index < 7; index++) state.A[index] = 0xA000u + (uint)index;
			state.D[0] = 31;
		});
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(LoadAddress + result.EntryPoint, StackPointer);
		for (var index = 2; index < 8; index++) cpu.State.D[index] = 0xD100u + (uint)index;
		for (var index = 2; index < 7; index++) cpu.State.A[index] = 0xA100u + (uint)index;
		for (var step = 0; step < 1_000 && cpu.State.ProgramCounter != ReturnSentinel; step++)
			cpu.ExecuteInstruction();
		Assert.Equal(1, calls);
		Assert.Equal(ReturnSentinel, cpu.State.ProgramCounter);
		Assert.Equal(StackPointer + 4, cpu.State.A[7]);
		Assert.Equal(stacked ? 42u : 31u, cpu.State.D[0]);
		for (var index = 2; index < 8; index++) Assert.Equal(0xD100u + (uint)index, cpu.State.D[index]);
		for (var index = 2; index < 7; index++) Assert.Equal(0xA100u + (uint)index, cpu.State.A[index]);
	}

	[Theory]
	[InlineData(2, true)]
	[InlineData(3, false)]
	[InlineData(-1, false)]
	public void AmigaIndirectCallsCanPassTrailingLongwordsOnTheStack(int count, bool valid)
	{
		var method = new M68kExternalMethod(
			"fixture", "fixture::Call", "fixture", "Call", true, [],
			[new(typeof(AmigaIndirectCallAttribute).FullName!, [(int)M68kRegister.A3, true, count])],
			[
				[new(typeof(M68kRegisterAttribute).FullName!, [(int)M68kRegister.A3])],
				[new(typeof(M68kRegisterAttribute).FullName!, [(int)M68kRegister.A0])],
				[new(typeof(M68kRegisterAttribute).FullName!, [(int)M68kRegister.D0])],
			],
			[]);
		var resolver = new AmigaExternalCallResolver();
		if (!valid)
		{
			Assert.Throws<M68kCompilationException>(() => resolver.TryResolve(method, out _));
			return;
		}
		Assert.True(resolver.TryResolve(method, out var convention));
		Assert.Equal(count, convention.StackArgumentCount);
		Assert.Equal(VolatileRegisters, convention.ClobberedRegisters);
		Assert.True(resolver.TryResolve(method with { ParameterAttributes = [] }, out convention));
		Assert.Equal(count, convention.StackArgumentCount);
	}

	[Fact]
	public void GenericResolverWithoutAdditionalClobbersKeepsItsExistingRegisterMask()
	{
		using var module = new CompilationModule(
			typeof(AmigaExternalCallClobberFixture).Assembly.Location,
			[new GenericResolver(null)]);
		var entry = module.ResolveEntryPoint(
			$"{typeof(AmigaExternalCallClobberFixture).FullName}::GenericEntry");
		var function = CilMachineIrBuilder.Build(entry, module);
		var call = Assert.Single(function.Blocks.SelectMany(block => block.Instructions)
			.Where(instruction => instruction.Operation == M68kMachineOperation.Call));

		Assert.Equal(M68kRegisterSet.From(M68kRegister.D0, M68kRegister.A6), call.Clobbers);
	}

	[Theory]
	[InlineData((M68kRegister)(-1))]
	[InlineData((M68kRegister)15)]
	[InlineData((M68kRegister)256)]
	public void UnsupportedAdditionalClobberRegistersAreRejected(M68kRegister register)
	{
		var error = Assert.Throws<M68kCompilationException>(() =>
			M68kCompiler.Compile(new M68kCompilationRequest
			{
				AssemblyPath = typeof(AmigaExternalCallClobberFixture).Assembly.Location,
				EntryPoint = $"{typeof(AmigaExternalCallClobberFixture).FullName}::GenericEntry",
				IncludedExportNames = [],
				ExternalCallResolvers = [new GenericResolver([register])]
			}));

		Assert.Contains("External clobbered registers must use D0-D7 or A0-A6.", error.Message);
	}

	public static TheoryData<
		M68kCpuTarget,
		M68kCpuModel,
		M68kPeepholeOptimizationMode,
		M68kRuntimeProfile> ExecutionCases
	{
		get
		{
			var cases = new TheoryData<
				M68kCpuTarget,
				M68kCpuModel,
				M68kPeepholeOptimizationMode,
				M68kRuntimeProfile>();
			foreach (var (target, model) in new[]
			{
				(M68kCpuTarget.M68000, M68kCpuModel.M68000),
				(M68kCpuTarget.M68020, M68kCpuModel.M68020),
				(M68kCpuTarget.M68040, M68kCpuModel.M68040)
			})
			{
				foreach (var mode in new[]
				{
					M68kPeepholeOptimizationMode.FixedPoint,
					M68kPeepholeOptimizationMode.Disabled
				})
				{
					cases.Add(target, model, mode, M68kRuntimeProfile.Application);
					cases.Add(target, model, mode, M68kRuntimeProfile.Resident);
				}
			}
			return cases;
		}
	}

	[Theory]
	[MemberData(nameof(ExecutionCases))]
	public void WaitPortPreservesPortForGetMsgAcrossUnusedVolatileRegisters(
		M68kCpuTarget target,
		M68kCpuModel model,
		M68kPeepholeOptimizationMode mode,
		M68kRuntimeProfile profile)
	{
		var result = Compile(nameof(AmigaExternalCallClobberFixture.WaitThenGet),
			target, mode, profile);
		var bus = CreateBus(result);
		var events = new List<string>();
		bus.RegisterGateway(ExecBase - 294, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			Assert.Equal(0u, state.A[1]);
			events.Add("FindTask");
			ClobberVolatileRegisters(state, Process);
		});
		bus.RegisterGateway(ExecBase - 384, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			Assert.Equal(Port, state.A[0]);
			events.Add("WaitPort");
			// D1 and A1 are scratch even though neither is an argument/result.
			ClobberVolatileRegisters(state, Message);
		});
		bus.RegisterGateway(ExecBase - 372, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			Assert.Equal(Port, state.A[0]);
			events.Add("GetMsg");
			ClobberVolatileRegisters(state, Message);
		});

		Assert.Equal(Message, Execute(result, bus, model));
		Assert.Equal(["FindTask", "WaitPort", "GetMsg"], events);
	}

	[Theory]
	[MemberData(nameof(ExecutionCases))]
	public void VoidNoArgumentCallPreservesMessageForReplyAndReturn(
		M68kCpuTarget target,
		M68kCpuModel model,
		M68kPeepholeOptimizationMode mode,
		M68kRuntimeProfile profile)
	{
		var result = Compile(nameof(AmigaExternalCallClobberFixture.ForbidThenReply),
			target, mode, profile);
		var bus = CreateBus(result);
		var events = new List<string>();
		bus.RegisterGateway(ExecBase - 294, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			Assert.Equal(0u, state.A[1]);
			events.Add("FindTask");
			ClobberVolatileRegisters(state, Message);
		});
		bus.RegisterGateway(ExecBase - 132, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			events.Add("Forbid");
			// All four scratch registers may change despite the empty signature.
			ClobberVolatileRegisters(state, 0xD0D0_D0D0);
		});
		bus.RegisterGateway(ExecBase - 378, state =>
		{
			Assert.Equal(ExecBase, state.A[6]);
			Assert.Equal(Message, state.A[1]);
			events.Add("ReplyMsg");
			ClobberVolatileRegisters(state, 0xD0D0_D0D0);
		});

		Assert.Equal(Message, Execute(result, bus, model));
		Assert.Equal(["FindTask", "Forbid", "ReplyMsg"], events);
	}

	[Theory]
	[InlineData(M68kCpuModel.M68000, nameof(AmigaExternalCallClobberFixture.FindRepeatedly), 8)]
	[InlineData(M68kCpuModel.M68020, nameof(AmigaExternalCallClobberFixture.FindRepeatedly), 8)]
	[InlineData(M68kCpuModel.M68000, nameof(AmigaExternalCallClobberFixture.FindWithinForbid), 24)]
	[InlineData(M68kCpuModel.M68020, nameof(AmigaExternalCallClobberFixture.FindWithinForbid), 24)]
	public void RepeatedRomVectorsPreserveTargetsBaseAndCallFrame(M68kCpuModel model, string name, int count)
	{
		M68kCompilationResult CompileRom(bool share) => AmigaM68kCompiler.Compile(new()
		{
			AssemblyPath = typeof(AmigaExternalCallClobberFixture).Assembly.Location,
			EntryPoint = $"{typeof(AmigaExternalCallClobberFixture).FullName}::{name}",
			IncludedExportNames = [],
			Cpu = M68kCpuTarget.M68000, RuntimeProfile = M68kRuntimeProfile.Rom,
			OutputFormat = M68kOutputFormat.KickstartRom,
			ExceptionMode = M68kExceptionMode.Yolo, MemoryManagement = M68kMemoryManagement.None,
			CodeSizeOptimizations = new() { SizeFirstCosts = true, OutlineRomSequences = share,
				OptimizeRomRegisterTransfers = true, ShareFarTransfers = true, ShareIdenticalMethods = true,
				ShareReturnSequences = true, ShareInstructionTails = true, ReuseRomImmediates = true,
				RemoveRedundantTransport = true, ReuseIncomingArgumentHomes = true }
		});

		var inline = CompileRom(false);
		var shared = CompileRom(true);
		Assert.True(shared.Code.Length < inline.Code.Length, $"{inline.Code.Length} -> {shared.Code.Length}");
		var baseline = Run(inline);
		Assert.Equal(count, baseline.Count);
		Assert.Equal(baseline, Run(shared));

		List<(uint Base, uint Stack, uint VectorOrName)> Run(M68kCompilationResult result)
		{
			var bus = new TestBus();
			result.Image.CopyTo(bus.Memory, 0xF80000);
			bus.WriteLong(4, ExecBase);
			bus.WriteLong(StackPointer, ReturnSentinel);
			var log = new List<(uint Base, uint Stack, uint VectorOrName)>();
			const uint other = 0x7000;
			foreach (var library in new[] { ExecBase, other })
			{
				void Trace(M68kCpuState state, uint vector)
				{
					Assert.Equal(library, state.A[6]);
					Assert.Equal(library, bus.ReadLong(4));
					log.Add((library, state.A[7], vector));
					ClobberVolatileRegisters(state, 0xD0D0_D0D0);
				}
				bus.RegisterGateway(library - 132, state => Trace(state, 132));
				bus.RegisterGateway(library - 138, state => Trace(state, 138));
				bus.RegisterGateway(library - 294, state =>
				{
					Assert.Equal(library, state.A[6]);
					Assert.Equal(library, bus.ReadLong(4));
					log.Add((library, state.A[7], state.A[1]));
					bus.WriteLong(4, library == ExecBase ? other : ExecBase);
					ClobberVolatileRegisters(state, state.A[1] + 4);
				});
			}
			using var cpu = M68kCoreFactory.Default.Create(model, bus);
			cpu.Reset(result.EntryPoint, StackPointer);
			for (int n = 0; n < 2000 && cpu.State.ProgramCounter != ReturnSentinel; n++)
			{
				cpu.ExecuteInstruction();
				Assert.False(cpu.State.Halted);
			}
			Assert.Equal(ReturnSentinel, cpu.State.ProgramCounter);
			Assert.Equal(StackPointer + 4, cpu.State.A[7]);
			Assert.Equal(Message + 32, cpu.State.D[0]);
			return log;
		}
	}

	private static M68kCompilationResult Compile(
		string method,
		M68kCpuTarget target,
		M68kPeepholeOptimizationMode mode,
		M68kRuntimeProfile profile) =>
		AmigaM68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = typeof(AmigaExternalCallClobberFixture).Assembly.Location,
			EntryPoint = $"{typeof(AmigaExternalCallClobberFixture).FullName}::{method}",
			IncludedExportNames = [],
			Cpu = target,
			OutputFormat = M68kOutputFormat.Hunk,
			PeepholeOptimization = mode,
			RuntimeProfile = profile
		});

	private static TestBus CreateBus(M68kCompilationResult result)
	{
		var bus = new TestBus();
		result.Code.CopyTo(bus.Memory.AsSpan((int)LoadAddress));
		foreach (var relocation in result.Relocations)
		{
			var address = LoadAddress + (uint)relocation.Offset;
			bus.WriteLong(address, bus.ReadLong(address) + LoadAddress);
		}
		bus.WriteLong(4, ExecBase);
		bus.WriteLong(StackPointer, ReturnSentinel);
		return bus;
	}

	private static uint Execute(
		M68kCompilationResult result,
		TestBus bus,
		M68kCpuModel model)
	{
		using var cpu = M68kCoreFactory.Default.Create(model, bus);
		cpu.Reset(LoadAddress + result.EntryPoint, StackPointer);
		cpu.State.A[0] = Message;
		for (var instruction = 0; instruction < 20_000; instruction++)
		{
			if (cpu.State.ProgramCounter == ReturnSentinel)
			{
				Assert.Equal(StackPointer + 4, cpu.State.A[7]);
				return cpu.State.D[0];
			}
			cpu.ExecuteInstruction();
			Assert.False(cpu.State.Halted,
				$"{model} halted at ${cpu.State.ProgramCounter:X8}.");
		}
		throw new Xunit.Sdk.XunitException(
			$"{model} did not return; PC=${cpu.State.ProgramCounter:X8}.");
	}

	private static void ClobberVolatileRegisters(M68kCpuState state, uint result)
	{
		state.D[0] = result;
		state.D[1] = 0xD1D1_D1D1;
		state.A[0] = 0xA0A0_A0A0;
		state.A[1] = 0xA1A1_A1A1;
	}

	private sealed class GenericResolver(IReadOnlyList<M68kRegister>? clobbers)
		: IM68kExternalCallResolver
	{
		public bool TryResolve(M68kExternalMethod method, out M68kExternalCallConvention convention)
		{
			if (method.DisplayName != $"{typeof(AmigaExternalCallClobberFixture).FullName}::GenericVector")
			{
				convention = null!;
				return false;
			}
			convention = new M68kExternalCallConvention(
				"fixture.generic", M68kExternalBaseSource.Immediate,
				M68kRegister.A6, -30, InitialValue: ExecBase, ParameterRegisters: [])
			{
				ClobberedRegisters = clobbers
			};
			return true;
		}
	}
}

public static class AmigaExternalCallClobberFixture
{
	public static uint CallEntry() => CallWithStackArgument();

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static unsafe uint CallWithStackArgument()
	{
		var value = 7u;
		var result = Entry(APTR.FromPointer(0x7000), APTR.FromPointer(0x4000),
			APTR.FromPointer((uint)&value), 0x1234);
		return result + value;
	}

	[AmigaIndirectCall(M68kRegister.A2, true, 1, saveNonvolatileRegisters: true)]
	private static extern uint Entry([M68kRegister(M68kRegister.A2)] APTR entry,
		[M68kRegister(M68kRegister.A6)] APTR exec, [M68kRegister(M68kRegister.A1)] APTR value,
		[M68kRegister(M68kRegister.D0)] uint stacked);

	public static uint TailPosition() => CallInTailPosition();

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static uint CallInTailPosition() => UnstackedEntry(APTR.FromPointer(0x7000), APTR.FromPointer(0x4000));

	[AmigaIndirectCall(M68kRegister.A2, true, 0, saveNonvolatileRegisters: true)]
	private static extern uint UnstackedEntry([M68kRegister(M68kRegister.A2)] APTR entry,
		[M68kRegister(M68kRegister.A6)] APTR exec);

	public static uint MixedDosBases()
	{
		DOS.DOSLibraryBase = APTR.FromPointer(0x9000);
		var first = DOS.Input().Raw;
		MixedDosCaller.Input(APTR.FromPointer(0xA000));
		return first + DOS.Input().Raw;
	}

	public static uint FullRegisterBitmapCall()
	{
		Graphics.GraphicsLibraryBase = APTR.FromPointer(0x9000);
		var temporary = APTR.ReadUInt32(0x6000, 0) ^ 0x100;
		return (uint)Graphics.BltBitMap(0x6100, 3, 5, 0x6200, 7, 9, 11, 13, 0xCA, 0xFF, temporary);
	}
	[MethodImpl(MethodImplOptions.NoInlining)]
	public static uint WaitThenGet()
	{
		var process = Exec.FindTask(CString.FromPointer(0));
		var port = APTR.FromPointer(process.Raw + 92);
		Exec.WaitPort(port);
		return Exec.GetMsg(port).Raw;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	public static uint ForbidThenReply() =>
		Reply(Exec.FindTask(CString.FromPointer(0)));

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static uint Reply(APTR message)
	{
		Exec.Forbid();
		Exec.ReplyMsg(message);
		return message.Raw;
	}

	// Deliberately separate call sites. Loop bodies stay inline.
	public static uint FindRepeatedly()
	{
		var value = 0x6000u;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		return value;
	}

	public static uint FindWithinForbid()
	{
		var value = 0x6000u;
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		Exec.Forbid();
		value = Exec.FindTask(CString.FromPointer(value)).Raw;
		Exec.Permit();
		return value;
	}

	public static uint GenericEntry() => GenericVector();

	[MethodImpl(MethodImplOptions.InternalCall)]
	public static extern uint GenericVector();
}

[AmigaLibrary("dos.library", AmigaLibraryBasePolicy.CallerProvided)]
public static class MixedDosCaller
{
	[AmigaLvo(-54)]
	[return: M68kRegister(M68kRegister.D0)]
	public static extern uint Input([M68kRegister(M68kRegister.A6)] APTR libraryBase);
}
