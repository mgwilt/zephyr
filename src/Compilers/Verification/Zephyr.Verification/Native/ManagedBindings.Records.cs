using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Zephyr.Verification;

internal sealed partial class ManagedBindings
{
    private readonly SortedDictionary<string, (INamedTypeSymbol Type, string Declaration)> _records = new(StringComparer.Ordinal);

    private string DisplayRecord(INamedTypeSymbol type, ProductShape shape)
    {
        string name = TypeName(type);
        if (name == "NativeRecords" || !SyntaxFacts.IsValidIdentifier(name) ||
            shape.Fields.Any(f => f.Name == name || !SyntaxFacts.IsValidIdentifier(f.Name)) ||
            _records.TryGetValue(name, out var other) && !SymbolEqualityComparer.Default.Equals(type, other.Type))
        {
            throw new VerificationFailure("ZPH5004", $"The record '{type}' cannot be represented as NativeRecords.{name}.",
                type.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None,
                "Use unique record and property names or omit --bindings.");
        }

        // Resolve enum field types now so name collisions are reported
        // against this method and all declarations are ready before Finish.
        string fields = string.Join(", ", shape.Fields.Select(f => $"{Display(f.Type)} @{f.Name}"));
        _records[name] = (type, $"    public readonly record struct @{name}({fields});");
        return "global::Zephyr.Generated.NativeRecords.@" + name;
    }

    private string RecordDeclarations() => _records.Count == 0 ? "" :
        "\npublic static class NativeRecords\n{\n" + string.Join("\n", _records.Values.Select(r => r.Declaration)) + "\n}\n";
}
