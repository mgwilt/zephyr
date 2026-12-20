using System;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeSliceTests : VerificationTest
{
    private static readonly NativeTarget[] s_targets = [NativeTarget.LinuxArm64, NativeTarget.LinuxX64];

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    [InlineData("char")]
    public void ComposesOffsetsInElementUnits(string element)
    {
        foreach (NativeTarget target in s_targets)
        {
            Pass($$"""
                [Total, NoAlloc]
                static verified {{element}} Replace(exclusive Span<{{element}}> data, int n, {{element}} replacement)
                    requires data.Length > 2 && n >= 0 && n < data.Length - 2;
                    ensures result == old(data[n + 1]);
                    ensures data[n + 1] == replacement;
                    ensures data[0] == old(data[0]);
                    ensures data[^1] == old(data[^1]);
                {
                    move var buffer = data;
                    borrow var window = buffer[1..^1].Slice(n, 1);
                    {{element}} prior = window[0];
                    window[0] = replacement;
                    return prior;
                }
                """, dialect: true, new() { NativeTarget = target });
        }
    }

    [Fact]
    public void ReadsSlicedForeachLocalsThroughAnInductiveGuard()
    {
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Pass("""
                [Total, Pure, NoAlloc]
                static verified long Charge(ReadOnlySpan<int> all, int begin, int end)
                    requires begin >= 0 && begin <= end && end <= all.Length;
                    ensures result == Sum(all[begin..end]);
                {
                    borrow var selected = all[begin..end];
                    long total = 0;
                    foreach (int value in selected)
                    {
                        total = checked(total + value);
                    }

                    return total;
                }
                """, dialect: true, new() { NativeTarget = target });
            Assert.Contains(result.Methods.Single().Obligations, o => o.Description.Contains("inferred Sum prefix"));
        }
    }

    [Fact]
    public void DoesNotConfuseDifferentViewsWithTheSameBackingParameter()
    {
        const string Method = """
            [Total, Pure]
            static verified long SumTail(ReadOnlySpan<int> all)
                requires all.Length > 0;
                ensures result == Sum(all[1..]);
            {
                borrow var selected = all[..^1];
                long total = 0;
                foreach (int value in selected)
                {
                    total += value;
                }

                return total;
            }
            """;
        Assert.NotNull(Fail("ZPH2009", Method, dialect: true).Counterexample);
        Fail("ZPH2009", Method.Replace("all[..^1]", "all"), dialect: true);
    }

    [Fact]
    public void PreservesLengthsAndDerivedReadOnlyViews()
    {
        foreach (NativeTarget target in s_targets)
        {
            Pass("""
                static verified int Offset(Span<int> data, int n)
                    requires n >= 0 && n <= data.Length;
                    ensures result == (n == data.Length ? 0 : data[n] ^ (data.Length - n));
                {
                    borrow ReadOnlySpan<int> slice = data[n..];
                    return slice.IsEmpty ? 0 : slice[0] ^ slice.Length;
                }
                """, dialect: true, new() { NativeTarget = target });
        }
    }

    [Fact]
    public void DisjointSlicesCanBeWrittenTogether()
    {
        foreach (NativeTarget target in s_targets)
        {
            Pass("""
                static verified void Stamp(exclusive Span<int> output, int split)
                    requires split > 0 && split < output.Length;
                    ensures output[split - 1] == 1 && output[split] == 2;
                {
                    borrow var left = output[..split];
                    borrow var right = output[split..];
                    left[^1] = 1;
                    right[0] = 2;
                }
                """, dialect: true, new() { NativeTarget = target });
        }
    }
}
