using System;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class GateReductionTests
{
    // Evaluate concrete assignments independently of the row masks in
    // the contract. Use non-consecutive labels and both signed limits.
    private static bool Read(int literal, int assignment)
    {
        bool value = Math.Abs(literal) switch
        {
            1 => true,
            2 => (assignment & 1) != 0,
            257 => (assignment & 2) != 0,
            int.MaxValue => (assignment & 4) != 0,
            _ => throw new ArgumentOutOfRangeException(nameof(literal))
        };

        return literal > 0 ? value : !value;
    }

    [Fact]
    public void HandlesEveryAliasAndPolarityIncludingTheLargestVariable()
    {
        int[] literals = [-int.MaxValue, -257, -2, -1, 1, 2, 257, int.MaxValue];
        foreach (int a in literals)
        {
            foreach (int b in literals)
            {
                bool distinctPair = Math.Abs(a) > 1 && Math.Abs(b) > 1 && Math.Abs(a) != Math.Abs(b);
                int and = GateReduction.And(a, b);
                int xor = GateReduction.Xor(a, b);
                Assert.Equal(distinctPair, and == 0);
                Assert.Equal(distinctPair, xor == 0);
                var inputs = GateReduction.NormalizeXor(a, b);
                Assert.True(inputs.A > 0 && inputs.B > 0);
                for (int row = 0; row < 8; row++)
                {
                    bool different = Read(a, row) != Read(b, row);
                    Assert.Equal(different, Read(inputs.A, row) ^ Read(inputs.B, row) ^ inputs.Invert);
                    if (!distinctPair)
                    {
                        Assert.Equal(Read(a, row) && Read(b, row), Read(and, row));
                        Assert.Equal(different, Read(xor, row));
                    }
                }

                foreach (int c in literals)
                {
                    GatePlan plan = GateReduction.Select(a, b, c);
                    bool distinct = distinctPair && Math.Abs(c) > 1 &&
                        Math.Abs(c) != Math.Abs(a) && Math.Abs(c) != Math.Abs(b);
                    Assert.Equal(distinct, plan.Kind == GateAction.Keep);
                    var key = GateReduction.NormalizeSelect(a, b, c);
                    Assert.True(key.Condition > 0);
                    for (int row = 0; row < 8; row++)
                    {
                        bool expected = Read(a, row) ? Read(b, row) : Read(c, row);
                        bool normalized = Read(key.Condition, row) ? Read(key.Yes, row) : Read(key.No, row);
                        Assert.Equal(expected, normalized);

                        bool left = Read(plan.A, row);
                        bool right = Read(plan.B, row);
                        bool reduced = plan.Kind switch
                        {
                            GateAction.Literal => left,
                            GateAction.And => left && right,
                            GateAction.Or => left || right,
                            GateAction.Xor => left != right,
                            GateAction.Keep => normalized,
                            _ => throw new InvalidOperationException()
                        };
                        Assert.Equal(expected, reduced);
                    }
                }
            }
        }
    }

    [Fact]
    public void CanonicalKeysReuseGatesWithoutChangingClauseOrderOrOutputPolarity()
    {
        var circuit = new BooleanCircuit(default);
        int a = circuit.Variable();
        int b = circuit.Variable();
        int c = circuit.Variable();
        int product = circuit.And(b, -a);
        int parity = circuit.Xor(-b, a);
        int selection = circuit.Select(-c, b, a);
        int count = circuit.Clauses.Count;

        Assert.Equal(product, circuit.And(-a, b));
        Assert.Equal(-product, circuit.Or(a, -b));
        Assert.Equal(parity, circuit.Xor(a, -b));
        Assert.Equal(parity, circuit.Xor(-a, b));
        Assert.Equal(-parity, circuit.Xor(a, b));
        Assert.Equal(selection, circuit.Select(c, a, b));
        Assert.Equal(3, circuit.Gates.Count);
        Assert.Equal(count, circuit.Clauses.Count);

        // Certificates refer to the clauses by number. These are the
        // first clauses written for the original unsorted requests.
        Assert.Equal(new[] { -product, b }, circuit.Clauses[1]);
        Assert.Equal(new[] { -b, -a, parity }, circuit.Clauses[4]);
        Assert.Equal(new[] { c, -b, selection }, circuit.Clauses[8]);
    }
}
