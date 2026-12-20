using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LemmaTests : VerificationTest
{
    private const string Grant = """
        [Total, NoAlloc, Pure]
        public static verified int Grant(int available)
            requires available >= 0;
            ensures result == available;
        {
            ProveBound(available);
            return available;
        }
        """;

    private const string Proof = """

        private static lemma void ProveBound(int available)
            requires available >= 0;
            ensures available / 2 <= available;
        {
            assert available / 2 <= available;
        }
        """;

    private const string Policy = Grant + Proof;

    private static string Plain => Grant.Replace("ProveBound(available);", "");

    private static ZephyrCompilation Compile(string members) => ZephyrCompilation.Create([SourceDocument.Parse(
        "policy.zcs", "using Zephyr; public static class Subject {\n" + members + "\n}")]);

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void TheCallVanishesFromManagedAndNativeCode(NativeTarget target)
    {
        var options = new VerificationOptions { NativeTarget = target, NativeLibraryName = "policy", IncludeQueries = true };
        VerificationResult before = Pass(Plain, dialect: true, options);
        VerificationResult after = Pass(Policy, dialect: true, options);
        Assert.True(ContractLock.Create(before).Enforce(after).Success);
        Assert.Single(ContractLock.Create(after).Methods);
        Assert.Equal(before.Methods[0].CilSha256, after.Methods[0].CilSha256);
        Assert.NotNull(after.Methods[0].CilSha256);
        Assert.Equal(before.NativeObject!.Sha256, after.NativeObject!.Sha256);
        Assert.Equal(before.NativeObject.Header, after.NativeObject.Header);
        Assert.Equal(before.NativeObject.ManagedBindings, after.NativeObject.ManagedBindings);
        MethodVerification proof = after.Methods[1];
        Assert.True(proof.IsLemma);
        Assert.Contains(proof.Method, after.Methods[0].Dependencies);
        Assert.Null(proof.CilSha256);
        Assert.Null(proof.Arm64Sha256);
        Assert.Null(proof.X64Sha256);
        Assert.Contains(proof.Obligations, o => o.Kind == "ZPH2001");
        Assert.All(proof.Obligations, o =>
        {
            Assert.Equal("lemma", o.Layer);
            Assert.NotEmpty(o.Query!);
        });
    }

    [Fact]
    public void ReviewAndBehaviorComparisonAllowAProofRefactorInEitherDirection()
    {
        var verifier = new ZephyrVerifier();
        ZephyrCompilation first = Compile(Plain);
        ZephyrCompilation second = Compile(Policy);
        Assert.True(verifier.Refine(first, second).Success);
        Assert.True(verifier.Refine(second, first).Success);
        VerificationResult result = verifier.Compare(first, second);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Contains(result.Methods, m => m.IsLemma);
        Assert.Contains(result.Methods[1].Method, result.Methods[0].Dependencies);
        Assert.True(verifier.Compare(second, first).Success);
        Assert.False(verifier.Compare(second, Compile(Policy.Replace("return available;", "return 0;"))).Success);
    }

    [Fact]
    public void AProofCannotReplaceAnExecutableObligation()
    {
        const string before = "private static verified void Check() ensures true; { }";
        const string after = "private static lemma void Check() ensures true; { }";
        ContractLock review = ContractLock.Create(Pass(Plain + before, dialect: true));
        var changed = review.Enforce(Pass(Plain + after, dialect: true));
        Assert.Contains(changed.Diagnostics, d => d.ContractChange?.Kind == "removed");
        Fail("ZPH1000", after, dialect: true);
    }

    [Fact]
    public void RejectedDependenciesInvalidateCachedCallersAndTheirArtifacts()
    {
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        var session = new VerificationSession();
        VerificationResult baseline = session.Verify(Compile(Policy), options);
        Assert.True(baseline.Success);
        var review = ContractLock.Create(baseline);
        VerificationResult changed = session.Verify(Compile(Policy.Replace("assert available / 2 <= available;", "assert true;")), options, review);
        Assert.True(changed.Success);
        Assert.True(changed.Methods[0].Reused);
        Assert.False(changed.Methods[1].Reused);
        Assert.Equal(baseline.NativeObject!.Sha256, changed.NativeObject!.Sha256);

        VerificationResult failed = session.Verify(Compile(Policy.Replace("assert available / 2 <= available;", "assert false;")), options, review);
        Assert.False(failed.Success);
        Assert.Contains(failed.Diagnostics, d => d.Code == "ZPH2008");
        Assert.Contains(failed.Diagnostics, d => d.Code == "ZPH1008");
        Assert.Null(failed.NativeObject);
        Assert.Empty(failed.VerifiedImage);
        Assert.All(failed.Methods, m => Assert.False(m.Verified || m.Reused));

        VerificationResult stricter = session.Verify(Compile(Policy.Replace("void ProveBound(int available)\n    requires available >= 0",
            "void ProveBound(int available)\n    requires available > 0")), options, review);
        Assert.Contains(stricter.Diagnostics, d => d.Code == "ZPH2002");
        Assert.DoesNotContain(stricter.Diagnostics, d => d.Code == "ZPH3001");
    }

    [Fact]
    public void AFalseLemmaCannotDischargeTheCallersContract()
    {
        var result = Check(Policy.Replace("ensures available / 2 <= available;", "ensures false;")
            .Replace("return available;", "return 1;"), dialect: true, new() { CheckIntermediateLanguage = true });
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH2001" && d.Method == result.Methods[1].Method);
        Assert.All(result.Methods, m => Assert.False(m.Verified));
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void ProvesRecursiveCallsOnlyUnderAStrictlyDecreasingMeasure()
    {
        const string recursion = """
            private static lemma void Bound(int n)
                requires n >= 0;
                ensures n >= 0;
                decreases n;
            {
                if (n > 0) Bound(n - 1);
            }
            static verified void Check() { Bound(3); }
            """;
        var pass = Pass(recursion, dialect: true, new() { CheckIntermediateLanguage = true });
        Assert.Contains(pass.Methods[0].Obligations, o => o.Kind == "ZPH2010");
        Fail("ZPH1011", recursion.Replace("decreases n;", ""), dialect: true);
        Fail("ZPH2010", recursion.Replace("Bound(n - 1)", "Bound(n)"), dialect: true);
        Fail("ZPH2002", recursion.Replace("n > 0", "n >= 0"), dialect: true);
        Fail("ZPH1011", """
            private static lemma void A() ensures false; { B(); }
            private static lemma void B() ensures false; { A(); }
            static verified int Zero() ensures result == 1; { A(); return 0; }
            """, dialect: true);
    }

    [Fact]
    public void LemmaArgumentsAreProofExpressions()
    {
        Pass("""
            private static lemma void Same(int x, int y) requires x == y; ensures x == y; { }
            private static lemma void Fits(long n) requires n >= 0; ensures n >= 0; { }
            static verified void Check(ReadOnlySpan<byte> data)
                requires data.Length != 0;
            {
                ghost var first = data[0];
                prove Same(first, old(data[0]));
                prove Fits(Sum(data));
                foreach (byte item in data)
                {
                    prove Fits(iteration());
                }
            }
            """, dialect: true);
        VerificationDiagnostic error = Fail("ZPH2002",
            Grant.Replace("ProveBound(available);", "ghost var debt = -available; ProveBound(debt);") + Proof, dialect: true);
        Assert.True(int.Parse(error.Counterexample!["$ghost.debt"]) < 0);
    }

    [Fact]
    public void CannotConfusePreAndPostWriteStoresThroughTwoParameters()
    {
        const string source = """
            private static lemma void Aliased(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
                requires a.Length == 1 && b.Length == 1;
                ensures Disjoint(a, b) || a[0] == b[0];
            { }
            static verified void Check(Span<int> data)
                requires data.Length == 2;
                modifies data;
            {
                ghost var saved = data[..1];
                data[0] = 7;
                prove Aliased(saved, data[1..]);
            }
            """;
        Pass(source, dialect: true);
        Pass(source.Replace("data[1..]", "old(data[..1])"), dialect: true);
        Fail("ZPH1014", source.Replace("data[1..]", "data[..1]"), dialect: true);
    }

    [Theory]
    [InlineData("public static lemma void A() ensures true; { }", "ZPH1014")]
    [InlineData("private static lemma void A() { }", "ZPH1014")]
    [InlineData("private static lemma void A(Span<int> data) modifies data; ensures true; { }", "ZPH1014")]
    [InlineData("private static lemma void A(exclusive Span<int> data) ensures true; { }", "ZPH1014")]
    [InlineData("private static lemma void A(int n) throws Exception when n < 0; ensures true; { }", "ZPH1014")]
    [InlineData("private static lemma void A(Span<int> x) requires x.Length > 0; ensures true; { x[0] = 2; }", "ZPH2011")]
    [InlineData("private static lemma void A() ensures true; { int[] data = new int[1]; }", "ZPH2007")]
    [InlineData("private static lemma void A() ensures true; { while (true) { } }", "ZPH2010")]
    [InlineData("[Verified, Lemma] static void A() { Ensures(true); }", "ZPH1014")]
    [InlineData("[System.Diagnostics.Conditional(\"DEBUG\")] static lemma void A() ensures true; { }", "ZPH1014")]
    [InlineData("[Verified, Lemma, System.Diagnostics.Conditional(\"DEBUG\")] static void A() { Ensures(true); }", "ZPH1014")]
    [InlineData("[Verified, System.Diagnostics.Conditional(\"DEBUG\")] static void A() { }", "ZPH1002")]
    public void RejectsInvalidProofProcedures(string declaration, string code) =>
        Fail(code, Plain + "\n" + declaration, dialect: true);

    [Theory]
    [InlineData("available++", "ZPH1002")]
    [InlineData("available = 1", "ZPH1002")]
    [InlineData("1 / available", "ZPH2004")]
    [InlineData("checked(available + 1)", "ZPH2003")]
    [InlineData("Grant(available)", "ZPH1012")]
    [InlineData("Result<int>()", "ZPH1003")]
    public void RejectsEffectsAndInvalidExpressionsEvenThoughCallsAreErased(string argument, string code) =>
        Fail(code, Grant.Replace("ProveBound(available)", $"ProveBound({argument})") + Proof, dialect: true);

    [Fact]
    public void ProveRejectsAnOrdinaryOverloadAndKeepsTheConditionalGuard()
    {
        const string source = """
            private static lemma void F(long x) requires x > 0; ensures x > 0; { }
            static verified void Check(int n) { if (n > 0) prove F(n); else return; }
            """;
        Pass(source, dialect: true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH1014", source + "\nstatic verified void F(int x) { }", dialect: true);
        Fail("ZPH1014", source.Replace("if (n > 0) prove F(n); else return;", "return; Prove();"), dialect: true);
        Fail("ZPH2002", source.Replace("n > 0", "n >= 0"), dialect: true);
    }

    [Fact]
    public void AllowsAnExplicitCSharpDeclarationAndRejectsUnverifiedCallers()
    {
        const string source = """
            [Verified, Lemma, System.Diagnostics.Conditional("ZEPHYR_SPECIFICATIONS_ONLY")]
            private static void Nonnegative(int n) { Requires(n >= 0); Ensures(n >= 0); }
            [Verified] static void Run() { Nonnegative(42); }
            """;
        Pass(source, options: new() { CheckIntermediateLanguage = true });
        Fail("ZPH1001", source.Replace("[Verified] static void Run", "static void Run"));
    }

    [Fact]
    public void NeverPublishesAConditionalFactOnTheOtherBranch()
    {
        const string source = """
            private static lemma void Positive(int x) requires x > 0; ensures x > 0; { }
            static verified int Run(int x)
                ensures result == x;
            {
                if (x > 0) Positive(x);
                return x;
            }
            """;
        Pass(source, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
        var result = Check(source.Replace("return x;", "return x > 0 ? x : 1;"), dialect: true,
            new() { NativeTarget = NativeTarget.LinuxX64 });
        Assert.False(result.Success);
        Assert.Null(result.NativeObject);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH2001");
    }
}
