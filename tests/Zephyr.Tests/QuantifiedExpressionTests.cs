using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class QuantifiedExpressionTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true, IncludeQueries = true };

    [Fact]
    public void SignedIntervalsAreHalfOpenAndCanBeEmpty()
    {
        Pass("""
            static verified void Check(int start, int end)
                ensures forall(i in -2..0 => i < 0);
                ensures !exists(i in end..end => i == end);
                ensures forall(i in 7..-3 => false);
                ensures (start < end) == exists(i in start..end => i == start);
                ensures !exists(i in int.MinValue..int.MaxValue => i == int.MaxValue);
            { }
            """, dialect: true, s_il);
        var error = Fail("ZPH2001", """
            static verified void Missing() ensures forall(i in -1..0 => i >= 0); { }
            """, dialect: true);
        Assert.Equal("-1", error.Counterexample!["$index"]);
        Assert.DoesNotContain("$value", error.Counterexample.Keys);
    }

    [Fact]
    public void NonemptyViewHasAnElementAndAnEmptyOneHasNoWitness()
    {
        var proof = Pass("""
            static verified void Check(ReadOnlySpan<short> data)
                ensures exists(value in data => true) == !data.IsEmpty;
                ensures forall(value in data[..0] => 1 / value > 0);
                ensures !exists(value in data[..0] => 1 / value > 0);
            { }
            """, dialect: true, s_il);
        Assert.Contains(proof.Methods.Single().Obligations, o => o.Query!.Contains("proof.predicate", StringComparison.Ordinal));
        Fail("ZPH2001", """
            static verified void Missing(ReadOnlySpan<int> xs)
                requires xs.IsEmpty;
                ensures exists(x in xs => true);
            { }
            """, dialect: true);
    }

    [Fact]
    public void TwoExistentialsMayNeedDifferentWitnesses()
    {
        const string Code = """
            static verified void Check(ReadOnlySpan<byte> data)
                requires data.Length == 2 && data[0] == 1 && data[1] == 2;
                ensures exists(x in data => x == 1) && exists(x in data => x == 2);
                ensures !exists(x in data => x > 2);
            { }
            """;
        Pass(Code, dialect: true, s_il);
        var error = Fail("ZPH2001", Code.Replace("x > 2", "x >= 2"), dialect: true);
        Assert.Equal("1", error.Counterexample!["$index"]);
        Assert.Equal("2", error.Counterexample["$value"]);
    }

    [Fact]
    public void IntervalAliasesCanHaveDifferentLengthsAndReadTheOriginalStore()
    {
        const string Code = """
            [CheckedEntryPoint, Total, NoAlloc]
            private static verified int Append(Span<byte> destination, ReadOnlySpan<byte> source, int start)
                requires start >= 0 && start <= destination.Length && source.Length <= destination.Length - start;
                modifies destination.Slice(start, source.Length);
                ensures result == start + source.Length;
                ensures forall(i in start..result, a = destination, b = old(source) => a[i] == b[i - start]);
            {
                source.CopyTo(destination[start..]);
                return start + source.Length;
            }
            """;
        Pass(Code, dialect: true, s_il);
        Fail("ZPH2005", Code.Replace("b[i - start]", "b[i - start + 1]"), dialect: true);
    }

    [Fact]
    public void OnlyReadsInsideTheRangeNeedInitializedValues()
    {
        const string Code = """
            static verified void Check()
            {
                Span<int> data = stackalloc int[3];
                data[1] = 42;
                assert forall(i in 1..2, xs = data => xs[i] == 42);
                assert !exists(i in 2..2, xs = data => xs[-1] == 0);
            }
            """;
        Pass(Code, dialect: true, s_il);
        Fail("ZPH2015", Code.Replace("1..2", "0..2"), dialect: true);
    }

    [Fact]
    public void BindsGhostStatementsAndDiscoversTheFollowingMethod()
    {
        VerificationResult result = Pass("""
            static verified void Record(ReadOnlySpan<byte> values)
            {
                ghost bool found = exists(x in values => x == 0);
                assert found || forall(x in values => x != 0);
            }
            [Pure, NoAlloc, Total]
            static verified bool Has(ReadOnlySpan<int> values, int target)
                ensures result == exists(x in values => x == target);
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if (values[i] == target) return true;
                }
                return false;
            }
            """, dialect: true, s_il);
        Assert.Equal(2, result.Methods.Length);
        Assert.Contains(result.Methods.SelectMany(m => m.Obligations),
            o => o.Description.Contains("absence of earlier matches", StringComparison.Ordinal));
    }

    [Fact]
    public void CountedLoopCanStartAfterZeroAndNeverRun()
    {
        const string Code = """
            [Total, Pure]
            static verified int FirstMismatch(ReadOnlySpan<int> data)
                ensures result == -1 || result >= 2 && result < data.Length && data[result] != data[result - 2];
                ensures result >= 0 || forall(i in 2..data.Length, xs = data => xs[i] == xs[i - 2]);
            {
                for (int i = 2; i < data.Length; i++)
                {
                    invariant forall(j in 2..i, xs = data => xs[j] == xs[j - 2]);
                    if (data[i] != data[i - 2]) return i;
                }
                return -1;
            }
            static verified bool Next(int x) ensures result == (x > 0); => x > 0;
            """;
        Assert.Equal(2, Pass(Code, dialect: true, s_il).Methods.Length);
        Fail("ZPH2005", Code.Replace("data[i - 2]) return", "data[i - 3]) return"), dialect: true);
    }

    [Fact]
    public void OrdinaryCSharpSupportsBothElementAndRangeOverloads()
    {
        Pass("""
            [Verified] static void Check(ReadOnlySpan<short> a, Span<int> b)
            {
                Requires(a.Length > 0 && b.Length > 0 && b[0] == a[0]);
                Ensures(Exists(a, (i, value) => i == 0));
                Ensures(Exists(0, 1, a, b, (i, left, right) => left[i] == right[i]));
                Ensures(ForAll(0, 1, a, (i, xs) => xs[i] == xs[0]));
            }
            """, options: s_il);
    }

    [Fact]
    public void ContextualNamesAndCommentsSurviveTheExpansion()
    {
        const string Source = """
            static class C
            {
                static verified int F(int forall, int exists)
                    ensures forall(@result /* in */ in 0..1 => @result == 0 && result == forall + exists);
                    ensures Name.exists(result) && Name.forall(result);
                    => forall + exists;
            }
            """;
        SourceDocument document = SourceDocument.Parse("keywords.zcs", Source);
        Assert.Empty(document.Tree.GetDiagnostics());
        Assert.Contains("Name.exists(global::Zephyr.Contract.Result<int>())", document.Tree.ToString());
        Assert.Contains("(@result) => @result == 0", document.Tree.ToString());
        Assert.Contains("/* in */", document.Tree.ToString());
    }

    [Theory]
    [InlineData("forall(i in 0.. => true)")]
    [InlineData("exists(i in ..5 => true)")]
    [InlineData("forall(i in 0, 4 => true)")]
    [InlineData("exists(i in 0..4, x = data, y = data, z = data => true)")]
    [InlineData("forall(i in 0..1, result = data => true)")]
    [InlineData("exists(result in data => result == 1)")]
    [InlineData("forall(x in data => )")]
    public void MalformedBindersCannotSilentlyDiscardOrChangeTheContract(string expression)
    {
        VerificationResult result = Check($"""
            static verified int F(ReadOnlySpan<int> data) ensures {expression}; => 1;
            """, dialect: true);
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code.StartsWith("CS", StringComparison.Ordinal));
    }
}
