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

    // Reconstruct register-backed storage from the source allocation order,
    // independently of the emitter. Literal tables have immutable snapshots
    // and consume no mutable register slots. Check the complete allocation
    // even when a surviving slice hides some of its elements.
    private IEnumerable<(int Slot, uint Shift, BitVecExpr Bits, BoolExpr Live)> NativeBufferCells(
        State state, NativeLayout layout, int first)
    {
        int next = first;
        foreach (BufferView view in state.Allocations)
        {
            if (view.StackSlot is not int slot || view.LiteralBase != null)
            {
                continue;
            }

            int perWord = 64 / (int)view.Element.Width;
            if (view.Length.Simplify() is not BitVecNum size ||
                size.UInt64 > (ulong)((layout.LiveSlots.Length - next) * perWord))
            {
                throw NativeFailure("A fixed local buffer and its loop variables must fit the native slots.");
            }

            for (int i = 0; i < size.Int; i++)
            {
                BitVecExpr index = Z.MkBV(i, 32);
                var initialized = (BoolExpr)Z.MkSelect(state.StackBuffers[slot].Initialized, index);
                uint shift = (uint)(i % perWord) * view.Element.Width;
                yield return (layout.LiveSlots[next + i / perWord], shift, Read(state, view, index), initialized);
            }

            next += (size.Int + perWord - 1) / perWord;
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

        if (locals != null)
        {
            foreach ((int slot, uint shift, BitVecExpr bits, BoolExpr live) in NativeBufferCells(state, layout, values.Count))
            {
                // Carry exactly the initialized bits across iterations.
                // Adjacent cells and unused bits of the final word stay
                // independent even when one field has been initialized.
                BitVecExpr previous = registers[slot];
                uint end = shift + bits.SortSize;
                BitVecExpr old = Z.MkExtract(end - 1, shift, previous);
                var field = (BitVecExpr)Z.MkITE(live, bits, old);
                BitVecExpr low = shift == 0 ? field : Z.MkConcat(field, Z.MkExtract(shift - 1, 0, previous));
                registers[slot] = end == 64 ? low : Z.MkConcat(Z.MkExtract(63, end, previous), low);
            }
        }

        return registers;
    }

    // Verify the actual byte address against the logical access, including
    // after register writes and on an arbitrary loop iteration.
    private BitVecExpr? NativeAccess(Machine machine, BufferView view, BitVecExpr pointer,
        BitVecExpr displacement, BitVecExpr offset, int byteOffset, bool store, bool signed, BitVecExpr data, uint width)
    {
        State state = machine.State;
        if (width == view.Element.Width)
        {
            // A bulk step is checked against the complete transfer after
            // its access pattern is known, including the enclosing bounds.
            if (machine.Transfers == null)
            {
                CheckIndex(state, view, Value.Number(offset, Word.UInt32), _method.Location);
            }
        }
        else
        {
            if (machine.Transfers != null || view.Element.Width != 8 || width is not (16 or 32 or 64) || signed)
            {
                throw NativeFailure("Expected an unscaled word access to a byte span.");
            }

            // Widen before adding the access size. A wrapped 32-bit index
            // can never bring an out-of-range access back into the span.
            BitVecExpr end = Z.MkBVAdd(Z.MkZeroExt(32, offset), Z.MkBV(width / 8, 64));
            _prover.Prove(state, Z.MkBVULE(end, Z.MkZeroExt(32, view.Length)), "ZPH5002",
                $"A {width}-bit access at byte offset {byteOffset} can cross the end of a byte span.", _method.Location);
        }

        BitVecExpr effective = Z.MkBVAdd(pointer, displacement);
        _prover.Prove(state, Z.MkAnd(
            Z.MkEq(pointer, ByteAddress(view, view.Address)), Z.MkBVUGE(effective, pointer),
            Z.MkEq(effective, ByteAddress(view, Address(view, offset)))),
            "ZPH5002", $"The byte address at offset {byteOffset} can differ from the span access.", _method.Location);
        if (width != view.Element.Width)
        {
            return NativeWordAccess(state, view, offset, store, data, width);
        }

        if (store)
        {
            BitVecExpr bits = _numbers.Resize(data, false, view.Element.Width);
            if (machine.Transfers != null)
            {
                // The only admissible store is the final access. The loop
                // verifier checks its entire footprint and commits it once.
                machine.Transfers.Add(new(view, offset, true, bits));
            }
            else
            {
                Write(state, view, offset, Value.Number(bits, view.Element), _method.Location);
            }
            return null;
        }

        BitVecExpr element = Read(state, view, offset);
        machine.Transfers?.Add(new(view, offset, false, element));
        return _numbers.Resize(signed ? _numbers.Resize(element, true, 32) : element, false, 64);
    }

    // The machine is little-endian. Interpret the actual bytes independently
    // of the framework method, including each byte of an unaligned store.
    private BitVecExpr? NativeWordAccess(State state, BufferView view, BitVecExpr offset, bool store,
        BitVecExpr data, uint width)
    {
        if (store)
        {
            var bytes = new BitVecExpr[width / 8];
            for (uint i = 0; i < width / 8; i++)
            {
                bytes[i] = Z.MkExtract(i * 8 + 7, i * 8, data);
            }

            WriteBytes(state, view with { Offset = view.Relative(offset) }, bytes, _method.Location);
            return null;
        }

        BitVecExpr bits = Z.MkBV(0, 64);
        for (uint shift = 0; shift < width; shift += 8)
        {
            BitVecExpr index = Z.MkBVAdd(offset, Z.MkBV(shift / 8, 32));
            BitVecExpr cell = Z.MkZeroExt(56, Read(state, view, index));
            bits = Z.MkBVOR(bits, Z.MkBVSHL(cell, Z.MkBV(shift, 64)));
        }

        return bits;
    }

    private BitVecExpr ReverseBytes(BitVecExpr register)
    {
        uint high = register.SortSize;
        BitVecExpr result = Z.MkExtract(high - 1, high - 8, register);
        for (high -= 8; high != 0; high -= 8)
        {
            result = Z.MkConcat(Z.MkExtract(high - 1, high - 8, register), result);
        }

        return result;
    }
}
