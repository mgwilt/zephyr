using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal readonly record struct ArraySpan(CilType Result, CilType? Start, bool HasCount)
{
    public static ArraySpan? Resolve(IMethodSymbol method)
    {
        if (method is not
            {
                IsStatic: true, Name: "AsSpan", Arity: 1, RefKind: RefKind.None,
                Parameters.Length: >= 1 and <= 3
            } ||
            !MethodContract.IsFrameworkType(method.ContainingType) ||
            method.ContainingType.ToDisplayString() != "System.MemoryExtensions" ||
            CilImage.ParameterType(method.ReturnType) is not { Kind: CilKind.Span, Element: not SignatureTypeCode.Boolean } result ||
            CilImage.ParameterType(method.Parameters[0].Type) != (result with { Kind = CilKind.Array }))
        {
            return null;
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None)
            {
                return null;
            }
        }

        return method.Parameters.Length switch
        {
            1 => new ArraySpan(result, null, false),
            2 when BoundMember.LocalType(method.Parameters[1].Type) is { } start &&
                (start.IsBound || start == BoundMember.Int32) => new ArraySpan(result, start, false),
            3 when method.Parameters[1].Type.SpecialType == SpecialType.System_Int32 &&
                method.Parameters[2].Type.SpecialType == SpecialType.System_Int32 => new ArraySpan(result, BoundMember.Int32, true),
            _ => null
        };
    }
}

// Use a closed set of framework signatures on both sides of translation.
// The operand stack must also distinguish a value, its address and an Int32.
internal readonly record struct BoundMember(
    CilType Owner, string Name, bool Instance, CilType Result, CilType? First = null, CilType? Second = null)
{
    public static readonly CilType Index = new(default, CilKind.Index);
    public static readonly CilType Range = new(default, CilKind.Range);
    public static readonly CilType Int32 = new(SignatureTypeCode.Int32);
    private static readonly CilType s_boolean = new(SignatureTypeCode.Boolean);
    private static readonly CilType s_void = new(SignatureTypeCode.Void);
    private static readonly CilType s_pair = new(default, CilKind.Tuple, new CilTupleShape().Append(Int32).Append(Int32));

    private static readonly ImmutableArray<BoundMember> s_members =
    [
        new(Index, ".ctor", true, s_void, Int32, s_boolean),
        new(Index, "op_Implicit", false, Index, Int32),
        new(Index, "FromStart", false, Index, Int32),
        new(Index, "FromEnd", false, Index, Int32),
        new(Index, "get_Start", false, Index),
        new(Index, "get_End", false, Index),
        new(Index, "get_IsFromEnd", true, s_boolean),
        new(Index, "get_Value", true, Int32),
        new(Index, "GetOffset", true, Int32, Int32),
        new(Range, ".ctor", true, s_void, Index, Index),
        new(Range, "get_All", false, Range),
        new(Range, "StartAt", false, Range, Index),
        new(Range, "EndAt", false, Range, Index),
        new(Range, "get_Start", true, Index),
        new(Range, "get_End", true, Index),
        new(Range, "GetOffsetAndLength", true, s_pair, Int32)
    ];

    public static CilType? Type(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Arity: 0, Name: "Index" or "Range", ContainingType: null } &&
        type.ContainingNamespace.ToDisplayString() == "System" && MethodContract.IsFrameworkType(type)
            ? type.Name == "Index" ? Index : Range
            : null;

    public static CilType? LocalType(ITypeSymbol type) => Type(type) ?? CilImage.ParameterType(type);

    public static BoundMember? Resolve(IMethodSymbol method)
    {
        if (Type(method.ContainingType) is not { } owner || method.IsGenericMethod || method.RefKind != RefKind.None ||
            method.Parameters.Length > 2 || (method.ReturnsVoid ? s_void : LocalType(method.ReturnType)) is not { } result)
        {
            return null;
        }

        CilType? first = null;
        CilType? second = null;
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None || LocalType(parameter.Type) is not { } type)
            {
                return null;
            }

            if (parameter.Ordinal == 0)
            {
                first = type;
            }
            else
            {
                second = type;
            }
        }

        return new BoundMember(owner, method.MetadataName, !method.IsStatic, result, first, second).Supported();
    }

    public BoundMember? Supported() => s_members.Contains(this) ? this : null;
}

internal sealed partial class CilImage
{
    // Match the substituted array element and the return type separately.
    // A method with the same name on a source-defined type is not an intrinsic.
    public ArraySpan? ResolveArraySpan(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { } type ||
            FrameworkType(member.Parent, "System") != "MemoryExtensions" ||
            !_reader.StringComparer.Equals(member.Name, "AsSpan"))
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(member.Signature);
        if (blob.ReadSignatureHeader().RawValue != (byte)SignatureAttributes.Generic || blob.ReadCompressedInteger() != 1)
        {
            return null;
        }

        int count = blob.ReadCompressedInteger();
        if (count is < 1 or > 3 ||
            !SpanOfMethodParameter(ref blob, "Span`1") || !ArrayOfMethodParameter(ref blob))
        {
            return null;
        }

        CilType? start = null;
        if (count > 1)
        {
            start = ReadType(ref blob);
            if (start != BoundMember.Int32 && (count == 3 || start is not { IsBound: true }))
            {
                return null;
            }
        }

        if (count == 3 && blob.ReadSignatureTypeCode() != SignatureTypeCode.Int32)
        {
            return null;
        }

        return blob.RemainingBytes == 0 ? new ArraySpan(type with { Kind = CilKind.Span }, start, count == 3) : null;
    }

    // Roslyn lowers an array range to RuntimeHelpers.GetSubArray<T>.
    // Both the result and the first parameter must be exactly !!0[].
    public CilType? ResolveArrayRange(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { } element ||
            FrameworkType(member.Parent, "System.Runtime.CompilerServices") != "RuntimeHelpers" ||
            !_reader.StringComparer.Equals(member.Name, "GetSubArray"))
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return StaticGeneric(ref signature, 2) && ArrayOfMethodParameter(ref signature) &&
            ArrayOfMethodParameter(ref signature) && signature.ReadByte() == (byte)SignatureTypeKind.ValueType &&
            BoundType(signature.ReadTypeHandle()) == BoundMember.Range && signature.RemainingBytes == 0
            ? element with { Kind = CilKind.Array } : null;
    }

    private static bool ArrayOfMethodParameter(ref BlobReader signature) =>
        signature.ReadSignatureTypeCode() == SignatureTypeCode.SZArray &&
        signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericMethodParameter && signature.ReadCompressedInteger() == 0;

    public CilType? BoundType(int token) => BoundType(MetadataTokens.EntityHandle(token));

    private CilType? BoundType(EntityHandle handle) => FrameworkType(handle, "System") switch
    {
        "Index" => BoundMember.Index,
        "Range" => BoundMember.Range,
        _ => null
    };

    public BoundMember? ResolveBoundMember(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (BoundType(member.Parent) is not { } owner)
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(member.Signature);
        SignatureHeader header = blob.ReadSignatureHeader();
        int count = blob.ReadCompressedInteger();
        if (header.RawValue is not (0 or (byte)SignatureAttributes.Instance) || count is < 0 or > 2)
        {
            return null;
        }

        CilType? result = ReadType(ref blob, allowVoid: true);
        CilType? first = count > 0 ? ReadType(ref blob) : null;
        CilType? second = count > 1 ? ReadType(ref blob) : null;
        if (result == null || count > 0 && first == null || count > 1 && second == null || blob.RemainingBytes != 0)
        {
            return null;
        }

        return new BoundMember(owner, _reader.GetString(member.Name), header.IsInstance, result.Value, first, second).Supported();
    }
}
