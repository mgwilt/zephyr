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
                Name: "SequenceEqual" or "StartsWith" or "EndsWith",
                ReturnType.SpecialType: SpecialType.System_Boolean,
                Parameters: [_, { RefKind: RefKind.None } second]
            } ||
            CilImage.MemoryExtensionsInput(method) is not { } input ||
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

        if (ReadSpanInput(ref blob, type) is not { } input)
        {
            return null;
        }

        CilType pattern = type;
        BlobReader start = blob;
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
