/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineModuleOptimizer
{
	// A single-use comparison with two short returns. Keep the continuation
	// once, joining the returned values with a phi when work follows the call.
	private static bool InlineConditional(CilMethod method, M68kMachineFunction caller,
		M68kMachineBlock block, M68kMachineInstruction call, M68kMachineFunction target, M68kCpuTarget cpu)
	{
		static bool Scalar(M68kMachineFunction f) => !f.HasExceptionHandlers && !f.HasDynamicStackAllocation &&
			f.LocalHomes.Count == 0 && f.ArgumentHomes.Count == 0 &&
			f.Values.Values.All(v => !v.IsGcReference && v.Kind == CilStackValueKind.Int32 &&
				v.Width == M68kMachineValueWidth.Long);
		if (!Scalar(caller) || !Scalar(target) || block.Successors.Count != 0 || block.Phis.Count != 0 ||
			call.Origin == null || call.SourceInstruction?.OpCode != OpCodes.Call || call.HasExplicitPlatformBase ||
			call.StackVarargsRegister != null || call.Definitions is not [var physical] ||
			call.LogicalCall is not { ArgumentValueIds: { Length: 1 or 2 } args, ResultValueIds: [var result] } ||
			args.Length != call.Uses.Length || target.Blocks is not [var entry, var left, var right] ||
			entry.Id != target.EntryBlockId || entry.Successors is not [var taken, var other] ||
			!(taken == left.Id && other == right.Id || taken == right.Id && other == left.Id) ||
			entry.Instructions.LastOrDefault()?.Operation != Op.ConditionalBranch ||
			InstructionCount(target) > 16 || InstructionCount(caller) > 32) return false;

		var site = block.Instructions.IndexOf(call);
		if (site < args.Length || site + 2 >= block.Instructions.Count ||
			block.Instructions[site + 1] is not { Operation: Op.Copy, Uses: [var raw], Definitions: [var dst] } ||
			raw != physical || dst != result || caller.Values[result].PrecoloredRegister != null) return false;
		for (int i = 0; i < args.Length; i++)
		{
			var move = block.Instructions[site - args.Length + i];
			if (!IsCallAbiPrefix(move, call, args) || move.Operation != Op.Copy ||
				move.Definitions is not [var staged] || !call.Uses.Contains(staged) ||
				move.Uses is not [var source] || source != args[call.Uses.IndexOf(staged)]) return false;
		}

		var tail = block.Instructions.Skip(site + 2).ToArray();
		if (tail.Length > 4 || tail[^1] is not { Operation: Op.Return, Uses.Length: 1 } ||
			tail.Any(i => i.Operation != Op.Return && !M68kMachineOptimizer.IsPlainInteger(caller, i))) return false;
		bool direct = tail.Length == 1 && tail[0].Uses[0] == result;
		foreach (var arm in new[] { left, right })
			if (arm.Successors.Count != 0 || arm.Instructions.LastOrDefault() is not { Operation: Op.Return, Uses.Length: 1 })
				return false;
		var map = new Dictionary<int, int>();
		foreach (var b in target.Blocks)
		{
			if (b.Phis.Count != 0) return false;
			foreach (var i in b.Instructions)
			{
				if (i.MayThrow || i.IsSafepoint || i.LogicalCall != null || i.MemoryEffect != M68kMachineMemoryEffect.None ||
					!i.Clobbers.IsEmpty || i.ConsumesConditionCodes || i.ProducesConditionCodes) return false;
				if (i is { Operation: Op.Argument, ArgumentIndex: int index, Definitions: [var formal] } &&
					b == entry && (uint)index < args.Length) map[formal] = args[index];
				else if (i is not ({ Operation: Op.Copy, Uses.Length: 1, Definitions.Length: 1 } or
					{ Operation: Op.Constant, ConstantValue: not null, Definitions.Length: 1 } or
					{ Operation: Op.ConditionalBranch, Uses.Length: 1 or 2 } or { Operation: Op.Return, Uses.Length: 1 }))
					return false;
			}
		}

		var before = EstimateCost(caller, cpu) + EstimateCost(target, cpu);
		var old = block.Instructions.ToArray();
		var next = block.Id + 1;
		var first = new M68kMachineBlock(next++, call.IlOffset);
		var second = new M68kMachineBlock(next++, call.IlOffset);
		var join = new M68kMachineBlock(next, tail[0].IlOffset);
		var inputs = new Dictionary<int, int>();
		var added = new List<int>();
		block.Instructions.RemoveRange(site - args.Length, old.Length - site + args.Length);
		caller.Blocks.AddRange([first, second]);
		caller.AddEdge(block, taken == left.Id ? first : second);
		caller.AddEdge(block, other == left.Id ? first : second);
		Clone(entry, block);
		Clone(left, first);
		Clone(right, second);
		if (!direct)
		{
			caller.Blocks.Add(join);
			join.Phis.Add(new(result, inputs));
			join.Instructions.AddRange(tail);
		}
		var after = EstimateCost(caller, cpu);
		bool accept = after.Bytes <= before.Bytes && M68kTargetCostModel.Accept(before, after, cpu);
		if (accept)
		{
			try { M68kMachineIrVerifier.Verify(caller); }
			catch (InvalidOperationException) { accept = false; }
		}
		if (!accept)
		{
			block.Instructions.Clear();
			block.Instructions.AddRange(old);
			block.Successors.Clear();
			block.SuccessorEdges.Clear();
			caller.Blocks.RemoveRange(1, caller.Blocks.Count - 1);
			foreach (int id in added) caller.Values.Remove(id);
			return false;
		}
		caller.OptimizationStatistics = M68kMachineOptimizer.Run(caller, cpu);
		return true;

		void Clone(M68kMachineBlock from, M68kMachineBlock to)
		{
			foreach (var i in from.Instructions)
			{
				if (i.Operation == Op.Argument) continue;
				if (i.Operation == Op.Copy)
				{
					map[i.Definitions[0]] = map[i.Uses[0]];
					continue;
				}
				var origin = (i.Origin ?? target.OriginAt(i.IlOffset, i.SourceInstruction))?
					.AtInlineSite(method, call.Origin.SourceInstruction);
				if (i.Operation == Op.Return && !direct)
				{
					inputs[to.Id] = map[i.Uses[0]];
					to.Instructions.Add(caller.CreateInstruction(Op.Branch, call.IlOffset,
						sourceInstruction: new CilInstruction(call.IlOffset, OpCodes.Br, join.StartIlOffset, call.IlOffset + 1),
						origin: origin));
					caller.AddEdge(to, join);
					continue;
				}
				foreach (int def in i.Definitions)
				{
					var value = target.Values[def];
					int id = caller.CreateValue(value.Kind, value.Width, value.AllowedRegisters,
						isRematerializable: value.IsRematerializable).Id;
					map[def] = id;
					added.Add(id);
				}
				to.Instructions.Add(caller.CreateInstruction(i.Operation, call.IlOffset,
					i.Uses.Select(u => map[u]), i.Definitions.Select(d => map[d]),
					sourceInstruction: i.SourceInstruction, branchCondition: i.BranchCondition,
					constantValue: i.ConstantValue, origin: origin));
			}
		}
	}
}
