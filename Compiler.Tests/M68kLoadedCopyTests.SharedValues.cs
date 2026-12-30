/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using Copper68k;
using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed partial class M68kLoadedCopyTests
{
    [Theory]
    [CpuBudget(18, 68, 18, 16, 18, 7, 18, 7, "IndexJoin")]
    [CpuBudget(24, 84, 24, 23, 24, 8, 24, 8, "IndexMismatch")]
    [CpuBudget(14, 128, 14, 40, 14, 11, 14, 11, "LoopBase")]
    [CpuBudget(18, 176, 18, 52, 18, 15, 18, 15, "LoopChanged")]
    public void SharedAddressPaths(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles, string shape)
    {
        var a = new M68kAssembler();
        const string join = "method:bases:BB2";
        bool loop = shape is "LoopBase" or "LoopChanged";
        if (loop)
        {
            EmitSequence(a, "43E800107403");
            a.Mark(join);
            EmitSequence(a, "D0A80010");
            if (shape == "LoopChanged") a.EmitWord(0x5889);
            a.EmitDbra(2, join);
        }
        else
        {
            EmitSequence(a, "43F010104A80");
            a.EmitBranch(M68kCondition.Equal, join);
            EmitSequence(a, shape == "IndexMismatch" ? "43F01012" : "D881");
            a.Mark(join);
            // The final displacement exceeds the signed brief index field.
            EmitSequence(a, "45F0107F202A00082449");
        }
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            M68kConditionCodeSet.All, 31, keepLiteral: shape is "IndexMismatch" or "LoopChanged");
        if (shape == "LoopBase") Assert.Contains("D091", Convert.ToHexString(code));
        if (shape == "IndexJoin") Assert.Contains("20290077", Convert.ToHexString(code));
    }

    [Theory]
    [CpuBudget(12, 68, 12, 17, 12, 6, 12, 6, "Unsigned", "70001001", "0280000000FF", "Raw")]
    [CpuBudget(12, 68, 10, 17, 10, 5, 10, 5, "Signed", "488048C0", "48C0", "Raw")]
    [CpuBudget(18, 78, 18, 20, 18, 7, 18, 7, "BothPaths", "7007", "0280000000FF", "Raw")]
    [CpuBudget(24, 94, 24, 23, 24, 8, 24, 8, "OnePath", "70FF", "0280000000FF", "Raw")]
    [CpuBudget(16, 80, 16, 19, 16, 6, 16, 6, "UpperDirty", "1001", "0280000000FF", "Raw")]
    [CpuBudget(12, 68, 12, 19, 12, 6, 12, 6, "Flags", "48C0", "48C0", "Raw")]
    [CpuBudget(12, 68, 12, 19, 12, 6, 12, 6, "PartialSign", "4880", "48C0", "Raw")]
    [CpuBudget(14, 80, 14, 22, 14, 7, 14, 7, "DirtySign", "48C0D081", "48C0", "Raw")]
    [CpuBudget(12, 68, 12, 17, 12, 6, 12, 6, "Unsigned", "70001001", "0280000000FF", "Allocated")]
    [CpuBudget(12, 68, 10, 17, 10, 5, 10, 5, "Signed", "488048C0", "48C0", "Allocated")]
    [CpuBudget(18, 78, 18, 20, 18, 7, 18, 7, "BothPaths", "7007", "0280000000FF", "Allocated")]
    [CpuBudget(24, 94, 24, 23, 24, 8, 24, 8, "OnePath", "70FF", "0280000000FF", "Allocated")]
    [CpuBudget(16, 80, 16, 19, 16, 6, 16, 6, "UpperDirty", "1001", "0280000000FF", "Allocated")]
    [CpuBudget(12, 68, 12, 19, 12, 6, 12, 6, "Flags", "48C0", "48C0", "Allocated")]
    [CpuBudget(12, 68, 12, 19, 12, 6, 12, 6, "PartialSign", "4880", "48C0", "Allocated")]
    [CpuBudget(14, 80, 14, 22, 14, 7, 14, 7, "DirtySign", "48C0D081", "48C0", "Allocated")]
    [CpuBudget(24, 100, 24, 30, 24, 12, 24, 12, "Unsigned", "7007", "0280000000FF", "Opaque")]
    public void ReturnRepresentation(M68kCpuTarget target, M68kCpuModel model, int bytes, int cycles,
        string shape, string producer, string consumer, string annotation)
    {
        const string helper = "method:width", entry = "method:consumer";
        var a = new M68kAssembler();
        a.EmitBranch(M68kCondition.True, entry);
        a.Mark(helper);
        if (shape is "BothPaths" or "OnePath")
        {
            a.EmitWord(0x4A80);
            a.EmitBranch(M68kCondition.Equal, helper + ":BB2");
            a.EmitWord(0x7009);
            EmitHelperReturn();
            a.Mark(helper + ":BB2");
        }
        EmitSequence(a, producer);
        EmitHelperReturn();
        a.Mark(helper + ":end");
        a.Mark(entry);
        a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(3, 3, 0xFC, 3,
            M68kConditionCodeSet.None, M68kConditionCodeSet.All, M68kMemorySet.All, M68kMemorySet.All, 0, true, false));
        a.EmitBsr(helper);
        EmitSequence(a, consumer);
        bool keep = annotation == "Opaque" || shape is "OnePath" or "UpperDirty" or "Flags" or "PartialSign" or "DirtySign";
        var code = CheckRegisterSequence(a, target, model, bytes, cycles, shape, false,
            shape == "Flags" ? M68kConditionCodeSet.All : M68kConditionCodeSet.None,
            shape == "Flags" ? 31 : 0, keepLiteral: keep, method: entry);
        Assert.Equal(keep, Convert.ToHexString(code).EndsWith(consumer + "4E75", StringComparison.Ordinal));

        void EmitHelperReturn()
        {
            // Mirror the real allocated return emitter: RTS reads the result and
            // saved registers, reads the return address and advances A7 by four.
            if (annotation != "Raw")
                a.SetInstructionEffects(a.Offset, new M68kInstructionEffects(0xFD,
                    annotation == "Opaque" ? (ushort)1 : (ushort)0, 0xFC, 0x80,
                    M68kConditionCodeSet.None, M68kConditionCodeSet.None,
                    M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
            a.EmitWord(0x4E75);
        }
    }
}
