using Amiga;
using CopperSharp.Compiler;

namespace CopperSharp.Compiler.Tests;

public static class NativeExportFixtures
{
    [M68kExport("native.test.resident-segment", HunkResidentSegment = true)]
    public static uint ResidentSegment([M68kRegister(M68kRegister.D0)] uint input) => input + 17;

    public static uint ResidentLink() => DosHunkSegmentHeaderCodec.FromDataAddress(
        APTR.ExportAddress("native.test.resident-segment")).Raw;

    [M68kExport("native.test.banked-vectors", LibraryVectorCount = 63,
        LibraryVectorMask = (1u << 1) | (1u << 31), LibraryVectorHighMask = 1u | (1u << 31),
        LibraryVectorDivideTrapMask = (1UL << 31) | (1UL << 32))]
    [return: M68kRegister(M68kRegister.D0)]
    public static unsafe uint BankedDispatch([M68kRegister(M68kRegister.D0)] uint slot,
        [M68kRegister(M68kRegister.A0)] APTR registers) => ((LibraryRegisterFrame*)registers.Raw)->D0 + slot;

    [M68kExport("native.test.vectors", LibraryVectorCount = 31, LibraryVectorMask = (1u << 1) | (1u << 31))]
    [return: M68kRegister(M68kRegister.D0)]
    public static unsafe uint Dispatch([M68kRegister(M68kRegister.D0)] uint slot,
        [M68kRegister(M68kRegister.A0)] APTR registers)
    {
        var frame = (LibraryRegisterFrame*)registers.Raw;
        frame->D1 = frame->A0.Raw;
        return frame->D0 + frame->A6.Raw + slot;
    }

    [M68kExport("native.test.exec-base", PreserveScratchRegisters = true)]
    [return: M68kRegister(M68kRegister.D0)]
    public static APTR AddTaskAddress([M68kRegister(M68kRegister.A6)] APTR callerBase,
        [M68kRegister(M68kRegister.A1)] APTR address) => APTR.FromPointer(callerBase.Raw + address.Raw +
            global::Amiga.Exec.FindTask(CString.FromPointer(0)).Raw);

    [M68kExport("native.test.counter", PreserveScratchRegisters = true)]
    [return: M68kRegister(M68kRegister.D0)]
    public static APTR UpdateCounter([M68kRegister(M68kRegister.A1)] APTR address,
        [M68kRegister(M68kRegister.D0)] uint increment) => APTR.FromPointer(
        (increment != 0 ? APTR.IncrementLongIsZero(address, 2) : APTR.DecrementLongIsNegative(address, 2)) ? 0x1234u : 0u);

    public static uint ReadFromManagedCaller() => ReadByte(0x3000u);
    [M68kExport("native.test.byte")]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static uint ReadByte([M68kRegister(M68kRegister.A0)] APTR address) => APTR.ReadUInt8(address, 25);
    [M68kExport("native.test.address")]
    [return: M68kRegister(M68kRegister.A0)]
    public static APTR Identity([M68kRegister(M68kRegister.A0)] APTR address) => address;
    [M68kExport("native.test.store")]
    public static void Store([M68kRegister(M68kRegister.A0)] APTR address,
        [M68kRegister(M68kRegister.D0)] uint value) => APTR.WriteUInt8(address, 25, (byte)value);
    public static void Empty() { }
    [M68kExport("native.test.entry")]
    [return: M68kRegister(M68kRegister.D0)]
    public static uint EntryMix() => Mix(APTR.ReadUInt32(0x3000u, 0), APTR.ReadUInt32(0x3000u, 4),
        APTR.ReadUInt32(0x3000u, 8), APTR.ReadUInt32(0x3000u, 12), APTR.ReadUInt32(0x3000u, 16), APTR.ReadUInt32(0x3000u, 20));
    [M68kExport("native.test.mix")]
    [return: M68kRegister(M68kRegister.D0)]
    public static uint Mix(
        [M68kRegister(M68kRegister.A0)] uint p0,
        [M68kRegister(M68kRegister.A1)] uint p1,
        [M68kRegister(M68kRegister.D1)] uint p2,
        [M68kRegister(M68kRegister.D0)] uint p3,
        [M68kRegister(M68kRegister.D2)] uint p4,
        [M68kRegister(M68kRegister.A6)] uint p5)
        => unchecked(p0 + p1 * 3 + p2 * 5 + p3 * 7 + p4 * 11 + p5 * 13);
}
