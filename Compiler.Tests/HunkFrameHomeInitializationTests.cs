namespace CopperSharp.Compiler.Tests;

public sealed class HunkFrameHomeInitializationTests
{
	[Theory]
	[InlineData(M68kRuntimeProfile.Freestanding, "free", false)]
	[InlineData(M68kRuntimeProfile.Freestanding, "free", true)]
	[InlineData(M68kRuntimeProfile.Freestanding, "all-incoming", true)]
	[InlineData(M68kRuntimeProfile.Resident, "free", true)]
	public void HunkOptInShrinksFrameInitialization(M68kRuntimeProfile profile, string pressure, bool sizeFirst)
	{
		foreach (var remainder in new uint[] { 0, 2 })
		{
			var baseline = M68kFrameClearRunsExecutionTests.Measure("two-33", pressure,
				M68kCpuTarget.M68000, M68kClrPolicy.Always, M68kPeepholeOptimizationMode.FixedPoint,
				false, remainder, sizeFirst: sizeFirst, hunkProfile: profile);
			var compact = M68kFrameClearRunsExecutionTests.Measure("two-33", pressure,
				M68kCpuTarget.M68000, M68kClrPolicy.Always, M68kPeepholeOptimizationMode.FixedPoint,
				false, remainder, sizeFirst: sizeFirst, hunkProfile: profile, frameOption: true);
			Assert.Equal(baseline.FrameSHA256, compact.FrameSHA256);
			Assert.True(compact.InitializerBytes < baseline.InitializerBytes);
		}
	}

	[Theory]
	[InlineData(M68kCpuTarget.M68020, false, "free")]
	[InlineData(M68kCpuTarget.M68000, true, "all-incoming")]
	[InlineData(M68kCpuTarget.M68000, false, "reserved-a0")]
	public void ExcludedFramesKeepTheirExistingInitialization(M68kCpuTarget target, bool dynamicFrame, string pressure)
	{
		var baseline = M68kFrameClearRunsExecutionTests.Measure("two-33", pressure, target, M68kClrPolicy.Always,
			M68kPeepholeOptimizationMode.FixedPoint, dynamicFrame, 0, hunkProfile: M68kRuntimeProfile.Freestanding);
		var enabled = M68kFrameClearRunsExecutionTests.Measure("two-33", pressure, target, M68kClrPolicy.Always,
			M68kPeepholeOptimizationMode.FixedPoint, dynamicFrame, 0, hunkProfile: M68kRuntimeProfile.Freestanding,
			frameOption: true);
		Assert.Equal(baseline.CodeSHA256, enabled.CodeSHA256);
		Assert.Equal(baseline.FrameSHA256, enabled.FrameSHA256);
	}
}
