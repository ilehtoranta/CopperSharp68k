/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// Substitute only the ordinary SSA copies after ABI entry. The unused
	// argument pass removes redundant caller setup without changing the ABI.
	internal static bool MergeEquivalentArguments(M68kMachineFunction f,
		IEnumerable<(int First, int Second)> pairs, M68kCpuTarget cpu)
	{
		if (f.Blocks is not [var block] || block.Phis.Count != 0 ||
			f.Values.Values.Any(v => v.IsRegisterPair || v.IsGcReference) ||
			block.Instructions.Any(i => i.MayThrow || i.IsSafepoint || i.LogicalCall != null ||
				i.MemoryEffect != M68kMachineMemoryEffect.None || i.Operation is not
					(Op.Argument or Op.Copy or Op.Constant or Op.Add or Op.Subtract or Op.Xor or
					 Op.Or or Op.And or Op.Shift or Op.Return))) return false;
		var counts = M68kConditionFlowOptimizer.BuildUseCounts(f);
		var values = new Dictionary<int, int>();
		foreach (var op in block.Instructions)
		{
			if (op is not { Operation: Op.Argument, ArgumentIndex: int index, Definitions: [var raw] } ||
				counts.GetValueOrDefault(raw) != 1 || f.Values[raw].PrecoloredRegister is not (>= M68kRegister.D0 and <= M68kRegister.D7))
				continue;
			var copy = block.Instructions.Find(i => i.Operation == Op.Copy && i.Uses is [var input] && input == raw);
			if (copy is not { Definitions: [var value], SourceInstruction: null } ||
				f.Values[value] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
					PrecoloredRegister: null, IsGcReference: false }) continue;
			if (!values.TryAdd(index, value)) return false;
		}
		// Every entry copy must dominate all consumers even if argument
		// adapters were emitted in reverse order.
		int firstUse = block.Instructions.FindIndex(i => i.Uses.Any(values.ContainsValue));
		if (firstUse < 0 || block.Instructions.Skip(firstUse).Any(i => i.Definitions.Any(values.ContainsValue)))
			return false;
		var substitutions = new Dictionary<int, int>();
		foreach (var (first, second) in pairs)
			if (values.TryGetValue(first, out int source) && values.TryGetValue(second, out int target) &&
				CanSubstitute(f, target, source)) substitutions.TryAdd(target, source);
		if (substitutions.Count == 0) return false;
		ApplySubstitutions(f, substitutions);
		f.OptimizationStatistics = Run(f, cpu);
		return true;
	}
}
