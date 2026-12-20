using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class Prover
{
    public const string OtherRun = "$other.";

    public void UntrackOtherRun()
    {
        foreach (string name in _inputs.Keys.Where(name => name.StartsWith(OtherRun, StringComparison.Ordinal)).ToArray())
        {
            Untrack(name);
        }
    }

    // A singleton can disprove a pointwise transform. Two spans of length two
    // offset by one element can expose a write that clobbers the next read.
    // Only SAT with every original premise can reject a program here.
    private bool TryShortBuffer(BoolExpr query, IndexedGoal? goal, out Dictionary<string, string>? witness)
    {
        BufferView[] buffers = _inputs.Values.Select(v => v.Buffer).OfType<BufferView>().ToArray();
        witness = null;
        if (buffers.Length == 0)
        {
            return false;
        }

        // A failed preservation goal usually observes the element at the
        // cursor. At loop exit that same cursor is one past the element.
        // A first/last mix-up requires two hits. The failed quantified
        // condition may refer to either end of that two-element view.
        return TryShape(1, 0, 0, out witness) ||
            _loopIndices.Count > 0 && TryShape(1, 0, 1, out witness) ||
            _nextSearch > 0 && goal != null && TryShape(2, 0, 1, out witness) ||
            (_loopIndices.Count > 0 || _nextSearch > 0) && TryShape(2, 1, 1, out witness);

        bool TryShape(int length, int position, int cursor, out Dictionary<string, string>? example)
        {
            var terms = new List<Expr>();
            var values = new List<Expr>();
            var facts = new List<BoolExpr>();
            void Pin(BitVecExpr term, int value)
            {
                BitVecNum numeral = Context.MkBV(value, term.SortSize);
                terms.Add(term);
                values.Add(numeral);
                facts.Add(Context.MkEq(term, numeral));
            }

            // Predicates under equality or disjunction have no single
            // distinguished index. Keep those quantifiers intact and pin
            // only the buffer shapes and cursor in the original query.
            if (goal != null)
            {
                Pin(goal.Index, position);
                if (goal.Second != null)
                {
                    Pin(goal.Second, 0);
                }
            }

            if (_loopIndices.Count > 0)
            {
                Pin(_loopIndices[^1], cursor);
            }

            for (int i = 0; i < buffers.Length; i++)
            {
                Pin(buffers[i].Length, length);
                Pin(buffers[i].Address, i + 1);
            }

            // Substitute before bit-blasting and quantifier instantiation.
            // The equalities remain asserted, so the model also satisfies
            // the original query and retains every named input.
            facts.Add((BoolExpr)query.Substitute(terms.ToArray(), values.ToArray()).Simplify());
            return TryWitness(facts, goal, out example);
        }
    }

    private bool TryWitness(List<BoolExpr> facts, IndexedGoal? goal, out Dictionary<string, string>? witness)
    {
        witness = null;
        _cancellation.ThrowIfCancellationRequested();
        using Solver probe = Context.MkSolver();
        using Params parameters = Context.MkParams();
        parameters.Add("timeout", (uint)Math.Min(_options.TimeoutMilliseconds, 500));
        probe.Parameters = parameters;
        probe.Assert(facts.ToArray());
        if (probe.Check() != Status.SATISFIABLE)
        {
            return false;
        }

        using Model model = FindSmallWitness(probe, pinnedViews: true);
        witness = DescribeModel(model, goal);
        return true;
    }

    private Dictionary<string, string> DescribeModel(Solver solver, IndexedGoal? goal)
    {
        using Model model = FindSmallWitness(solver);
        return DescribeModel(model, goal);
    }

    // Retain source member names in reports even when validating positional
    // ItemN fields emitted by the compiler.
    private IEnumerable<(string Name, Value Value)> WitnessInputs()
    {
        foreach ((string name, Value value) in _inputs)
        {
            if (value.Bounds is { } bounds)
            {
                string start = bounds.End == null ? name : name + ".Start";
                yield return (start + ".Value", Value.Number(bounds.Start.Distance, Word.Int32));
                yield return (start + ".IsFromEnd", Value.Boolean(bounds.Start.FromEnd));
                if (bounds.End is { } end)
                {
                    yield return (name + ".End.Value", Value.Number(end.Distance, Word.Int32));
                    yield return (name + ".End.IsFromEnd", Value.Boolean(end.FromEnd));
                }

                continue;
            }

            if (value.Tuple is not { } tuple)
            {
                yield return (name, value);
                continue;
            }

            for (int i = 0; i < tuple.Items.Length; i++)
            {
                string field = ProductShape.Get(tuple.Type)?.Fields[i].Name ?? $"Item{i + 1}";
                yield return ($"{name}.{field}", tuple.Items[i]);
            }
        }
    }

    private Dictionary<string, string> DescribeModel(Model model, IndexedGoal? goal)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        // Relative addresses describe aliasing only within one execution.
        // The two heaps in a result dependency can use unrelated origins.
        static (Word, bool) Region(string name, BufferView view) =>
            (view.Element, name.StartsWith(OtherRun, StringComparison.Ordinal));
        var origins = _inputs.Where(pair => pair.Value.Buffer is { } view && model.Evaluate(view.Present, true).IsTrue)
            .GroupBy(pair => Region(pair.Key, pair.Value.Buffer!))
            .ToDictionary(group => group.Key,
                group => group.Min(pair => ((BitVecNum)model.Evaluate(pair.Value.Buffer!.Address, true)).UInt64));
        foreach ((string name, Value value) in WitnessInputs())
        {
            if (value.Buffer is { } view)
            {
                if (model.Evaluate(view.Present, true).IsFalse)
                {
                    result[name] = "null";
                    continue;
                }

                result[name + ".Length"] = Format(model.Evaluate(view.Length, true), Word.Int32);
                ulong start = ((BitVecNum)model.Evaluate(view.Address, true)).UInt64 - origins[Region(name, view)];
                result[name + ".Start"] = start.ToString(CultureInfo.InvariantCulture);
                if (view.Snapshot != null && model.Evaluate(view.Length, true) is BitVecNum length)
                {
                    for (uint i = 0; i < Math.Min(8u, length.UInt); i++)
                    {
                        BitVecExpr address = Context.MkBVAdd(view.Address, Context.MkBV(i, 64));
                        result[$"{name}[{i}]"] = Format(model.Evaluate(Context.MkSelect(view.Snapshot, address), true), view.Element);
                    }
                }
            }
            else if (value.Scalar is { } scalar)
            {
                result[name] = Format(model.Evaluate(scalar, true), value.Type);
            }
        }

        if (goal != null)
        {
            DescribeElement(goal, model, result);
        }

        foreach (MemoryComparison comparison in _memoryComparisons)
        {
            if (!model.Evaluate(comparison.Path, true).IsTrue ||
                !model.Evaluate(Context.MkEq(comparison.Expected, comparison.Actual), true).IsFalse ||
                model.Evaluate(comparison.Address, true) is not BitVecNum address)
            {
                continue;
            }

            foreach ((string name, Value value) in _inputs)
            {
                if (value.Buffer is not { } buffer || buffer.Element != comparison.Word ||
                    model.Evaluate(buffer.Address, true) is not BitVecNum start ||
                    model.Evaluate(buffer.Length, true) is not BitVecNum length ||
                    address.UInt64 < start.UInt64 || address.UInt64 - start.UInt64 >= length.UInt64)
                {
                    continue;
                }

                result["$buffer"] = name;
                result["$index"] = (address.UInt64 - start.UInt64).ToString(CultureInfo.InvariantCulture);
                result["$sourceElement"] = Format(model.Evaluate(comparison.Expected, true), comparison.Word);
                result[$"${Layer}Element"] =
                    Format(model.Evaluate(comparison.Actual, true), comparison.Word);
                return result;
            }
        }

        return result;
    }

    private void DescribeElement(IndexedGoal goal, Model model, Dictionary<string, string> result)
    {
        foreach (Quantifier term in goal.Terms.Cast<Quantifier>())
        {
            bool pair = IsPair(term);
            BitVecExpr position = pair ? Context.MkConcat(goal.Index, goal.Second!) : goal.Index;
            Expr proposition = term.Body.SubstituteVars([position]).Simplify();
            // A nested predicate can remain quantified in the model.
            // A single negated goal already identifies the failing term.
            if (!model.Evaluate(proposition, true).IsFalse &&
                (goal.Terms.Length != 1 || Conjuncts(goal.Conclusion).Skip(1).Any()))
            {
                continue;
            }

            result[pair ? "$leftIndex" : "$index"] = Format(model.Evaluate(goal.Index, true), Word.Int32);
            if (pair)
            {
                result["$rightIndex"] = Format(model.Evaluate(goal.Second!, true), Word.Int32);
            }

            if (_quantifiedViews.TryGetValue(term, out BufferView[]? views))
            {
                for (int i = 0; i < views.Length; i++)
                {
                    BufferView view = views[i];
                    BitVecExpr index = pair && i == 1 ? goal.Second! : goal.Index;
                    BitVecExpr address = Context.MkBVAdd(view.Address, Context.MkZeroExt(32, index));
                    Expr element = Context.MkSelect(view.Snapshot!, address).Simplify();
                    string label = views.Length == 1 ? "$value" : i == 0 ? "$left" : "$right";
                    result[label] = Format(model.Evaluate(element, true), view.Element);
                }
            }

            break;
        }
    }

    // The first SAT result already rejected the program. Spend a small, separate
    // budget trying to make the model easy to turn into a regression test. Keep
    // the last real model if any optional probe times out.
    private Model FindSmallWitness(Solver solver, bool pinnedViews = false)
    {
        long started = Stopwatch.GetTimestamp();
        using Solver reducer = Context.MkSolver();
        using Params parameters = Context.MkParams();
        parameters.Add("timeout", (uint)Math.Min(_options.TimeoutMilliseconds, 20));
        reducer.Parameters = parameters;
        reducer.Assert(solver.Assertions);
        Model best = solver.Model;
        foreach ((string name, Value value) in WitnessInputs())
        {
            if (name.StartsWith('$') && !name.StartsWith(OtherRun, StringComparison.Ordinal))
            {
                continue;
            }

            // The short-buffer probe has already pinned both length and
            // base. Shrink the actual elements in its one- or two-item
            // counterexample, preserving the original alias relationships.
            if (pinnedViews && value.Buffer is { Snapshot: { } memory } view)
            {
                uint length = ((BitVecNum)best.Evaluate(view.Length, true)).UInt;
                for (uint i = 0; i < Math.Min(2u, length); i++)
                {
                    BitVecExpr address = Context.MkBVAdd(view.Address, Context.MkBV(i, 64));
                    TryValues((BitVecExpr)Context.MkSelect(memory, address), [0, 1]);
                }

                continue;
            }

            BitVecExpr? term = value.Buffer?.Length ?? value.Scalar as BitVecExpr;
            if (term == null)
            {
                continue;
            }

            bool signed = value.Buffer != null || value.Word.Signed;
            ulong sign = 1UL << (int)(term.SortSize - 1);
            ulong mask = sign + (sign - 1);
            ulong[] choices = value.Buffer != null ? [0, 1, 2, 3, 4, 8, 16] :
                signed ? [0, 1, mask, sign - 1, sign] : [0, 1, mask];
            TryValues(term, choices);
        }

        return best;

        void TryValues(BitVecExpr term, ReadOnlySpan<ulong> choices)
        {
            foreach (ulong bits in choices)
            {
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 100 || _cancellation.IsCancellationRequested)
                {
                    return;
                }

                BoolExpr pin = Context.MkEq(term, Context.MkBV(bits, term.SortSize));
                if (reducer.Check(pin) == Status.SATISFIABLE)
                {
                    best.Dispose();
                    best = reducer.Model;
                    reducer.Assert(pin);
                    break;
                }
            }
        }
    }

    private static string Format(Expr expression, Word? type)
    {
        if (expression is not BitVecNum number || type is not { } word)
        {
            return expression.ToString();
        }

        BigInteger value = number.BigInteger;
        BigInteger modulus = BigInteger.One << (int)word.Width;
        if (word.Signed && value >= modulus / 2)
        {
            value -= modulus;
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }
}
