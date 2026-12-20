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
        if (a == False || b == False || a == -b)
        {
            return False;
        }

        if (a == True || b == True || a == b)
        {
            return a == True ? b : a;
        }

        var key = ('&', Math.Min(a, b), Math.Max(a, b), 0);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            _clauses.Add([-gate, a]);
            _clauses.Add([-gate, b]);
            _clauses.Add([gate, -a, -b]);
        }

        return gate;
    }

    internal int Or(int a, int b) => -And(-a, -b);

    internal int Xor(int a, int b)
    {
        Step();
        if (a == b || a == -b)
        {
            return a == b ? False : True;
        }

        if (Math.Abs(a) == True || Math.Abs(b) == True)
        {
            return -a * b;
        }

        bool invert = (a < 0) != (b < 0);
        a = Math.Abs(a);
        b = Math.Abs(b);
        var key = ('^', Math.Min(a, b), Math.Max(a, b), 0);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            _clauses.Add([-a, -b, -gate]);
            _clauses.Add([a, b, -gate]);
            _clauses.Add([a, -b, gate]);
            _clauses.Add([-a, b, gate]);
        }

        return invert ? -gate : gate;
    }

    internal int Select(int condition, int yes, int no)
    {
        Step();
        if (condition == True || yes == no)
        {
            return yes;
        }

        if (condition == False)
        {
            return no;
        }

        if (yes == -no)
        {
            return Xor(condition, no);
        }

        if (yes == True || yes == condition)
        {
            return Or(condition, no);
        }

        if (yes == False || yes == -condition)
        {
            return And(-condition, no);
        }

        if (no == True || no == -condition)
        {
            return Or(-condition, yes);
        }

        if (no == False || no == condition)
        {
            return And(condition, yes);
        }

        var key = condition > 0 ? ('?', condition, yes, no) : ('?', -condition, no, yes);
        if (!_gates.TryGetValue(key, out int gate))
        {
            _gates.Add(key, gate = Variable());
            _clauses.Add([-condition, -yes, gate]);
            _clauses.Add([-condition, yes, -gate]);
            _clauses.Add([condition, -no, gate]);
            _clauses.Add([condition, no, -gate]);
            // The two consensus clauses expose agreement between the
            // alternatives even when the selector has not been assigned.
            _clauses.Add([-yes, -no, gate]);
            _clauses.Add([yes, no, -gate]);
        }

        return gate;
    }
}
