using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private bool _hasSpanSearch;

    private Value SearchSpan(SpanSearch search, BufferView input, Value[] items, State state, Location location,
        bool specification)
    {
        _hasSpanSearch |= !specification || _activeModels.Count != 0;
        if (!specification)
        {
            CheckLoanAccess(state, input, location, write: false);
        }

        // The runtime can read a whole block before reporting a hit.
        RequireInitialized(state, input, location);
        if (search.Range)
        {
            // CoreLib may use either ordered comparisons or an unsigned
            // subtraction at element width. With reversed bounds these
            // disagree even on short spans. Empty views read no elements.
            BoolExpr ordered = AtMost(items[0].Bits, items[1].Bits);
            _prover.Prove(state, Z.MkOr(Z.MkEq(input.Length, Z.MkBV(0, 32)), ordered), "ZPH2022",
                $"The inclusive bounds of {search.Name} can be reversed on a nonempty span.", location,
                "Check lowInclusive <= highInclusive before searching or require ordered bounds.");
        }

        BitVecExpr result = _prover.Find(state, input.Length, search.Last, Match, location);
        return search.Contains ? Value.Boolean(Z.MkBVSGE(result, Z.MkBV(0, 32))) : Value.Number(result, Word.Int32);

        BoolExpr AtMost(BitVecExpr x, BitVecExpr y) => input.Element.Signed ? Z.MkBVSLE(x, y) : Z.MkBVULE(x, y);

        BoolExpr Match(BitVecExpr index)
        {
            BitVecExpr element = Read(state, input, index);
            BoolExpr hit;
            if (search.Range)
            {
                hit = Z.MkAnd(AtMost(items[0].Bits, element), AtMost(element, items[1].Bits));
            }
            else
            {
                hit = Z.MkEq(element, items[0].Bits);
                for (int i = 1; i < items.Length; i++)
                {
                    hit = Z.MkOr(hit, Z.MkEq(element, items[i].Bits));
                }
            }

            return search.Except ? Z.MkNot(hit) : hit;
        }
    }
}
