using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Amiga;
using Copper68k;
using CopperSharp.Compiler;
using CopperSharp.Targets.Amiga;

namespace CopperSharp.Compiler.Tests;

public sealed partial class CopperBarsAssemblyTests
{
	private const string EntryPoint = "CopperBarsExample.Program::Main";

	[MethodImpl(MethodImplOptions.NoInlining)]
	public static ushort NoInlineRawRead() =>
		APTR.ReadUInt16(APTR.FromPointer(0x00DF_F000), 2);

	public static ushort CallNoInlineRawRead() => NoInlineRawRead();

	[Fact]
	public void GeneratedCopperListCrossesVerticalWrapBeforePalLine280()
	{
		var result = Compile(M68kOutputFormat.Assembly);
		var buildCopperList = MethodBody(result, "CopperBarsExample.Program::BuildCopperList");
		var copperWait = MethodBody(result, "CopperBarsExample.Program::CopperWait");

		// MOVEQ sign-extends -33. The word write observes $FFDF.
		var wrap = buildCopperList.IndexOf("moveq\t#-33,d0", StringComparison.Ordinal);
		var physicalLine280 = HexImmediateIndex(buildCopperList, value: 280);
		var interruptRequest = HexImmediateIndex(buildCopperList, value: 0x8010);

		Assert.True(wrap >= 0, "BuildCopperList must emit the realizable line-255 wrap WAIT $FFDF.");
		Assert.True(physicalLine280 > wrap, "The low eight bits of line 280 must follow the wrap WAIT.");
		Assert.True(interruptRequest > physicalLine280, "The Copper INTREQ move must follow the line-280 WAIT.");
		Assert.Contains("lsl.w\t#8", copperWait, StringComparison.Ordinal);
		Assert.Contains("addq.w\t#1,d0", copperWait, StringComparison.Ordinal);
	}

	[Fact]
	public void TakeoverLoopHasNoOsCallsAndCopperWritesStayWordSized()
	{
		var result = Compile(M68kOutputFormat.Assembly);
		var runDemo = MethodBody(result, "CopperBarsExample.Program::RunDemo");
		var writeCopperInstruction = MethodBody(
			result,
			"CopperBarsExample.Program::WriteCopperInstruction");

		Assert.DoesNotContain("\tjsr\t", runDemo, StringComparison.Ordinal);
		Assert.Equal(2, WordIndirectWrite().Matches(writeCopperInstruction).Count);
		Assert.DoesNotContain("move.b", writeCopperInstruction, StringComparison.Ordinal);
		Assert.DoesNotMatch(NonWordCustomControlWrite(), result.Text!);
	}

	[Fact]
	public void StrippedCopperBarsStaysWithinCorrectnessStageBudgets()
	{
		var result = Compile(M68kOutputFormat.Hunk);

		// Writable library-base slots stay observable across opaque native calls.
		// Their reads/writes retain relocations alongside actual code/data links.
		Assert.True(result.Code.Length <= 1_322, $"Code budget exceeded: {result.Code.Length} bytes.");
		Assert.True(result.Image.Length <= 1_476, $"Stripped HUNK budget exceeded: {result.Image.Length} bytes.");
		Assert.True(result.Relocations.Count <= 25,
			$"Relocation budget exceeded: {result.Relocations.Count} entries.");
	}

	[Fact]
	public void GeneratedAssemblyStaysWithinCorrectnessStagePatternBudgets()
	{
		var assembly = Compile(M68kOutputFormat.Assembly).Text!;

		Assert.True(Instruction().Matches(assembly).Count <= 447);
		Assert.True(CallInstruction().Matches(assembly).Count <= 44);
		// The DMA-enable mask also feeds a later comparison and must stay live.
		Assert.Contains("andi.w\t#$07FF", assembly, StringComparison.Ordinal);
		// Inlined hardware wrappers expose constant register offsets, eliminating
		// the custom-address/pointer argument normalizations. Keep a ceiling so
		// further removal of proven redundant extensions is also accepted.
		Assert.True(WordZeroExtension().Matches(assembly).Count <= 3);
	}

	[Fact]
	public void ConstantHardwareReadersInlineButNoInliningIsPreserved()
	{
		var result = Compile(M68kOutputFormat.Assembly);
		Assert.DoesNotContain(
			result.Symbols,
			symbol => symbol.Name is
				"Amiga.Hardware.CustomChip::ReadInterruptRequest" or
				"Amiga.Hardware.CiaA::ReadPortA");
		var wait = MethodBody(result, "CopperBarsExample.Program::WaitForCopperUpdateWindow");
		var mouse = MethodBody(result, "Amiga.Hardware.CiaA::IsLeftMouseButtonPressed");
		Assert.Contains("move.w\t$00DFF01E", wait, StringComparison.Ordinal);
		Assert.DoesNotContain("\tbsr", wait, StringComparison.Ordinal);
		Assert.Contains("move.b\t$00BFE001", mouse, StringComparison.Ordinal);

		var noInline = AmigaM68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = typeof(CopperBarsAssemblyTests).Assembly.Location,
			EntryPoint = $"{typeof(CopperBarsAssemblyTests).FullName}::{nameof(CallNoInlineRawRead)}",
			Cpu = M68kCpuTarget.M68000,
			OutputFormat = M68kOutputFormat.Assembly,
			ExceptionMode = M68kExceptionMode.Yolo
		});
		Assert.Contains(
			noInline.Symbols,
			symbol => symbol.Name.EndsWith($"::{nameof(NoInlineRawRead)}", StringComparison.Ordinal));
		var noInlineCaller = MethodBody(
			noInline,
			$"{typeof(CopperBarsAssemblyTests).FullName}::{nameof(CallNoInlineRawRead)}");
		Assert.DoesNotContain("$00DFF002", noInlineCaller, StringComparison.Ordinal);
		Assert.Matches("\\t(?:bsr|bra|jmp)", noInlineCaller);
	}

	[Fact]
	public void SdkMouseBooleanUsesCompactCanonicalMaterialization()
	{
		var result = Compile(M68kOutputFormat.Assembly);
		var mouse = MethodBody(result, "Amiga.Hardware.CiaA::IsLeftMouseButtonPressed");

		Assert.Contains("seq\td0\r\n\tneg.b\td0", mouse, StringComparison.Ordinal);
		Assert.DoesNotContain("ext.w\td0", mouse, StringComparison.Ordinal);
		Assert.DoesNotContain("neg.l\td0", mouse, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData(M68kCpuTarget.M68000)]
	[InlineData(M68kCpuTarget.M68020)]
	[InlineData(M68kCpuTarget.M68040)]
	[InlineData(M68kCpuTarget.M68060)]
	public void WaitUpdateLoopsCoverFourBarsAndNineWaitsAtExactStrides(M68kCpuTarget cpu)
	{
		var result = Compile(M68kOutputFormat.Assembly, cpu);
		var bars = MethodBody(result, "CopperBarsExample.Program::UpdateCopperWaits");
		var waits = MethodBody(result, "CopperBarsExample.Program::UpdateBarWaits");

		Assert.Matches(@"\tmoveq\t#8,d[0-7]", bars);
		AssertWaitLoop(bars, 4, calls: true);
		Assert.Matches(@"\tmoveq\t#72,d[0-7]", bars);
		Assert.Matches(@"\tmoveq\t#24,d[0-7]", bars);
		AssertWaitLoop(waits, 9, calls: false);
		Assert.Matches(@"\tadda\.l\td[0-7],a0", waits);
		Assert.Matches(@"\tlsl\.w\t#8,d1\r?\n\taddq\.w\t#1,d1", waits);
		Assert.Matches(@"\tmove\.w\td1,\(a0\)\r?\n\taddi\.w\t#\$0100,d1\r?\n\taddq\.l\t#8,a0", waits);
		Assert.DoesNotContain("(a7)", waits, StringComparison.Ordinal);
	}

	private static void AssertWaitLoop(string body, int count, bool calls)
	{
		var latch = Regex.Match(body, @"\tdbra\t(?<index>d[0-7]),(?<header>\w+)");
		Assert.True(latch.Success, body);
		string index = latch.Groups["index"].Value;
		int start = body.IndexOf($"\tmoveq\t#{count - 1},{index}", StringComparison.Ordinal);
		int header = body.IndexOf(latch.Groups["header"].Value + ":", StringComparison.Ordinal);
		Assert.True(start >= 0 && start < header && header < latch.Index, body);
		var sites = CallInstruction().Matches(body).Cast<Match>();
		if (calls) Assert.InRange(Assert.Single(sites).Index, header, latch.Index);
		else Assert.Empty(sites);
		Assert.DoesNotContain("\tbra.", body, StringComparison.Ordinal);
	}

	internal static M68kCompilationResult Compile(M68kOutputFormat outputFormat,
		M68kCpuTarget cpu = M68kCpuTarget.M68000) =>
		AmigaM68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = typeof(CopperBarsExample.Program).Assembly.Location,
			EntryPoint = EntryPoint,
			Cpu = cpu,
			OutputFormat = outputFormat,
			RuntimeProfile = M68kRuntimeProfile.Application,
			ExceptionMode = M68kExceptionMode.Yolo,
			Hunk = new HunkOutputOptions { IncludeSymbols = false }
		});

	private static string MethodBody(M68kCompilationResult result, string symbolName)
	{
		var assembly = Assert.IsType<string>(result.Text);
		var labels = TopLevelMethodLabel().Matches(assembly);
		var methods = result.Symbols
			.Where(symbol => symbol.Name.Contains("::", StringComparison.Ordinal))
			.ToArray();
		Assert.Equal(methods.Length, labels.Count);

		var methodIndex = Array.FindIndex(methods, symbol => symbol.Name == symbolName);
		Assert.True(methodIndex >= 0, $"Generated symbol was not found: {symbolName}.");
		var start = labels[methodIndex].Index;
		var end = methodIndex + 1 < labels.Count ? labels[methodIndex + 1].Index : assembly.Length;
		return assembly[start..end];
	}

	private static int HexImmediateIndex(string assembly, uint value)
	{
		foreach (Match match in HexImmediate().Matches(assembly))
		{
			if (uint.TryParse(
					match.Groups[1].Value,
					NumberStyles.HexNumber,
					CultureInfo.InvariantCulture,
					out var parsed) &&
				parsed == value)
			{
				return match.Index;
			}
		}
		return -1;
	}

	[GeneratedRegex(
		"^C68K_method_003A(?![^\\r\\n]*_003A(?:BB|end))[^\\r\\n]+:\\r?$",
		RegexOptions.Multiline)]
	private static partial Regex TopLevelMethodLabel();

	[GeneratedRegex("#\\$([0-9A-Fa-f]+)")]
	private static partial Regex HexImmediate();

	[GeneratedRegex("^\\s*move\\.w\\s+[^,]+,-?\\d*\\(a[0-7](?:,[^)]+)?\\)\\r?$", RegexOptions.Multiline)]
	private static partial Regex WordIndirectWrite();

	[GeneratedRegex("^\\s*move\\.(?:b|l)\\s+[^,]+,(?:136|150|154|156|158)\\(a[0-7]\\)\\r?$", RegexOptions.Multiline)]
	private static partial Regex NonWordCustomControlWrite();

	[GeneratedRegex("^\\t(?!dc\\.)[a-z]", RegexOptions.Multiline)]
	private static partial Regex Instruction();

	[GeneratedRegex("^\\t(?:bsr(?:\\.[sw])?|jsr)\\t", RegexOptions.Multiline)]
	private static partial Regex CallInstruction();

	[GeneratedRegex("andi\\.l\\t#\\$0000FFFF")]
	private static partial Regex WordZeroExtension();
}

public sealed partial class CompilerExecutionTests
{
	[Theory]
	[InlineData(M68kCpuTarget.M68000, M68kCpuModel.M68000, 1016, 1168, 1832, 24296, 112, 1, 1, 4)]
	[InlineData(M68kCpuTarget.M68020, M68kCpuModel.M68020, 1048, 1200, 505, 5901, 112, 1, 1, 4)]
	[InlineData(M68kCpuTarget.M68040, M68kCpuModel.M68040, 1034, 1188, 207, 2189, 112, 1, 1, 4)]
	[InlineData(M68kCpuTarget.M68060, M68kCpuModel.M68060, 1034, 1188, 207, 2189, 112, 1, 1, 4)]
	public void CopperWaitUpdatesPreserveStridesAndWrap(M68kCpuTarget target, M68kCpuModel model,
		int bytes, int hunkBytes, long cycles, long buildCycles, int saved, int spills, int reloads, int frame)
	{
		var image = CopperBarsAssemblyTests.Compile(M68kOutputFormat.Hunk, target);
		M68kBudgetChecks.AssertAllocation(image, saved, spills, frame, reloads);
		Assert.InRange(image.Code.Length, 1, bytes);
		Assert.InRange(image.Image.Length, 1, hunkBytes);
		var build = image.Symbols.Single(s => s.Name == "CopperBarsExample.Program::BuildCopperList");
		var pair = image.Symbols.Single(s => s.Name == "CopperBarsExample.Program::WriteCopperInstruction");
		var update = image.Symbols.Single(s => s.Name == "CopperBarsExample.Program::UpdateCopperWaits");
		var bus = CreateHunkBus(image);
		const uint list = 0x30000;
		const ushort untouched = 0xA55A;
		foreach (uint top in new uint[] { 0, 128, 245, 0x7FFFFFF7, uint.MaxValue })
		{
			bus.WriteLong(list - 4, 0xC0FFEE00);
			bus.WriteLong(list + 312, 0xDEADBEEF);
			Execute(bus, model, HunkLoadAddress + build.Address,
				initialize: state =>
				{
					state.A[0] = list;
					state.D[0] = top;
					for (int n = 2; n < 8; n++) state.D[n] = 0xACED0000u + (uint)n;
					for (int n = 2; n < 7; n++) state.A[n] = 0xBEEF0000u + (uint)n;
				},
				afterReturn: state =>
				{
					Assert.InRange(state.Cycles, 1, buildCycles);
					for (int n = 2; n < 8; n++) Assert.Equal(0xACED0000u + (uint)n, state.D[n]);
					for (int n = 2; n < 7; n++) Assert.Equal(0xBEEF0000u + (uint)n, state.A[n]);
				});
			Assert.Equal(0xC0FFEE00u, bus.ReadLong(list - 4));
			Assert.Equal(0x01000000u, bus.ReadLong(list));
			Assert.Equal(0x01800001u, bus.ReadLong(list + 4));
			uint[] levels = [3, 7, 11, 15, 15, 11, 7, 3];
			uint[] channels = [0x100, 0x110, 0x10, 1];
			for (uint bar = 0; bar < 4; bar++)
			for (uint line = 0; line < 9; line++)
			{
				uint at = list + 8 + 72 * bar + 8 * line;
				uint y = unchecked(top + 24 * bar + line);
				uint color = line == 8 ? 1 : levels[line] * channels[bar];
				Assert.Equal((y << 24) | 0x0001FFFEu, bus.ReadLong(at));
				Assert.Equal(0x01800000u | color, bus.ReadLong(at + 4));
			}
			Assert.Equal(0xFFDFFFFEu, bus.ReadLong(list + 296));
			Assert.Equal(0x1801FFFEu, bus.ReadLong(list + 300));
			Assert.Equal(0x009C8010u, bus.ReadLong(list + 304));
			Assert.Equal(0xFFFFFFFEu, bus.ReadLong(list + 308));
			Assert.Equal(0xDEADBEEFu, bus.ReadLong(list + 312));

			for (uint offset = 0; offset < 312; offset += 2)
				bus.WriteWord(list + offset, untouched);
			Execute(bus, model, HunkLoadAddress + update.Address,
				initialize: state =>
				{
					state.A[0] = list;
					state.D[0] = top;
					for (int n = 2; n < 8; n++) state.D[n] = 0xACED0000u + (uint)n;
				},
				afterReturn: state =>
				{
					Assert.InRange(state.Cycles, 1, cycles);
					for (int n = 2; n < 8; n++) Assert.Equal(0xACED0000u + (uint)n, state.D[n]);
				});

			// Four bars, nine waits each. Check the gaps between waits
			// and both ends of the list as well as the vertical positions.
			for (uint offset = 0; offset < 312; offset += 2)
			{
				ushort expected = untouched;
				if (offset is >= 8 and < 296 && offset % 8 == 0)
				{
					uint wait = offset / 8 - 1;
					uint line = unchecked(top + 24 * (wait / 9) + wait % 9);
					expected = unchecked((ushort)((line << 8) | 1));
				}
				Assert.Equal(expected, bus.ReadWord(list + offset));
			}
		}
		// The list can overlap its cursor. First update the low half
		// of the cursor, then use that new offset for the second store.
		bus.WriteLong(list, 0);
		for (uint offset = 4; offset < 16; offset += 4) bus.WriteLong(list + offset, 0xCAFECAFE);
		Execute(bus, model, HunkLoadAddress + pair.Address, initialize: state =>
		{
			state.A[0] = list + 2;
			state.A[1] = list;
			state.D[0] = 6;
			state.D[1] = 0x4567;
		});
		Assert.Equal(10u, bus.ReadLong(list));
		Assert.Equal(0xCAFECAFEu, bus.ReadLong(list + 4));
		Assert.Equal(0xCAFE4567u, bus.ReadLong(list + 8));
		Assert.Equal(0xCAFECAFEu, bus.ReadLong(list + 12));
	}
}