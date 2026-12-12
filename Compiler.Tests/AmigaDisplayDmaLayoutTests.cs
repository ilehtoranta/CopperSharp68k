using System.Reflection;
using System.Runtime.InteropServices;
using Amiga;
using Amiga.Hardware;
using Copper68k;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed class AmigaDisplayDmaLayoutTests
{
	[Fact]
	public void GraphicsBasePrefixMatchesClassicAbi()
	{
		Assert.Equal((int)GfxBasePrefix.Size, Marshal.SizeOf<GfxBasePrefix>());
		Assert.Equal(34, Marshal.OffsetOf<GfxBasePrefix>(nameof(GfxBasePrefix.ActiveView)).ToInt32());
		Assert.Equal(38, Marshal.OffsetOf<GfxBasePrefix>(nameof(GfxBasePrefix.CopperInit)).ToInt32());
	}

	[Fact]
	public void DisplayDmaRecordsMatchHardwareWordPairs()
	{
		Assert.Equal(4, Marshal.SizeOf<CopperInstruction>());
		Assert.Equal(2, Marshal.OffsetOf<CopperInstruction>(nameof(CopperInstruction.ValueOrMask)).ToInt32());
		Assert.Equal(4, Marshal.SizeOf<SpriteDmaControl>());
		Assert.Equal(0, Marshal.OffsetOf<SpriteDmaControl>(nameof(SpriteDmaControl.Words)).ToInt32());
		Assert.Equal(2, Marshal.OffsetOf<SpriteDmaControl>(nameof(SpriteDmaControl.Control)).ToInt32());
		Assert.Equal(4, Marshal.SizeOf<SpriteDmaLine>());
		Assert.Equal(2, Marshal.OffsetOf<SpriteDmaLine>(nameof(SpriteDmaLine.DataB)).ToInt32());
	}

	[Fact]
	public void NativeStoresHonorPackedOffsetsAndWidths()
	{
		const uint loadAddress = 0x10000;
		const uint stackPointer = 0x80000;
		const uint returnAddress = 0x1000;
		var result = AmigaM68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = Assembly.GetExecutingAssembly().Location,
			EntryPoint = "CopperSharp.Compiler.Tests.AmigaDisplayDmaLayoutTests::WritePackedFields",
			IncludedExportNames = [],
			Cpu = M68kCpuTarget.M68000,
			OutputFormat = M68kOutputFormat.Hunk,
			RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Yolo,
		});
		var bus = new TestBus();
		result.Code.CopyTo(bus.Memory.AsSpan((int)loadAddress));
		foreach (var relocation in result.Relocations)
		{
			uint address = loadAddress + (uint)relocation.Offset;
			bus.WriteLong(address, bus.ReadLong(address) + loadAddress);
		}
		bus.Memory.AsSpan(0x5000, 0x400).Fill(0xa5);
		bus.WriteLong(stackPointer, returnAddress);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(loadAddress + result.EntryPoint, stackPointer);
		for (int i = 0; i < 1000 && cpu.State.ProgramCounter != returnAddress; i++)
			cpu.ExecuteInstruction();
		Assert.Equal(returnAddress, cpu.State.ProgramCounter);

		Assert.Equal((ushort)0x04a5, bus.ReadWord(0x5008));
		Assert.Equal((ushort)0x0007, bus.ReadWord(0x500e));
		Assert.Equal(0x5018u, bus.ReadLong(0x5014));
		Assert.Equal((ushort)0xa5a5, bus.ReadWord(0x5022));
		Assert.Equal(0x5114u, bus.ReadLong(0x510a));
		Assert.Equal((ushort)68, bus.ReadWord(0x5112));
		Assert.Equal(27u, bus.ReadLong(0x511c));
		Assert.Equal(0x76543210u, bus.ReadLong(0x52b8));
		Assert.Equal(0x5a5aa55au, bus.ReadLong(0x5308));
		Assert.Equal(0xa5045008u, bus.ReadLong(0x5314));
		Assert.Equal(0xa5a5u, (uint)bus.ReadWord(0x5318));
		Assert.Equal((ushort)0xa5a5, bus.ReadWord(0x531a));
		Assert.Equal(0x3c3c5555u, bus.ReadLong(0x531c));
		Assert.Equal(0xa5bba5a5u, bus.ReadLong(0x5320));
		Assert.Equal(0x12344321u, bus.ReadLong(0x5324));
		Assert.Equal(0xa5a5cca5u, bus.ReadLong(0x5328));
		Assert.Equal(0x56788765u, bus.ReadLong(0x532c));
		Assert.Equal(0u, cpu.State.D[0]);
	}

	public static unsafe uint WritePackedFields()
	{
		var port = (MsgPort*)0x5000;
		*port = default;
		port->Node.Priority = -91;
		port->Node.Type = (byte)NodeType.MessagePort;
		port->SignalBit = 7;
		port->MessageList.Head = (uint)(&port->MessageList.Tail);

		var packet = (StandardPacket*)0x5100;
		packet->Message.Node.Name = (uint)(&packet->Packet);
		packet->Message.Length = (ushort)StandardPacket.Size;
		packet->Packet.Type = (int)DosPacketAction.Flush;
		((Process*)0x5200)->WindowPointer = 0x76543210u;

		var instructions = (CopperInstruction*)0x5304;
		instructions[1].RegisterOrPosition = 0x5a5a;
		instructions[1].ValueOrMask = 0xa55a;
		var sprite = (SpriteDmaControl*)0x5310;
		sprite->Words = 0x12345678u;
		*(ByteTriple*)0x5315 = new ByteTriple { First = port->Node.Type, Middle = 0x50, Last = 8 };
		var shifted = (ShiftedScalar*)0x531a;
		shifted->Value = 0x3c3c5555;
		var envelope = (Envelope*)0x5320;
		envelope->Triple.Middle = 0xbb;
		envelope->Value = 0x12344321;
		var generic = (GenericEnvelope<ByteTriple>*)0x5328;
		generic->Payload.Last = 0xcc;
		generic->Value = 0x56788765;
		return (uint)((sprite->Position ^ 0x1234) | (sprite->Control ^ 0x5678)) |
			(shifted->Value ^ 0x3c3c5555) | CheckPackedArguments(*(ByteTriple*)0x5315, *shifted);
	}

	[Theory]
	[InlineData(0u)]
	[InlineData(0x5000u)]
	public void NativeCliFieldsUseTheSuppliedAddressWithoutManagedNullChecks(uint address)
	{
		const uint codeAddress = 0x10000, stack = 0x80000, stop = 0x1000;
		var compiled = AmigaM68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = Assembly.GetExecutingAssembly().Location,
			EntryPoint = "CopperSharp.Compiler.Tests.AmigaDisplayDmaLayoutTests::UpdateCliFields",
			Cpu = M68kCpuTarget.M68000,
			OutputFormat = M68kOutputFormat.Hunk,
			RuntimeProfile = M68kRuntimeProfile.Freestanding,
			MemoryManagement = M68kMemoryManagement.None,
			ExceptionMode = M68kExceptionMode.Yolo,
		});
		Assert.Equal(0, compiled.NativeCompatibility.FatalMachineFaultSiteCount);
		var bus = new TestBus();
		compiled.Code.CopyTo(bus.Memory.AsSpan((int)codeAddress));
		bus.WriteLong(0x4000, address);
		bus.WriteLong(stack, stop);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(codeAddress + compiled.EntryPoint, stack);
		for (var i = 0; i < 100 && cpu.State.ProgramCounter != stop; i++)
			cpu.ExecuteInstruction();
		Assert.Equal(stop, cpu.State.ProgramCounter);
		Assert.Equal(1024u, bus.ReadLong(address + DosLayout.CommandLineInterface.DefaultStack));
		Assert.Equal(42u, bus.ReadLong(address + DosLayout.CommandLineInterface.Module));
		Assert.Equal(1066u, cpu.State.D[0]);
	}

	public static unsafe uint UpdateCliFields()
	{
		var cli = (CommandLineInterface*)APTR.ReadUInt32(APTR.FromPointer(0x4000), 0);
		cli->DefaultStack = 1024;
		cli->Module = BPTR.FromRaw(42);
		return cli->Module.Raw + (uint)cli->DefaultStack;
	}

	[Theory]
	[InlineData(0u, 0x5000u, false)]
	[InlineData(0x5000u, 0u, false)]
	[InlineData(0u, 0x5000u, true)]
	[InlineData(0x5000u, 0u, true)]
	public void NativeCliSnapshotsCopyAtUnmanagedAddresses(uint source, uint destination, bool compact)
	{
		const uint codeAddress = 0x10000, stack = 0x80000, stop = 0x1000;
		var request = new M68kCompilationRequest
		{
			AssemblyPath = Assembly.GetExecutingAssembly().Location,
			EntryPoint = "CopperSharp.Compiler.Tests.AmigaDisplayDmaLayoutTests::CopyCliSnapshot",
			Cpu = M68kCpuTarget.M68000,
			OutputFormat = M68kOutputFormat.Hunk,
			RuntimeProfile = M68kRuntimeProfile.Freestanding,
			MemoryManagement = M68kMemoryManagement.None,
			ExceptionMode = M68kExceptionMode.Yolo,
			CodeSizeOptimizations = new M68kCodeSizeOptions(),
		};
		var unrolled = AmigaM68kCompiler.Compile(request);
		var compiled = compact ? AmigaM68kCompiler.Compile(request with
		{
			CodeSizeOptimizations = request.CodeSizeOptimizations with { SizeFirstCosts = true }
		}) : unrolled;
		if (compact)
			Assert.True(compiled.Code.Length < unrolled.Code.Length - 64);
		Assert.Equal(0, compiled.NativeCompatibility.FatalMachineFaultSiteCount);
		var bus = new TestBus();
		compiled.Code.CopyTo(bus.Memory.AsSpan((int)codeAddress));
		bus.WriteLong(0x4000, source);
		bus.WriteLong(0x4004, destination);
		bus.WriteLong(stack, stop);
		for (uint offset = 0; offset < CommandLineInterface.Size; offset += 4)
			bus.WriteLong(source + offset, 0x1234_5600u | offset);
		bus.WriteLong(source + CommandLineInterface.Size, 0x3939_5a5au);
		bus.WriteWord(destination + CommandLineInterface.Size + 2, 0xcccc);
		using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
		cpu.Reset(codeAddress + compiled.EntryPoint, stack);
		for (var i = 0; i < 400 && cpu.State.ProgramCounter != stop; i++)
			cpu.ExecuteInstruction();
		Assert.Equal(stop, cpu.State.ProgramCounter);
		for (uint offset = 0; offset < CommandLineInterface.Size; offset += 4)
		{
			uint expected = 0x1234_5600u | offset;
			Assert.Equal(expected, bus.ReadLong(source + offset));
			Assert.Equal(offset == DosLayout.CommandLineInterface.ReturnCode ? 20u : expected,
				bus.ReadLong(destination + offset));
		}
		Assert.Equal((ushort)0x3939, bus.ReadWord(destination + CommandLineInterface.Size));
		Assert.Equal((ushort)0xcccc, bus.ReadWord(destination + CommandLineInterface.Size + 2));
		Assert.Equal(source, cpu.State.D[0]);
	}

	[StructLayout(LayoutKind.Sequential, Pack = 2)]
	private struct CliSnapshot
	{
		public CommandLineInterface Cli;
		public ushort Sequence;
	}

	private static unsafe uint CopyCliSnapshot()
	{
		var source = (CliSnapshot*)APTR.ReadUInt32(APTR.FromPointer(0x4000), 0);
		var destination = (CliSnapshot*)APTR.ReadUInt32(APTR.FromPointer(0x4000), 4);
		var snapshot = *source;
		snapshot.Cli.ReturnCode = 20;
		*destination = snapshot;
		return (uint)source;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static uint CheckPackedArguments(ByteTriple triple, ShiftedScalar scalar) =>
		(uint)((triple.First ^ 4) | (triple.Middle ^ 0x50) | (triple.Last ^ 8)) | (scalar.Value ^ 0x3c3c5555);

	[StructLayout(LayoutKind.Sequential, Pack = 2)]
	private struct ByteTriple
	{
		public byte First;
		public byte Middle;
		public byte Last;
	}

	[StructLayout(LayoutKind.Explicit, Pack = 2)]
	private struct ShiftedScalar
	{
		[FieldOffset(2)] public uint Value;
	}

	private struct Envelope
	{
		public ByteTriple Triple;
		public uint Value;
	}

	private struct GenericEnvelope<T> where T : unmanaged
	{
		public T Payload;
		public uint Value;
	}
}
