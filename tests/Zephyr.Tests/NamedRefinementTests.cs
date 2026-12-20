using System;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NamedRefinementTests : VerificationTest
{
    private const string Definitions = """
        public static refinement Tokens(int count) => count >= 0 && count <= 100;
        public static refinement Within(int count, int limit) => count >= 0 && count <= limit;
        """;
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void EntryLocalAndResultRulesEraseToPlainIntegers(NativeTarget target)
    {
        const string Original = """
            [Total, Pure, NoAlloc]
            static verified int Spend(int budget, int spent)
                requires Tokens(budget);
                requires Within(spent, budget);
                ensures Within(result, budget);
            {
                int left = budget;
                left -= spent;
                return left;
            }
            """;
        const string Typed = """
            [Total, Pure, NoAlloc]
            static verified Within<budget> Spend(Tokens budget, Within<budget> spent)
            {
                Within<budget> left = budget;
                left -= spent;
                return left;
            }
            """;
        var options = new VerificationOptions { NativeTarget = target, NativeLibraryName = "budget" };
        var explicitVersion = Pass(Original + Definitions, dialect: true, options);
        var typed = Pass(Typed + Definitions, dialect: true, options);
        var method = typed.Methods.First();
        Assert.Contains("int Spend", method.Signature.Replace("Subject.", ""));
        Assert.Contains(method.Contracts, text => text.Contains("RequiresRefinement", StringComparison.Ordinal));
        Assert.Contains(method.Obligations, goal => goal.Kind == "ZPH2019");
        Assert.Equal(explicitVersion.Methods[0].CilSha256, method.CilSha256);
        Assert.True(typed.NativeObject!.Image.AsSpan().SequenceEqual(explicitVersion.NativeObject!.Image.AsSpan()));
        Assert.Contains("if (!(@Subject_Within(arg1, arg0)))", typed.NativeObject.ManagedBindings);
    }

    [Fact]
    public void ParameterGuaranteeAndRelatedLocationReferToTypeSpelling()
    {
        const string Program = """
            static verified int Spend(int cap, Within<cap> used) => used;
            static verified int Run() => Spend(2, 3);
            """;
        var issue = Fail("ZPH2002", Program + Definitions, dialect: true);
        Assert.Contains("Within(used, cap)", issue.Message);
        Assert.Equal(6, issue.Related!.Line);
        Assert.Equal(Program.IndexOf("Within", StringComparison.Ordinal) + 1, issue.Related.Column);
        Assert.Equal(issue.Related.Column + "Within<cap>".Length, issue.Related.EndColumn);
        Assert.Equal(7, issue.Location.Line);
    }

    [Fact]
    public void ResultGuaranteePointsToTheDeclaredReturnType()
    {
        const string Method = "static verified Tokens Bogus() => -1;";
        var issue = Fail("ZPH2001", Method + Definitions, dialect: true);
        Assert.Contains("Tokens(result)", issue.Message);
        Assert.Equal(Method.IndexOf("Tokens", StringComparison.Ordinal) + 1, issue.Related!.Column);
    }

    [Theory]
    [InlineData("used = 101;")]
    [InlineData("used++;")]
    [InlineData("cap = 0;")]
    [InlineData("(used, cap) = (10, 2);")]
    public void AChangeToEitherParameterRechecksDependentBounds(string assignment)
    {
        var issue = Fail("ZPH2019", $$"""
            static verified void Run(Tokens cap, Within<cap> used)
            {
                {{assignment}}
            }
            """ + Definitions, dialect: true);
        Assert.Equal(6, issue.Related!.Line);
        Assert.Equal(8, issue.Location.Line);
        Assert.Contains("$local.cap", issue.Counterexample!.Keys);
        Assert.Contains("$local.used", issue.Counterexample.Keys);
    }

    [Fact]
    public void ChecksLocalInitializerAndLaterWritesToItsBound()
    {
        foreach (string body in new[] { "Within<cap> n = 2;", "Within<cap> n = cap; cap = 0;" })
        {
            VerificationDiagnostic failure = Fail("ZPH2019",
                "static verified int Run(Tokens cap) { " + body + " return n; }" + Definitions, dialect: true);
            Assert.Contains("$local.n", failure.Counterexample!.Keys);
        }
    }

    [Fact]
    public void AResultBoundUsesTheOriginalArgument()
    {
        var failure = Fail("ZPH2001", Definitions + """
            static verified Within<limit> Change(Tokens limit)
            {
                limit = 100;
                return limit;
            }
            """, dialect: true);
        Assert.NotEqual("100", failure.Counterexample!["limit"]);
        Assert.Equal("100", failure.Counterexample["$result"]);
    }

    [Fact]
    public void ReusesTheRangeAtAnArbitraryLoopHead()
    {
        Pass(Definitions + """
            [Total] static verified Within<budget> Run(Tokens budget, int attempts)
                requires attempts >= 0;
            {
                Within<budget> used = 0;
                for (int i = 0; i < attempts; i++)
                {
                    if (used < budget) used++;
                }
                return used;
            }
            """, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
    }

    [Fact]
    public void ADependentOutputAloneEstablishesTheCallersSliceBounds()
    {
        const string Policy = """
            static refinement Fit(int count, int offset, int length) =>
                offset >= 0 && offset <= length && count >= 0 && count <= length - offset;
            static verified Fit<start, items.Length> Choose(ReadOnlySpan<byte> items, Within<items.Length> start)
                => (items.Length - start) / 2;
            static verified int Use(ReadOnlySpan<byte> items, Within<items.Length> start)
            {
                int count = Choose(items, start);
                return items.Slice(start, count).Length;
            }
            """;
        Pass(Policy + Definitions, dialect: true, s_il);
        Fail("ZPH2005", Policy.Replace("Fit<start, items.Length>", "int") + Definitions, dialect: true);
    }

    [Fact]
    public void GeneratedBoundaryRunsTheRuleBeforeTheKernel()
    {
        var result = Pass(Definitions + """
            [CheckedEntryPoint]
            private static verified Within<budget> Spend(Tokens budget, Within<budget> spent)
                => budget - spent;
            """, dialect: true, s_il);
        var assembly = Assembly.Load(result.VerifiedImage.ToArray());
        var spend = assembly.GetType("Subject")!.GetMethod("SpendChecked")!.CreateDelegate<Func<int, int, int>>();
        Assert.Equal(5, spend(90, 85));
        Assert.Throws<ArgumentException>(() => spend(101, 0));
        Assert.Throws<ArgumentException>(() => spend(0, -1));
        Assert.Throws<ArgumentException>(() => spend(50, 51));
    }

    [Fact]
    public void RuleChangesInvalidateContractsAndAnIncrementalCaller()
    {
        const string Source = """
            namespace N;
            static class C
            {
                static refinement Size(int value) => value >= 0 && value <= 50;
                static verified Size Copy(Size input) => input;
                static verified int Run() => Copy(50);
            }
            """;
        var session = new VerificationSession();
        var original = ZephyrCompilation.Create([SourceDocument.Parse("Rules.zcs", Source)]);
        var first = session.Verify(original, s_il);
        Assert.True(first.Success);
        Assert.All(session.Verify(original, s_il).Methods, m => Assert.True(m.Reused));
        var replacement = SourceDocument.Parse("Rules.zcs", Source.Replace("<= 50", "< 50"));
        var patch = original.Replace(original.Sources.Single(), replacement);
        var result = session.Verify(patch, s_il);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH2002");
        Assert.DoesNotContain(result.Methods, m => m.Reused);
        var widened = original.Replace(original.Sources.Single(),
            SourceDocument.Parse("Rules.zcs", Source.Replace("<= 50", "<= 51")));
        var drift = ContractLock.Create(first).Enforce(session.Verify(widened, s_il));
        Assert.Contains(drift.Diagnostics, d => d.Method!.Contains(".Copy(", StringComparison.Ordinal) &&
            d.ContractChange?.Kind == "binding");
    }

    [Fact]
    public void KeepsPredicateNamesScopedAndBindsThroughAliasesAndTupleFields()
    {
        const string Source = """
            namespace A.B
            {
                public static partial class C
                {
                    public static refinement Valid((int Size, int Cap) pair) =>
                        pair.Size >= 0 && pair.Size <= pair.Cap;
                    public static verified int Size(Valid input) ensures result >= 0; => input.Size;
                }
                public static partial class C
                {
                    public static verified Valid Copy(Valid pair) => pair;
                }
            }
            namespace Other
            {
                public static class C
                {
                    public static refinement Valid(byte n) => n != 0;
                    public static verified byte Size(Valid input) ensures result != 0; => input;
                }
            }
            """;
        var result = new ZephyrVerifier().Verify(ZephyrCompilation.Create([SourceDocument.Parse("Rules.zcs", Source)]), s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(5, result.Methods.Length);
    }

    [Theory]
    [InlineData("static refinement Bad() => true;")]
    [InlineData("static refinement Bad(int n) requires n > 0; => true;")]
    [InlineData("static refinement Bad(int n) => true; static verified bool Bad(long n) => true;")]
    [InlineData("static refinement Bad(int n) => n > 0; static refinement Bad(long n) => n > 0;")]
    public void RequiresATotalUnambiguousPredicate(string method) =>
        Fail("ZPH1015", method, dialect: true);

    [Theory]
    [InlineData("static verified int F(Within n) => n;")]
    [InlineData("static verified int F(Within<unknown> n) => n;")]
    [InlineData("static verified int F(Within<arg, arg> n, int arg) => n;")]
    [InlineData("static verified int F(Tokens<missing> x) => x;")]
    [InlineData("static verified int F() { Tokens a = 1, b = -1; return a; }")]
    [InlineData("static verified int F() { Tokens a; a = -1; return a; }")]
    [InlineData("static verified int F() { Tokens a = -1; return a; }")]
    public void RejectsMissingBoundsAndInvalidLocals(string text) =>
        Assert.False(Check(Definitions + text, dialect: true).Success);

    [Fact]
    public void RequiresRefinementMarkerMustBindToTheCurrentParameter()
    {
        Pass("""
            [Verified] static int Safe(int budget, int used)
            {
                RequiresRefinement(used, used >= 0 && used <= budget);
                return used;
            }
            """, options: s_il);
        Fail("ZPH1003", "[Verified] static void F(int n) { RequiresRefinement(n, true); }");
        Fail("ZPH1003", "[Verified] static void F(int n) { RequiresRefinement(1, n > 0); }");
        Fail("ZPH1003", "[Verified] static void F(int n) { RequiresRefinement(n, n > 0); RequiresRefinement(n, n < 5); }");
    }
}
