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
	private sealed record ConstantSwitch(string Label, M68kRegister Selector, int[] Values,
		int Fallback, bool Bytes, bool Signed);

	private readonly List<ConstantSwitch> _constantSwitchTables = [];

	// Only replace a complete terminal switch. Every successor must either
	// return its own literal or feed the sole phi of a common return block.
	private ConstantSwitch? PlanConstantSwitch(CilMethod method, M68kAllocatedFunction allocated,
		IReadOnlyDictionary<int, M68kMachineBlock> blocks)
	{
		var function = allocated.Function;
		if (_request.Cpu != M68kCpuTarget.M68000 || function.HasExceptionHandlers ||
			function.HasDynamicStackAllocation || _conditionalSave != null ||
			method.Signature.ReturnType is not { Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger, Size: 4 } ||
			function.ReservedRegisters.Contains(M68kRegister.A0) ||
			function.ReservedRegisters.Contains(M68kRegister.D0)) return null;
		var entry = blocks[function.EntryBlockId];
		if (entry.Instructions.LastOrDefault() is not { Operation: Op.Switch, Uses: [var selector],
			SourceInstruction: { Operand: int[] targets } source } dispatch ||
			source.OpCode != OpCodes.Switch || targets.Length is < 8 or > 8192 ||
			dispatch.IsSafepoint || dispatch.MayThrow || entry.Predecessors.Count != 0 ||
			!allocated.Allocation.Registers.TryGetValue(selector, out var input) ||
			input.Register > M68kRegister.D7 || input.IsPair ||
			function.Values[selector].Width != M68kMachineValueWidth.Long) return null;

		var results = new Dictionary<int, int>();
		int? join = null;
		foreach (int id in entry.Successors)
		{
			var arm = blocks[id];
			if (arm.ControlFlowPredecessors.Any(p => p != entry.Id) || arm.Phis.Count != 0 ||
				arm.Instructions.Count is < 1 or > 2 ||
				arm.Instructions[0] is not { Operation: Op.Constant, Definitions: [var value],
					Uses.Length: 0, ConstantValue: { Kind: M68kMachineConstantKind.Int32 } literal } ||
				function.Values[value].Kind != CilStackValueKind.Int32 ||
				arm.Instructions.Any(HasEffects) ||
				!results.TryAdd(arm.StartIlOffset, unchecked((int)literal.Bits))) return null;

			if (arm.Successors.Count == 0)
			{
				if (arm.Instructions[^1] is not { Operation: Op.Return, Uses: [var returned] } ||
					returned != value) return null;
				continue;
			}
			if (arm.Successors.Count != 1 || arm.Instructions.Count == 2 && arm.Instructions[1].Operation != Op.Branch ||
				join != null && join != arm.Successors[0]) return null;
			join = arm.Successors[0];
			var merge = blocks[join.Value];
			if (merge.Successors.Count != 0 || merge.Phis is not [var phi] ||
				!phi.Inputs.TryGetValue(id, out int incoming) || incoming != value ||
				merge.Instructions is not [{ Operation: Op.Return, Uses: [var result] } ret] ||
				HasEffects(ret) || result != phi.Definition) return null;
		}
		if (blocks.Count != 1 + results.Count + (join.HasValue ? 1 : 0) ||
			!results.TryGetValue(source.NextOffset, out int fallback)) return null;
		var values = new int[targets.Length];
		for (int n = 0; n < targets.Length; n++)
			if (!results.TryGetValue(targets[n], out values[n])) return null;

		int min = values.Min(), max = values.Max();
		bool signed = min < 0;
		if (min < short.MinValue || max > (signed ? short.MaxValue : ushort.MaxValue)) return null;
		bool bytes = targets.Length <= 256 && min >= sbyte.MinValue && max <= (signed ? sbyte.MaxValue : byte.MaxValue);
		return new(UniqueLabel("constant-switch"), input.Register, values, fallback, bytes, signed);

		static bool HasEffects(M68kMachineInstruction op) =>
			op.MemoryEffect != M68kMachineMemoryEffect.None || !op.ExactMemoryAccesses.IsDefaultOrEmpty ||
			op.IsSafepoint || op.MayThrow || op.ProducesConditionCodes || op.ConsumesConditionCodes ||
			op.RequiresLiveCallerFrame || op.LogicalCall != null || !op.Clobbers.IsEmpty;
	}

	private void EmitConstantSwitch(CilMethod method, M68kAllocatedFunction allocated, ConstantSwitch table)
	{
		var fallback = UniqueLabel("constant-switch-default");
		var done = UniqueLabel("constant-switch-return");
		EmitAllocatedMove(table.Selector, M68kRegister.D0, M68kMachineValueWidth.Long);
		_assembler.EmitWord(0x0C80); // One unsigned test also excludes negative indices.
		_assembler.EmitLong((uint)table.Values.Length);
		_assembler.EmitBranch(M68kCondition.CarryClear, fallback);
		if (!table.Bytes) _assembler.EmitWord(0xD040); // ADD.W D0,D0
		_assembler.EmitWord(0x41F9); // LEA table,A0
		_assembler.EmitAddress(table.Label);
		// The range check leaves every bit above the selected width zero.
		_assembler.EmitWord(table.Bytes ? (ushort)0x1030 : (ushort)0x3030);
		_assembler.EmitWord(0); // MOVE.B/W (A0,D0.W),D0
		if (table.Signed)
		{
			if (table.Bytes) _assembler.EmitWord(0x4880);
			_assembler.EmitWord(0x48C0);
		}
		_assembler.EmitBranch(M68kCondition.True, done);
		_assembler.Mark(fallback);
		EmitAllocatedImmediate(table.Fallback, M68kRegister.D0);
		_assembler.Mark(done);
		EmitAllocatedFrameTeardown(method, allocated);
		EmitAllocatedReturn(method, allocated.Function);
		_constantSwitchTables.Add(table);
	}

	private void EmitConstantSwitchTables()
	{
		foreach (var table in _constantSwitchTables)
		{
			_assembler.Mark(table.Label);
			foreach (int value in table.Values)
			{
				if (table.Bytes) _assembler.EmitByte(unchecked((byte)value));
				else _assembler.EmitWord(unchecked((ushort)value));
			}
			_assembler.AlignWord();
		}
	}
}
