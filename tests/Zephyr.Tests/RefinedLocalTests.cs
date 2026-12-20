using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class RefinedLocalTests : VerificationTest
{
    private const string Charge = """
        [Total, Pure, NoAlloc]
        public static verified int Charge(int budget, int attempts)
            requires budget >= 0 && attempts >= 0;
            ensures result >= 0 && result <= budget;
        {
            refined int spent = 0 where spent >= 0 && spent <= budget;
            for (int i = 0; i < attempts; i++)
            {
                if (spent < budget)
                {
                    spent++;
                }
            }
            return spent;
        }
        """;

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void ReusesProvedRefinementsAtLoopHeadsWithoutEmittingRuntimeChecks(NativeTarget target)
    {
        var options = new VerificationOptions { NativeTarget = target };
        VerificationResult refined = Pass(Charge, dialect: true, options);
        VerificationResult plain = Pass(Charge
            .Replace("refined int spent = 0 where spent >= 0 && spent <= budget;", "int spent = 0;")
            .Replace("if (spent < budget)", "invariant spent >= 0 && spent <= budget; if (spent < budget)"),
            dialect: true, options);
        MethodVerification method = Assert.Single(refined.Methods);
        Assert.Equal(plain.Methods[0].ContractHash, method.ContractHash);
        Assert.Equal(plain.Methods[0].CilSha256, method.CilSha256);
        Assert.True(plain.NativeObject!.Image.SequenceEqual(refined.NativeObject!.Image));
        Assert.Contains(method.Obligations, proof => proof.Kind == "ZPH2019");
        Fail("ZPH2001", Charge.Replace("refined int spent = 0 where spent >= 0 && spent <= budget;", "int spent = 0;"),
            dialect: true);
    }

    [Fact]
    public void MapsTheInvalidUpdateAndItsClauseAndReportsLiveValues()
    {
        VerificationDiagnostic error = Fail("ZPH2019", Charge.Replace("spent < budget", "spent <= budget")
            .Replace("budget >= 0", "budget == 0"), dialect: true);
        Assert.Equal(16, error.Location.Line);
        Assert.Equal(11, error.Related!.Line);
        Assert.Equal(33, error.Related.Column);
        Assert.Equal("0", error.Counterexample!["$local.budget"]);
        Assert.Equal("1", error.Counterexample["$local.spent"]);
    }

    [Fact]
    public void ReportsAnInvalidInitializerDirectly()
    {
        VerificationDiagnostic error = Fail("ZPH2019", """
            static verified int Start(int n)
            {
                refined int used = n where used > 0;
                return used;
            }
            """, dialect: true);
        Assert.Equal(8, error.Location.Line);
        Assert.Equal(24, error.Location.Column);
        Assert.Equal(32, error.Related!.Column);
        Assert.Equal(error.Counterexample!["n"], error.Counterexample["$local.used"]);
    }

    [Theory]
    [InlineData("limit--;")]
    [InlineData("used++;")]
    [InlineData("used += 2;")]
    [InlineData("limit = 0;")]
    [InlineData("(limit, used) = (1, 2);")]
    [InlineData("if (flag) { limit = 1; }")]
    [InlineData("for (int i = 0; i < 2; limit--) { i++; }")]
    public void ChecksChangesToEitherSideOfARelation(string update) =>
        Fail("ZPH2019", $$"""
            static verified int Debit(bool flag, int limit)
                requires limit == 2;
            {
                refined int used = 2 where used <= limit;
                {{update}}
                return used;
            }
            """, dialect: true);

    [Fact]
    public void DeconstructionUsesFinalValuesAndOldUsesEntryValues() =>
        Pass("""
            static verified int Raise(int budget)
                requires budget == 2;
                ensures result == old(budget) + 1;
            {
                refined int used = 2 where used <= budget && used >= old(budget);
                (used, budget) = (3, 3);
                return used;
            }
            """, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });

    [Fact]
    public void TracksTupleFieldsAndModelCalls()
    {
        const string Policy = """
            static model bool Valid((int Spent, int Limit) a) => a.Spent >= 0 && a.Spent <= a.Limit;
            static verified int Debit()
            {
                refined var account = (Spent: 1, Limit: 2) where Valid(account);
                account.Spent++;
                return account.Spent;
            }
            """;
        Pass(Policy, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
        VerificationDiagnostic error = Fail("ZPH2019", Policy.Replace("account.Spent++;", "account.Limit = 0;"), dialect: true);
        Assert.Equal("0", error.Counterexample!["$local.account.Limit"]);
        Assert.Equal("1", error.Counterexample["$local.account.Spent"]);
    }

    [Fact]
    public void RechecksGhostUpdates() =>
        Fail("ZPH2019", """
            static verified int Start()
            {
                ghost int quota = 2;
                refined int used = 1 where used <= quota;
                ghost quota = 0;
                return used;
            }
            """, dialect: true);

    [Fact]
    public void EndsOnBlockExitIncludingBreakAndContinue() =>
        Pass("""
            static verified int Resume(bool skip, bool stop)
            {
                int limit = 1;
                for (int i = 0; i < 2; i++)
                {
                    invariant limit == 1;
                    {
                        refined var used = 1 where used <= limit;
                        if (skip) { continue; }
                        if (stop) { break; }
                    }
                    limit = 0;
                    limit = 1;
                }
                limit = 0;
                return limit;
            }
            """, dialect: true);

    [Fact]
    public void AcceptsLengthsButRejectsStorageDependencies()
    {
        const string Code = """
            static verified int Offset(ReadOnlySpan<byte> data)
                requires !data.IsEmpty;
            {
                refined int index = 0 where !data.IsEmpty && index < data.Length;
                return index;
            }
            """;
        Pass(Code, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
        Fail("ZPH1002", Code.Replace("index < data.Length", "data[index] == 0"), dialect: true);
    }

    [Fact]
    public void TracksChangesToABufferBinding() =>
        Fail("ZPH2019", """
            static verified int Offset(ReadOnlySpan<byte> data)
                requires !data.IsEmpty;
            {
                refined int index = 0 where index < data.Length;
                data = data[..0];
                return index;
            }
            """, dialect: true);

    [Fact]
    public void SupportsOrdinaryCSharpAndContextualIdentifiers()
    {
        Pass("""
            [Verified] static int F(int n)
            {
                int count = n;
                Refine(count, count == n);
                return count;
            }
            """, options: new VerificationOptions { CheckIntermediateLanguage = true });
        Pass("""
            static verified int F(int where)
            {
                int refined = where;
                refined int @where2 = refined + where where @where2 == @refined + @where;
                refined = @where;
                return @where2;
            }
            """, dialect: true);
    }

    [Theory]
    [InlineData("int x = 0; Refine(x, true);", "ZPH1003")]
    [InlineData("int x = 0; x++; Refine(x, x >= 0);", "ZPH1003")]
    [InlineData("int x = 0, y = 0; Refine(x, x == y);", "ZPH1003")]
    [InlineData("int x = 0; int y = 1; Refine(x, x < y);", "ZPH1003")]
    [InlineData("return; int x = 0; Refine(x, false);", "ZPH1003")]
    [InlineData("int x = 0; Refine(x, x++ == 0);", "ZPH1002")]
    [InlineData("int x = 0; Refine(x, (n = x) == 0);", "ZPH1002")]
    [InlineData("int x = 0; Refine(x, x == Result<int>());", "ZPH1003")]
    [InlineData("int x = 0; Refine(x, x is int y && y >= 0);", "ZPH1002")]
    public void RejectsInvalidBindings(string body, string code) =>
        Fail(code, "[Verified] static void Bad(int n) { " + body + " }");
}
