using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.CommandLine;

/// <summary>
/// Bounded conflict-driven search. This code is outside the checker.
/// Each learned clause has to survive a separate propagation check.
/// </summary>
internal sealed partial class ProofSearch
{
    private readonly CancellationToken _token;
    private readonly TimeSpan _timeout;
    private readonly long _start;
    private readonly bool _outputsFirst;
    private readonly List<int[]> _clauses = [[]]; // Clause IDs start at 1.
    private readonly List<int>?[] _watches;
    private readonly int[] _values;
    private readonly int[] _levels;
    private readonly int[] _reasons;
    private readonly int[] _phases;
    private readonly int[] _seen;
    private readonly VariableOrder _order;
    private readonly List<int> _trail = [];
    private readonly List<int> _decisions = [];
    private readonly List<int[]> _steps = [];
    private int _head;
    private int _proved;
    private int _conflicts;
    private int _words;

    internal ProofSearch(int variables, int timeoutMilliseconds, CancellationToken token)
        : this(variables, TimeSpan.FromMilliseconds(timeoutMilliseconds), token, Stopwatch.GetTimestamp(),
            outputsFirst: variables < 2_048)
    {
    }

    private ProofSearch(int variables, TimeSpan timeout, CancellationToken token, long start, bool outputsFirst)
    {
        _token = token;
        _timeout = timeout;
        _start = start;
        _outputsFirst = outputsFirst;
        _watches = new List<int>?[(variables + 1) * 2];
        _values = new int[variables + 1];
        _levels = new int[variables + 1];
        _reasons = new int[variables + 1];
        _phases = new int[variables + 1];
        _seen = new int[variables + 1];
        _order = new VariableOrder(variables, outputsFirst);
    }

    internal QueryProof Solve(BooleanCircuit circuit)
    {
        // Try the opposite decision order once if the first derivation
        // grows too large. The two runs share a single wall-clock limit.
        // Choosing the fallback by trace size keeps certificates repeatable.
        if (TrySolve(circuit) is { } proof)
        {
            return proof;
        }

        var alternate = new ProofSearch(circuit.VariableCount, _timeout, _token, _start, !_outputsFirst);
        return alternate.TrySolve(circuit) ?? throw new CertificateException(
            $"Certificate search exhausted both trace budgets after {_conflicts + alternate._conflicts} conflicts.");
    }

    private QueryProof? TrySolve(BooleanCircuit circuit)
    {
        IReadOnlyList<int[]> clauses = circuit.Clauses;
        int conflict = 0;
        foreach (int[] clause in clauses)
        {
            // Watched positions move during propagation. Keep the checker's
            // circuit immutable and the original clause order unchanged.
            int id = Install((int[])clause.Clone());
            if (clause.Length == 1 && !Assign(clause[0], id))
            {
                conflict = id;
            }
        }

        Queue<Probe>? probes = null;
        const int RestartInterval = 500;
        int restart = RestartInterval;
        while (true)
        {
            CheckBudget();
            if (_conflicts >= 50_000 || _words > 2_000_000)
            {
                return null;
            }

            if (conflict == 0)
            {
                conflict = Propagate();
            }

            if (conflict != 0)
            {
                _conflicts++;
                int[] learned = Analyze(conflict);
                if (learned.Length == 0)
                {
                    return new QueryProof(null, Trim(clauses.Count));
                }

                int level = learned.Length == 1 ? 0 : _levels[Math.Abs(learned[1])];
                Backtrack(level);
                int id = Install(learned);
                conflict = Assign(learned[0], id) ? 0 : id;
                continue;
            }

            if (_decisions.Count == 0)
            {
                ProveUnits();
            }

            // Candidate equivalences only influence the order of decisions.
            // Every resulting learned clause goes through the usual proof.
            probes ??= Propose(circuit);
            if (probes.Count != 0)
            {
                int next = NextProbe(probes);
                if (next != 0)
                {
                    _decisions.Add(_trail.Count);
                    Assign(next, reason: 0);
                    continue;
                }
            }

            // Keep learned clauses, phases and activity across restarts.
            // Revisit early guesses after enough conflicts to change their
            // priorities. Only restart at a propagation fixed point.
            if (!_outputsFirst && _conflicts >= restart)
            {
                restart = _conflicts + RestartInterval;
                if (_decisions.Count > 0)
                {
                    Backtrack(0);
                }
            }

            int decision = _order.Choose(_values);
            if (decision == 0)
            {
                var bits = new char[_values.Length - 1];
                for (int i = 1; i < _values.Length; i++)
                {
                    bits[i - 1] = _values[i] > 0 ? '1' : '0';
                }

                return new QueryProof(new string(bits), null);
            }

            _decisions.Add(_trail.Count);
            Assign(_phases[decision] > 0 ? decision : -decision, reason: 0);
        }
    }

    private void CheckBudget()
    {
        _token.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(_start) >= _timeout)
        {
            throw new CertificateException($"Certificate search timed out after {_conflicts} conflicts and {_words} trace words.");
        }
    }

    private int Install(int[] clause)
    {
        int id = _clauses.Count;
        _clauses.Add(clause);
        if (clause.Length > 1)
        {
            Watch(clause[0], id);
            Watch(clause[1], id);
        }

        return id;
    }

    private static int Slot(int literal) => Math.Abs(literal) * 2 + (literal < 0 ? 1 : 0);

    private void Watch(int literal, int id) => (_watches[Slot(literal)] ??= []).Add(id);

    private int Value(int literal) => _values[Math.Abs(literal)] * Math.Sign(literal);

    private bool Assign(int literal, int reason)
    {
        int variable = Math.Abs(literal);
        if (_values[variable] != 0)
        {
            return Value(literal) > 0;
        }

        _trail.Add(literal);
        _values[variable] = _phases[variable] = Math.Sign(literal);
        _levels[variable] = _decisions.Count;
        _reasons[variable] = reason;
        return true;
    }

    private int Propagate()
    {
        while (_head < _trail.Count)
        {
            if ((_head & 1023) == 0)
            {
                CheckBudget();
            }

            int falsified = -_trail[_head++];
            if (_watches[Slot(falsified)] is not { } watching)
            {
                continue;
            }

            int at = 0;
            while (at < watching.Count)
            {
                int id = watching[at];
                int[] clause = _clauses[id];
                if (clause[0] == falsified)
                {
                    (clause[0], clause[1]) = (clause[1], clause[0]);
                }

                if (Value(clause[0]) > 0)
                {
                    at++;
                    continue;
                }

                int next = 2;
                while (next < clause.Length && Value(clause[next]) < 0)
                {
                    next++;
                }

                if (next < clause.Length)
                {
                    (clause[next], clause[1]) = (clause[1], clause[next]);
                    Watch(clause[1], id);
                    watching[at] = watching[^1];
                    watching.RemoveAt(watching.Count - 1);
                }
                else if (!Assign(clause[0], id))
                {
                    return id;
                }
                else
                {
                    at++;
                }
            }
        }

        return 0;
    }

    private void Backtrack(int level)
    {
        int cut = _decisions[level];
        for (int index = cut; index < _trail.Count; index++)
        {
            int variable = Math.Abs(_trail[index]);
            _values[variable] = 0;
            _order.Restore(variable);
        }

        _trail.RemoveRange(cut, _trail.Count - cut);
        _decisions.RemoveRange(level, _decisions.Count - level);
        _head = cut;
    }
}
