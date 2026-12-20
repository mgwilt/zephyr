using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly HashSet<ILocalSymbol> _ghosts = new(SymbolEqualityComparer.Default);
    private readonly record struct GhostBinding(ILocalSymbol Target, IOperation Expression, bool Declaration);

    private static VerificationFailure InvalidGhost(IOperation operation, string message) =>
        new("ZPH2018", message, operation.Syntax.GetLocation(), DiagnosticHelp.Explain("ZPH2018"));

    private static GhostBinding ReadGhost(IInvocationOperation call)
    {
        if (call.Parent is not IExpressionStatementOperation { Parent: IBlockOperation } ||
            call.Arguments is not [
                {
                    Value: IInvocationOperation
                    {
                        TargetMethod.Name: "Bind",
                        Arguments: [{ Parameter.Ordinal: 0, Value: { } target }, { Parameter.Ordinal: 1, Value: { } expression }]
                    } binding
                }] || !MethodContract.IsMarker(binding.TargetMethod))
        {
            throw InvalidGhost(call, "Expected a single proof binding in a block.");
        }

        bool declaration = target is IDeclarationExpressionOperation;
        if ((target is IDeclarationExpressionOperation variable ? variable.Expression : target)
            is not ILocalReferenceOperation { Local.RefKind: RefKind.None } local ||
            !(IsScalar(local.Type) || ProductShape.IsProduct(local.Type) || ElementType(local.Type) != null))
        {
            throw InvalidGhost(target, "A ghost binding needs a scalar, tuple or buffer local.");
        }

        return new GhostBinding(local.Local, expression, declaration);
    }

    private void RegisterGhost(IInvocationOperation call)
    {
        GhostBinding binding = ReadGhost(call);
        if (binding.Declaration)
        {
            _ghosts.Add(binding.Target);
        }
        else if (!_ghosts.Contains(binding.Target) || ElementType(binding.Target.Type) != null)
        {
            throw InvalidGhost(call, "Only a previously declared scalar or tuple ghost local can be updated.");
        }
    }

    // Check every use, including assignment targets and unreachable paths.
    // The ordinary C# definite assignment check also rejects many direct reads,
    // but executable writes could otherwise turn a ghost into a runtime local.
    private void CheckGhostReferences(IMethodBodyOperation body)
    {
        if (_ghosts.Count == 0)
        {
            return;
        }

        foreach (ILocalReferenceOperation reference in body.Descendants().OfType<ILocalReferenceOperation>())
        {
            if (!_ghosts.Contains(reference.Local))
            {
                continue;
            }

            for (IOperation? op = reference.Parent; ; op = op.Parent)
            {
                if (op == null || op is IInvocationOperation { TargetMethod.Name: "Old" } old &&
                    MethodContract.IsMarker(old.TargetMethod))
                {
                    throw InvalidGhost(reference, $"'{reference.Local.Name}' is only available in local proof statements.");
                }

                if (op is IInvocationOperation marker && (IsLemmaCall(marker) ||
                    marker.TargetMethod.Name is "Assert" or "Invariant" or "Decreases" or "Ghost" or "Refine" &&
                    MethodContract.IsMarker(marker.TargetMethod)))
                {
                    break;
                }
            }
        }
    }

    private void ExecuteGhost(IInvocationOperation call, State state)
    {
        GhostBinding binding = ReadGhost(call);
        Value value = Eval(binding.Expression, state, new Frame(_entry, true));
        if (value.Buffer is { } buffer)
        {
            RequireInitialized(state, buffer, call.Syntax.GetLocation());
            // A snapshot fixes the current contents, even across later writes
            // and moves. It never grants an additional alias to executable code.
            value = Value.View(buffer with
            {
                Snapshot = buffer.Snapshot ?? state.Memory[buffer.Element],
                Borrower = null
            });
        }

        state.Bindings[binding.Target] = value.WithNames(binding.Target.Type);
    }

    private void TrackGhosts(State state, bool track)
    {
        foreach (ILocalSymbol local in _ghosts)
        {
            string label = "$ghost." + local.Name;
            if (track && state.Bindings.TryGetValue(local, out Value value))
            {
                _prover.Track(label, value);
            }
            else
            {
                _prover.Untrack(label);
            }
        }
    }
}
