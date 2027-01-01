/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	private readonly HashSet<CilMethodIdentity> _reversedDataArguments = new();
	private readonly HashSet<CilMethodIdentity> _secondArgumentResults = new();
	private readonly Dictionary<CilMethodIdentity, ImmutableArray<M68kRegister>> _privateRegisterArguments = new();
	private readonly HashSet<CilMethodIdentity> _privateSelectorCandidates = new();

	// Plan once, before folding aliases or lowering either side of a call.
	// Only closed, direct ROM calls can change convention. Keep the first
	// byrefs in preserved address registers so a chain of calls can pass the
	// same context without repeatedly moving it into a scratch register.
	// The allocator then sees each fixed input at the call site and in the
	// callee. It saves any preserved register the function actually modifies.
	private void PlanPrivateRegisterArguments(IReadOnlyList<CilMethod> methods,
		IReadOnlySet<CilMethodIdentity> protectedMethods, IReadOnlySet<CilMethodIdentity> addressTaken)
	{
		if (!SupportsGeneratedCodeSizeProfile || (_request.OutputFormat != M68kOutputFormat.KickstartRom &&
			_request is not { OutputFormat: M68kOutputFormat.Hunk, RuntimeProfile: M68kRuntimeProfile.Freestanding }) ||
			_request.CodeSizeOptimizations is not { OptimizeRomRegisterTransfers: true, SizeFirstCosts: true })
			return;

		foreach (var method in methods)
		{
			if (_request.OutputFormat == M68kOutputFormat.KickstartRom &&
				!method.Signature.Header.IsInstance && method.ExternalCall == null &&
				method.InternalRegisterAbi == null && method.ImportAbi == null &&
				!method.PreserveScratchRegisters && CanSpecializePrivateMethod(method, protectedMethods, addressTaken))
				_privateSelectorCandidates.Add(method.Identity);
			if (!method.Signature.Header.IsInstance && method.Signature.ReturnType.Kind == CilTypeKind.ValueType &&
				CanSpecializePrivateMethod(method, protectedMethods, addressTaken) &&
				method.ExternalCall == null && method.InternalRegisterAbi == null && method.ImportAbi == null)
				_privateAggregateReturns.Add(method.Identity);
			bool instance = method.Signature.Header.IsInstance;
			if (!instance && method.Signature.ReturnType is { Size: <= 4, IsVoid: false } &&
				method.Signature.ParameterTypes.Any(t => t.Kind == CilTypeKind.ManagedPointer) &&
				CanSpecializePrivateMethod(method, protectedMethods, addressTaken) &&
				method.ExternalCall == null && method.InternalRegisterAbi == null && method.ImportAbi == null &&
				!method.PreserveScratchRegisters)
				_privateOutCandidates.Add(method.Identity);
			if (method.ParameterCount is < 1 or > 10 ||
				instance && (method.Name == ".ctor" || !_module.IsValueTypeMethod(method)) ||
				method.ParameterCount < 5 && (instance ?
					_request.OutputFormat != M68kOutputFormat.KickstartRom && !IsTransparentScalarDeclaringType(method) :
					method.Signature.ParameterTypes[0].Kind != CilTypeKind.ManagedPointer) ||
				!CanSpecializePrivateMethod(method, protectedMethods, addressTaken, allowFinalReceiver: instance) ||
				method.ExternalCall != null || method.InternalRegisterAbi != null || method.ImportAbi != null ||
				method.PreserveScratchRegisters ||
				method.Signature.ParameterTypes.Any(t => t.Kind == CilTypeKind.GenericParameter || t.Size > 4 ||
					_module.TryGetReferenceFreeStructLayout(t, method.ModuleName, out var layout) &&
					layout.UsesAggregateTransport))
				continue;

			var abi = GetInternalCallAbi(method);
			if (abi.ReturnBufferStackOffset != null || abi.StackBytes != Math.Max(0, method.ParameterCount - 4) * 4 ||
				abi.Arguments.Any(a => a.SlotLongs != 1) || abi.Arguments.Take(4).Any(a => a.Register == null))
				continue;

			int data = 0, address = 0;
			// A value-type receiver is commonly forwarded, but additional address
			// arguments on short instance calls are often temporary buffers.
			// Leave A3-A5 free for the caller's long-lived state.
			ReadOnlySpan<M68kRegister> addresses = instance && _request.OutputFormat == M68kOutputFormat.KickstartRom
				? [M68kRegister.A2, M68kRegister.A0, M68kRegister.A1, M68kRegister.A3, M68kRegister.A4, M68kRegister.A5]
				: [M68kRegister.A2, M68kRegister.A3, M68kRegister.A4, M68kRegister.A5, M68kRegister.A0, M68kRegister.A1];
			var plan = ImmutableArray.CreateBuilder<M68kRegister>(method.ParameterCount);
			for (int i = 0; i < method.ParameterCount; i++)
			{
				// Instance calls carry a byref receiver before the declared inputs.
				bool pointer = instance && i == 0 ||
					IsInternalAddressArgument(method.Signature.ParameterTypes[instance ? i - 1 : i]);
				if ((pointer || data >= 6) && address < addresses.Length)
					plan.Add(addresses[address++]);
				else
					plan.Add((M68kRegister)((int)M68kRegister.D0 + data++));
			}
			_privateRegisterArguments.Add(method.Identity, plan.MoveToImmutable());
		}

		// Two rounds let a forwarder use preferences learned from both
		// its callers and its callees. Freeze the result before folding.
		for (int round = 0; round < 2; round++) AlignForwardedParameters(methods);

		// A wide parameter occupies a consecutive pair. Do not feed
		// these plans through scalar-only swap voting, which would let
		// another argument take the implicit low register.
		foreach (var method in methods)
		{
			var parameters = method.Signature.ParameterTypes;
			int pairs = parameters.Count(Is64BitScalar);
			bool instance = method.Signature.Header.IsInstance;
			if (pairs is 0 or > 2 || method.ParameterCount + pairs > 10 ||
				instance && (method.Name == ".ctor" || !_module.IsValueTypeMethod(method)) ||
				!CanSpecializePrivateMethod(method, protectedMethods, addressTaken, allowFinalReceiver: instance) ||
				method.ExternalCall != null || method.InternalRegisterAbi != null || method.ImportAbi != null ||
				method.PreserveScratchRegisters ||
				parameters.Any(t => t.Kind == CilTypeKind.GenericParameter || t.Size > 4 &&
					(!Is64BitScalar(t) || t.Kind is not (CilTypeKind.UnsignedInteger or CilTypeKind.SignedInteger)) ||
					_module.TryGetReferenceFreeStructLayout(t, method.ModuleName, out var layout) &&
					layout.UsesAggregateTransport)) continue;
			var abi = GetInternalCallAbi(method);
			if (abi.ReturnBufferStackOffset != null || abi.StackBytes == 0 ||
				abi.Arguments.Any(a => a.SlotLongs != 1 && (a.SlotLongs != 2 || instance && a.Index == 0 ||
					!Is64BitScalar(parameters[instance ? a.Index - 1 : a.Index])))) continue;
			int pair = 0, data = pairs * 2, address = 0;
			ReadOnlySpan<M68kRegister> addresses = [M68kRegister.A2, M68kRegister.A3, M68kRegister.A4,
				M68kRegister.A5, M68kRegister.A0, M68kRegister.A1];
			var plan = ImmutableArray.CreateBuilder<M68kRegister>(method.ParameterCount);
			for (int i = 0; i < method.ParameterCount; i++)
			{
				if (abi.Arguments[i].SlotLongs == 2)
				{
					plan.Add(M68kRegister.D0 + pair);
					pair += 2;
					continue;
				}
				bool pointer = instance && i == 0 || IsInternalAddressArgument(parameters[instance ? i - 1 : i]);
				plan.Add((pointer || data >= 6) && address < addresses.Length
					? addresses[address++] : M68kRegister.D0 + data++);
			}
			_privateRegisterArguments.Add(method.Identity, plan.MoveToImmutable());
		}
	}

	// Estimate moves at direct calls only. These are preferences for the
	// existing register-only plans. No instruction or liveness proof uses
	// the estimates. The allocator still sees every fixed register.
	private void AlignForwardedParameters(IReadOnlyList<CilMethod> methods)
	{
		var votes = new Dictionary<CilMethodIdentity, int[,]>();
		foreach (var caller in methods)
		{
			if (!_privateRegisterArguments.TryGetValue(caller.Identity, out var source)) continue;
			if (!votes.TryGetValue(caller.Identity, out var upstream))
				votes[caller.Identity] = upstream = new int[source.Length, 16];
			var last = new int[source.Length];
			var body = caller.Instructions;
			for (int n = 0; n < body.Count; n++)
				if (TryGetArgumentIndex(body[n], out var arg) && arg < source.Length) last[arg] = n;
			for (int n = 0; n < body.Count; n++)
			{
				var op = body[n];
				if (op.OpCode != OpCodes.Call || op.Operand is not int token ||
					_module.ResolveMethodToken(token, caller, op.Offset).Definition is not { } target ||
					caller.Identity == target.Identity ||
					!_privateRegisterArguments.TryGetValue(target.Identity, out var dest)) continue;
				if (!votes.TryGetValue(target.Identity, out var score))
					votes[target.Identity] = score = new int[dest.Length, 16];
				int pos = n - 1;
				for (int j = dest.Length - 1; j >= 0; j--)
				{
					// Prefer forwarding one input intact over changing the
					// caller's own convention or avoiding one live argument.
					int forwarded = -1;
					if (pos >= 0 && TryGetArgumentIndex(body[pos], out var arg) && arg < source.Length)
					{
						forwarded = arg;
						score[j, (int)source[arg]] += 6;
						upstream[arg, (int)dest[j]] += 3;
					}
					for (int k = 0; k < last.Length; k++)
						if (k != forwarded && last[k] > n && source[k] is
							>= M68kRegister.A2 and <= M68kRegister.A5 or
							>= M68kRegister.D2 and <= M68kRegister.D5)
							score[j, (int)source[k]] -= 2;
					pos = BeforeArgument(body, pos);
				}
			}
		}
		foreach (var (id, score) in votes)
		{
			var plan = _privateRegisterArguments[id].ToArray();
			for (int j = 0; j < plan.Length; j++) score[j, (int)plan[j]]++;
			// Swap only within D0-D5 or A0-A5. Charge for the displaced
			// parameter too and let the existing order win ties.
			for (int i = 0; i < plan.Length; i++)
			{
				var current = plan[i];
				int gain = 0;
				var best = current;
				int start = current < M68kRegister.A0 ? 0 : (int)M68kRegister.A0;
				for (int r = start; r < start + 6; r++)
				{
					int benefit = score[i, r] - score[i, (int)current];
					int other = Array.IndexOf(plan, (M68kRegister)r);
					if (other >= 0) benefit += score[other, (int)current] - score[other, r];
					if (benefit > gain) { gain = benefit; best = (M68kRegister)r; }
				}
				if (gain == 0) continue;
				int swap = Array.IndexOf(plan, best);
				if (swap >= 0) plan[swap] = current;
				plan[i] = best;
			}
			_privateRegisterArguments[id] = [.. plan];
		}
	}

	// Walk a single stack expression backwards. Give up on branches,
	// variable arity or duplicated values instead of scoring earlier inputs.
	private static int BeforeArgument(IReadOnlyList<CilInstruction> body, int pos)
	{
		int needed = 1;
		while (pos >= 0 && needed != 0)
		{
			var code = body[pos--].OpCode;
			if (code.FlowControl != FlowControl.Next || code.StackBehaviourPush is
				StackBehaviour.Push0 or StackBehaviour.Push1_push1 or StackBehaviour.Varpush)
				return -1;
			switch (code.StackBehaviourPop)
			{
				case StackBehaviour.Pop0: needed--; break;
				case StackBehaviour.Pop1:
				case StackBehaviour.Popi:
				case StackBehaviour.Popref: break;
				case StackBehaviour.Pop1_pop1:
				case StackBehaviour.Popi_popi: needed++; break;
				default: return -1;
			}
		}
		return pos;
	}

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
