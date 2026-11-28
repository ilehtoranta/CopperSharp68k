/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Reflection;
using System.Reflection.Metadata;

namespace CopperSharp.Compiler.Metadata;

internal sealed partial class CompilationModule
{
	private CilTypeLayout GetWordPackedLayout(TypeDefinitionHandle handle, TypeDefinition definition)
	{
		var offsets = new Dictionary<FieldDefinitionHandle, int>();
		int size = 0;
		int alignment = 1;
		bool explicitLayout = (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
		foreach (var fieldHandle in definition.GetFields())
		{
			var field = GetField(fieldHandle);
			if (field.IsStatic)
				continue;

			var (fieldSize, fieldAlignment) = GetWordPackedFieldStorage(field);
			int offset = explicitLayout
				? Reader.GetFieldDefinition(fieldHandle).GetOffset()
				: AlignPackedField(size, fieldAlignment);
			if (offset < 0 || offset % fieldAlignment != 0)
				throw new M68kCompilationException(M68kDiagnosticIds.InvalidMetadata,
					$"Packed field '{field.DisplayName}' has an invalid 68000 offset {offset}.");

			offsets.Add(fieldHandle, offset);
			size = Math.Max(size, checked(offset + fieldSize));
			alignment = Math.Max(alignment, fieldAlignment);
		}

		size = Math.Max(Math.Max(1, definition.GetLayout().Size), AlignPackedField(size, alignment));
		return new CilTypeLayout(handle, GetTypeName(definition), size, 0, offsets, _assemblyName)
		{
			FieldAlignment = alignment,
			IsPackedAggregate = size != 4 || offsets.Count != 1 || offsets.Values.Single() != 0 ||
				!IsTransparentScalarType(definition)
		};
	}

	private (int Size, int Alignment) GetWordPackedFieldStorage(CilField field)
	{
		var type = field.Type;
		if (!type.IsReference && type.IsSupportedScalar && type.Size is 1 or 2 or 4 or 8)
			return (type.Size, Math.Min(2, type.Size));
		if (type.Kind == CilTypeKind.FunctionPointer)
			return (4, 2);
		if (TryGetFixedBufferSize(type, out int bufferSize))
		{
			var target = ResolveRuntimeTypeIdentity(type, field.ModuleName);
			if (target.Handle.Kind == HandleKind.TypeDefinition)
			{
				var owner = GetModule(target.ModuleName);
				var buffer = owner.Reader.GetTypeDefinition((TypeDefinitionHandle)target.Handle);
				var element = buffer.GetFields().Select(owner.GetField).SingleOrDefault(candidate => !candidate.IsStatic);
				if (element?.Type.Size is 1 or 2 or 4 or 8)
					return (bufferSize, Math.Min(2, element.Type.Size));
			}
		}
		if (!type.IsReference &&
			TryGetReferenceFreeStructLayout(type, field.ModuleName, out var layout) &&
			layout.ReferenceBitmap == 0)
			return (layout.Size, Math.Min(2, layout.FieldAlignment));

		throw new M68kCompilationException(M68kDiagnosticIds.UnsupportedSignature,
			$"Packed field '{field.DisplayName}' has unsupported type '{type.DisplayName}'.");
	}

	private static int AlignPackedField(int size, int alignment) =>
		checked((size + alignment - 1) & -alignment);
}
