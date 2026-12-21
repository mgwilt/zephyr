using System;
using System.Reflection.Metadata;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void BinaryPrimitiveCall(BinaryPrimitive primitive)
    {
        int width = 8 * primitive.Size;
        bool wide = width == 64;
        if (primitive.Operation == BinaryOperation.Reverse)
        {
            int source = PopSlot(out _);
            int result = Push(wide);
            if (width > 8)
            {
                _code.Reverse(width, result, source);
            }

            Narrow(result, primitive.Type);
            return;
        }

        int data = -1;
        if (primitive.Writes)
        {
            data = PopSlot(out _);
        }
        else if (primitive.Operation == BinaryOperation.TryRead)
        {
            StackSlot address = Take();
            if (address.Kind != CilKind.OutAddress || _locals[address.LocalAddress] != new CilType(primitive.Type))
            {
                throw Unsupported("TryRead requires a matching integer out local.");
            }

            data = _localRegisters[address.LocalAddress];
            _code.Constant(wide, data, 0);
        }

        StackSlot span = Take();
        CilKind kind = primitive.Writes ? CilKind.Span : CilKind.ReadOnlySpan;
        if (SpanType(span) != new CilType(SignatureTypeCode.Byte, kind))
        {
            throw Unsupported("Expected a compatible byte span.");
        }

        if (span.Table is { } table)
        {
            ReadTableField(primitive, table, span.Descriptor, data);
            return;
        }

        if (span.Buffer is { } buffer)
        {
            BufferField(primitive, buffer, span.Descriptor, data);
            return;
        }

        int pointer = _registers[span.Parameter];
        int index = span.Descriptor ? NextSlot : Zero;
        int skip = -1;
        if (primitive.Conditional)
        {
            skip = _emission.NextLabel++;
            _code.Constant(false, Scratch, (ulong)primitive.Size);
            _code.Compare(false, span.Descriptor ? NextSlot + 1 : pointer + 1, Scratch);
            _code.Branch(skip, Condition.Below);
        }

        if (primitive.Writes)
        {
            if (primitive.BigEndian)
            {
                _code.Reverse(width, data, data);
            }

            _code.Access(true, width, false, data, pointer, index, byteIndex: true);
        }
        else
        {
            if (primitive.Operation == BinaryOperation.Read)
            {
                data = Push(wide);
            }

            _code.Access(false, width, false, data, pointer, index, byteIndex: true);
            if (primitive.BigEndian)
            {
                _code.Reverse(width, data, data);
            }

            Narrow(data, primitive.Type);
        }

        if (primitive.Conditional)
        {
            // The load, store, extension and byte reversal all preserve
            // condition flags. Keep the descriptor live until after access.
            _code.Label(skip);
            _code.Set(Push(false), Condition.AboveOrEqual);
        }
    }

    // A register buffer has no contiguous machine address. Gather or
    // scatter bytes in field order and test a conditional access before
    // the first write, including when the slice has a dynamic offset.
    private void BufferField(BinaryPrimitive primitive, RegisterBuffer buffer, bool descriptor, int data)
    {
        int offset = NextSlot;
        int position = offset + 3;
        int cell = offset + 4;
        int word = offset + 5;
        if (word + 3 >= Scratch)
        {
            throw Unsupported("Too few temporary slots for a local binary field.");
        }

        bool wide = primitive.Size == 8;
        int result = primitive.Conditional ? Push(false) : -1;
        if (primitive.Operation == BinaryOperation.Read)
        {
            data = Push(wide);
        }

        if (buffer.Count < primitive.Size)
        {
            if (!primitive.Conditional)
            {
                throw Unsupported("The local buffer cannot hold this binary field.");
            }

            _code.Move(false, result, Zero);
            return;
        }

        int failed = -1;
        if (primitive.Conditional && descriptor)
        {
            failed = _emission.NextLabel++;
            _code.Constant(false, Scratch, (uint)primitive.Size);
            _code.Compare(false, offset + 1, Scratch);
            _code.Branch(failed, Condition.Below);
        }

        for (int i = 0; i < primitive.Size; i++)
        {
            int shift = 8 * (primitive.BigEndian ? primitive.Size - 1 - i : i);
            if (descriptor)
            {
                _code.Constant(false, position, (uint)i);
                _code.Add(false, position, offset, position);
            }

            if (primitive.Writes)
            {
                _code.Constant(false, Scratch, (uint)shift);
                _code.ShiftRight(wide, cell, data, Scratch, signed: false);
                if (descriptor)
                {
                    StoreBuffer(buffer, cell, position, word);
                }
                else
                {
                    StoreFixed(buffer, i, cell, word);
                }
            }
            else
            {
                if (descriptor)
                {
                    LoadBuffer(buffer, position, cell, word + 1, signed: false);
                }
                else
                {
                    LoadFixed(buffer, i, cell);
                }

                _code.Constant(false, Scratch, (uint)shift);
                _code.ShiftLeft(wide, cell, cell, Scratch);
                _code.Or(wide, word, i == 0 ? Zero : word, cell);
            }
        }

        if (!primitive.Writes)
        {
            _code.Move(wide, data, word);
            Narrow(data, primitive.Type);
        }

        if (primitive.Conditional)
        {
            CompleteField(result, failed);
        }
    }

    // A field can straddle two packed words. Select among complete byte
    // windows when a slice supplies a dynamic offset. For a whole table
    // the starting position is constant and a single immediate suffices.
    private void ReadTableField(BinaryPrimitive primitive, LiteralTable table, bool descriptor, int data)
    {
        int offset = NextSlot;
        bool wide = primitive.Size == 8;
        int result = Push(!primitive.Conditional && wide);
        if (!primitive.Conditional)
        {
            data = result;
        }

        if (table.Count < primitive.Size)
        {
            if (!primitive.Conditional)
            {
                throw Unsupported("A binary field requires a complete value in the table.");
            }

            // TryRead has already zeroed the out parameter.
            _code.Move(false, result, Zero);
            return;
        }

        int failed = -1;
        if (primitive.Conditional && descriptor)
        {
            failed = _emission.NextLabel++;
            _code.Constant(false, Scratch, (uint)primitive.Size);
            _code.Compare(false, offset + 1, Scratch);
            _code.Branch(failed, Condition.Below);
        }

        // Once the length check has passed, reuse its register until
        // the last comparison consumes the offset register.
        int selected = descriptor ? offset + 1 : data;
        ReadOnlySpan<byte> bytes = table.Data.Bytes.AsSpan();
        _code.Constant(wide, selected, TableEncoding.Pack(bytes[..primitive.Size]));
        if (descriptor)
        {
            for (int i = 1; i <= table.Count - primitive.Size; i++)
            {
                _code.Constant(false, Scratch, (uint)i);
                _code.Compare(false, offset, Scratch);
                _code.Constant(wide, Scratch, TableEncoding.Pack(bytes.Slice(i, primitive.Size)));
                _code.Select(wide, selected, Scratch, selected, Condition.Equal);
            }

            _code.Move(wide, data, selected);
        }

        if (primitive.BigEndian)
        {
            _code.Reverse(8 * primitive.Size, data, data);
        }

        Narrow(data, primitive.Type);
        if (primitive.Conditional)
        {
            CompleteField(result, failed);
        }
    }

    private void CompleteField(int result, int failed)
    {
        _code.Constant(false, result, 1);
        if (failed >= 0)
        {
            int done = _emission.NextLabel++;
            _code.Branch(done);
            _code.Label(failed);
            _code.Move(false, result, Zero);
            _code.Label(done);
        }
    }
}
