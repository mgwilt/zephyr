using System;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Zephyr.Verification;

// The packed storage codes serve arithmetic and layout. A sparse chain
// preserves the identity of enum fields for exact signature comparison.
internal sealed record CilEnumField(int Index, string Name, CilEnumField? Previous);

internal readonly record struct CilTupleShape(int Count, ulong Codes, CilEnumField? Enums = null, string? Record = null)
{
    public SignatureTypeCode this[int index] => (uint)index < Count
        ? (SignatureTypeCode)(byte)(Codes >> (8 * index))
        : throw new ArgumentOutOfRangeException(nameof(index));

    public CilTupleShape Append(CilType field) => new(Count + 1, Codes | ((ulong)field.Element << (8 * Count)),
        field.EnumName == null ? Enums : new CilEnumField(Count, field.EnumName, Enums), Record);

    public string? EnumAt(int index)
    {
        for (CilEnumField? field = Enums; field != null; field = field.Previous)
        {
            if (field.Index == index)
            {
                return field.Name;
            }
        }

        return null;
    }
}

internal sealed partial class CilImage
{
    private CilType? ReadTuple(ref BlobReader signature, string name)
    {
        int count = signature.ReadCompressedInteger();
        if (count is < 2 or > 7 || name != $"ValueTuple`{count}")
        {
            return null;
        }

        CilTupleShape shape = default;
        for (int i = 0; i < count; i++)
        {
            if (ReadElement(ref signature, null) is not { } field)
            {
                return null;
            }

            shape = shape.Append(field);
        }

        return new CilType(default, CilKind.Tuple, shape);
    }

    public CilType? TupleType(int token) => TupleType(MetadataTokens.EntityHandle(token));

    private CilType? TupleType(EntityHandle handle)
    {
        if (_records.TryGetValue(handle, out var record))
        {
            return record;
        }

        if (handle.Kind != HandleKind.TypeSpecification)
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        return ReadType(ref blob) is { IsTuple: true } tuple && blob.RemainingBytes == 0 ? tuple : null;
    }

    public (CilType Owner, int Index) ResolveTupleField(int token, MethodContract method)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MemberReference)
        {
            MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
            BlobReader signature = _reader.GetBlobReader(member.Signature);
            if (TupleType(member.Parent) is { Fields.Record: null } owner &&
                signature.ReadByte() == (byte)SignatureKind.Field &&
                signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeParameter)
            {
                int index = signature.ReadCompressedInteger();
                if ((uint)index < owner.Fields.Count && signature.RemainingBytes == 0 &&
                    _reader.StringComparer.Equals(member.Name, $"Item{index + 1}"))
                {
                    return (owner, index);
                }
            }
        }

        throw Unsupported(method, "Expected an instance field of a matching framework value tuple.");
    }

    public CilType? ResolveTupleConstructor(int token)
    {
        if (ResolveRecordMember(token) is { Operation: RecordOperation.Construct } record)
        {
            return record.Owner;
        }

        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (!_reader.StringComparer.Equals(member.Name, ".ctor") || TupleType(member.Parent) is not { Fields.Record: null } owner)
        {
            return null;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        // HASTHIS, default calling convention, no type parameters or sentinel.
        if (signature.ReadByte() != 0x20 || signature.ReadCompressedInteger() != owner.Fields.Count ||
            signature.ReadSignatureTypeCode() != SignatureTypeCode.Void)
        {
            return null;
        }

        for (int i = 0; i < owner.Fields.Count; i++)
        {
            if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeParameter ||
                signature.ReadCompressedInteger() != i)
            {
                return null;
            }
        }

        return signature.RemainingBytes == 0 ? owner : null;
    }
}
