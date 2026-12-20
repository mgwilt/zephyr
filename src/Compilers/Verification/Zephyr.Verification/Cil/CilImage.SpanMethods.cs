using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    // Only a by-value Span<T> or ReadOnlySpan<T> of primitive integral
    // elements can use the framework's built-in equality semantics.
    public static CilType? MemoryExtensionsInput(IMethodSymbol method) =>
        method is { IsStatic: true, Arity: 1, RefKind: RefKind.None, Parameters: [{ RefKind: RefKind.None } span, ..] } &&
        MethodContract.IsFrameworkType(method.ContainingType) &&
        method.ContainingType.ToDisplayString() == "System.MemoryExtensions" &&
        ParameterType(span.Type) is { IsSpan: true, EnumName: null, Element: not SignatureTypeCode.Boolean } input
            ? input : null;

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

    private static int StaticGenericParameterCount(ref BlobReader signature) =>
        signature.ReadSignatureHeader().RawValue == (byte)SignatureAttributes.Generic &&
        signature.ReadCompressedInteger() == 1 ? signature.ReadCompressedInteger() : -1;

    private static bool StaticGeneric(ref BlobReader signature, int parameters) =>
        StaticGenericParameterCount(ref signature) == parameters;

    private CilType? ReadSpanInput(ref BlobReader signature, CilType type)
    {
        BlobReader start = signature;
        if (ReadOnlySpanOfMethodParameter(ref signature))
        {
            return type;
        }

        signature = start;
        return SpanOfMethodParameter(ref signature, "Span`1") ? type with { Kind = CilKind.Span } : null;
    }

    private bool ReadOnlySpanOfMethodParameter(ref BlobReader signature) =>
        SpanOfMethodParameter(ref signature, "ReadOnlySpan`1");

    private bool SpanOfMethodParameter(ref BlobReader signature, string name, int parameter = 0) =>
        signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance &&
        signature.ReadByte() == (byte)SignatureTypeKind.ValueType &&
        FrameworkType(signature.ReadTypeHandle(), "System") == name &&
        signature.ReadCompressedInteger() == 1 && signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericMethodParameter &&
        signature.ReadCompressedInteger() == parameter;
}
