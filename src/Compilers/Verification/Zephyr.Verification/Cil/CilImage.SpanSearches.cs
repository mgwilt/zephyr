using System;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

// Only scalar keys or bounds on integral elements. Sequence, comparer and
// SearchValues overloads have different signatures and semantics.
internal readonly record struct SpanSearch(string Name, CilType Input, int Count)
{
    public bool Last => Name.StartsWith("Last", StringComparison.Ordinal);
    public bool Contains => Name.StartsWith("Contains", StringComparison.Ordinal);
    public bool Except => Name.Contains("Except", StringComparison.Ordinal);
    public bool Range => Name.EndsWith("InRange", StringComparison.Ordinal);

    public static bool Matches(string name, int count) => name switch
    {
        "IndexOf" or "LastIndexOf" or "Contains" => count == 1,
        "IndexOfAny" or "LastIndexOfAny" or "ContainsAny" => count is 2 or 3,
        "IndexOfAnyExcept" or "LastIndexOfAnyExcept" or "ContainsAnyExcept" => count is 1 or 2 or 3,
        "IndexOfAnyInRange" or "LastIndexOfAnyInRange" or "ContainsAnyInRange" or
        "IndexOfAnyExceptInRange" or "LastIndexOfAnyExceptInRange" or "ContainsAnyExceptInRange" => count == 2,
        _ => false
    };

    public static SpanSearch? Resolve(IMethodSymbol method)
    {
        if (!Matches(method.Name, method.Parameters.Length - 1) || CilImage.MemoryExtensionsInput(method) is not { } input)
        {
            return null;
        }

        var search = new SpanSearch(method.Name, input, method.Parameters.Length - 1);
        SpecialType result = search.Contains ? SpecialType.System_Boolean : SpecialType.System_Int32;
        if (method.ReturnType.SpecialType != result)
        {
            return null;
        }

        var element = new CilType(input.Element);
        for (int i = 1; i < method.Parameters.Length; i++)
        {
            IParameterSymbol parameter = method.Parameters[i];
            if (parameter.RefKind != RefKind.None || CilImage.ParameterType(parameter.Type) != element)
            {
                return null;
            }
        }

        return search;
    }
}

internal sealed partial class CilImage
{
    public SpanSearch? ResolveSpanSearch(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { EnumName: null } type ||
            FrameworkType(member.Parent, "System") != "MemoryExtensions")
        {
            return null;
        }

        string name = _reader.GetString(member.Name);
        BlobReader blob = _reader.GetBlobReader(member.Signature);
        int count = StaticGenericParameterCount(ref blob) - 1;
        if (!SpanSearch.Matches(name, count))
        {
            return null;
        }

        SignatureTypeCode result = blob.ReadSignatureTypeCode();
        if (ReadSpanInput(ref blob, type) is not { } input)
        {
            return null;
        }

        var search = new SpanSearch(name, input, count);
        if (result != (search.Contains ? SignatureTypeCode.Boolean : SignatureTypeCode.Int32))
        {
            return null;
        }

        for (int i = 0; i < count; i++)
        {
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericMethodParameter || blob.ReadCompressedInteger() != 0)
            {
                return null;
            }
        }

        return blob.RemainingBytes == 0 ? search : null;
    }
}
