using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;
using Zephyr.CSharp;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private MethodVerifier(MethodVerifier reference, ZephyrCompilation input, MethodContract method,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
        : this(input, method, contracts, reference._prover, reference._options, reference._cancellation)
    {
        _entry = BindReviewedInputs(reference);
        // Share the actual parameters and caller-owned stores only. The
        // callee summaries, local allocations and arbitrary loop heads must
        // remain independent even if both revisions use the same names.
        _symbolPrefix = "candidate.";
        _witnessPrefix = "$candidate.";
    }

    // Both programs are total and nonthrowing. Their invariants may describe
    // more states than any concrete execution, but each real return is among
    // the recorded exits. Every feasible pair must agree on all observations.
    internal void CompareTotalExits(ZephyrCompilation input, MethodContract method,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
    {
        StartLayer("candidate");
        _prover.BeginCandidate();
        var candidate = new MethodVerifier(this, input, method, contracts);
        candidate.VerifyComparedBody(this);
        if (_sourceReturns.Count == 0 || candidate._sourceReturns.Count == 0)
        {
            throw new VerificationFailure("ZPH4001", "A total comparison needs a return from each revision.", _method.Location);
        }

        foreach (SourceReturn after in candidate._sourceReturns)
        {
            CompareLoopExits(after.State, after.Result);
        }
    }

    private void VerifyComparedBody(MethodVerifier reference)
    {
        if (_method.Model.GetOperation(_method.Declaration, _cancellation) is not IMethodBodyOperation body ||
            (body.BlockBody ?? body.ExpressionBody) is not { } block)
        {
            throw new VerificationFailure("ZPH4001", "The candidate has no executable body.", _method.Location);
        }

        CheckSpecificationPositions(body);
        // The lock already fixes the surface. Also check the bound predicates
        // on these exact inputs before assuming anything from the candidate.
        CheckExclusive(_method, _entry, _method.Location, "ZPH4002");
        foreach (Clause clause in _method.OfKind("Requires"))
        {
            BoolExpr required = Eval(clause.Expression, _entry, new Frame(_entry)).Condition;
            _prover.Prove(_entry, required, "ZPH4002", "An input accepted by the reference can be rejected by the candidate.",
                reference._method.Location, related: clause.Location);
            Assume(_entry, required);
        }

        CheckExclusive(_method, _entry, callSite: null);
        PrepareEffects();
        VerifyBody(block, _entry.Fork());
    }
}
