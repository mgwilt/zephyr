using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Zephyr.CSharp;
using Zephyr.Native;

namespace Zephyr.Verification;

/// <summary>Checks a closed set of annotated method bodies in the supplied compilation.</summary>
public sealed partial class ZephyrVerifier
{
    /// <summary>
    /// Check a refactor against the original source semantics, including behavior
    /// left unspecified by the contract. The candidate must also satisfy its own
    /// source contracts and match the original verified surface exactly.
    /// </summary>
    public VerificationResult Compare(ZephyrCompilation baseline, ZephyrCompilation candidate,
        VerificationOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new VerificationOptions();
        VerificationResult original = Verify(baseline, options with { CheckIntermediateLanguage = false }, cancellationToken);
        if (!original.Success)
        {
            return original;
        }

        var replacements = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        VerificationResult updated = VerifyCore(candidate, options with { CheckIntermediateLanguage = true },
            [], cancellationToken, declarations: replacements);
        if (!updated.Success)
        {
            return updated;
        }

        if (!SameLibraries(baseline, candidate))
        {
            return InvalidReference("Behavior comparison requires identical verified library images on both sides.");
        }

        updated = ContractLock.Create(original).Enforce(updated);
        if (!updated.Success)
        {
            return updated;
        }

        var peer = options.NativeTarget == null ? new VerifiedCandidate(candidate, replacements) : null;
        VerificationResult comparison = VerifyImageCore(baseline, updated.VerifiedImage, options, cancellationToken, peer);
        var targets = updated.Methods.ToDictionary(m => m.Method, StringComparer.Ordinal);
        var prior = original.Methods.ToDictionary(m => m.Method, StringComparer.Ordinal);
        var reference = new ReferenceProofs(original);
        return comparison with
        {
            Methods = comparison.Methods.Where(m => !m.IsLemma).Select(m => targets[m.Method] with
            {
                ReviewedDependencies = reference.DependenciesOf(prior[m.Method]),
                Obligations = [.. targets[m.Method].Obligations, .. m.Obligations.Select(o =>
                    o with { Layer = o.Layer == "source" ? "reference" : "comparison" })],
                Verified = m.Verified
            }).Concat(updated.Methods.Where(m => m.IsLemma)).Concat(reference.Lemmas()).ToImmutableArray(),
            Diagnostics = comparison.Diagnostics.Select(error =>
                error.Code == "ZPH4002" && error.Method != null && targets.TryGetValue(error.Method, out MethodVerification? target)
                    ? error with
                    {
                        Message = error.Counterexample?.TryGetValue("$buffer", out string? buffer) == true
                            ? $"The candidate can leave a different value in '{buffer}' at index {error.Counterexample["$index"]}."
                            : "The candidate can differ from the reference implementation. " + error.Message,
                        Hint = "Preserve results and writes for every reviewed input. Weak loop invariants on either side can admit unreachable states.",
                        Location = target.Location,
                        Related = error.Location
                    }
                    : error).ToImmutableArray()
        };
    }

    // Executable methods are paired by signature. Private proof procedures
    // may be added, changed or removed independently. Keep every proof the
    // reference relies on, including when a candidate reuses the same name.
    private sealed class ReferenceProofs(VerificationResult reference)
    {
        private const string Prefix = "$reference.";
        private readonly HashSet<string> _names = reference.Methods.Where(m => m.IsLemma)
            .Select(m => m.Method).ToHashSet(StringComparer.Ordinal);

        internal ImmutableArray<string> DependenciesOf(MethodVerification method) =>
            [.. method.Dependencies.Select(name => _names.Contains(name) ? Prefix + name : name)];

        internal IEnumerable<MethodVerification> Lemmas()
        {
            foreach (MethodVerification method in reference.Methods.Where(m => m.IsLemma))
            {
                yield return method with
                {
                    Method = Prefix + method.Method,
                    Dependencies = DependenciesOf(method),
                    Obligations = [.. method.Obligations.Select(o => o with { Layer = "reference" })]
                };
            }
        }
    }

    public VerificationResult Verify(ZephyrCompilation input, VerificationOptions? options = null,
        CancellationToken cancellationToken = default) => VerifyCore(input, options ?? new(), [], cancellationToken);

    /// <summary>Check corresponding method bodies in a trusted build's PE image.</summary>
    public VerificationResult VerifyImage(ZephyrCompilation input, ImmutableArray<byte> image,
        VerificationOptions? options = null, CancellationToken cancellationToken = default) =>
        VerifyImageCore(input, image, options ?? new(), cancellationToken, peer: null);

    private static VerificationResult VerifyImageCore(ZephyrCompilation input, ImmutableArray<byte> image,
        VerificationOptions options, CancellationToken cancellationToken, VerifiedCandidate? peer)
    {
        if (image.IsDefaultOrEmpty)
        {
            return InvalidImage("The supplied assembly is empty.");
        }

        try
        {
            return VerifyCore(input, options with { CheckIntermediateLanguage = true }, image, cancellationToken, peer: peer);
        }
        catch (BadImageFormatException)
        {
            return InvalidImage("The supplied assembly has invalid PE, metadata or CIL.");
        }

        static VerificationResult InvalidImage(string reason) =>
            new([], [new VerificationDiagnostic("ZPH4001", reason, SourceLocation.None,
                Hint: "Supply the unchanged intermediate .NET assembly from the corresponding trusted build.")]);
    }

    internal static VerificationResult VerifyCore(ZephyrCompilation input, VerificationOptions options,
        ImmutableArray<byte> image, CancellationToken cancellationToken,
        VerificationSession.Snapshot? snapshot = null, VerificationSession.Snapshot? previous = null,
        Dictionary<IMethodSymbol, MethodContract>? declarations = null, VerifiedCandidate? peer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TimeoutMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPaths, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDegreeOfParallelism, 1);
        return input.Libraries.IsEmpty
            ? VerifyLocal(input, options, image, cancellationToken, snapshot, previous, declarations, peer: peer)
            : VerifyGraph(input, options, image, cancellationToken, declarations, peer);
    }

    private static VerificationResult VerifyLocal(ZephyrCompilation input, VerificationOptions options,
        ImmutableArray<byte> image, CancellationToken cancellationToken,
        VerificationSession.Snapshot? snapshot = null, VerificationSession.Snapshot? previous = null,
        Dictionary<IMethodSymbol, MethodContract>? declarations = null, string? scope = null,
        Dictionary<IMethodSymbol, MethodContract>? imports = null, VerifiedCandidate? peer = null)
    {
        if (options.NativeExecutable)
        {
            if (options.NativeTarget is not (NativeTarget.LinuxArm64 or NativeTarget.LinuxX64) || options.NativeLibraryName != null)
            {
                throw new ArgumentException("A native executable requires a Linux target without library bindings.");
            }

            options = options with { RequireAll = true };
        }

        if (options.NativeTarget != null)
        {
            options = options with { CheckIntermediateLanguage = true };
        }

        var bindings = options.NativeLibraryName == null ? null : new ManagedBindings(options.NativeLibraryName,
            options.NativeTarget ?? throw new ArgumentException("Managed bindings require a native target."));
        var diagnostics = ImmutableArray.CreateBuilder<VerificationDiagnostic>();
        var methods = ImmutableArray.CreateBuilder<MethodVerification>();
        var contracts = declarations ?? new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var functions = new Dictionary<string, NativeFunction>(StringComparer.Ordinal);
        NativeObjectFile? executable = null;

        foreach (Diagnostic error in input.Compilation.GetDiagnostics(cancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error).Concat(input.GeneratorDiagnostics))
        {
            diagnostics.Add(new VerificationDiagnostic(error.Id, error.GetMessage(), input.Map(error.Location)));
        }

        // Source types take precedence over references in C#. CS0436 is only a
        // warning, but binding a marker or the generated entry guard to a local
        // implementation would change the verification boundary.
        string[] reservedTypes =
        [
            "Contract", "Guard", "VerifiedAttribute", "ModelAttribute", "LemmaAttribute", "TotalAttribute", "PureAttribute", "NoAllocAttribute",
            "NoThrowAttribute", "CheckedEntryPointAttribute", "ExclusiveAttribute", "RefinementAttribute"
        ];
        foreach (string name in reservedTypes)
        {
            if (input.Compilation.Assembly.GetTypeByMetadataName("Zephyr." + name) is { } conflict)
            {
                diagnostics.Add(new VerificationDiagnostic("ZPH1002", $"'{conflict}' is reserved for Zephyr.Contracts.",
                    input.Map(conflict.Locations[0])));
            }
        }

        if (diagnostics.Count != 0)
        {
            return new VerificationResult([], diagnostics.ToImmutable());
        }

        foreach (SourceDocument document in input.Sources)
        {
            SemanticModel model = input.Compilation.GetSemanticModel(document.Tree);
            SyntaxNode root = document.Tree.GetRoot(cancellationToken);
            const string Reserved = "ZEPHYR_SPECIFICATIONS_ONLY";
            if (document.Tree.Options.PreprocessorSymbolNames.Contains(Reserved) ||
                root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.DefineDirectiveTrivia) &&
                    t.GetStructure() is DefineDirectiveTriviaSyntax { IsActive: true, Name.ValueText: Reserved }))
            {
                diagnostics.Add(new VerificationDiagnostic("ZPH1003", $"{Reserved} is reserved. Specifications must be erased.",
                    input.Map(root.GetFirstToken().GetLocation())));
            }

            foreach (AttributeSyntax attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                if (attribute.Parent?.Parent is not MethodDeclarationSyntax &&
                    model.GetSymbolInfo(attribute, cancellationToken).Symbol is IMethodSymbol constructor &&
                    MethodContract.IsContractType(constructor.ContainingType) &&
                    !(constructor.ContainingType.Name == "ExclusiveAttribute" &&
                      attribute.Parent?.Parent is ParameterSyntax { Parent.Parent: MethodDeclarationSyntax }))
                {
                    diagnostics.Add(new VerificationDiagnostic("ZPH1002", "Verification attributes require an ordinary method declaration.",
                        input.Map(attribute.GetLocation())));
                }
            }

            foreach (MethodDeclarationSyntax declaration in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var symbol = (IMethodSymbol)model.GetDeclaredSymbol(declaration, cancellationToken)!;
                string[] attributes = MethodContract.GetAttributes(symbol).ToArray();
                if (attributes.Contains("VerifiedAttribute", StringComparer.Ordinal))
                {
                    var contract = new MethodContract(symbol, declaration, model, scope);
                    if (symbol.PartialDefinitionPart != null || symbol.IsPartialDefinition || !names.Add(contract.Name))
                    {
                        diagnostics.Add(new VerificationDiagnostic("ZPH1002",
                            "A verified method needs a single declaration with a unique name and signature.",
                            input.Map(declaration.Identifier.GetLocation()), contract.Name));
                        continue;
                    }

                    contracts.Add(symbol, contract);
                }
                else if (attributes.Length != 0 || options.RequireAll || symbol.Parameters.Any(MethodContract.IsExclusive))
                {
                    diagnostics.Add(new VerificationDiagnostic("ZPH1001", "This method is missing [Verified].",
                        input.Map(declaration.Identifier.GetLocation()), symbol.ToDisplayString()));
                }
            }

            foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol called &&
                    (MethodContract.IsMarker(called) || MethodContract.GetAttributes(called).Contains("LemmaAttribute")) &&
                    (model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken) is not IMethodSymbol enclosing ||
                     !contracts.ContainsKey(enclosing)) &&
                    !invocation.Ancestors().OfType<MethodDeclarationSyntax>().Any(method =>
                        model.GetDeclaredSymbol(method, cancellationToken) is IMethodSymbol owner && contracts.ContainsKey(owner)))
                {
                    diagnostics.Add(new VerificationDiagnostic("ZPH1001",
                        "Specifications must be inside a verified method. The C# compiler erases specification calls.",
                        input.Map(invocation.GetLocation())));
                }
            }
        }

        if (contracts.Values.All(m => m.IsLemma) && diagnostics.Count == 0)
        {
            diagnostics.Add(new VerificationDiagnostic("ZPH1000", "No executable verified methods were found.", SourceLocation.None,
                Hint: "Use [Verified] in .cs or the verified modifier in .zcs."));
        }

        if (options.NativeExecutable &&
            (contracts.Values.Count(m => !m.IsModel && MethodVerifier.IsLinuxMain(m)) != 1 ||
             contracts.Values.Any(m => !m.IsModel && !MethodVerifier.IsLinuxMain(m) &&
                 (m.Symbol.DeclaredAccessibility != Accessibility.Private || !m.Total || !m.NoAlloc))))
        {
            diagnostics.Add(new VerificationDiagnostic("ZPH5006", DiagnosticHelp.Explain("ZPH5006"),
                contracts.Count != 0 ? input.Map(contracts.Values.First().Location) : SourceLocation.None));
            return new VerificationResult([], diagnostics.ToImmutable());
        }

        if (options.CheckIntermediateLanguage && image.IsDefaultOrEmpty)
        {
            using var stream = new MemoryStream();
            var emission = input.Compilation.Emit(stream, cancellationToken: cancellationToken);
            if (!emission.Success)
            {
                diagnostics.AddRange(emission.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => new VerificationDiagnostic(d.Id, d.GetMessage(), input.Map(d.Location))));
                return new VerificationResult([], diagnostics.ToImmutable());
            }

            image = ImmutableArray.Create(stream.ToArray());
        }

        var resolved = contracts;
        if (imports != null)
        {
            resolved = new Dictionary<IMethodSymbol, MethodContract>(imports, SymbolEqualityComparer.Default);
            foreach (var (symbol, method) in contracts)
            {
                resolved.Add(symbol, method);
            }
        }

        foreach (MethodContract contract in contracts.Values)
        {
            foreach (INamedTypeSymbol record in contract.UsedRecords)
            {
                if (!SymbolEqualityComparer.Default.Equals(record.ContainingAssembly, input.Compilation.Assembly) &&
                    !HasVerifiedRecord(imports, record))
                {
                    diagnostics.Add(new VerificationDiagnostic("ZPH1016",
                        $"Record '{record}' has no matching verified declaration.", input.Map(contract.Location), contract.Name,
                        Hint: DiagnosticHelp.Explain("ZPH1016")));
                    return new VerificationResult([], diagnostics.ToImmutable());
                }
            }

            contract.BindModels(resolved);
        }

        using CilImage? cil = options.CheckIntermediateLanguage ? new CilImage(image, contracts.Values,
            imports?.Values.Distinct().Where(m => IsExported(m) &&
                input.Libraries.Any(l => l.Name == m.Symbol.ContainingAssembly.Name)),
            input.Libraries.Select(library => library.Source.Compilation.Assembly)) : null;
        if (cil?.MismatchedEnum is { } mismatch)
        {
            diagnostics.Add(new VerificationDiagnostic("ZPH4001",
                $"The implementation does not match the declared enum '{mismatch.Type}'.",
                input.Map(mismatch.Method.Location), mismatch.Method.Name,
                Hint: "Rebuild the declaring assembly with the reviewed storage type and named constants."));
            return new VerificationResult([], diagnostics.ToImmutable());
        }

        if (cil?.MismatchedRecord is { } mismatchRecord)
        {
            diagnostics.Add(new VerificationDiagnostic("ZPH4001",
                $"The implementation does not match the positional record '{mismatchRecord.Type}'.",
                input.Map(mismatchRecord.Method.Location), mismatchRecord.Method.Name,
                Hint: "Rebuild the declaring assembly with the reviewed properties and compiler-generated members."));
            return new VerificationResult([], diagnostics.ToImmutable());
        }

        snapshot?.Initialize(contracts.Values, cancellationToken);
        bool reuse = snapshot?.CanReuse(previous) == true;
        // Merge in declaration order, regardless of scheduling. This keeps
        // diagnostics, exports, bindings and proof archives deterministic.
        MethodContract[] ordered = [.. contracts.Values];
        MethodCheck[] results = VerifyMethods(input, options, cil, ordered, contracts, resolved,
            snapshot, reuse ? previous : null, cancellationToken, peer);
        for (int i = 0; i < results.Length; i++)
        {
            MethodCheck check = results[i];
            if (check.Diagnostic != null)
            {
                diagnostics.Add(check.Diagnostic);
            }
            else if (check.Function != null)
            {
                try
                {
                    AddFunction(ordered[i], check.Function);
                    executable ??= check.Executable;
                }
                catch (VerificationFailure failure)
                {
                    diagnostics.Add(failure.ToDiagnostic(input, ordered[i].Name));
                    methods.Add(check.Method with { Verified = false, Reused = false });
                    continue;
                }
            }

            methods.Add(check.Method);
        }

        string? wrappers = diagnostics.Count == 0 ? bindings?.Finish() : null;
        if (wrappers != null && BindingValidator.Validate(wrappers, input, options, ordered, methods, cancellationToken) is { } issue)
        {
            diagnostics.Add(issue);
        }

        CheckDependencies(methods, diagnostics, imports?.Values.Select(m => m.Name).ToHashSet(StringComparer.Ordinal));
        return new VerificationResult(methods.ToImmutable(), diagnostics.ToImmutable())
        {
            VerifiedImage = diagnostics.Count == 0 ? image : [],
            NativeObject = diagnostics.Count == 0 && options.NativeTarget is { } target
                ? executable ?? new NativeObjectFile(target, functions.Values, wrappers) : null
        };

        void AddFunction(MethodContract method, NativeFunction function)
        {
            // Always assemble the new set of exports and regenerate bindings.
            // Cached bytes have already passed the decoder for this target.
            bindings?.Add(method, function, contracts);
            if (!functions.TryAdd(function.Symbol, function))
            {
                throw new VerificationFailure("ZPH5001", $"Duplicate native export '{function.Symbol}'.",
                    method.Location, "Give each exported method a unique C name.");
            }

            snapshot?.RecordFunction(method.Name, function);
        }
    }

    // Discharge assumptions from the leaves up. Any remaining nodes either form
    // a cycle or depend on one. A caller cannot be published as verified when it
    // relies on a callee that failed, even if its own local obligations passed.
    private static void CheckDependencies(ImmutableArray<MethodVerification>.Builder methods,
        ImmutableArray<VerificationDiagnostic>.Builder diagnostics, HashSet<string>? verifiedImports)
    {
        var callers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        int[] pending = new int[methods.Count];
        var ready = new Queue<int>();
        for (int i = 0; i < methods.Count; i++)
        {
            MethodVerification method = methods[i];
            foreach (string dependency in method.Dependencies)
            {
                if (dependency == method.Method || verifiedImports?.Contains(dependency) == true)
                {
                    // Direct recursion has a checked measure. Imported dependencies
                    // have already passed source and implementation checks.
                    continue;
                }

                pending[i]++;
                if (!callers.TryGetValue(dependency, out List<int>? uses))
                {
                    callers[dependency] = uses = [];
                }

                uses.Add(i);
            }

            if (pending[i] == 0)
            {
                ready.Enqueue(i);
            }
        }

        while (ready.TryDequeue(out int index))
        {
            MethodVerification callee = methods[index];
            if (!callers.TryGetValue(callee.Method, out List<int>? uses))
            {
                continue;
            }

            foreach (int i in uses)
            {
                MethodVerification caller = methods[i];
                if (!callee.Verified && caller.Verified)
                {
                    methods[i] = caller with { Verified = false, Reused = false };
                    diagnostics.Add(new VerificationDiagnostic("ZPH1008", $"Dependency '{callee.Method}' failed verification.",
                        caller.Location, caller.Method, "Repair the dependency before relying on its contract.", Related: callee.Location));
                }

                if (--pending[i] == 0)
                {
                    ready.Enqueue(i);
                }
            }
        }

        for (int i = 0; i < methods.Count; i++)
        {
            if (pending[i] > 0)
            {
                MethodVerification method = methods[i];
                methods[i] = method with { Verified = false, Reused = false };
                diagnostics.Add(new VerificationDiagnostic("ZPH1011", "This method depends on a mutually recursive group.",
                    method.Location, method.Method, "Use a loop or a directly recursive method with a decreasing measure."));
            }
        }
    }
}
