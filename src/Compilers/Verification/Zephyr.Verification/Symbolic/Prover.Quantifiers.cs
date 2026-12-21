using System.Collections.Generic;
using System.Linq;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class Prover
{
    private sealed record IndexedGoal(BitVecExpr Index, BitVecExpr? Second, BoolExpr Conclusion, BoolExpr[] Terms);
    private readonly Dictionary<BoolExpr, BufferView[]> _quantifiedViews = [];
    private readonly Dictionary<BoolExpr, BitVecExpr> _witnessCandidates = [];
    private readonly List<BitVecExpr> _positions = [];
    private readonly List<BitVecExpr> _loopReads = [];

    private bool _hasPair;

    private IEnumerable<BitVecExpr> ObservedPairs() =>
        from left in _positions
        from right in _positions
        select Context.MkConcat(left, right);

    // Preserve a few explicit positions from the program. A straight-line
    // search or a precondition can supply useful witnesses without a loop.
    public void ObserveIndex(BitVecExpr index)
    {
        if (_positions.Count < 4 && index.SortSize == 32 &&
            (index is BitVecNum || (_hasPair || _searches.Count != 0) && _loopIndices.Count == 0) && !_positions.Contains(index))
        {
            _positions.Add(index);
        }
        else if (_loopIndices.Count != 0 && _loopReads.Count < 16 && index.SortSize == 32 &&
            index.IsConst && !index.IsNumeral && !_loopIndices.Contains(index) && !_loopReads.Contains(index))
        {
            _loopReads.Add(index);
        }
    }

    private static bool IsIndex(Expr term) =>
        term is Quantifier { IsUniversal: true, BoundVariableSorts: [BitVecSort { Size: 32 or 64 }] };

    private static bool IsPair(Expr term) =>
        term is Quantifier { IsUniversal: true, BoundVariableSorts: [BitVecSort { Size: 64 }] };

    public void TrackPredicate(BoolExpr term, State state, BufferView[] views, BitVecExpr? first = null)
    {
        _hasPair |= IsPair(term);
        _quantifiedViews[term] = views.Select(v => v.Snapshot == null
            ? v with { Snapshot = state.Memory[v.Element] } : v).ToArray();
        if (first != null)
        {
            _witnessCandidates[term] = first;
        }
    }

    // For a prefix extended by one, expose the old prefix and its last
    // element directly. When current is Int32.MaxValue the bit-vector sum
    // wraps to Int32.MinValue and the signed comparison is always false.
    public BoolExpr BeforeEnd(BitVecExpr index, BitVecExpr end)
    {
        for (int i = _loopIndices.Count - 1; i >= 0; i--)
        {
            BitVecExpr current = _loopIndices[i];
            BitVecExpr next = Context.MkBVAdd(current, Context.MkBV(1, 32));
            if (end.Simplify().Equals(next.Simplify()))
            {
                return Context.MkAnd(Context.MkNot(Context.MkEq(current, Context.MkBV(int.MaxValue, 32))),
                    Context.MkOr(Context.MkBVSLT(index, current), Context.MkEq(index, current)));
            }
        }

        return Context.MkBVSLT(index, end);
    }

    private static IEnumerable<BoolExpr> Conjuncts(BoolExpr expression)
    {
        var pending = new Stack<BoolExpr>();
        pending.Push(expression);
        while (pending.TryPop(out BoolExpr? term))
        {
            if (!term.IsAnd)
            {
                yield return term;
                continue;
            }

            Expr[] children = term.Args;
            for (int i = children.Length - 1; i >= 0; i--)
            {
                pending.Push((BoolExpr)children[i]);
            }
        }
    }

    private bool TryInstantiate(BoolExpr path, BoolExpr property, BitVecExpr[] searches,
        out BoolExpr reduced, out IndexedGoal? goal)
    {
        goal = null;
        reduced = property;
        if (!property.IsAnd && !IsIndex(property) && !path.IsAnd && !IsIndex(path))
        {
            return false;
        }

        BoolExpr[] premises = Conjuncts(path).ToArray();
        BoolExpr[] goals = Conjuncts(property).ToArray();
        bool arbitraryIndex = goals.Any(IsIndex);
        if (!arbitraryIndex && !premises.Any(IsIndex))
        {
            return false;
        }

        BitVecExpr index = Context.MkBVConst("proof.index", 32);
        BitVecExpr? second = goals.Any(IsPair) ? Context.MkBVConst("proof.second", 32) : null;
        int nested = 0;
        BoolExpr Instantiate(BoolExpr term, bool premise)
        {
            if (!IsIndex(term))
            {
                return term;
            }

            // A goal over two independent views needs both coordinates.
            // A universal prefix hypothesis may describe either one.
            BoolExpr At(BitVecExpr position)
            {
                BoolExpr body = (BoolExpr)((Quantifier)term).Body.SubstituteVars([position]);
                if (premise)
                {
                    return body;
                }

                // A search in the body of a universal goal can itself
                // depend on the index. A counterexample chooses both
                // the element and its search result. Only open binders
                // reached through the consequent of an implication.
                while (body.IsImplies && body.Args is [BoolExpr guard, Quantifier
                    { IsUniversal: true, BoundVariableSorts: [BitVecSort { Size: 32 }] } search])
                {
                    BitVecExpr result = Context.MkBVConst($"proof.position.{nested++}", 32);
                    var predicate = (BoolExpr)search.Body.SubstituteVars([result]);
                    body = predicate.IsImplies && predicate.Args is [BoolExpr definition, BoolExpr conclusion]
                        ? Context.MkImplies(Context.MkAnd(guard, definition), conclusion)
                        : Context.MkImplies(guard, predicate);
                }

                return body;
            }

            if (IsPair(term))
            {
                return At(Context.MkConcat(index, second ?? index));
            }

            return premise && second != null ? Context.MkAnd(At(index), At(second)) : At(index);
        }

        BoolExpr facts = Context.AllOf(premises.Where(p => arbitraryIndex || !IsIndex(p))
            .Select(p => Instantiate(p, true)));
        // A scalar read from each buffer, such as a[^1] and b[^2],
        // needs those two positions together. Specialize each known pair
        // hypothesis at the Cartesian product of the observed positions.
        if (!arbitraryIndex && _hasPair && _loopIndices.Count == 0 && _positions.Count != 0)
        {
            foreach (Quantifier pair in premises.Where(IsPair).Cast<Quantifier>())
            {
                foreach (BitVecExpr position in ObservedPairs())
                {
                    facts = Context.MkAnd(facts, (BoolExpr)pair.Body.SubstituteVars([position]));
                }
            }
        }

        if (searches.Length != 0 || _memoryComparisons.Count != 0)
        {
            foreach (Quantifier predicate in premises.Where(p => IsIndex(p) && !IsPair(p)).Cast<Quantifier>())
            {
                foreach (BitVecExpr position in searches.Concat(_positions).Concat(ComparedPositions(predicate)).Distinct())
                {
                    facts = Context.MkAnd(facts, (BoolExpr)predicate.Body.SubstituteVars([position]));
                }
            }
        }

        BoolExpr conclusion = Context.MkAnd(goals.Select(g => Instantiate(g, false)).ToArray());
        reduced = Context.MkAnd(facts, Context.MkNot(conclusion));
        if (arbitraryIndex)
        {
            goal = new IndexedGoal(index, second, conclusion, goals.Where(IsIndex).ToArray());
            // A bulk operation with no observed element has no distinguished
            // first position. Keep a single arbitrary-index query instead
            // of duplicating each memory update at position zero.
            if (_loopIndices.Count == 0 && _positions.Count == 0)
            {
                return true;
            }

            // Split out the most recently visited element, or the start of a view
            // in straight-line code. This avoids solving base + i == base + j
            // backwards in the common case of a singleton store.
            BitVecExpr current = second != null && _loopIndices.Count >= 2 ? _loopIndices[^2] :
                _loopIndices.Count > 0 ? _loopIndices[^1] : Context.MkBV(0, 32);
            reduced = Context.MkOr((BoolExpr)reduced.Substitute(index, current),
                Context.MkAnd(Context.MkNot(Context.MkEq(index, current)), reduced));
        }

        return true;
    }

    // A memory comparison chooses an arbitrary address in the caller's
    // store. Specialize each universal premise at the corresponding index
    // relative to its own view. The predicate retains its original bounds,
    // so this instance is valid even outside the view or after truncation.
    private IEnumerable<BitVecExpr> ComparedPositions(Quantifier predicate)
    {
        if (_memoryComparisons.Count != 0 && _quantifiedViews.TryGetValue(predicate, out BufferView[]? views))
        {
            foreach (MemoryComparison comparison in _memoryComparisons)
            {
                // A copy invariant relates two views at one index. When
                // the observation is based on its destination, one instance
                // already relates the source cell to the observed write.
                // Leave the complete quantified premise for the fallback.
                bool anchored = comparison.Origin != null &&
                    views.Any(v => v.Element == comparison.Word && v.Base.Equals(comparison.Origin));
                foreach (BufferView view in views)
                {
                    if (comparison.Word == view.Element && (!anchored || view.Base.Equals(comparison.Origin)))
                    {
                        yield return Context.MkExtract(31, 0, Context.MkBVSub(comparison.Address, view.Address));
                    }
                }
            }
        }
    }

    // A universal under equality, negation or disjunction can occur in
    // either polarity. One arbitrary index is insufficient: two different
    // predicates might be false at different places. Give each predicate
    // its own fresh witness, then instantiate every predicate at ALL of
    // those indices. In any model of the original query choose one witness
    // for each false predicate. True predicates hold at every chosen point,
    // so that assignment satisfies this weaker query as well. Only UNSAT
    // transfers back to the original. SAT always needs the full query.
    private bool TryExpandPredicates(BoolExpr path, BoolExpr property, BitVecExpr[] searches, out BoolExpr reduced)
    {
        const int MaxPredicates = 6;
        reduced = property;
        if (_quantifiedViews.Count == 0 && _loopIndices.Count == 0 && searches.Length == 0)
        {
            return false;
        }

        var seen = new HashSet<Expr>();
        var predicates = new List<Quantifier>();
        Collect(property);
        if (predicates.Count == 0 && searches.Length == 0)
        {
            return false;
        }

        // Positive conjuncts of the path are known true. Instantiate them at
        // each observation without allocating additional failure witnesses.
        BoolExpr[] premises = Conjuncts(path).ToArray();
        BoolExpr assumptions = Context.AllOf(premises.Where(p => !IsIndex(p)));
        Collect(assumptions);
        if (predicates.Count > MaxPredicates)
        {
            return false;
        }

        var indices = new List<BitVecExpr>(searches);
        // A search can return an index saved on an earlier iteration.
        // When the goal refers to that index outside a binder, include
        // the corresponding read as a candidate failure witness.
        indices.AddRange(_loopReads.Where(seen.Contains));
        var pairs = new List<BitVecExpr>();
        var witnesses = new BitVecExpr[predicates.Count];
        for (int i = 0; i < predicates.Count; i++)
        {
            BitVecExpr index = witnesses[i] = Context.MkBVConst($"proof.predicate.{i}", 32);
            indices.Add(index);
            // A nonempty interval has a known first position. A matching
            // predicate there can establish existence without a loop.
            if (_witnessCandidates.TryGetValue(predicates[i], out BitVecExpr? first) &&
                !indices.Contains(first) && !_positions.Contains(first))
            {
                indices.Add(first);
            }

            if (IsPair(predicates[i]))
            {
                BitVecExpr second = Context.MkBVConst($"proof.partner.{i}", 32);
                indices.Add(second);
                pairs.Add(witnesses[i] = Context.MkConcat(index, second));
            }
        }

        // A failing pair search returns from inside the second loop. Both
        // cursors make its particular comparison available to the proof.
        if (pairs.Count != 0 && _loopIndices.Count >= 2)
        {
            pairs.Add(Context.MkConcat(_loopIndices[^2], _loopIndices[^1]));
        }

        if (_positions.Count != 0)
        {
            indices.AddRange(_positions);
            if (pairs.Count != 0)
            {
                pairs.AddRange(ObservedPairs());
            }
        }

        var constraints = new List<BoolExpr>();
        var expansions = new BoolExpr[predicates.Count];
        for (int i = 0; i < predicates.Count; i++)
        {
            // A false predicate fails at its own witness. When true, it
            // must hold at all observations, including those of its peers.
            BoolExpr observed = (BoolExpr)predicates[i].Body.SubstituteVars([witnesses[i]]);
            expansions[i] = observed;
            constraints.Add(Context.MkImplies(observed, Expand(predicates[i])));
        }

        constraints.AddRange(premises.Where(IsIndex).Cast<Quantifier>().Select(Expand));
        constraints.Add((BoolExpr)Context.MkAnd(assumptions, Context.MkNot(property))
            .Substitute(predicates.ToArray(), expansions));
        reduced = Context.MkAnd(constraints.ToArray());
        return true;

        BoolExpr Expand(Quantifier predicate)
        {
            BoolExpr At(BitVecExpr index) => (BoolExpr)predicate.Body.SubstituteVars([index]);
            if (IsPair(predicate))
            {
                return Context.AllOf(pairs.Select(At));
            }

            if (_loopIndices.Count == 0)
            {
                return Context.MkAnd(indices.Select(At).ToArray());
            }

            // Instantiate the current element separately. This avoids
            // recovering equality of indices from 64-bit array addresses.
            BitVecExpr current = _loopIndices[^1];
            return Context.MkAnd([At(current), .. indices.Select(index =>
                Context.MkOr(Context.MkEq(index, current), At(index)))]);
        }

        void Collect(BoolExpr formula)
        {
            // A CIL Boolean travels through a 0/1 bit vector. Its predicate
            // can sit below an extract, a conversion and an ITE. Follow
            // ordinary applications of every sort, but never cross a binder.
            var pending = new Stack<Expr>();
            pending.Push(formula);
            while (predicates.Count <= MaxPredicates && pending.TryPop(out Expr? term))
            {
                if (!seen.Add(term))
                {
                    continue;
                }

                if (term is Quantifier predicate && IsIndex(predicate))
                {
                    predicates.Add(predicate);
                }
                else if (term.IsApp)
                {
                    foreach (Expr child in term.Args)
                    {
                        pending.Push(child);
                    }
                }
            }
        }
    }
}
