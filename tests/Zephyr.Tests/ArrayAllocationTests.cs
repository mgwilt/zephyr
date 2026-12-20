using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ArrayAllocationTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string methods, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Work.zcs", $$"""
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            public static class Work
            {
                {{methods}}
            }
            """)], options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    [Theory]
    [InlineData("sbyte")]
    [InlineData("byte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("char")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void AllElementsBeginAtZeroAndTwoAllocationsAreDistinct(string type) =>
        Pass($$"""
            [Total, Pure]
            static verified {{type}} Last(int count, {{type}} first)
                requires count > 0 && count <= Array.MaxLength;
                ensures result == (count == 1 ? first : ({{type}})0);
            {
                var left = new {{type}}[count];
                var right = new {{type}}[count];
                assert left != right;
                left[0] = first;
                assert right[0] == 0;
                return left[^1];
            }
            """, true, s_il);

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ArraySlicesCopyAndSpanSlicesAlias(OptimizationLevel level)
    {
        VerificationResult proof = new ZephyrVerifier().Verify(Compile("""
            [Total]
            static verified int Update(int[] values, int position, int replacement)
                requires values != null && position >= 0 && position < values.Length;
                modifies values.AsSpan(position, 1);
                ensures result == old(values[position]);
                ensures values[position] == replacement;
            {
                Range suffix = position..;
                int[] detached = values[suffix];
                Span<int> alias = values.AsSpan(suffix);
                alias[0] = replacement;
                int first = detached[0];
                detached[0] = 17;
                return first;
            }
            """, level), s_il);
        Assert.True(proof.Success, string.Join(Environment.NewLine, proof.Diagnostics));
    }

    [Theory]
    [InlineData("new byte[int.MaxValue]")]
    [InlineData("new byte[count]")]
    public void RequiresARepresentableArrayLength(string allocation) =>
        Fail("ZPH2005", $$"""
            static verified int Unbounded(int count) => ({{allocation}}).Length;
            """, true);

    [Fact]
    public void ACopiedSliceIsIndependentOfLaterWritesAndMayBeEmpty() =>
        Pass("""
            [Total]
            static verified bool Check(int[] ids)
                requires ids != null && ids.Length > 0;
                modifies ids.AsSpan();
                ensures result;
            {
                int before = ids.Length > 1 ? ids[1] : 0;
                int[] copy = ids[1..];
                ids.AsSpan().Clear();
                return copy.Length == 0 || copy[0] == before;
            }
            """, true, s_il);

    [Theory]
    [InlineData("data[1..]", "data[..^1]")]
    [InlineData("data[1..]", "new int[data.Length - 1]")]
    public void ComparesCopiedElementsAtLoopEntryEvenWhenTheLengthAndFinalResultAgree(string original, string changed)
    {
        string methods = $$"""
            [Total, Pure]
            static verified int Reset(int[] data)
                requires data != null && data.Length > 1;
                ensures result == 0;
            {
                int[] copy = {{original}};
                for (int i = 0; i < copy.Length; i++)
                {
                    invariant AllEqual(copy.AsSpan()[..i], 0);
                    copy[i] = 0;
                }
                return copy[0];
            }
            """;
        var verifier = new ZephyrVerifier();
        VerificationResult proof = verifier.Verify(Compile(methods), s_il);
        Assert.True(proof.Success, string.Join(Environment.NewLine, proof.Diagnostics));
        using var stream = new MemoryStream();
        Assert.True(Compile(methods.Replace(original, changed, StringComparison.Ordinal)).Compilation.Emit(stream).Success);
        VerificationResult stale = verifier.VerifyImage(Compile(methods), ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(stale.VerifiedImage);
        Assert.Contains(stale.Diagnostics, d => d.Code == "ZPH4002" && d.Message.Contains("loop entry", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("new byte[1]")]
    [InlineData("data[..1]")]
    public void CilCannotIntroduceAHeapAllocationInANoAllocMethod(string allocation)
    {
        const string original = """
            [Total, Pure, NoAlloc]
            static verified int Read(byte[] data)
                requires data != null && data.Length > 0;
                => data.Length;
            """;
        using var stream = new MemoryStream();
        Assert.True(Compile(original.Replace("=> data.Length;", $"=> ({allocation}).Length;", StringComparison.Ordinal))
            .Compilation.Emit(stream).Success);
        VerificationResult rejected = new ZephyrVerifier().VerifyImage(Compile(original), ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(rejected.VerifiedImage);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "ZPH2007");
    }
}
