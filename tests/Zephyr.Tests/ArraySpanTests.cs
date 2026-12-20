using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ArraySpanTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string methods, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Views.zcs", $$"""
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            public static partial class Views
            {
                {{methods}}
            }
            """)], options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void BindsArrayOverloadsAndBothFormsOfValueConstruction(OptimizationLevel level)
    {
        var result = new ZephyrVerifier().Verify(Compile("""
            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Count(byte[]? bytes)
                ensures result == (bytes == null ? 0 : bytes.Length);
                => bytes.AsSpan().Length;

            [Total, Pure, NoAlloc]
            static verified uint Tail(uint[] data, int n)
                requires data != null && n > 0 && n <= data.Length;
                ensures result == data[data.Length - n];
                => data.AsSpan(^n)[0];

            [Total, Pure, NoAlloc]
            static verified int View(int[] data, int i, int j, bool back)
                requires data != null && 0 <= j && j <= i && i <= data.Length - j;
                ensures result == (back ? i - j : data.Length - i - j);
            {
                Index start = new(i, back);
                Range range = start..^j;
                var span = data.AsSpan(range);
                return span.Length;
            }

            [Total, NoAlloc]
            static verified void Erase(byte[] data, int start, int count)
                requires data != null && start >= 0 && count >= 0 && start <= data.Length && count <= data.Length - start;
                modifies data.AsSpan(start, count);
                ensures AllEqual(data.AsSpan(start, count), (byte)0);
                ensures UnchangedFrom(data, start + count);
                => data.AsSpan(start).Slice(0, count).Clear();

            [Total, Pure, NoAlloc]
            static verified int Named(byte[] array, int n)
                requires array != null && n >= 0 && n <= array.Length;
                ensures result == array.Length - n;
                => MemoryExtensions.AsSpan(range: new Range(end: ^n, start: 0), array: array).Length;

            [Total, Pure, NoAlloc]
            static verified int Access(int[] data, int i, int j)
                requires data != null && i >= 0 && j >= 0 && i <= data.Length - j;
                ensures result == data.Length - i - j;
            {
                Range r = i..^j;
                var (start, length) = r.GetOffsetAndLength(data.Length);
                assert start == r.Start.GetOffset(data.Length);
                assert r.End.Value == j && r.End.IsFromEnd;
                if (r.Start.IsFromEnd || r.End.Value != j || r.Start.GetOffset(data.Length) != i) return -1;
                return length;
            }
            """, level), s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(6, result.Methods.Length);
    }

    [Theory]
    [InlineData("..", "a.Length")]
    [InlineData("0..^0", "a.Length")]
    [InlineData("..^1", "a.Length - 1")]
    [InlineData("^1..", "1")]
    [InlineData("Index.Start", "a.Length")]
    [InlineData("Index.End", "0")]
    [InlineData("Index.FromEnd(1)", "1")]
    [InlineData("Index.FromStart(1)", "a.Length - 1")]
    [InlineData("Range.All", "a.Length")]
    [InlineData("Range.StartAt(1)", "a.Length - 1")]
    [InlineData("Range.EndAt(1)", "1")]
    [InlineData("new Range(new Index(1), ^0)", "a.Length - 1")]
    [InlineData("new Index(1, true)", "1")]
    [InlineData("default(Index)", "a.Length")]
    [InlineData("default(Range)", "0")]
    [InlineData("a.Length == 1 ? Index.Start : Index.End", "a.Length == 1 ? 1 : 0")]
    [InlineData("a.Length == 1 ? 0..0 : 1..", "a.Length - 1")]
    public void ResolvesEndpointsAgainstTheSelectedArray(string expression, string expected) =>
        Pass($$"""
            [Total, NoAlloc, Pure]
            static verified int View(int[] a)
                requires a != null && a.Length >= 1;
                ensures result == ({{expected}});
                => a.AsSpan({{expression}}).Length;
            """, true, s_il);

    [Fact]
    public void RangeAndIndexLocalsAlsoApplyToSpans() =>
        Pass("""
            [Total, NoAlloc, Pure]
            static verified int Last(Span<int> data, int n)
                requires n > 0 && n <= data.Length;
                ensures result == data[data.Length - n];
            {
                Range suffix = ^n..;
                Index index = ^n;
                var part = data[suffix];
                assert part.Length == n;
                return part[0] == data[index] ? data[index] : 0;
            }
            """, true, s_il);

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0, 0")]
    [InlineData("Index.Start")]
    [InlineData("0..0")]
    [InlineData("..0")]
    [InlineData("default(Range)")]
    public void AllowsTheRuntimeEmptyCasesOnNullArrays(string arguments) =>
        Pass($$"""
            [Total, NoAlloc, Pure]
            static verified bool Empty(byte[]? data)
                requires data == null;
                ensures result;
                => data.AsSpan({{arguments}}).IsEmpty;
            """, true, s_il);

    [Theory]
    [InlineData("^0")]
    [InlineData("..")]
    [InlineData("0..^0")]
    [InlineData("^0..0")]
    [InlineData("Index.End")]
    [InlineData("Range.All")]
    public void AFromEndZeroStillRequiresANonNullArray(string arguments)
    {
        var diagnostic = Fail("ZPH2005", $$"""
            static verified int Length(byte[]? data)
                => data.AsSpan({{arguments}}).Length;
            """, true);
        Assert.Equal("null", diagnostic.Counterexample!["data"]);
    }

    [Theory]
    [InlineData("data.AsSpan(-1)")]
    [InlineData("data.AsSpan(0, -1)")]
    [InlineData("data.AsSpan(^(-1))")]
    [InlineData("data.AsSpan(2..1)")]
    [InlineData("data.AsSpan(new Index(-1, true))")]
    [InlineData("data.AsSpan(Range.EndAt(5))")]
    [InlineData("data.AsSpan(^5..)")]
    [InlineData("data.AsSpan(4, int.MaxValue)")]
    public void RejectsInvalidDistancesAndReversedOrOverflowingSlices(string expression) =>
        Fail("ZPH2005", $$"""
            static verified int Length(byte[] data)
                requires data != null && data.Length == 4;
                => {{expression}}.Length;
            """, true);

    [Fact]
    public void MutableRangesNeedBoundsAtTheLoopHead()
    {
        const string code = """
            [Total, Pure, NoAlloc]
            static verified int Extent(byte[] data)
                requires data != null;
                ensures result == data.Length;
            {
                Range consumed = 0..0;
                for (int i = 0; i < data.Length; i++)
                {
                    invariant consumed.Start.Value == 0 && !consumed.Start.IsFromEnd;
                    invariant !consumed.End.IsFromEnd && consumed.End.Value == i;
                    consumed = 0..(i + 1);
                }

                return data.AsSpan(consumed).Length;
            }
            """;
        Pass(code, true, s_il);
        var diagnostic = Fail("ZPH2005", code.Replace("invariant !consumed.End.IsFromEnd && consumed.End.Value == i;",
            "", StringComparison.Ordinal), true);
        Assert.Contains(diagnostic.Counterexample!.Keys, key => key.EndsWith(".End.Value", StringComparison.Ordinal));
        Assert.Contains(diagnostic.Counterexample.Keys, key => key.EndsWith(".End.IsFromEnd", StringComparison.Ordinal));
    }

    [Fact]
    public void CreatingAnInvalidIndexThrowsEvenWithoutSlicingIt() =>
        Fail("ZPH2005", """
            static verified bool Create(int n)
            {
                Index index = ^n;
                return true;
            }
            """, true);

    [Fact]
    public void ChecksTheOffsetNotOnlyTheLengthOfAMutableView() =>
        Fail("ZPH2011", """
            static verified void Change(byte[] record)
                requires record != null && record.Length >= 3;
                modifies record.AsSpan(1..^1);
                => record.AsSpan(..^2).Clear();
            """, true);

    [Fact]
    public void VerifiesAliasingAndOverlappingWrites() =>
        Pass("""
            static verified void Shift(int[] data)
                requires data != null && data.Length >= 1;
                modifies data.AsSpan(1..);
                ensures data[0] == old(data[0]);
                ensures PrefixEquals(data.AsSpan(1..), old(data.AsSpan(..^1)));
                => data.AsSpan(..^1).CopyTo(data.AsSpan(1..));
            """, true, s_il);

    [Theory]
    [InlineData("Index.FromStart(1)", "Index.FromEnd(1)")]
    [InlineData("..^1", "1..")]
    public void RechecksTheAssemblyAgainstTheIntendedView(string original, string changed)
    {
        string code = $$"""
            static verified int First(int[] a)
                requires a != null && a.Length >= 3;
                => a.AsSpan({{original}})[0];
            """;
        using var stream = new MemoryStream();
        Assert.True(Compile(code.Replace(original, changed, StringComparison.Ordinal)).Compilation.Emit(stream).Success);
        VerificationResult result = new ZephyrVerifier().VerifyImage(Compile(code), ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, error => error.Code == "ZPH4002");
    }
}
