using System;
using System.Threading;
using Zephyr.CommandLine;
using Zephyr.ProofChecking;

namespace Zephyr.IntegrationTests;

public sealed class CertificateLayoutTests
{
    private const string Declarations = """
        (declare-fun x () (_ BitVec 4))
        (declare-fun y () (_ BitVec 4))
        """;

    // With a recovered low word, the two modular operations cancel
    // before the adder for the second operation is constructed.
    private const string Equality = "(= (bvadd ((_ extract 3 0) ((_ zero_extend 4) (bvsub x y))) y) x)";
    private static readonly EvidenceQuery s_domain = new("M", "source", true, Declarations + $"(assert {Equality})");
    private static readonly EvidenceQuery s_goal = new("M", "cil", false, Declarations + $"(assert (not {Equality}))");

    private static QueryProof Solve(FormulaReader reader) =>
        new ProofSearch(reader.Circuit.VariableCount, 5_000, default).Solve(reader.Circuit);

    private static QueryProof Prove(EvidenceQuery query, bool reuseLowWords)
    {
        var reader = FormulaReader.ReadQuery(query.Formula, default, forRefutation: !query.Domain, reuseLowWords);
        Assert.Equal(reuseLowWords, reader.ReusedLowWord);
        return Solve(reader);
    }

    private static int Check(string schema, EvidenceQuery[] queries, QueryProof[] proofs, CancellationToken token = default)
    {
        var evidence = new EvidenceQueries("digest", null, null, null, queries);
        byte[] bytes = new Certificate(schema, evidence.Digest, proofs).Serialize();
        Certificate certificate = Certificate.Parse(bytes);
        Assert.Equal(schema, certificate.Schema);
        return certificate.Check(evidence, token);
    }

    [Theory]
    [InlineData(Certificate.Format, false)]
    [InlineData(Certificate.Format, true)]
    [InlineData(Certificate.PackedFormat, false)]
    [InlineData(Certificate.PackedFormat, true)]
    public void ChecksAssignmentsAndRefutationsWithEitherNumbering(string schema, bool reuseLowWords)
    {
        EvidenceQuery prefix = new("M", "source", false, "(assert false)");
        QueryProof start = Solve(FormulaReader.ReadQuery(prefix.Formula, default, true, reuseLowWords));
        QueryProof domain = Prove(s_domain, reuseLowWords);
        QueryProof goal = Prove(s_goal, reuseLowWords);
        EvidenceQuery[] queries = [prefix, s_domain, s_goal];
        int steps = Check(schema, queries, [start, domain, goal]);
        Assert.Equal(start.Steps!.Length + goal.Steps!.Length, steps);

        // No partial successes or steps from the other layout count.
        Assert.Throws<CertificateException>(() =>
            Check(schema, queries, [start, domain, Prove(s_goal, !reuseLowWords)]));
        Assert.Throws<CertificateException>(() =>
            Check(schema, queries, [start, domain with { Assignment = "0" + domain.Assignment![1..] }, goal]));
        Assert.Throws<CertificateException>(() =>
            Check(schema, queries, [start, domain, goal with { Steps = [[0, int.MaxValue]] }]));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            Check(schema, queries, [start, domain, goal], new CancellationToken(canceled: true)));
    }

    [Fact]
    public void NeverChoosesLayoutsIndependentlyForDifferentQueries()
    {
        QueryProof original = Prove(s_domain, false);
        QueryProof projected = Prove(s_domain, true);
        Assert.True(original.Assignment!.Length > projected.Assignment!.Length);
        var error = Assert.Throws<CertificateException>(() =>
            Check(Certificate.Format, [s_domain, s_domain], [projected, original]));
        Assert.Contains("Obligation 2", error.Message);
        Assert.Contains("Obligation 1", error.Message);
        Assert.Throws<CertificateException>(() =>
            Check(Certificate.Format, [s_domain, s_domain], [original, projected]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuantifiedModelAndInstanceChecksUseTheSameLayout(bool reuseLowWords)
    {
        const string Universal = """
            (assert (forall ((i (_ BitVec 4)))
                (= (bvadd ((_ extract 3 0) (concat #xf (bvsub i #x3))) #x3) i)))
            """;
        var model = new DomainModel([], [""]);
        var challenge = FormulaReader.Challenge(Universal, model, default, reuseLowWords);
        Assert.Equal(reuseLowWords, challenge.ReusedLowWord);
        QueryProof proof = Solve(challenge) with { Model = model };

        string formula = Declarations + $"(assert (and {Equality} (forall ((i (_ BitVec 4))) (distinct i #x1))))";
        var reader = FormulaReader.Observe(formula, default, reuseLowWords);
        var instance = new Instance(0, "1000");
        reader.ObserveIndex(instance);
        Assert.Equal(reuseLowWords, reader.ReusedLowWord);
        QueryProof refutation = Solve(reader) with { Instances = [instance] };

        EvidenceQuery[] queries = [new("M", "source", true, Universal), new("M", "source", false, formula)];
        Assert.Equal(proof.Steps!.Length + refutation.Steps!.Length,
            Check(Certificate.ModelFormat, queries, [proof, refutation]));
        Assert.Throws<CertificateException>(() => Check(Certificate.ModelFormat, queries,
            [proof, refutation with { Instances = [new Instance(0, "0000")] }]));
    }
}
