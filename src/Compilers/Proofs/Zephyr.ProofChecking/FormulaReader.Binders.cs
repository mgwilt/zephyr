using System;
using System.Collections.Generic;

namespace Zephyr.ProofChecking;

internal sealed partial class FormulaReader
{
    private sealed record Body(int Start, int End, string Parameter, Dictionary<string, Term> Environment)
    {
        public List<(Term Index, Term Value)> Instances { get; } = [];
    }

    private bool _forRefutation;
    private int _binderDepth;
    private int _capturedTerms;
    private readonly List<(int Literal, Body Body, Term Witness)> _universals = [];

    // A memory update is serialized as an array lambda. Capture its lexical
    // environment, including simultaneous let bindings. Interpret the body
    // only at concrete symbolic indices used by selects. The initial index
    // also checks the result sort when an array is never read.
    private Term Binder(bool universal)
    {
        if (universal)
        {
            Require(_forRefutation || _model != null, "A quantified domain requires a complete model and a refutation.");
            Require(_binderDepth == 0 && _universals.Count < 16,
                "Only a bounded number of non-nested universal predicates can be certified.");
        }

        Require(_binderDepth < 32, "Binder nesting limit exceeded.");
        Expect("(");
        Expect("(");
        string name = Identifier();
        Require(!_functions.ContainsKey(name), "A binder cannot shadow a function.");
        int sort = ScalarSort();
        Require(sort != 0, "Expected a bit-vector index.");
        Expect(")");
        Expect(")");
        _capturedTerms += _environment.Count;
        Require(_capturedTerms <= 200_000, "Binder environment limit exceeded.");
        var captured = new Dictionary<string, Term>(_environment, StringComparer.Ordinal);
        // In a concrete model a true predicate must hold at an arbitrary
        // index. A false one has to fail at its supplied position.
        string? witness = universal && _model != null ? PredicateWitness(sort) : null;
        Term index = witness is { Length: > 0 } ? Constant(witness, sort) :
            new Term(universal ? _vectors.Input(sort) : BitVectors.Repeat(BooleanCircuit.False, sort));
        var outer = _environment;
        _environment = new Dictionary<string, Term>(captured, StringComparer.Ordinal) { [name] = index };
        int start = _cursor;
        _binderDepth++;
        Term value = Expression();
        _binderDepth--;
        _environment = outer;
        var body = new Body(start, _cursor, name, captured);
        body.Instances.Add((index, value));
        if (!universal)
        {
            return new Term(null, Array: new ArrayValue(sort, value.Sort, null, [], Lambda: body));
        }

        Require(value.IsBoolean, "A universal predicate must be Boolean.");
        int literal = witness == null ? _circuit.Variable() : witness.Length == 0 ? BooleanCircuit.True : BooleanCircuit.False;
        _universals.Add((literal, body, index));
        return Term.Boolean(literal);
    }

    private Term Evaluate(Body body, Term argument)
    {
        foreach ((Term index, Term existing) in body.Instances)
        {
            if (index.Bits.AsSpan().SequenceEqual(argument.Bits))
            {
                return existing;
            }
        }

        Require(_binderDepth < 32 && body.Instances.Count < 512, "Binder expansion limit exceeded.");
        _capturedTerms += body.Environment.Count;
        Require(_capturedTerms <= 200_000, "Binder environment limit exceeded.");
        int cursor = _cursor;
        string? next = _next;
        var outer = _environment;
        _cursor = body.Start;
        _next = null;
        _environment = new Dictionary<string, Term>(body.Environment, StringComparer.Ordinal)
        {
            [body.Parameter] = argument
        };
        _binderDepth++;
        Term value = Expression();
        _binderDepth--;
        Require(_cursor == body.End && value.Sort == body.Instances[0].Value.Sort, "Invalid binder expansion.");
        _cursor = cursor;
        _next = next;
        _environment = outer;
        body.Instances.Add((argument, value));
        return value;
    }

    private void InstantiateUniversals()
    {
        // Sound in either polarity for refutations. Given a model of the
        // original formula, pick one counterexample for each false predicate.
        // Each true predicate holds at all those points, each false one
        // fails at its own witness. Thus the reduced query still has a model.
        // Additional free input terms improve precision. A SAT answer to this
        // weaker query cannot establish a quantified domain.
        foreach ((int literal, Body body, Term own) in _universals)
        {
            // Force a false predicate to fail at its own witness. This
            // avoids a disjunction over all possible observations.
            _circuit.Assert(-_circuit.Xor(literal, body.Instances[0].Value.Condition));
            foreach ((_, _, Term index) in _universals)
            {
                if (index.Sort == own.Sort && index != own)
                {
                    _circuit.Assert(_circuit.Or(-literal, Evaluate(body, index).Condition));
                }
            }

            foreach (Term input in _environment.Values)
            {
                if (input.Array == null && input.Sort == own.Sort)
                {
                    _circuit.Assert(_circuit.Or(-literal, Evaluate(body, input).Condition));
                }
            }
        }
    }
}
