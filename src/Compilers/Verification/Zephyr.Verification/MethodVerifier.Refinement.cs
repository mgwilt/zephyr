using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private State BindReviewedInputs(MethodVerifier reviewed)
    {
        State entry = reviewed._entry.Fork();
        for (int i = 0; i < _method.Symbol.Parameters.Length; i++)
        {
            entry.Bindings[_method.Symbol.Parameters[i]] = entry.Bindings[reviewed._method.Symbol.Parameters[i]];
        }

        return entry;
    }

    // Both implementations have already been verified independently. This
    // proof uses the two contracts alone. A caller can rely on any result
    // admitted by the specification of the replacement.
    internal void CheckRefinement(MethodVerifier reviewed)
    {
        _symbolPrefix = "$candidate.";
        ValidateEffects(reviewed._method);
        reviewed.PrepareContract();
        State entry = BindReviewedInputs(reviewed);

        // Preserve the old input domain, including any implied separation.
        CheckExclusive(_method, entry, _method.Location, "ZPH3003");
        foreach (Clause clause in _method.OfKind("Requires"))
        {
            BoolExpr required = Eval(clause.Expression, entry, new Frame(entry)).Condition;
            _prover.Prove(entry, required, "ZPH3003",
                $"A previously valid input can violate '{_compilation.OriginalText(clause.Expression.Syntax)}'.",
                clause.Location, "Accept every input permitted by the reviewed contract.", reviewed._method.Location);
        }

        if (_method.IsModel)
        {
            Value before = reviewed.Eval(reviewed._method.Definition!, reviewed._entry, new Frame(reviewed._entry));
            Value after = Eval(_method.Definition!, entry, new Frame(entry));
            _prover.Track("$reviewed", before.WithNames(reviewed._method.Symbol.ReturnType));
            _prover.Track("$candidate", after.WithNames(_method.Symbol.ReturnType));
            _prover.Prove(entry, EqualValues(before, after), "ZPH3004",
                "A model can produce a different value for an existing caller.", _method.Location,
                "Keep the reviewed model's meaning on its input domain.", reviewed._method.Location);
            return;
        }

        if (reviewed._method.DependsOn is { } dependency)
        {
            CheckDependencyRefinement(reviewed, dependency, entry);
        }

        State exit = entry.Fork();
        CheckWriteRefinement(reviewed, entry, exit);
        CheckExceptionRefinement(reviewed, entry, exit);
        Value? result = RefinementResult(reviewed, entry);
        if (result != null)
        {
            _prover.Track("$allowedResult", result.Value);
        }

        // A new output store is arbitrary inside the candidate's write set.
        // Assume only the candidate's promises, never its implementation.
        foreach (Clause clause in _method.OfKind("Ensures"))
        {
            BoolExpr promise = Eval(clause.Expression, exit, new Frame(entry, true, result)).Condition;
            Assume(exit, promise);
        }

        foreach (Clause clause in reviewed._method.OfKind("Ensures"))
        {
            BoolExpr property = reviewed.Eval(clause.Expression, exit, new Frame(reviewed._entry, true, result)).Condition;
            _prover.Prove(exit, property, "ZPH3004",
                $"The new contract allows an outcome that violates '{reviewed._compilation.OriginalText(clause.Expression.Syntax)}'.",
                _method.Location, "Strengthen the new guarantees or narrow the write set. The witness is an allowed outcome.",
                clause.Location);
        }
    }

    private void ValidateEffects(MethodContract reviewed)
    {
        static IEnumerable<string> Declarations(MethodContract method) =>
            method.PublicContract.Where(c => c.StartsWith("enum ", StringComparison.Ordinal) ||
                c.StartsWith("readonly record struct ", StringComparison.Ordinal));

        if (reviewed.IsModel != _method.IsModel || reviewed.IsRefinement && !_method.IsRefinement ||
            !Declarations(reviewed).SequenceEqual(Declarations(_method)) ||
            reviewed.CheckedEntryPoint && !_method.CheckedEntryPoint || reviewed.NoAlloc && !_method.NoAlloc ||
            reviewed.Total && !_method.Total || reviewed.NoThrow && !_method.NoThrow || reviewed.Pure && !_method.Pure)
        {
            throw new VerificationFailure("ZPH3005", "The candidate changes a model, enum or record, removes a refinement or drops a reviewed effect.",
                _method.Location, DiagnosticHelp.Explain("ZPH3005"), related: reviewed.Location);
        }
    }

    private void CheckExceptionRefinement(MethodVerifier reviewed, State entry, State exit)
    {
        var exceptions = _method.OfKind("ThrowsWhen").Select(clause =>
            (Type: clause.Call.TargetMethod.TypeArguments[0].ToDisplayString(),
             Condition: Eval(clause.Expression, entry, new Frame(entry)).Condition)).ToArray();
        var types = reviewed._exceptions.Select(item => item.Type.ToDisplayString()).Concat(exceptions.Select(e => e.Type));
        State arbitraryStore = exit.Fork();
        foreach (string type in types.Distinct(StringComparer.Ordinal))
        {
            BoolExpr prior = Z.AnyOf(reviewed._exceptions.Where(e => e.Type.ToDisplayString() == type)
                .Select(e => e.Condition));
            BoolExpr current = Z.AnyOf(exceptions.Where(e => e.Type == type).Select(e => e.Condition));
            _prover.Prove(entry, Z.MkEq(prior, current), "ZPH3006", $"The exact throw condition for '{type}' can change.",
                _method.Location, DiagnosticHelp.Explain("ZPH3006"), reviewed._method.Location);
            CheckExceptionalGuarantees(reviewed, entry, arbitraryStore.Fork(current), type);
            Assume(exit, Z.MkNot(current));
        }
    }

    private void CheckExceptionalGuarantees(MethodVerifier reviewed, State entry, State exit, string type)
    {
        // Each exception type has its own arbitrary final store. Normal
        // postconditions and other exception cases cannot constrain it.
        IEnumerable<Clause> Promises(MethodContract method) => method.OfKind("EnsuresOnThrow")
            .Where(c => c.Call.TargetMethod.TypeArguments[0].ToDisplayString() == type);
        foreach (Clause clause in Promises(_method))
        {
            Assume(exit, Eval(clause.Expression, exit, new Frame(entry, true)).Condition);
        }

        foreach (Clause clause in Promises(reviewed._method))
        {
            BoolExpr property = reviewed.Eval(clause.Expression, exit, new Frame(reviewed._entry, true)).Condition;
            _prover.Prove(exit, property, "ZPH3004",
                $"On '{type}', the candidate can lose '{reviewed._compilation.OriginalText(clause.Expression.Syntax)}'.",
                _method.Location, "Preserve the exceptional postcondition or narrow the write set.", clause.Location);
        }
    }

    private void CheckWriteRefinement(MethodVerifier reviewed, State entry, State exit)
    {
        foreach (IParameterSymbol parameter in _method.ExclusiveParameters)
        {
            Allow(entry.Bindings[parameter].Buffer!, parameter.Locations[0]);
        }

        foreach (Clause clause in _method.OfKind("Modifies"))
        {
            Allow(GetBuffer(Eval(clause.Expression, entry, new Frame(entry)), clause.Expression), clause.Location);
        }

        void Allow(BufferView region, Location location)
        {
            // Compare with the union. A candidate can merge two adjacent
            // permissions without gaining access to any additional element.
            BitVecExpr address = Z.MkBVConst(FreshName("writeAddress"), 64);
            BoolExpr Inside(BufferView buffer) =>
                Z.MkAnd(Z.MkBVUGE(address, buffer.Address), Z.MkBVULT(address, End(buffer)));
            BoolExpr allowed = Z.AnyOf(reviewed._writes.Where(v => v.Element == region.Element).Select(Inside));
            _prover.Prove(entry, Z.MkImplies(Inside(region), allowed), "ZPH3007",
                "The new contract permits writes outside the reviewed regions.", location,
                DiagnosticHelp.Explain("ZPH3007"), reviewed._method.Location);
            ReplaceRegion(exit, region, FreshMemory(region.Element));
        }
    }

    private Value? RefinementResult(MethodVerifier reviewed, State entry)
    {
        if (_method.Symbol.ReturnsVoid)
        {
            return null;
        }

        if (reviewed._borrow is { } original)
        {
            BufferView current = BorrowedView(_method, entry)!;
            _prover.Prove(entry, SameView(original, current), "ZPH3007",
                "The candidate may lend a different span.", _method.Location, DiagnosticHelp.Explain("ZPH3007"),
                reviewed._method.OfKind("Borrows").Single().Location);
            return Value.View(current);
        }

        return FreshValue(_method.Symbol.ReturnType, "result", _method.Location);
    }
}
