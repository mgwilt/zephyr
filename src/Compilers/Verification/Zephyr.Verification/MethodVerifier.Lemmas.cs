using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private bool IsLemmaCall(IInvocationOperation call) =>
        _contracts.TryGetValue(call.TargetMethod, out MethodContract? target) && target.IsLemma;

    private static VerificationFailure InvalidLemma(Location location, string message) =>
        new("ZPH1014", message, location, DiagnosticHelp.Explain("ZPH1014"));

    private void CheckProofTarget(IInvocationOperation marker)
    {
        if (marker.Parent is IExpressionStatementOperation { Parent: IBlockOperation block } statement)
        {
            int index = block.Operations.IndexOf(statement) + 1;
            if (index > 0 && index < block.Operations.Length &&
                block.Operations[index] is IExpressionStatementOperation { Operation: IInvocationOperation call } &&
                IsLemmaCall(call))
            {
                return;
            }
        }

        throw InvalidLemma(marker.Syntax.GetLocation(), "The target of 'prove' must resolve to a lemma.");
    }

    private static void CheckLemma(MethodContract lemma)
    {
        IMethodSymbol symbol = lemma.Symbol;
        if (!symbol.IsStatic || !symbol.ReturnsVoid || symbol.DeclaredAccessibility != Accessibility.Private ||
            symbol.IsGenericMethod || symbol.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams) ||
            lemma.CheckedEntryPoint || lemma.IsModel || lemma.HasWrites || !lemma.OfKind("Ensures").Any() ||
            lemma.Clauses.Any(c => c.Kind is not ("Requires" or "Ensures" or "Decreases")))
        {
            throw InvalidLemma(lemma.Location, "A proof procedure must be private, total, free of effects and establish a postcondition.");
        }

        // Any additional conditional enables the call in another build
        // configuration. A same-named source attribute cannot erase a call.
        var conditions = symbol.GetAttributes().Where(a =>
            a.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute").ToArray();
        if (!symbol.IsConditional || conditions is not [{ ConstructorArguments: [{ Value: "ZEPHYR_SPECIFICATIONS_ONLY" }] }] ||
            !MethodContract.IsFrameworkType(conditions[0].AttributeClass))
        {
            throw InvalidLemma(lemma.Location,
                "A lemma needs exactly one framework Conditional attribute with the reserved ZEPHYR_SPECIFICATIONS_ONLY symbol.");
        }
    }

    private void ApplyLemma(MethodContract lemma, IInvocationOperation call, State state)
    {
        CheckLemma(lemma);
        Dependencies.Add(lemma.Name);
        Location location = call.Syntax.GetLocation();
        // The whole call, including argument evaluation, is erased. Only
        // expressions admitted in an assertion can be evaluated here.
        Value[] arguments = Arguments(call, state, new Frame(_entry, true));
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i].Buffer is not { } first)
            {
                continue;
            }

            // The lemma is proved over one memory per element type. Old and
            // current views may coexist only when they agree on that store
            // or do not overlap. Otherwise two reads of the same location
            // could produce different values in the caller.
            for (int j = 0; j < i; j++)
            {
                if (arguments[j].Buffer is { } second && first.Element == second.Element &&
                    !(first.Snapshot ?? state.Memory[first.Element]).Equals(second.Snapshot ?? state.Memory[second.Element]))
                {
                    _prover.Prove(state, Disjoint(first, second), "ZPH1014",
                        "Overlapping lemma arguments may describe different snapshots.", location,
                        "Use disjoint slices, views of one snapshot, or pass individual values.");
                }
            }
        }

        TrackGhosts(state, track: true);
        State initial = BindCall(lemma, arguments, state, location);
        CheckRecursion(lemma, state, initial, location);
        TrackGhosts(state, track: false);
        foreach (Clause clause in lemma.OfKind("Ensures"))
        {
            BoolExpr guarantee = Eval(clause.Expression, initial, new Frame(initial, true)).Condition;
            _prover.RecordLemma(initial.Path, guarantee);
            Assume(state, guarantee);
        }
    }
}
