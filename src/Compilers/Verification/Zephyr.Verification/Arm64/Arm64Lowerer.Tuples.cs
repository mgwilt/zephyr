using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private readonly Dictionary<int, StackSlot> _tupleFieldLocals = [];

    // A deconstruction such as (p.A, p.B) = (p.B, p.A) can spill a
    // managed field reference before either write. Keep the originating
    // register and ordinal, never the old value of the referenced field.
    private void TupleFieldLocal(int slot, bool store)
    {
        if (store)
        {
            StackSlot reference = Take();
            if (reference.Kind != CilKind.TupleFieldAddress || reference.Tuple[reference.Field] != _locals[slot].Element ||
                _tupleFieldLocals.TryGetValue(slot, out StackSlot previous) && previous != reference)
            {
                throw Unsupported("A tuple field reference needs one stable target of the declared type.");
            }

            _tupleFieldLocals[slot] = reference;
        }
        else if (_tupleFieldLocals.TryGetValue(slot, out StackSlot reference))
        {
            Push(reference);
        }
        else
        {
            throw Unsupported("Unbound tuple field reference.");
        }
    }

    private string TupleResultType(string symbol)
    {
        if (new NativeTupleLayout(_result.Fields).Size > 16)
        {
            throw Unsupported("A native tuple result must fit in two 64-bit registers including field alignment.");
        }

        string tag = "struct " + symbol + "_result";
        string fields = string.Join(" ", Enumerable.Range(0, _result.Fields.Count)
            .Select(i => $"{CType(_result.Fields[i])} item{i + 1};"));
        return $"{tag} {{ {fields} }};\n{tag}";
    }

    private void ClearTuple(CilTupleShape fields, int target)
    {
        for (int i = 0; i < fields.Count; i++)
        {
            _code.Constant(IsWide(fields[i]), target + i, 0);
        }
    }

    private void CopyTuple(CilTupleShape fields, int destination, int source)
    {
        // An inline result can reuse the registers holding earlier arguments.
        // Copy toward lower addresses first when the two ranges overlap.
        for (int i = 0; i < fields.Count; i++)
        {
            int field = destination > source && destination < source + fields.Count ? fields.Count - i - 1 : i;
            _code.Move(IsWide(fields[field]), destination + field, source + field);
        }
    }

    private int PopTuple(CilTupleShape fields)
    {
        StackSlot value = Take();
        return value.Kind == CilKind.Tuple && value.Tuple == fields ? NextSlot :
            throw Unsupported("Expected a matching primitive tuple.");
    }

    private int PopTupleAddress(CilTupleShape fields)
    {
        StackSlot value = Take();
        return value.Kind == CilKind.TupleAddress && value.Tuple == fields ? value.TupleAddress :
            throw Unsupported("Expected the address of a matching primitive tuple.");
    }

    private void TupleVariable(CilType type, int register, bool store, bool address)
    {
        if (address)
        {
            // Only the lowering keeps the register number. No machine pointer
            // into an evaluation slot or tuple is ever materialized.
            Push(new StackSlot(false, Kind: CilKind.TupleAddress, Tuple: type.Fields, TupleAddress: register));
        }
        else if (store)
        {
            CopyTuple(type.Fields, register, PopTuple(type.Fields));
        }
        else
        {
            int destination = Push(new StackSlot(false, Kind: CilKind.Tuple, Tuple: type.Fields));
            CopyTuple(type.Fields, destination, register);
        }
    }

    private void CreateTuple(CilTupleShape fields, bool construct)
    {
        // The scalar arguments already occupy consecutive slots in field order.
        for (int i = fields.Count - 1; i >= 0; i--)
        {
            Narrow(PopSlot(out _), fields[i]);
        }

        int first = NextSlot;
        if (construct)
        {
            Push(new StackSlot(false, Kind: CilKind.Tuple, Tuple: fields));
        }
        else
        {
            CopyTuple(fields, PopTupleAddress(fields), first);
        }
    }

    private void TupleField(ILOpCode op, int token)
    {
        (CilType type, int field) = _image.ResolveTupleField(token, _method);
        SignatureTypeCode member = type.Fields[field];
        if (op == Stfld)
        {
            int source = PopSlot(out _);
            int destination = PopTupleAddress(type.Fields) + field;
            _code.Move(IsWide(member), destination, source);
            Narrow(destination, member);
        }
        else if (op == Ldflda)
        {
            int receiver = PopTupleAddress(type.Fields);
            Push(new StackSlot(false, Kind: CilKind.TupleFieldAddress,
                Tuple: type.Fields, TupleAddress: receiver, Field: field));
        }
        else
        {
            int first = _stack[^1].Kind == CilKind.Tuple ? PopTuple(type.Fields) : PopTupleAddress(type.Fields);
            Access(first + field, member, store: false);
        }
    }

    private void IndirectTupleField(ILOpCode op)
    {
        bool store = op is >= Stind_i1 and <= Stind_i8;
        int source = store ? PopSlot(out _) : -1;
        StackSlot reference = Take();
        int register = reference.TupleAddress + reference.Field;
        SignatureTypeCode type = reference.Tuple[reference.Field];
        if (store)
        {
            _code.Move(IsWide(type), register, source);
            Narrow(register, type);
        }
        else if (op is Ldind_i1 or Ldind_u1 or Ldind_i2 or Ldind_u2)
        {
            _code.Extend(false, Push(false), register, NativeTupleLayout.FieldSize(type) * 8, op is Ldind_i1 or Ldind_i2);
        }
        else
        {
            Access(register, type, store: false);
        }
    }

    private bool ReturnTuple(CilTupleShape fields)
    {
        int first = PopTuple(fields);
        if (_continuation != null)
        {
            CopyTuple(fields, _firstRegister, first);
            return false;
        }

        // The C ABI uses one or two integer registers. A field's natural
        // alignment guarantees that it never straddles a register boundary.
        var layout = new NativeTupleLayout(fields);
        for (int i = 0; i < fields.Count; i++)
        {
            int target = layout.Offset(i) / 8;
            int shift = layout.Offset(i) % 8 * 8;
            int source = first + i;
            int width = NativeTupleLayout.FieldSize(fields[i]) * 8;
            int destination = shift == 0 ? target : source;
            if (width < 32)
            {
                _code.Extend(false, destination, source, width, signed: false);
            }
            else
            {
                _code.Move(width == 64, destination, source);
            }

            if (shift != 0)
            {
                _code.Constant(false, Scratch, (uint)shift);
                _code.ShiftLeft(true, source, source, Scratch);
                _code.Or(true, target, target, source);
            }
        }

        return layout.Size > 8;
    }
}
