using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private Value InvokeBinaryPrimitive(BinaryPrimitive primitive, IInvocationOperation call, State state, Frame? frame)
    {
        if ((primitive.Writes || primitive.Operation == BinaryOperation.TryRead) &&
            (frame != null || !IsWritePosition(call)))
        {
            throw VerificationFailure.Unsupported(call,
                "Use a separate statement, local initializer, return or if condition for an operation with an output.");
        }

        Location location = call.Syntax.GetLocation();
        if (primitive.Operation != BinaryOperation.TryRead)
        {
            Value[] arguments = Arguments(call, state, frame);
            return ExecuteBinaryPrimitive(primitive, state, location, arguments[0],
                arguments.Length == 2 ? arguments[1] : default, out _, frame != null);
        }

        // An out local has no input value or side effect during argument
        // evaluation. Assign it after reading the source, including on failure.
        IOperation target = call.Arguments.Single(a => a.Parameter!.Ordinal == 1).Value;
        if (target is IDeclarationExpressionOperation declaration)
        {
            target = declaration.Expression;
        }

        if (target is not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation))
        {
            throw VerificationFailure.Unsupported(target, "TryRead requires an out local or discard.");
        }

        Value source = Eval(call.Arguments.Single(a => a.Parameter!.Ordinal == 0).Value, state);
        Value success = ExecuteBinaryPrimitive(primitive, state, location, source, default, out Value output);
        if (target is ILocalReferenceOperation local)
        {
            state.Bindings[local.Local] = output;
            CheckUpdatedRefinements(call, state, local.Local);
        }

        return success;
    }

    private Value ExecuteBinaryPrimitive(BinaryPrimitive primitive, State state, Location location, Value first,
        Value second, out Value output, bool specification = false)
    {
        output = default;
        Word word = CilWord(primitive.Type);
        if (primitive.Operation == BinaryOperation.Reverse)
        {
            BitVecExpr reversed = ByteAt(first.Bits, 0);
            for (int i = 1; i < primitive.Size; i++)
            {
                reversed = Z.MkConcat(reversed, ByteAt(first.Bits, i));
            }

            return Value.Number(reversed, word);
        }

        if (first.Buffer is not { IsArray: false, Element: { Width: 8, Signed: false } } span ||
            primitive.Writes && (span.Snapshot != null || second.Type != word))
        {
            throw new VerificationFailure("ZPH1002", "Expected a byte span and matching integer value.", location);
        }

        BitVecExpr size = Z.MkBV(primitive.Size, 32);
        BoolExpr fits = Z.MkBVUGE(span.Length, size);
        if (!primitive.Conditional)
        {
            _prover.Track("$length", Value.Number(span.Length, Word.Int32));
            _prover.Prove(state, fits, "ZPH2005", $"This operation needs at least {primitive.Size} bytes.", location,
                "Check the remaining byte count after slicing or handle the result of TryRead or TryWrite.");
            _prover.Untrack("$length");
        }

        // A failed Try operation touches no cells. Use this precise footprint
        // for the frame, live loans and definite initialization checks.
        BitVecExpr count = primitive.Conditional ? (BitVecExpr)Z.MkITE(fits, size, Z.MkBV(0, 32)) : size;
        BufferView prefix = span with { Length = count };
        if (primitive.Writes)
        {
            RequireWritable(state, prefix, location);
            MarkInitialized(state, prefix);
            BitVecExpr address = Z.MkBVConst(FreshName("binary"), 64);
            BitVecExpr offset = Z.MkBVSub(address, span.Address);
            BitVecExpr bytes = ByteAt(second.Bits, Position(0));
            for (int i = 1; i < primitive.Size; i++)
            {
                bytes = (BitVecExpr)Z.MkITE(Z.MkEq(offset, Z.MkBV(i, 64)), ByteAt(second.Bits, Position(i)), bytes);
            }

            ReplaceRegion(state, prefix, Z.MkLambda([address], bytes));
            return primitive.Conditional ? Value.Boolean(fits) : default;
        }

        if (!specification)
        {
            CheckLoanAccess(state, prefix, location, write: false);
        }

        RequireInitialized(state, prefix, location);
        BitVecExpr value = Read(state, span, Z.MkBV(Position(0), 32));
        for (int i = 1; i < primitive.Size; i++)
        {
            value = Z.MkConcat(Read(state, span, Z.MkBV(Position(i), 32)), value);
        }

        if (!primitive.Conditional)
        {
            return Value.Number(value, word);
        }

        output = Value.Number((BitVecExpr)Z.MkITE(fits, value, Z.MkBV(0, word.Width)), word);
        return Value.Boolean(fits);

        int Position(int index) => primitive.BigEndian ? primitive.Size - 1 - index : index;
    }

    private BitVecExpr ByteAt(BitVecExpr value, int index) =>
        Z.MkExtract((uint)(8 * index + 7), (uint)(8 * index), value);
}
