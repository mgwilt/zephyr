namespace Zephyr.Tests;

public sealed class ExceptionalExitTests : VerificationTest
{
    [Fact]
    public void ReportsWitnessAndBothClausesForOverlappingCases()
    {
        var diagnostic = Fail("ZPH2012", """
            static verified int Read(int n)
                throws ArgumentException when n <= 0;
                throws ArgumentOutOfRangeException when n == 0;
            {
                if (n <= 0) throw new ArgumentException();
                return n;
            }
            """, dialect: true);

        Assert.Equal("0", diagnostic.Counterexample!["n"]);
        Assert.NotNull(diagnostic.Related);
    }

    [Fact]
    public void AllowsSeveralConditionsForTheSameTypeAndDisjointTypesUnderRequires()
    {
        Pass("""
            [Verified]
            static int Read(int n)
            {
                Requires(n != 0);
                ThrowsWhen<ArgumentException>(n <= 0);
                ThrowsWhen<ArgumentException>(n == 50);
                ThrowsWhen<InvalidOperationException>(n >= 0 && n < 10);
                if (n < 0 || n == 50) throw new ArgumentException();
                if (n < 10) throw new InvalidOperationException();
                return n;
            }
            """);
    }

    [Theory]
    [InlineData("Old(Old(n)) == 0")]
    [InlineData("Old(Result<int>()) == 0")]
    public void ChecksPostconditionScopingEvenWithoutNormalReturns(string condition)
    {
        Fail("ZPH1003", $$"""
            [Verified] static int Read(int n)
            {
                ThrowsWhen<ArgumentException>(true);
                Ensures({{condition}});
                throw new ArgumentException();
            }
            """);
    }

    [Fact]
    public void ExceptionalConditionsUseEntryValues()
    {
        Pass("""
            [Verified] static int Read(int n)
            {
                ThrowsWhen<ArgumentException>(n < 0);
                if (n < 0)
                {
                    n = 0;
                    throw new ArgumentException();
                }

                n = -1;
                return n;
            }
            """);
    }
}
