using System;
using System.Collections.Generic;
using System.Threading;

namespace Zephyr.ProofChecking;

// One total interpretation per declaration in source order. A predicate
// either holds everywhere (empty string) or fails at the supplied index.
internal sealed record DomainModel(string[] Symbols, string[] Predicates);

internal sealed partial class FormulaReader
{
    private DomainModel? _model;
    private int _declaration;
    private int _modelBits;

    // Check the complete SMT formula under the proposed interpretation.
    // The resulting circuit searches for any reason the witness fails.
    // Its refutation is mandatory, even if the searcher's original sample
    // happened to satisfy every finite constraint.
    internal static FormulaReader Challenge(string source, DomainModel model, CancellationToken token,
        bool reuseLowWords = true)
    {
        Require(model is { Symbols: not null, Predicates.Length: > 0 and <= 16 }, "Invalid quantified domain model.");
        var reader = new FormulaReader(source, token, reuseLowWords) { _model = model };
        reader.ReadFormula();
        return reader;
    }

    private void AssertCounterexample(int assertion)
    {
        Require(_declaration == _model!.Symbols.Length && _universals.Count == _model.Predicates.Length,
            "The model must cover exactly the declared symbols and predicates.");
        int valid = assertion;
        foreach ((int literal, Body body, _) in _universals)
        {
            int value = body.Instances[0].Value.Condition;
            valid = _circuit.And(valid, literal == BooleanCircuit.True ? value : -value);
        }

        _circuit.Assert(-valid);
    }

    private string PredicateWitness(int sort)
    {
        if (_universals.Count >= _model!.Predicates.Length ||
            _model.Predicates[_universals.Count] is not { } bits || bits.Length != 0 && bits.Length != sort)
        {
            throw new CertificateException("Expected a truth claim or an index of the declared width.");
        }

        return bits;
    }

    // An array is a function with one extra argument, its index. Scalars
    // have no arguments, hence no overrides. Every symbol begins with its
    // default result, followed by zero or more (arguments, result) rows.
    private void Interpret(Function function)
    {
        if (_declaration >= _model!.Symbols.Length || _model.Symbols[_declaration++] is not { } bits)
        {
            throw new CertificateException("Missing interpretation for a declared symbol.");
        }

        int[] sorts = function.Index is int index ? [.. function.Parameters, index] : function.Parameters;
        int width = Math.Max(1, function.Result);
        int keyWidth = 0;
        foreach (int sort in sorts)
        {
            keyWidth += Math.Max(1, sort);
        }

        int stride = keyWidth + width;
        int remaining = bits.Length - width;
        Require(remaining >= 0 && remaining % stride == 0 && (keyWidth != 0 || remaining == 0),
            "Invalid interpretation width.");
        Require(bits.Length <= 1_048_576 - _modelBits && remaining / stride <= 1024,
            "Domain model limit exceeded.");
        _modelBits += bits.Length;

        function.Default = Constant(bits.AsSpan(0, width), function.Result);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int offset = width; offset < bits.Length; offset += stride)
        {
            Require(seen.Add(bits.Substring(offset, keyWidth)), "Duplicate argument in a domain model.");
            int cursor = offset;
            var inputs = new Term[sorts.Length];
            for (int i = 0; i < sorts.Length; i++)
            {
                int length = Math.Max(1, sorts[i]);
                inputs[i] = Constant(bits.AsSpan(cursor, length), sorts[i]);
                cursor += length;
            }

            function.Uses.Add((inputs, Constant(bits.AsSpan(cursor, width), function.Result)));
        }
    }

    private static Term Constant(ReadOnlySpan<char> bits, int sort)
    {
        var literals = new int[Math.Max(1, sort)];
        Require(bits.Length == literals.Length && ModelRules.Decode(bits, literals), "Expected a binary model value.");
        return new Term(literals, sort == 0);
    }
}
