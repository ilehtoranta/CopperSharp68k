/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
*/
using System.Reflection.Emit;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
    private void FoldNativeMemoryLogicalOperands(CilMethod method, M68kMachineFunction function)
    {
        if (method.InternalRegisterAbi is null || _request.MemoryManagement != M68kMemoryManagement.None ||
            _request.ExceptionMode != M68kExceptionMode.Yolo ||
            _request.PeepholeOptimization == M68kPeepholeOptimizationMode.Disabled ||
            function.HasExceptionHandlers || function.HasDynamicStackAllocation ||
            function.Values.Values.Any(v => v.IsGcReference) ||
            function.Blocks.Any(b => b.Instructions.Any(i => (i.MemoryEffect & M68kMachineMemoryEffect.Volatile) != 0)) ||
            method.Instructions.Any(i => i.OpCode == OpCodes.Volatile)) return;

        var uses = CountUses();
        var folded = false;
        foreach (var block in function.Blocks)
        for (int start = 0; start < block.Instructions.Count; start++)
        {
            var read = block.Instructions[start];
            if (read.Operation != M68kMachineOperation.Call || read.Definitions is not [var loaded] ||
                read.Uses.Length == 0 || uses.GetValueOrDefault(loaded) != 1 ||
                read.ProducesConditionCodes || read.ConsumesConditionCodes ||
                ResolveAllocatedMachineMethod(method, read).ImportName != "intrinsic:aptr-read-uint32") continue;
            int offset;
            if (read.Immediate is { } immediate) offset = immediate;
            else if (read.Uses.Length == 2 && TryGetAllocatedConstant(function, read.Uses[1], out var constant)) offset = constant;
            else continue;
            if (offset is < short.MinValue or > short.MaxValue ||
                !function.Values[read.Uses[0]].AllowedRegisters.Intersect(M68kRegisterSet.Data).IsEmpty) continue;

            int alias = loaded;
            var copies = new Dictionary<int, int>();
            var remove = new HashSet<int>();
            for (int next = start + 1; next < block.Instructions.Count && next <= start + 8; next++)
            {
                var operation = block.Instructions[next];
                if (operation.Operation == M68kMachineOperation.Copy && operation.Uses is [var source] &&
                    operation.Definitions is [var destination] && operation.MemoryEffect == M68kMachineMemoryEffect.None &&
                    !operation.ProducesConditionCodes && !operation.ConsumesConditionCodes && !operation.IsSafepoint && !operation.MayThrow)
                {
                    copies[destination] = source;
                    if (source == alias)
                    {
                        if (uses.GetValueOrDefault(destination) != 1) break;
                        alias = destination; remove.Add(operation.Id);
                    }
                    continue;
                }
                if (operation.Operation is not (M68kMachineOperation.And or M68kMachineOperation.Or) ||
                    operation.Uses is not [var left, var right] || operation.Definitions is not [var result] ||
                    operation.ConsumesConditionCodes || operation.MemoryEffect != M68kMachineMemoryEffect.None ||
                    function.Values[result].Width != M68kMachineValueWidth.Long ||
                    function.Values[result].Kind != CilStackValueKind.Int32 || left != alias && right != alias) break;
                var input = left == alias ? right : left;
                while (copies.TryGetValue(input, out var copied)) input = copied;
                if (input == loaded || function.Values[input].Kind != CilStackValueKind.Int32 ||
                    function.Values[input].Width != M68kMachineValueWidth.Long) break;

                // Keep the single longword read at its original point. Only
                // register copies separate it from its sole logical consumer.
                // Selecting the memory operand before allocation removes the
                // temporary's register pressure as well as its MOVE instruction.
                block.Instructions[start] = read with {
                    Operation = operation.Operation == M68kMachineOperation.And ? M68kMachineOperation.NativeMemoryAnd : M68kMachineOperation.NativeMemoryOr,
                    Uses = [input, read.Uses[0]], Definitions = operation.Definitions,
                    Clobbers = M68kRegisterSet.None, MemoryEffect = M68kMachineMemoryEffect.Read,
                    LogicalCall = null, Immediate = null, MemoryOffset = offset, MemorySize = 4,
                    AllowsAddressRegisterResult = false,
                    ProducesConditionCodes = operation.ProducesConditionCodes
                };
                remove.Add(operation.Id);
                block.Instructions.RemoveAll(i => remove.Contains(i.Id));
                folded = true;
                uses = CountUses();
                break;
            }
        }
        if (!folded) return;
        bool changed;
        do {
            changed = false;
            uses = CountUses();
            foreach (var block in function.Blocks)
                changed |= block.Instructions.RemoveAll(i =>
                    i.Operation is M68kMachineOperation.Copy or M68kMachineOperation.Constant &&
                    i.Definitions is [var result] && !uses.ContainsKey(result) &&
                    i.MemoryEffect == M68kMachineMemoryEffect.None && !i.ProducesConditionCodes && !i.ConsumesConditionCodes &&
                    !i.MayThrow && !i.IsSafepoint) != 0;
        } while (changed);

        Dictionary<int, int> CountUses() => function.Blocks.SelectMany(b =>
            b.Instructions.SelectMany(i => i.Uses).Concat(b.Phis.SelectMany(phi => phi.Inputs.Values)))
            .GroupBy(v => v).ToDictionary(g => g.Key, g => g.Count());
    }
}
