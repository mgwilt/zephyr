using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Dictionary<int, (BufferView View, bool Writable)> _nativeBuffers = [];

    private void InitializeNativeBuffers(State entry)
    {
        _nativeBuffers.Clear();
        int register = 0;
        ITypeSymbol? element = null;
        foreach (IParameterSymbol parameter in _method.Symbol.Parameters)
        {
            if (entry.Bindings[parameter].Buffer is { } view)
            {
                if (parameter.Type is not INamedTypeSymbol span || !IsSpan(span) ||
                    element != null && !SymbolEqualityComparer.Default.Equals(element, span.TypeArguments[0]))
                {
                    throw NativeFailure("Expected spans of a single element type.");
                }

                element = span.TypeArguments[0];
                _nativeBuffers.Add(register++, (view, span.Name == "Span"));
            }
            else if (entry.Bindings[parameter].Tuple is { } tuple)
            {
                register += tuple.Items.Length - 1;
            }

            register++;
        }

        if (register > 8)
        {
            throw NativeFailure("Too many arguments for a native leaf.");
        }

        if (_nativeBuffers.Count != 0)
        {
            ConstrainNativeBuffers(entry);
            _prover.RequireConsistent(entry, _method.Location);
        }
    }

    // Native callers supply valid, aligned, untagged storage. Abstract positions
    // are element addresses. Scale to a byte pointer only at the ABI boundary.
    private BitVecExpr ByteAddress(BufferView view, BitVecExpr address) =>
        Z.MkBVMul(address, Z.MkBV(view.Element.Width / 8, 64));

    private void ConstrainNativeBuffers(State state)
    {
        foreach ((BufferView view, _) in _nativeBuffers.Values)
        {
            ulong last = ulong.MaxValue / (view.Element.Width / 8);
            Assume(state, Z.MkBVULE(End(view), Z.MkBV(last, 64)));
            Assume(state, Z.MkOr(Z.MkEq(view.Length, Z.MkBV(0, 32)), Z.MkNot(Z.MkEq(view.Address, Z.MkBV(0, 64)))));
        }
    }

    private List<BitVecExpr?> NativeValues(State state, LoopLocal?[]? locals)
    {
        var values = new List<BitVecExpr?>();
        foreach (IParameterSymbol parameter in _method.Symbol.Parameters)
        {
            Value value = state.Bindings[parameter];
            if (value.Buffer is { } view)
            {
                if (_entry.Bindings[parameter].Buffer != view)
                {
                    throw NativeFailure("A span binding changed at a native loop boundary.");
                }

                values.Add(ByteAddress(view, view.Address));
                values.Add(view.Length);
            }
            else if (value.Tuple is { } tuple)
            {
                foreach (Value field in tuple.Items)
                {
                    AddArgument(field);
                }
            }
            else
            {
                AddArgument(value);
            }
        }

        foreach (LoopLocal? local in locals ?? [])
        {
            // Compiler temporaries have unconstrained contents on entry.
            Value? value = local?.Read(state);
            if (value?.Buffer is { } view)
            {
                values.Add(view.Offset ?? Z.MkBV(0, 32));
                values.Add(view.Length);
            }
            else if (value?.Tuple is { } tuple)
            {
                foreach (Value field in tuple.Items)
                {
                    values.Add(PushValue(field));
                }
            }
            else
            {
                values.Add(value == null ? null : PushValue(value.Value));
            }
        }

        if (values.Count > 17)
        {
            throw NativeFailure("The live values require too many register or spill slots.");
        }

        return values;

        void AddArgument(Value item)
        {
            // At ABI entry the upper bits of narrow arguments are arbitrary.
            // A loop cut instead observes the canonical CIL stack value.
            values.Add(locals != null ? PushValue(item) : item.Scalar is BoolExpr boolean
                ? (BitVecExpr)Z.MkITE(boolean, Z.MkBV(1, 8), Z.MkBV(0, 8)) : item.Bits);
        }
    }

    private BitVecExpr[] NativeRegisters(State state, NativeLayout layout, LoopLocal?[]? locals = null)
    {
        List<BitVecExpr?> values = NativeValues(state, locals);
        var registers = new BitVecExpr[layout.Capacity];
        for (int i = 0; i < registers.Length; i++)
        {
            registers[i] = Z.MkBVConst(FreshName($"{_prover.Layer}.r{i}"), 64);
        }

        int[] locations = locals == null ? layout.Arguments : layout.LiveSlots;
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } bits)
            {
                continue;
            }

            int slot = locations[i];
            registers[slot] = bits.SortSize == 64 ? bits :
                Z.MkConcat(Z.MkExtract(63, bits.SortSize, registers[slot]), bits);
        }

        return registers;
    }

    // Verify the actual byte address against the logical access, including
    // after register writes and on an arbitrary loop iteration.
    private BitVecExpr? NativeAccess(State state, BufferView view, BitVecExpr pointer,
        BitVecExpr displacement, BitVecExpr offset, int byteOffset, bool store, bool signed, BitVecExpr data)
    {
        CheckIndex(state, view, Value.Number(offset, Word.UInt32), _method.Location);
        BitVecExpr effective = Z.MkBVAdd(pointer, displacement);
        _prover.Prove(state, Z.MkAnd(
            Z.MkEq(pointer, ByteAddress(view, view.Address)), Z.MkBVUGE(effective, pointer),
            Z.MkEq(effective, ByteAddress(view, Address(view, offset)))),
            "ZPH5002", $"The byte address at offset {byteOffset} can differ from the span access.", _method.Location);
        if (store)
        {
            BitVecExpr bits = _numbers.Resize(data, false, view.Element.Width);
            Write(state, view, offset, Value.Number(bits, view.Element), _method.Location);
            return null;
        }

        BitVecExpr element = Read(state, view, offset);
        return _numbers.Resize(signed ? _numbers.Resize(element, true, 32) : element, false, 64);
    }
}
