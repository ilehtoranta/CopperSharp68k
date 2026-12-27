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
	// When an unsigned argument counts down to zero, constant
	// increments of the accumulator and the returned value can
	// combine into a single wrapping multiply by the trip count.
	// The caller has already checked the ABI, direct self call, absence
	// of exception regions and the two incoming argument copies.
	internal static bool FoldRecursiveOffset(M68kMachineFunction f, M68kMachineInstruction call,
		M68kMachineInstruction? read, out bool returnSecond, out int[]? recurrence)
	{
		returnSecond = false;
		recurrence = null;
		if (f.Blocks is not [var entry, var recurse, var exit] || f.SourceMethod is not { } method ||
			entry.Instructions.Count is < 5 or > 7 || !entry.Successors.SequenceEqual([exit.Id, recurse.Id]) ||
			recurse.Successors.Count != 0 || !recurse.Instructions.Contains(call) ||
			entry.Instructions[^1] is not { Operation: Op.ConditionalBranch, BranchCondition: null,
				SourceInstruction.OpCode: var branch, Uses: var tests } ||
			tests.Length is < 1 or > 2 ||
			exit.Instructions.Count is < 1 or > 3 ||
			exit.Instructions[^1] is not { Operation: Op.Return, Uses: [var seed] } ||
			call.LogicalCall is not { ArgumentValueIds: [var arg0, var arg1] } ||
			call.Definitions is not [var result] || recurse.Instructions.Count > 14 ||
			recurse.Instructions[^1] is not { Operation: Op.Return, Uses: [var value] } ret ||
			M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1).Overlaps(f.ReservedRegisters)) return false;

		var sources = new Dictionary<int, int>();
		var defs = new Dictionary<int, M68kMachineInstruction>();
		var inputs = new int[2];
		foreach (var block in f.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op == call || op == read) continue;
			if (op.MayThrow || op.IsSafepoint || op.MemoryEffect != M68kMachineMemoryEffect.None ||
				op.LogicalCall != null || !op.Clobbers.IsEmpty || op.ProducesConditionCodes || op.ConsumesConditionCodes ||
				op.SourceInstruction?.IsVolatile == true || op.TransportsManagedByrefOwner ||
				op.RequiresLiveCallerFrame || !op.ExactMemoryAccesses.IsDefaultOrEmpty) return false;
			if (op == entry.Instructions[^1] || op.Operation == Op.Return) continue;
			if (op.Definitions is not [var dest]) return false;
			if (op.Operation == Op.Argument && op.ArgumentIndex is 0 or 1)
				inputs[op.ArgumentIndex.Value] = dest;
			else if (op.Operation == Op.Copy && op.Uses is [var input] && op.Immediate == null)
				sources[dest] = sources.GetValueOrDefault(input, input);
			else if (op.Operation is Op.Constant or Op.Add or Op.Subtract or Op.Xor && IsPlainInteger(f, op))
				defs.Add(dest, op);
			else return false;
		}

		// For a power-of-two step d the guard must stop exactly when
		// n < d. This gives floor(n/d) calls and a remainder n % d.
		int stride;
		if (tests.Length == 1 && (branch == OpCodes.Brfalse_S || branch == OpCodes.Brfalse))
			stride = 1;
		else if (tests.Length == 2 && (branch == OpCodes.Ble_Un || branch == OpCodes.Ble_Un_S ||
			branch == OpCodes.Blt_Un || branch == OpCodes.Blt_Un_S))
		{
			stride = Constant(tests[1]);
			if (branch == OpCodes.Ble_Un || branch == OpCodes.Ble_Un_S) stride++;
			if (stride is not (2 or 4 or 8)) return false;
		}
		else return false;

		int trips = Root(tests[0]), slot = trips == inputs[0] ? 0 : 1;
		if (trips != inputs[slot] || method.Signature.ParameterTypes[slot].Kind != CilTypeKind.UnsignedInteger ||
			Root(call.Uses[0]) != Root(arg0) || Root(call.Uses[1]) != Root(arg1) ||
			!defs.TryGetValue(Root(slot == 0 ? arg0 : arg1), out var dec) ||
			dec.Operation != Op.Subtract || dec.Uses is not [var counter, var one] ||
			Root(counter) != trips || Constant(one) != stride ||
			!defs.TryGetValue(Root(value), out var combine) ||
			combine.Operation is not (Op.Add or Op.Subtract) ||
			combine.Uses is not [var left, var right]) return false;
		if (combine.Operation == Op.Add && Root(right) == result) (left, right) = (right, left);
		// Track separate constant offsets on the incoming accumulator
		// and the returned value. Both apply once per recursive level.
		int basis = inputs[1 - slot], forwarded = Root(slot == 0 ? arg1 : arg0);
		int carry = 0;
		if (forwarded != basis)
		{
			if (!defs.TryGetValue(forwarded, out var change) ||
				change.Operation is not (Op.Add or Op.Subtract) ||
				change.Uses is not [var prior, var by] || Root(prior) != basis || Constant(by) == 0)
				return false;
			carry = change.Operation == Op.Add ? Constant(by) : unchecked(-Constant(by));
		}

		// The zero case can itself be a simple operation on the
		// unchanged argument. Its constant moves with it to entry.
		M68kMachineInstruction? initial = null, literal = null;
		bool addRemainder = stride > 1 && defs.TryGetValue(Root(seed), out var end) &&
			end.Operation == Op.Add && end.Uses is [var data, var rest] &&
			Root(data) == basis && Root(rest) == trips;
		if (Root(seed) != basis && !addRemainder)
		{
			if (stride != 1) return false;
			if (carry != 0 || !defs.TryGetValue(Root(seed), out initial) ||
				initial.Operation is not (Op.Xor or Op.Add or Op.Subtract) ||
				initial.Uses is not [var arg, var operand] || Root(arg) != basis ||
				!defs.TryGetValue(Root(operand), out literal) || literal.Operation != Op.Constant) return false;
		}

		int n = entry.Instructions[1].Definitions[0], start = entry.Instructions[3].Definitions[0];
		if (Root(start) == trips) (n, start) = (start, n);
		// A term depending on the depth can be accumulated on the
		// way down, turning a non-tail recursion into a register loop.
		// The argument and the base result must otherwise be unchanged.
		if (stride == 1 && carry == 0 && initial == null && Root(left) == result &&
			(read != null || Root(right) == trips))
		{
			// A fixed load is independent of the recursive arguments.
			// Preserve the original operation, width and order, including
			// zero reads on the empty path.
			M68kMachineInstruction[]? sample = null;
			int term = n;
			if (read != null)
			{
				int site = recurse.Instructions.IndexOf(read);
				if (site < recurse.Instructions.IndexOf(call) + 3 ||
					read.Definitions is not [var loaded] || Root(right) != loaded ||
					read.Uses is not [var reg] || read.RequiresLiveCallerFrame ||
					read.HasExplicitPlatformBase || read.StackVarargsRegister != null ||
					read.TransportsManagedByrefOwner || read.ProducesConditionCodes || read.ConsumesConditionCodes ||
					recurse.Instructions[site - 1] is not { Operation: Op.Copy,
						Uses: [var address], Definitions: [var moved] } || reg != moved ||
					recurse.Instructions[site - 2] is not { Operation: Op.Constant,
						Definitions: [var absolute], ConstantValue.Kind: M68kMachineConstantKind.Int32 } ||
					address != absolute || address == Root(one)) return false;
				sample = [recurse.Instructions[site - 2], recurse.Instructions[site - 1], read];
				term = loaded;
			}
			var guardOp = entry.Instructions[^1];
			var exitOp = exit.Instructions[^1];
			entry.Instructions.RemoveRange(4, entry.Instructions.Count - 4);
			entry.Instructions.Add(guardOp with { Uses = [n] });
			exit.Instructions.Clear();
			exit.Instructions.Add(exitOp with { Uses = [start] });
			recurse.Instructions.Clear();
			if (sample != null) recurse.Instructions.AddRange(sample);
			recurse.Instructions.Add(combine with { Uses = [start, term] });
			recurse.Instructions.Add(defs[Root(one)]);
			recurse.Instructions.Add(dec with { Uses = [n, Root(one)] });
			recurrence = new int[2];
			recurrence[slot] = dec.Definitions[0];
			recurrence[1 - slot] = combine.Definitions[0];
			RemoveUnreferencedValues(f);
			return true;
		}

		if (read != null) return false;

		// Applying c - x twice is an identity. One parity test can
		// retain the same base case and remove every recursive call.
		bool reverse = combine.Operation == Op.Subtract && Root(right) == result;
		int delta = Constant(reverse ? left : right);
		if ((!reverse && Root(left) != result) || delta == 0 || reverse && (stride != 1 || carry != 0 || initial != null))
			return false;
		delta = unchecked(carry + (combine.Operation == Op.Subtract && !reverse ? -delta : delta));
		// x + (n % d) + k * (n / d) = x + n + (k - d) * (n / d).
		if (addRemainder) delta = unchecked(delta - stride);
		if (stride != 1 && delta is not (0 or 1 or -1 or 2 or -2 or 4 or -4)) return false;
		bool subtract = delta < 0;
		int shift = 0, adjust = 0, tail = 0, prefix = -1;
		if (!reverse && delta != 0 && delta != 1 && delta != -1)
		{
			if (delta == int.MaxValue) { shift = 31; adjust = -1; }
			else if (delta is < -256 or > 256) return false;
			else if (!M68kTargetCostModel.TryPlanProgressionScale(Math.Abs(delta), out shift, out adjust, out tail))
			{
				prefix = System.Numerics.BitOperations.TrailingZeroCount((uint)Math.Abs(delta));
				if (!M68kTargetCostModel.TryPlanProgressionScale((Math.Abs(delta) >> prefix) - 1,
					out shift, out adjust, out tail)) return false;
			}
		}

		returnSecond = subtract && slot == 0;
		int offset = call.IlOffset;
		var branchOp = entry.Instructions[^1];
		entry.Instructions.RemoveRange(4, entry.Instructions.Count - 4);
		if (stride > 1)
		{
			if (addRemainder)
				start = EmitCountOffset(f, entry, offset, n, start, false, 0, 0, 0);
			if (delta != 0)
			{
				int quotient = NewValue();
				entry.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [n], [quotient],
					sourceInstruction: new CilInstruction(offset, OpCodes.Shr_Un, null, offset),
					immediate: System.Numerics.BitOperations.Log2((uint)stride)));
				n = quotient;
			}
		}
		if (initial != null)
		{
			entry.Instructions.Add(literal!);
			entry.Instructions.Add(initial with { Uses = [start, literal!.Definitions[0]] });
			start = initial.Definitions[0];
		}
		if (reverse || prefix >= 0)
		{
			// A three-term scale uses a longer chain. Keep the existing
			// guard so the zero path stays short.
			int guard = n;
			recurse.Instructions.Clear();
			var baseReturn = exit.Instructions[^1];
			exit.Instructions.Clear();
			exit.Instructions.Add(baseReturn with { Uses = [start] });
			if (reverse)
			{
				var oneBit = defs[Root(one)];
				guard = NewValue();
				entry.Instructions.Add(oneBit);
				entry.Instructions.Add(f.CreateInstruction(Op.And, offset, [n, oneBit.Definitions[0]], [guard],
					sourceInstruction: new CilInstruction(offset, OpCodes.And, null, offset)));
				var constant = defs[Root(left)];
				if (constant != oneBit) recurse.Instructions.Add(constant);
				recurse.Instructions.Add(combine with { Uses = [constant.Definitions[0], start] });
			}
			else
			{
				if (prefix > 0)
				{
					int scaled = NewValue();
					recurse.Instructions.Add(f.CreateInstruction(Op.Shift, offset, [n], [scaled],
						sourceInstruction: new CilInstruction(offset, OpCodes.Shl, null, offset), immediate: prefix));
					n = scaled;
				}
				start = EmitCountOffset(f, recurse, offset, n, start, subtract, 0, 0, 0);
				Emit(recurse);
			}
			entry.Instructions.Add(branchOp with { Uses = [guard] });
			recurse.Instructions.Add(ret with { Uses = [combine.Definitions[0]] });
		}
		else
		{
			if (delta != 0) start = Emit(entry);
			entry.Instructions.Add(ret with { Uses = [start] });
			f.RemoveBlocks(new HashSet<int> { recurse.Id, exit.Id });
		}
		RemoveUnreferencedValues(f);
		return true;

		int Emit(M68kMachineBlock b) => EmitCountOffset(f, b, offset, n, start, subtract,
			shift, adjust, tail, destination: combine.Definitions[0]);

		int NewValue() => f.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data).Id;

		int Root(int id) => sources.GetValueOrDefault(id, id);

		int Constant(int id) => defs.TryGetValue(Root(id), out var def) && def.Operation == Op.Constant &&
			def.ConstantValue is { Kind: M68kMachineConstantKind.Int32 } k ? unchecked((int)k.Bits) : 0;
	}
}
