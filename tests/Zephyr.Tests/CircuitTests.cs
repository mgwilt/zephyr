using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class CircuitTests
{
    [Fact]
    public void GateClausesAcceptExactlyTheIntendedTruthTables()
    {
        // Include constants, duplicate inputs, complemented pairs and
        // negative selectors. Each construction introduces at most one
        // variable after the three inputs.
        int[] literals = [-4, -3, -2, -1, 1, 2, 3, 4];
        foreach (int a in literals)
        {
            foreach (int b in literals)
            {
                Check(circuit => circuit.And(a, b), read => read(a) && read(b));
                Check(circuit => circuit.Or(a, b), read => read(a) || read(b));
                Check(circuit => circuit.Xor(a, b), read => read(a) != read(b));
                foreach (int c in literals)
                {
                    Check(circuit => circuit.Select(a, b, c), read => read(a) ? read(b) : read(c));
                }
            }
        }

        static void Check(Func<BooleanCircuit, int> build, Func<Func<int, bool>, bool> expected)
        {
            var circuit = new BooleanCircuit(default);
            for (int input = 2; input <= 4; input++)
            {
                Assert.Equal(input, circuit.Variable());
            }

            int result = build(circuit);
            Assert.InRange(circuit.VariableCount, 4, 5);
            for (int row = 0; row < 1 << (circuit.VariableCount - 1); row++)
            {
                bool Read(int literal)
                {
                    int variable = Math.Abs(literal);
                    Assert.InRange(variable, 1, circuit.VariableCount);
                    bool value = variable == 1 || (row & (1 << (variable - 2))) != 0;
                    return literal > 0 ? value : !value;
                }

                bool accepted = circuit.Clauses.All(clause => clause.Any(Read));
                Assert.Equal(Read(result) == expected(Read), accepted);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void CircuitTruthTableMatchesIntegerArithmetic(int width)
    {
        var circuit = new BooleanCircuit(default);
        var vectors = new BitVectors(circuit);
        int[] x = vectors.Input(width);
        int[] y = vectors.Input(width);
        var values = new Dictionary<string, int[]>
        {
            ["add"] = vectors.Add(x, y),
            ["subtract"] = vectors.Subtract(x, y),
            ["negate"] = vectors.Negate(x),
            ["not"] = BitVectors.Not(x),
            ["left"] = vectors.Shift(x, y, true, false),
            ["right"] = vectors.Shift(x, y, false, false),
            ["arithmetic"] = vectors.Shift(x, y, false, true),
            ["choice"] = vectors.Select(vectors.Less(x, y, true), x, y),
            ["signed"] = [vectors.Less(x, y, true)],
            ["unsigned"] = [vectors.Less(x, y, false)],
            ["equal"] = [vectors.Same(x, y)]
        };
        if (width <= 32)
        {
            values["product"] = vectors.Multiply(x, y);
            values["quotient"] = vectors.Divide(x, y, false, false);
            values["remainder"] = vectors.Divide(x, y, false, true);
            values["signed quotient"] = vectors.Divide(x, y, true, false);
            values["signed remainder"] = vectors.Divide(x, y, true, true);
        }

        BigInteger modulus = BigInteger.One << width;
        BigInteger half = modulus / 2;
        BigInteger mask = modulus - 1;
        BigInteger[] samples = width <= 5
            ? [.. Enumerable.Range(0, 1 << width).Select(i => new BigInteger(i))]
            : [0, 1, 2, width - 1, width, half - 1, half, half + 1, mask - 1, mask];
        var assignment = new int[circuit.VariableCount + 1];
        foreach (BigInteger a in samples)
        {
            foreach (BigInteger b in samples)
            {
                Array.Clear(assignment);
                Assign(x, a);
                Assign(y, b);
                Evaluate(circuit, assignment);
                BigInteger sa = a < half ? a : a - modulus;
                BigInteger sb = b < half ? b : b - modulus;
                int shift = (int)BigInteger.Min(width, b);
                Check("add", a + b);
                Check("subtract", a - b);
                Check("negate", -a);
                Check("not", ~a);
                Check("left", a << shift);
                Check("right", a >> shift);
                Check("arithmetic", sa >> shift);
                Check("choice", BigInteger.Min(sa, sb));
                Check("signed", sa < sb ? 1 : 0);
                Check("unsigned", a < b ? 1 : 0);
                Check("equal", a == b ? 1 : 0);
                if (width <= 32)
                {
                    Check("product", a * b);
                    Check("quotient", b == 0 ? mask : a / b);
                    Check("remainder", b == 0 ? a : a % b);
                    Check("signed quotient", b != 0 ? sa / sb : sa < 0 ? 1 : -1);
                    Check("signed remainder", b == 0 ? sa : sa % sb);
                }

                void Check(string name, BigInteger expected)
                {
                    BigInteger actual = 0;
                    foreach (int literal in values[name].Reverse())
                    {
                        actual = actual * 2 + (assignment[Math.Abs(literal)] == Math.Sign(literal) ? 1 : 0);
                    }

                    Assert.True(actual == (expected & mask),
                        $"{name}({a}, {b}) produced {actual}, expected {expected & mask} at {width} bits.");
                }
            }
        }

        void Assign(int[] terms, BigInteger value)
        {
            foreach (int literal in terms)
            {
                assignment[literal] = value.IsEven ? -1 : 1;
                value >>= 1;
            }
        }
    }

    // The inputs are fixed. Propagate each gate in construction order,
    // independently of the certificate generator or any SAT solver.
    private static void Evaluate(BooleanCircuit circuit, int[] assignment)
    {
        foreach (int[] clause in circuit.Clauses)
        {
            bool satisfied = false;
            int unknown = 0;
            foreach (int literal in clause)
            {
                int value = assignment[Math.Abs(literal)];
                if (value == Math.Sign(literal))
                {
                    satisfied = true;
                    break;
                }

                if (value == 0)
                {
                    if (unknown != 0)
                    {
                        throw new InvalidOperationException("A previous gate had no forced output.");
                    }

                    unknown = literal;
                }
            }

            if (!satisfied)
            {
                if (unknown == 0)
                {
                    throw new InvalidOperationException("The gate clauses are contradictory.");
                }

                assignment[Math.Abs(unknown)] = Math.Sign(unknown);
            }
        }

        Assert.DoesNotContain(0, assignment.Skip(1));
    }

    [Theory]
    [InlineData("((_ zero_extend 8) difference)")]
    [InlineData("((_ sign_extend 8) difference)")]
    [InlineData("(concat #x7f difference)")]
    public void ExactLowWordKeepsModularCancellation(string widened)
    {
        BooleanCircuit circuit = FormulaReader.Parse($"""
            (declare-fun x () (_ BitVec 8))
            (declare-fun y () (_ BitVec 8))
            (assert (let ((difference (bvsub x y))) (= (bvadd ((_ extract 7 0) {widened}) y) x)))
            """);
        Assert.Equal(BooleanCircuit.True, Assert.Single(circuit.Clauses[^1]));
    }

    [Theory]
    [InlineData("(= ((_ extract 8 1) (concat #x01 #x02)) #x81)")]
    [InlineData("(= ((_ extract 6 0) ((_ zero_extend 1) #xff)) #b1111111)")]
    [InlineData("(= ((_ extract 7 0) ((_ sign_extend 1) #b1000000)) #xc0)")]
    [InlineData("(= ((_ extract 9 2) ((_ sign_extend 2) #x80)) #xe0)")]
    [InlineData("(= ((_ extract 3 1) (concat #b10 #b01)) #b100)")]
    [InlineData("(= ((_ sign_extend 4) #xe) (_ bv254 8))")]
    [InlineData("(= ((_ zero_extend 4) #xe) (_ bv14 8))")]
    [InlineData("(let ((a true)) (let ((a false) (b a)) (and (not a) b)))")]
    [InlineData("(= #xf (bvsub #x0 #x1) (bvnot #x0) (bvneg #x1))")]
    [InlineData("(and (distinct #x7 #x8 #x9) (bvsle #xf #x1) (bvuge #xf #x1) (bvslt #x8 #x0))")]
    [InlineData("(and (=> false true false) (xor true false false) (or false true))")]
    [InlineData("(= (bvashr #x80 #xff) (bvsdiv #x01 #x00) #xff)")]
    [InlineData("(= (bvudiv #xff #x00) #xff (bvurem #xff #x00) (bvudiv #xff #x01))")]
    [InlineData("(and (= (bvudiv #xff #x80) #x01) (= (bvurem #xff #x80) #x7f) (= (bvurem #xff #x01) #x00))")]
    [InlineData("(and (= (bvudiv #x55 #x02) #x2a) (= (bvurem #x55 #x02) #x01) (= (bvudiv #x55 #x03) #x1c))")]
    [InlineData("(= (bvadd #x1 #x2 #x3) (bvmul #x2 #x3) (bvxor #xf #x9))")]
    public void EvaluatesClosedTerms(string formula)
    {
        BooleanCircuit circuit = FormulaReader.Parse($"(assert {formula})");
        Assert.Equal(1, circuit.VariableCount);
        Assert.Equal(1, Assert.Single(circuit.Clauses[^1]));
        Assert.Equal(-1, Assert.Single(FormulaReader.Parse($"(assert (not {formula}))").Clauses[^1]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("(assert #b1)")]
    [InlineData("(assert nope)")]
    [InlineData("(assert true) (assert false)")]
    [InlineData("(assert (= true #b1))")]
    [InlineData("(assert (bvult #b0 #b10))")]
    [InlineData("(assert (= #b2 #b0))")]
    [InlineData("(assert (= (_ bv256 8) #x00))")]
    [InlineData("(assert (= ((_ extract 8 1) #xff) #xff))")]
    [InlineData("(assert (let ((x false) (x true)) x))")]
    [InlineData("(assert (let ((x true) (y x)) y))")]
    [InlineData("(assert (ite true false #b1))")]
    [InlineData("(assert (forall ((x Bool)) x))")]
    [InlineData("(declare-fun a () Bool)(declare-fun |a| () Bool)(assert a)")]
    [InlineData("(declare-fun a () (_ BitVec 0))(assert true)")]
    [InlineData("(declare-fun a () (_ BitVec 129))(assert true)")]
    [InlineData("(check-sat)")]
    [InlineData("(assert true")]
    [InlineData("(assert (bvsle #x0 #x0 #x0))")]
    public void RejectsMalformedOrUnsupportedQueries(string query) =>
        Assert.Throws<CertificateException>(() => FormulaReader.Parse(query));
}
