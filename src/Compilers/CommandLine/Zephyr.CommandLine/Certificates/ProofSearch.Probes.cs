using System;
using System.Collections.Generic;
using Zephyr.ProofChecking;

namespace Zephyr.CommandLine;

internal sealed partial class ProofSearch
{
    private readonly record struct Probe(int First, int Second, int Split);

    // A loop exit often establishes index == length, followed by two
    // copies of a predicate at these different bounds. Try disagreeing
    // assignments to corresponding gates before guessing individual bits
    // of the buffer and addresses. No proposal adds a clause or a premise.
    private Queue<Probe> Propose(BooleanCircuit circuit)
    {
        var proposals = new Queue<Probe>();
        if (circuit.VariableCount > 32_000)
        {
            return proposals;
        }

        var parent = new int[_values.Length];
        for (int i = 1; i < parent.Length; i++)
        {
            parent[i] = _values[i] == 0 ? i : _values[i];
        }

        foreach (var (gate, output) in circuit.Gates)
        {
            if (gate.Kind == '^' && Value(output) != 0)
            {
                Join(gate.A, Value(output) > 0 ? -gate.B : gate.B);
            }
        }

        var prior = new Dictionary<(char, int, int, int), int>();
        foreach (var (gate, output) in circuit.Gates)
        {
            int a = Find(gate.A);
            int b = Find(gate.B);
            int c = gate.C == 0 ? 0 : Find(gate.C);
            int candidate = output;
            if (gate.Kind == '^')
            {
                bool invert;
                (a, b, invert) = GateReduction.NormalizeXor(a, b);
                if (invert)
                {
                    candidate = -candidate;
                }
            }

            if (gate.Kind == '?')
            {
                (a, b, c) = GateReduction.NormalizeSelect(a, b, c);
            }
            else
            {
                (a, b) = GateReduction.Order(a, b);
            }

            var key = (gate.Kind, a, b, c);
            if (!prior.TryGetValue(key, out int other))
            {
                prior.Add(key, candidate);
            }
            else if (Find(other) != Find(candidate))
            {
                int split = gate.Kind == '&' ? 0 : a;
                proposals.Enqueue(new Probe(candidate, -other, split));
                proposals.Enqueue(new Probe(-candidate, other, split));
                Join(candidate, other);
                if (proposals.Count >= 4096)
                {
                    break;
                }
            }
        }

        return proposals;

        int Find(int literal)
        {
            int start = Math.Abs(literal);
            int value = start;
            while (Math.Abs(parent[Math.Abs(value)]) < Math.Abs(value))
            {
                value = Math.Sign(value) * parent[Math.Abs(value)];
            }

            parent[start] = value;
            return Math.Sign(literal) * value;
        }

        void Join(int first, int second)
        {
            int a = Find(first);
            int b = Find(second);
            if (Math.Abs(a) > Math.Abs(b))
            {
                parent[Math.Abs(a)] = Math.Sign(a) * b;
            }
            else if (Math.Abs(b) > Math.Abs(a))
            {
                parent[Math.Abs(b)] = Math.Sign(b) * a;
            }
        }
    }

    private int NextProbe(Queue<Probe> probes)
    {
        while (probes.TryPeek(out Probe pair))
        {
            if (Value(pair.First) >= 0 && Value(pair.Second) >= 0)
            {
                if (Value(pair.First) == 0)
                {
                    return pair.First;
                }

                if (Value(pair.Second) == 0)
                {
                    return pair.Second;
                }

                if (pair.Split != 0 && Value(pair.Split) == 0)
                {
                    return pair.Split;
                }
            }

            probes.Dequeue();
            if (_decisions.Count > 0)
            {
                Backtrack(0);
            }
        }

        return 0;
    }
}
