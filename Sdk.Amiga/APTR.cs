/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace Amiga;

public readonly struct APTR
{
	private readonly uint _pointer;

	public APTR(uint pointer)
	{
		_pointer = pointer;
	}

	public static APTR Null => new(0);

	public uint Raw => _pointer;

	public bool IsNull => _pointer == 0;

	public bool IsNotNull => _pointer != 0;

	public static APTR FromPointer(uint pointer) => new(pointer);

	public static APTR ExportAddress(string exportName) =>
		throw new System.NotSupportedException(
			"APTR.ExportAddress is lowered by CopperSharp.");

	/// <summary>
	/// Atomically sets a bit in a native RAM byte and returns its previous value.
	/// The bit index wraps modulo eight. The read/modify/write is one guest BSET
	/// instruction, indivisible with respect to CPU interrupt/preemption boundaries.
	/// This is not a host interlocked operation or a guarantee against DMA writes.
	/// </summary>
	public static bool BitTestAndSet8(APTR address, int bit) =>
		throw new System.NotSupportedException(
			"APTR.BitTestAndSet8 is lowered by CopperSharp.");

	/// <summary>Atomically clears a bit in a native RAM byte and returns its
	/// previous value. One guest BCLR instruction; the same modulo-eight and
	/// CPU-interrupt-boundary contract as BitTestAndSet8. Not for MMIO.</summary>
	public static bool BitTestAndClear8(APTR address, int bit) =>
		throw new System.NotSupportedException(
			"APTR.BitTestAndClear8 is lowered by CopperSharp.");

	/// <summary>Atomically increments a native RAM word modulo 65536 and returns
	/// whether the result is zero. One guest ADDQ.W, indivisible at CPU interrupt
	/// boundaries; not synchronization with DMA writes. The address must be even.</summary>
	public static bool IncrementWordIsZero(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.IncrementWordIsZero is lowered by CopperSharp.");

	/// <summary>Atomically decrements a native RAM word modulo 65536 and returns
	/// whether the wrapped result is negative as a signed word. One guest SUBQ.W;
	/// the same RAM/alignment/interrupt-boundary contract as IncrementWordIsZero.</summary>
	public static bool DecrementWordIsNegative(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.DecrementWordIsNegative is lowered by CopperSharp.");

	/// <summary>Atomically increments an even-aligned native RAM longword and reports
	/// whether it wrapped to zero. One guest ADDQ.L at CPU interrupt boundaries.</summary>
	public static bool IncrementLongIsZero(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.IncrementLongIsZero is lowered by CopperSharp.");

	/// <summary>Atomically decrements an even-aligned native RAM longword and reports
	/// whether the signed result is negative. One guest SUBQ.L at CPU interrupt boundaries.</summary>
	public static bool DecrementLongIsNegative(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.DecrementLongIsNegative is lowered by CopperSharp.");

	/// <summary>Atomically increments a native RAM byte modulo 256 and reports
	/// a zero result. One guest ADDQ.B; no synchronization with DMA writes.</summary>
	public static bool IncrementByteIsZero(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.IncrementByteIsZero is lowered by CopperSharp.");

	/// <summary>Atomically decrements a native RAM byte modulo 256 and reports
	/// a negative signed-byte result. One guest SUBQ.B; not for MMIO.</summary>
	public static bool DecrementByteIsNegative(APTR address, int offset) =>
		throw new System.NotSupportedException("APTR.DecrementByteIsNegative is lowered by CopperSharp.");

	/// <summary>ORs bits into an even-aligned native RAM longword with one guest
	/// OR.L instruction. Indivisible at CPU interrupt boundaries; not a host
	/// interlocked operation or synchronization with DMA writes. Not for MMIO.</summary>
	public static void OrUInt32(APTR address, int offset, uint bits) =>
		throw new System.NotSupportedException("APTR.OrUInt32 is lowered by CopperSharp.");

	/// <summary>ANDs bits into an even-aligned native RAM longword with one guest
	/// AND.L instruction. Indivisible at CPU interrupt boundaries; not a host
	/// interlocked operation or synchronization with DMA writes. Not for MMIO.</summary>
	public static void AndUInt32(APTR address, int offset, uint bits) =>
		throw new System.NotSupportedException("APTR.AndUInt32 is lowered by CopperSharp.");

	public static byte ReadUInt8(APTR address, int offset) =>
		throw new System.NotSupportedException(
			"APTR.ReadUInt8 is lowered by CopperSharp.");

	public static ushort ReadUInt16(APTR address, int offset) =>
		throw new System.NotSupportedException(
			"APTR.ReadUInt16 is lowered by CopperSharp.");

	public static uint ReadUInt32(APTR address, int offset) =>
		throw new System.NotSupportedException(
			"APTR.ReadUInt32 is lowered by CopperSharp.");

	public static void WriteUInt8(APTR address, int offset, byte value) =>
		throw new System.NotSupportedException(
			"APTR.WriteUInt8 is lowered by CopperSharp.");

	public static void WriteUInt16(APTR address, int offset, ushort value) =>
		throw new System.NotSupportedException(
			"APTR.WriteUInt16 is lowered by CopperSharp.");

	public static void WriteUInt32(APTR address, int offset, uint value) =>
		throw new System.NotSupportedException(
			"APTR.WriteUInt32 is lowered by CopperSharp.");

	public static uint ToUInt32(APTR pointer) => pointer._pointer;

	public static implicit operator APTR(uint pointer) =>
		FromPointer(pointer);

	public static implicit operator uint(APTR pointer) =>
		ToUInt32(pointer);
}
