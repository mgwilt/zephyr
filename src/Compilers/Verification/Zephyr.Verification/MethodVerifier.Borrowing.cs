using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Return a view in the caller's existing address space. This transfers
    // knowledge of aliasing, never a new permission to modify the storage.
    private BufferView? BorrowedView(MethodContract method, State entry)
    {
        Clause[] clauses = method.OfKind("Borrows").ToArray();
        ITypeSymbol result = method.Symbol.ReturnType;
        if (!IsSpan(result) && clauses.Length == 0)
        {
            return null;
        }

        if (clauses.Length != 1 || method.HasWrites || !IsSpan(result) || ElementType(result) == null)
        {
            throw new VerificationFailure("ZPH2014", "A span result requires exactly one Borrows clause and no write permissions.",
                clauses.FirstOrDefault()?.Location ?? method.Location);
        }

        Clause clause = clauses[0];
        IOperation expression = clause.Expression;
        if (expression.Type is not INamedTypeSymbol source || !IsSpan(source) ||
            !SymbolEqualityComparer.Default.Equals(source.TypeArguments[0], ((INamedTypeSymbol)result).TypeArguments[0]) ||
            result.Name == "Span" && source.Name != "Span")
        {
            throw new VerificationFailure("ZPH2014", "The borrowed view must have compatible element type and mutability.",
                clause.Location, "Use an input span or slice. A writable result needs a writable source.");
        }

        BufferView view = GetBuffer(Eval(expression, entry, new Frame(entry)), expression);
        if (!method.Symbol.Parameters.Any(p => entry.Bindings[p].Buffer is { } argument &&
            argument.Base.Equals(view.Base) && Equals(argument.Snapshot, view.Snapshot) &&
            Equals(argument.LiteralBase, view.LiteralBase)))
        {
            throw new VerificationFailure("ZPH2014", "The declared return view must originate from an input buffer.",
                clause.Location);
        }

        return view;
    }

    private BoolExpr SameView(BufferView expected, BufferView actual) =>
        Equals(expected.LiteralBase, actual.LiteralBase)
            ? Z.MkAnd(Z.MkEq(expected.Address, actual.Address), Z.MkEq(expected.Length, actual.Length))
            : Z.MkFalse();

    private void CheckBorrow(State state, Value? result, Location location)
    {
        if (result?.Buffer is not { } returned || returned.Element != _borrow!.Element)
        {
            throw new VerificationFailure("ZPH2014", "Expected a returned span of the declared element type.", location);
        }

        _prover.Track("$borrow", Value.View(_borrow));
        _prover.Prove(state, SameView(_borrow, returned), "ZPH2014",
            "The returned span may refer to a different region than the declared borrow.", location,
            "Return the same backing region, starting position and element count.", _method.OfKind("Borrows").Single().Location);
        _prover.Untrack("$borrow");
    }
}
