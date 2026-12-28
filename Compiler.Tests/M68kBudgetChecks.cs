/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

internal static class M68kBudgetChecks
{
    // Check the allocator before late stack cleanup. Sum across callees so
    // shifting a spill or save into a helper cannot evade the budget.
    internal static void AssertAllocation(M68kCompilationResult image, int savedBytes = 0,
        int spills = 0, int spillBytes = 0, int? reloads = null)
    {
        var methods = image.AllocationStatistics;
        Assert.NotEmpty(methods);
        Assert.InRange(methods.Sum(m => m.SpilledValues), 0, spills);
        Assert.InRange(methods.Sum(m => m.Reloads), 0, reloads ?? spills);
        Assert.InRange(methods.Sum(m => m.SpillFrameBytes), 0, spillBytes);
        Assert.InRange(methods.Sum(m => m.SavedBytes), 0, savedBytes);
    }

    // A smaller routine can still spill a register on every iteration.
    // These kernels previously used no frame, saves or stack operands.
    internal static void AssertStackFree(M68kAssembler assembler)
    {
        foreach (var instruction in assembler.GetInstructionStream())
        {
            if (instruction.Kind != M68kInstructionKind.Normal) continue;
            int word = instruction.Opcode;
            Assert.False((word & 0xFFF8) is 0x4E50 or 0x4E58 || word is 0x48E7 or 0x4CDF,
                $"Frame or MOVEM at +{instruction.Offset:X}");
            if (!instruction.IsDecoded) continue; // raw branch displacements
            var effects = M68kInstructionDataflow.GetEffects(instruction);
            if (effects.IsBarrier) continue;
            Assert.True((effects.StackDelta is null or 0) &&
                ((effects.ReadsMemory | effects.WritesMemory) & M68kMemorySet.Stack) == 0,
                $"Stack access at +{instruction.Offset:X} (opcode {word:X4})");
        }
    }
}
