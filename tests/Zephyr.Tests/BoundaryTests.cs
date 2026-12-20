using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BoundaryTests : VerificationTest
{
    [Theory]
    [InlineData("return n; Ensures(false);")]
    [InlineData("return n; Requires(false);")]
    [InlineData("return n; Invariant(false);")]
    [InlineData("return n; _ = Result<int>();")]
    [InlineData("Ensures(Result<long>() == n); return n;")]
    [InlineData("Assert(true); Ensures(false); return n;")]
    [InlineData("if (n > 0) { Decreases(n); } return n;")]
    public void RejectsMisplacedSpecificationsEvenAfterUnconditionalReturn(string body) =>
        Fail("ZPH1003", "[Verified] static int F(int n) { " + body + " }");

    [Fact]
    public void RefusesFileLocalSpecificationActivation()
    {
        const string Text = """
            #define ZEPHYR_SPECIFICATIONS_ONLY
            using Zephyr;
            class T { [Verified] static void F() { Contract.Assert(true); } }
            """;
        var compilation = ZephyrCompilation.Create([SourceDocument.Parse("spec.cs", Text)]);
        VerificationResult result = new ZephyrVerifier().Verify(compilation);
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, e => e.Code == "ZPH1003");
    }

    [Theory]
    [InlineData("[Verified, System.Diagnostics.Conditional(\"SKIP\")] static void F() { }")]
    [InlineData("static int Value { [Verified] get => 0; }")]
    [InlineData("static void F() { [Verified] static int Local() => 0; }")]
    public void VerifierNeverSilentlySkipsAttributedMethods(string member) =>
        Fail("ZPH1002", "[Verified] static void Valid() { } " + member);

    [Fact]
    public void ChecksResultInsideLogicalQuantifier() =>
        Pass("""
            [Verified] static int Upper(int n)
            {
                Ensures(ForAll(0, n, i => i < Result<int>()));
                return n;
            }
            """);

    [Fact]
    public void ForgetsLocallyAllocatedStorageWhenOnlyAnInteriorSliceRemains() =>
        Fail("ZPH2001", """
            [Verified] static byte F()
            {
                Ensures(Result<byte>() == 0);
                var slice = new byte[3].AsSpan(1, 1);
                for (int i = 0; i < 1; i++)
                {
                    slice[0] = 1;
                }
                return slice[0];
            }
            """);

    [Fact]
    public void PropagatesFailureThroughTheDependencyGraph()
    {
        VerificationResult result = Check("""
            static verified int One() ensures result == 1; => 2;
            static verified int Caller() ensures result == 1; => One();
            static verified int Upstream() ensures result == 1; => Caller();
            static verified int Independent() => 0;
            """, dialect: true);
        Assert.False(result.Success);
        Assert.Equal(2, result.Diagnostics.Count(d => d.Code == "ZPH1008"));
        MethodVerification good = Assert.Single(result.Methods, m => m.Verified);
        Assert.Contains("Independent", good.Method);
    }

    [Fact]
    public void RefusesCircularProofs()
    {
        VerificationResult result = Check("""
            static verified int Left(int x) ensures result == 0; => Right(x);
            static verified int Right(int x) ensures result == 0; => Left(x);
            """, dialect: true);
        Assert.All(result.Methods, m => Assert.False(m.Verified));
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH1011");
    }
}
