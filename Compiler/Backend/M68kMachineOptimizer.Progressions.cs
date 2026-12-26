/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// A scalar leaf can return the sum of (base + index) directly. Do
	// this after the memory pass has proved the base invariant and before
	// allocation assigns preserved registers to the two recurrences.
	internal static bool FoldTerminalProgression(M68kMachineFunction f)
	{
		if (f.Blocks.Count != 4 || f.HasExceptionHandlers || f.ExceptionRegions.Count != 0 ||
			f.HasDynamicStackAllocation || f.LocalHomes.Count != 0 || f.ArgumentHomes.Count != 0 ||
			f.ManagedByrefTypes.Count != 0 || f.SourceMethod?.PreserveScratchRegisters == true ||
			f.Blocks.Any(b => b.IsExceptionEntry || b.ActiveExceptionRegionIds.Count != 0 ||
				b.SuccessorEdges.Any(e => e.Kind != M68kMachineEdgeKind.Normal))) return false;
		var entry = f.Blocks.First(b => b.Id == f.EntryBlockId);
		if (entry.Predecessors.Count != 0 || entry.Successors is not [var header] ||
			entry.Phis.Count != 0) return false;
		var head = f.Blocks.First(b => b.Id == header);
		if (head.Phis.Count != 2 || head.Predecessors.Count != 2 ||
			head.Successors is not [var taken, var other] || taken == other ||
			head.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch,
				Uses: [var test, var bound], SourceInstruction.OpCode: var branch, BranchCondition: null } condition ||
			branch != OpCodes.Blt && branch != OpCodes.Blt_S && branch != OpCodes.Blt_Un &&
			branch != OpCodes.Blt_Un_S) return false;
		var body = f.Blocks.First(b => b.Id == taken);
		var exit = f.Blocks.First(b => b.Id == other);
		if (body.Predecessors is not [var from] || from != header ||
			body.Successors is not [var back] || back != header ||
			exit.Predecessors is not [var prior] || prior != header || exit.Successors.Count != 0 ||
			exit.Instructions.LastOrDefault() is not { Operation: Op.Return, Uses: [var value] } ret)
			return false;

		var scratch = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1);
		if (scratch.Overlaps(f.ReservedRegisters) || f.Values.Values.Any(v =>
			v.Kind != CilStackValueKind.Int32 || v.Width != M68kMachineValueWidth.Long ||
			v.IsGcReference || v.IsSpillTemporary || v.PrecoloredRegister != null)) return false;

		// Follow only SSA copies and single-predecessor phis. No load in
		// the loop may be promoted by this pass, even on a nonempty path.
		var aliases = new Dictionary<int, int>();
		var defs = new Dictionary<int, M68kMachineInstruction>();
		M68kMachineInstruction? input = null;
		foreach (var block in f.Blocks)
		{
			foreach (var p in block.Phis)
				if (p.Inputs.Count == 1) aliases[p.Definition] = p.Inputs.Values.Single();
			foreach (var op in block.Instructions)
			{
				if (op.IsSafepoint || op.LogicalCall != null || op.SourceInstruction?.IsVolatile == true ||
					op.ProducesConditionCodes || op.ConsumesConditionCodes || op.RequiresLiveCallerFrame ||
					op.TransportsManagedByrefOwner) return false;
				if (block == entry && op.Operation is Op.Argument or Op.Load or Op.ArgumentLoad &&
					op.Uses.Length == 0 && op.Definitions.Length == 1 && input == null)
				{
					input = op;
					continue;
				}
				if (op.MayThrow || !op.ExactMemoryAccesses.IsDefaultOrEmpty || !op.Clobbers.IsEmpty) return false;
				if (op == condition || op == ret ||
					(block == entry || block == body) && op == block.Instructions[^1] && op.Operation == Op.Branch)
				{
					if (op.MemoryEffect != M68kMachineMemoryEffect.None) return false;
					continue;
				}
				// With no frame home, stloc only defines the new SSA name.
				var plain = op.Operation == Op.Copy && op.MemoryEffect == M68kMachineMemoryEffect.Write &&
					op.SourceInstruction?.OpCode.Name?.StartsWith("stloc", StringComparison.Ordinal) == true
					? op with { MemoryEffect = M68kMachineMemoryEffect.None } : op;
				if (plain.Operation is not (Op.Copy or Op.Add or Op.Constant) || !IsPlainInteger(f, plain))
					return false;
				if (op.Operation == Op.Copy) aliases[op.Definitions[0]] = op.Uses[0];
				else defs.Add(op.Definitions[0], op);
			}
		}

		int index = Root(test), sum = Root(value);
		if (input == null || index == sum ||
			head.Phis.Find(p => p.Definition == index) is not { } counter ||
			head.Phis.Find(p => p.Definition == sum) is not { } total ||
			!Literal(counter.Inputs[entry.Id], out int start) || start < 0 ||
			!Literal(total.Inputs[entry.Id], out int seed) || !Literal(bound, out int limit) ||
			!Add(counter.Inputs[body.Id], out int a, out int b) ||
			!(a == index && One(b) || b == index && One(a)) ||
			!Add(total.Inputs[body.Id], out int x, out int y)) return false;
		if (limit <= start) return false;
		int count = limit - start;
		if (!M68kTargetCostModel.TryPlanProgressionScale(count,
			out int shift, out int adjust, out int tail)) return false;
		if (!Add(x, out int left, out int right))
		{
			if (!Add(y, out left, out right)) return false;
			y = x;
		}
		int source = input.Definitions[0];
		if (!new HashSet<int> { left, right, y }.SetEquals([source, index, sum]) ||
			!f.Values[source].AllowedRegisters.Overlaps(scratch)) return false;

		// All arithmetic wraps at 32 bits. At most two inputs are live at
		// once, even for (2^k +/- 1) * 2^j terms.
		int delta = unchecked(seed + start * count + count * (count - 1) / 2);
		int instructions = f.Blocks.Sum(block => block.Instructions.Count);
		int phis = f.Blocks.Sum(block => block.Phis.Count);
		int offset = condition.IlOffset;
		int result = NewData();
		entry.Instructions.Clear();
		entry.Instructions.Add(input);
		entry.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [source], [result],
			sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset),
			immediate: shift));
		if (adjust != 0)
		{
			int combined = NewData();
			entry.Instructions.Add(f.CreateInstruction(adjust > 0 ? Op.Add : Op.Subtract,
				offset, [result, source], [combined], sourceInstruction: new CilInstruction(
					offset, adjust > 0 ? OpCodes.Add : OpCodes.Sub, null, offset)));
			result = combined;
		}
		if (tail > 0)
		{
			int scaled = NewData();
			entry.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [result], [scaled],
				sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset), immediate: tail));
			result = scaled;
		}
		if (delta != 0)
		{
			int bias = NewData(), adjusted = NewData();
			entry.Instructions.Add(AsConstant(f.CreateInstruction(Op.Constant, offset, definitions: [bias]),
				M68kMachineConstant.Int32(delta)));
			entry.Instructions.Add(f.CreateInstruction(Op.Add, offset, [result, bias], [adjusted],
				sourceInstruction: new CilInstruction(offset, OpCodes.Add, null, offset)));
			result = adjusted;
		}
		entry.Instructions.Add(ret with { Uses = [result] });
		entry.Successors.Clear();
		entry.SuccessorEdges.Clear();
		entry.LoopDepth = 0;
		f.Blocks.RemoveAll(b => b != entry);
		if (f.OptimizationStatistics is { } stats)
			f.OptimizationStatistics = stats with
			{
				PhisRemoved = stats.PhisRemoved + phis,
				BlocksRemoved = stats.BlocksRemoved + 3,
				BranchesFolded = stats.BranchesFolded + 1,
				InstructionsRemoved = stats.InstructionsRemoved + instructions - entry.Instructions.Count
			};
		RemoveUnreferencedValues(f);
		M68kMachineIrVerifier.Verify(f);
		return true;

		int NewData() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, scratch).Id;
		int Root(int id)
		{
			for (int i = 0; i < aliases.Count && aliases.TryGetValue(id, out int next); i++) id = next;
			return id;
		}
		bool One(int id) => Literal(id, out int n) && n == 1;
		bool Literal(int id, out int n)
		{
			n = 0;
			if (!defs.TryGetValue(Root(id), out var op) || op.Operation != Op.Constant ||
				op.ConstantValue is not { Kind: M68kMachineConstantKind.Int32 } k) return false;
			n = unchecked((int)k.Bits);
			return true;
		}
		bool Add(int id, out int l, out int r)
		{
			l = r = 0;
			if (!defs.TryGetValue(Root(id), out var op) || op.Operation != Op.Add ||
				!body.Instructions.Contains(op)) return false;
			l = Root(op.Uses[0]);
			r = Root(op.Uses[1]);
			return true;
		}
	}
}
