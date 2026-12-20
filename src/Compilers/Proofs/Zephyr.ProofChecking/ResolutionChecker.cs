using System;
using System.Collections.Generic;
using System.Threading;

namespace Zephyr.ProofChecking;

/// <summary>A domain witness or a refutation, never both.</summary>
internal sealed record QueryProof(string? Assignment, int[][]? Steps);

/// <summary>
/// Check a reverse-unit-propagation proof with positive antecedent hints.
/// No search, clause deletion, extension variables or trusted derived clauses.
/// </summary>
internal static class ResolutionChecker
{
    private const int MaxVisits = 64_000_000;

    internal static void Check(BooleanCircuit formula, bool domain, QueryProof proof, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (domain)
        {
            if (proof is not { Assignment: { } bits, Steps: null } || bits.Length != formula.VariableCount)
            {
                throw new CertificateException("Missing or invalid domain witness.");
            }

            CheckAssignment(formula.Clauses, bits);
            return;
        }

        if (proof is not { Assignment: null, Steps.Length: > 0 })
        {
            throw new CertificateException("Missing refutation.");
        }

        CheckSteps(formula, proof.Steps, token);
    }

    private static void CheckAssignment(IReadOnlyList<int[]> clauses, string bits)
    {
        foreach (char bit in bits)
        {
            if (bit is not ('0' or '1'))
            {
                throw new CertificateException("Expected a binary assignment.");
            }
        }

        foreach (int[] clause in clauses)
        {
            bool satisfied = false;
            foreach (int literal in clause)
            {
                if ((bits[Math.Abs(literal) - 1] == '1') == (literal > 0))
                {
                    satisfied = true;
                    break;
                }
            }

            if (!satisfied)
            {
                throw new CertificateException("The domain witness falsifies a clause.");
            }
        }
    }

    private static void CheckSteps(BooleanCircuit formula, int[][] steps, CancellationToken token)
    {
        var clauses = new List<int[]>(formula.Clauses);
        var assignments = new int[formula.VariableCount + 1];
        int budget = MaxVisits;
        for (int index = 0; index < steps.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            int[] line = steps[index] ?? throw new CertificateException("Missing proof step.");
            int split = Array.IndexOf(line, 0);
            if (split < 0 || split == line.Length - 1 || (split == 0) != (index == steps.Length - 1))
            {
                throw new CertificateException("Expected hinted clauses ending in a single empty clause.");
            }

            // A timestamp on each variable makes every step start with
            // an empty assignment. Negate the proposed clause as units.
            int stamp = index + 1;
            foreach (int literal in line.AsSpan(0, split))
            {
                if (literal < -formula.VariableCount || literal > formula.VariableCount ||
                    Math.Abs(assignments[Math.Abs(literal)]) == stamp)
                {
                    throw new CertificateException("Invalid or repeated variable in a derived clause.");
                }

                assignments[Math.Abs(literal)] = literal > 0 ? -stamp : stamp;
            }

            for (int i = split + 1; i < line.Length; i++)
            {
                int id = line[i];
                if (id < 1 || id > clauses.Count)
                {
                    throw new CertificateException("A proof hint must reference an existing clause.");
                }

                int remaining = 0;
                foreach (int literal in clauses[id - 1])
                {
                    if (--budget < 0)
                    {
                        throw new CertificateException("The proof exceeds the propagation budget.");
                    }

                    int value = assignments[Math.Abs(literal)];
                    if (value == (literal > 0 ? stamp : -stamp))
                    {
                        throw new CertificateException("A hint references a satisfied clause.");
                    }

                    if (Math.Abs(value) != stamp)
                    {
                        if (remaining != 0)
                        {
                            throw new CertificateException("A hint did not force a literal.");
                        }

                        remaining = literal;
                    }
                }

                // Every intermediate hint must force exactly one new
                // literal. The final hint must be a contradiction.
                if ((remaining == 0) != (i == line.Length - 1))
                {
                    throw new CertificateException("The last hint must derive the contradiction.");
                }

                if (remaining != 0)
                {
                    assignments[Math.Abs(remaining)] = remaining > 0 ? stamp : -stamp;
                }
            }

            clauses.Add(line[..split]);
        }
    }
}
