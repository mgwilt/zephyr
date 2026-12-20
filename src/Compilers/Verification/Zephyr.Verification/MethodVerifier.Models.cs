using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly HashSet<MethodContract> _activeModels = [];
    private int _expansions;

    private static void CheckModel(MethodContract model)
    {
        if (model.Definition == null || !model.Symbol.IsStatic ||
            !(IsScalar(model.Symbol.ReturnType) || ProductShape.IsProduct(model.Symbol.ReturnType)) ||
            model.HasWrites || model.Clauses.Any(c => c.Kind != "Requires"))
        {
            throw new VerificationFailure("ZPH1012", $"Invalid model definition for '{model.Name}'.", model.Location,
                "Use optional Requires clauses followed by a single pure return expression.");
        }
    }

    // Executable code and erased specifications expand exactly the same bound
    // expression. No model introduces an axiom or an unconstrained return value.
    private Value ExpandModel(MethodContract model, Value[] arguments, State state, Location location)
    {
        CheckModel(model);
        if (!_activeModels.Add(model))
        {
            throw new VerificationFailure("ZPH1012", $"Recursive model expansion of '{model.Name}'.", location,
                "Remove the cycle. For recursive implementations use a verified method with a decreasing measure.",
                related: model.Location);
        }

        try
        {
            // Keep deeply nested or exponentially repeated definitions from
            // exhausting the verifier before control reaches a solver check.
            if (_activeModels.Count > 64 || ++_expansions > _options.MaxPaths)
            {
                throw new VerificationFailure("ZPH1007", "The model expansion budget was exhausted.", location,
                    "Factor the definition into fewer calls or increase the path budget. Models may nest up to 64 deep.");
            }

            State initial = BindCall(model, arguments, state, location);
            return Eval(model.Definition!, initial, new Frame(initial));
        }
        finally
        {
            _activeModels.Remove(model);
        }
    }

    private State BindCall(MethodContract callee, Value[] arguments, State state, Location location)
    {
        State initial = state.Fork();
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i].Buffer is { } buffer)
            {
                RequireInitialized(state, buffer, location);
            }

            initial.Bindings[callee.Symbol.Parameters[i]] = arguments[i];
        }

        CheckExclusive(callee, initial, location);
        foreach (Clause clause in callee.OfKind("Requires"))
        {
            BoolExpr condition = Eval(clause.Expression, initial, new Frame(initial)).Condition;
            _prover.Prove(initial, condition, "ZPH2002",
                $"Call to '{callee.Name}' may violate '{_compilation.OriginalText(clause.Expression.Syntax)}'.", location,
                "Guard this call or establish the missing precondition in the caller.", clause.Location);
        }

        return initial;
    }
}
