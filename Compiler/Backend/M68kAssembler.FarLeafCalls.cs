/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	internal IReadOnlySet<string>? FarLeafCallTargets { get; set; }

	private int InlineFarLeafCalls()
	{
		const int callBytes = 6;
		if (FarLeafCallTargets is not { Count: > 0 } targets ||
			_buffer.DataStartOffset is not { } codeEnd || _longAlignmentLabels.Count != 0)
			return 0;

		var leaves = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
		var replacements = new Dictionary<int, byte[]>();
		foreach (var fixup in _addresses)
		{
			var call = fixup.Offset - 2;
			if (fixup.External || !fixup.CanRelaxToPcRelative || fixup.Addend != 0 ||
				call < 0 || call + callBytes > codeEnd || _buffer.ReadWord(call) != 0x4EB9 ||
				!targets.Contains(fixup.Target) ||
				_labels.HasOffset(call + 2) || _labels.HasOffset(call + 4))
				continue;

			if (!leaves.TryGetValue(fixup.Target, out var body))
			{
				body = ReadFarLeafBody(fixup.Target, callBytes, codeEnd);
				leaves.Add(fixup.Target, body);
			}
			if (body is not null) replacements.Add(call, body);
		}
		if (replacements.Count == 0) return 0;

		// Near calls have already been relaxed. Keep the original method for
		// those callers and for any use of its address.
		_addresses.RemoveAll(fixup => replacements.ContainsKey(fixup.Offset - 2));
		var removals = new List<(int Offset, int Count)>();
		foreach (var (call, body) in replacements)
		{
			for (var i = 0; i < body.Length; i++) _bytes[call + i] = body[i];
			var saved = callBytes - body.Length;
			if (saved != 0) removals.Add((call + body.Length, saved));
			RecordCodeSizeRewrite(nameof(M68kCodeSizeOptions.InlineFarLeafCalls), saved);
		}
		_buffer.RemoveByteRanges(removals);
		return removals.Sum(range => range.Count);
	}

	private byte[]? ReadFarLeafBody(string target, int callBytes, int codeEnd)
	{
		if (!_labels.TryGetValue(target, out var start) ||
			!_labels.TryGetValue(target + ":end", out var end) ||
			end > codeEnd || end - start < 4 || end - start > callBytes + 2 ||
			_addresses.Any(fixup => fixup.Offset >= start && fixup.Offset < end) ||
			_pcRelative.Any(fixup => fixup.DisplacementOffset >= start && fixup.DisplacementOffset < end))
			return null;

		var instructions = GetExecutableInstructionRange(start, end);
		if (instructions.Count < 2 || instructions[^1].Opcode != 0x4E75 ||
			instructions[^1].Offset != end - 2 ||
			instructions.Take(instructions.Count - 1).Any(instruction => !IsFarLeafInstruction(instruction)))
			return null;
		return _bytes.GetRange(start, end - start - 2).ToArray();
	}

	private bool IsFarLeafInstruction(M68kEmittedInstruction instruction, bool retainsCallFrame = false)
	{
		if (!instruction.IsDecoded || instruction.Kind != M68kInstructionKind.Normal ||
			TryGetInstructionEffects(instruction.Offset, out _))
			return false;
		var opcode = instruction.Opcode;
		var moveQ = (opcode & 0xF100) == 0x7000;
		var moveOrLea = (opcode >> 12) is 1 or 2 or 3 || (opcode & 0xF1C0) == 0x41C0;
		var quickArithmetic = (opcode & 0xF000) == 0x5000 && (opcode & 0x00C0) != 0x00C0;
		if (!moveQ && !quickArithmetic &&
			(!moveOrLea || (opcode & 0x3F) is 0x3A or 0x3B))
			return false;
		var effects = M68kInstructionDataflow.GetEffects(instruction);
		const int stackPointer = 1 << 7;
		return !effects.IsBarrier && (retainsCallFrame || (effects.StackDelta == 0 &&
			((effects.UsesAddress | effects.DefinesAddress) & stackPointer) == 0));
	}
}
