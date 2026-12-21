using System;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    // Visit physical slots in reverse priority order. The last in-range
    // match wins. Unsigned subtraction rejects both sides of a slice, and
    // the returned index is relative to its start.
    private void SearchBuffer(SpanSearch search, NativeSpan span, int width, bool signed,
        int[] keys, int result, int found)
    {
        RegisterBuffer buffer = span.Buffer!;
        int candidate = found + 1;
        int selected = found + 2;
        int narrow = found + 3;
        _code.Constant(false, found, uint.MaxValue);
        for (int step = 0; step < buffer.Count; step++)
        {
            int i = search.Last ? step : buffer.Count - step - 1;
            _code.Constant(false, candidate, (uint)i);
            if (span.Offset != Zero)
            {
                _code.Subtract(false, candidate, candidate, span.Offset);
                _code.Compare(false, candidate, span.Length);
                _code.Select(false, candidate, candidate, found, Condition.Below);
            }

            LoadFixed(buffer, i, narrow, signed);
            int hit = search.Except ? found : candidate;
            int miss = search.Except ? candidate : found;
            if (search.Range)
            {
                _code.Compare(width == 64, narrow, keys[0]);
                _code.Select(false, selected, hit, miss, signed ? Condition.GreaterOrEqual : Condition.AboveOrEqual);
                _code.Compare(width == 64, narrow, keys[1]);
                _code.Select(false, found, selected, miss, signed ? Condition.LessOrEqual : Condition.BelowOrEqual);
            }
            else
            {
                int current = miss;
                foreach (int key in keys)
                {
                    _code.Compare(width == 64, narrow, key);
                    _code.Select(false, selected, hit, current, Condition.Equal);
                    current = selected;
                }

                _code.Move(false, found, current);
            }
        }

        if (search.Contains)
        {
            _code.Compare(false, found, Zero);
            _code.Set(result, Condition.GreaterOrEqual);
        }
        else
        {
            _code.Move(false, result, found);
        }
    }

    // One side of every transfer has a fixed capacity. Emit a finite
    // sequence and check the actual length before touching caller storage.
    // Two views into the same buffer can overlap in either direction.
    private void TransferBuffer(NativeSpan source, NativeSpan destination, int width, int? fill,
        int temporary, int complete)
    {
        if (fill is int value)
        {
            RegisterBuffer buffer = destination.Buffer!;
            for (int i = 0; i < buffer.Count; i++)
            {
                StoreFixed(buffer, i, value, temporary, destination);
            }

            return;
        }

        if (source.Buffer != null && source.Buffer == destination.Buffer)
        {
            int backward = _emission.NextLabel++;
            _code.Compare(false, destination.Offset, source.Offset);
            _code.Branch(backward, Condition.Above);
            Copy(descending: false);
            _code.Branch(complete);
            _code.Label(backward);
            Copy(descending: true);
        }
        else
        {
            Copy(descending: false);
        }

        void Copy(bool descending)
        {
            int limit = Math.Min(source.Capacity, destination.Capacity);
            int relative = temporary;
            int index = temporary + 1;
            int data = temporary + 2;
            int packed = temporary + 3;
            for (int i = 0; i < limit; i++)
            {
                _code.Constant(false, relative, (uint)i);
                if (source.Offset != Zero || source.Capacity == int.MaxValue)
                {
                    _code.Compare(false, source.Length, relative);
                    _code.Branch(complete, Condition.Equal);
                }

                if (descending)
                {
                    _code.Constant(false, relative, (uint)i + 1);
                    _code.Subtract(false, relative, source.Length, relative);
                }

                if (!descending && source is { Offset: Zero, Buffer: { } input })
                {
                    LoadFixed(input, i, data);
                }
                else
                {
                    LoadSpanElement(source, width, false, Position(source), data, packed);
                }

                if (!descending && destination is { Offset: Zero, Buffer: { } output })
                {
                    StoreFixed(output, i, data, packed);
                }
                else if (destination.Buffer is { } target)
                {
                    StoreBuffer(target, data, Position(destination), packed);
                }
                else
                {
                    _code.Access(true, width, false, data, destination.Pointer, Position(destination));
                }
            }

            int Position(NativeSpan span)
            {
                if (span.Offset == Zero)
                {
                    return relative;
                }

                _code.Add(false, index, span.Offset, relative);
                return index;
            }
        }
    }
}
