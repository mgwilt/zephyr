using System;
using System.Collections.Generic;
using System.Numerics;

namespace Zephyr.ProofChecking;

internal sealed partial class FormulaReader
{
    private readonly record struct Summand(int[] Bits, bool Negative);
    private readonly Dictionary<int[], List<Summand>> _sums = [];
    private readonly Dictionary<int[], Interval> _ranges = [];

    // Translation by any bit vector is a bijection, even on wraparound.
    // In particular, aliases at base + i and base + j depend only on i
    // and j. This rule applies to equality, never to an ordered comparison.
    private int Equal(int[] left, int[] right)
    {
        // Widened operations often have exactly the same circuit as
        // their narrower counterpart with explicit extension bits.
        if (left.AsSpan().SequenceEqual(right))
        {
            return BooleanCircuit.True;
        }

        if (!_sums.TryGetValue(left, out var x) || !_sums.TryGetValue(right, out var y))
        {
            (left, right) = Balance(left, right, equality: true);
            return _vectors.Same(left, right);
        }

        var a = new List<Summand>(x);
        var b = new List<Summand>(y);
        for (int i = a.Count - 1; i >= 0; i--)
        {
            Summand term = a[i];
            int match = b.FindIndex(other =>
                other.Negative == term.Negative && other.Bits.AsSpan().SequenceEqual(term.Bits));
            if (match >= 0)
            {
                a.RemoveAt(i);
                b.RemoveAt(match);
            }
        }

        return a.Count == x.Count ? _vectors.Same(left, right)
            : _vectors.Same(Combine(a, left.Length), Combine(b, right.Length));
    }

    private int[] Combine(List<Summand> terms, int width)
    {
        if (terms.Count == 0)
        {
            return BitVectors.Repeat(BooleanCircuit.False, width);
        }

        int[] result = terms[0].Negative ? _vectors.Negate(terms[0].Bits) : terms[0].Bits;
        for (int i = 1; i < terms.Count; i++)
        {
            result = terms[i].Negative ? _vectors.Subtract(result, terms[i].Bits) : _vectors.Add(result, terms[i].Bits);
        }

        return result;
    }

    // Additive inverses cancel modulo 2^width. Follow only chains of
    // same-width additions and subtractions. In particular, a sign
    // extension or a truncation starts a new atom. Never distribute
    // widening through a potentially overflowing expression.
    private int[] Sum(int[] left, int[] right, bool subtract)
    {
        const int MaxTerms = 24;
        List<Summand> a = _sums.TryGetValue(left, out var x) ? x : [new(left, false)];
        List<Summand> b = _sums.TryGetValue(right, out var y) ? y : [new(right, false)];
        int[] Raw() => subtract ? _vectors.Subtract(left, right) : _vectors.Add(left, right);
        if (a.Count + b.Count > MaxTerms)
        {
            return Raw();
        }

        var terms = new List<Summand>(a);
        bool canceled = false;
        foreach (Summand operand in b)
        {
            bool negative = operand.Negative != subtract;
            int inverse = terms.FindIndex(t =>
                t.Negative != negative && t.Bits.AsSpan().SequenceEqual(operand.Bits));
            if (inverse >= 0)
            {
                terms.RemoveAt(inverse);
                canceled = true;
            }
            else
            {
                terms.Add(new Summand(operand.Bits, negative));
            }
        }

        int[] result = canceled ? Combine(terms, left.Length) : Raw();
        if (canceled && terms.Count <= 1)
        {
            return result;
        }

        _sums.Add(result, terms);
        Interval range = Bounds(terms);
        if (range.Fits(result.Length))
        {
            _ranges.Add(result, range);
        }

        return result;
    }

    private readonly record struct Interval(BigInteger Min, BigInteger Max)
    {
        public Interval Union(Interval other) => new(BigInteger.Min(Min, other.Min), BigInteger.Max(Max, other.Max));

        public bool Fits(int width)
        {
            BigInteger limit = BigInteger.One << (width - 1);
            return Min >= -limit && Max < limit;
        }
    }

    private Interval Bounds(int[] bits)
    {
        if (_ranges.TryGetValue(bits, out Interval known))
        {
            return known;
        }

        // Repeated sign bits are an explicit sign extension.
        int top = bits.Length - 1;
        while (top > 0 && bits[top - 1] == bits[^1])
        {
            top--;
        }

        BigInteger half = BigInteger.One << top;
        return new Interval(bits[^1] == BooleanCircuit.False ? 0 : -half,
            bits[^1] == BooleanCircuit.True ? -1 : half - 1);
    }

    private Interval Bounds(List<Summand> terms)
    {
        BigInteger min = 0, max = 0;
        foreach (Summand term in terms)
        {
            Interval range = Bounds(term.Bits);
            min += term.Negative ? -range.Max : range.Min;
            max += term.Negative ? -range.Min : range.Max;
        }

        return new Interval(min, max);
    }

    // Reuse the same circuit for x + p + q <= w and x <= w - p - q.
    // Equality is modular. Ordering requires BOTH mathematical expressions
    // to fit the signed interval before moving any term across the relation.
    private (int[], int[]) Balance(int[] left, int[] right, bool equality)
    {
        bool swap = !_sums.ContainsKey(left);
        int[] total = swap ? right : left;
        int[] other = swap ? left : right;
        if (!_sums.TryGetValue(total, out var terms) || _sums.ContainsKey(other) ||
            terms.Count < 2 || terms.Exists(term => term.Negative))
        {
            return (left, right);
        }

        var opposite = new List<Summand> { new(other, false) };
        for (int i = 1; i < terms.Count; i++)
        {
            opposite.Add(new Summand(terms[i].Bits, true));
        }

        if (!equality && !(Bounds(terms).Fits(total.Length) && Bounds(opposite).Fits(total.Length)))
        {
            return (left, right);
        }

        for (int i = 1; i < opposite.Count; i++)
        {
            other = _vectors.Subtract(other, opposite[i].Bits);
        }

        return swap ? (other, terms[0].Bits) : (terms[0].Bits, other);
    }
}
