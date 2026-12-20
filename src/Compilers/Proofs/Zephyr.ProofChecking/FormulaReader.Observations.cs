using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Zephyr.ProofChecking;

internal sealed partial class FormulaReader
{
    private List<Function>? _symbols;
    private List<int[]>? _positions;

    // The candidate circuit is a relaxation. A satisfying assignment
    // suggests concrete inputs but cannot certify a quantified domain.
    internal static FormulaReader Observe(string source, CancellationToken token)
    {
        var reader = new FormulaReader(source, token) { _forRefutation = true, _symbols = [], _positions = [] };
        reader.ReadFormula();
        return reader;
    }

    internal BooleanCircuit Circuit => _circuit;
    internal int PredicateCount => _universals.Count;
    internal IReadOnlyList<int[]> Positions => _positions!;

    internal readonly record struct Application(int[] Key, int[] Result);
    internal readonly record struct Observations(int Width, IEnumerable<Application> Rows);

    internal IEnumerable<Observations> Symbols()
    {
        foreach (Function symbol in _symbols!)
        {
            yield return new Observations(Math.Max(1, symbol.Result), symbol.Uses.Select(use =>
                new Application(use.Inputs.SelectMany(input => input.Bits).ToArray(), use.Value.Bits)));
        }
    }

    internal (int Claim, int[] Index, int Actual) Predicate(int ordinal)
    {
        (int literal, Body body, Term witness) = _universals[ordinal];
        return (literal, witness.Bits, body.Instances[0].Value.Condition);
    }

    internal void ObserveIndex(Instance instance)
    {
        if (instance is not { Predicate: >= 0 } || instance.Predicate >= _universals.Count)
        {
            throw new CertificateException("Invalid universal predicate index.");
        }

        // A hint can only request another instantiation of an existing
        // predicate. Its meaning and scope come from the original formula.
        (int literal, Body body, Term witness) = _universals[instance.Predicate];
        Term argument = instance switch
        {
            { Index: { } bits, Term: null, Low: null } => Constant(bits, witness.Sort),
            { Index: null, Term: int index, Low: null } => new Term(Position(index, witness.Sort)),
            { Index: null, Term: int high, Low: int low } when witness.Sort == 64 =>
                new Term([.. Position(low, 32), .. Position(high, 32)]),
            _ => throw new CertificateException("Invalid predicate instance.")
        };
        Term term = Evaluate(body, argument);
        _circuit.Assert(_circuit.Or(-literal, term.Condition));

        int[] Position(int index, int width) =>
            index >= 0 && index < Positions.Count && Positions[index].Length == width
                ? Positions[index] : throw new CertificateException("Invalid predicate term or width.");
    }
}
