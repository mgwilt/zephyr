using System;
using static Zephyr.ProofChecking.BooleanCircuit;

namespace Zephyr.ProofChecking;

/// <summary>SMT-LIB fixed-size bit vectors represented least-significant bit first.</summary>
internal sealed class BitVectors(BooleanCircuit circuit)
{
    internal const int MaxWidth = WordBits.MaxWidth;

    internal static int[] Repeat(int literal, int width)
    {
        var result = new int[width];
        Array.Fill(result, literal);
        return result;
    }

    internal int[] Input(int width)
    {
        var bits = new int[width];
        for (int i = 0; i < width; i++)
        {
            bits[i] = circuit.Variable();
        }

        return bits;
    }

    internal static int[] Not(int[] value) => Array.ConvertAll(value, x => -x);

    internal static int[] Pair(int[] a, int[] b, Func<int, int, int> operation)
    {
        var result = new int[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            result[i] = operation(a[i], b[i]);
        }

        return result;
    }

    internal int[] Select(int condition, int[] yes, int[] no) =>
        Pair(yes, no, (a, b) => circuit.Select(condition, a, b));

    internal int Same(int[] a, int[] b)
    {
        int equal = True;
        for (int i = 0; i < a.Length; i++)
        {
            equal = circuit.And(equal, -circuit.Xor(a[i], b[i]));
        }

        return equal;
    }

    internal int Less(int[] a, int[] b, bool signed)
    {
        // Share one orientation of each comparison. In particular, a
        // strict and a non-strict test share their exact tie predicate.
        if (a.AsSpan().SequenceCompareTo(b) > 0)
        {
            return -circuit.Or(OrderedLess(b, a, signed), Same(a, b));
        }

        return OrderedLess(a, b, signed);
    }

    private int OrderedLess(int[] a, int[] b, bool signed)
    {
        // The highest different bit decides. Complementing the top bit
        // changes signed order to unsigned order.
        int less = False;
        for (int i = 0; i < a.Length; i++)
        {
            int lower = signed && i == a.Length - 1 ? a[i] : b[i];
            less = circuit.Select(circuit.Xor(a[i], b[i]), lower, less);
        }

        return less;
    }

    internal int[] Add(int[] a, int[] b, int carry = False)
    {
        var sum = new int[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            int different = circuit.Xor(a[i], b[i]);
            sum[i] = circuit.Xor(different, carry);
            // Equal addends determine the carry. Otherwise it propagates.
            carry = circuit.Select(different, carry, a[i]);
        }

        return sum;
    }

    internal int[] Negate(int[] value) => Add(Not(value), Repeat(False, value.Length), True);
    internal int[] Subtract(int[] a, int[] b) => Add(a, Not(b), True);

    internal int[] Multiply(int[] a, int[] b)
    {
        int[] product = Repeat(False, a.Length);
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] == False)
            {
                continue;
            }

            int[] row = Repeat(False, a.Length);
            for (int j = i; j < a.Length; j++)
            {
                row[j] = circuit.And(a[j - i], b[i]);
            }

            product = Add(product, row);
        }

        return product;
    }

    internal int[] Shift(int[] value, int[] amount, bool left, bool signed)
    {
        int fill = signed ? value[^1] : False;
        int distance = 1;
        foreach (int control in amount)
        {
            if (control != False)
            {
                int[] next = new int[value.Length];
                for (int i = 0; i < value.Length; i++)
                {
                    int j = left ? i - distance : i + distance;
                    int moved = j >= 0 && j < value.Length ? value[j] : fill;
                    next[i] = circuit.Select(control, moved, value[i]);
                }

                value = next;
            }

            distance = Math.Min(value.Length, distance * 2);
        }

        return value;
    }

    internal int[] Divide(int[] a, int[] b, bool signed, bool remainder)
    {
        // Division by a constant power of two is just a slice. Include
        // one and the highest unsigned bit, and exclude the zero divisor.
        int power = Array.IndexOf(b, True);
        if (!signed && power >= 0 && !b.AsSpan(0, power).ContainsAnyExcept(False) &&
            !b.AsSpan(power + 1).ContainsAnyExcept(False))
        {
            return remainder ? [.. a[..power], .. Repeat(False, a.Length - power)]
                : [.. a[power..], .. Repeat(False, power)];
        }

        int negativeDividend = signed ? a[^1] : False;
        int negativeDivisor = signed ? b[^1] : False;
        int[] dividend = signed ? Select(negativeDividend, Negate(a), a) : a;
        int[] divisor = signed ? Select(negativeDivisor, Negate(b), b) : b;
        int[] quotient = new int[a.Length];
        int[] rest = Repeat(False, a.Length + 1);
        int[] extended = [.. divisor, False];

        // Unsigned long division. Use one extra bit before subtracting.
        // A zero divisor makes every comparison succeed, returning all
        // ones for the quotient and the original dividend as remainder.
        for (int i = a.Length - 1; i >= 0; i--)
        {
            int[] shifted = [dividend[i], .. rest[..^1]];
            quotient[i] = -Less(shifted, extended, signed: false);
            rest = Select(quotient[i], Subtract(shifted, extended), shifted);
        }

        if (!signed && !remainder)
        {
            // Expose the quotient bound directly. In natural numbers,
            // d >= 1 implies q <= d*q <= a for q = floor(a/d).
            // SMT-LIB's special case d = 0 is excluded from this bound.
            int zero = Same(divisor, Repeat(False, a.Length));
            circuit.Assert(circuit.Or(zero, -Less(dividend, quotient, signed: false)));
        }

        int[] result = remainder ? rest[..^1] : quotient;
        int negative = remainder ? negativeDividend : circuit.Xor(negativeDividend, negativeDivisor);
        return signed ? Select(negative, Negate(result), result) : result;
    }
}
