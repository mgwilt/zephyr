using System;
using System.Reflection.Metadata;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private SliceBounds RequireBound(CilSlot slot, CilType type) =>
        slot.Type == type && slot.Bounds is { } bounds && (bounds.End != null) == (type == BoundMember.Range)
            ? bounds : throw CilImage.Unsupported(_method, "Expected a matching index or range.");

    private ref CilSlot BoundTarget(FrameState frame, CilSlot address, CilType type)
    {
        if (address.Type != type.Address || address.LocalAddress is not int slot)
        {
            throw CilImage.Unsupported(_method, "Expected the address of a matching index or range local.");
        }

        return ref frame.Locals[slot];
    }

    private void ExecuteBoundMember(BoundMember member, ILOpCode op, FrameState frame, Func<CilSlot> pop,
        Func<CilType, Value> popValue)
    {
        if (op == ILOpCode.Newobj && member.Name != ".ctor")
        {
            throw CilImage.Unsupported(_method, "Expected an index or range constructor.");
        }

        Value second = member.Second is { } last ? popValue(last) : default;
        Value first = member.First is { } start ? popValue(start) : default;
        SliceBounds? receiver = member.Instance && member.Name != ".ctor"
            ? RequireBound(BoundTarget(frame, pop(), member.Owner), member.Owner) : null;
        Value value = ApplyBoundMember(member, receiver, first, second, frame.State, _method.Location);
        if (member.Name == ".ctor" && op == ILOpCode.Call)
        {
            BoundTarget(frame, pop(), member.Owner) = TypedSlot(value, member.Owner);
            return;
        }

        frame.Stack.Add(TypedSlot(value, member.Name == ".ctor" ? member.Owner : member.Result));
    }

    private void ExecuteArraySpan(ArraySpan span, FrameState frame, Func<CilSlot> pop, Func<CilType, Value> popValue,
        bool assign = false)
    {
        Value? count = span.HasCount ? popValue(BoundMember.Int32) : null;
        Value start = span.Start is { } type ? popValue(type) : _numbers.Constant(0, Word.Int32);
        CilType source = span.Result with { Kind = CilKind.Array };
        BufferView array = RequireReference(pop(), source, frame.State).View!;
        Value result = ArrayView(array, start, count, frame.State, _method.Location);
        StoreSpan(frame, TypedSlot(result, span.Result), pop, assign);
    }

    private void StoreSpan(FrameState frame, CilSlot result, Func<CilSlot> pop, bool assign)
    {
        if (assign)
        {
            if (pop() is not { LocalAddress: int slot } target || target.Type != result.Type.Address)
            {
                throw CilImage.Unsupported(_method, "Expected a matching span local for the constructor.");
            }

            frame.Locals[slot] = result;
            return;
        }

        frame.Stack.Add(result);
    }

    private void ExecuteArrayRange(CilType type, FrameState frame, Func<CilSlot> pop)
    {
        SliceBounds bounds = RequireBound(pop(), BoundMember.Range);
        BufferView array = RequireReference(pop(), type, frame.State).View!;
        RequirePresent(frame.State, array, _method.Location);
        (Value first, Value count) = ResolveRange(bounds, array.Length, frame.State, _method.Location);
        BufferView source = array with { Offset = array.Relative(first.Bits), Length = count.Bits };
        Value result = CopyArrayRange(frame.State, source, _method.Location);
        frame.Stack.Add(TypedSlot(result, type));
    }

    private BoolExpr SameBounds(SliceBounds expected, CilSlot slot, CilType type)
    {
        SliceBounds actual = RequireBound(slot, type);
        BoolExpr Same(SliceIndex a, SliceIndex b) => Z.MkAnd(Z.MkEq(a.Distance, b.Distance), Z.MkEq(a.FromEnd, b.FromEnd));
        BoolExpr first = Same(expected.Start, actual.Start);
        return expected.End == null ? first : Z.MkAnd(first, Same(expected.End, actual.End!));
    }
}
