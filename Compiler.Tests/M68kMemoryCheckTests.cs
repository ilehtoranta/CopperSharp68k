/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kMemoryCheckTests
{
	[Theory]
	[InlineData("222800047002B280", "7002B0A80004")]
	[InlineData("2210203C434C5952B280", "0C90434C5952")]
	[InlineData("1028001C0280000000FF4A00", "4A28001C")]
	public void FoldsEachReadAtFullWidth(string original, string folded)
	{
		Assert.True(Build(original, "57C2").AsSpan().StartsWith(Convert.FromHexString(folded)));
	}

	[Fact]
	public void KeepsComparisonDirectionWhenCarryIsLive()
	{
		const string original = "222800047002B280";
		Assert.Equal(Build(original, "55C2", enabled: false), Build(original, "55C2"));
	}

	private static byte[] Build(string check, string observe, bool enabled = true)
	{
		var a = new M68kAssembler
		{
			GeneratedCodeSizeOptions = new() { FoldMemoryChecks = enabled },
			GeneratedCodeSizeRanges = [("start", "end")]
		};
		a.Mark("start");
		var bytes = Convert.FromHexString(check + observe + "70007200");
		for (var i = 0; i < bytes.Length; i += 2)
			a.EmitWord((ushort)(bytes[i] << 8 | bytes[i + 1]));
		var returnOffset = a.Offset;
		a.EmitWord(0x4E75);
		a.SetInstructionEffects(returnOffset, new(0b00000100, 0, 0, 0x80,
			M68kConditionCodeSet.None, M68kConditionCodeSet.None,
			M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
		a.Mark("end");
		a.OptimizeForCpu(M68kCpuTarget.M68000, peepholeOptimization: M68kPeepholeOptimizationMode.Bounded);
		return a.Link(0, new Dictionary<string, uint>()).Bytes;
	}
}
