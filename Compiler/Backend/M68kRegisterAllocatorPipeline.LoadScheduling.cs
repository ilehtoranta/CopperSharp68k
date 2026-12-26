/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kRegisterAllocatorPipeline
{
	// A list of independent native reads followed by an integer reduction
	// can exhaust the data registers. Keep every access in source order but
	// start consuming its result as soon as the arithmetic inputs are ready.
	private static void ScheduleSpilledReduction(M68kMachineFunction f, ref M68kLivenessInfo liveness,
		ref M68kInstructionLiveness instructions, ref M68kInterferenceGraph graph, ref M68kAllocationResult allocation)
	{
		if (f.Blocks is not [var block] || block.Phis.Count != 0 || block.IsExceptionEntry ||
			block.ActiveExceptionRegionIds.Count != 0 || block.Successors.Count != 0 ||
			f.HasExceptionHandlers || f.ExceptionRegions.Count != 0 || f.HasDynamicStackAllocation ||
			f.ManagedByrefTypes.Count != 0 || f.ArgumentHomes.Count != 0 || f.LocalHomes.Count != 0 ||
			f.SourceMethod?.PreserveScratchRegisters == true ||
			f.Values.Values.Any(v => v.Kind != CilStackValueKind.Int32 || v.Width != M68kMachineValueWidth.Long ||
				v.IsGcReference || v.IsSpillTemporary || v.PrecoloredRegister != null)) return;
		var code = block.Instructions;
		if (code.Count is < 8 or > 192 || code[^1] is not { Operation: Op.Return, Uses.Length: 1 }) return;
		var last = code.FindLastIndex(op => op.Operation == Op.Call);
		if (last < 2 || last >= code.Count - 2) return;

		// The APTR long read has a call-shaped IR node. Its emitter needs
		// neither a physical call nor an ABI shuffle. No other call, store,
		// checked arithmetic, volatile access or flag dependency may cross.
		var ready = new HashSet<int>();
		var ordered = new List<M68kMachineInstruction>(code.Count);
		int next = last + 1;
		for (int n = 0; n <= last; n++)
		{
			var op = code[n];
			if (op.Operation == Op.Call)
			{
				if (!op.AllowsAddressRegisterResult || op.Uses.Length != 1 || op.Definitions.Length != 1 ||
					!op.Clobbers.IsEmpty || op.LogicalCall != null || op.SourceInstruction?.IsVolatile == true ||
					(op.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0 || op.RequiresLiveCallerFrame ||
					op.ProducesConditionCodes || op.ConsumesConditionCodes || op.TransportsManagedByrefOwner)
					return;
			}
			else if (op.Operation is not (Op.Copy or Op.Constant) || !M68kMachineOptimizer.IsPlainInteger(f, op))
				return;
			ordered.Add(op);
			ready.Add(op.Definitions[0]);
			if (op.Operation != Op.Call) continue;
			while (next < code.Count - 1)
			{
				var use = code[next];
				if (!M68kMachineOptimizer.IsPlainInteger(f, use)) return;
				if (!use.Uses.All(ready.Contains)) break;
				ordered.Add(use);
				ready.Add(use.Definitions[0]);
				next++;
			}
		}
		if (next != code.Count - 1 || ordered[last] == code[last]) return;
		ordered.Add(code[^1]);

		var original = code.ToArray();
		code.Clear();
		code.AddRange(ordered);
		var blocks = M68kLivenessAnalysis.Analyze(f);
		var trial = M68kInterferenceBuilder.Build(f, blocks);
		var colored = M68kGraphColoringAllocator.Allocate(f, trial);
		var old = allocation.Registers;
		if (colored.SpilledValues.Count == 0 && Saves(colored).IsSubsetOf(Saves(allocation)) &&
			Moves(trial, colored) <= graph.CopyPreferences.Count(p =>
				!old.TryGetValue(p.Left, out var a) || !old.TryGetValue(p.Right, out var b) || a != b))
		{
			liveness = blocks;
			instructions = M68kLivenessAnalysis.AnalyzeInstructions(f, blocks);
			graph = trial;
			allocation = colored;
			return;
		}
		code.Clear();
		code.AddRange(original);
	}
}
