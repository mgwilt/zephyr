using System;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Addresses never become integers. The originating view and the permissions
    // on a managed reference survive duplication and intervening instructions.
    private readonly record struct CilSlot(BitVecExpr? Bits, CilType Type = default, BufferView? View = null,
        BitVecExpr? Index = null, int? LocalAddress = null, CilData? StaticData = null,
        BitVecExpr? Exact = null, bool ExactSigned = false, TupleValue? Tuple = null,
        TupleAddress? TupleAddress = null, SliceBounds? Bounds = null)
    {
        public static implicit operator CilSlot(BitVecExpr bits) => new(bits);

        // CIL leaves signedness to the consuming opcode. A previously proved
        // mathematical value applies only under the same interpretation.
        public Value Integer(bool signed) =>
            new(Bits, new Word(Bits!.SortSize, signed), Exact: signed == ExactSigned ? Exact : null);
    }

    private CilSlot[] CilArguments(State state) => _method.Symbol.Parameters.Select(parameter =>
        TypedSlot(state.Bindings[parameter], CilImage.ParameterType(parameter.Type)!.Value)).ToArray();

    private CilSlot TypedSlot(Value value, CilType type) => type.IsScalar ? PushScalar(value) :
        new CilSlot(null, type, value.Buffer, Tuple: value.Tuple, Bounds: value.Bounds);

    private CilSlot RequireReference(CilSlot slot, CilType expected, State state)
    {
        // Deconstruction can spill a managed pointer to a tuple field. Only
        // a pointer to a field of exactly the declared type can inhabit it.
        if (expected.Kind == CilKind.TupleFieldAddress && slot.Type.Kind == expected.Kind &&
            slot.Type.Element == expected.Element && slot.Type.EnumName == expected.EnumName &&
            slot.TupleAddress is { Field: not null })
        {
            return slot;
        }

        if (slot.Type.Kind == CilKind.Null && expected.Kind == CilKind.Array && expected.Element != SignatureTypeCode.Boolean)
        {
            Word element = CilWord(expected.Element);
            return new CilSlot(null, expected, NullArray(element, state).Buffer);
        }

        // Roslyn may spill a managed pointer to a span local while computing
        // the length for a range such as data[1..^1]. Keep the slot identity
        // here and read its current contents at the eventual span call.
        if (slot.Type != expected || slot.View == null && !(expected.IsSpanAddress && slot.LocalAddress != null))
        {
            throw CilImage.Unsupported(_method, "Expected a matching initialized buffer or managed address.");
        }

        return slot;
    }

    private Value CompareReferences(ILOpCode op, CilSlot left, CilSlot right)
    {
        BoolExpr equal = (left.Type.Kind, right.Type.Kind) switch
        {
            (CilKind.Array, CilKind.Array) when left.Type == right.Type && op != Cgt_un => SameArray(left.View!, right.View!),
            (CilKind.Null, CilKind.Array) when op != Cgt_un => Z.MkNot(right.View!.Present),
            (CilKind.Array, CilKind.Null) => Z.MkNot(left.View!.Present),
            (CilKind.Null, CilKind.Null) => Z.MkTrue(),
            _ => throw CilImage.Unsupported(_method, "Invalid buffer comparison.")
        };
        return Value.Boolean(op switch
        {
            Beq or Ceq => equal,
            Bne_un or Cgt_un => Z.MkNot(equal),
            _ => throw CilImage.Unsupported(_method, "Only equality comparisons are allowed on array references.")
        });
    }

    private void ExecuteSpanCall(SpanMember member, FrameState frame, Func<CilSlot> pop)
    {
        if (member.Name == "op_Implicit")
        {
            BufferView input = RequireReference(pop(), member.Owner, frame.State).View!;
            frame.Stack.Add(new CilSlot(null, member.Result, input with { Present = Z.MkTrue(), IsArray = false }));
            return;
        }

        var arguments = new Value[member.Count];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            CilSlot slot = pop();
            arguments[i] = member.Name is "CopyTo" or "TryCopyTo"
                ? Value.View(RequireReference(slot, member.Owner with { Kind = CilKind.Span }, frame.State).View!)
                : FromStack(slot.Bits ?? throw CilImage.Unsupported(_method, "Expected an integer argument."),
                    member.Name == "Fill" ? member.Owner.Element : SignatureTypeCode.Int32);
        }

        // A managed address denotes the slot, even if the local is reassigned
        // between taking its address and consuming the receiver.
        CilSlot address = pop();
        if (address.LocalAddress is int dataSlot && frame.Locals[dataSlot] is { StaticData: { } data } constant)
        {
            if (member.Name != "get_Item" || constant.Type != member.Owner)
            {
                throw CilImage.Unsupported(_method, "Expected a read-only initializer address.");
            }

            _prover.Prove(frame.State, Z.MkEq(arguments[0].Bits, Z.MkBV(0, 32)), "ZPH4002",
                "An initializer copy must start at the first element.", _method.Location);
            frame.Stack.Add(new CilSlot(null, new CilType(default, CilKind.DataAddress), StaticData: data));
            return;
        }

        BufferView receiver = address.LocalAddress is int local
            ? RequireReference(frame.Locals[local], member.Owner, frame.State).View!
            : RequireReference(address, member.Owner.Address, frame.State).View!;
        switch (member.Name)
        {
            case "get_Length":
                frame.Stack.Add(receiver.Length);
                break;
            case "get_IsEmpty":
                frame.Stack.Add(PushValue(Value.Boolean(Z.MkEq(receiver.Length, Z.MkBV(0, 32)))));
                break;
            case "get_Item":
                CheckIndex(frame.State, receiver, arguments[0], _method.Location);
                frame.Stack.Add(new CilSlot(null, member.Result, receiver, arguments[0].Bits));
                break;
            case "Slice":
                Value slice = Slice(receiver, arguments, frame.State, _method.Location);
                frame.Stack.Add(new CilSlot(null, member.Result, slice.Buffer));
                break;
            case "ToArray" when !frame.Guard:
                frame.Stack.Add(TypedSlot(ToArray(frame.State, receiver, _method.Location), member.Result));
                break;
            case "Clear":
                Fill(frame.State, receiver, Z.MkBV(0, receiver.Element.Width), _method.Location);
                break;
            case "Fill":
                Fill(frame.State, receiver, arguments[0].Bits, _method.Location);
                break;
            case "CopyTo" or "TryCopyTo":
                bool canFail = member.Name == "TryCopyTo";
                Value copied = Copy(frame.State, receiver, arguments[0].Buffer!, canFail, _method.Location);
                if (canFail)
                {
                    frame.Stack.Add(PushValue(copied));
                }

                break;
            default:
                throw CilImage.Unsupported(_method, "Unsupported span member.");
        }
    }

    private void ExecuteElement(ILOpCode op, FrameState frame, Func<CilSlot> pop)
    {
        bool store = op is >= Stind_i1 and <= Stind_i8 or >= Stelem_i1 and <= Stelem_i8;
        BitVecExpr? data = store ? pop().Bits ?? throw CilImage.Unsupported(_method, "Expected an integer store.") : null;
        BitVecExpr index;
        BufferView buffer;
        if (op is >= Ldelem_i1 and <= Ldelem_i8 or >= Stelem_i1 and <= Stelem_i8)
        {
            if (pop().Bits is not { SortSize: 32 } offset || pop() is not { Type.Kind: CilKind.Array, View: { } view })
            {
                throw CilImage.Unsupported(_method, "Expected an array with a 32-bit index.");
            }

            index = offset;
            buffer = view;
            CheckIndex(frame.State, buffer, Value.Number(index, Word.Int32), _method.Location);
        }
        else
        {
            CilSlot reference = pop();
            if (reference.Type.Kind == CilKind.TupleFieldAddress)
            {
                AccessTupleField(frame, reference, op, data);
                return;
            }

            if (store && reference.Type.Kind == CilKind.LocalPointer)
            {
                StoreInitializer(frame, reference, op, data!);
                return;
            }

            if (reference.View == null || reference.Index == null ||
                !(reference.Type.Kind == CilKind.ElementAddress || !store && reference.Type.Kind == CilKind.ReadOnlyElementAddress))
            {
                throw CilImage.Unsupported(_method, "Expected an element reference with compatible write permissions.");
            }

            buffer = reference.View;
            index = reference.Index;
        }

        uint width = op switch
        {
            Ldelem_i1 or Ldelem_u1 or Stelem_i1 or Ldind_i1 or Ldind_u1 or Stind_i1 => 8,
            Ldelem_i2 or Ldelem_u2 or Stelem_i2 or Ldind_i2 or Ldind_u2 or Stind_i2 => 16,
            Ldelem_i4 or Ldelem_u4 or Stelem_i4 or Ldind_i4 or Ldind_u4 or Stind_i4 => 32,
            Ldelem_i8 or Stelem_i8 or Ldind_i8 or Stind_i8 => 64,
            _ => throw CilImage.Unsupported(_method, "Unsupported element operation.")
        };
        if (width != buffer.Element.Width || data != null && data.SortSize != Math.Max(32, width))
        {
            throw CilImage.Unsupported(_method, "A buffer access has the wrong element or stack width.");
        }

        if (data != null)
        {
            Write(frame.State, buffer, index, Value.Number(_numbers.Resize(data, false, width), buffer.Element), _method.Location);
        }
        else
        {
            bool signed = op is Ldelem_i1 or Ldelem_i2 or Ldind_i1 or Ldind_i2;
            RequireInitialized(frame.State, buffer, _method.Location, index);
            frame.Stack.Add(_numbers.Resize(Read(frame.State, buffer, index), signed, Math.Max(32, width)));
        }
    }

}
