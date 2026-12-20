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
        BitVecExpr result = _prover.Find(state, input.Length, search.Last, Match, location);
        return search.Contains ? Value.Boolean(Z.MkBVSGE(result, Z.MkBV(0, 32))) : Value.Number(result, Word.Int32);

        BoolExpr Match(BitVecExpr index)
        {
            BitVecExpr element = Read(state, input, index);
            BoolExpr hit = Z.MkEq(element, items[0].Bits);
            for (int i = 1; i < items.Length; i++)
            {
                hit = Z.MkOr(hit, Z.MkEq(element, items[i].Bits));
            }

            return hit;
        }
    }
}
