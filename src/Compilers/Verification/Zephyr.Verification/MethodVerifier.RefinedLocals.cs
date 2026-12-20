using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed record ValueRefinement(
        ISymbol Subject, IOperation Condition, Location Initializer, HashSet<ISymbol> Dependencies);

    private readonly Dictionary<ISymbol, ValueRefinement> _refinements = new(SymbolEqualityComparer.Default);

    private void RegisterParameterRefinement(IInvocationOperation call)
    {
        if (call.Arguments is not [{ Parameter.Ordinal: 0, Value: IParameterReferenceOperation parameter },
            { Parameter.Ordinal: 1, Value: { } condition }] ||
            !SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, _method.Symbol) ||
            !(IsScalar(parameter.Type) || ProductShape.IsProduct(parameter.Type)))
        {
            throw new VerificationFailure("ZPH1003", "RequiresRefinement expects a value parameter followed by its predicate.",
                call.Syntax.GetLocation());
        }

        RegisterRefinement(parameter.Parameter, condition, parameter.Syntax.GetLocation());
    }

    // Validate the marker and collect live dependencies even in unreachable
    // code. Storage contents can change through aliases. Only the descriptor
    // properties of a buffer depend solely on the binding.
    private void RegisterRefinement(IInvocationOperation call)
    {
        if (call.Arguments is not [{ Parameter.Ordinal: 0, Value: ILocalReferenceOperation local },
            { Parameter.Ordinal: 1, Value: { } condition }] ||
            !(IsScalar(local.Type) || ProductShape.IsProduct(local.Type)) ||
            PrecedingDeclaration(call, local.Local)?.Initializer is not { } initializer)
        {
            throw new VerificationFailure("ZPH1003", "Refine must immediately follow an initialized scalar, tuple or record local.",
                call.Syntax.GetLocation(), "Refine the single local declared by the preceding statement.");
        }

        RegisterRefinement(local.Local, condition, initializer.Value.Syntax.GetLocation());
    }

    private void RegisterRefinement(ISymbol subject, IOperation condition, Location initializer)
    {
        var dependencies = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (IOperation part in condition.DescendantsAndSelf())
        {
            if (part is IAnonymousFunctionOperation or IAssignmentOperation or IIncrementOrDecrementOperation ||
                part is IDeclarationPatternOperation { DeclaredSymbol: not null } or
                    IRecursivePatternOperation { DeclaredSymbol: not null } or IListPatternOperation { DeclaredSymbol: not null })
            {
                throw VerificationFailure.Unsupported(part, "A local refinement cannot introduce bindings or change state.");
            }

            if (ReferencedVariable(part) is not { } symbol)
            {
                continue;
            }

            if (!IsScalar(part.Type) && !ProductShape.IsProduct(part.Type) &&
                !(ElementType(part.Type) != null && part.Parent is IPropertyReferenceOperation { Property.Name: "Length" or "IsEmpty" }))
            {
                throw VerificationFailure.Unsupported(part,
                    "Use scalar values, tuples, records or buffer lengths in local refinements. Use a loop invariant for memory contents.");
            }

            dependencies.Add(symbol);
        }

        if (!dependencies.Contains(subject))
        {
            throw new VerificationFailure("ZPH1003", $"The refinement must refer to '{subject.Name}'.",
                condition.Syntax.GetLocation(), "Use an assertion to check an unrelated fact.");
        }

        if (!_refinements.TryAdd(subject, new ValueRefinement(subject, condition, initializer, dependencies)))
        {
            throw new VerificationFailure("ZPH1003", $"'{subject.Name}' already has a refinement.",
                condition.Syntax.GetLocation(), "Combine the predicates into one condition.");
        }
    }

    private void CheckInitialRefinement(IInvocationOperation marker, State state)
    {
        var local = (ILocalReferenceOperation)marker.Arguments[0].Value;
        ValueRefinement refinement = _refinements[local.Local];
        CheckRefinement(refinement, state, refinement.Initializer);
    }

    // Deconstruction is one source update. Check the final bindings after
    // all RHS evaluations and conversions, including tuple-field writes.
    private void CheckUpdatedRefinements(IOperation expression, State state, ISymbol? output = null)
    {
        if (_refinements.Count == 0)
        {
            return;
        }

        IOperation? target = expression switch
        {
            IAssignmentOperation assignment => assignment.Target,
            IIncrementOrDecrementOperation change => change.Target,
            _ => null
        };

        ISymbol? assigned = output ?? expression switch
        {
            IInvocationOperation { TargetMethod.Name: "Ghost" } marker when MethodContract.IsMarker(marker.TargetMethod) =>
                ReadGhost(marker).Target,
            _ when target is IFieldReferenceOperation { Instance: { } receiver } => ReferencedVariable(receiver),
            _ when target != null => ReferencedVariable(target),
            _ => null
        };
        if (assigned == null && expression is not IDeconstructionAssignmentOperation)
        {
            return;
        }

        foreach (ValueRefinement refinement in _refinements.Values)
        {
            if (state.Bindings.ContainsKey(refinement.Subject) &&
                (assigned != null ? refinement.Dependencies.Contains(assigned) :
                    target!.DescendantsAndSelf().Any(part => ReferencedVariable(part) is { } symbol &&
                        refinement.Dependencies.Contains(symbol))))
            {
                CheckRefinement(refinement, state, expression.Syntax.GetLocation());
            }
        }
    }

    private void CheckLoopRefinements(State state, Location location, bool assume)
    {
        foreach (ValueRefinement refinement in _refinements.Values)
        {
            if (state.Bindings.ContainsKey(refinement.Subject))
            {
                CheckRefinement(refinement, state, location, assume);
            }
        }
    }

    private void CheckRefinement(ValueRefinement refinement, State state, Location location, bool assume = false)
    {
        BoolExpr condition = Eval(refinement.Condition, state, new Frame(_entry, true)).Condition;
        if (!assume)
        {
            foreach (ISymbol symbol in refinement.Dependencies)
            {
                if (state.Bindings.TryGetValue(symbol, out Value value) && value.Buffer == null)
                {
                    _prover.Track("$local." + symbol.Name, value);
                }
            }

            _prover.Prove(state, condition, "ZPH2019", $"The refinement of '{refinement.Subject.Name}' may fail.",
                location, DiagnosticHelp.Explain("ZPH2019"), refinement.Condition.Syntax.GetLocation());
            foreach (ISymbol symbol in refinement.Dependencies)
            {
                _prover.Untrack("$local." + symbol.Name);
            }
        }

        Assume(state, condition);
    }
}
