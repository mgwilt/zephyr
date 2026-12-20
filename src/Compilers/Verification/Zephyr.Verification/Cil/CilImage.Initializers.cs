using System;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Zephyr.Verification;

internal sealed record CilData(int Address, ImmutableArray<byte> Bytes)
{
    // A UTF-8 literal includes exactly one compiler-added zero outside
    // the span. Preserve all in-band zeros, including a final explicit NUL.
    public CilData LiteralBytes(CilType type, uint length) =>
        type == new CilType(SignatureTypeCode.Byte, CilKind.ReadOnlySpan) &&
        length == Bytes.Length - 1 && Bytes[^1] == 0 ? this with { Bytes = Bytes[..^1] } : this;
}

internal sealed partial class CilImage
{
    public CilType? LocalBufferType(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.TypeSpecification)
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        return ReadType(ref blob) is { } type && (type.IsSpan || type.Kind == CilKind.InlineArray) &&
            blob.RemainingBytes == 0 ? type : null;
    }

    // Only static, read-only compiler data with an exact size and an RVA can
    // supply the bytes of a C# stack or array initializer. Never load the assembly.
    public CilData ReadData(int token, MethodContract method)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.FieldDefinition || !BitConverter.IsLittleEndian)
        {
            throw Unsupported(method, "Expected a little-endian initializer field.");
        }

        FieldDefinition field = _reader.GetFieldDefinition((FieldDefinitionHandle)handle);
        const FieldAttributes Required = FieldAttributes.Static | FieldAttributes.HasFieldRVA | FieldAttributes.InitOnly;
        TypeDefinition owner = _reader.GetTypeDefinition(field.GetDeclaringType());
        BlobReader blob = _reader.GetBlobReader(field.Signature);
        if ((field.Attributes & Required) != Required ||
            !_reader.StringComparer.Equals(owner.Name, "<PrivateImplementationDetails>") ||
            blob.ReadSignatureHeader().Kind != SignatureKind.Field)
        {
            throw Unsupported(method, "Expected a static readonly compiler data field.");
        }

        int size = blob.ReadByte() switch
        {
            (byte)SignatureTypeCode.Byte => 1,
            (byte)SignatureTypeCode.Int16 => 2,
            (byte)SignatureTypeCode.Int32 => 4,
            (byte)SignatureTypeCode.Int64 => 8,
            0x11 => ExplicitSize(blob.ReadTypeHandle()), // ELEMENT_TYPE_VALUETYPE
            _ => 0
        };

        int address = field.GetRelativeVirtualAddress();
        if (blob.RemainingBytes != 0 || size <= 0 || address <= 0 || _pe.GetSectionData(address).Length < size)
        {
            throw Unsupported(method, "Invalid initializer size or field address.");
        }

        return new CilData(address, _pe.GetSectionData(address).GetContent(0, size));
    }

    private int ExplicitSize(EntityHandle handle)
    {
        if (handle.Kind != HandleKind.TypeDefinition)
        {
            return 0;
        }

        TypeDefinition type = _reader.GetTypeDefinition((TypeDefinitionHandle)handle);
        return (type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout &&
            type.GetFields().Count == 0 && FrameworkType(type.BaseType, "System") == "ValueType"
            ? type.GetLayout().Size : 0;
    }

    // Resolve the full signature of RuntimeHelpers.CreateSpan<T>(RuntimeFieldHandle),
    // including the generic substitution in the returned ReadOnlySpan<T>.
    public CilType? ResolveCreateSpan(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { } span ||
            FrameworkType(member.Parent, "System.Runtime.CompilerServices") != "RuntimeHelpers" ||
            !_reader.StringComparer.Equals(member.Name, "CreateSpan"))
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return StaticGeneric(ref signature, 1) && ReadOnlySpanOfMethodParameter(ref signature) &&
            signature.ReadByte() == (byte)SignatureTypeKind.ValueType &&
            FrameworkType(signature.ReadTypeHandle(), "System") == "RuntimeFieldHandle" && signature.RemainingBytes == 0
            ? span : null;
    }

    private CilType? ReadSpanMethod(int token, out MemberReference member)
    {
        member = default;
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MethodSpecification)
        {
            return null;
        }

        MethodSpecification method = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
        BlobReader args = _reader.GetBlobReader(method.Signature);
        if (method.Method.Kind != HandleKind.MemberReference ||
            args.ReadSignatureHeader().RawValue != (byte)SignatureKind.MethodSpecification || args.ReadCompressedInteger() != 1 ||
            ReadElement(ref args, null) is not { } element || element.Element == SignatureTypeCode.Boolean || args.RemainingBytes != 0)
        {
            return null;
        }

        member = _reader.GetMemberReference((MemberReferenceHandle)method.Method);
        return element with { Kind = CilKind.ReadOnlySpan };
    }

    private static bool StaticGeneric(ref BlobReader signature, int parameters) =>
        signature.ReadSignatureHeader().RawValue == (byte)SignatureAttributes.Generic &&
        signature.ReadCompressedInteger() == 1 && signature.ReadCompressedInteger() == parameters;

    private bool ReadOnlySpanOfMethodParameter(ref BlobReader signature) =>
        SpanOfMethodParameter(ref signature, "ReadOnlySpan`1");

    private bool SpanOfMethodParameter(ref BlobReader signature, string name, int parameter = 0) =>
        signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance &&
        signature.ReadByte() == (byte)SignatureTypeKind.ValueType &&
        FrameworkType(signature.ReadTypeHandle(), "System") == name &&
        signature.ReadCompressedInteger() == 1 && signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericMethodParameter &&
        signature.ReadCompressedInteger() == parameter;
}
