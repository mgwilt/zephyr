using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal enum BinaryOperation
{
    Read,
    Write,
    TryRead,
    TryWrite,
    Reverse
}

// Match the same closed set of framework signatures independently in the
// source compilation and the target assembly. Keep byte order in the key
// even when a replacement assembly reuses the same member reference token.
internal readonly record struct BinaryPrimitive(BinaryOperation Operation, SignatureTypeCode Type, bool BigEndian)
{
    public bool Writes => Operation is BinaryOperation.Write or BinaryOperation.TryWrite;
    public bool Conditional => Operation is BinaryOperation.TryRead or BinaryOperation.TryWrite;
    public int Size => Type switch
    {
        SignatureTypeCode.Byte or SignatureTypeCode.SByte => 1,
        SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 => 2,
        SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 => 4,
        _ => 8
    };

    public static BinaryPrimitive? Resolve(IMethodSymbol method)
    {
        if (method is not
            {
                IsStatic: true, IsGenericMethod: false, RefKind: RefKind.None,
                Parameters.Length: 1 or 2, ContainingType.Name: "BinaryPrimitives"
            } ||
            !MethodContract.IsFrameworkType(method.ContainingType) ||
            method.ContainingType.ToDisplayString() != "System.Buffers.Binary.BinaryPrimitives" ||
            method.Parameters[0].RefKind != RefKind.None ||
            CilImage.ParameterType(method.ReturnType) is not { } result ||
            CilImage.ParameterType(method.Parameters[0].Type) is not { } first)
        {
            return null;
        }

        CilType? second = null;
        if (method.Parameters is [_, var value])
        {
            if (value.RefKind is not (RefKind.None or RefKind.Out) ||
                CilImage.ParameterType(value.Type) is not { IsScalar: true } argument)
            {
                return null;
            }

            second = value.RefKind == RefKind.Out ? argument with { Kind = CilKind.OutAddress } : argument;
        }

        return Resolve(method.Name, result, first, second);
    }

    public static BinaryPrimitive? Resolve(string name, CilType result, CilType first, CilType? second)
    {
        if (name == "ReverseEndianness" && first == result && second == null && result.IsScalar &&
            result.EnumName == null && result.Element is >= SignatureTypeCode.SByte and <= SignatureTypeCode.UInt64)
        {
            return new BinaryPrimitive(BinaryOperation.Reverse, result.Element, false);
        }

        BinaryOperation operation;
        SignatureTypeCode type;
        if (first == new CilType(SignatureTypeCode.Byte, CilKind.ReadOnlySpan) && second == null &&
            result is { IsScalar: true, EnumName: null })
        {
            operation = BinaryOperation.Read;
            type = result.Element;
        }
        else if (first == new CilType(SignatureTypeCode.Byte, CilKind.ReadOnlySpan) &&
            result == new CilType(SignatureTypeCode.Boolean) &&
            second is { Kind: CilKind.OutAddress, EnumName: null } output)
        {
            operation = BinaryOperation.TryRead;
            type = output.Element;
        }
        else if (first == new CilType(SignatureTypeCode.Byte, CilKind.Span) &&
            second is { IsScalar: true, EnumName: null } input &&
            result is { IsScalar: true, EnumName: null, Element: SignatureTypeCode.Void or SignatureTypeCode.Boolean })
        {
            operation = result.Element == SignatureTypeCode.Void ? BinaryOperation.Write : BinaryOperation.TryWrite;
            type = input.Element;
        }
        else
        {
            return null;
        }

        if (type is < SignatureTypeCode.Int16 or > SignatureTypeCode.UInt64)
        {
            return null;
        }

        if (name == $"{operation}{type}BigEndian")
        {
            return new BinaryPrimitive(operation, type, true);
        }

        return name == $"{operation}{type}LittleEndian" ? new BinaryPrimitive(operation, type, false) : null;
    }
}

internal sealed partial class CilImage
{
    public BinaryPrimitive? ResolveBinaryPrimitive(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (FrameworkType(member.Parent, "System.Buffers.Binary") != "BinaryPrimitives")
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(member.Signature);
        SignatureHeader header = blob.ReadSignatureHeader();
        int count = blob.ReadCompressedInteger();
        if (header.RawValue != 0 || count is not (1 or 2))
        {
            return null;
        }

        var result = new CilType(blob.ReadSignatureTypeCode());
        if (ReadType(ref blob) is not { } first)
        {
            return null;
        }

        CilType? second = null;
        if (count == 2)
        {
            SignatureTypeCode code = blob.ReadSignatureTypeCode();
            second = code == SignatureTypeCode.ByReference
                ? new CilType(blob.ReadSignatureTypeCode(), CilKind.OutAddress)
                : new CilType(code);
        }

        return blob.RemainingBytes == 0
            ? BinaryPrimitive.Resolve(_reader.GetString(member.Name), result, first, second)
            : null;
    }
}
