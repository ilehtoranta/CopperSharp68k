/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;
using Op = CopperSharp.Compiler.Backend.M68kMachineOperation;

namespace CopperSharp.Compiler.Backend;

internal static partial class M68kMachineModuleOptimizer
{
	// Substitute scalar field reads at the point where a by-value snapshot
	// would be pushed. The helper cannot write, capture or observe the address.
	private static bool TryScalarizeArgument(CilMethod method, M68kMachineFunction caller, M68kMachineBlock block,
		int site, CilMethod helper, M68kMachineFunction target, CompilationModule module, M68kCpuTarget cpu)
	{
		var code = block.Instructions;
		var call = code[site];
		if (site < 2 || site + 2 >= code.Count ||
			code[site - 1] is not { Operation: Op.OutgoingArgumentPush, Uses: [var local],
				AggregateArgumentBytes: > 0 and <= 32 } push ||
			code[site - 2] is not { Operation: Op.LocalAddress, ArgumentIndex: int slot, Definitions: [var address] } ||
			local != address || !caller.LocalHomes.TryGetValue(slot, out var home) || home.HasGcReferences ||
			home.Size != push.AggregateArgumentBytes || push.ArgumentIndex != home.Size ||
			call.Origin == null || call.SourceInstruction?.OpCode != OpCodes.Call || call.HasExplicitPlatformBase ||
			call.StackVarargsRegister != null || call.Uses.Length != 0 || call.Definitions is not [var raw] ||
			call.LogicalCall is not { DispatchKind: M68kMachineCallDispatchKind.Direct, RequiresNullCheck: false,
				ArgumentValueIds: [var argument], ResultValueIds: [var result] } logical || argument != local ||
			code[site + 1].Operation != Op.OutgoingArgumentCleanup || code[site + 1].ArgumentIndex != home.Size ||
			code[site + 2] is not { Operation: Op.Copy, Uses: [var input], Definitions: [var output] } ||
			input != raw || output != result || caller.Values[result].Kind != CilStackValueKind.Int32 ||
			caller.HasExceptionHandlers || target.HasExceptionHandlers || target.HasDynamicStackAllocation ||
			(helper.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private ||
			(helper.Attributes & MethodAttributes.Static) == 0 || helper.Signature.ParameterTypes.Length != 1 ||
			target.Blocks is not [var entry] || entry.Phis.Count != 0 || entry.Instructions.Count > 10 ||
			entry.Instructions.LastOrDefault() is not { Operation: Op.Return, Uses: [var returned] }) return false;

		var arguments = new Dictionary<int, int>();
		var body = new List<M68kMachineInstruction>();
		var memory = new M68kArithmeticFrameMemory(target, module, new Dictionary<int, M68kMachineInstruction>());
		int reads = 0;
		foreach (var i in entry.Instructions.SkipLast(1))
		{
			if (i.IsSafepoint || i.LogicalCall != null || !i.Clobbers.IsEmpty ||
				i.SourceInstruction?.IsVolatile == true || i.Definitions is not [var id]) return false;
			if (i is { Operation: Op.ArgumentAddress, ArgumentIndex: 0 })
			{
				arguments[id] = local;
				continue;
			}
			if (target.Values[id] is not { Kind: CilStackValueKind.Int32, Width: M68kMachineValueWidth.Long,
				PrecoloredRegister: null }) return false;
			if (i is { Operation: Op.Load, Uses: [var owner], MemoryEffect: M68kMachineMemoryEffect.Read } &&
				i.SourceInstruction?.OpCode == OpCodes.Ldfld && arguments.ContainsKey(owner) &&
				memory.TryField(i, out int offset, out int size) && size == 4 &&
				offset >= 0 && offset <= home.Size - size) reads++;
			else if (!M68kMachineOptimizer.IsPlainInteger(target, i) || i.Uses.Any(arguments.ContainsKey)) return false;
			body.Add(i);
		}
		if (reads is < 1 or > 2 || arguments.ContainsKey(returned) || body.Count > 4) return false;
		var original = code.GetRange(site - 1, 4);
		// Include the final copy into the logical result in the size budget.
		if (M68kTargetCostModel.Estimate(body, cpu, block.LoopDepth).Bytes + 2 >
			M68kTargetCostModel.Estimate(original, cpu, block.LoopDepth).Bytes) return false;
		var originalResult = caller.Values[result];
		var replacement = CloneScalarInlineBody(method, caller, call, logical, body, arguments, [returned], target);
		code.RemoveRange(site - 1, 4);
		code.InsertRange(site - 1, replacement);
		try { M68kMachineIrVerifier.Verify(caller); }
		catch (InvalidOperationException)
		{
			code.RemoveRange(site - 1, replacement.Count);
			code.InsertRange(site - 1, original);
			caller.Values[result] = originalResult;
			foreach (var clone in replacement.Take(body.Count))
			{
				caller.Values.Remove(clone.Definitions[0]);
				caller.ManagedByrefTypes.Remove(clone.Definitions[0]);
			}
			return false;
		}
		return true;
	}
}
