/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Two consecutive unsigned word fields in a known local can share a
	// longword transfer. Never infer contiguity from declaration order.
	private void MergeAdjacentFrameFields(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_memoryManagement != M68kMemoryManagement.None) return;
		var aligned = AlignedFrameArguments(methods, functions, roots);
		foreach (var method in methods)
		{
			aligned.TryGetValue(method.Identity, out var arguments);
			if (!functions.TryGetValue(method.Identity, out var f) || f.LocalHomes.Count == 0 && arguments == null ||
				f.HasExceptionHandlers || f.HasDynamicStackAllocation) continue;
			Dictionary<int, int>? counts = null;
			bool changed = false;
			foreach (var block in f.Blocks)
			{
				var code = block.Instructions;
				if (code.Count < 6 || !code.Any(i => i.SourceInstruction?.OpCode == OpCodes.Ldfld ||
					i.SourceInstruction?.OpCode == OpCodes.Stfld)) continue;
				var definitions = new Dictionary<int, int>();
				int previous = -1;
				for (int n = 0; n < code.Count; n++)
				{
					var op = code[n];
					if (op.Definitions is [var dest]) definitions[dest] = n;
					if (op.Operation is Op.Copy or Op.LocalAddress or Op.Constant or Op.Shift &&
						!op.MayThrow && !op.IsSafepoint && op.LogicalCall == null &&
						op.MemoryEffect == M68kMachineMemoryEffect.None && !op.ProducesConditionCodes &&
						!op.ConsumesConditionCodes && (op.ExactMemoryAccesses.IsDefaultOrEmpty ||
							op.Operation == Op.LocalAddress && op.ExactMemoryAccesses is
								[{ Kind: M68kExactMemoryAccessKind.Address }])) continue;
					int first = previous;
					previous = op.Operation is Op.Load or Op.Store ? n : -1;
					if (first < 0 || previous < 0 || code[first].Operation != op.Operation ||
						!Field(code[first], out var storage, out int offset) ||
						!Field(op, out var other, out int lowOffset) || other != storage ||
						(offset & 1) != 0 || offset < 0 || offset > storage.Size - 4 ||
						lowOffset != offset + 2) continue;
					int local = storage.Index;
					var span = storage.Argument ? default : M68kMemoryModel.FrameObject(
						M68kMemoryObjectKind.FrameSlot, local, f.LocalHomes[local], offset, 4);
					if (op.Operation == Op.Store)
					{
						if (code[first].Uses is not [_, var hi] || op.Uses is not [_, var lo] ||
							!Single(hi) || !Literal(hi, out uint high) || !Literal(lo, out uint low)) continue;
						int at = definitions[hi];
						var packed = M68kMachineConstant.Int32(unchecked((int)((high << 16) | (low & 0xffff))));
						code[at] = M68kMachineOptimizer.AsConstant(code[at], packed);
						code[first] = storage.Argument ? code[first] with { MemorySize = 4 } :
							f.CreateInstruction(Op.LocalStore, op.IlOffset, uses: [hi],
							memoryEffect: M68kMachineMemoryEffect.Write, argumentIndex: local,
							origin: op.Origin, memoryOffset: offset, memorySize: 4,
							exactMemoryAccesses: [new(span, M68kExactMemoryAccessKind.Write, hi)]);
						code.RemoveAt(n);
					}
					else
					{
						// Only replace the full big-endian reconstruction. Separate
						// consumers of either half still require the original loads.
						if (n + 1 >= code.Count || code[first].Definitions is not [var hi] ||
							op.Definitions is not [var lo] || !Single(hi) || !Single(lo) ||
							code[n + 1] is not { Operation: Op.Or, Uses: [var upper, var lower],
								Definitions: [var result] } combine || lower != lo ||
							f.Values[result].Kind != CilStackValueKind.Int32 ||
							!M68kMachineOptimizer.IsPlainInteger(f, combine, allowNarrow: true) ||
							!ShiftedHigh(upper, hi)) continue;
						code[n + 1] = storage.Argument ?
							code[first] with { Definitions = [result], MemorySize = 4 } :
							f.CreateInstruction(Op.LocalLoad, combine.IlOffset, definitions: [result],
							memoryEffect: M68kMachineMemoryEffect.Read, argumentIndex: local,
							origin: combine.Origin, memoryOffset: offset, memorySize: 4,
							exactMemoryAccesses: [new(span, M68kExactMemoryAccessKind.Read, result)]);
						code.RemoveAt(n);
						code.RemoveAt(first);
					}
					changed = true;
					break;
				}

				bool Field(M68kMachineInstruction fieldOp, out (bool Argument, int Index, int Size) storage, out int offset)
				{
					storage = default;
					offset = -1;
					bool load = fieldOp.Operation == Op.Load;
					if (fieldOp.SourceInstruction is not { IsVolatile: false } source ||
						source.OpCode != (load ? OpCodes.Ldfld : OpCodes.Stfld) ||
						fieldOp.MemoryEffect != (load ? M68kMachineMemoryEffect.Read : M68kMachineMemoryEffect.Write) ||
						fieldOp.IsSafepoint || fieldOp.LogicalCall != null || fieldOp.MemoryOffset != 0 ||
						fieldOp.MemorySize != 0 || fieldOp.Uses.Length == 0 || fieldOp.TransportsManagedByrefOwner ||
						!definitions.TryGetValue(Root(fieldOp.Uses[0]), out int at)) return false;
					if (code[at] is { Operation: Op.LocalAddress, ArgumentIndex: int index, MemoryOffset: 0 } &&
						f.LocalHomes.TryGetValue(index, out var home) && !home.HasGcReferences)
						storage = (false, index, home.Size);
					else if (code[at] is { Operation: Op.Argument, ArgumentIndex: int arg } &&
						arguments != null && arguments.TryGetValue(arg, out int size) &&
						arg >= 0 && arg < method.Signature.ParameterTypes.Length &&
						method.Signature.ParameterTypes[arg].Kind == CilTypeKind.ManagedPointer &&
						fieldOp.ExactMemoryAccesses.IsDefaultOrEmpty)
						storage = (true, arg, size);
					else return false;
					var field = ResolveAllocatedField(method, fieldOp);
					if (field.IsStatic || field.ExternalOffset != null ||
						field.Type is not { Kind: CilTypeKind.UnsignedInteger, Size: 2 }) return false;
					return _module.GetTypeLayout(field).FieldOffsets.TryGetValue(field.Handle, out offset);
				}

				bool Literal(int id, out uint bits)
				{
					bits = 0;
					if (!definitions.TryGetValue(id, out int at) ||
						code[at] is not { Operation: Op.Constant, ConstantValue: { } value } ||
						!M68kMachineOptimizer.IsPlainInteger(f, code[at])) return false;
					bits = (uint)value.Bits;
					return true;
				}

				int Root(int id, bool single = false)
				{
					while (definitions.TryGetValue(id, out int at) &&
						code[at] is { Operation: Op.Copy, Uses: [var source], MemoryOffset: 0,
							ManagedByrefProjection: M68kManagedByrefProjection.None } && (!single || Single(id)))
						id = source;
					return id;
				}

				bool ShiftedHigh(int id, int high)
				{
					int root = Root(id, true);
					return Single(root) && definitions.TryGetValue(root, out int at) &&
						code[at] is { Operation: Op.Shift, Immediate: 16, Uses: [var input], SourceInstruction.OpCode: var shift } &&
						shift == OpCodes.Shl && Root(input, true) == high;
				}
			}
			if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(f);

			bool Single(int id) => (counts ??= M68kConditionFlowOptimizer.BuildUseCounts(f)).GetValueOrDefault(id) == 1;
		}
	}
}
