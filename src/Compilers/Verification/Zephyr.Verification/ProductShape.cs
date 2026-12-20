using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Zephyr.Verification;

/// <summary>
/// A flat product of scalar values. Tuples are structural. Records have a
/// nominal identity and a fixed sequence of synthesized positional properties.
/// </summary>
internal sealed class ProductShape
{
    private static readonly ConditionalWeakTable<INamedTypeSymbol, ProductShape> s_shapes = new();
    private static readonly ProductShape s_invalid = new([]);

    public ImmutableArray<Component> Fields { get; }
    public bool IsRecord { get; }

    public readonly record struct Component(string Name, ITypeSymbol Type);

    private ProductShape(ImmutableArray<Component> fields, bool isRecord = false)
    {
        Fields = fields;
        IsRecord = isRecord;
    }

    public static ProductShape? Get(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } named ||
            !named.IsTupleType && (!named.IsReadOnly || named.IsGenericType || named.IsRefLikeType))
        {
            return null;
        }

        ProductShape shape = s_shapes.GetValue(named, Create);
        return shape == s_invalid ? null : shape;
    }

    public static bool IsProduct(ITypeSymbol? type) => Get(type) != null;

    public static string Definition(INamedTypeSymbol record) =>
        $"readonly record struct {record.ToDisplayString()}(" +
        string.Join(", ", Get(record)!.Fields.Select(f => $"{f.Type.ToDisplayString()} {f.Name}")) + ")";

    private static ProductShape Create(INamedTypeSymbol type)
    {
        if (type.IsTupleType)
        {
            return MethodContract.IsPrimitiveTuple(type)
                ? new ProductShape([.. type.TupleElements.Select(f => new Component(f.Name, f.Type))])
                : s_invalid;
        }

        // IsRecord is false for imported record structs. Metadata can propose
        // a shape, never establish it. The graph verifier requires a matching
        // declaration from a checked producer before using an imported shape.
        if (type.DeclaringSyntaxReferences.Length != 0)
        {
            if (!type.IsRecord || type.DeclaringSyntaxReferences is not [var syntax] ||
                syntax.GetSyntax() is not RecordDeclarationSyntax
                {
                    ParameterList: { } list, AttributeLists.Count: 0, Members.Count: 0, BaseList: null
                } declaration ||
                declaration.Modifiers.Any(SyntaxKind.PartialKeyword) ||
                list.Parameters.Any(p => p.AttributeLists.Count != 0))
            {
                return s_invalid;
            }
        }
        else if (!type.Locations.Any(l => l.IsInMetadata) || MethodContract.IsFrameworkType(type))
        {
            return s_invalid;
        }

        IMethodSymbol[] constructors = [.. type.InstanceConstructors.Where(c => !c.Parameters.IsEmpty)];
        if (constructors is not [{ DeclaredAccessibility: Accessibility.Public } primary] ||
            primary.Parameters.Length is < 1 or > 7)
        {
            return s_invalid;
        }

        var components = ImmutableArray.CreateBuilder<Component>(primary.Parameters.Length);
        foreach (IParameterSymbol parameter in primary.Parameters)
        {
            if (parameter.IsOptional || parameter.IsParams || parameter.RefKind != RefKind.None ||
                parameter.Type.SpecialType != SpecialType.System_Boolean && Word.From(parameter.Type) == null ||
                type.GetMembers(parameter.Name) is not [IPropertySymbol
                {
                    IsStatic: false, Parameters.Length: 0, RefKind: RefKind.None,
                    GetMethod.DeclaredAccessibility: Accessibility.Public,
                    SetMethod: { IsInitOnly: true, DeclaredAccessibility: Accessibility.Public }
                } property] || !SymbolEqualityComparer.Default.Equals(property.Type, parameter.Type))
            {
                return s_invalid;
            }

            components.Add(new Component(parameter.Name, parameter.Type));
        }

        return new ProductShape(components.MoveToImmutable(), isRecord: true);
    }
}
