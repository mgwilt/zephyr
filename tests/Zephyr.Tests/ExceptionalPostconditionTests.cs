using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ExceptionalPostconditionTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private const string Stage = """
        public static verified int Stage(Span<int> audit, int draft, bool approved)
            requires audit.Length >= 2;
            modifies audit[..2];
            throws InvalidOperationException when !approved;
            ensures on throw (InvalidOperationException) audit[0] == old(audit[0]);
            ensures on throw (InvalidOperationException) audit[1] == -1;
            ensures result == draft && audit[0] == draft;
        {
            if (!approved)
            {
                audit[1] = -1;
                throw new InvalidOperationException("No review");
            }
            audit[0] = draft;
            return draft;
        }
        """;

    [Fact]
    public void EnforcesAndErasesTheClausesInBothLanguages()
    {
        VerificationResult result = Pass(Stage, dialect: true, s_il);
        MethodVerification method = Assert.Single(result.Methods);
        Assert.Equal(2, method.Contracts.Count(c => c.Contains("EnsuresOnThrow", StringComparison.Ordinal)));
        Assert.Contains(method.Obligations, o => o.Layer == "source" && o.Kind == "ZPH2020");
        Assert.Contains(method.Obligations, o => o.Layer == "cil" && o.Kind == "ZPH2020");

        // A direct invocation of a specification method would itself throw.
        var assembly = Assembly.Load(result.VerifiedImage.ToArray());
        var stage = assembly.GetType("Subject")!.GetMethod("Stage")!.CreateDelegate<Func<Span<int>, int, bool, int>>();
        int[] audit = [5, 1, 3];
        var denied = Assert.Throws<InvalidOperationException>(() => stage(audit, 42, false));
        Assert.Equal("No review", denied.Message);
        Assert.Equal([5, -1, 3], audit);
        Assert.Equal(42, stage(audit, 42, true));
        Assert.Equal([42, -1, 3], audit);

        Pass("""
            [Verified]
            static void Publish(Span<int> audit, bool approved)
            {
                Requires(audit.Length >= 1);
                Modifies(audit);
                ThrowsWhen<ArgumentException>(!approved);
                EnsuresOnThrow<ArgumentException>(audit[0] == Old(audit[0]));
                Ensures(audit[0] == 1);
                if (!approved) throw new ArgumentException("Missing approval");
                audit[0] = 1;
            }
            """, options: s_il);
    }

    [Fact]
    public void ReportsFailureAtTheThrowWithTheClauseAndInputState()
    {
        string changed = Stage.Replace("audit[1] = -1;", "audit[0] = draft;");
        var failure = Fail("ZPH2020", changed, dialect: true);
        Assert.True(failure.Location.Line > failure.Related!.Line);
        Assert.Equal("false", failure.Counterexample!["approved"]);
        Assert.NotEqual(failure.Counterexample["draft"], failure.Counterexample["audit[0]"]);
        Assert.Contains("old(audit[0])", failure.Message);
    }

    [Fact]
    public void AppliesEntryBindingsAndTheCorrectFinalStoreForEachException()
    {
        Pass("""
            static verified int Log(Span<int> record, int n)
                requires record.Length >= 1;
                modifies record;
                throws ArgumentException when n < 0;
                throws ArgumentException when n == 0;
                throws InvalidOperationException when n == 1;
                ensures on throw (ArgumentException) record[0] == n;
                ensures on throw (InvalidOperationException) record[0] == old(record[0]);
                ensures record[0] == 2;
            {
                if (n <= 0)
                {
                    record[0] = n;
                    n = 9;
                    throw new ArgumentException(nameof(n));
                }
                if (n == 1) throw new InvalidOperationException();
                record[0] = 2;
                return 2;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void RechecksTheExceptionalGuaranteeOnCompiledPaths()
    {
        static ZephyrCompilation Compile(string methods) => ZephyrCompilation.Create([
            SourceDocument.Parse("Policy.zcs", "using System; public static class Runner { " + methods + " }")]);
        var revised = Compile(Stage.Replace("audit[1] = -1;", "audit[1] = 0;"));
        using var stream = new MemoryStream();
        Assert.True(revised.Compilation.Emit(stream).Success);
        VerificationResult result = new ZephyrVerifier().VerifyImage(Compile(Stage), ImmutableArray.Create(stream.ToArray()));
        var failure = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH2020", failure.Code);
        Assert.Contains("audit[1] == -1", failure.Message);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void LockIncludesExceptionalPromisesAndTheirBoundMeaning()
    {
        var before = Pass(Stage, dialect: true);
        var lockFile = ContractLock.Create(before);
        var weak = Pass(Stage.Replace("audit[1] == -1", "audit[1] < 0"), dialect: true);
        Assert.Equal("ZPH3001", Assert.Single(lockFile.Enforce(weak).Diagnostics).Code);
        Assert.True(lockFile.Enforce(Pass(Stage.Replace("No review", "No approval"), dialect: true)).Success);
    }

    [Theory]
    [InlineData("ensures on throw (InvalidOperationException) true;", "ZPH2012")]
    [InlineData("throws ArgumentException when false; ensures on throw (Exception) true;", "ZPH2012")]
    [InlineData("throws ArgumentException when false; ensures on throw (ArgumentException) result == 1;", "ZPH1003")]
    [InlineData("throws ArgumentException when false; ensures on throw (ArgumentException) old(old(n)) == n;", "ZPH1003")]
    public void RejectsMismatchesAndInvalidTermsEvenWhenUnreachable(string clause, string code) =>
        Fail(code, "static verified int Echo(int n) " + clause + " => n;", dialect: true);

    [Theory]
    [InlineData("ensures on throw () true;")]
    [InlineData("ensures on throw (ArgumentException) ;")]
    [InlineData("ensures on throw (ArgumentException true;")]
    [InlineData("ensures on throw ArgumentException true;")]
    public void MalformedClausesCannotDisappear(string clause) =>
        Assert.False(Check("static verified int Echo(int n) " + clause + " => n;", dialect: true).Success);
}
