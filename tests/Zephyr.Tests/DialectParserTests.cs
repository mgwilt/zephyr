using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class DialectParserTests : VerificationTest
{
    [Fact]
    public void ExpandsKeywordsAfterRangeOperatorsAndPreservesQualifiedNames()
    {
        Pass("""
            static verified int F(ReadOnlySpan<byte> data)
                ensures data[..result].Length == data[..old(data.Length)].Length;
                => data.Length;
            """, dialect: true);
        SourceDocument doc = SourceDocument.Parse("sample.zcs",
            "class C { static verified int F(int x) ensures result == Name.result && Name.iteration() == Name.old(x); => x; }");
        Assert.Contains("Name.result && Name.iteration() == Name.old(x)", doc.Tree.ToString());
    }

    [Fact]
    public void SwitchArmsStayInsideTheHeader()
    {
        Pass("""
            static verified int Classify(int retries, bool approved)
                requires retries >= 0;
                ensures result == retries switch
                {
                    0 => 0,
                    _ => approved switch { true => 1, false => -1 }
                };
                => retries == 0 ? 0 : approved ? 1 : -1;
            """, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void ContextualKeywordsRemainAvailableAsLocalNames()
    {
        Pass("""
            static verified int Add(int model, int requires)
                requires requires == 1;
                ensures result == model + 1;
            {
                int assert = model;
                assert++;
                int invariant;
                invariant = assert;
                int decreases = 0;
                decreases += invariant;
                return decreases;
            }
            """, dialect: true);
    }

    [Fact]
    public void PreservesOrdinaryCSharpIncludingAttributeAndTypeNames()
    {
        const string Text = """
            using model = System.Int32;
            using System;
            static class Host
            {
                const int verified = 42;
                static int ghost(int x) => x;
                static void Assign(dynamic ghost) { ghost.Value = 4; }
                [Obsolete(nameof(verified))]
                static model Get() => verified;
                static int Compute(int exclusive) => Get() + exclusive;
            }
            """;
        SourceDocument doc = SourceDocument.Parse("Host.zcs", Text);
        Assert.Equal(Text, doc.Tree.ToString());
        Assert.Empty(doc.Tree.GetDiagnostics());
    }

    [Theory]
    [InlineData("verified verified")]
    [InlineData("model model")]
    [InlineData("model verified")]
    public void PreservesDuplicateModifierErrors(string modifiers)
    {
        VerificationResult result = Check($"static {modifiers} int F(int x) => x;", dialect: true);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "CS0579");
    }

    [Theory]
    [InlineData("ensures result == x switch { 1 => 2, _ => x };")]
    [InlineData("ensures result == x switch { 1 => 2, _ => x }")]
    public void MapsAContractWitnessBackToTheOriginalSwitch(string clause)
    {
        string input = $"static class C\n{{\n    static verified int F(int x)\n        {clause}\n        => x;\n}}";
        SourceDocument doc = SourceDocument.Parse("test.zcs", input);
        VerificationResult result = new ZephyrVerifier().Verify(ZephyrCompilation.Create([doc]));
        VerificationDiagnostic error = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH2001", error.Code);
        Assert.Equal("1", error.Counterexample!["x"]);
        Assert.Equal(4, error.Related!.Line);
        Assert.Equal(17, error.Related.Column); // First character of the postcondition expression.
        int original = input.IndexOf("switch", StringComparison.Ordinal);
        Assert.Equal(doc.Text.Lines.GetLinePosition(original), doc.GetPosition(doc.GetGeneratedOffset(original)));
    }

    [Theory]
    [InlineData("requires ; => 1;")]
    [InlineData("ensures result == x switch { _ => 1; => 1;")]
    [InlineData("throws Exception when ; => 1;")]
    public void MalformedHeaderNeverErasesARequirement(string suffix)
    {
        VerificationResult result = Check($"static verified int F(int x) {suffix}", dialect: true);
        Assert.False(result.Success);
        Assert.NotEmpty(result.Diagnostics);
    }
}
