/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Form one expression at a time instead of keeping all the independent
	// intermediates alive until the final reduction. Stay within straight-line
	// SSA regions so each boundary has exactly the same live values afterwards.
	internal static bool ScheduleIntegerExpressions(M68kMachineFunction function)
	{
		if (function.HasExceptionHandlers || function.HasDynamicStackAllocation) return false;
		M68kLivenessInfo? liveness = null;
		bool changed = false;
		foreach (var block in function.Blocks)
		{
			var code = block.Instructions;
			if (code.Count < 8 || block.IsExceptionEntry || block.ActiveExceptionRegionIds.Count != 0) continue;
			int cursor = code.Count;
			HashSet<int>? live = null;
			for (int end = code.Count; end > 0;)
			{
				int start = end;
				while (start > 0 && IsPlainInteger(function, code[start - 1])) start--;
				// Bound the dependency walk and avoid spending time on small expressions.
				if (end - start is >= 8 and <= 96)
				{
					liveness ??= M68kLivenessAnalysis.Analyze(function);
					live ??= new(liveness.LiveOut[block.Id]);
					while (cursor > end)
					{
						var op = code[--cursor];
						live.ExceptWith(op.Definitions);
						live.UnionWith(op.Uses);
					}
					changed |= TrySchedule(code, start, end, live);
				}
				end = start - 1; // skip the boundary instruction
			}
		}
		return changed;

		bool TrySchedule(List<M68kMachineInstruction> code, int start, int end, HashSet<int> liveOut)
		{
			var original = code.GetRange(start, end - start);
			var before = Pressure(original, liveOut);
			if (before.Peak < 7) return false;

			var producers = new Dictionary<int, M68kMachineInstruction>();
			var consumed = new HashSet<int>();
			foreach (var op in original)
			{
				producers.Add(op.Definitions[0], op);
				consumed.UnionWith(op.Uses);
			}
			var order = new List<M68kMachineInstruction>(original.Count);
			foreach (var op in original)
			{
				int result = op.Definitions[0];
				if (!consumed.Contains(result) || liveOut.Contains(result)) Emit(result);
			}
			if (order.Count != original.Count) return false;
			var after = Pressure(order, liveOut);
			if (after.Peak >= before.Peak || after.DataPeak > before.DataPeak || after.Total >= before.Total)
				return false;
			for (int n = 0; n < order.Count; n++) code[start + n] = order[n];
			return true;

			void Emit(int value)
			{
				// A shared producer is emitted once, just before its first use.
				if (!producers.Remove(value, out var op)) return;
				foreach (int input in op.Uses) Emit(input);
				order.Add(op);
			}
		}

		(int Peak, int DataPeak, int Total) Pressure(List<M68kMachineInstruction> order, HashSet<int> liveOut)
		{
			var live = new HashSet<int>(liveOut);
			int peak = 0, dataPeak = 0, total = 0;
			for (int n = order.Count - 1; n >= 0; n--)
			{
				live.Remove(order[n].Definitions[0]);
				live.UnionWith(order[n].Uses);
				int count = 0, dataOnly = 0;
				foreach (int id in live)
				{
					var allowed = function.Values[id].AllowedRegisters;
					if (!allowed.Overlaps(M68kRegisterSet.Data)) continue;
					count++;
					if (!allowed.Overlaps(M68kRegisterSet.Address)) dataOnly++;
				}
				peak = Math.Max(peak, count);
				dataPeak = Math.Max(dataPeak, dataOnly);
				total += count;
			}
			return (peak, dataPeak, total);
		}
	}
}
