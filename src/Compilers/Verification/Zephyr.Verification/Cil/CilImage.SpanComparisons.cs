using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

// Match the two-argument, comparer-free overloads on both sides of
// translation. The single-element overloads use T instead of a span.
internal readonly record struct SpanComparison(string Name, CilType Input, CilType Pattern)
{
    public static SpanComparison? Resolve(IMethodSymbol method)
    {
        if (method is not
            {
                IsStatic: true, Arity: 1, RefKind: RefKind.None, ReturnType.SpecialType: SpecialType.System_Boolean,
                Name: "SequenceEqual" or "StartsWith" or "EndsWith",
                Parameters: [{ RefKind: RefKind.None } first, { RefKind: RefKind.None } second]
            } ||
            !MethodContract.IsFrameworkType(method.ContainingType) ||
            method.ContainingType.ToDisplayString() != "System.MemoryExtensions" ||
            CilImage.ParameterType(first.Type) is not { IsSpan: true, EnumName: null, Element: not SignatureTypeCode.Boolean } input ||
            CilImage.ParameterType(second.Type) is not { } pattern)
        {
            return null;
        }

        return pattern == (input with { Kind = CilKind.ReadOnlySpan }) ||
            method.Name != "SequenceEqual" && pattern == (input with { Kind = CilKind.Scalar })
            ? new SpanComparison(method.Name, input, pattern) : null;
    }
}

internal sealed partial class CilImage
{
    public SpanComparison? ResolveSpanComparison(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { EnumName: null } type ||
            FrameworkType(member.Parent, "System") != "MemoryExtensions")
        {
            return null;
        }

        string name = _reader.GetString(member.Name);
        BlobReader blob = _reader.GetBlobReader(member.Signature);
        if (name is not ("SequenceEqual" or "StartsWith" or "EndsWith") ||
            !StaticGeneric(ref blob, 2) || blob.ReadSignatureTypeCode() != SignatureTypeCode.Boolean)
        {
            return null;
        }

        CilType input = type;
        BlobReader start = blob;
        if (!ReadOnlySpanOfMethodParameter(ref blob))
        {
            blob = start;
            if (!SpanOfMethodParameter(ref blob, "Span`1"))
            {
                return null;
            }

            input = type with { Kind = CilKind.Span };
        }

        CilType pattern = type;
        start = blob;
        if (!ReadOnlySpanOfMethodParameter(ref blob))
        {
            blob = start;
            if (name == "SequenceEqual" || blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericMethodParameter ||
                blob.ReadCompressedInteger() != 0)
            {
                return null;
            }

            pattern = type with { Kind = CilKind.Scalar };
        }

        return blob.RemainingBytes == 0 ? new SpanComparison(name, input, pattern) : null;
    }
}
