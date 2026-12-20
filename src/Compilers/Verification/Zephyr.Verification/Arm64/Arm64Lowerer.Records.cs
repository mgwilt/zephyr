using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void RecordCall(RecordMember member)
    {
        CilTupleShape fields = member.Owner.Fields;
        switch (member.Operation)
        {
            case RecordOperation.Get:
                Access(PopTupleAddress(fields) + member.Index, fields[member.Index], store: false);
                break;
            case RecordOperation.Init:
                int value = PopSlot(out _);
                int target = PopTupleAddress(fields) + member.Index;
                _code.Move(IsWide(fields[member.Index]), target, value);
                Narrow(target, fields[member.Index]);
                break;
            case RecordOperation.Deconstruct:
                var locals = new int[fields.Count];
                for (int i = locals.Length - 1; i >= 0; i--)
                {
                    StackSlot address = Take();
                    if (address.Kind != CilKind.OutAddress || _locals[address.LocalAddress].Element != fields[i])
                    {
                        throw Unsupported("Record deconstruction requires matching out locals.");
                    }

                    locals[i] = _localRegisters[address.LocalAddress];
                }

                int source = PopTupleAddress(fields);
                for (int i = 0; i < locals.Length; i++)
                {
                    _code.Move(IsWide(fields[i]), locals[i], source + i);
                }

                break;
            case RecordOperation.EqualsValue or RecordOperation.Equal or RecordOperation.NotEqual:
                CompareRecords(fields, member.Operation);
                break;
            default:
                throw Unsupported("Unsupported record member.");
        }
    }

    // Only compare the declared values. Native return padding and the CLR's
    // layout of the backing fields have no part in C# record equality.
    private void CompareRecords(CilTupleShape fields, RecordOperation operation)
    {
        int right = PopTuple(fields);
        int left = operation == RecordOperation.EqualsValue ? PopTupleAddress(fields) : PopTuple(fields);
        int result = Push(false);
        for (int i = 0; i < fields.Count; i++)
        {
            _code.Compare(IsWide(fields[i]), left + i, right + i);
            _code.Set(i == 0 ? result : Scratch, Condition.Equal);
            if (i != 0)
            {
                _code.And(false, result, result, Scratch);
            }
        }

        if (operation == RecordOperation.NotEqual)
        {
            _code.Compare(false, result, Zero);
            _code.Set(result, Condition.Equal);
        }
    }
}
