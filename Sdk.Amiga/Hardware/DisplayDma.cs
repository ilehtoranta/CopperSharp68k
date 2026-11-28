/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Runtime.InteropServices;

namespace Amiga.Hardware;

/// <summary>One two-word instruction in a hardware Copper list.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct CopperInstruction
{
	public const int Size = 4;

	public ushort RegisterOrPosition;
	public ushort ValueOrMask;
}

/// <summary>The position and control words at the start of a classic sprite DMA stream.</summary>
[StructLayout(LayoutKind.Explicit, Pack = 2)]
public struct SpriteDmaControl
{
	public const int Size = 4;

	[FieldOffset(0)] public ushort Position;
	[FieldOffset(2)] public ushort Control;
	[FieldOffset(0)] public uint Words;
}

/// <summary>One two-word raster line in a classic 16-pixel sprite DMA stream.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct SpriteDmaLine
{
	public const int Size = 4;

	public ushort DataA;
	public ushort DataB;
}
