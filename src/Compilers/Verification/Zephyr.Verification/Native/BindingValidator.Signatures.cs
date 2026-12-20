using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Zephyr.Verification;

internal sealed partial class BindingValidator
{
    private static bool Required(IParameterSymbol parameter) =>
        parameter.RefKind == RefKind.None && !parameter.IsParams && !parameter.IsOptional && parameter.GetAttributes().IsEmpty;

    private static bool MatchesSignature(IMethodSymbol source, IMethodSymbol wrapper) =>
        MatchesType(source.ReturnType, wrapper.ReturnType) && source.Parameters.Length == wrapper.Parameters.Length &&
        wrapper.Parameters.All(p => Required(p) && p.Name == $"arg{p.Ordinal}" &&
            MatchesType(source.Parameters[p.Ordinal].Type, p.Type) &&
            (p.ScopedKind == ScopedKind.ScopedValue) == IsSpan(p.Type));

    private static bool IsSpan(ITypeSymbol type) => type is INamedTypeSymbol { Arity: 1, Name: "Span" or "ReadOnlySpan" } &&
        type.ContainingNamespace.ToDisplayString() == "System" && MethodContract.IsFrameworkType(type);

    // Compare the two declarations across compilations. User-defined types
    // have new identities in the native consumer. Match all observable fields.
    private static bool MatchesType(ITypeSymbol source, ITypeSymbol actual)
    {
        if (source.SpecialType != SpecialType.None)
        {
            return source.SpecialType == actual.SpecialType;
        }

        if (source is not INamedTypeSymbol original || actual is not INamedTypeSymbol bound)
        {
            return false;
        }

        if (IsSpan(original))
        {
            return IsSpan(bound) && original.Name == bound.Name && MatchesType(original.TypeArguments[0], bound.TypeArguments[0]);
        }

        if (original.EnumUnderlyingType is { } storage)
        {
            if (bound.EnumUnderlyingType?.SpecialType != storage.SpecialType ||
                !NamedType(original, bound, "NativeEnums") || HasFlags(original) != HasFlags(bound))
            {
                return false;
            }

            static bool HasFlags(INamedTypeSymbol type) =>
                type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
            static IEnumerable<IFieldSymbol> Members(INamedTypeSymbol type) =>
                type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue);
            return Members(original).Count() == Members(bound).Count() && Members(original).All(f =>
                bound.GetMembers(f.Name) is [IFieldSymbol { HasConstantValue: true } member] &&
                Equals(f.ConstantValue, member.ConstantValue));
        }

        return ProductShape.Get(source) is { } expected && ProductShape.Get(actual) is { } shape &&
            expected.IsRecord == shape.IsRecord && (!shape.IsRecord || NamedType(original, bound, "NativeRecords")) &&
            expected.Fields.Length == shape.Fields.Length && expected.Fields.Zip(shape.Fields)
                .All(pair => pair.First.Name == pair.Second.Name && MatchesType(pair.First.Type, pair.Second.Type));
    }

    private static bool NamedType(INamedTypeSymbol original, INamedTypeSymbol bound, string container) =>
        bound.Name == ManagedBindings.TypeName(original) && bound.DeclaredAccessibility == Accessibility.Public &&
        bound.ContainingType?.ToDisplayString() == "Zephyr.Generated." + container;

    private static SpecialType Storage(ITypeSymbol type) => type switch
    {
        INamedTypeSymbol { EnumUnderlyingType: { } underlying } => underlying.SpecialType,
        { SpecialType: SpecialType.System_Char } => SpecialType.System_UInt16,
        { SpecialType: SpecialType.System_Boolean } => SpecialType.System_Byte,
        _ => type.SpecialType
    };

    private bool MatchesImport(IMethodSymbol source, IMethodSymbol import, string symbol)
    {
        if (import.GetAttributes() is not [var library, var paths] ||
            library.AttributeClass?.ToDisplayString() != "System.Runtime.InteropServices.LibraryImportAttribute" ||
            library.ConstructorArguments is not [{ Value: string file }] || file != _library ||
            library.NamedArguments is not [{ Key: "EntryPoint", Value.Value: string entry }] || entry != symbol ||
            paths.AttributeClass?.ToDisplayString() != "System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute" ||
            paths.ConstructorArguments is not [{ Value: (int)DllImportSearchPath.AssemblyDirectory }] ||
            !paths.NamedArguments.IsEmpty || !import.GetReturnTypeAttributes().IsEmpty ||
            !import.Parameters.All(Required))
        {
            return false;
        }

        int slot = 0;
        foreach (IParameterSymbol parameter in source.Parameters)
        {
            if (ProductShape.Get(parameter.Type) is { } shape)
            {
                if (!shape.Fields.All(field => Next(field.Type)))
                {
                    return false;
                }
            }
            else if (IsSpan(parameter.Type))
            {
                if (slot + 1 >= import.Parameters.Length ||
                    import.Parameters[slot++].Type is not IPointerTypeSymbol pointer ||
                    pointer.PointedAtType.SpecialType != Storage(((INamedTypeSymbol)parameter.Type).TypeArguments[0]) ||
                    import.Parameters[slot++].Type.SpecialType != SpecialType.System_Int32)
                {
                    return false;
                }
            }
            else if (!Next(parameter.Type))
            {
                return false;
            }
        }

        return slot == import.Parameters.Length && (ProductShape.Get(source.ReturnType) is { } product
            ? MatchesLayout(product, import.ReturnType, symbol)
            : import.ReturnType.SpecialType == Storage(source.ReturnType));

        bool Next(ITypeSymbol type) =>
            slot < import.Parameters.Length && import.Parameters[slot++].Type.SpecialType == Storage(type);
    }

    private static bool MatchesLayout(ProductShape shape, ITypeSymbol result, string symbol)
    {
        if (result is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Struct, DeclaredAccessibility: Accessibility.Private,
                DeclaringSyntaxReferences: [var syntax]
            } type || type.Name != "__Result_" + symbol ||
            type.GetAttributes() is not [var layout] ||
            layout.AttributeClass?.ToDisplayString() != "System.Runtime.InteropServices.StructLayoutAttribute" ||
            layout.ConstructorArguments is not [{ Value: (int)LayoutKind.Sequential }] ||
            !layout.NamedArguments.IsEmpty || syntax.GetSyntax() is not StructDeclarationSyntax declaration ||
            declaration.Members.Count != shape.Fields.Length)
        {
            return false;
        }

        // Check the declaration order itself. Looking up a field by its name
        // alone would allow two equally wide fields to exchange offsets.
        for (int i = 0; i < shape.Fields.Length; i++)
        {
            string name = "Item" + (i + 1);
            if (declaration.Members[i] is not FieldDeclarationSyntax { Declaration.Variables: [var field] } ||
                field.Identifier.ValueText != name || field.Initializer != null ||
                type.GetMembers(name) is not [IFieldSymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } item] ||
                !item.GetAttributes().IsEmpty || item.Type.SpecialType != Storage(shape.Fields[i].Type))
            {
                return false;
            }
        }

        return true;
    }
}
