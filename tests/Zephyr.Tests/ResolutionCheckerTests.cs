using System;
using System.Text.Json;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class ResolutionCheckerTests
{
    private static BooleanCircuit Contradiction()
    {
        var circuit = new BooleanCircuit(default);
        int x = circuit.Variable();
        circuit.Assert(x);
        circuit.Assert(-x);
        return circuit;
    }

    [Fact]
    public void ChecksEveryHintBeforeMakingTheClauseAvailable()
    {
        ResolutionChecker.Check(Contradiction(), false, new(null, [[2, 0, 2], [0, 4, 3]]));
        ResolutionChecker.Check(Contradiction(), false, new(null, [[0, 2, 3]]));
        Reject();
        Reject([0]);
        Reject([0, 1]);
        Reject([0, 2, 2]);
        Reject([0, 2, 3, 1]);
        Reject([0, 2, 3], [0, 2, 3]);
        Reject([2, 0, 2]);
        Reject([2, 2, 0, 2], [0, 2, 3]);
        Reject([2, -2, 0, 2], [0, 2, 3]);
        Reject([2, 0, 4], [0, 2, 3]);
        Reject([2, 0, 3], [0, 2, 3]);
        Reject([2, 0, -1], [0, 2, 3]);
        Reject([3, 0, 2], [0, 2, 3]);
        Reject([int.MinValue, 0, 2], [0, 2, 3]);
        Reject([0, 0, 3]);
        Reject([0, 2, 4]);
        Reject([0, 2, int.MaxValue]);
        Reject([null!]);

        static void Reject(params int[][] proof) =>
            Assert.Throws<CertificateException>(() => ResolutionChecker.Check(Contradiction(), false, new(null, proof)));
    }

    [Fact]
    public void AFormulaWithAModelCannotUseThatModelAsARefutation()
    {
        BooleanCircuit formula = FormulaReader.Parse("(declare-fun x () Bool) (assert x)");
        var valid = new QueryProof("11", null);
        ResolutionChecker.Check(formula, true, valid);
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, false, valid));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, false, new(null, [[0, 1, 2]])));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, new("11", [[0, 1, 2]])));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, new("01", null)));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, new("10", null)));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, new("12", null)));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, new("1", null)));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, true, null!));
        Assert.Throws<CertificateException>(() => ResolutionChecker.Check(formula, false, null!));
        Assert.Throws<OperationCanceledException>(() => ResolutionChecker.Check(formula, true, valid, new CancellationToken(true)));
    }

    [Fact]
    public void RejectsUnsupportedEnvelopesBeforeUsingTheirContents()
    {
        Assert.Throws<CertificateException>(() => EvidenceQueries.Parse("{}"u8.ToArray()));
        Assert.Throws<CertificateException>(() => EvidenceQueries.Parse(
            """{"schema":"zephyr.evidence/v2","settings":{},"methods":[]}"""u8.ToArray()));
        Assert.Throws<CertificateException>(() => EvidenceQueries.Parse(
            """{"schema":"zephyr.evidence/v2","settings":{},"methods":[{"method":"A","verified":true,"obligations":[]}]}"""u8.ToArray()));
        Assert.Throws<JsonException>(() => EvidenceQueries.Parse("""{"schema":"v1","schema":"v2"}"""u8.ToArray()));
        Assert.Throws<JsonException>(() => EvidenceQueries.Parse("""{"schema":"\ud800"}"""u8.ToArray()));
        Assert.Throws<JsonException>(() => Certificate.Parse("""{"schema":"\ud800","evidenceSha256":"","proofs":[]}"""u8));
        Assert.Throws<JsonException>(() => Certificate.Parse("""{"schema":"v1","schema":"v2"}"""u8));
        Assert.Throws<JsonException>(() => Certificate.Parse("""{"schema":"v1","evidenceSha256":"","proofs":[],"extra":1}"""u8));
        Assert.Throws<JsonException>(() => Certificate.Parse("""{"schema":"v1"}"""u8));
    }
}
