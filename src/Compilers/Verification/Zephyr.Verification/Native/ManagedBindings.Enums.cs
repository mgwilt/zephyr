using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Zephyr.Verification;

internal sealed partial class ManagedBindings
{
    private readonly SortedDictionary<string, INamedTypeSymbol> _enums = new(StringComparer.Ordinal);

    // A native-only project does not compile the original C# declarations.
    // Give its public wrapper distinct generated enums and use exact integer
    // widths in the private import, including span elements and tuple fields.
    private string Display(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol record && ProductShape.Get(record) is { IsRecord: true } shape)
        {
            return DisplayRecord(record, shape);
        }

        if (type is INamedTypeSymbol { EnumUnderlyingType: not null } enumeration)
        {
            string name = TypeName(enumeration);
            if (name == "NativeEnums" || !SyntaxFacts.IsValidIdentifier(name) ||
                enumeration.GetMembers().OfType<IFieldSymbol>().Any(f => f.HasConstantValue &&
                    (f.Name == name || !SyntaxFacts.IsValidIdentifier(f.Name))))
            {
                throw UnsupportedEnum(enumeration, "The enum or a named member cannot be represented in the generated client.");
            }

            if (_enums.TryGetValue(name, out var prior) &&
                !SymbolEqualityComparer.Default.Equals(prior, enumeration))
            {
                throw UnsupportedEnum(enumeration, $"Two enum names map to NativeEnums.{name}.");
            }

            _enums[name] = enumeration;
            return "global::Zephyr.Generated.NativeEnums.@" + name;
        }

        if (type is INamedTypeSymbol { IsTupleType: true } tuple &&
            tuple.TupleElements.Any(f => f.Type.TypeKind == TypeKind.Enum))
        {
            return "(" + string.Join(", ", tuple.TupleElements.Select(field =>
                Display(field.Type) + (field.IsExplicitlyNamedTupleElement ? " @" + field.Name : ""))) + ")";
        }

        if (type is INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", TypeArguments: [var element] } span &&
            element.TypeKind == TypeKind.Enum)
        {
            return $"global::System.{span.Name}<{Display(element)}>";
        }

        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    internal static string TypeName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (ISymbol? current = type; current is INamedTypeSymbol or INamespaceSymbol { IsGlobalNamespace: false };
            current = current.ContainingSymbol)
        {
            parts.Push(current.Name);
        }

        return string.Join("_", parts);
    }

    private static VerificationFailure UnsupportedEnum(INamedTypeSymbol type, string message) =>
        new("ZPH5004", message, type.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None,
            "Use a unique C# enum and member name or omit --bindings.");

    private string EnumDeclarations()
    {
        if (_enums.Count == 0)
        {
            return "";
        }

        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine("public static class NativeEnums");
        text.AppendLine("{");
        foreach ((string name, INamedTypeSymbol type) in _enums)
        {
            string storage = AbiType(type);
            bool signed = Word.From(type)!.Value.Signed;
            if (type.GetAttributes().Any(a => MethodContract.IsFrameworkType(a.AttributeClass) &&
                a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute"))
            {
                text.AppendLine("    [global::System.FlagsAttribute]");
            }

            text.AppendLine($"    public enum @{name} : {storage}");
            text.AppendLine("    {");
            foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
                .OrderBy(f => f.MetadataName, StringComparer.Ordinal))
            {
                ulong value = signed ? unchecked((ulong)Convert.ToInt64(field.ConstantValue, CultureInfo.InvariantCulture))
                    : Convert.ToUInt64(field.ConstantValue, CultureInfo.InvariantCulture);
                text.AppendLine($"        @{field.Name} = unchecked(({storage})0x{value:X}UL),");
            }

            text.AppendLine("    }");
        }

        text.AppendLine("}");
        return text.ToString().ReplaceLineEndings("\n");
    }
}
