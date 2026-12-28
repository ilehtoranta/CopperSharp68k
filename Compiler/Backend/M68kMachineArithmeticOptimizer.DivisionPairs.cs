/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Numerics;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineArithmeticOptimizer
{
	// Native DIVx.L can discard the remainder. Release D2 only for an
	// isolated quotient after pairing so other divisions keep their ABI.
	private static void ReleaseQuotientScratch(M68kMachineFunction function, M68kMachineBlock block, M68kCpuTarget cpu)
	{
		int at = block.Instructions.FindIndex(static i => i.Operation == M68kMachineOperation.Divide);
		if (at < 0 || block.Instructions[at] is not { Definitions: [var result] } divide ||
			function.Values[result].Kind != CilStackValueKind.Int32 ||
			block.Instructions.Any(i => i.Id != divide.Id && i.Operation is
				M68kMachineOperation.Divide or M68kMachineOperation.Remainder or M68kMachineOperation.Call)) return;

		// On the 040/060 replacing a three-register MOVEM with two
		// individual saves can increase modeled cost. Keep the existing
		// allocation if more than one value spans the division.
		if (cpu != M68kCpuTarget.M68020 && function.PreserveCalleeSavedRegisters)
		{
			var before = block.Instructions.Take(at).SelectMany(static i => i.Definitions).ToHashSet();
			if (block.Instructions.Skip(at + 1).SelectMany(static i => i.Uses)
				.Where(before.Contains).Distinct().Skip(1).Any()) return;
		}
		// D0 is the explicit output and native DIVx.L leaves D1 intact.
		block.Instructions[at] = divide with { Clobbers = M68kRegisterSet.None };
	}

	// x - (x / y) * y is the remainder of the original division.
	// Keep that instruction (and its fault) at its evaluation point.
	// Only register copies and constants may separate the three operations.
	private static void RecoverRemainders(M68kMachineFunction function, M68kCpuTarget cpu)
	{
		Dictionary<int, int>? uses = null;
		bool changed = false;
		M68kIntegerRangeAnalysis? ranges = null;
		foreach (var block in function.Blocks)
		{
			var ops = block.Instructions;
			if (!ops.Any(static i => i.Operation == M68kMachineOperation.Divide) ||
				!ops.Any(static i => i.Operation == M68kMachineOperation.Multiply) ||
				!ops.Any(static i => i.Operation == M68kMachineOperation.Subtract)) continue;

			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(function);
			var defs = new Dictionary<int, int>();
			int divisions = 0;
			for (int i = 0; i < ops.Count; i++)
			{
				foreach (int result in ops[i].Definitions) defs[result] = i;
				if (ops[i].Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder) divisions++;
			}
			for (int index = 0; index < ops.Count; index++)
			{
				var sub = ops[index];
				if (sub is not { Operation: M68kMachineOperation.Subtract, SourceInstruction.OpCode: var op,
						Uses: [var x, var product], Definitions: [var difference] } || op != OpCodes.Sub ||
					!Pure(sub) || !Int32(difference)) continue;
				var mulId = Root(product, out bool exclusive);
				if (!exclusive || !defs.TryGetValue(mulId, out int m) || !Int32(mulId) ||
					ops[m] is not { Operation: M68kMachineOperation.Multiply, SourceInstruction.OpCode: var mul,
						Uses: [var a, var b], Definitions.Length: 1 } multiply || mul != OpCodes.Mul ||
					!Pure(multiply)) continue;
				if (!Match(a, b, out int at, out bool only) && !Match(b, a, out at, out only)) continue;
				var div = ops[at];
				if (!Same(x, div.Uses[0]) || !Profitable(at, index, only)) continue;
				bool local = true;
				for (int n = at + 1; n < index; n++)
				{
					if (n == m) continue;
					if (ops[n].Operation is (M68kMachineOperation.Copy or M68kMachineOperation.Constant) &&
						Pure(ops[n])) continue;
					local = false;
					break;
				}
				if (!local) continue;

				int output = div.Definitions[0];
				if (only) ops[at] = div with { Operation = M68kMachineOperation.Remainder };
				else
				{
					var reg = cpu == M68kCpuTarget.M68000 ? M68kRegister.D3 : M68kRegister.D2;
					output = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
						M68kRegisterSet.From(reg), reg).Id;
					ops[at] = div with { Definitions = div.Definitions.Add(output) };
				}
				ops[index] = sub with
				{
					Operation = M68kMachineOperation.Copy, Uses = [output],
					Clobbers = M68kRegisterSet.None, SourceInstruction = null
				};
				changed = true;
			}

			bool Profitable(int at, int end, bool only)
			{
				var div = ops[at];
				int y = Root(div.Uses[1], out _);
				// Signed long overflow leaves the native remainder register
				// unchanged. Keep the original result if that is possible.
				if (!IsUnsigned(div) && cpu != M68kCpuTarget.M68000)
				{
					ranges ??= new M68kIntegerRangeAnalysis(function);
					if (ranges.Get(div.Uses[0]) is not { Minimum: > int.MinValue } &&
						ranges.Get(y) is not ({ Minimum: >= 0 } or { Maximum: < -1 })) return false;
				}
				if (defs.TryGetValue(y, out int source) && ops[source].Operation == M68kMachineOperation.Constant)
					return true;
				// Repeated divides can share a pair already. Keep the existing
				// allocation rather than extend a second fixed result across one.
				if (divisions > 1) return false;
				// On the 020 a disposable compound divisor can live in
				// an address register after the quotient-only division.
				if (only && cpu == M68kCpuTarget.M68020 && defs.TryGetValue(y, out source) &&
					ops[source].Uses.Length > 1 && ops[source].Operation != M68kMachineOperation.Shift) return false;
				if (cpu == M68kCpuTarget.M68000)
				{
					// Keep the original fault path when two computed
					// operands can be live at separate branch exits.
					return function.Blocks.Count == 1 || !defs.TryGetValue(y, out source) ||
						ops[source].Uses.Length < 2 ||
						!defs.TryGetValue(Root(div.Uses[0], out _), out int left) ||
						ops[left].Uses.Length < 2;
				}
				// A live divisor or another temporary can require extra
				// shuffling ahead of the divide-by-zero test.
				int x = Root(div.Uses[0], out _);
				for (int i = end + 1; i < ops.Count; i++)
				foreach (int use in ops[i].Uses)
				{
					int root = Root(use, out _);
					if (root != x && defs.TryGetValue(root, out int p) && p < at &&
						ops[p].Operation != M68kMachineOperation.Constant) return false;
				}
				if (cpu != M68kCpuTarget.M68020 || only || IsUnsigned(div)) return true;
				// Pairing can force a long sign extension ahead of a cheaper
				// word test on the 020. Preserve the word division in that case.
				ranges ??= new M68kIntegerRangeAnalysis(function);
				return ranges.Get(div.Uses[0]) is not { IsSignedWord: true, Minimum: > short.MinValue } ||
					ranges.Get(div.Uses[1]) is not { IsSignedWord: true };
			}

			bool Match(int q, int y, out int at, out bool only)
			{
				int id = Root(q, out only);
				return defs.TryGetValue(id, out at) && Int32(id) &&
					ops[at] is { Operation: M68kMachineOperation.Divide, Uses: [_, var divisor],
						Definitions.Length: 1, SourceInstruction.OpCode: var div, IsSafepoint: false,
						ProducesConditionCodes: false, ConsumesConditionCodes: false } &&
					(div == OpCodes.Div || div == OpCodes.Div_Un) && Same(y, divisor);
			}

			bool Same(int a, int b)
			{
				a = Root(a, out _);
				b = Root(b, out _);
				return a == b || Int32(a) && Int32(b) && defs.TryGetValue(a, out int left) &&
					defs.TryGetValue(b, out int right) && ops[left] is { Operation: M68kMachineOperation.Constant,
						ConstantValue: { } l } && ops[right] is { Operation: M68kMachineOperation.Constant,
						ConstantValue: { } r } && l.Bits == r.Bits;
			}

			int Root(int value, out bool only)
			{
				only = uses.GetValueOrDefault(value) == 1;
				while (defs.TryGetValue(value, out int at) && ops[at] is
					{ Operation: M68kMachineOperation.Copy, Uses: [var source] } copy && Pure(copy) &&
					function.Values[source].Kind == function.Values[value].Kind &&
					function.Values[source].Width == function.Values[value].Width)
				{
					value = source;
					only &= uses.GetValueOrDefault(value) == 1;
				}
				return value;
			}
		}
		if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(function);

		bool Int32(int id) => function.Values[id] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long };
		static bool Pure(M68kMachineInstruction op) => op is { MayThrow: false, IsSafepoint: false,
			MemoryEffect: M68kMachineMemoryEffect.None, ProducesConditionCodes: false, ConsumesConditionCodes: false };
	}

	private readonly record struct DivisionKey(int Left, int Right, bool Unsigned);

	private static void CombineDivisions(M68kMachineFunction function, M68kCpuTarget cpu, CompilationModule? module,
		bool optimizeDivisions)
	{
		if (!function.Blocks.SelectMany(static block => block.Instructions).Where(static i =>
			i.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder).Skip(1).Any()) return;
		var definitions = function.Blocks.SelectMany(static block => block.Instructions)
			.SelectMany(instruction => instruction.Definitions.Select(value => (value, instruction)))
			.ToDictionary(static pair => pair.value, static pair => pair.instruction);
		var constants = new Dictionary<(CilStackValueKind, M68kMachineValueWidth, ulong), int>();
		var frameMemory = module is null ? null : new M68kArithmeticFrameMemory(function, module, definitions);
		var nextIdentity = -1;
		var available = new Dictionary<(int Block, DivisionKey Key), (M68kMachineInstruction First, int? Other)>();
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		M68kIntegerRangeAnalysis? ranges = null;
		// In a simple leaf the second input copies can be discarded
		// together with the obsolete D0 output constraint. With other
		// live inputs the original 68000 coalescing can be cheaper.
		bool releaseInputs = cpu != M68kCpuTarget.M68000 || optimizeDivisions && IsIsolatedPair();

		bool IsIsolatedPair()
		{
			if (!function.RequiresCalleeSaves || function.Blocks is not [var leaf] || leaf.LoopDepth != 0) return false;
			var operations = leaf.Instructions;
			if (operations.Where(i => i.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder)
				.ToArray() is not [var first, var second] || first.Operation == second.Operation) return false;
			var early = operations.TakeWhile(i => i != first).SelectMany(i => i.Definitions).ToHashSet();
			return !operations.SkipWhile(i => i != second).Skip(1).SelectMany(i => i.Uses).Any(early.Contains);
		}
		bool combinedAny = false, registerDivisor = false, combinedExpression = false;
		foreach (var block in function.Blocks)
		{
			// Repeated pure integer expressions share a value number only
			// within the block. The operation, width, signedness and exact
			// input versions distinguish truncations and different masks.
			var expressions = new Dictionary<(M68kMachineOperation Operation, OpCode Code, CilStackValueKind Kind,
				M68kMachineValueWidth Width, int? Immediate, int X, int? Y), int>();
			var repeated = new HashSet<int>();
			var divisors = new HashSet<int>();
			var aliases = new Dictionary<int, int>();
			var memory = new Dictionary<M68kMemoryObject, int>();
			for (var index = 0; index < block.Instructions.Count; index++)
			{
				var instruction = block.Instructions[index];
				TrackFrameValues(instruction);
				TrackExpression(instruction);
				if (instruction.Operation is not (M68kMachineOperation.Divide or M68kMachineOperation.Remainder) ||
					instruction.Uses is not [var left, var right] ||
					instruction.Definitions is not [var result] ||
					function.Values[result].Kind is CilStackValueKind.Float32 or CilStackValueKind.Float64 ||
					function.Values[result].Width != M68kMachineValueWidth.Long)
					continue;
				var key = new DivisionKey(Canonical(left), Canonical(right), IsUnsigned(instruction));
				// Continuing past an earlier integer divide proves its
				// divisor nonzero, even for a different dividend.
				if (!divisors.Add(key.Right))
					block.Instructions[index] = instruction = instruction with { DivisorKnownNonZero = true };
				var owner = block;
				if (!available.TryGetValue((block.Id, key), out var previous))
				{
					// Only inherit a matching computation on a unique incoming
					// edge. Never hoist the first divide or speculate a fault.
					if (function.HasExceptionHandlers || block.LoopDepth != 0 ||
						block.Predecessors is not [var parent] || blocks[parent].LoopDepth != 0 ||
						!available.TryGetValue((parent, key), out previous) ||
						previous.First.Operation == instruction.Operation ||
						!ProfitablePair(blocks[parent], previous.First, instruction, index))
					{
						available.Add((block.Id, key), (instruction, null));
						continue;
					}
					owner = blocks[parent];
				}
				var first = previous.First;
				int reused;
				if (first.Operation == instruction.Operation)
				{
					// Its output is fixed to D0; keep an ordinary SSA copy if it must
					// survive another operation rather than extending that fixed live range.
					reused = PreserveResult(owner, first, first.Definitions[0]);
				}
				else if (previous.Other is { } saved) reused = saved;
				else
				{
					// The software core returns its remainder in D3; native long
					// division returns it in D2. Remainder-first pairs keep D0 as
					// the primary result and preserve their quotient in D2.
					var secondaryRegister = first.Operation == M68kMachineOperation.Divide && cpu == M68kCpuTarget.M68000
						? M68kRegister.D3 : M68kRegister.D2;
					var secondary = function.CreateValue(CilStackValueKind.Int32,
						M68kMachineValueWidth.Long, M68kRegisterSet.From(secondaryRegister), secondaryRegister);
					var combined = first with { Definitions = first.Definitions.Add(secondary.Id) };
					var firstIndex = owner.Instructions.FindIndex(candidate => candidate.Id == first.Id);
					owner.Instructions[firstIndex] = combined;
					definitions[secondary.Id] = combined;
					reused = PreserveResult(owner, combined, secondary.Id);
					available[(owner.Id, key)] = (combined, reused);
				}
				// PreserveResult inserts before the current position, so locate the
				// consumer again. The operand-evaluation instructions stay in place.
				index = block.Instructions.FindIndex(candidate => candidate.Id == instruction.Id);
				block.Instructions[index] = instruction with
				{
					Operation = M68kMachineOperation.Copy,
					Uses = ImmutableArray.Create(reused),
					Clobbers = M68kRegisterSet.None,
					MayThrow = false,
					SourceInstruction = null,
					ProducesConditionCodes = false
				};
				// The second division became an ordinary copy. Retaining
				// its obsolete D0 constraint can displace the quotient.
				if (optimizeDivisions && owner == block && first.Operation != instruction.Operation && releaseInputs &&
					function.Values[result].PrecoloredRegister == M68kRegister.D0)
					function.Values[result] = function.Values[result] with
					{
						PrecoloredRegister = null, AllowedRegisters = M68kRegisterSet.Data
					};
				definitions[result] = block.Instructions[index];
				combinedAny = true;
				combinedExpression |= repeated.Contains(key.Left) || repeated.Contains(key.Right);
				registerDivisor |= !constants.ContainsValue(key.Right);
			}

			bool ProfitablePair(M68kMachineBlock parent, M68kMachineInstruction first, M68kMachineInstruction second, int at)
			{
				static bool Barrier(M68kMachineInstruction i) => i.IsSafepoint || i.LogicalCall != null ||
					i.Operation == M68kMachineOperation.Call;
				if (parent.Instructions.SkipWhile(i => i.Id != first.Id).Skip(1).Any(Barrier) ||
					block.Instructions.Take(at).Any(Barrier) ||
					first.MemoryEffect != M68kMachineMemoryEffect.None || second.MemoryEffect != M68kMachineMemoryEffect.None ||
					first.IsSafepoint || second.IsSafepoint) return false;
				ranges ??= new M68kIntegerRangeAnalysis(function);
				return ranges.Get(first.Uses[0]) is { } dividend && ranges.Get(first.Uses[1]) is { } divisor &&
					CanUseWordDivision(dividend, divisor, IsUnsigned(first)) &&
					(divisor.Minimum != divisor.Maximum || !BitOperations.IsPow2((uint)Math.Abs(divisor.Minimum)));
			}

			int PreserveResult(M68kMachineBlock owner, M68kMachineInstruction producer, int output)
			{
				var saved = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
					M68kRegisterSet.DataOrAddress);
				var copy = function.CreateInstruction(M68kMachineOperation.Copy, producer.IlOffset,
					uses: [output], definitions: [saved.Id], origin: producer.Origin);
				var producerIndex = owner.Instructions.FindIndex(candidate => candidate.Id == producer.Id);
				owner.Instructions.Insert(producerIndex + 1, copy);
				definitions[saved.Id] = copy;
				return saved.Id;
			}

			int Canonical(int value)
			{
				var visited = new HashSet<int>();
				while (value >= 0 && visited.Add(value))
				{
					if (aliases.TryGetValue(value, out var alias)) { value = alias; continue; }
					if (!definitions.TryGetValue(value, out var definition)) break;
					var kind = function.Values[value];
					if (definition.Operation == M68kMachineOperation.Constant && definition.ConstantValue is { } constant)
					{
						var constantKey = (kind.Kind, kind.Width, constant.Bits);
						if (!constants.TryGetValue(constantKey, out var identity))
							constants.Add(constantKey, identity = nextIdentity--);
						return identity;
					}
					if (definition is { Operation: M68kMachineOperation.Copy, Uses: [var source] } &&
						function.Values[source].Kind == kind.Kind && function.Values[source].Width == kind.Width)
					{
						value = source;
						continue;
					}
					break;
				}
				return value;
			}

			void TrackExpression(M68kMachineInstruction i)
			{
				if (i.IsSafepoint || i.Operation == M68kMachineOperation.Call ||
					(i.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				{
					expressions.Clear();
					return;
				}
				if (i is not { Definitions: [var result], SourceInstruction.OpCode: var op,
						MemoryEffect: M68kMachineMemoryEffect.None, MayThrow: false } ||
					i.Uses.Length is < 1 or > 2 || !Integer(result) || !i.Uses.All(Integer)) return;

				var type = function.Values[result];
				var first = function.Values[i.Uses[0]];
				bool supported = i.Operation switch
				{
					M68kMachineOperation.Copy => type.Kind != first.Kind || type.Width != first.Width,
					M68kMachineOperation.Convert => op == OpCodes.Conv_U1 || op == OpCodes.Conv_I1 ||
						op == OpCodes.Conv_U2 || op == OpCodes.Conv_I2 || op == OpCodes.Conv_U4 || op == OpCodes.Conv_I4,
					M68kMachineOperation.Negate => op == OpCodes.Neg,
					M68kMachineOperation.Not => op == OpCodes.Not,
					M68kMachineOperation.Shift => op == OpCodes.Shl || op == OpCodes.Shr || op == OpCodes.Shr_Un,
					M68kMachineOperation.And => op == OpCodes.And,
					M68kMachineOperation.Or => op == OpCodes.Or,
					M68kMachineOperation.Xor => op == OpCodes.Xor,
					M68kMachineOperation.Add => op == OpCodes.Add,
					M68kMachineOperation.Subtract => op == OpCodes.Sub,
					M68kMachineOperation.Multiply => op == OpCodes.Mul,
					_ => false
				};
				if (!supported) return;
				int? rhs = i.Uses.Length == 2 ? Canonical(i.Uses[1]) : null;
				var key = (i.Operation, op, type.Kind, type.Width, i.Immediate, Canonical(i.Uses[0]), rhs);
				if (!expressions.TryGetValue(key, out var identity))
					expressions.Add(key, identity = nextIdentity--);
				else repeated.Add(identity);
				aliases[result] = identity;

				bool Integer(int value) => function.Values[value].Kind == CilStackValueKind.Int32 ||
					CilStackValueLayout.IsSmall(function.Values[value].Kind);
			}

			void TrackFrameValues(M68kMachineInstruction instruction)
			{
				if (instruction.Operation == M68kMachineOperation.Call || instruction.IsSafepoint ||
					(instruction.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)
				{
					memory.Clear();
					return;
				}
				var accesses = frameMemory?.AccessesFor(instruction) ??
					(instruction.ExactMemoryAccesses.IsDefault ? [] : instruction.ExactMemoryAccesses);
				var reads = accesses.Where(static access => access.Kind == M68kExactMemoryAccessKind.Read).ToArray();
				var writes = accesses.Where(static access => access.Writes).ToArray();
				if ((instruction.MemoryEffect & M68kMachineMemoryEffect.Write) != 0 && writes.Length == 0)
				{
					memory.Clear();
					return;
				}
				var copied = new List<(M68kMemoryObject Destination, int Identity)>();
				if (reads is [var read] && writes is [var write] &&
					IsPrivateFrame(read.Object) && IsPrivateFrame(write.Object) &&
					read.Object.Size == write.Object.Size && read.Object.Size % 4 == 0 &&
					instruction.Operation is M68kMachineOperation.AggregateIndirectLoad or
						M68kMachineOperation.AggregateIndirectStore or M68kMachineOperation.AggregateIndirectCopy or
						M68kMachineOperation.LocalLoad or M68kMachineOperation.LocalStore or
						M68kMachineOperation.ArgumentLoad or M68kMachineOperation.ArgumentStore or
						M68kMachineOperation.AggregateFieldLoad)
				{
					for (var offset = 0; offset < read.Object.Size; offset += 4)
						copied.Add((write.Object with { Offset = write.Object.Offset + offset, Size = 4 },
							MemoryIdentity(read.Object with { Offset = read.Object.Offset + offset, Size = 4 })));
				}
				foreach (var written in writes)
					foreach (var old in memory.Keys.Where(written.Object.Overlaps).ToArray()) memory.Remove(old);
				foreach (var copy in copied) memory[copy.Destination] = copy.Identity;
				if (reads is [var scalarRead] && writes.Length == 0 &&
					IsPrivateFrame(scalarRead.Object) && instruction.Definitions is [var loaded] &&
					function.Values[loaded].Width == M68kMachineValueWidth.Long && scalarRead.Object.Size == 4 &&
					instruction.Operation is M68kMachineOperation.Load or M68kMachineOperation.LocalLoad or
						M68kMachineOperation.ArgumentLoad)
					aliases[loaded] = MemoryIdentity(scalarRead.Object);
				if (writes is [var scalarWrite] && reads.Length == 0 &&
					IsPrivateFrame(scalarWrite.Object) && scalarWrite.Object.Size == 4 && scalarWrite.ValueId is { } stored)
					memory[scalarWrite.Object] = Canonical(stored);
			}

			int MemoryIdentity(M68kMemoryObject location)
			{
				if (!memory.TryGetValue(location, out var identity)) memory[location] = identity = nextIdentity--;
				return identity;
			}
		}
		// Dead fixed-register input copies would otherwise overwrite a live
		// result and force the allocator to save and restore it.
		// With a register divisor the extra input constraint can instead
		// help coalesce D0 with the primary result on the 68000. Repeated
		// expressions leave additional fixed inputs and must be cleaned.
		if (combinedAny && (releaseInputs || !registerDivisor || combinedExpression))
			M68kMachineOptimizer.CleanAfterModuleRewrite(function);
	}

	private static bool IsPrivateFrame(M68kMemoryObject memory) =>
		memory.Kind is M68kMemoryObjectKind.FrameSlot or M68kMemoryObjectKind.ArgumentHome && memory.Size > 0;
}
