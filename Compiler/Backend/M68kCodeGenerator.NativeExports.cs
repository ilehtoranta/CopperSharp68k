using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
    private readonly HashSet<string> _directScalarExports = new(StringComparer.Ordinal);

    private bool CanUseScalarExportBody(CilExport export, bool initializesPlatformBase)
        => !initializesPlatformBase && !UsesResidentInvocationContext && !_usesExceptionRuntime &&
            _request.ExceptionMode == M68kExceptionMode.Yolo && _memoryManagement == M68kMemoryManagement.None &&
            !export.Method.Signature.Header.IsInstance && !_rootOnlyMethods.Contains(export.Method.Identity) &&
            !_foldedMethodAliases.ContainsKey(export.Method.Identity) &&
            !Is64BitScalar(export.Method.Signature.ReturnType);

    private void PlanDirectScalarExports(bool initializesPlatformBase)
    {
        foreach (var export in _exports)
        {
            if (export.LibraryVectorCount != 0 || export.PreserveScratchRegisters ||
                !CanUseScalarExportBody(export, initializesPlatformBase)) continue;
            var abi = GetInternalCallAbi(export.Method);
            if (abi.ReturnBufferStackOffset is not null || abi.StackBytes != 0 ||
                abi.Arguments.Length != export.ParameterRegisters.Count ||
                abi.Arguments.Any(a => a.SlotLongs != 1 || a.LowRegister is not null ||
                    a.Register != export.ParameterRegisters[a.Index])) continue;
            var result = export.Method.Signature.ReturnType;
            if (!result.IsVoid && export.ReturnRegister !=
                (IsInternalAddressReturn(result) ? M68kRegister.A0 : M68kRegister.D0)) continue;
            // The complete native ABI already matches. Publish the body itself;
            // its ordinary callee-save frame also protects native callers.
            _directScalarExports.Add(export.Name);
        }
    }

    private void EmitLibraryVectorTable(CilExport export, bool initializesPlatformBase)
    {
        var abi = GetInternalCallAbi(export.Method);
        if (UsesResidentInvocationContext || _usesExceptionRuntime || _memoryManagement != M68kMemoryManagement.None ||
            _request.ExceptionMode != M68kExceptionMode.Yolo || abi.Arguments[0].Register != M68kRegister.D0 ||
            abi.Arguments[1].Register != M68kRegister.A0 || abi.StackBytes != 0)
            throw new M68kCompilationException(M68kDiagnosticIds.UnsupportedSignature,
                "Linked library vector tables require a native D0/A0 frame dispatcher without runtime context.",
                export.Method.DisplayName);

        _assembler.AlignWord();
        _assembler.Mark(ExportLabel(export.Name));
        const int stride = M68kExportAttribute.LibraryVectorEntrySize;
        for (var slot = 1; slot <= export.LibraryVectorCount; slot++)
        {
            if ((export.LibraryVectorMask & (1u << slot)) != 0)
            {
                // BSR.S puts the address of the slot word above the caller's return address.
                var displacement = (export.LibraryVectorCount - slot + 1) * stride - 2;
                _assembler.EmitWord((ushort)(0x6100 | displacement));
                _assembler.EmitWord((ushort)slot);
            }
            else
            {
                _assembler.EmitWord(0x4AFC); // ILLEGAL
                _assembler.EmitWord(unchecked((ushort)(-6 * slot)));
            }
        }

        _assembler.EmitWord(0x48E7); // MOVEM.L D0-D7/A0-A6,-(SP)
        _assembler.EmitWord(0xFFFE);
        if (initializesPlatformBase) EmitInitializePlatformBases();
        _assembler.EmitWord(0x206F); // MOVEA.L 60(SP),A0
        _assembler.EmitWord(60);
        _assembler.EmitWord(0x7000); // MOVEQ #0,D0
        _assembler.EmitWord(0x3010); // MOVE.W (A0),D0
        _assembler.EmitWord(0x204F); // MOVEA.L SP,A0
        _assembler.EmitCall(MethodLabel(export.Method));
        _assembler.EmitWord(0x2E80); // MOVE.L D0,(SP)
        _assembler.EmitWord(0x4CDF); // MOVEM.L (SP)+,D0-D7/A0-A6
        _assembler.EmitWord(0x7FFF);
        _assembler.EmitWord(0x588F); // ADDQ.L #4,SP
        _assembler.EmitWord(0x4E75); // RTS
    }

    private bool TryEmitScalarExportAdapter(CilExport export, bool initializesPlatformBase,
        ReadOnlySpan<M68kRegister> savedScratch)
    {
        if (!CanUseScalarExportBody(export, initializesPlatformBase: false) ||
            (initializesPlatformBase && !export.PreserveScratchRegisters)) return false;
        var abi = GetInternalCallAbi(export.Method);
        if (abi.ReturnBufferStackOffset is not null || abi.Arguments.Length != export.ParameterRegisters.Count ||
            abi.Arguments.Any(a => a.SlotLongs != 1 || a.LowRegister is not null ||
                a.Register is { } r && r is not (M68kRegister.D0 or M68kRegister.D1 or M68kRegister.A0 or M68kRegister.A1)))
            return false;

        var savedBases = Array.Empty<M68kRegister>();
        if (initializesPlatformBase)
        {
            // Move export arguments first, including any incoming A6 value.
            // Initialization must leave the managed argument homes intact.
            var initializedRegisters = _usedPlatformBases.Values
                .Where(platformBase => IsMaterializedPlatformBase(platformBase) &&
                    RequiresPlatformBaseInitialization(platformBase))
                .Select(platformBase => platformBase.Binding.BaseSource == M68kExternalBaseSource.CachedPointer
                    ? platformBase.Binding.CacheRegister!.Value : platformBase.Binding.BaseRegister)
                .Distinct().Order().ToArray();
            if (abi.Arguments.Any(argument => argument.Register is { } register &&
                initializedRegisters.Contains(register))) return false;
            savedBases = initializedRegisters.Where(register =>
                (export.Method.Signature.ReturnType.IsVoid || register != export.ReturnRegister) && register is
                >= M68kRegister.D2 and <= M68kRegister.D7 or >= M68kRegister.A2 and <= M68kRegister.A6).ToArray();
        }

        // Private bodies preserve D2-D7/A2-A6, so the adapter only saves
        // registers it overwrites before entering the managed body.
        ReadOnlySpan<M68kRegister> savedRegisters = [..savedScratch, ..savedBases];
        EmitPushRegisters(savedRegisters);
        // Save overflow arguments before any register permutation can overwrite them.
        foreach (var argument in abi.Arguments.Where(a => a.IsStack).OrderByDescending(a => a.StackOffset))
            EmitPushRegister(export.ParameterRegisters[argument.Index]);
        var moves = abi.Arguments.Where(a => !a.IsStack)
            .Select(a => (Source: export.ParameterRegisters[a.Index], Destination: a.Register!.Value))
            .Where(m => m.Source != m.Destination).ToList();
        EmitParallelExportMoves(moves);
        if (initializesPlatformBase) EmitInitializePlatformBases();
        _assembler.EmitCall(MethodLabel(export.Method));
        EmitReleaseStackBytes(abi.StackBytes);
        if (!export.Method.Signature.ReturnType.IsVoid)
        {
            if (IsInternalAddressReturn(export.Method.Signature.ReturnType))
                EmitMoveRegister(M68kRegister.A0, export.ReturnRegister);
            else EmitMoveReturnFromD0(export.ReturnRegister);
        }
        EmitPopRegisters(savedRegisters);
        _assembler.EmitWord(0x4E75);
        return true;
    }

    private void EmitParallelExportMoves(List<(M68kRegister Source, M68kRegister Destination)> moves)
    {
        while (moves.Count != 0)
        {
            int ready = moves.FindIndex(m => !moves.Any(other => other.Source == m.Destination));
            if (ready >= 0)
            {
                var move = moves[ready]; moves.RemoveAt(ready);
                EmitMoveRegister(move.Source, move.Destination);
                continue;
            }
            // A register cycle needs one saved value. Stack staging is bounded
            // to that cycle and is removed before calling the managed body.
            var cycle = moves[0]; moves.RemoveAt(0);
            EmitPushRegister(cycle.Source);
            EmitParallelExportMoves(moves);
            EmitPopRegister(cycle.Destination);
        }
    }
}
