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
