using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Zephyr.CSharp;

namespace Zephyr.Verification;

public sealed partial class ZephyrVerifier
{
    // Only Compare can supply this context, after checking the candidate
    // against its own implementation and the reference contract lock.
    // A supplied DLL without its source must still pass direct CIL validation.
    internal sealed class VerifiedCandidate(ZephyrCompilation input, IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
    {
        internal ZephyrCompilation Input { get; } = input;
        internal IReadOnlyDictionary<IMethodSymbol, MethodContract> Contracts { get; } = contracts;
        internal IReadOnlyDictionary<string, MethodContract> Methods { get; } = contracts.Values.Distinct()
            .ToDictionary(m => m.Name, StringComparer.Ordinal);

        internal bool CanCompareExits(MethodContract reference, VerificationFailure failure) =>
            failure.Code is "ZPH4001" or "ZPH4002" && reference.Total &&
            Methods.TryGetValue(reference.Name, out MethodContract? candidate) && candidate.Total &&
            candidate.Declaration.DescendantNodes().Any(node =>
                node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax);
    }

    private static MethodCheck CompareExits(ZephyrCompilation input, MethodContract contract,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> resolved, VerifiedCandidate peer, CilImage cil,
        VerificationOptions options, CancellationToken cancellationToken)
    {
        // Start fresh. No partial queries or properties of an attempted
        // loop mapping may become assumptions of the relational proof.
        using var prover = new Prover(input, options, cancellationToken, peer.Input);
        var reference = new MethodVerifier(input, contract, resolved, prover, options, cancellationToken);
        VerificationDiagnostic? diagnostic = null;
        try
        {
            reference.Verify();
            reference.VerifyGuard(cil);
            reference.CompareTotalExits(peer.Input, peer.Methods[contract.Name], peer.Contracts);
        }
        catch (VerificationFailure failure)
        {
            diagnostic = new VerificationDiagnostic(failure.Code, failure.Message, prover.Map(failure.Location),
                contract.Name, failure.Hint, failure.Witness, failure.Related == null ? null : prover.Map(failure.Related));
        }

        return new MethodCheck(contract.Report(input, prover.Obligations, reference.Dependencies, diagnostic == null), diagnostic);
    }
}
