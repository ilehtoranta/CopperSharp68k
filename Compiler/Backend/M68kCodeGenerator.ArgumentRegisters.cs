/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly HashSet<CilMethodIdentity> _reversedDataArguments = new();
	private readonly HashSet<CilMethodIdentity> _secondArgumentResults = new();

	// Change the private convention only on unanimous evidence. Restrict
	// targets to leaves so changing one cannot invalidate a caller proof.
	private void ReassignPrivateArguments(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_request.RuntimeProfile != M68kRuntimeProfile.Freestanding ||
			_request.ExceptionMode != M68kExceptionMode.Yolo || _usesExceptionRuntime ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return;

		var candidates = new Dictionary<CilMethodIdentity, List<(M68kMachineFunction Body, int First, int Second)>>();
		foreach (var method in methods)
		{
			if ((method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
				method.Signature.Header.IsInstance || method.IsVirtual || method.IsImport ||
				method.InternalRegisterAbi != null || method.ExternalCall != null || roots.Contains(method.Identity) ||
				method.Signature.ParameterTypes.Length != 2 || method.Signature.ParameterTypes.Any(p =>
					p.Size != 4 || p.Kind is not (CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger)) ||
				method.Signature.ReturnType is not { Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger } ||
				!functions.TryGetValue(method.Identity, out var body) || !EligibleUnusedArgumentFunction(body) ||
				body.ArgumentHomes.Count != 0 || body.ManagedByrefTypes.Count != 0 ||
				(body.Blocks.Count != 1 && !_tailLoopMethods.Contains(method.Identity)) ||
				body.Blocks.Any(b => b.Instructions.Any(i => i.LogicalCall != null)) ||
				GetInternalCallAbi(method).RegisterOnlyLocations is not [M68kRegister.D0, M68kRegister.D1] ||
				IsAlwaysInlinedMethod(method) || IsNativeShadowMathLeaf(method) ||
				TryGetInlineCandidate(method, [M68kRegister.D0, M68kRegister.D1], out _)) continue;
			var args = body.Blocks[0].Instructions.Where(i => i.Operation == M68kMachineOperation.Argument)
				.OrderBy(i => i.ArgumentIndex).ToArray();
			if (args is [{ ArgumentIndex: 0, Definitions: [var a] }, { ArgumentIndex: 1, Definitions: [var b] }] &&
				StandardPair(body, a, b) && (body.Blocks.Count == 1 || ReturnsSecondAccumulator(body, b)))
				candidates.Add(method.Identity, [(body, a, b)]);
		}
		if (candidates.Count == 0) return;
		foreach (var alias in _foldedMethodAliases.Values) candidates.Remove(alias.Identity);
		foreach (var caller in functions.Values)
		foreach (var block in caller.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op.Operation == M68kMachineOperation.FunctionAddress)
			{
				if (op.Origin is not { SourceInstruction.Operand: int token } origin) return;
				var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
				if (target == null) return;
				candidates.Remove(target.Identity);
			}
			if (op.LogicalCall is not { } call) continue;
			if (call.ResolvedTargets is not [var id] || call.RequiresNullCheck ||
				call.DispatchKind != M68kMachineCallDispatchKind.Direct || op.Operation != M68kMachineOperation.Call ||
				op.SourceInstruction?.OpCode != OpCodes.Call || op.HasExplicitPlatformBase || op.StackVarargsRegister != null)
			{
				foreach (var target in call.ResolvedTargets) candidates.Remove(target);
				continue;
			}
			if (!candidates.TryGetValue(id, out var sites)) continue;
			if (op.Uses is [var a, var b] && StandardPair(caller, a, b) &&
				block.Id == caller.EntryBlockId && EligibleUnusedArgumentFunction(caller) &&
				(_tailLoopMethods.Contains(id) || _secondArgumentResults.Contains(id)
					? LoadsIndependentPair(caller, op, a, b) :
					ForwardsReversedPair(block, caller, op, a, b))) sites.Add((caller, a, b));
			else candidates.Remove(id);
		}
		foreach (var (id, sites) in candidates)
		{
			if (sites.Count < 2) continue;
			_reversedDataArguments.Add(id);
			foreach (var (body, first, second) in sites)
			{
				body.Values[first] = body.Values[first] with
				{
					PrecoloredRegister = M68kRegister.D1, AllowedRegisters = M68kRegisterSet.From(M68kRegister.D1)
				};
				body.Values[second] = body.Values[second] with
				{
					PrecoloredRegister = M68kRegister.D0, AllowedRegisters = M68kRegisterSet.From(M68kRegister.D0)
				};
			}
		}

		static bool StandardPair(M68kMachineFunction body, int a, int b) =>
			body.Values[a].PrecoloredRegister == M68kRegister.D0 && body.Values[b].PrecoloredRegister == M68kRegister.D1;
	}

	// A tail loop that returns the second argument's running value
	// can keep that phi in D0 from the first to the last iteration.
	// Restrict this to two independent inputs with no live-through
	// values at any caller, so choosing D1 first costs no swap.
	private static bool ReturnsSecondAccumulator(M68kMachineFunction body, int second)
	{
		if (body.Blocks is not [var pre, var head, var latch, var exit] ||
			pre.StartIlOffset != -1 || head.Phis.Count != 2 || latch.Phis.Count != 0 ||
			head.Successors.Count != 2 || !latch.Successors.SequenceEqual([head.Id]) ||
			exit.Instructions is not [{ Operation: M68kMachineOperation.Return, Uses: [var value] }] ||
			head.Phis.Find(p => p.Definition == value) is not { } phi ||
			!phi.Inputs.TryGetValue(pre.Id, out int seed) || !phi.Inputs.TryGetValue(latch.Id, out int next))
			return false;
		return pre.Instructions.Any(i => i.Operation == M68kMachineOperation.Copy &&
				i.Uses is [var input] && input == second && i.Definitions is [var output] && output == seed) &&
			latch.Instructions.Any(i => i.Operation == M68kMachineOperation.Add &&
				i.Definitions is [var sum] && sum == next && i.Uses is [var left, var right] &&
				head.Phis.Any(p => p.Definition != value &&
					(left == value && right == p.Definition || right == value && left == p.Definition)));
	}

	private bool LoadsIndependentPair(M68kMachineFunction caller, M68kMachineInstruction call, int first, int second)
	{
		if (caller.Blocks is not [var block] || caller.LocalHomes.Count != 0 ||
			caller.ArgumentHomes.Count != 0 || !caller.ReservedRegisters.IsEmpty ||
			block.Instructions.Count is < 7 or > 13 ||
			block.Instructions[^1].Operation != M68kMachineOperation.Return ||
			!(block.Instructions[^2] == call || block.Instructions[^3] == call &&
			  block.Instructions[^2].Operation == M68kMachineOperation.Copy)) return false;
		var constants = new HashSet<int>();
		var reads = new Dictionary<int, int>();
		int count = 0;
		foreach (var op in block.Instructions)
		{
			if (op == call) break;
			if (op.Definitions is not [var dest]) return false;
			if (op.Operation == M68kMachineOperation.Constant) constants.Add(dest);
			else if (op.Operation == M68kMachineOperation.Copy && op.Uses is [var source])
			{
				if (constants.Contains(source)) constants.Add(dest);
				else if (reads.TryGetValue(source, out int order)) reads.Add(dest, order);
				else return false;
			}
			else if (op.Uses is [var address] && constants.Contains(address) &&
				M68kMachineModuleOptimizer.IsFixedAddressRead(op, _module)) reads.Add(dest, ++count);
			else return false;
		}
		return count == 2 && reads.GetValueOrDefault(first) == 1 && reads.GetValueOrDefault(second) == 2;
	}

	private static bool ForwardsReversedPair(M68kMachineBlock block, M68kMachineFunction caller,
		M68kMachineInstruction call, int first, int second)
	{
		var sources = new Dictionary<int, M68kRegister>();
		foreach (var op in block.Instructions)
		{
			if (ReferenceEquals(op, call)) break;
			if (op.Definitions is not [var output]) return false;
			if (op.Operation == M68kMachineOperation.Argument && caller.Values[output].PrecoloredRegister is { } register)
				sources[output] = register;
			else if (op.Operation == M68kMachineOperation.Copy && op.Uses is [var input] &&
				sources.TryGetValue(input, out var source)) sources[output] = source;
			else return false;
		}
		return sources.TryGetValue(first, out var x) && x == M68kRegister.D1 &&
			sources.TryGetValue(second, out var y) && y == M68kRegister.D0;
	}
}
