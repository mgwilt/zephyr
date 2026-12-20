using System;
using System.Linq;
using System.Threading;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ContractRefinementTests
{
    private const string Identity = """
        static verified int F(int x)
            requires x >= 0;
            ensures result == x;
            => x;
        """;

    private static ZephyrCompilation Compile(string path, string methods) =>
        ZephyrCompilation.Create([SourceDocument.Parse(path, "using System; using Zephyr; using static Zephyr.Contract;\n" +
            "public static partial class Subject\n{\n" + methods + "\n}")]);

    private static VerificationResult Check(string before, string after, VerificationOptions? options = null) =>
        new ZephyrVerifier().Refine(Compile("reviewed.zcs", before), Compile("patch.zcs", after), options);

    private static VerificationResult Accept(string before, string after)
    {
        VerificationResult result = Check(before, after);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.All(result.Methods, method =>
        {
            Assert.True(method.Verified);
            Assert.Contains(method.Obligations, check => check.Layer == "reference");
            Assert.Contains(method.Obligations, check => check.Layer == "source");
            Assert.Contains(method.Obligations, check => check.Layer == "refinement");
        });
        return result;
    }

    private static VerificationDiagnostic Reject(string before, string after, string code)
    {
        VerificationResult result = Check(before, after);
        Assert.False(result.Success);
        VerificationDiagnostic issue = Assert.Single(result.Diagnostics);
        Assert.True(issue.Code == code, issue.ToString());
        Assert.Empty(result.VerifiedImage);
        Assert.Null(result.NativeObject);
        return issue;
    }

    [Fact]
    public void KeepTheTypeSpellingOfAnExportedPredicate()
    {
        const string Rule = "public static refinement Positive(int value) => value > 0;";
        string helper = Rule.Replace("refinement", "model bool");
        Reject(Rule, helper, "ZPH3005");
        Accept(helper, Rule);
        Accept(Rule, Rule.Replace("value > 0", "value >= 1"));
        Reject(Rule, Rule.Replace("value > 0", "value >= 0"), "ZPH3004");
    }

    [Fact]
    public void RejectsTightenedNamedBoundsAndWeakenedReturns()
    {
        const string Rules = """
            static refinement Max(int value, int cap) => value <= cap;
            static refinement Below(int value, int cap) => value < cap;
            """;
        const string Method = "static verified Max<cap> Pick(int cap, Max<cap> selected) => selected;";
        string reviewed = Rules + Method;
        Reject(reviewed, Rules + Method.Replace("Max<cap> selected", "Below<cap> selected"), "ZPH3003");
        Reject(reviewed, Rules + Method.Replace("Max<cap> Pick", "int Pick"), "ZPH3004");
        Accept(reviewed, Rules + Method.Replace("Max<cap> selected", "int selected")
            .Replace("=> selected", "=> Math.Min(selected, cap)"));
    }

    [Fact]
    public void ExceptionalOutcomesDependOnlyOnThePromisesForTheirExactType()
    {
        const string Method = """
            static verified int Record(Span<int> output, int n)
                requires output.Length > 0;
                modifies output;
                throws ArgumentException when n < 0;
                throws InvalidOperationException when n == 0;
                ensures on throw (ArgumentException) output[0] < 0;
                ensures on throw (InvalidOperationException) output[0] == -1;
                ensures output[0] == -1;
            {
                output[0] = -1;
                if (n < 0) throw new ArgumentException();
                if (n == 0) throw new InvalidOperationException();
                return n;
            }
            """;
        string stronger = Method.Replace("output[0] < 0", "output[0] == -1");
        Accept(Method, stronger);
        VerificationDiagnostic weaker = Reject(stronger, Method, "ZPH3004");
        Assert.Contains("ArgumentException", weaker.Message);
        Assert.NotEqual("0", weaker.Counterexample!["n"]);
        Reject(Method, Method.Replace("ensures on throw (ArgumentException) output[0] < 0;", ""), "ZPH3004");
    }

    [Fact]
    public void ReducedPermissionsCanImplyExceptionalGuarantees()
    {
        const string Method = """
            static verified void Record(Span<int> data, bool reject)
                requires data.Length >= 2;
                modifies data;
                throws ArgumentException when reject;
                ensures on throw (ArgumentException) data[1] == old(data[1]);
            {
                data[0] = 1;
                if (reject) throw new ArgumentException();
            }
            """;
        string without = Method.Replace("ensures on throw (ArgumentException) data[1] == old(data[1]);", "");
        Reject(Method, without, "ZPH3004");
        Accept(Method, without.Replace("modifies data;", "modifies data[..1];"));
    }

    [Fact]
    public void GuaranteesApplyEvenIfTodayBothImplementationsAreIdentical()
    {
        string weak = Identity.Replace("result == x", "result >= 0");
        VerificationDiagnostic issue = Reject(Identity, weak, "ZPH3004");
        Assert.NotEqual(issue.Counterexample!["x"], issue.Counterexample["$allowedResult"]);
        Assert.Equal("patch.zcs", issue.Location.Path);
        Assert.Equal("reviewed.zcs", issue.Related!.Path);
        Assert.Equal("clauses", issue.ContractChange!.Kind);
        Assert.Single(Accept(weak, Identity).Methods);
        Assert.Null(Accept(Identity, Identity).Methods[0].ReviewedChange);
    }

    [Fact]
    public void AllowsAStrongerContractWithDifferentBehaviorAndALargerDomain()
    {
        const string reviewed = "static verified int F(int x) requires x > 0; ensures result >= 0; => x;";
        const string candidate = "[Total, NoAlloc, Pure] static verified int F(int x) ensures result == 0; => 0;";
        Assert.NotNull(Accept(reviewed, candidate).Methods[0].ReviewedChange);
        Assert.Equal("0", Reject(Identity, Identity.Replace("x >= 0", "x > 0"), "ZPH3003").Counterexample!["x"]);
    }

    [Fact]
    public void ConsidersBindingsAndTheReviewedInputDomain()
    {
        const string before = "const int Cap = 100; static verified int F(int x) requires x <= Cap; => x;";
        Assert.Equal("binding", Reject(before, before.Replace("100", "99"), "ZPH3003").ContractChange!.Kind);
        Assert.Equal("binding", Accept(before, before.Replace("100", "101")).Methods[0].ReviewedChange!.Kind);
        const string model = "static model int M(int x) requires x >= 0; => x;";
        Accept(model, "static model int M(int x) => Math.Max(x, 0);");
        VerificationDiagnostic failure = Reject(model, model.Replace("=> x", "=> 0"), "ZPH3004");
        Assert.NotEqual(failure.Counterexample!["$reviewed"], failure.Counterexample["$candidate"]);
    }

    [Fact]
    public void ResolvesModelsInTheCorrectCompilation()
    {
        const string source = """
            static model bool Valid(int n) => n >= 0;
            static verified bool Admit(int n) ensures result == Valid(n); => Valid(n);
            """;
        Accept(source, source.Replace("n >= 0", "0 <= n"));
        VerificationResult failed = Check(source, source.Replace("n >= 0", "n > 0"));
        Assert.Equal(2, failed.Diagnostics.Length);
        Assert.All(failed.Diagnostics, e => Assert.Equal("ZPH3004", e.Code));
        Assert.Equal("binding", failed.Methods[1].ReviewedChange!.Kind);
    }

    [Theory]
    [InlineData("NoAlloc")]
    [InlineData("NoThrow")]
    [InlineData("Pure")]
    [InlineData("CheckedEntryPoint")]
    [InlineData("Total")]
    public void PreservesNamedEffects(string attribute) =>
        Reject($"[{attribute}] private {Identity}", "private " + Identity, "ZPH3005");

    [Fact]
    public void PreservesEnumsAndSignatures()
    {
        const string source = "public enum Kind : byte { A = 1 } static verified Kind F(Kind k) => k;";
        Reject(source, source.Replace("byte", "int"), "ZPH3005");
        Reject(source, source.Replace("1", "2"), "ZPH3005");
        Reject(Identity, "public " + Identity, "ZPH3001");
        Reject(Identity, Identity + " static verified int G() => 0;", "ZPH3001");
    }

    [Fact]
    public void ComparesTheUnionOfThrowConditionsByType()
    {
        const string source = """
            static verified int F(int x)
                throws ArgumentException when x <= 0;
                ensures result == x;
            {
                if (x <= 0) throw new ArgumentException();
                return x;
            }
            """;
        Accept(source, source.Replace("when x <= 0;", "when x < 0; throws ArgumentException when x == 0;"));
        Reject(source, source.Replace("ArgumentException", "InvalidOperationException"), "ZPH3006");
        Assert.Equal("0", Reject(source, source.Replace("x <= 0", "x < 0"), "ZPH3006").Counterexample!["x"]);
    }

    [Fact]
    public void MergesAdjacentWriteSetsButRejectsGaps()
    {
        const string before = """
            static verified void F(Span<int> data)
                requires data.Length >= 3;
                modifies data[..1];
                modifies data[1..3];
                ensures data[0] == 42;
            { data[0] = 42; }
            """;
        const string after = """
            static verified void F(Span<int> data)
                requires data.Length >= 3;
                modifies data[..3];
                ensures data[0] == 42;
            { data[0] = 42; }
            """;
        Accept(before, after);
        Accept(after, after.Replace("..3", "..1"));
        Reject(before.Replace("1..3", "2..3"), after, "ZPH3007");
        Reject(after, after.Replace("data[..3]", "data"), "ZPH3007");
        Reject(after, after.Replace("ensures data[0] == 42;", ""), "ZPH3004");
    }

    [Fact]
    public void UsesOriginalMemoryAndTheImplicitFrameOfANarrowerWriteSet()
    {
        const string broad = """
            static verified void F(Span<int> data)
                requires data.Length >= 2;
                modifies data;
                ensures data[0] == old(data[1]);
                ensures data[1] == old(data[1]);
            { data[0] = data[1]; }
            """;
        string reduced = broad.Replace("modifies data;", "modifies data[..1];").Replace("ensures data[1] == old(data[1]);", "");
        Accept(broad, reduced);
        Reject(broad, reduced.Replace("data[..1]", "data"), "ZPH3004");
    }

    [Fact]
    public void ExclusiveCannotExcludePreviouslyLegalAliasing()
    {
        const string unrestricted = "static verified void F(Span<int> a, Span<int> b) modifies a; { }";
        const string separated = "static verified void F(exclusive Span<int> a, Span<int> b) { }";
        Reject(unrestricted, separated, "ZPH3003");
        Accept(separated, unrestricted);
        Accept(unrestricted.Replace("modifies a", "requires Disjoint(a, b); modifies a"), separated);
    }

    [Fact]
    public void BorrowUsesBothAddressAndLength()
    {
        const string view = """
            static verified Span<int> F(Span<int> a)
                requires a.Length >= 2;
                borrows a[..1];
                => a[..1];
            """;
        Accept(view, view.Replace("a[..1]", "a.Slice(0, 1)"));
        Reject(view, view.Replace("a[..1]", "a[1..2]"), "ZPH3007");
        Reject(view, view.Replace("a[..1]", "a[..2]"), "ZPH3007");
    }

    [Fact]
    public void RefusesBrokenImplementationsAndNeverReturnsAnArtifactOnFailure()
    {
        string broken = Identity.Replace("=> x;", "=> 0;");
        Assert.Equal("reviewed.zcs", Reject(broken, Identity, "ZPH2001").Location.Path);
        Assert.Equal("patch.zcs", Reject(Identity, broken, "ZPH2001").Location.Path);
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        Assert.NotNull(Check(Identity, Identity, options).NativeObject);
        VerificationResult rejected = Check(Identity, Identity.Replace("result == x", "result >= 0"), options);
        Assert.Equal("ZPH3004", Assert.Single(rejected.Diagnostics).Code);
        Assert.False(Assert.Single(rejected.Methods).Verified);
        Assert.Empty(rejected.VerifiedImage);
        Assert.Null(rejected.NativeObject);
    }

    [Fact]
    public void DependencyRefinementCanMergeButCannotSplitInputClasses()
    {
        const string policy = """
            [Total, Pure]
            static verified int Code(int kind, int id)
                depends on kind;
                => 0;
            """;
        string narrow = policy.Replace("on kind;", "on (kind & 3);");
        string wide = policy.Replace("on kind;", "on (kind, id);");
        string none = policy.Replace("depends on kind;", "");
        Assert.True(Check(none, policy).Success);
        Accept(policy, narrow);
        Accept(wide, policy);
        Accept(policy, policy.Replace("on kind;", "on ~kind;"));
        var error = Reject(policy, wide, "ZPH3009");
        Assert.Equal("patch.zcs", error.Location.Path);
        Assert.Equal("reviewed.zcs", error.Related!.Path);
        var inputs = error.Counterexample!;
        Assert.Equal(inputs["kind"], inputs["$other.kind"]);
        Assert.NotEqual(inputs["id"], inputs["$other.id"]);
        Reject(narrow, policy, "ZPH3009");
        Reject(policy, none, "ZPH3009");
    }

    [Fact]
    public void CompareObservationsOnTheOriginalInputDomain()
    {
        const string before = """
            [Total, Pure]
            static verified byte Code(ReadOnlySpan<byte> frame)
                requires frame.Length == 2;
                requires frame[0] == frame[1];
                depends on frame[0];
                => 0;
            """;
        const string after = """
            [Total, Pure]
            static verified byte Code(ReadOnlySpan<byte> frame)
                requires frame.Length >= 2;
                depends on frame[1];
                => 0;
            """;
        Accept(before, after);
        Reject(before.Replace("requires frame[0] == frame[1];", ""), after, "ZPH3009");
        Reject(after, before, "ZPH3003");
    }

    [Fact]
    public void HonorsCancellation()
    {
        ZephyrCompilation input = Compile("same.zcs", Identity);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            new ZephyrVerifier().Refine(input, input, cancellationToken: new CancellationToken(canceled: true)));
    }
}
