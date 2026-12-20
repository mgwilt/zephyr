using System;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    public string ReadLiteral(int token)
    {
        if ((uint)token >> 24 != 0x70)
        {
            throw new BadImageFormatException("Expected a user string token.");
        }

        return _reader.GetUserString(MetadataTokens.UserStringHandle(token & 0x00ffffff));
    }

    public (string Type, int Arity)? ResolveExceptionConstructor(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (member.Parent.Kind != HandleKind.TypeReference || !_reader.StringComparer.Equals(member.Name, ".ctor"))
        {
            return null;
        }

        TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)member.Parent);
        string name = _reader.GetString(type.Name);
        string space = _reader.GetString(type.Namespace);
        if (!name.EndsWith("Exception", StringComparison.Ordinal) ||
            type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
            _reader.GetString(_reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)
                is not ("System.Runtime" or "System.Private.CoreLib" or "System.Memory"))
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        if (signature.ReadSignatureHeader().RawValue != (byte)SignatureAttributes.Instance ||
            signature.ReadCompressedInteger() is not (>= 0 and <= 2 and var arity) ||
            signature.ReadSignatureTypeCode() != SignatureTypeCode.Void)
        {
            return null;
        }

        for (int i = 0; i < arity; i++)
        {
            if (signature.ReadSignatureTypeCode() != SignatureTypeCode.String)
            {
                return null;
            }
        }

        return signature.RemainingBytes == 0 ? (space + "." + name, arity) : null;
    }
}
