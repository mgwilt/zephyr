using System;
using System.Linq;
using Microsoft.Z3;
using Zephyr.CommandLine;
using Zephyr.ProofChecking;

namespace Zephyr.IntegrationTests;

public sealed class CertificateSemanticsTests
{
    private const string Arrays = """
        (declare-fun a () (Array (_ BitVec 8) (_ BitVec 8)))
        (declare-fun b () (Array (_ BitVec 8) (_ BitVec 8)))
        (declare-fun x () (_ BitVec 8))
        (declare-fun y () (_ BitVec 8))
        (declare-fun f ((_ BitVec 8) Bool) (_ BitVec 8))
        (declare-fun g ((_ BitVec 8)) (Array (_ BitVec 8) (_ BitVec 8)))
        """;

    [Theory]
    [InlineData("(and (= x y) (distinct (select a x) (select a y)))", false)]
    [InlineData("(and (= x y) (distinct (select a x) (select b y)))", true)]
    [InlineData("(and (= x y) (distinct (f x true) (f y true)))", false)]
    [InlineData("(and (= x y) (distinct (f x true) (f y false)))", true)]
    [InlineData("(and (= x y) (distinct (select (g x) y) (select (g y) x)))", false)]
    [InlineData("(and (distinct x y) (distinct (select (g x) y) (select (g y) x)))", true)]
    [InlineData("(and (= x y) (distinct (select (store (store a x #x03) y #x09) x) #x09))", false)]
    [InlineData("(and (distinct x y) (distinct (select (store a y #x10) x) (select a x)))", false)]
    [InlineData("(and (= x y) (distinct (select (ite (= x y) a b) x) (select a y)))", false)]
    [InlineData("(and (distinct x y) (distinct (select (ite (= x y) a b) x) (select a x)))", true)]
    [InlineData("(let ((s (ite (= x y) (store a x #xaa) (store b y #xbb)))) (distinct (select s y) (ite (= x y) #xaa #xbb)))", false)]
    [InlineData("(distinct (select (store (ite (= x y) a b) y x) y) x)", false)]
    [InlineData("(let ((s (ite (= x y) (g x) (g y)))) (distinct (select s x) (select (g y) x)))", false)]
    [InlineData("(let ((s (ite false (lambda ((i (_ BitVec 8))) x) (lambda ((i (_ BitVec 8))) i)))) (distinct (select s y) y))", false)]
    [InlineData("(select (ite false ((as const (Array Bool Bool)) true) ((as const (Array Bool Bool)) false)) false)", false)]
    [InlineData("(and (distinct x y) (= (bvadd x x) (bvadd x y)))", false)]
    [InlineData("(and (= (bvadd x y) (bvsub x y)) (= y #x80))", true)]
    [InlineData("(and (distinct x y) (= (bvsub x #xaa) (bvsub y #xaa)))", false)]
    [InlineData("(and (= x y) (distinct (select a (bvadd #xff x)) (select a (bvadd y #xff))))", false)]
    [InlineData("(and (distinct x y) (distinct (select (store a (bvadd x #x0a) #x00) (bvadd y #x0a)) (select a (bvadd y #x0a))))", false)]
    [InlineData("(select (store ((as const (Array (_ BitVec 8) Bool)) false) x true) x)", true)]
    [InlineData("(let ((z #x10)) (let ((s (lambda ((i (_ BitVec 8))) (bvadd i z)))) (let ((z #x00)) (= (select s z) #x10))))", true)]
    [InlineData("(let ((s (lambda ((x (_ BitVec 8))) (ite (= x y) #xab (select a x))))) (distinct (select s y) #xab))", false)]
    [InlineData("(let ((s (lambda ((i (_ BitVec 8))) (bvsub i x)))) (distinct (select s x) #x00))", false)]
    public void ObservationsAgreeWithAnIndependentTheorySolver(string formula, bool expected)
    {
        string query = Arrays + "(assert " + formula + ")";
        Assert.Equal(expected, Reference(query));
        Check(query, expected);
    }

    [Theory]
    [InlineData("(and (forall ((i (_ BitVec 8))) (= (select a i) #x00)) (distinct (select a x) #x00))", false)]
    [InlineData("(not (= (forall ((i (_ BitVec 8))) (= (select a i) #x00)) (forall ((j (_ BitVec 8))) (= (select a j) #x00))))", false)]
    [InlineData("(and (not (forall ((i (_ BitVec 8))) (distinct i #x07))) (not (forall ((i (_ BitVec 8))) (distinct i #x08))))", true)]
    [InlineData("(let ((q (forall ((i (_ BitVec 8))) (= i x)))) (or (not q) (= y x)))", true)]
    public void QuantifiedRefutationsAllowIndependentCounterexamples(string formula, bool expected)
    {
        string query = Arrays + "(assert " + formula + ")";
        Assert.Equal(expected, Reference(query));
        Assert.Throws<CertificateException>(() => FormulaReader.Parse(query));
        BooleanCircuit circuit = FormulaReader.Parse(query, forRefutation: true);
        QueryProof proof = Solve(circuit);
        Assert.Equal(expected, proof.Assignment != null);
        if (!expected)
        {
            ResolutionChecker.Check(circuit, false, proof);
        }
    }

    [Theory]
    [InlineData("(= (select a true) x)")]
    [InlineData("(= (select (ite #b1 a b) x) y)")]
    [InlineData("(= (select (ite false a x) y) x)")]
    [InlineData("(= (select (ite true a ((as const (Array Bool (_ BitVec 8))) x)) x) x)")]
    [InlineData("(= (select (ite true a ((as const (Array (_ BitVec 8) Bool)) false)) x) x)")]
    [InlineData("(= (ite (= x y) a b) a)")]
    [InlineData("(= (store a x y) b)")]
    [InlineData("(= (f x) x)")]
    [InlineData("(= (f x x) x)")]
    [InlineData("(= (select (g y) x) (g x))")]
    [InlineData("(= (select (store a x true) y) x)")]
    [InlineData("(forall ((i (_ BitVec 8))) (forall ((j (_ BitVec 8))) (= i j)))")]
    [InlineData("(forall ((i (_ BitVec 8))) i)")]
    [InlineData("(forall ((i (_ BitVec 8)) (j (_ BitVec 8))) (= i j))")]
    public void RejectsIllTypedAndOutOfScopeTerms(string formula) =>
        Assert.Throws<CertificateException>(() => FormulaReader.Parse(Arrays + "(assert " + formula + ")", forRefutation: true));

    [Fact]
    public void SignedComparisonsPreserveWrappingAndWidening()
    {
        const string declarations = """
            (declare-fun x () (_ BitVec 3))
            (declare-fun y () (_ BitVec 3))
            (declare-fun z () (_ BitVec 3))
            """;
        for (int x = -4; x < 4; x++)
        {
            for (int y = -4; y < 4; y++)
            {
                for (int z = -4; z < 4; z++)
                {
                    string pins = $"(= x (_ bv{x & 7} 3)) (= y (_ bv{y & 7} 3)) (= z (_ bv{z & 7} 3))";
                    string Test(bool answer, string predicate) => answer ? predicate : "(not " + predicate + ")";
                    int wrap = ((x + y + 4) & 7) - 4;
                    int choice = x < y ? x : y;
                    string[] facts =
                    [
                        Test(wrap < z, "(bvslt (bvadd x y) z)"),
                        Test(z <= wrap, "(bvsle z (bvadd x y))"),
                        Test(wrap == z, "(= (bvadd x y) z)"),
                        Test((x - z & 7) == (y - z & 7), "(= (bvsub x z) (bvsub y z))"),
                        Test((x + y + z & 7) == (y + z - x & 7), "(= (bvadd x y z) (bvsub (bvadd y z) x))"),
                        Test((x + x + y & 7) != (x + z + y & 7), "(distinct (bvadd x x y) (bvadd x z y))"),
                        Test(x + y <= z, "(bvsle (bvadd ((_ sign_extend 2) x) ((_ sign_extend 2) y)) ((_ sign_extend 2) z))"),
                        Test(choice + y >= z, "(bvsge (bvadd (ite (bvslt x y) ((_ sign_extend 2) x) ((_ sign_extend 2) y)) ((_ sign_extend 2) y)) ((_ sign_extend 2) z))"),
                        "(= (bvadd (bvsub (bvsub x y) z) y z) x)"
                    ];
                    string conjunction = "(and " + string.Join(" ", facts) + ")";
                    Check(declarations + $"(assert (and {pins} {conjunction}))", true);
                    Check(declarations + $"(assert (and {pins} (not {conjunction})))", false);
                }
            }
        }
    }

    [Fact]
    public void SharedArrayBranchesAreReadOncePerIndex()
    {
        // A direct expansion would visit 2^60 branches at each index.
        const int Depth = 60;
        string chain = string.Concat(Enumerable.Range(0, Depth).Select(i =>
            $"(let ((s{i + 1} (ite (= x y) s{i} s{i}))) "));
        string input = Arrays + "(assert (let ((s0 (store a x #xab))) " + chain;
        string end = new(')', Depth + 2);
        Check(input + "(distinct (select s60 x) #xab)" + end, false);
        Check(input + "(distinct (select s60 x) (select s60 y))" + end, true);
    }

    private static bool Reference(string query)
    {
        using var context = new Context();
        using Solver solver = context.MkSolver();
        solver.Assert(context.ParseSMTLIB2String(query));
        Status answer = solver.Check();
        Assert.NotEqual(Status.UNKNOWN, answer);
        return answer == Status.SATISFIABLE;
    }

    private static QueryProof Solve(BooleanCircuit circuit) =>
        new ProofSearch(circuit.VariableCount, 5_000, default).Solve(circuit);

    private static void Check(string query, bool expected)
    {
        BooleanCircuit circuit = FormulaReader.Parse(query);
        QueryProof proof = Solve(circuit);
        Assert.True(expected == (proof.Assignment != null), query);
        ResolutionChecker.Check(circuit, expected, proof);
    }
}
