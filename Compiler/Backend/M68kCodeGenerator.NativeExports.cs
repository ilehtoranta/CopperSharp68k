using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Backend;

internal sealed partial class M68kCodeGenerator
{
    private readonly HashSet<string> _directScalarExports = new(StringComparer.Ordinal);
    private readonly HashSet<CilMethodIdentity> _directIntegerResultTests = [];
    private readonly HashSet<CilMethodIdentity> _directPackedConditionCodes = [];

    private bool HasNativeReturnConditionCodes(CilMethod method) =>
        _directIntegerResultTests.Contains(method.Identity) || _directPackedConditionCodes.Contains(method.Identity);

    private const M68kConditionCodeSet IntegerResultConditions =
        M68kConditionCodeSet.Negative | M68kConditionCodeSet.Zero |
        M68kConditionCodeSet.Overflow | M68kConditionCodeSet.Carry;

    private static string ExportBodyLabel(CilExport export) =>
        export.HunkResidentSegment ? $"resident-segment-body:{export.Name}" : ExportLabel(export.Name);

    private void EmitHunkResidentSegment(CilExport export)
    {
        if (_request.OutputFormat != M68kOutputFormat.Hunk)
            throw new M68kCompilationException(M68kDiagnosticIds.UnsupportedSignature,
                "Linked DOS resident segments require HUNK output.", export.Method.DisplayName);

        _assembler.AlignWord();
        var header = $"resident-segment-header:{export.Name}";
        _assembler.Mark(header);
        _assembler.RequestLongAlignment(header);
        _assembler.EmitLong(16); // Header, absolute JMP and padding.
        _assembler.EmitLong(0); // No next segment.
        _assembler.Mark(ExportLabel(export.Name));
        _assembler.EmitWord(0x4EF9); // JMP abs.l
        _assembler.EmitAddress(ExportBodyLabel(export));
        _assembler.EmitWord(0x4E71); // Pad to a longword.
    }

    private bool CanUseScalarExportBody(CilExport export, bool initializesPlatformBase)
        => !initializesPlatformBase && !UsesResidentInvocationContext && !_usesExceptionRuntime &&
            _request.ExceptionMode == M68kExceptionMode.Yolo && _memoryManagement == M68kMemoryManagement.None &&
            !export.Method.Signature.Header.IsInstance && !_rootOnlyMethods.Contains(export.Method.Identity) &&
            !_foldedMethodAliases.ContainsKey(export.Method.Identity) &&
            (!Is64BitScalar(export.Method.Signature.ReturnType) || export.PackedConditionCodes);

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
            if (export.TestIntegerResult) _directIntegerResultTests.Add(export.Method.Identity);
            if (export.PackedConditionCodes) _directPackedConditionCodes.Add(export.Method.Identity);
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

        const int stride = M68kExportAttribute.LibraryVectorEntrySize;
        const int guardSize = 12;
        var slots = export.LibraryVectorCount;
        var guarded = export.LibraryVectorDivideTrapMask;
        var guardBytes = System.Numerics.BitOperations.PopCount(guarded) * guardSize;
        var prefixBytes = slots > 31 || guardBytes != 0 ? 4 : 0;
        _assembler.AlignWord();
        var guardOffset = 0;
        for (var slot = 1; slot <= slots; slot++)
        {
            if ((guarded & (1UL << slot)) == 0) continue;
            // Test before saving the register frame or pushing a slot address.
            // A resumed hardware trap continues through the regular dispatcher.
            _assembler.EmitWord(0x4A81); // TST.L D1
            _assembler.EmitWord(0x6602); // BNE.S past the divide
            _assembler.EmitWord(0x80C1); // DIVU.W D1,D0
            _assembler.EmitWord(0x6100); // BSR.W to the prefix branch
            _assembler.EmitWord((ushort)(guardBytes - guardOffset - 8));
            _assembler.EmitWord((ushort)slot);
            guardOffset += guardSize;
        }
        if (prefixBytes != 0)
        {
            _assembler.EmitWord(0x6000); // BRA.W over the table to the shared frame adapter
            _assembler.EmitWord((ushort)(slots * stride + 2));
        }

        _assembler.Mark(ExportLabel(export.Name));
        guardOffset = 0;
        for (var slot = 1; slot <= slots; slot++)
        {
            var bit = 1UL << slot;
            var slotOffset = (slot - 1) * stride;
            if ((guarded & bit) != 0)
            {
                // Branch without pushing a slot address so vector 5 sees the caller's stack.
                _assembler.EmitWord(0x6000);
                _assembler.EmitWord(unchecked((ushort)(guardOffset - guardBytes - prefixBytes - slotOffset - 2)));
                guardOffset += guardSize;
            }
            else if ((export.LibraryVectorMask & bit) != 0)
            {
                // BSR.S puts the address of the slot word above the caller's return address.
                var target = slots > 31 && slot <= slots / 2 ? -prefixBytes : slots * stride;
                _assembler.EmitWord((ushort)(0x6100 | unchecked((byte)(target - slotOffset - 2))));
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
        EmitPackedExportConditionCodes(export);
        EmitPopRegisters(savedRegisters);
        EmitExportReturn(export);
        return true;
    }

    private void EmitExportReturn(CilExport export)
    {
        if (!export.TestIntegerResult && !export.PackedConditionCodes)
        {
            _assembler.EmitWord(0x4E75); // RTS
            return;
        }

        if (export.TestIntegerResult)
            _assembler.EmitWord((ushort)(0x4A80 | (int)export.ReturnRegister)); // TST.L Dn
        var offset = _assembler.Offset;
        _assembler.EmitWord(0x4E75); // RTS
        var saved = export.PreserveScratchRegisters ? 0x00FF : 0x00FC;
        _assembler.SetInstructionEffects(offset, new M68kInstructionEffects(
            (ushort)(saved | (1 << (int)export.ReturnRegister)), 0, (ushort)saved, 0x0080,
            export.PackedConditionCodes ? M68kConditionCodeSet.All : IntegerResultConditions, M68kConditionCodeSet.None,
            M68kMemorySet.Stack, M68kMemorySet.None, 4, true, false));
    }

    private void EmitPackedExportConditionCodes(CilExport export)
    {
        // A preserving adapter restores the three scratch registers with MOVEM after the write.
        if (export.PackedConditionCodes) _assembler.EmitWord(0x44C1); // MOVE.W D1,CCR
    }

    private void EmitParallelExportMoves(List<(M68kRegister Source, M68kRegister Destination)> moves)
    {
        if (moves.Count == 0) return;
        var copies = moves.Select(m => new M68kParallelCopy(
            M68kStorageLocation.Register(m.Destination),
            M68kStorageLocation.Register(m.Source)));
        foreach (var copy in M68kParallelCopyResolver.Resolve(copies, M68kStorageLocation.Temporary(), _request.Cpu))
        {
            if (copy.Exchange) _assembler.EmitWord(copy.ExchangeOpcode());
            else if (copy.Destination.Kind == M68kStorageKind.Temporary)
                EmitPushRegister((M68kRegister)copy.Source.Index);
            else if (copy.Source.Kind == M68kStorageKind.Temporary)
                EmitPopRegister((M68kRegister)copy.Destination.Index);
            else EmitMoveRegister((M68kRegister)copy.Source.Index, (M68kRegister)copy.Destination.Index);
        }
    }
}
