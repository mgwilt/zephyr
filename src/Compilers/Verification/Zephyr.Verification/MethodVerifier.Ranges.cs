using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private SliceIndex FirstIndex => new(Z.MkBV(0, 32), Z.MkFalse());
    private SliceIndex PastEnd => new(Z.MkBV(0, 32), Z.MkTrue());

    private Value DefaultBound(CilType type)
    {
        SliceIndex start = FirstIndex;
        return new Value(Bounds: new SliceBounds(start, type == BoundMember.Range ? start : null));
    }

    // At a loop cut either orientation and every nonnegative Int32 distance
    // are possible. Do not assume the endpoints still form a valid slice.
    private Value ArbitraryBound(CilType type, string name)
    {
        SliceIndex Endpoint(string label) => new(Z.MkZeroExt(1, Z.MkBVConst(FreshName(label), 31)),
            Z.MkBoolConst(FreshName(label + ".fromEnd")));
        return new Value(Bounds: type == BoundMember.Range
            ? new SliceBounds(Endpoint(name + ".start"), Endpoint(name + ".end"))
            : new SliceBounds(Endpoint(name)));
    }

    // An Index constructor can throw before any array is sliced. Preserve
    // its public components so an already known orientation stays constant.
    private Value CreateIndex(Value distance, BoolExpr fromEnd, State state, Location location)
    {
        if (distance.Type != Word.Int32)
        {
            throw new VerificationFailure("ZPH1002", "Expected an Int32 index distance.", location);
        }

        _prover.Prove(state, Z.MkBVSGE(distance.Bits, Z.MkBV(0, 32)), "ZPH2005",
            "An index distance can be negative.", location,
            "Prove a nonnegative distance before constructing an index or range.");
        return new Value(Bounds: new SliceBounds(new SliceIndex(distance.Bits, fromEnd)));
    }

    // GetOffset performs unchecked arithmetic even inside checked C# code.
    // A consumer must still prove the result is within its collection.
    private Value IndexOffset(SliceIndex index, BitVecExpr length)
    {
        BitVecExpr offset = index.Distance;
        if (!index.FromEnd.IsFalse)
        {
            BitVecExpr reverse = Z.MkBVSub(length, offset);
            offset = index.FromEnd.IsTrue ? reverse : (BitVecExpr)Z.MkITE(index.FromEnd, reverse, offset);
        }

        return Value.Number(offset, Word.Int32);
    }

    private Value RangeLiteral(IRangeOperation range, State state, Frame? frame)
    {
        SliceIndex first = range.LeftOperand == null ? FirstIndex : Endpoint(range.LeftOperand);
        SliceIndex last = range.RightOperand == null ? PastEnd : Endpoint(range.RightOperand);
        return new Value(Bounds: new SliceBounds(first, last));

        SliceIndex Endpoint(IOperation operand) => Eval(operand, state, frame).Bounds is { End: null } index
            ? index.Start : throw VerificationFailure.Unsupported(operand, "Expected a System.Index endpoint.");
    }

    private Value ApplyBoundMember(BoundMember member, SliceBounds? receiver, Value first, Value second,
        State state, Location location)
    {
        if (member.Owner == BoundMember.Index)
        {
            return member.Name switch
            {
                ".ctor" => CreateIndex(first, second.Condition, state, location),
                "op_Implicit" or "FromStart" => CreateIndex(first, Z.MkFalse(), state, location),
                "FromEnd" => CreateIndex(first, Z.MkTrue(), state, location),
                "get_Start" => DefaultBound(BoundMember.Index),
                "get_End" => new Value(Bounds: new SliceBounds(PastEnd)),
                "get_IsFromEnd" => Value.Boolean(receiver!.Start.FromEnd),
                "get_Value" => Value.Number(receiver!.Start.Distance, Word.Int32),
                "GetOffset" => IndexOffset(receiver!.Start, first.Bits),
                _ => throw new VerificationFailure("ZPH1002", "Unsupported System.Index member.", location)
            };
        }

        switch (member.Name)
        {
            case ".ctor":
                return new Value(Bounds: new SliceBounds(first.Bounds!.Start, second.Bounds!.Start));
            case "StartAt":
                return new Value(Bounds: new SliceBounds(first.Bounds!.Start, PastEnd));
            case "EndAt":
                return new Value(Bounds: new SliceBounds(FirstIndex, first.Bounds!.Start));
            case "get_All":
                return new Value(Bounds: new SliceBounds(FirstIndex, PastEnd));
            case "get_Start":
                return new Value(Bounds: new SliceBounds(receiver!.Start));
            case "get_End":
                return new Value(Bounds: new SliceBounds(receiver!.End!));
            case "GetOffsetAndLength":
                (Value start, Value count) = ResolveRange(receiver!, first.Bits, state, location);
                return new Value(Tuple: new TupleValue([start, count]));
            default:
                throw new VerificationFailure("ZPH1002", "Unsupported System.Range member.", location);
        }
    }

    // Range.GetOffsetAndLength compares the two endpoints directly.
    // Use the same unsigned checks for a range passed to AsSpan.
    private (Value Start, Value Count) ResolveRange(SliceBounds range, BitVecExpr length, State state, Location location)
    {
        Value start = IndexOffset(range.Start, length);
        Value end = IndexOffset(range.End!, length);
        return (start, RangeLength(start, end, length, state, location));
    }

    private Value RangeLength(Value start, Value end, BitVecExpr length, State state, Location location)
    {
        if (start.Type != Word.Int32 || end.Type != Word.Int32)
        {
            throw new VerificationFailure("ZPH1002", "A range requires Int32 endpoints.", location);
        }

        _prover.Prove(state, Z.MkAnd(Z.MkBVULE(end.Bits, length), Z.MkBVULE(start.Bits, end.Bits)),
            "ZPH2005", "The range may exceed the collection.", location,
            "Prove that the resolved endpoints satisfy 0 <= start <= end <= length.");
        return Value.Number(Z.MkBVSub(end.Bits, start.Bits), Word.Int32);
    }

    private Value ArrayView(BufferView array, Value start, Value? count, State state, Location location)
    {
        if (start.Bounds is { } bounds)
        {
            // A null array permits Index.Start and 0..0, but rejects ^0 and
            // Range.All. Resolving offsets before this check loses that fact.
            BoolExpr IsStart(SliceIndex index) => Z.MkAnd(Z.MkNot(index.FromEnd), Z.MkEq(index.Distance, Z.MkBV(0, 32)));
            BoolExpr empty = bounds.End == null ? IsStart(bounds.Start) : Z.MkAnd(IsStart(bounds.Start), IsStart(bounds.End));
            _prover.Prove(state, Z.MkOr(array.Present, empty), "ZPH2005",
                "This index or range is invalid on a null array.", location,
                "Require a non-null array or use Index.Start or 0..0.");
            if (bounds.End != null)
            {
                (Value first, Value length) = ResolveRange(bounds, array.Length, state, location);
                return Value.View(array with
                {
                    Offset = array.Relative(first.Bits),
                    Length = length.Bits,
                    IsArray = false,
                    Present = Z.MkTrue()
                });
            }

            start = IndexOffset(bounds.Start, array.Length);
        }

        return Slice(array, count is { } size ? [start, size] : [start], state, location);
    }
}
