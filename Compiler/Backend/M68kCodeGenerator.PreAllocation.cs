/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Form a single-use byref directly on the argument stack. An
	// intermediate LEA would compete with the incoming address registers
	// that still need to reach the callee. Keep the home, its address
	// exposure and the call's logical arguments intact.
	private static M68kMachineFunction? SelectFrameAddressPushes(M68kMachineFunction function)
	{
		if (function.HasDynamicStackAllocation || function.HasExceptionHandlers ||
			function.LocalHomes.Count + function.ArgumentHomes.Count == 0) return null;
		Dictionary<int, int>? counts = null;
		M68kMachineFunction? original = null;
		foreach (var block in function.Blocks)
		{
			var ops = block.Instructions;
			for (int j = 1; j < ops.Count; j++)
			{
				int source = j - 1;
				while (source > 0 && ops[source].PushedFrameAddress != null) source--;
				if (ops[j] is not { Operation: M68kMachineOperation.OutgoingArgumentPush, ArgumentIndex: 4,
						Uses: [var value], CopiesAggregateArgument: false, TransportsManagedByrefOwner: false } push ||
					ops[source] is not { Operation: M68kMachineOperation.LocalAddress or M68kMachineOperation.ArgumentAddress,
						ArgumentIndex: int index, Definitions: [var id], Uses.Length: 0, MemoryOffset: 0,
						MayThrow: false, IsSafepoint: false, MemoryEffect: M68kMachineMemoryEffect.None,
						ProducesConditionCodes: false, ConsumesConditionCodes: false, Clobbers.IsEmpty: true } address ||
					id != value || address.SourceInstruction?.IsVolatile == true ||
					function.Values[id] is not { Width: M68kMachineValueWidth.Long, IsGcReference: false } ||
					(counts ??= M68kConditionFlowOptimizer.BuildUseCounts(function)).GetValueOrDefault(id) != 1)
					continue;
				bool argument = address.Operation == M68kMachineOperation.ArgumentAddress;
				if (!(argument ? function.ArgumentHomes : function.LocalHomes).TryGetValue(index, out var home) ||
					home.HasGcReferences) continue;
				original ??= function.CopyForAllocation();
				ops[j] = push with { Uses = [], PushedFrameAddress = (argument, index) };
				ops.RemoveAt(source);
				j--;
			}
		}
		return original;
	}

	// PEA uses the stack depth at the push, which can differ from
	// the depth at the original LEA. Check the actual allocated homes,
	// including preceding pushes and reserved return buffers.
	private static bool FramePushDisplacementsFit(M68kAllocatedFunction allocated)
	{
		foreach (var block in allocated.Function.Blocks)
		{
			long depth = 0;
			foreach (var op in block.Instructions)
			{
				if (op.PushedFrameAddress is { } home)
				{
					var offsets = home.IsArgument ? allocated.Frame.ArgumentHomeOffsets : allocated.Frame.LocalOffsets;
					if (depth + offsets[home.Index] is < 0 or > short.MaxValue) return false;
				}
				depth += op.Operation switch
				{
					M68kMachineOperation.OutgoingArgumentPush or
						M68kMachineOperation.OutgoingArgumentReserve => op.ArgumentIndex!.Value,
					M68kMachineOperation.IncomingArgumentPush => 4,
					M68kMachineOperation.OutgoingArgumentCleanup => -op.ArgumentIndex!.Value,
					_ => 0
				};
			}
		}
		return true;
	}

	// Keep the logical base call through module analysis. Constructors
	// are allocation targets, so exposing an empty body to the inliner
	// can remove the allocation itself. Only the receiver copy and the
	// no-op call are redundant when preparing the ABI for allocation.
	private void RemoveEmptyBaseCalls(CilMethod method, M68kMachineFunction machineFunction)
	{
		bool removed = false;
		foreach (var block in machineFunction.Blocks)
		{
			for (int i = block.Instructions.Count - 1; i >= 0; i--)
			{
				var op = block.Instructions[i];
				if (op is not { Operation: M68kMachineOperation.Call, Uses.Length: 1, Definitions.Length: 0,
						StackVarargsRegister: null, LogicalCall: { ArgumentValueIds.Length: 1,
							ResultValueIds.Length: 0, ResolvedTargets.Length: 0, RequiresNullCheck: false },
						SourceInstruction.OpCode: var call } || call != OpCodes.Call ||
					ResolveAllocatedMachineMethod(method, op) is not { ImportName: "intrinsic:object-ctor", Definition: null })
					continue;
				block.Instructions.RemoveAt(i);
				removed = true;
			}
		}
		if (removed) M68kMachineOptimizer.CleanAfterModuleRewrite(machineFunction);
	}

	private M68kAllocatedFunction AllocateMethod(
		CilMethod method, M68kMachineFunction machineFunction, InternalCallAbi internalAbi)
	{
		// Division, zero tests and local promotion can change register lifetimes.
		// Compare allocations before accepting any new spills or saves.
		bool mayChange = machineFunction.Blocks.Any(b => b.Instructions.Any(i =>
			i.Operation is M68kMachineOperation.Divide or M68kMachineOperation.Remainder &&
			i.Definitions is [var result] && machineFunction.Values[result].Kind == CilStackValueKind.Int32));
		var original = mayChange ? machineFunction.CopyForAllocation() : null;
		SelectZeroBranch(machineFunction, ref original);
		M68kMachineFunction? beforePromotion = null;
		SelectProtectedLocals(machineFunction, ref beforePromotion);
		M68kMachineFunction? beforeLengths = null;
		SelectRepeatedLengths(method, machineFunction, ref beforeLengths);
		var beforeWideArithmetic = M68kMachineOptimizer.SelectWideArithmetic(machineFunction, _request.Cpu);
		var beforeWordMasks = beforeWideArithmetic != null && _request.Cpu == M68kCpuTarget.M68000
			? M68kMachineOptimizer.RemoveWordProductMasks(machineFunction) : null;
		var beforeRelease = beforeWideArithmetic == null ? null : M68kMachineOptimizer.ReleaseWideProductScratch(machineFunction);
		var beforeFramePushes = SelectFrameAddressPushes(machineFunction);
		var (allocatedFunction, plans) = Allocate(machineFunction, true);
		if (beforeFramePushes != null && !FramePushDisplacementsFit(allocatedFunction))
			(allocatedFunction, plans) = Allocate(beforeFramePushes, true);
		else
			PreferLowerPressure(beforeFramePushes, true);
		PreferLowerPressure(beforeRelease, true);
		PreferLowerPressure(beforeWordMasks, true);
		// Compare promotion against the same zero-test and division
		// choices. A pre-selection fallback alone can hide a new save.
		PreferLowerPressure(beforeWideArithmetic, true);
		PreferLowerPressure(beforeLengths, true);
		PreferLowerPressure(beforePromotion, true);
		PreferLowerPressure(original, false);
		_integerArithmeticPlans = plans;
		return allocatedFunction;

		static bool NoPressure(M68kAllocatedFunction candidate) =>
			candidate.Frame.CalleeSavedRegisters.Count == 0 &&
			candidate.Statistics is { SpilledValues: 0, Reloads: 0, SpillFrameBytes: 0 };

		static bool AddsPressure(M68kAllocatedFunction candidate, M68kAllocatedFunction fallback) =>
			candidate.Frame.CalleeSavedRegisters.Count > fallback.Frame.CalleeSavedRegisters.Count ||
			candidate.Statistics.SpilledValues > fallback.Statistics.SpilledValues ||
			candidate.Statistics.Reloads > fallback.Statistics.Reloads ||
			candidate.Statistics.SpillFrameBytes > fallback.Statistics.SpillFrameBytes;

		void PreferLowerPressure(M68kMachineFunction? alternative, bool optimizeDivisions)
		{
			if (alternative == null || NoPressure(allocatedFunction)) return;
			var (fallback, fallbackPlans) = Allocate(alternative, optimizeDivisions);
			if (AddsPressure(allocatedFunction, fallback))
			{
				allocatedFunction = fallback;
				plans = fallbackPlans;
			}
		}

		static bool HasNarrowArithmeticCopy(M68kMachineFunction function)
		{
			foreach (var block in function.Blocks)
				for (int i = 0; i + 1 < block.Instructions.Count; i++)
					if (block.Instructions[i].Operation == M68kMachineOperation.Convert &&
						M68kInterferenceBuilder.NarrowCopy(function, block, i) is { ForBranch: false })
						return true;
			return false;
		}

		(M68kAllocatedFunction, IReadOnlyDictionary<int, M68kIntegerArithmeticPlan>) Allocate(
			M68kMachineFunction function, bool optimizeDivisions)
		{
			var arithmetic = M68kMachineArithmeticOptimizer.Run(function, _request.Cpu, _module,
				SupportsGeneratedCodeSizeProfile && _request.CodeSizeOptimizations!.NarrowOperations,
				SupportsGeneratedCodeSizeProfile && _request.CodeSizeOptimizations!.ShareArithmeticCores &&
				!function.HasExceptionHandlers &&
				!function.HasDynamicStackAllocation, optimizeDivisions);
			// Compare scratch masks on the same instruction selection.
			// A different division plan or local promotion can otherwise
			// hide extra spills, reloads or callee saves.
			var originalMask = optimizeDivisions
				? M68kMachineArithmeticOptimizer.ReleaseDivisionScratchUnderPressure(function, _request.Cpu, arithmetic)
				: null;
			var allocated = ColorSelected(function);
			if (originalMask != null && !NoPressure(allocated))
			{
				var fallback = ColorSelected(originalMask);
				if (AddsPressure(allocated, fallback) ||
					!AddsPressure(fallback, allocated) &&
					allocated.Statistics.BankTransfers > fallback.Statistics.BankTransfers)
					allocated = fallback;
			}
			return (allocated, arithmetic);
		}

		M68kAllocatedFunction ColorSelected(M68kMachineFunction function)
		{
			// A degree counts neighbours across the whole live range, even
			// when most of them are never live together. Reconsider long-lived
			// values only after a real spill, on the same selected operations.
			var retry = function.OptimizeCopyChains && function.Values.Count >= 48 &&
				!function.HasExceptionHandlers && !function.HasDynamicStackAllocation &&
				_request.OutputFormat == M68kOutputFormat.KickstartRom &&
				_request.CodeSizeOptimizations is { SizeFirstCosts: true, OptimizeRomRegisterTransfers: true }
				? function.CopyForAllocation() : null;
			var allocated = ColorSelectedCore(function);
			if (retry == null || allocated.Statistics.SpilledValues == 0) return allocated;
			retry.TemperSpillDegree = true;
			var next = ColorSelectedCore(retry);
			if (next.Frame.FrameBytes > allocated.Frame.FrameBytes ||
				next.Frame.CalleeSavedRegisters.Count > allocated.Frame.CalleeSavedRegisters.Count)
				return allocated;
			var a = TransferCost(allocated);
			var b = TransferCost(next);
			return b.Size < a.Size && b.Hot <= a.Hot ? next : allocated;
		}

		static (int Size, long Hot) TransferCost(M68kAllocatedFunction candidate)
		{
			var registers = candidate.Allocation.Registers;
			int size = 0;
			long hot = 0;
			foreach (var block in candidate.Function.Blocks)
			{
				int cost = 0;
				foreach (var op in block.Instructions)
				{
					if (op.Operation is M68kMachineOperation.SpillLoad or M68kMachineOperation.SpillStore)
					{
						int value = op.Uses.Length == 1 ? op.Uses[0] : op.Definitions[0];
						cost += registers[value].IsPair ? 4 : 2;
					}
					else if (op.Operation == M68kMachineOperation.Copy && op.Uses is [var input] &&
						op.Definitions is [var result] && registers[input] != registers[result])
						cost += registers[input].IsPair ? 2 : 1;
					else if (op.Operation == M68kMachineOperation.Constant) cost++;
				}
				foreach (var successor in block.Successors)
					if (candidate.ParallelCopies.EdgeCopies.TryGetValue((block.Id, successor), out var copies))
						cost += copies.Count;
				size += cost;
				hot += (long)cost << Math.Min(block.LoopDepth, 8);
			}
			return (size, hot);
		}

		M68kAllocatedFunction ColorSelectedCore(M68kMachineFunction function)
		{
			// Compare the two affinities on identical selected instructions.
			// Recolor only if there is an affected conversion and a cost to beat.
			var alternative = HasNarrowArithmeticCopy(function) ? function.CopyForAllocation() : null;
			var allocated = Color(function);
			if (alternative != null && !NoPressure(allocated))
			{
				alternative.PreferNarrowArithmeticCopies = true;
				var fallback = Color(alternative);
				if (AddsPressure(allocated, fallback)) allocated = fallback;
			}
			return allocated;
		}

		M68kAllocatedFunction Color(M68kMachineFunction function) =>
			M68kRegisterAllocatorPipeline.Run(
				function,
				!M68kCompiler.IsManagedRuntime(_request) ||
				(_managedPoolRuntime is { Initialize: var runtimeEntry } &&
				 method.ModuleName == runtimeEntry.ModuleName &&
				 method.DeclaringType == runtimeEntry.DeclaringType),
				_callerBorrowedByrefMethods.Contains(method.Identity),
				method.Signature.ReturnType.Kind == CilTypeKind.ManagedPointer &&
				!CilManagedByrefSummary.TryGetBorrowedParameterReturn(method, out _),
				argumentRegisters: internalAbi.Arguments
					.Select(static argument => argument.Register).ToArray(),
				cpu: _request.Cpu);
	}

	// An isolated comparison with zero can use TST.L without allocating
	// the literal. Keep loop guards and compound range checks available
	// to their specialized lowerings. On the 68000 changing the register
	// assignment of a multiply can exchange its variable-time operand.
	private void SelectZeroBranch(M68kMachineFunction function, ref M68kMachineFunction? original)
	{
		M68kMachineBlock? block = null;
		foreach (var candidate in function.Blocks)
		{
			if (candidate.LoopDepth != 0) return;
			if (candidate.Instructions.LastOrDefault()?.Operation != M68kMachineOperation.ConditionalBranch)
				continue;
			if (block != null) return;
			block = candidate;
		}
		if (block == null || block.Instructions[^1] is not
			{ Operation: M68kMachineOperation.ConditionalBranch, Uses: [var left, var right],
				BranchCondition: null, ConsumesConditionCodes: false, Immediate: null,
				SourceInstruction.OpCode: var branch } op || left == right ||
			branch.FlowControl != FlowControl.Cond_Branch || branch == OpCodes.Switch) return;

		int at = block.Instructions.FindLastIndex(i => i is { Operation: M68kMachineOperation.Constant,
			ConstantValue: { Kind: M68kMachineConstantKind.Int32, Bits: 0 }, Definitions: [var id] } &&
			(id == left || id == right));
		if (at < 0 || !M68kMachineOptimizer.IsPlainInteger(function, block.Instructions[at]) ||
			_request.Cpu == M68kCpuTarget.M68000 &&
			block.Instructions.Any(i => i.Operation == M68kMachineOperation.Multiply)) return;
		int zero = block.Instructions[at].Definitions[0];
		int value = zero == left ? right : left;
		if (function.Values[value] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
				IsGcReference: false, IsSpillTemporary: false } input || function.ManagedByrefTypes.ContainsKey(value) ||
			input.AllowedRegisters.Overlaps(M68kRegisterSet.Address)) return;
		if (function.Blocks.Any(b => b.Phis.Any(p => p.Inputs.Values.Contains(zero)) ||
			b.Instructions.Any(i => i.Id != op.Id && i.Uses.Contains(zero)))) return;

		var condition = AllocatedRelationalBranchCondition(branch);
		if (zero == left)
			condition = condition switch
			{
				M68kCondition.GreaterThan => M68kCondition.LessThan,
				M68kCondition.GreaterOrEqual => M68kCondition.LessOrEqual,
				M68kCondition.LessThan => M68kCondition.GreaterThan,
				M68kCondition.LessOrEqual => M68kCondition.GreaterOrEqual,
				M68kCondition.Higher => M68kCondition.CarrySet,
				M68kCondition.CarryClear => M68kCondition.LowerOrSame,
				M68kCondition.CarrySet => M68kCondition.Higher,
				M68kCondition.LowerOrSame => M68kCondition.CarryClear,
				_ => condition
			};
		original ??= function.CopyForAllocation();
		block.Instructions[^1] = op with
		{
			Uses = [value],
			BranchCondition = new(M68kMachineConditionSourceKind.Test, condition)
		};
		block.Instructions.RemoveAt(at);
		function.Values.Remove(zero);
	}

	// A string or array length cannot change on a path consisting
	// solely of scalar copies and a guard. Keep the first read (and
	// its null exception) and reuse its result on a private edge.
	private void SelectRepeatedLengths(CilMethod method, M68kMachineFunction function,
		ref M68kMachineFunction? original)
	{
		if (function.HasExceptionHandlers) return;
		var reads = function.Blocks.SelectMany(b => b.Instructions).Where(op =>
			op.Operation is M68kMachineOperation.ArrayLoad or M68kMachineOperation.Call &&
			op.Uses is [var input] && op.Definitions is [var result] &&
			!op.ProducesConditionCodes && !op.ConsumesConditionCodes &&
			function.Values[input] is { Kind: CilStackValueKind.Reference, Width: M68kMachineValueWidth.Long } &&
			function.Values[result] is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } &&
			op.SourceInstruction is { IsVolatile: false, ConstrainedTypeToken: null } source &&
			(source.OpCode == OpCodes.Ldlen || source.OpCode == OpCodes.Callvirt) &&
			IsLengthRead(method, op)).Select(op => op.Id).ToHashSet();
		if (reads.Count < 2) return;
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var copies = function.Blocks.SelectMany(b => b.Instructions)
			.Where(op => op.Operation == M68kMachineOperation.Copy && op.Uses is [var input] &&
				op.Definitions is [var dest] && function.Values[input].Kind == CilStackValueKind.Reference &&
				function.Values[dest].Kind == CilStackValueKind.Reference)
			.ToDictionary(op => op.Definitions[0], op => op.Uses[0]);

		int Receiver(M68kMachineInstruction op)
		{
			int id = op.Uses[0];
			while (copies.TryGetValue(id, out int source)) id = source;
			return id;
		}

		foreach (var block in function.Blocks)
		{
			for (int i = 0; i < block.Instructions.Count; i++)
			{
				var op = block.Instructions[i];
				if (!reads.Contains(op.Id)) continue;
				var cursor = block;
				int at = i;
				for (int remaining = 12; remaining > 0; remaining--)
				{
					if (at == 0)
					{
						if (cursor != block || block.Id == function.EntryBlockId ||
							block.Predecessors is not [var prior] || prior == block.Id) break;
						cursor = blocks[prior];
						at = cursor.Instructions.Count;
						if (at == 0) break;
					}
					var prev = cursor.Instructions[--at];
					if (reads.Contains(prev.Id) && prev.Operation == op.Operation && Receiver(prev) == Receiver(op))
					{
						original ??= function.CopyForAllocation();
						block.Instructions[i] = M68kMachineOptimizer.AsCopy(op, prev.Definitions[0]) with
						{
							LogicalCall = null,
							ExactMemoryAccesses = default
						};
						reads.Remove(op.Id);
						break;
					}
					if (prev.Operation is not (M68kMachineOperation.Copy or M68kMachineOperation.ConditionalBranch or
						M68kMachineOperation.Branch or M68kMachineOperation.Convert or M68kMachineOperation.Constant) ||
						prev.MayThrow || prev.IsSafepoint || prev.MemoryEffect != M68kMachineMemoryEffect.None ||
						!prev.Clobbers.IsEmpty) break;
				}
			}
		}
	}

	// A temporary confined to the protected side of a try needs no
	// unwind slot. Follow each load back to its only store along normal
	// predecessors. Keep homes observed by handlers, joins and aliases.
	private void SelectProtectedLocals(M68kMachineFunction function, ref M68kMachineFunction? original)
	{
		if (_exceptionFrameKind != M68kExceptionFrameKind.Discard ||
			function.ExceptionRegions is not [var region] || function.SourceMethod is not { } method ||
			function.HasDynamicStackAllocation || function.LocalHomes.Count == 0) return;
		var blocks = function.Blocks.ToDictionary(b => b.Id);
		var replacements = new List<(M68kMachineBlock Block, M68kMachineInstruction Op, int Source)>();
		var accesses = function.Blocks.SelectMany(b => b.Instructions
			.Where(i => i.Operation is M68kMachineOperation.LocalStore or M68kMachineOperation.LocalLoad or
				M68kMachineOperation.LocalAddress)
			.Select(i => (Block: b, Op: i))).GroupBy(x => x.Op.ArgumentIndex);
		foreach (var group in accesses)
		{
			if (!group.Any(x => x.Op.Operation == M68kMachineOperation.LocalLoad &&
				region.TryBlockIds.Contains(x.Block.Id))) continue;
			if (group.Key is not int slot || (uint)slot >= (uint)method.Locals.Length ||
				method.Locals[slot] is not { Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger } ||
				!function.LocalHomes.TryGetValue(slot, out var home) || home.Size != 4 || home.HasGcReferences ||
				method.Instructions.Any(i => TryGetLoadLocalAddressIndex(i, out int local) && local == slot) ||
				group.Any(x => !region.TryBlockIds.Contains(x.Block.Id) || x.Block.IsExceptionEntry ||
					x.Block.LoopDepth != 0 || x.Op.SourceInstruction is not { IsVolatile: false } ||
					x.Op.Operation == M68kMachineOperation.LocalAddress || x.Op.IsSafepoint || x.Op.MayThrow ||
					x.Op.ProducesConditionCodes || x.Op.ConsumesConditionCodes || !x.Op.Clobbers.IsEmpty)) return;
			var writes = group.Where(x => x.Op.Operation == M68kMachineOperation.LocalStore).ToArray();
			var reads = group.Where(x => x.Op.Operation == M68kMachineOperation.LocalLoad).ToArray();
			if (writes is not [var write] || reads.Length == 0 || write.Op.Uses is not [var value] ||
				!Plain(value, stored: true) || reads.Any(x => x.Op.Definitions is not [var id] || !Plain(id) ||
					!Reaches(write.Block, write.Op, x.Block, x.Op))) return;
			replacements.Add((write.Block, write.Op, value));
			foreach (var (b, op) in reads) replacements.Add((b, op, value));
		}

		// Avoid a partial promotion that retains the frame and adds moves
		// across a branch or call. Compare allocations before committing.
		foreach (var (block, op, source) in replacements)
		{
			original ??= function.CopyForAllocation();
			if (op.Operation == M68kMachineOperation.LocalStore)
			{
				block.Instructions.Remove(op);
				function.LocalHomes.Remove(op.ArgumentIndex!.Value);
			}
			else block.Instructions[block.Instructions.IndexOf(op)] = M68kMachineOptimizer.AsCopy(op, source);
		}

		// Copy widens a narrow source using its own signedness. The
		// destination must still be a full 32-bit local load.
		bool Plain(int id, bool stored = false) => function.Values[id] is
			{ IsGcReference: false, IsSpillTemporary: false, PrecoloredRegister: null } value &&
			(value is { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } ||
				stored && IsNarrowIntegerKind(value.Kind)) && !function.ManagedByrefTypes.ContainsKey(id);

		bool Reaches(M68kMachineBlock origin, M68kMachineInstruction write,
			M68kMachineBlock block, M68kMachineInstruction read)
		{
			int before = block.Instructions.IndexOf(read);
			for (int left = blocks.Count; left > 0; left--)
			{
				if (block == origin) return block.Instructions.IndexOf(write) < before;
				if (block.Predecessors is not [var id] || !region.TryBlockIds.Contains(id)) return false;
				block = blocks[id];
				if (block.IsExceptionEntry || block.LoopDepth != 0) return false;
				before = block.Instructions.Count;
			}
			return false;
		}
	}
}
