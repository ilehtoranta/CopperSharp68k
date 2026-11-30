/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Output;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kRomBranchIslandTests
{
	[Theory]
	[InlineData(3, false, false)]
	[InlineData(4, true, false)]
	[InlineData(2, false, true)]
	[InlineData(3, true, true)]
	[InlineData(4, true, true)]
	public void ShareOnlyProfitableFarTransfers(int count, bool expectIsland, bool relocatable)
	{
		var assembler = new M68kAssembler();
		for (int i = 0; i < count; i++)
		{
			assembler.Mark("entry" + i);
			if ((i & 1) == 0)
			{
				assembler.EmitJsr("callee", external: false);
				assembler.EmitWord(0x4e75);
			}
			else assembler.EmitJmp("callee", external: false);
		}
		while (assembler.Offset < 25000) assembler.EmitWord(0x4e75);
		assembler.RomBranchIslands.ReserveAfterMethod(assembler);
		while (assembler.Offset < 74000) assembler.EmitWord(0x4e75);
		assembler.Mark("callee");
		assembler.EmitWord(0x40c0); // MOVE SR,D0
		assembler.EmitWord(0x4e75);
		assembler.MarkDataStart();
		var linked = assembler.Link(relocatable ? 0u : 0x10000u, new Dictionary<string, uint>(),
			accountForRelocations: relocatable);
		Assert.Equal(expectIsland ? 1 : 0, linked.Labels.Keys.Count(l => l.StartsWith("__rom_far_jump_")));
		Assert.Equal(74000 - 384 + (expectIsland ? 6 - 2 * count : 0), linked.Labels["callee"]);

		const uint stack = 0x80000, done = 0x1000;
		var load = relocatable ? 0x24000u : 0x10000u;
		var code = linked.Bytes;
		if (relocatable)
		{
			Assert.Equal(expectIsland ? 1 : count, linked.Relocations.Count);
			var hunk = HunkWriter.Write(code, linked.Relocations, [], linked.Labels,
				code.Length, new HashSet<string>(), new HunkOutputOptions { IncludeSymbols = false });
			code = ResidentCodeSizeExecutionTests.LoadImage(hunk, load);
		}
		var bus = new TestBus(0x100000);
		code.CopyTo(bus.Memory.AsSpan((int)load));
		for (int i = 0; i < count; i++)
		{
			bus.WriteLong(stack, done);
			using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
			cpu.Reset(load + (uint)linked.Labels["entry" + i], stack);
			cpu.State.StatusRegister = 0x2715;
			cpu.State.A[0] = 0x314159;
			for (int step = 0; step < 8 && cpu.State.ProgramCounter != done; step++)
				cpu.ExecuteInstruction();
			Assert.Equal(done, cpu.State.ProgramCounter);
			Assert.Equal(stack + 4, cpu.State.A[7]);
			Assert.Equal(0x314159u, cpu.State.A[0]);
			Assert.Equal(0x2715u, cpu.State.D[0] & 0xffff);
		}
	}
}
