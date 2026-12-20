using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private BoolExpr MatchList(IListPatternOperation list, BufferView buffer, State state, Frame? frame)
    {
        if (ElementType(list.InputType) != buffer.Element || (list.InputType is IArrayTypeSymbol) != buffer.IsArray)
        {
            throw VerificationFailure.Unsupported(list, "List patterns require a built-in array or span.");
        }

        // A null array never matches, even for [] or [..]. A slice can
        // consume zero elements. Suffix positions count from the end.
        int size = list.Patterns.Length;
        bool flexible = list.Patterns.Any(part => part is ISlicePatternOperation);
        BitVecExpr required = Z.MkBV(flexible ? size - 1 : size, 32);
        BoolExpr enough = flexible ? Z.MkBVUGE(buffer.Length, required) : Z.MkEq(buffer.Length, required);
        BoolExpr shape = Z.MkAnd(buffer.Present, enough);
        State probe = state.Fork(shape);
        BoolExpr matches = shape;
        bool suffix = false;
        for (int i = 0; i < size; i++)
        {
            IPatternOperation part = list.Patterns[i];
            if (part is IDiscardPatternOperation)
            {
                continue;
            }

            // The compiler can reorder tests. Validate every possible
            // read under the length check alone, without relying on any
            // other element failing its comparison first.
            if (part is ISlicePatternOperation slice)
            {
                suffix = true;
                if (slice.Pattern is null or IDiscardPatternOperation)
                {
                    continue;
                }

                Value start = _numbers.Constant(i, Word.Int32);
                Value count = Value.Number(Z.MkBVSub(buffer.Length, required), Word.Int32);
                Value middle = Slice(buffer, [start, count], probe, part);
                if (buffer.IsArray)
                {
                    if (frame != null)
                    {
                        throw VerificationFailure.Unsupported(slice, "Use AsSpan before capturing an array slice in a specification.");
                    }

                    Location location = slice.Syntax.GetLocation();
                    CheckLoanAccess(probe, middle.Buffer!, location, write: false);
                    middle = CopyArrayRange(probe, middle.Buffer!, location);
                }

                matches = Z.MkAnd(matches, EvalPattern(slice.Pattern, middle, probe, frame));
                continue;
            }

            BitVecExpr index = suffix ? Z.MkBVSub(buffer.Length, Z.MkBV(size - i, 32)) : Z.MkBV(i, 32);
            Location site = part.Syntax.GetLocation();
            CheckIndex(probe, buffer, Value.Number(index, Word.Int32), site);
            if (frame == null)
            {
                CheckLoanAccess(probe, buffer, site, write: false, index);
            }

            RequireInitialized(probe, buffer, site, index);
            Value item = Value.Number(Read(probe, buffer, index), buffer.Element);
            matches = Z.MkAnd(matches, EvalPattern(part, item, probe, frame));
        }

        if (list.DeclaredSymbol is ILocalSymbol local)
        {
            Value value = Value.View(buffer);
            CheckLoanEscape(value, list.Syntax.GetLocation());
            probe.Bindings[local] = value;
        }

        CapturePatternLocals(state, probe, shape);
        return matches;
    }

    // Pattern variables are available on a successful match, including
    // those declared in the right operand of a short-circuit expression.
    // Roslyn enforces definite assignment. Only a fresh array copy can
    // introduce storage. Preserve the previous store on a skipped path.
    private void CapturePatternLocals(State state, State branch, BoolExpr guard)
    {
        if (branch.Bindings.Count == state.Bindings.Count)
        {
            return;
        }

        foreach ((ISymbol symbol, Value value) in branch.Bindings)
        {
            if (symbol is ILocalSymbol)
            {
                state.Bindings.TryAdd(symbol, value);
            }
        }

        for (int i = state.Allocations.Count; i < branch.Allocations.Count; i++)
        {
            BufferView allocation = branch.Allocations[i];
            BitVecExpr length = (BitVecExpr)Z.MkITE(guard, allocation.Length, Z.MkBV(0, 32));
            BufferView region = allocation with { Length = length };
            state.Allocations.Add(region);
            ReplaceRegion(state, region, branch.Memory[allocation.Element]);
        }
    }
}
