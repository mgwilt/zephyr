using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;

namespace Zephyr.ProofChecking;

/// <summary>A Boolean assignment, a refutation or a model with a refutation of every violation.</summary>
internal sealed record QueryProof(string? Assignment, int[][]? Steps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DomainModel? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Instance[]? Instances = null);

internal sealed record Instance(int Predicate, string? Index = null, int? Term = null, int? Low = null);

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
        if (proof == null || proof.Model != null || proof.Instances != null)
        {
            throw new CertificateException("Expected a Boolean proof.");
        }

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
        if (!ClauseRules.IsBinary(bits))
        {
            throw new CertificateException("Expected a binary assignment.");
        }

        char[] assignment = bits.ToCharArray();
        foreach (int[] clause in clauses)
        {
            if (!ClauseRules.Satisfied(clause, assignment))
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
            if (!ClauseRules.IsStep(split, line.Length, index, steps.Length))
            {
                throw new CertificateException("Expected hinted clauses ending in a single empty clause.");
            }

            // A timestamp on each variable makes every step start with
            // an empty assignment. Negate the proposed clause as units.
            int stamp = index + 1;
            foreach (int literal in line.AsSpan(0, split))
            {
                int variable = ClauseRules.Variable(literal, formula.VariableCount);
                if (variable == 0 || !ClauseRules.TryAssign(assignments, variable, stamp, positive: literal < 0))
                {
                    throw new CertificateException("Invalid or repeated variable in a derived clause.");
                }
            }

            for (int i = split + 1; i < line.Length; i++)
            {
                int id = line[i];
                if (id < 1 || id > clauses.Count)
                {
                    throw new CertificateException("A proof hint must reference an existing clause.");
                }

                int[] clause = clauses[id - 1];
                if (clause.Length > budget)
                {
                    throw new CertificateException("The proof exceeds the propagation budget.");
                }

                budget -= clause.Length;
                var hint = ClauseRules.Propagate(clause, assignments, stamp);
                if (!ClauseRules.AcceptHint(hint, i, line.Length))
                {
                    throw new CertificateException(hint.Second < 0 ? "The last hint must derive the contradiction." :
                        hint.First == hint.Second ? $"Hint {id} references a satisfied or invalid literal at index {hint.First}." :
                        $"Hint {id} leaves literals at indices {hint.First} and {hint.Second} unassigned.");
                }

                if (hint.First >= 0)
                {
                    int literal = clause[hint.First];
                    int variable = ClauseRules.Variable(literal, formula.VariableCount);
                    if (variable == 0 || !ClauseRules.TryAssign(assignments, variable, stamp, positive: literal > 0))
                    {
                        throw new CertificateException("Invalid unit literal.");
                    }
                }
            }

            clauses.Add(line[..split]);
        }
    }
}
