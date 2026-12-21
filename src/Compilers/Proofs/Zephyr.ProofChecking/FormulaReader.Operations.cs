using System;
using System.Collections.Generic;
using static Zephyr.ProofChecking.BooleanCircuit;

namespace Zephyr.ProofChecking;

internal sealed partial class FormulaReader
{
    private Term Apply(string op, List<Term> args)
    {
        if (op == "select" && args is [{ Array: { } array }, var index])
        {
            return ReadElement(array, index);
        }

        if (op == "store" && args is [{ Array: { } prior }, var at, var data])
        {
            Require(at.Sort == prior.Index && data.Sort == prior.Element, "Invalid array store.");
            return new Term(null, Array: prior with { Stores = new Store(at, data, prior.Stores) });
        }

        if (_functions.Count > 0 && _functions.TryGetValue(Name(op), out var function))
        {
            return ApplyFunction(function, args);
        }

        if (op == "ite" && args is [var test, var yes, var no])
        {
            if (yes.Array is { } left && no.Array is { } right)
            {
                Require(left.Index == right.Index && left.Element == right.Element,
                    "A conditional array needs matching index and element sorts.");
                return new Term(null, Array: new ArrayValue(left.Index, left.Element, null, [],
                    Choice: new ArrayChoice(test.Condition, left, right)));
            }

            SameSort(yes, no);
            int[] bits = _vectors.Select(test.Condition, yes.Bits, no.Bits);
            if (!yes.IsBoolean)
            {
                _ranges.Add(bits, Bounds(yes.Bits).Union(Bounds(no.Bits)));
            }

            return new Term(bits, yes.IsBoolean);
        }

        if (op is "=" or "distinct" && args.Count >= 2)
        {
            int value = True;
            for (int i = 1; i < args.Count; i++)
            {
                SameSort(args[0], args[i]);
                if (op == "=")
                {
                    value = _circuit.And(value, Equal(args[0].Bits, args[i].Bits));
                }
                else
                {
                    for (int j = 0; j < i; j++)
                    {
                        value = _circuit.And(value, -Equal(args[j].Bits, args[i].Bits));
                    }
                }
            }

            return Term.Boolean(value);
        }

        if (op is "and" or "or" or "xor" or "=>" && args.Count >= 2)
        {
            // Implication is right associative. The others associate both ways.
            int value = args[^1].Condition;
            for (int i = args.Count - 2; i >= 0; i--)
            {
                int next = args[i].Condition;
                value = op switch
                {
                    "and" => _circuit.And(next, value),
                    "or" => _circuit.Or(next, value),
                    "xor" => _circuit.Xor(next, value),
                    _ => _circuit.Or(-next, value)
                };
            }

            return Term.Boolean(value);
        }

        if (args is [var operand])
        {
            return op switch
            {
                // Z3 prints unary conjunctions and disjunctions.
                "and" or "or" => Term.Boolean(operand.Condition),
                "not" => Term.Boolean(-operand.Condition),
                "bvnot" => new Term(BitVectors.Not(operand.Vector)),
                "bvneg" => new Term(_vectors.Negate(operand.Vector)),
                _ => throw Unsupported(op)
            };
        }

        if (args.Count < 2 || args.Count != 2 && op is not ("bvadd" or "bvmul" or "bvand" or "bvor" or "bvxor" or "concat"))
        {
            throw Unsupported(op);
        }

        Term result = args[0];
        for (int i = 1; i < args.Count; i++)
        {
            result = Binary(op, result.Vector, args[i].Vector);
        }

        return result;
    }

    private static void SameSort(Term first, Term second) =>
        Require(first.IsBoolean == second.IsBoolean && first.Bits.Length == second.Bits.Length, "Expression sorts differ.");

    private Term Binary(string op, int[] x, int[] y)
    {
        if (op == "concat")
        {
            Require(x.Length + y.Length <= BitVectors.MaxWidth, "Concatenation exceeds the supported width.");
            var joined = new int[x.Length + y.Length];
            WordBits.Concat(x, y, joined);
            return new Term(joined, Low: y);
        }

        Require(x.Length == y.Length, "Bit-vector widths differ.");
        if (op is "bvslt" or "bvsgt" or "bvsle" or "bvsge")
        {
            (x, y) = Balance(x, y, equality: false);
        }

        return op switch
        {
            "bvand" => new Term(BitVectors.Pair(x, y, _circuit.And)),
            "bvor" => new Term(BitVectors.Pair(x, y, _circuit.Or)),
            "bvxor" => new Term(BitVectors.Pair(x, y, _circuit.Xor)),
            "bvslt" or "bvult" => Term.Boolean(_vectors.Less(x, y, op == "bvslt")),
            "bvsgt" or "bvugt" => Term.Boolean(_vectors.Less(y, x, op == "bvsgt")),
            "bvsge" or "bvuge" => Term.Boolean(-_vectors.Less(x, y, op == "bvsge")),
            "bvsle" or "bvule" => Term.Boolean(-_vectors.Less(y, x, op == "bvsle")),
            "bvadd" or "bvsub" => new Term(Sum(x, y, subtract: op == "bvsub")),
            "bvmul" => new Term(_vectors.Multiply(x, y)),
            "bvshl" or "bvlshr" or "bvashr" => new Term(_vectors.Shift(x, y, op == "bvshl", op == "bvashr")),
            "bvudiv" or "bvurem" or "bvsdiv" or "bvsrem" =>
                new Term(_vectors.Divide(x, y, op is "bvsdiv" or "bvsrem", op is "bvsrem" or "bvurem")),
            _ => throw Unsupported(op)
        };
    }

    private static CertificateException Unsupported(string op) =>
        new($"Unsupported SMT-LIB operation or arity '{op}'.");
}
