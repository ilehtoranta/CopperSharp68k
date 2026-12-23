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
	// Two zero-based recurrences updated once on the same backedge satisfy
	// offset == index << k modulo 2^32, including the zero-trip case. Use
	// the actual exit index so the limit need not stay live across the loop.
	private static void ReconstructExitOffset(M68kMachineFunction f, MutableStatistics statistics)
	{
		if (f.HasExceptionHandlers || f.LocalHomes.Count != 0 || f.HasDynamicStackAllocation ||
			!f.Blocks.Any(b => b.Predecessors.Count == 2 && b.Phis.Count >= 2)) return;
		var blocks = f.Blocks.ToDictionary(b => b.Id);
		var defs = f.Blocks.SelectMany(b => b.Instructions).Where(i => i.Definitions.Length == 1)
			.ToDictionary(i => i.Definitions[0]);
		var uses = M68kConditionFlowOptimizer.BuildUseCounts(f);
		bool Single(int v) => uses.GetValueOrDefault(v) == 1;
		bool Scalar(int v) => f.Values[v] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
			PrecoloredRegister: null, IsGcReference: false, IsSpillTemporary: false } && !f.ManagedByrefTypes.ContainsKey(v);
		bool LocalStore(int v) => defs.TryGetValue(v, out var op) &&
			op is { Operation: Op.Copy, Uses: [var src], MemoryEffect: M68kMachineMemoryEffect.Write,
				SourceInstruction.OpCode: var store, MayThrow: false, IsSafepoint: false, LogicalCall: null,
				ProducesConditionCodes: false, ConsumesConditionCodes: false, SpillSlotIndex: null } &&
			op.Clobbers.IsEmpty && !op.TransportsManagedByrefOwner && !op.RequiresLiveCallerFrame &&
			!op.SourceInstruction.IsVolatile && Scalar(v) && Scalar(src) &&
			(store == OpCodes.Stloc || store == OpCodes.Stloc_S ||
			 store == OpCodes.Stloc_0 || store == OpCodes.Stloc_1 || store == OpCodes.Stloc_2 || store == OpCodes.Stloc_3);

		foreach (var head in f.Blocks)
		{
			if (head.Id == f.EntryBlockId || head.Predecessors.Count != 2 ||
				head.Successors is not [var taken, var other] || taken == other ||
				head.Instructions.LastOrDefault() is not { Operation: Op.ConditionalBranch, Uses: [var test, _] } ||
				!defs.TryGetValue(test, out var read) || read.Operation != Op.Copy || !IsPlainInteger(f, read)) continue;
			var body = blocks[taken];
			var exit = blocks[other];
			if (body.Id == f.EntryBlockId || body == head || exit == head || exit.Id == f.EntryBlockId ||
				body.Predecessors is not [var from] || from != head.Id ||
				body.Successors is not [var back] || back != head.Id ||
				exit.Predecessors is not [var prior] || prior != head.Id || exit.Successors.Count != 0) continue;
			int index = read.Uses[0];
			var counter = head.Phis.Find(p => p.Definition == index);
			if (counter == null || !Recurrence(counter, out _, out _, out int unit) || unit != 1) continue;
			foreach (var phi in head.Phis)
			{
				if (phi == counter || uses.GetValueOrDefault(phi.Definition) != 2 ||
					!CanSubstitute(f, phi.Definition, index) ||
					!Recurrence(phi, out int seed, out int update, out int step) ||
					step is not (1 or 2 or 4 or 8) || !Single(seed) || !Single(update)) continue;
				var inner = body.Phis.Find(p => p.Inputs.TryGetValue(head.Id, out int v) && v == phi.Definition);
				int at = exit.Phis.FindIndex(p => p.Inputs.TryGetValue(head.Id, out int v) && v == phi.Definition);
				if (inner == null || !Single(inner.Definition) || at < 0) continue;
				int output = exit.Phis[at].Definition;
				int use = exit.Instructions.FindIndex(i => i.Uses is [var src] && src == output);
				if (!Single(output) || use < 0 || exit.Instructions[use] is not { Operation: Op.Copy } copy ||
					!IsPlainInteger(f, copy) || !CanSubstitute(f, output, index) ||
					!f.Values[copy.Definitions[0]].AllowedRegisters.Overlaps(M68kRegisterSet.Data)) continue;
				var add = defs[defs[update].Uses[0]];
				if (!Single(add.Definitions[0]) || !Single(add.Uses[0])) continue;

				exit.Phis[at] = new(output, new Dictionary<int, int> { [head.Id] = index });
				if (step != 1)
					exit.Instructions[use] = copy with
					{
						Operation = Op.Shift,
						SourceInstruction = new CilInstruction(copy.IlOffset, OpCodes.Shl, null,
							copy.SourceInstruction?.NextOffset ?? copy.IlOffset + 1),
						Immediate = System.Numerics.BitOperations.Log2((uint)step)
					};
				body.Instructions.Remove(defs[update]);
				body.Instructions.Remove(add);
				body.Instructions.Remove(defs[add.Uses[0]]);
				blocks[head.Predecessors.Single(p => p != body.Id)].Instructions.Remove(defs[seed]);
				body.Phis.Remove(inner);
				head.Phis.Remove(phi);
				statistics.PhisRemoved += 2;
				statistics.InstructionsRemoved += 4;
				return;
			}

			bool Recurrence(M68kMachinePhi p, out int seed, out int update, out int step)
			{
				step = seed = update = 0;
				if (!Scalar(p.Definition) || p.Inputs.Count != 2 || !p.Inputs.TryGetValue(body.Id, out update)) return false;
				int entry = head.Predecessors.Single(id => id != body.Id);
				if (!p.Inputs.TryGetValue(entry, out seed) || !LocalStore(seed) || !blocks[entry].Instructions.Contains(defs[seed]) ||
					!defs.TryGetValue(defs[seed].Uses[0], out var zero) || zero.Operation != Op.Constant ||
					zero.ConstantValue is not { Bits: 0 } ||
					!LocalStore(update) || !body.Instructions.Contains(defs[update]) ||
					!defs.TryGetValue(defs[update].Uses[0], out var add) || add.Operation != Op.Add ||
					!IsPlainInteger(f, add) || !body.Instructions.Contains(add) ||
					!defs.TryGetValue(add.Uses[0], out var load) || load.Operation != Op.Copy ||
					!IsPlainInteger(f, load) || !body.Instructions.Contains(load) ||
					!body.Phis.Any(b => b.Definition == load.Uses[0] && b.Inputs.TryGetValue(head.Id, out int v) && v == p.Definition) ||
					!defs.TryGetValue(add.Uses[1], out var literal) || literal.Operation != Op.Constant ||
					literal.ConstantValue is not { Kind: M68kMachineConstantKind.Int32 } c) return false;
				step = unchecked((int)c.Bits);
				return true;
			}
		}
	}
}
