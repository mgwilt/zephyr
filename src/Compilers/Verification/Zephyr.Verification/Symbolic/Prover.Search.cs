using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class Prover
{
    private sealed record Search(BitVecExpr Length, BoolExpr Match, bool Last, BitVecExpr Result,
        BoolExpr Bounds, BoolExpr Definition);
    private readonly List<Search> _searches = [];
    private int _nextSearch;

    public int SearchCount => _searches.Count;

    // Match is a pure expression over a relative Int32 index. Its store,
    // view offsets and comparison values have already been evaluated.
    public BitVecExpr Find(State state, BitVecExpr length, bool last, Func<BitVecExpr, BoolExpr> match, Location location)
    {
        Context z = Context;
        BitVecExpr missing = z.MkBV(-1, 32);
        if (ShortLength(state, length, location) is { } count)
        {
            BitVecExpr found = missing;
            for (int n = 0; n < count; n++)
            {
                BitVecExpr position = z.MkBV(last ? n : count - n - 1, 32);
                found = (BitVecExpr)z.MkITE(match(position), position, found);
            }

            return found;
        }

        BitVecExpr index = z.MkBVConst("proof.search.index", 32);
        BoolExpr InRange(BitVecExpr i) => z.MkAnd(z.MkBVSGE(i, z.MkBV(0, 32)), z.MkBVSLT(i, length));
        BoolExpr hit = match(index);
        foreach (Search previous in _searches)
        {
            if (previous.Last != last)
            {
                continue;
            }

            if (previous.Length.Equals(length) && previous.Match.Equals(hit))
            {
                return previous.Result;
            }

            // The CIL can widen and truncate a key. Native code encodes
            // a hit as the sign of a counter valid only inside the span.
            // Prove equality at an arbitrary valid index before sharing.
            BoolExpr sameLength = z.MkEq(length, previous.Length);
            if (!sameLength.Simplify().IsTrue)
            {
                continue;
            }

            BoolExpr same = z.MkAnd(sameLength, z.MkImplies(InRange(index), z.MkEq(hit, previous.Match)));
            BoolExpr differs = z.MkNot(same);
            if ((Layer is "arm64" or "x64" || differs.Simplify().IsFalse) &&
                Check(differs, "search", "Two searches agree at every valid position.",
                    location, out _, speculative: true, preferLinear: true) == Status.UNSATISFIABLE)
            {
                return previous.Result;
            }
        }

        // There is exactly one such result for every input. It is -1
        // when no index matches. Otherwise it names a matching position
        // and excludes all earlier hits in the chosen traversal order.
        BitVecExpr result = z.MkBVConst($"proof.search.{_nextSearch++}", 32);
        BoolExpr absent = z.MkEq(result, missing);
        BoolExpr before = last ? z.MkBVSGT(index, result) : z.MkBVSLT(index, result);
        BoolExpr excluded = z.MkForall([index], z.MkImplies(z.MkAnd(InRange(index), z.MkOr(absent, before)), z.MkNot(hit)));
        BoolExpr valid = z.MkOr(absent, z.MkAnd(InRange(result), (BoolExpr)hit.Substitute(index, result)));
        _searches.Add(new Search(length, hit, last, result, z.MkOr(absent, InRange(result)), z.MkAnd(valid, excluded)));
        return result;
    }

    // A checked packet often has an explicit width. Enumerate it even
    // inside a predicate with a different key for every element. A
    // guard only applies on this path, so never cache this expansion.
    private int? ShortLength(State state, BitVecExpr length, Location location)
    {
        const int Limit = 16;
        Expr size = length.Simplify();
        if (size is BitVecNum literal)
        {
            return literal.UInt64 <= Limit ? literal.Int : null;
        }

        foreach (BoolExpr guard in Conjuncts(state.Path))
        {
            if (!guard.IsEq || guard.Args is not [BitVecExpr left, BitVecExpr right] || left.SortSize != 32)
            {
                continue;
            }

            if (right.Simplify().Equals(size))
            {
                (left, right) = (right, left);
            }

            if (left.Simplify().Equals(size) && right.Simplify() is BitVecNum { UInt64: <= Limit } count)
            {
                BoolExpr different = Context.MkAnd(guard, Context.MkNot(Context.MkEq(length, count)));
                if (Check(different, "search", "The guard fixes the exact search length.",
                    location, out _, speculative: true) == Status.UNSATISFIABLE)
                {
                    return count.Int;
                }
            }
        }

        return null;
    }

    // A decoded loop returns a counter. Only replace the arithmetic
    // that follows it with a previous result if all possible positions,
    // including -1, prove this identity. Keeping it separate prevents
    // chained searches from duplicating counter arithmetic in addresses.
    public BitVecExpr RecoverPosition(BitVecExpr decoded, Location location)
    {
        for (int i = _searches.Count - 1; i >= 0; i--)
        {
            Search search = _searches[i];
            if (decoded.Substitute(search.Result, Context.MkBV(-1, 32)).Equals(decoded))
            {
                continue;
            }

            BoolExpr different = Context.MkAnd(search.Bounds, Context.MkNot(Context.MkEq(decoded, search.Result)));
            if (Check(different, "search", "The decoded counter recovers the search position.",
                location, out _, speculative: true, preferLinear: true) == Status.UNSATISFIABLE)
            {
                return search.Result;
            }
        }

        return decoded;
    }

    // Inside a quantified expression, the result can depend on the bound
    // element. Bind it *inside* that scope. In either polarity, requiring
    // the predicate for every result satisfying the unique definition is
    // equivalent to evaluating the predicate at the actual search result.
    public BoolExpr BindSearches(int start, BoolExpr body)
    {
        for (int i = _searches.Count - 1; i >= start; i--)
        {
            Search search = _searches[i];
            body = Context.MkForall([search.Result], Context.MkImplies(search.Definition, body));
            _searches.RemoveAt(i);
        }

        return body;
    }

    // Definitions are total. Include exactly those used by this query,
    // including any earlier searches in its lengths, keys or snapshots.
    // In particular, a native domain witness needs only its preconditions.
    private BoolExpr WithSearchFacts(BoolExpr path, BoolExpr? goal, out BitVecExpr[] positions)
    {
        positions = [];
        if (_searches.Count == 0)
        {
            return path;
        }

        // Structural substitution detects free occurrences under
        // binders and array lambdas without walking the full expression
        // tree across the managed/native boundary on every obligation.
        BitVecExpr probe = Context.MkBVConst("proof.search.probe", 32);
        var used = new List<Search>();
        for (int i = _searches.Count - 1; i >= 0; i--)
        {
            Search search = _searches[i];
            bool Uses(Expr term) => !term.Substitute(search.Result, probe).Equals(term);
            if (Uses(path) || goal != null && Uses(goal) || used.Any(later => Uses(later.Definition)))
            {
                used.Add(search);
            }
        }

        if (used.Count == 0)
        {
            return path;
        }

        used.Reverse();
        positions = [.. used.Select(s => s.Result)];
        return Context.MkAnd([path, .. used.Select(s => s.Definition)]);
    }
}
