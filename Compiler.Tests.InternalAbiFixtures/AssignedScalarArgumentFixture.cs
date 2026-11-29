using Amiga;
using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static class AssignedScalarArgumentFixture
{
    public static void Empty() { }

    [M68kInternalRegisterAbi, M68kExport("assigned.mask")]
    public static uint Mask([M68kRegister(M68kRegister.D0)] uint value,
        [M68kRegister(M68kRegister.D1)] uint mask, [M68kRegister(M68kRegister.A0)] APTR address)
    {
        value &= mask;
        mask = ~mask;
        var previous = APTR.ReadUInt32(address, 0);
        APTR.AndUInt32(address, 0, mask);
        APTR.OrUInt32(address, 0, value);
        return previous;
    }

    [M68kInternalRegisterAbi, M68kExport("assigned.loop")]
    public static uint Loop([M68kRegister(M68kRegister.D0)] uint value,
        [M68kRegister(M68kRegister.D1)] uint remaining)
    {
        while (remaining != 0)
        {
            value = (value << 1) ^ remaining;
            --remaining;
        }
        if ((value & 1) != 0) value ^= 0x80000001;
        return value;
    }

    [M68kInternalRegisterAbi, M68kExport("assigned.unary-live")]
    public static uint UnaryLive([M68kRegister(M68kRegister.D0)] uint value,
        [M68kRegister(M68kRegister.D1)] uint mask) => (~value & mask) ^ value;

    [M68kInternalRegisterAbi, M68kExport("assigned.checked-mask")]
    public static uint CheckedMask([M68kRegister(M68kRegister.D0)] uint value,
        [M68kRegister(M68kRegister.D1)] uint mask, [M68kRegister(M68kRegister.A0)] APTR address)
    {
        value &= mask;
        mask = ~mask;
        var previous = APTR.ReadUInt32(address, 0);
        APTR.AndUInt32(address, 0, mask);
        APTR.OrUInt32(address, 0, value);
        var flags = APTR.ReadUInt32(address, 4);
        if (flags != 0 && (flags & APTR.ReadUInt32(address, 0)) != 0)
            return Mix(previous, address);
        return previous;
    }

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Mix([M68kRegister(M68kRegister.D0)] uint previous,
        [M68kRegister(M68kRegister.A0)] APTR address) => previous ^ APTR.ReadUInt32(address, 8);
}
