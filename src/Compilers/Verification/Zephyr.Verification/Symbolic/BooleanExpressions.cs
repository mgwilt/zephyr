using System.Collections.Generic;
using System.Linq;
using Microsoft.Z3;

namespace Zephyr.Verification;

// The Z3 printer renders nullary and/or as bare identifiers. Use the
// Boolean identities so even an empty set of permissions, exceptional
// exits or quantified premises yields portable SMT-LIB evidence.
internal static class BooleanExpressions
{
    public static BoolExpr AnyOf(this Context context, IEnumerable<BoolExpr> alternatives)
    {
        BoolExpr[] terms = alternatives.ToArray();
        return terms.Length == 0 ? context.MkFalse() : context.MkOr(terms);
    }

    public static BoolExpr AllOf(this Context context, IEnumerable<BoolExpr> requirements)
    {
        BoolExpr[] terms = requirements.ToArray();
        return terms.Length == 0 ? context.MkTrue() : context.MkAnd(terms);
    }
}
