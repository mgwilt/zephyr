using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanSearchTests : VerificationTest
{
    private const string First = """
        [Total, Pure, NoAlloc]
        static verified int Find(ReadOnlySpan<byte> data, byte key)
            ensures result >= -1 && result < data.Length;
            ensures result == -1 || data[result] == key;
            ensures (result == -1) == ForAll(data, value => value != key);
            ensures ForAll(data, (i, value) => i >= result || value != key);
            => data.IndexOf(key);
        """;

    private static ZephyrCompilation Compile(string methods, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Test.zcs",
            "using System; using Zephyr; using static Zephyr.Contract; public static partial class C { " + methods + " }")],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ChecksOrderAbsenceAndMembershipInSourceAndCil(OptimizationLevel level)
    {
        var input = Compile(First + """
            [Total, Pure, NoAlloc]
            static verified int Last(ReadOnlySpan<byte> data, byte key)
                ensures result >= -1 && result < data.Length;
                ensures result == -1 || data[result] == key;
                ensures ForAll(data, (i, value) => i <= result || value != key);
                => MemoryExtensions.LastIndexOf(value: key, span: data);

            [Total, Pure, NoAlloc]
            static verified int Separator(ReadOnlySpan<byte> row)
                ensures result == -1 || row[result] == 9 || row[result] == 32 || row[result] == 10;
                ensures (result >= 0) == row.ContainsAny((byte)9, (byte)32, (byte)10);
                ensures result <= row.LastIndexOfAny((byte)9, (byte)32, (byte)10);
                => row.IndexOfAny((byte)9, (byte)32, (byte)10);

            [Total, Pure, NoAlloc]
            static verified bool Has(Span<long> data, long key)
                ensures result == Exists(data, item => item == key);
                => data.Contains(key);
            """, level);
        var result = new ZephyrVerifier().Verify(input, new() { CheckIntermediateLanguage = true });
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.All(result.Methods, m => Assert.Contains(m.Obligations, o => o.Kind == "ZPH4002"));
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
    public void UsesAllBitsOfTheKeysAndRelativeSlicePositions(string type) =>
        Pass($$"""
            [Total, Pure, NoAlloc]
            static verified int Find(Span<{{type}}> data, int start, {{type}} a, {{type}} b)
                requires start >= 0 && start <= data.Length;
                ensures result >= -1 && result < data.Length - start;
                ensures result < 0 || data[start + result] == a || data[start + result] == b;
                ensures ForAll(data[start..], (i, value) => i <= result || value != a && value != b);
                => data[start..].LastIndexOfAny(a, b);

            static verified bool Has(ReadOnlySpan<{{type}}> data, {{type}} key)
                ensures result == data.Contains(key);
                => data.ContainsAny(key, key);
            """, true, new() { CheckIntermediateLanguage = true });

    [Theory]
    [InlineData(false, "0", "1")]
    [InlineData(true, "1", "0")]
    public void DistinguishesFirstFromLastWithTwoEqualElements(bool expectLast, string failedIndex, string returned)
    {
        string method = expectLast
            ? First.Replace("i >= result", "i <= result")
            : First.Replace("data.IndexOf", "data.LastIndexOf");
        var error = Fail("ZPH2001", method, true);
        var witness = error.Counterexample!;
        Assert.Equal("2", witness["data.Length"]);
        Assert.Equal(witness["key"], witness["data[0]"]);
        Assert.Equal(witness["key"], witness["data[1]"]);
        Assert.Equal(failedIndex, witness["$index"]);
        Assert.Equal(returned, witness["$result"]);
    }

    [Theory]
    [InlineData("values.Length == 0 && values.IndexOf(1) != -1")]
    [InlineData("values.Contains(3) && values.LastIndexOf(3) < 0")]
    [InlineData("values.IndexOf(1) > values.LastIndexOf(1)")]
    public void RequiresARealWitnessForSearchPreconditions(string requirement) =>
        Fail("ZPH1004", $$"""
            static verified int Invalid(ReadOnlySpan<int> values)
                requires {{requirement}};
                => 0;
            """, true);

    [Fact]
    public void MissingResultIsUnsafeAsAnIndex()
    {
        var error = Fail("ZPH2005", """
            static verified int Read(ReadOnlySpan<int> data) => data[data.IndexOf(0)];
            """, true);
        Assert.Equal("-1", error.Counterexample!["$index"]);
    }

    [Fact]
    public void RespectsSnapshotAndSliceBoundariesAfterAWrite() =>
        Pass("""
            static verified int Consume(Span<int> data)
                requires data.Length > 0;
                modifies data[..1];
                ensures result == old(data.IndexOf(5));
                ensures data.IndexOf(5) == 0;
            {
                int previous = data.IndexOf(5);
                data[0] = 5;
                return previous;
            }
            """, true, new() { CheckIntermediateLanguage = true });

    [Fact]
    public void AHitAtTheStartDoesNotAuthorizeReadingTheRest()
    {
        const string Code = """
            static verified bool Stack()
                ensures result;
            {
                Span<int> items = stackalloc int[4];
                items[0] = 7;
                return items[..1].Contains(7) && !items[1..1].Contains(7);
            }
            """;
        Pass(Code, true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2015", Code.Replace("items[..1]", "items"), true);
    }

    [Fact]
    public void EnforcesLoansOverTheEntireWindow()
    {
        const string Code = """
            static verified bool Loan(Span<int> data)
                requires data.Length >= 1;
                modifies data[..1];
            {
                borrow var first = data[..1];
                return data[1..].Contains(12);
            }
            """;
        Pass(Code, true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2017", Code.Replace("data[1..]", "data"), true);
    }

    [Fact]
    public void ASearchInsideAPredicateDependsOnItsBoundValue()
    {
        const string Code = """
            static verified bool Each(int[] data)
                requires data != null;
                ensures ForAll(data, value => data.AsSpan().Contains(value));
                ensures ForAll(data, (i, value) => data.AsSpan().IndexOf(value) <= i);
                => true;
            """;
        Pass(Code, true, new() { CheckIntermediateLanguage = true });
        // Two different values must not share the same existentially
        // chosen result. There is no fixed size in this precondition.
        var error = Fail("ZPH2001", Code.Replace("<= i", "== 0").Replace(
            "data != null;", "data != null && data.Length >= 2 && data[0] != data[1];"), true);
        Assert.Equal("1", error.Counterexample!["$index"]);
        Assert.Equal(error.Counterexample["data[1]"], error.Counterexample["$value"]);
    }

    [Fact]
    public void AWidthGuardAppliesOnlyOnItsOwnPath()
    {
        const string Code = """
            static verified bool Pair(int[] values)
                requires values != null && 2 == values.Length && values[0] != values[1];
                ensures Exists(values, (i, x) => values.AsSpan().IndexOf(x) == 1);
                => true;
            """;
        var result = Pass(Code, true, new() { CheckIntermediateLanguage = true });
        Assert.Contains(Assert.Single(result.Methods).Obligations, item => item.Kind == "search");
        Fail("ZPH2001", """
            static verified int Check(ReadOnlySpan<int> data)
                ensures result < 2;
            {
                if (data.Length == 2)
                {
                    return data.IndexOf(7);
                }

                return data.IndexOf(7);
            }
            """, true);
    }

    [Theory]
    [InlineData("a.IndexOf(b) >= 0")]
    [InlineData("a.ContainsAny(b)")]
    [InlineData("a.ContainsAnyExcept(b)")]
    [InlineData("a.IndexOfAnyExcept(b) >= 0")]
    [InlineData("a.LastIndexOfAnyExcept(1, comparer: null) >= 0")]
    [InlineData("a.Contains(1, comparer: null)")]
    [InlineData("a.LastIndexOf(1, comparer: null) >= 0")]
    public void DoesNotModelSequenceOrComparerOverloadsAsScalarKeys(string expression) =>
        Fail("ZPH1006", $$"""
            static verified bool Find(ReadOnlySpan<int> a, ReadOnlySpan<int> b) => {{expression}};
            """, true);

    [Fact]
    public void DoesNotTrustAnExtensionWithTheFrameworkName() =>
        Fail("ZPH1006", """
            public static int IndexOf(this ReadOnlySpan<byte> data, byte key) => 0;
            static verified int Find(ReadOnlySpan<byte> input) => IndexOf(input, 7);
            """, true);

    [Theory]
    [InlineData("LastIndexOfAny(' ', ':')")]
    [InlineData("IndexOfAny(' ', ';')")]
    [InlineData("IndexOfAnyExcept(' ', ':')")]
    [InlineData("IndexOfAnyInRange(' ', ':')")]
    [InlineData("IndexOfAnyExceptInRange(' ', ':')")]
    public void DetectsStaleCilAndInvalidatesCachedProofsWithoutPostconditions(string change)
    {
        const string Code = """
            static verified int Split(ReadOnlySpan<char> line) => line.IndexOfAny(' ', ':');
            """;
        var original = Compile(Code);
        var edited = Compile(Code.Replace("IndexOfAny(' ', ':')", change));
        using var stream = new MemoryStream();
        Assert.True(edited.Compilation.Emit(stream).Success);
        var stale = new ZephyrVerifier().VerifyImage(original, ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(stale.VerifiedImage);
        Assert.Contains(stale.Diagnostics, d => d.Code == "ZPH4002");

        var session = new VerificationSession();
        var options = new VerificationOptions { CheckIntermediateLanguage = true };
        Assert.True(session.Verify(original, options).Success);
        Assert.True(Assert.Single(session.Verify(Compile(Code), options).Methods).Reused);
        var fresh = session.Verify(edited, options);
        Assert.True(fresh.Success, string.Join(Environment.NewLine, fresh.Diagnostics));
        Assert.False(Assert.Single(fresh.Methods).Reused);
    }
}
