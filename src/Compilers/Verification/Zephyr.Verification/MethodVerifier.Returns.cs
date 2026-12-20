using System.Collections.Generic;
using System.Linq;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed record SourceReturn(State State, Value? Result)
    {
        public BoolExpr Path => State.Path;
    }

    private readonly List<SourceReturn> _sourceReturns = [];

    private Value? CompareReturn(State state, Value? result, string code, string message, string hint)
    {
        // A compiled return can use only source exits derived from the
        // same entry or arbitrary loop head without crossing another guard.
        SourceReturn[] returns = _sourceReturns.Where(r => r.State.Origin == state.Origin).ToArray();
        if (result is { Buffer: null } returnedValue && returns.Length > 0)
        {
            Value expected = returns[0].Result!.Value;
            foreach (SourceReturn alternative in returns.Skip(1))
            {
                expected = SelectValue(alternative.Path, alternative.Result!.Value, expected, _method.Location);
            }

            _prover.Track("$source", expected);
            _prover.Track("$" + _prover.Layer, returnedValue.WithNames(_method.Symbol.ReturnType));
        }

        BoolExpr matches = returns.Length == 0 ? Z.MkFalse() : Z.MkOr(returns.Select(source =>
            Z.MkAnd(source.Path, SameMemory(state, source.State),
                result == null ? Z.MkTrue() :
                result.Value.Buffer is { } spanResult ? SameView(source.Result!.Value.Buffer!, spanResult) :
                EqualValues(result.Value, source.Result!.Value))).ToArray());
        // Bulk writes compare two whole-memory updates at an arbitrary
        // element. Congruence of reads at equal offsets often suffices.
        _prover.Prove(state, matches, code, message, _method.Location, hint, preferLinear: _hasBulkWrite);
        _prover.Untrack("$source");
        _prover.Untrack("$" + _prover.Layer);
        _prover.ClearMemoryComparisons();

        // A unique matching exit proves the compiled result has precisely
        // the source value. Only now can it inherit a checked widening.
        return result is { Type: { } type } actual && returns is [{ Result: { Exact: { } exact } source }] &&
            source.Type == type ? actual with { Exact = exact } : result;
    }
}
