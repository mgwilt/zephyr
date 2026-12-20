using System;
using System.Collections.Generic;
using System.Threading;

namespace Zephyr.ProofChecking;

/// <summary>
/// A Boolean circuit in conjunctive normal form. Variable 1 is fixed true.
/// A negative literal denotes negation. Each gate is an equivalence, so a
/// satisfying assignment projects to actual inputs and conversely.
/// </summary>
internal sealed class BooleanCircuit(CancellationToken cancellation)
{
    internal const int True = 1;
    internal const int False = -1;
    private const int VariableLimit = 160_000;
    private const int OperationLimit = 4_000_000;
    private readonly Dictionary<(char Kind, int A, int B, int C), int> _gates = [];
    private readonly List<int[]> _clauses = [[True]];
    private int _work;

    internal int VariableCount { get; private set; } = 1;
    internal IReadOnlyList<int[]> Clauses => _clauses;
    internal IReadOnlyDictionary<(char Kind, int A, int B, int C), int> Gates => _gates;

    internal int Variable()
    {
        if (VariableCount >= VariableLimit)
        {
            throw new CertificateException("The circuit exceeds the certificate variable budget.");
        }

        return ++VariableCount;
    }

    internal void Assert(int literal) => _clauses.Add([literal]);

    private void Step()
    {
        if ((++_work & 1023) == 0)
        {
            cancellation.ThrowIfCancellationRequested();
        }

        if (_work > OperationLimit)
        {
            throw new CertificateException("The circuit exceeds the certificate operation budget.");
        }
    }

    internal int And(int a, int b)
    {
        Step();
        int reduced = GateReduction.And(a, b);
        if (reduced != 0)
        {
            return reduced;
        }

        (int first, int second) = GateReduction.Order(a, b);
        var key = ('&', first, second, 0);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            Span<int> literals = stackalloc int[GateEncoding.AndSize];
            GateEncoding.And(new GateInputs(a, b, 0, gate), literals);
            _clauses.Add(literals[..2].ToArray());
            _clauses.Add(literals[2..4].ToArray());
            _clauses.Add(literals[4..].ToArray());
        }

        return gate;
    }

    internal int Or(int a, int b) => -And(-a, -b);

    internal int Xor(int a, int b)
    {
        Step();
        int reduced = GateReduction.Xor(a, b);
        if (reduced != 0)
        {
            return reduced;
        }

        bool invert;
        (a, b, invert) = GateReduction.NormalizeXor(a, b);
        (int first, int second) = GateReduction.Order(a, b);
        var key = ('^', first, second, 0);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            Span<int> literals = stackalloc int[GateEncoding.XorSize];
            GateEncoding.Xor(new GateInputs(a, b, 0, gate), literals);
            AddTriples(literals);
        }

        return invert ? -gate : gate;
    }

    internal int Select(int condition, int yes, int no)
    {
        Step();
        GatePlan plan = GateReduction.Select(condition, yes, no);
        switch (plan.Kind)
        {
            case GateAction.Literal:
                return plan.A;
            case GateAction.Xor:
                return Xor(plan.A, plan.B);
            case GateAction.Or:
                return Or(plan.A, plan.B);
            case GateAction.And:
                return And(plan.A, plan.B);
            case GateAction.Keep:
                break;
            default:
                throw new CertificateException("Invalid gate reduction.");
        }

        var normalized = GateReduction.NormalizeSelect(condition, yes, no);
        var key = ('?', normalized.Condition, normalized.Yes, normalized.No);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            Span<int> literals = stackalloc int[GateEncoding.SelectSize];
            GateEncoding.Select(new GateInputs(condition, yes, no, gate), literals);
            AddTriples(literals);
        }

        return gate;
    }

    // Preserve the clause and literal order used by v1 certificates.
    private void AddTriples(ReadOnlySpan<int> literals)
    {
        for (int start = 0; start < literals.Length; start += 3)
        {
            _clauses.Add(literals.Slice(start, 3).ToArray());
        }
    }
}
