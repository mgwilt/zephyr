using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly string _witnessPrefix = "";

    // Self-composition needs two independent sets of parameters, heaps,
    // locals, loop heads and path choices. Only the interpretation of
    // deterministic functions is shared. In particular, two spans with
    // identical addresses need not contain the same bytes in the two runs.
    private MethodVerifier(MethodVerifier first)
        : this(first._compilation, first._method, first._contracts, first._prover, first._options, first._cancellation)
    {
        _functions = first._functions;
        _symbolPrefix = "other.";
        _witnessPrefix = Prover.OtherRun;
    }

    private Value Observe(MethodContract method, Clause dependency, State entry)
    {
        static bool Comparable(ITypeSymbol? type) => IsScalar(type) || ProductShape.IsProduct(type);

        if (!method.Total || !method.Pure || method.HasWrites || !Comparable(method.Symbol.ReturnType) ||
            !Comparable(dependency.Expression.Type) || method.OfKind("DependsOn").Skip(1).Any())
        {
            throw new VerificationFailure("ZPH1017", "Invalid result dependency.", dependency.Location,
                DiagnosticHelp.Explain("ZPH1017"));
        }

        return Eval(dependency.Expression, entry.Fork(), new Frame(entry)).WithNames(dependency.Expression.Type!);
    }

    private void VerifyDependency(IBlockOperation block, Clause dependency)
    {
        Value observation = Observe(_method, dependency, _entry);
        var other = new MethodVerifier(this);
        other.PrepareInputs();
        other.AssumeRequirements();
        other.PrepareEffects();
        Value second = other.Observe(_method, dependency, other._entry);
        other.VerifyBody(block, other._entry.Fork());

        // Each run may return through any exit, even at different loop
        // heads. Two disjunctions cover every pair without constructing
        // a separate proof obligation per pair of return statements.
        (Value output, BoolExpr returns) = PossibleResults();
        (Value alternative, BoolExpr otherReturns) = other.PossibleResults();
        var pair = new State(Z.MkAnd(returns, otherReturns, EqualValues(observation, second)));
        _prover.Track("$observation", observation);
        _prover.Track("$otherObservation", second);
        _prover.Track("$result", output);
        _prover.Track("$otherResult", alternative);
        _prover.Prove(pair, EqualValues(output, alternative), "ZPH2021",
            "Two valid inputs with the same observation can give different results.", dependency.Location,
            DiagnosticHelp.Explain("ZPH2021"), _method.Location);
        _prover.Untrack("$observation");
        _prover.Untrack("$otherObservation");
        _prover.Untrack("$result");
        _prover.Untrack("$otherResult");
        _prover.UntrackOtherRun();
    }

    private (Value Output, BoolExpr Returns) PossibleResults()
    {
        Value output = FreshValue(_method.Symbol.ReturnType, "output", _method.Location);
        BoolExpr returns = Z.AnyOf(_sourceReturns.Select(exit =>
            Z.MkAnd(exit.Path, EqualValues(output, exit.Result!.Value))));
        return (output, returns);
    }

    // The candidate can forget distinctions allowed by the reviewed
    // observation. Distinguishing a previously equal pair is a weakening,
    // even when the current implementation happens to return a constant.
    private void CheckDependencyRefinement(MethodVerifier reviewed, Clause prior, State entry)
    {
        if (_method.DependsOn is not { } next)
        {
            throw new VerificationFailure("ZPH3009", "The replacement drops a result dependency.", _method.Location,
                DiagnosticHelp.Explain("ZPH3009"), related: prior.Location);
        }

        var other = new MethodVerifier(reviewed);
        other.PrepareInputs();
        other.AssumeRequirements();
        State otherEntry = BindReviewedInputs(other);
        Value before = reviewed.Observe(reviewed._method, prior, reviewed._entry);
        Value otherBefore = other.Observe(reviewed._method, prior, other._entry);
        Value after = Observe(_method, next, entry);
        Value otherAfter = Observe(_method, next, otherEntry);
        var pair = new State(Z.MkAnd(entry.Path, otherEntry.Path, EqualValues(before, otherBefore)));
        _prover.Track("$reviewedObservation", before);
        _prover.Track("$candidateObservation", after);
        _prover.Track("$otherCandidateObservation", otherAfter);
        _prover.Prove(pair, EqualValues(after, otherAfter), "ZPH3009",
            "The new observation distinguishes inputs that the reviewed contract keeps equal.", next.Location,
            DiagnosticHelp.Explain("ZPH3009"), prior.Location);
        _prover.Untrack("$reviewedObservation");
        _prover.Untrack("$candidateObservation");
        _prover.Untrack("$otherCandidateObservation");
        _prover.UntrackOtherRun();
    }
}
