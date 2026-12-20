using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    // Stack operations use the storage width, but method identities, locals,
    // buffers and constructed tuple types must retain the declared enum.
    private readonly Dictionary<EntityHandle, CilType> _enums = [];

    public (MethodContract Method, INamedTypeSymbol Type)? MismatchedEnum { get; }

    private static CilType ScalarType(ITypeSymbol symbol)
    {
        string? identity = symbol.TypeKind == TypeKind.Enum
            ? symbol.ContainingAssembly.Identity.GetDisplayName() + "\0" +
                symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
        return new CilType(TypeCode(symbol), EnumName: identity);
    }

    private (MethodContract, INamedTypeSymbol)? BindEnums(MethodContract[] methods, IEnumerable<IAssemblySymbol> references)
    {
        IAssemblySymbol local = methods[0].Symbol.ContainingAssembly;
        var definitions = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (TypeDefinitionHandle handle in _reader.TypeDefinitions)
        {
            TypeDefinition type = _reader.GetTypeDefinition(handle);
            if (type.BaseType.IsNil || FrameworkType(type.BaseType, "System") != "Enum" ||
                (type.Attributes & (TypeAttributes.Sealed | TypeAttributes.Abstract | TypeAttributes.Interface)) !=
                TypeAttributes.Sealed || MetadataName(handle, out _) is not { } name ||
                local.GetTypeByMetadataName(name) is not { EnumUnderlyingType: { } underlying } symbol ||
                !SymbolEqualityComparer.Default.Equals(local, symbol.ContainingAssembly) ||
                !ValidEnum(handle, type, symbol, TypeCode(underlying)))
            {
                continue;
            }

            if (!definitions.Add(symbol))
            {
                throw new BadImageFormatException($"Ambiguous enum definition for {symbol}.");
            }

            _enums.Add(handle, ScalarType(symbol));
        }

        var libraries = references.ToLookup(a => a.Name, StringComparer.Ordinal);
        // Constants in a specification can disappear completely from the
        // emitted CIL. Bind the declarations before looking for TypeRefs,
        // including constants imported from an otherwise unrelated method.
        foreach (MethodContract method in methods)
        {
            foreach (INamedTypeSymbol type in method.ContractEnums)
            {
                IAssemblySymbol owner = type.ContainingAssembly;
                if (SymbolEqualityComparer.Default.Equals(local, owner))
                {
                    if (!definitions.Contains(type))
                    {
                        return (method, type);
                    }
                }
                else if (libraries.Contains(owner.Name) && !libraries[owner.Name].Any(library =>
                    library.Identity.Equals(owner.Identity) &&
                    library.GetTypeByMetadataName(MetadataName(type)) is { EnumUnderlyingType: not null } original &&
                    SymbolEqualityComparer.Default.Equals(original.ContainingAssembly, library) &&
                    MethodContract.EnumDefinition(original) == MethodContract.EnumDefinition(type)))
                {
                    return (method, type);
                }
            }
        }

        if (libraries.Count == 0)
        {
            return null;
        }

        // Reference signatures do not carry the enum storage width. Recover
        // it only from a dependency whose implementation has been checked.
        foreach (TypeReferenceHandle handle in _reader.TypeReferences)
        {
            string? name = MetadataName(handle, out AssemblyReferenceHandle owner);
            if (name == null || owner.IsNil)
            {
                continue;
            }

            AssemblyReference reference = _reader.GetAssemblyReference(owner);
            foreach (IAssemblySymbol library in libraries[_reader.GetString(reference.Name)])
            {
                if (MatchesIdentity(reference, library.Identity) &&
                    library.GetTypeByMetadataName(name) is { EnumUnderlyingType: not null } symbol &&
                    SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, library))
                {
                    _enums.Add(handle, ScalarType(symbol));
                }
            }
        }

        return null;
    }

    private static string MetadataName(INamedTypeSymbol symbol)
    {
        string name = symbol.MetadataName;
        for (INamedTypeSymbol? parent = symbol.ContainingType; parent != null; parent = parent.ContainingType)
        {
            name = parent.MetadataName + "+" + name;
        }

        for (var ns = symbol.ContainingNamespace; !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
        {
            name = ns.MetadataName + "." + name;
        }

        return name;
    }

    // A TypeRef can refer to an enclosing TypeRef. Bound the walk even on
    // malformed metadata and reject names that could alias another nesting.
    private string? MetadataName(EntityHandle handle, out AssemblyReferenceHandle assembly)
    {
        assembly = default;
        string suffix = "";
        for (int depth = 0; depth < 64; depth++)
        {
            StringHandle name;
            StringHandle ns;
            if (handle.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition type = _reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                if (type.GetGenericParameters().Count != 0)
                {
                    return null;
                }

                name = type.Name;
                ns = type.Namespace;
                handle = type.GetDeclaringType();
            }
            else if (handle.Kind == HandleKind.TypeReference)
            {
                TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)handle);
                name = type.Name;
                ns = type.Namespace;
                handle = type.ResolutionScope;
                if (handle.IsNil)
                {
                    return null;
                }
            }
            else
            {
                return null;
            }

            string part = _reader.GetString(name);
            if (part.Length == 0 || part.IndexOfAny(['+', '.', '`']) >= 0)
            {
                return null;
            }

            if (handle.IsNil || handle.Kind == HandleKind.AssemblyReference)
            {
                if (!handle.IsNil)
                {
                    assembly = (AssemblyReferenceHandle)handle;
                }

                string space = _reader.GetString(ns);
                return space.Contains('+') ? null : (space.Length == 0 ? "" : space + ".") + part + suffix;
            }

            if (!ns.IsNil)
            {
                return null;
            }

            suffix = "+" + part + suffix;
        }

        return null;
    }

    // A valid definition has exactly one integral instance field and a
    // matching literal for every named member, including duplicate values.
    private bool ValidEnum(TypeDefinitionHandle handle, TypeDefinition type, INamedTypeSymbol symbol,
        SignatureTypeCode storage)
    {
        var members = symbol.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .ToDictionary(f => f.MetadataName, StringComparer.Ordinal);
        bool hasStorage = false;
        foreach (FieldDefinitionHandle fieldHandle in type.GetFields())
        {
            FieldDefinition field = _reader.GetFieldDefinition(fieldHandle);
            BlobReader signature = _reader.GetBlobReader(field.Signature);
            string name = _reader.GetString(field.Name);
            if (signature.ReadByte() != (byte)SignatureKind.Field)
            {
                return false;
            }

            if (!field.Attributes.HasFlag(FieldAttributes.Static))
            {
                if (hasStorage || name != "value__" || !field.Attributes.HasFlag(FieldAttributes.RTSpecialName) ||
                    signature.ReadSignatureTypeCode() != storage || signature.RemainingBytes != 0)
                {
                    return false;
                }

                hasStorage = true;
                continue;
            }

            if (!members.Remove(name, out var member) || !field.Attributes.HasFlag(FieldAttributes.Literal) ||
                signature.ReadByte() != (byte)SignatureTypeKind.ValueType || signature.ReadTypeHandle() != handle ||
                signature.RemainingBytes != 0 || field.GetDefaultValue().IsNil)
            {
                return false;
            }

            Constant constant = _reader.GetConstant(field.GetDefaultValue());
            BlobReader data = _reader.GetBlobReader(constant.Value);
            if ((byte)constant.TypeCode != (byte)storage ||
                !Equals(data.ReadConstant(constant.TypeCode), member.ConstantValue) || data.RemainingBytes != 0)
            {
                return false;
            }
        }

        return hasStorage && members.Count == 0;
    }

    private CilType? ReadEnum(ref BlobReader blob) =>
        blob.ReadByte() == (byte)SignatureTypeKind.ValueType && _enums.TryGetValue(blob.ReadTypeHandle(), out var type)
            ? type : null;
}
