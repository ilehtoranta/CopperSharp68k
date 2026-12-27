/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineModuleOptimizer
{
	// The loads stay at their original call sites. Do not extend
	// their lifetimes across nested or call-heavy loop bodies, large
	// homes or frames containing managed references.
	private static bool CanEmbedFixedRead(M68kMachineFunction caller, M68kMachineBlock site,
		CompilationModule module, IReadOnlySet<CilMethodIdentity> fixedReads)
	{
		if (caller.LocalHomes.Count > 2 || caller.LocalHomes.Values.Any(h => h.HasGcReferences || h.Size > 16) ||
			caller.LocalHomes.Values.Sum(h => h.Size) > 16)
			return false;
		int loops = caller.Blocks.Count(b => b.LoopDepth != 0);
		if (loops <= 2) return site.LoopDepth == 0;
		// In a conditional loop with a second induction variable,
		// inlining can displace the decrement into an address register
		// and add a transfer on every trip.
		if (loops > 5 || caller.LocalHomes.Count != 0) return false;
		// A repeated read used by the condition must stay in the
		// condition. In a diamond both arms can advance local values.
		bool diamond = loops == 5 && caller.Blocks.Count == 7;
		bool threshold = loops == 4 && caller.Blocks.Exists(b => b.LoopDepth == 1 &&
			b.Instructions.LastOrDefault()?.Operation == M68kMachineOperation.ConditionalBranch &&
			b.Instructions.Exists(op => op.Operation == M68kMachineOperation.Call));
		// If both the range check and a failing update leave
		// the loop, there is no longer an inactive latch path.
		bool twoExits = caller.Blocks.Count(b => b.LoopDepth == 1 &&
			b.Successors.Any(id => caller.Blocks.Exists(t => t.Id == id && t.LoopDepth == 0))) == 2;
		bool local = twoExits || threshold || diamond;
		if (site.LoopDepth != 0 && !local) return false;
		return caller.Blocks.All(b => b.LoopDepth == 0 ||
				b.LoopDepth == 1 && b.Instructions.All(op =>
					op.Operation is M68kMachineOperation.Add or M68kMachineOperation.Copy or
						M68kMachineOperation.Constant or
						M68kMachineOperation.Branch or M68kMachineOperation.ConditionalBranch ||
						local && (op.Operation is M68kMachineOperation.Subtract or M68kMachineOperation.Xor ||
							op.Operation == M68kMachineOperation.Call &&
							(IsFixedAddressRead(op, module) ||
								op.LogicalCall is { ResolvedTargets: [var callee] } && fixedReads.Contains(callee)))));
	}

	private static bool IsFixedRead(M68kMachineFunction function, CompilationModule module, out bool near)
	{
		near = false;
		if (function.SourceMethod is not { } method || method.Signature.Header.IsInstance ||
			method.Signature.ParameterTypes.IsDefault || method.Signature.ParameterTypes.Length != 0 ||
			method.PreserveScratchRegisters ||
			(method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
			function.Blocks is not [var block] || block.Phis.Count != 0 ||
			block.Instructions.Count is < 3 or > 6) return false;
		var code = block.Instructions;
		var read = code[^2];
		if (code[^1].Operation != M68kMachineOperation.Return || read.Definitions is not [var result] ||
			code[^1].Uses is not [var output] || output != result ||
			read.Uses is not [var address] ||
			!IsFixedAddressRead(read, module) && !IsNativeLongRead(read)) return false;
		for (int n = code.Count - 3; n >= 0; n--)
		{
			var value = code[n];
			if (value.Definitions is not [var dest] || dest != address) return false;
			if (n == 0)
			{
				if (value.Operation != M68kMachineOperation.Constant ||
					value.ConstantValue is not { Kind: M68kMachineConstantKind.Int32 } k) return false;
				int effective = unchecked((int)k.Bits + read.Immediate.GetValueOrDefault());
				near = effective is >= short.MinValue and <= short.MaxValue;
				return true;
			}
			if (value.Operation != M68kMachineOperation.Copy || value.Uses is not [var input]) return false;
			address = input;
		}
		return false;
	}

	// The CIL builder may leave the width implicit on LDIND. Keep
	// the original read, including its exception behavior. A volatile
	// access or any nonzero offset needs a separate proof.
	internal static bool IsNativeLongRead(M68kMachineInstruction op) =>
		op.Operation == M68kMachineOperation.Load && op.LogicalCall is null &&
		op.MemoryEffect == M68kMachineMemoryEffect.Read && !op.IsSafepoint && !op.RequiresLiveCallerFrame &&
		op.MemorySize is 0 or 4 && op.MemoryOffset == 0 && op.Immediate == null &&
		op.SourceInstruction is { IsVolatile: false, OpCode: var code } &&
		(code == OpCodes.Ldind_U4 || code == OpCodes.Ldind_I4);

	internal static bool IsFixedAddressRead(M68kMachineInstruction read, CompilationModule module) =>
		read.Immediate != null &&
		read.LogicalCall is { DispatchKind: M68kMachineCallDispatchKind.Import,
			ResolvedTargets.Length: 0, RequiresNullCheck: false } &&
		IsGuestMemoryIntrinsic(read, module, fixedRead: true);

	// A four-byte load, its return and two short transfers occupy
	// at least as much space as two direct reads. Three fit too for
	// a reduction where the last call cannot become a tail transfer.
	// Every reference must be a direct call in the same basic block.
	private static void KeepLocalReadGroups(IEnumerable<M68kMachineFunction> functions,
		IReadOnlyDictionary<CilMethodIdentity, int> references, HashSet<CilMethodIdentity> shortReads)
	{
		var accepted = new HashSet<CilMethodIdentity>();
		foreach (var caller in functions)
		{
			if (caller.Blocks is not [var block] || block.Instructions.Count > 24) continue;
			var groups = block.Instructions.Where(op =>
				op.Operation == M68kMachineOperation.Call && op.SourceInstruction?.OpCode == OpCodes.Call &&
				!op.RequiresLiveCallerFrame && !op.HasExplicitPlatformBase && op.StackVarargsRegister == null &&
				op.LogicalCall is { DispatchKind: M68kMachineCallDispatchKind.Direct,
					ResolvedTargets: [var id], RequiresNullCheck: false, ArgumentValueIds.Length: 0 } &&
				shortReads.Contains(id)).GroupBy(op => op.LogicalCall!.ResolvedTargets[0]);
			foreach (var sites in groups)
			{
				int count = references[sites.Key];
				if (sites.Count() != count) continue;
				if (count == 3 && (sites.Any(op => op.Definitions.Length != 1) ||
					block.Instructions.Count(IsCombine) != 2 ||
					block.Instructions.FindLastIndex(IsCombine) < block.Instructions.IndexOf(sites.Last())))
					continue;
				accepted.Add(sites.Key);
			}
		}
		shortReads.IntersectWith(accepted);

		static bool IsCombine(M68kMachineInstruction op) =>
			op.Operation is M68kMachineOperation.Add or M68kMachineOperation.Subtract or
				M68kMachineOperation.And or M68kMachineOperation.Or or M68kMachineOperation.Xor;
	}
}
