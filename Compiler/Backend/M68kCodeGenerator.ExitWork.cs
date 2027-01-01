/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/

using System.Collections.Immutable;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Form one exit before allocation, while the two paths can still
	// agree on a register for a varying input. Fixed ABI inputs and
	// results must stay on the same side of the cut as their call.
	private void ShareExitWork(M68kMachineFunction f)
	{
		if (_usesExceptionRuntime || _memoryManagement != M68kMemoryManagement.None ||
			_request.ExceptionMode != M68kExceptionMode.Yolo || f.HasDynamicStackAllocation ||
			f.HasExceptionHandlers || f.ExceptionRegions.Count != 0 ||
			f.Values.Values.Any(v => v.IsGcReference)) return;
		var exits = f.Blocks.Where(b => b.Successors.Count == 0 && b.LoopDepth == 0 &&
			b.Instructions.Count >= 3 && b.Instructions[^1].Operation == Op.Return).ToList();
		if (exits.Count is < 2 or > 96) return;
		int next = f.Blocks.Max(b => b.Id) + 1;
		bool changed = false;
		for (int left = 0; left < exits.Count; left++)
		{
			var a = exits[left];
			int take = 0, match = -1;
			for (int right = left + 1; right < exits.Count; right++)
			{
				var b = exits[right];
				int n = 0;
				while (n < Math.Min(a.Instructions.Count, b.Instructions.Count) &&
					Compatible(a.Instructions[^(n + 1)], b.Instructions[^(n + 1)])) n++;
				if (n > take && n >= 3 && Plan(a, b, n, false))
				{
					take = n;
					match = right;
				}
			}
			if (match < 0) continue;
			Plan(a, exits[match], take, true);
			exits.RemoveAt(match);
			changed = true;
		}
		if (!changed) return;
		f.SynchronizeNormalEdges();
		M68kMachineIrVerifier.Verify(f);

		bool Plan(M68kMachineBlock a, M68kMachineBlock b, int n, bool commit)
		{
			var ids = new Dictionary<int, int>();
			var inputs = new Dictionary<int, int>();
			var common = new HashSet<int>();
			int cost = 0;
			for (int i = n; i > 0; i--)
			{
				var x = a.Instructions[^i];
				var y = b.Instructions[^i];
				if (!Uses(x.Uses, y.Uses)) return false;
				cost += x.Operation switch
				{
					Op.Call => 3,
					Op.Store or Op.Load => 2,
					Op.Copy => 0,
					_ => 1
				};
				for (int j = 0; j < x.Definitions.Length; j++)
				{
					int src = x.Definitions[j], dst = y.Definitions[j];
					if (f.Values[src] with { Id = dst } != f.Values[dst] ||
						f.ManagedByrefTypes.GetValueOrDefault(src) != f.ManagedByrefTypes.GetValueOrDefault(dst)) return false;
					ids.Add(src, dst);
				}
			}
			if (cost < 4 + inputs.Count || inputs.Count > 2) return false;
			// A logical operand may survive after physical argument elision.
			// Do not introduce any extra uses or infer its ABI from position.
			for (int i = n; i > 0; i--)
			{
				if (a.Instructions[^i].LogicalCall is not { } x) continue;
				var y = b.Instructions[^i].LogicalCall!;
				if (!Match(x.ArgumentValueIds, y.ArgumentValueIds) || !Match(x.ResultValueIds, y.ResultValueIds))
					return false;
			}
			if (!commit) return true;
			var tail = new M68kMachineBlock(next++, a.Instructions[^n].IlOffset);
			var replace = new Dictionary<int, int>();
			foreach (var (src, dst) in inputs)
			{
				var v = f.Values[src];
				var merged = f.CreateValue(v.Kind, v.Width, v.AllowedRegisters);
				tail.Phis.Add(new(merged.Id, new Dictionary<int, int> { [a.Id] = src, [b.Id] = dst }));
				replace.Add(src, merged.Id);
			}
			foreach (var op in a.Instructions.TakeLast(n))
			{
				var call = op.LogicalCall is { } c ? c with { ArgumentValueIds = Map(c.ArgumentValueIds) } : null;
				tail.Instructions.Add(op with { Uses = Map(op.Uses), LogicalCall = call });
			}
			foreach (int value in ids.Values)
			{
				f.Values.Remove(value);
				f.ManagedByrefTypes.Remove(value);
			}
			f.Blocks.Add(tail);
			exits.Add(tail);
			foreach (var from in new[] { a, b })
			{
				int il = from.Instructions[^n].IlOffset;
				from.Instructions.RemoveRange(from.Instructions.Count - n, n);
				from.Instructions.Add(f.CreateInstruction(Op.Branch, il,
					sourceInstruction: new CilInstruction(il, OpCodes.Br, tail.StartIlOffset, il + 1)));
				f.AddEdge(from, tail);
			}
			return true;

			ImmutableArray<int> Map(ImmutableArray<int> values) =>
				values.Select(v => replace.GetValueOrDefault(v, v)).ToImmutableArray();

			bool Match(ImmutableArray<int> x, ImmutableArray<int> y) =>
				x.Length == y.Length && x.Select(i => ids.GetValueOrDefault(i, inputs.GetValueOrDefault(i, i))).SequenceEqual(y);

			bool Uses(ImmutableArray<int> x, ImmutableArray<int> y)
			{
				for (int j = 0; j < x.Length; j++)
				{
					int src = x[j], dst = y[j];
					if (ids.TryGetValue(src, out int seen) || inputs.TryGetValue(src, out seen))
					{
						if (seen != dst) return false;
						continue;
					}
					if (src == dst) { common.Add(src); continue; }
					if (common.Contains(src) || f.Values[src] is not { PrecoloredRegister: null, Kind: CilStackValueKind.Int32 } v ||
						v with { Id = dst } != f.Values[dst]) return false;
					inputs.Add(src, dst);
				}
				return true;
			}
		}

		static bool Compatible(M68kMachineInstruction x, M68kMachineInstruction y)
		{
			if (x.Operation is not (Op.Constant or Op.Copy or Op.Store or Op.Load or Op.Call or Op.Return or
				Op.Add or Op.Subtract or Op.And or Op.Or or Op.Xor or Op.Convert) ||
				x.Operation != y.Operation || x.Uses.Length != y.Uses.Length ||
				x.Definitions.Length != y.Definitions.Length || x.SourceInstruction?.IsVolatile == true ||
				y.SourceInstruction?.IsVolatile == true || x.RequiresLiveCallerFrame || x.HasExplicitPlatformBase ||
				x.TransportsManagedByrefOwner || x.ManagedByrefProjection != M68kManagedByrefProjection.None ||
				x.PrivateReturnBuffer || x.ReturnBufferWritten || x.StackVarargsRegister != null || x.ConsumesConditionCodes || x.ProducesConditionCodes ||
				x.Origin?.SourceMethodIdentity != y.Origin?.SourceMethodIdentity ||
				!x.ExactMemoryAccesses.IsDefaultOrEmpty || !y.ExactMemoryAccesses.IsDefaultOrEmpty ||
				x.SourceInstruction?.OpCode != y.SourceInstruction?.OpCode ||
				!Equals(x.SourceInstruction?.Operand, y.SourceInstruction?.Operand)) return false;
			if (x.LogicalCall != null || y.LogicalCall != null || x.Operation == Op.Call)
			{
				if (x.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct,
					RequiresNullCheck: false, ResolvedTargets: [var a] } ||
					y.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct,
					RequiresNullCheck: false, ResolvedTargets: [var b] } || a != b) return false;
			}
			return x with { Id = y.Id, IlOffset = y.IlOffset, Uses = y.Uses, Definitions = y.Definitions,
				SourceInstruction = y.SourceInstruction, Origin = y.Origin, LogicalCall = y.LogicalCall,
				ExactMemoryAccesses = y.ExactMemoryAccesses } == y;
		}
	}
}
