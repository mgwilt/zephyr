using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // A lexical borrow ends on every path leaving its block, including paths
    // collected separately for switch breaks and loop continues. Moved outer
    // variables stay unavailable after the block.
    private List<State> ExecuteBlock(IBlockOperation block, State state, int skip = 0)
    {
        _breaks.TryPeek(out List<State>? breaks);
        _continues.TryPeek(out List<State>? continues);
        int breakCount = breaks?.Count ?? 0;
        int continueCount = continues?.Count ?? 0;
        List<State> exits = ExecuteSequence(block.Operations.Skip(skip), [state]);
        if (!block.Locals.IsEmpty)
        {
            foreach (State exit in exits)
            {
                Leave(exit);
            }

            for (int i = breakCount; i < breaks?.Count; i++)
            {
                Leave(breaks[i]);
            }

            for (int i = continueCount; i < continues?.Count; i++)
            {
                Leave(continues[i]);
            }
        }

        return exits;

        void Leave(State exit)
        {
            foreach (ILocalSymbol local in block.Locals)
            {
                if (_ghosts.Contains(local) || _refinements.ContainsKey(local))
                {
                    exit.Bindings.Remove(local);
                }
            }

            if (!exit.Loans.IsEmpty)
            {
                exit.Loans = exit.Loans.RemoveAll(loan => block.Locals.Contains(loan.Local, SymbolEqualityComparer.Default));
            }

            if (!exit.Moved.IsEmpty)
            {
                exit.Moved = exit.Moved.RemoveRange(block.Locals);
            }
        }
    }

    private static IVariableDeclaratorOperation OwnershipDeclaration(IInvocationOperation call)
    {
        if (call.Arguments is [{ Value: ILocalReferenceOperation local }] &&
            PrecedingDeclaration(call, local.Local) is { } variable)
        {
            return variable;
        }

        throw new VerificationFailure("ZPH1003", $"{call.TargetMethod.Name} must follow the declaration of the named local.",
            call.Syntax.GetLocation(), "Use a single initialized local in a block.");
    }

    private void ExecuteOwnership(IInvocationOperation call, State state)
    {
        IVariableDeclaratorOperation variable = OwnershipDeclaration(call);
        ILocalSymbol local = variable.Symbol;
        Location location = variable.Syntax.GetLocation();
        BufferView? view = state.Bindings[local].Buffer;
        if (call.TargetMethod.Name == "Borrow")
        {
            if (view == null || !IsSpan(local.Type))
            {
                throw new VerificationFailure("ZPH2017", "A borrow needs a Span<T> or ReadOnlySpan<T> local.", location);
            }

            bool writable = local.Type.Name == "Span";
            if (writable)
            {
                RequireWritable(state, view, location);
            }
            else
            {
                CheckLoanAccess(state, view, location, write: false);
            }

            state.Loans = state.Loans.Add(new Loan(local, view, writable, location));
            state.Bindings[local] = Value.View(view with { Borrower = local });
            return;
        }

        IOperation source = variable.Initializer!.Value;
        if (view == null || ReferencedVariable(source) is not { } previous ||
            !SymbolEqualityComparer.Default.Equals(source.Type, local.Type))
        {
            throw new VerificationFailure("ZPH2016", "A move requires an array or span variable of the same type.", location,
                "Move a complete binding. Use a scoped borrow for a slice.");
        }

        // Induction over an outer binding cannot forget its moved status.
        for (IOperation? parent = call.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is ILoopOperation && !parent.Syntax.Span.Contains(previous.Locations[0].SourceSpan))
            {
                throw new VerificationFailure("ZPH2016", $"Cannot move '{previous.Name}' from outside this loop.", location,
                    "Move before the loop or use a scoped borrow within one iteration.");
            }
        }

        var visible = _method.Model.LookupSymbols(location.SourceSpan.Start).ToHashSet(SymbolEqualityComparer.Default);
        foreach ((ISymbol alias, Value binding) in state.Bindings)
        {
            if (binding.Buffer is not { Snapshot: null } other || other.Element != view.Element || state.Moved.ContainsKey(alias) ||
                SymbolEqualityComparer.Default.Equals(alias, previous) || SymbolEqualityComparer.Default.Equals(alias, local) ||
                !visible.Contains(alias))
            {
                continue;
            }

            _prover.Prove(state, Disjoint(view, other), "ZPH2016",
                $"Moving '{previous.Name}' can leave a live alias in '{alias.Name}'.", location,
                "End the alias's scope, establish separation, or borrow the needed range.", alias.Locations[0]);
        }

        state.Moved = state.Moved.SetItem(previous, location);
    }

    private static void CheckLoanEscape(Value? value, Location location)
    {
        if (value?.Buffer?.Borrower is { } borrower)
        {
            throw new VerificationFailure("ZPH2017", $"A view of '{borrower.Name}' cannot escape its borrow.", location,
                "Use the view directly in this scope. End the borrow before storing or returning a new view.",
                related: borrower.Locations[0]);
        }
    }

    // Apply the rule to the actual accessed range. The owner can still read
    // or write disjoint cells while a subrange is lent to a scoped writer.
    private void CheckLoanAccess(State state, BufferView region, Location location, bool write, BitVecExpr? index = null)
    {
        if (state.Loans.IsEmpty || _prover.Layer is not ("source" or "expanded-source" or "lemma"))
        {
            return;
        }

        if (index != null)
        {
            region = region with { Offset = region.Relative(index), Length = Z.MkBV(1, 32) };
        }

        foreach (Loan loan in state.Loans)
        {
            if (region.Element != loan.View.Element || !write && !loan.Writable ||
                SymbolEqualityComparer.Default.Equals(region.Borrower, loan.Local) && loan.Writable)
            {
                continue;
            }

            string operation = write ? "write" : "read";
            string kind = loan.Writable ? "writable" : "shared";
            _prover.Prove(state, Disjoint(region, loan.View), "ZPH2017",
                $"This {operation} may overlap the {kind} borrow '{loan.Local.Name}'.", location,
                DiagnosticHelp.Explain("ZPH2017"), loan.Location);
        }
    }
}
