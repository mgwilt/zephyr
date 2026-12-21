using System;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private bool _hasSpanComparison;

    private Value CompareSpan(string operation, BufferView input, Value pattern, State state, Location location,
        bool specification)
    {
        _hasSpanComparison |= !specification || _activeModels.Count != 0;
        BufferView? other = pattern.Buffer;
        BitVecExpr length = other?.Length ?? Z.MkBV(1, 32);
        // A single-element write or a loop cut can also create a lambda.
        // Keep the same element coordinates as the induction hypothesis
        // unless the body actually performed a bulk operation.
        bool bulk = _hasBulkWrite && ((input.Snapshot ?? state.Memory[input.Element]) is Lambda ||
            other != null && (other.Snapshot ?? state.Memory[other.Element]) is Lambda);

        // A failed length check reads nothing. An implementation can
        // inspect the whole matching window even if its first byte differs.
        BoolExpr fits = operation == "SequenceEqual" ? Z.MkEq(length, input.Length) :
            bulk ? Z.MkOr(Z.MkEq(length, input.Length), Z.MkBVULT(length, input.Length)) :
            Z.MkBVULE(length, input.Length);
        BufferView window = operation == "EndsWith"
            ? input with { Offset = input.Relative(Z.MkBVSub(input.Length, length)), Length = length }
            : input with { Length = length };
        if (window.StackSlot != null || other?.StackSlot != null || !specification && !state.Loans.IsEmpty)
        {
            State reads = state.Fork(fits);
            CheckRead(window);
            if (other != null)
            {
                CheckRead(other);
            }

            void CheckRead(BufferView view)
            {
                if (!specification)
                {
                    CheckLoanAccess(reads, view, location, write: false);
                }

                RequireInitialized(reads, view, location);
            }
        }

        BitVecExpr zero = Z.MkBV(0, 32);
        if (other == null)
        {
            return Value.Boolean(Z.MkAnd(fits, Z.MkEq(Read(state, window, zero), pattern.Bits)));
        }

        // Keep a short literal comparison quantifier-free. In particular
        // this makes a domain witness for a fixed command name checkable.
        BitVecNum? count = length.Simplify() as BitVecNum;
        if (operation == "SequenceEqual" && count == null)
        {
            count = input.Length.Simplify() as BitVecNum;
        }

        int limit = Math.Min(input.LiteralCount ?? int.MaxValue, other.LiteralCount ?? int.MaxValue);
        if (count is { UInt64: 0 })
        {
            return Value.Boolean(fits);
        }

        if (count is { UInt64: <= 32 } || limit <= 16)
        {
            // A slice has a variable length even when its backing table
            // is short. Prove the bound before using it to enumerate cells.
            bool fixedSize = count is { UInt64: <= 32 };
            int size = fixedSize ? count!.Int : limit;
            if (!fixedSize)
            {
                _prover.Prove(state, Z.MkImplies(fits, Z.MkBVULE(length, Z.MkBV(size, 32))),
                    "ZPH2005", "The comparison can exceed its constant table.", location);
            }

            var matches = new BoolExpr[size + 1];
            matches[0] = fits;
            for (int i = 0; i < size; i++)
            {
                BitVecExpr index = Z.MkBV(i, 32);
                matches[i + 1] = fixedSize ? EqualAt(index) : Z.MkImplies(Z.MkBVULT(index, length), EqualAt(index));
            }

            return Value.Boolean(Z.MkAnd(matches));
        }

        BoolExpr equal = EveryIndex(zero, length, EqualAt);
        _prover.TrackPredicate(equal, state, [window, other]);
        return Value.Boolean(Z.MkAnd(fits, equal));

        BoolExpr EqualAt(BitVecExpr i) => Z.MkEq(At(window, i), At(other, i));

        // Match ordinary element reads, including the addition of a slice
        // offset in Int32 before widening. After a bulk update expose the
        // slice bases to cancel the displacement in CopyTo. Both forms are
        // equivalent at every index that can affect the result.
        Expr At(BufferView view, BitVecExpr i) => bulk
            ? Z.MkSelect(view.Snapshot ?? state.Memory[view.Element], Z.MkBVAdd(view.Address, Z.MkZeroExt(32, i)))
            : Read(state, view, i);
    }
}
