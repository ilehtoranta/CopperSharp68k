/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

/// <summary>
/// Moves repeated low-byte result tests from internal call sites to all RTS
/// exits of the called routine. Calls do not define the 68000 condition codes,
/// so a single test at each return is equivalent to testing D0 after every
/// call. The rewrite is retained only when it removes more tests than it adds.
/// </summary>
internal sealed class M68kRepeatedCallResultTestOptimizer
{
	internal sealed record Statistics(
		int Targets,
		int TestsRemoved,
		int TestsInserted)
	{
		internal int NetBytesSaved =>
			checked((TestsRemoved - TestsInserted) * 2);

		internal static Statistics Empty { get; } = new(0, 0, 0);
	}

	private sealed record Candidate(
		int TargetOffset,
		IReadOnlyList<int> TestOffsets,
		IReadOnlySet<int> ReturnOffsets);

	private readonly M68kAssembler _assembler;
	private readonly M68kAssemblyBuffer _buffer;

	internal M68kRepeatedCallResultTestOptimizer(
		M68kAssembler assembler,
		M68kAssemblyBuffer buffer)
	{
		_assembler = assembler;
		_buffer = buffer;
	}

	internal Statistics Run()
	{
		var bytes = Run(longResult: false);
		if (_assembler.GeneratedCodeSizeOptions is not { OptimizeRomRegisterTransfers: true, SizeFirstCosts: true })
			return bytes;
		// Run after sharing low-byte tests. A shared exit may now test
		// only the low byte, which is not sufficient for a wider result.
		var longs = Run(longResult: true);
		return new Statistics(bytes.Targets + longs.Targets, bytes.TestsRemoved + longs.TestsRemoved, bytes.TestsInserted);
	}

	private Statistics Run(bool longResult)
	{
		IReadOnlyList<M68kEmittedInstruction> instructions;
		_assembler.BeginInstructionAnalysisRound();
		try
		{
			instructions = _assembler.GetExecutableInstructionStream();
		}
		finally
		{
			_assembler.EndInstructionAnalysisRound();
		}
		if (instructions.Count < 3)
			return Statistics.Empty;

		var indexByOffset = instructions
			.Select((instruction, index) => (instruction.Offset, Index: index))
			.ToDictionary(static item => item.Offset, static item => item.Index);
		// The code generator places bookkeeping labels at many fall-through
		// instruction boundaries. Only a referenced label makes the test an
		// independent entry that cannot be removed safely.
		var entryOffsets = instructions
			.Where(static instruction => instruction.TargetOffset.HasValue)
			.Select(static instruction => instruction.TargetOffset!.Value)
			.ToHashSet();
		foreach (var address in _buffer.Addresses)
		{
			if (!address.External &&
				_buffer.Labels.TryGetValue(address.Target, out var targetOffset))
			{
				entryOffsets.Add(targetOffset);
				entryOffsets.Add(targetOffset + address.Addend);
			}
		}
		foreach (var pcRelative in _buffer.PcRelative)
		{
			if (_buffer.Labels.TryGetValue(pcRelative.Target, out var targetOffset))
				entryOffsets.Add(targetOffset);
		}
		bool compact = _assembler.GeneratedCodeSizeOptions is
			{ OptimizeRomRegisterTransfers: true, SizeFirstCosts: true };
		var testsByTarget = new Dictionary<int, List<int>>();
		for (var index = 0; index + 1 < instructions.Count; index++)
		{
			var call = instructions[index];
			var test = instructions[index + 1];
			if (call.Kind != M68kInstructionKind.Call ||
				call.ExternalTarget ||
				call.IsNonReturning ||
				call.TargetOffset is not { } targetOffset ||
				!indexByOffset.ContainsKey(targetOffset) ||
				call.Offset + call.Length != test.Offset ||
				test.Opcode != (longResult ? 0x4A80 : 0x4A00) ||
				test.Length != 2 ||
				entryOffsets.Contains(test.Offset))
			{
				continue;
			}

			if (!testsByTarget.TryGetValue(targetOffset, out var tests))
			{
				tests = new List<int>();
				testsByTarget.Add(targetOffset, tests);
			}
			tests.Add(test.Offset);
		}
		if (testsByTarget.Count == 0)
			return Statistics.Empty;

		var candidates = new List<Candidate>();
		foreach (var (targetOffset, testOffsets) in testsByTarget)
		{
			if (TryFindReturnOffsets(
					targetOffset,
					instructions,
					indexByOffset,
					compact, longResult,
					out var returnOffsets) && (!longResult || returnOffsets.Count == 0))
			{
				candidates.Add(new Candidate(
					targetOffset,
					testOffsets,
					returnOffsets));
			}
		}

		var selected = new List<Candidate>();
		var insertedReturns = new HashSet<int>();
		while (true)
		{
			Candidate? best = null;
			var bestSaving = 0;
			foreach (var candidate in candidates)
			{
				if (selected.Contains(candidate))
					continue;
				var addedReturns = candidate.ReturnOffsets.Count(offset =>
					!insertedReturns.Contains(offset));
				var saving = candidate.TestOffsets.Count - addedReturns;
				if (saving > bestSaving)
				{
					best = candidate;
					bestSaving = saving;
				}
			}
			if (best is null)
				break;

			selected.Add(best);
			insertedReturns.UnionWith(best.ReturnOffsets);
		}
		if (selected.Count == 0)
			return Statistics.Empty;

		var removedTests = selected
			.SelectMany(static candidate => candidate.TestOffsets)
			.ToHashSet();
		var edits = removedTests
			.Select(static offset => (Offset: offset, Insert: false))
			.Concat(insertedReturns.Select(static offset =>
				(Offset: offset, Insert: true)))
			.OrderByDescending(static edit => edit.Offset)
			.ToArray();
		foreach (var edit in edits)
		{
			if (edit.Insert)
			{
				// Labels at an RTS must continue to name the new test so every
				// branch into a shared epilogue observes the forwarded condition.
				_buffer.InsertBytes(edit.Offset, 2);
				_buffer.WriteWord(edit.Offset, 0x4A00); // TST.B D0
			}
			else
			{
				_buffer.RemoveBytes(edit.Offset, 2);
			}
		}

		return new Statistics(
			selected.Count,
			removedTests.Count,
			insertedReturns.Count);
	}

	private static bool TryFindReturnOffsets(
		int targetOffset,
		IReadOnlyList<M68kEmittedInstruction> instructions,
		IReadOnlyDictionary<int, int> indexByOffset,
		bool trackFlags,
		bool longResult,
		out IReadOnlySet<int> returnOffsets)
	{
		var returns = new HashSet<int>();
		var visited = new HashSet<(int Offset, bool Match)>();
		var pending = new Stack<(int Offset, bool Match)>();
		bool hasReturn = false;
		pending.Push((targetOffset, false));
		while (pending.Count != 0)
		{
			var (offset, match) = pending.Pop();
			if (!visited.Add((offset, match)))
				continue;
			if (!indexByOffset.TryGetValue(offset, out var index))
			{
				returnOffsets = returns;
				return false;
			}

			var instruction = instructions[index];
			if (!instruction.IsDecoded)
			{
				returnOffsets = returns;
				return false;
			}
			if (instruction.IsNonReturning ||
				instruction.Opcode is 0x4E72 or 0x4E73 or 0x4E74 or 0x4E77)
			{
				continue;
			}
			if (instruction.Kind == M68kInstructionKind.Return)
			{
				hasReturn = true;
				if (!match) returns.Add(instruction.Offset);
				continue;
			}

			if (trackFlags)
				match = LeavesResultFlags(instruction, match, longResult);
			var nextOffset = instruction.Offset + instruction.Length;
			switch (instruction.Kind)
			{
				case M68kInstructionKind.UnconditionalBranch:
					if (instruction.ExternalTarget ||
						instruction.TargetOffset is not { } unconditionalTarget)
					{
						returnOffsets = returns;
						return false;
					}
					pending.Push((unconditionalTarget, match));
					break;

				case M68kInstructionKind.ConditionalBranch:
				case M68kInstructionKind.Dbcc:
					if (instruction.ExternalTarget ||
						instruction.TargetOffset is not { } conditionalTarget)
					{
						returnOffsets = returns;
						return false;
					}
					pending.Push((conditionalTarget, match));
					pending.Push((nextOffset, match));
					break;

				default:
					pending.Push((nextOffset, match));
					break;
			}
		}

		returnOffsets = returns;
		return hasReturn;
	}

	// Logical results clear V/C and set N/Z just like a test of the
	// destination. Arithmetic flags and partial writes cannot stand in for
	// a long test. Keep the existing test if any path loses this fact.
	private static bool LeavesResultFlags(M68kEmittedInstruction instruction, bool before, bool longResult)
	{
		if (instruction.Kind == M68kInstructionKind.Normal)
		{
			var op = instruction.Opcode;
			// A sign-extended byte literal loaded in D0 works for either width.
			if ((op & 0xFF00) == 0x7000) return true;
			// Only source-to-D0 forms of move, and, or, and the unary
			// logical operations on D0 guarantee the required flags.
			if (longResult
				? (op & 0xFFC0) is 0x2000 or 0xC080 or 0x8080 ||
					op is 0x4A80 or 0x4280 or 0x4680 or 0x48C0 or 0x0280 or 0x0080 or 0x0A80
				: (op & 0xFFC0) is 0x1000 or 0xC000 or 0x8000 ||
					op is 0x4A00 or 0x4200 or 0x4600 or 0x0200 or 0x0000 or 0x0A00)
				return true;
		}
		if (!before) return false;
		var effects = M68kInstructionDataflow.GetEffects(instruction);
		return !effects.IsBarrier && (effects.DefinesData & 1) == 0 &&
			effects.WritesConditions == M68kConditionCodeSet.None;
	}
}
