using System;
using System.Linq;
using Zephyr.CommandLine;
using Zephyr.ProofChecking;

namespace Zephyr.IntegrationTests;

public sealed class QuantifiedCertificateTests
{
    [Fact]
    public void AllTwoBitBooleanTablesAgreeWithExhaustiveEvaluation()
    {
        const string Declaration = "(declare-fun a () (Array (_ BitVec 2) Bool))";
        for (int expected = 0; expected < 16; expected++)
        {
            string allowed = string.Join(" ", Enumerable.Range(0, 4).Where(i => (expected & 1 << i) != 0)
                .Select(i => $"(= i (_ bv{i} 2))"));
            string predicate = $"(forall ((i (_ BitVec 2))) (= (select a i) (or false {allowed})))";
            for (int actual = 0; actual < 16; actual++)
            {
                foreach (int fallback in new[] { 0, 1 })
                {
                    string symbol = fallback == 0 ? "0" : "1";
                    for (int i = 0; i < 4; i++)
                    {
                        if ((actual >> i & 1) != fallback)
                        {
                            symbol += Position(i) + (fallback == 0 ? "1" : "0");
                        }
                    }

                    string query = Declaration + "(assert " + predicate + ")";
                    CheckModel(query, new([symbol], [""]), valid: actual == expected);
                    for (int i = 0; i < 4; i++)
                    {
                        query = Declaration + "(assert (not " + predicate + "))";
                        CheckModel(query, new([symbol], [Position(i)]), valid: ((actual ^ expected) & 1 << i) != 0);
                    }
                }
            }
        }

        static string Position(int i) => i switch { 0 => "00", 1 => "10", 2 => "01", _ => "11" };
    }

    [Fact]
    public void ACounterexampleCanBeOutsideEverySample()
    {
        const string Query = "(assert (forall ((i (_ BitVec 64))) (distinct i #xfedcba9876543210)))";
        BooleanCircuit finite = FormulaReader.Parse(Query, forRefutation: true);
        Assert.NotNull(Solve(finite).Assignment);
        CheckModel(Query, new([], [""]), valid: false);
        Assert.Throws<CertificateException>(() => CertificateSearch.Find(Query, true, 5_000, default));
        QueryProof refutation = CertificateSearch.Find(Query, false, 5_000, default);
        Instance point = Assert.Single(refutation.Instances!);
        Assert.Equal(64, point.Index!.Length);
        CheckSerialized(Query, false, refutation);
    }

    [Theory]
    [InlineData("(forall ((i (_ BitVec 8))) (= (select (g i) i) #x07))")]
    [InlineData("(forall ((i (_ BitVec 8))) (and (= (f i true) #x07) (= (f i false) #x07)))")]
    [InlineData("(forall ((i (_ BitVec 8))) (= (select (store a #xff #x07) i) #x07))")]
    [InlineData("(let ((z #x07)) (forall ((i (_ BitVec 8))) (= (select (lambda ((j (_ BitVec 8))) z) i) (select a i))))")]
    [InlineData("(and (forall ((i (_ BitVec 8))) (or (= i #x03) (= (select a i) #x07))) (not (forall ((j (_ BitVec 8))) (= (select a j) #x07))))")]
    [InlineData("(and (not (forall ((i (_ BitVec 8))) (distinct i #x01))) (not (forall ((i (_ BitVec 8))) (distinct i #x02))))")]
    public void FindsAndIndependentlyChecksTotalInterpretations(string assertion)
    {
        const string Declarations = """
            (declare-fun a () (Array (_ BitVec 8) (_ BitVec 8)))
            (declare-fun f ((_ BitVec 8) Bool) (_ BitVec 8))
            (declare-fun g ((_ BitVec 8)) (Array (_ BitVec 8) (_ BitVec 8)))
            """;
        string query = Declarations + "(assert " + assertion + ")";
        QueryProof proof = CertificateSearch.Find(query, true, 5_000, default);
        Assert.NotNull(proof.Model);
        CheckSerialized(query, true, proof);
        Assert.Throws<CertificateException>(() => CertificateSearch.Find(query, false, 5_000, default));
    }

    [Fact]
    public void VerifiesHighAndLowCoordinatesFromTheArchivedFormula()
    {
        const string Query = """
            (declare-fun a () (Array (_ BitVec 32) (_ BitVec 8)))
            (declare-fun b () (Array (_ BitVec 32) (_ BitVec 8)))
            (declare-fun x () (_ BitVec 32))
            (declare-fun y () (_ BitVec 32))
            (assert (and
                (forall ((ij (_ BitVec 64)))
                    (distinct (select a ((_ extract 63 32) ij)) (select b ((_ extract 31 0) ij))))
                (= (select a x) (select b y))))
            """;
        QueryProof proof = CertificateSearch.Find(Query, false, 5_000, default);
        Assert.Contains(proof.Instances!, h => h.Term != null && h.Low != null);
        CheckSerialized(Query, false, proof);
    }

    private static void CheckModel(string query, DomainModel model, bool valid)
    {
        BooleanCircuit circuit = FormulaReader.Challenge(query, model, default).Circuit;
        QueryProof proof = Solve(circuit);
        Assert.Equal(valid, proof.Assignment == null);
        ResolutionChecker.Check(circuit, !valid, proof);
    }

    private static QueryProof Solve(BooleanCircuit circuit) =>
        new ProofSearch(circuit.VariableCount, 5_000, default).Solve(circuit);

    private static void CheckSerialized(string query, bool domain, QueryProof proof)
    {
        var evidence = new EvidenceQueries("digest", null, null, null, [new("M", "source", domain, query)]);
        byte[] bytes = new Certificate(Certificate.ModelFormat, evidence.Digest, [proof]).Serialize();
        var certificate = Certificate.Parse(bytes);
        Assert.Equal(Certificate.ModelFormat, certificate.Schema);
        Assert.True(certificate.Check(evidence) > 0);
    }
}
