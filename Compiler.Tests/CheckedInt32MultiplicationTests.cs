/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Copper68k;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;
using CopperSharp.Runtime;
using CopperSharp.Tools.CilicaAudit;
using Xunit.Abstractions;

namespace CopperSharp.Compiler.Tests;

public sealed class CheckedInt32MultiplicationTests(ITestOutputHelper output)
{
	private const int OverflowResult = unchecked((int)0xDEAD42EF);
	private static readonly (int Left, int Right)[] Pairs = [
		(0, int.MinValue), (int.MinValue, 0), (0, int.MaxValue), (1, int.MaxValue), (int.MaxValue, 1),
		(int.MinValue, 1), (1, int.MinValue), (int.MinValue, -1), (-1, int.MinValue),
		(int.MinValue, int.MinValue), (int.MaxValue, int.MaxValue), (int.MaxValue, 2), (int.MinValue, 2),
		(46340, 46340), (46341, 46341), (-46340, 46340), (-46341, 46341), (65535, 65535),
		(21, 100_000_000), (22, 100_000_000), (-21, 100_000_000), (-22, 100_000_000),
		(7, 13), (-7, 13), (7, -13), (-7, -13), (-1, -1), (int.MaxValue, -1)];

	public static IEnumerable<object[]> Targets()
	{
		foreach (var cpu in new[] { M68kCpuTarget.M68000, M68kCpuTarget.M68020, M68kCpuTarget.M68040, M68kCpuTarget.M68060 })
		foreach (var mode in new[] { M68kPeepholeOptimizationMode.Disabled, M68kPeepholeOptimizationMode.FixedPoint, M68kPeepholeOptimizationMode.Bounded })
			yield return [cpu, mode];
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(1, 100_000_000)]
	[InlineData(-1, -100_000_000)]
	[InlineData(21, 2_100_000_000)]
	[InlineData(22, 42)]
	[InlineData(-21, -2_100_000_000)]
	[InlineData(-22, 42)]
	[InlineData(int.MinValue, 42)]
	[InlineData(int.MaxValue, 42)]
	public void BenchmarkOracleChecksBothSignedOverflowBoundaries(int input, int expected) =>
		Assert.Equal(expected, ReferenceResults.Get("CheckedOverflow", input));

	[Fact]
	public void RuntimeHelperMatchesClrForBoundariesAndDeterministicInputs()
	{
		foreach (var pair in Pairs) Check(pair.Left, pair.Right);
		var random = new Random(321711);
		for (int n = 0; n < 10_000; n++)
			Check((int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1), (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
		static void Check(int left, int right)
		{
			int expected;
			try { expected = checked(left * right); }
			catch (OverflowException) { Assert.Throws<OverflowException>(() => Integer32Arithmetic.MultiplyCheckedSigned(left, right)); return; }
			Assert.Equal(expected, Integer32Arithmetic.MultiplyCheckedSigned(left, right));
		}
	}

	[Theory]
	[MemberData(nameof(Targets))]
	public void ProductsDiscardedResultsAndExceptionUnwindingMatchClr(M68kCpuTarget cpu, M68kPeepholeOptimizationMode mode)
	{
		foreach (string entry in new[] { "Direct", "ThroughCall", "Discarded", "Finally", "NarrowAfterChecked", "ConstantFactor", "PlainNarrowLocal", "ArgumentHome",
			"SignedWords", "SignedBytes", "UnsignedWordAndByte", "LiveAddend", "TwoProducts", "ExplicitProduct", "MixedProduct", "ScaleProduct", "LiveMask", "UnsignedNarrow" })
		{
			var result = Compile(entry, cpu, mode);
			long hot = 0, success = 0, overflow = 0;
			foreach (var (left, right) in Pairs)
			{
				int expected;
				bool failed = false;
				try
				{
					int product = entry switch
					{
						"PlainNarrowLocal" or "ArgumentHome" => unchecked((byte)left),
						"ConstantFactor" => checked(left * 100_000_000),
						"NarrowAfterChecked" => checked(unchecked((ushort)left) * unchecked((ushort)right)),
						"SignedWords" => unchecked((short)left * (short)right),
						"SignedBytes" => unchecked((sbyte)left * (sbyte)right),
						"UnsignedWordAndByte" => unchecked((ushort)left * (byte)right),
						"LiveAddend" => unchecked(left + checked(left * right)),
						"TwoProducts" => unchecked(checked(left * right) * 2),
						"ScaleProduct" => checked(left * right * 3),
						"LiveMask" => unchecked((int)((uint)left ^ checked(unchecked((uint)left) * unchecked((uint)right)))),
						"UnsignedNarrow" => unchecked((byte)checked(unchecked((uint)left) * unchecked((uint)right))),
						_ => checked(left * right)
					};
					expected = entry == "Discarded" ? 0 : entry == "NarrowAfterChecked" ? unchecked((byte)product) : product;
				}
				catch (OverflowException) { expected = OverflowResult; failed = true; }
				if (entry == "Finally") expected ^= 7;
				int actual = Execute(result, cpu, left, right, out long cycles);
				if (left == 7 && right == 13) hot = cycles;
				if (failed)
					overflow = Math.Max(overflow, cycles);
				else success = Math.Max(success, cycles);
				Assert.True(expected == actual, $"{entry}({left},{right}) on {cpu}/{mode}: expected {expected}, actual {actual}");
			}
			if (mode != M68kPeepholeOptimizationMode.Bounded || entry is "PlainNarrowLocal" or "ArgumentHome") continue;
			var limits = ProductBudget(entry, cpu);
			output.WriteLine($"BENCH {cpu} Signed{entry} {result.Code.Length} {hot} {success} {overflow}");
			M68kBudgetChecks.AssertAllocation(result, limits.SavedBytes);
			Assert.InRange(result.Code.Length, 1, limits.Bytes);
			Assert.InRange(hot, 1, limits.Hot);
			Assert.InRange(success, 1, limits.Success);
			Assert.InRange(overflow, limits.Overflow == 0 ? 0 : 1, limits.Overflow);
		}
	}

	private readonly record struct Cost(int Bytes, int Hot, int Success, int Overflow, int SavedBytes = 0);

	private static Cost ProductBudget(string entry, M68kCpuTarget cpu)
	{
		// Keep the successful 7 * 13 path separate from the most expensive
		// successful and throwing boundary inputs.
		(Cost M00, Cost M20, Cost M40, Cost M60) limits = entry switch
		{
			nameof(CheckedInt32Fixture.Direct) => (new(92, 304, 388, 402), new(38, 53, 53, 57), new(38, 12, 12, 13), new(38, 12, 12, 13)),
			nameof(CheckedInt32Fixture.ThroughCall) => (new(538, 392, 476, 1294, 8), new(446, 62, 62, 222), new(446, 14, 14, 79), new(446, 14, 14, 79)),
			nameof(CheckedInt32Fixture.Discarded) => (new(94, 308, 392, 402), new(38, 53, 53, 56), new(38, 12, 12, 12), new(38, 12, 12, 12)),
			nameof(CheckedInt32Fixture.Finally) => (new(706, 630, 714, 1868, 8), new(620, 111, 111, 360), new(620, 32, 32, 133), new(620, 32, 32, 133)),
			nameof(CheckedInt32Fixture.NarrowAfterChecked) => (new(52, 240, 266, 274), new(52, 67, 67, 71), new(52, 16, 16, 17), new(52, 16, 16, 17)),
			nameof(CheckedInt32Fixture.ConstantFactor) => (new(46, 222, 222, 114), new(28, 39, 39, 43), new(28, 6, 6, 7), new(28, 6, 6, 7)),
			nameof(CheckedInt32Fixture.SignedWords) => (new(16, 102, 116, 0), new(16, 35, 35, 0), new(16, 6, 6, 0), new(16, 6, 6, 0)),
			nameof(CheckedInt32Fixture.SignedBytes) => (new(22, 114, 114, 0), new(20, 39, 39, 0), new(20, 8, 8, 0), new(20, 8, 8, 0)),
			nameof(CheckedInt32Fixture.UnsignedWordAndByte) => (new(18, 104, 114, 0), new(18, 36, 36, 0), new(18, 7, 7, 0), new(18, 7, 7, 0)),
			nameof(CheckedInt32Fixture.LiveAddend) => (new(472, 356, 440, 1090, 8), new(38, 43, 43, 46), new(38, 10, 10, 10), new(38, 10, 10, 10)),
			nameof(CheckedInt32Fixture.TwoProducts) => (new(510, 660, 828, 1114, 8), new(72, 84, 84, 54), new(72, 21, 21, 14), new(72, 21, 21, 14)),
			nameof(CheckedInt32Fixture.ExplicitProduct) => (new(80, 228, 312, 326), new(24, 34, 34, 38), new(24, 5, 5, 6), new(24, 5, 5, 6)),
			nameof(CheckedInt32Fixture.MixedProduct) => (new(184, 284, 374, 388), new(72, 47, 49, 53), new(72, 11, 11, 12), new(72, 11, 11, 12)),
			nameof(CheckedInt32Fixture.ScaleProduct) => (new(90, 264, 304, 346), new(32, 59, 59, 63), new(32, 8, 8, 9), new(32, 8, 8, 9)),
			nameof(CheckedInt32Fixture.LiveMask) => (new(56, 318, 2064, 1952), new(56, 75, 483, 460), new(38, 10, 10, 10), new(38, 10, 10, 10)),
			nameof(CheckedInt32Fixture.UnsignedNarrow) => (new(46, 286, 2032, 1924), new(46, 68, 476, 453), new(30, 6, 6, 6), new(30, 6, 6, 6)),
			_ => throw new ArgumentOutOfRangeException(nameof(entry))
		};
		return cpu switch
		{
			M68kCpuTarget.M68000 => limits.M00,
			M68kCpuTarget.M68020 => limits.M20,
			M68kCpuTarget.M68040 => limits.M40,
			M68kCpuTarget.M68060 => limits.M60,
			_ => throw new ArgumentOutOfRangeException(nameof(cpu))
		};
	}

	[Theory]
	[MemberData(nameof(Targets))]
	public void ConstantOverflowIsRetainedEvenWhenItsResultIsDiscarded(M68kCpuTarget cpu, M68kPeepholeOptimizationMode mode)
	{
		var directory = Path.Combine(AppContext.BaseDirectory, "CheckedInt32Probes", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		var assembly = new PersistedAssemblyBuilder(new AssemblyName("CheckedConstant"), typeof(object).Assembly);
		var module = assembly.DefineDynamicModule("CheckedConstant");
		var type = module.DefineType("CheckedConstant", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
		var method = type.DefineMethod("Entry", MethodAttributes.Public | MethodAttributes.Static, typeof(int), Type.EmptyTypes);
		var il = method.GetILGenerator();
		il.DeclareLocal(typeof(int));
		il.BeginExceptionBlock();
		il.Emit(OpCodes.Ldc_I4, int.MaxValue); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Mul_Ovf); il.Emit(OpCodes.Pop);
		il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc_0);
		il.BeginCatchBlock(typeof(OverflowException)); il.Emit(OpCodes.Pop);
		il.Emit(OpCodes.Ldc_I4, OverflowResult); il.Emit(OpCodes.Stloc_0);
		il.EndExceptionBlock(); il.Emit(OpCodes.Ldloc_0); il.Emit(OpCodes.Ret); type.CreateType();
		var path = Path.Combine(directory, "CheckedConstant.dll"); assembly.Save(path);
		var result = M68kCompiler.Compile(Request(path, "CheckedConstant::Entry", cpu, mode));
		Assert.Equal(OverflowResult, Execute(result, cpu, 0, 0, out _));
	}

	[Fact]
	public void LoweringPreservesTheOriginalCheckedInstructionOffsetAndRegistersItsHelper()
	{
		using var module = new CompilationModule(typeof(CheckedInt32Fixture).Assembly.Location,
			managedAssemblyPaths: [typeof(Integer32Arithmetic).Assembly.Location]);
		var method = module.ApplyTargetRuntimeOverride(module.ResolveEntryPoint(typeof(CheckedInt32Fixture).FullName + "::Direct"));
		var raw = typeof(CheckedInt32Fixture).GetMethod("Direct")!.GetMethodBody()!.GetILAsByteArray()!;
		var original = Assert.Single(CilInstructionDecoder.Decode(raw, "Direct").Where(i => i.OpCode == OpCodes.Mul_Ovf));
		var call = Assert.Single(method.Instructions.Where(i => i.Offset == original.Offset));
		Assert.Equal(OpCodes.Call, call.OpCode);
		Assert.Equal(original.NextOffset, call.NextOffset);
		Assert.Equal(0, call.Operand);
		Assert.Contains("Integer32Arithmetic::MultiplyCheckedSigned", module.ResolveMethodToken(0, method, call.Offset).Definition!.DisplayName);
	}

	[Fact]
	public void MissingNumericRuntimeReportsAnExplicitDiagnostic()
	{
		using var module = new CompilationModule(typeof(CheckedInt32Fixture).Assembly.Location);
		var error = Assert.Throws<M68kCompilationException>(() =>
			module.ApplyTargetRuntimeOverride(module.ResolveEntryPoint(typeof(CheckedInt32Fixture).FullName + "::Direct")));
		Assert.Equal(M68kDiagnosticIds.InvalidInput, error.DiagnosticId);
		Assert.Contains("Integer32Arithmetic::MultiplyCheckedSigned", error.Message);
	}

	[Fact]
	public void CheckedInt64MultiplicationRemainsExplicitlyUnsupported()
	{
		var error = Assert.Throws<M68kCompilationException>(() => Compile("Unsupported64", M68kCpuTarget.M68000, M68kPeepholeOptimizationMode.FixedPoint));
		Assert.Equal(M68kDiagnosticIds.UnsupportedInstruction, error.DiagnosticId);
		Assert.Contains("checked 64-bit", error.Message);
	}

	private static M68kCompilationResult Compile(string entry, M68kCpuTarget cpu, M68kPeepholeOptimizationMode mode) =>
		M68kCompiler.Compile(Request(typeof(CheckedInt32Fixture).Assembly.Location, typeof(CheckedInt32Fixture).FullName + "::" + entry, cpu, mode));

	private static M68kCompilationRequest Request(string path, string entry, M68kCpuTarget cpu, M68kPeepholeOptimizationMode mode) => new() {
		AssemblyPath = path, EntryPoint = entry, Cpu = cpu, IncludedExportNames = [], OutputFormat = M68kOutputFormat.Hunk,
		ManagedAssemblyPaths = [typeof(M68kRuntime).Assembly.Location, typeof(Integer32Arithmetic).Assembly.Location],
		ExceptionMode = M68kExceptionMode.Full, RuntimeProfile = M68kRuntimeProfile.Application,
		MemoryManagement = M68kMemoryManagement.None, PeepholeOptimization = mode
	};

	private static int Execute(M68kCompilationResult result, M68kCpuTarget target, int left, int right, out long cycles)
	{
		var bus = new TestBus(0x210000);
		result.Code.CopyTo(bus.Memory.AsSpan(0x10000));
		foreach (var relocation in result.Relocations) { uint at = 0x10000 + (uint)relocation.Offset; bus.WriteLong(at, bus.ReadLong(at) + 0x10000); }
		bus.WriteLong(0x200000, 0x1000); bus.WriteLong(0x4000, unchecked((uint)left)); bus.WriteLong(0x4004, unchecked((uint)right));
		using var cpu = M68kCoreFactory.Default.Create(Enum.Parse<M68kCpuModel>(target.ToString()), bus);
		cpu.Reset(0x10000 + result.EntryPoint, 0x200000);
		for (int n = 0; n < 1_000_000; n++)
		{
			if (cpu.State.ProgramCounter == 0x1000)
			{
				Assert.Equal(0x200004u, cpu.State.A[7]);
				cycles = (long)cpu.State.Cycles;
				return unchecked((int)cpu.State.D[0]);
			}
			cpu.ExecuteInstruction(); Assert.False(cpu.State.Stopped || cpu.State.Halted);
		}
		throw new InvalidOperationException("Checked multiply execution exceeded its instruction budget.");
	}
}

public static unsafe class CheckedInt32Fixture
{
	private const int OverflowResult = unchecked((int)0xDEAD42EF);
	private static int Left() => *(int*)0x4000;
	private static int Right() => *(int*)0x4004;
	private static int cleanup;
	public static int Direct() { try { return checked(Left() * Right()); } catch (OverflowException) { return OverflowResult; } }
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static int Product(int left, int right) => checked(left * right);
	public static int ThroughCall() { try { return Product(Left(), Right()); } catch (OverflowException) { return OverflowResult; } }
	public static int Discarded() { try { _ = checked(Left() * Right()); return 0; } catch (OverflowException) { return OverflowResult; } }
	public static int Finally() {
		int result;
		try { try { result = Product(Left(), Right()); } finally { cleanup = 7; } }
		catch (OverflowException) { result = OverflowResult; }
		return result ^ cleanup;
	}
	public static int NarrowAfterChecked() {
		ushort left = unchecked((ushort)Left()), right = unchecked((ushort)Right());
		try { return unchecked((byte)checked((int)left * right)); }
		catch (OverflowException) { return OverflowResult; }
	}
	public static int ConstantFactor() { try { return checked(Left() * 100_000_000); } catch (OverflowException) { return OverflowResult; } }
	public static int PlainNarrowLocal() { try { return unchecked((byte)Left()); } catch (OverflowException) { return OverflowResult; } }
	public static int ArgumentHome() => SetArgument(0);
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static int SetArgument(int argument) { argument = unchecked((byte)Left()); return ReadArgument(ref argument); }
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static int ReadArgument(ref int argument) => argument;

	public static int SignedWords()
	{
		try { return checked(unchecked((short)*(int*)0x4000) * unchecked((short)*(int*)0x4004)); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int SignedBytes()
	{
		try { return checked(unchecked((sbyte)*(int*)0x4000) * unchecked((sbyte)*(int*)0x4004)); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int UnsignedWordAndByte()
	{
		try { return checked(unchecked((ushort)*(int*)0x4000) * unchecked((byte)*(int*)0x4004)); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int LiveAddend()
	{
		try { return unchecked(*(int*)0x4000 + checked(unchecked(*(int*)0x4000) * unchecked(*(int*)0x4004))); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int TwoProducts()
	{
		try
		{
			return unchecked(checked(unchecked(*(int*)0x4000) * unchecked(*(int*)0x4004)) +
				checked(unchecked(*(int*)0x4000) * unchecked(*(int*)0x4004)));
		}
		catch (OverflowException) { return OverflowResult; }
	}

	public static int ExplicitProduct()
	{
		try { return Integer32Arithmetic.MultiplyCheckedSigned(*(int*)0x4000, *(int*)0x4004); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int MixedProduct()
	{
		try
		{
			return *(int*)0x4000 < 0
				? checked(unchecked(*(int*)0x4000) * unchecked(*(int*)0x4004))
				: Integer32Arithmetic.MultiplyCheckedSigned(*(int*)0x4000, *(int*)0x4004);
		}
		catch (OverflowException) { return OverflowResult; }
	}

	public static int ScaleProduct()
	{
		try { return checked(unchecked(*(int*)0x4000) * unchecked(*(int*)0x4004) * 3); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int LiveMask()
	{
		try { return unchecked((int)(*(uint*)0x4000 ^ checked(unchecked(*(uint*)0x4000) * unchecked(*(uint*)0x4004)))); }
		catch (OverflowException) { return OverflowResult; }
	}

	public static int UnsignedNarrow()
	{
		try { return unchecked((byte)checked(unchecked(*(uint*)0x4000) * unchecked(*(uint*)0x4004))); }
		catch (OverflowException) { return OverflowResult; }
	}
	public static long Unsupported64() => checked((long)Left() * Right());
}
