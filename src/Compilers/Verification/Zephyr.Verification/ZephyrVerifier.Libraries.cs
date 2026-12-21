using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Zephyr.CSharp;

namespace Zephyr.Verification;

public sealed partial class ZephyrVerifier
{
    private sealed record CheckedLibrary(ZephyrLibrary Library, Dictionary<IMethodSymbol, MethodContract> Methods,
        Dictionary<IMethodSymbol, MethodContract> Dependencies);

    private static VerificationResult InvalidReference(string message) =>
        new([], [new VerificationDiagnostic("ZPH1013", message, SourceLocation.None,
            Hint: DiagnosticHelp.Explain("ZPH1013"))]);

    // Every assembly is checked once in dependency order. A dependency's source
    // symbols remain available for model expansion. Its PE symbols are bound
    // separately in each consuming compilation, including diamond dependencies.
    private static VerificationResult VerifyGraph(ZephyrCompilation input, VerificationOptions options,
        ImmutableArray<byte> image, CancellationToken cancellationToken,
        Dictionary<IMethodSymbol, MethodContract>? declarations, VerifiedCandidate? peer)
    {
        if (options.NativeTarget != null || options.NativeLibraryName != null || options.NativeExecutable)
        {
            return InvalidReference("Verified references currently require a managed target.");
        }

        options = options with { CheckIntermediateLanguage = true };
        var checkedLibraries = new Dictionary<string, CheckedLibrary>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { input.Compilation.AssemblyName! };
        var reports = ImmutableArray.CreateBuilder<MethodVerification>();
        var imports = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        try
        {
            if (CheckReferences(input, imports) is { } failure)
            {
                return failure with { Methods = [.. reports, .. failure.Methods], VerifiedImage = [] };
            }

            VerificationResult root = VerifyLocal(input, options, image, cancellationToken,
                declarations: declarations, imports: imports, peer: peer);
            if (declarations != null)
            {
                foreach (var (symbol, method) in imports)
                {
                    declarations.Add(symbol, method);
                }
            }

            return root with { Methods = [.. reports, .. root.Methods] };
        }
        catch (BadImageFormatException)
        {
            return InvalidReference("An implementation has invalid PE metadata or CIL.");
        }

        VerificationResult? CheckReferences(ZephyrCompilation owner, Dictionary<IMethodSymbol, MethodContract> visible)
        {
            foreach (ZephyrLibrary library in owner.Libraries.OrderBy(l => l.Name, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (owner.Compilation.GetAssemblyOrModuleSymbol(library.Reference) is not IAssemblySymbol assembly ||
                    !assembly.Identity.Equals(library.Source.Compilation.Assembly.Identity))
                {
                    return InvalidReference($"Implementation identity does not match the source assembly '{library.Name}'.");
                }

                if (library.Name.IndexOfAny(['[', ']']) >= 0 || !active.Add(library.Name) || active.Count > 64)
                {
                    return InvalidReference($"Invalid, cyclic or excessively deep reference to '{library.Name}'.");
                }

                if (!checkedLibraries.TryGetValue(library.Name, out CheckedLibrary? dependency))
                {
                    var dependencies = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
                    if (CheckReferences(library.Source, dependencies) is { } failure)
                    {
                        return failure;
                    }

                    var local = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
                    VerificationResult result = VerifyLocal(library.Source, options, library.Image, cancellationToken,
                        declarations: local, scope: library.Name, imports: dependencies);
                    if (!result.Success)
                    {
                        return result;
                    }

                    reports.AddRange(result.Methods);
                    dependency = new CheckedLibrary(library, local, dependencies);
                    checkedLibraries.Add(library.Name, dependency);
                }
                else if (!ReferenceEquals(library, dependency.Library))
                {
                    return InvalidReference($"Multiple definitions for assembly '{library.Name}'. Share one verified reference.");
                }

                active.Remove(library.Name);
                foreach (var (symbol, method) in dependency.Dependencies.Concat(dependency.Methods))
                {
                    visible[symbol] = method;
                }

                foreach (MethodContract method in dependency.Methods.Values.Where(IsExported))
                {
                    if (BindImportedMethod(assembly, method.Symbol) is not { } target ||
                        visible.TryGetValue(target, out MethodContract? previous) && previous != method)
                    {
                        return InvalidReference($"Missing or ambiguous exported method '{method.Name}'.");
                    }

                    visible[target] = method;
                }
            }

            return null;
        }
    }

    internal static bool IsExported(MethodContract method) =>
        method.Symbol.DeclaredAccessibility == Accessibility.Public &&
        method.Symbol.ContainingType.DeclaredAccessibility == Accessibility.Public;

    // Metadata alone cannot distinguish a synthesized record from a struct
    // with custom accessors. The defining library must have verified it.
    private static bool HasVerifiedRecord(Dictionary<IMethodSymbol, MethodContract>? imports, INamedTypeSymbol record) =>
        imports != null && imports.Values.Any(method => IsExported(method) &&
            method.Symbol.ContainingAssembly.Identity.Equals(record.ContainingAssembly.Identity) &&
            method.ContractRecords.Any(original => original.IsRecord &&
                SymbolEqualityComparer.Default.Equals(original.ContainingAssembly, method.Symbol.ContainingAssembly) &&
                ProductShape.Definition(original) == ProductShape.Definition(record) &&
                CilImage.ParameterType(original) == CilImage.ParameterType(record)));

    private static IMethodSymbol? BindImportedMethod(IAssemblySymbol assembly, IMethodSymbol original)
    {
        string name = original.ContainingType.MetadataName;
        if (!original.ContainingNamespace.IsGlobalNamespace)
        {
            name = original.ContainingNamespace.ToDisplayString() + "." + name;
        }

        if (assembly.GetTypeByMetadataName(name) is not { DeclaredAccessibility: Accessibility.Public } type ||
            !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, assembly))
        {
            return null;
        }

        // C# clients can depend on named arguments and on a public predicate
        // being usable as a refinement. The CLR signature omits both.
        string[] attributes = [.. MethodContract.GetAttributes(original).Order(StringComparer.Ordinal)];
        IMethodSymbol? found = null;
        foreach (IMethodSymbol symbol in type.GetMembers(original.Name).OfType<IMethodSymbol>())
        {
            if (symbol.DeclaredAccessibility != Accessibility.Public || !symbol.IsStatic ||
                symbol.MethodKind != MethodKind.Ordinary || symbol.IsGenericMethod || symbol.IsConditional ||
                symbol.ReturnsByRef || symbol.ReturnsByRefReadonly ||
                symbol.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams) ||
                !SameType(symbol.ReturnType, original.ReturnType) ||
                symbol.Parameters.Length != original.Parameters.Length ||
                !symbol.Parameters.Zip(original.Parameters, SameParameter).All(same => same) ||
                !attributes.SequenceEqual(MethodContract.GetAttributes(symbol).Order(StringComparer.Ordinal)))
            {
                continue;
            }

            if (found != null)
            {
                return null;
            }

            found = symbol;
        }

        return found;

        static bool SameParameter(IParameterSymbol metadata, IParameterSymbol source) =>
            metadata.Name == source.Name && MethodContract.IsExclusive(metadata) == MethodContract.IsExclusive(source) &&
            SameType(metadata.Type, source.Type);

        // The runtime signature is positional. A consuming C# project also
        // binds member access using the names from TupleElementNamesAttribute.
        static bool SameType(ITypeSymbol metadata, ITypeSymbol source) =>
            CilImage.ParameterType(source) is { } type && type == CilImage.ParameterType(metadata) &&
            (!type.IsTuple || type.Fields.Record != null || ((INamedTypeSymbol)metadata).TupleElements.Select(e => e.Name)
                .SequenceEqual(((INamedTypeSymbol)source).TupleElements.Select(e => e.Name), StringComparer.Ordinal));
    }

    private static bool SameLibraries(ZephyrCompilation left, ZephyrCompilation right)
    {
        var seen = new HashSet<ZephyrLibrary>();
        return Visit(left, right);

        bool Visit(ZephyrCompilation a, ZephyrCompilation b)
        {
            if (a.Libraries.Length != b.Libraries.Length)
            {
                return false;
            }

            foreach (ZephyrLibrary library in a.Libraries)
            {
                if (b.Libraries.FirstOrDefault(l => l.Name == library.Name) is not { } other ||
                    seen.Add(library) && (!library.Image.AsSpan().SequenceEqual(other.Image.AsSpan()) ||
                        !Visit(library.Source, other.Source)))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
