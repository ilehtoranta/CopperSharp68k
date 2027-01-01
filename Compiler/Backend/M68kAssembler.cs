/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace CopperSharp.Compiler.Backend;

internal enum M68kCondition : byte
{
	True = 0,
	False = 1,
	Higher = 2,
	LowerOrSame = 3,
	CarryClear = 4,
	CarrySet = 5,
	NotEqual = 6,
	Equal = 7,
	OverflowClear = 8,
	OverflowSet = 9,
	Plus = 10,
	Minus = 11,
	GreaterOrEqual = 12,
	LessThan = 13,
	GreaterThan = 14,
	LessOrEqual = 15
}

internal enum M68kFpuFormat : byte
{
	LongInteger = 0,
	Single = 1,
	Double = 5
}

internal enum M68kFpuOperation : byte
{
	Move = 0x00,
	TruncateToInteger = 0x03,
	SquareRoot = 0x04,
	Absolute = 0x18,
	Negate = 0x1A,
	Divide = 0x20,
	Add = 0x22,
	Multiply = 0x23,
	Subtract = 0x28,
	Compare = 0x38,
	Test = 0x3A
}

internal sealed partial class M68kAssembler
{
	internal HashSet<string> VolatileMethodLabels { get; } = new(StringComparer.Ordinal);
	internal HashSet<string> InductionHelpers { get; } = new(StringComparer.Ordinal);
	// A bare assembler sequence uses A0 as scratch. Generated methods and
	// export adapters can instead have an address result, even if an RTS
	// has no explicit instruction effects (for example after tail sharing).
	internal bool ImplicitReturnMayUseA0 { get; init; }
	internal bool CompactApplicationAddresses { get; set; }
	internal bool CompactHunkAddresses { get; set; }
	// Enable individual loads without opting into HUNK repacking or static-store scratch allocation.
	internal bool PreferPcRelativeLoads { get; set; }
	private bool CompactSameHunkAddresses => CompactApplicationAddresses || CompactHunkAddresses;
	internal bool CompactApplicationStatics { get; set; }
	private readonly M68kAssemblyBuffer _buffer = new();
	private List<byte> _bytes => _buffer.Bytes;
	private M68kOffsetMap _labels => _buffer.Labels;
	private List<BranchFixup> _branches => _buffer.Branches;
	private List<AddressFixup> _addresses => _buffer.Addresses;
	private List<PcRelativeFixup> _pcRelative => _buffer.PcRelative;
	private readonly HashSet<string> _longAlignmentLabels = new(StringComparer.Ordinal);
	private readonly HashSet<string> _longAlignmentPaddingLabels = new(StringComparer.Ordinal);
	private readonly HashSet<string> _returnAddressLabels = new(StringComparer.Ordinal);
	private readonly List<RelativeDataFixup> _relativeDataLongs = [];

	private readonly record struct RelativeDataFixup(
		string Position, string Target, string Base, bool Narrow, int Addend, int Shift = 0)
	{
		public bool FitsWord(long displacement) =>
			(displacement & ((1 << Shift) - 1)) == 0 &&
			(displacement >> Shift) is >= short.MinValue and <= short.MaxValue;
	}
	private readonly List<(string Label, IReadOnlyList<string> Targets)> _compactableSwitchTables = [];

	internal IReadOnlySet<int> AddressFixupOffsets
	{
		get
		{
			if (HasAnalysisScope)
			{
				var range = GetAnalysisRange();
				// Include operand lookahead at the end of a decoded scope.
				return new ScopedAddressFixupSnapshot(_addresses, range.Start, (long)range.End + 6);
			}

			// Every caller receives a fresh snapshot, including same-count edits.
			// Size it from the list rather than growing through a Select iterator.
			var offsets = new HashSet<int>(_addresses.Count);
			foreach (var address in _addresses) offsets.Add(address.Offset);
			return offsets;
		}
	}

	private sealed class ScopedAddressFixupSnapshot : IReadOnlySet<int>
	{
		private readonly int _start;
		private readonly long _end;
		private readonly HashSet<int> _scoped = new();
		private readonly Lazy<HashSet<int>> _all;

		internal ScopedAddressFixupSnapshot(List<AddressFixup> addresses, int start, long end)
		{
			_start = start;
			_end = end;
			// Own all offsets now: deferred global queries must survive direct
			// fixup replacements and byte edits, including same-count changes.
			var offsets = new int[addresses.Count];
			for (var index = 0; index < offsets.Length; index++)
			{
				var offset = offsets[index] = addresses[index].Offset;
				if (offset >= start && offset < end) _scoped.Add(offset);
			}
			_all = new(() => new HashSet<int>(offsets));
		}

		private HashSet<int> All => _all.Value;
		public int Count => All.Count;
		// The range selects the fast lookup; it never limits membership.
		public bool Contains(int value) => value >= _start && value < _end ? _scoped.Contains(value) : All.Contains(value);
		public bool IsProperSubsetOf(IEnumerable<int> other) => All.IsProperSubsetOf(other);
		public bool IsProperSupersetOf(IEnumerable<int> other) => All.IsProperSupersetOf(other);
		public bool IsSubsetOf(IEnumerable<int> other) => All.IsSubsetOf(other);
		public bool IsSupersetOf(IEnumerable<int> other) => All.IsSupersetOf(other);
		public bool Overlaps(IEnumerable<int> other) => All.Overlaps(other);
		public bool SetEquals(IEnumerable<int> other) => All.SetEquals(other);
		public IEnumerator<int> GetEnumerator() => All.GetEnumerator();
		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}

	internal void DeclareDeferredDataSymbol(string label, int byteLength)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLength);
		_buffer.DeferredDataSizes.Add(label, byteLength);
	}

	internal void SetInstructionEffects(
		int offset,
		M68kInstructionEffects effects) =>
		_buffer.InstructionEffectOverrides[offset] = effects;

	internal void EmitSwitchTableJump(int addressRegister, IReadOnlyList<string> targets)
	{
		SetInstructionEffects(Offset, new M68kInstructionEffects(
			0, 0, (ushort)(1 << addressRegister), 0,
			M68kConditionCodeSet.None, M68kConditionCodeSet.None,
			M68kMemorySet.None, M68kMemorySet.None, 0, false, false)
		{
			// Keep symbolic targets so instruction compaction and edge forwarding
			// can change the layout without invalidating the analysis successors.
			IndirectBranchTargets = targets.Distinct(StringComparer.Ordinal).ToArray()
		});
		EmitWord((ushort)(0x4ED0 | addressRegister)); // JMP (An)
	}

	internal void MarkCompactableSwitchTable(string label, IReadOnlyList<string> targets) =>
		_compactableSwitchTables.Add((label, targets));

	internal bool TryGetInstructionEffects(
		int offset,
		out M68kInstructionEffects effects)
	{
		var annotated = _buffer.InstructionEffectOverrides.TryGetValue(offset, out effects);
		if (annotated || !CompactApplicationStatics || !CompactApplicationAddresses || offset < 0 ||
			offset + 6 > _bytes.Count) return annotated;
		var opcode = _buffer.ReadWord(offset);
		if ((opcode & 0xFFF0) != 0x23C0) return annotated;
		var address = _addresses.FirstOrDefault(fixup => fixup.Offset == offset + 2);
		if (!TryGetStaticStoreScratch(address, opcode, out var scratch)) return annotated;
		effects = M68kInstructionDataflow.GetEffects(new M68kEmittedInstruction(
			offset, 6, opcode, 0, 0, true, M68kInstructionKind.Normal, null, false, false));
		// Reserve the eventual clobber before peepholes can extend a live range
		// through the store. Derive it from the current opcode and fixup: folds
		// may change the source, fuse arithmetic, or move the instruction.
		effects = effects with { DefinesAddress = (ushort)(effects.DefinesAddress | (1 << scratch)) };
		return true;
	}

	private static readonly OpcodeRenderRule[] SimpleInstructionRules =
	[
		new(0xFFFF, 0x4E71, static _ => "nop"),
		new(0xFFFF, 0x4E75, static _ => "rts"),
		new(0xFFFF, 0x4AFC, static _ => "illegal"),
		new(0xFFFF, 0x508F, static _ => "addq.l\t#8,a7"),
		new(0xFFFF, 0x588F, static _ => "addq.l\t#4,a7"),
		new(0xFFFF, 0x5381, static _ => "subq.l\t#1,d1"),
		new(0xFFF8, 0x4680, static opcode => "not.l\td" + (opcode & 7)),
		new(0xFFF8, 0x4A00, static opcode => "tst.b\td" + (opcode & 7)),
		new(0xFFF8, 0x4A40, static opcode => "tst.w\td" + (opcode & 7)),
		new(0xFFF8, 0x4A80, static opcode => "tst.l\td" + (opcode & 7)),
		new(0xFFF8, 0x4A88, static opcode => "tst.l\ta" + (opcode & 7)),
		new(0xFFFF, 0x42A7, static _ => "clr.l\t-(a7)"),
		new(0xFFF8, 0x4290, static opcode => "clr.l\t(a" + (opcode & 7) + ")"),
		new(0xFFF8, 0x4880, static opcode => "ext.w\td" + (opcode & 7)),
		new(0xFFF8, 0x48C0, static opcode => "ext.l\td" + (opcode & 7)),
		new(0xFFF8, 0x49C0, static opcode => "extb.l\td" + (opcode & 7)),
		new(0xFFF8, 0x4840, static opcode => "swap\td" + (opcode & 7)),
		new(0xFFF8, 0x4200, static opcode => "clr.b\td" + (opcode & 7)),
		new(0xFFF8, 0x4240, static opcode => "clr.w\td" + (opcode & 7)),
		new(0xFFF8, 0x4280, static opcode => "clr.l\td" + (opcode & 7)),
		new(0xFFF8, 0x40C0, static opcode => "move.w\tsr,d" + (opcode & 7)),
		new(0xFFF8, 0x46C0, static opcode => "move.w\td" + (opcode & 7) + ",sr"),
		new(0xFFF8, 0x4850, static opcode => "pea\t(a" + (opcode & 7) + ")"),
		new(0xFFF8, 0x4E90, static opcode => "jsr\t(a" + (opcode & 7) + ")"),
		new(0xFFF8, 0x4ED0, static opcode => "jmp\t(a" + (opcode & 7) + ")"),
		new(0xF100, 0x7000, static opcode =>
			"moveq\t#" + unchecked((sbyte)(opcode & 0xFF)) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x9100, static opcode =>
			"subx.b\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x9140, static opcode =>
			"subx.w\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x9180, static opcode =>
			"subx.l\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD100, static opcode =>
			"addx.b\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD140, static opcode =>
			"addx.w\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD180, static opcode =>
			"addx.l\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xB1C0, static opcode =>
			"cmpa.l\td" + (opcode & 7) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD1C0, static opcode =>
			"adda.l\td" + (opcode & 7) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD1D0, static opcode =>
			"adda.l\t(a" + (opcode & 7) + "),a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x91D0, static opcode =>
			"suba.l\t(a" + (opcode & 7) + "),a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD1D8, static opcode =>
			"adda.l\t(a" + (opcode & 7) + ")+,a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x91D8, static opcode =>
			"suba.l\t(a" + (opcode & 7) + ")+,a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x91C8, static opcode =>
			"suba.l\ta" + (opcode & 7) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0x91C0, static opcode =>
			"suba.l\td" + (opcode & 7) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD080, static opcode =>
			"add.l\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xD040, static opcode =>
			"add.w\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xB080, static opcode =>
			"cmp.l\td" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xB010, static opcode =>
			"cmp.b\t(a" + (opcode & 7) + "),d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xB090, static opcode =>
			"cmp.l\t(a" + (opcode & 7) + "),d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xB088, static opcode =>
			"cmp.l\ta" + (opcode & 7) + ",d" + ((opcode >> 9) & 7)),
		new(0xF1F8, 0xC140, static opcode =>
			"exg\td" + ((opcode >> 9) & 7) + ",d" + (opcode & 7)),
		new(0xF1F8, 0xC148, static opcode =>
			"exg\ta" + ((opcode >> 9) & 7) + ",a" + (opcode & 7)),
		new(0xF1F8, 0xC188, static opcode =>
			"exg\td" + ((opcode >> 9) & 7) + ",a" + (opcode & 7)),
		new(0xF0F8, 0x50C0, static opcode =>
			SetConditionMnemonic((M68kCondition)((opcode >> 8) & 0x0F)) + "\td" + (opcode & 7)),
		new(0xF0F8, 0x50D8, static opcode =>
			SetConditionMnemonic((M68kCondition)((opcode >> 8) & 0x0F)) + "\t(a" + (opcode & 7) + ")+"),
		new(0xFFF8, 0x4298, static opcode => "clr.l\t(a" + (opcode & 7) + ")+"),
		new(0xFFF8, 0x4400, static opcode => "neg.b\td" + (opcode & 7)),
		new(0xFFF8, 0x4440, static opcode => "neg.w\td" + (opcode & 7)),
		new(0xFFF8, 0x4480, static opcode => "neg.l\td" + (opcode & 7)),
		new(0xFFF8, 0x4640, static opcode => "not.w\td" + (opcode & 7)),
		new(0xFFF8, 0x4600, static opcode => "not.b\td" + (opcode & 7)),
		new(0xF1FF, 0x5097, static opcode => "addq.l\t#" + QuickCount(opcode) + ",(a7)"),
		new(0xF1FF, 0x5197, static opcode => "subq.l\t#" + QuickCount(opcode) + ",(a7)"),
		new(0xF1F8, 0x5000, static opcode => "addq.b\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5100, static opcode => "subq.b\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5080, static opcode => "addq.l\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5180, static opcode => "subq.l\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5040, static opcode => "addq.w\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5140, static opcode => "subq.w\t#" + QuickCount(opcode) + ",d" + (opcode & 7)),
		new(0xF1F8, 0x5048, static opcode => "addq.w\t#" + QuickCount(opcode) + ",a" + (opcode & 7)),
		new(0xF1F8, 0x5148, static opcode => "subq.w\t#" + QuickCount(opcode) + ",a" + (opcode & 7)),
		new(0xF1F8, 0x5088, static opcode => "addq.l\t#" + QuickCount(opcode) + ",a" + (opcode & 7)),
		new(0xF1F8, 0x5188, static opcode => "subq.l\t#" + QuickCount(opcode) + ",a" + (opcode & 7))
	];

	// The simple renderer rules already prove these opcodes occupy one word.
	// Reuse that definition without invoking their text-formatting delegates
	// on the instruction-analysis path.
	private static readonly bool[] SimpleInstructionOpcodes = CreateSimpleInstructionOpcodes();
	private static readonly string[] InstructionAnalysisFamilies =
	[
		"analysis.decode.0", "analysis.decode.1", "analysis.decode.2", "analysis.decode.3",
		"analysis.decode.4", "analysis.decode.5", "analysis.decode.6", "analysis.decode.7",
		"analysis.decode.8", "analysis.decode.9", "analysis.decode.A", "analysis.decode.B",
		"analysis.decode.C", "analysis.decode.D", "analysis.decode.E", "analysis.decode.F"
	];

	private static bool[] CreateSimpleInstructionOpcodes()
	{
		var opcodes = new bool[ushort.MaxValue + 1];
		for (var opcode = 0; opcode < opcodes.Length; opcode++)
			foreach (var rule in SimpleInstructionRules)
				if ((opcode & rule.Mask) == rule.Value)
				{
					opcodes[opcode] = true;
					break;
				}
		return opcodes;
	}

	private static readonly ImmediateRenderRule[] ImmediateInstructionRules =
	[
		new(0xFFFF, 0x007C, 2, static (_, value) =>
			"ori.w\t#$" + value.ToString("X4") + ",sr"),
		new(0xFFFF, 0x46FC, 2, static (_, value) =>
			"move.w\t#$" + value.ToString("X4") + ",sr"),
		new(0xFFF8, 0x0280, 4, static (opcode, value) =>
			"andi.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0240, 2, static (opcode, value) =>
			"andi.w\t#$" + value.ToString("X4") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0200, 2, static (opcode, value) =>
			"andi.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0080, 4, static (opcode, value) =>
			"ori.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0040, 2, static (opcode, value) =>
			"ori.w\t#$" + value.ToString("X4") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0000, 2, static (opcode, value) =>
			"ori.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0A80, 4, static (opcode, value) =>
			"eori.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0A40, 2, static (opcode, value) =>
			"eori.w\t#$" + value.ToString("X4") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0A00, 2, static (opcode, value) =>
			"eori.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0480, 4, static (opcode, value) =>
			"subi.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0440, 2, static (opcode, value) =>
			"subi.w\t#$" + value.ToString("X4") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0400, 2, static (opcode, value) =>
			"subi.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0600, 2, static (opcode, value) =>
			"addi.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0680, 4, static (opcode, value) =>
			"addi.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0640, 2, static (opcode, value) =>
			"addi.w\t#$" + value.ToString("X4") + ",d" + (opcode & 7)),
		new(0xF1FF, 0xD0FC, 2, static (opcode, value) =>
			"adda.w\t#" + value + ",a" + ((opcode >> 9) & 7)),
		new(0xF1FF, 0xD1FC, 4, static (opcode, value) =>
			"adda.l\t#" + value + ",a" + ((opcode >> 9) & 7)),
		new(0xF1FF, 0x90FC, 2, static (opcode, value) =>
			"suba.w\t#" + unchecked((short)(ushort)value) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1FF, 0x91FC, 4, static (opcode, value) =>
			"suba.l\t#$" + value.ToString("X8") + ",a" + ((opcode >> 9) & 7)),
		new(0xF1FF, 0xB0FC, 2, static (opcode, value) =>
			"cmpa.w\t#" + unchecked((short)(ushort)value) + ",a" + ((opcode >> 9) & 7)),
		new(0xF1FF, 0xB1FC, 4, static (opcode, value) =>
			"cmpa.l\t#$" + value.ToString("X8") + ",a" + ((opcode >> 9) & 7)),
		new(0xFFF8, 0x0C00, 2, static (opcode, value) =>
			"cmpi.b\t#$" + (value & 0xFF).ToString("X2") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0C80, 4, static (opcode, value) =>
			"cmpi.l\t#$" + value.ToString("X8") + ",d" + (opcode & 7)),
		new(0xFFF8, 0x0C40, 2, static (opcode, value) =>
			"cmpi.w\t#" + unchecked((short)(ushort)value) + ",d" + (opcode & 7))
	];

	public int Offset => _bytes.Count;

	public IReadOnlyCollection<string> ExternalTargets =>
		_addresses
			.Where(static fixup => fixup.External)
			.Select(static fixup => fixup.Target)
			.Distinct(StringComparer.Ordinal)
			.ToArray();

	public bool ReferencesTargetPrefix(string prefix) =>
		_branches.Any(fixup => fixup.Target.StartsWith(prefix, StringComparison.Ordinal)) ||
		_addresses.Any(fixup => fixup.Target.StartsWith(prefix, StringComparison.Ordinal)) ||
		_pcRelative.Any(fixup => fixup.Target.StartsWith(prefix, StringComparison.Ordinal)) ||
		_relativeDataLongs.Any(fixup => fixup.Target.StartsWith(prefix, StringComparison.Ordinal) || fixup.Base.StartsWith(prefix, StringComparison.Ordinal));

	public bool ReferencesTarget(string target) =>
		_branches.Any(fixup => StringComparer.Ordinal.Equals(fixup.Target, target)) ||
		_addresses.Any(fixup => StringComparer.Ordinal.Equals(fixup.Target, target)) ||
		_pcRelative.Any(fixup => StringComparer.Ordinal.Equals(fixup.Target, target)) ||
		_relativeDataLongs.Any(fixup => StringComparer.Ordinal.Equals(fixup.Target, target) || StringComparer.Ordinal.Equals(fixup.Base, target));

	internal bool HasPcRelativeRelaxationCandidate(string targetPrefix) =>
		_addresses.Any(address =>
			!address.External &&
			address.Target.StartsWith(targetPrefix, StringComparison.Ordinal) &&
			address.Offset >= 2 &&
			TryGetPcRelativeAddressingOpcode(
				_buffer.ReadWord(address.Offset - 2),
				out _));

	internal int CountPcRelativeReadCandidates(string target, int targetOffset)
	{
		int count = 0;
		bool checkLayout = PreferPcRelativeLoads && !CompactSameHunkAddresses;
		var alignments = checkLayout ? GetSortedAlignmentOffsets() : [];
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries = null;
		HashSet<int>? unpaired = null;
		foreach (var address in _addresses)
		{
			// Count longword reads, excluding LEA and address materialization.
			if (address.External || !address.CanRelaxToPcRelative || address.Addend != 0 ||
				!StringComparer.Ordinal.Equals(address.Target, target) || address.Offset < 2 ||
				_buffer.DataStartOffset is { } dataStart && address.Offset - 2 >= dataStart ||
				targetOffset - (long)address.Offset is < short.MinValue or > short.MaxValue ||
				(_buffer.ReadWord(address.Offset - 2) & 0xF1BF) != 0x2039) continue;

			if (checkLayout && !CanShortenHunkLoad(address.Offset - 2, ref entries)) continue;
			int region = GetAlignmentRegion(address.Offset - 2, alignments);
			if (region < alignments.Length)
			{
				// Reserve a word at every intervening header. Only count
				// pairs that pay for their share of an initialized slot
				// even if no padding is left at final layout.
				if (targetOffset - (long)address.Offset + 2L * (alignments.Length - region) > short.MaxValue)
					continue;
				unpaired ??= [];
				if (unpaired.Add(region)) continue;
				unpaired.Remove(region);
				count += 2;
			}
			else count++;
		}
		return count;
	}

	// After operand folding, a single absolute longword load has space
	// for the entire constant. Keep the existing instruction width and
	// eliminate one relocation and the four-byte initialized slot.
	internal bool TryInlineStaticLoad(string target, uint value)
	{
		int index = _addresses.FindIndex(a => a.Target == target);
		if (index < 0 || _addresses.FindIndex(index + 1, a => a.Target == target) >= 0 ||
			_pcRelative.Any(a => a.Target == target) ||
			_relativeDataLongs.Any(a => a.Target == target || a.Base == target)) return false;

		var address = _addresses[index];
		int offset = address.Offset - 2;
		if (address.External || address.Addend != 0 || offset < 0 ||
			(_buffer.ReadWord(offset) & 0xF1FF) != 0x2039 ||
			!GetExecutableInstructionStream().Any(i => i.Offset == offset && i.IsDecoded && i.Length == 6))
			return false;

		_buffer.WriteWord(offset, (_buffer.ReadWord(offset) & 0x0E00) | 0x203C); // MOVE.L #value,Dn
		_buffer.WriteWord(offset + 2, (ushort)(value >> 16));
		_buffer.WriteWord(offset + 4, (ushort)value);
		_addresses.RemoveAt(index);
		return true;
	}

	internal int EstimateStaticAddressSavings(string target, int targetOffset)
	{
		var saved = 0;
		foreach (var address in _addresses)
		{
			if (address.External || !address.CanRelaxToPcRelative || address.Addend != 0 ||
				!StringComparer.Ordinal.Equals(address.Target, target) || address.Offset < 2 ||
				_buffer.DataStartOffset is { } dataStart && address.Offset - 2 >= dataStart ||
				targetOffset - (long)address.Offset is < short.MinValue or > short.MaxValue)
				continue;
			var opcode = _buffer.ReadWord(address.Offset - 2);
			if (TryGetStaticStoreScratch(address, opcode, out _)) saved += 4;
			else if (TryGetPcRelativeAddressingOpcode(opcode, out _)) saved += 6;
		}
		return saved;
	}

	internal void ValidateStaticAddressInstructionBoundaries()
	{
		if (!CompactApplicationStatics && !PreferPcRelativeLoads) return;
		var starts = GetExecutableInstructionStream().Where(instruction => instruction.IsDecoded)
			.Select(instruction => instruction.Offset).ToHashSet();
		for (var index = 0; index < _addresses.Count; index++)
		{
			var address = _addresses[index];
			// An immediate word can resemble a supported opcode. Only the first
			// operand of an actual instruction can use these relaxation rules.
			if (address.CanRelaxToPcRelative && !starts.Contains(address.Offset - 2))
				_addresses[index] = address with { CanRelaxToPcRelative = false };
		}
	}

	public void Mark(string label) => MarkAt(label, Offset);

	internal void MarkAlias(string label, string target) => MarkAt(label, _labels[target]);

	internal void MarkFinalReturn(string label)
	{
		if (Offset < 2 || _buffer.ReadWord(Offset - 2) != 0x4E75)
			throw new InvalidOperationException("The preceding routine must end in RTS.");
		MarkAt(label, Offset - 2);
	}

	private void MarkAt(string label, int offset)
	{
		if (!_labels.TryAdd(label, offset))
		{
			throw new InvalidOperationException($"Duplicate assembler label '{label}'.");
		}
	}

	public void AlignWord()
	{
		if ((Offset & 1) != 0)
		{
			EmitByte(0);
		}
	}

	public void RequestLongAlignment(string label) =>
		_longAlignmentLabels.Add(label);

	// Rotation and folding can leave the old comparison block in setup
	// with no incoming backedge. Preserve surviving loop headers and
	// keep independently requested alignments outside the private span.
	internal void RetireLoopAlignments(int start, int end, string? outer = null, string? inner = null)
	{
		_longAlignmentLabels.RemoveWhere(name => name != outer && name != inner &&
			name.StartsWith("method:", StringComparison.Ordinal) && name.Contains(":BB", StringComparison.Ordinal) &&
			_labels.TryGetValue(name, out int offset) && offset > start && offset < end);
	}

	internal void MoveLoopAlignment(string oldHead, string newHead)
	{
		if (_longAlignmentLabels.Remove(oldHead))
			_longAlignmentLabels.Add(newHead);
	}

	// A rewrite can move an aligned block label without its preceding NOP.
	// Keep the alignment request, but the new predecessor is not padding.
	internal void ForgetMovedPadding(int start, int end)
	{
		if (_longAlignmentPaddingLabels.Count == 0) return;
		_longAlignmentPaddingLabels.RemoveWhere(label =>
			_labels.TryGetValue(label, out int offset) && offset >= start && offset < end);
	}

	public void MarkReturnAddress(string label)
	{
		// Alignment padding belongs to the following block. Stack walkers match
		// the address pushed by the preceding call, before that padding.
		Mark(label);
		_returnAddressLabels.Add(label);
	}

	internal bool EnableRepeatedCallResultTestOptimization { get; set; }
	internal M68kCodeSizeOptions? GeneratedCodeSizeOptions { get; set; }
	internal bool GeneratedTransportRegistersOnly { get; set; }
	internal IReadOnlyList<(string StartLabel, string EndLabel)> GeneratedCodeSizeRanges { get; set; } = [];
	internal IReadOnlyList<(string StartLabel, string EndLabel)> GeneratedPrivateHelperRanges { get; set; } = [];
	internal IReadOnlyList<(string StartLabel, string EndLabel)> AggressiveLeafHelperRanges { get; set; } = [];
	internal IReadOnlyList<(string StartLabel, string EndLabel)> AggressiveLeafCallerRanges { get; set; } = [];
	internal Dictionary<string, (int Rewrites, int Bytes)> GeneratedCodeSizeStatistics { get; } = new(StringComparer.Ordinal);
	internal void RecordCodeSizeRewrite(string pass, int bytes)
	{
		GeneratedCodeSizeStatistics.TryGetValue(pass, out var previous);
		GeneratedCodeSizeStatistics[pass] = (previous.Rewrites + 1, previous.Bytes + bytes);
	}

	internal bool EnableMethodLocalTerminalReuse { get; set; }
	internal bool MethodLocalTerminalReuseOnly { get; set; }
	internal bool HasReturnAddressInRange(int start, int end) =>
		_returnAddressLabels.Any(label => _labels.TryGetValue(label, out var offset) && offset >= start && offset < end);

	internal bool EnableMethodLocalTerminalSuffixReuse { get; set; }

	internal bool EnableRegionalTerminalReuse { get; set; }
	internal bool ReuseRomImmediates { get; set; }
	internal M68kRomBranchIslands RomBranchIslands { get; } = new();

	internal IReadOnlyList<(string StartLabel, string EndLabel)> MethodLocalTerminalRanges { get; set; } = [];

	internal bool EnableIdenticalMethodThunks { get; set; }

	internal IReadOnlyList<(string StartLabel, string EndLabel)> IdenticalMethodRanges { get; set; } = [];

	internal bool HasAlignmentPaddingAt(int offset) =>
		_longAlignmentPaddingLabels.Any(label => _labels.TryGetValue(label, out int aligned) &&
			aligned == offset && offset >= 2 && _buffer.ReadWord(offset - 2) == 0x4E71);

	internal bool HasRequestedAlignmentInRange(int start, int end) =>
		_longAlignmentLabels.Any(label => _labels.TryGetValue(label, out var offset) &&
			offset >= start && offset < end);

	public void ApplyRequestedAlignments()
	{
		foreach (var requestedLabel in _longAlignmentLabels
			.OrderBy(label => _labels[label])
			.ToArray())
		{
			var offset = _labels[requestedLabel];
			if ((offset & 3) == 0)
			{
				continue;
			}
			// A later relaxation can make an existing alignment NOP redundant.
			// Remove that word instead of accumulating padding on every pass.
			var paddingOwner = _longAlignmentPaddingLabels.FirstOrDefault(
				label => _labels[label] == offset);
			if (paddingOwner is not null)
			{
				_longAlignmentPaddingLabels.Remove(paddingOwner);
				if (_buffer.ReadWord(offset - 2) == 0x4E71)
				{
					_buffer.RemoveBytes(offset - 2, 2);
					continue;
				}
			}
			_buffer.InsertBytes(offset, 2);
			_buffer.WriteWord(offset, 0x4E71); // NOP before aligned label
			foreach (var label in _labels.Keys
				.Where(label => _labels[label] == offset && !_returnAddressLabels.Contains(label))
				.ToArray())
			{
				_labels[label] += 2;
			}
			_longAlignmentPaddingLabels.Add(requestedLabel);
		}
	}

	public void EmitByte(byte value) => _bytes.Add(value);

	public void EmitWord(ushort value)
	{
		_bytes.Add((byte)(value >> 8));
		_bytes.Add((byte)value);
	}

	public void EmitLong(uint value)
	{
		_bytes.Add((byte)(value >> 24));
		_bytes.Add((byte)(value >> 16));
		_bytes.Add((byte)(value >> 8));
		_bytes.Add((byte)value);
	}

	public void EmitMovecControlToData(int dataRegister, int controlRegister)
	{
		ValidateDataRegister(dataRegister);
		if ((uint)controlRegister > 0xFFF)
		{
			throw new ArgumentOutOfRangeException(nameof(controlRegister));
		}

		// MOVEC Rc,Dn. Keep this as a compiler-owned encoding because the
		// instruction is deliberately unavailable on a 68000 target.
		EmitWord(0x4E7A);
		EmitWord((ushort)((dataRegister << 12) | controlRegister));
	}

	public void EmitMovecDataToControl(int dataRegister, int controlRegister)
	{
		ValidateDataRegister(dataRegister);
		EmitMovecRegisterToControl(dataRegister, controlRegister);
	}

	public void EmitMovecRegisterToControl(int register, int controlRegister)
	{
		if ((uint)register > 15)
		{
			throw new ArgumentOutOfRangeException(nameof(register));
		}
		if ((uint)controlRegister > 0xFFF)
		{
			throw new ArgumentOutOfRangeException(nameof(controlRegister));
		}

		// MOVEC Rn,Rc. Bit 15 of the extension word selects an address register.
		EmitWord(0x4E7B);
		EmitWord((ushort)((register << 12) | controlRegister));
	}

	public void EmitMove16PostIncrement(int sourceAddressRegister, int destinationAddressRegister)
	{
		ValidateAddressRegister(sourceAddressRegister);
		ValidateAddressRegister(destinationAddressRegister);

		// MOVE16 (An)+,(Am)+. Keep the extension word attached to the
		// compiler-owned instruction so peephole passes cannot reinterpret it
		// as a standalone MOVE.L.
		EmitWord((ushort)(0xF620 | sourceAddressRegister));
		EmitWord((ushort)(destinationAddressRegister << 12));
	}

	public void EmitFpuDataRegisterToRegister(
		int dataRegister,
		int destinationFpuRegister,
		M68kFpuFormat format)
	{
		ValidateDataRegister(dataRegister);
		ValidateFpuRegister(destinationFpuRegister);
		EmitWord((ushort)(0xF200 | dataRegister));
		EmitWord((ushort)(0x4000 | ((int)format << 10) |
			(destinationFpuRegister << 7)));
	}

	public void EmitFpuRegisterToDataRegister(
		int sourceFpuRegister,
		int dataRegister,
		M68kFpuFormat format)
	{
		ValidateFpuRegister(sourceFpuRegister);
		ValidateDataRegister(dataRegister);
		EmitWord((ushort)(0xF200 | dataRegister));
		EmitWord((ushort)(0x6000 | ((int)format << 10) |
			(sourceFpuRegister << 7)));
	}

	public void EmitFpuStackToRegister(
		int destinationFpuRegister,
		M68kFpuFormat format)
	{
		ValidateFpuRegister(destinationFpuRegister);
		EmitWord(0xF217); // (A7)
		EmitWord((ushort)(0x4000 | ((int)format << 10) |
			(destinationFpuRegister << 7)));
	}

	public void EmitFpuStackDisplacementToRegister(
		int destinationFpuRegister,
		M68kFpuFormat format,
		short displacement)
	{
		ValidateFpuRegister(destinationFpuRegister);
		EmitWord(0xF22F); // d16(A7)
		EmitWord((ushort)(0x4000 | ((int)format << 10) |
			(destinationFpuRegister << 7)));
		EmitWord(unchecked((ushort)displacement));
	}

	public void EmitFpuRegisterToStack(
		int sourceFpuRegister,
		M68kFpuFormat format)
	{
		ValidateFpuRegister(sourceFpuRegister);
		EmitWord(0xF217); // (A7)
		EmitWord((ushort)(0x6000 | ((int)format << 10) |
			(sourceFpuRegister << 7)));
	}

	public void EmitFpuRegisterToStackDisplacement(
		int sourceFpuRegister,
		M68kFpuFormat format,
		short displacement)
	{
		ValidateFpuRegister(sourceFpuRegister);
		EmitWord(0xF22F); // d16(A7)
		EmitWord((ushort)(0x6000 | ((int)format << 10) |
			(sourceFpuRegister << 7)));
		EmitWord(unchecked((ushort)displacement));
	}

	public void EmitFpuRegisterOperation(
		int sourceFpuRegister,
		int destinationFpuRegister,
		M68kFpuOperation operation)
	{
		ValidateFpuRegister(sourceFpuRegister);
		ValidateFpuRegister(destinationFpuRegister);
		EmitWord(0xF200);
		EmitWord((ushort)((sourceFpuRegister << 10) |
			(destinationFpuRegister << 7) | (int)operation));
	}

	public void EmitFpuUnaryOperation(
		int destinationFpuRegister,
		M68kFpuOperation operation) =>
		EmitFpuRegisterOperation(destinationFpuRegister, destinationFpuRegister, operation);

	public void EmitBranch(M68kCondition condition, string target, bool preferFastFallthrough = false)
	{
		var opcodeOffset = Offset;
		EmitWord((ushort)(0x6000 | ((int)condition << 8)));
		EmitWord(0);
		_branches.Add(new BranchFixup(opcodeOffset, target, PreferFastFallthrough: preferFastFallthrough));
	}

	public void EmitDbra(int dataRegister, string target) =>
		EmitDbcc(M68kCondition.False, dataRegister, target);

	internal void EmitDbcc(M68kCondition condition, int dataRegister, string target)
	{
		ValidateDataRegister(dataRegister);
		var opcodeOffset = Offset;
		EmitWord((ushort)(0x50C8 | ((int)condition << 8) | dataRegister));
		EmitWord(0);
		_branches.Add(new BranchFixup(opcodeOffset, target));
	}

	public void EmitBsr(string target)
	{
		var opcodeOffset = Offset;
		EmitWord(0x6100);
		EmitWord(0);
		_branches.Add(new BranchFixup(opcodeOffset, target));
	}

	public void EmitCall(string target)
	{
		if (!target.StartsWith("method:", StringComparison.Ordinal))
		{
			throw new ArgumentException(
				"Relaxable long-range calls require a compiler-owned method label.",
				nameof(target));
		}
		EmitJsr(target, external: false);
	}

	public void EmitJsr(string target, bool external)
	{
		EmitWord(0x4EB9);
		EmitAddress(target, external);
	}

	private readonly List<(int Branch, int Address, string? Alternate)> _localFaults = new();

	// Start with an absolute fallback. Once the method has been laid
	// out we can fold Bcc ok / JMP catch / ok into a single short guard.
	// The optional alternate entry belongs only to earlier overflow
	// checks on the same instruction.
	internal void EmitLocalFault(string target, string? alternate)
	{
		if (_branches.Count != 0 && _branches[^1].OpcodeOffset == Offset - 4 &&
			!_buffer.HasLabelAt(Offset))
			_localFaults.Add((_branches.Count - 1, _addresses.Count, alternate));
		if (alternate != null) Mark(alternate);
		EmitJmp(target, external: false);
	}

	internal bool HasRelativeDataOrFunctionTables => _relativeDataLongs.Count != 0 || _hunkFunctionTables.Count != 0;

	// The generator has proved that the only possible entry to each
	// isolated catch was via the omitted exception runtime. Check final
	// label references too, including aliases and fixed addends. Keep
	// the IL labels at the end of the shortened method.
	internal void RemoveUnusedCatchReturns(IReadOnlyList<(string Start, string End, bool AfterReturn)> candidates)
	{
		if (candidates.Count == 0 || HasRelativeDataOrFunctionTables) return;
		var entries = new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(_buffer);
		var targets = _branches.Select(b => b.Target).Concat(_pcRelative.Select(p => p.Target))
			.Where(_labels.ContainsKey).Select(name => _labels[name]).ToHashSet();
		var cuts = new List<(int Offset, int Count)>();
		foreach (var (label, anchor, afterReturn) in candidates)
		{
			if (!_labels.TryGetValue(label, out int start) ||
				!_buffer.AnalysisAnchors.TryGetValue(anchor, out int end) ||
				start < 2 || end <= start ||
				HasReturnAddressInRange(start, end) || HasRequestedAlignmentInRange(start, end) ||
				entries.BlocksReplacement(start - 1, end) ||
				targets.Any(at => at >= start && at < end)) continue;
			int ret = start - 2;
			if (afterReturn)
			{
				if (_buffer.ReadWord(ret) != 0x4E75) continue;
			}
			else
			{
				// The preceding block can branch to a shared epilogue.
				// Track its return site if that branch is later inlined.
				int jump = _branches.FindIndex(b => b.OpcodeOffset == start - 4);
				if (start < 4 || _buffer.ReadWord(start - 4) != 0x6000 ||
					jump < 0 || !_labels.TryGetValue(_branches[jump].Target, out ret)) continue;
			}
			// For a shared epilogue, only fold an adjacent pair of
			// returns. Leave the layout of other branches unchanged.
			if (ret >= 0 && ret == start - (afterReturn ? 2 : 6) && _buffer.ReadWord(ret) == 0x4E75 &&
				!HasRequestedAlignmentInRange(ret, ret + 2))
				foreach (string site in _returnAddressLabels)
					if (_labels.TryGetValue(site, out int offset) && offset == ret &&
						site.StartsWith("generated:unwind_site:", StringComparison.Ordinal))
						_omittedCatchReturns.Add(site);
			_labels.MoveOffsets(start, end, start);
			cuts.Add((start, end - start));
		}
		_buffer.RemoveByteRanges(cuts);
	}

	// Use the return-address marker as surrounding instructions shrink.
	// Only a proven tail call can make this return redundant.
	private readonly HashSet<string> _omittedCatchReturns = new(StringComparer.Ordinal);

	internal bool IsOmittedCatchReturn(int at) =>
		_omittedCatchReturns.Any(name => _labels.TryGetValue(name, out int offset) && offset == at);

	internal void CompactLocalFaults()
	{
		// Work backwards so deleting a JMP preserves all earlier indices.
		for (int i = _localFaults.Count - 1; i >= 0; i--)
		{
			var (branchIndex, addressIndex, alternate) = _localFaults[i];
			var branch = _branches[branchIndex];
			var transfer = _addresses[addressIndex];
			int start = branch.OpcodeOffset;
			var op = _buffer.ReadWord(start);
			if (op is < 0x6200 or > 0x6F00 || (op & 255) != 0 ||
				transfer.Offset != start + 6 ||
				!_labels.TryGetValue(branch.Target, out int success) || success != start + 10 ||
				!_labels.TryGetValue(transfer.Target, out int handler) ||
				handler <= success || handler - success > 122) continue;

			_buffer.WriteWord(start, op ^ 0x0100);
			_branches[branchIndex] = branch with { Target = transfer.Target };
			if (alternate != null) _labels[alternate] = handler;
			_buffer.RemoveBytes(start + 4, 6);
		}
		_localFaults.Clear();
	}

	public void EmitJmp(string target, bool external, bool nativeTailRestore = false)
	{
		EmitWord(0x4EF9);
		EmitAddress(target, external);
		if (nativeTailRestore) _addresses[^1] = _addresses[^1] with { NativeTailRestore = true };
	}

	public void EmitAddress(string target, bool external = false, int addend = 0,
		M68kRegister? storeAddressScratchRegister = null)
	{
		var addressOffset = Offset;
		EmitLong(0);
		_addresses.Add(new AddressFixup(addressOffset, target, external, addend,
			StoreAddressScratchRegister: storeAddressScratchRegister));
		if (storeAddressScratchRegister is { } scratch)
		{
			var opcode = _buffer.ReadWord(addressOffset - 2);
			if (scratch is < M68kRegister.A0 or > M68kRegister.A6 ||
				(opcode & 0xFFF0) != 0x23C0 || (opcode & 15) == (int)scratch)
				throw new InvalidOperationException("Static store requires a distinct available address scratch register.");
		}
	}

	private readonly Dictionary<string, M68kRegister> _nativeEntrySaves = new(StringComparer.Ordinal);

	internal void RecordNativeEntrySave(string entry, int offset, M68kRegister register)
	{
		if (_labels[entry] == offset && register is >= M68kRegister.D2 and <= M68kRegister.D7)
			_nativeEntrySaves.Add(entry, register);
	}

	internal void FoldNativeTailRestores()
	{
		if (_nativeEntrySaves.Count == 0) return;
		// Both the caller's restore and the callee's unconditional save were
		// emitted from allocated frame metadata. Preserve the original slot and
		// enter immediately after the push. Ordinary calls still use the entry.
		for (int index = _addresses.Count - 1; index >= 0; index--) {
			var jump = _addresses[index];
			if (!jump.NativeTailRestore || !_nativeEntrySaves.TryGetValue(jump.Target, out var register)) continue;
			int restore = jump.Offset - 4;
			int entry = _labels[jump.Target];
			if (_buffer.ReadWord(restore) != (0x201F | ((int)register << 9)) ||
				_buffer.ReadWord(entry) != (0x2F00 | (int)register)) continue;
			// A full MOVE.L from a different Dn kills both the old register
			// value and the N/Z/V/C flags set by the omitted stack moves.
			var first = _buffer.ReadWord(entry + 2);
			if ((first & 0xFFF8) != (0x2000 | ((int)register << 9)) || (first & 7) == (int)register) continue;
			var saved = jump.Target + ":after-native-save";
			_labels.TryAdd(saved, entry + 2);
			_addresses[index] = jump with { Target = saved };
			_buffer.RemoveBytes(restore, 2);
			// A conditional edge to the folded epilogue can take the same tail
			// transfer directly. Only redirect a nearby word branch before
			// relaxation; other entries can still use the original jump.
			for (int i = 0; i < _branches.Count; i++) {
				var branch = _branches[i];
				var opcode = _buffer.ReadWord(branch.OpcodeOffset);
				if (opcode is < 0x6200 or > 0x6FFF || !IsWordBranchOpcode(opcode) ||
					!_labels.TryGetValue(branch.Target, out var target) || target != restore ||
					Math.Abs(_labels[saved] - branch.OpcodeOffset) > 126) continue;
				_branches[i] = branch with { Target = saved };
			}
		}
	}

	public void EmitPcRelativeWord(string target)
	{
		var displacementOffset = Offset;
		EmitWord(0);
		_pcRelative.Add(new PcRelativeFixup(displacementOffset, target));
	}

	// Data-only, same CODE hunk offsets. Label anchors follow every subsequent
	// layout change; no absolute pointer or loader relocation is emitted.
	internal void EmitRelativeDataLong(string target, string baseLabel) => EmitRelativeData(target, baseLabel, narrow: false);

	internal void EmitRelativeDataWord(string target, string baseLabel) => EmitRelativeData(target, baseLabel, narrow: true);

	private void EmitRelativeData(string target, string baseLabel, bool narrow)
	{
		if (_buffer.DataStartOffset is null) throw new InvalidOperationException("Relative data requires the data section.");
		var position = $"relative-data:{_relativeDataLongs.Count}";
		Mark(position);
		_relativeDataLongs.Add(new(position, target, baseLabel, narrow, 0));
		if (narrow) EmitWord(0); else EmitLong(0);
	}

	internal void MarkDataStart() => _buffer.MarkDataStart();

	internal void MarkWritableDataStart() => _buffer.MarkWritableDataStart();

	internal void MarkBssStart() => _buffer.MarkBssStart();

	internal void MarkAnalysisAnchor(string name)
	{
		if (!_buffer.AnalysisAnchors.TryAdd(name, Offset))
		{
			throw new InvalidOperationException($"Duplicate analysis anchor '{name}'.");
		}
	}

	internal IReadOnlyDictionary<string, int> Labels => _buffer.Labels;

	internal IReadOnlyDictionary<string, int> AnalysisAnchors =>
		_buffer.AnalysisAnchors;

	private readonly List<(string Anchor, M68kRegister Register, short Displacement)> _nativeCallSites = [];

	internal void MarkNativeCallSite(M68kRegister register, short displacement)
	{
		string anchor = $"native-call:{_nativeCallSites.Count}";
		MarkAnalysisAnchor(anchor);
		_nativeCallSites.Add((anchor, register, displacement));
	}

	internal IReadOnlyList<M68kNativeCallSite> GetNativeCallSites(LinkedCode linked)
	{
		if (_nativeCallSites.Count == 0) return Array.Empty<M68kNativeCallSite>();
		var result = new List<M68kNativeCallSite>(_nativeCallSites.Count);
		foreach (var site in _nativeCallSites)
		{
			int offset = linked.AnalysisAnchors[site.Anchor];
			int index = (int)site.Register - (int)M68kRegister.A0;
			int opcode = offset + 4 <= linked.Bytes.Length
				? BinaryPrimitives.ReadUInt16BigEndian(linked.Bytes.AsSpan(offset)) : -1;
			if (opcode != (0x4EA8 | index) && opcode != (0x4EE8 | index) ||
				BinaryPrimitives.ReadInt16BigEndian(linked.Bytes.AsSpan(offset + 2)) != site.Displacement)
				throw new InvalidOperationException("Native call-site anchor no longer describes its emitted call.");
			result.Add(new(offset, site.Register, site.Displacement, (opcode & 0x40) != 0));
		}
		return result;
	}

	private string? _analysisStartLabel;
	private string? _analysisEndLabel;
	private IReadOnlyList<string>? _analysisLabelNames;
	private bool _cacheInstructionStream;
	private IReadOnlyList<M68kEmittedInstruction>? _cachedInstructionStream;
	private Dictionary<(int Start, int End), IReadOnlyList<M68kEmittedInstruction>>?
		_roundInstructionStreams;
	private Dictionary<int, AddressFixup>? _instructionAddressIndex;
	private Dictionary<int, BranchFixup>? _instructionBranchIndex;
	private Dictionary<int, PcRelativeFixup>? _instructionPcRelativeIndex;
	internal long InstructionAnalysisBytes { get; private set; }
	internal int InstructionAnalysisRounds { get; private set; }
	internal M68kPeepholeOptimizationStatistics PeepholeOptimizationStatistics
		{ get; set; } = M68kPeepholeOptimizationStatistics.Empty;

	internal void SetAnalysisScope(
		string? startLabel,
		string endLabel,
		IReadOnlyList<string> labelNames)
	{
		_analysisStartLabel = startLabel;
		_analysisEndLabel = endLabel;
		_analysisLabelNames = labelNames;
	}

	internal void ClearAnalysisScope()
	{
		_analysisStartLabel = null;
		_analysisEndLabel = null;
		_analysisLabelNames = null;
	}

	internal bool HasAnalysisScope => _analysisEndLabel is not null;

	internal IReadOnlyList<string>? AnalysisLabelNames => _analysisLabelNames;

	internal void AddGeneratedBranchLabel(string name, int offset)
	{
		_labels.Add(name, offset);
		if (_analysisLabelNames is not null)
			_analysisLabelNames = [.. _analysisLabelNames, name];
	}

	internal (int Start, int End) GetAnalysisRange()
	{
		var start = _analysisStartLabel is { } startLabel &&
			_labels.TryGetValue(startLabel, out var startOffset)
			? startOffset : 0;
		var end = _analysisEndLabel is { } endLabel &&
			_labels.TryGetValue(endLabel, out var endOffset)
			? endOffset : _bytes.Count;
		// Optimization rounds may run without a method scope, especially in
		// bounded mode. Bytes in the data section can decode as valid opcodes,
		// but must never become rewrite candidates. Outside an analysis round,
		// retain the full stream for rendering and explicit image inspection.
		if (_cacheInstructionStream && _buffer.DataStartOffset is { } dataStart)
		{
			end = Math.Min(end, dataStart);
		}
		return (start, end);
	}

	internal void BeginInstructionAnalysisRound() =>
		BeginInstructionAnalysisRoundWithInitialInstructions(null);

	internal void BeginInstructionAnalysisRoundWithInitialInstructions(
		IReadOnlyList<M68kEmittedInstruction>? initialInstructions)
	{
		_cacheInstructionStream = true;
		_cachedInstructionStream = initialInstructions;
		_roundInstructionStreams = null;
		if (initialInstructions is not null)
		{
			// Only the adjacent condition-code/peephole handoff supplies this
			// unchanged scoped stream. Callee and executable bounds keep their
			// own cache entries, and End still accounts for this round's bytes.
			var range = GetAnalysisRange();
			_roundInstructionStreams = new() { [range] = initialInstructions };
		}
	}

	internal void EndInstructionAnalysisRound()
	{
		if (_cachedInstructionStream is { } cachedInstructionStream)
		{
			InstructionAnalysisBytes += cachedInstructionStream.Sum(
				static instruction => instruction.Length);
			InstructionAnalysisRounds++;
		}
		_cacheInstructionStream = false;
		_cachedInstructionStream = null;
		_roundInstructionStreams = null;
	}

	internal void ResetInstructionAnalysisStatistics()
	{
		InstructionAnalysisBytes = 0;
		InstructionAnalysisRounds = 0;
	}

	public void OptimizeForM68000() => OptimizeForCpu(M68kCpuTarget.M68000);

	private bool _optimizeAlignedLoops;

	public void OptimizeForCpu(
		M68kCpuTarget cpu,
		M68kClrPolicy clrPolicy = M68kClrPolicy.Auto,
		IReadOnlyList<M68kLoopLayout>? sizeFirstLoops = null,
		M68kPeepholeOptimizationMode peepholeOptimization =
			M68kPeepholeOptimizationMode.FixedPoint)
	{
		_optimizeAlignedLoops = cpu == M68kCpuTarget.M68020 && VolatileMethodLabels.Count == 0 &&
			peepholeOptimization != M68kPeepholeOptimizationMode.Disabled;
		new M68kOptimizerPipeline(
			this,
			_buffer,
			cpu,
			clrPolicy,
			sizeFirstLoops,
			peepholeOptimization).Run();
	}

	internal void RelaxBranches()
	{
		// Each shortening shifts every later label and fixup, so keep iterating
		// until no branch or local jump can enable another relaxation.
		while (TryRelaxShortBranches() || TryRelaxLocalAbsoluteControlTransfer())
		{
		}
	}

	internal void RelaxFinalLayout(bool accountForRelocations = false)
	{
		RomBranchIslands.Apply(this, _buffer, accountForRelocations);
		ValidateStaticAddressInstructionBoundaries();
		// Every shortening can move a later hot-loop header off its requested
		// boundary. Re-apply padding after each individual relaxation so branch
		// range decisions always see the aligned layout rather than a transiently
		// smaller one.
		ApplyRequestedAlignments();
		ThreadConditionalTailBranches();
		if (!accountForRelocations) BypassIndirectTails(final: false);
		var wordBranches = new WordBranchWorklist(this);
		var absoluteTransfers = new AbsoluteTransferWorklist(this);
		while (true)
		{
			if (TryRelaxShortBranches(wordBranches) ||
				TryRelaxLocalAbsoluteControlTransfer(wordBranches, absoluteTransfers) ||
				TryRemoveBranchToNextInstruction(wordBranches) ||
				TryRelaxStaticStore(absoluteTransfers) ||
				TryRelaxLocalAbsoluteLoad(absoluteTransfers) ||
				TryFuseShortTailGuard(wordBranches))
			{
				ApplyRequestedAlignments();
				continue;
			}
			if (!accountForRelocations) BypassIndirectTails(final: true);
			return;
		}
	}

	// Tail sharing may leave a branch to another branch or a linker
	// island. Follow those fixups directly when the final label fits, even
	// at the shorter width a local edge is about to acquire. An island
	// that was necessary during placement may be redundant after shrinking.
	private void BypassIndirectTails(bool final)
	{
		if (GeneratedCodeSizeOptions is not { ShareInstructionTails: true, SizeFirstCosts: true,
				OptimizeRomRegisterTransfers: true, PreservePollingPhase: false } ||
			HasRelativeDataOrFunctionTables || _longAlignmentLabels.Count != 0) return;
		var tails = new Dictionary<int, string>();
		foreach (var fixup in _addresses)
			if (!fixup.External && !fixup.NativeTailRestore && fixup.Addend == 0 &&
				fixup.CanRelaxToPcRelative && fixup.StoreAddressScratchRegister == null &&
				fixup.Offset >= 2 && _buffer.ReadWord(fixup.Offset - 2) == 0x4EF9)
				tails[fixup.Offset - 2] = fixup.Target;
		foreach (var branch in _branches)
			if ((_buffer.ReadWord(branch.OpcodeOffset) & 0xFF00) == 0x6000)
				tails[branch.OpcodeOffset] = branch.Target;
		if (tails.Count == 0) return;

		var seen = new HashSet<int>();
		for (int i = 0; i < _branches.Count; i++)
		{
			var branch = _branches[i];
			var op = _buffer.ReadWord(branch.OpcodeOffset);
			if (!(IsWordBranchOpcode(op) || IsShortBranchOpcode(op)) ||
				!_labels.TryGetValue(branch.Target, out int stub) || !tails.ContainsKey(stub) ||
				_buffer.InstructionEffectOverrides.ContainsKey(branch.OpcodeOffset)) continue;
			int pc = branch.OpcodeOffset + 2;
			bool shortForm = IsShortBranchOpcode(op) ||
				!final && branch.CanRelaxToShort && Math.Abs(stub - pc) <= 144;
			seen.Clear();
			seen.Add(branch.OpcodeOffset);
			string? direct = null;
			while (seen.Add(stub) && !_buffer.InstructionEffectOverrides.ContainsKey(stub) &&
				tails.TryGetValue(stub, out string? target) && _labels.TryGetValue(target, out int offset))
			{
				if (seen.Contains(offset)) break;
				int distance = offset - pc;
				if (distance is >= short.MinValue and <= short.MaxValue &&
					(!shortForm || distance is >= sbyte.MinValue and <= sbyte.MaxValue and not 0))
					direct = target;
				stub = offset;
			}
			if (direct != null) _branches[i] = branch with { Target = direct };
		}
	}

	// Branch directly to a local tail callee when a conditional edge lands
	// on a bare jump. Other callers and fallthrough still enter the original stub.
	private void ThreadConditionalTailBranches()
	{
		var tails = new Dictionary<int, string>();
		foreach (var fixup in _addresses)
			if (!fixup.External && fixup.Addend == 0 && fixup.CanRelaxToPcRelative &&
				fixup.Offset >= 2 && _buffer.ReadWord(fixup.Offset - 2) == 0x4EF9 &&
				fixup.Target.StartsWith("method:", StringComparison.Ordinal))
				tails[fixup.Offset - 2] = fixup.Target;
		foreach (var jump in _branches)
			if ((_buffer.ReadWord(jump.OpcodeOffset) & 0xFF00) == 0x6000 &&
				jump.Target.StartsWith("method:", StringComparison.Ordinal) &&
				!jump.Target.Contains(":BB", StringComparison.Ordinal) &&
				!jump.Target.Contains(":IL_", StringComparison.Ordinal))
				tails[jump.OpcodeOffset] = jump.Target;
		if (tails.Count == 0) return;
		var alignments = GetSortedAlignmentOffsets();
		for (int index = 0; index < _branches.Count; index++) {
			var branch = _branches[index];
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			if ((opcode & 0xF000) != 0x6000 || (opcode & 0x0F00) < 0x0200 ||
				!_labels.TryGetValue(branch.Target, out var stub) ||
				!tails.TryGetValue(stub, out var target) || !_labels.TryGetValue(target, out var offset) ||
				offset == stub || offset == branch.OpcodeOffset ||
				GetAlignmentRegion(branch.OpcodeOffset, alignments) != GetAlignmentRegion(offset, alignments))
				continue;
			var distance = offset - (branch.OpcodeOffset + 2);
			if (distance is < short.MinValue or > short.MaxValue ||
				!IsWordBranchOpcode(opcode) && (distance is < sbyte.MinValue or > sbyte.MaxValue || distance == 0))
				continue;
			_branches[index] = branch with { Target = target };
		}
	}

	// Bcc.s skip / BRA.s method / skip becomes one inverted Bcc.s.
	// Wait for the final ranges so neither path needs a word branch.
	private bool TryFuseShortTailGuard(WordBranchWorklist worklist)
	{
		if (HasRelativeDataOrFunctionTables) return false;
		for (int index = 0; index < _branches.Count; index++)
		{
			var tail = _branches[index];
			int stub = tail.OpcodeOffset, at = stub - 2;
			if (at < 0 || !tail.CanRelaxToShort || _buffer.ReadWord(stub) is not (> 0x6000 and < 0x6100) ||
				!tail.Target.StartsWith("method:", StringComparison.Ordinal) ||
				tail.Target.Contains(":BB", StringComparison.Ordinal) || IsIlLabel(tail.Target) ||
				!_labels.TryGetValue(tail.Target, out int target)) continue;
			int opcode = _buffer.ReadWord(at);
			if (opcode is < 0x6200 or >= 0x7000 || (opcode & 255) == 0) continue;
			int guard = _branches.FindIndex(b => b.OpcodeOffset == at);
			if (guard < 0 || !_labels.TryGetValue(_branches[guard].Target, out int skip) || skip != stub + 2 ||
				target >= at && target <= skip ||
				HasRequestedAlignmentInRange(at, int.MaxValue) || HasReturnAddressInRange(at + 1, skip) ||
				_buffer.InstructionEffectOverrides.ContainsKey(at) || _buffer.InstructionEffectOverrides.ContainsKey(stub))
				continue;

			int displacement = (target > stub ? target - 2 : target) - stub;
			if (displacement is < sbyte.MinValue or > sbyte.MaxValue or 0 ||
				_buffer.HasLabelAt(at + 1) || _buffer.HasLabelAt(stub + 1) ||
				_buffer.HasLabelAt(stub) && _labels.Any(pair => pair.Value == stub &&
					(!M68kPeepholeOptimizer.IsLocalMethodMarker(pair.Key) || ReferencesTarget(pair.Key))) ||
				_addresses.Count != 0 && new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(_buffer)
					.BlocksReplacement(at, skip)) continue;
			_branches[guard] = _branches[guard] with { Target = tail.Target };
			_buffer.WriteWord(at, ((opcode ^ 0x0100) & 0xFF00) | unchecked((byte)displacement));
			_branches.RemoveAt(index);
			worklist.Removed(index);
			_buffer.RemoveBytes(stub, 2);
			return true;
		}
		return false;
	}

	private bool TryRemoveBranchToNextInstruction(WordBranchWorklist? wordBranches = null)
	{
		for (var index = 0; index < _branches.Count; index++)
		{
			var branch = _branches[index];
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			if ((opcode & 0xF000) != 0x6000 ||
				(opcode & 0xFF00) == 0x6100)
			{
				// BSR has the observable side effect of pushing a return address,
				// even when its target is the immediately following instruction.
				// DBcc fixups are not ordinary branches either.
				continue;
			}
			var length = IsWordBranchOpcode(opcode) ? 4 : 2;
			if (!_labels.TryGetValue(branch.Target, out var targetOffset) ||
				targetOffset != branch.OpcodeOffset + length ||
				_addresses.Count != 0 && new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(
					_buffer, addendsOnly: true).BlocksReplacement(branch.OpcodeOffset, targetOffset))
			{
				continue;
			}

			// A short call can cross just this jump, e.g. a call and a
			// tail call to the same adjacent callee. Removing the jump
			// would encode displacement zero, the word-form escape. Use
			// one of the removed words for its extension and move the
			// return address and block boundaries past it together.
			int at = branch.OpcodeOffset, previous = at - 2;
			bool widen = previous >= 0 && IsShortBranchOpcode(_buffer.ReadWord(previous)) &&
				_branches.Any(b => b.OpcodeOffset == previous &&
					_labels.TryGetValue(b.Target, out int to) && to == targetOffset);
			if (widen && _addresses.Count != 0 && new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(
				_buffer, addendsOnly: true).BlocksReplacement(previous, targetOffset)) continue;

			_branches.RemoveAt(index);
			wordBranches?.Removed(index);
			_buffer.RemoveBytes(at, length);
			if (widen)
			{
				_buffer.InsertBytes(at, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
				_buffer.WriteWord(previous, _buffer.ReadWord(previous) & 0xFF00);
				_buffer.WriteWord(at, 2);
			}
			return true;
		}

		return false;
	}

	private bool TryRelaxLocalAbsoluteLoad(AbsoluteTransferWorklist? absoluteTransfers = null)
	{
		var alignmentOffsets = GetSortedAlignmentOffsets();
		Dictionary<int, (int Index, ushort Opcode)>? pending = null;
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries = null;
		for (var index = 0; index < _addresses.Count; index++)
		{
			var address = _addresses[index];
			var opcodeOffset = address.Offset - 2;
			if (address.External ||
				!address.CanRelaxToPcRelative ||
				address.Addend != 0 ||
				opcodeOffset < 0 ||
				_buffer.DataStartOffset is { } dataStartOffset && opcodeOffset >= dataStartOffset ||
				!_labels.TryGetValue(address.Target, out var targetOffset) ||
				(CompactSameHunkAddresses || PreferPcRelativeLoads ? _buffer.BssStartOffset : _buffer.WritableDataStartOffset)
					is { } separateDataStartOffset && targetOffset >= separateDataStartOffset ||
				!TryGetPcRelativeAddressingOpcode(
					_buffer.ReadWord(opcodeOffset),
					out var pcRelativeOpcode))
			{
				continue;
			}

			// The absolute long form is six bytes.  After removing its final
			// word, labels after the instruction move two bytes closer.
			var relaxedTargetOffset = GetTargetOffsetAfterTwoByteRelaxation(
				targetOffset,
				opcodeOffset + 6,
				alignmentOffsets);
			var displacement = relaxedTargetOffset - (opcodeOffset + 2);
			if (displacement < short.MinValue || displacement > short.MaxValue)
			{
				continue;
			}
			if (PreferPcRelativeLoads && !CompactSameHunkAddresses &&
				(targetOffset >= _buffer.WritableDataStartOffset ||
					(_buffer.ReadWord(opcodeOffset) & 0xF1FF) == 0x207C))
			{
				if (!CanShortenHunkLoad(opcodeOffset, ref entries)) continue;

				// A lone shortening before an aligned header can turn into an
				// executed NOP. Consume existing padding or shorten two loads
				// in the same region. Remove the higher fixup index first.
				int region = GetAlignmentRegion(opcodeOffset, alignmentOffsets);
				if (region < alignmentOffsets.Length && !HasAlignmentPaddingAt(alignmentOffsets[region]))
				{
					pending ??= [];
					if (pending.TryAdd(region, (index, pcRelativeOpcode))) continue;
					var prior = pending[region];
					Shorten(index, pcRelativeOpcode);
					Shorten(prior.Index, prior.Opcode);
					return true;
				}
			}
			Shorten(index, pcRelativeOpcode);
			return true;
		}

		// Pair a remaining HUNK load with the displacement word of a
		// branch. Both shortenings precede the same aligned
		// header, so no extra NOP or wider transfer is required.
		if (_optimizeAlignedLoops && pending != null)
		{
			foreach (var branch in ShortGuardsAcrossAlignment(alignmentOffsets))
			{
				if (!pending.TryGetValue(branch.Region, out var load)) continue;
				int at = branch.At;
				int start = _addresses[load.Index].Offset - 2;
				if (start < at + 4 && start + 6 > at || !branch.Fits(start)) continue;
				Shorten(load.Index, load.Opcode);
				int guard = start < at ? at - 2 : at;
				_buffer.WriteWord(guard, _buffer.ReadWord(guard) | 2);
				_buffer.RemoveBytes(guard + 2, 2);
				return true;
			}
		}

		return false;

		void Shorten(int index, ushort opcode)
		{
			var address = _addresses[index];
			_buffer.WriteWord(address.Offset - 2, opcode);
			_addresses.RemoveAt(index);
			absoluteTransfers?.Removed(index);
			_buffer.RemoveBytes(address.Offset + 2, 2);
			_pcRelative.Add(new PcRelativeFixup(address.Offset, address.Target));
		}
	}

	private bool CanShortenHunkLoad(int at, ref M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries)
	{
		if (_buffer.InstructionEffectOverrides.ContainsKey(at) ||
			HasReturnAddressInRange(at + 1, at + 6) ||
			HasRequestedAlignmentInRange(at + 1, at + 6) ||
			_relativeDataLongs.Any(data => data.Addend != 0)) return false;
		for (int pos = at + 1; pos < at + 6; pos++)
			if (_buffer.HasLabelAt(pos)) return false;
		return !(entries ??= new(_buffer, addendsOnly: true)).BlocksReplacement(at, at + 6);
	}

	private bool TryGetStaticStoreScratch(AddressFixup address, ushort opcode, out int scratch)
	{
		scratch = address.StoreAddressScratchRegister is { } register
			? (int)register - (int)M68kRegister.A0 : -1;
		return CompactApplicationStatics && CompactApplicationAddresses && scratch is 0 or 1 &&
			(opcode & 0xFFF0) == 0x23C0 && (opcode & 15) != scratch + 8 &&
			!_buffer.InstructionEffectOverrides.ContainsKey(address.Offset - 2);
	}

	private bool TryRelaxStaticStore(AbsoluteTransferWorklist absoluteTransfers)
	{
		if (!CompactApplicationStatics || !CompactApplicationAddresses) return false;
		for (var index = 0; index < _addresses.Count; index++)
		{
			var address = _addresses[index];
			var start = address.Offset - 2;
			if (address.External || !address.CanRelaxToPcRelative || address.Addend != 0 || start < 0 ||
				_buffer.DataStartOffset is { } dataStart && start >= dataStart ||
				!_labels.TryGetValue(address.Target, out var target) ||
				_buffer.BssStartOffset is { } bssStart && target >= bssStart ||
				target - (long)address.Offset is < short.MinValue or > short.MaxValue ||
				!TryGetStaticStoreScratch(address, _buffer.ReadWord(start), out var scratch)) continue;
			var source = _buffer.ReadWord(start) & 15;
			_buffer.WriteWord(start, 0x41FA | (scratch << 9)); // LEA slot(PC),Ascratch
			_buffer.WriteWord(start + 2, 0);
			_buffer.WriteWord(start + 4, 0x2080 | (scratch << 9) | source); // MOVE.L source,(Ascratch)
			_addresses.RemoveAt(index);
			absoluteTransfers.Removed(index);
			_pcRelative.Add(new PcRelativeFixup(start + 2, address.Target));
			return true;
		}
		return false;
	}

	private bool TryGetPcRelativeAddressingOpcode(
		ushort opcode,
		out ushort pcRelativeOpcode)
	{
		// MOVEA immediate and LEA both preserve every condition code and perform
		// no data-memory access. The label is resolved only after final layout.
		if ((CompactSameHunkAddresses || PreferPcRelativeLoads) && (opcode & 0xF1FF) == 0x207C)
		{
			pcRelativeOpcode = (ushort)(0x41FA | (opcode & 0x0E00));
			return true;
		}
		if (CompactApplicationStatics && (opcode & 0xF1FF) == 0xB0B9)
		{
			pcRelativeOpcode = (ushort)((opcode & 0xFFC0) | 0x003A); // CMP.L abs.l,Dn
			return true;
		}
		if ((opcode & 0xF1FF) == 0x2039)
		{
			pcRelativeOpcode = (ushort)((opcode & 0xFFC0) | 0x003A);
			return true;
		}

		if ((opcode & 0xF1FF) == 0x2079)
		{
			pcRelativeOpcode = (ushort)((opcode & 0xFFC0) | 0x003A);
			return true;
		}

		if ((opcode & 0xF1FF) == 0x41F9)
		{
			pcRelativeOpcode = (ushort)((opcode & 0xFFC0) | 0x003A);
			return true;
		}

		pcRelativeOpcode = opcode switch
		{
			0x2F39 => 0x2F3A, // MOVE.L abs.l,-(A7)
			0x4879 => 0x487A, // PEA abs.l
			_ => 0
		};
		return pcRelativeOpcode != 0;
	}

	private bool TryRelaxShortBranches(WordBranchWorklist? wordBranches = null)
	{
		// The layout stays fixed while candidates are collected.  Taking a
		// sorted snapshot avoids scanning every requested alignment label for
		// every branch in large production images.
		var alignmentOffsets = GetSortedAlignmentOffsets();
		var candidates = new List<(BranchFixup Branch, ushort Opcode)>();
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? spans = null;
		var worklist = wordBranches?.GetIndexes();
		for (var position = 0; position < (worklist?.Count ?? _branches.Count); position++)
		{
			var index = worklist is null ? position : worklist[position];
			if (wordBranches is not null && !wordBranches.ShouldRetry(index)) continue;
			var branch = _branches[index];
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			if (!branch.CanRelaxToShort ||
				!IsWordBranchOpcode(opcode) ||
				!_labels.TryGetValue(branch.Target, out var targetOffset) ||
				GetAlignmentRegion(branch.OpcodeOffset, alignmentOffsets) !=
					GetAlignmentRegion(targetOffset, alignmentOffsets))
			{
				continue;
			}

			var relaxedTargetOffset = GetTargetOffsetAfterTwoByteRelaxation(
				targetOffset,
				branch.OpcodeOffset + 4,
				alignmentOffsets);
			var displacement = relaxedTargetOffset - (branch.OpcodeOffset + 2);
			if (displacement is < sbyte.MinValue or > sbyte.MaxValue || displacement == 0)
			{
				wordBranches?.Defer(index, displacement, targetOffset);
				continue;
			}
			// A fixed label+addend can designate the displacement word
			// itself. Do not remove it during the final relaxation either.
			if (_addresses.Count != 0 && (spans ??= new(_buffer, addendsOnly: true))
				.BlocksReplacement(branch.OpcodeOffset, branch.OpcodeOffset + 4)) continue;
			candidates.Add((branch, opcode));
		}

		while (candidates.Count != 0)
		{
			var removalOffsets = candidates
				.Select(static candidate => candidate.Branch.OpcodeOffset + 2)
				.Order()
				.ToArray();
			var rejected = new HashSet<int>();
			for (var index = 0; index < candidates.Count; index++)
			{
				var candidate = candidates[index];
				var opcodeOffset = MapAfterRemovals(
					candidate.Branch.OpcodeOffset,
					removalOffsets);
				var targetOffset = MapAfterRemovals(
					_labels[candidate.Branch.Target],
					removalOffsets);
				var displacement = targetOffset - (opcodeOffset + 2);
				if (displacement is < sbyte.MinValue or > sbyte.MaxValue ||
					displacement == 0)
				{
					rejected.Add(index);
				}
			}
			if (rejected.Count != 0)
			{
				candidates = candidates
					.Where((_, index) => !rejected.Contains(index))
					.ToList();
				continue;
			}

			for (var index = 0; index < candidates.Count; index++)
			{
				var candidate = candidates[index];
				var opcodeOffset = MapAfterRemovals(
					candidate.Branch.OpcodeOffset,
					removalOffsets);
				var targetOffset = MapAfterRemovals(
					_labels[candidate.Branch.Target],
					removalOffsets);
				var displacement = targetOffset - (opcodeOffset + 2);
				_buffer.WriteWord(
					candidate.Branch.OpcodeOffset,
					(candidate.Opcode & 0xFF00) | unchecked((byte)displacement));
			}
			wordBranches?.Shortened();
			_buffer.RemoveByteRanges(removalOffsets
				.Select(static offset => (offset, 2))
				.ToArray());
			return true;
		}

		return false;

		static int MapAfterRemovals(int offset, IReadOnlyList<int> removalOffsets)
		{
			var low = 0;
			var high = removalOffsets.Count;
			while (low < high)
			{
				var middle = low + ((high - low) / 2);
				if (removalOffsets[middle] + 2 <= offset)
				{
					low = middle + 1;
				}
				else
				{
					high = middle;
				}
			}
			return offset - (low * 2);
		}
	}

	private static int GetAlignmentRegion(
		int offset,
		IReadOnlyList<int> alignmentOffsets)
	{
		var low = 0;
		var high = alignmentOffsets.Count;
		while (low < high)
		{
			var middle = low + ((high - low) / 2);
			if (alignmentOffsets[middle] <= offset)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		return low;
	}

	private bool TryRelaxLocalAbsoluteControlTransfer(
		WordBranchWorklist? wordBranches = null,
		AbsoluteTransferWorklist? absoluteTransfers = null)
	{
		var alignmentOffsets = GetSortedAlignmentOffsets();
		var worklist = absoluteTransfers?.GetIndexes();
		for (var position = 0; position < (worklist?.Count ?? _addresses.Count); position++)
		{
			var index = worklist is null ? position : worklist[position];
			if (absoluteTransfers is not null && !absoluteTransfers.ShouldRetry(index)) continue;
			var address = _addresses[index];
			var opcodeOffset = address.Offset - 2;
			var opcode = opcodeOffset < 0
				? (ushort)0
				: _buffer.ReadWord(opcodeOffset);
			if (address.External ||
				!address.CanRelaxToPcRelative ||
				opcodeOffset < 0 ||
				_buffer.DataStartOffset is { } dataStartOffset && opcodeOffset >= dataStartOffset ||
				opcode is not 0x4EF9 and not 0x4EB9 ||
				!_labels.TryGetValue(address.Target, out var targetOffset) ||
				(targetOffset > opcodeOffset && targetOffset < opcodeOffset + 6))
			{
				continue;
			}

			var relaxedTargetOffset = GetTargetOffsetAfterTwoByteRelaxation(
				targetOffset,
				opcodeOffset + 6,
				alignmentOffsets);
			var displacement = relaxedTargetOffset - (opcodeOffset + 2);
			if (displacement < short.MinValue || displacement > short.MaxValue)
			{
				absoluteTransfers?.Defer(index, displacement, targetOffset);
				continue;
			}
			if (opcode == 0x4EF9 && !PreservesHunkTablePacking(opcodeOffset, address.Target, targetOffset))
				continue;

			_buffer.WriteWord(
				opcodeOffset,
				opcode == 0x4EB9 ? 0x6100 : 0x6000); // JSR/JMP -> BSR.W/BRA.W
			_buffer.WriteWord(opcodeOffset + 2, 0);
			_addresses.RemoveAt(index);
			absoluteTransfers?.Removed(index);
			_buffer.RemoveBytes(opcodeOffset + 4, 2);
			_branches.Add(new BranchFixup(
				opcodeOffset,
				address.Target,
				// A late tail call can replace a JSR that would itself
				// have relaxed to BSR.S. Keep the same short range when
				// no following loop alignment or table placement can move.
				CanRelaxToShort: opcode == 0x4EB9 ||
					GeneratedCodeSizeOptions?.PreservePollingPhase != true &&
					address.Addend == 0 && !address.NativeTailRestore && !address.RelaxAfterLayout &&
					address.Target.StartsWith("method:", StringComparison.Ordinal) &&
					!address.Target.Contains(":BB", StringComparison.Ordinal) &&
					!address.Target.Contains(":IL_", StringComparison.Ordinal) &&
					_hunkFunctionTables.Count == 0 &&
					(alignmentOffsets.Length == 0 || alignmentOffsets[^1] <= opcodeOffset)));
			wordBranches?.Appended();
			return true;
		}

		return false;
	}

	// Address-list order determines which absolute transfer relaxes first. Keep
	// only permanent opcode/flag candidates, but resolve current offsets and all
	// other eligibility checks when their deletion budget expires.
	internal sealed class AbsoluteTransferWorklist
	{
		private readonly M68kAssembler _owner;
		private readonly List<int> _indexes = [];
		private readonly List<int> _retryAtSize = [];
		private int _addressCount;

		internal AbsoluteTransferWorklist(M68kAssembler owner)
		{
			_owner = owner;
			Rebuild();
		}

		private void Rebuild()
		{
			_indexes.Clear();
			_retryAtSize.Clear();
			_addressCount = _owner._addresses.Count;
			for (var index = 0; index < _addressCount; index++)
			{
				_retryAtSize.Add(int.MaxValue);
				var address = _owner._addresses[index];
				if (!address.External && address.CanRelaxToPcRelative && address.Offset >= 2 &&
					_owner._buffer.ReadWord(address.Offset - 2) is 0x4EB9 or 0x4EF9)
				{
					_indexes.Add(index);
				}
			}
		}

		internal IReadOnlyList<int> GetIndexes()
		{
			// Byte compaction may discard additional fixups. Count checks are
			// sufficient only within this call's audited mutation scope.
			if (_addressCount != _owner._addresses.Count) Rebuild();
			return _indexes;
		}

		internal bool ShouldRetry(int index) =>
			_owner._longAlignmentLabels.Count != 0 || _owner.Offset <= _retryAtSize[index];

		internal void Defer(int index, int displacement, int targetOffset)
		{
			if (_owner.GetRetryImageSize(displacement, targetOffset, short.MinValue, short.MaxValue) is { } size)
				_retryAtSize[index] = size;
		}

		internal void Removed(int index)
		{
			if (_owner._addresses.Count != _addressCount - 1)
			{
				Rebuild();
				return;
			}
			_addressCount--;
			_retryAtSize.RemoveAt(index);
			_indexes.Remove(index);
			for (var position = 0; position < _indexes.Count; position++)
			{
				if (_indexes[position] > index) _indexes[position]--;
			}
		}
	}

	// Scoped to one final-layout pass: the only same-count edits are offset
	// rebases and notified word-to-short rewrites. Read current fixups through
	// their indexes so rebasing never leaves cached offsets behind. Pending
	// branches keep their original list order, including appended local calls.
	internal sealed class WordBranchWorklist
	{
		private readonly M68kAssembler _owner;
		private readonly List<int> _indexes = [];
		private readonly Dictionary<int, int> _retryAtSize = [];
		private int _branchCount;

		internal WordBranchWorklist(M68kAssembler owner)
		{
			_owner = owner;
			Rebuild();
		}

		private bool IsCandidate(int index)
		{
			var branch = _owner._branches[index];
			return branch.CanRelaxToShort &&
				IsWordBranchOpcode(_owner._buffer.ReadWord(branch.OpcodeOffset));
		}

		private void Rebuild()
		{
			_indexes.Clear();
			_retryAtSize.Clear();
			_branchCount = _owner._branches.Count;
			for (var index = 0; index < _branchCount; index++)
			{
				if (IsCandidate(index)) _indexes.Add(index);
			}
		}

		internal IReadOnlyList<int> GetIndexes()
		{
			// Buffer compaction can discard overlapping fixups in addition to
			// the explicitly removed branch. Rebuild before using shifted indexes.
			if (_branchCount != _owner._branches.Count) Rebuild();
			return _indexes;
		}

		internal bool ShouldRetry(int index) =>
			_owner._longAlignmentLabels.Count != 0 ||
			!_retryAtSize.TryGetValue(index, out var size) || _owner.Offset <= size;

		internal void Defer(int index, int displacement, int targetOffset)
		{
			if (_owner.GetRetryImageSize(displacement, targetOffset, sbyte.MinValue, sbyte.MaxValue) is { } size)
				_retryAtSize[index] = size;
		}

		internal void Appended()
		{
			if (_owner._branches.Count != _branchCount + 1)
			{
				Rebuild();
				return;
			}
			var index = _branchCount++;
			if (IsCandidate(index)) _indexes.Add(index);
		}

		internal void Removed(int index)
		{
			// Deleting an entry shifts indexes. Clearing these bounds is cheap
			// compared with remapping every key, and can only cause early retries.
			_retryAtSize.Clear();
			if (_owner._branches.Count != _branchCount - 1)
			{
				Rebuild();
				return;
			}
			_branchCount--;
			_indexes.Remove(index);
			for (var position = 0; position < _indexes.Count; position++)
			{
				if (_indexes[position] > index) _indexes[position]--;
			}
		}

		internal void Shortened() => _indexes.RemoveAll(index => !IsCandidate(index));
	}

	private int? GetRetryImageSize(int displacement, int targetOffset, int minimum, int maximum)
	{
		// Without alignment, final layout only deletes bytes. After R removed
		// bytes each coordinate has moved back by 0..R, so their difference can
		// change by at most R. Reserve another two bytes for the hypothetical
		// shortening's target adjustment changing between zero and minus two.
		// Alignment can insert compensating padding with no net size change;
		// retain the original checks in that case. Out-of-image labels and zero
		// or already-valid displacements are also checked on every round.
		if (_longAlignmentLabels.Count != 0 || targetOffset < 0 || targetOffset > Offset) return null;
		var margin = displacement < minimum ? minimum - displacement : displacement - maximum;
		return margin > 0 ? Offset - Math.Max(1, margin - 2) : null;
	}

	private int GetTargetOffsetAfterTwoByteRelaxation(
		int targetOffset,
		int instructionEndOffset,
		IReadOnlyList<int> alignmentOffsets)
	{
		if (targetOffset < instructionEndOffset)
		{
			return targetOffset;
		}

		// Removing two bytes before an aligned header can add or remove its
		// padding word. Keeping the current forward target is a conservative
		// range bound: realignment either absorbs the reduction or shrinks the
		// layout further. Short branches stay within one alignment region.
		var alignmentAbsorbsReduction = HasAlignmentInRange(
			alignmentOffsets,
			instructionEndOffset,
			targetOffset);
		return alignmentAbsorbsReduction ? targetOffset : targetOffset - 2;
	}

	private int[] GetSortedAlignmentOffsets() =>
		_longAlignmentLabels
			.Select(label => _labels[label])
			.Order()
			.ToArray();

	private static bool HasAlignmentInRange(
		IReadOnlyList<int> alignmentOffsets,
		int startOffset,
		int endOffset)
	{
		var low = 0;
		var high = alignmentOffsets.Count;
		while (low < high)
		{
			var middle = low + ((high - low) / 2);
			if (alignmentOffsets[middle] < startOffset)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		return low < alignmentOffsets.Count &&
			alignmentOffsets[low] <= endOffset;
	}

	private static bool IsWordBranchOpcode(ushort opcode) =>
		(opcode & 0xF000) == 0x6000 && (opcode & 0x00FF) == 0;

	private static bool IsShortBranchOpcode(ushort opcode) =>
		(opcode & 0xF000) == 0x6000 && (opcode & 0x00FF) != 0;

	internal IReadOnlyList<M68kEmittedInstruction> GetInstructionStream(
		int startOffset = 0) =>
		GetInstructionStreamCore(startOffset, executableOnly: false);

	internal IReadOnlyList<M68kEmittedInstruction> GetExecutableInstructionStream() =>
		GetInstructionStreamCore(startOffset: 0, executableOnly: true);

	internal IReadOnlyList<M68kEmittedInstruction> GetExecutableInstructionRange(
		int startOffset, int endOffset) =>
		GetInstructionStreamCore(startOffset, executableOnly: true,
			wholeImageRange: (startOffset, endOffset));

	private IReadOnlyList<M68kEmittedInstruction> GetInstructionStreamCore(
		int startOffset,
		bool executableOnly,
		(int Start, int End)? wholeImageRange = null)
	{
		using var profile = M68kOptimizationProfiler.Measure("instructions.decode");
		var cacheRequested = _cacheInstructionStream &&
			(startOffset == 0 || wholeImageRange.HasValue);
		var (analysisStartOffset, endOffset) = wholeImageRange ?? GetAnalysisRange();
		if (executableOnly && _buffer.DataStartOffset is { } dataStartOffset)
		{
			endOffset = Math.Min(endOffset, dataStartOffset);
		}
		if (analysisStartOffset > startOffset)
		{
			startOffset = analysisStartOffset;
		}
		// Analysis rounds are immutable snapshots until a rewrite commits and
		// ends the round. Queries with identical bounds share a snapshot; keep
		// scoped, callee and whole-image queries in separate slots.
		var range = (startOffset, endOffset);
		if (cacheRequested && _roundInstructionStreams is { } streams &&
			streams.TryGetValue(range, out var cached))
		{
			M68kOptimizationProfiler.Count("instructions.cache-hits");
			if (!executableOnly) _cachedInstructionStream = cached;
			return cached;
		}
		M68kOptimizationProfiler.Count("instructions.decoded-streams");
		var displayLabels = new Dictionary<string, string>(StringComparer.Ordinal);
		Dictionary<int, AddressFixup> addresses;
		Dictionary<int, BranchFixup> branches;
		Dictionary<int, PcRelativeFixup> pcRelative;
		// Include operand lookahead without overflowing at the end of a range.
		var fixupEnd = (long)endOffset + 6;
		using (M68kOptimizationProfiler.Measure("instructions.fixup-index"))
		{
			addresses = PrepareInstructionFixupIndex(_addresses.Count, ref _instructionAddressIndex);
			// No list mutation occurs while these spans are in use. Inspect records
			// by reference so rejecting a fixup does not copy the whole record.
			foreach (ref readonly var fixup in CollectionsMarshal.AsSpan(_addresses))
			{
				if (fixup.Offset >= startOffset && fixup.Offset < fixupEnd)
				{
					addresses.Add(fixup.Offset, fixup);
				}
			}
		}
		using (M68kOptimizationProfiler.Measure("instructions.fixup-index"))
		{
			branches = PrepareInstructionFixupIndex(_branches.Count, ref _instructionBranchIndex);
			foreach (ref readonly var fixup in CollectionsMarshal.AsSpan(_branches))
			{
				if (fixup.OpcodeOffset >= startOffset && fixup.OpcodeOffset < fixupEnd)
				{
					branches.Add(fixup.OpcodeOffset, fixup);
				}
			}
		}
		using (M68kOptimizationProfiler.Measure("instructions.fixup-index"))
		{
			pcRelative = PrepareInstructionFixupIndex(_pcRelative.Count, ref _instructionPcRelativeIndex);
			foreach (ref readonly var fixup in CollectionsMarshal.AsSpan(_pcRelative))
			{
				if (fixup.DisplacementOffset >= startOffset && fixup.DisplacementOffset < fixupEnd)
				{
					pcRelative.Add(fixup.DisplacementOffset, fixup);
				}
			}
		}
		var result = new List<M68kEmittedInstruction>();

		for (var offset = startOffset; offset < endOffset;)
		{
			var opcode = _buffer.ReadWord(offset);
			var length = 2;
			var decoded = (SimpleInstructionOpcodes[opcode] && !branches.ContainsKey(offset)) ||
				TryDecodeUnrelocatedMoveLength(offset, opcode, addresses, branches, pcRelative, out length) || TryAnalyzeInstruction(
				offset,
				opcode,
				displayLabels,
				addresses,
				branches,
				pcRelative,
				out length);
			if (!decoded)
			{
				length = 2;
			}

			var extensionWord = length >= 4 && offset + 3 < _bytes.Count
				? _buffer.ReadWord(offset + 2)
				: (ushort)0;
			var extensionLong = length >= 6 && offset + 5 < _bytes.Count
				? _buffer.ReadLong(offset + 2)
				: 0;
			var kind = M68kInstructionKind.Normal;
			int? targetOffset = null;
			var externalTarget = false;
			var isNonReturning = opcode == 0x4AFC; // ILLEGAL
			if (branches.TryGetValue(offset, out var branch))
			{
				kind = (opcode & 0xF0F8) == 0x50C8
					? M68kInstructionKind.Dbcc
					: (opcode & 0xFF00) == 0x6100
						? M68kInstructionKind.Call
						: (opcode & 0xFF00) == 0x6000 && ((opcode >> 8) & 0x0F) == 0
							? M68kInstructionKind.UnconditionalBranch
							: M68kInstructionKind.ConditionalBranch;
				targetOffset = _labels.TryGetValue(branch.Target, out var branchTarget)
					? branchTarget
					: null;
			}
			else if (opcode == 0x4EB9 && addresses.TryGetValue(offset + 2, out var call))
			{
				kind = M68kInstructionKind.Call;
				externalTarget = call.External;
				isNonReturning = !call.External &&
					string.Equals(call.Target, "__c68k_exception_raise", StringComparison.Ordinal);
				targetOffset = call.External || !_labels.TryGetValue(call.Target, out var callTarget)
					? null
					: callTarget;
			}
			else if (opcode == 0x4EF9 && addresses.TryGetValue(offset + 2, out var jump))
			{
				kind = M68kInstructionKind.UnconditionalBranch;
				externalTarget = jump.External;
				targetOffset = jump.External || !_labels.TryGetValue(jump.Target, out var jumpTarget)
					? null
					: jumpTarget;
			}
			else if ((opcode & 0xFFC0) == 0x4E80)
			{
				kind = M68kInstructionKind.Call;
			}
			else if ((opcode & 0xFFC0) == 0x4EC0)
			{
				kind = M68kInstructionKind.UnconditionalBranch;
			}
			else if (opcode == 0x4E75)
			{
				kind = M68kInstructionKind.Return;
			}

			result.Add(new M68kEmittedInstruction(
				offset,
				length,
				opcode,
				extensionWord,
				extensionLong,
				decoded,
				kind,
				targetOffset,
				externalTarget,
				isNonReturning)
			{
				LastExtensionWord = length > 6 && offset + length <= _bytes.Count
					? _buffer.ReadWord(offset + length - 2)
					: length == 6 ? (ushort)extensionLong : extensionWord
			});
			offset += Math.Max(2, length);
		}

		if (cacheRequested)
		{
			(_roundInstructionStreams ??= new())[range] = result;
			if (!executableOnly) _cachedInstructionStream = result;
		}
		return result;
	}

	private static Dictionary<int, T> PrepareInstructionFixupIndex<T>(
		int fixupCount, ref Dictionary<int, T>? storage)
	{
		M68kOptimizationProfiler.Count("instructions.indexed-fixups", fixupCount);
		M68kOptimizationProfiler.Count(storage is null
			? "instructions.fixup-index.storage-builds"
			: "instructions.fixup-index.storage-reuses");
		var result = storage ??= new Dictionary<int, T>();
		// Only the backing storage survives a decode. Rebuild selected entries so
		// direct fixup edits, retargeting and layout shifts cannot leave stale
		// lookups. Add retains duplicate-offset rejection within the range.
		result.Clear();
		result.EnsureCapacity(fixupCount);
		return result;
	}

	private bool TryAnalyzeInstruction(
		int offset, ushort opcode,
		IReadOnlyDictionary<string, string> displayLabels,
		IReadOnlyDictionary<int, AddressFixup> addresses,
		IReadOnlyDictionary<int, BranchFixup> branches,
		IReadOnlyDictionary<int, PcRelativeFixup> pcRelative,
		out int length)
	{
		using var profile = M68kOptimizationProfiler.Measure(InstructionAnalysisFamilies[opcode >> 12]);
		return TryProcessInstruction(offset, displayLabels, addresses, branches, pcRelative,
			out _, out length, renderText: false);
	}

	private bool TryDecodeUnrelocatedMoveLength(
		int offset, ushort opcode,
		IReadOnlyDictionary<int, AddressFixup> addresses,
		IReadOnlyDictionary<int, BranchFixup> branches,
		IReadOnlyDictionary<int, PcRelativeFixup> pcRelative,
		out int length)
	{
		length = 2;
		// Symbolic operand rendering precedes MOVE decoding and can admit a
		// truncated operand. Preserve that precedence through the original path.
		if ((opcode >> 12) is not (1 or 2 or 3) || branches.ContainsKey(offset) ||
			addresses.ContainsKey(offset + 2) || addresses.ContainsKey(offset + 4) ||
			addresses.ContainsKey(offset + 6) || pcRelative.ContainsKey(offset + 2) ||
			!TryDecodeMove(offset, opcode, out var move, renderText: false) ||
			CrossesInstructionBoundary(offset, move.Length, branches))
			return false;
		length = move.Length;
		M68kOptimizationProfiler.Count("instructions.moves-without-text");
		return true;
	}

	public LinkedCode Link(
		uint origin,
		IReadOnlyDictionary<string, uint> imports,
		bool accountForRelocations = false)
	{
		RelaxFinalLayout(accountForRelocations);
		if (accountForRelocations && GeneratedCodeSizeOptions?.InlineFarLeafCalls == true &&
			InlineFarLeafCalls() != 0)
		{
			// A smaller image can now bring additional transfers within range.
			var transfers = new AbsoluteTransferWorklist(this);
			while (TryRelaxLocalAbsoluteControlTransfer(absoluteTransfers: transfers)) { }
		}
		OptimizeWordBranchFallthroughs();
		CompactSwitchTables();
		if (accountForRelocations && GeneratedCodeSizeOptions?.DuplicateFarCallLeaf == true)
		{
			while (TryDuplicateFarCallLeaf()) { }
			// A larger leaf can still reduce fixups without increasing resident
			// size. Reuse savings from folded memory checks for one such copy.
			if (GeneratedCodeSizeStatistics.TryGetValue(nameof(M68kCodeSizeOptions.FoldMemoryChecks), out var checks))
				TryDuplicateFarCallLeaf(checks.Bytes);
			if (GeneratedCodeSizeStatistics.TryGetValue(nameof(M68kCodeSizeOptions.FoldWordMemoryComparisons), out var wordChecks))
				PlaceAdditionalFarCallLeaf(wordChecks.Bytes);
			var beforeThunkRelaxation = Offset;
			RelaxCallsThroughTailThunks();
			if (GeneratedCodeSizeStatistics.TryGetValue(nameof(M68kCodeSizeOptions.FoldUnsignedAdditionChecks), out var additionChecks))
				PlaceAdditionalFarCallLeaf(additionChecks.Bytes + (beforeThunkRelaxation - Offset));
			if (!GeneratedCodeSizeOptions.CompactRelativeFunctionAddressTables) PlaceBudgetedFarCallCopies();
		}
		if (accountForRelocations && GeneratedCodeSizeOptions?.ClusterIndirectCallWrappers == true)
			PlaceFarIndirectCallWrappers();
		if (accountForRelocations && GeneratedCodeSizeOptions?.RelativeFunctionAddressTables == true)
			MakeUnpackedHunkFunctionTablesRelative();
		if (accountForRelocations && GeneratedCodeSizeOptions?.FoldMaskedBooleanReturns == true)
			FoldMaskedBooleanReturns();
		if (accountForRelocations && GeneratedCodeSizeOptions?.FoldRepeatedMoveqAfterStore == true)
			FoldRepeatedMoveqAfterStore();
		if (accountForRelocations && GeneratedCodeSizeOptions is
			{ DuplicateFarCallLeaf: true, CompactRelativeFunctionAddressTables: true })
			PlaceBudgetedFarCallCopies();
		// Keep the first round of call copies. Shortening later instructions
		// can make more room for copies and bring more branch edges into range.
		if (accountForRelocations && GeneratedCodeSizeOptions?.FoldRepeatedSignExtensions == true &&
			FoldRepeatedSignExtensions() && GeneratedCodeSizeOptions.DuplicateFarCallLeaf)
			PlaceBudgetedFarCallCopies();
		if (accountForRelocations && GeneratedCodeSizeOptions?.CompactLateHunkCalls == true)
			CompactLateHunkCalls();
		if (accountForRelocations && GeneratedCodeSizeOptions?.PlaceHunkPlatformBaseSlots == true)
			PlaceHunkPlatformBaseSlots();
		var callTargetLayout = accountForRelocations && GeneratedCodeSizeOptions?.PlaceHunkCallTargets == true
			? PlaceHunkCallTargets() : null;
		if (accountForRelocations && GeneratedCodeSizeOptions?.PlaceHunkPlatformBaseSlots == true &&
			(callTargetLayout ?? SelectHunkFunctionTableLayout()) is { } packed)
		{
			var platformLayout = PlacePackedHunkPlatformBaseSlots(packed);
			callTargetLayout = PlacePackedHunkPlatformBaseReaders(platformLayout ?? packed) ??
				platformLayout ?? callTargetLayout;
		}
		if (accountForRelocations && GeneratedCodeSizeOptions?.PlaceHunkCallTargets == true &&
			(callTargetLayout ?? SelectHunkFunctionTableLayout()) is { } transferLayout)
			callTargetLayout = RelaxPackedHunkTransfers(transferLayout) ?? callTargetLayout;
		EnsureBssLongAlignment();
		var layout = accountForRelocations ? callTargetLayout ?? SelectHunkFunctionTableLayout() : null;
		if (layout is null)
		{
			CompactPaddedGuards();
			CompactGuardPairs();
			CompactIndexedSwitchReads();
		}
		int Place(int offset) => layout?.Place(offset) ?? offset;
		int PlaceLabel(string label, int offset) => PlaceHunkLabel(layout, label, offset);
		int? PlaceBoundary(int? offset) => offset.HasValue ? Place(offset.Value) : null;
		var code = layout?.PlaceCode(_bytes.ToArray()) ?? _bytes.ToArray();
		foreach (var branch in _branches)
		{
			if (!_labels.TryGetValue(branch.Target, out var targetOffset))
			{
				throw new InvalidOperationException($"Undefined assembler label '{branch.Target}'.");
			}

			var source = Place(branch.OpcodeOffset);
			var displacement = PlaceLabel(branch.Target, targetOffset) - (source + 2);
			if (IsShortBranchOpcode(_buffer.ReadWord(branch.OpcodeOffset)))
			{
				if (displacement is < sbyte.MinValue or > sbyte.MaxValue || displacement == 0)
				{
					throw new M68kCompilationException(
						M68kDiagnosticIds.ImageOverflow,
						$"Short branch to '{branch.Target}' exceeds the signed 8-bit displacement range.");
				}

				code[source + 1] = unchecked((byte)displacement);
				continue;
			}

			if (displacement < short.MinValue || displacement > short.MaxValue)
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.ImageOverflow,
					$"Branch to '{branch.Target}' exceeds the signed 16-bit displacement range.");
			}

			BinaryPrimitives.WriteInt16BigEndian(
				code.AsSpan(source + 2, 2),
				(short)displacement);
		}

		foreach (var fixup in _pcRelative)
		{
			if (!_labels.TryGetValue(fixup.Target, out var targetOffset))
			{
				throw new InvalidOperationException($"Undefined assembler label '{fixup.Target}'.");
			}

			var source = Place(fixup.DisplacementOffset);
			var displacement = PlaceLabel(fixup.Target, targetOffset) - source;
			if (fixup.BriefIndexBias is int bias)
			{
				displacement += bias;
				if (displacement is < sbyte.MinValue or > sbyte.MaxValue)
					throw new M68kCompilationException(M68kDiagnosticIds.ImageOverflow,
						$"Indexed PC-relative reference to '{fixup.Target}' exceeds the signed byte range.");
				code[source + 1] = unchecked((byte)displacement);
				continue;
			}
			if (displacement < short.MinValue || displacement > short.MaxValue)
			{
				throw new M68kCompilationException(
					M68kDiagnosticIds.ImageOverflow,
					$"PC-relative reference to '{fixup.Target}' exceeds the signed 16-bit displacement range.");
			}

			BinaryPrimitives.WriteInt16BigEndian(
				code.AsSpan(source, 2),
				(short)displacement);
		}

		foreach (var fixup in _relativeDataLongs)
		{
			var target = PlaceLabel(fixup.Target, _labels[fixup.Target]);
			var basis = PlaceLabel(fixup.Base, _labels[fixup.Base]);
			var position = PlaceLabel(fixup.Position, _labels[fixup.Position]);
			if (PlaceBoundary(_buffer.BssStartOffset) is { } bss && (target >= bss || basis >= bss || position >= bss))
				throw new InvalidOperationException("Relative data cannot cross into a separately loaded BSS hunk.");
			var displacement = checked(target - basis + fixup.Addend);
			if (fixup.Narrow)
			{
				if (!fixup.FitsWord(displacement))
					throw new M68kNarrowDataOverflowException();
				BinaryPrimitives.WriteInt16BigEndian(code.AsSpan(position, 2), (short)(displacement >> fixup.Shift));
			}
			else BinaryPrimitives.WriteInt32BigEndian(code.AsSpan(position, 4), displacement);
		}

		var relocations = new List<M68kRelocation>();
		foreach (var address in _addresses)
		{
			var source = Place(address.Offset);
			uint value;
			if (address.External)
			{
				if (!imports.TryGetValue(address.Target, out value))
				{
					throw new M68kCompilationException(
						M68kDiagnosticIds.UnresolvedImport,
						$"No absolute address was supplied for import '{address.Target}'.");
				}
			}
			else
			{
				if (!_labels.TryGetValue(address.Target, out var targetOffset))
				{
					throw new InvalidOperationException($"Undefined assembler label '{address.Target}'.");
				}

				value = checked(origin + (uint)PlaceLabel(address.Target, targetOffset));
				relocations.Add(new M68kRelocation(source, address.Target));
			}

			value = checked((uint)((long)value + address.Addend));
			BinaryPrimitives.WriteUInt32BigEndian(code.AsSpan(source, 4), value);
		}

		return new LinkedCode(
			code,
			_labels.ToDictionary(item => item.Key, item => PlaceLabel(item.Key, item.Value), StringComparer.Ordinal),
			_buffer.AnalysisAnchors.ToDictionary(item => item.Key, item => Place(item.Value), StringComparer.Ordinal),
			relocations,
			PlaceBoundary(_buffer.DataStartOffset),
			PlaceBoundary(_buffer.WritableDataStartOffset),
			PlaceBoundary(_buffer.BssStartOffset),
			_pcRelative
				.Select(static fixup => fixup.Target)
				.ToHashSet(StringComparer.Ordinal));
	}

	// Only the terminal constant-result switch owns this address
	// temporary. Other indexed loads can still have a live base.
	private readonly Dictionary<string, int> _constantSwitchReads = new(StringComparer.Ordinal);

	internal void EmitConstantSwitchRead(string label, int width, ushort index, bool allowNegativeIndex = false)
	{
		_constantSwitchReads.Add(label, allowNegativeIndex ? 8 * width : 0);
		EmitWord(0x41F9); // LEA table,A0
		EmitAddress(label);
		EmitWord(width switch { 1 => 0x1030, 2 => 0x3030, _ => 0x2030 });
		EmitWord(index);
	}

	// The PC is the start of the extension word. At the signed byte
	// limit, a second shortening between source and destination can
	// make the branch fit. Only count words removed on that path.
	private readonly record struct AlignmentGuard(int At, int Exit, int Region)
	{
		internal bool Fits(int other)
		{
			int delta = Exit - (At + 2);
			if (Exit > At)
			{
				delta -= 2;
				if (At < other && other < Exit) delta -= 2;
			}
			else if (Exit <= other && other < At) delta += 2;
			return delta is >= sbyte.MinValue and <= sbyte.MaxValue and not 0 and not -1;
		}
	}

	private IEnumerable<AlignmentGuard> ShortGuardsAcrossAlignment(int[] alignments)
	{
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries = null;
		foreach (var branch in _branches)
		{
			int at = branch.OpcodeOffset;
			if (!branch.CanRelaxToShort || !_labels.TryGetValue(branch.Target, out int end) ||
				end - at is < -128 or > 132 or (>= 0 and < 6) || end > (_buffer.DataStartOffset ?? Offset)) continue;
			var op = _buffer.ReadWord(at);
			if (!IsWordBranchOpcode(op) || op == 0x6100) continue;
			int region = GetAlignmentRegion(at, alignments);
			if (region == GetAlignmentRegion(end, alignments) || HasReturnAddressInRange(at + 1, at + 4) ||
				Enumerable.Range(at + 1, 3).Any(_buffer.HasLabelAt) ||
				_buffer.InstructionEffectOverrides.ContainsKey(at) ||
				// A block end on the old displacement is exactly the
				// boundary following the new two-byte instruction.
				_buffer.AnalysisAnchors.Any(entry => entry.Value > at && entry.Value < at + 4 &&
					!(entry.Value == at + 2 && entry.Key.StartsWith("method:", StringComparison.Ordinal) &&
					  entry.Key.Contains(":BB", StringComparison.Ordinal) &&
					  entry.Key.EndsWith(":end", StringComparison.Ordinal))) ||
				_addresses.Count != 0 && (entries ??= new(_buffer)).BlocksReplacement(at, at + 4))
				continue;
			yield return new(at, end, region);
		}
	}

	// Short branches can span different headers. Each forward branch
	// loses its own extension before its target, and a backward branch
	// retains its PC base. Other removals can only reduce the distance.
	// Pair by source region to preserve every later alignment. The last
	// region can also shorten a single backward branch if no
	// aligned BSS follows it.
	private void CompactGuardPairs()
	{
		if (!_optimizeAlignedLoops || _longAlignmentLabels.Count == 0 ||
			_relativeDataLongs.Any(data => data.Narrow && data.Addend != 0)) return;
		var alignments = GetSortedAlignmentOffsets();
		var pending = new Dictionary<int, AlignmentGuard>();
		var removals = new List<(int Offset, int Count)>();
		foreach (var guard in ShortGuardsAcrossAlignment(alignments))
		{
			int region = guard.Region;
			if (region == alignments.Length && !_buffer.BssStartOffset.HasValue && guard.Fits(guard.At))
			{
				Shorten(guard.At);
				continue;
			}
			if (!pending.TryGetValue(region, out var other) ||
				!other.Fits(guard.At) || !guard.Fits(other.At))
			{
				// A branch that fits independently admits either ordering.
				if (!pending.ContainsKey(region) || guard.Fits(guard.At)) pending[region] = guard;
				continue;
			}
			pending.Remove(region);
			Shorten(other.At);
			Shorten(guard.At);
		}
		if (removals.Count != 0) _buffer.RemoveByteRanges(removals);

		void Shorten(int at)
		{
			_buffer.WriteWord(at, _buffer.ReadWord(at) | 2);
			removals.Add((at + 2, 2));
		}
	}

	// A word guard normally cannot shrink across an alignment boundary.
	// When its fallthrough is the alignment NOP, the two words can be
	// removed together. Every later header keeps its original alignment.
	private void CompactPaddedGuards()
	{
		if (_longAlignmentPaddingLabels.Count == 0 ||
			_relativeDataLongs.Any(data => data.Narrow && data.Addend != 0)) return;
		var padded = _longAlignmentPaddingLabels.Select(name => _labels[name]).ToHashSet();
		var alignments = GetSortedAlignmentOffsets();
		// Symbolic references inside a skipped body, including unwind
		// return addresses, move with their labels. Only a fixed addend
		// can cross either of the two removed words.
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? fixedEntries = null;
		var removals = new List<(int Offset, int Count)>();
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries = null;
		foreach (var branch in _branches)
		{
			int at = branch.OpcodeOffset, body = at + 6;
			if (!branch.CanRelaxToShort || !_labels.TryGetValue(branch.Target, out int end) ||
				end - body is < 2 or > 126 || end > (_buffer.DataStartOffset ?? Offset)) continue;
			int guard = _buffer.ReadWord(at);
			// A top-tested loop can have its padding immediately before
			// the target of the entry BRA. Removing both that NOP and
			// the displacement word keeps the comparison aligned and
			// removes the NOP from every trip through the body.
			if (guard == 0x6000 && padded.Contains(end))
			{
				int pad = end - 2;
				if (_buffer.ReadWord(pad) != 0x4E71 ||
					HasAlignmentInRange(alignments, at + 1, end - 1) ||
					Enumerable.Range(at + 1, 3).Any(_buffer.HasLabelAt) ||
					_buffer.HasLabelAt(pad) || _buffer.HasLabelAt(pad + 1) ||
					_buffer.InstructionEffectOverrides.ContainsKey(at) ||
					_buffer.InstructionEffectOverrides.ContainsKey(pad) ||
					_buffer.AnalysisAnchors.Any(entry => entry.Value > at && entry.Value < at + 4 ||
						entry.Value > pad && entry.Value < end) ||
					_addresses.Count != 0 && (fixedEntries ??= new(_buffer, addendsOnly: true))
						.BlocksReplacement(at, end))
					continue;
				_buffer.WriteWord(at, guard | (end - body));
				removals.Add((at + 2, 2));
				removals.Add((pad, 2));
				padded.Remove(end);
				continue;
			}
			if (!padded.Contains(body) || HasAlignmentInRange(alignments, body + 1, end - 1)) continue;
			if (guard < 0x6200 || guard > 0x6F00 || (guard & 255) != 0 ||
				_buffer.ReadWord(at + 4) != 0x4E71 ||
				Enumerable.Range(at + 1, 5).Any(_buffer.HasLabelAt) ||
				_buffer.InstructionEffectOverrides.ContainsKey(at) ||
				_buffer.InstructionEffectOverrides.ContainsKey(at + 4) ||
				// The compiler's end-of-block marker follows the guard.
				// RemoveByteRanges clamps it to the new instruction end.
				_buffer.AnalysisAnchors.Any(entry => entry.Value > at && entry.Value < body &&
					!(entry.Value == at + 4 && entry.Key.StartsWith("method:", StringComparison.Ordinal) &&
					  entry.Key.Contains(":BB", StringComparison.Ordinal) &&
					  entry.Key.EndsWith(":end", StringComparison.Ordinal))) ||
				_addresses.Count != 0 && (entries ??= new(_buffer)).BlocksReplacement(at, body))
				continue;

			_buffer.WriteWord(at, guard | (end - body));
			removals.Add((at + 2, 4));
			padded.Remove(body);
		}
		if (removals.Count != 0)
		{
			_longAlignmentPaddingLabels.RemoveWhere(label => !padded.Contains(_labels[label]));
			_buffer.RemoveByteRanges(removals);
		}

		// Use only padding which survived every layout change. Doing
		// this before relaxation might require a second alignment word.
		if (_optimizeAlignedLoops && _longAlignmentPaddingLabels.Any(label =>
			_labels[label] + 6 <= (_buffer.DataStartOffset ?? Offset) &&
			(_buffer.ReadWord(_labels[label] + 2) & 0xFFF8) == 0x51C8))
			new M68kPeepholeOptimizer(this, _buffer, M68kCpuTarget.M68020, M68kClrPolicy.Auto, [])
				.PeelPaddedTransfers();
		MoveLoopPaddingOffBackedges();
		MovePaddingBeforePrologues();
	}

	// Keep an alignment word out of a straight-line method prologue.
	// A return in the previous method already skips this gap. Shift the
	// entry with its instructions, but leave the preceding end in place.
	private void MovePaddingBeforePrologues()
	{
		if (!_optimizeAlignedLoops || _longAlignmentPaddingLabels.Count == 0) return;
		foreach (var label in _longAlignmentPaddingLabels.ToArray())
		{
			int head = _labels[label], pad = head - 2;
			if (pad < 4 || head > (_buffer.DataStartOffset ?? Offset) ||
				_buffer.ReadWord(pad) != 0x4E71 || _buffer.HasLabelAt(pad) || _buffer.HasLabelAt(pad + 1) ||
				_buffer.InstructionEffectOverrides.ContainsKey(pad) ||
				_labels.MethodEndAtOrBefore(pad) is not int start || start < 2 || start >= pad ||
				_buffer.ReadWord(start - 2) != 0x4E75 || HasRequestedAlignmentInRange(start, head) ||
				HasReturnAddressInRange(start, head)) continue;
			if (!_labels.MethodEndLabelNames.Any(name => name.StartsWith("method:", StringComparison.Ordinal) &&
					_labels[name] >= head && _labels.TryGetValue(name[..^4], out int entry) && entry == start) ||
				_labels.Any(pair => Moves(pair.Value) && !(pair.Value == start &&
					pair.Key.StartsWith("method:", StringComparison.Ordinal)) &&
					!M68kPeepholeOptimizer.IsLocalMethodMarker(pair.Key))) continue;

			// A raw $4E75 extension word is not a return instruction.
			int prior = _labels.MethodEndAtOrBefore(start - 1) ?? 0;
			var previous = GetExecutableInstructionRange(prior, start);
			if (previous.Count == 0 || previous[^1] is not
				{ IsDecoded: true, Opcode: 0x4E75, Length: 2 } ret || ret.Offset != start - 2) continue;
			var prefix = GetExecutableInstructionRange(start, pad);
			if (prefix.Count == 0 || prefix[^1].Offset + prefix[^1].Length != pad ||
				prefix.Any(op => !IsPrologue(op))) continue;

			static bool IsPrologue(M68kEmittedInstruction op)
			{
				if (!op.IsDecoded || op.Kind != M68kInstructionKind.Normal) return false;
				// Single-word instructions have no PC-relative operands.
				// Allow MOVEM saves and MOVE/MOVEA/LEA from d16(SP).
				return op.Length == 2 || op.Length == 4 && (op.Opcode == 0x48E7 ||
					(op.Opcode & 0xF1FF) is 0x202F or 0x206F or 0x41EF);
			}

			// A forward BSR may already be at +126. No transfer or
			// PC-relative operand may need an extra displacement word.
			if (_pcRelative.Any(f => f.BriefIndexBias.HasValue || Moves(f.DisplacementOffset)) ||
				_relativeDataLongs.Any(f => f.Addend != 0) ||
				!RetainsFixupsAndAlignment(Place, name => Label(name, _labels[name]))) continue;
			_buffer.RotateCodeRanges(start, pad, head, Place, Label, Label);
			_longAlignmentPaddingLabels.Remove(label);

			bool Moves(int at) => at >= start && at < head;
			int Place(int at) => !Moves(at) ? at : at == pad ? start : at + 2;
			int Label(string name, int at) =>
				at == start && name.EndsWith(":end", StringComparison.Ordinal) ? start : Place(at);
		}
	}


	// Put a surviving alignment word after a forward BRA, before the
	// first instruction of the skipped body. Loop backedges then enter
	// the body after the NOP. The aligned header and all later offsets
	// stay fixed. A local selector can move with the body if both
	// ends of the branch shift together and no operand reads the PC.
	private void MoveLoopPaddingOffBackedges()
	{
		if (!_optimizeAlignedLoops || _longAlignmentPaddingLabels.Count == 0) return;
		M68kPeepholeOptimizer.AddressEntryBoundaryIndex? entries = null;
		foreach (var label in _longAlignmentPaddingLabels.ToArray())
		{
			int head = _labels[label], pad = head - 2;
			if (pad < 4 || head > (_buffer.DataStartOffset ?? Offset) ||
				_buffer.ReadWord(pad) != 0x4E71 || _buffer.HasLabelAt(pad) || _buffer.HasLabelAt(pad + 1) ||
				_buffer.InstructionEffectOverrides.ContainsKey(pad)) continue;
			int start = -1;
			foreach (var branch in _branches)
			{
				int at = branch.OpcodeOffset;
				if (at < pad - 68 || at >= pad - 2 || at < start) continue;
				int op = _buffer.ReadWord(at);
				if ((op & 0xFF00) == 0x6000 && _labels.TryGetValue(branch.Target, out int exit) && exit >= head)
					start = at + (op == 0x6000 ? 4 : 2);
			}
			if (start < 0 || start >= pad || !HasBranchToBody(start, pad) ||
				HasRequestedAlignmentInRange(start, head) || HasReturnAddressInRange(start, head) ||
				_addresses.Count != 0 && (entries ??= new(_buffer)).BlocksReplacement(start - 1, head) ||
				_labels.Any(pair => Moves(pair.Value) && !M68kPeepholeOptimizer.IsLocalMethodMarker(pair.Key)) ||
				_pcRelative.Any(f => MovedLabel(f.Target)) ||
				_relativeDataLongs.Any(f => f.Addend != 0 || MovedLabel(f.Target) || MovedLabel(f.Base)) ||
				_buffer.InstructionEffectOverrides.Keys.Any(Moves)) continue;
			var body = GetExecutableInstructionRange(start, pad);
			if (body.Count == 0 || body[^1].Offset + body[^1].Length != pad ||
				body.Any(op => !op.IsDecoded || !CanMove(op))) continue;

			bool CanMove(M68kEmittedInstruction op)
			{
				if (op.Kind == M68kInstructionKind.ConditionalBranch)
					return (op.Opcode & 0xF000) == 0x6000 && op.TargetOffset is int to &&
						to >= start && to < pad && body.Any(other => other.Offset == to);
				if (op.Kind != M68kInstructionKind.Normal) return false;
				if (op.Length == 2) return true;
				if (op.Length != 4 || _buffer.HasLabelAt(op.Offset + 2)) return false;
				if ((op.Opcode & 0xFFF8) is 0x0C00 or 0x0C40) return true; // CMPI.B/W #imm,Dn
				// A brief index on an address register is independent of PC.
				return (op.Opcode >> 12) is 1 or 2 or 3 && (op.ExtensionWord & 0x0100) == 0 &&
					((op.Opcode & 0x1F8) == 0x180 || (op.Opcode & 0x1F8) == 0x030);
			}

			_buffer.RotateCodeRanges(start, pad, head, Place, (_, at) => Place(at));
			_longAlignmentPaddingLabels.Remove(label);

			bool MovedLabel(string name) => !_labels.TryGetValue(name, out int at) || Moves(at);
			bool Moves(int at) => at >= start && at < head;
			int Place(int at) => Moves(at) ? at + 2 : at;
		}

		// Incoming branches from outside must get shorter. A forward short branch
		// at the displacement limit would otherwise need widening.
		bool HasBranchToBody(int start, int pad)
		{
			bool targeted = false;
			foreach (var branch in _branches)
			{
				if (!_labels.TryGetValue(branch.Target, out int to) || to < start || to >= pad) continue;
				if (branch.OpcodeOffset >= start && branch.OpcodeOffset < pad) continue;
				if (branch.OpcodeOffset < pad + 2) return false;
				targeted |= to == start;
			}
			return targeted;
		}
	}

	// Run after final placement, with no further reordering. The PC
	// points at the extension word. Removing the four-byte LEA brings
	// the table four bytes closer without changing loop alignment.
	private void CompactIndexedSwitchReads()
	{
		if (_buffer.DataStartOffset is not { } dataStart) return;
		for (int i = 0; i < _pcRelative.Count; i++)
		{
			var fixup = _pcRelative[i];
			if (fixup.BriefIndexBias.HasValue) continue;
			int at = fixup.DisplacementOffset - 2, end = at + 8;
			if (at < 0 || end > dataStart || !_labels.TryGetValue(fixup.Target, out int table) ||
				table < dataStart || table - 4 - fixup.DisplacementOffset > sbyte.MaxValue ||
				(_buffer.ReadWord(at) & 0xF1FF) != 0x41FA) continue;
			int scratch = _buffer.ReadWord(at) >> 9 & 7;
			int load = _buffer.ReadWord(at + 4), index = _buffer.ReadWord(at + 6);
			bool constant = _constantSwitchReads.TryGetValue(fixup.Target, out int bias) && scratch == 0 &&
				load is 0x1030 or 0x3030 or 0x2030 && index is 0 or 0x200 or 0x400;
			// In an indirect switch the indexed fetch itself replaces
			// the table base with the target. Preserve the JMP and its
			// symbolic successors, including any phi-copy edge blocks.
			bool indirect = scratch != 7 && load == (0x2070 | scratch << 9 | scratch) &&
				(index & 0x8BFF) == 0 && end + 2 <= dataStart && _buffer.ReadWord(end) == (0x4ED0 | scratch) &&
				TryGetInstructionEffects(end, out var jump) && jump.IndirectBranchTargets != null;
			if (!constant && !indirect ||
				_buffer.InstructionEffectOverrides.ContainsKey(at) || _buffer.InstructionEffectOverrides.ContainsKey(at + 4) ||
				HasReturnAddressInRange(at + 1, end) || HasRequestedAlignmentInRange(at + 1, end) ||
				Enumerable.Range(at + 1, 7).Any(_buffer.HasLabelAt) ||
				_addresses.Count != 0 && new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(_buffer)
					.BlocksReplacement(at, end)) continue;

			int Shift(int n) => n >= end ? n - 4 : n;
			if (_relativeDataLongs.Any(data => data.Narrow &&
				!data.FitsWord((long)Shift(_labels[data.Target]) - Shift(_labels[data.Base]) + data.Addend)))
				continue;
			int saving = 0;
			int compare = constant && bias != 0 && table + bias - 4 - fixup.DisplacementOffset <= sbyte.MaxValue
				? QuickSwitchBound(at, end, index, bias, out saving) : -1;
			_buffer.WriteWord(at, (load & 0xFFC0) | 0x3B); // (An,Dm.W) -> (PC,Dm.W)
			_buffer.WriteWord(at + 2, index);
			_pcRelative[i] = fixup with { BriefIndexBias = compare >= 0 ? bias : 0 };
			_buffer.RemoveBytes(at + 4, 4);
			dataStart -= 4;
			if (compare < 0) continue;
			_buffer.WriteWord(compare, 0x5180); // SUBQ.L #8,D0
			_buffer.RemoveBytes(compare + 2, saving);
			dataStart -= saving;
		}
	}

	// SUBQ.L reports the same unsigned bound as CMPI.L. For eight
	// entries the successful path now has D0.W in -8..-1. Index from
	// the table end when the load replaces D0 or sign-extends it. An
	// unsigned narrow result needs the high bits to stay zero.
	private int QuickSwitchBound(int at, int end, int index, int bias, out int saving)
	{
		int adds = index != 0 ? 0 : bias == 32 ? 2 : bias == 16 ? 1 : 0;
		int branch = at - 2 * adds - 2, compare = branch - 6;
		saving = 4;
		if (compare < 0 || _buffer.ReadWord(compare) != 0x0C80 || _buffer.ReadLong(compare + 2) != 8)
		{
			// The 68020 can lower CMPI to MOVEQ #8,Dn / CMP.L Dn,D0.
			// Releasing only one word must not disturb another alignment.
			compare = branch - 4;
			saving = 2;
			if (compare < 0 || (_buffer.ReadWord(compare) & 0xF1FF) != 0x7008 ||
				HasRequestedAlignmentInRange(end, Offset + 1) || _buffer.BssStartOffset.HasValue ||
				_buffer.WritableDataStartOffset < Offset) return -1;
			int scratch = _buffer.ReadWord(compare) >> 9 & 7;
			if (scratch == 0 || _buffer.ReadWord(compare + 2) != (0xB080 | scratch) ||
				!M68kInstructionDataflow.Analyze(this).TryGetFacts(compare + 2, out var facts) ||
				(facts.LiveDataAfter & (1 << scratch)) != 0 ||
				(facts.LiveConditionsAfter & M68kConditionCodeSet.Extend) != 0) return -1;
		}
		if ((_buffer.ReadWord(branch) & 0xFF00) != 0x6400 || !IsShortBranchOpcode(_buffer.ReadWord(branch)) ||
			!_branches.Any(b => b.OpcodeOffset == branch && _labels[b.Target] >= end) ||
			HasReturnAddressInRange(compare + 1, at + 1) || HasRequestedAlignmentInRange(compare + 1, at + 1) ||
			Enumerable.Range(compare + 1, at - compare).Any(_buffer.HasLabelAt) ||
			_buffer.InstructionEffectOverrides.Keys.Any(offset => offset >= compare && offset < at) ||
			_relativeDataLongs.Any(data => data.Narrow) ||
			_addresses.Count != 0 && new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(_buffer)
				.BlocksReplacement(compare, end)) return -1;
		for (int n = branch + 2; n < at; n += 2)
			if (_buffer.ReadWord(n) != 0xD040) return -1;
		return compare;
	}

	private void CompactSwitchTables()
	{
		if (_compactableSwitchTables.Count == 0) return;
		var removals = new List<(int Offset, int Count)>();
		var codeEnd = _buffer.DataStartOffset!.Value;
		var dataflow = M68kInstructionDataflow.Analyze(this);
		foreach (var table in _compactableSwitchTables)
		{
			var absolute = _addresses.FindIndex(reference => !reference.External && reference.Addend == 0 && reference.Target == table.Label);
			var relative = absolute >= 0 ? -1 : _pcRelative.FindIndex(reference => reference.Target == table.Label);
			if (absolute < 0 && relative < 0) continue;
			var operand = absolute >= 0 ? _addresses[absolute].Offset : _pcRelative[relative].DisplacementOffset;
			var lea = operand - 2;
			var load = operand + (absolute >= 0 ? 4 : 2);
			var jump = load + 4;
			var start = lea - 4;
			if (start < 0 || jump + 2 > codeEnd) continue;
			var leaOpcode = _buffer.ReadWord(lea);
			var scratch = (leaOpcode >> 9) & 7;
			var extension = _buffer.ReadWord(load + 2);
			var index = (extension >> 12) & 7;
			var add = 0xD080 | (index << 9) | index;
			if ((leaOpcode & 0xF1FF) != (absolute >= 0 ? 0x41F9 : 0x41FA) ||
				_buffer.ReadWord(start) != add || _buffer.ReadWord(start + 2) != add ||
				_buffer.ReadWord(load) != (0x2070 | (scratch << 9) | scratch) || extension != (index << 12) ||
				_buffer.ReadWord(jump) != (0x4ED0 | scratch)) continue;
			if (_labels.Values.Any(offset => offset > start && offset <= jump) ||
				_buffer.AnalysisAnchors.Values.Any(offset => offset > start && offset <= jump))
			{
				TryMakeSwitchTableRelative(table, load, scratch, codeEnd);
				continue;
			}
			// Check the final code: peepholes can reuse a value or flags that the
			// original register allocator considered dead at the switch.
			if (!dataflow.TryGetFacts(jump, out var facts)) continue;
			if ((facts.LiveDataAfter & (1 << index)) != 0 ||
				(facts.LiveAddressAfter & (1 << scratch)) != 0 || !facts.ConditionsAreDeadAfter)
			{
				TryMakeSwitchTableRelative(table, load, scratch, codeEnd);
				continue;
			}

			var basis = load + 2; // The new indexed JMP starts two bytes before the old JMP.
			if (table.Targets.Any(label => !_labels.TryGetValue(label, out var target) || target >= codeEnd ||
				target - basis is < short.MinValue or > short.MaxValue)) continue;

			var position = _labels[table.Label];
			var end = position + 4 * table.Targets.Count;
			// Retain the original total instruction width and only shrink data.
			// Move the LEA into the redundant second ADD and move its fixup too.
			_buffer.WriteWord(lea - 2, leaOpcode);
			_buffer.WriteWord(lea, 0);
			if (absolute >= 0)
			{
				_buffer.WriteWord(operand, 0);
				_addresses[absolute] = _addresses[absolute] with { Offset = operand - 2 };
			}
			else _pcRelative[relative] = _pcRelative[relative] with { DisplacementOffset = operand - 2 };
			_buffer.WriteWord(load - 2, 0x3030 | (index << 9) | scratch); // MOVE.W (An,Dn.W),Dn
			_buffer.WriteWord(load, extension);
			_buffer.WriteWord(basis, 0x4EFB); // JMP -2(PC,Dn.W), based at the opcode.
			_buffer.WriteWord(jump, extension | 0xFE);
			if (_buffer.InstructionEffectOverrides.Remove(jump, out var effects))
				SetInstructionEffects(basis, effects with { UsesData = (ushort)(1 << index), UsesAddress = 0 });

			var jumpLabel = table.Label + ":jump";
			_labels.Add(jumpLabel, basis);
			_addresses.RemoveAll(reference => reference.Offset >= position && reference.Offset < end);
			var compactCount = table.Targets.Count & ~1;
			for (var indexInTable = 0; indexInTable < table.Targets.Count; indexInTable++)
			{
				var itemOffset = position + indexInTable * 4;
				var itemLabel = $"relative-data:{_relativeDataLongs.Count}";
				_labels.Add(itemLabel, itemOffset);
				_relativeDataLongs.Add(new(itemLabel, table.Targets[indexInTable], jumpLabel, true, 0));
				// Pad an odd table to preserve four-byte alignment of later data.
				if (indexInTable < compactCount) removals.Add((itemOffset + 2, 2));
			}
		}
		_compactableSwitchTables.Clear();
		_buffer.RemoveByteRanges(removals);
	}

	// A word Bcc costs 12 cycles when not taken on the 68000. For a
	// likely loop continuation, B!cc.s over BRA.w costs 10 cycles instead.
	// Do this after relaxation: short Bcc already has the faster 8-cycle
	// fallthrough, and growing it would be counterproductive.
	private void OptimizeWordBranchFallthroughs()
	{
		// Insertion must not disturb requested loop alignment.
		if (_longAlignmentLabels.Count != 0) return;
		for (var index = 0; index < _branches.Count; index++)
		{
			var branch = _branches[index];
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			if (!branch.PreferFastFallthrough || !IsWordBranchOpcode(opcode) ||
				(opcode & 0xF000) != 0x6000 || (opcode & 0x0E00) == 0 ||
				!CanInsertFastFallthrough(branch)) continue;

			var position = branch.OpcodeOffset + 2;
			_buffer.InsertBytes(position, 2, shiftBoundaryLabels: true, shiftBoundaryAnchors: true);
			_buffer.WriteWord(branch.OpcodeOffset, (opcode ^ 0x0100) | 4);
			_buffer.WriteWord(position, 0x6000); // BRA.w to the original target.
			var skipLabel = $"fast-fallthrough:{branch.OpcodeOffset}";
			while (_labels.ContainsKey(skipLabel)) skipLabel += ":";
			_labels.Add(skipLabel, branch.OpcodeOffset + 6);
			_branches[index] = branch with
			{
				OpcodeOffset = position,
				CanRelaxToShort = false,
				PreferFastFallthrough = false
			};
			_branches.Add(new BranchFixup(branch.OpcodeOffset, skipLabel, CanRelaxToShort: false));
		}
	}

	private bool CanInsertFastFallthrough(BranchFixup candidate)
	{
		var position = candidate.OpcodeOffset + 2;
		if (_buffer.HasLabelAt(position) || _addresses.Count != 0 &&
			new M68kPeepholeOptimizer.AddressEntryBoundaryIndex(_buffer, addendsOnly: true)
				.BlocksReplacement(candidate.OpcodeOffset, position + 2)) return false;
		int Shift(int offset) => offset >= position ? offset + 2 : offset;
		foreach (var branch in _branches)
		{
			if (!_labels.TryGetValue(branch.Target, out var target)) return false;
			var source = branch == candidate ? position : Shift(branch.OpcodeOffset);
			var displacement = Shift(target) - (source + 2);
			var opcode = _buffer.ReadWord(branch.OpcodeOffset);
			if (branch != candidate && IsShortBranchOpcode(opcode))
			{
				if (displacement is < sbyte.MinValue or > sbyte.MaxValue || displacement == 0)
					return false;
			}
			else if (displacement is < short.MinValue or > short.MaxValue) return false;
		}
		foreach (var fixup in _pcRelative)
		{
			if (!_labels.TryGetValue(fixup.Target, out var target)) return false;
			var displacement = Shift(target) - Shift(fixup.DisplacementOffset);
			if (displacement is < short.MinValue or > short.MaxValue) return false;
		}
		foreach (var fixup in _relativeDataLongs)
		{
			if (!fixup.Narrow) continue;
			var displacement = (long)Shift(_labels[fixup.Target]) - Shift(_labels[fixup.Base]) + fixup.Addend;
			if (!fixup.FitsWord(displacement)) return false;
		}
		return true;
	}

	private void EnsureBssLongAlignment()
	{
		if (_buffer.BssStartOffset is not { } bssStart || (bssStart & 3) == 0)
		{
			return;
		}

		var padding = 4 - (bssStart & 3);
		var labelsAtBoundary = _labels.Keys
			.Where(label => _labels[label] == bssStart)
			.ToArray();
		var anchorsAtBoundary = _buffer.AnalysisAnchors.Keys
			.Where(anchor => _buffer.AnalysisAnchors[anchor] == bssStart)
			.ToArray();
		_buffer.InsertBytes(bssStart, padding);
		foreach (var label in labelsAtBoundary)
		{
			_labels[label] += padding;
		}
		foreach (var anchor in anchorsAtBoundary)
		{
			_buffer.AnalysisAnchors[anchor] += padding;
		}
	}

	public string RenderAssembly(M68kCpuTarget cpu)
	{
		RelaxFinalLayout();
		CompactPaddedGuards();
		CompactGuardPairs();
		var output = new StringBuilder();
		output.AppendLine(cpu switch
		{
			M68kCpuTarget.M68000 => "\tmc68000",
			M68kCpuTarget.M68020 => "\tmc68020",
			M68kCpuTarget.M68040 => "\tmc68040",
			M68kCpuTarget.M68060 => "\tmc68060",
			_ => throw new ArgumentOutOfRangeException(nameof(cpu))
		});
		output.AppendLine("\tsection\trom_code,code");

		foreach (var target in _addresses
			.Where(static fixup => fixup.External)
			.Select(static fixup => fixup.Target)
			.Distinct(StringComparer.Ordinal)
			.OrderBy(static target => target, StringComparer.Ordinal))
		{
			output.AppendLine($"\txref\t{AssemblySymbol(target)}");
		}
		output.AppendLine();

		var referencedLabels = new HashSet<string>(
			_branches.Select(static fixup => fixup.Target)
				.Concat(_pcRelative.Select(static fixup => fixup.Target))
				.Concat(_addresses.Where(static fixup => !fixup.External).Select(static fixup => fixup.Target)),
			StringComparer.Ordinal);
		var displayLabels = BuildDisplayLabelMap(referencedLabels);
		var labelsByOffset = _labels
			.Where(item => ShouldRenderLabel(item.Key, referencedLabels, displayLabels))
			.GroupBy(static item => item.Value)
			.ToDictionary(
				static group => group.Key,
				static group => group.Select(item => item.Key).OrderBy(item => item, StringComparer.Ordinal).ToArray());
		var addressesByOffset = _addresses.ToDictionary(static fixup => fixup.Offset);
		var branchesByOffset = _branches.ToDictionary(static fixup => fixup.OpcodeOffset);
		var pcRelativeByOffset = _pcRelative.ToDictionary(static fixup => fixup.DisplacementOffset);
		var currentSection = "rom_code";
		for (var offset = 0; offset < _bytes.Count;)
		{
			var requiredSection = GetAssemblySection(offset);
			if (!string.Equals(currentSection, requiredSection.Name, StringComparison.Ordinal))
			{
				output.AppendLine();
				output.AppendLine($"\tsection\t{requiredSection.Name},{requiredSection.Attribute}");
				currentSection = requiredSection.Name;
			}

			if (labelsByOffset.TryGetValue(offset, out var labels))
			{
				foreach (var label in labels)
				{
					output.AppendLine($"{AssemblySymbol(label)}:");
				}
			}

			if (requiredSection.Name == "ram_bss")
			{
				var nextLabelOffset = labelsByOffset.Keys
					.Where(labelOffset => labelOffset > offset)
					.DefaultIfEmpty(_bytes.Count)
					.Min();
				if (_bytes.Skip(offset).Take(nextLabelOffset - offset).Any(static value => value != 0))
				{
					throw new InvalidOperationException("BSS section contains initialized bytes.");
				}
				output.AppendLine($"\tds.b\t{nextLabelOffset - offset}");
				offset = nextLabelOffset;
			}
			else if (requiredSection.Name == "rom_code" && TryRenderInstruction(
				offset,
				displayLabels,
				addressesByOffset,
				branchesByOffset,
				pcRelativeByOffset,
				out var instruction,
				out var instructionLength))
			{
				output.AppendLine($"\t{instruction}");
				offset += instructionLength;
			}
			else if (addressesByOffset.TryGetValue(offset, out var address))
			{
				var symbol = AssemblySymbol(DisplayLabel(address.Target, displayLabels));
				var expression = address.Addend switch
				{
					> 0 => $"{symbol}+{address.Addend}",
					< 0 => $"{symbol}{address.Addend}",
					_ => symbol
				};
				output.AppendLine($"\tdc.l\t{expression}");
				offset += 4;
			}
			else if ((offset & 1) == 0 && offset + 1 < _bytes.Count &&
				!labelsByOffset.ContainsKey(offset + 1) && GetAssemblySection(offset + 1).Name == currentSection)
			{
				var word = (ushort)((_bytes[offset] << 8) | _bytes[offset + 1]);
				output.AppendLine($"\tdc.w\t${word:X4}");
				offset += 2;
			}
			else
			{
				output.AppendLine($"\tdc.b\t${_bytes[offset]:X2}");
				offset++;
			}
		}

		if (labelsByOffset.TryGetValue(_bytes.Count, out var endLabels))
		{
			foreach (var label in endLabels)
			{
				output.AppendLine($"{AssemblySymbol(label)}:");
			}
		}

		// Assembly is a reproducible text artifact. Keep its line endings stable
		// across build hosts rather than inheriting the host operating system.
		return output.ToString().ReplaceLineEndings("\r\n");
	}

	private (string Name, string Attribute) GetAssemblySection(int offset)
	{
		if (_buffer.BssStartOffset is { } bssStart && offset >= bssStart)
		{
			return ("ram_bss", "bss");
		}
		if (_buffer.WritableDataStartOffset is { } writableDataStart &&
			offset >= writableDataStart)
		{
			return ("ram_data", "data");
		}
		if (_buffer.DataStartOffset is { } dataStart && offset >= dataStart)
		{
			return ("rom_rodata", "data");
		}
		return ("rom_code", "code");
	}

	private bool TryRenderInstruction(
		int offset,
		IReadOnlyDictionary<string, string> displayLabels,
		IReadOnlyDictionary<int, AddressFixup> addresses,
		IReadOnlyDictionary<int, BranchFixup> branches,
		IReadOnlyDictionary<int, PcRelativeFixup> pcRelative,
		out string instruction,
		out int length)
		=> TryProcessInstruction(offset, displayLabels, addresses, branches, pcRelative,
			out instruction, out length, renderText: true);

	// Rendering and analysis share recognition, family precedence and operand
	// validation. Analysis requests structure without constructing assembly text.
	private bool TryProcessInstruction(
		int offset,
		IReadOnlyDictionary<string, string> displayLabels,
		IReadOnlyDictionary<int, AddressFixup> addresses,
		IReadOnlyDictionary<int, BranchFixup> branches,
		IReadOnlyDictionary<int, PcRelativeFixup> pcRelative,
		out string instruction,
		out int length,
		bool renderText)
	{
		if (offset + 1 >= _bytes.Count)
		{
			instruction = string.Empty;
			length = 2;
			return false;
		}

		var context = new InstructionRenderContext(
			offset,
			(ushort)((_bytes[offset] << 8) | _bytes[offset + 1]),
			displayLabels,
			addresses,
			branches,
			pcRelative,
			renderText);
		if (TryRenderMove16(context, out var rendered) ||
			TryRenderControlFlow(context, out rendered) ||
			TryRenderFpu(context, out rendered) ||
			TryRenderFixupOperand(context, out rendered) ||
			TryRenderMove(context, out rendered) ||
			TryRenderMovem(context, out rendered) ||
			TryRenderRegisterArithmetic(context, out rendered) ||
			TryRenderMemoryDestinationArithmetic(context, out rendered) ||
			TryRenderSimpleInstruction(context.Opcode, out rendered, renderText) ||
			TryRenderImmediateInstruction(context.Offset, context.Opcode, out rendered, renderText) ||
			TryRenderUnaryMemory(context, out rendered) ||
			TryRenderQuickMemoryArithmetic(context, out rendered) ||
			TryRenderLea(context, out rendered) ||
			TryRenderDisplacementInstruction(context.Offset, context.Opcode, out rendered, renderText) ||
			TryRenderGeneratedArithmetic(context, out rendered))
		{
			if (!CrossesInstructionBoundary(offset, rendered.Length, branches))
			{
				instruction = rendered.Text;
				length = rendered.Length;
				return true;
			}
		}

		instruction = string.Empty;
		length = 2;
		return false;
	}

	// Padding at the end of code can resemble an immediate operation.
	// Never consume the next section as its operand. A branch fixup also
	// names a boundary after an unsupported word in the instruction stream.
	private bool CrossesInstructionBoundary(int offset, int length, IReadOnlyDictionary<int, BranchFixup> branches)
	{
		if (Inside(_buffer.DataStartOffset) || Inside(_buffer.WritableDataStartOffset) ||
			Inside(_buffer.BssStartOffset)) return true;
		if (length <= 2 || branches.Count == 0) return false;
		for (int n = 2; n < length; n += 2)
			if (branches.ContainsKey(offset + n)) return true;
		return false;

		bool Inside(int? start) => start is { } at && offset < at && at < offset + length;
	}

	private bool TryRenderMove16(
		InstructionRenderContext context,
		out RenderedInstruction rendered)
	{
		if ((context.Opcode & 0xFFF8) != 0xF620 ||
			context.Offset + 3 >= _bytes.Count)
		{
			rendered = default;
			return false;
		}

		var extension = (ushort)((_bytes[context.Offset + 2] << 8) |
			_bytes[context.Offset + 3]);
		var sourceRegister = context.Opcode & 7;
		var destinationRegister = (extension >> 12) & 7;
		rendered = new RenderedInstruction(
			(context.RenderText ? $"move16\t(a{sourceRegister})+,(a{destinationRegister})+" : string.Empty),
			4);
		return true;
	}

	private bool TryRenderFpu(
		InstructionRenderContext context,
		out RenderedInstruction rendered)
	{
		if (context.Opcode == 0xF280 && context.Offset + 3 < _bytes.Count &&
			_bytes[context.Offset + 2] == 0 && _bytes[context.Offset + 3] == 0)
		{
			rendered = new(context.RenderText ? "fnop" : string.Empty, 4);
			return true;
		}
		if ((context.Opcode & 0xFFC0) != 0xF200 ||
			context.Offset + 3 >= _bytes.Count)
		{
			rendered = default;
			return false;
		}

		var extension = (ushort)((_bytes[context.Offset + 2] << 8) |
			_bytes[context.Offset + 3]);
		var mode = (context.Opcode >> 3) & 7;
		var register = context.Opcode & 7;
		var transfer = extension & 0x6000;
		if (transfer is 0x4000 or 0x6000)
		{
			var format = (extension >> 10) & 7;
			var suffix = format switch { 1 => "s", 5 => "d", _ => "l" };
			var fp = (extension >> 7) & 7;
			var ea = mode == 0
				? (context.RenderText ? $"d{register}" : string.Empty)
				: mode == 2 && register == 7
					? "(a7)"
					: mode == 5 && register == 7 && context.Offset + 5 < _bytes.Count
						? (context.RenderText ? $"{unchecked((short)((_bytes[context.Offset + 4] << 8) | _bytes[context.Offset + 5]))}(a7)" : string.Empty)
						: null;
			if (ea is null)
			{
				rendered = default;
				return false;
			}
			rendered = new RenderedInstruction(
				transfer == 0x4000
					? (context.RenderText ? $"fmove.{suffix}\t{ea},fp{fp}" : string.Empty)
					: (context.RenderText ? $"fmove.{suffix}\tfp{fp},{ea}" : string.Empty),
				mode == 5 ? 6 : 4);
			return true;
		}

		var source = (extension >> 10) & 7;
		var destination = (extension >> 7) & 7;
		var mnemonic = (extension & 0x7F) switch
		{
			0x00 => "fmove.x",
			0x03 => "fintrz.x",
			0x04 => "fsqrt.x",
			0x18 => "fabs.x",
			0x1A => "fneg.x",
			0x20 => "fdiv.x",
			0x22 => "fadd.x",
			0x23 => "fmul.x",
			0x28 => "fsub.x",
			0x38 => "fcmp.x",
			0x3A => "ftst.x",
			_ => null
		};
		if (mnemonic is null)
		{
			rendered = default;
			return false;
		}
		rendered = new RenderedInstruction(
			(context.RenderText ? $"{mnemonic}\tfp{source},fp{destination}" : string.Empty),
			4);
		return true;
	}

	private bool TryRenderControlFlow(
		in InstructionRenderContext context,
		out RenderedInstruction instruction)
	{
		if (context.Branches.TryGetValue(context.Offset, out var branch))
		{
			var target = context.RenderText
				? AssemblySymbol(DisplayLabel(branch.Target, context.DisplayLabels)) : string.Empty;
			if ((context.Opcode & 0xF0F8) == 0x50C8)
			{
				var cc = (M68kCondition)((context.Opcode >> 8) & 15);
				var db = cc switch
				{
					M68kCondition.False => "dbra",
					M68kCondition.True => "dbt",
					_ => "d" + ConditionMnemonic(cc)
				};
				instruction = new((context.RenderText ? $"{db}\td{context.Opcode & 7},{target}" : string.Empty), 4);
				return true;
			}

			if ((context.Opcode & 0xFF00) == 0x6100)
			{
				instruction = new((context.RenderText ? $"bsr.{(IsShortBranchOpcode(context.Opcode) ? 's' : 'w')}\t{target}" : string.Empty),
					IsShortBranchOpcode(context.Opcode) ? 2 : 4);
				return true;
			}

			var condition = (M68kCondition)((context.Opcode >> 8) & 0x0F);
			var suffix = IsShortBranchOpcode(context.Opcode) ? 's' : 'w';
			// Retain unsupported-condition rejection even when text is omitted.
			var mnemonic = condition == M68kCondition.True ? "bra" : ConditionMnemonic(condition);
			instruction = new(context.RenderText ? $"{mnemonic}.{suffix}\t{target}" : string.Empty,
				IsShortBranchOpcode(context.Opcode) ? 2 : 4);
			return true;
		}

		if (context.Opcode == 0x4EB9 && context.Addresses.TryGetValue(context.Offset + 2, out var call))
		{
			instruction = new((context.RenderText ? $"jsr\t{AssemblySymbol(DisplayLabel(call.Target, context.DisplayLabels))}" : string.Empty), 6);
			return true;
		}

		if (context.Opcode == 0x4EF9 && context.Addresses.TryGetValue(context.Offset + 2, out var jump))
		{
			instruction = new((context.RenderText ? $"jmp\t{AssemblySymbol(DisplayLabel(jump.Target, context.DisplayLabels))}" : string.Empty), 6);
			return true;
		}
		if (context.Opcode == 0x4EFB && TryReadWord(context.Offset + 2, out var extension) &&
			(extension & 0x0100) == 0 && TryDecodeEffectiveAddress(context.Offset + 2, 7, 3, 4,
			out var indexedTarget, context.RenderText))
		{
			instruction = new(context.RenderText ? $"jmp\t{indexedTarget.Text}" : string.Empty, 4);
			return true;
		}

		if (context.Opcode == 0x4878 && TryReadWord(context.Offset + 2, out var absoluteWord))
		{
			instruction = new((context.RenderText ? $"pea\t${absoluteWord:X4}.w" : string.Empty), 4);
			return true;
		}

		instruction = default;
		return false;
	}

	private static string BriefIndex(string basis, ushort extension)
	{
		int scale = 1 << ((extension >> 9) & 3);
		return "(" + basis + "," + ((extension & 0x8000) != 0 ? "a" : "d") +
			((extension >> 12) & 7) + "." + ((extension & 0x0800) != 0 ? "l" : "w") +
			(scale == 1 ? "" : "*" + scale) + ")";
	}

	private bool TryRenderFixupOperand(
		in InstructionRenderContext context,
		out RenderedInstruction instruction)
	{
		var opcode = context.Opcode;
		var offset = context.Offset;
		var labels = context.DisplayLabels;
		var renderText = context.RenderText;
		if ((opcode is 0x103B or 0x303B or 0x203B || (opcode & 0xF1FF) == 0x207B) &&
			context.PcRelative.TryGetValue(offset + 2, out var indexed) && indexed.BriefIndexBias is int addend)
		{
			bool address = (opcode & 0xF1FF) == 0x207B;
			string op = address ? "movea.l" : opcode == 0x103B ? "move.b" : opcode == 0x303B ? "move.w" : "move.l";
			string dest = address ? "a" + (opcode >> 9 & 7) : "d0";
			string suffix = addend == 0 ? "" : "+" + addend;
			instruction = new(renderText ? $"{op}\t{AssemblySymbol(DisplayLabel(indexed.Target, labels))}{suffix}" +
				BriefIndex("pc", _buffer.ReadWord(offset + 2)) + "," + dest : string.Empty, 4);
			return true;
		}
		if ((opcode & 0xF1FF) == 0x203A &&
			context.PcRelative.TryGetValue(offset + 2, out var pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"move.l\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc),d{(opcode >> 9) & 7}" : string.Empty),
				4);
			return true;
		}
		if ((opcode & 0xF1FF) == 0x207A &&
			context.PcRelative.TryGetValue(offset + 2, out pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"movea.l\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc),a{(opcode >> 9) & 7}" : string.Empty), 4);
			return true;
		}
		if ((opcode & 0xF1FF) == 0x41FA &&
			context.PcRelative.TryGetValue(offset + 2, out pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"lea\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc),a{(opcode >> 9) & 7}" : string.Empty), 4);
			return true;
		}
		if (opcode == 0x2F3A &&
			context.PcRelative.TryGetValue(offset + 2, out pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"move.l\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc),-(a7)" : string.Empty),
				4);
			return true;
		}
		if (opcode == 0x487A &&
			context.PcRelative.TryGetValue(offset + 2, out pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"pea\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc)" : string.Empty),
				4);
			return true;
		}
		if (LongMemoryArithmeticMnemonic(opcode) is { } pcRelativeMnemonic &&
			(opcode & 0x003F) == 0x003A &&
			context.PcRelative.TryGetValue(offset + 2, out pcRelativeOperand))
		{
			instruction = new(
				(context.RenderText ? $"{pcRelativeMnemonic}\t{AssemblySymbol(DisplayLabel(pcRelativeOperand.Target, context.DisplayLabels))}(pc),d{(opcode >> 9) & 7}" : string.Empty),
				4);
			return true;
		}

		if (opcode == 0x23EF && TryReadWord(offset + 2, out var frameSourceDisplacement) &&
			context.Addresses.TryGetValue(offset + 4, out var frameToAddress))
		{
			instruction = new((context.RenderText ? $"move.l\t{unchecked((short)frameSourceDisplacement)}(a7),{Symbol(frameToAddress)}" : string.Empty), 8);
			return true;
		}
		if (opcode == 0x23F8 && TryReadWord(offset + 2, out var absoluteWordSource) &&
			context.Addresses.TryGetValue(offset + 4, out var wordMemoryToAddress))
		{
			instruction = new((context.RenderText ? $"move.l\t${absoluteWordSource:X4}.w,{Symbol(wordMemoryToAddress)}" : string.Empty), 8);
			return true;
		}
		if (opcode == 0x23F9 && TryReadLong(offset + 2, out var absoluteLongSource) &&
			context.Addresses.TryGetValue(offset + 6, out var longMemoryToAddress))
		{
			instruction = new((context.RenderText ? $"move.l\t${absoluteLongSource:X8},{Symbol(longMemoryToAddress)}" : string.Empty), 10);
			return true;
		}
		if (opcode == 0x13FC && TryReadWord(offset + 2, out var byteImmediate) &&
			context.Addresses.TryGetValue(offset + 4, out var immediateToByteMemory))
		{
			instruction = new(context.RenderText ? $"move.b\t#${(byte)byteImmediate:X2},{Symbol(immediateToByteMemory)}" : string.Empty, 8);
			return true;
		}
		if (opcode == 0x23FC && TryReadLong(offset + 2, out var absoluteLongImmediate) &&
			context.Addresses.TryGetValue(offset + 6, out var immediateToLongMemory))
		{
			instruction = new((context.RenderText ? $"move.l\t#${absoluteLongImmediate:X8},{Symbol(immediateToLongMemory)}" : string.Empty), 10);
			return true;
		}

		if (context.Addresses.TryGetValue(offset + 2, out var addressOperand))
		{
			if (TryGetLongMemoryDestinationArithmetic(
					opcode,
					out var destinationArithmeticMnemonic,
					out var destinationArithmeticSource, context.RenderText) &&
				(opcode & 0x003F) == 0x0039)
			{
				instruction = new(
					(context.RenderText ? $"{destinationArithmeticMnemonic}\t{destinationArithmeticSource},{Symbol(addressOperand)}" : string.Empty),
					6);
				return true;
			}

			if (LongMemoryArithmeticMnemonic(opcode) is { } addressArithmeticMnemonic &&
				(opcode & 0x003F) == 0x0039)
			{
				instruction = new(
					(context.RenderText ? $"{addressArithmeticMnemonic}\t{Symbol(addressOperand)},d{(opcode >> 9) & 7}" : string.Empty),
					6);
				return true;
			}

			if ((opcode & 0xF1FF) == 0x217C && TryReadWord(offset + 6, out var displacement))
			{
				instruction = new((context.RenderText ? $"move.l\t#{Symbol(addressOperand)},{unchecked((short)displacement)}(a{(opcode >> 9) & 7})" : string.Empty), 8);
				return true;
			}

			var target = Symbol(addressOperand);
			var text = opcode switch
			{
				0x2EBC => (context.RenderText ? $"move.l\t#{target},(a7)" : string.Empty),
				_ when (opcode & 0xF1FF) == 0x20BC =>
					(context.RenderText ? $"move.l\t#{target},(a{(opcode >> 9) & 7})" : string.Empty),
				0x2F3C => (context.RenderText ? $"move.l\t#{target},-(a7)" : string.Empty),
				0x2F39 => (context.RenderText ? $"move.l\t{target},-(a7)" : string.Empty),
				0x23DF => (context.RenderText ? $"move.l\t(a7)+,{target}" : string.Empty),
				_ when (opcode & 0xFFF8) == 0x23D0 => (context.RenderText ? $"move.l\t(a{opcode & 7}),{target}" : string.Empty),
				0x4A39 => (context.RenderText ? $"tst.b\t{target}" : string.Empty),
				0x50F9 => (context.RenderText ? $"st\t{target}" : string.Empty),
				0x42B9 => (context.RenderText ? $"clr.l\t{target}" : string.Empty),
				0x4879 => (context.RenderText ? $"pea\t{target}" : string.Empty),
				0x2C79 => (context.RenderText ? $"movea.l\t{target},a6" : string.Empty),
				_ when (opcode & 0xF1FF) == 0x2039 => (context.RenderText ? $"move.l\t{target},d{(opcode >> 9) & 7}" : string.Empty),
				_ when (opcode & 0xF1FF) == 0x2079 => (context.RenderText ? $"movea.l\t{target},a{(opcode >> 9) & 7}" : string.Empty),
				_ when (opcode & 0xFFF8) == 0x23C0 => (context.RenderText ? $"move.l\td{opcode & 7},{target}" : string.Empty),
				_ when (opcode & 0xFFF8) == 0x23C8 => (context.RenderText ? $"move.l\ta{opcode & 7},{target}" : string.Empty),
				_ when (opcode & 0xF1FF) == 0x203C => (context.RenderText ? $"move.l\t#{target},d{(opcode >> 9) & 7}" : string.Empty),
				_ when (opcode & 0xF1FF) == 0x207C => (context.RenderText ? $"movea.l\t#{target},a{(opcode >> 9) & 7}" : string.Empty),
				_ when (opcode & 0xF1FF) == 0xB0BC => (context.RenderText ? $"cmp.l\t#{target},d{(opcode >> 9) & 7}" : string.Empty),
				_ when (opcode & 0xF1FF) == 0xB1FC => (context.RenderText ? $"cmpa.l\t#{target},a{(opcode >> 9) & 7}" : string.Empty),
				_ => null
			};
			if (text is not null)
			{
				instruction = new(text, 6);
				return true;
			}
		}

		if ((opcode & 0xF1FF) == 0x217C && TryReadLong(offset + 2, out var immediate) &&
			TryReadWord(offset + 6, out var immediateDisplacement))
		{
			instruction = new((context.RenderText ? $"move.l\t#${immediate:X8},{unchecked((short)immediateDisplacement)}(a{(opcode >> 9) & 7})" : string.Empty), 8);
			return true;
		}

		instruction = default;
		return false;

		string Symbol(AddressFixup fixup) =>
			renderText ? AssemblySymbol(DisplayLabel(fixup.Target, labels)) : string.Empty;
	}

	private bool TryRenderMove(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		if (TryRenderMove(context.Offset, context.Opcode, out var text, out var length, context.RenderText))
		{
			instruction = new(text, length);
			return true;
		}
		instruction = default;
		return false;
	}

	private bool TryRenderMovem(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		var isStore = (context.Opcode & 0xFFC0) == 0x48C0;
		var isLoad = (context.Opcode & 0xFFC0) == 0x4CC0;
		if ((isStore || isLoad) &&
			TryReadWord(context.Offset + 2, out var registerMask) &&
			TryDecodeEffectiveAddress(
				context.Offset + 4,
				(context.Opcode >> 3) & 7,
				context.Opcode & 7,
				4,
				out var memory, context.RenderText) &&
			memory.Kind == M68kOperandKind.Memory)
		{
			var predecrement = isStore && ((context.Opcode >> 3) & 7) == 4;
			var registers = context.RenderText ? MovemRegisterList(registerMask, predecrement) : string.Empty;
			instruction = new(
				isStore
					? (context.RenderText ? $"movem.l\t{registers},{memory.Text}" : string.Empty)
					: (context.RenderText ? $"movem.l\t{memory.Text},{registers}" : string.Empty),
				4 + memory.ExtensionBytes);
			return true;
		}

		instruction = default;
		return false;
	}

	private static bool TryRenderSimpleInstruction(ushort opcode, out RenderedInstruction instruction, bool renderText)
	{
		string text;
		if (TryRenderSimpleInstruction(opcode, out text, renderText))
		{
			instruction = new(text, 2);
			return true;
		}
		instruction = default;
		return false;
	}

	private bool TryRenderImmediateInstruction(int offset, ushort opcode, out RenderedInstruction instruction, bool renderText)
	{
		if (TryRenderImmediateInstruction(offset, opcode, out var text, out var length, renderText))
		{
			instruction = new(text, length);
			return true;
		}
		instruction = default;
		return false;
	}

	private bool TryRenderUnaryMemory(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		var opcode = context.Opcode;
		var size = (opcode >> 6) & 3;
		var mode = (opcode >> 3) & 7;
		var operation = (opcode & 0xFF00) switch
		{
			0x4200 => "clr",
			0x4400 => "neg",
			0x4600 => "not",
			0x4A00 => "tst",
			_ => null
		};
		// The displacement or absolute address can itself look like
		// an opcode. Keep it attached to the unary memory instruction.
		if (operation is not null && size < 3 &&
			(mode is >= 2 and <= 5 || mode == 7 && (opcode & 7) <= 1 ||
			 mode == 6 && TryReadWord(context.Offset + 2, out var index) && (index & 0x0100) == 0) &&
			TryDecodeEffectiveAddress(context.Offset + 2, mode, opcode & 7, 1 << size,
				out var memory, context.RenderText))
		{
			instruction = new(context.RenderText ? $"{operation}.{"bwl"[size]}\t{memory.Text}" : string.Empty,
				2 + memory.ExtensionBytes);
			return true;
		}

		instruction = default;
		return false;
	}

	private bool TryRenderQuickMemoryArithmetic(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		var opcode = context.Opcode;
		var size = (opcode >> 6) & 3;
		var mode = (opcode >> 3) & 7;
		if ((opcode & 0xF000) == 0x5000 && size != 3 &&
			(mode is >= 2 and <= 6 || mode == 7 && (opcode & 7) <= 1) &&
			TryDecodeEffectiveAddress(context.Offset + 2, mode, opcode & 7, 1 << size,
				out var memory, context.RenderText))
		{
			instruction = new(context.RenderText ?
				$"{((opcode & 0x100) == 0 ? "addq" : "subq")}.{(size == 0 ? "b" : size == 1 ? "w" : "l")}\t#{QuickCount(opcode)},{memory.Text}"
				: string.Empty, 2 + memory.ExtensionBytes);
			return true;
		}

		instruction = default;
		return false;
	}

	private bool TryRenderLea(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		if ((context.Opcode & 0xF1C0) == 0x41C0 &&
			TryDecodeEffectiveAddress(
				context.Offset + 2,
				(context.Opcode >> 3) & 7,
				context.Opcode & 7,
				4,
				out var source, context.RenderText) &&
			source.Kind == M68kOperandKind.Memory)
		{
			instruction = new(
				(context.RenderText ? $"lea\t{source.Text},a{(context.Opcode >> 9) & 7}" : string.Empty),
				2 + source.ExtensionBytes);
			return true;
		}

		instruction = default;
		return false;
	}

	private bool TryRenderRegisterArithmetic(
		in InstructionRenderContext context,
		out RenderedInstruction instruction)
	{
		var mode = (context.Opcode >> 3) & 7;
		var addressOp = mode <= 6 ? (context.Opcode & 0xF1C0) switch
		{
			0xD0C0 => "adda.w", 0x90C0 => "suba.w", 0xB0C0 => "cmpa.w",
			0xD1C0 => "adda.l", 0x91C0 => "suba.l", 0xB1C0 => "cmpa.l",
			_ => null
		} : null;
		var wordAddress = addressOp != null && (context.Opcode & 0x0100) == 0;
		var wordCompare = (context.Opcode & 0xF1C0) == 0xB040 && mode is 1 or 2 or 5 or 6;
		// Treat each displacement or absolute address as part of the
		// arithmetic instruction. It can otherwise look like an opcode
		// and consume the following instruction as its extension.
		var narrow = mode is >= 2 and <= 6 || mode == 7 && (context.Opcode & 7) is 0 or 1 ||
			mode == 1 && (context.Opcode & 0xF1C0) is 0xD040 or 0x9040
			? (context.Opcode & 0xF1C0) switch
		{
			0x9000 => "sub.b", 0x9040 => "sub.w",
			0xD000 => "add.b", 0xD040 => "add.w",
			0x8000 => "or.b", 0x8040 => "or.w",
			0xC000 => "and.b", 0xC040 => "and.w",
			0xB000 => "cmp.b", 0xB040 => "cmp.w",
			_ => null
		} : null;
		var mnemonic = addressOp ?? (wordCompare ? "cmp.w" : narrow ?? LongMemoryArithmeticMnemonic(context.Opcode));
		if (mnemonic is null ||
			!TryDecodeEffectiveAddress(
				context.Offset + 2,
				mode,
				context.Opcode & 7,
				narrow != null ? ((context.Opcode & 0x40) == 0 ? 1 : 2) : wordCompare || wordAddress ? 2 : 4,
				out var source, context.RenderText) ||
			source.Kind == M68kOperandKind.Immediate)
		{
			instruction = default;
			return false;
		}

		instruction = new(
			(context.RenderText ? $"{mnemonic}\t{source.Text},{(addressOp != null ? 'a' : 'd')}{(context.Opcode >> 9) & 7}" : string.Empty),
			2 + source.ExtensionBytes);
		return true;
	}

	private static string? LongMemoryArithmeticMnemonic(ushort opcode) =>
		(opcode & 0xF1C0) switch
		{
			0xD080 => "add.l",
			0x9080 => "sub.l",
			0xB080 => "cmp.l",
			0xC080 => "and.l",
			0x8080 when ((opcode >> 3) & 7) != 1 => "or.l",
			_ => null
		};

	private bool TryRenderMemoryDestinationArithmetic(
		in InstructionRenderContext context,
		out RenderedInstruction instruction)
	{
		if (!TryGetLongMemoryDestinationArithmetic(
				context.Opcode,
				out var mnemonic,
				out var source, context.RenderText) ||
			!TryDecodeEffectiveAddress(
				context.Offset + 2,
				(context.Opcode >> 3) & 7,
				context.Opcode & 7,
				4,
				out var destination, context.RenderText) ||
			destination.Kind != M68kOperandKind.Memory)
		{
			instruction = default;
			return false;
		}

		instruction = new(
			(context.RenderText ? $"{mnemonic}\t{source},{destination.Text}" : string.Empty),
			2 + destination.ExtensionBytes);
		return true;
	}

	private static bool TryGetLongMemoryDestinationArithmetic(
		ushort opcode,
		out string mnemonic,
		out string source,
		bool renderText = true)
	{
		var operation = opcode & 0xF1C0;
		mnemonic = operation switch
		{
			0xD180 => "add.l",
			0x9180 => "sub.l",
			0x5080 => "addq.l",
			0x5180 => "subq.l",
			_ => string.Empty
		};
		if (mnemonic.Length == 0)
		{
			source = string.Empty;
			return false;
		}

		source = operation is 0x5080 or 0x5180
			? (renderText ? $"#{QuickCount(opcode)}" : string.Empty)
			: (renderText ? $"d{(opcode >> 9) & 7}" : string.Empty);
		return true;
	}

	private bool TryRenderDisplacementInstruction(int offset, ushort opcode, out RenderedInstruction instruction, bool renderText)
	{
		if (TryRenderDisplacementInstruction(offset, opcode, out var text, out var length, renderText))
		{
			instruction = new(text, length);
			return true;
		}
		instruction = default;
		return false;
	}

	private bool TryRenderGeneratedArithmetic(
		in InstructionRenderContext context,
		out RenderedInstruction instruction)
	{
		var opcode = context.Opcode;
		if ((opcode & 0xF1FF) == 0xD12F &&
			TryReadWord(context.Offset + 2, out var stackDisplacement))
		{
			instruction = new(
				(context.RenderText ? $"add.b\td{(opcode >> 9) & 7},{unchecked((short)stackDisplacement)}(a7)" : string.Empty),
				4);
			return true;
		}

		var binary = opcode & 0xF1F8;
		if (binary is 0xB108 or 0xB148 or 0xB188)
		{
			var width = binary == 0xB108 ? "b" : binary == 0xB148 ? "w" : "l";
			instruction = new(context.RenderText ? $"cmpm.{width}\t(a{opcode & 7})+,(a{opcode >> 9 & 7})+" : string.Empty, 2);
			return true;
		}
		int mode = (opcode >> 3) & 7, size = (opcode >> 6) & 3;
		// Native APTR updates often have a word displacement. Keep it
		// attached to the destination, even when it resembles an opcode.
		if (mode is 2 or 3 or 4 or 5 && size != 3 && (opcode & 0x100) != 0 &&
			(opcode >> 12) is 8 or 9 or 11 or 12 or 13 &&
			TryDecodeEffectiveAddress(context.Offset + 2, mode, opcode & 7, 1 << size, out var ea, context.RenderText))
		{
			var operation = (opcode >> 12) switch { 8 => "or", 9 => "sub", 11 => "eor", 12 => "and", _ => "add" };
			instruction = new(context.RenderText ? $"{operation}.{"bwl"[size]}\td{(opcode >> 9) & 7},{ea.Text}" : string.Empty,
				2 + ea.ExtensionBytes);
			return true;
		}
		if (binary is
			0xD000 or 0xD040 or 0xD080 or
			0x9000 or 0x9040 or 0x9080 or
			0x8000 or 0x8040 or 0x8080 or
				0xC000 or 0xC040 or 0xC080 or
				0xB100 or 0xB140 or 0xB180)
		{
			var mnemonic = binary switch
			{
				0xD000 => "add.b",
				0xD040 => "add.w",
				0xD080 => "add.l",
				0x9000 => "sub.b",
				0x9040 => "sub.w",
				0x9080 => "sub.l",
				0x8000 => "or.b",
				0x8040 => "or.w",
				0x8080 => "or.l",
				0xC000 => "and.b",
				0xC040 => "and.w",
				0xC080 => "and.l",
				0xB100 => "eor.b",
				0xB140 => "eor.w",
				_ => "eor.l"
			};
			instruction = binary is 0xB100 or 0xB140 or 0xB180
				? new((context.RenderText ? $"{mnemonic}\td{(opcode >> 9) & 7},d{opcode & 7}" : string.Empty), 2)
				: new((context.RenderText ? $"{mnemonic}\td{opcode & 7},d{(opcode >> 9) & 7}" : string.Empty), 2);
			return true;
		}
		if (binary is 0xB000 or 0xB040 or 0xB080)
		{
			var mnemonic = binary switch
			{
				0xB000 => "cmp.b",
				0xB040 => "cmp.w",
				_ => "cmp.l"
			};
			instruction = new((context.RenderText ? $"{mnemonic}\td{opcode & 7},d{(opcode >> 9) & 7}" : string.Empty), 2);
			return true;
		}
		var wordArithmetic = opcode & 0xF1C0;
		if (wordArithmetic is 0xC0C0 or 0xC1C0 or 0x80C0 or 0x81C0 &&
			((opcode >> 3) & 7) != 1 &&
			TryDecodeEffectiveAddress(context.Offset + 2, (opcode >> 3) & 7, opcode & 7, 2, out var wordSource, context.RenderText))
		{
			var mnemonic = wordArithmetic switch
			{
				0xC0C0 => "mulu.w",
				0xC1C0 => "muls.w",
				0x80C0 => "divu.w",
				_ => "divs.w"
			};
			instruction = new((context.RenderText ? $"{mnemonic}\t{wordSource.Text},d{(opcode >> 9) & 7}" : string.Empty), 2 + wordSource.ExtensionBytes);
			return true;
		}

		if (TryRenderBitOperation(context, out instruction) ||
			TryRenderShift(context, out instruction) ||
			TryRenderRegisterField(context, out instruction) ||
			TryRenderLongMultiplyOrDivide(context, out instruction))
		{
			return true;
		}

		instruction = default;
		return false;
	}

	private bool TryRenderBitOperation(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		instruction = default;
		int opcode = context.Opcode, mode = opcode >> 3 & 7, register = opcode & 7;
		bool immediate = (opcode & 0xFF00) == 0x0800;
		if (!immediate && (opcode & 0xF100) != 0x0100) return false;
		// Mode 1 belongs to MOVEP. Only a read-only BTST permits PC-relative memory.
		bool test = (opcode & 0xC0) == 0;
		if (mode == 1 || mode == 7 && register > (test ? 3 : 1)) return false;

		// Consume the bit number before decoding the effective address.
		// Otherwise a zero bit number can masquerade as ORI.B and absorb
		// the following conditional branch as its immediate.
		ushort bit = 0;
		if (immediate && !TryReadWord(context.Offset + 2, out bit)) return false;
		int header = immediate ? 4 : 2;
		if ((mode == 6 || mode == 7 && register == 3) &&
			(!TryReadWord(context.Offset + header, out var index) || (index & 0x0100) != 0)) return false;
		if (!TryDecodeEffectiveAddress(context.Offset + header, mode, register, 1, out var operand, context.RenderText))
			return false;
		string text = string.Empty;
		if (context.RenderText)
		{
			var mnemonic = BitMnemonic((ushort)(opcode & (immediate ? 0xFFC0 : 0xF1C0)));
			var source = immediate ? "#" + bit : "d" + (opcode >> 9 & 7);
			text = $"{mnemonic}\t{source},{operand.Text}";
		}
		instruction = new(text, header + operand.ExtensionBytes);
		return true;
	}

	// Register fields with static offsets. A register width is selected
	// by bit 5. Bits 4 and 3 must then be zero.
	internal static bool IsRegisterField(ushort opcode, ushort field)
	{
		bool clear = (opcode & 0xFFF8) == 0xECC0;
		return (clear || (opcode & 0xFDF8) == 0xE9C0) &&
			(field & (clear ? 0xF800 : 0x8800)) == 0 &&
			((field & 0x20) == 0 || (field & 0x18) == 0);
	}

	private bool TryRenderRegisterField(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		instruction = default;
		if ((context.Opcode & 0xF0C0) != 0xE0C0 || !TryReadWord(context.Offset + 2, out var field) ||
			!IsRegisterField(context.Opcode, field)) return false;
		string text = string.Empty;
		if (context.RenderText)
		{
			int width = field & 31;
			string length = (field & 0x20) != 0 ? $"d{width}" : (width == 0 ? 32 : width).ToString();
			string operand = $"d{context.Opcode & 7}{{{field >> 6 & 31}:{length}}}";
			if ((context.Opcode & 0xFFF8) == 0xECC0)
				text = $"bfclr\t{operand}";
			else
			{
				string mnemonic = (context.Opcode & 0x0200) != 0 ? "bfexts" : "bfextu";
				text = $"{mnemonic}\t{operand},d{field >> 12}";
			}
		}
		instruction = new(text, 4);
		return true;
	}

	private static bool TryRenderShift(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		// Bit 5 selects a data-register count instead of an immediate count.
		// Ignore it while identifying the operation, then render the selected
		// operand form below.
		var masked = context.Opcode & 0xF1D8;
		var mnemonic = masked switch
		{
			0xE000 => "asr.b",
			0xE008 => "lsr.b",
			0xE100 => "asl.b",
			0xE108 => "lsl.b",
			0xE040 => "asr.w",
			0xE048 => "lsr.w",
			0xE148 => "lsl.w",
			0xE140 => "asl.w",
			0xE080 => "asr.l",
			0xE088 => "lsr.l",
			0xE188 => "lsl.l",
			0xE180 => "asl.l",
			0xE110 => "roxl.b",
			0xE150 => "roxl.w",
			0xE190 => "roxl.l",
			0xE010 => "roxr.b",
			0xE050 => "roxr.w",
			0xE090 => "roxr.l",
			0xE018 => "ror.b",
			0xE118 => "rol.b",
			0xE058 => "ror.w",
			0xE158 => "rol.w",
			0xE098 => "ror.l",
			0xE198 => "rol.l",
			_ => null
		};
		if (mnemonic is not null)
		{
			var count = (context.Opcode & 0x20) != 0
				? (context.RenderText ? $"d{(context.Opcode >> 9) & 7}" : string.Empty)
				: (context.RenderText ? $"#{QuickCount(context.Opcode)}" : string.Empty);
			instruction = new((context.RenderText ? $"{mnemonic}\t{count},d{context.Opcode & 7}" : string.Empty), 2);
			return true;
		}

		instruction = default;
		return false;
	}

	// Only canonical encodings, with distinct halves for a wide result.
	internal static bool IsLongMultiplyExtension(int extension) =>
		(extension & 0x87FF) == 0 || (extension & 0x87F8) == 0x0400 && (extension & 7) != extension >> 12;

	private bool TryRenderLongMultiplyOrDivide(in InstructionRenderContext context, out RenderedInstruction instruction)
	{
		int op = context.Opcode;
		bool multiply = (op & 0xFFF8) == 0x4C00 || op == 0x4C3C;
		bool immediate = op is 0x4C3C or 0x4C7C;
		if ((multiply || (op & 0xFFF8) == 0x4C40 || op == 0x4C7C) &&
			TryReadWord(context.Offset + 2, out var extension) &&
			(multiply ? IsLongMultiplyExtension(extension) : (extension & 0x87F8) == 0))
		{
			uint value = 0;
			if (!immediate || TryReadLong(context.Offset + 4, out value))
			{
				string text = string.Empty;
				if (context.RenderText)
				{
					string source = immediate ? $"#${value:X8}" : $"d{op & 7}";
					bool signed = (extension & 0x0800) != 0;
					bool pair = multiply ? (extension & 0x0400) != 0 : (extension & 7) != extension >> 12;
					string operation = multiply ? (signed ? "muls.l" : "mulu.l") :
						pair ? (signed ? "divsl.l" : "divul.l") : (signed ? "divs.l" : "divu.l");
					text = pair ? $"{operation}\t{source},d{extension & 7}:d{extension >> 12}" :
						$"{operation}\t{source},d{extension >> 12}";
				}
				instruction = new(text, immediate ? 8 : 4);
				return true;
			}
		}

		instruction = default;
		return false;
	}

	private static string BitMnemonic(ushort operation) => operation switch
	{
		0x0800 or 0x0100 => "btst",
		0x0840 or 0x0140 => "bchg",
		0x0880 or 0x0180 => "bclr",
		0x08C0 or 0x01C0 => "bset",
		_ => throw new ArgumentOutOfRangeException(nameof(operation))
	};

	private static bool TryRenderSimpleInstruction(
		ushort opcode,
		out string instruction,
		bool renderText = true)
	{
		foreach (var rule in SimpleInstructionRules)
		{
			if ((opcode & rule.Mask) == rule.Value)
			{
				instruction = renderText ? rule.Render(opcode) : string.Empty;
				return true;
			}
		}

		instruction = string.Empty;
		return false;
	}

	private bool TryRenderImmediateInstruction(
		int offset,
		ushort opcode,
		out string instruction,
		out int length,
		bool renderText = true)
	{
		var mode = (opcode >> 3) & 7;
		var size = (opcode >> 6) & 3;
		// Native read/modify/write folds produce the same immediate-before-EA
		// layout as CMPI. Otherwise an immediate can become a separate,
		// apparently dead instruction during the next analysis round.
		var operation = (opcode & 0xFF00) switch
		{
			0x0000 => "ori", 0x0200 => "andi", 0x0400 => "subi",
			0x0600 => "addi", 0x0A00 => "eori", 0x0C00 => "cmpi",
			_ => null
		};
		if (operation != null && size != 3 && mode >= 2 && (mode != 7 || (opcode & 7) <= 1))
		{
			int width = 1 << size, immediateBytes = size == 2 ? 4 : 2;
			uint value = 0;
			bool hasImmediate;
			if (immediateBytes == 4) hasImmediate = TryReadLong(offset + 2, out value);
			else { hasImmediate = TryReadWord(offset + 2, out var word); value = word; }
			if (hasImmediate && (mode != 6 ||
				TryReadWord(offset + 2 + immediateBytes, out var index) && (index & 0x0100) == 0) &&
				TryDecodeEffectiveAddress(offset + 2 + immediateBytes,
				mode, opcode & 7, width, out var memory, renderText))
			{
				instruction = renderText ? $"{operation}.{(width == 1 ? "b" : width == 2 ? "w" : "l")}\t#$" +
					(width == 1 ? value & 0xFF : value).ToString(width == 1 ? "X2" : width == 2 ? "X4" : "X8") +
					$",{memory.Text}" : string.Empty;
				length = 2 + immediateBytes + memory.ExtensionBytes;
				return true;
			}
		}
		foreach (var rule in ImmediateInstructionRules)
		{
			if ((opcode & rule.Mask) != rule.Value)
			{
				continue;
			}

			uint value;
			if (rule.ImmediateBytes == 2)
			{
				if (!TryReadWord(offset + 2, out var word))
				{
					break;
				}
				value = word;
			}
			else if (!TryReadLong(offset + 2, out value))
			{
				break;
			}

			instruction = renderText ? rule.Render(opcode, value) : string.Empty;
			length = 2 + rule.ImmediateBytes;
			return true;
		}

		instruction = string.Empty;
		length = 2;
		return false;
	}

	private bool TryRenderDisplacementInstruction(
		int offset,
		ushort opcode,
		out string instruction,
		out int length,
		bool renderText = true)
	{
		instruction = string.Empty;
		length = 2;
		if (!TryReadWord(offset + 2, out var displacement))
		{
			return false;
		}

		var value = unchecked((short)displacement);
		var text = opcode switch
		{
			0x4EAE => (renderText ? $"jsr\t{value}(a6)" : string.Empty),
			_ when (opcode & 0xFFF8) == 0x4EA8 => (renderText ? $"jsr\t{value}(a{opcode & 7})" : string.Empty),
			_ when (opcode & 0xFFF8) == 0x4EE8 => (renderText ? $"jmp\t{value}(a{opcode & 7})" : string.Empty),
			_ when (opcode & 0xFFF8) == 0x42A8 =>
				(renderText ? $"clr.l\t{value}(a{opcode & 7})" : string.Empty),
			0x486F => (renderText ? $"pea\t{value}(a7)" : string.Empty),
			_ when (opcode & 0xF1FF) == 0x41EF =>
				(renderText ? $"lea\t{value}(a7),a{(opcode >> 9) & 7}" : string.Empty),
			_ when (opcode & 0xF1FF) == 0xB0AF =>
				(renderText ? $"cmp.l\t{value}(a7),d{(opcode >> 9) & 7}" : string.Empty),
			_ => null
		};
		if (text is null)
		{
			return false;
		}

		instruction = text;
		length = 4;
		return true;
	}

	private bool TryRenderMove(
		int offset,
		ushort opcode,
		out string instruction,
		out int length,
		bool renderText = true)
	{
		if (!TryDecodeMove(offset, opcode, out var decoded, renderText))
		{
			instruction = string.Empty;
			length = 2;
			return false;
		}

		instruction = renderText ? decoded.Mnemonic + "\t" +
			decoded.Source.Text + "," + decoded.Destination.Text : string.Empty;
		length = decoded.Length;
		return true;
	}

	private bool TryDecodeMove(
		int offset,
		ushort opcode,
		out DecodedMove instruction,
		bool renderText = true)
	{
		instruction = default;
		var sizeCode = (opcode >> 12) & 0xF;
		if (sizeCode is not (1 or 2 or 3))
		{
			return false;
		}

		var sizeBytes = sizeCode == 1 ? 1 : sizeCode == 2 ? 4 : 2;
		var sourceMode = (opcode >> 3) & 7;
		var sourceRegister = opcode & 7;
		var destinationMode = (opcode >> 6) & 7;
		var destinationRegister = (opcode >> 9) & 7;
		var movea = destinationMode == 1;
		if (movea && sizeBytes == 1)
		{
			return false;
		}

		if (!TryDecodeEffectiveAddress(
			offset + 2,
			sourceMode,
			sourceRegister,
			sizeBytes,
			out var source, renderText))
		{
			return false;
		}

		if (!movea && (destinationMode == 1 ||
			(destinationMode == 7 && destinationRegister == 4)))
		{
			return false;
		}

		if (!TryDecodeEffectiveAddress(
			offset + 2 + source.ExtensionBytes,
			destinationMode,
			destinationRegister,
			sizeBytes,
			out var destination, renderText))
		{
			return false;
		}

		var mnemonic = !renderText ? string.Empty : movea
			? "movea." + (sizeBytes == 2 ? "w" : "l")
			: "move." + (sizeBytes == 1 ? "b" : sizeBytes == 2 ? "w" : "l");
		instruction = new DecodedMove(
			mnemonic,
			source,
			destination,
			2 + source.ExtensionBytes + destination.ExtensionBytes);
		return true;
	}

	private bool TryDecodeEffectiveAddress(
		int offset,
		int mode,
		int register,
		int sizeBytes,
		out M68kOperand operand,
		bool renderText = true)
	{
		operand = default;
		switch (mode)
		{
			case 0:
				operand = new M68kOperand(
					M68kOperandKind.DataRegister,
					renderText ? "d" + register : string.Empty,
					0);
				return true;
			case 1:
				operand = new M68kOperand(
					M68kOperandKind.AddressRegister,
					renderText ? "a" + register : string.Empty,
					0);
				return true;
			case 2:
				operand = new M68kOperand(
					M68kOperandKind.Memory,
					renderText ? "(a" + register + ")" : string.Empty,
					0);
				return true;
			case 3:
				operand = new M68kOperand(
					M68kOperandKind.Memory,
					renderText ? "(a" + register + ")+" : string.Empty,
					0);
				return true;
			case 4:
				operand = new M68kOperand(
					M68kOperandKind.Memory,
					renderText ? "-(a" + register + ")" : string.Empty,
					0);
				return true;
			case 5:
				if (!TryReadWord(offset, out var displacement))
				{
					return false;
				}
				operand = new M68kOperand(
					M68kOperandKind.Memory,
					renderText ? FormatDisplacement(unchecked((short)displacement), "(a" + register + ")") : string.Empty,
					2);
				return true;
			case 6:
				if (!TryReadWord(offset, out var indexExtension))
				{
					return false;
				}
				operand = new M68kOperand(M68kOperandKind.Memory,
					renderText ? FormatDisplacement(unchecked((sbyte)indexExtension),
						BriefIndex("a" + register, indexExtension)) : string.Empty, 2);
				return true;
			case 7:
				switch (register)
				{
					case 0:
						if (!TryReadWord(offset, out var absoluteWord))
						{
							return false;
						}
						operand = new M68kOperand(
							M68kOperandKind.Memory,
							renderText ? "$" + absoluteWord.ToString("X4") + ".w" : string.Empty,
							2);
						return true;
					case 1:
						if (!TryReadLong(offset, out var absoluteLong))
						{
							return false;
						}
						operand = new M68kOperand(
							M68kOperandKind.Memory,
							renderText ? "$" + absoluteLong.ToString("X8") : string.Empty,
							4);
						return true;
					case 2:
						if (!TryReadWord(offset, out var pcDisplacement))
						{
							return false;
						}
						operand = new M68kOperand(
							M68kOperandKind.Memory,
							renderText ? FormatDisplacement(unchecked((short)pcDisplacement), "(pc)") : string.Empty,
							2);
						return true;
					case 3:
						if (!TryReadWord(offset, out var pcIndexExtension))
						{
							return false;
						}
						operand = new M68kOperand(M68kOperandKind.Memory,
							renderText ? FormatDisplacement(unchecked((sbyte)pcIndexExtension),
								BriefIndex("pc", pcIndexExtension)) : string.Empty, 2);
						return true;
					case 4:
						if (sizeBytes == 4)
						{
							if (!TryReadLong(offset, out var immediateLong))
							{
								return false;
							}
							operand = new M68kOperand(
								M68kOperandKind.Immediate,
								renderText ? "#$" + immediateLong.ToString("X8") : string.Empty,
								4);
							return true;
						}

						if (!TryReadWord(offset, out var immediateWord))
						{
							return false;
						}
						operand = new M68kOperand(
							M68kOperandKind.Immediate,
							renderText ? "#$" + (sizeBytes == 1
								? (immediateWord & 0xFF).ToString("X2")
								: immediateWord.ToString("X4")) : string.Empty,
							2);
						return true;
				}
				break;
		}

		return false;
	}

	private static string FormatDisplacement(int displacement, string suffix) =>
		displacement == 0 ? suffix : displacement + suffix;

	private bool TryReadWord(int offset, out ushort value)
	{
		if (offset + 1 >= _bytes.Count)
		{
			value = 0;
			return false;
		}
		value = (ushort)((_bytes[offset] << 8) | _bytes[offset + 1]);
		return true;
	}

	private bool TryReadLong(int offset, out uint value)
	{
		if (offset + 3 >= _bytes.Count)
		{
			value = 0;
			return false;
		}
		value = ((uint)_bytes[offset] << 24) |
			((uint)_bytes[offset + 1] << 16) |
			((uint)_bytes[offset + 2] << 8) |
			_bytes[offset + 3];
		return true;
	}

	private static string ConditionMnemonic(M68kCondition condition) => condition switch
	{
		M68kCondition.Higher => "bhi",
		M68kCondition.LowerOrSame => "bls",
		M68kCondition.CarryClear => "bcc",
		M68kCondition.CarrySet => "bcs",
		M68kCondition.NotEqual => "bne",
		M68kCondition.Equal => "beq",
		M68kCondition.OverflowClear => "bvc",
		M68kCondition.OverflowSet => "bvs",
		M68kCondition.Plus => "bpl",
		M68kCondition.Minus => "bmi",
		M68kCondition.GreaterOrEqual => "bge",
		M68kCondition.LessThan => "blt",
		M68kCondition.GreaterThan => "bgt",
		M68kCondition.LessOrEqual => "ble",
		_ => throw new ArgumentOutOfRangeException(nameof(condition))
	};

	private static string SetConditionMnemonic(M68kCondition condition) => condition switch
	{
		M68kCondition.True => "st",
		M68kCondition.False => "sf",
		M68kCondition.Higher => "shi",
		M68kCondition.LowerOrSame => "sls",
		M68kCondition.CarryClear => "scc",
		M68kCondition.CarrySet => "scs",
		M68kCondition.NotEqual => "sne",
		M68kCondition.Equal => "seq",
		M68kCondition.OverflowClear => "svc",
		M68kCondition.OverflowSet => "svs",
		M68kCondition.Plus => "spl",
		M68kCondition.Minus => "smi",
		M68kCondition.GreaterOrEqual => "sge",
		M68kCondition.LessThan => "slt",
		M68kCondition.GreaterThan => "sgt",
		M68kCondition.LessOrEqual => "sle",
		_ => throw new ArgumentOutOfRangeException(nameof(condition))
	};

	private static int QuickCount(ushort opcode)
	{
		var count = (opcode >> 9) & 7;
		return count == 0 ? 8 : count;
	}

	private static string MovemRegisterList(ushort encodedMask, bool predecrement)
	{
		var mask = predecrement ? ReverseBits(encodedMask) : encodedMask;
		var parts = new List<string>(4);
		AppendMovemRanges(parts, mask, startBit: 0, prefix: 'd');
		AppendMovemRanges(parts, mask, startBit: 8, prefix: 'a');
		return string.Join("/", parts);
	}

	private static ushort ReverseBits(ushort value)
	{
		var result = 0;
		for (var bit = 0; bit < 16; bit++)
		{
			if ((value & (1 << bit)) != 0)
			{
				result |= 1 << (15 - bit);
			}
		}

		return (ushort)result;
	}

	private static void AppendMovemRanges(List<string> parts, ushort mask, int startBit, char prefix)
	{
		var register = 0;
		while (register < 8)
		{
			if ((mask & (1 << (startBit + register))) == 0)
			{
				register++;
				continue;
			}

			var first = register;
			while (register + 1 < 8 &&
				(mask & (1 << (startBit + register + 1))) != 0)
			{
				register++;
			}

			parts.Add(
				first == register
					? $"{prefix}{first}"
					: $"{prefix}{first}-{prefix}{register}");
			register++;
		}
	}

	private static string AssemblySymbol(string value)
	{
		if (value.Length != 0 &&
			value[0] == '_' &&
			value.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_'))
		{
			return value;
		}

		var result = new StringBuilder("C68K_");
		foreach (var character in value)
		{
			if (char.IsAsciiLetterOrDigit(character) || character == '_')
			{
				result.Append(character);
			}
			else
			{
				result.Append('_');
				result.Append(((int)character).ToString("X4"));
			}
		}
		return result.ToString();
	}

	private Dictionary<string, string> BuildDisplayLabelMap(IReadOnlySet<string> referencedLabels)
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var group in _labels.GroupBy(static item => item.Value))
		{
			var labels = group
				.Select(static item => item.Key)
				.OrderBy(static item => item, StringComparer.Ordinal)
				.ToArray();
			var displayLabel = labels.FirstOrDefault(label =>
				referencedLabels.Contains(label) && !IsIlLabel(label)) ??
				labels.FirstOrDefault(static label => !IsIlLabel(label)) ??
				labels.FirstOrDefault(label => referencedLabels.Contains(label));
			if (displayLabel is null)
			{
				continue;
			}

			foreach (var label in labels)
			{
				result[label] = displayLabel;
			}
		}

		return result;
	}

	private static string DisplayLabel(
		string label,
		IReadOnlyDictionary<string, string> displayLabels) =>
		displayLabels.TryGetValue(label, out var displayLabel)
			? displayLabel
			: label;

	private static bool ShouldRenderLabel(
		string label,
		IReadOnlySet<string> referencedLabels,
		IReadOnlyDictionary<string, string> displayLabels) =>
		!IsIlLabel(label) ||
		referencedLabels.Contains(label) &&
		displayLabels.TryGetValue(label, out var displayLabel) &&
		displayLabel == label;

	private static bool IsIlLabel(string label) =>
		label.StartsWith("method:", StringComparison.Ordinal) &&
		label.Contains(":IL_", StringComparison.Ordinal);

	private static void ValidateDataRegister(int register)
	{
		if ((uint)register > 7)
		{
			throw new ArgumentOutOfRangeException(nameof(register));
		}
	}

	private static void ValidateAddressRegister(int register)
	{
		if ((uint)register > 7)
		{
			throw new ArgumentOutOfRangeException(nameof(register));
		}
	}

	private static void ValidateFpuRegister(int register)
	{
		if ((uint)register > 7)
		{
			throw new ArgumentOutOfRangeException(nameof(register));
		}
	}

	private enum M68kOperandKind : byte
	{
		DataRegister,
		AddressRegister,
		Memory,
		Immediate
	}

	private readonly record struct M68kOperand(
		M68kOperandKind Kind,
		string Text,
		int ExtensionBytes);

	private readonly record struct DecodedMove(
		string Mnemonic,
		M68kOperand Source,
		M68kOperand Destination,
		int Length);

	private readonly record struct InstructionRenderContext(
		int Offset,
		ushort Opcode,
		IReadOnlyDictionary<string, string> DisplayLabels,
		IReadOnlyDictionary<int, AddressFixup> Addresses,
		IReadOnlyDictionary<int, BranchFixup> Branches,
		IReadOnlyDictionary<int, PcRelativeFixup> PcRelative,
		bool RenderText);

	private readonly record struct RenderedInstruction(string Text, int Length);

	private readonly record struct OpcodeRenderRule(
		ushort Mask,
		ushort Value,
		Func<ushort, string> Render);

	private readonly record struct ImmediateRenderRule(
		ushort Mask,
		ushort Value,
		int ImmediateBytes,
		Func<ushort, uint, string> Render);
}

internal sealed record LinkedCode(
	byte[] Bytes,
	IReadOnlyDictionary<string, int> Labels,
	IReadOnlyDictionary<string, int> AnalysisAnchors,
	IReadOnlyList<M68kRelocation> Relocations,
	int? DataStartOffset,
	int? WritableDataStartOffset,
	int? BssStartOffset,
	IReadOnlySet<string> PcRelativeTargets);
