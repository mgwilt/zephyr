using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.SignatureTypeCode;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void SpanSearchCall(SpanSearch search)
    {
        // One loop-carried register. Positive means work remains, zero
        // means no match, and a negative value encodes the remaining
        // count at the first match in traversal order.
        int remaining = NextSlot;
        int one = remaining + 1;
        int position = remaining + 2;
        int element = remaining + 3;
        int match = remaining + 4;
        int packed = remaining + 5;
        int length = remaining + 6;
        if (length >= Scratch)
        {
            throw Unsupported("Too few temporary slots for a span search.");
        }

        int width = NativeTupleLayout.FieldSize(search.Input.Element) * 8;
        bool signed = search.Range && search.Input.Element is SByte or Int16 or Int32 or Int64;
        var keys = new int[search.Count];
        for (int i = keys.Length - 1; i >= 0; i--)
        {
            keys[i] = PopSlot(out _);
            if (width < 32)
            {
                _code.Extend(false, keys[i], keys[i], width, signed);
            }
        }

        NativeSpan span = PopSpan(search.Input, length);
        int result = Push(false);
        if (span.Table is { Count: 0 })
        {
            _code.Constant(false, result, search.Contains ? 0u : uint.MaxValue);
            return;
        }

        int body = _emission.NextLabel++;
        int complete = _emission.NextLabel++;
        _code.Constant(false, one, 1);
        _code.Move(false, remaining, span.Length);
        _code.Compare(false, remaining, Zero);
        _code.Branch(complete, Condition.Equal);
        _code.Label(body);
        if (search.Last)
        {
            _code.Subtract(false, position, remaining, one);
        }
        else
        {
            _code.Subtract(false, position, span.Length, remaining);
        }

        if (span.Offset != Zero)
        {
            _code.Add(false, position, position, span.Offset);
        }

        if (span.Table is { } table)
        {
            SelectTableWord(table, width, position, packed);
            ExtractTableElement(table, width, signed, position, element, packed);
        }
        else
        {
            _code.Access(false, width, signed, element, span.Pointer, position);
        }

        // Choose between -remaining (stop) and remaining - 1 (continue).
        // For an exclusion, the roles reverse. A key match continues.
        if (search.Except)
        {
            _code.Subtract(false, match, remaining, one);
            _code.Subtract(false, remaining, Zero, remaining);
        }
        else
        {
            _code.Subtract(false, match, Zero, remaining);
            _code.Subtract(false, remaining, remaining, one);
        }

        if (search.Range)
        {
            _code.Compare(width == 64, element, keys[0]);
            _code.Select(false, match, match, remaining, signed ? Condition.GreaterOrEqual : Condition.AboveOrEqual);
            _code.Compare(width == 64, element, keys[1]);
            _code.Select(false, remaining, match, remaining, signed ? Condition.LessOrEqual : Condition.BelowOrEqual);
        }
        else
        {
            foreach (int key in keys)
            {
                _code.Compare(width == 64, element, key);
                _code.Select(false, remaining, match, remaining, Condition.Equal);
            }
        }

        _code.Compare(false, remaining, Zero);
        _code.Branch(body, Condition.Greater);
        _code.Label(complete);
        if (search.Contains)
        {
            _code.Compare(false, remaining, Zero);
            _code.Set(result, Condition.Less);
        }
        else if (search.Last)
        {
            // -remaining - 1 also gives -1 when the search ran out.
            _code.Subtract(false, result, Zero, remaining);
            _code.Subtract(false, result, result, one);
        }
        else
        {
            _code.Add(false, position, span.Length, remaining);
            _code.Constant(false, match, uint.MaxValue);
            _code.Compare(false, remaining, Zero);
            _code.Select(false, result, position, match, Condition.Less);
        }
    }
}
