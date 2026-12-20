using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ListPatternTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void ChecksNullEmptyWholeAndNestedMatches(OptimizationLevel level)
    {
        var source = SourceDocument.Parse("Patterns.zcs", """
            using System;
            using Zephyr;
            public static class Patterns
            {
                [Total, NoAlloc, Pure]
                public static verified int Inspect(byte[]? input)
                    ensures (result == -1) == (input == null);
                    ensures (result == 0) == (input != null && input.Length == 0);
                    ensures (result == 1) == (input != null && input.Length == 1 && input[0] == 7);
                    ensures result == -1 || result == 0 || result == 1 || result == 2;
                    => input switch { null => -1, [] => 0, [7] => 1, [..] => 2 };

                [Total, NoAlloc, Pure]
                public static verified int Whole(int[]? input)
                    ensures result == (input != null && input.Length > 0 && input[0] == 5 ? input.Length : 0);
                    => input is [5, ..] row ? row.Length : 0;

                [Total, NoAlloc, Pure]
                public static verified bool Nested(ReadOnlySpan<short> data)
                    ensures result == (data.Length >= 3 && data[0] == 1 && data[1] == 2 && data[^1] == 3);
                    => data is [1, .. [2, ..], 3];

                [Total, Pure]
                public static verified int Extract(byte[]? data, bool enabled)
                    ensures result == (enabled && data != null && data.Length > 2 && data[0] == 1 && data[^1] == 10
                        ? data[1] : -1);
                {
                    if (enabled && data is [1, .. var body, 10] && body.Length != 0)
                    {
                        return body[0];
                    }

                    return -1;
                }
            }
            """);
        var input = ZephyrCompilation.Create([source], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level, checkOverflow: true));
        VerificationResult proof = new ZephyrVerifier().Verify(input, s_il);
        Assert.True(proof.Success, string.Join(Environment.NewLine, proof.Diagnostics));
    }

    [Theory]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void LengthConditionsProtectPrefixSuffixAndCapturedSpans(NativeTarget target) =>
        Pass("""
            [Total, NoAlloc, Pure]
            static verified int Inspect(ReadOnlySpan<byte> data)
                ensures (result >= 0) == (data.Length >= 4 && data[0] == 1 && data[1] >= 2 && data[1] <= 7 && data[^1] == 10);
                ensures result == -1 || result == data[1];
                => data switch
                {
                    [1, >= 2 and <= 7 and var code, _, .., 10] => code,
                    _ => -1
                };

            [Total, NoAlloc, Pure]
            static verified int Size(ReadOnlySpan<int> data)
                ensures result == (data.Length >= 2 && data[0] == 9 && data[^1] == 2 ? data.Length - 2 : -1);
                => data is [9, .. var body, 2] ? body.Length : -1;
            """, true, new() { NativeTarget = target });

    [Fact]
    public void ADiscardedSliceDoesNotAllocateAndCanBeEmpty() =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool Frame(int[]? data)
                ensures result == (data != null && data.Length >= 2 && data[0] == 7 && data[^1] == -7);
                => data is [7, .. _, -7];

            [Total, Pure, NoAlloc]
            static verified bool Invalid(ReadOnlySpan<char> tag)
                ensures result == (tag.Length != 2 || tag[0] != 'a' && tag[0] != 'b');
                => tag is not ['a' or 'b', _];
            """, true, s_il);

    [Fact]
    public void ArrayCaptureCopiesTheMatchedSubarrayEvenAfterAShortCircuit() =>
        Pass("""
            [Total, Pure]
            static verified int Inspect(int[]? data, bool enabled)
                ensures result == (enabled && data != null && data.Length >= 3 && data[0] == 2 && data[^1] == 9 ? data[1] : -1);
            {
                if (enabled && data is [2, .. var body, 9] && body.Length != 0)
                {
                    int first = body[0];
                    body[0] = 0;
                    assert first == data[1];
                    return first;
                }

                return -1;
            }
            """, true, s_il);

    [Fact]
    public void SpanCaptureKeepsTheWriteFootprintAndAliasesTheOriginal() =>
        Pass("""
            [Total, NoAlloc]
            static verified void ClearId(Span<int> data, bool enabled)
                requires data.Length >= 2;
                modifies data[1..^1];
                ensures data[0] == old(data[0]) && data[^1] == old(data[^1]);
                ensures !enabled || data[0] != 3 || AllEqual(data[1..^1], 0);
            {
                if (enabled && data is [3, .. var body, _])
                {
                    body.Clear();
                }
            }
            """, true, s_il);

    [Fact]
    public void GuardedCaseLabelsCheckOnlyTheMatchingSliceAndFallThroughOnFailure() =>
        Pass("""
            [Total, Pure]
            static verified int Read(byte[]? frame)
                ensures (result == -1) == (frame == null || frame.Length == 0);
                ensures (result == 1) == (frame != null && frame.Length >= 3 && frame[0] == 1 &&
                    frame[^1] == 10 && frame[1] > 0);
                ensures result is -1 or 0 or 1;
            {
                switch (frame)
                {
                    case null:
                    case []:
                        return -1;
                    case [1, .. var body, 10] when body.Length > 0 && body[0] > 0:
                        return 1;
                    default:
                        return 0;
                }
            }
            """, true, s_il);

    [Theory]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void GuardFailurePreservesTheNextMatchAndDefaultMayShareALabel(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Read(ReadOnlySpan<int> items)
                ensures result == (items.Length == 1 && items[0] != 0 ? items[0] : 0);
            {
                switch (items)
                {
                    default:
                    case []:
                        return 0;
                    case [var x] when x > 0:
                        return x;
                    case [var y] when y < 0:
                        return y;
                }
            }

            [Total, Pure, NoAlloc]
            static verified int InlineRead(ReadOnlySpan<int> items)
                ensures result == (items.Length == 1 ? items[0] : 0);
                => Read(items);
            """, true, new() { NativeTarget = target });

    [Fact]
    public void CapturedSubarrayMayHaveLengthZeroEvenWithBothMarkers() =>
        Fail("ZPH2005", """
            static verified bool Present(ReadOnlySpan<byte> items)
            {
                switch (items)
                {
                    case [1, .. var body, 10] when body[0] != 0:
                        return true;
                    default:
                        return false;
                }
            }
            """, true);

    [Fact]
    public void AListCanBePartOfAContract() =>
        Pass("""
            [Total, NoAlloc, Pure]
            static verified byte Tag(ReadOnlySpan<byte> record)
                requires record is [> 0, .., 10];
                ensures result > 0;
                => record[0];
            """, true, s_il);

    [Theory]
    [InlineData("data is [_, .. var rest]", "ZPH2007")]
    [InlineData("data is [_, .. [1]]", "ZPH2007")]
    public void RejectsArraySliceAllocationUnderNoAlloc(string pattern, string code) =>
        Fail(code, $$"""
            [NoAlloc] static verified bool Copy(int[] data) => {{pattern}};
            """, true);

    [Fact]
    public void IgnoredElementsNeedNoInitialization() =>
        Pass("""
            [Total, NoAlloc]
            static verified bool ReadPrefix(byte value)
                ensures result == (value == 0);
            {
                Span<byte> data = stackalloc byte[3];
                data[0] = value;
                return data is [0, _, ..];
            }
            """, true, s_il);

    [Fact]
    public void AFailedFirstComparisonCannotJustifyAnUninitializedSuffixRead() =>
        Fail("ZPH2015", """
            static verified bool ReadSuffix()
            {
                Span<byte> data = stackalloc byte[2];
                data[0] = 1;
                return data is [0, 1];
            }
            """, true);

    [Theory]
    [InlineData("data is [1, ..]")]
    [InlineData("part is [.. var saved]")]
    [InlineData("part is [..] saved")]
    public void ListPatternsCannotBypassLoans(string expression) =>
        Fail("ZPH2017", $$"""
            static verified bool Inspect(exclusive Span<int> data)
                requires data.Length > 0;
            {
                borrow Span<int> part = data[..1];
                return {{expression}};
            }
            """, true);

    [Fact]
    public void RejectsAChangedTerminalMarkerWithAnInputWitness()
    {
        VerificationDiagnostic failure = Fail("ZPH2001", """
            [Total, NoAlloc, Pure]
            static verified bool Allowed(ReadOnlySpan<byte> request)
                ensures !result || request.Length == 2 && request[^1] == 10;
                => request is [1, 13];
            """, true);
        Assert.Equal("2", failure.Counterexample!["request.Length"]);
        Assert.Equal("13", failure.Counterexample["request[1]"]);
    }
}
