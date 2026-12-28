/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kAssembler
{
	// Keep the two memory instructions and their endpoint separate.
	// Ordinary displacement folding can shorten either, but deleting one
	// collapses two anchors and invalidates the proof.
	private readonly List<(string Write, string Read, string End, int Destination, int Source)> _separateWords = [];

	internal void RecordSeparateFrameWords(int store, int load)
	{
		if (store + 4 != load || load + 4 != Offset) return;
		int write = _buffer.ReadWord(store), read = _buffer.ReadWord(load);
		if ((write & 0xF1F8) != 0x2140 || (read & 0xF1F8) != 0x2028 ||
			_buffer.ReadWord(store + 2) != 0 || _buffer.ReadWord(load + 2) != 0) return;
		int destination = write >> 9 & 7, source = read & 7;
		if (destination == source || destination == 7 || source == 7) return;
		string key = $"frame-word:{_separateWords.Count}";
		_buffer.AnalysisAnchors[key + ":store"] = store;
		_buffer.AnalysisAnchors[key + ":load"] = load;
		_buffer.AnalysisAnchors[key + ":end"] = Offset;
		_separateWords.Add((key + ":store", key + ":load", key + ":end", destination, source));
	}

	internal bool SeparateFrameWords(M68kEmittedInstruction store, M68kEmittedInstruction load)
	{
		foreach (var pair in _separateWords)
			if ((store.Opcode >> 9 & 7) == pair.Destination && (load.Opcode & 7) == pair.Source &&
				_buffer.AnalysisAnchors.TryGetValue(pair.Write, out int a) && a == store.Offset &&
				_buffer.AnalysisAnchors.TryGetValue(pair.Read, out int b) && b == load.Offset &&
				_buffer.AnalysisAnchors.TryGetValue(pair.End, out int end) && end == load.Offset + 2) return true;
		return false;
	}
}
