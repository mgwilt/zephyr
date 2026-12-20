using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CoreTests : VerificationTest
{
    [Fact]
    public void ChecksBothMidpointAlgorithms()
    {
        Pass("""
            [Total, NoThrow, NoAlloc]
            public static verified uint Wide(uint x, uint y)
                ensures (ulong)result == ((ulong)x + y) / 2;
                => (uint)(((ulong)x + y) >> 1);

            verified static uint Ordered(uint x, uint y)
                ensures (ulong)result == ((ulong)x + y) / 2
            {
                return x < y ? x + ((y - x) >> 1) : y + ((x - y) >> 1);
            }
            """, dialect: true);
    }

    [Fact]
    public void ProducesMachineReadableOverflowWitness()
    {
        VerificationDiagnostic error = Fail("ZPH2001", """
            [Verified]
            public static uint Bad(uint x, uint y)
            {
                Ensures((ulong)Result<uint>() == ((ulong)x + y) / 2);
                return (x + y) >> 1;
            }
            """);
        Assert.True(ulong.Parse(error.Counterexample!["x"]) + ulong.Parse(error.Counterexample["y"]) > uint.MaxValue);
        Assert.Equal(10, error.Location.Line);
        Assert.Equal(9, error.Related!.Line);
    }

    [Fact]
    public void ProvesCalleeContractAndCallerObligation()
    {
        Pass("""
            [Total, NoAlloc]
            static verified int Increment(int n)
                requires n < int.MaxValue;
                ensures result == n + 1;
                => checked(n + 1);

            [Total, NoAlloc]
            static verified int Saturate(int n)
                ensures result >= n;
            {
                if (n == int.MaxValue) return n;
                return Increment(n);
            }
            """, dialect: true);
    }

    [Fact]
    public void RefusesBadCall()
    {
        VerificationDiagnostic error = Fail("ZPH2002", """
            static verified int Inner(int n) requires n < 100; => n + 1;
            static verified int Outer(int n) => Inner(n);
            """, dialect: true);
        Assert.True(int.Parse(error.Counterexample!["n"]) >= 100);
        Assert.NotNull(error.Related);
    }

    [Fact]
    public void ShortCircuitRefinesAPath()
    {
        Pass("""
            [Verified] static bool Valid(int d)
            {
                return d > 0 && (50 / d) <= 50;
            }
            """);
    }

    [Theory]
    [InlineData("ZPH1004", "Requires(n < 0); Requires(n >= 0); return n;")]
    [InlineData("ZPH2003", "return checked(n + 1);")]
    [InlineData("ZPH2003", "return int.MinValue / (n | 1);")]
    [InlineData("ZPH2004", "return 3 / n;")]
    [InlineData("ZPH2008", "Assert(n > 0); return n;")]
    [InlineData("ZPH1003", "int a = n; Requires(a > 0); return a;")]
    [InlineData("ZPH2007", "int[] a = new int[4]; return a[0];")]
    [InlineData("ZPH2012", "if (n < 0) throw new Exception(); return n;")]
    [InlineData("ZPH1006", "Console.WriteLine(n); return n;")]
    public void FailsClosed(string code, string body) =>
        Fail(code, "[Verified, NoAlloc] static int F(int n) { " + body + " }");

    [Fact]
    public void ProvesAnInductiveLoop()
    {
        Pass("""
            [Total]
            static verified int Count(int end)
                requires end >= 0;
                ensures result == end;
            {
                int i = 0;
                while (i < end)
                {
                    invariant i >= 0 && i <= end;
                    decreases end - i;
                    i++;
                }
                return i;
            }
            """, dialect: true);
    }

    [Fact]
    public void RejectsNonProgress()
    {
        Fail("ZPH2010", """
            [Total]
            static verified void Spin(int n)
            {
                while (n > 0)
                {
                    decreases n;
                    n += 0;
                }
            }
            """, dialect: true);
    }
}
