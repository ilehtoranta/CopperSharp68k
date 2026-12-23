/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kRegisterAllocatorPipeline
{
	// A fixed result may have been copied away from the destination of a
	// later commutative operation. Exchange the two colors on the intervening
	// arithmetic only. Both boundary moves disappear, and all interior
	// source/destination equalities stay unchanged.
	private static M68kAllocationResult ReuseArithmeticOperands(M68kMachineFunction f,
		M68kInstructionLiveness live, M68kInterferenceGraph graph, M68kAllocationResult allocation)
	{
		if (f.HasExceptionHandlers || f.Values.Values.Any(v => v.IsGcReference || v.IsRegisterPair))
			return allocation;
		Dictionary<int, M68kAllocatedLocation>? updated = null;
		M68kRegister Reg(int v) => (updated ?? allocation.Registers)[v].Register;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			for (int n = 1; n + 1 < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.Copy, Uses: [var raw], Definitions: [var start] } copy ||
					code[n - 1] is not { Operation: Op.Call, Definitions: [var result] } || result != raw ||
					f.Values[raw].PrecoloredRegister != M68kRegister.D0 || Reg(start) != M68kRegister.D1 ||
					f.Values[start].Kind != CilStackValueKind.Int32 || f.Values[start].Width != M68kMachineValueWidth.Long ||
					live.LiveAfter[copy.Id].Any(v => v != start && Reg(v) <= M68kRegister.D1)) continue;

				var window = new HashSet<int> { start };
				for (int j = n + 1; j < code.Count && j <= n + 12; j++)
				{
					var op = code[j];
					if (!M68kMachineOptimizer.IsPlainInteger(f, op)) break;
					if (op.Operation is Op.Add or Op.And or Op.Or or Op.Xor &&
						op.Uses is [var left, var right] && op.Definitions is [var dest] &&
						Reg(dest) == M68kRegister.D0 && Reg(left) is >= M68kRegister.D2 and <= M68kRegister.D7 &&
						Reg(right) == M68kRegister.D1 && window.Contains(right) &&
						!live.LiveAfter[op.Id].Overlaps(window) &&
						live.LiveBefore[op.Id].All(v => v == right || Reg(v) > M68kRegister.D1) &&
						window.All(v => Legal(v, window)))
					{
						updated ??= new(allocation.Registers);
						foreach (int v in window)
							updated[v] = new(Other(Reg(v)), false);
						n = j;
						break;
					}
					if (op.Uses.Any(v => Reg(v) <= M68kRegister.D1 && !window.Contains(v))) break;
					if (Reg(op.Definitions[0]) <= M68kRegister.D1) window.Add(op.Definitions[0]);
				}
			}
		}
		return updated == null ? allocation : allocation with { Registers = updated };

		static M68kRegister Other(M68kRegister r) => r == M68kRegister.D0 ? M68kRegister.D1 : M68kRegister.D0;

		bool Legal(int v, HashSet<int> window)
		{
			var next = Other(Reg(v));
			return f.Values[v].PrecoloredRegister == null && f.Values[v].AllowedRegisters.Contains(next) &&
				!graph.ForbiddenRegisters.GetValueOrDefault(v).Contains(next) &&
				!graph.Neighbors(v).Any(u => !window.Contains(u) && Reg(u) == next);
		}
	}
}
