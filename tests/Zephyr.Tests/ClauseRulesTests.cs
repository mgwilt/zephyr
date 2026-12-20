using System;
using System.Collections.Generic;
using System.Linq;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class ClauseRulesTests
{
    [Fact]
    public void EverySmallClauseMatchesTheTruthTable()
    {
        // Include repeated literals, tautologies, the empty clause, both
        // signs, and old timestamps on the two currently unassigned slots.
        const int Stamp = int.MaxValue;
        int[] states = [-Stamp, -1, 0, 1, Stamp];
        foreach (int[] clause in Clauses(3))
        {
            foreach (int x in states)
            {
                foreach (int y in states)
                {
                    int[] trail = [0, x, y];
                    int[] pending = [.. Enumerable.Range(0, clause.Length)
                        .Where(i => Math.Abs(trail[Math.Abs(clause[i])]) != Stamp)];
                    bool satisfied = clause.Any(literal => trail[Math.Abs(literal)] == Math.Sign(literal) * Stamp);
                    var hint = ClauseRules.Propagate(clause, trail, Stamp);
                    Assert.Equal(!satisfied && pending.Length == 1, ClauseRules.AcceptHint(hint, 0, 2));
                    Assert.Equal(!satisfied && pending.Length == 0, ClauseRules.AcceptHint(hint, 1, 2));
                    if (hint.Second < 0)
                    {
                        Assert.Equal(pending.SingleOrDefault(-1), hint.First);
                    }
                    else if (hint.Second == hint.First)
                    {
                        int literal = clause[hint.First];
                        Assert.Equal(Math.Sign(literal) * Stamp, trail[Math.Abs(literal)]);
                    }
                    else
                    {
                        Assert.Contains(hint.First, pending);
                        Assert.Contains(hint.Second, pending);
                        Assert.True(hint.First < hint.Second);
                    }

                    if (Math.Abs(x) == Stamp && Math.Abs(y) == Stamp)
                    {
                        char[] bits = [x > 0 ? '1' : '0', y > 0 ? '1' : '0'];
                        Assert.Equal(satisfied, ClauseRules.Satisfied(clause, bits));
                    }
                }
            }
        }

        static IEnumerable<int[]> Clauses(int depth)
        {
            yield return [];
            if (depth > 0)
            {
                foreach (int[] prefix in Clauses(depth - 1))
                {
                    foreach (int literal in new[] { -2, -1, 1, 2 })
                    {
                        yield return [.. prefix, literal];
                    }
                }
            }
        }
    }

    [Fact]
    public void AssignmentOnlyWritesOneFreshSlot()
    {
        int[] trail = [0, 18, -18, 18];
        Assert.True(ClauseRules.TryAssign(trail, 2, 19, true));
        Assert.Equal([0, 18, 19, 18], trail);
        Assert.False(ClauseRules.TryAssign(trail, 2, 19, false));
        Assert.Equal([0, 18, 19, 18], trail);
        Assert.True(ClauseRules.TryAssign(trail, 2, int.MaxValue, false));
        Assert.False(ClauseRules.TryAssign(trail, 2, int.MaxValue, false));
        Assert.Equal([0, 18, -int.MaxValue, 18], trail);
    }

    [Fact]
    public void AVariableOutsideTheCircuitCannotForceAHintOrSatisfyAUnit()
    {
        foreach (int literal in new[] { int.MinValue, -3, 0, 3, int.MaxValue })
        {
            Assert.Equal(0, ClauseRules.Variable(literal, 2));
            Assert.Equal((0, 0), ClauseRules.Propagate([literal], [0, 1, -1], 1));
            Assert.False(ClauseRules.Satisfied([literal], ['1', '0']));
        }

        Assert.Equal(int.MaxValue, ClauseRules.Variable(-int.MaxValue, int.MaxValue));
        Assert.Equal(0, ClauseRules.Variable(int.MinValue, int.MaxValue));
        Assert.False(ClauseRules.IsBinary("010\0"));
        Assert.False(ClauseRules.IsBinary("０１"));
        Assert.True(ClauseRules.IsBinary("010"));
    }

    [Fact]
    public void StandaloneCheckerHasNoBuildToolDependencies()
    {
        var references = typeof(ResolutionChecker).Assembly.GetReferencedAssemblies();
        Assert.All(references, assembly => Assert.StartsWith("System.", assembly.Name, StringComparison.Ordinal));
    }
}
