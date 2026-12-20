using System;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class AggregateTests : VerificationTest
{
    private const string Count = """
        [Total, NoAlloc, Pure]
        static verified int Count(ReadOnlySpan<byte> data, byte marker)
            ensures result == CountOf(data, marker);
        {
            int matches = 0;
            foreach (byte item in data)
            {
                if (item == marker) matches++;
            }
            return matches;
        }
        """;

    [Fact]
    public void InfersExactCountAndRejectsSkippedOrMisclassifiedElements()
    {
        VerificationResult result = Pass(Count, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
        Assert.Contains(result.Methods[0].Obligations, o => o.Description.Contains("inferred CountOf prefix"));
        foreach (string wrong in new[]
        {
            Count.Replace("== marker", "!= marker"),
            Count.Replace("matches++", "matches += 2"),
            Count.Replace("matches = 0", "matches = 1"),
            Count.Replace("item == marker", "item == marker && matches == 0"),
            Count.Replace("CountOf(data, marker)", "CountOf(data, (byte)42)")
        })
        {
            Assert.NotNull(Fail("ZPH2009", wrong, dialect: true).Counterexample);
        }
    }

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("ushort")]
    [InlineData("short")]
    [InlineData("char")]
    [InlineData("uint")]
    [InlineData("int")]
    public void VerifiesTheMathematicalSumOnFullLengthViews(string type)
    {
        VerificationResult result = Pass($$"""
            [Total, NoAlloc, Pure]
            static verified long TotalOf(ReadOnlySpan<{{type}}> data)
                ensures result == Sum(data);
            {
                long total = 0;
                for (int i = 0; i < data.Length; ++i)
                {
                    total = checked(total + data[i]);
                }
                return total;
            }
            """, dialect: true, new() { CheckIntermediateLanguage = true });
        Assert.Contains(result.Methods[0].Obligations, o => o.Description.Contains("inferred Sum prefix"));
    }

    [Fact]
    public void DetectsALostRefundEvenWithCorrectAccumulatorWidth()
    {
        Fail("ZPH2009", """
            static verified long Net(ReadOnlySpan<int> entries)
                ensures result == Sum(entries);
            {
                long net = 0;
                foreach (int entry in entries)
                {
                    net += Math.Max(0, entry);
                }
                return net;
            }
            """, dialect: true);
    }

    [Fact]
    public void EmptySingletonAndPairRespectSignedness()
    {
        const string source = """
            [Verified] static long Pair(ReadOnlySpan<int> entries)
            {
                Requires(entries.Length == 2);
                Ensures(Sum(entries[..0]) == 0);
                Ensures(Sum(entries[1..]) == entries[1]);
                Ensures(Result<long>() == Sum(entries));
                return (long)entries[0] + entries[1];
            }
            """;
        Pass(source);
        Fail("ZPH2001", source.Replace("(long)entries[0]", "entries[0]"));
    }

    [Fact]
    public void MatchesSlicesAndKeepsEntryAndExitStoresSeparate()
    {
        const string code = """
            static verified void Set(Span<int> entries, int value)
                requires entries.Length == 2;
                modifies entries[1..];
                ensures Sum(entries) == Sum(old(entries)) - old(entries[1]) + value;
                ensures CountOf(entries[1..], value) == 1;
            {
                entries[1] = value;
            }
            """;
        Pass(code, dialect: true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2001", code.Replace("old(entries[1])", "entries[1]"), dialect: true);
        Fail("ZPH2001", code.Replace("CountOf(entries[1..], value)", "CountOf(old(entries)[1..], value)"), dialect: true);
    }

    [Fact]
    public void TreatsTheInputAndMarkerAsPartOfTheAggregateIdentity()
    {
        const string test = """
            static verified void Check(ReadOnlySpan<int> a, ReadOnlySpan<int> b, int marker)
                requires a.Length == 1 && b.Length == 1;
                requires a[0] == marker && b[0] != marker;
                ensures CountOf(a, marker) != CountOf(b, marker);
                ensures Sum(a) != Sum(b);
            { }
            """;
        Pass(test, dialect: true);
        Fail("ZPH2001", test.Replace("Sum(a) !=", "Sum(a) =="), dialect: true);
    }

    [Theory]
    [InlineData("ZPH1003", "static verified long F(Span<int> data) => Sum(data);")]
    [InlineData("ZPH1003", "static verified void F(Span<byte> data) requires Sum(data) > 0; { }")]
    [InlineData("ZPH1002", "static verified long F(Span<long> data) ensures result == Sum(data); => 0;")]
    [InlineData("ZPH2015", "static verified void F() { Span<int> a = stackalloc int[1]; assert Sum(a) == 0; }")]
    public void RefusesInvalidOrUnsafeUses(string code, string source) => Fail(code, source, dialect: true);
}
