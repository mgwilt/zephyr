using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LoopComparisonTests
{
    private const string Spend = """
        [Total, Pure, NoAlloc]
        static verified int Spend(int n)
            requires n >= 0;
            ensures result >= 0;
        """;

    private const string Countdown = Spend + """
        {
            int pending = n;
            int charged = 0;
            while (pending > 0)
            {
                invariant pending >= 0 && charged >= 0 && charged == n - pending;
                decreases pending;
                pending--;
                charged++;
            }

            return charged;
        }
        """;

    private const string CountUp = Spend + """
        {
            int charged = 0;
            for (int i = 0; i < n; i++)
            {
                invariant charged == i;
                charged++;
            }

            return charged;
        }
        """;

    private static ZephyrCompilation Compile(string text, string file, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse(file,
            "using System; using Zephyr; using static Zephyr.Contract; public static partial class Policy { " + text + " }")],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    private static VerificationResult Compare(string before, string after, OptimizationLevel level = OptimizationLevel.Release,
        VerificationOptions? options = null) =>
        new ZephyrVerifier().Compare(Compile(before, "Before.zcs", level), Compile(after, "After.zcs", level), options);

    private static MethodVerification Equivalent(string before, string after, OptimizationLevel level = OptimizationLevel.Release)
    {
        VerificationResult result = Compare(before, after, level);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.NotEmpty(result.VerifiedImage);
        MethodVerification method = Assert.Single(result.Methods);
        Assert.NotNull(method.CilSha256);
        Assert.Contains(method.Obligations, o => o.Layer == "cil");
        Assert.Contains(method.Obligations, o => o.Layer == "reference");
        Assert.Contains(method.Obligations, o =>
            o.Layer == "comparison" && o.Kind == "ZPH4002" && o.Description.Contains("exits", StringComparison.Ordinal));
        return method;
    }

    private static VerificationDiagnostic Rejected(string before, string after, string code = "ZPH4002")
    {
        VerificationResult result = Compare(before, after);
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
        VerificationDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        return diagnostic;
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void IntroducesAndRestructuresTerminatingLoops(OptimizationLevel level)
    {
        Equivalent(Spend + "=> n;", Countdown, level);
        Equivalent(CountUp, Countdown, level);
        Equivalent(Countdown, CountUp, level);
    }

    [Fact]
    public void RechecksThePublicGuardAndPreservesTheCandidateImage()
    {
        static string Guarded(string method) => method.Replace("[Total", "[CheckedEntryPoint, Total", StringComparison.Ordinal);

        string after = Guarded(Countdown);
        MethodVerification method = Equivalent(Guarded(Spend + "=> n;"), after);
        var result = new ZephyrVerifier().Verify(Compile(after, "After.zcs"), new() { CheckIntermediateLanguage = true });
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        MethodVerification candidate = Assert.Single(result.Methods);
        Assert.NotNull(method.GuardSha256);
        Assert.Equal(candidate.GuardSha256, method.GuardSha256);
        Assert.Equal(candidate.CilSha256, method.CilSha256);
    }

    [Fact]
    public void RejectsAnUnmappedCycleInASuppliedBinary()
    {
        var verifier = new ZephyrVerifier();
        var candidate = verifier.Verify(Compile(Countdown, "After.zcs"), new() { CheckIntermediateLanguage = true });
        Assert.True(candidate.Success);
        var direct = verifier.VerifyImage(Compile(Spend + "=> n;", "Before.zcs"), candidate.VerifiedImage);
        Assert.False(direct.Success);
        Assert.Empty(direct.VerifiedImage);
        Assert.Equal("ZPH4001", Assert.Single(direct.Diagnostics).Code);
    }

    [Fact]
    public void ReportsTheInputAndBothResultsDespiteAnUnchangedContract()
    {
        string patch = Countdown.Replace("return charged;", "return n == 300 ? 0 : charged;", StringComparison.Ordinal);
        VerificationDiagnostic diagnostic = Rejected(CountUp, patch);
        Assert.Equal("After.zcs", diagnostic.Location.Path);
        Assert.Equal("Before.zcs", diagnostic.Related!.Path);
        var witness = diagnostic.Counterexample!;
        Assert.Equal("300", witness["n"]);
        Assert.Equal("300", witness["$source"]);
        Assert.Equal("0", witness["$candidate"]);
    }

    [Fact]
    public void DoesNotAssumeAConvenientValueForAnUnconstrainedExit()
    {
        const string Signature = "[Total] static verified int Drain(int n) requires n >= 0; ";
        const string Loop = Signature + """
            {
                int value = 4;
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    n--;
                    value = 4;
                }
                return value;
            }
            """;
        Rejected(Signature + "=> 4;", Loop);
        Equivalent(Signature + "=> 4;",
            Loop.Replace("invariant n >= 0;", "invariant n >= 0 && value == 4;", StringComparison.Ordinal));
    }

    [Fact]
    public void RequiresTheCandidateToVerifyBeforeComparingAnyExits()
    {
        Rejected(CountUp, Countdown.Replace("decreases pending;", "", StringComparison.Ordinal), "ZPH2010");
        Rejected(CountUp, Countdown.Replace("charged++;", "charged = 0;", StringComparison.Ordinal), "ZPH2009");
    }

    [Fact]
    public void EnforcesThePathBudgetOnTheProductOfTheExitSets()
    {
        const string Choose = """
            if (n == 10) return 1;
            if (n == 20) return 2;
            if (n == 30) return 3;
            """;
        const string Before = Spend + "{" + Choose + "return n; }";
        string after = Countdown.Replace("int pending", Choose + "int pending", StringComparison.Ordinal);
        var options = new VerificationOptions { MaxPaths = 12, CheckIntermediateLanguage = true };
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Verify(Compile(Before, "Before.zcs"), options).Success);
        Assert.True(verifier.Verify(Compile(after, "After.zcs"), options).Success);
        VerificationResult result = Compare(Before, after, options: options);
        Assert.Empty(result.VerifiedImage);
        Assert.Equal("ZPH1007", Assert.Single(result.Diagnostics).Code);
        Equivalent(Before, after);
    }

    [Fact]
    public void KeepsTheTwoCallGraphsSeparate()
    {
        const string Helper = "[Total, Pure, NoAlloc] static verified int Charge(int n) ensures result == n; => n;";
        string after = Countdown.Replace("return charged;", "return Charge(charged);", StringComparison.Ordinal);
        VerificationResult result = Compare(Helper + Spend + "=> n;", Helper + after);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        MethodVerification method = Assert.Single(result.Methods, m => m.Method.Contains("Spend", StringComparison.Ordinal));
        Assert.Contains("Charge", Assert.Single(method.Dependencies), StringComparison.Ordinal);
        Assert.Empty(method.ReviewedDependencies!.Value);
        Assert.Contains(method.Obligations, o => o.Layer == "comparison" && o.Kind == "ZPH4002");
    }

    [Fact]
    public void VerifiesEveryLoopOnTheCandidatePath()
    {
        string twoPasses = Countdown.Replace("return charged;", """
            int remaining = charged;
            while (remaining > 0)
            {
                invariant remaining >= 0;
                decreases remaining;
                remaining--;
            }
            return charged + remaining;
            """, StringComparison.Ordinal);
        Equivalent(CountUp, twoPasses);
        Rejected(CountUp, twoPasses.Replace("return charged + remaining;", "return remaining;", StringComparison.Ordinal));
    }

    [Fact]
    public void RelatesCompatiblePairsOfEarlyAndNormalReturns()
    {
        const string Signature = "[Total] static verified (int Left, bool Ran) Drain(int n) ";
        const string Before = Signature + "=> n <= 0 ? (n, false) : (0, true);";
        const string After = Signature + """
            {
                if (n <= 0) return (n, false);
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    n--;
                }

                return (n, true);
            }
            """;
        Equivalent(Before, After);
        Rejected(Before, After.Replace("(n, false)", "(n, true)", StringComparison.Ordinal));
        Rejected(Before, After.Replace("(n, true)", "(1, true)", StringComparison.Ordinal));
    }

    [Fact]
    public void ChecksTheIdentityAndBoundsOfReturnedViews()
    {
        const string Signature = """
            [Total, Pure] static verified ReadOnlySpan<int> Tail(ReadOnlySpan<int> input, int start)
                requires start >= 0 && start <= input.Length;
                borrows input[start..];
            """;
        const string After = Signature + """
            {
                int i = 0;
                while (i < start)
                {
                    invariant i >= 0 && i <= start;
                    decreases start - i;
                    i++;
                }

                return input[i..];
            }
            """;
        Equivalent(Signature + "=> input.Slice(start);", After);
    }

    [Fact]
    public void ComparesTheEffectsOfOppositeTraversalsAtEveryAddress()
    {
        const string Signature = """
            [Total] static verified void Mask(Span<byte> data, int count)
                requires count >= 0 && count <= data.Length;
                modifies data[..count];
            """;
        const string Forward = Signature + """
            {
                for (int i = 0; i < count; i++)
                {
                    invariant AllEqual(data[..i], (byte)42);
                    data[i] = 42;
                }
            }
            """;
        const string Backward = Signature + """
            {
                int end = count;
                while (end > 0)
                {
                    invariant end >= 0 && end <= count;
                    invariant AllEqual(data[end..count], (byte)42);
                    decreases end;
                    end--;
                    data[end] = 42;
                }
            }
            """;
        Equivalent(Forward, Backward);
        Equivalent(Backward, Forward);
        var witness = Rejected(Forward, Backward.Replace("42", "35", StringComparison.Ordinal)).Counterexample!;
        Assert.Equal("data", witness["$buffer"]);
        Assert.Equal("42", witness["$sourceElement"]);
        Assert.Equal("35", witness["$candidateElement"]);
        Assert.InRange(int.Parse(witness["$index"]), 0, int.Parse(witness["count"]) - 1);
    }
}
