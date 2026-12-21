using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SequentialLoopTests() : NativeVerificationTest(NativeTarget.LinuxX64)
{
    private const string Pipeline = """
        static verified int Run(int n, int m)
            requires n >= 0 && m >= 0;
        {
            if (n == 0) return -1;
            while (n > 0)
            {
                invariant n >= 0;
                n--;
            }
            if (m == 0) return 1;
            m += 10;
            while (m > 0)
            {
                m--;
            }
            return m;
        }
        """;

    private static ZephyrCompilation Compile(string source) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Pipeline.zcs", "class C { " + source + " }")]);

    private static ImmutableArray<byte> Emit(string source)
    {
        using var stream = new MemoryStream();
        Assert.True(Compile(source).Compilation.Emit(stream).Success);
        return ImmutableArray.Create(stream.ToArray());
    }

    [Theory]
    [InlineData("return -1", "return 1")]
    [InlineData("n == 0", "n == 1")]
    [InlineData("return 1", "return -1")]
    [InlineData("m == 0", "m == 1")]
    [InlineData("m += 10", "m += 11")]
    [InlineData("m--", "m -= 2")]
    [InlineData("return m", "return m + 1")]
    public void DetectsMutationsBeforeBetweenAndAfterGuards(string before, string after)
    {
        var verifier = new ZephyrVerifier();
        ZephyrCompilation source = Compile(Pipeline);
        VerificationResult original = verifier.VerifyImage(source, Emit(Pipeline));
        Assert.True(original.Success, string.Join(Environment.NewLine, original.Diagnostics));
        VerificationResult result = verifier.VerifyImage(source, Emit(Pipeline.Replace(before, after)));
        Assert.Equal("ZPH4002", Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void RelatesTheSecondCounterEvenWhenTheFirstIsStillInScope()
    {
        const string Method = """
            [Zephyr.Total]
            static verified int Consume(int n)
                requires n >= 0;
            {
                int pending = n;
                int charged = 0;
                while (pending > 0)
                {
                    invariant pending >= 0 && charged == n - pending && charged >= 0;
                    decreases pending;
                    pending--;
                    charged++;
                }

                int remaining = charged;
                while (remaining > 0)
                {
                    invariant remaining >= 0;
                    decreases remaining;
                    remaining--;
                }

                return charged + remaining;
            }
            """;
        var verifier = new ZephyrVerifier();
        ZephyrCompilation source = Compile(Method);
        var accepted = verifier.VerifyImage(source, Emit(Method));
        Assert.True(accepted.Success, string.Join(Environment.NewLine, accepted.Diagnostics));
        foreach (string changed in new[]
        {
            Method.Replace("remaining = charged", "remaining = pending", StringComparison.Ordinal),
            Method.Replace("remaining--", "remaining -= 2", StringComparison.Ordinal),
            Method.Replace("return charged + remaining", "return pending + remaining", StringComparison.Ordinal)
        })
        {
            var result = verifier.VerifyImage(source, Emit(changed));
            Assert.Empty(result.VerifiedImage);
            Assert.Equal("ZPH4002", Assert.Single(result.Diagnostics).Code);
        }
    }

    [Fact]
    public void RejectsAConditionalCycleWithoutAnInductiveSourceProof()
    {
        const string source = "static verified int Run(int n) => n;";
        const string cycle = "static int Run(int n) { if (n == 42) { while (true) { } } return n; }";
        VerificationResult error = new ZephyrVerifier().VerifyImage(Compile(source), Emit(cycle));
        VerificationDiagnostic diagnostic = Assert.Single(error.Diagnostics);
        Assert.Equal("ZPH4001", diagnostic.Code);
        Assert.Contains("cycle", diagnostic.Message);
        Assert.Empty(error.VerifiedImage);
    }

    [Fact]
    public void RejectsOmittingALoopEvenWithTheSameObservedReturnValue()
    {
        const string original = "static verified int Run(int n) { while (n > 2) n--; while (n > 0) n--; return n; }";
        VerificationResult error = new ZephyrVerifier().VerifyImage(Compile(original),
            Emit(original.Replace("while (n > 2) n--;", "")));
        Assert.Equal("ZPH4001", Assert.Single(error.Diagnostics).Code);
    }

    [Fact]
    public void NativeSimulationChecksTheTransferBetweenTheTwoLoops()
    {
        byte[] Bytes(string source)
        {
            var result = new ZephyrVerifier().Verify(Compile(source),
                new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 });
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            NativeSymbol symbol = result.NativeObject!.Symbols.Single();
            return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
        }

        byte[] original = Bytes(Pipeline);
        byte[] modified = Bytes(Pipeline.Replace("m += 10", "m += 11"));
        WithVerifiedSource("class C { " + Pipeline + " }", verifier =>
        {
            verifier.VerifyX64([.. original]);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. modified]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("at loop entry", error.Message);
        });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.LinuxArm64)]
    public void PreservesAccumulatorWithReusedHiddenIndex(NativeTarget target)
    {
        var result = Pass("""
            [Total, NoAlloc, Pure]
            static verified int Count(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
                requires a.Length <= int.MaxValue - b.Length;
                ensures result >= 0 && result <= a.Length + b.Length;
            {
                int count = 0;
                foreach (byte item in a)
                {
                    invariant count >= 0 && count <= iteration();
                    if (item == 0) count++;
                }
                foreach (byte item in b)
                {
                    invariant count >= 0 && count <= a.Length + iteration();
                    if (item == 0) count++;
                }
                return count;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = target });
        var checks = Assert.Single(result.Methods).Obligations;
        Assert.Equal(2, checks.Count(o => o.Kind == "ZPH4002" && o.Description.Contains("at loop entry")));
        Assert.Equal(2, checks.Count(o => o.Kind == "ZPH5002" && o.Description.Contains("at loop entry")));
    }

    [Fact]
    public void MapsTheLiveSlotsOfSeparateCountedLoops()
    {
        Pass("""
            [Total] static verified int F(int count)
                requires count >= 0 && count <= 1000;
                ensures result == count * 2;
            {
                int sum = 0;
                for (int i = 0; i < count; i++)
                {
                    invariant sum == i;
                    sum++;
                }
                for (int i = 0; i < count; i++)
                {
                    invariant sum == count + i;
                    sum++;
                }
                return sum;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 });
    }

    [Fact]
    public void CarriesMultipleIncomingPathsThroughBothInductionSteps()
    {
        Pass("""
            [Total] static verified int F(bool flag, int n)
                requires n >= 0 && n <= 20;
                ensures result == (flag ? 2 : 1) + 2 * n;
            {
                int sum = 1;
                if (flag) sum++;
                for (int i = 0; i < n; i++)
                {
                    invariant sum == (flag ? 2 : 1) + i;
                    sum++;
                }
                for (int j = 0; j < n; j++)
                {
                    invariant sum == (flag ? 2 : 1) + n + j;
                    sum++;
                }
                return sum;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxArm64 });
    }

    [Fact]
    public void BreakAndOrdinaryExitBothEnterTheNextLoop()
    {
        Pass("""
            static verified int F(int n, int k)
            {
                while (n > 0)
                {
                    if (n == k) break;
                    n--;
                }
                while (n < 0) n++;
                return n;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxArm64 });
    }
}
