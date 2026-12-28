/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private bool IsIndependentEntryCall(CilMethod caller, M68kMachineInstruction instruction)
	{
		var source = instruction.Origin?.SourceInstruction ?? instruction.SourceInstruction;
		if (source is not { Operand: int } || source.OpCode != System.Reflection.Emit.OpCodes.Call ||
			instruction.StackVarargsRegister != null || instruction.HasExplicitPlatformBase ||
			instruction.PlatformBaseConvention != null) return false;
		return ResolveAllocatedMachineMethod(caller, instruction).Definition is
			{ IsImport: false, Signature.Header.IsInstance: false, Signature.ParameterTypes.Length: 0 };
	}

	private M68kAllocatedFunction RefineAllocatedPreservation(M68kAllocatedFunction allocated)
	{
		if (allocated.Frame.CalleeSavedRegisters.Count == 0) return allocated;
		var instructions = allocated.Function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		var nonEmittedConstants = instructions.Where(instruction =>
				_allocatedSuppressedInstructions.Contains(instruction.Id) &&
				instruction.Operation is M68kMachineOperation.Constant or M68kMachineOperation.Copy &&
				instruction.Definitions is [var value] &&
				IsAllocatedScalarIntegerConstant(allocated.Function, value))
			.Select(static instruction => instruction.Definitions[0]).ToHashSet();
		nonEmittedConstants.UnionWith(_allocatedBitBranchDeadValues);
		nonEmittedConstants.UnionWith(_allocatedDiscardedReadValues);
		var selectedClobbers = instructions.Where(instruction =>
				_allocatedConstantMultiplies.ContainsKey(instruction.Id) || _checkedProducts.ContainsKey(instruction.Id))
			.ToDictionary(static instruction => instruction.Id, instruction =>
			{
				var clobbers = instruction.Clobbers;
				if (_checkedProducts.ContainsKey(instruction.Id))
					return clobbers.Remove(M68kRegister.D2).Remove(M68kRegister.D3);
				var plan = _allocatedConstantMultiplies[instruction.Id];
				if (plan.Partial is { } layout)
				{
					if (!layout.Writes(3)) clobbers = clobbers.Remove(M68kRegister.D3);
					if (!layout.Writes(2)) clobbers = clobbers.Remove(M68kRegister.D2);
					return clobbers;
				}

				// Shift/add products use D2 and D0 (only D0 for 0/1/-1).
				clobbers = clobbers.Remove(M68kRegister.D3);
				return plan.Factor is -1 or 0 or 1 ? clobbers.Remove(M68kRegister.D2) : clobbers;
			});
		var registers = M68kAllocatedPreservationAnalysis.RequiredRegisters(
			allocated.Function, allocated.Allocation, allocated.Frame.CalleeSavedRegisters,
			nonEmittedConstants, selectedClobbers,
			_allocatedFunctionAddressSwitches.Values.SelectMany(static plan =>
				new[] { plan.Selector, plan.ValueRegister })
				.Concat(allocated.ParallelCopies.ReferencedRegisters));
		if (allocated.Function.SourceMethod?.PreserveScratchRegisters == true)
			registers = registers.Concat(new[] { M68kRegister.D0, M68kRegister.D1,
				M68kRegister.A0, M68kRegister.A1 }).Distinct().Order().ToArray();
		return registers.Count == allocated.Frame.CalleeSavedRegisters.Count ? allocated : allocated with
		{
			Frame = allocated.Frame with { CalleeSavedRegisters = registers },
			Statistics = allocated.Statistics with { CalleeSavedRegisters = registers.Count }
		};
	}

	private static bool IsAllocatedScalarIntegerConstant(M68kMachineFunction function, int value)
	{
		var visited = new HashSet<int>();
		while (visited.Add(value))
		{
			var machineValue = function.Values[value];
			if (machineValue.Kind is < CilStackValueKind.BooleanByte or > CilStackValueKind.Int32 ||
				machineValue.Width is not (M68kMachineValueWidth.Byte or M68kMachineValueWidth.Word or M68kMachineValueWidth.Long))
			{
				return false;
			}
			var definition = function.Blocks.SelectMany(static block => block.Instructions)
				.SingleOrDefault(instruction => instruction.Definitions.Contains(value));
			if (definition is { Operation: M68kMachineOperation.Constant })
			{
				// Inspect the actual constant kind as well as the transport width:
				// a copied lane or bitcast must not reinterpret ldc.i8/ldc.r4 here.
				var constant = definition.ConstantValue;
				if (constant is null && definition.SourceInstruction is { } source &&
					M68kMachineConstant.TryFromCil(source, boolean: false, out var decoded))
				{
					constant = decoded;
				}
				return constant?.Kind is M68kMachineConstantKind.Int32 or M68kMachineConstantKind.Boolean;
			}
			if (definition is not { Operation: M68kMachineOperation.Copy, Uses: [var copied] }) return false;
			value = copied;
		}
		return false;
	}

	private (int Offset, int Size)? AllocatedEntryFieldStore(
		CilMethod method, M68kAllocatedFunction allocated, M68kMachineInstruction instruction)
	{
		if (instruction.SourceInstruction?.OpCode != System.Reflection.Emit.OpCodes.Stfld ||
			allocated.Function.Values[instruction.Uses[1]] is not
				{ Kind: CilStackValueKind.Int32, IsGcReference: false }) return null;
		var field = ResolveAllocatedField(method, instruction);
		if (field.IsStatic || field.ExternalOffset is not null ||
			instruction.MemorySize == 0 && _module.TryGetReferenceFreeStructLayout(
				field.Type, field.ModuleName, out var layout) && layout.UsesAggregateTransport)
			return null;
		var offset = _module.IsTransparentScalarField(field) ? 0 : FieldDisplacement(field);
		return (checked(offset + instruction.MemoryOffset),
			(int)InstanceFieldAccessWidth(field, instruction.MemorySize));
	}

	private int AllocatedEntryLocalWriteSize(
		CilMethod method,
		M68kAllocatedFunction allocated,
		M68kMachineInstruction instruction)
	{
		if (instruction.Operation == M68kMachineOperation.LocalStore &&
			instruction.ArgumentIndex is { } local && instruction.Uses is [var value])
		{
			var stored = allocated.Function.Values[value];
			if (local < method.Locals.Length)
			{
				if (stored.Kind == CilStackValueKind.AggregateAddress &&
					_module.TryGetReferenceFreeStructLayout(
						method.Locals[local], method.ModuleName, out var layout) &&
					layout.UsesAggregateTransport)
				{
					return instruction.MemoryOffset == 0 ? layout.Size : 0;
				}
				return (int)AllocatedFrameStorageWidth(method.Locals[local], stored.Width);
			}
			return (int)stored.Width;
		}
		if (instruction.Operation == M68kMachineOperation.AggregateFieldLoad)
		{
			var field = ResolveAllocatedField(method, instruction);
			return instruction.MemoryOffset == 0 && _module.TryGetReferenceFreeStructLayout(
				field.Type, field.ModuleName, out var layout) ? layout.Size : 0;
		}
		if (instruction.Operation is M68kMachineOperation.AggregateIndirectInitialize or
			M68kMachineOperation.AggregateIndirectLoad or M68kMachineOperation.AggregateIndirectCopy or
			M68kMachineOperation.AggregateIndirectStore or M68kMachineOperation.AggregateArrayLoad &&
			instruction.MemoryOffset == 0 && instruction.SourceInstruction is { } source)
		{
			var type = TryGetLoadLocalIndex(source, out var snapshotLocal) ? method.Locals[snapshotLocal] :
				TryGetArgumentIndex(source, out var snapshotArgument) ? TypeForArgument(method, snapshotArgument) :
				source.Operand is int token ? _module.ResolveTypeToken(token, method, instruction.IlOffset) : null;
			if (type is null) return 0;
			var found = instruction.Operation == M68kMachineOperation.AggregateIndirectInitialize
				? _module.TryGetIndirectInitializeLayout(type, method.ModuleName, out var layout)
				: _module.TryGetReferenceFreeStructLayout(type, method.ModuleName, out layout);
			return found ? layout.Size : 0;
		}
		return 0;
	}
}
