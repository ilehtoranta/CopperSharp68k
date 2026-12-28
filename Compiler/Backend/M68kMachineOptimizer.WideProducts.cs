/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Numerics;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;
using Product = CopperSharp.Compiler.Backend.M68kProductFlags;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineOptimizer
{
	// MULU.W and MULS.W ignore the upper half of both operands.
	// Keep the masked alternative until allocation. A count or
	// another product can still require the unmasked source.
	internal static M68kMachineFunction? RemoveWordProductMasks(M68kMachineFunction f)
	{
		M68kMachineFunction? original = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (!code.Any(i => i.Operation == Op.MultiplyWordPair) ||
				!code.Any(i => i.Operation == Op.And)) continue;
			var defs = new Dictionary<int, M68kMachineInstruction>();
			for (int n = 0; n < code.Count; n++)
			{
				var op = code[n];
				if (op.Definitions is [var d]) defs.Add(d, op);
				if (op is not { Operation: Op.MultiplyWordPair, Uses: [var x, var y] } || n < 2) continue;
				Simplify(n - 2, x);
				Simplify(n - 1, y);
			}

			void Simplify(int i, int id)
			{
				if (code[i] is not { Operation: Op.Copy, Definitions: [var to], Uses: [var source] } copy ||
					to != id || !PureArithmeticValue(copy) || defs.GetValueOrDefault(source) is not
						{ Operation: Op.And, Uses: [var input, var mask] } andMask || !PureArithmeticValue(andMask) ||
					!OrdinaryLong(f, input) || defs.GetValueOrDefault(mask) is not { Operation: Op.Constant,
						ConstantValue: { Kind: M68kMachineConstantKind.Int32, Bits: 0xFFFF } }) return;
				original ??= f.CopyForAllocation();
				code[i] = AsCopy(copy, input);
			}
		}
		if (original != null) CleanAfterModuleRewrite(f);
		return original;
	}

	// Releasing D3 and D4 can place a live scalar in an otherwise
	// available register pair. Compare both colorings before keeping
	// the smaller clobber set for a two-part product.
	internal static M68kMachineFunction? ReleaseWideProductScratch(M68kMachineFunction f)
	{
		M68kMachineFunction? original = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			for (int n = 0; n < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.MultiplyLongPair, Immediate: int flags } product ||
					((Product)flags & Product.WordMask) == 0) continue;
				original ??= f.CopyForAllocation();
				code[n] = product with { Clobbers = M68kRegisterSet.From(
					M68kRegister.D0, M68kRegister.D1, M68kRegister.D2) };
			}
		}
		return original;
	}

	private readonly record struct ProductInput(int Value, short Extension, ulong Constant, short Narrow = 0);

	// Fixed staging registers prevent ordinary CSE from seeing equal
	// products. Reuse the earlier unconstrained pair, never the transient
	// D0:D1 result. Inputs are SSA identities, including their extensions.
	private static void ShareWideProducts(M68kMachineFunction f, ref M68kMachineFunction? original)
	{
		Dictionary<int, int>? uses = null;
		bool changed = false;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			if (code.Count(op => op.Operation == Op.Multiply && op.Definitions is [var d] &&
				f.Values[d].Kind == CilStackValueKind.Int64) < 2) continue;
			var defs = code.Where(i => i.Definitions.Length == 1).ToDictionary(i => i.Definitions[0]);
			var products = new Dictionary<(ProductInput, ProductInput), int>();
			var lastUses = new Dictionary<int, int>();
			for (int i = 0; i < code.Count; i++)
				foreach (int input in code[i].Uses) lastUses[input] = i;
			uses ??= M68kConditionFlowOptimizer.BuildUseCounts(f);
			for (int n = 0; n + 1 < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.Multiply, Uses: [var x, var y], Definitions: [var result],
						SourceInstruction: { } source } mul || source.OpCode != OpCodes.Mul ||
					!PureArithmeticValue(mul) || f.Values[result] is not { Kind: CilStackValueKind.Int64,
						PrecoloredRegister: M68kRegister.D0 } || uses.GetValueOrDefault(result) != 1 ||
					code[n + 1] is not { Operation: Op.Copy, Uses: [var from], Definitions: [var output] } copy ||
					from != result || !PureArithmeticValue(copy) || f.Values[output] is not
						{ Kind: CilStackValueKind.Int64, PrecoloredRegister: null, IsSpillTemporary: false }) continue;
				var a = Input(x);
				var b = Input(y);
				if (!products.TryGetValue((a, b), out int prior) && !products.TryGetValue((b, a), out prior))
				{
					products.Add((a, b), output);
					continue;
				}
				// Reuse a pair only while it is already live. Extending
				// its lifetime across another product can add a spill.
				if (uses.GetValueOrDefault(output) != 1 || !lastUses.TryGetValue(output, out int end) ||
					!lastUses.TryGetValue(prior, out int available) ||
					end >= available && !HalfReduction(available, end, prior, output)) continue;
				original ??= f.CopyForAllocation();
				code[n + 1] = AsCopy(copy, prior);
				changed = true;
			}

			// If the first product feeds a fixed shift just before the
			// reduction, both halves are still available at the shift.
			// Sharing also lets SelectHalfReductions consume the pair
			// directly, without staging its upper half in D0:D1.
			bool HalfReduction(int at, int end, int prior, int output) =>
				end == at + 3 && end + 1 < code.Count &&
				code[at] is { Operation: Op.Copy, Uses: [var x], Definitions: [var input] } && x == prior &&
				code[at + 1] is { Operation: Op.Shift, Uses: [var y], Immediate: 32, SourceInstruction: { } source,
					Definitions: [var shifted] } && y == input && (source.OpCode == OpCodes.Shr || source.OpCode == OpCodes.Shr_Un) &&
				code[at + 2] is { Operation: Op.Copy, Uses: [var z], Definitions: [var high] } && z == shifted &&
				code[end] is { Operation: Op.Add or Op.Subtract or Op.Xor or Op.And or Op.Or,
					Uses: [var a, var b], Definitions: [var sum] } && (a == high && b == output || a == output && b == high) &&
				code[end + 1] is { Operation: Op.Convert, Uses: [var value], Definitions: [var result] } && value == sum &&
				OrdinaryLong(f, result) && PureArithmeticValue(code[end]) && PureArithmeticValue(code[end + 1]);

			ProductInput Input(int id)
			{
				id = SkipCopies(id);
				if (defs.TryGetValue(id, out var op) && PureArithmeticValue(op))
				{
					if (op is { Operation: Op.Constant, ConstantValue: { Kind: M68kMachineConstantKind.Int64 } literal })
						return new(-1, 0, literal.Bits);
					if (op is { Operation: Op.Convert, Uses: [var input], SourceInstruction: { } conversion } &&
						(conversion.OpCode == OpCodes.Conv_I8 || conversion.OpCode == OpCodes.Conv_U8))
					{
						input = SkipCopies(input);
						if (defs.GetValueOrDefault(input) is { Operation: Op.Convert, Uses: [var raw],
							SourceInstruction: { } source } narrow && PureArithmeticValue(narrow))
						{
							var opCode = source.OpCode;
							if (opCode == OpCodes.Conv_U1 || opCode == OpCodes.Conv_I1 ||
								opCode == OpCodes.Conv_U2 || opCode == OpCodes.Conv_I2)
							{
								var width = opCode == OpCodes.Conv_U1 || opCode == OpCodes.Conv_I1
									? M68kMachineValueWidth.Byte : M68kMachineValueWidth.Word;
								return new(SkipCopies(raw, width), conversion.OpCode.Value, 0, opCode.Value);
							}
						}
						return new(input, conversion.OpCode.Value, 0);
					}
				}
				return new(id, 0, 0);
			}

			bool Integer(int id, M68kMachineValueWidth width) =>
				f.Values[id].Kind is >= CilStackValueKind.UnsignedByte and <= CilStackValueKind.Int32 &&
				f.Values[id].Width >= width && !f.ManagedByrefTypes.ContainsKey(id);

			int SkipCopies(int id, M68kMachineValueWidth? lowBits = null)
			{
				for (int depth = 0; depth < 16 && defs.TryGetValue(id, out var op) &&
					op is { Operation: Op.Copy, Uses: [var input] } && PureArithmeticValue(op) &&
					(lowBits is { } bits ? Integer(id, bits) && Integer(input, bits) :
					 f.Values[id].Width == f.Values[input].Width && f.Values[id].Kind == f.Values[input].Kind); depth++)
					id = input;
				return id;
			}
		}
		if (changed) CleanAfterModuleRewrite(f);
	}

	// Choose between shifts, short addition chains, word or long
	// products and the general pair-by-pair multiplication.
	private static void SelectWideProducts(M68kMachineFunction f, M68kCpuTarget cpu,
		ref M68kMachineFunction? original)
	{
		Dictionary<int, int>? uses = null;
		M68kIntegerRangeAnalysis? ranges = null;
		M68kInstructionLiveness? liveness = null;
		foreach (var block in f.Blocks)
		{
			var code = block.Instructions;
			// With two products the first result may already occupy
			// a pair. Releasing both sets of scratch registers together
			// can avoid a spill. A variable shift also needs D2 for its
			// count and can need additional staging in this case.
			int selected = 0, speculative = -1;
			bool variableShift = code.Any(i => i.Operation == Op.Shift && i.Immediate == null);
			bool combineProducts = !variableShift && cpu is M68kCpuTarget.M68000 or M68kCpuTarget.M68060 &&
				code.Count(i => i.Operation == Op.Multiply && i.Definitions is [var d] &&
					f.Values[d].Kind == CilStackValueKind.Int64) == 2;
			for (int n = 2; n < code.Count; n++)
			{
				if (code[n] is not { Operation: Op.Multiply, Uses: [var x, var y], Definitions: [var result],
						SourceInstruction: { } source } mul || source.OpCode != OpCodes.Mul ||
					!Pair(result, M68kRegister.D0) || !Pair(x, M68kRegister.D0) || !Pair(y, M68kRegister.D2) ||
					!PureArithmeticValue(mul) || code[n - 2] is not { Operation: Op.Copy, Uses: [var a], Definitions: [var d0] } left ||
					code[n - 1] is not { Operation: Op.Copy, Uses: [var b], Definitions: [var d2] } right ||
					x != d0 || y != d2 || !PureArithmeticValue(left) || !PureArithmeticValue(right)) continue;
				uses ??= M68kConditionFlowOptimizer.BuildUseCounts(f);
				if (uses.GetValueOrDefault(x) != 1 || uses.GetValueOrDefault(y) != 1) continue;
				bool first = !Scale(b, n - 3, out int shift, out int factor);
				bool scaled = !first || Scale(a, n - 3, out shift, out factor);
				bool native = cpu is M68kCpuTarget.M68020 or M68kCpuTarget.M68040;
				// On the 020 a short addition chain can finish before
				// a long multiply. Keep power-of-two shifts available
				// for the window simplifier on every target.
				if ((!scaled || cpu == M68kCpuTarget.M68040 && shift == 0) &&
					Operand(a, n - 3) is { } p && Operand(b, n - 3) is { } q &&
					(p.Signed || p.Unsigned) && (q.Signed || q.Unsigned) &&
					(!scaled || p.Signed && q.Signed || p.Unsigned && q.Unsigned))
				{
					original ??= f.CopyForAllocation();
					// Keep the variable multiplicand in D0. The software
					// loop preserves it in D2 for a known negative factor.
					if (p.Source.ConstantValue != null) (p, q) = (q, p);
					bool words = (p.SignedWord || p.UnsignedWord) && (q.SignedWord || q.UnsignedWord);
					Product signs = words ? Signs(p.SignedWord, p.UnsignedWord, q.SignedWord, q.UnsignedWord) :
						native ? Signs(p.Signed, p.Unsigned, q.Signed, q.Unsigned) :
						(p.Unsigned ? Product.Unsigned : Product.SignedLeft) | (q.Unsigned ? Product.Unsigned : Product.SignedRight);
					if (!words && !native && q.Source.ConstantValue is { } factorValue && unchecked((long)factorValue.Bits) < 0)
						signs = (signs & Product.SignedLeft) | Product.NegativeConstant;
					code[n - 2] = Stage(left, M68kRegister.D0, p.Source);
					code[n - 1] = Stage(right, M68kRegister.D1, q.Source);
					var clobbers = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1);
					if (!words && !native)
					{
						clobbers = clobbers.Add(M68kRegister.D2).Add(M68kRegister.D3);
						if ((signs & Product.NegativeConstant) == 0 &&
							!(signs == Product.Unsigned && p.UnsignedWord && StagedHighWord(p.Source, q.Source, n - 3)) &&
							(p.UnsignedWord || p.SignedWord || q.UnsignedWord || q.SignedWord))
						{
							bool crowded = Crowded(mul.Id);
							if (!crowded || combineProducts)
							{
								if (crowded) speculative = n;
								selected++;
								signs |= p.UnsignedWord || p.SignedWord ? Product.WordLeft : Product.WordRight;
							}
						}
					}
					if (!words && (native ? signs is Product.SignedLeft or Product.SignedRight : (signs & Product.Signed) != 0))
						clobbers = clobbers.Add(M68kRegister.D4);
					code[n] = mul with { Operation = words ? Op.MultiplyWordPair : Op.MultiplyLongPair,
						Immediate = (int)signs, Clobbers = clobbers };
					continue;
				}
				if (!scaled)
				{
					if (!native) continue;
					original ??= f.CopyForAllocation();
					code[n] = mul with
					{
						Operation = Op.MultiplyFullPair,
						Clobbers = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1, M68kRegister.D2, M68kRegister.D3)
					};
					continue;
				}

				original ??= f.CopyForAllocation();
				if (first) code[n - 2] = left with { Uses = [b] };
				code[n] = factor != 0 ? mul with
				{
					Operation = Op.MultiplyPairByConstant, Uses = [x], Immediate = factor,
					Clobbers = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1, M68kRegister.D2, M68kRegister.D3)
				} : mul with
				{
					Operation = Op.Shift, Uses = [x], Immediate = shift,
					SourceInstruction = source with { OpCode = OpCodes.Shl },
					Clobbers = M68kRegisterSet.From(M68kRegister.D0, M68kRegister.D1, M68kRegister.D2)
				};
			}

			if (selected == 1 && speculative >= 0)
			{
				var product = code[speculative];
				code[speculative] = product with { Immediate = product.Immediate & ~(int)Product.WordMask };
			}

			static Product Signs(bool signedA, bool unsignedA, bool signedB, bool unsignedB) =>
				unsignedA && unsignedB ? Product.Unsigned : signedA && signedB ? Product.Signed :
				signedA ? Product.SignedLeft : Product.SignedRight;

			(M68kMachineInstruction Source, bool Signed, bool Unsigned, bool SignedWord, bool UnsignedWord)?
				Operand(int id, int start)
			{
				for (int i = start; i >= 0; i--)
				{
					var op = code[i];
					if (op.Definitions is not [var def] || def != id) continue;
					if (!PureArithmeticValue(op)) return null;
					if (op is { Operation: Op.Copy, Uses: [var input] })
					{
						id = input;
						continue;
					}
					if (op is { Operation: Op.Constant, ConstantValue: { Kind: M68kMachineConstantKind.Int64 } literal })
					{
						long number = unchecked((long)literal.Bits);
						return (op, number is >= int.MinValue and <= int.MaxValue, literal.Bits <= uint.MaxValue,
							number is >= short.MinValue and <= short.MaxValue, literal.Bits <= ushort.MaxValue);
					}
					if (op is not { Operation: Op.Convert, Uses: [var value], SourceInstruction: { } source } ||
						source.OpCode != OpCodes.Conv_I8 && source.OpCode != OpCodes.Conv_U8 ||
						f.Values[value] is not { PrecoloredRegister: null, IsGcReference: false, IsSpillTemporary: false } v ||
						f.ManagedByrefTypes.ContainsKey(value)) return null;
					if (v.Kind is not (CilStackValueKind.Int32 or CilStackValueKind.SignedWord or
						CilStackValueKind.UnsignedWord or CilStackValueKind.SignedByte or
						CilStackValueKind.UnsignedByte or CilStackValueKind.BooleanByte)) return null;
					bool signed = source.OpCode == OpCodes.Conv_I8;
					ranges ??= new M68kIntegerRangeAnalysis(f);
					var range = ranges.Get(value);
					bool nonnegative = range is { Minimum: >= 0 };
					return (op, signed || nonnegative, !signed || nonnegative,
						(signed || nonnegative) && range is { IsSignedWord: true }, range is { IsUnsignedWord: true });
				}
				return null;
			}

			M68kMachineInstruction Stage(M68kMachineInstruction copy, M68kRegister register,
				M68kMachineInstruction input)
			{
				int id = copy.Definitions[0];
				f.Values[id] = f.Values[id] with
				{
					Kind = CilStackValueKind.Int32, Width = M68kMachineValueWidth.Long, PrecoloredRegister = register,
					AllowedRegisters = M68kRegisterSet.From(register)
				};
				if (input.ConstantValue is { } literal)
					return AsConstant(copy, M68kMachineConstant.Int32(unchecked((int)literal.Bits)));
				return AsCopy(copy, input.Uses[0]);
			}

			// A shifted, masked word and a computed multiplier both
			// compete for D2. Preserve the existing staged product when
			// changing the scratch operand can cost two extra moves.
			bool StagedHighWord(M68kMachineInstruction word, M68kMachineInstruction other, int start)
			{
				if (word.Uses is not [var id] || other.Uses is not [var second]) return false;
				bool computed = false;
				for (int i = start; i >= 0; i--)
				{
					var op = code[i];
					if (op.Definitions is not [var d]) continue;
					if (d == second) computed = op.Operation != Op.Copy && op.Operation != Op.Argument;
					if (d != id) continue;
					if (op.Operation is Op.And or Op.Copy && op.Uses.Length > 0) id = op.Uses[0];
					else return computed && op.Operation == Op.Shift;
				}
				return false;
			}

			bool Scale(int id, int start, out int shift, out int factor)
			{
				shift = factor = 0;
				for (int i = start; i >= 0; i--)
				{
					if (code[i].Definitions is not [var def] || def != id) continue;
					if (code[i] is { Operation: Op.Copy, Uses: [var input] } copy && PureArithmeticValue(copy))
					{
						id = input;
						continue;
					}
					if (code[i] is not { Operation: Op.Constant, ConstantValue: { Kind: M68kMachineConstantKind.Int64 } literal }) return false;
					if (BitOperations.IsPow2(literal.Bits))
					{
						shift = BitOperations.TrailingZeroCount(literal.Bits);
						return shift != 0;
					}
					if (!M68kWideScale.Fits(unchecked((long)literal.Bits))) return false;
					factor = unchecked((int)literal.Bits);
					return true;
				}
				return false;
			}
		}

		// With two or more unrelated values live across a multiply,
		// changing the scratch set can displace an existing assignment.
		bool Crowded(int id)
		{
			liveness ??= M68kLivenessAnalysis.AnalyzeInstructions(f, M68kLivenessAnalysis.Analyze(f));
			int count = 0;
			foreach (int input in liveness.LiveBefore[id])
				if (liveness.LiveAfter[id].Contains(input) &&
					(f.Values[input].Width == M68kMachineValueWidth.LongPair || ++count > 1)) return true;
			return false;
		}

		bool Pair(int id, M68kRegister reg) => f.Values[id] is
			{ Kind: CilStackValueKind.Int64, Width: M68kMachineValueWidth.LongPair } v && v.PrecoloredRegister == reg;
	}
}
