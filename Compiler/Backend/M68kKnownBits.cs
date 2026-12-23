/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed class M68kKnownBits
{
	internal readonly record struct Bits(uint Zero, uint One);

	private readonly M68kMachineFunction f;
	internal readonly Dictionary<int, M68kMachineInstruction> Definitions;
	private readonly Dictionary<int, M68kMachinePhi> phis;
	private readonly Dictionary<int, Bits> facts = new();

	private readonly IReadOnlyDictionary<int, Bits>? seeds;

	internal M68kKnownBits(M68kMachineFunction function, IReadOnlyDictionary<int, Bits>? seeds = null)
	{
		f = function;
		this.seeds = seeds;
		Definitions = f.Blocks.SelectMany(b => b.Instructions).Where(i => i.Definitions.Length == 1)
			.ToDictionary(i => i.Definitions[0]);
		phis = f.Blocks.SelectMany(b => b.Phis).ToDictionary(p => p.Definition);
	}

	// Start loop inputs at the empty set. A join can only lose known
	// bits as more paths arrive. Never expose a provisional proof.
	private static readonly Bits Pending = new(uint.MaxValue, uint.MaxValue);
	private Dictionary<int, Bits>? inputs;

	internal Bits Get(int id)
	{
		if (inputs == null && phis.Count != 0) SolveJoins();
		return Read(id, 0);
	}

	private void SolveJoins()
	{
		inputs = phis.Keys.ToDictionary(id => id, _ => Pending);
		for (int round = 0; round < 40; round++)
		{
			facts.Clear();
			bool changed = false;
			foreach (var (id, phi) in phis)
			{
				uint zero = uint.MaxValue, one = uint.MaxValue;
				foreach (int input in phi.Inputs.Values)
				{
					var incoming = Read(input, 0);
					zero &= incoming.Zero;
					one &= incoming.One;
				}
				var next = new Bits(zero, one);
				if (inputs[id] == next) continue;
				inputs[id] = next;
				changed = true;
			}
			if (changed) continue;
			if (!inputs.ContainsValue(Pending))
			{
				facts.Clear();
				return;
			}
			break;
		}
		// Unseeded cycles or excessive propagation depth.
		foreach (int key in phis.Keys) inputs[key] = default;
		facts.Clear();
	}

	private Bits Read(int id, int depth)
	{
		if (facts.TryGetValue(id, out var known)) return known;
		if (depth >= 48 || f.Values[id] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
			return default;
		if (seeds != null && seeds.TryGetValue(id, out var seed)) return seed;
		if (inputs != null && inputs.TryGetValue(id, out var phi)) return phi;
		facts[id] = default;
		return facts[id] = Compute(id, depth + 1);
	}

	private Bits Compute(int id, int depth)
	{
		if (!Definitions.TryGetValue(id, out var op)) return default;
		if (op is { Operation: Op.Shift, Uses: [var src], Immediate: int n, SourceInstruction.OpCode: var shift }
			&& n is > 0 and < 32)
		{
			var x = Read(src, depth);
			if (x == Pending) return Pending;
			if (shift == OpCodes.Shl) return new(~(~x.Zero << n), x.One << n);
			if (shift == OpCodes.Shr_Un) return new(~(~x.Zero >> n), x.One >> n);
		}
		if (op.Operation == Op.Copy && op.Uses is [var input] && !op.MayThrow &&
			op.SpillSlotIndex == null && op.LogicalCall == null && op.Clobbers.IsEmpty &&
			(op.MemoryEffect & M68kMachineMemoryEffect.Read) == 0)
			return Read(input, depth);
		if (!M68kMachineOptimizer.IsPlainInteger(f, op)) return default;
		if (op.Operation == Op.Constant && op.ConstantValue is { } literal)
		{
			uint value = unchecked((uint)literal.Bits);
			return new(~value, value);
		}
		if (op.Operation is not (Op.And or Op.Or or Op.Xor or Op.Add or Op.Subtract)) return default;
		var a = Read(op.Uses[0], depth);
		var b = Read(op.Uses[1], depth);
		if (a == Pending || b == Pending) return Pending;
		if (op.Operation is Op.Add or Op.Subtract)
		{
			// Disjoint possible ones make ADD equivalent to OR at every bit.
			// Keep the ADD when it already has a good two-address allocation.
			if (op.Operation == Op.Add && (a.Zero | b.Zero) == uint.MaxValue)
				return new(a.Zero & b.Zero, a.One | b.One);
			// Carries and borrows only propagate towards higher bits.
			uint unknown = ~(a.Zero | a.One) | ~(b.Zero | b.One);
			uint low = unchecked((unknown & (0u - unknown)) - 1);
			uint value = unchecked(op.Operation == Op.Add ? a.One + b.One : a.One - b.One);
			return new(~value & low, value & low);
		}
		return op.Operation switch
		{
			Op.And => new(a.Zero | b.Zero, a.One & b.One),
			Op.Or => new(a.Zero & b.Zero, a.One | b.One),
			_ => new((a.Zero & b.Zero) | (a.One & b.One), (a.One & b.Zero) | (a.Zero & b.One))
		};
	}
}
