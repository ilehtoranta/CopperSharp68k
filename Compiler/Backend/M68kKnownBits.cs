/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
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
		if (depth >= 48) return default;
		var value = f.Values[id];
		uint mask = uint.MaxValue;
		if (value is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long })
		{
			if (value.IsGcReference || f.ManagedByrefTypes.ContainsKey(id)) return default;
			mask = value.Kind switch
			{
				CilStackValueKind.SignedByte or CilStackValueKind.UnsignedByte => byte.MaxValue,
				CilStackValueKind.SignedWord or CilStackValueKind.UnsignedWord => ushort.MaxValue,
				CilStackValueKind.Int32 => uint.MaxValue,
				_ => 0u
			};
			mask &= value.Width switch
			{
				M68kMachineValueWidth.Byte => byte.MaxValue,
				M68kMachineValueWidth.Word => ushort.MaxValue,
				M68kMachineValueWidth.Long => uint.MaxValue,
				_ => 0u
			};
			if (mask == 0) return default;
		}
		if (seeds != null && seeds.TryGetValue(id, out var seed)) return Retain(seed, mask);
		if (inputs != null && inputs.TryGetValue(id, out var phi)) return Retain(phi, mask);
		facts[id] = default;
		return facts[id] = Retain(Compute(id, depth + 1), mask);
	}

	// Narrow operations may defer extension. Only propagate facts
	// about the bits present before and after the conversion.
	private static Bits Retain(Bits value, uint mask) =>
		value == Pending || mask == uint.MaxValue ? value : new(value.Zero & mask, value.One & mask);

	private Bits Compute(int id, int depth)
	{
		if (!Definitions.TryGetValue(id, out var op)) return default;
		if (op.Operation == Op.Shift && op.SourceInstruction is { OpCode: var shift } &&
			(shift == OpCodes.Shl || shift == OpCodes.Shr || shift == OpCodes.Shr_Un) &&
			op.Uses.Length is 1 or 2 && Scalar(op.Uses[0]))
		{
			var value = Read(op.Uses[0], depth);
			if (value == Pending) return Pending;
			if (op.Immediate is int n && op.Uses.Length == 1) return Shift(value, shift, n & 31);
			if (op.Immediate != null || op.Uses.Length != 2 || !Scalar(op.Uses[1])) return default;
			var counts = Read(op.Uses[1], depth);
			if (counts == Pending) return Pending;
			// CIL uses only the low five count bits. Intersect all feasible
			// results, including the unshifted value when zero is possible.
			uint zero = uint.MaxValue, one = uint.MaxValue;
			for (int count = 0; count < 32; count++)
			{
				if (((uint)count & counts.Zero) != 0 || (~(uint)count & counts.One & 31) != 0) continue;
				var possible = Shift(value, shift, count);
				zero &= possible.Zero;
				one &= possible.One;
				if ((zero | one) == 0) break;
			}
			return new(zero, one);
		}
		if (op is { Operation: Op.Multiply, Uses: [var lhs, var rhs], SourceInstruction.OpCode: var multiply,
			MayThrow: false, LogicalCall: null } && multiply == OpCodes.Mul && Scalar(lhs) && Scalar(rhs))
		{
			var left = Read(lhs, depth);
			var right = Read(rhs, depth);
			if (left == Pending || right == Pending) return Pending;
			// Each unknown contribution starts at the first uncertain bit
			// of one operand plus the guaranteed trailing zeros of the other.
			int width = Math.Min(Precision(left, right), Precision(right, left));
			uint mask = width >= 32 ? uint.MaxValue : (1u << width) - 1;
			uint product = unchecked(left.One * right.One);
			return new(~product & mask, product & mask);
		}
		if (op.Operation == Op.Copy && op.Uses is [var input] && !op.MayThrow &&
			op.SpillSlotIndex == null && op.LogicalCall == null && op.Clobbers.IsEmpty &&
			(op.MemoryEffect & M68kMachineMemoryEffect.Read) == 0)
			return Read(input, depth);
		if (op is { Operation: Op.Convert, Uses: [var source], MayThrow: false,
			SourceInstruction.OpCode: var conversion })
		{
			uint mask = conversion == OpCodes.Conv_U1 || conversion == OpCodes.Conv_I1 ? byte.MaxValue :
				conversion == OpCodes.Conv_U2 || conversion == OpCodes.Conv_I2 ? ushort.MaxValue :
				conversion == OpCodes.Conv_U4 || conversion == OpCodes.Conv_I4 ? uint.MaxValue : 0u;
			if (mask != 0) return Retain(Read(source, depth), mask);
		}
		if (!M68kMachineOptimizer.IsPlainInteger(f, op, allowNarrow: true)) return default;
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

	private bool Scalar(int id) => f.Values[id] is
		{ Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long, IsGcReference: false } ||
		f.Values[id] is { Kind: CilStackValueKind.SignedByte or CilStackValueKind.UnsignedByte or
			CilStackValueKind.SignedWord or CilStackValueKind.UnsignedWord, IsGcReference: false };

	private static int Precision(Bits a, Bits b) =>
		BitOperations.TrailingZeroCount(~(a.Zero | a.One)) + BitOperations.TrailingZeroCount(~b.Zero);

	private static Bits Shift(Bits x, OpCode shift, int n)
	{
		if (shift == OpCodes.Shl) return new(~(~x.Zero << n), x.One << n);
		if (shift == OpCodes.Shr_Un) return new(~(~x.Zero >> n), x.One >> n);
		// Sign-fill only the mask whose sign bit is proven.
		return new(unchecked((uint)((int)x.Zero >> n)), unchecked((uint)((int)x.One >> n)));
	}
}
