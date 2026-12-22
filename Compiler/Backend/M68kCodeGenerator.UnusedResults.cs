/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
	// Lowering omits the physical call definition for a discarded scalar.
	// Require this at every surviving call. The signature and call clobbers
	// stay intact, and ordinary SSA liveness keeps effectful producers alive.
	private void EliminateUnusedPrivateResults(IReadOnlyList<CilMethod> methods,
		IReadOnlyDictionary<CilMethodIdentity, M68kMachineFunction> functions,
		IReadOnlySet<CilMethodIdentity> roots)
	{
		if (_request.RuntimeProfile != M68kRuntimeProfile.Freestanding ||
			_request.ExceptionMode != M68kExceptionMode.Yolo || _usesExceptionRuntime ||
			_memoryManagement != M68kMemoryManagement.None || _managedPoolRuntime != null ||
			_managedLifecycles.Count != 0) return;

		var discarded = new HashSet<CilMethodIdentity>();
		var required = new HashSet<CilMethodIdentity>(roots);
		required.UnionWith(_foldedMethodAliases.Keys);
		required.UnionWith(_foldedMethodAliases.Values.Select(m => m.Identity));
		foreach (var caller in functions.Values)
		foreach (var block in caller.Blocks)
		foreach (var op in block.Instructions)
		{
			if (op.Operation == Op.FunctionAddress)
			{
				if (op.Origin is not { SourceInstruction.Operand: int token } origin) return;
				var target = _module.ResolveMethodToken(token, origin.SourceMethod, origin.SourceInstruction.Offset).Definition;
				if (target == null) return;
				required.Add(target.Identity);
			}
			if (op.LogicalCall is not { } call) continue;
			if (op.Operation == Op.Call && op.SourceInstruction?.OpCode == OpCodes.Call &&
				call.DispatchKind == M68kMachineCallDispatchKind.Direct && !call.RequiresNullCheck &&
				!op.HasExplicitPlatformBase && op.StackVarargsRegister == null &&
				call.ResolvedTargets is [var id] && op.Definitions.Length == 0 &&
				call.ResultValueIds.Length == 0) discarded.Add(id);
			else required.UnionWith(call.ResolvedTargets);
		}
		discarded.ExceptWith(required);
		if (discarded.Count == 0) return;

		foreach (var method in methods)
		{
			if (!discarded.Contains(method.Identity) ||
				(method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
				method.Signature.Header.IsInstance || method.IsVirtual || method.IsImport ||
				method.InternalRegisterAbi != null || method.ExternalCall != null ||
				method.Signature.ReturnType is not { Size: 4, Kind: CilTypeKind.SignedInteger or CilTypeKind.UnsignedInteger } ||
				!functions.TryGetValue(method.Identity, out var body) || !EligibleUnusedArgumentFunction(body) ||
				body.ManagedByrefTypes.Count != 0 || IsAlwaysInlinedMethod(method) || IsNativeShadowMathLeaf(method) ||
				GetInternalCallAbi(method).RegisterOnlyLocations is not { } registers ||
				TryGetInlineCandidate(method, registers, out _)) continue;
			bool changed = false;
			foreach (var block in body.Blocks)
			{
				if (block.Instructions.LastOrDefault() is not
					{ Operation: Op.Return, Uses: [var result], ReturnBufferWritten: false } ret ||
					body.Values[result] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long }) continue;
				block.Instructions[^1] = ret with { Uses = [] };
				changed = true;
			}
			if (changed) M68kMachineOptimizer.CleanAfterModuleRewrite(body);
		}
	}
}
