using System;
using System.Globalization;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanRangeSearchTests : VerificationTest
{
    private static readonly VerificationOptions s_cil = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("AnyExcept(a)", "x == a")]
    [InlineData("AnyExcept(a, b)", "x == a || x == b")]
    [InlineData("AnyExcept(a, b, c)", "x == a || x == b || x == c")]
    [InlineData("AnyInRange(a, b)", "x < a || x > b")]
    [InlineData("AnyExceptInRange(a, b)", "a <= x && x <= b")]
    public void ChecksEveryScalarOverloadAgainstExplicitPredicates(string suffix, string miss)
    {
        foreach (string span in new[] { "ReadOnlySpan<int>", "Span<int>" })
        {
            string requires = suffix.Contains("Range", StringComparison.Ordinal) ? "requires a <= b;" : "";
            string atResult = miss.Replace("x", "data[result]", StringComparison.Ordinal);
            var proof = Pass($$"""
                [Total, Pure, NoAlloc]
                static verified int First({{span}} data, int a, int b, int c)
                    {{requires}}
                    ensures result >= -1 && result < data.Length;
                    ensures result < 0 || !({{atResult}});
                    ensures ForAll(data, (i, x) => result >= 0 && i >= result || {{miss}});
                    => data.IndexOf{{suffix}};

                [Total, Pure, NoAlloc]
                static verified int Last({{span}} data, int a, int b, int c)
                    {{requires}}
                    ensures result >= -1 && result < data.Length;
                    ensures result < 0 || !({{atResult}});
                    ensures ForAll(data, (i, x) => i <= result || {{miss}});
                    => data.LastIndexOf{{suffix}};

                [Total, Pure, NoAlloc]
                static verified bool Any({{span}} data, int a, int b, int c)
                    {{requires}}
                    ensures result == Exists(data, x => !({{miss}}));
                    => data.Contains{{suffix}};
                """, true, s_cil);
            Assert.All(proof.Methods, method => Assert.Contains(method.Obligations, check => check.Kind == "ZPH4002"));
        }
    }

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("ushort")]
    [InlineData("short")]
    [InlineData("char")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void UsesTheSignednessAndPrecisionOfBothEndpoints(string type) =>
        Pass($$"""
            static verified bool All(ReadOnlySpan<{{type}}> data, {{type}} low, {{type}} high)
                requires low <= high;
                ensures result == ForAll(data, x => low <= x && x <= high);
                => !data.ContainsAnyExceptInRange(low, high);

            static verified int EqualEndpoints(Span<{{type}}> data, {{type}} key)
                ensures result == data.IndexOf(key);
                => data.IndexOfAnyInRange(key, key);

            static verified int Duplicates(Span<{{type}}> data, {{type}} key)
                ensures result == data.LastIndexOfAnyExcept(key);
                => data.LastIndexOfAnyExcept(key, key, key);
            """, true, s_cil);

    [Theory]
    [InlineData("data.IndexOfAnyInRange(low, high) >= 0")]
    [InlineData("data.LastIndexOfAnyExceptInRange(low, high) >= 0")]
    [InlineData("data.ContainsAnyInRange(low, high)")]
    public void RequiresOrderedEndpointsForEveryNonemptySearch(string expression)
    {
        string method = "static verified bool Test(ReadOnlySpan<short> data, short low, short high) ";
        var failure = Fail("ZPH2022", method + "=> " + expression + ";", true);
        var inputs = failure.Counterexample!;
        Assert.True(int.Parse(inputs["data.Length"], CultureInfo.InvariantCulture) > 0);
        Assert.True(int.Parse(inputs["low"], CultureInfo.InvariantCulture) >
            int.Parse(inputs["high"], CultureInfo.InvariantCulture));
        Fail("ZPH2022", method + "ensures " + expression + "; => true;", true);
        Pass(method + "=> low <= high && " + expression + ";", true, s_cil);
        Pass(method + "requires data.IsEmpty; ensures !result; => " + expression + ";", true, s_cil);
    }

    [Fact]
    public void EvaluatesSlicesAndSnapshotsAtTheRightTime() =>
        Pass("""
            static verified int Consume(Span<byte> tags)
                requires tags.Length > 1;
                modifies tags[1..2];
                ensures result == old(tags[1..].IndexOfAnyExceptInRange((byte)1, (byte)2));
                ensures tags[1..].IndexOfAnyExcept((byte)1, (byte)2) == 0;
            {
                int original = tags[1..].IndexOfAnyExcept((byte)1, (byte)2);
                tags[1] = 0;
                return original;
            }
            """, true, s_cil);
}
