using Amiga;

namespace CopperSharp.Compiler.Tests;

public static class NativeMemoryLogicalFixture
{
    public static void Empty() { }

    [M68kInternalRegisterAbi, M68kExport("memory.and")]
    public static uint And([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        APTR.ReadUInt32(state, 6) & value;

    [M68kInternalRegisterAbi, M68kExport("memory.or")]
    public static uint Or([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        value | APTR.ReadUInt32(state, 6);

    [M68kInternalRegisterAbi, M68kExport("memory.zero")]
    public static uint ZeroOffset([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        value & APTR.ReadUInt32(state, 0);

    [M68kInternalRegisterAbi, M68kExport("memory.negative")]
    public static uint NegativeOffset([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        APTR.ReadUInt32(state, -4) | value;

    [M68kInternalRegisterAbi, M68kExport("memory.large")]
    public static uint LargeOffset([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        APTR.ReadUInt32(state, 32768) & value;

    [M68kInternalRegisterAbi, M68kExport("memory.update")]
    public static uint Update([M68kRegister(M68kRegister.A0)] APTR state,
        [M68kRegister(M68kRegister.D0)] uint signals, [M68kRegister(M68kRegister.D1)] uint mask)
    {
        var previous = APTR.ReadUInt32(state, 0);
        var updated = (APTR.ReadUInt32(state, 0) & mask) | signals;
        APTR.WriteUInt32(state, 0, updated);
        APTR.WriteUInt32(state, 4, previous);
        return updated;
    }

    [M68kInternalRegisterAbi, M68kExport("memory.live-input")]
    public static uint LiveInput([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value)
    {
        var result = APTR.ReadUInt32(state, 0) & value;
        APTR.WriteUInt32(state, 4, value);
        return result;
    }

    [M68kInternalRegisterAbi, M68kExport("memory.write-between")]
    public static uint WriteBetween([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value)
    {
        var read = APTR.ReadUInt32(state, 0);
        APTR.WriteUInt32(state, 0, 0x11223344);
        return read & value;
    }

    [M68kInternalRegisterAbi, M68kExport("memory.two-uses")]
    public static uint TwoUses([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value)
    {
        var read = APTR.ReadUInt32(state, 0);
        var result = read & value;
        APTR.WriteUInt32(state, 4, read);
        return result;
    }

    [M68kInternalRegisterAbi, M68kExport("memory.branch-between")]
    public static uint BranchBetween([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value)
    {
        var read = APTR.ReadUInt32(state, 0);
        if (value == 0) return 17;
        return read & value;
    }

    [M68kInternalRegisterAbi, M68kExport("memory.branch-result")]
    public static uint BranchResult([M68kRegister(M68kRegister.A0)] APTR state, [M68kRegister(M68kRegister.D0)] uint value) =>
        (APTR.ReadUInt32(state, 0) & value) == 0 ? 1u : 2u;
}
