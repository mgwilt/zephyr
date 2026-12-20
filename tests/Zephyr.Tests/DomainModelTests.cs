using System;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class DomainModelTests
{
    private const string All = """
        (declare-fun a () (Array (_ BitVec 2) Bool))
        (assert (forall ((i (_ BitVec 2))) (select a i)))
        """;

    [Fact]
    public void DecodesOnlyBinaryDigitsAndPreservesTheirOrder()
    {
        int[] literals = new int[4];
        char[] text = ['1', '0', '1', '1'];
        for (int digit = 0; digit <= char.MaxValue; digit++)
        {
            text[2] = (char)digit;
            Assert.Equal(digit is '0' or '1', ModelRules.Decode(text, literals));
            if (digit is '0' or '1')
            {
                Assert.Equal([1, -1, digit == '1' ? 1 : -1, 1], literals);
            }
        }

        Assert.True(ModelRules.Decode([], []));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1x00")]
    [InlineData("111")]
    [InlineData("0001000")]
    public void RejectsInvalidTableWidthsDigitsAndDuplicateKeys(string symbol) =>
        Reject(new DomainModel([symbol], [""]));

    [Fact]
    public void RequiresTheExactDeclaredInterface()
    {
        Reject(new DomainModel([], [""]));
        Reject(new DomainModel(["1", "1"], [""]));
        Reject(new DomainModel(["1"], ["", ""]));
        Reject(new DomainModel(["1"], []));
        Reject(new DomainModel(["1"], ["000"]));
        Reject(new DomainModel(["1"], ["0x"]));
        Reject(new DomainModel([null!], [""]));
        Reject(new DomainModel(["1"], [null!]));
        Reject(new DomainModel(null!, [""]));
        Reject(new DomainModel(["1"], null!));
        Assert.Throws<CertificateException>(() => FormulaReader.Challenge(
            "(declare-fun x () Bool) (assert (forall ((i (_ BitVec 2))) x))",
            new DomainModel(["11"], [""]), default));
    }

    [Fact]
    public void LimitsTheNumberOfGraphEntriesBeforeExpansion()
    {
        const string text = """
            (declare-fun f ((_ BitVec 32)) Bool)
            (assert (forall ((i (_ BitVec 32))) (f i)))
            """;
        var model = new DomainModel([new string('1', 1 + 1025 * 33)], [""]);
        var error = Assert.Throws<CertificateException>(() => FormulaReader.Challenge(text, model, default));
        Assert.Contains("limit", error.Message);
    }

    [Fact]
    public void RejectsInvalidPredicateAndTermReferences()
    {
        var reader = FormulaReader.Observe(All, default);
        foreach (Instance invalid in new Instance[]
        {
            null!, new(-1, "00"), new(1, "00"), new(0), new(0, "0"), new(0, "0X"), new(0, "00", 0),
            new(0, Term: -1), new(0, Term: int.MaxValue), new(0, Low: 0), new(0, Term: 0, Low: 1)
        })
        {
            Assert.Throws<CertificateException>(() => reader.ObserveIndex(invalid));
        }

        // No subexpression below the quantifier is a free position.
        Assert.Empty(reader.Positions);
        Assert.Throws<CertificateException>(() => reader.ObserveIndex(new Instance(0, Term: 0)));
        reader.ObserveIndex(new Instance(0, "10"));
    }

    [Fact]
    public void SamplesCanNeverStandInForDomainProofs()
    {
        const string Digest = "evidence";
        var evidence = new EvidenceQueries(Digest, null, null, null, [new("M", "source", true, All)]);
        DomainModel model = new(["1"], [""]);
        var invalid = new QueryProof[]
        {
            null!,
            new(null, null, model),
            new("1", null, model),
            new(null, [[0, 1]], model, [new(0, "00")]),
            new(null, [[0, 1]], Instances: [new(0, "00")]),
            new("1", null)
        };
        foreach (QueryProof proof in invalid)
        {
            var certificate = new Certificate(Certificate.ModelFormat, Digest, [proof]);
            Assert.Throws<CertificateException>(() => certificate.Check(evidence));
        }

        // Even a valid assignment to a finite relaxation is insufficient.
        var plain = new Certificate(Certificate.Format, Digest, [new("1", null)]);
        Assert.Throws<CertificateException>(() => plain.Check(evidence));
        var forged = new Certificate(Certificate.PackedFormat, Digest, [new(null, [[0, 1]], model)]);
        Assert.Throws<CertificateException>(() => forged.Check(evidence));
    }

    private static void Reject(DomainModel model) =>
        Assert.Throws<CertificateException>(() => FormulaReader.Challenge(All, model, default));
}
