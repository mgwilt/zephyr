using System.Collections.Generic;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    private bool ValidateRecordBody(RecordType owner, MethodDefinition method, RecordMember member,
        Dictionary<RecordMember, MethodDefinitionHandle> members, FieldDefinitionHandle[] fields)
    {
        MethodBodyBlock body = _pe.GetMethodBody(method.RelativeVirtualAddress);
        if (!body.ExceptionRegions.IsEmpty || !body.LocalSignature.IsNil)
        {
            return false;
        }

        BlobReader il = body.GetILReader();
        switch (member.Operation)
        {
            case RecordOperation.Construct:
                if (!ConstructorParametersMatch(owner, method))
                {
                    return false;
                }

                for (int i = 0; i < fields.Length; i++)
                {
                    if (!Expect(ref il, Ldarg_0) || !Argument(ref il, i + 1) || !Token(ref il, Stfld, fields[i]))
                    {
                        return false;
                    }
                }

                break;
            case RecordOperation.Get:
                if (!Expect(ref il, Ldarg_0) || !Token(ref il, Ldfld, fields[member.Index]))
                {
                    return false;
                }

                break;
            case RecordOperation.Init:
                if (!Expect(ref il, Ldarg_0) || !Expect(ref il, Ldarg_1) || !Token(ref il, Stfld, fields[member.Index]))
                {
                    return false;
                }

                break;
            case RecordOperation.Deconstruct:
                for (int i = 0; i < fields.Length; i++)
                {
                    ILOpCode store = owner.Field(i).Element switch
                    {
                        SignatureTypeCode.Boolean or SignatureTypeCode.SByte or SignatureTypeCode.Byte => Stind_i1,
                        SignatureTypeCode.Char or SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 => Stind_i2,
                        SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 => Stind_i4,
                        _ => Stind_i8
                    };
                    if (!Argument(ref il, i + 1) || !Expect(ref il, Ldarg_0) ||
                        !Token(ref il, Call, members[new RecordMember(owner.Type, RecordOperation.Get, i)]) ||
                        !Expect(ref il, store))
                    {
                        return false;
                    }
                }

                break;
            case RecordOperation.Equal:
                if (!Expect(ref il, Ldarga_s) || il.ReadByte() != 0 || !Expect(ref il, Ldarg_1) ||
                    !Token(ref il, Call, members[new RecordMember(owner.Type, RecordOperation.EqualsValue)]))
                {
                    return false;
                }

                break;
            case RecordOperation.NotEqual:
                if (!Expect(ref il, Ldarg_0) || !Expect(ref il, Ldarg_1) ||
                    !Token(ref il, Call, members[new RecordMember(owner.Type, RecordOperation.Equal)]) ||
                    !Expect(ref il, Ldc_i4_0) || !Expect(ref il, Ceq))
                {
                    return false;
                }

                break;
            case RecordOperation.EqualsValue:
                if (!RecordEquality(ref il, owner, fields))
                {
                    return false;
                }

                break;
            default:
                return false;
        }

        return il.RemainingBytes == 1 && Expect(ref il, Ret);
    }

    private bool ConstructorParametersMatch(RecordType owner, MethodDefinition constructor)
    {
        int index = 0;
        foreach (ParameterHandle handle in constructor.GetParameters())
        {
            Parameter parameter = _reader.GetParameter(handle);
            if (index == owner.Count || parameter.SequenceNumber != index + 1 || parameter.Attributes != 0 ||
                !_reader.StringComparer.Equals(parameter.Name, owner.Shape.Fields[index].Name))
            {
                return false;
            }

            index++;
        }

        return index == owner.Count;
    }

    // Each comparison must visit the corresponding field on both operands,
    // use the framework comparer instantiated with its exact scalar type,
    // and branch only to the common false result. Debug builds share a ret.
    private bool RecordEquality(ref BlobReader il, RecordType owner, FieldDefinitionHandle[] fields)
    {
        int? failed = null;
        for (int i = 0; i < fields.Length; i++)
        {
            if (!Expect(ref il, Call) || !Comparer(il.ReadInt32(), owner.Field(i), getter: true) ||
                !Expect(ref il, Ldarg_0) || !Token(ref il, Ldfld, fields[i]) ||
                !Expect(ref il, Ldarg_1) || !Token(ref il, Ldfld, fields[i]) ||
                !Expect(ref il, Callvirt) || !Comparer(il.ReadInt32(), owner.Field(i), getter: false))
            {
                return false;
            }

            if (i + 1 < fields.Length)
            {
                ILOpCode branch = (ILOpCode)il.ReadByte();
                if (branch is not (Brfalse_s or Brfalse))
                {
                    return false;
                }

                int delta = branch == Brfalse_s ? il.ReadSByte() : il.ReadInt32();
                failed ??= il.Offset + delta;
                if (failed != il.Offset + delta)
                {
                    return false;
                }
            }
        }

        if (failed == null)
        {
            return true;
        }

        ILOpCode success = (ILOpCode)il.ReadByte();
        return (success == Ret || success == Br_s && il.ReadByte() == 1) &&
            failed == il.Offset && Expect(ref il, Ldc_i4_0);
    }

    private bool Comparer(int token, CilType field, bool getter)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference method = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (method.Parent.Kind != HandleKind.TypeSpecification ||
            !_reader.StringComparer.Equals(method.Name, getter ? "get_Default" : "Equals"))
        {
            return false;
        }

        BlobReader type = _reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)method.Parent).Signature);
        if (!ReadComparer(ref type, out var comparer) || ReadElement(ref type, null) != field || type.RemainingBytes != 0)
        {
            return false;
        }

        BlobReader signature = _reader.GetBlobReader(method.Signature);
        if (getter)
        {
            return signature.ReadByte() == 0 && signature.ReadCompressedInteger() == 0 &&
                ReadComparer(ref signature, out var result) && result == comparer &&
                GenericArgument(ref signature) && signature.RemainingBytes == 0;
        }

        return signature.ReadByte() == 0x20 && signature.ReadCompressedInteger() == 2 &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.Boolean && GenericArgument(ref signature) &&
            GenericArgument(ref signature) && signature.RemainingBytes == 0;

        static bool GenericArgument(ref BlobReader reader) =>
            reader.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeParameter && reader.ReadCompressedInteger() == 0;
    }

    private bool ReadComparer(ref BlobReader reader, out EntityHandle handle)
    {
        handle = default;
        if (reader.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance ||
            reader.ReadByte() != (byte)SignatureTypeKind.Class)
        {
            return false;
        }

        handle = reader.ReadTypeHandle();
        if (handle.Kind != HandleKind.TypeReference || reader.ReadCompressedInteger() != 1)
        {
            return false;
        }

        TypeReference reference = _reader.GetTypeReference((TypeReferenceHandle)handle);
        return _reader.StringComparer.Equals(reference.Name, "EqualityComparer`1") &&
            _reader.StringComparer.Equals(reference.Namespace, "System.Collections.Generic") &&
            reference.ResolutionScope.Kind == HandleKind.AssemblyReference &&
            _reader.GetString(_reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name)
                is "System.Collections" or "System.Private.CoreLib" or "System.Runtime";
    }

    private static bool Argument(ref BlobReader il, int index) => index <= 3
        ? Expect(ref il, (ILOpCode)((int)Ldarg_0 + index)) : Expect(ref il, Ldarg_s) && il.ReadByte() == index;

    private static bool Token(ref BlobReader il, ILOpCode code, EntityHandle expected) =>
        Expect(ref il, code) && il.ReadInt32() == MetadataTokens.GetToken(expected);

    private static bool Expect(ref BlobReader il, ILOpCode code) =>
        ((int)code < 256 || il.ReadByte() == 0xfe) && il.ReadByte() == (byte)code;
}
