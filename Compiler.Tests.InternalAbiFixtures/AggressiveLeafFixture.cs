using Amiga;
using System.Runtime.CompilerServices;

namespace CopperSharp.Compiler.Tests;

public static class AggressiveLeafFixture
{
    public static void Empty() { }

    [M68kInternalRegisterAbi, M68kExport("leaf.tail")]
    public static void Tail([M68kRegister(M68kRegister.A6)] APTR state) => Finish(state);

    [M68kInternalRegisterAbi, M68kExport("leaf.continue")]
    public static void Continue([M68kRegister(M68kRegister.A6)] APTR state,
        [M68kRegister(M68kRegister.D0)] uint stamp)
    {
        Finish(state);
        APTR.WriteUInt32(state, 0, stamp);
    }

    [M68kInternalRegisterAbi, MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Finish([M68kRegister(M68kRegister.A6)] APTR state)
    {
        if (APTR.DecrementByteIsNegative(state, 6))
            APTR.WriteUInt16(APTR.FromPointer(0x50010), 0, 0xC000);
    }
}
