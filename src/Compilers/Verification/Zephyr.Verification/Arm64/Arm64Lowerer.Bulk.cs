using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private readonly record struct NativeSpan(int Pointer, int Offset, int Length, LiteralTable? Table = null);

    // The descriptor lives on the CIL evaluation stack. Read both arguments
    // before reusing either slot for the TryCopyTo result.
    private void BulkSpanCall(SpanMember member)
    {
        int temporary = NextSlot;
        int width = NativeTupleLayout.FieldSize(member.Owner.Element) * 8;
        bool copy = member.Name is "CopyTo" or "TryCopyTo";
        bool conditional = member.Name == "TryCopyTo";
        int value = member.Name == "Fill" ? PopSlot(out _) : Zero;
        NativeSpan destination = PopSpan(CilKind.Span);
        NativeSpan source = copy ? PopSpan(member.Owner.Kind) : default;
        if (source.Table is { Count: 0 })
        {
            if (conditional)
            {
                _code.Constant(false, Push(false), 1);
            }

            return;
        }

        // A packed lookup uses Scratch for immediate operands. Keep the
        // loop counter live in its own register across that lookup.
        int counter = source.Table == null ? Scratch : temporary + 5;
        int count = copy ? source.Length : destination.Length;
        int failed = _emission.NextLabel++;
        int complete = _emission.NextLabel++;
        int done = _emission.NextLabel++;
        if (temporary + 3 >= Scratch)
        {
            throw Unsupported("Too few temporary slots for a span operation.");
        }

        if (conditional)
        {
            _code.Compare(false, count, destination.Length);
            _code.Branch(failed, Condition.Above);
        }

        // Empty spans need no dereference. At each loop head the counter
        // holds the number of elements left to transfer.
        _code.Move(false, counter, count);
        _code.Compare(false, counter, Zero);
        _code.Branch(complete, Condition.Equal);

        if (copy && source.Table == null)
        {
            // Compare *effective* byte addresses, even when different slices
            // share the very same argument. Only the ordering uses pointers.
            // Actual loads and stores keep the original base and scale.
            int backward = _emission.NextLabel++;
            int from = Start(source, temporary);
            int to = Start(destination, temporary + 1);
            _code.Compare(true, to, from);
            _code.Branch(backward, Condition.Above);
            Transfer(descending: false);
            _code.Branch(complete);
            _code.Label(backward);
        }

        Transfer(descending: true);
        _code.Label(complete);
        if (conditional)
        {
            int result = Push(false);
            _code.Constant(false, result, 1);
            _code.Branch(done);
            _code.Label(failed);
            _code.Move(false, result, Zero);
            _code.Label(done);
        }

        NativeSpan PopSpan(CilKind kind)
        {
            StackSlot span = Take();
            if (SpanType(span) != (member.Owner with { Kind = kind }))
            {
                throw Unsupported("Expected a span with the same element type.");
            }

            if (span.Table is { } table)
            {
                if (kind != CilKind.ReadOnlySpan || temporary + 6 >= Scratch)
                {
                    throw Unsupported("A table copy needs a read-only source and seven temporary slots.");
                }

                if (span.Descriptor)
                {
                    return new(-1, NextSlot, NextSlot + 1, table);
                }

                _code.Constant(false, temporary + 6, (uint)table.Count);
                return new(-1, Zero, temporary + 6, table);
            }

            int pointer = _registers[span.Parameter];
            return span.Descriptor ? new(pointer, NextSlot, NextSlot + 1) : new(pointer, Zero, pointer + 1);
        }

        int Start(NativeSpan span, int target)
        {
            if (span.Offset == Zero)
            {
                return span.Pointer;
            }

            _code.Extend(true, target, span.Offset, 32, signed: false);
            for (int bits = 8; bits < width; bits *= 2)
            {
                _code.Add(true, target, target, target);
            }

            _code.Add(true, target, span.Pointer, target);
            return target;
        }

        void Transfer(bool descending)
        {
            int body = _emission.NextLabel++;
            int item = temporary;
            int index = temporary + 1;
            int data = temporary + 2;
            int one = temporary + 3;
            int packed = temporary + 4;
            // A short marker fits entirely in a register. Materialize it
            // once before the loop, including when copying a slice.
            if (source.Table is { Data.Bytes.Length: <= 8 } single)
            {
                SelectTableWord(single, width, Zero, packed);
            }

            _code.Constant(false, one, 1);
            _code.Label(body);
            if (descending)
            {
                _code.Subtract(false, counter, counter, one);
                item = counter;
            }
            else
            {
                _code.Subtract(false, item, count, counter);
            }

            if (source.Table is { } table)
            {
                int position = Index(source);
                if (table.Data.Bytes.Length > 8)
                {
                    SelectTableWord(table, width, position, packed);
                }

                ExtractTableElement(table, width, signed: false, position, data, packed);
            }
            else if (copy)
            {
                _code.Access(false, width, false, data, source.Pointer, Index(source));
            }

            _code.Access(true, width, false, copy ? data : value, destination.Pointer, Index(destination));
            if (!descending)
            {
                _code.Subtract(false, counter, counter, one);
            }

            _code.Compare(false, counter, Zero);
            _code.Branch(body, Condition.NotEqual);

            int Index(NativeSpan span)
            {
                if (span.Offset == Zero)
                {
                    return item;
                }

                _code.Add(false, index, span.Offset, item);
                return index;
            }
        }
    }
}
