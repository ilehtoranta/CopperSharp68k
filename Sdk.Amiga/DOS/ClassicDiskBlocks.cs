using System.Runtime.InteropServices;

namespace Amiga;

/// <summary>Fields in the first sector of an OFS or FFS boot block.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct AmigaDosBootHeader
{
	public uint DosType;
	public uint Checksum;
	public uint RootBlock;
}

/// <summary>OFS and FFS root block for a volume with 512-byte blocks.</summary>
[StructLayout(LayoutKind.Explicit, Pack = 2, Size = Size)]
public unsafe struct AmigaDosRootBlock512
{
	public const int Size = 512;
	public const int HashSlots = 72;

	[FieldOffset(0)] public uint Type;
	[FieldOffset(12)] public uint HashTableSize;
	[FieldOffset(20)] public uint Checksum;
	[FieldOffset(24)] public fixed uint HashTable[HashSlots];
	[FieldOffset(312)] public uint BitmapFlag;
	[FieldOffset(316)] public fixed uint BitmapPages[25];
	[FieldOffset(416)] public uint BitmapExtension;
	[FieldOffset(432)] public fixed byte VolumeName[32];
	[FieldOffset(508)] public uint SecondaryType;
}

/// <summary>OFS and FFS allocation bitmap for 512-byte blocks. Set bits identify free blocks.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2, Size = AmigaDosRootBlock512.Size)]
public unsafe struct AmigaDosBitmapBlock512
{
	public const int BitmapWords = AmigaDosRootBlock512.Size / sizeof(uint) - 1;

	public uint Checksum;
	public fixed uint FreeBlocks[BitmapWords];
}
