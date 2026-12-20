using System.Collections.Generic;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class Prover
{
    private readonly Dictionary<Expr, BitVecExpr> _storeIdentities = [];
    private readonly Dictionary<(Word Element, bool Count), FuncDecl> _aggregates = [];
    private readonly HashSet<BitVecExpr> _knownAggregates = [];
    private readonly List<BoolExpr> _aggregateFacts = [];
    private BitVecExpr? _probe;

    // Passing lambda-valued arrays to uninterpreted functions can make the
    // solver incomplete. Share a token only when reads at a fresh arbitrary
    // address simplify to the same term. Distinct stores get no equality.
    public BitVecExpr StoreIdentity(ArrayExpr store)
    {
        _probe ??= Context.MkBVConst("proof.store.address", 64);
        Expr read = Context.MkSelect(store, _probe).Simplify();
        if (!_storeIdentities.TryGetValue(read, out BitVecExpr? identity))
        {
            identity = Context.MkBV(_storeIdentities.Count + 1, 32);
            _storeIdentities.Add(read, identity);
        }

        return identity;
    }

    // Instantiate only the equations for observed prefixes. The mathematical
    // aggregate satisfies all these equations. Leaving other lengths free
    // weakens the premises, so additional invariants may be needed for proofs.
    public Value Aggregate(BufferView view, ArrayExpr store, BitVecExpr? item)
    {
        Context z = Context;
        bool count = item != null;
        Word element = view.Element;
        Word resultType = count ? Word.Int32 : new Word(64, true);
        if (!_aggregates.TryGetValue((element, count), out FuncDecl? function))
        {
            string name = count ? "count" : "sum";
            string kind = element.Signed ? "i" : "u";
            function = z.MkFuncDecl($"proof.{name}.{kind}{element.Width}",
                [z.MkBitVecSort(32), z.MkBitVecSort(64), z.MkBitVecSort(32), z.MkBitVecSort(element.Width)],
                z.MkBitVecSort(resultType.Width));
            _aggregates.Add((element, count), function);
        }

        BitVecExpr memory = StoreIdentity(store);
        BitVecExpr key = item ?? z.MkBV(0, element.Width);
        BitVecExpr At(BitVecExpr length) => (BitVecExpr)function.Apply(memory, view.Address, length, key);
        BitVecExpr total = At(view.Length);
        if (_knownAggregates.Add(total))
        {
            BitVecExpr zero = z.MkBV(0, 32);
            BitVecExpr previous = z.MkBVSub(view.Length, z.MkBV(1, 32));
            BitVecExpr address = z.MkBVAdd(view.Address, z.MkZeroExt(32, previous));
            BitVecExpr Contribution(BitVecExpr position)
            {
                var value = (BitVecExpr)z.MkSelect(store, position);
                if (count)
                {
                    return (BitVecExpr)z.MkITE(z.MkEq(value, key), z.MkBV(1, 32), zero);
                }

                return element.Signed ? z.MkSignExt(64 - element.Width, value) : z.MkZeroExt(64 - element.Width, value);
            }

            _aggregateFacts.Add(z.MkEq(At(zero), z.MkBV(0, resultType.Width)));
            _aggregateFacts.Add(z.MkImplies(z.MkNot(z.MkEq(view.Length, zero)),
                z.MkEq(total, z.MkBVAdd(At(previous), Contribution(address)))));
            // Also instantiate singleton prefixes. This supplies the
            // predecessor of a two-element slice without unrolling a loop.
            _aggregateFacts.Add(z.MkEq(At(z.MkBV(1, 32)), Contribution(view.Address)));
            if (count)
            {
                _aggregateFacts.Add(z.MkBVULE(total, view.Length));
            }
            else
            {
                // Even the largest .NET view of 32-bit unsigned elements
                // fits in a signed 64-bit mathematical accumulator.
                int magnitude = (int)element.Width - (element.Signed ? 1 : 0);
                long lower = element.Signed ? -(1L << magnitude) * int.MaxValue : 0;
                long upper = ((1L << magnitude) - 1) * int.MaxValue;
                _aggregateFacts.Add(z.MkImplies(z.MkBVSGE(view.Length, zero),
                    z.MkAnd(z.MkBVSGE(total, z.MkBV(lower, 64)), z.MkBVSLE(total, z.MkBV(upper, 64)))));
            }
        }

        return Value.Number(total, resultType);
    }

    private BoolExpr WithAggregateFacts(BoolExpr path) =>
        _aggregateFacts.Count == 0 ? path : Context.MkAnd([path, .. _aggregateFacts]);
}
