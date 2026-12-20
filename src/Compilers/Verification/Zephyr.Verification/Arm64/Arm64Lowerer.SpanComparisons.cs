using System;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void SpanComparisonCall(SpanComparison comparison)
    {
        int temporary = NextSlot;
        if (temporary + 9 >= Scratch)
        {
            throw Unsupported("Too few temporary slots for a span comparison.");
        }

        int width = NativeTupleLayout.FieldSize(comparison.Input.Element) * 8;
        int item = comparison.Pattern.IsScalar ? PopSlot(out _) : -1;
        NativeSpan pattern = item < 0 ? PopSpan(comparison.Pattern, temporary + 8) : default;
        NativeSpan input = PopSpan(comparison.Input, temporary + 9);
        bool exact = comparison.Name == "SequenceEqual";
        if (exact && input.WholeTable && !pattern.WholeTable)
        {
            (input, pattern) = (pattern, input);
        }

        int result = Push(false);
        int count = item < 0 ? pattern.Length : temporary + 8;
        if (item >= 0)
        {
            _code.Constant(false, count, 1);
        }

        if (input.Table is { Count: 0 } || pattern.Table is { Count: 0 })
        {
            _code.Compare(false, input.Length, count);
            _code.Set(result, exact ? Condition.Equal : Condition.AboveOrEqual);
            return;
        }

        int failed = _emission.NextLabel++;
        int done = _emission.NextLabel++;
        _code.Compare(false, input.Length, count);
        _code.Branch(failed, exact ? Condition.NotEqual : Condition.Below);
        if (comparison.Name == "EndsWith")
        {
            int suffix = temporary + 7;
            _code.Subtract(false, suffix, input.Length, count);
            if (input.Offset != Zero)
            {
                _code.Add(false, suffix, suffix, input.Offset);
            }

            input = input with { Offset = suffix };
        }

        int counter = temporary;
        int left = temporary + 1;
        int right = temporary + 2;
        int index = temporary + 3;
        int packed = temporary + 4;
        int limit = Math.Min(pattern.Table?.Count ?? int.MaxValue, input.Table?.Count ?? int.MaxValue);
        if (item >= 0)
        {
            Load(input, input.Offset, left);
            if (width < 32)
            {
                _code.Extend(false, right, item, width, signed: false);
                item = right;
            }

            _code.Compare(width == 64, left, item);
        }
        else if (pattern.WholeTable && pattern.Table!.Count <= 32)
        {
            CompareConstant(pattern.Table);
        }
        else if (limit <= 16)
        {
            CompareSlice();
        }
        else
        {
            CompareElements();
        }

        _code.Set(result, Condition.Equal);
        _code.Branch(done);
        _code.Label(failed);
        _code.Move(false, result, Zero);
        _code.Label(done);

        // Compare a fixed marker with complete little-endian loads.
        // A final partial word must never touch the next byte.
        void CompareConstant(LiteralTable table)
        {
            ReadOnlySpan<byte> bytes = table.Data.Bytes.AsSpan();
            int stride = width / 8;
            int maximum = width == 8 && input.Table == null ? 8 : stride;
            for (int start = 0; start < bytes.Length;)
            {
                (int size, int next) = TableEncoding.NextBlock(bytes.Length, start, maximum);
                int offset = input.Offset;
                if (start != 0)
                {
                    _code.Constant(false, index, (uint)(start / stride));
                    offset = Position(input, index);
                }

                if (size == stride)
                {
                    Load(input, offset, left);
                }
                else
                {
                    _code.Access(false, size * 8, false, left, input.Pointer, offset, byteIndex: true);
                }

                bool wide = size == 8;
                _code.Constant(wide, right, TableEncoding.Pack(bytes.Slice(start, size)));
                if (size == bytes.Length)
                {
                    _code.Compare(wide, left, right);
                    return;
                }

                _code.Xor(wide, left, left, right);
                _code.Or(true, counter, start == 0 ? Zero : counter, left);
                start = next;
            }

            _code.Compare(true, counter, Zero);
        }

        // A short table slice gives an upper bound on the work. Stop at
        // the actual length, before loading either operand at that index.
        void CompareSlice()
        {
            int complete = _emission.NextLabel++;
            int offset = temporary + 5;
            _code.Move(false, counter, Zero);
            for (int i = 0; i < limit; i++)
            {
                _code.Constant(false, offset, (uint)i);
                _code.Compare(false, count, offset);
                _code.Branch(complete, Condition.Equal);
                Load(input, Position(input, offset), left);
                Load(pattern, Position(pattern, offset), right);
                _code.Xor(width == 64, left, left, right);
                _code.Or(true, counter, counter, left);
            }

            _code.Label(complete);
            _code.Compare(true, counter, Zero);
        }

        // Count down from the end. On mismatch replace the remaining
        // count by -1. Zero means all elements compared equal, including
        // the case of two empty windows.
        void CompareElements()
        {
            int body = _emission.NextLabel++;
            int complete = _emission.NextLabel++;
            int one = temporary + 5;
            int mismatch = temporary + 6;
            _code.Move(false, counter, count);
            _code.Compare(false, counter, Zero);
            _code.Branch(complete, Condition.Equal);
            _code.Constant(false, one, 1);
            _code.Constant(false, mismatch, uint.MaxValue);
            _code.Label(body);
            _code.Subtract(false, counter, counter, one);
            Load(input, Position(input, counter), left);
            Load(pattern, Position(pattern, counter), right);
            _code.Compare(width == 64, left, right);
            _code.Select(false, counter, counter, mismatch, Condition.Equal);
            _code.Compare(false, counter, Zero);
            _code.Branch(body, Condition.Greater);
            _code.Label(complete);
            _code.Compare(false, counter, Zero);
        }

        int Position(NativeSpan span, int relative)
        {
            if (span.Offset == Zero)
            {
                return relative;
            }

            _code.Add(false, index, span.Offset, relative);
            return index;
        }

        void Load(NativeSpan span, int position, int destination)
        {
            if (span.Table is { } table)
            {
                SelectTableWord(table, width, position, packed);
                ExtractTableElement(table, width, signed: false, position, destination, packed);
            }
            else
            {
                _code.Access(false, width, false, destination, span.Pointer, position);
            }
        }
    }
}
