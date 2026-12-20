using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal enum RecordOperation { Construct, Get, Init, Deconstruct, EqualsValue, Equal, NotEqual }
internal readonly record struct RecordMember(CilType Owner, RecordOperation Operation, int Index = -1);

internal sealed partial class CilImage
{
    private readonly Dictionary<EntityHandle, CilType> _records = [];
    private readonly Dictionary<EntityHandle, RecordMember> _recordMethods = [];

    public (MethodContract Method, INamedTypeSymbol Type)? MismatchedRecord { get; }

    public RecordMember? ResolveRecordMember(int token) =>
        _recordMethods.TryGetValue(MetadataTokens.EntityHandle(token), out RecordMember member) ? member : null;

    private sealed record RecordType(EntityHandle Handle, CilType Type, ProductShape Shape)
    {
        public int Count => Shape.Fields.Length;
        public CilType Field(int i) => ScalarType(Shape.Fields[i].Type);
    }

    // A record's generated methods are outside the set of annotated methods.
    // Check their signatures, layout and actual bodies before summarizing
    // any call to them. No user-supplied constructor or accessor is executed.
    private (MethodContract, INamedTypeSymbol)? BindRecords(MethodContract[] methods)
    {
        var used = new Dictionary<INamedTypeSymbol, MethodContract>(SymbolEqualityComparer.Default);
        foreach (MethodContract method in methods)
        {
            foreach (INamedTypeSymbol type in method.UsedRecords)
            {
                used.TryAdd(type, method);
            }
        }

        if (used.Count == 0)
        {
            return null;
        }

        IAssemblySymbol local = methods[0].Symbol.ContainingAssembly;
        var definitions = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (TypeDefinitionHandle handle in _reader.TypeDefinitions)
        {
            if (MetadataName(handle, out _) is not { } name ||
                local.GetTypeByMetadataName(name) is not { } type || !used.TryGetValue(type, out MethodContract? owner))
            {
                continue;
            }

            var record = new RecordType(handle, ParameterType(type)!.Value, ProductShape.Get(type)!);
            if (!definitions.Add(type) || !ValidateRecord(record, _reader.GetTypeDefinition(handle)))
            {
                return (owner, type);
            }

            _records.Add(handle, record.Type);
        }

        foreach ((INamedTypeSymbol type, MethodContract method) in used)
        {
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, local) && !definitions.Contains(type))
            {
                return (method, type);
            }
        }

        // The graph verifier has already matched every imported record to
        // the checked implementation of its declaring assembly. A type used
        // only in an erased clause need not produce a TypeRef in this image.
        var imported = used.Keys.Where(type => !definitions.Contains(type)).ToLookup(MetadataName, StringComparer.Ordinal);
        if (imported.Count != 0)
        {
            BindRecordReferences(imported);
        }

        return null;
    }

    private void BindRecordReferences(ILookup<string, INamedTypeSymbol> imported)
    {
        var owners = new Dictionary<EntityHandle, RecordType>();
        foreach (TypeReferenceHandle handle in _reader.TypeReferences)
        {
            if (MetadataName(handle, out AssemblyReferenceHandle reference) is not { } name || reference.IsNil)
            {
                continue;
            }

            foreach (var type in imported[name])
            {
                if (MatchesIdentity(_reader.GetAssemblyReference(reference), type.ContainingAssembly.Identity))
                {
                    var owner = new RecordType(handle, ParameterType(type)!.Value, ProductShape.Get(type)!);
                    if (!owners.TryAdd(handle, owner))
                    {
                        throw new BadImageFormatException($"Ambiguous record reference to {name}.");
                    }

                    _records.Add(handle, owner.Type);
                }
            }
        }

        foreach (MemberReferenceHandle handle in _reader.MemberReferences)
        {
            MemberReference member = _reader.GetMemberReference(handle);
            if (owners.TryGetValue(member.Parent, out RecordType? owner) && member.GetKind() == MemberReferenceKind.Method &&
                RecordSignature(owner, member.Name, member.Signature) is { } target)
            {
                _recordMethods.Add(handle, target);
            }
        }
    }

    private bool ValidateRecord(RecordType owner, TypeDefinition type)
    {
        const TypeAttributes Mask = TypeAttributes.Sealed | TypeAttributes.LayoutMask | TypeAttributes.Interface |
            TypeAttributes.Abstract;
        if (type.BaseType.IsNil || FrameworkType(type.BaseType, "System") != "ValueType" ||
            (type.Attributes & Mask) != (TypeAttributes.Sealed | TypeAttributes.SequentialLayout) ||
            !type.GetLayout().IsDefault || type.GetFields().Count != owner.Count || type.GetProperties().Count != owner.Count)
        {
            return false;
        }

        FieldDefinitionHandle[] fields = [.. type.GetFields()];
        for (int i = 0; i < fields.Length; i++)
        {
            FieldDefinition field = _reader.GetFieldDefinition(fields[i]);
            BlobReader signature = _reader.GetBlobReader(field.Signature);
            if (field.Attributes != (FieldAttributes.Private | FieldAttributes.InitOnly) ||
                !_reader.StringComparer.Equals(field.Name, $"<{owner.Shape.Fields[i].Name}>k__BackingField") ||
                signature.ReadByte() != (byte)SignatureKind.Field || ReadElement(ref signature, null) != owner.Field(i) ||
                signature.RemainingBytes != 0)
            {
                return false;
            }
        }

        var members = new Dictionary<RecordMember, MethodDefinitionHandle>();
        foreach (MethodDefinitionHandle handle in type.GetMethods())
        {
            MethodDefinition method = _reader.GetMethodDefinition(handle);
            if (RecordSignature(owner, method.Name, method.Signature) is not { } member)
            {
                continue;
            }

            const MethodAttributes Invalid = MethodAttributes.Abstract | MethodAttributes.PinvokeImpl;
            bool isStatic = member.Operation is RecordOperation.Equal or RecordOperation.NotEqual;
            if ((method.Attributes & (MethodAttributes.MemberAccessMask | Invalid)) != MethodAttributes.Public ||
                method.Attributes.HasFlag(MethodAttributes.Static) != isStatic ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                !members.TryAdd(member, handle))
            {
                return false;
            }
        }

        if (members.Count != 2 * owner.Count + 5)
        {
            return false;
        }

        int index = 0;
        foreach (PropertyDefinitionHandle handle in type.GetProperties())
        {
            PropertyDefinition property = _reader.GetPropertyDefinition(handle);
            PropertyAccessors accessors = property.GetAccessors();
            BlobReader signature = _reader.GetBlobReader(property.Signature);
            if (!_reader.StringComparer.Equals(property.Name, owner.Shape.Fields[index].Name) ||
                signature.ReadByte() != (0x20 | (byte)SignatureKind.Property) || signature.ReadCompressedInteger() != 0 ||
                ReadElement(ref signature, null) != owner.Field(index) || signature.RemainingBytes != 0 ||
                accessors.Getter != members[new RecordMember(owner.Type, RecordOperation.Get, index)] ||
                accessors.Setter != members[new RecordMember(owner.Type, RecordOperation.Init, index)])
            {
                return false;
            }

            index++;
        }

        foreach ((RecordMember member, MethodDefinitionHandle handle) in members)
        {
            MethodDefinition method = _reader.GetMethodDefinition(handle);
            if (!ValidateRecordBody(owner, method, member, members, fields))
            {
                return false;
            }

            _recordMethods.Add(handle, member);
        }

        return true;
    }

    private RecordMember? RecordSignature(RecordType owner, StringHandle name, BlobHandle signature)
    {
        BlobReader blob = _reader.GetBlobReader(signature);
        byte header = blob.ReadByte();
        int count = blob.ReadCompressedInteger();
        if (header == 0 && count == 2 && blob.ReadSignatureTypeCode() == SignatureTypeCode.Boolean &&
            IsOwner(ref blob, owner) && IsOwner(ref blob, owner) && blob.RemainingBytes == 0)
        {
            return _reader.GetString(name) switch
            {
                "op_Equality" => new RecordMember(owner.Type, RecordOperation.Equal),
                "op_Inequality" => new RecordMember(owner.Type, RecordOperation.NotEqual),
                _ => null
            };
        }

        if (header != 0x20)
        {
            return null;
        }

        if (count == 1 && _reader.StringComparer.Equals(name, "Equals"))
        {
            return blob.ReadSignatureTypeCode() == SignatureTypeCode.Boolean && IsOwner(ref blob, owner) &&
                blob.RemainingBytes == 0 ? new RecordMember(owner.Type, RecordOperation.EqualsValue) : null;
        }

        if (count == owner.Count && (_reader.StringComparer.Equals(name, ".ctor") ||
            _reader.StringComparer.Equals(name, "Deconstruct")))
        {
            bool unpack = _reader.StringComparer.Equals(name, "Deconstruct");
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.Void)
            {
                return null;
            }

            for (int i = 0; i < owner.Count; i++)
            {
                if (unpack && blob.ReadSignatureTypeCode() != SignatureTypeCode.ByReference ||
                    ReadElement(ref blob, null) != owner.Field(i))
                {
                    return null;
                }
            }

            return blob.RemainingBytes == 0 ? new RecordMember(owner.Type,
                unpack ? RecordOperation.Deconstruct : RecordOperation.Construct) : null;
        }

        for (int i = 0; i < owner.Count; i++)
        {
            string field = owner.Shape.Fields[i].Name;
            if (count == 0 && _reader.StringComparer.Equals(name, "get_" + field) &&
                ReadElement(ref blob, null) == owner.Field(i) && blob.RemainingBytes == 0)
            {
                return new RecordMember(owner.Type, RecordOperation.Get, i);
            }

            if (count == 1 && _reader.StringComparer.Equals(name, "set_" + field) &&
                blob.ReadSignatureTypeCode() == SignatureTypeCode.RequiredModifier &&
                FrameworkType(blob.ReadTypeHandle(), "System.Runtime.CompilerServices") == "IsExternalInit" &&
                blob.ReadSignatureTypeCode() == SignatureTypeCode.Void &&
                ReadElement(ref blob, null) == owner.Field(i) && blob.RemainingBytes == 0)
            {
                return new RecordMember(owner.Type, RecordOperation.Init, i);
            }
        }

        return null;

        static bool IsOwner(ref BlobReader reader, RecordType owner) =>
            reader.ReadByte() == (byte)SignatureTypeKind.ValueType && reader.ReadTypeHandle() == owner.Handle;
    }
}
