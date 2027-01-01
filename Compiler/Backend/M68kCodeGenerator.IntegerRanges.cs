/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Bits = CopperSharp.Compiler.Backend.M68kKnownBits.Bits;
using Bounds = CopperSharp.Compiler.Backend.M68kIntegerRangeAnalysis.Bounds;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Track the range actually established in D0 by the return emitter.
	// An inferred range for an arbitrary narrow intermediate is insufficient.
	private readonly Dictionary<CilMethodIdentity, (CilStackValueKind Kind, Bounds Range)> _normalizedReturns = new();

	private void ReuseNormalizedReturns(M68kAllocatedFunction allocated)
	{
		if (_normalizedReturns.Count == 0 || allocated.Function.HasExceptionHandlers ||
			allocated.Allocation.SpilledValues.Count != 0) return;
		var registers = allocated.Allocation.Registers;
		foreach (var block in allocated.Function.Blocks)
		{
			var code = block.Instructions;
			for (int i = 2; i < code.Count; i++)
			{
				if (code[i] is not { Operation: Op.Convert, Uses: [var input], Definitions: [var output],
						MayThrow: false, SourceInstruction.OpCode: var conversion } convert ||
					code[i - 1] is not { Operation: Op.Copy, Uses: [var raw], Definitions: [var copy],
						SourceInstruction: null, MemoryEffect: M68kMachineMemoryEffect.None } ||
					input != copy || registers[raw].Register != M68kRegister.D0 ||
					registers[copy].Register != M68kRegister.D0 ||
					code[i - 2] is not { Operation: Op.Call, Definitions: [var value],
						Origin: { SourceInstruction.Operand: int token } origin } ||
					value != raw || origin.SourceInstruction.OpCode != OpCodes.Call ||
					_module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset)
						.Definition is not { } target || !_normalizedReturns.TryGetValue(target.Identity, out var result))
					continue;
				var source = allocated.Function.Values[input].Kind;
				// A copy of D0 can already have the width of its consumer.
				// For a long return inspect the ABI value before that copy.
				if (result.Kind == CilStackValueKind.Int32
					? allocated.Function.Values[raw] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long }
					: source != allocated.Function.Values[output].Kind &&
					!(result.Kind == CilStackValueKind.UnsignedByte && source == CilStackValueKind.UnsignedWord))
					continue;
				var range = result.Range;
				if (conversion == OpCodes.Conv_U1 && range is { Minimum: >= 0, Maximum: <= byte.MaxValue } ||
					conversion == OpCodes.Conv_I1 && range is { Minimum: >= sbyte.MinValue, Maximum: <= sbyte.MaxValue } ||
					conversion == OpCodes.Conv_U2 && range.IsUnsignedWord ||
					conversion == OpCodes.Conv_I2 && range.IsSignedWord)
					_allocatedDeferredNormalizations.Add(convert.Id);
			}
		}
	}

	private void PropagatePrivateRanges(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots, HashSet<CilMethodIdentity> specialized)
	{
		if (_usesExceptionRuntime || _request.ExceptionMode != M68kExceptionMode.Yolo ||
			_request.RuntimeProfile != M68kRuntimeProfile.Freestanding ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return;

		var eligible = methods.Where(m =>
			(m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Private &&
			!roots.Contains(m.Identity) && !m.Signature.Header.IsInstance && !m.IsImport &&
			!m.IsVirtual && m.ExternalCall == null && m.InternalRegisterAbi == null &&
			m.Signature.ParameterTypes.All(t => t.Size == 4 &&
				t.Kind is CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger) &&
			functions.TryGetValue(m.Identity, out var body) && EligibleUnusedArgumentFunction(body) &&
			body.ArgumentHomes.Count == 0 && body.ManagedByrefTypes.Count == 0 &&
			GetInternalCallAbi(m).IsRegisterOnly).ToDictionary(m => m.Identity);
		foreach (var alias in _foldedMethodAliases.Values) eligible.Remove(alias.Identity);
		if (eligible.Count == 0) return;

		var sites = new Dictionary<CilMethodIdentity, List<(M68kMachineFunction Caller, M68kMachineInstruction Op)>>();
		foreach (var caller in functions.Values)
		foreach (var op in caller.Blocks.SelectMany(b => b.Instructions))
		{
			if (op.Operation == Op.FunctionAddress)
			{
				if (op.Origin is not { SourceInstruction.Operand: int token } origin) return;
				var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
				if (target == null) return;
				eligible.Remove(target.Identity);
			}
			if (op.LogicalCall is not { } call) continue;
			if (call.ResolvedTargets is not [var id] || call.RequiresNullCheck ||
				call.DispatchKind != M68kMachineCallDispatchKind.Direct || op.Operation != Op.Call ||
				op.SourceInstruction?.OpCode != OpCodes.Call || op.HasExplicitPlatformBase || op.StackVarargsRegister != null)
			{
				foreach (var target in call.ResolvedTargets) eligible.Remove(target);
				continue;
			}
			if (!eligible.TryGetValue(id, out var method)) continue;
			if (call.ArgumentValueIds.Length != method.ParameterCount) { eligible.Remove(id); continue; }
			if (!sites.TryGetValue(id, out var list)) sites[id] = list = [];
			list.Add((caller, op));
		}

		// Freeze all call-site evidence before changing any CFG. Meet each
		// argument independently, then feed the bounds to return analysis.
		var bitAnalyses = new Dictionary<M68kMachineFunction, M68kKnownBits>();
		var bitSeeds = new Dictionary<M68kMachineFunction, Dictionary<int, Bits>>();
		var local = new Dictionary<M68kMachineFunction, M68kIntegerRangeAnalysis>();
		var seeds = new Dictionary<M68kMachineFunction, Dictionary<int, Bounds>>();
		foreach (var (id, calls) in sites)
		{
			if (!eligible.TryGetValue(id, out var method)) continue;
			var body = functions[id];
			foreach (var arg in body.Blocks.SelectMany(b => b.Instructions))
			{
				if (arg is not { Operation: Op.Argument, ArgumentIndex: int index, Definitions: [var input] } ||
					index < 0 || index >= method.ParameterCount) continue;
				SeedBits(body, input, Common(calls.Select(s => BitsAt(s.Caller, s.Op.LogicalCall!.ArgumentValueIds[index]))));
				if (Union(calls.Select(s => Range(s.Caller, s.Op.LogicalCall!.ArgumentValueIds[index]))) is { } range)
					Seed(body, input, range);
			}
		}
		foreach (var (id, calls) in sites)
		{
			if (!eligible.TryGetValue(id, out var method) || method.Signature.ReturnType is not
				{ Size: 1 or 2 or 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger }) continue;
			var body = functions[id];
			var kinds = body.Blocks.SelectMany(b => b.Instructions).Where(i => i.Operation == Op.Return)
				.Select(i => i.Uses is [var v] ? body.Values[v].Kind : CilStackValueKind.Int32).Distinct().ToArray();
			if (kinds is [var kind] && kind != CilStackValueKind.BooleanByte &&
				M68kIntegerRangeAnalysis.NarrowBounds(kind) is { } narrow)
				_normalizedReturns[id] = (kind, narrow);
			if (method.Signature.ReturnType.Size != 4) continue;
			var ranges = new M68kIntegerRangeAnalysis(body, seeds.GetValueOrDefault(body));
			var returns = body.Blocks.SelectMany(b => b.Instructions).Where(i => i.Operation == Op.Return);
			var known = new M68kKnownBits(body, bitSeeds.GetValueOrDefault(body));
			var shared = Common(returns.Select(i => i.Uses is [var v] ? known.Get(v) : default));
			foreach (var (caller, op) in calls)
				if (op.Definitions is [var resultId]) SeedBits(caller, resultId, shared);
			if (Union(returns.Select(i => i.Uses is [var value] ? ranges.Get(value) : null)) is not { } result) continue;
			// A full-width mask or logical right shift writes all of D0.
			// Require such a definition on every return path. Defer the
			// caller's matching conversion only after register allocation.
			if (kinds is [CilStackValueKind.Int32] && result.IsUnsignedWord &&
				returns.All(ret => ret.Uses is [var v] && WritesMaskedLong(v)))
				_normalizedReturns[id] = (CilStackValueKind.Int32, result);
			foreach (var (caller, op) in calls)
				if (op.Definitions is [var output]) Seed(caller, output, result);

			bool WritesMaskedLong(int v)
			{
				for (int step = 0; step < 8; step++)
				{
					if (body.Values[v] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long } ||
						!known.Definitions.TryGetValue(v, out var def)) return false;
					if (def.Operation == Op.And ||
						def.Operation == Op.Shift && def.SourceInstruction?.OpCode == OpCodes.Shr_Un) return true;
					if (def is not { Operation: Op.Copy, Uses: [var source], MayThrow: false,
							IsSafepoint: false, MemoryEffect: M68kMachineMemoryEffect.None } ||
						def.TransportsManagedByrefOwner) return false;
					v = source;
				}
				return false;
			}
		}
		foreach (var body in seeds.Keys.Union(bitSeeds.Keys))
		{
			if (body.HasExceptionHandlers) continue;
			var ranges = new M68kIntegerRangeAnalysis(body, seeds.GetValueOrDefault(body));
			if (seeds.ContainsKey(body)) ranges.ProveArrayAccesses(_module);
			if (body.Blocks.Count > 1 || bitSeeds.ContainsKey(body))
				M68kMachineOptimizer.FoldRangeBranches(body, ranges, _request.Cpu,
					bitSeeds.TryGetValue(body, out var facts) ? new M68kKnownBits(body, facts) : null);
		}

		// Use the same closed set of direct calls as range propagation.
		// A repeated read or a call is its own value, even if its address
		// or callee matches an earlier one.
		foreach (var (id, calls) in sites)
		{
			if (!eligible.TryGetValue(id, out var method) || method.ParameterCount < 2 ||
				functions[id].Blocks.Count != 1 || IsAlwaysInlinedMethod(method) || IsNativeShadowMathLeaf(method)) continue;
			var pairs = new HashSet<(int First, int Second)>();
			for (int j = 1; j < method.ParameterCount; j++)
			for (int i = 0; i < j; i++)
				pairs.Add((i, j));
			foreach (var (caller, op) in calls)
			{
				if (pairs.Count == 0) break;
				var args = op.LogicalCall!.ArgumentValueIds;
				if (args.Any(v => !caller.Values.ContainsKey(v))) { pairs.Clear(); break; }
				if (!bitAnalyses.TryGetValue(caller, out var analysis)) bitAnalyses[caller] = analysis = new(caller);
				int Source(int v)
				{
					for (int n = 0; n < 16 && analysis.Definitions.TryGetValue(v, out var copy) &&
						copy.Operation == Op.Copy && M68kMachineOptimizer.IsPlainInteger(caller, copy); n++)
						v = copy.Uses[0];
					return v;
				}
				pairs.RemoveWhere(pair => Source(args[pair.First]) != Source(args[pair.Second]));
			}
			if (pairs.Count > 0 && M68kMachineOptimizer.MergeEquivalentArguments(functions[id], pairs, _request.Cpu))
				specialized.Add(id);
		}

		Bits BitsAt(M68kMachineFunction caller, int value)
		{
			if (!caller.Values.ContainsKey(value)) return default;
			if (!bitAnalyses.TryGetValue(caller, out var analysis)) bitAnalyses[caller] = analysis = new(caller);
			return analysis.Get(value);
		}

		static Bits Common(IEnumerable<Bits> inputs)
		{
			Bits? result = null;
			foreach (var bits in inputs)
				result = result is { } prior ? new Bits(prior.Zero & bits.Zero, prior.One & bits.One) : bits;
			return result ?? default;
		}

		void SeedBits(M68kMachineFunction body, int value, Bits bits)
		{
			if (bits == default || body.Values[value].Kind != CilStackValueKind.Int32) return;
			if (!bitSeeds.TryGetValue(body, out var facts)) bitSeeds[body] = facts = [];
			facts[value] = bits;
		}

		Bounds? Range(M68kMachineFunction caller, int value)
		{
			if (!caller.Values.ContainsKey(value)) return null;
			if (!local.TryGetValue(caller, out var analysis)) local[caller] = analysis = new(caller);
			return analysis.Get(value);
		}

		void Seed(M68kMachineFunction body, int value, Bounds range)
		{
			if (body.Values[value].Kind != CilStackValueKind.Int32) return;
			if (!seeds.TryGetValue(body, out var facts)) seeds[body] = facts = [];
			facts[value] = range;
		}

		static Bounds? Union(IEnumerable<Bounds?> inputs)
		{
			Bounds? result = null;
			foreach (var input in inputs)
			{
				if (input is not { } range) return null;
				result = result is { } prior ? new Bounds(Math.Min(prior.Minimum, range.Minimum),
					Math.Max(prior.Maximum, range.Maximum)) : range;
			}
			return result;
		}
	}
}
