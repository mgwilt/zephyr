using System;
using System.Reflection.Metadata;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // A managed reference denotes a slot in the current frame. Never keep a
    // snapshot here: other instructions may write the slot before a dereference.
    private sealed record TupleAddress(bool Argument, int Slot, int? Field = null);

    private CilSlot InitialTuple(CilType type, bool arbitrary = false) => ConstructTuple(type, field =>
        FromStack(arbitrary ? Z.MkBVConst(FreshName("cil.temp"), StackWidth(field)) : Z.MkBV(0, StackWidth(field)), field));

    private static CilSlot ConstructTuple(CilType type, Func<SignatureTypeCode, Value> popTyped)
    {
        var items = new Value[type.Fields.Count];
        for (int i = items.Length - 1; i >= 0; i--)
        {
            items[i] = popTyped(type.Fields[i]);
        }

        return new CilSlot(null, type, Tuple: new TupleValue([.. items]));
    }

    private TupleValue RequireTuple(CilSlot slot, CilType expected) =>
        slot.Type == expected && slot.Tuple is { } value
            ? value : throw CilImage.Unsupported(_method, "Expected a matching value tuple.");

    private ref CilSlot TupleTarget(FrameState frame, CilSlot address, CilType owner)
    {
        if (address.Type != owner.Address || address.TupleAddress is not { Field: null } location)
        {
            throw CilImage.Unsupported(_method, "Expected an address of a matching value tuple.");
        }

        CilSlot[] slots = location.Argument ? frame.Arguments : frame.Locals;
        return ref slots[location.Slot];
    }

    private void ExecuteTupleField(ILOpCode op, CilType owner, int field, FrameState frame, Func<CilSlot> pop,
        Func<SignatureTypeCode, Value> popTyped)
    {
        Value data = op == Stfld ? popTyped(owner.Fields[field]) : default;
        CilSlot receiver = pop();
        if (op == Ldfld)
        {
            CilSlot source = receiver.Type.IsTuple ? receiver : TupleTarget(frame, receiver, owner);
            frame.Stack.Add(PushScalar(RequireTuple(source, owner).Items[field]));
            return;
        }

        ref CilSlot target = ref TupleTarget(frame, receiver, owner);
        if (op == Ldflda)
        {
            frame.Stack.Add(new CilSlot(null, new CilType(owner.Fields[field], CilKind.TupleFieldAddress, owner.Fields,
                owner.Fields.EnumAt(field)),
                TupleAddress: receiver.TupleAddress! with { Field = field }));
            return;
        }

        ReplaceField(ref target, owner, field, data);
    }

    private void ReplaceField(ref CilSlot target, CilType owner, int field, Value value)
    {
        TupleValue tuple = RequireTuple(target, owner);
        target = target with { Tuple = tuple with { Items = tuple.Items.SetItem(field, value) } };
    }

    private void AccessTupleField(FrameState frame, CilSlot reference, ILOpCode op, BitVecExpr? data)
    {
        if (reference.TupleAddress is not { Field: int field } address)
        {
            throw CilImage.Unsupported(_method, "Expected an address of a tuple field.");
        }

        var owner = new CilType(default, CilKind.Tuple, reference.Type.Fields);
        CilSlot[] slots = address.Argument ? frame.Arguments : frame.Locals;
        ref CilSlot target = ref slots[address.Slot];
        SignatureTypeCode type = owner.Fields[field];
        uint width = type == SignatureTypeCode.Boolean ? 8 : CilWord(type).Width;
        uint access = op switch
        {
            Ldind_i1 or Ldind_u1 or Stind_i1 => 8,
            Ldind_i2 or Ldind_u2 or Stind_i2 => 16,
            Ldind_i4 or Ldind_u4 or Stind_i4 => 32,
            Ldind_i8 or Stind_i8 => 64,
            _ => 0
        };
        if (access != width)
        {
            throw CilImage.Unsupported(_method, "A managed reference has the wrong tuple field width.");
        }

        if (data == null)
        {
            Value value = RequireTuple(target, owner).Items[field];
            frame.Stack.Add(type == SignatureTypeCode.Boolean ? PushValue(value) :
                _numbers.Resize(value.Bits, op is Ldind_i1 or Ldind_i2, StackWidth(type)));
            return;
        }

        Value assigned = FromStack(data, type);
        if (type == SignatureTypeCode.Boolean)
        {
            _prover.Prove(frame.State, Z.MkBVULE(data, Z.MkBV(1, 32)), "ZPH4002",
                "CIL can write a noncanonical Boolean into a tuple.", _method.Location);
        }

        ReplaceField(ref target, owner, field, assigned);
    }
}
