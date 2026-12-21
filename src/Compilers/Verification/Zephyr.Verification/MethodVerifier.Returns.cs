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

    private BoolExpr SameResult(Value? result, SourceReturn source) =>
        result == null ? Z.MkTrue() :
            result.Value.Buffer is { } span ? SameView(source.Result!.Value.Buffer!, span) :
            EqualValues(result.Value, source.Result!.Value);

    // The source termination proof guarantees a return for each valid
    // input. Loop invariants overapproximate the reachable exit states.
    // Agreement with one such state would be unsound. Require agreement
    // for every possible source exit on this candidate path.
    private void CompareLoopExits(State state, Value? result, int? offset = null)
    {
        string label = "$" + _prover.Layer;
        foreach (SourceReturn source in _sourceReturns)
        {
            if (offset == null)
            {
                // Bound the product of the two sets of source exits.
                CountPath(_method.Location);
            }

            if (result is { Buffer: null } actual)
            {
                _prover.Track("$source", source.Result!.Value);
                _prover.Track(label, actual.WithNames(_method.Symbol.ReturnType));
            }

            BoolExpr same = Z.MkAnd(SameMemory(state, source.State, assumePath: true), SameResult(result, source));
            _prover.Prove(state.Fork(source.Path), same, "ZPH4002",
                offset == null ? "The two implementations can disagree at their exits." :
                    $"CIL at IL_{offset:x4} can differ from an exit of the source loop.", _method.Location,
                "Preserve the result and writes on every return. Strengthen the loop invariants if needed.",
                preferLinear: _writes.Count != 0, compareExits: true);
            _prover.Untrack("$source");
            _prover.Untrack(label);
            _prover.ClearMemoryComparisons();
        }
    }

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
            Z.MkAnd(source.Path, SameMemory(state, source.State), SameResult(result, source))).ToArray());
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
