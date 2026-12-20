using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.Z3;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LinearArithmeticTests : VerificationTest
{
    [Theory]
    [InlineData("(bvult (bvadd x #x01) #xff)", true)]
    [InlineData("(and (= x #x0f) (or true (not false)))", true)]
    [InlineData("(= (select a #xff) x)", false)]
    [InlineData("(= (f x) #x01)", false)]
    [InlineData("(forall ((i (_ BitVec 8))) (= i x))", false)]
    public void PreprocessingIncludesLiteralsButRequiresPureBitVectors(string predicate, bool expected)
    {
        using var z = new Context();
        BoolExpr query = Assert.Single(z.ParseSMTLIB2String($"""
            (declare-fun x () (_ BitVec 8))
            (declare-fun f ((_ BitVec 8)) (_ BitVec 8))
            (declare-fun a () (Array (_ BitVec 8) (_ BitVec 8)))
            (assert {predicate})
            """));
        Assert.Equal(expected, Prover.IsBitVectorFormula(query));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void SlicingScalingAndConstantShiftsPreserveAllConcreteResults(int width)
    {
        using var z = new Context();
        using Solver solver = z.MkSolver();
        uint bits = (uint)width;
        BitVecExpr x = z.MkBVConst("x", bits);
        BigInteger modulus = BigInteger.One << width;
        BigInteger half = modulus / 2;
        BitVecNum Literal(BigInteger n) => z.MkBV((n % modulus).ToString(CultureInfo.InvariantCulture), bits);
        BigInteger[] values = width <= 5
            ? [.. Enumerable.Range(0, 1 << width).Select(i => new BigInteger(i))]
            : [0, 1, 2, 123, half - 1, half, half + 1, modulus - 2, modulus - 1];
        foreach (int count in new[] { 0, 1, width / 2, width - 1, width, width + 1 }.Distinct())
        {
            BitVecNum amount = Literal(count);
            BitVecExpr mask = z.MkBVAND(amount, Literal(width - 1));
            BitVecExpr[] operations =
            [
                z.MkBVNot(x), z.MkBVMul(x, Literal(half)), z.MkBVMul(Literal(modulus - 1), x),
                z.MkBVMul(x, Literal(7)), z.MkBVMul(amount, x), z.MkConcat(x, z.MkBVNot(x)),
                z.MkExtract(bits - 1, bits / 2, x), z.MkExtract(bits / 2, 0, x),
                z.MkExtract(bits / 2, bits / 2, x), z.MkBVSHL(x, amount), z.MkBVLSHR(x, amount),
                z.MkBVASHR(x, amount), z.MkBVASHR(x, mask), z.MkBVSHL(x, mask)
            ];
            foreach (BigInteger value in values)
            {
                BitVecNum input = Literal(value);
                var outputs = z.MkAnd(operations.Select(op => z.MkEq(op, op.Substitute(x, input).Simplify())));
                foreach (bool agrees in new[] { true, false })
                {
                    BoolExpr? encoded = LinearArithmetic.Encode(z.MkAnd(z.MkEq(x, input), agrees ? outputs : z.MkNot(outputs)));
                    Assert.NotNull(encoded);
                    solver.Push();
                    solver.Assert(encoded);
                    Assert.Equal(agrees ? Status.SATISFIABLE : Status.UNSATISFIABLE, solver.Check());
                    solver.Pop();
                }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void EveryConcretePairHasAnIntegerWitness(int width)
    {
        using var z = new Context();
        using Solver solver = z.MkSolver();
        uint bits = (uint)width;
        BitVecExpr x = z.MkBVConst("x", bits);
        BitVecExpr y = z.MkBVConst("y", bits);
        BoolExpr lower = z.MkBVSLT(x, y);
        BoolExpr unsigned = z.MkBVULT(x, y);
        Expr[] operations =
        [
            z.MkBVAdd(x, y), z.MkBVSub(x, y), z.MkBVSub(y, x), z.MkBVNeg(x),
            z.MkSignExt(bits, x), z.MkZeroExt(bits, x), z.MkEq(x, y),
            lower, z.MkBVSLE(x, y), z.MkBVSGT(x, y), z.MkBVSGE(x, y),
            unsigned, z.MkBVULE(x, y), z.MkBVUGT(x, y), z.MkBVUGE(x, y),
            z.MkITE(unsigned, z.MkBVAdd(x, y), z.MkBVSub(x, y)),
            z.MkITE(lower, unsigned, z.MkNot(unsigned)), z.MkOr(lower, unsigned),
            z.MkImplies(unsigned, lower), z.MkAnd(unsigned, lower),
            z.MkBVAdd(z.MkSignExt(bits, x), z.MkZeroExt(bits, y)),
            z.MkEq(z.MkBVSub(z.MkBVAdd(x, y), x), y)
        ];

        BigInteger modulus = BigInteger.One << width;
        BigInteger mid = modulus / 2;
        BigInteger[] values = width <= 4
            ? [.. Enumerable.Range(0, 1 << width).Select(i => new BigInteger(i))]
            : [0, 1, 2, mid - 1, mid, mid + 1, modulus - 2, modulus - 1];
        foreach (BigInteger a in values)
        {
            foreach (BigInteger b in values)
            {
                BitVecExpr first = z.MkBV(a.ToString(CultureInfo.InvariantCulture), bits);
                BitVecExpr second = z.MkBV(b.ToString(CultureInfo.InvariantCulture), bits);
                // Compute the full truth table with Z3 bit vectors. The weaker
                // query must be satisfiable for every concrete assignment.
                var facts = operations.Select(op => z.MkEq(op,
                    op.Substitute([x, y], [first, second]).Simplify())).ToArray();
                BoolExpr original = z.MkAnd(z.MkEq(x, first), z.MkEq(y, second), z.MkAnd(facts));
                BoolExpr? linear = LinearArithmetic.Encode(original);
                Assert.NotNull(linear);
                solver.Push();
                solver.Assert(linear);
                Assert.True(solver.Check() == Status.SATISFIABLE, $"Expected a witness for {a}, {b} at {width} bits.");
                solver.Pop();

                // For this supported fragment the encoding is exact. If a
                // numeral or operator is accidentally abstracted, the solver
                // could choose a different result for these same inputs.
                BoolExpr disagreement = z.MkAnd(z.MkEq(x, first), z.MkEq(y, second), z.MkNot(z.MkAnd(facts)));
                solver.Push();
                solver.Assert(LinearArithmetic.Encode(disagreement)!);
                Assert.True(solver.Check() == Status.UNSATISFIABLE, $"Unexpected result for {a}, {b} at {width} bits.");
                solver.Pop();
            }
        }
    }

    [Fact]
    public void CopiedPrefixInductionHasALinearProofOfTheArchivedBitVectorGoal()
    {
        const string copy = """
            [Total, NoAlloc]
            static verified void Copy(ReadOnlySpan<byte> source, Span<byte> destination)
                requires source.Length <= destination.Length;
                requires Disjoint(source, destination);
                modifies destination;
                ensures PrefixEquals(destination, old(source));
                ensures UnchangedFrom(destination, source.Length);
            {
                for (int i = 0; i < source.Length; i++)
                {
                    destination[i] = source[i];
                }
            }
            """;
        VerificationResult result = Pass(copy, dialect: true, new() { IncludeQueries = true, CheckIntermediateLanguage = true });
        ProofObligation step = Assert.Single(result.Methods.Single().Obligations,
            o => o.Kind == "ZPH2009" && o.Description.Contains("copied prefix invariant may fail after", StringComparison.Ordinal));
        Assert.Contains("proof.index", step.Query);
        using var z = new Context();
        BoolExpr original = Assert.Single(z.ParseSMTLIB2String(step.Query!));
        BoolExpr? reduced = LinearArithmetic.Encode((BoolExpr)original.Simplify());
        Assert.NotNull(reduced);
        using Solver solver = z.MkSolver();
        solver.Assert(reduced);
        Assert.Equal(Status.UNSATISFIABLE, solver.Check());

        // Overlap can clobber the next read. The full solver must still
        // produce a counterexample when the separation premise is lost.
        var error = Fail("ZPH2009", copy.Replace("requires Disjoint(source, destination);", ""), dialect: true);
        Assert.NotNull(error.Counterexample);
    }

    [Fact]
    public void LeavesUnsupportedOperationsUnconstrainedAndFallsBackForWitnesses()
    {
        using var z = new Context();
        BitVecExpr x = z.MkBVConst("x", 32);
        BitVecExpr zero = z.MkBV(0, 32);
        BoolExpr premise = z.MkEq(x, zero);
        BoolExpr assertion = z.MkAnd(premise, z.MkNot(z.MkEq(z.MkBVAdd(x, z.MkBVMul(x, x)), zero)));
        using Solver solver = z.MkSolver();
        solver.Assert(LinearArithmetic.Encode(assertion)!);
        Assert.Equal(Status.SATISFIABLE, solver.Check());
        solver.Reset();
        solver.Assert(assertion);
        Assert.Equal(Status.UNSATISFIABLE, solver.Check());

        Pass("static verified int F(int x) requires x == 0; ensures result == 0; => x + x * x;", dialect: true);
        var error = Fail("ZPH2001",
            "static verified int F(int x) requires x == 2; ensures result == 0; => x + x * x;", dialect: true);
        Assert.Equal("2", error.Counterexample!["x"]);
        Assert.Equal("6", error.Counterexample["$result"]);
    }

    [Fact]
    public void PreservesCongruenceWithinOneSnapshotAndIndependenceAcrossStores()
    {
        using var z = new Context();
        ArrayExpr before = z.MkArrayConst("before", z.MkBitVecSort(8), z.MkBitVecSort(8));
        ArrayExpr after = z.MkArrayConst("after", z.MkBitVecSort(8), z.MkBitVecSort(8));
        BitVecExpr x = z.MkBVConst("x", 8);
        BitVecExpr y = z.MkBVConst("y", 8);
        BitVecExpr next = z.MkBVAdd(x, z.MkBV(1, 8));
        BoolExpr wrapped = z.MkAnd(z.MkEq(x, z.MkBV(255, 8)), z.MkEq(y, z.MkBV(0, 8)));
        using Solver solver = z.MkSolver();
        Check(before, next, Status.UNSATISFIABLE);
        Check(after, next, Status.SATISFIABLE);
        Check(before, z.MkBVSub(next, z.MkBV(1, 8)), Status.SATISFIABLE);

        void Check(ArrayExpr storage, BitVecExpr index, Status expected)
        {
            BoolExpr query = z.MkAnd(wrapped, z.MkNot(z.MkEq(z.MkSelect(before, y), z.MkSelect(storage, index))));
            solver.Reset();
            solver.Assert(LinearArithmetic.Encode(query)!);
            Assert.Equal(expected, solver.Check());
            solver.Reset();
            solver.Assert(query);
            Assert.Equal(expected, solver.Check());
        }
    }

    [Fact]
    public void FlattenedSumsCanCrossTheWrappingBoundaryMoreThanOnce()
    {
        using var z = new Context();
        BitVecExpr[] variables = [.. Enumerable.Range(0, 6).Select(i => z.MkBVConst($"v{i}", 8))];
        BitVecExpr sum = (BitVecExpr)variables.Aggregate(z.MkBVAdd).Simplify();
        Assert.Equal(variables.Length, sum.Args.Length);
        using Solver solver = z.MkSolver();
        foreach (int value in new[] { -128, -127, -1, 0, 1, 126, 127 })
        {
            BoolExpr inputs = z.MkAnd(variables.Select(x => z.MkEq(x, z.MkBV(value, 8))));
            BoolExpr equal = z.MkEq(sum, z.MkBV(value * variables.Length, 8));
            solver.Reset();
            solver.Assert(LinearArithmetic.Encode(z.MkAnd(inputs, equal))!);
            Assert.Equal(Status.SATISFIABLE, solver.Check());
            solver.Reset();
            solver.Assert(LinearArithmetic.Encode(z.MkAnd(inputs, z.MkNot(equal)))!);
            Assert.Equal(Status.UNSATISFIABLE, solver.Check());
        }
    }

    [Fact]
    public void EvidenceStillContainsTheOriginalBitVectorProblem()
    {
        var proof = Pass("""
            static verified int Next(int n) requires n < int.MaxValue; ensures (long)result == (long)n + 1;
                => checked(n + 1);
            """, dialect: true, new VerificationOptions { IncludeQueries = true, CheckIntermediateLanguage = true });
        foreach (var obligation in proof.Methods.Single().Obligations)
        {
            Assert.NotNull(obligation.Query);
            Assert.DoesNotContain("proof.linear", obligation.Query);
            if (obligation.Kind == "ZPH2003")
            {
                Assert.Contains("bvadd", obligation.Query);
            }
        }
    }

    [Fact]
    public void NestedTermsAreBoundedWithoutAcceptingADeepFormula()
    {
        using var z = new Context();
        var x = z.MkBVConst("x", 32);
        BitVecExpr n = x;
        for (int i = 0; i < 300; i++)
        {
            n = z.MkBVAdd(n, x);
        }

        Assert.Null(LinearArithmetic.Encode(z.MkEq(n, x)));
    }

    [Theory]
    [InlineData("n < int.MaxValue ? checked(n + 1) : unchecked(n + 1)")]
    [InlineData("n == int.MaxValue ? unchecked(n + 1) : checked(n + 1)")]
    public void ConditionalWideningKeepsTheUncheckedPath(string expression)
    {
        var error = Fail("ZPH2001", $"""
            static verified long Next(int n) ensures result == (long)n + 1; => {expression};
            """, dialect: true);
        Assert.Equal("2147483647", error.Counterexample!["n"]);
        Assert.Equal("-2147483648", error.Counterexample["$result"]);
    }

    [Fact]
    public void SelectedCheckedValueStillRequiresTheCheckBeforeTheChoice()
    {
        Fail("ZPH2003", "static verified long Cap(int n) => Math.Min(0, checked(n + 1));", dialect: true);
    }
}
