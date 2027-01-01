/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kPeepholeOptimizer
{
	private static bool TryInstructionAt(IReadOnlyList<M68kEmittedInstruction> instructions,
		int offset, out M68kEmittedInstruction instruction)
	{
		// Decoding produces strictly increasing offsets, including undecoded
		// words. Exact matches still reject targets inside instruction operands.
		var index = InstructionIndexAtOrAfter(instructions, offset);
		if (index < instructions.Count && instructions[index].Offset == offset)
		{
			instruction = instructions[index];
			return true;
		}
		instruction = default;
		return false;
	}

	private IReadOnlyList<M68kEmittedInstruction> ExecutableCandidates(M68kInstructionDataflow dataflow)
	{
		var instructions = dataflow.Instructions;
		var end = _assembler.GetAnalysisRange().End;
		if (_buffer.DataStartOffset is { } dataStart) end = Math.Min(end, dataStart);
		if (instructions.Count == 0 || instructions[^1].Offset + instructions[^1].Length <= end)
			return instructions;
		return instructions.TakeWhile(instruction => instruction.Offset + instruction.Length <= end).ToArray();
	}

	private bool HasControlTransferAddend(M68kEmittedInstruction instruction) =>
		instruction.Kind is M68kInstructionKind.Call or M68kInstructionKind.UnconditionalBranch &&
		_buffer.Addresses.Any(address => address.Offset == instruction.Offset + 2 && address.Addend != 0);

	private bool CanFoldAcrossUnreferencedIlLabels(int startOffset, int endOffset,
		bool allowUnreferencedMarkers = false)
	{
		// The allocated emitter records IL positions even when they are not
		// control-flow targets. They are hidden by assembly rendering, but still
		// need to be moved when their original instruction is replaced. A named
		// block/method entry or any referenced IL marker remains a hard boundary.
		if (!allowUnreferencedMarkers)
		{
			var boundaries = _addressFixupOffsets is null
				? BuildFoldBoundaryLabelOffsets()
				: _foldBoundaryLabelOffsets ??= BuildFoldBoundaryLabelOffsets();
			var boundary = Array.BinarySearch(boundaries, startOffset);
			boundary = boundary < 0 ? ~boundary : boundary + 1;
			if (boundary < boundaries.Length && boundaries[boundary] < endOffset) return false;
		}
		else if (_unrelocatableLabelOffsets is not null &&
			startOffset >= _assembler.GetAnalysisRange().Start && endOffset <= _assembler.GetAnalysisRange().End)
		{
			// The current analysis snapshot contains every referenced
			// label in scope. Probe the short replacement span instead of scanning the ROM.
			for (int at = startOffset + 1; at < endOffset; at++)
				if (_unrelocatableLabelOffsets.Contains(at)) return false;
		}
		else
		{
			foreach (var name in _unrelocatableLabelNames)
				if (_buffer.Labels.TryGetValue(name, out var offset) && offset > startOffset && offset < endOffset) return false;
		}
		// An address can enter through a label plus an addend without naming an
		// interior marker. Even a target after the replacement is unsafe when
		// the label and target straddle the bytes being shortened: its literal
		// addend would otherwise keep the original distance.
		// Callers finish all boundary queries before mutating the buffer. A
		// successful rewrite ends the round; both entry points clear this
		// snapshot at round start and in finally.
		// Calls outside a round deliberately rebuild from the current buffer.
		var entries = _addressFixupOffsets is null
			? new AddressEntryBoundaryIndex(_buffer)
			: _addressEntryBoundaryIndex ??= CreateAddressEntryBoundaryIndex();
		return !entries.BlocksReplacement(startOffset, endOffset);
	}

	private int[] BuildFoldBoundaryLabelOffsets()
	{
		var offsets = new HashSet<int>();
		IEnumerable<string> labels = _assembler.AnalysisLabelNames ??
			(IEnumerable<string>)_buffer.Labels.Keys;
		foreach (var name in labels)
		{
			if (!_buffer.Labels.TryGetValue(name, out var offset)) continue;
			var marker = name.LastIndexOf(":IL_", StringComparison.Ordinal);
			var relocatable = name.StartsWith("method:", StringComparison.Ordinal) &&
				marker >= 0 && name.Length - marker - 4 >= 4 &&
				!_unrelocatableLabelNames.Contains(name);
			if (relocatable)
			{
				foreach (var character in name.AsSpan(marker + 4))
					if (character is not (>= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f'))
					{
						relocatable = false;
						break;
					}
			}
			if (!relocatable) offsets.Add(offset);
		}
		return offsets.Order().ToArray();
	}

	private AddressEntryBoundaryIndex CreateAddressEntryBoundaryIndex()
	{
		if (!_assembler.HasAnalysisScope) return new AddressEntryBoundaryIndex(_buffer);
		var (start, end) = _assembler.GetAnalysisRange();
		// Local entry checks include the byte immediately before an instruction.
		return new AddressEntryBoundaryIndex(_buffer,
			bounds: (start == int.MinValue ? start : start - 1, end));
	}

	internal sealed class AddressEntryBoundaryIndex
	{
		private readonly M68kAssemblyBuffer _buffer;
		private readonly bool _addendsOnly;
		private readonly (int Start, int End)? _bounds;
		private readonly IReadOnlyDictionary<string, int>? _scopeLabels;
		private AddressEntryBoundaryIndex? _wholeImage;
		private LocalEntryIndex? _localEntries;

		internal LocalEntryIndex GetLocalEntries() =>
			_localEntries ??= new LocalEntryIndex(_buffer, _bounds, _scopeLabels);
		private readonly long[] _destinations;
		private readonly long[] _spanStarts;
		private readonly long[] _spanMaximumEnds;

		internal AddressEntryBoundaryIndex(M68kAssemblyBuffer buffer, bool addendsOnly = false,
			(int Start, int End)? bounds = null)
		{
			_buffer = buffer;
			_addendsOnly = addendsOnly;
			_bounds = bounds;
			_scopeLabels = bounds is { } labelRange ? buffer.Labels.GetOffsetsInRange(labelRange.Start, labelRange.End) : null;
			var destinations = new HashSet<long>();
			var spans = new List<(long Start, long End)>();
			foreach (var address in buffer.Addresses)
			{
				if (address.External || addendsOnly && address.Addend == 0) continue;
				// Addend spans may cross the scope from a label outside it.
				var labels = address.Addend == 0 && _scopeLabels is not null ? _scopeLabels : buffer.Labels;
				if (!labels.TryGetValue(address.Target, out var target)) continue;
				var destination = (long)target + address.Addend;
				if (bounds is not { } range || destination >= range.Start && destination <= range.End)
					destinations.Add(destination);
				if (address.Addend != 0)
				{
					var start = Math.Min(target, destination);
					var end = Math.Max(target, destination);
					if (bounds is not { } spanRange || start <= spanRange.End && end >= spanRange.Start)
						spans.Add((start, end));
				}
			}
			_destinations = destinations.OrderBy(static destination => destination).ToArray();
			spans.Sort(static (left, right) => left.Start.CompareTo(right.Start));
			_spanStarts = new long[spans.Count];
			_spanMaximumEnds = new long[spans.Count];
			var maximumEnd = long.MinValue;
			for (var index = 0; index < spans.Count; index++)
			{
				_spanStarts[index] = spans[index].Start;
				maximumEnd = Math.Max(maximumEnd, spans[index].End);
				_spanMaximumEnds[index] = maximumEnd;
			}
		}

		internal bool BlocksReplacement(int startOffset, int endOffset)
		{
			if (_bounds is { } range && (startOffset < range.Start || endOffset > range.End ||
				endOffset < range.Start || startOffset > range.End))
				return (_wholeImage ??= new AddressEntryBoundaryIndex(_buffer, _addendsOnly))
					.BlocksReplacement(startOffset, endOffset);
			// Preserve the original open destination range and mixed span
			// bounds exactly. long arithmetic retains label+addend overflow safety.
			var destinationIndex = LowerBound(_destinations, (long)startOffset + 1);
			if (destinationIndex < _destinations.Length &&
				_destinations[destinationIndex] < endOffset) return true;
			var spanCount = LowerBound(_spanStarts, endOffset);
			return spanCount != 0 && _spanMaximumEnds[spanCount - 1] >= startOffset;
		}

		private static int LowerBound(long[] offsets, long value)
		{
			var low = 0;
			var high = offsets.Length;
			while (low < high)
			{
				var middle = low + ((high - low) / 2);
				if (offsets[middle] < value) low = middle + 1;
				else high = middle;
			}
			return low;
		}
	}

	private bool CallTargetReadsConditionsBeforeOverwrite(int targetOffset,
		M68kConditionCodeSet conditions, IReadOnlyList<M68kEmittedInstruction> instructions)
	{
		var end = _buffer.Labels.MethodEndAfter(targetOffset) ?? int.MaxValue;
		if (end == int.MaxValue) return true;
		for (var index = InstructionIndexAtOrAfter(instructions, targetOffset);
			index < instructions.Count && instructions[index].Offset < end; index++)
		{
			var instruction = instructions[index];
			// A simple callee prefix is sufficient for this extension. Do not
			// assume a call kills incoming NZVC merely because the normal call
			// ABI marks them clobbered: a callee can first consume them with Scc.
			if (!instruction.IsDecoded || instruction.Kind != M68kInstructionKind.Normal ||
				instruction.IsNonReturning) return true;
			var effects = _assembler.TryGetInstructionEffects(instruction.Offset, out var annotated)
				? annotated : M68kInstructionDataflow.GetEffects(instruction);
			if (effects.IsBarrier || (effects.ReadsConditions & conditions) != M68kConditionCodeSet.None)
				return true;
			conditions &= ~effects.WritesConditions;
			if (conditions == M68kConditionCodeSet.None) return false;
		}
		return true;
	}

	private bool TryFoldBooleanComparisonInversion(M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index < instructions.Count; index++)
		{
			if (!TryReadBooleanNormalization(index, out var firstEnd)) continue;
			var first = instructions[index];
			var source = first.Opcode & 7;
			var next = firstEnd + 1;
			if (next < instructions.Count &&
				(instructions[next].Opcode & 0xFFF8) is (0x4A00 or 0x4A40 or 0x4A80) &&
				(instructions[next].Opcode & 7) == source &&
				instructions[next].Length == 2)
			{
				next++;
			}
			if (next >= instructions.Count ||
				(instructions[next].Opcode & 0xFFF8) is not (0x57C0 or 0x56C0) ||
				!TryReadBooleanNormalization(next, out var lastEnd)) continue;

			var second = instructions[next];
			var destination = second.Opcode & 7;
			var last = instructions[lastEnd];
			var length = last.Offset + last.Length - first.Offset;
			if (!dataflow.TryGetFacts(last.Offset, out var facts) ||
				source != destination && (facts.LiveDataAfter & (1 << source)) != 0 ||
				!CanFoldRegisterRange(instructions, index, lastEnd)) continue;

			// SEQ inverts a canonical boolean. SNE simply normalizes it
			// again. NEG of zero or minus one produces identical XNZVC
			// at byte and long widths if the final upper bytes are clear.
			var condition = (first.Opcode >> 8) & 15;
			if ((second.Opcode & 0xFF00) == 0x5700) condition ^= 1;
			int set = 0x50C0 | condition << 8;
			List<int> words;
			if ((dataflow.GetDataValueBefore(first.Offset, destination).KnownZeroMask &
				0xFFFF_FF00u) == 0xFFFF_FF00u)
				words = [set | destination, 0x4400 | destination];
			else if (facts.LiveConditionsAfter == M68kConditionCodeSet.None &&
				destination <= 1 && (facts.LiveDataAfter & (1 << (destination ^ 1))) == 0)
			{
				// Using the other caller-scratch register lets the compare
				// consume its memory operand directly on all four targets.
				int scratch = destination ^ 1;
				words = [set | scratch, 0x7001 | destination << 9, 0xC000 | destination << 9 | scratch];
			}
			else
				words = [set | destination, .. SampleExtensions(1, destination), 0x4480 | destination];
			int saved = length - words.Count * 2;
			if (saved <= 0 || RisksLoopPadding(first.Offset + length, saved)) continue;
			return ReplaceRegisterSequence(first.Offset, first.Offset + length, words, null);
		}
		return false;

		bool TryReadBooleanNormalization(int start, out int end)
		{
			end = start;
			if (start + 1 >= instructions.Count) return false;
			var set = instructions[start];
			if (set.Length != 2 || (set.Opcode & 0xF0F8) != 0x50C0) return false;
			var register = set.Opcode & 7;
			if (instructions[start + 1].Opcode == (0x4400 | register) &&
				instructions[start + 1].Length == 2 &&
				(dataflow.GetDataValueBefore(set.Offset, register).KnownZeroMask &
					0xFFFF_FF00u) == 0xFFFF_FF00u)
			{
				end = start + 1;
				return true;
			}
			int at = start + 1;
			if (!ReadSampleExtension(instructions, ref at, instructions.Count, 1, register) ||
				at >= instructions.Count || instructions[at].Opcode != (0x4480 | register)) return false;
			end = at;
			return true;
		}
	}

	private bool TryInlineBareReturnBranches()
	{
		var instructions = _assembler.GetExecutableInstructionStream();
		var methodEnds = ControlFlowMethodEnds();
		var replacements = new List<(M68kEmittedInstruction Branch, int ReturnOffset)>();
		var seen = new HashSet<int>();
		foreach (var fixup in _buffer.Branches)
		{
			// Calls and conditional branches cannot be bare-return candidates.
			// Reject them before searching the sorted instruction snapshot.
			if (fixup.OpcodeOffset < 0 || fixup.OpcodeOffset > _buffer.Bytes.Count - 2 ||
				(_buffer.ReadWord(fixup.OpcodeOffset) & 0xFF00) != 0x6000) continue;
			if (!TryInstructionAt(instructions, fixup.OpcodeOffset, out var branch) ||
				(branch.Opcode & 0xFF00) != 0x6000 ||
				HasInternalLabel(branch) ||
				!TryFollowPlainBranches(branch, instructions, methodEnds, seen, out var terminal) ||
				terminal.Opcode != 0x4E75 ||
				!CanFoldAcrossUnreferencedIlLabels(branch.Offset, branch.Offset + branch.Length)) continue;
			replacements.Add((branch, terminal.Offset));
		}
		if (replacements.Count == 0) return TryRemoveUnusedReturns(instructions);
		var offsets = replacements.Select(static pair => pair.Branch.Offset).ToHashSet();
		_buffer.Branches.RemoveAll(branch => offsets.Contains(branch.OpcodeOffset));
		foreach (var (branch, returnOffset) in replacements)
		{
			_buffer.WriteWord(branch.Offset, 0x4E75);
			// The new RTS has the same ABI contract as its target.
			if (_buffer.InstructionEffectOverrides.TryGetValue(returnOffset, out var effects))
				_assembler.SetInstructionEffects(branch.Offset, effects);
			else _buffer.InstructionEffectOverrides.Remove(branch.Offset);
		}
		_buffer.RemoveByteRanges(replacements.Select(static pair => pair.Branch)
			.Where(static branch => branch.Length > 2)
			.Select(static branch => (branch.Offset + 2, branch.Length - 2)).ToArray());
		return true;
	}

	// Adjacent identical returns can share a private target. Keep
	// method entries, landing pads and address-taken labels separate.
	private bool TryRemoveUnusedReturns(IReadOnlyList<M68kEmittedInstruction> instructions)
	{
		if (_assembler.HasRelativeDataOrFunctionTables) return false;
		var candidates = new HashSet<int>();
		for (int i = 1; i < instructions.Count; i++)
		{
			var op = instructions[i];
			var previous = instructions[i - 1];
			if (op.Opcode != 0x4E75 || previous.Opcode != 0x4E75 ||
				op.Kind != M68kInstructionKind.Return || previous.Kind != M68kInstructionKind.Return ||
				previous.Offset + 2 != op.Offset || candidates.Contains(previous.Offset) ||
				HasInternalLabel(op) || HasInternalLabel(previous) || RisksLoopPadding(op.Offset + 2, 2) ||
				_assembler.HasReturnAddressInRange(op.Offset, op.Offset + 2) ||
				_assembler.HasRequestedAlignmentInRange(op.Offset, op.Offset + 2) ||
				(_addressEntryBoundaryIndex ??= CreateAddressEntryBoundaryIndex())
					.BlocksReplacement(previous.Offset, op.Offset + 2))
				continue;
			candidates.Add(op.Offset);
		}
		if (candidates.Count == 0) return false;

		var fallthrough = new HashSet<int>();
		// Inlining removed edges after the original label set was
		// captured. Check the surviving fixups, including aliases.
		var referenced = _buffer.PcRelative.Select(reference => reference.Target)
			.Concat(_buffer.Addresses.Select(address => address.Target)).ToHashSet(StringComparer.Ordinal);
		foreach (var fixup in _buffer.Branches)
		{
			if (!_buffer.Labels.TryGetValue(fixup.Target, out int end)) continue;
			if (candidates.Contains(end + 2)) referenced.Add(fixup.Target);
			if (!candidates.Contains(end)) continue;
			// Only private forward Bcc edges can move to the preceding
			// return. Leave room for a nonzero short displacement and
			// require identical return effects on both paths.
			int at = fixup.OpcodeOffset;
			if (at < 0 || at >= end - 4 || !IsPrivateControlFlowLabel(fixup.Target) ||
				!TryInstructionAt(instructions, at, out var jump) ||
				jump.Kind != M68kInstructionKind.ConditionalBranch ||
				at + jump.Length >= end - 2 || HasInternalLabel(jump) ||
				_buffer.InstructionEffectOverrides.TryGetValue(end, out var effects) !=
					_buffer.InstructionEffectOverrides.TryGetValue(end - 2, out var previous) || effects != previous)
				referenced.Add(fixup.Target);
			else if (_buffer.AnalysisAnchors.Any(pair => pair.Value == end))
				fallthrough.Add(end);
		}
		var removals = new List<(int Offset, int Count)>();
		var groups = _buffer.Labels.Where(pair => candidates.Contains(pair.Value))
			.ToLookup(pair => pair.Value, pair => pair.Key);
		foreach (var group in groups)
		{
			if (!group.Any(IsPrivateControlFlowLabel) ||
				group.Any(name => referenced.Contains(name) || !IsLocalMethodMarker(name)))
				continue;
			int end = group.Key;
			if (fallthrough.Contains(end))
			{
				// Let the first block fall through to the second return.
				// Its end anchor then stays at the shared block boundary.
				// Never move an entry, call site or return address this way.
				if (_buffer.HasLabelAt(end - 2) &&
					((_addressEntryBoundaryIndex ??= CreateAddressEntryBoundaryIndex())
						.BlocksReplacement(end - 3, end) ||
					 _buffer.Labels.Any(pair => pair.Value == end - 2 &&
						 (referenced.Contains(pair.Key) || !IsLocalMethodMarker(pair.Key)))) ||
					_assembler.HasReturnAddressInRange(end - 2, end) ||
					_assembler.HasRequestedAlignmentInRange(end - 2, end) ||
					_buffer.AnalysisAnchors.Any(pair => pair.Value >= end - 2 && pair.Value <= end &&
						(pair.Value != end && pair.Value != end - 2 || !pair.Key.StartsWith("method:", StringComparison.Ordinal) ||
						 !pair.Key.EndsWith(":end", StringComparison.Ordinal) || !IsPrivateControlFlowLabel(pair.Key[..^4]))))
					continue;
				removals.Add((end - 2, 2));
				continue;
			}
			foreach (string name in group) _buffer.Labels[name] = end - 2;
			removals.Add((end, 2));
		}
		if (removals.Count == 0) return false;
		_buffer.RemoveByteRanges(removals);
		return true;
	}

	private bool TryBypassEmptySwitchEdges()
	{
		var instructions = _assembler.GetExecutableInstructionStream();
		var switchOffsets = _buffer.Labels
			.Where(static label => label.Key.StartsWith(
				"generated:allocated-switch-edge:", StringComparison.Ordinal))
			.Select(static label => label.Value).ToHashSet();
		if (!instructions.Any(instruction => (instruction.Opcode & 0xFF00) == 0x6000 &&
			switchOffsets.Contains(instruction.Offset))) return false;
		// Only switch entries need groups, but retain every alias at each entry
		// in dictionary order: a public alias can forbid redirecting the block.
		var labelsByOffset = _buffer.Labels.Where(label => switchOffsets.Contains(label.Value))
			.GroupBy(static label => label.Value)
			.ToDictionary(static group => group.Key,
				static group => group.Select(static label => label.Key).ToArray());
		var methodEnds = ControlFlowMethodEnds();
		var removals = new List<(int Offset, int Count)>();
		var redirects = new List<(string Label, int Offset)>();
		var seen = new HashSet<int>();
		for (var index = 1; index < instructions.Count; index++)
		{
			var edge = instructions[index];
			var previous = instructions[index - 1];
			if ((edge.Opcode & 0xFF00) != 0x6000 ||
				!labelsByOffset.TryGetValue(edge.Offset, out var labels) ||
				!labels.Any(static label => label.StartsWith(
					"generated:allocated-switch-edge:", StringComparison.Ordinal)) ||
				labels.Any(static label => !IsPrivateControlFlowLabel(label)) ||
				previous.Offset + previous.Length != edge.Offset ||
				previous.Kind is not (M68kInstructionKind.UnconditionalBranch or
					M68kInstructionKind.Return) && !previous.IsNonReturning ||
				HasInternalLabel(edge) ||
				!TryFollowPlainBranches(edge, instructions, methodEnds, seen, out var target) ||
				!CanRedirectControlFlowLabels(labels, target.Offset) ||
				!CanFoldAcrossUnreferencedIlLabels(edge.Offset, edge.Offset + edge.Length)) continue;

			// Keep the label names (and thus table relocations), but make them
			// aliases of the real case. Only generated, empty edge blocks with
			// no physical fallthrough are removed; phi-copy blocks stay intact.
			foreach (var label in labels) redirects.Add((label, target.Offset));
			removals.Add((edge.Offset, edge.Length));
		}
		if (removals.Count == 0) return false;
		foreach (var redirect in redirects) _buffer.Labels[redirect.Label] = redirect.Offset;
		_buffer.RemoveByteRanges(removals);
		return true;
	}

	private bool CanRedirectControlFlowLabels(IReadOnlyCollection<string> labels, int target)
	{
		var names = labels.ToHashSet(StringComparer.Ordinal);
		foreach (var branch in _buffer.Branches)
		{
			if (names.Contains(branch.Target) &&
				!CanReachControlFlowTarget(branch.OpcodeOffset, target)) return false;
		}
		// A nonzero addend may designate bytes inside the old stub, not its
		// entry point, so preserve such address-taken code verbatim.
		if (_buffer.Addresses.Any(address => names.Contains(address.Target) &&
			(address.External || address.Addend != 0))) return false;
		return !_buffer.PcRelative.Any(reference => names.Contains(reference.Target) &&
			(target - reference.DisplacementOffset is < short.MinValue or > short.MaxValue));
	}

	internal static bool IsLocalMethodMarker(string name)
	{
		if (!name.StartsWith("method:", StringComparison.Ordinal)) return false;
		if (IsPrivateControlFlowLabel(name)) return true;
		int marker = name.LastIndexOf(":IL_", StringComparison.Ordinal);
		return marker >= 0 && name.Length >= marker + 8 &&
			name.AsSpan(marker + 4).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;
	}

	private static bool IsPrivateControlFlowLabel(string label)
	{
		if (label.StartsWith("generated:", StringComparison.Ordinal)) return true;
		var segment = label.LastIndexOf(":BB", StringComparison.Ordinal);
		return segment >= 0 && segment + 3 < label.Length &&
			label[(segment + 3)..].All(static character =>
				character is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');
	}

	private bool TryThreadConstantBooleanEdge(M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var constant = instructions[index];
			var edge = instructions[index + 1];
			if ((constant.Opcode & 0xF100) != 0x7000 ||
				(constant.Opcode & 0xFF) is not (0 or 1) || constant.Length != 2 ||
				(edge.Opcode & 0xFF00) != 0x6000 ||
				edge.Offset != constant.Offset + constant.Length || HasLabelAt(edge.Offset) ||
				edge.TargetOffset is not { } testOffset ||
				!TryInstructionAt(instructions, testOffset, out var test) ||
				(test.Opcode & 0xFFF8) is not (0x4A00 or 0x4A40 or 0x4A80) ||
				(test.Opcode & 7) != ((constant.Opcode >> 9) & 7) ||
				!TryInstructionAt(instructions, test.Offset + test.Length, out var condition) ||
				condition.Kind != M68kInstructionKind.ConditionalBranch ||
				((condition.Opcode >> 8) & 15) is not (6 or 7) ||
				condition.TargetOffset is not { } takenOffset) continue;

			var nonzero = (constant.Opcode & 0xFF) != 0;
			var taken = ((condition.Opcode >> 8) & 15) == 6 ? nonzero : !nonzero;
			var successor = taken ? takenOffset : condition.Offset + condition.Length;
			var branchIndex = _buffer.Branches.FindIndex(branch => branch.OpcodeOffset == edge.Offset);
			if (successor == testOffset || !TryInstructionAt(instructions, successor, out _) || branchIndex < 0 ||
				!CanReachControlFlowTarget(edge.Offset, successor)) continue;

			var scopeLabels = _assembler.AnalysisLabelNames;
			var targetLabel = _buffer.Labels.FirstOrDefault(label => label.Value == successor &&
				!label.Key.EndsWith(":end", StringComparison.Ordinal) &&
				(scopeLabels is null || scopeLabels.Contains(label.Key))).Key;
			if (targetLabel is null)
			{
				// Method scopes retain an immutable list of their original labels.
				// Do not create an entry that later scoped passes cannot see.
				if (scopeLabels is not null) continue;
				var suffix = 0;
				do targetLabel = $"generated:known-boolean-edge:{edge.Offset:X}:{suffix++}";
				while (_buffer.Labels.ContainsKey(targetLabel));
				_buffer.Labels.Add(targetLabel, successor);
			}
			// Retain MOVEQ: it supplies both the live register value and exactly
			// the NZVC state of TST of 0/1. Neither instruction changes X.
			_buffer.Branches[branchIndex] = _buffer.Branches[branchIndex] with { Target = targetLabel };
			_referencedLabelNames.Add(targetLabel);
			_unrelocatableLabelNames.Add(targetLabel);
			return true;
		}
		return false;
	}

	private bool TryFoldConstantAddressDisplacement(M68kInstructionDataflow dataflow)
	{
		var instructions = ExecutableCandidates(dataflow);
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var load = instructions[index];
			var add = instructions[index + 1];
			// Allocation may copy an incoming address to its result register
			// between materializing the displacement and applying ADDA/SUBA.
			// MOVEA does not change the constant or the condition codes.
			M68kEmittedInstruction? copy = null;
			if ((add.Opcode & 0xF1F8) == 0x2048 && add.Length == 2 &&
				index + 2 < instructions.Count)
			{
				copy = add;
				add = instructions[index + 2];
			}
			var loadImmediate = (load.Opcode & 0xF100) == 0x7000 && load.Length == 2 ||
				(load.Opcode & 0xF1FF) == 0x203C && load.Length == 6 ||
				(load.Opcode & 0xF1FF) == 0x303C && load.Length == 4;
			if (!loadImmediate || (add.Opcode & 0xF1F8) is not
				(0xD1C0 or 0x91C0 or 0xD0C0 or 0x90C0) || add.Length != 2 ||
				(copy is { } move
					? move.Offset != load.Offset + load.Length || add.Offset != move.Offset + move.Length ||
					  ((move.Opcode >> 9) & 7) != ((add.Opcode >> 9) & 7) || HasAddressFixup(move)
					: add.Offset != load.Offset + load.Length) ||
				!CanFoldAcrossUnreferencedIlLabels(load.Offset, add.Offset + add.Length) ||
				HasInternalLabel(load) || HasAddressFixup(load)) continue;
			var temporary = (load.Opcode >> 9) & 7;
			if ((add.Opcode & 7) != temporary ||
				!dataflow.GetDataValueBefore(add.Offset, temporary).IsExact(out var value) ||
				!dataflow.TryGetFacts(load.Offset, out var loadFacts) ||
				!dataflow.TryGetFacts(add.Offset, out var facts) ||
				(facts.LiveDataAfter & (1 << temporary)) != 0 ||
				(facts.LiveConditionsAfter & loadFacts.Effects.WritesConditions) !=
					M68kConditionCodeSet.None) continue;

			var operand = (add.Opcode & 0x0100) != 0
				? unchecked((int)value) : unchecked((short)value);
			var displacement = (add.Opcode & 0xF000) == 0x9000 ? -(long)operand : operand;
			var address = (add.Opcode >> 9) & 7;
			if (copy == null && index > 0 && TryCombineAddressLiteral(instructions, index - 1, index + 1,
				unchecked((int)displacement), address, dataflow)) return true;
			if (displacement is < short.MinValue or > short.MaxValue) continue;
			var sourceAddress = copy is { } addressCopy ? addressCopy.Opcode & 7 : address;
			_buffer.WriteWord(load.Offset, 0x41E8 | (address << 9) | sourceAddress);
			_buffer.WriteWord(load.Offset + 2, unchecked((ushort)(short)displacement));
			_buffer.InstructionEffectOverrides.Remove(load.Offset);
			if (copy is { } removedCopy) _buffer.InstructionEffectOverrides.Remove(removedCopy.Offset);
			_buffer.InstructionEffectOverrides.Remove(add.Offset);
			MoveLabelsToOffset(load.Offset + 2, add.Offset + add.Length, load.Offset);
			var removed = add.Offset + add.Length - load.Offset - 4;
			if (removed != 0) _buffer.RemoveBytes(load.Offset + 4, removed);
			return true;
		}
		return false;
	}

	private bool CanTailCallWithSharedReturn(string label)
	{
		return _buffer.Labels.TryGetValue(label, out var targetOffset) && HasNoStackAccess(targetOffset);
	}

	private bool HasNoStackAccess(int targetOffset) => CalleeAvoidsAddress(targetOffset, 128, 128);

	private bool CalleeAvoidsAddress(int targetOffset, int reads, int writes, int depth = 0)
	{
		bool ordinaryAddress = ((reads | writes) & 0x80) == 0;
		var instructions = GetCallTargetInstructions(targetOffset, out var end);
		if (instructions is null) return false;
		var pending = new Stack<int>();
		var visited = new HashSet<int>();
		pending.Push(targetOffset);
		while (pending.TryPop(out var offset))
		{
			if (!visited.Add(offset)) continue;
			if (offset < targetOffset || offset >= end ||
				!TryGetInstructionIndex(instructions, offset, out var index))
				return false;
			var instruction = instructions[index];
			if (!instruction.IsDecoded) return false;
			if (ordinaryAddress && visited.Count > 96) return false;
			if (instruction.Opcode == 0x4E75) continue;
			// A direct wrapper can forward the same address through a
			// nested call or tail jump. Keep the stack-layout proof local.
			if (ordinaryAddress && depth < 2 && instruction.TargetOffset is int child)
			{
				if (instruction.Kind == M68kInstructionKind.Call)
				{
					if (!TryGetRegisterCallEffects(instruction, out _) ||
						!CalleeAvoidsAddress(child, reads, writes, depth + 1)) return false;
					pending.Push(offset + instruction.Length);
					continue;
				}
				if (instruction.Kind == M68kInstructionKind.UnconditionalBranch &&
					(child < targetOffset || child >= end) &&
					((instruction.Opcode & 0xFF00) == 0x6000 && TryGetBranch(offset, out var tail) &&
					 tail.Target.StartsWith("method:", StringComparison.Ordinal) ||
					 instruction.Opcode == 0x4EF9 && _buffer.Addresses.Any(a => a.Offset == offset + 2 &&
						!a.External && a.Addend == 0 && a.Target.StartsWith("method:", StringComparison.Ordinal))))
				{
					if (!CalleeAvoidsAddress(child, reads, writes, depth + 1)) return false;
					continue;
				}
			}
			if (instruction.Kind is M68kInstructionKind.Call or M68kInstructionKind.Return ||
				instruction.IsNonReturning) return false;
			// TargetOffset identifies the label, not an absolute relocation's
			// addend. A jump past a labeled RTS could actually enter code that
			// reads the incoming stack, invalidating the tail-call proof.
			if (HasControlTransferAddend(instruction)) return false;
			var effects = M68kInstructionDataflow.GetEffects(instruction);
			// A shared return forbids all stack accesses. Other callers
			// can test individual address reads and writes independently.
			if (effects.IsBarrier || (effects.UsesAddress & reads) != 0 ||
				(effects.DefinesAddress & writes) != 0 ||
				ordinaryAddress && _assembler.TryGetInstructionEffects(offset, out _))
				return false;
			if (instruction.Kind is M68kInstructionKind.UnconditionalBranch or
				M68kInstructionKind.ConditionalBranch or M68kInstructionKind.Dbcc)
			{
				if (instruction.TargetOffset is not { } branchTarget) return false;
				pending.Push(branchTarget);
			}
			if (instruction.Kind != M68kInstructionKind.UnconditionalBranch)
				pending.Push(instruction.Offset + instruction.Length);
		}
		return true;
	}

	private int[] ControlFlowMethodEnds() => _addressFixupOffsets is null
		? BuildControlFlowMethodEnds()
		: _controlFlowMethodEnds ??= BuildControlFlowMethodEnds();

	private int[] BuildControlFlowMethodEnds() => _buffer.Labels.MethodEndLabelNames
		.Select(name => _buffer.Labels[name]).Distinct().Order().ToArray();

	private IReadOnlyList<M68kEmittedInstruction>? GetCallTargetInstructions(
		int targetOffset, out int end)
	{
		end = _buffer.Labels.MethodEndAfter(targetOffset) ?? -1;
		if (end < 0) return null;
		var start = _buffer.Labels.MethodEndAtOrBefore(targetOffset) ?? 0;
		// Decode from the emitted method boundary, never from the target:
		// exact-offset lookups must reject targets inside instruction operands.
		return _assembler.GetExecutableInstructionRange(start, end);
	}

	private static bool TryFollowPlainBranches(
		M68kEmittedInstruction branch,
		IReadOnlyList<M68kEmittedInstruction> instructions,
		int[] methodEnds,
		HashSet<int> seen,
		out M68kEmittedInstruction terminal)
	{
		terminal = default;
		// Method ends are sorted and distinct. Keep the inclusive start and
		// exclusive end bounds without scanning all methods for every branch.
		var nextEnd = Array.BinarySearch(methodEnds, branch.Offset);
		nextEnd = nextEnd < 0 ? ~nextEnd : nextEnd + 1;
		var end = nextEnd < methodEnds.Length ? methodEnds[nextEnd] : int.MaxValue;
		var start = nextEnd == 0 ? 0 : methodEnds[nextEnd - 1];
		seen.Clear();
		seen.Add(branch.Offset);
		while ((branch.Opcode & 0xFF00) == 0x6000 &&
			branch.Kind == M68kInstructionKind.UnconditionalBranch &&
			branch.TargetOffset is { } target && target >= start && target < end &&
			seen.Add(target) && TryInstructionAt(instructions, target, out var next) && next.IsDecoded)
		{
			if ((next.Opcode & 0xFF00) != 0x6000)
			{
				terminal = next;
				return true;
			}
			branch = next;
		}
		return false;
	}

	private bool CanReachControlFlowTarget(int branchOffset, int target)
	{
		var opcode = _buffer.ReadWord(branchOffset);
		var displacement = target - (branchOffset + 2);
		return (opcode & 0xF000) == 0x6000 && (opcode & 0xFF) != 0
			? displacement is >= sbyte.MinValue and <= sbyte.MaxValue && displacement != 0
			: displacement is >= short.MinValue and <= short.MaxValue;
	}
}
