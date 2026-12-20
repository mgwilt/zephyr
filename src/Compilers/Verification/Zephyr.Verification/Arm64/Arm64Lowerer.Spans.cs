using System.Collections.Generic;
using System.Reflection.Metadata;
using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    // All stores to a slot must designate the same parameter or table. In a method
    // without slicing this is the complete descriptor, including foreach
    // captures. Otherwise retain an element offset and length in two registers.
    private readonly Dictionary<int, StackSlot> _spanLocals = [];
    private readonly Dictionary<int, StackSlot> _spanAddresses = [];

    private readonly record struct NativeSpan(int Pointer, int Offset, int Length, LiteralTable? Table = null)
    {
        public bool WholeTable => Table != null && Offset == Zero;
    }

    // Slices already have an offset and length on the evaluation stack.
    // Only an unsliced table needs a new register for its length.
    private NativeSpan PopSpan(CilType type, int lengthRegister)
    {
        StackSlot span = Take();
        if (SpanType(span) != type)
        {
            throw Unsupported("Expected a span with the same element type.");
        }

        if (span.Table is { } table)
        {
            if (type.Kind != CilKind.ReadOnlySpan || lengthRegister >= Scratch)
            {
                throw Unsupported("A constant table needs a read-only view and a free length register.");
            }

            if (span.Descriptor)
            {
                return new(-1, NextSlot, NextSlot + 1, table);
            }

            _code.Constant(false, lengthRegister, (uint)table.Count);
            return new(-1, Zero, lengthRegister, table);
        }

        int pointer = _registers[span.Parameter];
        return span.Descriptor ? new(pointer, NextSlot, NextSlot + 1) : new(pointer, Zero, pointer + 1);
    }

    private void PushSpanParameter(int parameter)
    {
        int descriptor = _descriptors[parameter];
        int top = Push(new StackSlot(false, parameter, Kind: _parameters[parameter].Kind,
            Descriptor: descriptor >= 0, Table: _tables[parameter]));
        if (descriptor >= 0)
        {
            _code.Move(false, top, descriptor);
            _code.Move(false, top + 1, descriptor + 1);
        }
    }

    // A compiler-generated managed pointer may be saved while computing a
    // range. Re-read a referenced local at the load, without materializing a
    // machine address for it. An argument cannot be rebound by verified CIL.
    private void SpanAddress(int slot, bool store)
    {
        if (store)
        {
            StackSlot source = Take();
            if (SpanType(source) is not { } type || type.Address != _locals[slot] ||
                _spanAddresses.TryGetValue(slot, out StackSlot previous) && previous != source)
            {
                throw Unsupported("A managed span address needs one stable target.");
            }

            _spanAddresses[slot] = source;
        }
        else if (!_spanAddresses.TryGetValue(slot, out StackSlot address))
        {
            throw Unsupported("Unbound span address.");
        }
        else if (address.LocalAddress >= 0)
        {
            SpanLocal(address.LocalAddress, store: false, address: true);
        }
        else
        {
            PushSpanParameter(address.Parameter);
        }
    }

    private CilType? SpanType(StackSlot span)
    {
        if (span.Element || span.Kind is not (CilKind.Span or CilKind.ReadOnlySpan))
        {
            return null;
        }

        return span.Table?.Type ?? (span.Parameter < 0 ? null : _parameters[span.Parameter] with { Kind = span.Kind });
    }

    private void SpanLocal(int slot, bool store, bool address)
    {
        if (store)
        {
            StackSlot source = Take();
            StackSlot binding = source with { Descriptor = _slices, LocalAddress = -1 };
            if (SpanType(source) != _locals[slot] ||
                _spanLocals.TryGetValue(slot, out StackSlot prior) && prior != binding)
            {
                throw Unsupported("A span local must keep one backing parameter or constant table of the same type.");
            }

            _spanLocals[slot] = binding;
            if (_slices)
            {
                int target = _localRegisters[slot];
                if (source.Descriptor)
                {
                    _code.Move(false, target, NextSlot);
                    _code.Move(false, target + 1, NextSlot + 1);
                }
                else
                {
                    _code.Constant(false, target, 0);
                    if (source.Table != null)
                    {
                        _code.Constant(false, target + 1, (uint)source.Table.Count);
                    }
                    else
                    {
                        _code.Move(false, target + 1, _registers[source.Parameter] + 1);
                    }
                }
            }

            return;
        }

        if (!_spanLocals.TryGetValue(slot, out StackSlot local))
        {
            if (address && _locals[slot].Kind == CilKind.ReadOnlySpan)
            {
                // A byte literal constructor initializes the local in place.
                Push(new StackSlot(false, Kind: CilKind.ReadOnlySpanAddress, LocalAddress: slot));
                return;
            }

            throw Unsupported("Expected a span local with a known backing store.");
        }

        int top = Push(local with { LocalAddress = address ? slot : -1 });
        if (_slices)
        {
            _code.Move(false, top, _localRegisters[slot]);
            _code.Move(false, top + 1, _localRegisters[slot] + 1);
        }
    }

    // Never forge a new native pointer. Accumulate offsets in element units,
    // then address the original pointer with the absolute element index.
    private void SpanCall(SpanMember member)
    {
        if (member.Name is "CopyTo" or "TryCopyTo" or "Fill" or "Clear")
        {
            BulkSpanCall(member);
            return;
        }

        int count = member.Name == "Slice" && member.Count == 2 ? PopSlot(out _) : -1;
        int index = member.Name is "get_Item" or "Slice" ? PopSlot(out _) : -1;
        StackSlot span = Take();
        if (SpanType(span) != member.Owner)
        {
            throw Unsupported("Expected a compatible span parameter or constant table.");
        }

        int first = NextSlot;
        int length = span.Descriptor ? first + 1 : span.Table != null ? Scratch : _registers[span.Parameter] + 1;
        if (length == Scratch && (member.Name is "get_Length" or "get_IsEmpty" ||
            member.Name == "Slice" && count < 0))
        {
            _code.Constant(false, length, (uint)span.Table!.Count);
        }

        switch (member.Name)
        {
            case "op_Implicit" when member.Result.Kind == CilKind.ReadOnlySpan:
                Push(span with { Kind = member.Result.Kind });
                break;
            case "Slice":
                Offset(Push(span with { Descriptor = true, LocalAddress = -1 }));
                if (count >= 0)
                {
                    _code.Move(false, first + 1, count);
                }
                else
                {
                    _code.Subtract(false, first + 1, length, index);
                }

                break;
            case "get_Length":
                _code.Move(false, Push(false), length);
                break;
            case "get_IsEmpty":
                _code.Compare(false, length, Zero);
                _code.Set(Push(false), Condition.Equal);
                break;
            case "get_Item":
                Offset(Push(span with { Element = true, Descriptor = false, LocalAddress = -1 }));
                break;
            default:
                throw Unsupported("Expected span indexing, slicing, read-only conversion, Length or IsEmpty.");
        }

        void Offset(int target)
        {
            if (span.Descriptor)
            {
                _code.Add(false, target, first, index);
            }
            else
            {
                _code.Move(false, target, index);
            }
        }
    }

    private void SpanAccess(ILOpCode op)
    {
        bool store = op is >= Stind_i1 and <= Stind_i8;
        int data = store ? PopSlot(out _) : -1;
        StackSlot reference = Take();
        if (!reference.Element || reference.Parameter < 0 && reference.Table == null ||
            store && reference.Kind == CilKind.ReadOnlySpan)
        {
            throw Unsupported("Expected a compatible span element reference.");
        }

        int width = op switch
        {
            Ldind_i1 or Ldind_u1 or Stind_i1 => 8,
            Ldind_i2 or Ldind_u2 or Stind_i2 => 16,
            Ldind_i4 or Ldind_u4 or Stind_i4 => 32,
            Ldind_i8 or Stind_i8 => 64,
            _ => throw Unsupported("Unsupported element width.")
        };
        int index = NextSlot;
        if (!store)
        {
            data = Push(width == 64);
        }

        bool signed = op is Ldind_i1 or Ldind_i2;
        if (reference.Table != null)
        {
            SelectTableWord(reference.Table, width, index, NextSlot);
            ExtractTableElement(reference.Table, width, signed, index, data, NextSlot);
        }
        else
        {
            _code.Access(store, width, signed, data, _registers[reference.Parameter], index);
        }
    }
}
