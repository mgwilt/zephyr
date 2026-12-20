using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    // NEWARR carries an element type token, not an array signature. Use
    // the same exact enum identities as parameter and local signatures.
    public CilType? ArrayType(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (_enums.TryGetValue(handle, out CilType item))
        {
            return item with { Kind = CilKind.Array };
        }

        SignatureTypeCode? element = FrameworkType(handle, "System") switch
        {
            "SByte" => SignatureTypeCode.SByte,
            "Byte" => SignatureTypeCode.Byte,
            "Int16" => SignatureTypeCode.Int16,
            "UInt16" => SignatureTypeCode.UInt16,
            "Char" => SignatureTypeCode.Char,
            "Int32" => SignatureTypeCode.Int32,
            "UInt32" => SignatureTypeCode.UInt32,
            "Int64" => SignatureTypeCode.Int64,
            "UInt64" => SignatureTypeCode.UInt64,
            _ => null
        };
        return element is { } type ? new CilType(type, CilKind.Array) : null;
    }

    public CilType? ResolveEmptyArray(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { } item ||
            FrameworkType(member.Parent, "System") != "Array" || !_reader.StringComparer.Equals(member.Name, "Empty"))
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return StaticGeneric(ref signature, 0) && ArrayOfMethodParameter(ref signature) && signature.RemainingBytes == 0
            ? item with { Kind = CilKind.Array } : null;
    }

    public CilType? ResolveEnumerableToArray(int token)
    {
        if (ReadSpanMethod(token, out MemberReference member) is not { } item ||
            FrameworkType(member.Parent, "System.Linq") != "Enumerable" || !_reader.StringComparer.Equals(member.Name, "ToArray"))
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return StaticGeneric(ref signature, 1) && ArrayOfMethodParameter(ref signature) &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance &&
            signature.ReadByte() == (byte)SignatureTypeKind.Class &&
            FrameworkType(signature.ReadTypeHandle(), "System.Collections.Generic") == "IEnumerable`1" &&
            signature.ReadCompressedInteger() == 1 &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericMethodParameter &&
            signature.ReadCompressedInteger() == 0 && signature.RemainingBytes == 0
            ? item with { Kind = CilKind.Array } : null;
    }

    public bool IsInitializeArray(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (FrameworkType(member.Parent, "System.Runtime.CompilerServices") != "RuntimeHelpers" ||
            !_reader.StringComparer.Equals(member.Name, "InitializeArray"))
        {
            return false;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return signature.ReadSignatureHeader().RawValue == 0 && signature.ReadCompressedInteger() == 2 &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.Void &&
            signature.ReadByte() == (byte)SignatureTypeKind.Class &&
            FrameworkType(signature.ReadTypeHandle(), "System") == "Array" &&
            signature.ReadByte() == (byte)SignatureTypeKind.ValueType &&
            FrameworkType(signature.ReadTypeHandle(), "System") == "RuntimeFieldHandle" && signature.RemainingBytes == 0;
    }

    public bool IsArrayMaxLength(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (FrameworkType(member.Parent, "System") != "Array" || !_reader.StringComparer.Equals(member.Name, "get_MaxLength"))
        {
            return false;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return signature.ReadSignatureHeader().RawValue == 0 && signature.ReadCompressedInteger() == 0 &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.Int32 && signature.RemainingBytes == 0;
    }
}
