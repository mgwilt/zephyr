using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Zephyr.CSharp;
using Zephyr.Native;

namespace Zephyr.Verification;

/// <summary>
/// Reads the final C# binding file as a separate consumer would. Check the
/// interop declarations and argument flow before reasoning about the bound
/// predicates. Never execute the submitted code or load a native library.
/// </summary>
internal sealed partial class BindingValidator(
    SemanticModel model, string library, NativeTarget target, CancellationToken cancellation)
{
    private sealed record Binding(IMethodSymbol Wrapper, ImmutableArray<IOperation> Rejections);

    private readonly SemanticModel _model = model;
    private readonly string _library = library;
    private readonly NativeTarget _target = target;
    private readonly CancellationToken _cancellation = cancellation;
    private readonly Dictionary<IMethodSymbol, MethodContract> _contracts = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<MethodContract, Binding> _bindings = [];

    internal static VerificationDiagnostic? Validate(string text, ZephyrCompilation input, VerificationOptions options,
        MethodContract[] ordered, ImmutableArray<MethodVerification>.Builder reports, CancellationToken cancellation)
    {
        var tree = CSharpSyntaxTree.ParseText(text, path: "NativeMethods.g.cs", cancellationToken: cancellation);
        var settings = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
            checkOverflow: true, concurrentBuild: false);
        var references = ZephyrCompilation.DefaultReferences.Where(reference =>
            Path.GetFileName(reference.Display) != "Zephyr.Contracts.dll");
        var compilation = CSharpCompilation.Create("Zephyr.Generated.Bindings", [tree], references, settings);
        var validator = new BindingValidator(compilation.GetSemanticModel(tree), options.NativeLibraryName!,
            options.NativeTarget!.Value, cancellation);
        var root = tree.GetRoot(cancellation);
        foreach (var error in compilation.GetDiagnostics(cancellation))
        {
            if (error.Severity == DiagnosticSeverity.Error && !validator.ExpectedPartial(error, root))
            {
                return new VerificationDiagnostic("ZPH5004", $"Generated binding failed to compile. {error}", SourceLocation.None,
                    Hint: "Review the native guard expression or omit --bindings.");
            }
        }

        try
        {
            INamedTypeSymbol? owner = compilation.GetTypeByMetadataName("Zephyr.Generated.NativeMethods");
            int exports = 0;
            foreach (MethodContract method in ordered)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!method.IsLemma)
                {
                    validator.Bind(method, owner);
                    exports++;
                }
            }

            if (owner == null || owner.GetMembers().OfType<IMethodSymbol>().Count(m => !m.IsImplicitlyDeclared) != 2 * exports)
            {
                throw Invalid(ordered.First(m => !m.IsLemma), "Unexpected methods in the public binding.");
            }

            for (int i = 0; i < ordered.Length; i++)
            {
                if (!ordered[i].IsLemma)
                {
                    reports[i] = validator.VerifyPredicates(ordered[i], input, options, reports[i]);
                }
            }
        }
        catch (VerificationFailure failure)
        {
            int index = Array.FindIndex(ordered, m => m.Location.Equals(failure.Location));
            if (index >= 0)
            {
                reports[index] = reports[index] with { Verified = false, Reused = false };
            }

            return failure.ToDiagnostic(input, index >= 0 ? ordered[index].Name : null);
        }

        return null;
    }

    // The SDK supplies just these implementations through LibraryImportGenerator.
    // Missing implementations anywhere else are ordinary compilation failures.
    private bool ExpectedPartial(Diagnostic diagnostic, SyntaxNode root) =>
        diagnostic.Id == "CS8795" && diagnostic.Location.SourceTree == root.SyntaxTree &&
        root.FindToken(diagnostic.Location.SourceSpan.Start).Parent is MethodDeclarationSyntax declaration &&
        _model.GetDeclaredSymbol(declaration, _cancellation) is
        {
            DeclaredAccessibility: Accessibility.Private, IsStatic: true, IsPartialDefinition: true
        } method && method.Name.StartsWith("__zephyr_", StringComparison.Ordinal) &&
        method.ContainingType.ToDisplayString() == "Zephyr.Generated.NativeMethods" &&
        method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.LibraryImportAttribute");

    private void Bind(MethodContract method, INamedTypeSymbol? owner)
    {
        string symbol = Arm64Lowerer.ExportName(method);
        string name = symbol["zephyr_".Length..];
        if (owner is not { DeclaredAccessibility: Accessibility.Public, IsStatic: true, Arity: 0 } ||
            owner.GetMembers(name) is not [IMethodSymbol
            {
                DeclaredAccessibility: Accessibility.Public, IsStatic: true, Arity: 0, RefKind: RefKind.None
            } wrapper] ||
            owner.GetMembers("__" + symbol) is not [IMethodSymbol
            {
                DeclaredAccessibility: Accessibility.Private, IsStatic: true, Arity: 0, RefKind: RefKind.None,
                IsPartialDefinition: true, PartialImplementationPart: null
            } import] ||
            wrapper.DeclaringSyntaxReferences is not [var syntax] ||
            syntax.GetSyntax(_cancellation) is not MethodDeclarationSyntax { Body: { } body } ||
            !wrapper.GetAttributes().IsEmpty || !MatchesSignature(method.Symbol, wrapper) ||
            !MatchesImport(method.Symbol, import, symbol))
        {
            throw Invalid(method, $"Missing or mismatched signature for '{symbol}'.");
        }

        _contracts.Add(method.Symbol, method);
        if (method.IsModel)
        {
            // A generated call to a model runs its separately verified native
            // implementation after checking that model's own preconditions.
            _contracts.Add(wrapper, method);
        }

        _bindings.Add(method, new Binding(wrapper, ReadBody(method, wrapper, import, body)));
    }

    private MethodVerification VerifyPredicates(MethodContract method, ZephyrCompilation input,
        VerificationOptions options, MethodVerification report)
    {
        var binding = _bindings[method];
        foreach (IInvocationOperation call in binding.Rejections.SelectMany(r => r.DescendantsAndSelf()).OfType<IInvocationOperation>())
        {
            // A generated guard cannot add a new dependency, including
            // a recursive call to its own wrapper before reaching native code.
            if (_contracts.TryGetValue(call.TargetMethod, out var callee) && !method.Models.Contains(callee))
            {
                throw Invalid(method, $"Unexpected model call to '{callee.Name}' in a binding guard.");
            }
        }

        using var prover = new Prover(input, options, _cancellation) { Layer = "binding" };
        var verifier = new MethodVerifier(input, method, _contracts, prover, options, _cancellation);
        try
        {
            verifier.VerifyBinding(binding.Wrapper, binding.Rejections);
        }
        catch (VerificationFailure failure)
        {
            throw new VerificationFailure(failure.Code, "Native binding. " + failure.Message, method.Location,
                failure.Hint, failure.Witness, failure.Related);
        }

        // Regenerating a binding can change name resolution in another method.
        // Keep the native proof on cache hits and replace all binding obligations.
        return report with
        {
            Obligations = [.. report.Obligations.Where(o => o.Layer != "binding"),
                .. prover.Obligations.Select(o => o.Location == SourceLocation.None ? o with { Location = report.Location } : o)]
        };
    }

    private static VerificationFailure Invalid(MethodContract method, string message) =>
        new("ZPH5008", message, method.Location, DiagnosticHelp.Explain("ZPH5008"));
}
