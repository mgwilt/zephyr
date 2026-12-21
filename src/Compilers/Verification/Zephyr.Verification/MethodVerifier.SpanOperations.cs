using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private static bool IsSpanWrite(IMethodSymbol method) =>
        IsSpan(method.ContainingType) && method.Name is "Clear" or "Fill" or "CopyTo" or "TryCopyTo";

    // An effect must run in the actual path state, never in a speculative
    // expression branch, model or erased specification.
    private static bool IsWritePosition(IInvocationOperation call)
    {
        IOperation current = call;
        while (current.Parent is IParenthesizedOperation or IUnaryOperation { OperatorKind: UnaryOperatorKind.Not })
        {
            current = current.Parent;
        }

        return current.Parent switch
        {
            IExpressionStatementOperation or IReturnOperation or IVariableInitializerOperation => true,
            ISimpleAssignmentOperation assignment => assignment.Value == current &&
                (ReferencedVariable(assignment.Target) != null || assignment.Target is IDiscardOperation),
            IConditionalOperation conditional => conditional.Condition == current && conditional.Type == null,
            _ => false
        };
    }

    private Value ExecuteSpanWrite(IInvocationOperation call, BufferView span, Value[] arguments, State state, Frame? frame)
    {
        if (frame != null || !IsWritePosition(call))
        {
            throw VerificationFailure.Unsupported(call,
                "Use a separate statement, local initializer, return or if condition for a mutating span operation.");
        }

        Location location = call.Syntax.GetLocation();
        switch (call.TargetMethod.Name)
        {
            case "Clear" when arguments.Length == 0:
                Fill(state, span, Z.MkBV(0, span.Element.Width), location);
                break;
            case "Fill" when arguments is [var item] && item.Type == span.Element:
                Fill(state, span, item.Bits, location);
                break;
            case "CopyTo" or "TryCopyTo" when arguments is [{ Buffer: { } destination }]:
                return Copy(state, span, destination, call.TargetMethod.Name == "TryCopyTo", location);
            default:
                throw VerificationFailure.Unsupported(call);
        }

        return default;
    }

    private void Fill(State state, BufferView destination, BitVecExpr value, Location location)
    {
        _hasBulkWrite = true;
        RequireWritable(state, destination, location);
        MarkInitialized(state, destination);
        ReplaceRegion(state, destination, Z.MkConstArray(Z.MkBitVecSort(64), value));
    }

    private Value Copy(State state, BufferView source, BufferView destination, bool allowFailure, Location location)
    {
        // A refactor may first reveal the bulk operation in candidate CIL.
        _hasBulkWrite = true;
        // Expose equal lengths separately. Modular addition can cancel
        // matching offsets in an equality even when a strict comparison
        // would also need to prove that no intermediate sum wrapped.
        BoolExpr fits = Z.MkOr(Z.MkEq(source.Length, destination.Length),
            Z.MkBVULT(source.Length, destination.Length));
        if (!allowFailure)
        {
            _prover.Prove(state, fits, "ZPH2005", "The copy may exceed the destination length.", location,
                "Check the destination length before CopyTo or handle the result of TryCopyTo.");
        }

        // Only the copied prefix needs write permission. A failed TryCopyTo
        // writes nothing. All reads observe the old store even with overlap.
        BitVecExpr count = allowFailure ? (BitVecExpr)Z.MkITE(fits, source.Length, Z.MkBV(0, 32)) : source.Length;
        BufferView prefix = destination with { Length = count };
        CheckLoanAccess(state, source with { Length = count }, location, write: false);
        RequireInitialized(state, source with { Length = count }, location);
        RequireWritable(state, prefix, location);
        MarkInitialized(state, prefix);
        BitVecExpr address = Z.MkBVConst(FreshName("copy"), 64);
        BitVecExpr offset = Z.MkBVSub(address, destination.Address);
        // Only positions within the copied prefix can select this value.
        // Their distance fits in Int32. Use the low word for fixed storage
        // so a read at destination[start + k] reduces to source[k].
        Expr value = source.LiteralBase != null || destination.StackSlot != null
            ? TransferValue(source.Length, Z.MkExtract(31, 0, offset), i => Read(state, source, i))
            : Z.MkSelect(state.Storage(source), Z.MkBVAdd(source.Address, offset));
        ReplaceRegion(state, destination with { Length = source.Length }, Z.MkLambda([address], value),
            allowFailure ? fits : null);
        return allowFailure ? Value.Boolean(fits) : default;
    }

    // Normalize two representations of a short, fixed transfer. The
    // source reads a table. A decoded loop extracts bits from immediates.
    // Each layer supplies its own expression for the element at a given
    // position and observes the result only within the copied prefix.
    private BitVecExpr TransferValue(BitVecExpr count, BitVecExpr position, Func<BitVecExpr, BitVecExpr> at)
    {
        if (count.Simplify() is not BitVecNum { UInt64: > 0 and <= 32 } length)
        {
            return at(position);
        }

        BitVecExpr? value = null;
        for (int i = length.Int - 1; i >= 0; i--)
        {
            BitVecExpr index = Z.MkBV(i, 32);
            if (at(index).Simplify() is not BitVecNum item)
            {
                return at(position);
            }

            value = value == null ? item : (BitVecExpr)Z.MkITE(Z.MkEq(position, index), item, value);
        }

        return value!;
    }
}
