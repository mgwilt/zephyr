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
    /// <summary>
    /// Prove that existing clients can rely on the replacement's contracts.
    /// Checks both implementations, then compares specifications independently
    /// of their bodies. An optional lock pins the reviewed surface.
    /// </summary>
    public VerificationResult Refine(ZephyrCompilation baseline, ZephyrCompilation candidate,
        VerificationOptions? options = null, ContractLock? reviewedLock = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        VerificationOptions source = options with
        {
            CheckIntermediateLanguage = false,
            NativeTarget = null,
            NativeExecutable = false,
            NativeLibraryName = null
        };
        var previous = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        var next = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        VerificationResult original = VerifyCore(baseline, source, [], cancellationToken, declarations: previous);
        if (!original.Success)
        {
            return original;
        }

        if (reviewedLock != null)
        {
            original = reviewedLock.Enforce(original);
            if (!original.Success)
            {
                return original;
            }
        }

        VerificationResult updated = VerifyCore(candidate, options, [], cancellationToken, declarations: next);
        if (!updated.Success)
        {
            return updated;
        }

        // Keep exact signatures and the complete overload set. Only differences
        // in the clauses and their bindings are eligible for refinement.
        ContractLock frozen = ContractLock.Create(original);
        ImmutableArray<VerificationDiagnostic> surface = frozen.Enforce(updated).Diagnostics
            .Where(d => d.ContractChange?.Kind is "removed" or "added" or "signature").ToImmutableArray();
        if (!surface.IsEmpty)
        {
            return updated with { Diagnostics = surface, VerifiedImage = [], NativeObject = null };
        }

        var locked = frozen.Methods.ToDictionary(m => m.Method, StringComparer.Ordinal);
        var reference = original.Methods.ToDictionary(m => m.Method, StringComparer.Ordinal);
        var proofs = new ReferenceProofs(original);
        var before = previous.Values.Distinct().ToDictionary(m => m.Name, StringComparer.Ordinal);
        var after = next.Values.Distinct().ToDictionary(m => m.Name, StringComparer.Ordinal);
        var diagnostics = ImmutableArray.CreateBuilder<VerificationDiagnostic>();
        var methods = updated.Methods.ToBuilder();
        for (int index = 0; index < methods.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MethodVerification report = methods[index];
            if (report.IsLemma)
            {
                continue;
            }

            string name = report.Method;
            MethodVerification prior = reference[name];
            ContractChange? change = ContractChange.Compare(locked[name], report);
            using var prover = new Prover(candidate, source, cancellationToken, baseline) { Layer = "refinement" };
            var reviewed = new MethodVerifier(baseline, before[name], previous, prover, source, cancellationToken);
            var replacement = new MethodVerifier(candidate, after[name], next, prover, source, cancellationToken);
            try
            {
                replacement.CheckRefinement(reviewed);
            }
            catch (VerificationFailure error)
            {
                diagnostics.Add(new VerificationDiagnostic(error.Code, error.Message, prover.Map(error.Location), name,
                    error.Hint, error.Witness, error.Related == null ? prior.Location : prover.Map(error.Related), change));
                report = report with { Verified = false };
            }

            methods[index] = report with
            {
                ReviewedChange = change,
                ReviewedDependencies = proofs.DependenciesOf(prior),
                Obligations =
                [
                    .. prior.Obligations.Select(o => o with { Layer = "reference" }),
                    .. report.Obligations,
                    .. prover.Obligations
                ]
            };
        }

        methods.AddRange(proofs.Lemmas());
        return updated with
        {
            Methods = methods.ToImmutable(),
            Diagnostics = diagnostics.ToImmutable(),
            VerifiedImage = diagnostics.Count == 0 ? updated.VerifiedImage : [],
            NativeObject = diagnostics.Count == 0 ? updated.NativeObject : null
        };
    }
}
