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
		Assert.Equal(0u, cpu.State.D[0]); // Sprite position and control were read through the union.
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
		return (uint)((sprite->Position ^ 0x1234) | (sprite->Control ^ 0x5678));
	}

	[StructLayout(LayoutKind.Sequential, Pack = 2)]
	private struct ByteTriple
	{
		public byte First;
		public byte Middle;
		public byte Last;
	}
}
