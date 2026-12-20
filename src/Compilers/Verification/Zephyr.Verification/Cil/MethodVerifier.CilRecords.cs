using System;
using System.Reflection.Metadata;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Each of these summaries is available only after the corresponding
    // generated method body and its metadata have been checked.
    private void ExecuteRecordMember(RecordMember member, FrameState frame, Func<CilSlot> pop,
        Func<SignatureTypeCode, Value> popTyped)
    {
        CilType owner = member.Owner;
        switch (member.Operation)
        {
            case RecordOperation.Get:
                TupleValue value = RequireTuple(TupleTarget(frame, pop(), owner), owner);
                frame.Stack.Add(PushScalar(value.Items[member.Index]));
                break;
            case RecordOperation.Init:
                ExecuteTupleField(ILOpCode.Stfld, owner, member.Index, frame, pop, popTyped);
                break;
            case RecordOperation.Deconstruct:
                var locals = new int[owner.Fields.Count];
                for (int i = locals.Length - 1; i >= 0; i--)
                {
                    CilSlot address = pop();
                    if (address.LocalAddress is not int local ||
                        address.Type != new CilType(owner.Fields[i], CilKind.OutAddress, EnumName: owner.Fields.EnumAt(i)))
                    {
                        throw CilImage.Unsupported(_method, "Record deconstruction requires matching scalar out locals.");
                    }

                    locals[i] = local;
                }

                TupleValue source = RequireTuple(TupleTarget(frame, pop(), owner), owner);
                for (int i = 0; i < locals.Length; i++)
                {
                    frame.Locals[locals[i]] = PushScalar(source.Items[i]);
                }

                break;
            case RecordOperation.EqualsValue or RecordOperation.Equal or RecordOperation.NotEqual:
                TupleValue right = RequireTuple(pop(), owner);
                TupleValue left = RequireTuple(member.Operation == RecordOperation.EqualsValue
                    ? TupleTarget(frame, pop(), owner) : pop(), owner);
                var equal = EqualValues(new Value(Tuple: left), new Value(Tuple: right));
                frame.Stack.Add(PushScalar(Value.Boolean(member.Operation == RecordOperation.NotEqual ? Z.MkNot(equal) : equal)));
                break;
            default:
                throw CilImage.Unsupported(_method, "Unknown record operation.");
        }
    }
}
