using System;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ModelTests : VerificationTest
{
    private const string Rules = """
        public static class Rules
        {
            static model bool Current(int revision, int head) => revision == head;
            static model bool Eligible(int revision, int head, bool approved) => approved && Current(revision, head);
            static verified bool Allow(int revision, int head, bool approved)
                ensures result == Eligible(revision, head, approved);
                => head == revision && approved;
            static verified bool Other(int head) => head == 0;
        }
        """;

    [Fact]
    public void LocksTheTransitiveMeaningAndInvalidatesOnlyAffectedClients()
    {
        var session = new VerificationSession();
        SourceDocument original = SourceDocument.Parse("rules.zcs", Rules);
        ZephyrCompilation input = ZephyrCompilation.Create([original]);
        VerificationResult accepted = session.Verify(input);
        Assert.True(accepted.Success);
        Assert.Equal(2, accepted.Methods[2].Dependencies.Length);
        var review = ContractLock.Create(accepted);
        SourceDocument stale = SourceDocument.Parse("rules.zcs", Rules.Replace("revision == head", "revision <= head"));
        VerificationResult failed = session.Verify(input.Replace(original, stale));
        Assert.False(failed.Success);
        Assert.Equal("ZPH2001", Assert.Single(failed.Diagnostics).Code);
        Assert.True(failed.Methods[3].Reused);
        Assert.All(failed.Methods.Take(3), m => Assert.False(m.Reused));

        // Changing the caller in tandem satisfies its new postcondition. The
        // reviewed rule and both contracts depending on it have still changed.
        var weaker = SourceDocument.Parse("rules.zcs", stale.Text.ToString().Replace("head == revision", "head >= revision"));
        VerificationResult changed = session.Verify(input.Replace(original, weaker));
        Assert.True(changed.Success);
        VerificationResult rejected = review.Enforce(changed);
        Assert.Equal(3, rejected.Diagnostics.Length);
        Assert.All(rejected.Diagnostics, d => Assert.Equal("ZPH3001", d.Code));
    }

    [Fact]
    public void ChecksPreconditionsInBothRuntimeAndSpecificationCalls()
    {
        const string code = """
            static model int Half(int n)
                requires n >= 0;
                => n >> 1;

            static verified int Split(int n)
                requires n >= 0;
                ensures result == Half(n);
                => Half(n);
            """;
        Pass(code, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
        Fail("ZPH2002", code.Replace("=> Half(n);", "=> Half(-1);"), dialect: true);
        Fail("ZPH2002", code.Replace("result == Half(n)", "result == Half(-1)"), dialect: true);
    }

    [Fact]
    public void ExpandsOrdinaryCSharpModelsOverOldAndCurrentStorage()
    {
        const string code = """
            [Verified, Model]
            static int First(ReadOnlySpan<int> values)
            {
                Requires(values.Length > 0);
                return values[0];
            }

            [Verified, Total, NoAlloc]
            static int Exchange(Span<int> values, int replacement)
            {
                Requires(values.Length > 0);
                Modifies(values.Slice(0, 1));
                Ensures(Result<int>() == First(Old(values)));
                Ensures(First(values) == replacement);
                int previous = values[0];
                values[0] = replacement;
                return previous;
            }
            """;
        Pass(code, options: new VerificationOptions { CheckIntermediateLanguage = true });
        Fail("ZPH2001", code.Replace("First(Old(values))", "First(values)"));
    }

    [Fact]
    public void TheGeneratedGuardExecutesTheSamePolicy()
    {
        const string code = """
            using Zephyr;
            public static partial class Approval
            {
                static model bool Current(int revision, int head) => revision == head;
                [CheckedEntryPoint]
                private static verified int Confirm(int revision, int head)
                    requires Current(revision, head);
                    ensures result == head;
                    => revision;
            }
            """;
        var compilation = ZephyrCompilation.Create([SourceDocument.Parse("rules.zcs", code)]);
        var proof = new ZephyrVerifier().Verify(compilation, new VerificationOptions { CheckIntermediateLanguage = true });
        Assert.True(proof.Success);
        var type = Assembly.Load(proof.VerifiedImage.ToArray()).GetType("Approval", throwOnError: true)!;
        var confirm = type.GetMethod("ConfirmChecked")!.CreateDelegate<Func<int, int, int>>();
        Assert.Equal(42, confirm(42, 42));
        Assert.Throws<ArgumentException>(() => confirm(41, 42));
    }

    [Theory]
    [InlineData("static model int F(int n) => F(n);")]
    [InlineData("static model int F(int n) => G(n); static model int G(int n) => F(n);")]
    [InlineData("static model int F(int n) { int x = n; return x; }")]
    [InlineData("static model int F(int n) ensures result == n; => n;")]
    [InlineData("static model int F(Span<int> data) modifies data; => 2;")]
    [InlineData("static verified int G(int n) => n; static model int F(int n) => G(n);")]
    [InlineData("static verified int G(int n) => n; static verified int F(int n) ensures result == G(n); => n;")]
    public void RejectsNonDefinitionsAndRecursion(string code) =>
        Fail("ZPH1012", code, dialect: true);

    [Fact]
    public void RejectsUnsafeModelEvenWhenItsOnlyCallerConstrainsTheInput()
    {
        VerificationResult result = Check("""
            static model int Share(int total, int count) => total / count;
            static verified int Divide(int n) ensures result == Share(n, 1); => n;
            """, dialect: true);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH2004");
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH1008");
    }

    [Fact]
    public void RecheckingAModelGivesEachLayerItsOwnExpansionBudget()
    {
        const string methods = """
            static model int Identity(int x) => x;
            [Total, NoAlloc, Pure]
            static verified int Project(int kind, int id)
                depends on Identity(kind);
                ensures result == Identity(Identity(Identity(kind)));
                => kind;
            """;
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64, MaxPaths = 4 };
        Pass(methods, true, options);
        var over = Check(methods, true, options with { MaxPaths = 3 });
        Assert.Contains(over.Diagnostics, issue => issue.Code == "ZPH1007");
    }

    [Fact]
    public void CapsRepeatedExpansionBeforeSolverInvocation()
    {
        VerificationResult proof = Check("""
            static model int Zero(int n) => n - n;
            static model int Twice(int n) => Zero(n) + Zero(n);
            static model int Four(int n) => Twice(n) + Twice(n);
            """, dialect: true, new VerificationOptions { MaxPaths = 4 });
        Assert.Contains(proof.Diagnostics, error => error.Code == "ZPH1007");
    }
}
