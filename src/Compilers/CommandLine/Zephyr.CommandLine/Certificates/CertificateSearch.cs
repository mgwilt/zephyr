using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.CommandLine;

internal static class CertificateSearch
{
    // Sampling is only a search heuristic. Every accepted model must
    // also carry a proof that no value of any index can invalidate it.
    internal static QueryProof Find(string formula, bool domain, int timeoutMilliseconds, CancellationToken token)
    {
        const int MaxAttempts = 32;
        long start = Stopwatch.GetTimestamp();
        FormulaReader observations = FormulaReader.Observe(formula, token);
        var instances = new List<Instance>();
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            QueryProof candidate = Solve(observations.Circuit);
            if (candidate.Assignment is not { } bits)
            {
                if (domain)
                {
                    throw new CertificateException("No satisfying input was found for the recorded domain.");
                }

                return instances.Count == 0 ? candidate : candidate with { Instances = [.. instances] };
            }

            if (observations.PredicateCount == 0)
            {
                return domain ? candidate :
                    throw new CertificateException("The independent search could not establish the recorded outcome.");
            }

            DomainModel model = Propose(observations, bits);
            FormulaReader challenge = FormulaReader.Challenge(formula, model, token);
            QueryProof proof = Solve(challenge.Circuit);
            if (proof.Assignment is not { } counterexample)
            {
                return domain ? proof with { Model = model } :
                    throw new CertificateException("The independent search found a model for a claimed refutation.");
            }

            // Add the failing ground instances to the next finite search.
            // A universally true predicate may have to change the model at
            // this index. A false one still has its own independent witness.
            bool refined = false;
            for (int i = 0; i < challenge.PredicateCount; i++)
            {
                (int claim, int[] index, int value) = challenge.Predicate(i);
                if (claim == BooleanCircuit.True && !True(value, counterexample))
                {
                    var instance = MatchPosition(i, Encode(index, counterexample), observations.Positions, bits);
                    observations.ObserveIndex(instance);
                    instances.Add(instance);
                    refined = true;
                }
            }

            if (!refined)
            {
                throw new CertificateException("The proposed model does not satisfy the quantified domain.");
            }
        }

        throw new CertificateException("Could not certify a quantified query within the model search limit.");

        QueryProof Solve(BooleanCircuit circuit)
        {
            token.ThrowIfCancellationRequested();
            long remaining = timeoutMilliseconds - Stopwatch.GetElapsedTime(start).Ticks / TimeSpan.TicksPerMillisecond;
            if (remaining <= 0)
            {
                throw new CertificateException("Certificate search timed out.");
            }

            return new ProofSearch(circuit.VariableCount, (int)remaining, token).Solve(circuit);
        }
    }

    // Generalize a concrete counterexample to a position in the original
    // query. The checker only needs the ordinal. Its own parser obtains
    // the corresponding term and instantiates the predicate at that term.
    private static Instance MatchPosition(int predicate, string index, IReadOnlyList<int[]> positions, string bits)
    {
        if (Match(index) is int term)
        {
            return new Instance(predicate, Term: term);
        }

        // ForAllPairs packs two independently varying Int32 indices.
        if (index.Length == 64 && Match(index[32..]) is int high && Match(index[..32]) is int low)
        {
            return new Instance(predicate, Term: high, Low: low);
        }

        return new Instance(predicate, index);

        int? Match(string key)
        {
            for (int i = 0; i < positions.Count; i++)
            {
                if (positions[i].Length == key.Length && Encode(positions[i], bits) == key)
                {
                    return i;
                }
            }

            return null;
        }
    }

    private static DomainModel Propose(FormulaReader sample, string bits)
    {
        var symbols = new List<string>();
        foreach (FormulaReader.Observations symbol in sample.Symbols())
        {
            var graph = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (FormulaReader.Application row in symbol.Rows)
            {
                graph[Encode(row.Key, bits)] = Encode(row.Result, bits);
            }

            // Most buffers admit a uniform default with a few exceptional
            // entries. Prefer the most recently observed value on ties.
            string fallback = graph.Values.Reverse().GroupBy(value => value, StringComparer.Ordinal)
                .MaxBy(group => group.Count())?.Key ?? new string('0', symbol.Width);
            var interpretation = new StringBuilder(fallback);
            foreach ((string key, string value) in graph)
            {
                if (value != fallback)
                {
                    interpretation.Append(key).Append(value);
                }
            }

            symbols.Add(interpretation.ToString());
        }

        var predicates = new string[sample.PredicateCount];
        for (int i = 0; i < predicates.Length; i++)
        {
            (int claim, int[] index, _) = sample.Predicate(i);
            predicates[i] = True(claim, bits) ? string.Empty : Encode(index, bits);
        }

        return new DomainModel([.. symbols], predicates);
    }

    private static bool True(int literal, string bits) => (bits[Math.Abs(literal) - 1] == '1') == (literal > 0);

    private static string Encode(int[] literals, string bits) =>
        string.Create(literals.Length, (literals, bits), static (text, state) =>
        {
            for (int i = 0; i < text.Length; i++)
            {
                text[i] = True(state.literals[i], state.bits) ? '1' : '0';
            }
        });
}
