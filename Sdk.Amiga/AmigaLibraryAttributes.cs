/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

namespace CopperSharp.Sdk.Amiga;

using CopperSharp.Compiler;

public enum AmigaLibraryBasePolicy
{
	ExecBase,
	Manual,
	AutoOpen,
	Provided,
	/// <summary>The call receives its library or device base in A6.</summary>
	CallerProvided
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method)]
public sealed class AmigaLibraryAttribute : Attribute
{
	public AmigaLibraryAttribute(string name)
		: this(name, AmigaLibraryBasePolicy.Manual)
	{
	}

	public AmigaLibraryAttribute(string name, AmigaLibraryBasePolicy basePolicy)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		Name = name;
		BasePolicy = basePolicy;
	}

	public string Name { get; }

	public AmigaLibraryBasePolicy BasePolicy { get; }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class AmigaLvoAttribute : Attribute
{
	public AmigaLvoAttribute(int offset)
	{
		Offset = offset;
	}

	public int Offset { get; }
}

/// <summary>
/// Declares an external m68k subroutine whose absolute address is supplied in
/// one annotated address-register argument. The call is emitted as
/// <c>JSR (An)</c>; all arguments and the result still use their explicit
/// <see cref="M68kRegisterAttribute"/> mappings.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AmigaIndirectCallAttribute : Attribute
{
	public AmigaIndirectCallAttribute(M68kRegister targetRegister)
		: this(targetRegister, false)
	{
	}

	/// <summary>Opt in for a known ABI that preserves nonvolatile input and
	/// target registers. D0/D1/A0/A1 and a non-void result remain clobbered;
	/// argument setup still writes its declared registers.</summary>
	public AmigaIndirectCallAttribute(M68kRegister targetRegister, bool preservesNonvolatileInputs)
		: this(targetRegister, preservesNonvolatileInputs, 0)
	{
	}

	/// <summary>Pass the trailing longword arguments on the caller's stack.
	/// Their declared registers stage the arguments before the call.</summary>
	public AmigaIndirectCallAttribute(M68kRegister targetRegister, bool preservesNonvolatileInputs, int stackArgumentCount)
		: this(targetRegister, preservesNonvolatileInputs, stackArgumentCount, false)
	{
	}

	/// <summary>Save D2-D7/A2-A6 around entry points that may overwrite them.</summary>
	public AmigaIndirectCallAttribute(M68kRegister targetRegister, bool preservesNonvolatileInputs,
		int stackArgumentCount, bool saveNonvolatileRegisters)
	{
		TargetRegister = targetRegister;
		PreservesNonvolatileInputs = preservesNonvolatileInputs;
		StackArgumentCount = stackArgumentCount;
		SaveNonvolatileRegisters = saveNonvolatileRegisters;
	}

	public M68kRegister TargetRegister { get; }
	public bool PreservesNonvolatileInputs { get; }
	public int StackArgumentCount { get; }
	public bool SaveNonvolatileRegisters { get; }
}
