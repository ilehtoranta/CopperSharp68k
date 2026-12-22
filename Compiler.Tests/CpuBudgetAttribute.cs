/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using Copper68k;
using Xunit.Sdk;

namespace CopperSharp.Compiler.Tests;

// Each pair is the maximum code bytes and emulated cycles for that target.
// Keep model selection here so a new case always runs on all four interpreters.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class CpuBudgetAttribute(
    int bytes00, int cycles00, int bytes20, int cycles20,
    int bytes40, int cycles40, int bytes60, int cycles60, params object[] inputs) : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        yield return [M68kCpuTarget.M68000, M68kCpuModel.M68000, bytes00, cycles00, .. inputs];
        yield return [M68kCpuTarget.M68020, M68kCpuModel.M68020, bytes20, cycles20, .. inputs];
        yield return [M68kCpuTarget.M68040, M68kCpuModel.M68040, bytes40, cycles40, .. inputs];
        yield return [M68kCpuTarget.M68060, M68kCpuModel.M68060, bytes60, cycles60, .. inputs];
    }
}
